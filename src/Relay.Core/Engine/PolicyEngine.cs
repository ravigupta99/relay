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

    /// <summary>Checks a shell command an agent wants to run.</summary>
    public PolicyDecision EvaluateShell(string commandText)
    {
        if (string.IsNullOrWhiteSpace(commandText))
        {
            return PolicyDecision.Allow;
        }

        foreach (var pattern in Policies.DeniedCommands)
        {
            if (Regex.IsMatch(commandText, pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                return PolicyDecision.Deny($"command matches denied pattern '{pattern}'");
            }
        }

        // Only Relay pushes, and only after verification and approval. Merging is always a human decision.
        if (GitPush().IsMatch(commandText))
        {
            return PolicyDecision.Deny("agents may not push; Relay publishes after verification and approval");
        }

        if (PrMerge().IsMatch(commandText))
        {
            return PolicyDecision.Deny("merging is a human decision");
        }

        if (OutboundMessage().IsMatch(commandText) && Policies.OutboundMessages != OutboundMessages.Send)
        {
            return PolicyDecision.Deny($"outbound messages are '{Policies.OutboundMessages}'; describe the message in your final summary instead");
        }

        return PolicyDecision.Allow;
    }

    /// <summary>Checks a push Relay is about to make. Relay never force-pushes.</summary>
    public PolicyDecision EvaluatePush(string branch) =>
        Policies.PushAllow.Any(glob => GlobMatch(glob, branch))
            ? PolicyDecision.Allow
            : PolicyDecision.Deny($"branch '{branch}' is not in policies.push_allow");

    private static bool GlobMatch(string glob, string value)
    {
        var regex = "^" + Regex.Escape(glob).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }

    [GeneratedRegex(@"\bgit\s+(?:(?:-[cC])\s+\S+\s+|--?[\w-]+(?:=\S+)?\s+)*push\b", RegexOptions.IgnoreCase)]
    private static partial Regex GitPush();

    [GeneratedRegex(@"\bgh\s+pr\s+merge\b|\baz\s+repos\s+pr\s+update\b.*--status\s+completed", RegexOptions.IgnoreCase)]
    private static partial Regex PrMerge();

    [GeneratedRegex(@"\b(Send-MailMessage|send-email|az\s+communication|teams\s+message)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutboundMessage();
}
