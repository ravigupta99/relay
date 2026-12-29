using System.Text.Json;
using Relay.Core.Process;
using static Relay.Core.Connectors.Cli;

namespace Relay.Core.Connectors;

/// <summary>
/// What Relay writes to a code host when it publishes a target, done in code rather than by an agent: these steps are
/// the same every time, and each one is a governance decision (where the branch goes, that a pull request is a draft,
/// which pull request gets the update) that must not depend on how a model reads its prompt.
/// </summary>
public abstract partial class CodeHost
{
    /// <summary>True when the signed-in account can push branches to the repository itself.</summary>
    public abstract Task<bool> CanPushAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken);

    /// <summary>
    /// The signed-in account's fork of the repository, null when it has none. Throws when the account has a repository of
    /// that name that is not a fork of this one, and on a host where Relay does not contribute through forks.
    /// </summary>
    public abstract Task<Fork?> FindForkAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken);

    /// <summary>Asks the host to fork the repository; the fork appears a moment later (<see cref="FindForkAsync"/>).</summary>
    public abstract Task CreateForkAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken);

    /// <summary>
    /// The newest pull request from <paramref name="branch"/> (pushed to <paramref name="headOwner"/>'s repository when it
    /// is a fork), in any state; null when there is none. Relay looks before it opens one, so a pull request an
    /// interrupted run opened but did not record is updated, not duplicated.
    /// </summary>
    public abstract Task<FoundPullRequest?> FindPullRequestAsync(CommandRunner commands, string? headOwner, string branch,
        string workingDirectory, string logsDirectory, CancellationToken cancellationToken);

    /// <summary>Opens a draft pull request and returns its canonical URL. Relay never opens one ready for review.</summary>
    public abstract Task<string> OpenDraftPullRequestAsync(CommandRunner commands, PullRequestDraft draft, string workingDirectory,
        string logsDirectory, CancellationToken cancellationToken);

    /// <summary>Adds a comment to an open pull request.</summary>
    public abstract Task CommentAsync(CommandRunner commands, string pullRequestUrl, string text, string workingDirectory,
        string logsDirectory, CancellationToken cancellationToken);

    /// <summary>True when a comment on the pull request contains <paramref name="marker"/>. Throws when the host cannot be read.</summary>
    public abstract Task<bool> HasCommentAsync(CommandRunner commands, string pullRequestUrl, string marker, string workingDirectory,
        string logsDirectory, CancellationToken cancellationToken);

    internal sealed partial class GitHub
    {
        public override async Task<bool> CanPushAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) =>
            (await JsonAsync(commands, "gh", ["api", $"repos/{owner}/{repo}", "--jq", ".permissions.push"], workingDirectory,
                Path.Combine(logsDirectory, "gh-permissions.log"), cancellationToken).ConfigureAwait(false)).Trim() == "true";

        /// <summary>
        /// GitHub names a fork after its parent unless that name is taken, so Relay reads {login}/{repo} and checks its
        /// parent is this repository before anything is pushed there.
        /// </summary>
        public override async Task<Fork?> FindForkAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken)
        {
            var login = (await JsonAsync(commands, "gh", ["api", "user", "--jq", ".login"], workingDirectory,
                Path.Combine(logsDirectory, "gh-user.log"), cancellationToken).ConfigureAwait(false)).Trim();
            var read = await commands.RunAsync("gh", ["api", $"repos/{login}/{repo}", "--jq", ".parent.full_name"], workingDirectory,
                Cli.Timeout, Path.Combine(logsDirectory, "gh-fork-parent.log"), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!read.Succeeded)
            {
                return read.Output.Contains("HTTP 404", StringComparison.Ordinal) ? null
                    : throw new InvalidOperationException($"gh could not read {login}/{repo} (exit {read.ExitCode}): {read.Output.Trim()}");
            }

            var parent = read.StandardOutput.Trim();
            return string.Equals(parent, $"{owner}/{repo}", StringComparison.OrdinalIgnoreCase)
                ? new Fork(login, $"https://github.com/{login}/{repo}.git")
                : throw new InvalidOperationException($"{login}/{repo} is not a fork of {owner}/{repo} (its parent is '{(parent.Length == 0 ? "none" : parent)}'). "
                    + $"Rename your fork of {owner}/{repo} to {repo}, or that repository to something else, then run again.");
        }

        /// <summary>gh forks the repository, or reports that the fork exists.</summary>
        public override async Task CreateForkAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) =>
            await JsonAsync(commands, "gh", ["repo", "fork", $"{owner}/{repo}", "--clone=false", "--default-branch-only"], workingDirectory,
                Path.Combine(logsDirectory, "gh-fork.log"), cancellationToken).ConfigureAwait(false);

        public override async Task<FoundPullRequest?> FindPullRequestAsync(CommandRunner commands, string? headOwner, string branch,
            string workingDirectory, string logsDirectory, CancellationToken cancellationToken)
        {
            // gh filters by branch name only; the owner check keeps a same-named branch in someone else's fork out.
            var json = await JsonAsync(commands, "gh", ["pr", "list", "--repo", $"{owner}/{repo}", "--head", branch, "--state", "all",
                "--json", "number,state,headRepositoryOwner", "--limit", "20"], workingDirectory,
                Path.Combine(logsDirectory, "gh-pr-list.log"), cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var match = doc.RootElement.EnumerateArray()
                .Where(pr => string.Equals(Text(pr.GetProperty("headRepositoryOwner"), "login"), headOwner ?? owner, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(pr => pr.GetProperty("number").GetInt32())
                .Select(pr => new FoundPullRequest($"https://github.com/{owner}/{repo}/pull/{pr.GetProperty("number").GetInt32()}",
                    Text(pr, "state") switch { "MERGED" => PullRequestOutcome.Merged, "CLOSED" => PullRequestOutcome.Closed, _ => PullRequestOutcome.Open }))
                .FirstOrDefault();
            return match;
        }

        public override async Task<string> OpenDraftPullRequestAsync(CommandRunner commands, PullRequestDraft draft, string workingDirectory,
            string logsDirectory, CancellationToken cancellationToken)
        {
            var body = await ScratchFileAsync(workingDirectory, "pr-body.md", draft.Body, cancellationToken).ConfigureAwait(false);
            var output = await JsonAsync(commands, "gh", ["pr", "create", "--repo", $"{owner}/{repo}", "--head", $"{draft.HeadOwner ?? owner}:{draft.Branch}",
                "--base", draft.BaseBranch, "--draft", "--title", draft.Title, "--body-file", body], workingDirectory,
                Path.Combine(logsDirectory, "gh-pr-create.log"), cancellationToken).ConfigureAwait(false);
            // gh prints the new pull request's URL as its last line.
            return output.Split('\n').Select(l => PullRequestUrl(l.Trim())).LastOrDefault(u => u is not null)
                ?? throw new InvalidOperationException($"gh pr create printed no pull request URL of {owner}/{repo}: {output.Trim()}");
        }

        public override async Task CommentAsync(CommandRunner commands, string pullRequestUrl, string text, string workingDirectory,
            string logsDirectory, CancellationToken cancellationToken)
        {
            var body = await ScratchFileAsync(workingDirectory, "pr-comment.md", text, cancellationToken).ConfigureAwait(false);
            await JsonAsync(commands, "gh", ["pr", "comment", pullRequestUrl, "--body-file", body], workingDirectory,
                Path.Combine(logsDirectory, "gh-pr-comment.log"), cancellationToken).ConfigureAwait(false);
        }

        /// <summary>A pull request's conversation comments are its issue's comments; every page is read.</summary>
        public override async Task<bool> HasCommentAsync(CommandRunner commands, string pullRequestUrl, string marker, string workingDirectory,
            string logsDirectory, CancellationToken cancellationToken)
        {
            var number = GitHubRepo().Match(pullRequestUrl).Groups["id"] is { Success: true } id ? id.Value
                : throw new InvalidOperationException($"Not a GitHub pull request URL: {pullRequestUrl}");
            var bodies = await JsonAsync(commands, "gh", ["api", $"repos/{owner}/{repo}/issues/{number}/comments", "--paginate", "--jq", ".[].body"],
                workingDirectory, Path.Combine(logsDirectory, "gh-pr-comments.log"), cancellationToken).ConfigureAwait(false);
            return bodies.Contains(marker, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Pull requests and comments go through the REST API (az devops invoke with a JSON file): az repos pr create takes
    /// its description as command-line words, which cmd.exe cannot pass intact when they hold newlines or quotes.
    /// </summary>
    internal sealed partial class AzureDevOps
    {
        private const string ApiVersion = "7.1";

        /// <summary>Azure DevOps exposes no cheap permission read; a push without rights fails with git's own error.</summary>
        public override Task<bool> CanPushAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public override Task<Fork?> FindForkAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"Relay contributes to Azure DevOps repositories through branches only; {repo} would need a fork.");

        public override Task CreateForkAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"Relay contributes to Azure DevOps repositories through branches only; {repo} would need a fork.");

        public override async Task<FoundPullRequest?> FindPullRequestAsync(CommandRunner commands, string? headOwner, string branch,
            string workingDirectory, string logsDirectory, CancellationToken cancellationToken)
        {
            var json = await JsonAsync(commands, Az, ["repos", "pr", "list", "--org", OrgUrl, "--project", project, "--repository", repo,
                "--source-branch", branch, "--status", "all", "--output", "json"], workingDirectory,
                Path.Combine(logsDirectory, "ado-pr-list.log"), cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray()
                .OrderByDescending(pr => pr.GetProperty("pullRequestId").GetInt32())
                .Select(pr => new FoundPullRequest(Url(pr.GetProperty("pullRequestId").GetInt32()), Text(pr, "status") switch
                {
                    "completed" => PullRequestOutcome.Merged,
                    "abandoned" => PullRequestOutcome.Closed,
                    _ => PullRequestOutcome.Open,
                }))
                .FirstOrDefault();
        }

        public override async Task<string> OpenDraftPullRequestAsync(CommandRunner commands, PullRequestDraft draft, string workingDirectory,
            string logsDirectory, CancellationToken cancellationToken)
        {
            var request = JsonSerializer.Serialize(new
            {
                sourceRefName = "refs/heads/" + draft.Branch,
                targetRefName = "refs/heads/" + draft.BaseBranch,
                title = draft.Title,
                // Azure DevOps rejects descriptions over 4000 characters.
                description = draft.Body.Length <= 4000 ? draft.Body : draft.Body[..3990] + "\n\n…",
                isDraft = true,
                workItemRefs = draft.WorkItems.Where(w => string.Equals(w.Org, org, StringComparison.OrdinalIgnoreCase)).Select(w => new { id = w.Id }),
            });
            var created = await InvokeAsync(commands, "POST", "pullRequests", [$"project={project}", $"repositoryId={repo}"], request,
                workingDirectory, Path.Combine(logsDirectory, "ado-pr-create.log"), cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(created);
            return Url(doc.RootElement.GetProperty("pullRequestId").GetInt32());
        }

        /// <summary>
        /// A closed thread (status 4; comment type 1 is text): the comment is a record of what Relay pushed, not something to resolve, so it does not hold a
        /// "comments must be resolved" branch policy.
        /// </summary>
        public override async Task CommentAsync(CommandRunner commands, string pullRequestUrl, string text, string workingDirectory,
            string logsDirectory, CancellationToken cancellationToken)
        {
            var id = AzureDevOpsRepo(pullRequestUrl)?.PullRequestId ?? throw new InvalidOperationException($"Not an Azure DevOps pull request URL: {pullRequestUrl}");
            var request = JsonSerializer.Serialize(new { comments = new[] { new { parentCommentId = 0, content = text, commentType = 1 } }, status = 4 });
            await InvokeAsync(commands, "POST", "pullRequestThreads", [$"project={project}", $"repositoryId={repo}", $"pullRequestId={id}"], request,
                workingDirectory, Path.Combine(logsDirectory, "ado-pr-comment.log"), cancellationToken).ConfigureAwait(false);
        }

        public override async Task<bool> HasCommentAsync(CommandRunner commands, string pullRequestUrl, string marker, string workingDirectory,
            string logsDirectory, CancellationToken cancellationToken)
        {
            var id = AzureDevOpsRepo(pullRequestUrl)?.PullRequestId ?? throw new InvalidOperationException($"Not an Azure DevOps pull request URL: {pullRequestUrl}");
            var json = await InvokeAsync(commands, "GET", "pullRequestThreads", [$"project={project}", $"repositoryId={repo}", $"pullRequestId={id}"], null,
                workingDirectory, Path.Combine(logsDirectory, "ado-pr-threads.log"), cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("value").EnumerateArray()
                .SelectMany(thread => thread.TryGetProperty("comments", out var comments) ? comments.EnumerateArray() : Enumerable.Empty<JsonElement>())
                .Any(comment => Text(comment, "content")?.Contains(marker, StringComparison.Ordinal) == true);
        }

        private string Url(int id) => $"{OrgUrl}/{Uri.EscapeDataString(project)}/_git/{Uri.EscapeDataString(repo)}/pullrequest/{id}";

        /// <summary>A REST call; <paramref name="body"/> is sent from a file, for a method that takes one.</summary>
        private async Task<string> InvokeAsync(CommandRunner commands, string method, string resource, string[] routeParameters, string? body,
            string workingDirectory, string log, CancellationToken cancellationToken)
        {
            string[] input = body is null ? [] : ["--in-file", await ScratchFileAsync(workingDirectory, resource + ".json", body, cancellationToken).ConfigureAwait(false)];
            return await JsonAsync(commands, Az, ["devops", "invoke", "--org", OrgUrl, "--area", "git", "--resource", resource,
                "--route-parameters", .. routeParameters, "--http-method", method, .. input, "--api-version", ApiVersion, "--output", "json"],
                workingDirectory, log, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <param name="Owner">The account that owns the fork, the head owner of pull requests from it.</param>
/// <param name="CloneUrl">Where Relay pushes the branch.</param>
public sealed record Fork(string Owner, string CloneUrl);

public sealed record FoundPullRequest(string Url, PullRequestOutcome Outcome);

/// <summary>An Azure DevOps work item, which a pull request in the same organization links to.</summary>
public sealed record WorkItemRef(string Org, string Id);

/// <param name="HeadOwner">The fork owner when the branch is in a fork; null for a branch in the repository itself.</param>
/// <param name="WorkItems">Work items to link; a host links only those it can (Azure DevOps, same organization).</param>
public sealed record PullRequestDraft(string Title, string Body, string? HeadOwner, string Branch, string BaseBranch, IReadOnlyList<WorkItemRef> WorkItems);
