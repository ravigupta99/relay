using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Rubber-duck review: a separate, read-only agent reviews each target's change for what checks cannot catch
/// (missed requirements, logic errors, weakened tests, scope creep). Blocking findings go back to a fix agent,
/// then the checks and the review run again, up to 'review_cycles' times.
/// </summary>
public sealed class ReviewStage : IStage
{
    public string Id => "review";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var reviewCycles = context.Stage.Setting("review_cycles", 1);
        var git = new GitOps(context.Commands, context.LogsDirectory);
        var outcomes = new TargetOutcomes(context);
        var evidence = new List<string>();
        foreach (var (target, record) in context.PendingTargets(Id))
        {
            await outcomes.RunAsync(record, async () =>
            {
                var (ok, transcript) = await ReviewTargetAsync(context, git, target, record, reviewCycles, cancellationToken).ConfigureAwait(false);
                if (transcript is not null)
                {
                    evidence.Add(transcript);
                }

                if (ok)
                {
                    record.Steps[Id] = StepStatus.Succeeded;
                    context.Save();
                }

                return ok;
            }).ConfigureAwait(false);
        }

        return outcomes.Result("review passed", "review found blocking issues for", [.. evidence]);
    }

    /// <summary>
    /// Reviews BaseCommit..HEAD; on blocking findings, fixes, re-checks and reviews again up to <paramref name="reviewCycles"/>.
    /// Never reviews a commit the checks have not passed. Sets ReviewedCommit on success. Also used by the CI stage.
    /// </summary>
    internal static async Task<(bool Ok, string? Transcript)> ReviewTargetAsync(StageContext context, GitOps git, TargetDefinition target,
        TargetRecord record, int reviewCycles, CancellationToken cancellationToken)
    {
        string? transcript = null;
        await VerifyStage.SyncAsync(context, git, target, record).ConfigureAwait(false);
        if (record.VerifiedCommit != record.HeadCommit
            && !await VerifyStage.VerifyTargetAsync(context, git, target, record, fixCycles: 1, cancellationToken).ConfigureAwait(false))
        {
            record.Note = "checks fail on the commit to review";
            return (false, transcript);
        }

        for (var cycle = 0; ; cycle++)
        {
            var head = record.HeadCommit!;
            if (head == record.BaseCommit)
            {
                record.Note = "no changes to review";
                record.ReviewedCommit = head;
                return (true, transcript);
            }

            transcript = Path.Combine(context.LogsDirectory, $"agent-review-{target.Id}-{cycle}.log");
            var changedFiles = await git.ChangedFilesAsync(record.Checkout!, record.BaseCommit!, head, target.Id).ConfigureAwait(false);
            var result = await context.Agent.RunAsync(new AgentRequest
            {
                Label = $"review:{target.Id}",
                Prompt = Prompts.Review(context, target, record, changedFiles),
                WorkingDirectory = record.Checkout!,
                ReadOnlyDirectories = [context.RunDirectory, .. context.Dependencies(target).Select(d => d.Record.Checkout!)],
                Tools = AgentTools.AskQuestions | AgentTools.RecordAssumption | AgentTools.ReviewVerdict,
                Timeout = context.AgentTimeout,
                ReadOnly = true,
                TranscriptFile = transcript,
            }, cancellationToken).ConfigureAwait(false);
            // Backstop for the read-only rule: anything the reviewer changed is thrown away (before RecordAgent, which
            // throws when the reviewer asked a question, so a rerun never commits a reviewer's edits).
            if (await git.HeadAsync(record.Checkout!, target.Id).ConfigureAwait(false) != head || !await git.IsCleanAsync(record.Checkout!, target.Id).ConfigureAwait(false))
            {
                await git.ResetToAsync(record.Checkout!, head, target.Id).ConfigureAwait(false);
                context.Log($"[review] {target.Id}: reviewer changed the checkout; changes discarded");
            }

            context.RecordAgent(result, target.Id);

            if (!result.Completed)
            {
                record.Note = "review did not complete: " + result.Error;
                return (false, transcript);
            }

            if (result.Verdict is { Pass: true })
            {
                record.Note = null;
                record.ReviewedCommit = head;
                record.OpenFindings = [];
                return (true, transcript);
            }

            var findings = result.Verdict?.ToString() ?? $"The reviewer gave no verdict ({RelayToolbox.ReviewVerdictName} was not called). Its last message:\n{Prompts.Tail(result.FinalMessage)}";
            record.Note = "review: " + Prompts.FirstLine(findings);
            // Kept across cycles and invocations: the next reviewer must confirm each one is resolved, so a blocking
            // finding is never dropped just because a fresh reviewer happened not to look there.
            if (result.Verdict is not null)
            {
                record.OpenFindings = [.. result.Verdict.Findings.Where(f => f.Blocking)];
            }

            context.Save();
            if (cycle >= reviewCycles)
            {
                return (false, transcript);
            }

            context.Log($"[review] {target.Id}: blocking findings, fix cycle {cycle + 1}/{reviewCycles}");
            if (!await VerifyStage.FixAsync(context, git, target, record, $"review-fix-{cycle + 1}",
                "An independent reviewer found blocking issues:\n" + Prompts.Tail(findings), cancellationToken).ConfigureAwait(false))
            {
                return (false, transcript);
            }

            if (!await VerifyStage.VerifyTargetAsync(context, git, target, record, fixCycles: 1, cancellationToken).ConfigureAwait(false))
            {
                record.Note = "checks failed after the review fix";
                return (false, transcript);
            }
        }
    }
}
