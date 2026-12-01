using System.Text;
using Relay.Core.Agents;
using Relay.Core.Connectors;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Pushes verified, reviewed work, then has an agent open the draft PR or comment on the one already open. Relay pushes
/// itself with git (policy-checked, fast-forward only); the agent is the only one that may change a code host, through
/// its MCP server or the az and gh CLIs. Each push and PR update is recorded by target and commit, so a resumed run
/// never repeats one. A remote that is neither GitHub nor Azure DevOps gets the push only.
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
            if (record.Status == StepStatus.Skipped)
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
        var host = CodeHost.For(target.Repo);
        if (host is null || context.AlreadyWritten(prKey))
        {
            return;
        }

        var summary = await SummaryAsync(context, target, record, cancellationToken).ConfigureAwait(false);
        var transcript = Path.Combine(context.LogsDirectory, $"agent-publish-{target.Id}.log");
        var result = await context.Agent.RunAsync(new AgentRequest
        {
            Label = $"publish:{target.Id}",
            Prompt = Prompts.Publish(context, target, record, summary),
            WorkingDirectory = context.RunDirectory,
            Tools = AgentTools.RecordAssumption | AgentTools.ReportPullRequest,
            ExternalWrites = true,
            Timeout = context.AgentTimeout,
            TranscriptFile = transcript,
        }, cancellationToken).ConfigureAwait(false);
        context.RecordAgent(result, target.Id);

        // The URL is recorded, then read for CI and shown to people, so it must be this target's pull request: an agent
        // that reports another repository's would otherwise have Relay watch and report the wrong one.
        var url = result.PullRequest is { } reported ? host.PullRequestUrl(reported.Url) : null;
        if (result.PullRequest is not null && url is null)
        {
            throw new InvalidOperationException($"{target.Id}: the publish agent reported {result.PullRequest.Url}, which is not a pull request of {target.Repo}.");
        }

        if (result.PullRequest?.Status is PullRequestStatus.Merged or PullRequestStatus.Closed)
        {
            // The rework is pushed to its branch, but no pull request shows it; whether it becomes a new one is for people.
            throw new InvalidOperationException($"{target.Id}: pull request {record.PullRequest} is {result.PullRequest.Status.ToString().ToLowerInvariant()}, "
                + $"so the rework on {record.Branch} is in no open pull request. Open one from that branch, or start a new task file for it.");
        }

        if (result.PullRequest?.Status != PullRequestStatus.Updated)
        {
            throw new InvalidOperationException($"{target.Id}: the publish agent did not report an opened or updated pull request ({result.Error ?? "see " + transcript}).");
        }

        record.PullRequest = url;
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
