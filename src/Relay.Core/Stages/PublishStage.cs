using System.Text;
using Relay.Core.Config;
using Relay.Core.Connectors;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Pushes verified, reviewed work and opens a draft PR, or comments on the PR being continued. Uses git and the
/// repository's connector (ADO or GitHub), no agent. Pushes are policy-checked and fast-forward only, and each write is recorded
/// by target and commit, so a resumed run never repeats one.
/// </summary>
public sealed class PublishStage : IStage
{
    public string Id => "publish";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var git = new GitOps(context.Commands, context.LogsDirectory);
        var published = 0;
        foreach (var target in context.ActiveTargets())
        {
            var record = context.State.GetOrAddTarget(target.Id);
            if (record.Status is StepStatus.Held or StepStatus.Skipped)
            {
                continue;
            }

            await PublishTargetAsync(context, git, target, record, cancellationToken).ConfigureAwait(false);
            record.Steps["publish"] = StepStatus.Succeeded;
            context.Save();
            published++;
        }

        return StageResult.Ok($"{published} target(s) published");
    }

    /// <summary>Pushes the target's recorded HeadCommit, which must have passed the checks (and the review, when configured).</summary>
    internal static async Task PublishTargetAsync(StageContext context, GitOps git, TargetDefinition target,
        TargetRecord record, CancellationToken cancellationToken)
    {
        var branch = record.Branch!;
        var head = record.HeadCommit ?? throw new InvalidOperationException($"{target.Id}: no commit to publish (target was not provisioned).");
        if (record.VerifiedCommit != head)
        {
            throw new InvalidOperationException($"{target.Id}: the checks have not passed on {head[..8]}; refusing to publish it.");
        }

        if (context.ReviewConfigured && record.ReviewedCommit != head)
        {
            throw new InvalidOperationException($"{target.Id}: {head[..8]} has not passed review; refusing to publish it.");
        }

        var decision = context.Policy.EvaluatePush(branch);
        if (!decision.Allowed)
        {
            throw new InvalidOperationException($"{target.Id}: {decision.Reason}");
        }

        var pushKey = $"push:{target.Id}:{head}";
        if (!context.AlreadyWritten(pushKey))
        {
            if (!await git.RemoteIsAncestorAsync(record.Checkout!, branch, head, target.Id).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"{target.Id}: remote branch '{branch}' has commits Relay does not have; refusing to overwrite them.");
            }

            var push = await git.GitAsync(record.Checkout!, $"git-push-{target.Id}", TimeSpan.FromMinutes(15), "push", "origin", $"{head}:refs/heads/{branch}").ConfigureAwait(false);
            GitOps.EnsureOk(push, "git push");
            context.RecordWrite(pushKey, $"pushed {target.Id} {branch}@{head[..8]}");
        }

        var prKey = $"pr:{target.Id}:{head}";
        var connector = context.ConnectorFor(target);
        if (context.AlreadyWritten(prKey) || connector is null)
        {
            return;
        }

        var repo = RepoRef.Parse(target.Repo);
        var summary = await SummaryAsync(context, target, record, cancellationToken).ConfigureAwait(false);
        if (record.PullRequest is null)
        {
            var workItemId = int.TryParse(context.State.WorkItem, out _) && repo.Host == RepoHost.AzureDevOps ? context.State.WorkItem : null;
            record.PullRequest = await connector.CreatePullRequestAsync(repo, new PullRequestRequest(branch, target.BaseBranch,
                $"[Relay] {target.Id}: {context.State.Title ?? "work item " + context.State.WorkItem}", summary, workItemId), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await connector.CommentAsync(repo, record.PullRequest, summary, cancellationToken).ConfigureAwait(false);
        }

        context.RecordWrite(prKey, $"{target.Id} PR {record.PullRequest} updated");
    }

    /// <summary>PR text: the implementing agent's own summary plus what verified it.</summary>
    private static async Task<string> SummaryAsync(StageContext context, TargetDefinition target, TargetRecord record, CancellationToken cancellationToken)
    {
        var transcript = Path.Combine(context.LogsDirectory, $"agent-implement-{target.Id}.log");
        var agentSummary = File.Exists(transcript)
            ? (await File.ReadAllTextAsync(transcript, cancellationToken).ConfigureAwait(false)).Split("--- final ---").Last().Trim()
            : "";
        return new StringBuilder()
            .AppendLine($"### Relay update for `{target.Id}`")
            .AppendLine()
            .AppendLine($"Commit `{record.HeadCommit}` on `{record.Branch}`. Checks passed: {string.Join(", ", target.Checks.Select(c => c.Name))}."
                + (record.Steps.GetValueOrDefault("review") == StepStatus.Succeeded ? " Independent review passed." : ""))
            .AppendLine()
            .AppendLine(agentSummary)
            .AppendLine()
            .AppendLine("_Prepared by Relay. A human reviews and merges._")
            .ToString();
    }
}
