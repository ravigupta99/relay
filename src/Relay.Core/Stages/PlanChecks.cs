using System.Text.RegularExpressions;
using Relay.Core.Agents;
using Relay.Core.Connectors;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Checks the planner's proposed targets in code before Relay acts on them: what can be checked as a fact is never left
/// to the plan reviewer's reading. Problems go back to the planner to correct (<see cref="PlanStage"/>), so a wrong
/// repository URL or base branch costs one planner turn instead of a failed clone, and a contribution model is always
/// grounded in a file the repository has.
/// </summary>
internal static partial class PlanChecks
{
    /// <summary>Checks that need only the proposal and the remote: complete fields, and every repository and base branch reachable.</summary>
    public static async Task<List<string>> ProposalAsync(StageContext context, IReadOnlyList<TargetDefinition> targets, CancellationToken cancellationToken)
    {
        var problems = Fields(targets);
        var reachable = await Task.WhenAll(targets.Select(t => RemoteProblemAsync(context, t, cancellationToken))).ConfigureAwait(false);
        problems.AddRange(reachable.OfType<string>());
        return problems;
    }

    /// <summary>
    /// Checks on the proposal alone, with no clone or network. The engine also runs them on the recorded plan at the
    /// start of every 'relay run', so a plan accepted before Relay gained a check is held to it before anything ships.
    /// </summary>
    public static List<string> Fields(IReadOnlyList<TargetDefinition> targets)
    {
        var problems = new List<string>();
        var ids = targets.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var duplicates = targets.GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        problems.AddRange(duplicates.Select(id => $"{id}: two targets have this id; give each its own."));
        foreach (var target in targets)
        {
            if (!TargetId().IsMatch(target.Id))
            {
                problems.Add($"{target.Id}: use only letters, digits, '-' and '_' in a target id; it names the target's branch and folder.");
            }

            if (target.Checks.Count == 0)
            {
                problems.Add($"{target.Id}: give at least one check: the repository's build and the tests the change affects.");
            }
            else if (!target.Checks.Any(c => c.FailsBeforeWork))
            {
                // Checks that pass before the work only show nothing broke; without one that fails until the work is
                // done, a target that did nothing, or did the wrong thing, still passes verification.
                problems.Add($"{target.Id}: give at least one check that proves the work is done: one that fails on the unchanged code "
                    + "and passes only once the change is in (failsBeforeWork: true), such as a new or updated test, or a deterministic check of "
                    + "the acceptance criteria (a version, an api-version, a line added or removed). Relay runs it on the unchanged code to confirm it fails there.");
            }

            if (target.Paths.Count == 0)
            {
                problems.Add($"{target.Id}: give the paths the change may touch (globs relative to the checkout, for example 'sdk/advisor/**').");
            }

            if (string.IsNullOrWhiteSpace(target.ContributionSource))
            {
                problems.Add($"{target.Id}: give contributionSource: the file that states how the repository takes contributions, or 'none'.");
            }

            if (target.DependsOn.FirstOrDefault(d => !ids.Contains(d)) is { } unknown)
            {
                problems.Add($"{target.Id}: depends on '{unknown}', which is not a target.");
            }

            if (target.Contribution == Contribution.Fork && CodeHost.For(target.Repo) is not CodeHost.GitHub)
            {
                problems.Add($"{target.Id}: Relay forks only on GitHub. Propose Branch if the repository's documentation allows a branch in the "
                    + $"repository itself; otherwise ask the developer with {RelayToolbox.AskQuestionsName} how to contribute to it.");
            }
        }

        // Ordering needs unique ids; a cycle is reported once they are.
        try
        {
            if (duplicates.Count == 0)
            {
                StageContext.TopologicalOrder(targets);
            }
        }
        catch (InvalidOperationException ex)
        {
            problems.Add(ex.Message + " Targets cannot depend on each other in a cycle.");
        }

        return problems;
    }

    /// <summary>
    /// The repository answers and has the base branch (or a default branch). Credential prompts are off, so a repository
    /// the developer cannot read fails here instead of waiting for input nobody gives.
    /// </summary>
    private static async Task<string?> RemoteProblemAsync(StageContext context, TargetDefinition target, CancellationToken cancellationToken)
    {
        var reference = target.BaseBranch is null ? "HEAD" : $"refs/heads/{target.BaseBranch}";
        var result = await context.Commands.RunAsync("git", ["ls-remote", "--exit-code", target.Repo, reference], context.TempDirectory, TimeSpan.FromMinutes(2),
            Path.Combine(context.LogsDirectory, $"git-lsremote-{target.Id}.log"), new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" },
            cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? null
            // ls-remote exits 2 when the repository answers but has no such ref.
            : result.ExitCode == 2 ? $"{target.Id}: {target.Repo} has no branch '{target.BaseBranch}'."
            : $"{target.Id}: cannot read {target.Repo} ({Prompts.FirstLine(result.Output)}). Check the clone URL.";
    }

    /// <summary>Contribution documentation the repository may have, where the code hosts and common conventions put it.</summary>
    private static readonly string[] ContributingFolders = ["", ".github", "docs"];

    /// <summary>Checks against the clones: the file the contribution model cites exists, and "none" only when the repository has no CONTRIBUTING file.</summary>
    public static List<string> InCheckouts(StageContext context, IReadOnlyList<TargetDefinition> targets)
    {
        var problems = new List<string>();
        foreach (var target in targets)
        {
            var checkout = context.State.Targets.FirstOrDefault(r => string.Equals(r.Id, target.Id, StringComparison.OrdinalIgnoreCase))?.Checkout;
            var source = target.ContributionSource is null ? null : PathGlob.Normalize(target.ContributionSource);
            if (checkout is null || !Directory.Exists(checkout) || string.IsNullOrEmpty(source))
            {
                continue;
            }

            if (string.Equals(source, "none", StringComparison.OrdinalIgnoreCase))
            {
                var contributing = ContributingFolders.Select(f => Path.Combine(checkout, f)).Where(Directory.Exists)
                    .SelectMany(f => Directory.EnumerateFiles(f, "CONTRIBUTING*"))
                    .Select(f => Path.GetRelativePath(checkout, f).Replace('\\', '/'))
                    .FirstOrDefault();
                if (contributing is not null)
                {
                    problems.Add($"{target.Id}: contributionSource is 'none', but the repository has {contributing}. Read it and set contribution from it.");
                }
            }
            else if (source.Split('/').Contains("..") || !File.Exists(Path.Combine(checkout, source)))
            {
                problems.Add($"{target.Id}: contributionSource '{source}' is not a file in the checkout ({checkout}).");
            }
        }

        return problems;
    }

    /// <summary>A target id names its branch and its folder; CheckBaseline relies on no id containing a '.'.</summary>
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]*$")]
    private static partial Regex TargetId();
}
