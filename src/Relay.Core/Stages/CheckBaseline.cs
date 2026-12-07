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
    /// Runs the target's checks on its base when they have not run on this base with these commands, and returns the
    /// plan revision a new failure needs, or null. Only a target with no work of its own is at its base; for one that
    /// has commits the baseline it already has stands.
    /// </summary>
    public static async Task<string?> RunAsync(StageContext context, GitOps git, TargetDefinition target, TargetRecord record,
        CancellationToken cancellationToken)
    {
        var key = Key(record, target);
        if (record.Checkout is null || record.BaseCommit is null || record.BaselineKey == key)
        {
            return null;
        }

        // The checkout itself, not run.json, decides: an interrupted agent may have left edits or commits there that
        // the reset after the checks would destroy.
        if (await git.HeadAsync(record.Checkout, target.Id).ConfigureAwait(false) != record.BaseCommit
            || !await git.IsCleanAsync(record.Checkout, target.Id).ConfigureAwait(false))
        {
            return null;
        }

        var failures = new Dictionary<string, string>(StringComparer.Ordinal);
        var mismatches = new List<string>();
        foreach (var check in target.Checks)
        {
            var cwd = check.WorkingDirectory is null ? record.Checkout : Path.Combine(record.Checkout, check.WorkingDirectory);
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

            if (passed == check.FailsBeforeWork)
            {
                mismatches.Add(check.FailsBeforeWork
                    ? $"'{check.Name}' passes before any work, so it cannot show the work is done (full output: {log})"
                    : $"'{check.Name}' already fails on the unchanged code (full output: {log})");
            }
        }

        // Whatever the checks wrote is check output, not part of any change.
        await git.ResetToAsync(record.Checkout, record.BaseCommit, target.Id).ConfigureAwait(false);
        lock (context.State)
        {
            record.BaselineKey = key;
            record.BaseFailures = failures;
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
    /// The base and the checks as declared: a new base or a revised check runs again; a plan that keeps a check as it was
    /// after being told goes on, so the baseline never loops.
    /// </summary>
    private static string Key(TargetRecord record, TargetDefinition target) =>
        record.BaseCommit + ":" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join("\n", target.Checks.Select(c => $"{c.Name}\u0000{c.WorkingDirectory}\u0000{c.Command}\u0000{c.FailsBeforeWork}")))))[..16];
}
