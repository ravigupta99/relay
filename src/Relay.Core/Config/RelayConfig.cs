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

    /// <summary>Azure DevOps organization URL used to read work items, for example https://dev.azure.com/contoso.</summary>
    public string? AdoOrg { get; set; }

    /// <summary>
    /// Stage settings keyed by stage id. Stages always run in Relay's own order; a stage runs only when it is listed
    /// here and enabled.
    /// </summary>
    public Dictionary<string, StageDefinition> Stages { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Policies Policies { get; set; } = new();
    public Limits Limits { get; set; } = new();
    public AgentSettings Agent { get; set; } = new();

    /// <summary>Task types keyed by name. "default" lets the planning agent choose repositories itself.</summary>
    public Dictionary<string, Profile> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class StageDefinition
{
    [YamlIgnore]
    public string Id { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>Human gate: the stage only runs after an approval for the current commits.</summary>
    public bool Approval { get; set; }

    /// <summary>Stage settings such as fix cycles.</summary>
    public Dictionary<string, string> With { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int Setting(string key, int fallback) =>
        With.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) ? parsed : fallback;
}

public sealed class Policies
{
    /// <summary>DraftOnly writes messages for people (the status update) into the report; Off writes none.</summary>
    public OutboundMessages OutboundMessages { get; set; } = OutboundMessages.DraftOnly;

    /// <summary>Branch globs Relay may push to. Agents never push; only Relay does, after verification and approval.</summary>
    public List<string> PushAllow { get; set; } = [];

    /// <summary>Regex patterns for shell commands agents may never run.</summary>
    public List<string> DeniedCommands { get; set; } = [];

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
}

public sealed class AgentSettings
{
    /// <summary>Model id; empty uses the Copilot default.</summary>
    public string? Model { get; set; }

    /// <summary>
    /// Rules about this machine or organisation every agent must follow, whatever the task: for example which package
    /// feeds to use and how to tell a blocked registry from a code failure. Task rules belong in the profile's targets.
    /// </summary>
    public string? Instructions { get; set; }

    /// <summary>Copilot CLI plugins (process-skill packs) that 'relay init' installs into Relay's profile and keeps updated.</summary>
    public List<PluginSource> Plugins { get; set; } = [];

    /// <summary>URLs of single SKILL.md files that 'relay init' adds to Relay's profile and refreshes on every run of init.</summary>
    public List<string> Skills { get; set; } = [];
}

public sealed class PluginSource
{
    public string Marketplace { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>A task type: which work items it matches and which repositories (targets) it works on.</summary>
public sealed class Profile
{
    [YamlIgnore]
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary>What the task requires and the references that govern it; every agent of every target gets it.</summary>
    public string? Instructions { get; set; }
    public ProfileMatch Match { get; set; } = new();

    /// <summary>Empty means the planning agent proposes the targets.</summary>
    public List<TargetDefinition> Targets { get; set; } = [];
}

public sealed class ProfileMatch
{
    public List<string> WorkItemTypes { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public List<string> TitleKeywords { get; set; } = [];
}

public sealed class TargetDefinition
{
    public string Id { get; set; } = "";

    /// <summary>Clone URL.</summary>
    public string Repo { get; set; } = "";

    /// <summary>Work branch; defaults to relay/{run}/{target}, created from <see cref="BaseBranch"/> when missing.</summary>
    public string? Branch { get; set; }
    public string? BaseBranch { get; set; }

    /// <summary>Existing pull request (number or URL) to continue instead of opening a new one.</summary>
    public string? PullRequest { get; set; }

    /// <summary>Target ids this one waits for; "name@condition" marks an external condition (the target is held).</summary>
    public List<string> DependsOn { get; set; } = [];

    /// <summary>Commands that must exit 0 in the checkout before the work can be published.</summary>
    public List<Check> Checks { get; set; } = [];

    public string? Instructions { get; set; }

    /// <summary>Build, YAML or classic release pipelines whose latest run Relay reports for this target (by name).</summary>
    public List<string> Pipelines { get; set; } = [];

    /// <summary>Stretch targets are planned and reported but not worked in this run.</summary>
    public bool Stretch { get; set; }
}

public sealed class Check
{
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";

    /// <summary>Relative to the checkout.</summary>
    public string? WorkingDirectory { get; set; }
    public int TimeoutMinutes { get; set; } = 30;
}
