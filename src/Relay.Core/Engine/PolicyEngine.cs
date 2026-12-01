using System.Text.Json;
using System.Text.RegularExpressions;
using Relay.Core.Config;

namespace Relay.Core.Engine;

public sealed record PolicyDecision(bool Allowed, string Reason)
{
    public static PolicyDecision Allow { get; } = new(true, "allowed");
    public static PolicyDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// The safety rules Relay enforces itself, independent of what agents are told. Shell commands are checked
/// through the Copilot permission handler; pushes are checked before Relay makes them.
/// </summary>
public sealed partial class PolicyEngine(Policies policies)
{
    public Policies Policies { get; } = policies ?? throw new ArgumentNullException(nameof(policies));

    /// <summary>
    /// Checks a shell command an agent wants to run. <paramref name="externalWrites"/> is true only for the publish
    /// agent, which may run <see cref="Policies.ExternalWriteCommands"/>.
    /// </summary>
    public PolicyDecision EvaluateShell(string commandText, bool externalWrites = false)
    {
        if (string.IsNullOrWhiteSpace(commandText))
        {
            return PolicyDecision.Allow;
        }

        foreach (var pattern in Policies.DeniedCommands)
        {
            if (Matches(commandText, pattern))
            {
                return PolicyDecision.Deny($"command matches denied pattern '{pattern}'");
            }
        }

        if (!externalWrites && Policies.ExternalWriteCommands.FirstOrDefault(p => Matches(commandText, p)) is { } write)
        {
            return PolicyDecision.Deny($"command changes a code host or tracker (pattern '{write}'); only Relay's publish step does that, after the checks and review pass");
        }

        // Only Relay pushes, and only commits that passed the checks and review.
        if (GitPush().IsMatch(commandText))
        {
            return PolicyDecision.Deny("agents may not push; Relay publishes after the checks and review pass");
        }

        if (HumanDecisionCommand().IsMatch(commandText))
        {
            return HumanDecision;
        }

        if (OpensNonDraftPullRequest(commandText))
        {
            return DraftsOnly;
        }

        if (OutboundMessage().IsMatch(commandText))
        {
            return PolicyDecision.Deny("agents do not message people; describe the message in your final summary instead");
        }

        return PolicyDecision.Allow;
    }

    /// <summary>
    /// Checks an MCP call that changes external state, which only the publish agent gets this far with. Whatever server
    /// offers it, approving, voting, merging, auto-completing or taking a pull request out of draft stays with people,
    /// and a pull request Relay opens is always a draft. Argument names are the ones the Azure DevOps and GitHub MCP
    /// servers use; other servers' write tools pass unless their names say merge, approve or vote.
    /// </summary>
    public static PolicyDecision EvaluateMcpWrite(string toolName, JsonElement? arguments)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        var args = arguments is { ValueKind: JsonValueKind.Object } a ? a : default;
        var draft = Flag(args, "isDraft") ?? Flag(args, "draft");
        if (HumanDecisionTool().IsMatch(toolName)
            || Is(args, "action", "vote")
            || Is(args, "event", "approve")
            || Flag(args, "autoComplete") is true
            || draft is false)
        {
            return HumanDecision;
        }

        // ADO opens a PR with repo_pull_request_write and action "create" (its thread tool also has a "create" action, for
        // comments, so the tool name must match exactly); GitHub's tool is create_pull_request.
        var createsPullRequest = toolName.Contains("create_pull_request", StringComparison.OrdinalIgnoreCase)
            || (toolName.EndsWith("repo_pull_request_write", StringComparison.OrdinalIgnoreCase) && Is(args, "action", "create"));
        return createsPullRequest && draft is not true ? DraftsOnly : PolicyDecision.Allow;

        static bool Is(JsonElement element, string name, string value) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String && string.Equals(property.GetString(), value, StringComparison.OrdinalIgnoreCase);

        static bool? Flag(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property)
            && property.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? property.GetBoolean()
                : null;
    }

    /// <summary>
    /// A PR create without an explicit draft flag: both CLIs open a PR ready for review by default. Quoted arguments are
    /// removed first, so a title or body that mentions --draft cannot stand in for the flag.
    /// </summary>
    private static bool OpensNonDraftPullRequest(string commandText)
    {
        var options = QuotedArgument().Replace(commandText, " ");
        return (GhPullRequestCreate().IsMatch(options) && !GhDraftFlag().IsMatch(options))
            || (AzPullRequestCreate().IsMatch(options) && !AzDraftFlag().IsMatch(options));
    }

    /// <summary>Checks a push Relay is about to make. Relay never force-pushes.</summary>
    public PolicyDecision EvaluatePush(string branch) =>
        Policies.PushAllow.Any(glob => GlobMatch(glob, branch))
            ? PolicyDecision.Allow
            : PolicyDecision.Deny($"branch '{branch}' is not in policies.push_allow");

    private static bool Matches(string text, string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool GlobMatch(string glob, string value)
    {
        var regex = "^" + Regex.Escape(glob).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }

    [GeneratedRegex(@"\bgit\s+(?:(?:-[cC])\s+\S+\s+|--?[\w-]+(?:=\S+)?\s+)*push\b", RegexOptions.IgnoreCase)]
    private static partial Regex GitPush();

    private static readonly PolicyDecision HumanDecision =
        PolicyDecision.Deny("approving, voting, merging, auto-completing or taking a pull request out of draft is a human decision");

    [GeneratedRegex("""
        \bgh\s+pr\s+(merge|review|ready)\b
        | \baz\s+repos\s+pr\s+set-vote\b
        | \baz\s+repos\s+pr\s+(create|update)\b.*--(status\s+completed|auto-complete|draft\s+false)\b
        | \bgh\s+api\b.*/pulls/\d+/(merge|reviews)\b
        | \bgh\s+api\s+graphql\b.*(mergePullRequest|enablePullRequestAutoMerge|markPullRequestReadyForReview|addPullRequestReview|submitPullRequestReview)
        | \baz\s+devops\s+invoke\b.*--resource\s+pullRequests\b
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex HumanDecisionCommand();

    /// <summary>Tool names such as merge_pull_request; the arguments that ask for the same are checked by name.</summary>
    [GeneratedRegex(@"merge|approve|vote", RegexOptions.IgnoreCase)]
    private static partial Regex HumanDecisionTool();

    private static readonly PolicyDecision DraftsOnly =
        PolicyDecision.Deny("Relay opens pull requests as drafts only: pass the draft flag (gh pr create --draft, az repos pr create --draft true, isDraft or draft: true)");

    [GeneratedRegex(@"\bgh\s+pr\s+(create|new)\b", RegexOptions.IgnoreCase)]
    private static partial Regex GhPullRequestCreate();

    /// <summary>gh: --draft, -d or --draft=true.</summary>
    [GeneratedRegex(@"\s(--draft|-d)(=true)?(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GhDraftFlag();

    [GeneratedRegex(@"\baz\s+repos\s+pr\s+create\b", RegexOptions.IgnoreCase)]
    private static partial Regex AzPullRequestCreate();

    /// <summary>az: --draft, bare or with true, yes or on. Its -d is --description, never the draft flag.</summary>
    [GeneratedRegex(@"\s--draft(\s+(true|yes|on))?(?=\s|$)(?!\s+(false|no|off)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex AzDraftFlag();

    [GeneratedRegex(@"""[^""]*""|'[^']*'")]
    private static partial Regex QuotedArgument();

    [GeneratedRegex(@"\b(Send-MailMessage|send-email|az\s+communication|teams\s+message)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutboundMessage();
}
