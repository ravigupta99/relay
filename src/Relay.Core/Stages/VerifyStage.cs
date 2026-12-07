using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Security.Utilities;
using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Runs each target's checks (plain commands, no agent) and the change guards: code that reads the diff for what no
/// agent may decide alone (tests disabled or deleted, files outside the target's planned paths, package-manager files
/// the plan does not name, secrets). When either fails, an agent gets the failure to fix it, then everything runs again,
/// up to 'fix_cycles' times; guard findings the fix keeps go to a human.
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
        string? lastFix = null;
        for (var cycle = 0; ; cycle++)
        {
            var guard = await GuardsAsync(context, git, target, record).ConfigureAwait(false);
            var failure = guard?.Message ?? await RunChecksAsync(context, target, record, cycle, cancellationToken).ConfigureAwait(false);
            // SyncAsync committed every change before the checks ran, so anything they left (results, coverage files)
            // is check output, not part of the change; removing it keeps HEAD the commit that was verified.
            await git.ResetToAsync(record.Checkout!, record.HeadCommit!, target.Id).ConfigureAwait(false);
            if (failure is null || cycle >= fixCycles)
            {
                if (guard is not null)
                {
                    AskAboutGuardFindings(context, record, guard, lastFix);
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
            // Guard findings are Relay's to put to a human, with exactly the findings as the items an answer allows; a fix
            // agent asking its own question would get an answer the guard cannot apply, so it explains instead.
            lastFix = Path.Combine(context.LogsDirectory, $"agent-fix-{cycle + 1}-{target.Id}.log");
            if (!await FixAsync(context, git, target, record, $"fix-{cycle + 1}", failure, cancellationToken, canAsk: guard is null).ConfigureAwait(false))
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
    /// reverting the work never does the task. Throws <see cref="AwaitingAnswersException"/> when the agent asked
    /// questions (after committing its work so far).
    /// </summary>
    internal static async Task<bool> FixAsync(StageContext context, GitOps git, TargetDefinition target, TargetRecord record,
        string label, string problem, CancellationToken cancellationToken, bool canAsk = true)
    {
        var before = record.HeadCommit!;
        var result = await context.Agent.RunAsync(new AgentRequest
        {
            Label = $"{label}:{target.Id}",
            Prompt = Prompts.Fix(context, target, problem, canAsk),
            WorkingDirectory = record.Checkout!,
            AdditionalDirectories = [context.RunDirectory],
            ReadOnlyDirectories = [.. context.Dependencies(target).Select(d => d.Record.Checkout!)],
            Tools = (canAsk ? AgentTools.AskQuestions : AgentTools.None) | AgentTools.RecordAssumption | context.PlanProblemTool,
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

    /// <summary>Microsoft's own secret detections (the scanner behind GitHub and Azure DevOps secret masking); thread-safe.</summary>
    private static readonly SecretMasker Secrets = new(WellKnownRegexPatterns.PreciselyClassifiedSecurityKeys);

    /// <param name="Findings">Guard findings no human has allowed yet.</param>
    /// <param name="Refused">A human already declined to allow all of them.</param>
    private sealed record GuardResult(string Message, IReadOnlyList<string> Findings, bool Refused);

    private static string GuardKey(string targetId) => $"guard:{targetId}";

    /// <summary>
    /// Null when the change since BaseCommit passes every guard, apart from findings a human allowed; otherwise what it
    /// does. Only the run's own changes count (<see cref="GitOps"/>: first-parent, net), so upstream code a merge brings
    /// in never trips a guard.
    /// </summary>
    private static async Task<GuardResult?> GuardsAsync(StageContext context, GitOps git, TargetDefinition target, TargetRecord record)
    {
        if (record.BaseCommit is null || record.HeadCommit is null || record.BaseCommit == record.HeadCommit)
        {
            return null;
        }

        var policies = context.Config.Policies;
        var added = await git.AddedLinesAsync(record.Checkout!, record.BaseCommit, record.HeadCommit, record.Id).ConfigureAwait(false);
        var changed = await git.ChangedOwnFilesAsync(record.Checkout!, record.BaseCommit, record.HeadCommit, record.Id).ConfigureAwait(false);
        var findings = new SortedSet<string>(StringComparer.Ordinal);

        // Tests: the change may not disable, skip or delete them (policies.test_guard).
        var skips = Patterns(policies.TestGuard.AddedLines);
        findings.UnionWith(added.Where(a => skips.Any(p => p.IsMatch(a.Line))).Select(a => $"- {a.File}: adds `{a.Line.Trim()}`"));
        var testFiles = Patterns(policies.TestGuard.DeletedFiles);
        findings.UnionWith((await git.DeletedFilesAsync(record.Checkout!, record.BaseCommit, record.HeadCommit, record.Id).ConfigureAwait(false))
            .Where(f => testFiles.Any(p => p.IsMatch(f)))
            .Select(f => $"- deletes test file {f}"));

        // Scope: every changed file lies within the paths the planner gave the target and the plan review gate passed.
        findings.UnionWith(changed.Where(f => !target.Paths.Any(g => PathGlob.Matches(g, f)))
            .Select(f => $"- changes {f}, outside the target's paths ({string.Join(", ", target.Paths)})"));

        // Package-manager files (lockfiles, feed and SDK configuration) change only where the plan names them exactly, so
        // an agent cannot fix a failing restore by switching a feed or pinning a different package.
        var protectedFiles = Patterns(policies.ProtectedFiles);
        findings.UnionWith(changed.Where(f => protectedFiles.Any(p => p.IsMatch(f)) && !target.Paths.Any(p => string.Equals(PathGlob.Normalize(p), f, StringComparison.OrdinalIgnoreCase)))
            .Select(f => $"- changes package-manager file {f}, which the plan does not name"));

        // Secrets: named by kind only, so the value never reaches a log, a prompt or the report.
        findings.UnionWith(added.SelectMany(a => Secrets.DetectSecrets(a.Line).Select(d => $"- {a.File}: adds what looks like a secret ({d.Name}, {d.Id})")));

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

        var text = new StringBuilder("Relay's change guards found problems with this change:\n")
            .AppendLine(string.Join("\n", findings))
            .Append("Fix the cause instead: restore disabled or deleted tests, undo changes outside the target's paths and to ")
            .Append("package-manager files the plan does not name, and remove secrets. If the change truly requires one of these, ")
            .Append("say why in your final summary; Relay asks a human whether to allow it. If the work needs files outside the ")
            .Append($"target's paths, the plan is wrong: call {RelayToolbox.ReportPlanProblemName}.");
        Directory.CreateDirectory(context.LogsDirectory);
        RunStore.Retry(() => File.WriteAllText(Path.Combine(context.LogsDirectory, $"check-{record.Id}-guards.log"), text.ToString()));
        return new GuardResult(text.ToString(), [.. findings], Refused: findings.All(refused.Contains));

        static bool IsAllowed(Decision d) => d.Answer.Trim().StartsWith(Allow, StringComparison.OrdinalIgnoreCase);

        static List<Regex> Patterns(IEnumerable<string> patterns) =>
            [.. patterns.Select(p => new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))];
    }

    /// <summary>
    /// After the fix cycles, guard findings the fix kept go to a human, unless a human already declined all of them.
    /// Answering "allow" lets exactly the listed findings pass; any other answer keeps them failing.
    /// </summary>
    private static void AskAboutGuardFindings(StageContext context, TargetRecord record, GuardResult guard, string? lastFix)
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
                Text = $"Relay's change guards: allow these changes in '{record.Id}'?\n" + string.Join("\n", guard.Findings),
                Why = "The fix agent kept them. Allowing them publishes a change with them in it."
                    + (lastFix is null ? "" : $" The fix agent's reasoning, in full: {lastFix}"),
                Recommendation = "fix them",
                Options = ["fix them", $"{Allow} these changes"],
            });
        }

        context.Save();
        throw new AwaitingAnswersException($"[{context.Stage.Id}:{record.Id}] guard findings need a human decision.");
    }

    /// <summary>Returns null when every check passes, otherwise the first failure and the path of its full output.</summary>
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
                // The whole output, by path: an excerpt drops the line that explains the failure.
                return $"Check '{check.Name}' (`{check.Command}`) exited {result.ExitCode}{(result.TimedOut ? " (timed out)" : "")}. Read its full output: {log}";
            }
        }

        return null;
    }
}
