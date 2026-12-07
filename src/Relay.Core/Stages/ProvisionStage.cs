using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Gives each target its own git worktree on its work branch (plain git, no agent): one shared clone per repository
/// under the workspace, and a worktree per run and target under workspace/worktrees. Runs on the same repository
/// therefore never share a working tree. It begins each round of the Understand phase, so the planner and clarifier
/// read every repository already chosen and its own agent guidance; targets the planner newly proposes are provisioned
/// by the plan stage.
/// </summary>
public sealed class ProvisionStage : IStage
{
    public string Id => "provision";

    public Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ProvisionAsync(context, context.ActiveTargets());
    }

    /// <summary>
    /// Provisions <paramref name="targets"/>; already provisioned ones are skipped. Checking out a large repository takes
    /// minutes (every file is written, and scanned by antivirus), so repositories are provisioned in parallel. Targets
    /// that share a repository go one after another, because they share its clone.
    /// </summary>
    internal static async Task<StageResult> ProvisionAsync(StageContext context, IReadOnlyList<TargetDefinition> targets)
    {
        var git = new GitOps(context.Commands, context.LogsDirectory);
        var pending = new List<(TargetDefinition Target, TargetRecord Record)>();
        lock (context.State)
        {
            foreach (var target in targets)
            {
                var record = context.State.GetOrAddTarget(target.Id);
                // Wrapup removes a published worktree; a revised plan that reworks the target needs it back. A worktree that
                // exists is still checked against the plan's base branch, which a revision may have changed.
                pending.Add((target, record));
            }
        }

        await Task.WhenAll(pending.GroupBy(p => GitOps.RepositoryName(p.Target.Repo), StringComparer.OrdinalIgnoreCase).Select(async repository =>
        {
            foreach (var (target, record) in repository)
            {
                if (record.Steps.GetValueOrDefault("provision") == StepStatus.Succeeded && Directory.Exists(record.Checkout))
                {
                    await MoveToPlannedBaseAsync(context, git, target, record).ConfigureAwait(false);
                }
                else
                {
                    await ProvisionTargetAsync(context, git, target, record).ConfigureAwait(false);
                }
            }
        })).ConfigureAwait(false);
        return StageResult.Ok($"{targets.Count} target(s) ready");
    }

    /// <summary>
    /// Puts a target back on its planned base branch when a revised plan changed it: the commit Relay started from must be
    /// in that branch's history (a fact git answers, not a judgment). The branch is reset to the new base and the target
    /// is built again; commits made on the old base are kept on a branch beside it (<see cref="TargetRecord.PreviousWork"/>)
    /// for the implementer to reuse, never thrown away. A published target is never moved: that stops the step for a
    /// person. True when the target moved.
    /// </summary>
    internal static async Task<bool> MoveToPlannedBaseAsync(StageContext context, GitOps git, TargetDefinition target, TargetRecord record)
    {
        if (record.Source is null || record.Checkout is null || record.BaseCommit is null || !Directory.Exists(record.Checkout))
        {
            return false;
        }

        var baseBranch = target.BaseBranch ?? await git.DefaultBranchAsync(record.Source, target.Id).ConfigureAwait(false);
        // A base branch created after the clone's last fetch would otherwise be missing, and look like no change.
        GitOps.EnsureOk(await git.GitAsync(record.Source, $"git-fetch-base-{target.Id}", TimeSpan.FromMinutes(30), "fetch", "origin", baseBranch).ConfigureAwait(false), $"git fetch origin {baseBranch}");
        switch (await git.IsAncestorAsync(record.Checkout, record.BaseCommit, "origin/" + baseBranch, target.Id).ConfigureAwait(false))
        {
            case true:
                return false;
            case null:
                throw new InvalidOperationException($"{target.Id}: git cannot tell whether {record.BaseCommit[..8]} is on origin/{baseBranch}; see logs/git-isancestor-{target.Id}.log.");
        }

        // A published branch cannot be moved under its pull request: the remote would refuse the rebuilt branch, and the
        // pull request would still target the old base. That is for a person to decide.
        if (record.PullRequest is not null || context.State.Writes.Any(w => w.Key.StartsWith($"push:{target.Id}:", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"{target.Id}: the revised plan moves it to {baseBranch}, but {record.Branch} is already published"
                + (record.PullRequest is null ? "" : $" ({record.PullRequest})") + ". Close that pull request and start a new task file for the work on the new base, or revise the plan to keep the old base.");
        }

        await git.CommitPendingAsync(record.Checkout, target.Id, $"Relay: uncommitted changes for {target.Id} before moving to {baseBranch}").ConfigureAwait(false);
        var head = await git.HeadAsync(record.Checkout, target.Id).ConfigureAwait(false);
        string? previous = null;
        if (head != record.BaseCommit)
        {
            // Named after the commit it keeps, so a later move never overwrites an earlier backup.
            previous = $"{record.Branch}-previous-{head[..8]}";
            if (!(await git.GitAsync(record.Checkout, $"git-previous-base-{target.Id}", null, "rev-parse", "--verify", "--quiet", "refs/heads/" + previous).ConfigureAwait(false)).Succeeded)
            {
                GitOps.EnsureOk(await git.GitAsync(record.Checkout, $"git-previous-base-{target.Id}", null, "branch", previous, head).ConfigureAwait(false), "git branch");
            }
        }

        await git.ResetToAsync(record.Checkout, "origin/" + baseBranch, target.Id).ConfigureAwait(false);
        var moved = await git.HeadAsync(record.Checkout, target.Id).ConfigureAwait(false);
        lock (context.State)
        {
            record.BaseCommit = moved;
            record.HeadCommit = moved;
            record.VerifiedCommit = null;
            record.ReviewedCommit = null;
            record.OpenFindings = [];
            record.PreviousWork = previous ?? record.PreviousWork;
            foreach (var step in new[] { "implement", "verify", Engine.Phases.CodeReviewGate }.Where(record.Steps.ContainsKey))
            {
                record.Steps[step] = StepStatus.Pending;
            }

            record.Status = StepStatus.Running;
            record.Note = $"moved to {baseBranch}, the plan's base" + (previous is null ? "" : $"; earlier work kept on {previous}");
        }

        context.Save();
        context.Log($"[{context.Stage.Id}] {target.Id}: {record.Note}");
        return true;
    }

    /// <summary>
    /// workspace/worktrees/&lt;run hash&gt;/&lt;target&gt;. The run's hash (the end of its id) rather than its whole id keeps
    /// paths short: on Windows, tools that create files deep inside a repository (generators, virtual environments)
    /// fail past 260 characters, and the work branch still carries the full run id.
    /// </summary>
    internal static string WorktreePath(StageContext context, string targetId) =>
        Path.Combine(context.Config.Workspace, "worktrees", RunStore.Hash(context.State.RunId), targetId);

    /// <summary>
    /// The git work runs outside the state lock; the record changes under it, because other repositories' provisioning
    /// saves run.json at the same time.
    /// </summary>
    private static async Task ProvisionTargetAsync(StageContext context, GitOps git, TargetDefinition target, TargetRecord record)
    {
        var source = await git.EnsureCloneAsync(target.Repo, context.Config.Workspace, target.Id).ConfigureAwait(false);
        // Each target has its own branch, so no two worktrees ever need the same one.
        var branch = $"relay/{context.State.RunId}/{target.Id}";
        var checkout = WorktreePath(context, target.Id);
        await git.AddWorktreeAsync(source, checkout, branch, target.BaseBranch, target.Id).ConfigureAwait(false);
        var head = await git.HeadAsync(checkout, target.Id).ConfigureAwait(false);
        lock (context.State)
        {
            record.Source = source;
            record.Branch = branch;
            record.Checkout = checkout;
            record.HeadCommit = head;
            record.BaseCommit ??= head;
            record.Status = StepStatus.Running;
            record.Steps["provision"] = StepStatus.Succeeded;
        }

        context.Save();
    }
}
