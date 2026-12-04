using System.Text.RegularExpressions;
using Relay.Core.Config;

namespace Relay.Core.Engine;

public sealed record PolicyDecision(bool Allowed, string Reason)
{
    public static PolicyDecision Allow { get; } = new(true, "allowed");
    public static PolicyDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// The safety rules Relay enforces itself, independent of what agents are told. Shell commands are checked through the
/// Copilot permission handler; pushes are checked before Relay makes them. Agents only read code hosts and trackers:
/// pushing, opening and commenting on pull requests, and every other change there is Relay's own code (PublishStage),
/// after the checks and review pass. Approving and merging stay with people.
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
            if (Matches(commandText, pattern))
            {
                return PolicyDecision.Deny($"command matches denied pattern '{pattern}'");
            }
        }

        if (GitPush().IsMatch(commandText))
        {
            return PolicyDecision.Deny("agents may not push; Relay publishes after the checks and review pass");
        }

        if (WritesToCodeHost(commandText))
        {
            return PolicyDecision.Deny("agents only read code hosts and trackers; Relay itself opens and updates pull requests after the checks and review pass, and approving and merging stay with people");
        }

        if (OutboundMessage().IsMatch(commandText))
        {
            return PolicyDecision.Deny("agents do not message people; describe the message in your final summary instead");
        }

        return PolicyDecision.Allow;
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

    /// <summary>
    /// True for gh and az commands that change a code host or tracker: pull requests, issues, work items, forks,
    /// pipeline runs, and REST calls that write. Built in rather than configured, so no relay.yaml can hand agents a
    /// write. REST calls are judged by their method: gh api writes when it sends fields without an explicit GET (gh
    /// then POSTs), and a GraphQL call writes when its query is a mutation or is read from a file Relay cannot see; az
    /// rest and az devops invoke write with any method but GET. This screens what agents run directly; it is defense in
    /// depth, not a sandbox.
    /// </summary>
    internal static bool WritesToCodeHost(string commandText)
    {
        // gh.exe and az.cmd are the same tools. Separators inside quotes (a URL's '&', a jq filter's '|') do not end a
        // command, so they are blanked before the command line is cut into calls.
        var command = Quoted().Replace(ToolSuffix().Replace(commandText, "$1"), q => Separator().Replace(q.Value, " "));
        if (WriteSubcommand().IsMatch(command))
        {
            return true;
        }

        foreach (Match call in GhApi().Matches(command))
        {
            var args = call.Value;
            var method = Method().Match(args);
            if (method.Success ? !method.Groups["verb"].Value.Equals("GET", StringComparison.OrdinalIgnoreCase)
                : GhGraphQl().IsMatch(args) ? args.Contains("mutation", StringComparison.OrdinalIgnoreCase) || GhFileBody().IsMatch(args)
                : GhFields().IsMatch(args))
            {
                return true;
            }
        }

        return AzRest().Matches(command).Any(call => Method().Match(call.Value) is { Success: true } m && !m.Groups["verb"].Value.Equals("GET", StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"\b(gh|az)\.(exe|cmd)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ToolSuffix();

    /// <summary>Subcommands that write, with gh's -R/--repo allowed between the command group and the verb.</summary>
    [GeneratedRegex("""
        \bgh\s+(pr|issue)(\s+(-R|--repo)[=\s]+\S+)?\s+(create|new|comment|edit|review|close|reopen|ready|merge|lock|unlock|delete|transfer|pin|unpin|develop)\b
        | \bgh\s+repo\s+(create|fork|delete|edit|rename|archive|sync)\b
        | \bgh\s+(release|label|workflow|run|secret|variable)\s+(create|edit|delete|upload|enable|disable|run|cancel|rerun|set)\b
        | \baz\s+repos\s+(pr\s+(create|update|set-vote|reviewer\s+(add|remove)|work-item\s+(add|remove)|policy\s+queue)|create|delete|update|ref\s+(create|delete|lock|unlock))\b
        | \baz\s+boards\s+work-item\s+(create|update|delete|relation\s+(add|remove))\b
        | \baz\s+pipelines\s+(run|create|delete|update|build\s+queue|runs\s+tag\s+add)\b
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex WriteSubcommand();

    /// <summary>One gh api call, up to the end of its command (a pipe, separator or line end).</summary>
    [GeneratedRegex(@"\bgh\s+api\b[^|;&\n]*", RegexOptions.IgnoreCase)]
    private static partial Regex GhApi();

    /// <summary>One az rest or az devops invoke call, up to the end of its command.</summary>
    [GeneratedRegex(@"\baz\s+(rest|devops\s+invoke)\b[^|;&\n]*", RegexOptions.IgnoreCase)]
    private static partial Regex AzRest();

    /// <summary>An explicit method: gh's -X/--method, az rest's -m/--method, az devops invoke's --http-method; separate or after '='.</summary>
    [GeneratedRegex(@"\s(-X|-m|--method|--http-method)(\s+|=)?(?<verb>[A-Za-z]+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Method();

    [GeneratedRegex(@"\bapi\s+graphql\b", RegexOptions.IgnoreCase)]
    private static partial Regex GhGraphQl();

    /// <summary>A request body read from a file or standard input: --input, or a -F field whose value starts with '@'.</summary>
    [GeneratedRegex(@"\s--input\b|\s(-F|--field)[\s=]*[\w.-]+=@")]
    private static partial Regex GhFileBody();

    [GeneratedRegex(@"""[^""]*""|'[^']*'")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"[|;&\n]")]
    private static partial Regex Separator();

    /// <summary>gh api's request fields and body: -f/-F, attached or separate, --field, --raw-field, --input.</summary>
    [GeneratedRegex(@"\s(-f|-F)|\s--(field|raw-field|input)\b")]
    private static partial Regex GhFields();

    [GeneratedRegex(@"\b(Send-MailMessage|send-email|az\s+communication|teams\s+message)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutboundMessage();
}
