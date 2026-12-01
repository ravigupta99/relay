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

    /// <summary>Provisions <paramref name="targets"/> (dependencies first); already provisioned ones are skipped.</summary>
    internal static async Task<StageResult> ProvisionAsync(StageContext context, IReadOnlyList<TargetDefinition> targets)
    {
        var git = new GitOps(context.Commands, context.LogsDirectory);
        foreach (var target in targets)
        {
            var record = context.State.GetOrAddTarget(target.Id);
            // Wrapup removes a published worktree; a revised plan that reworks the target needs it back.
            if (record.Steps.GetValueOrDefault("provision") == StepStatus.Succeeded && Directory.Exists(record.Checkout))
            {
                continue;
            }

            record.Source = await git.EnsureCloneAsync(target.Repo, context.Config.Workspace, target.Id).ConfigureAwait(false);
            // Each target has its own branch, so no two worktrees ever need the same one.
            record.Branch = $"relay/{context.State.RunId}/{target.Id}";
            record.Checkout = Path.Combine(context.Config.Workspace, "worktrees", context.State.RunId, target.Id);
            await git.AddWorktreeAsync(record.Source, record.Checkout, record.Branch, target.BaseBranch, target.Id).ConfigureAwait(false);
            record.HeadCommit = await git.HeadAsync(record.Checkout, target.Id).ConfigureAwait(false);
            record.BaseCommit ??= record.HeadCommit;
            record.Status = StepStatus.Running;
            record.Steps["provision"] = StepStatus.Succeeded;
            context.Save();
        }

        return StageResult.Ok($"{targets.Count} target(s) ready");
    }
}
