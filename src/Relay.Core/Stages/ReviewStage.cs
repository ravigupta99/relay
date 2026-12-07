using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// The code review gate, per target: a separate, read-only agent that did not write the change reviews it for what the
/// checks cannot catch (missed requirements, logic errors, weakened tests, scope creep, work nothing requires). The
/// reviewer never fixes anything. Blocking findings send the target back to Build, where a fix agent addresses them and
/// verify runs again, up to 'review_cycles' times; after that the target fails.
/// </summary>
public sealed class ReviewStage : IStage
{
    public string Id => Phases.CodeReviewGate;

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
                if (Phases.Build.Any(step => record.Steps.GetValueOrDefault(step) != StepStatus.Succeeded))
                {
                    // Already sent back (this review was rerun after answers, or the run restarted): Build goes first.
                    outcomes.SendBack(record, record.Note ?? "Build has not finished");
                    return true;
                }

                await VerifyStage.SyncAsync(context, git, target, record).ConfigureAwait(false);
                if (record.VerifiedCommit != record.HeadCommit)
                {
                    // Only verified commits are reviewed; Build verifies this one first, and no review round is used.
                    SendBackToBuild(context, record, "verify");
                    outcomes.SendBack(record, "checks have not passed on the commit to review");
                    return true;
                }

                var (pass, transcript) = await ReviewOnceAsync(context, git, target, record, cancellationToken).ConfigureAwait(false);
                if (transcript is not null)
                {
                    evidence.Add(transcript);
                }

                if (pass is true)
                {
                    record.Steps[Id] = StepStatus.Succeeded;
                    context.Save();
                    return true;
                }

                if (pass is false && record.ReviewRounds < reviewCycles)
                {
                    record.ReviewRounds++;
                    SendBackToBuild(context, record, Phases.Build);
                    outcomes.SendBack(record, $"{record.OpenFindings.Count} blocking finding(s) go to a fix agent (round {record.ReviewRounds}/{reviewCycles})");
                    return true;
                }

                return false;
            }).ConfigureAwait(false);
        }

        return outcomes.Result("review passed", "review did not pass for", [.. evidence]);
    }

    /// <summary>Marks the Build steps the target must run again; the engine returns to Build for it.</summary>
    private static void SendBackToBuild(StageContext context, TargetRecord record, params string[] steps)
    {
        lock (context.State)
        {
            foreach (var step in steps)
            {
                record.Steps[step] = StepStatus.Pending;
            }
        }
    }

    /// <summary>
    /// One review of BaseCommit..HEAD, which the checks must already have passed. Returns true when it passes (and sets
    /// ReviewedCommit), false on blocking findings (kept in OpenFindings for the fix agent and the next reviewer), and
    /// null when the review could not be done. Also used by the CI stage before it pushes a fix.
    /// </summary>
    internal static async Task<(bool? Pass, string? Transcript)> ReviewOnceAsync(StageContext context, GitOps git, TargetDefinition target,
        TargetRecord record, CancellationToken cancellationToken)
    {
        var head = record.HeadCommit!;
        if (record.VerifiedCommit != head)
        {
            record.Note = "checks have not passed on the commit to review";
            return (null, null);
        }

        if (head == record.BaseCommit)
        {
            record.Note = "no changes to review";
            record.ReviewedCommit = head;
            return (true, null);
        }

        var transcript = Path.Combine(context.LogsDirectory, $"agent-review-{target.Id}-{record.ReviewRounds}.log");
        var changedFiles = await git.ChangedFilesAsync(record.Checkout!, record.BaseCommit!, head, target.Id).ConfigureAwait(false);
        string? unverified = null;
        AgentResult result;
        // A pass after Relay denied some of the reviewer's commands checked less than it claims: the reviewer runs once
        // more, told what was denied; a second such pass is no review at all.
        for (var attempt = 0; ; attempt++)
        {
            result = await context.Agent.RunAsync(new AgentRequest
            {
                Label = $"review:{target.Id}",
                Prompt = Prompts.Review(context, target, record, changedFiles) + (unverified is null ? "" : "\n\n" + Prompts.ReviewUnverified(unverified)),
                WorkingDirectory = record.Checkout!,
                ReadOnlyDirectories = [context.RunDirectory, .. context.Dependencies(target).Select(d => d.Record.Checkout!)],
                Tools = AgentTools.AskQuestions | AgentTools.RecordAssumption | AgentTools.ReviewVerdict | context.PlanProblemTool,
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
            if (result.Verdict is not { Pass: true } || result.DeniedActions.Count == 0)
            {
                break;
            }

            unverified = string.Join("; ", result.DeniedActions);
            if (attempt == 1)
            {
                record.Note = $"the reviewer passed twice without verifying (Relay denied: {unverified})";
                context.Save();
                return (null, transcript);
            }
        }

        if (!result.Completed)
        {
            record.Note = "review did not complete: " + result.Error;
            return (null, transcript);
        }

        if (result.Verdict is { Pass: true })
        {
            record.Note = null;
            record.ReviewedCommit = head;
            record.OpenFindings = [];
            context.Save();
            return (true, transcript);
        }

        // Kept across rounds and invocations: the next reviewer must confirm each one is resolved, so a blocking finding
        // is never dropped just because a fresh reviewer happened not to look there.
        record.OpenFindings = result.Verdict is null
            ? [new ReviewFinding(true, "", $"The reviewer gave no verdict ({RelayToolbox.ReviewVerdictName} was not called). Its last message:\n{result.FinalMessage}", null)]
            : [.. result.Verdict.Findings.Where(f => f.Blocking)];
        record.Note = "review: " + Prompts.FirstLine(record.OpenFindings[0].ToString());
        context.Save();
        return (false, transcript);
    }
}