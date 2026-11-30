using System.Text;
using Relay.Core.Config;
using Relay.Core.Connectors;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Keeps PRs green on ADO and GitHub. Reads PR checks through the connector and waits for the CI ones (builds and
/// tests); governance checks that wait on people (reviewers, compliance) are reported, not waited for. When CI
/// fails, the connector fetches the failed steps and logs, a fix agent gets them, and the fix is re-checked,
/// reviewed and pushed only after a new approval, up to max_ci_cycles.
/// </summary>
public sealed class CiStage : IStage
{
    public string Id => "ci";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var git = new GitOps(context.Commands, context.LogsDirectory);
        var poll = TimeSpan.FromSeconds(context.Stage.Setting("poll_seconds", 60));
        var wait = TimeSpan.FromMinutes(context.Stage.Setting("wait_minutes", 120));
        var noChecksGrace = TimeSpan.FromMinutes(context.Stage.Setting("no_checks_minutes", 10));
        var maxCycles = context.Config.Limits.MaxCiCycles;
        var notes = new List<string>();
        var outcomes = new TargetOutcomes(context);
        foreach (var target in context.ActiveTargets())
        {
            var record = context.State.GetOrAddTarget(target.Id);
            var connector = context.ConnectorFor(target);
            if (record.Steps.GetValueOrDefault("publish") != StepStatus.Succeeded || record.PullRequest is null
                || record.Steps.GetValueOrDefault(Id) == StepStatus.Succeeded || connector is null)
            {
                continue;
            }

            StageResult? pause = null;
            await outcomes.RunAsync(record, async () =>
            {
                var repo = RepoRef.Parse(target.Repo);
                var green = false;
                await VerifyStage.SyncAsync(context, git, target, record).ConfigureAwait(false);
                for (var cycle = 0; cycle <= maxCycles; cycle++)
                {
                    // A fix from the previous cycle, or from an interrupted run, is pushed only after checks, review and a new approval.
                    if (!context.AlreadyWritten($"push:{target.Id}:{record.HeadCommit}"))
                    {
                        if (!await CheckFixAsync(context, git, target, record, cancellationToken).ConfigureAwait(false))
                        {
                            return false;
                        }

                        if (!await context.ApproveAsync("publish", cancellationToken).ConfigureAwait(false))
                        {
                            pause = StageResult.WaitForApproval(
                                $"A CI fix for '{target.Id}' passed checks and review and is committed locally ({record.HeadCommit![..8]}). Run again to approve pushing it, or pass --approve publish.");
                            return true; // not a failure: the whole stage pauses for the approval
                        }

                        await PublishStage.PublishTargetAsync(context, git, target, record, cancellationToken).ConfigureAwait(false);
                        await Task.Delay(poll, cancellationToken).ConfigureAwait(false); // let the host register the new commit's checks
                    }

                    var outcome = await WaitForCiAsync(context, connector, repo, record, poll, wait, noChecksGrace, cancellationToken).ConfigureAwait(false);
                    if (outcome.Closed is not null)
                    {
                        notes.Add($"{target.Id}: PR {outcome.Closed}");
                        green = outcome.Closed == "merged";
                        break;
                    }

                    if (outcome.Failed.Count == 0)
                    {
                        notes.Add(outcome.NoChecks ? $"{target.Id}: no CI checks reported after {noChecksGrace.TotalMinutes:0} min"
                            : outcome.Completed ? $"{target.Id}: CI green" : $"{target.Id}: CI still pending after {wait.TotalMinutes:0} min");
                        if (outcome.WaitingOnPeople.Count > 0)
                        {
                            notes.Add($"{target.Id}: waiting on people: {string.Join(", ", outcome.WaitingOnPeople)}");
                        }

                        green = outcome.Completed;
                        break;
                    }

                    if (cycle == maxCycles)
                    {
                        return false;
                    }

                    context.Log($"[ci] {target.Id}: {outcome.Failed.Count} failing check(s), fix cycle {cycle + 1}/{maxCycles}");
                    var problem = new StringBuilder("These pull request checks failed:\n");
                    foreach (var check in outcome.Failed)
                    {
                        problem.AppendLine(await connector.GetFailureDetailsAsync(repo, check, cancellationToken).ConfigureAwait(false));
                    }

                    if (!await VerifyStage.FixAsync(context, git, target, record, $"ci-fix-{cycle + 1}", problem.ToString(), cancellationToken).ConfigureAwait(false))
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

            if (pause is not null)
            {
                return pause;
            }
        }

        var result = outcomes.Result("CI green", "CI not green for");
        return notes.Count == 0 ? result : result with { Summary = $"{result.Summary} ({string.Join("; ", notes)})" };
    }

    private sealed record CiOutcome(bool Completed, IReadOnlyList<PullRequestCheck> Failed, IReadOnlyList<string> WaitingOnPeople, string? Closed, bool NoChecks = false);

    /// <summary>
    /// Polls the PR until no CI check is pending, the PR is closed, or the wait runs out. A failed host call counts as
    /// pending, and so does "no CI checks yet": checks often appear minutes after a push, so a PR is only treated as
    /// having no CI once <paramref name="noChecksGrace"/> has passed without any.
    /// </summary>
    private static async Task<CiOutcome> WaitForCiAsync(StageContext context, IConnector connector, RepoRef repo, TargetRecord record,
        TimeSpan poll, TimeSpan wait, TimeSpan noChecksGrace, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var deadline = started + wait;
        while (true)
        {
            PullRequestStatus? pr = null;
            try
            {
                pr = await connector.GetPullRequestAsync(repo, record.PullRequest!, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                context.Log($"[ci] {record.Id}: could not read the PR, will retry: {ex.Message}");
            }

            if (pr is not null)
            {
                record.PullRequestState = pr.Summary();
                context.Save();
                var state = pr.State.Split(' ')[0];
                if (state is "completed" or "merged" or "abandoned" or "closed")
                {
                    return new CiOutcome(true, [], [], state is "completed" or "merged" ? "merged" : "closed without merging");
                }

                var ci = pr.Checks.Where(c => c.IsCi).ToList();
                var waitingOnPeople = pr.Checks.Where(c => !c.IsCi && c.State != CheckState.Passed).Select(c => c.Name).ToList();
                if (ci.Count == 0 && DateTimeOffset.UtcNow - started >= noChecksGrace)
                {
                    return new CiOutcome(true, [], waitingOnPeople, null, NoChecks: true);
                }

                if (ci.Count > 0 && ci.All(c => c.State != CheckState.Pending))
                {
                    return new CiOutcome(true, ci.Where(c => c.State == CheckState.Failed).ToList(), waitingOnPeople, null);
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return new CiOutcome(false, [], [], null);
            }

            await Task.Delay(poll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A CI fix gets the same scrutiny as the original change: checks, then the reviewer when review is configured.</summary>
    private static async Task<bool> CheckFixAsync(StageContext context, GitOps git, TargetDefinition target,
        TargetRecord record, CancellationToken cancellationToken) =>
        context.ReviewConfigured
            ? (await ReviewStage.ReviewTargetAsync(context, git, target, record, reviewCycles: 0, cancellationToken).ConfigureAwait(false)).Ok
            : await VerifyStage.VerifyTargetAsync(context, git, target, record, fixCycles: 1, cancellationToken).ConfigureAwait(false);
}
