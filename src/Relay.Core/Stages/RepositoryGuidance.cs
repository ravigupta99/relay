using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// A repository's own guidance for coding agents: the files Copilot and other agents load (AGENTS.md, Copilot
/// instructions, instruction files, agent definitions) and its skills. Agents that work inside a checkout load these
/// themselves; clarify, plan and plan review work in the run folder, so Relay points them at it.
/// </summary>
internal static class RepositoryGuidance
{
    private const int MaxFiles = 40;
    private static readonly string Skills = Path.Combine(".github", "skills");

    /// <summary>Guidance files in <paramref name="checkout"/>, relative to it, with forward slashes.</summary>
    public static IReadOnlyList<string> Files(string checkout) =>
        [.. new[] { "AGENTS.md", "CLAUDE.md", Path.Combine(".github", "copilot-instructions.md") }
            .Where(f => File.Exists(Path.Combine(checkout, f)))
            .Concat(Find(checkout, Path.Combine(".github", "instructions"), "*.md"))
            .Concat(Find(checkout, Skills, "SKILL.md"))
            .Concat(Find(checkout, Path.Combine(".github", "agents"), "*.md"))
            .Take(MaxFiles)
            .Select(f => f.Replace('\\', '/'))];

    /// <summary>The skill folders of the provisioned, in-scope targets that have one.</summary>
    public static IReadOnlyList<string> SkillFolders(IEnumerable<TargetRecord> targets) =>
        [.. targets.Where(t => t.Status != StepStatus.Skipped).Select(t => t.Checkout).OfType<string>().Select(c => Path.Combine(c, Skills)).Where(Directory.Exists)];

    private static IEnumerable<string> Find(string root, string folder, string pattern) =>
        Directory.Exists(Path.Combine(root, folder))
            ? Directory.EnumerateFiles(Path.Combine(root, folder), pattern, SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(root, f)).Order(StringComparer.Ordinal)
            : [];
}
