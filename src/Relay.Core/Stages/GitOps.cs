using Relay.Core.Process;

namespace Relay.Core.Stages;

/// <summary>Deterministic git operations performed by the engine (never by agents).</summary>
public sealed class GitOps
{
    private static readonly TimeSpan Short = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(90);
    private readonly CommandRunner _commands;
    private readonly string _logs;

    public GitOps(CommandRunner commands, string logsDirectory)
    {
        _commands = commands;
        _logs = logsDirectory;
    }

    public Task<CommandResult> GitAsync(string workingDirectory, string logName, TimeSpan? timeout, params string[] args) =>
        _commands.RunAsync("git", args, workingDirectory, timeout ?? Short, Path.Combine(_logs, logName + ".log"));

    /// <summary>
    /// The shared clone for a repository (blobless history), fetched up to date. Relay never works in it directly:
    /// each run and target gets its own worktree from it (<see cref="AddWorktreeAsync"/>).
    /// </summary>
    public async Task<string> EnsureCloneAsync(string repoUrl, string workspaceRoot, string targetId)
    {
        var path = Path.Combine(workspaceRoot, RepositoryName(repoUrl));
        if (Directory.Exists(Path.Combine(path, ".git")))
        {
            var remote = await GitAsync(path, $"git-remote-{targetId}", null, "remote", "get-url", "origin").ConfigureAwait(false);
            if (!remote.Succeeded || !SameRepo(remote.Output.Trim(), repoUrl))
            {
                throw new InvalidOperationException($"'{path}' exists but its origin is not {repoUrl}.");
            }

            var fetch = await GitAsync(path, $"git-fetch-{targetId}", Long, "fetch", "origin", "--prune").ConfigureAwait(false);
            EnsureOk(fetch, "git fetch");
            return path;
        }

        Directory.CreateDirectory(workspaceRoot);
        // No working tree: Relay never works in the shared clone, only in per-run worktrees made from it.
        var clone = await GitAsync(workspaceRoot, $"git-clone-{targetId}", Long, "clone", "--filter=blob:none", "--no-checkout", "--config", "core.longpaths=true", repoUrl, path).ConfigureAwait(false);
        EnsureOk(clone, "git clone");
        return path;
    }

    /// <summary>
    /// A separate checkout of <paramref name="branch"/> for one run and target, so runs never share a working tree and
    /// the developer's own checkouts are untouched. Reuses the worktree when it already exists (resume). The branch
    /// tracks the remote branch when it exists, otherwise it is created from <paramref name="baseBranch"/>.
    /// </summary>
    public async Task AddWorktreeAsync(string source, string worktree, string branch, string? baseBranch, string targetId)
    {
        if (File.Exists(Path.Combine(worktree, ".git")))
        {
            return;
        }

        await GitAsync(source, $"git-worktree-prune-{targetId}", null, "worktree", "prune").ConfigureAwait(false);
        Directory.CreateDirectory(Path.GetDirectoryName(worktree)!);
        var localExists = (await GitAsync(source, $"git-revparse-{targetId}", null, "rev-parse", "--verify", "--quiet", "refs/heads/" + branch).ConfigureAwait(false)).Succeeded;
        var remoteExists = (await GitAsync(source, $"git-lsremote-{targetId}", null, "ls-remote", "--exit-code", "--heads", "origin", branch).ConfigureAwait(false)).Succeeded;
        string[] args = localExists ? ["worktree", "add", worktree, branch]
            : remoteExists ? ["worktree", "add", "--track", "-b", branch, worktree, "origin/" + branch]
            : ["worktree", "add", "--no-track", "-b", branch, worktree, "origin/" + (baseBranch ?? await DefaultBranchAsync(source, targetId).ConfigureAwait(false))];
        EnsureOk(await GitAsync(source, $"git-worktree-add-{targetId}", Long, args).ConfigureAwait(false),
            $"git worktree add (if '{branch}' is checked out in another folder, switch that folder to another branch first)");
    }

    /// <summary>A throwaway checkout of <paramref name="commit"/>, on no branch (CheckBaseline).</summary>
    public async Task AddDetachedWorktreeAsync(string source, string worktree, string commit, string targetId)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(worktree)!);
        EnsureOk(await GitAsync(source, $"git-worktree-add-base-{targetId}", Long, "worktree", "add", "--detach", "--force", worktree, commit).ConfigureAwait(false),
            "git worktree add --detach");
    }

    /// <summary>Removes a throwaway worktree with whatever it holds (check output, virtual environments); a no-op when it is gone.</summary>
    public async Task RemoveWorktreeForcedAsync(string source, string worktree, string targetId)
    {
        if (Directory.Exists(worktree))
        {
            await GitAsync(source, $"git-worktree-remove-base-{targetId}", Long, "worktree", "remove", "--force", "--force", worktree).ConfigureAwait(false);
            Engine.RelayEngine.TryDelete(worktree);
        }

        await GitAsync(source, $"git-worktree-prune-{targetId}", null, "worktree", "prune").ConfigureAwait(false);
    }

    /// <summary>Removes a worktree that is clean and whose commits are pushed; keeps it otherwise. The branch stays.</summary>
    public async Task<bool> RemoveWorktreeAsync(string source, string worktree, string targetId)
    {
        if (!Directory.Exists(worktree) || !await IsCleanAsync(worktree, targetId).ConfigureAwait(false))
        {
            return false;
        }

        return (await GitAsync(source, $"git-worktree-remove-{targetId}", null, "worktree", "remove", worktree).ConfigureAwait(false)).Succeeded;
    }

    public async Task<string> HeadAsync(string path, string targetId)
    {
        var head = await GitAsync(path, $"git-head-{targetId}", null, "rev-parse", "HEAD").ConfigureAwait(false);
        EnsureOk(head, "git rev-parse");
        return head.Output.Trim();
    }

    /// <summary>Commits anything the agent left uncommitted, so verification and publish see one state.</summary>
    public async Task<bool> CommitPendingAsync(string path, string targetId, string message)
    {
        var status = await GitAsync(path, $"git-status-{targetId}", null, "status", "--porcelain").ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(status.Output))
        {
            return false;
        }

        EnsureOk(await GitAsync(path, $"git-add-{targetId}", null, "add", "-A").ConfigureAwait(false), "git add");
        EnsureOk(await GitAsync(path, $"git-commit-{targetId}", null, "commit", "-m", message).ConfigureAwait(false), "git commit");
        return true;
    }

    /// <summary>
    /// True when <paramref name="branch"/> is missing on <paramref name="remote"/> or already contained in
    /// <paramref name="commit"/> (a safe fast-forward push).
    /// </summary>
    public async Task<bool> RemoteIsAncestorAsync(string path, string remote, string branch, string commit, string targetId)
    {
        await GitAsync(path, $"git-fetch-branch-{targetId}", Long, "fetch", remote, branch).ConfigureAwait(false);
        var head = await GitAsync(path, $"git-remotehead-{targetId}", null, "rev-parse", "--verify", "--quiet", $"{remote}/{branch}").ConfigureAwait(false);
        if (!head.Succeeded)
        {
            return true;
        }

        return (await GitAsync(path, $"git-ancestor-{targetId}", null, "merge-base", "--is-ancestor", $"{remote}/{branch}", commit).ConfigureAwait(false)).Succeeded;
    }

    /// <summary>
    /// True when <paramref name="commit"/> is on <paramref name="branch"/> as <paramref name="remote"/> has it now, false
    /// when it is not or the branch does not exist there. Throws when the remote cannot be read, which proves nothing.
    /// </summary>
    public async Task<bool> RemoteContainsAsync(string path, string remote, string branch, string commit, string targetId)
    {
        var heads = await GitAsync(path, $"git-lsremote-{remote}-{targetId}", Short, "ls-remote", remote, "refs/heads/" + branch).ConfigureAwait(false);
        EnsureOk(heads, $"git ls-remote {remote}");
        var head = heads.StandardOutput.Split('\t', 2)[0].Trim();
        if (head.Length == 0)
        {
            return false;
        }

        if (head == commit)
        {
            return true;
        }

        EnsureOk(await GitAsync(path, $"git-fetch-branch-{targetId}", Long, "fetch", remote, $"+refs/heads/{branch}:refs/remotes/{remote}/{branch}").ConfigureAwait(false),
            $"git fetch {remote} {branch}");
        return await IsAncestorAsync(path, commit, $"{remote}/{branch}", targetId).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"git cannot tell whether {commit[..8]} is on {remote}/{branch}; see logs/git-isancestor-{targetId}.log.");
    }

    /// <summary>Adds the remote <paramref name="name"/> to the shared clone, or points it at <paramref name="url"/> when it differs.</summary>
    public async Task EnsureRemoteAsync(string source, string name, string url, string targetId)
    {
        var current = await GitAsync(source, $"git-remote-{name}-{targetId}", null, "remote", "get-url", name).ConfigureAwait(false);
        if (current.Succeeded && SameRepo(current.Output.Trim(), url))
        {
            return;
        }

        EnsureOk(await GitAsync(source, $"git-remote-set-{name}-{targetId}", null, current.Succeeded ? ["remote", "set-url", name, url] : ["remote", "add", name, url]).ConfigureAwait(false),
            $"git remote {name}");
    }

    /// <summary>
    /// True when <paramref name="commit"/> is in the history of <paramref name="reference"/>, false when it is not, null
    /// when git cannot tell (for example the reference does not exist).
    /// </summary>
    public async Task<bool?> IsAncestorAsync(string path, string commit, string reference, string targetId) =>
        (await GitAsync(path, $"git-isancestor-{targetId}", null, "merge-base", "--is-ancestor", commit, reference).ConfigureAwait(false)).ExitCode switch
        {
            0 => true,
            1 => false,
            _ => null,
        };

    public async Task<string> DefaultBranchAsync(string path, string targetId)
    {
        var head = await GitAsync(path, $"git-defaultbranch-{targetId}", null, "symbolic-ref", "--short", "refs/remotes/origin/HEAD").ConfigureAwait(false);
        return head.Succeeded ? head.Output.Trim().Replace("origin/", "", StringComparison.Ordinal) : "main";
    }

    /// <summary>
    /// The run's own commits between two commits: first-parent, without merges. A merge (for example of main into the
    /// work branch) brings in upstream code that is not part of the change, so the reviewer and the change guards skip it.
    /// </summary>
    private static readonly string[] OwnCommits = ["--first-parent", "--no-merges"];

    /// <summary>Files the run's own commits change, with a short stat, for the reviewer.</summary>
    public async Task<string> ChangedFilesAsync(string path, string from, string to, string targetId)
    {
        var log = await GitAsync(path, $"git-changes-{targetId}", null, ["log", .. OwnCommits, "--format=%h %s", "--stat=160", "--stat-count=200", $"{from}..{to}"]).ConfigureAwait(false);
        EnsureOk(log, "git log");
        return log.StandardOutput.Trim();
    }

    /// <summary>Files the run's own commits touch, both paths of a rename (forward slashes).</summary>
    private async Task<HashSet<string>> OwnFilesAsync(string path, string from, string to, string targetId)
    {
        var log = await GitAsync(path, $"git-ownfiles-{targetId}", null, ["log", .. OwnCommits, "--name-only", "--no-renames", "--format=", $"{from}..{to}"]).ConfigureAwait(false);
        EnsureOk(log, "git log");
        return log.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Lines the change adds: the net diff between two commits, limited to files the run's own commits touch, so code
    /// a merge brought in does not count and a line added and later removed does not either.
    /// </summary>
    public async Task<IReadOnlyList<(string File, string Line)>> AddedLinesAsync(string path, string from, string to, string targetId)
    {
        var own = await OwnFilesAsync(path, from, to, targetId).ConfigureAwait(false);
        var diff = await _commands.RunAsync("git", ["diff", "--unified=0", "--no-color", "--no-ext-diff", $"{from}..{to}"], path, Short).ConfigureAwait(false);
        EnsureOk(diff, "git diff");
        var added = new List<(string, string)>();
        var file = "";
        foreach (var line in diff.StandardOutput.Split('\n'))
        {
            if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                file = line.StartsWith("+++ b/", StringComparison.Ordinal) ? line[6..].TrimEnd('\r') : "";
            }
            else if (line.StartsWith('+') && file.Length > 0 && own.Contains(file))
            {
                added.Add((file, line[1..].TrimEnd('\r')));
            }
        }

        return added;
    }

    /// <summary>
    /// Files the change deletes (net, between two commits) that the run's own commits touched; renamed or moved files
    /// are not deletions (forward slashes).
    /// </summary>
    public async Task<IReadOnlyList<string>> DeletedFilesAsync(string path, string from, string to, string targetId)
    {
        var own = await OwnFilesAsync(path, from, to, targetId).ConfigureAwait(false);
        var diff = await GitAsync(path, $"git-deleted-{targetId}", null, "diff", "--name-only", "--diff-filter=D", "--find-renames", $"{from}..{to}").ConfigureAwait(false);
        EnsureOk(diff, "git diff");
        return diff.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(own.Contains).ToList();
    }
    /// <summary>
    /// Files the change adds, modifies or deletes (net, between two commits) that the run's own commits touched; a
    /// rename counts as both paths (forward slashes).
    /// </summary>
    public async Task<IReadOnlyList<string>> ChangedOwnFilesAsync(string path, string from, string to, string targetId)
    {
        var own = await OwnFilesAsync(path, from, to, targetId).ConfigureAwait(false);
        var diff = await GitAsync(path, $"git-changed-{targetId}", null, "diff", "--name-only", "--no-renames", $"{from}..{to}").ConfigureAwait(false);
        EnsureOk(diff, "git diff");
        return diff.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(own.Contains).ToList();
    }

    /// <summary>Puts the checkout back to <paramref name="commit"/>, dropping uncommitted and untracked (not ignored) files.</summary>
    public async Task ResetToAsync(string path, string commit, string targetId)
    {
        EnsureOk(await GitAsync(path, $"git-reset-{targetId}", null, "reset", "--hard", commit).ConfigureAwait(false), "git reset");
        EnsureOk(await GitAsync(path, $"git-clean-{targetId}", null, "clean", "-fd").ConfigureAwait(false), "git clean");
    }

    public async Task<bool> IsCleanAsync(string path, string targetId) =>
        string.IsNullOrWhiteSpace((await GitAsync(path, $"git-status-{targetId}", null, "status", "--porcelain").ConfigureAwait(false)).Output);

    /// <summary>True when two commits have the same content (no net change between them).</summary>
    public async Task<bool> SameContentAsync(string path, string from, string to, string targetId) =>
        (await GitAsync(path, $"git-samecontent-{targetId}", null, "diff", "--quiet", from, to).ConfigureAwait(false)).ExitCode == 0;

    /// <summary>The last segment of a clone URL without ".git": the shared clone's folder name.</summary>
    internal static string RepositoryName(string repoUrl)
    {
        var url = Normalize(repoUrl);
        return Uri.UnescapeDataString(url[(url.LastIndexOf('/') + 1)..]);
    }

    private static bool SameRepo(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string url) =>
        url.Trim().TrimEnd('/', '\\').Replace('\\', '/').Replace(".git", "", StringComparison.OrdinalIgnoreCase);

    internal static void EnsureOk(CommandResult result, string what)
    {
        if (!result.Succeeded)
        {
            var tail = result.Output.Length > 800 ? result.Output[^800..] : result.Output;
            throw new InvalidOperationException($"{what} failed (exit {result.ExitCode}): {tail.Trim()}");
        }
    }
}
