using Relay.Core.Config;
using Relay.Core.Process;

namespace Relay.Core.Connectors;

/// <summary>
/// Everything Relay reads from or writes to a code host and its tracker: work items, pull requests, CI checks and
/// pipelines. One implementation per host, each a thin layer over that host's own CLI (az, gh), so behaviour is
/// deterministic and documented. To add a host: implement this and return it from <see cref="Connector.For"/>.
/// </summary>
public interface IConnector
{
    /// <summary>Reads a work item: an ADO id, or a GitHub issue URL.</summary>
    Task<WorkItem> ReadWorkItemAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Opens a draft PR from <paramref name="request"/>; returns its id or URL.</summary>
    Task<string> CreatePullRequestAsync(RepoRef repo, PullRequestRequest request, CancellationToken cancellationToken);

    Task CommentAsync(RepoRef repo, string pullRequest, string body, CancellationToken cancellationToken);

    /// <summary>PR state, approvals, open review threads, and CI and policy checks.</summary>
    Task<PullRequestStatus> GetPullRequestAsync(RepoRef repo, string pullRequest, CancellationToken cancellationToken);

    /// <summary>What failed in a CI check: failed steps, their error messages and the end of their logs.</summary>
    Task<string> GetFailureDetailsAsync(RepoRef repo, PullRequestCheck check, CancellationToken cancellationToken);

    /// <summary>The latest run of a named build/YAML pipeline (or classic release), optionally on one branch.</summary>
    Task<PipelineRun?> GetLatestPipelineRunAsync(RepoRef repo, string pipeline, string? branch, CancellationToken cancellationToken);
}

public sealed record WorkItem(string Title, string Type, IReadOnlyList<string> Tags, string Description, string? AcceptanceCriteria, string Source);

public sealed record PullRequestRequest(string SourceBranch, string? TargetBranch, string Title, string Body, string? WorkItemId);

public enum CheckState
{
    Pending,
    Passed,
    Failed,
}

/// <param name="IsCi">A build or test run Relay waits for and can fix; false for governance checks that wait on people.</param>
public sealed record PullRequestCheck(string Name, CheckState State, string? Link, bool IsCi);

public sealed record PullRequestStatus(string State, IReadOnlyList<string> Approvals, IReadOnlyList<string> OpenThreads, IReadOnlyList<PullRequestCheck> Checks)
{
    /// <summary>One line for the report, for example "active; approved by A; 2 open threads; checks 5 passed, 1 pending".</summary>
    public string Summary()
    {
        var parts = new List<string> { State };
        if (Approvals.Count > 0)
        {
            parts.Add("approved by " + string.Join(", ", Approvals));
        }

        if (OpenThreads.Count > 0)
        {
            parts.Add($"{OpenThreads.Count} open thread(s)");
        }

        var counts = Checks.GroupBy(c => c.State).OrderBy(g => g.Key).Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}");
        if (Checks.Count > 0)
        {
            parts.Add("checks " + string.Join(", ", counts));
        }

        return string.Join("; ", parts);
    }
}

public sealed record PipelineRun(string Pipeline, string Status, string? Result, string? Link, IReadOnlyList<string> Stages);

public static class Connector
{
    /// <summary>The connector for a repository's host, or null for hosts Relay does not integrate with (plain git only).</summary>
    public static IConnector? For(RepoRef repo, CommandRunner commands, string workingDirectory, string logsDirectory)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return repo.Host switch
        {
            RepoHost.AzureDevOps => new AzureDevOpsConnector(commands, workingDirectory, logsDirectory, repo.AdoOrg),
            RepoHost.GitHub => new GitHubConnector(commands, workingDirectory, logsDirectory),
            _ => null,
        };
    }

    /// <summary>The connector for a work item reference: a GitHub issue URL, otherwise ADO (org from ado_org).</summary>
    public static IConnector ForWorkItem(string reference, RelayConfig config, CommandRunner commands, string workingDirectory, string logsDirectory)
    {
        ArgumentNullException.ThrowIfNull(config);
        return reference.Contains("github.com/", StringComparison.OrdinalIgnoreCase)
            ? new GitHubConnector(commands, workingDirectory, logsDirectory)
            : new AzureDevOpsConnector(commands, workingDirectory, logsDirectory, config.AdoOrg);
    }
}
