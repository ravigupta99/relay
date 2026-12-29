using Relay.Core.Connectors;
using Relay.Core.Runs;
using Relay.Core.Stages;

namespace Relay.Core.Engine;

/// <summary>
/// The one place Relay writes outside the run folder and the checkouts (DESIGN "Foundation contracts: one boundary for
/// every outbound write"): forks, pushes, and opening and commenting on pull requests. Stages make these writes only
/// here, and a new kind of write is added here. Each write is checked against policy, journaled in run.json as intended
/// before it is made, and marked done once the host confirmed it; an attempt that failed or timed out is marked unknown,
/// since the host may have done it anyway. A write left intended (Relay stopped during it) or unknown is reconciled when
/// the run comes to it again, by reading the host: one the read shows done is marked done; one it shows not done is made
/// again; one the read cannot settle is not made again but asked about, as a question for its target.
/// </summary>
public sealed class OutboundWrites(StageContext context)
{
    private const string MakeAgain = "make it again";
    private const string AlreadyThere = "it is there";

    private RunState State => context.State;

    /// <summary>True when Relay's push of <paramref name="commit"/> to the target's branch is done; false for no commit.</summary>
    public bool Pushed(string targetId, string? commit) => commit is not null && IsDone(PushKey(targetId, commit));

    /// <summary>True when the target's pull request shows <paramref name="commit"/>: Relay opened it there, or commented about it.</summary>
    public bool PullRequestUpdated(string targetId, string commit) =>
        IsDone(OpenKey(targetId, commit)) || IsDone(CommentKey(targetId, commit));

    /// <summary>True when an attempt to open the target's pull request for <paramref name="commit"/> is journaled but not confirmed.</summary>
    public bool OpeningPullRequest(string targetId, string commit) => Entry(OpenKey(targetId, commit)) is { Status: not WriteStatus.Done };

    /// <summary>
    /// The signed-in account's fork of the target's repository, created when it does not exist yet, to receive the push
    /// of the target's branch (so policy must allow that push first). A host asked to fork again reports the fork it
    /// already has, so an attempt with an unknown outcome is simply made again.
    /// </summary>
    public async Task<Fork> ForkAsync(TargetDefinition target, TargetRecord record, CodeHost host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(host);
        EnsurePushAllowed(target, record.Branch!);
        var key = $"fork:{target.Id}";
        var fork = await host.FindForkAsync(context.Commands, context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false);
        if (fork is not null)
        {
            if (Entry(key) is { Status: not WriteStatus.Done })
            {
                MarkDone(key, $"{target.Id}: forked {target.Repo} to {fork.Owner}");
            }

            return fork;
        }

        await MakeAsync(key, $"{target.Id}: fork {target.Repo}", async () =>
        {
            await host.CreateForkAsync(context.Commands, context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false);
            fork = await WaitForForkAsync(host, target, cancellationToken).ConfigureAwait(false);
            return $"{target.Id}: forked {target.Repo} to {fork.Owner}";
        }).ConfigureAwait(false);
        return fork!;
    }

    /// <summary>
    /// Pushes the target's head to its branch on <paramref name="remote"/> (<paramref name="owner"/> names a fork's owner
    /// in the record), fast-forward only. Reconciling reads the remote branch, which shows exactly whether the commit is there.
    /// </summary>
    public async Task PushAsync(TargetDefinition target, TargetRecord record, string remote, string? owner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(record);
        var branch = record.Branch!;
        var head = record.HeadCommit!;
        var key = PushKey(target.Id, head);
        if (IsDone(key))
        {
            return;
        }

        EnsurePushAllowed(target, branch);
        var git = new GitOps(context.Commands, context.LogsDirectory);
        var detail = $"{target.Id}: push {(owner is null ? "" : owner + ":")}{branch}@{head[..8]}";
        if (Entry(key) is not null && await git.RemoteContainsAsync(record.Checkout!, remote, branch, head, target.Id).ConfigureAwait(false))
        {
            MarkDone(key, detail);
            return;
        }

        if (!await git.RemoteIsAncestorAsync(record.Checkout!, remote, branch, head, target.Id).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"{target.Id}: branch '{branch}' on {remote} has commits Relay does not have; refusing to overwrite them.");
        }

        await MakeAsync(key, detail, async () =>
        {
            var push = await git.GitAsync(record.Checkout!, $"git-push-{target.Id}", TimeSpan.FromMinutes(15), "push", remote, $"{head}:refs/heads/{branch}").ConfigureAwait(false);
            GitOps.EnsureOk(push, "git push");
            return detail;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the target's draft pull request for its head and records it on the target, in the same save that marks the
    /// write done. <paramref name="existing"/> is the pull request the host has from the branch; when an attempt to open
    /// one is journaled, that is the one it opened. When there is none, opening again is safe even if the attempt is still
    /// on its way: hosts refuse a second open pull request from the same branch to the same base.
    /// </summary>
    public async Task OpenDraftPullRequestAsync(TargetDefinition target, TargetRecord record, CodeHost host, PullRequestDraft draft,
        FoundPullRequest? existing, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(host);
        var key = OpenKey(target.Id, record.HeadCommit!);
        if (existing is not null && OpeningPullRequest(target.Id, record.HeadCommit!))
        {
            SetPullRequest(record, existing.Url);
            MarkDone(key, $"{target.Id}: opened draft {existing.Url}");
            return;
        }

        await MakeAsync(key, $"{target.Id}: open a draft pull request from {record.Branch}", async () =>
        {
            var url = await host.OpenDraftPullRequestAsync(context.Commands, draft, context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false);
            SetPullRequest(record, url);
            return $"{target.Id}: opened draft {url}";
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Comments on the target's open pull request about its head. The comment carries its key as a hidden marker, the one
    /// way to find it again. A missing marker does not prove the comment was not posted (the attempt may still be on its
    /// way), so a person decides whether Relay posts it again.
    /// </summary>
    public async Task CommentAsync(TargetDefinition target, TargetRecord record, CodeHost host, string pullRequestUrl, string text,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(host);
        var head = record.HeadCommit!;
        var key = CommentKey(target.Id, head);
        SetPullRequest(record, pullRequestUrl);
        if (IsDone(key))
        {
            return;
        }

        var marker = $"<!-- relay-write {key} -->";
        var detail = $"{target.Id}: comment on {pullRequestUrl} about {head[..8]}";
        if (Entry(key) is { } earlier)
        {
            if (await host.HasCommentAsync(context.Commands, pullRequestUrl, marker, context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false))
            {
                MarkDone(key, detail);
                return;
            }

            if (!PersonSaysMakeAgain(earlier, target.Id, $"Relay's comment on {pullRequestUrl} about commit {head}"))
            {
                return;
            }
        }

        await MakeAsync(key, detail, async () =>
        {
            await host.CommentAsync(context.Commands, pullRequestUrl, $"{text.TrimEnd()}\n\n{marker}\n", context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false);
            return detail;
        }).ConfigureAwait(false);
    }

    private static string PushKey(string targetId, string commit) => $"push:{targetId}:{commit}";

    private static string OpenKey(string targetId, string commit) => $"pr:{targetId}:{commit}";

    private static string CommentKey(string targetId, string commit) => $"comment:{targetId}:{commit}";

    private void SetPullRequest(TargetRecord record, string url)
    {
        lock (State)
        {
            record.PullRequest = url;
        }
    }

    private void EnsurePushAllowed(TargetDefinition target, string branch)
    {
        var decision = context.Policy.EvaluatePush(branch);
        if (!decision.Allowed)
        {
            throw new InvalidOperationException($"{target.Id}: {decision.Reason}");
        }
    }

    private WriteRecord? Entry(string key)
    {
        lock (State)
        {
            return State.Writes.FirstOrDefault(w => w.Key == key);
        }
    }

    private bool IsDone(string key) => Entry(key) is { Status: WriteStatus.Done };

    /// <summary>Journals the write as intended, makes it, and marks it done with what <paramref name="write"/> returns; an attempt that throws is left unknown.</summary>
    private async Task MakeAsync(string key, string detail, Func<Task<string>> write)
    {
        WriteRecord? entry;
        lock (State)
        {
            entry = State.Writes.FirstOrDefault(w => w.Key == key);
            if (entry is null)
            {
                entry = new WriteRecord { Key = key };
                State.Writes.Add(entry);
            }

            entry.Status = WriteStatus.Intended;
            entry.At = DateTimeOffset.UtcNow;
            entry.Detail = detail;
            entry.Error = null;
            entry.Attempts++;
        }

        context.Save();
        string done;
        try
        {
            done = await write().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (State)
            {
                entry.Status = WriteStatus.Unknown;
                entry.At = DateTimeOffset.UtcNow;
                entry.Error = ex.Message;
            }

            context.Save();
            throw;
        }

        MarkDone(key, done);
    }

    private void MarkDone(string key, string detail)
    {
        lock (State)
        {
            var entry = State.Writes.First(w => w.Key == key);
            entry.Status = WriteStatus.Done;
            entry.At = DateTimeOffset.UtcNow;
            entry.Detail = detail;
            entry.Error = null;
        }

        context.Save();
    }

    /// <summary>
    /// For a write whose outcome reading the host cannot settle: true when a person said to make it again; false when they
    /// said it is there, and it is marked done. Otherwise asks them, once per attempt, and stops the target until they answer.
    /// </summary>
    private bool PersonSaysMakeAgain(WriteRecord write, string targetId, string what)
    {
        var questionKey = $"write:{write.Key}:{write.Attempts}";
        lock (State)
        {
            if (State.Decisions.LastOrDefault(d => d.Key == questionKey) is { } decision)
            {
                if (decision.Answer.Trim().StartsWith("make", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                write.Status = WriteStatus.Done;
                write.At = DateTimeOffset.UtcNow;
                write.Detail += " (a person found it on the host)";
            }
            else if (!State.OpenQuestions.Any(q => q.Key == questionKey))
            {
                var attempt = write.Status == WriteStatus.Unknown ? $"failed ({Prompts.FirstLine(write.Error ?? "")})" : "was interrupted";
                State.OpenQuestions.Add(new Question
                {
                    Stage = context.Stage.Id,
                    Target = targetId,
                    Key = questionKey,
                    Items = [write.Key],
                    Text = $"Relay cannot tell whether {what} was made: its last attempt {attempt}, and reading the host does not show it. "
                        + $"Answer '{MakeAgain}' to have Relay make it, or '{AlreadyThere}' if you find it there.",
                    Why = "Relay makes a write again only when the host shows it did not happen, since making it twice could duplicate it.",
                    Recommendation = MakeAgain,
                    Options = [MakeAgain, AlreadyThere],
                });
            }
        }

        context.Save();
        if (write.Status != WriteStatus.Done)
        {
            throw new AwaitingAnswersException($"[{context.Stage.Id}:{targetId}] Relay cannot tell whether {what} was made; a person decides.");
        }

        return false;
    }

    /// <summary>A new fork takes a moment to appear, so it is read for up to a minute.</summary>
    private async Task<Fork> WaitForForkAsync(CodeHost host, TargetDefinition target, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (await host.FindForkAsync(context.Commands, context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false) is { } fork)
            {
                return fork;
            }

            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"{target.Id}: the fork of {target.Repo} did not appear within a minute; run again.");
    }
}
