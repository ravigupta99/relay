using System.Text;
using Relay.Core.Connectors;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Pushes verified, reviewed work and opens its draft pull request, or comments on the one already open. All of it is
/// Relay's own code, no agent: where the branch goes, that the pull request is a draft and which pull request gets the
/// update are governance decisions, and the steps are the same every time. The planner proposes how each repository
/// takes contributions (a branch, or a fork, from the repository's own documentation, which Relay checked exists); code
/// decides from that and from facts: a developer who cannot push to the repository pushes to their fork. Every write
/// goes through <see cref="OutboundWrites"/>, which journals it by target and commit, so a resumed run never repeats one
/// the host already has. A remote that is neither GitHub nor Azure DevOps gets the push only.
/// </summary>
public sealed class PublishStage : IStage
{
    public string Id => "publish";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var git = new GitOps(context.Commands, context.LogsDirectory);
        var outcomes = new TargetOutcomes(context);
        var published = 0;
        foreach (var target in context.ActiveTargets())
        {
            var record = context.State.GetOrAddTarget(target.Id);
            if (!context.Ready(record, Id))
            {
                continue;
            }

            await outcomes.RunAsync(record, async () =>
            {
                await PublishTargetAsync(context, git, target, record, cancellationToken).ConfigureAwait(false);
                record.Steps[Id] = StepStatus.Succeeded;
                context.Save();
                published++;
                return true;
            }).ConfigureAwait(false);
        }

        return outcomes.Result($"{published} target(s) published", "publishing failed for");
    }

    /// <summary>Pushes the target's recorded HeadCommit, which must have passed the checks and the code review gate.</summary>
    internal static async Task PublishTargetAsync(StageContext context, GitOps git, TargetDefinition target,
        TargetRecord record, CancellationToken cancellationToken)
    {
        var branch = record.Branch!;
        var head = record.HeadCommit ?? throw new InvalidOperationException($"{target.Id}: no commit to publish (target was not provisioned).");
        if (record.VerifiedCommit != head)
        {
            throw new InvalidOperationException($"{target.Id}: the checks have not passed on {head[..8]}; refusing to publish it.");
        }

        if (record.ReviewedCommit != head)
        {
            throw new InvalidOperationException($"{target.Id}: {head[..8]} has not passed the code review gate; refusing to publish it.");
        }

        var host = CodeHost.For(target.Repo);
        var fork = host is null ? null : await ForkIfNeededAsync(context, host, target, record, cancellationToken).ConfigureAwait(false);
        var remote = "origin";
        if (fork is not null)
        {
            remote = "fork";
            await git.EnsureRemoteAsync(record.Source!, remote, fork.CloneUrl, target.Id).ConfigureAwait(false);
        }

        await context.Outbound.PushAsync(target, record, remote, fork?.Owner, cancellationToken).ConfigureAwait(false);
        if (host is null || !target.PullRequest || context.Outbound.PullRequestUpdated(target.Id, head))
        {
            return;
        }

        var text = await SummaryAsync(context, target, record, cancellationToken).ConfigureAwait(false);
        var existing = await host.FindPullRequestAsync(context.Commands, fork?.Owner, branch, context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false);
        if (existing is { Outcome: PullRequestOutcome.Merged or PullRequestOutcome.Closed })
        {
            // The rework is pushed to its branch, but no pull request shows it; whether it becomes a new one is for people.
            throw new InvalidOperationException($"{target.Id}: pull request {existing.Url} is {existing.Outcome.ToString().ToLowerInvariant()}, "
                + $"so the rework on {branch} is in no open pull request. Open one from that branch, or start a new task file for it.");
        }

        if (existing is not null && !context.Outbound.OpeningPullRequest(target.Id, head))
        {
            await context.Outbound.CommentAsync(target, record, host, existing.Url, text, cancellationToken).ConfigureAwait(false);
            return;
        }

        var baseBranch = target.BaseBranch ?? await git.DefaultBranchAsync(record.Source!, target.Id).ConfigureAwait(false);
        var draft = new PullRequestDraft($"[Relay] {target.Id}: {context.State.Title}", text, fork?.Owner, branch, baseBranch, WorkItems(context));
        await context.Outbound.OpenDraftPullRequestAsync(target, record, host, draft, existing, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The fork to push to, or null to push to the repository itself. A fork when the repository's documentation asks for
    /// one (the planner's proposal) or when the developer cannot push to the repository: a fact the host reports, never a
    /// judgment.
    /// </summary>
    private static async Task<Fork?> ForkIfNeededAsync(StageContext context, CodeHost host, TargetDefinition target, TargetRecord record, CancellationToken cancellationToken)
    {
        var fork = target.Contribution == Contribution.Fork;
        if (!fork && !await host.CanPushAsync(context.Commands, context.TempDirectory, context.LogsDirectory, cancellationToken).ConfigureAwait(false))
        {
            context.Log($"[publish] {target.Id}: you cannot push to {target.Repo}, so Relay pushes to your fork");
            fork = true;
        }

        return fork ? await context.Outbound.ForkAsync(target, record, host, cancellationToken).ConfigureAwait(false) : null;
    }

    /// <summary>The Azure DevOps work items the task file links; each host links the ones it can.</summary>
    private static List<WorkItemRef> WorkItems(StageContext context) =>
        [.. context.State.WorkItems.Select(Links.WorkItem).OfType<WorkItemRef>()];

    /// <summary>PR text: the implementing agent's own summary, what verified it, and the work items it implements.</summary>
    private static async Task<string> SummaryAsync(StageContext context, TargetDefinition target, TargetRecord record, CancellationToken cancellationToken)
    {
        var transcript = Path.Combine(context.LogsDirectory, $"agent-implement-{target.Id}.log");
        var agentSummary = File.Exists(transcript)
            ? (await File.ReadAllTextAsync(transcript, cancellationToken).ConfigureAwait(false)).Split("--- final ---").Last().Trim()
            : "";
        var text = new StringBuilder()
            .AppendLine($"### Relay update for `{target.Id}`")
            .AppendLine()
            .AppendLine($"Commit `{record.HeadCommit}` on `{record.Branch}`. Checks passed: {string.Join(", ", target.Checks.Select(c => c.Name))}."
                + (record.Steps.GetValueOrDefault("review") == StepStatus.Succeeded ? " Independent review passed." : ""))
            .AppendLine();
        if (context.State.WorkItems.Count > 0)
        {
            text.AppendLine("Work items: " + string.Join(", ", context.State.WorkItems)).AppendLine();
        }

        return text
            .AppendLine(agentSummary)
            .AppendLine()
            .AppendLine("_Prepared by Relay. A human reviews and merges._")
            .ToString();
    }
}
