using System.Text;
using System.Text.Json;
using Relay.Core.Config;
using Relay.Core.Connectors;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Removes worktrees that are no longer needed, then drafts the stakeholder status update from what Relay knows and
/// reads itself, no agent: each target's pull request as the host reports it now, and the latest run of every pipeline
/// the task file links or the planner named. The facts are fixed and the format is too, so a template states them
/// exactly where a model would retell them. With the default DraftOnly policy the update lands in the report for a human
/// to send.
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

        context.State.Drafts["status-update"] = await StatusUpdateAsync(context, cancellationToken).ConfigureAwait(false);
        context.Save();
        return StageResult.Ok("status update drafted in the report");
    }

    private static async Task<string> StatusUpdateAsync(StageContext context, CancellationToken cancellationToken)
    {
        var state = context.State;
        var text = new StringBuilder($"Status update for {state.Title} (prepared by Relay)\n\n");
        foreach (var record in state.Targets)
        {
            text.AppendLine($"- {record.Id}: " + await TargetLineAsync(context, record, cancellationToken).ConfigureAwait(false));
        }

        foreach (var url in await PipelinesAsync(state, cancellationToken).ConfigureAwait(false))
        {
            text.AppendLine($"- Pipeline {url}: " + await PipelineLineAsync(context, url, cancellationToken).ConfigureAwait(false));
        }

        var left = new List<string>();
        if (state.Targets.Any(t => t.PullRequest is not null))
        {
            left.Add("Review and merge the draft pull requests with the teams that own the repositories.");
        }

        if (state.Assumptions.Count > 0)
        {
            left.Add($"Check the {state.Assumptions.Count} assumption(s) agents made instead of asking (listed in Relay's report).");
        }

        if (left.Count > 0)
        {
            text.AppendLine().AppendLine("Steps left for people:");
            left.ForEach(l => text.AppendLine("- " + l));
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>The target's pull request as its host reports it now (also refreshing run.json), or why there is none.</summary>
    private static async Task<string> TargetLineAsync(StageContext context, TargetRecord record, CancellationToken cancellationToken)
    {
        if (record.Status == StepStatus.Skipped)
        {
            return "skipped" + (record.Note is null ? "" : $" ({record.Note})");
        }

        var target = context.Targets.FirstOrDefault(t => t.Id == record.Id);
        if (record.PullRequest is null || target is null || CodeHost.For(target.Repo) is not { } host)
        {
            return context.Outbound.Pushed(record.Id, record.HeadCommit)
                ? $"branch {record.Branch} pushed; no pull request" + (target is { PullRequest: false } ? " (the task asks for the branch only)" : "")
                : $"not published ({record.Status})" + (record.Note is null ? "" : $": {record.Note}");
        }

        try
        {
            var checks = (await host.ReadAsync(context.Commands, record.PullRequest, context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false))
                .WithWaitingOnPeople(CiStage.DecidedWaitingOnPeople(context, record));
            record.PullRequestState = checks.Summary();
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            context.Log($"[wrapup] {record.Id}: could not read {record.PullRequest}, reporting its last known state: {Prompts.FirstLine(ex.Message)}");
        }

        return $"draft pull request {record.PullRequest}" + (record.PullRequestState is null ? "" : $" ({record.PullRequestState})");
    }

    /// <summary>The pipelines the task file links and those the planner named, each once.</summary>
    private static async Task<IReadOnlyList<string>> PipelinesAsync(RunState state, CancellationToken cancellationToken)
    {
        var task = File.Exists(state.TaskFile) ? await File.ReadAllTextAsync(state.TaskFile, cancellationToken).ConfigureAwait(false) : "";
        return [.. Links.InText(task).Where(l => Links.Pipeline(l) is not null).Concat(state.Pipelines).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static async Task<string> PipelineLineAsync(StageContext context, string url, CancellationToken cancellationToken)
    {
        if (Links.Pipeline(url) is not { } pipeline)
        {
            return "not a GitHub workflow or Azure Pipelines definition link, so Relay did not read it";
        }

        try
        {
            return "latest run " + await Pipelines.LatestRunAsync(context.Commands, pipeline, context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            return $"could not read its latest run ({Prompts.FirstLine(ex.Message)})";
        }
    }

    /// <summary>A worktree whose commit is pushed and that has no local changes is no longer needed; its branch stays. A target waiting for answers keeps it.</summary>
    private static async Task RemovePublishedWorktreesAsync(StageContext context)
    {
        var git = new GitOps(context.Commands, context.LogsDirectory);
        foreach (var record in context.State.Targets.Where(t => t.Source is not null && t.Checkout is not null && !context.Held(t.Id)))
        {
            if (context.Outbound.Pushed(record.Id, record.HeadCommit)
                && await git.RemoveWorktreeAsync(record.Source!, record.Checkout!, record.Id).ConfigureAwait(false))
            {
                context.Log($"[wrapup] {record.Id}: worktree removed (branch {record.Branch} kept)");
            }
        }
    }
}
