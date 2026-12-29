using YamlDotNet.Serialization;

namespace Relay.Core.Config;

/// <summary>
/// Everything Relay needs, read from two YAML files: the built-in defaults shipped with Relay
/// (<c>config/defaults.yaml</c>) and the developer's <c>relay.yaml</c>, which overrides any key it sets.
/// </summary>
public sealed class RelayConfig
{
    /// <summary>Where repositories are cloned and worked on (local disk, not synced).</summary>
    public string Workspace { get; set; } = "";

    /// <summary>Where run folders (run.json, report.md, plan.md, logs) are written.</summary>
    public string Artifacts { get; set; } = "";

    /// <summary>Relay's own Copilot config directory, so agents never touch the developer's normal profile.</summary>
    public string? CopilotHome { get; set; }

    /// <summary>
    /// Stage settings keyed by stage id. Stages always run in Relay's own order; a stage runs only when it is listed
    /// here and enabled.
    /// </summary>
    public Dictionary<string, StageDefinition> Stages { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Policies Policies { get; set; } = new();
    public Limits Limits { get; set; } = new();
    public AgentSettings Agent { get; set; } = new();
}

public sealed class StageDefinition
{
    [YamlIgnore]
    public string Id { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>Stage settings such as fix cycles.</summary>
    public Dictionary<string, string> With { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int Setting(string key, int fallback) =>
        With.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) ? parsed : fallback;
}

public sealed class Policies
{
    /// <summary>DraftOnly writes messages for people (the status update) into the report; Off writes none.</summary>
    public OutboundMessages OutboundMessages { get; set; } = OutboundMessages.DraftOnly;

    /// <summary>Branch globs Relay may push to. Agents never push; only Relay does, after the checks and review pass.</summary>
    public List<string> PushAllow { get; set; } = [];

    /// <summary>
    /// Regex patterns for shell commands agents may never run, on top of the rules built into Relay (agents never push,
    /// change a code host or tracker, or message people).
    /// </summary>
    public List<string> DeniedCommands { get; set; } = [];

    /// <summary>
    /// Regexes for paths of package-manager files (lockfiles, feed and SDK configuration). A change to one fails
    /// verification unless the target's planned paths name that file exactly.
    /// </summary>
    public List<string> ProtectedFiles { get; set; } = [];

    /// <summary>Changes that disable or delete tests fail verification like a failing check.</summary>
    public TestGuard TestGuard { get; set; } = new();
}

public sealed class TestGuard
{
    /// <summary>Regexes for added lines that disable or skip a test (for example <c>[Ignore]</c> or <c>@pytest.mark.skip</c>).</summary>
    public List<string> AddedLines { get; set; } = [];

    /// <summary>Regexes for paths of test files that may not be deleted.</summary>
    public List<string> DeletedFiles { get; set; } = [];
}

public enum OutboundMessages
{
    Off,
    DraftOnly,
}

public sealed class Limits
{
    public int MaxParallelTargets { get; set; } = 2;
    public int AgentTimeoutMinutes { get; set; } = 60;
    public int MaxCiCycles { get; set; } = 3;

    /// <summary>Agent time a run may spend across all its invocations (time waiting on people does not count).</summary>
    public double MaxAgentMinutes { get; set; } = 480;

    /// <summary>Optional cost budget, in the unit the agent runner reports (the Copilot runner: ai_credits).</summary>
    public CostBudget? MaxCost { get; set; }
}

public sealed class CostBudget
{
    public double Amount { get; set; }
    public string Unit { get; set; } = "";
}

public sealed class AgentSettings
{
    /// <summary>Model id; empty uses the Copilot default.</summary>
    public string? Model { get; set; }

    /// <summary>
    /// Rules about this machine or organisation every agent must follow, whatever the task: for example which package
    /// feeds to use and how to tell a blocked registry from a code failure. Task rules belong in the task file.
    /// </summary>
    public string? Instructions { get; set; }

    /// <summary>Copilot CLI plugins (process-skill packs) that 'relay init' installs into Relay's profile and keeps updated.</summary>
    public List<PluginSource> Plugins { get; set; } = [];

    /// <summary>URLs of single SKILL.md files that 'relay init' adds to Relay's profile and refreshes on every run of init.</summary>
    public List<string> Skills { get; set; } = [];

    /// <summary>
    /// MCP servers every agent session gets, keyed by name, for reading work items, pull requests, pipelines and
    /// documentation. Agents only read: tools that may change external state are denied.
    /// </summary>
    public Dictionary<string, McpServer> McpServers { get; set; } = [];
}

/// <summary>An MCP server: a local process (<see cref="Command"/> and <see cref="Args"/>) or a remote endpoint (<see cref="Url"/>).</summary>
public sealed class McpServer
{
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    public string? Url { get; set; }

    /// <summary>
    /// Every tool of this server only reads, so agents may call it. Set it for servers whose tools do not declare
    /// themselves read-only (some internal documentation servers); otherwise agents may call only the tools that do.
    /// </summary>
    public bool ReadOnly { get; set; }
}

public sealed class PluginSource
{
    public string Marketplace { get; set; } = "";
    public string Name { get; set; } = "";
}
