using Relay.Core.Agents;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Keeps PRs green. An agent reads each published PR's CI checks (through its MCP server or read-only az and gh) and
/// reports them passed, pending or failed; while they are pending Relay asks again every 'poll_seconds'. Checks that
/// wait on people (reviewers, compliance) are reported, not waited for. A failure goes to a fix agent, and the fix
/// passes the checks and the code review gate before Relay pushes it, up to max_ci_cycles.
/// </summary>
public sealed class CiStage : IStage
{
    public string Id => "ci";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var git = new GitOps(context.Commands, context.LogsDirectory);
        var poll = TimeSpan.FromSeconds(context.Stage.Setting("poll_seconds", 300));
        var wait = TimeSpan.FromMinutes(context.Stage.Setting("wait_minutes", 120));
        var noChecksGrace = TimeSpan.FromMinutes(context.Stage.Setting("no_checks_minutes", 10));
        var maxCycles = context.Config.Limits.MaxCiCycles;
        var notes = new List<string>();
        var outcomes = new TargetOutcomes(context);
        foreach (var target in context.ActiveTargets())
        {
            var record = context.State.GetOrAddTarget(target.Id);
            if (record.Steps.GetValueOrDefault("publish") != StepStatus.Succeeded || record.PullRequest is null
                || record.Steps.GetValueOrDefault(Id) == StepStatus.Succeeded)
            {
                continue;
            }

            await outcomes.RunAsync(record, async () =>
            {
                var green = false;
                await VerifyStage.SyncAsync(context, git, target, record).ConfigureAwait(false);
                for (var cycle = 0; cycle <= maxCycles; cycle++)
                {
                    // A fix from the previous cycle, or from an interrupted run, is pushed only after it passes checks and review.
                    if (!context.AlreadyWritten($"push:{target.Id}:{record.HeadCommit}"))
                    {
                        if (!await CheckFixAsync(context, git, target, record, cancellationToken).ConfigureAwait(false))
                        {
                            return false;
                        }

                        await PublishStage.PublishTargetAsync(context, git, target, record, cancellationToken).ConfigureAwait(false);
                        await Task.Delay(poll, cancellationToken).ConfigureAwait(false); // let the host register the new commit's checks
                    }

                    var report = await WaitForCiAsync(context, target, record, poll, wait, noChecksGrace, cancellationToken).ConfigureAwait(false);
                    if (report?.Status != PullRequestStatus.CiFailed)
                    {
                        notes.Add(report is null ? $"{target.Id}: CI still pending after {wait.TotalMinutes:0} min" : $"{target.Id}: {report.Status}");
                        green = report?.Status is PullRequestStatus.CiPassed or PullRequestStatus.Merged;
                        break;
                    }

                    if (cycle == maxCycles)
                    {
                        return false;
                    }

                    context.Log($"[ci] {target.Id}: CI failed, fix cycle {cycle + 1}/{maxCycles}");
                    if (!await VerifyStage.FixAsync(context, git, target, record, $"ci-fix-{cycle + 1}",
                        "These pull request checks failed:\n" + report.Details, cancellationToken).ConfigureAwait(false))
                    {
                        return false;
                    }
                }

                if (green)
                {
                    record.Steps[Id] = StepStatus.Succeeded;
                    record.Status = StepStatus.Succeeded;
                    context.Save();
                }

                return green;
            }).ConfigureAwait(false);
        }

        var result = outcomes.Result("CI green", "CI not green for");
        return notes.Count == 0 ? result : result with { Summary = $"{result.Summary} ({string.Join("; ", notes)})" };
    }

    /// <summary>
    /// Has the CI agent read the PR until its CI is no longer pending, or the wait runs out (null). An agent that reports
    /// nothing counts as pending, so a host that cannot be reached is asked again at the next poll.
    /// </summary>
    private static async Task<PullRequestReport?> WaitForCiAsync(StageContext context, TargetDefinition target, TargetRecord record,
        TimeSpan poll, TimeSpan wait, TimeSpan noChecksGrace, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + wait;
        var pushedAt = context.State.Writes.LastOrDefault(w => w.Key == $"push:{target.Id}:{record.HeadCommit}")?.At ?? DateTimeOffset.UtcNow;
        while (true)
        {
            var result = await context.Agent.RunAsync(new AgentRequest
            {
                Label = $"ci:{target.Id}",
                Prompt = Prompts.Ci(context, target, record, DateTimeOffset.UtcNow - pushedAt, noChecksGrace),
                WorkingDirectory = context.RunDirectory,
                Tools = AgentTools.ReportPullRequest,
                Timeout = context.AgentTimeout,
                TranscriptFile = Path.Combine(context.LogsDirectory, $"agent-ci-{target.Id}.log"),
            }, cancellationToken).ConfigureAwait(false);
            context.RecordAgent(result, target.Id);
            if (result.PullRequest is { } report)
            {
                record.PullRequestState = $"{report.Status}: {Prompts.FirstLine(report.Details)}";
                context.Save();
                if (report.Status != PullRequestStatus.CiPending)
                {
                    return report;
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return null;
            }

            await Task.Delay(poll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A CI fix gets the same scrutiny as the original change before it is pushed: the checks, then the code review gate.</summary>
    private static async Task<bool> CheckFixAsync(StageContext context, GitOps git, TargetDefinition target,
        TargetRecord record, CancellationToken cancellationToken) =>
        await VerifyStage.VerifyTargetAsync(context, git, target, record, fixCycles: 1, cancellationToken).ConfigureAwait(false)
        && (await ReviewStage.ReviewOnceAsync(context, git, target, record, cancellationToken).ConfigureAwait(false)).Pass is true;
}
