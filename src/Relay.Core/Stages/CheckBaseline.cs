using System.Security.Cryptography;
using System.Text;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// The check sanity baseline: before a target is built, each of its checks runs once on the unchanged code and is
/// compared with what the planner declared (<see cref="Check.FailsBeforeWork"/>). A check that must pass but already
/// fails is broken, or fails for reasons the work must address; a check that should show the work is done but already
/// passes cannot show it. Either goes back to the planner. Failures on the unchanged code are also shown to every later
/// agent, so no fix agent chases one as its own. Found in the pilot: a lint check that failed on the base branch cost
/// several rounds before anyone saw it was not the change's doing.
/// </summary>
internal static class CheckBaseline
{
    /// <summary>
    /// Runs the target's checks on its base when they have not run on this base with these checks as declared, and
    /// returns the plan revision a mismatch needs, or null. A checkout still clean at its base is used as it is; once the
    /// target has work of its own (a revision changed its checks after it was built), the checks run in a temporary
    /// worktree at the base, so the work is never touched.
    /// </summary>
    public static async Task<string?> RunAsync(StageContext context, GitOps git, TargetDefinition target, TargetRecord record,
        CancellationToken cancellationToken)
    {
        var key = Key(record, target);
        if (record.Source is null || record.Checkout is null || record.BaseCommit is null || record.BaselineKey == key)
        {
            return null;
        }

        // The checkout itself, not run.json, decides whether it is at the base: an interrupted agent may have left
        // edits or commits there.
        var atBase = await git.HeadAsync(record.Checkout, target.Id).ConfigureAwait(false) == record.BaseCommit
            && await git.IsCleanAsync(record.Checkout, target.Id).ConfigureAwait(false);
        // Beside the checkout, so checks that reach sibling targets by relative path still find them; no target id contains a
        // '.' (PlanChecks), so this folder is never another target's checkout.
        var root = atBase ? record.Checkout : record.Checkout + ".base";
        if (!atBase)
        {
            await git.RemoveWorktreeForcedAsync(record.Source, root, target.Id).ConfigureAwait(false);
            await git.AddDetachedWorktreeAsync(record.Source, root, record.BaseCommit, target.Id).ConfigureAwait(false);
        }

        var failures = new Dictionary<string, string>(StringComparer.Ordinal);
        var mismatches = new List<string>();
        var proves = false;
        try
        {
            foreach (var check in target.Checks)
            {
                var cwd = check.WorkingDirectory is null ? root : Path.Combine(root, check.WorkingDirectory);
                var log = Path.Combine(context.LogsDirectory, $"check-{target.Id}-{check.Name}-base.log");
                bool passed;
                if (Directory.Exists(cwd))
                {
                    passed = (await context.Commands.RunShellAsync(check.Command, cwd, TimeSpan.FromMinutes(check.TimeoutMinutes), log, cancellationToken).ConfigureAwait(false)).Succeeded;
                }
                else
                {
                    // A folder the work creates: the check cannot run before the work, which is a failure, not an error.
                    await File.WriteAllTextAsync(log, $"{cwd} does not exist on the unchanged code, so the check cannot run there.\n", cancellationToken).ConfigureAwait(false);
                    passed = false;
                }

                // Only a check that should pass is labelled as failing before the work; one meant to fail is doing its job.
                if (!passed && !check.FailsBeforeWork)
                {
                    failures[check.Name] = log;
                }

                proves |= !passed && check.FailsBeforeWork;

                if (passed == check.FailsBeforeWork)
                {
                    mismatches.Add(check.FailsBeforeWork
                        ? $"'{check.Name}' passes before any work, so it cannot show the work is done (full output: {log})"
                        : $"'{check.Name}' already fails on the unchanged code (full output: {log})");
                }
            }
        }
        finally
        {
            // Whatever the checks wrote is check output, not part of any change.
            if (atBase)
            {
                await git.ResetToAsync(record.Checkout, record.BaseCommit, target.Id).ConfigureAwait(false);
            }
            else
            {
                await git.RemoveWorktreeForcedAsync(record.Source, root, target.Id).ConfigureAwait(false);
            }
        }

        lock (context.State)
        {
            record.BaselineKey = key;
            record.BaseFailures = failures;
            record.BaselineProves = proves;
        }

        context.Save();
        if (mismatches.Count == 0)
        {
            return null;
        }

        context.Log($"[{context.Stage.Id}] {target.Id}: {mismatches.Count} check(s) do not behave on the unchanged code as the plan declares");
        return $"Relay ran the checks of target '{target.Id}' on the unchanged code (base {record.BaseCommit[..8]}), and these do not behave as "
            + "the plan declares: " + string.Join("; ", mismatches) + ". For each, fix the check, correct what it declares (failsBeforeWork), "
            + "or plan the work that makes it pass, and say which in the plan.";
    }

    /// <summary>
    /// When the planner, told that none of a target's checks fails on the unchanged code, kept them, a person decides,
    /// once for this base and these checks: going on would let a target that did nothing pass verification. The answer
    /// goes to the planner (<see cref="Question.ChangesPlan"/>). Returns true when it asked.
    /// </summary>
    public static bool AskWhenUnproven(StageContext context, TargetDefinition target, TargetRecord record)
    {
        var key = Key(record, target);
        var decisionKey = $"baseline:{target.Id}:{key}";
        lock (context.State)
        {
            if (record.BaselineKey != key || record.BaselineProves || context.State.Decisions.Any(d => d.Key == decisionKey))
            {
                return false;
            }

            var proving = string.Join(", ", target.Checks.Where(c => c.FailsBeforeWork).Select(c => $"'{c.Name}'"));
            context.State.OpenQuestions.Add(new Question
            {
                Stage = context.Stage.Id,
                Target = target.Id,
                Key = decisionKey,
                Text = $"No check of '{target.Id}' shows the work is done: {proving} pass on the unchanged code, and the planner kept them "
                    + "after Relay told it. How should the plan prove the work?",
                Why = "Without a check that fails until the work is done, verification passes even if the target does nothing or the wrong thing.",
                Recommendation = "Add a check that fails until the work is done: a new or updated test, or a deterministic check of the acceptance criteria.",
                Options = ["Add a check that fails until the work is done", "Go on without one (for example, the work is already upstream)"],
                ChangesPlan = true,
            });
        }

        return true;
    }

    /// <summary>
    /// The base and the checks as declared: a new base or a revised check runs again; a plan that keeps a check as it was
    /// after being told goes on, so the baseline never loops.
    /// </summary>
    private static string Key(TargetRecord record, TargetDefinition target) =>
        record.BaseCommit + ":" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join("\n", target.Checks.Select(c => $"{c.Name}\u0000{c.WorkingDirectory}\u0000{c.Command}\u0000{c.FailsBeforeWork}")))))[..16];
}
