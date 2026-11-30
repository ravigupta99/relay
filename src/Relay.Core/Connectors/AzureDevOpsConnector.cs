using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Relay.Core.Process;

namespace Relay.Core.Connectors;

/// <summary>
/// Azure DevOps through the az CLI (azure-devops extension): Boards work items, Repos pull requests, PR policies and
/// statuses, Pipelines builds (timeline and logs) and classic releases. Uses the developer's own az sign-in.
/// </summary>
internal sealed partial class AzureDevOpsConnector(CommandRunner commands, string workingDirectory, string logsDirectory, string? org) : IConnector
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    public async Task<WorkItem> ReadWorkItemAsync(string reference, CancellationToken cancellationToken)
    {
        var args = new List<string> { "boards", "work-item", "show", "--id", reference };
        args.AddRange(Org(org));
        var fields = (await JsonAsync("ado-workitem", args, cancellationToken).ConfigureAwait(false)).GetProperty("fields");
        string Field(string name) => fields.TryGetProperty(name, out var v) ? v.ToString() : "";
        var tags = Field("System.Tags").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new WorkItem(Field("System.Title"), Field("System.WorkItemType"), tags, HtmlToText(Field("System.Description")),
            HtmlToText(Field("Microsoft.VSTS.Common.AcceptanceCriteria")), $"ADO work item {reference}");
    }

    public async Task<string> CreatePullRequestAsync(RepoRef repo, PullRequestRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(request);
        var args = new List<string>
        {
            "repos", "pr", "create", "--project", repo.Project!, "--repository", repo.Name, "--source-branch", request.SourceBranch,
            "--draft", "true", "--title", request.Title, "--description", Truncate(request.Body, 3900),
        };
        args.AddRange(Org(repo.AdoOrg));
        if (request.TargetBranch is not null)
        {
            args.AddRange(["--target-branch", request.TargetBranch]);
        }

        // Linking the work item satisfies the common "work item linking" branch policy.
        if (request.WorkItemId is not null)
        {
            args.AddRange(["--work-items", request.WorkItemId]);
        }

        var pr = await JsonAsync("ado-pr-create", args, cancellationToken).ConfigureAwait(false);
        return pr.GetProperty("pullRequestId").ToString();
    }

    public async Task CommentAsync(RepoRef repo, string pullRequest, string body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var file = Path.Combine(workingDirectory, $"ado-comment-{Guid.NewGuid():N}.json");
        // Posted as a closed thread: informational, so it never blocks a "comments must be resolved" policy.
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new
        {
            comments = new[] { new { parentCommentId = 0, content = body, commentType = 1 } },
            status = "closed",
        }), cancellationToken).ConfigureAwait(false);
        await JsonAsync("ado-pr-comment", [.. Invoke(repo, "git", "pullRequestThreads", $"pullRequestId={pullRequest}"), "--http-method", "POST", "--in-file", file],
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PullRequestStatus> GetPullRequestAsync(RepoRef repo, string pullRequest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var pr = await JsonAsync("ado-pr-show", ["repos", "pr", "show", "--id", pullRequest, .. Org(repo.AdoOrg)], cancellationToken).ConfigureAwait(false);
        var state = pr.GetProperty("status").GetString() + (pr.TryGetProperty("isDraft", out var draft) && draft.GetBoolean() ? " (draft)" : "");
        var approvals = pr.GetProperty("reviewers").EnumerateArray()
            .Where(r => r.GetProperty("vote").GetInt32() >= 5)
            .Select(r => r.GetProperty("displayName").GetString() ?? "")
            .ToList();

        var threads = await JsonAsync("ado-pr-threads", Invoke(repo, "git", "pullRequestThreads", $"pullRequestId={pullRequest}"), cancellationToken).ConfigureAwait(false);
        var open = threads.GetProperty("value").EnumerateArray()
            .Where(t => t.TryGetProperty("status", out var s) && s.GetString() == "active")
            .Select(t => t.GetProperty("comments")[0])
            .Where(c => c.GetProperty("commentType").GetString() != "system")
            .Select(c => $"{c.GetProperty("author").GetProperty("displayName").GetString()}: {Truncate(c.GetProperty("content").GetString() ?? "", 200)}")
            .ToList();

        var checks = new List<PullRequestCheck>();
        var policies = await JsonAsync("ado-pr-policies", ["repos", "pr", "policy", "list", "--id", pullRequest, .. Org(repo.AdoOrg)], cancellationToken).ConfigureAwait(false);
        foreach (var policy in policies.EnumerateArray().Where(p => p.GetProperty("configuration").GetProperty("type").GetProperty("displayName").GetString() == "Build"))
        {
            var settings = policy.GetProperty("configuration").GetProperty("settings");
            var name = settings.TryGetProperty("displayName", out var n) && n.GetString() is { Length: > 0 } dn ? dn : $"build policy {settings.GetProperty("buildDefinitionId")}";
            var buildId = policy.TryGetProperty("context", out var ctx) && ctx.ValueKind == JsonValueKind.Object && ctx.TryGetProperty("buildId", out var b) ? b.ToString() : null;
            if (PolicyState(policy.GetProperty("status").GetString()) is { } policyState)
            {
                checks.Add(new PullRequestCheck(name, policyState, buildId is null ? null : BuildLink(repo, buildId), IsCi: true));
            }
        }

        // Status checks posted by pipelines and services: only the PR's latest iteration (push) counts, latest per context.
        var iterations = await JsonAsync("ado-pr-iterations", Invoke(repo, "git", "pullRequestIterations", $"pullRequestId={pullRequest}"), cancellationToken).ConfigureAwait(false);
        var latestIteration = iterations.GetProperty("value").EnumerateArray().Select(i => i.GetProperty("id").GetInt32()).DefaultIfEmpty(0).Max();
        var statuses = await JsonAsync("ado-pr-statuses", Invoke(repo, "git", "pullRequestStatuses", $"pullRequestId={pullRequest}"), cancellationToken).ConfigureAwait(false);
        foreach (var latest in statuses.GetProperty("value").EnumerateArray()
            .Where(s => !s.TryGetProperty("iterationId", out var iteration) || iteration.ValueKind != JsonValueKind.Number || iteration.GetInt32() >= latestIteration)
            .GroupBy(s => $"{Text(s.GetProperty("context"), "genre")}/{Text(s.GetProperty("context"), "name")}".Trim('/'))
            .Select(g => (Name: g.Key, Status: g.OrderBy(s => s.GetProperty("id").GetInt32()).Last())))
        {
            var link = Text(latest.Status, "targetUrl");
            if (StatusState(Text(latest.Status, "state")) is { } statusState)
            {
                checks.Add(new PullRequestCheck(latest.Name, statusState, link, IsCi: link?.Contains("buildId=", StringComparison.OrdinalIgnoreCase) == true));
            }
        }

        return new PullRequestStatus(state, approvals, open, checks);
    }

    public async Task<string> GetFailureDetailsAsync(RepoRef repo, PullRequestCheck check, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(check);
        var sb = new StringBuilder($"- {check.Name} ({check.State}) {check.Link}\n");
        if (check.Link is null || BuildId().Match(check.Link) is not { Success: true } match)
        {
            return sb.ToString();
        }

        var buildId = match.Groups[1].Value;
        var timeline = await JsonAsync($"ado-timeline-{buildId}", Invoke(repo, "build", "timeline", $"buildId={buildId}"), cancellationToken).ConfigureAwait(false);
        var failedTasks = timeline.GetProperty("records").EnumerateArray()
            .Where(r => Text(r, "result") == "failed" && Text(r, "type") == "Task")
            .Take(3)
            .ToList();
        foreach (var task in failedTasks)
        {
            sb.AppendLine($"  Failed step: {Text(task, "name")}");
            if (task.TryGetProperty("issues", out var issues) && issues.ValueKind == JsonValueKind.Array)
            {
                foreach (var issue in issues.EnumerateArray().Take(5))
                {
                    sb.AppendLine("    " + Truncate(Text(issue, "message") ?? "", 600));
                }
            }

            if (task.TryGetProperty("log", out var log) && log.ValueKind == JsonValueKind.Object)
            {
                sb.AppendLine("    Log (tail):").AppendLine(await LogTailAsync(repo, buildId, log.GetProperty("id").ToString(), cancellationToken).ConfigureAwait(false));
            }
        }

        return Truncate(sb.ToString(), 8000);
    }

    public async Task<PipelineRun?> GetLatestPipelineRunAsync(RepoRef repo, string pipeline, string? branch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var scope = new List<string> { "--project", repo.Project! };
        scope.AddRange(Org(repo.AdoOrg));

        var definition = await TryJsonAsync("ado-pipeline-show", ["pipelines", "show", "--name", pipeline, .. scope], cancellationToken).ConfigureAwait(false);
        if (definition is { } yaml)
        {
            List<string> args = ["pipelines", "runs", "list", "--pipeline-ids", yaml.GetProperty("id").ToString(), "--top", "1", .. scope];
            if (branch is not null)
            {
                args.AddRange(["--branch", branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch]);
            }

            var runs = await JsonAsync("ado-pipeline-runs", args, cancellationToken).ConfigureAwait(false);
            if (runs.GetArrayLength() == 0)
            {
                return null;
            }

            var run = runs[0];
            var id = run.GetProperty("id").ToString();
            var timeline = await TryJsonAsync($"ado-timeline-{id}", Invoke(repo, "build", "timeline", $"buildId={id}"), cancellationToken).ConfigureAwait(false);
            var stages = new List<string>();
            if (timeline is not null)
            {
                stages.AddRange(timeline.Value.GetProperty("records").EnumerateArray()
                    .Where(r => Text(r, "type") == "Stage")
                    .OrderBy(r => r.GetProperty("order").GetInt32())
                    .Select(r => $"{Text(r, "name")}: {Text(r, "result") ?? Text(r, "state")}"));
            }

            return new PipelineRun(pipeline, Text(run, "status") ?? "", Text(run, "result"), BuildLink(repo, id), stages);
        }

        var releases = await TryJsonAsync("ado-release-definition", ["pipelines", "release", "definition", "list", "--name", pipeline, .. scope], cancellationToken).ConfigureAwait(false);
        if (releases is not { } defs || defs.GetArrayLength() == 0)
        {
            return null;
        }

        var list = await JsonAsync("ado-releases", ["pipelines", "release", "list", "--definition-id", defs[0].GetProperty("id").ToString(), "--top", "1", .. scope], cancellationToken).ConfigureAwait(false);
        if (list.GetArrayLength() == 0)
        {
            return null;
        }

        var release = await JsonAsync("ado-release-show", ["pipelines", "release", "show", "--id", list[0].GetProperty("id").ToString(), .. scope], cancellationToken).ConfigureAwait(false);
        var environments = release.GetProperty("environments").EnumerateArray().Select(e => $"{Text(e, "name")}: {Text(e, "status")}").ToList();
        var web = release.TryGetProperty("_links", out var links) && links.TryGetProperty("web", out var w) ? Text(w, "href") : null;
        return new PipelineRun(pipeline, Text(release, "status") ?? "", null, web, environments);
    }

    private async Task<string> LogTailAsync(RepoRef repo, string buildId, string logId, CancellationToken cancellationToken)
    {
        var logs = await TryJsonAsync($"ado-logs-{buildId}", Invoke(repo, "build", "logs", $"buildId={buildId}"), cancellationToken).ConfigureAwait(false);
        var lineCount = logs?.GetProperty("value").EnumerateArray().FirstOrDefault(l => l.GetProperty("id").ToString() == logId) is { ValueKind: JsonValueKind.Object } entry
            ? entry.GetProperty("lineCount").GetInt32()
            : 0;
        var log = await TryJsonAsync($"ado-log-{buildId}-{logId}",
            [.. Invoke(repo, "build", "logs", $"buildId={buildId}", $"logId={logId}"), "--query-parameters", $"startLine={Math.Max(1, lineCount - 60)}"],
            cancellationToken).ConfigureAwait(false);
        return log is { } l ? string.Join('\n', l.GetProperty("value").EnumerateArray().Select(v => v.GetString())) : "(log unavailable)";
    }

    /// <summary>az devops invoke for REST resources the az commands do not cover.</summary>
    private static List<string> Invoke(RepoRef repo, string area, string resource, params string[] route)
    {
        var args = new List<string> { "devops", "invoke", "--area", area, "--resource", resource, "--api-version", "7.1", "--route-parameters", $"project={repo.Project}" };
        if (area == "git")
        {
            args.Add($"repositoryId={repo.Name}");
        }

        args.AddRange(route);
        args.AddRange(Org(repo.AdoOrg));
        return args;
    }

    private static IEnumerable<string> Org(string? organization) => organization is null ? [] : ["--org", organization];

    private static string BuildLink(RepoRef repo, string buildId) => $"{repo.AdoOrg}/{Uri.EscapeDataString(repo.Project!)}/_build/results?buildId={buildId}";

    private static CheckState? PolicyState(string? status) => status switch
    {
        "approved" => CheckState.Passed,
        "rejected" or "broken" => CheckState.Failed,
        "queued" or "running" => CheckState.Pending,
        _ => null,
    };

    private static CheckState? StatusState(string? state) => state switch
    {
        "succeeded" => CheckState.Passed,
        "failed" or "error" => CheckState.Failed,
        "pending" or "notSet" or null or "" => CheckState.Pending,
        _ => null,
    };

    private async Task<JsonElement> JsonAsync(string logName, IEnumerable<string> args, CancellationToken cancellationToken) =>
        await TryJsonAsync(logName, args, cancellationToken, required: true).ConfigureAwait(false) ?? default;

    private async Task<JsonElement?> TryJsonAsync(string logName, IEnumerable<string> args, CancellationToken cancellationToken, bool required = false)
    {
        var result = await commands.RunAsync("az", [.. args, "--output", "json"], workingDirectory, Timeout,
            Path.Combine(logsDirectory, logName + ".log"), cancellationToken: cancellationToken).ConfigureAwait(false);
        var start = result.StandardOutput.IndexOfAny(['{', '[']);
        if (!result.Succeeded || start < 0)
        {
            return required
                ? throw new InvalidOperationException($"az {string.Join(' ', args.Take(3))} failed (exit {result.ExitCode}): {Truncate(result.Output.Trim(), 600)}")
                : null;
        }

        using var doc = JsonDocument.Parse(result.StandardOutput[start..]);
        return doc.RootElement.Clone();
    }

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    private static string Truncate(string text, int length) => text.Length > length ? text[..length] + "…" : text;

    private static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return "";
        }

        var text = Tags().Replace(BlockTags().Replace(html, "\n"), "");
        return MultiBlank().Replace(WebUtility.HtmlDecode(text), "\n\n").Trim();
    }

    [GeneratedRegex(@"buildId=(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex BuildId();

    [GeneratedRegex(@"<\s*(br|/p|/div|/li|/h\d)\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTags();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\n\s*\n\s*\n+")]
    private static partial Regex MultiBlank();
}
