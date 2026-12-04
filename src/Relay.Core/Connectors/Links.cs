using System.Text.RegularExpressions;

namespace Relay.Core.Connectors;

/// <summary>
/// Recognizes the links Relay follows itself, by their shape: Azure DevOps work items, GitHub issues and pull
/// requests, and pipelines on either host. Any other link (documentation, wiki pages) is for the intake agent to judge.
/// </summary>
public static partial class Links
{
    /// <summary>Every http(s) link in a text, in order, once each; markdown link brackets and trailing punctuation are left out.</summary>
    public static IReadOnlyList<string> InText(string text) =>
        [.. Url().Matches(text ?? "").Select(m => m.Value.TrimEnd('.', ',', ';', ':', '!', '?')).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// An Azure DevOps work item link: dev.azure.com/{org}[/{project}]/_workitems/edit/{id} or the older
    /// {org}.visualstudio.com form. Null for any other link.
    /// </summary>
    public static WorkItemRef? WorkItem(string url)
    {
        var match = new[] { DevAzureWorkItem(), VisualStudioWorkItem() }.Select(r => r.Match(url)).FirstOrDefault(m => m.Success);
        return match is null ? null : new WorkItemRef(match.Groups["org"].Value, match.Groups["id"].Value);
    }

    /// <summary>A GitHub issue or pull request link (github.com/{owner}/{repo}/issues|pull/{number}); null for any other link.</summary>
    public static GitHubItem? GitHubIssueOrPullRequest(string url) =>
        GitHubItemUrl().Match(url) is { Success: true } m
            ? new GitHubItem(m.Groups["owner"].Value, m.Groups["repo"].Value, m.Groups["kind"].Value == "pull", m.Groups["number"].Value)
            : null;

    /// <summary>
    /// A pipeline link: a GitHub workflow (github.com/{owner}/{repo}/actions/workflows/{file}) or an Azure DevOps pipeline
    /// definition (_build?definitionId={id}). Null for any other link, including a single run's results page.
    /// </summary>
    public static Pipeline? Pipeline(string url)
    {
        if (GitHubWorkflow().Match(url) is { Success: true } gh)
        {
            return new Pipeline(url, IsGitHub: true, gh.Groups["owner"].Value, gh.Groups["repo"].Value, Uri.UnescapeDataString(gh.Groups["workflow"].Value));
        }

        return AzureBuild().Match(url) is { Success: true } ado && ado.Groups["definition"].Success
            ? new Pipeline(url, IsGitHub: false, AzureOrg(ado), Uri.UnescapeDataString(ado.Groups["project"].Value), ado.Groups["definition"].Value)
            : null;
    }

    /// <summary>
    /// A single Azure DevOps build (_build/results?buildId={id}), as CI checks link it, on GitHub too: the Azure SDK
    /// repositories run their pull request pipelines in Azure DevOps. Null for any other link.
    /// </summary>
    public static AzureBuildRef? AzureBuildRun(string url) =>
        AzureBuild().Match(url) is { Success: true } m && m.Groups["build"].Success
            ? new AzureBuildRef(AzureOrg(m), Uri.UnescapeDataString(m.Groups["project"].Value), m.Groups["build"].Value)
            : null;

    /// <summary>A GitHub Actions run or one of its jobs (actions/runs/{run}[/job/{job}]); null for any other link.</summary>
    public static GitHubRunRef? GitHubRun(string url) =>
        GitHubActionsRun().Match(url) is { Success: true } m
            ? new GitHubRunRef($"{m.Groups["owner"].Value}/{m.Groups["repo"].Value}", m.Groups["run"].Value, m.Groups["job"].Success ? m.Groups["job"].Value : null)
            : null;

    private static string AzureOrg(Match match) => match.Groups["org"].Success ? match.Groups["org"].Value : match.Groups["vsorg"].Value;

    [GeneratedRegex(@"https?://[^\s<>()\[\]""'`]+", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"^https?://(?:[^@/]+@)?dev\.azure\.com/(?<org>[^/]+)/(?:[^/]+/)?_workitems/edit/(?<id>\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DevAzureWorkItem();

    [GeneratedRegex(@"^https?://(?<org>[^./]+)\.visualstudio\.com/(?:DefaultCollection/)?(?:[^/]+/)?_workitems/edit/(?<id>\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VisualStudioWorkItem();

    [GeneratedRegex(@"^https?://github\.com/(?<owner>[^/]+)/(?<repo>[^/]+)/(?<kind>issues|pull)/(?<number>\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubItemUrl();

    [GeneratedRegex(@"^https?://github\.com/(?<owner>[^/]+)/(?<repo>[^/]+)/actions/workflows/(?<workflow>[^/?#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubWorkflow();

    /// <summary>A pipeline (_build?definitionId=) or one of its runs (_build/results?buildId=) on either Azure DevOps host name.</summary>
    [GeneratedRegex(@"^https?://(?:(?:[^@/]+@)?dev\.azure\.com/(?<org>[^/]+)|(?<vsorg>[^./]+)\.visualstudio\.com(?:/DefaultCollection)?)/(?<project>[^/]+)/_build(?:/index|/results)?/?\?(?:[^#]*&)?(?:definitionId=(?<definition>\d+)|buildId=(?<build>\d+))", RegexOptions.IgnoreCase)]
    private static partial Regex AzureBuild();

    [GeneratedRegex(@"^https?://github\.com/(?<owner>[^/]+)/(?<repo>[^/]+)/actions/runs/(?<run>\d+)(?:/job/(?<job>\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubActionsRun();
}

public sealed record GitHubItem(string Owner, string Repo, bool IsPullRequest, string Number)
{
    public string Repository => $"{Owner}/{Repo}";
}

/// <param name="Url">The link as given.</param>
/// <param name="Owner">GitHub: the repository owner. Azure DevOps: the organization.</param>
/// <param name="Name">GitHub: the repository. Azure DevOps: the project.</param>
/// <param name="Id">GitHub: the workflow file or id. Azure DevOps: the pipeline definition id.</param>
public sealed record Pipeline(string Url, bool IsGitHub, string Owner, string Name, string Id);

public sealed record AzureBuildRef(string Org, string Project, string BuildId);

/// <param name="Repository">owner/repo.</param>
public sealed record GitHubRunRef(string Repository, string RunId, string? JobId);
