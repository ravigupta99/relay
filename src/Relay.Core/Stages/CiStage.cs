using System.Text;
using System.Text.Json;
using Relay.Core.Connectors;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Keeps PRs green. Relay reads each published PR's CI checks itself (<see cref="CodeHost"/>) every 'poll_seconds'
/// until none is pending; checks that wait on people (reviewers, compliance) are reported, not waited for. Only when CI
/// fails does an agent run: Relay reads the failed steps and their logs itself (<see cref="Pipelines"/>), a fix agent
/// acts on them, and the fix passes the checks and the code review gate before Relay pushes it, up to max_ci_cycles.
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
            var host = CodeHost.For(target.Repo);
            if (record.Steps.GetValueOrDefault("publish") != StepStatus.Succeeded || record.PullRequest is null || host is null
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
                    if (!context.Outbound.Pushed(target.Id, record.HeadCommit))
                    {
                        if (!await CheckFixAsync(context, git, target, record, cancellationToken).ConfigureAwait(false))
                        {
                            return false;
                        }

                        await PublishStage.PublishTargetAsync(context, git, target, record, cancellationToken).ConfigureAwait(false);
                        await Task.Delay(poll, cancellationToken).ConfigureAwait(false); // let the host register the new commit's checks
                    }
                    else if (!context.Outbound.PullRequestUpdated(target.Id, record.HeadCommit!))
                    {
                        // Pushed, but the pull request's update about it was interrupted: publishing reconciles it.
                        await PublishStage.PublishTargetAsync(context, git, target, record, cancellationToken).ConfigureAwait(false);
                    }

                    var checks = await WaitForCiAsync(context, host, record, poll, wait, noChecksGrace, cancellationToken).ConfigureAwait(false);
                    if (checks is null || checks.Outcome != PullRequestOutcome.Open || checks.Failed.Count == 0)
                    {
                        notes.Add($"{target.Id}: " + (checks is null ? $"CI still pending after {wait.TotalMinutes:0} min"
                            : checks.Outcome != PullRequestOutcome.Open ? checks.Outcome.ToString().ToLowerInvariant()
                            : checks.Ci.Count == 0 ? $"no CI checks after {noChecksGrace.TotalMinutes:0} min" : "CI green"));
                        green = checks is { Outcome: not PullRequestOutcome.Closed };
                        break;
                    }

                    if (cycle == maxCycles)
                    {
                        return false;
                    }

                    context.Log($"[ci] {target.Id}: {checks.Failed.Count} failing check(s), fix cycle {cycle + 1}/{maxCycles}");
                    var details = await FailureDetailsAsync(context, target, record, checks.Failed, cycle + 1, cancellationToken).ConfigureAwait(false);
                    var before = record.HeadCommit;
                    if (!await VerifyStage.FixAsync(context, git, target, record, $"ci-fix-{cycle + 1}", details, cancellationToken, canAsk: false).ConfigureAwait(false))
                    {
                        return false;
                    }

                    if (record.HeadCommit == before)
                    {
                        AskWhetherWaitingOnPeople(context, record, checks.Failed, Path.Combine(context.LogsDirectory, $"agent-ci-fix-{cycle + 1}-{target.Id}.log"));
                    }
                }

                if (green)
                {
                    record.Steps[Id] = StepStatus.Succeeded;
                    record.Status = StepStatus.Succeeded;
                    record.Note = null;
                    context.Save();
                }

                return green;
            }).ConfigureAwait(false);
        }

        var result = outcomes.Result("CI green", "CI not green for");
        return notes.Count == 0 ? result : result with { Summary = $"{result.Summary} ({string.Join("; ", notes)})" };
    }

    /// <summary>
    /// Reads the PR until no CI check is pending, the PR is no longer open, or the wait runs out (null). Pending also
    /// covers a host that cannot be read, checks the host still shows for an earlier commit (it takes a moment to see a
    /// push), and "no CI checks yet": checks often appear minutes after a push, so a PR is only treated as having no CI
    /// once <paramref name="noChecksGrace"/> has passed without any.
    /// </summary>
    private static async Task<PullRequestChecks?> WaitForCiAsync(StageContext context, CodeHost host, TargetRecord record,
        TimeSpan poll, TimeSpan wait, TimeSpan noChecksGrace, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        while (true)
        {
            try
            {
                var checks = (await host.ReadAsync(context.Commands, record.PullRequest!, context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false))
                    .WithWaitingOnPeople(DecidedWaitingOnPeople(context, record));
                record.PullRequestState = checks.Summary();
                context.Save();
                var current = checks.HeadCommit is null || string.Equals(checks.HeadCommit, record.HeadCommit, StringComparison.OrdinalIgnoreCase);
                if (checks.Outcome != PullRequestOutcome.Open
                    || (current && !checks.Pending && (checks.Ci.Count > 0 || DateTimeOffset.UtcNow - started >= noChecksGrace)))
                {
                    return checks;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException)
            {
                context.Log($"[ci] {record.Id}: could not read the PR, will retry: {ex.Message}");
            }

            if (DateTimeOffset.UtcNow - started >= wait)
            {
                return null;
            }

            await Task.Delay(poll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What a fix agent needs to know about the failures: each failed check with its link, and the paths of the full
    /// logs Relay saved for it under logs/, never an excerpt. A check Relay cannot read (a third-party app, a host it
    /// cannot reach) is listed with its link, which the fix agent can read itself.
    /// </summary>
    private static async Task<string> FailureDetailsAsync(StageContext context, TargetDefinition target, TargetRecord record,
        IReadOnlyList<CheckResult> failed, int cycle, CancellationToken cancellationToken)
    {
        var text = new StringBuilder($"These pull request checks failed on {record.PullRequest} (commit {record.HeadCommit}):\n");
        foreach (var (check, n) in failed.Select((c, i) => (c, i + 1)))
        {
            text.AppendLine().AppendLine($"## {check.Name}: {check.Link ?? "(no link)"}");
            if (check.Link is null)
            {
                continue;
            }

            try
            {
                var stem = Path.Combine(context.LogsDirectory, $"ci-{target.Id}-{cycle}-{n}");
                text.AppendLine(await Pipelines.FailureAsync(context.Commands, check.Link, context.TempDirectory, stem, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException)
            {
                text.AppendLine($"Relay could not read this run ({Prompts.FirstLine(ex.Message)}); read it from the link.");
            }
        }

        return text.ToString();
    }

    private const string WaitsOnPeople = "waits on people";

    private static string PeopleKey(string targetId, string check) => $"ci-people:{targetId}:{check}";

    /// <summary>The checks a person said wait on people for this target's pull request (also applied when wrapup reads it).</summary>
    internal static HashSet<string> DecidedWaitingOnPeople(StageContext context, TargetRecord record)
    {
        lock (context.State)
        {
            return [.. context.State.Decisions
                .Where(d => d.Key is { } key && key.StartsWith(PeopleKey(record.Id, ""), StringComparison.Ordinal)
                    && d.Answer.Trim() is var answer
                    && (answer.StartsWith("wait", StringComparison.OrdinalIgnoreCase) || answer.StartsWith("yes", StringComparison.OrdinalIgnoreCase)))
                .Select(d => d.Key![PeopleKey(record.Id, "").Length..])];
        }
    }

    /// <summary>
    /// A check the fix agent changed nothing for may wait on people (a label, an approval, a sign-off), which no host
    /// marks apart from CI. Relay asks once per check; "waits on people" (or "yes") reports it as such from then on,
    /// anything else keeps it for the fix agents. The fix agent gets no question tool, so this is the one question about the check.
    /// </summary>
    private static void AskWhetherWaitingOnPeople(StageContext context, TargetRecord record, IReadOnlyList<CheckResult> failed, string transcript)
    {
        lock (context.State)
        {
            var asked = failed.DistinctBy(c => c.Name).Where(c => !context.State.Decisions.Any(d => d.Key == PeopleKey(record.Id, c.Name))).ToList();
            if (asked.Count == 0)
            {
                return;
            }

            context.State.OpenQuestions.AddRange(asked.Select(c => new Question
            {
                Stage = context.Stage.Id,
                Target = record.Id,
                Key = PeopleKey(record.Id, c.Name),
                Items = [c.Name],
                Text = $"CI check '{c.Name}' fails on {record.PullRequest} ({c.Link ?? "no link"}), and the fix agent changed nothing. "
                    + $"Answer '{WaitsOnPeople}' if it fails until someone acts (adds a label, approves, signs off), or 'fix it' to keep sending it to fix agents.",
                Why = "If it waits on people, Relay reports it as such and sends it to no more fix agents for this pull request; "
                    + $"otherwise fix agents try again. The fix agent's reasoning, in full: {transcript}",
                Recommendation = "fix it",
                Options = ["fix it", WaitsOnPeople],
            }));
        }

        context.Save();
        throw new AwaitingAnswersException($"[{context.Stage.Id}:{record.Id}] failing CI checks the fix agent left alone need a human decision.");
    }

    /// <summary>A CI fix gets the same scrutiny as the original change before it is pushed: the checks, then the code review gate.</summary>
    private static async Task<bool> CheckFixAsync(StageContext context, GitOps git, TargetDefinition target,
        TargetRecord record, CancellationToken cancellationToken) =>
        await VerifyStage.VerifyTargetAsync(context, git, target, record, fixCycles: 1, cancellationToken).ConfigureAwait(false)
        && (await ReviewStage.ReviewOnceAsync(context, git, target, record, cancellationToken).ConfigureAwait(false)).Pass is true;
}
