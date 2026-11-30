using System.Text;
using System.Text.RegularExpressions;
using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Runs each target's checks (plain commands, no agent) and the test guard (policies.test_guard: the change may not
/// disable, skip or delete tests). When either fails, an agent gets the failure to fix it, then everything runs again,
/// up to 'fix_cycles' times.
/// </summary>
public sealed class VerifyStage : IStage
{
    public string Id => "verify";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var fixCycles = context.Stage.Setting("fix_cycles", 2);
        var git = new GitOps(context.Commands, context.LogsDirectory);
        var outcomes = new TargetOutcomes(context);
        foreach (var (target, record) in context.PendingTargets(Id))
        {
            await outcomes.RunAsync(record, () => VerifyTargetAsync(context, git, target, record, fixCycles, cancellationToken)).ConfigureAwait(false);
        }

        return outcomes.Result("all checks passed", "checks failed for");
    }

    /// <summary>
    /// Runs the checks with a bounded fix loop and records the result on the target: Steps["verify"] and, on success,
    /// VerifiedCommit. Also used by the CI stage after a fix, so a failed re-check is never left marked as passed.
    /// </summary>
    internal static async Task<bool> VerifyTargetAsync(StageContext context, GitOps git, TargetDefinition target,
        TargetRecord record, int fixCycles, CancellationToken cancellationToken)
    {
        await SyncAsync(context, git, target, record).ConfigureAwait(false);
        for (var cycle = 0; ; cycle++)
        {
            var guard = await TestGuardAsync(context, git, record).ConfigureAwait(false);
            var failure = guard?.Message ?? await RunChecksAsync(context, target, record, cycle, cancellationToken).ConfigureAwait(false);
            // SyncAsync committed every change before the checks ran, so anything they left (results, coverage files)
            // is check output, not part of the change; removing it keeps HEAD the commit that was verified.
            await git.ResetToAsync(record.Checkout!, record.HeadCommit!, target.Id).ConfigureAwait(false);
            if (failure is null || cycle >= fixCycles)
            {
                if (guard is not null)
                {
                    AskAboutTestChanges(context, record, guard);
                }

                record.Steps["verify"] = failure is null ? StepStatus.Succeeded : StepStatus.Failed;
                record.VerifiedCommit = failure is null ? record.HeadCommit : null;
                if (failure is not null)
                {
                    record.Note = Prompts.FirstLine(failure);
                }

                context.Save();
                return failure is null;
            }

            context.Log($"[verify] {target.Id}: {Prompts.FirstLine(failure)}; fix cycle {cycle + 1}/{fixCycles}");
            if (!await FixAsync(context, git, target, record, $"fix-{cycle + 1}", failure, cancellationToken).ConfigureAwait(false))
            {
                record.Steps["verify"] = StepStatus.Failed;
                record.VerifiedCommit = null;
                context.Save();
                return false;
            }
        }
    }

    /// <summary>
    /// Makes run.json match the checkout: commits anything left uncommitted (for example by a fix agent in an
    /// interrupted run) and records the current HEAD, so checks, review and publish all refer to the same commit.
    /// </summary>
    internal static async Task SyncAsync(StageContext context, GitOps git, TargetDefinition target, TargetRecord record)
    {
        await git.CommitPendingAsync(record.Checkout!, target.Id, $"Relay: uncommitted changes for {target.Id}").ConfigureAwait(false);
        record.HeadCommit = await git.HeadAsync(record.Checkout!, target.Id).ConfigureAwait(false);
        context.Save();
    }

    /// <summary>
    /// Lets an agent fix a problem in the target checkout, then commits and records the new HEAD. Returns false when
    /// the fix undid the whole change (no net change left against BaseCommit): Relay discards such a fix, because
    /// reverting the work never fixes the work item. Throws <see cref="AwaitingAnswersException"/> when the agent asked
    /// questions (after committing its work so far).
    /// </summary>
    internal static async Task<bool> FixAsync(StageContext context, GitOps git, TargetDefinition target, TargetRecord record,
        string label, string problem, CancellationToken cancellationToken)
    {
        var before = record.HeadCommit!;
        var result = await context.Agent.RunAsync(new AgentRequest
        {
            Label = $"{label}:{target.Id}",
            Prompt = Prompts.Fix(context, target, problem),
            WorkingDirectory = record.Checkout!,
            AdditionalDirectories = [context.RunDirectory],
            ReadOnlyDirectories = [.. context.Dependencies(target).Select(d => d.Record.Checkout!)],
            Tools = AgentTools.AskQuestions | AgentTools.RecordAssumption | context.PlanProblemTool,
            Timeout = context.AgentTimeout,
            TranscriptFile = Path.Combine(context.LogsDirectory, $"agent-{label}-{target.Id}.log"),
        }, cancellationToken).ConfigureAwait(false);
        await git.CommitPendingAsync(record.Checkout!, target.Id, $"Relay: {label} for {target.Id}").ConfigureAwait(false);
        record.HeadCommit = await git.HeadAsync(record.Checkout!, target.Id).ConfigureAwait(false);
        var undone = record.HeadCommit != before && record.BaseCommit is not null
            && !await git.SameContentAsync(record.Checkout!, record.BaseCommit, before, target.Id).ConfigureAwait(false)
            && await git.SameContentAsync(record.Checkout!, record.BaseCommit, record.HeadCommit, target.Id).ConfigureAwait(false);
        if (undone)
        {
            await git.ResetToAsync(record.Checkout!, before, target.Id).ConfigureAwait(false);
            record.HeadCommit = before;
            record.Note = $"{label}: the fix agent undid the whole change; Relay discarded that fix";
            context.Log($"[{context.Stage.Id}] {target.Id}: {record.Note}");
        }

        context.Save();
        context.RecordAgent(result, target.Id);
        return !undone;
    }

    private const string Allow = "allow";

    /// <param name="Findings">Test changes no human has allowed yet.</param>
    /// <param name="Refused">A human already declined to allow all of them.</param>
    private sealed record GuardResult(string Message, IReadOnlyList<string> Findings, bool Refused);

    private static string GuardKey(string targetId) => $"test-guard:{targetId}";

    /// <summary>
    /// Null when the change since BaseCommit disables, skips or deletes no tests other than changes a human allowed;
    /// otherwise what it does.
    /// </summary>
    private static async Task<GuardResult?> TestGuardAsync(StageContext context, GitOps git, TargetRecord record)
    {
        var guard = context.Config.Policies.TestGuard;
        if (record.BaseCommit is null || record.HeadCommit is null || record.BaseCommit == record.HeadCommit
            || (guard.AddedLines.Count == 0 && guard.DeletedFiles.Count == 0))
        {
            return null;
        }

        var findings = new SortedSet<string>(StringComparer.Ordinal);
        if (guard.AddedLines.Count > 0)
        {
            var patterns = guard.AddedLines.Select(p => new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))).ToList();
            findings.UnionWith((await git.AddedLinesAsync(record.Checkout!, record.BaseCommit, record.HeadCommit, record.Id).ConfigureAwait(false))
                .Where(a => patterns.Any(p => p.IsMatch(a.Line)))
                .Select(a => $"- {a.File}: adds `{a.Line.Trim()}`"));
        }

        if (guard.DeletedFiles.Count > 0)
        {
            var patterns = guard.DeletedFiles.Select(p => new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))).ToList();
            findings.UnionWith((await git.DeletedFilesAsync(record.Checkout!, record.BaseCommit, record.HeadCommit, record.Id).ConfigureAwait(false))
                .Where(f => patterns.Any(p => p.IsMatch(f)))
                .Select(f => $"- deletes test file {f}"));
        }

        List<Decision> decisions;
        lock (context.State)
        {
            decisions = [.. context.State.Decisions.Where(d => d.Key == GuardKey(record.Id))];
        }

        var allowed = decisions.Where(IsAllowed).SelectMany(d => d.Items);
        var refused = decisions.Where(d => !IsAllowed(d)).SelectMany(d => d.Items).ToHashSet(StringComparer.Ordinal);
        findings.ExceptWith(allowed);
        if (findings.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder("Relay's test guard: this change disables, skips or deletes tests (policies.test_guard).\n")
            .AppendLine(string.Join("\n", findings.Take(20)))
            .Append("Restore the tests and fix the root cause instead. If the change truly requires this, say why in your final ")
            .Append("summary; Relay asks a human whether to allow it.");
        Directory.CreateDirectory(context.LogsDirectory);
        RunStore.Retry(() => File.WriteAllText(Path.Combine(context.LogsDirectory, $"check-{record.Id}-test-guard.log"), text.ToString()));
        return new GuardResult(text.ToString(), [.. findings], Refused: findings.All(refused.Contains));

        static bool IsAllowed(Decision d) => d.Answer.Trim().StartsWith(Allow, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// After the fix cycles, test changes the guard still flags go to a human, unless a human already declined all of
    /// them. Answering "allow" lets exactly the listed changes pass; any other answer keeps them failing.
    /// </summary>
    private static void AskAboutTestChanges(StageContext context, TargetRecord record, GuardResult guard)
    {
        if (guard.Refused)
        {
            return;
        }

        lock (context.State)
        {
            context.State.OpenQuestions.Add(new Question
            {
                Stage = context.Stage.Id,
                Target = record.Id,
                Key = GuardKey(record.Id),
                Items = [.. guard.Findings],
                Text = $"Relay's test guard: allow these test changes in '{record.Id}'?\n" + string.Join("\n", guard.Findings),
                Why = "The fix agent did not restore these tests. Allowing them publishes a change with tests disabled or removed.",
                Recommendation = "restore the tests",
                Options = ["restore the tests", $"{Allow} these test changes"],
            });
        }

        context.Save();
        throw new AwaitingAnswersException($"[{context.Stage.Id}:{record.Id}] test changes need a human decision.");
    }

    /// <summary>Returns null when every check passes, otherwise the tail of the first failure.</summary>
    private static async Task<string?> RunChecksAsync(StageContext context, TargetDefinition target, TargetRecord record,
        int cycle, CancellationToken cancellationToken)
    {
        foreach (var check in target.Checks)
        {
            var cwd = check.WorkingDirectory is null ? record.Checkout! : Path.Combine(record.Checkout!, check.WorkingDirectory);
            var log = Path.Combine(context.LogsDirectory, $"check-{target.Id}-{check.Name}-{cycle}.log");
            var result = await context.Commands.RunShellAsync(check.Command, cwd, TimeSpan.FromMinutes(check.TimeoutMinutes), log, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return $"Check '{check.Name}' (`{check.Command}`) exited {result.ExitCode}{(result.TimedOut ? " (timed out)" : "")}. Full output: {log}\nLast part of it:\n{Prompts.Tail(result.Output)}";
            }
        }

        return null;
    }
}
