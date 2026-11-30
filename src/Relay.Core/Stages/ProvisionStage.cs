using Relay.Core.Connectors;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Gives each target its own git worktree on its work branch (plain git, no agent): one shared clone per repository
/// under the workspace, and a worktree per run and target under workspace/worktrees. Runs on the same repository
/// therefore never share a working tree. Targets waiting on an outside event are held. It runs before clarify and
/// plan, so those agents can read each repository and its own agent guidance; targets the planner proposes are
/// provisioned by the plan stage.
/// </summary>
public sealed class ProvisionStage : IStage
{
    public string Id => "provision";

    public Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ProvisionAsync(context, context.ActiveTargets());
    }

    /// <summary>Provisions <paramref name="targets"/> (dependencies first); already provisioned ones are skipped.</summary>
    internal static async Task<StageResult> ProvisionAsync(StageContext context, IReadOnlyList<Config.TargetDefinition> targets)
    {
        var git = new GitOps(context.Commands, context.LogsDirectory);
        var branches = targets.Select(t => (t.Id, Repo: RepoRef.Parse(t.Repo).Name, Branch: BranchFor(context, t.Id, t.Branch)));
        var clash = branches.GroupBy(b => $"{b.Repo}:{b.Branch}", StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (clash is not null)
        {
            // One branch can be checked out in only one worktree.
            return StageResult.Fail($"targets {string.Join(", ", clash.Select(b => b.Id))} use the same repository and branch ({clash.Key}); give each its own branch");
        }

        int ready = 0, held = 0;
        foreach (var target in targets)
        {
            var record = context.State.GetOrAddTarget(target.Id);
            if (record.Steps.GetValueOrDefault("provision") == StepStatus.Succeeded)
            {
                ready++;
                continue;
            }

            var waits = target.DependsOn.Where(d => d.Contains('@', StringComparison.Ordinal)).ToList();
            if (waits.Count > 0)
            {
                record.Status = StepStatus.Held;
                record.Note = $"holding: waits for {string.Join(", ", waits)}";
                context.Save();
                held++;
                continue;
            }

            record.Source = await git.EnsureCloneAsync(RepoRef.Parse(target.Repo), context.Config.Workspace, target.Id).ConfigureAwait(false);
            record.Branch = BranchFor(context, target.Id, target.Branch);
            record.Checkout = Path.Combine(context.Config.Workspace, "worktrees", context.State.RunId, target.Id);
            await git.AddWorktreeAsync(record.Source, record.Checkout, record.Branch, target.BaseBranch, target.Id).ConfigureAwait(false);
            record.HeadCommit = await git.HeadAsync(record.Checkout, target.Id).ConfigureAwait(false);
            record.BaseCommit ??= record.HeadCommit;
            record.PullRequest ??= target.PullRequest;
            record.Status = StepStatus.Running;
            record.Steps["provision"] = StepStatus.Succeeded;
            context.Save();
            ready++;
        }

        return StageResult.Ok($"{ready} target(s) ready, {held} holding");
    }

    private static string BranchFor(StageContext context, string targetId, string? branch) => branch ?? $"relay/{context.State.RunId}/{targetId}";
}
