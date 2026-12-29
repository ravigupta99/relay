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
/// pushing, opening and commenting on pull requests, and every other change there is Relay's own code (OutboundWrites),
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

    /// <summary>
    /// True for one command (a segment of a command line, no separators) that Relay knows only reads: git's read
    /// subcommands, also with -C &lt;path&gt;, without --output; gh and az reads; moving between folders. Read-only
    /// sessions (the reviewers) may run these besides what the SDK itself classifies as read-only, so a reviewer can
    /// check what it claims instead of passing unchecked.
    /// </summary>
    internal static bool IsKnownRead(string segment)
    {
        var command = ToolSuffix().Replace(segment.Trim(), "$1");
        // A command inside a read ($(...), `...`, (...) in PowerShell) runs whatever it names.
        if (Substitution().IsMatch(command))
        {
            return false;
        }

        if (GitRead().IsMatch(command))
        {
            return !GitArguments(command).Any(GitRunsOrWrites);
        }

        return ChangeFolder().IsMatch(command) || ShellRead().IsMatch(command)
            || ((GhRead().IsMatch(command) || AzRead().IsMatch(command) || ApiCall().IsMatch(command)) && !WritesToCodeHost(command)
                && !command.Contains("--out-file", StringComparison.OrdinalIgnoreCase) && !command.Contains("--output-file", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>git's read subcommands, with -C &lt;path&gt; or --no-pager before them; no -c, which can name a program to run.</summary>
    [GeneratedRegex(@"^git(\s+(-C\s+(""[^""]*""|'[^']*'|\S+)|--no-pager))*\s+(log|show|diff|ls-tree|ls-files|cat-file|rev-parse|status|blame|grep|describe|shortlog|merge-base|rev-list|for-each-ref|show-ref)\b", RegexOptions.None)]
    private static partial Regex GitRead();

    /// <summary>git options that write a file or run a program: long names git also accepts abbreviated.</summary>
    private static readonly string[] GitDangerousOptions = ["--output", "--ext-diff", "--textconv", "--open-files-in-pager"];

    /// <summary>The arguments as git receives them: the shell removes quotes, so they are removed before splitting.</summary>
    private static IEnumerable<string> GitArguments(string command) =>
        command.Replace("\"", "", StringComparison.Ordinal).Replace("'", "", StringComparison.Ordinal).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Skip(1);

    /// <summary>
    /// A long option that is, or abbreviates (git accepts unique prefixes), one that writes or runs something; or a
    /// group of short flags with -O (git grep's open-in-pager runs the program it names).
    /// </summary>
    private static bool GitRunsOrWrites(string argument)
    {
        if (argument.StartsWith("--", StringComparison.Ordinal))
        {
            var name = argument.Split('=')[0];
            return name.Length >= 3 && GitDangerousOptions.Any(o => o.StartsWith(name, StringComparison.Ordinal));
        }

        return ShortFlags().IsMatch(argument) && argument.Contains('O', StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^-[A-Za-z]")]
    private static partial Regex ShortFlags();

    [GeneratedRegex(@"\$\(|`|[<>@]\(|[({]")]
    private static partial Regex Substitution();

    /// <summary>A REST call as the command itself (not text inside another command); WritesToCodeHost judges its method.</summary>
    [GeneratedRegex(@"^(gh\s+api|az\s+(rest|devops\s+invoke))\b", RegexOptions.IgnoreCase)]
    private static partial Regex ApiCall();

    [GeneratedRegex(@"^(cd|Set-Location|Push-Location|Pop-Location|sl|pushd|popd)(\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ChangeFolder();

    /// <summary>
    /// Shell commands that only read or format what they are given, as reviewers chain them (git log | select -first 5).
    /// Script blocks, which could run anything, are rejected before this (Substitution), and file redirection by the
    /// permission handler; commands that write (Out-File, Tee-Object, Set-Content) are not listed, nor is a bare "sort",
    /// which on Linux and macOS is coreutils sort (-o writes a file, --compress-program runs one).
    /// </summary>
    [GeneratedRegex(@"^(Select-Object|select|Select-String|sls|Get-Content|gc|cat|type|Get-ChildItem|gci|ls|dir|Get-Item|gi|Test-Path|Measure-Object|measure|Sort-Object|Format-Table|ft|Format-List|fl|Out-String|Where-Object|where|Get-Location|pwd|Resolve-Path|Split-Path|Join-Path|Write-Output|echo|head|tail|wc)(\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ShellRead();

    [GeneratedRegex(@"^gh(\s+(-R|--repo)[=\s]+\S+)?\s+((pr|issue|run|release|workflow)(\s+(-R|--repo)[=\s]+\S+)?\s+(view|list|diff|checks|status)|repo\s+view|search\s+\w+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex GhRead();

    /// <summary>az whose verb, the last word before the first option, is show or list.</summary>
    [GeneratedRegex(@"^az(\s+[a-z][\w-]*)*\s+(show|list)(\s+-.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex AzRead();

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
