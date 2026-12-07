using System.Text.Json.Serialization;

namespace Relay.Core.Runs;

/// <summary>
/// A repository the planner chose for the task (relay_propose_targets). Relay works it in its own worktree on the
/// branch relay/{run}/{target}.
/// </summary>
public sealed class TargetDefinition
{
    public string Id { get; set; } = "";

    /// <summary>Clone URL.</summary>
    public string Repo { get; set; } = "";

    /// <summary>Branch the work branch starts from; the repository's default branch when empty.</summary>
    public string? BaseBranch { get; set; }

    /// <summary>Target ids that must be done first.</summary>
    public List<string> DependsOn { get; set; } = [];

    /// <summary>Commands that must exit 0 in the checkout before the work can be published.</summary>
    public List<Check> Checks { get; set; } = [];

    /// <summary>What the agent working this target must do.</summary>
    public string? Instructions { get; set; }

    /// <summary>
    /// How the repository takes contributions, as its own documentation says: a branch in the repository itself, or a
    /// branch in the developer's fork. Relay still pushes to a fork when the developer cannot push to the repository.
    /// </summary>
    public Contribution Contribution { get; set; } = Contribution.Branch;

    /// <summary>
    /// The file in the checkout that states <see cref="Contribution"/> (CONTRIBUTING.md, for example), or "none" when the
    /// repository documents no contribution model. Relay checks the file exists, so the choice is grounded in the repository.
    /// </summary>
    public string? ContributionSource { get; set; }

    /// <summary>False when the task asks for the branch only: Relay pushes and opens no pull request.</summary>
    public bool PullRequest { get; set; } = true;

    /// <summary>
    /// Where the change may touch files: globs relative to the checkout (<c>sdk/advisor/**</c>, <c>eng/x.json</c>).
    /// Verification fails when the change touches a file outside them (docs/DESIGN.md, "Change guards").
    /// </summary>
    public List<string> Paths { get; set; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter<Contribution>))]
public enum Contribution
{
    /// <summary>A branch in the repository itself.</summary>
    Branch,

    /// <summary>A branch in the developer's fork, with the pull request opened against the repository.</summary>
    Fork,
}

public sealed class Check
{
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";

    /// <summary>Relative to the checkout.</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>
    /// True for a check that shows the work is done, so it fails before the work (a new test, a check for the changed
    /// line); false for one that must pass before and after (build, existing tests, lint). Relay runs every check on the
    /// unchanged code and sends the plan back when a check does not behave as declared (CheckBaseline).
    /// </summary>
    public bool FailsBeforeWork { get; set; }
    public int TimeoutMinutes { get; set; } = 30;
}
