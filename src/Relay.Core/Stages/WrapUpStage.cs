using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;

namespace Relay.Core.Stages;

/// <summary>
/// Removes worktrees that are no longer needed, then has an agent draft the stakeholder status update: each target's
/// PR (state, approvals, open threads, checks) and the latest run of every pipeline the brief and plan name, read
/// through MCP servers or read-only az and gh. With the default DraftOnly policy the update lands in the report for a
/// human to send.
/// </summary>
public sealed class WrapUpStage : IStage
{
    public string Id => "wrapup";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await RemovePublishedWorktreesAsync(context).ConfigureAwait(false);
        if (context.Config.Policies.OutboundMessages == OutboundMessages.Off)
        {
            return StageResult.Ok("status update skipped (outbound_messages: Off)");
        }

        var transcript = Path.Combine(context.LogsDirectory, "agent-wrapup.log");
        var result = await context.Agent.RunAsync(new AgentRequest
        {
            Label = "wrapup",
            Prompt = Prompts.WrapUp(context),
            WorkingDirectory = context.RunDirectory,
            Tools = AgentTools.RecordAssumption,
            Timeout = context.AgentTimeout,
            TranscriptFile = transcript,
        }, cancellationToken).ConfigureAwait(false);
        context.RecordAgent(result);
        if (!result.Completed || string.IsNullOrWhiteSpace(result.FinalMessage))
        {
            return StageResult.Fail(result.Error ?? "the agent wrote no status update", transcript);
        }

        context.State.Drafts["status-update"] = result.FinalMessage.Trim();
        context.Save();
        return StageResult.Ok("status update drafted in the report", transcript);
    }

    /// <summary>A worktree whose commit is pushed and that has no local changes is no longer needed; its branch stays.</summary>
    private static async Task RemovePublishedWorktreesAsync(StageContext context)
    {
        var git = new GitOps(context.Commands, context.LogsDirectory);
        foreach (var record in context.State.Targets.Where(t => t.Source is not null && t.Checkout is not null))
        {
            if (context.AlreadyWritten($"push:{record.Id}:{record.HeadCommit}")
                && await git.RemoveWorktreeAsync(record.Source!, record.Checkout!, record.Id).ConfigureAwait(false))
            {
                context.Log($"[wrapup] {record.Id}: worktree removed (branch {record.Branch} kept)");
            }
        }
    }
}
