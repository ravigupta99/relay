using System.Text;
using System.Text.Json;
using Relay.Core.Process;
using static Relay.Core.Connectors.Cli;

namespace Relay.Core.Connectors;

/// <summary>
/// Fetches the tracker items a task file links (Azure DevOps work items, GitHub issues and pull requests) as markdown,
/// verbatim: the text people wrote, the links between items and the discussion, with nothing summarized. Done in code
/// because the requirement lives here: a model asked to copy it costs output tokens for every character and may drop or
/// reword the line that matters. The intake agent still follows what these items link to and judges what is relevant.
/// </summary>
public static class Sources
{
    /// <summary>
    /// The item at <paramref name="url"/> as markdown, or null when Relay does not fetch links of this kind (documentation
    /// pages and the like, which the intake agent fetches). Throws when the item cannot be read.
    /// </summary>
    public static async Task<string?> FetchAsync(CommandRunner commands, string url, string workingDirectory, string log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (Links.WorkItem(url) is { } workItem)
        {
            return await WorkItemAsync(commands, url, workItem, workingDirectory, log, cancellationToken).ConfigureAwait(false);
        }

        return Links.GitHubIssueOrPullRequest(url) is { } item
            ? await GitHubAsync(commands, url, item, workingDirectory, log, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>Fields shown under their own heading, in this order; every other rich-text field follows them.</summary>
    private static readonly string[] MainFields = ["System.Description", "Microsoft.VSTS.Common.AcceptanceCriteria", "Microsoft.VSTS.TCM.ReproSteps"];

    /// <summary>
    /// The work item's text fields as stored (HTML, which agents read as it is), its links with web URLs, and its
    /// comments. Bookkeeping fields (revision, change dates) are left out, so the content, and its hash, changes only
    /// when people change the item.
    /// </summary>
    private static async Task<string> WorkItemAsync(CommandRunner commands, string url, WorkItemRef item, string workingDirectory, string log,
        CancellationToken cancellationToken)
    {
        var org = $"https://dev.azure.com/{item.Org}";
        var json = await JsonAsync(commands, Az, ["boards", "work-item", "show", "--id", item.Id, "--org", org, "--expand", "all", "--output", "json"],
            workingDirectory, log, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var fields = doc.RootElement.GetProperty("fields");
        string? Field(string name) => fields.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null
            ? v.ValueKind == JsonValueKind.Object ? Text(v, "displayName") : v.ToString()
            : null;

        var text = new StringBuilder($"# {Field("System.WorkItemType")} {item.Id}: {Field("System.Title")}\n\n")
            .AppendLine($"Link: {url}")
            .AppendLine($"State: {Field("System.State")}; area {Field("System.AreaPath")}; iteration {Field("System.IterationPath")}; "
                + $"assigned to {Field("System.AssignedTo") ?? "nobody"}; tags {Field("System.Tags") ?? "none"}");

        // Rich-text fields hold the requirement: the standard ones, then any custom field with long or formatted text.
        var rich = MainFields.Where(f => Field(f) is not null)
            .Concat(fields.EnumerateObject().Where(f => f.Value.ValueKind == JsonValueKind.String && !MainFields.Contains(f.Name)
                && f.Name != "System.History" && (f.Value.GetString()!.Length > 200 || f.Value.GetString()!.Contains('<', StringComparison.Ordinal)))
                .Select(f => f.Name));
        foreach (var name in rich)
        {
            text.AppendLine().AppendLine($"## {name}").AppendLine().AppendLine(Field(name));
        }

        if (doc.RootElement.TryGetProperty("relations", out var relations) && relations.ValueKind == JsonValueKind.Array)
        {
            text.AppendLine().AppendLine("## Links").AppendLine();
            foreach (var relation in relations.EnumerateArray())
            {
                var attributes = relation.TryGetProperty("attributes", out var a) ? a : default;
                var target = Text(relation, "url") ?? "";
                // Work item relations carry the REST URL; people and agents open the web page.
                var marker = "/_apis/wit/workItems/";
                var at = target.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (at >= 0)
                {
                    target = $"{org}/_workitems/edit/{target[(at + marker.Length)..]}";
                }

                var comment = Text(attributes, "comment");
                text.AppendLine($"- {Text(attributes, "name") ?? Text(relation, "rel")}: {target}{(string.IsNullOrWhiteSpace(comment) ? "" : $" ({comment})")}");
            }
        }

        var project = Field("System.TeamProject");
        if (project is not null)
        {
            text.Append(await CommentsAsync(commands, org, project, item.Id, workingDirectory, Path.ChangeExtension(log, ".comments.log"), cancellationToken).ConfigureAwait(false));
        }

        return text.ToString();
    }

    /// <summary>
    /// The work item's discussion, oldest first. The comments API is still a preview, so a failure there costs the
    /// discussion only, said in the text, not the item itself.
    /// </summary>
    private static async Task<string> CommentsAsync(CommandRunner commands, string org, string project, string id, string workingDirectory, string log,
        CancellationToken cancellationToken)
    {
        string json;
        try
        {
            json = await JsonAsync(commands, Az, ["devops", "invoke", "--org", org, "--area", "wit", "--resource", "comments",
                "--route-parameters", $"project={project}", $"workItemId={id}", "--api-version", "7.1-preview", "--output", "json"],
                workingDirectory, log, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return $"\n## Comments\n\nRelay could not read the comments ({ex.Message.Split('\n')[0]}).\n";
        }

        using var list = JsonDocument.Parse(json);
        var all = list.RootElement.TryGetProperty("comments", out var c) ? c.EnumerateArray().ToList() : [];
        var text = new StringBuilder();
        if (all.Count > 0)
        {
            text.AppendLine().AppendLine("## Comments");
            foreach (var comment in all.OrderBy(x => Text(x, "createdDate"), StringComparer.Ordinal))
            {
                var author = comment.TryGetProperty("createdBy", out var by) ? Text(by, "displayName") : null;
                text.AppendLine().AppendLine($"### {author} at {Text(comment, "createdDate")}").AppendLine().AppendLine(Text(comment, "text"));
            }
        }

        return text.ToString();
    }

    /// <summary>The properties of gh's issue and pull request JSON that hold people's comments.</summary>
    private static readonly string[] Discussion = ["comments", "reviews"];

    private static async Task<string> GitHubAsync(CommandRunner commands, string url, GitHubItem item, string workingDirectory, string log,
        CancellationToken cancellationToken)
    {
        var json = await JsonAsync(commands, "gh", [item.IsPullRequest ? "pr" : "issue", "view", item.Number, "--repo", item.Repository, "--json",
            item.IsPullRequest ? "title,state,author,body,labels,comments,reviews,baseRefName,headRefName,files" : "title,state,author,body,labels,comments"],
            workingDirectory, log, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string Login(JsonElement e) => e.TryGetProperty("author", out var a) ? Text(a, "login") ?? "" : "";
        var labels = root.TryGetProperty("labels", out var l) ? string.Join(", ", l.EnumerateArray().Select(x => Text(x, "name"))) : "";

        var text = new StringBuilder($"# {(item.IsPullRequest ? "Pull request" : "Issue")} {item.Repository}#{item.Number}: {Text(root, "title")}\n\n")
            .AppendLine($"Link: {url}")
            .AppendLine($"State: {Text(root, "state")}; author {Login(root)}; labels {(labels.Length == 0 ? "none" : labels)}"
                + (item.IsPullRequest ? $"; {Text(root, "headRefName")} into {Text(root, "baseRefName")}" : ""))
            .AppendLine().AppendLine("## Body").AppendLine().AppendLine(Text(root, "body"));

        if (item.IsPullRequest && root.TryGetProperty("files", out var files) && files.GetArrayLength() > 0)
        {
            text.AppendLine().AppendLine("## Files").AppendLine();
            foreach (var file in files.EnumerateArray())
            {
                text.AppendLine($"- {Text(file, "path")} (+{Text(file, "additions")} -{Text(file, "deletions")})");
            }
        }

        // Issue and pull request comments, and pull request reviews that have text, in the order they were written.
        var discussion = Discussion
            .Where(p => root.TryGetProperty(p, out _))
            .SelectMany(p => root.GetProperty(p).EnumerateArray())
            .Where(c => !string.IsNullOrWhiteSpace(Text(c, "body")))
            .OrderBy(c => Text(c, "createdAt") ?? Text(c, "submittedAt"), StringComparer.Ordinal)
            .ToList();
        if (discussion.Count > 0)
        {
            text.AppendLine().AppendLine("## Comments");
            foreach (var comment in discussion)
            {
                text.AppendLine().AppendLine($"### {Login(comment)} at {Text(comment, "createdAt") ?? Text(comment, "submittedAt")}").AppendLine().AppendLine(Text(comment, "body"));
            }
        }

        return text.ToString();
    }
}
