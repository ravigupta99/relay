using System.Text.RegularExpressions;

namespace Relay.Core.Connectors;

/// <summary>A repository and where it is hosted, parsed from its clone URL.</summary>
public sealed partial record RepoRef(string Url, RepoHost Host, string Name, string? Owner = null, string? Project = null)
{
    /// <summary>owner/name, for gh.</summary>
    public string? GitHubSlug => Host == RepoHost.GitHub ? $"{Owner}/{Name}" : null;

    /// <summary>Organization URL, for az (for example https://dev.azure.com/contoso).</summary>
    public string? AdoOrg => Host == RepoHost.AzureDevOps ? Owner : null;

    public static RepoRef Parse(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var trimmed = url.Trim().TrimEnd('/', '\\');
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        var name = Uri.UnescapeDataString(trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..]);
        if (GitHub().Match(trimmed) is { Success: true } gh)
        {
            return new RepoRef(url, RepoHost.GitHub, name, gh.Groups[1].Value);
        }

        if (DevAzure().Match(trimmed) is { Success: true } ado)
        {
            return new RepoRef(url, RepoHost.AzureDevOps, name, $"https://dev.azure.com/{ado.Groups[1].Value}", Uri.UnescapeDataString(ado.Groups[2].Value));
        }

        if (VisualStudio().Match(trimmed) is { Success: true } vs)
        {
            return new RepoRef(url, RepoHost.AzureDevOps, name, $"https://dev.azure.com/{vs.Groups[1].Value}", Uri.UnescapeDataString(vs.Groups[2].Value));
        }

        return new RepoRef(url, RepoHost.Other, name);
    }

    [GeneratedRegex(@"github\.com[/:]([^/]+)/[^/]+$", RegexOptions.IgnoreCase)]
    private static partial Regex GitHub();

    // https://dev.azure.com/{org}/{project}/_git/{repo}, optionally with user@ before the host.
    [GeneratedRegex(@"dev\.azure\.com/([^/]+)/([^/]+)/_git/[^/]+$", RegexOptions.IgnoreCase)]
    private static partial Regex DevAzure();

    // https://{org}.visualstudio.com/[DefaultCollection/]{project}/_git/{repo}
    [GeneratedRegex(@"//(?:[^@/]+@)?([^./]+)\.visualstudio\.com/(?:DefaultCollection/)?([^/]+)/_git/[^/]+$", RegexOptions.IgnoreCase)]
    private static partial Regex VisualStudio();
}

public enum RepoHost
{
    Other,
    GitHub,
    AzureDevOps,
}
