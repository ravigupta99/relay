using System.Text.Json;
using System.Text.RegularExpressions;
using Relay.Core.Process;

namespace Relay.Core.Connectors;

/// <summary>
/// The code host of a target's repository, and the little Relay reads there itself instead of through an agent: which
/// pull request of the repository a URL names, and the pull request's state and CI checks. Watching CI is a poll that
/// runs every minute for as long as a pipeline takes; done in code it costs a CLI call and no tokens, and the host's own
/// data (ADO policy types, GitHub check runs) tells CI checks from checks that wait on people, which a model only
/// guesses. Everything else on a code host is done by agents through MCP servers and the az and gh CLIs. Reads only,
/// with the developer's own az and gh sign-in.
/// </summary>
public abstract partial class CodeHost
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    /// <summary>The host of a clone URL, or null for a remote Relay opens no pull requests on (plain git).</summary>
    public static CodeHost? For(string repoUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoUrl);
        if (GitHubRepo().Match(repoUrl) is { Success: true } github)
        {
            return new GitHub(github.Groups["owner"].Value, github.Groups["repo"].Value);
        }

        return AzureDevOpsRepo(repoUrl) is { } ado ? new AzureDevOps(ado.Org, ado.Project, ado.Repo) : null;
    }

    /// <summary>
    /// The canonical URL of the pull request <paramref name="url"/> names, or null when it names no pull request of this
    /// repository. Agents report the URL a tool printed, which may carry a fragment (#issuecomment-1), a query or a
    /// sub-page (/files); the canonical form is what Relay records and reads CI from.
    /// </summary>
    public abstract string? PullRequestUrl(string url);

    /// <summary>The pull request's state and its checks on the latest commit. Throws when the host cannot be read.</summary>
    public abstract Task<PullRequestChecks> ReadAsync(CommandRunner commands, string pullRequestUrl, string workingDirectory,
        string logsDirectory, CancellationToken cancellationToken);

    /// <summary>Runs a CLI that prints JSON and returns its standard output (hints and warnings go to standard error).</summary>
    private static async Task<string> JsonAsync(CommandRunner commands, string tool, string[] args, string workingDirectory,
        string log, CancellationToken cancellationToken)
    {
        var result = await commands.RunAsync(tool, args, workingDirectory, Timeout, log, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? result.StandardOutput
            : throw new InvalidOperationException($"{tool} {string.Join(' ', args.Take(3))} failed (exit {result.ExitCode}): {result.Output.Trim()}");
    }

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ToString()
            : null;

    /// <summary>github.com/{owner}/{repo}, from https or ssh clone URLs and from pull request URLs and their sub-pages.</summary>
    [GeneratedRegex(@"github\.com[/:](?<owner>[^/]+)/(?<repo>[^/?#]+?)(\.git)?(/pull/(?<id>\d+))?([/?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubRepo();

    /// <summary>
    /// Azure DevOps names one repository several ways: dev.azure.com/{org}/{project}/_git/{repo},
    /// {org}.visualstudio.com/[DefaultCollection/]{project}/_git/{repo}, which az returns, and the ssh form
    /// ssh.dev.azure.com:v3/{org}/{project}/{repo}. All parse to the same parts.
    /// </summary>
    private static (string Org, string Project, string Repo, string? PullRequestId)? AzureDevOpsRepo(string url)
    {
        var match = new[] { DevAzure(), VisualStudio(), AzureSsh() }.Select(r => r.Match(url)).FirstOrDefault(m => m.Success) ?? Match.Empty;
        return match.Success
            ? (match.Groups["org"].Value, Uri.UnescapeDataString(match.Groups["project"].Value), Uri.UnescapeDataString(match.Groups["repo"].Value),
                match.Groups["id"].Success ? match.Groups["id"].Value : null)
            : null;
    }

    [GeneratedRegex(@"//(?:[^@/]+@)?dev\.azure\.com/(?<org>[^/]+)/(?<project>[^/]+)/_git/(?<repo>[^/?#]+?)(\.git)?(/pullrequest/(?<id>\d+))?([/?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DevAzure();

    [GeneratedRegex(@"//(?:[^@/]+@)?(?<org>[^./]+)\.visualstudio\.com/(?:DefaultCollection/)?(?<project>[^/]+)/_git/(?<repo>[^/?#]+?)(\.git)?(/pullrequest/(?<id>\d+))?([/?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex VisualStudio();

    [GeneratedRegex(@"(?:ssh\.dev\.azure\.com|vs-ssh\.visualstudio\.com):v3/(?<org>[^/]+)/(?<project>[^/]+)/(?<repo>[^/]+?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AzureSsh();

    internal sealed class GitHub(string owner, string repo) : CodeHost
    {
        public override string? PullRequestUrl(string url) =>
            GitHubRepo().Match(url) is { Success: true } match && match.Groups["id"].Success
            && string.Equals(match.Groups["owner"].Value, owner, StringComparison.OrdinalIgnoreCase)
            && string.Equals(match.Groups["repo"].Value, repo, StringComparison.OrdinalIgnoreCase)
                ? $"https://github.com/{owner}/{repo}/pull/{match.Groups["id"].Value}"
                : null;

        public override async Task<PullRequestChecks> ReadAsync(CommandRunner commands, string pullRequestUrl, string workingDirectory,
            string logsDirectory, CancellationToken cancellationToken) =>
            Parse(await JsonAsync(commands, "gh", ["pr", "view", pullRequestUrl, "--json", "state,headRefOid,statusCheckRollup"], workingDirectory,
                Path.Combine(logsDirectory, "gh-pr-checks.log"), cancellationToken).ConfigureAwait(false));

        /// <summary>
        /// Every GitHub check counts as CI: approvals are reviews, not checks. A check run that waits for someone to
        /// approve it (ACTION_REQUIRED) or to release a protected environment (WAITING) waits on people.
        /// </summary>
        internal static PullRequestChecks Parse(string viewJson)
        {
            using var doc = JsonDocument.Parse(viewJson);
            var root = doc.RootElement;
            var outcome = Text(root, "state") switch
            {
                "MERGED" => PullRequestOutcome.Merged,
                "CLOSED" => PullRequestOutcome.Closed,
                _ => PullRequestOutcome.Open,
            };

            var ci = new List<CheckResult>();
            var people = new List<string>();
            foreach (var check in root.GetProperty("statusCheckRollup").EnumerateArray())
            {
                // Check runs (Actions and apps) and commit statuses (older integrations) report in different fields.
                var isRun = Text(check, "__typename") == "CheckRun";
                var name = (isRun ? Text(check, "name") : Text(check, "context")) ?? "check";
                var link = isRun ? Text(check, "detailsUrl") : Text(check, "targetUrl");
                CheckState? state = isRun
                    ? Text(check, "status") is "WAITING" ? null
                        : Text(check, "status") != "COMPLETED" ? CheckState.Pending
                        : Text(check, "conclusion") switch
                        {
                            "SUCCESS" or "NEUTRAL" or "SKIPPED" => CheckState.Passed,
                            "ACTION_REQUIRED" => null,
                            _ => CheckState.Failed,
                        }
                    : Text(check, "state") switch
                    {
                        "SUCCESS" => CheckState.Passed,
                        "PENDING" or "EXPECTED" => CheckState.Pending,
                        _ => CheckState.Failed,
                    };
                if (state is { } known)
                {
                    ci.Add(new CheckResult(name, known, link));
                }
                else
                {
                    people.Add(name);
                }
            }

            return new PullRequestChecks(outcome, Text(root, "headRefOid"), ci, people);
        }
    }

    internal sealed class AzureDevOps(string org, string project, string repo) : CodeHost
    {
        private string OrgUrl => $"https://dev.azure.com/{org}";

        public override string? PullRequestUrl(string url) =>
            AzureDevOpsRepo(url) is { PullRequestId: { } id } pr
            && string.Equals(pr.Org, org, StringComparison.OrdinalIgnoreCase)
            && string.Equals(pr.Project, project, StringComparison.OrdinalIgnoreCase)
            && string.Equals(pr.Repo, repo, StringComparison.OrdinalIgnoreCase)
                ? $"{OrgUrl}/{Uri.EscapeDataString(project)}/_git/{Uri.EscapeDataString(repo)}/pullrequest/{id}"
                : null;

        public override async Task<PullRequestChecks> ReadAsync(CommandRunner commands, string pullRequestUrl, string workingDirectory,
            string logsDirectory, CancellationToken cancellationToken)
        {
            var id = AzureDevOpsRepo(pullRequestUrl)?.PullRequestId ?? throw new InvalidOperationException($"Not an Azure DevOps pull request URL: {pullRequestUrl}");
            // az is a batch script on Windows; CommandRunner runs .cmd files through cmd.exe.
            var az = OperatingSystem.IsWindows() ? "az.cmd" : "az";
            var pullRequest = await JsonAsync(commands, az, ["repos", "pr", "show", "--id", id, "--org", OrgUrl, "--output", "json"], workingDirectory,
                Path.Combine(logsDirectory, "ado-pr-show.log"), cancellationToken).ConfigureAwait(false);
            var policies = await JsonAsync(commands, az, ["repos", "pr", "policy", "list", "--id", id, "--org", OrgUrl, "--output", "json"], workingDirectory,
                Path.Combine(logsDirectory, "ado-pr-policies.log"), cancellationToken).ConfigureAwait(false);
            return Parse(pullRequest, policies, $"{OrgUrl}/{Uri.EscapeDataString(project)}");
        }

        /// <summary>
        /// The branch policies decide: blocking Build policies are CI. Every other policy waits on people: reviewers, work
        /// item linking and comments, but also Status policies, which on real repositories are mostly governance gates
        /// that clear on approval (code review compliance, ownership), and a build that only runs when someone queues it.
        /// Optional (non-blocking) policies never hold the pull request, so they are left out.
        /// </summary>
        internal static PullRequestChecks Parse(string pullRequestJson, string policiesJson, string projectUrl)
        {
            using var pr = JsonDocument.Parse(pullRequestJson);
            // The commit the PR's latest iteration is built from: the source branch head at its last merge.
            var head = pr.RootElement.TryGetProperty("lastMergeSourceCommit", out var source) ? Text(source, "commitId") : null;
            var outcome = Text(pr.RootElement, "status") switch
            {
                "completed" => PullRequestOutcome.Merged,
                "abandoned" => PullRequestOutcome.Closed,
                _ => PullRequestOutcome.Open,
            };

            using var policies = JsonDocument.Parse(policiesJson);
            var ci = new List<CheckResult>();
            var people = new List<string>();
            foreach (var evaluation in policies.RootElement.EnumerateArray())
            {
                var configuration = evaluation.GetProperty("configuration");
                var status = Text(evaluation, "status");
                if (status == "notApplicable" || !configuration.GetProperty("isBlocking").GetBoolean())
                {
                    continue;
                }

                var type = Text(configuration.GetProperty("type"), "displayName") ?? "policy";
                var settings = configuration.GetProperty("settings");
                var context = evaluation.TryGetProperty("context", out var c) ? c : default;
                var manualBuild = type == "Build" && settings.TryGetProperty("manualQueueOnly", out var manual) && manual.GetBoolean();
                var name = type switch
                {
                    "Build" => Text(context, "buildDefinitionName") ?? $"build definition {Text(settings, "buildDefinitionId")}",
                    "Status" => Text(settings, "defaultDisplayName") ?? $"{Text(settings, "statusGenre")}/{Text(settings, "statusName")}",
                    _ => type,
                };
                if (type == "Build" && !manualBuild)
                {
                    var link = Text(context, "buildId") is { } buildId ? $"{projectUrl}/_build/results?buildId={buildId}" : null;
                    ci.Add(new CheckResult(name, status switch
                    {
                        "approved" => CheckState.Passed,
                        "rejected" or "broken" => CheckState.Failed,
                        _ => CheckState.Pending,
                    }, link));
                }
                else if (status != "approved")
                {
                    people.Add(manualBuild ? $"{name} (queued by hand)" : name);
                }
            }

            return new PullRequestChecks(outcome, head, ci, people);
        }
    }
}

public enum PullRequestOutcome
{
    Open,
    Merged,

    /// <summary>Closed or abandoned without merging.</summary>
    Closed,
}

public enum CheckState
{
    Pending,
    Passed,
    Failed,
}

public sealed record CheckResult(string Name, CheckState State, string? Link);

/// <summary>A pull request's state, its CI checks on the latest commit, and what still waits on people.</summary>
/// <param name="HeadCommit">The commit the checks belong to, so results the host still shows for an earlier push are not mistaken for this one's.</param>
public sealed record PullRequestChecks(PullRequestOutcome Outcome, string? HeadCommit, IReadOnlyList<CheckResult> Ci, IReadOnlyList<string> WaitingOnPeople)
{
    public bool Pending => Ci.Any(c => c.State == CheckState.Pending);

    public IReadOnlyList<CheckResult> Failed => [.. Ci.Where(c => c.State == CheckState.Failed)];

    /// <summary>One line for the report, for example "open; CI 3 passed, 1 pending; waiting on people: Required reviewers".</summary>
    public string Summary()
    {
        var parts = new List<string> { Outcome.ToString().ToLowerInvariant() };
        if (Ci.Count > 0)
        {
            parts.Add("CI " + string.Join(", ", Ci.GroupBy(c => c.State).OrderBy(g => g.Key).Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}")));
        }

        if (WaitingOnPeople.Count > 0)
        {
            parts.Add("waiting on people: " + string.Join(", ", WaitingOnPeople.Distinct()));
        }

        return string.Join("; ", parts);
    }
}
