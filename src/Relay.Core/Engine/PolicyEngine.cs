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

        if (OutboundMessage().IsMatch(commandText))
        {
            return PolicyDecision.Deny("agents do not message people; describe the message in your final summary instead");
        }

        return PolicyDecision.Allow;
    }

    /// <summary>
    /// Checks an MCP call that changes external state, which only the publish agent gets this far with. Whatever server
    /// offers it, approving, voting, merging, auto-completing or taking a pull request out of draft stays with people.
    /// </summary>
    public static PolicyDecision EvaluateMcpWrite(string toolName, JsonElement? arguments) =>
        HumanDecisionTool().IsMatch(toolName) || (arguments is { } args && HumanDecisionArgument().IsMatch(args.GetRawText()))
            ? HumanDecision
            : PolicyDecision.Allow;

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

    // Tool names such as merge_pull_request; arguments such as ADO's {"action": "vote"} or {"autoComplete": true}, and
    // GitHub's {"event": "APPROVE"} or {"draft": false}. Keys are matched with their quotes, so PR text never matches.
    [GeneratedRegex(@"merge|approve|vote", RegexOptions.IgnoreCase)]
    private static partial Regex HumanDecisionTool();

    [GeneratedRegex(@"""(action|event)""\s*:\s*""(vote|approve|merge)""|""auto_?complete""\s*:\s*true|""(is_?draft|draft)""\s*:\s*false", RegexOptions.IgnoreCase)]
    private static partial Regex HumanDecisionArgument();

    [GeneratedRegex(@"\b(Send-MailMessage|send-email|az\s+communication|teams\s+message)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutboundMessage();
}
