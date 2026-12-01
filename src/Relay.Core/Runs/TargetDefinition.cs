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
}

public sealed class Check
{
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";

    /// <summary>Relative to the checkout.</summary>
    public string? WorkingDirectory { get; set; }
    public int TimeoutMinutes { get; set; } = 30;
}
