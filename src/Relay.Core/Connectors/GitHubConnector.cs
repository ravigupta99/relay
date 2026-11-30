using System.Text.Json;
using System.Text.RegularExpressions;
using Relay.Core.Process;

namespace Relay.Core.Connectors;

/// <summary>GitHub through the gh CLI: issues, pull requests, PR checks and Actions runs. Uses the developer's own gh sign-in.</summary>
internal sealed partial class GitHubConnector(CommandRunner commands, string workingDirectory, string logsDirectory) : IConnector
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    public async Task<WorkItem> ReadWorkItemAsync(string reference, CancellationToken cancellationToken)
    {
        var issue = Issue().Match(reference);
        if (!issue.Success)
        {
            throw new InvalidOperationException($"Not a GitHub issue URL: {reference}");
        }

        var root = await JsonAsync("gh-issue", ["issue", "view", issue.Groups[2].Value, "--repo", issue.Groups[1].Value, "--json", "title,body,labels"], cancellationToken).ConfigureAwait(false);
        var labels = root.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "").ToList();
        return new WorkItem(root.GetProperty("title").GetString() ?? reference, "Issue", labels, root.GetProperty("body").GetString() ?? "", null, reference);
    }

    public async Task<string> CreatePullRequestAsync(RepoRef repo, PullRequestRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(request);
        var body = await BodyFileAsync(request.Body, cancellationToken).ConfigureAwait(false);
        var args = new List<string> { "pr", "create", "--repo", repo.GitHubSlug!, "--head", request.SourceBranch, "--draft", "--title", request.Title, "--body-file", body };
        if (request.TargetBranch is not null)
        {
            args.AddRange(["--base", request.TargetBranch]);
        }

        var result = await RunAsync("gh-pr-create", args, cancellationToken).ConfigureAwait(false);
        return result.Split('\n').LastOrDefault(l => l.Contains("/pull/", StringComparison.Ordinal))?.Trim()
            ?? throw new InvalidOperationException("gh pr create did not return a pull request URL.");
    }

    public async Task CommentAsync(RepoRef repo, string pullRequest, string body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        await RunAsync("gh-pr-comment", ["pr", "comment", pullRequest, "--repo", repo.GitHubSlug!, "--body-file", await BodyFileAsync(body, cancellationToken).ConfigureAwait(false)],
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PullRequestStatus> GetPullRequestAsync(RepoRef repo, string pullRequest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var pr = await JsonAsync("gh-pr-view", ["pr", "view", pullRequest, "--repo", repo.GitHubSlug!, "--json", "state,isDraft,reviews"], cancellationToken).ConfigureAwait(false);
        var reviews = pr.GetProperty("reviews").EnumerateArray().ToList();
        var approvals = reviews.Where(r => r.GetProperty("state").GetString() == "APPROVED")
            .Select(r => r.GetProperty("author").GetProperty("login").GetString() ?? "").Distinct().ToList();
        var open = reviews.Where(r => r.GetProperty("state").GetString() == "CHANGES_REQUESTED")
            .Select(r => $"{r.GetProperty("author").GetProperty("login").GetString()}: {r.GetProperty("body").GetString()}").ToList();
        var state = pr.GetProperty("state").GetString()!.ToLowerInvariant() + (pr.GetProperty("isDraft").GetBoolean() ? " (draft)" : "");

        // gh pr checks exits non-zero while checks are failing or pending, so read the JSON regardless of the exit code.
        var checks = await commands.RunAsync("gh", ["pr", "checks", pullRequest, "--repo", repo.GitHubSlug!, "--json", "name,bucket,link"],
            workingDirectory, Timeout, Path.Combine(logsDirectory, "gh-pr-checks.log"), cancellationToken: cancellationToken).ConfigureAwait(false);
        var list = new List<PullRequestCheck>();
        var start = checks.StandardOutput.IndexOf('[', StringComparison.Ordinal);
        if (start < 0 && !checks.Output.Contains("no checks reported", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"gh pr checks failed (exit {checks.ExitCode}): {checks.Output.Trim()}");
        }

        if (start >= 0)
        {
            using var doc = JsonDocument.Parse(checks.StandardOutput[start..]);
            foreach (var c in doc.RootElement.EnumerateArray())
            {
                CheckState? s = c.GetProperty("bucket").GetString() switch
                {
                    "pass" => CheckState.Passed,
                    "fail" or "cancel" => CheckState.Failed,
                    "pending" => CheckState.Pending,
                    _ => null,
                };
                if (s is { } checkState)
                {
                    list.Add(new PullRequestCheck(c.GetProperty("name").GetString() ?? "", checkState, c.GetProperty("link").GetString(), IsCi: true));
                }
            }
        }

        return new PullRequestStatus(state, approvals, open, list);
    }

    public async Task<string> GetFailureDetailsAsync(RepoRef repo, PullRequestCheck check, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(check);
        var text = $"- {check.Name} ({check.State}) {check.Link}\n";
        if (check.Link is not null && ActionsRun().Match(check.Link) is { Success: true } run)
        {
            var log = await commands.RunAsync("gh", ["run", "view", run.Groups[1].Value, "--repo", repo.GitHubSlug!, "--log-failed"],
                workingDirectory, Timeout, Path.Combine(logsDirectory, $"gh-run-{run.Groups[1].Value}.log"), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (log.Succeeded)
            {
                text += "  Failed step log (tail):\n" + (log.Output.Length > 4000 ? log.Output[^4000..] : log.Output);
            }
        }

        return text;
    }

    public async Task<PipelineRun?> GetLatestPipelineRunAsync(RepoRef repo, string pipeline, string? branch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var args = new List<string> { "run", "list", "--repo", repo.GitHubSlug!, "--workflow", pipeline, "--limit", "1", "--json", "status,conclusion,url" };
        if (branch is not null)
        {
            args.AddRange(["--branch", branch]);
        }

        var runs = await JsonAsync("gh-run-list", args, cancellationToken).ConfigureAwait(false);
        if (runs.GetArrayLength() == 0)
        {
            return null;
        }

        var run = runs[0];
        return new PipelineRun(pipeline, run.GetProperty("status").GetString() ?? "", run.GetProperty("conclusion").GetString(), run.GetProperty("url").GetString(), []);
    }

    private async Task<string> BodyFileAsync(string body, CancellationToken cancellationToken)
    {
        var file = Path.Combine(workingDirectory, $"gh-body-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(file, body, cancellationToken).ConfigureAwait(false);
        return file;
    }

    private async Task<string> RunAsync(string logName, IEnumerable<string> args, CancellationToken cancellationToken)
    {
        var result = await commands.RunAsync("gh", args, workingDirectory, Timeout, Path.Combine(logsDirectory, logName + ".log"), cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? result.StandardOutput
            : throw new InvalidOperationException($"gh {string.Join(' ', args.Take(2))} failed (exit {result.ExitCode}): {result.Output.Trim()}");
    }

    private async Task<JsonElement> JsonAsync(string logName, IEnumerable<string> args, CancellationToken cancellationToken)
    {
        var output = await RunAsync(logName, args, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(output[output.IndexOfAny(['{', '['])..]);
        return doc.RootElement.Clone();
    }

    [GeneratedRegex(@"github\.com/([^/]+/[^/]+)/issues/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex Issue();

    [GeneratedRegex(@"/actions/runs/(\d+)")]
    private static partial Regex ActionsRun();
}
