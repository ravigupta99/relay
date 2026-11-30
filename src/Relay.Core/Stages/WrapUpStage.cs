using System.Text;
using Relay.Core.Config;
using Relay.Core.Connectors;
using Relay.Core.Engine;

namespace Relay.Core.Stages;

/// <summary>
/// Writes the stakeholder status update: each target's PR state (approvals, open threads, checks) and the latest runs
/// of the pipelines named on the target, all read through the connector. With the default DraftOnly policy the
/// update lands in the report for a human to send.
/// </summary>
public sealed class WrapUpStage : IStage
{
    public string Id => "wrapup";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var outbound = context.Config.Policies.OutboundMessages;
        var lines = new StringBuilder();
        foreach (var target in context.Targets)
        {
            var record = context.State.GetOrAddTarget(target.Id);
            lines.AppendLine($"- {target.Id}: {record.Status}{(record.PullRequest is null ? "" : $", PR {record.PullRequest}")}{(record.Note is null ? "" : $", {record.Note}")}");
            await AppendLiveStatusAsync(context, target, record, lines, cancellationToken).ConfigureAwait(false);
        }

        context.Save();
        await RemovePublishedWorktreesAsync(context).ConfigureAwait(false);
        if (outbound == OutboundMessages.Off)
        {
            return StageResult.Ok("status update skipped (outbound_messages: Off)");
        }

        context.State.Drafts["status-update"] = $"""
            Status update for {context.State.Title ?? "work item " + context.State.WorkItem} (prepared by Relay)

            {lines.ToString().TrimEnd()}

            Remaining human steps: code review and merge by the owning team.
            """;
        context.Save();
        return StageResult.Ok(outbound == OutboundMessages.Send
            ? "status update drafted (sending is not built yet)"
            : "status update drafted in the report");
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

    /// <summary>Best effort: a host that cannot be reached adds a note instead of failing the run.</summary>
    private static async Task AppendLiveStatusAsync(StageContext context, TargetDefinition target, Runs.TargetRecord record,
        StringBuilder lines, CancellationToken cancellationToken)
    {
        var connector = context.ConnectorFor(target);
        if (connector is null)
        {
            return;
        }

        var repo = RepoRef.Parse(target.Repo);
        try
        {
            if (record.PullRequest is not null)
            {
                var pr = await connector.GetPullRequestAsync(repo, record.PullRequest, cancellationToken).ConfigureAwait(false);
                record.PullRequestState = pr.Summary();
                lines.AppendLine($"  - PR: {record.PullRequestState}");
                foreach (var thread in pr.OpenThreads.Take(5))
                {
                    lines.AppendLine($"    - open thread: {thread}");
                }
            }

            foreach (var pipeline in target.Pipelines)
            {
                var run = await connector.GetLatestPipelineRunAsync(repo, pipeline, record.Branch, cancellationToken).ConfigureAwait(false)
                    ?? await connector.GetLatestPipelineRunAsync(repo, pipeline, null, cancellationToken).ConfigureAwait(false);
                lines.AppendLine(run is null
                    ? $"  - pipeline {pipeline}: no runs found"
                    : $"  - pipeline {pipeline}: {run.Status}{(run.Result is null ? "" : $" ({run.Result})")}{(run.Stages.Count == 0 ? "" : " · " + string.Join(", ", run.Stages))} {run.Link}");
            }
        }
        catch (InvalidOperationException ex)
        {
            lines.AppendLine($"  - live status unavailable: {ex.Message}");
        }
    }
}
