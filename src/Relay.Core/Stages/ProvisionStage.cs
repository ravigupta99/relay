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
                // Wrapup removes a published worktree; a revised plan that reworks the target needs it back.
                if (record.Steps.GetValueOrDefault("provision") != StepStatus.Succeeded || !Directory.Exists(record.Checkout))
                {
                    pending.Add((target, record));
                }
            }
        }

        await Task.WhenAll(pending.GroupBy(p => GitOps.RepositoryName(p.Target.Repo), StringComparer.OrdinalIgnoreCase).Select(async repository =>
        {
            foreach (var (target, record) in repository)
            {
                await ProvisionTargetAsync(context, git, target, record).ConfigureAwait(false);
            }
        })).ConfigureAwait(false);
        return StageResult.Ok($"{targets.Count} target(s) ready");
    }

    /// <summary>
    /// The git work runs outside the state lock; the record changes under it, because other repositories' provisioning
    /// saves run.json at the same time.
    /// </summary>
    private static async Task ProvisionTargetAsync(StageContext context, GitOps git, TargetDefinition target, TargetRecord record)
    {
        var source = await git.EnsureCloneAsync(target.Repo, context.Config.Workspace, target.Id).ConfigureAwait(false);
        // Each target has its own branch, so no two worktrees ever need the same one.
        var branch = $"relay/{context.State.RunId}/{target.Id}";
        var checkout = Path.Combine(context.Config.Workspace, "worktrees", context.State.RunId, target.Id);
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
