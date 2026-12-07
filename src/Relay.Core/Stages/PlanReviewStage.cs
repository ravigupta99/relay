using Relay.Core.Agents;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// The plan review gate: a separate, read-only critic that did not write the plan reviews plan.md against the brief,
/// the decisions and the standards. Blocking findings send the plan back to the Understand phase, up to 'review_cycles'
/// times per plan (a pass resets the count); findings still open after that go to a human, whose answers send it back
/// once more.
/// </summary>
public sealed class PlanReviewStage : IStage
{
    public string Id => Phases.PlanReviewGate;

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var reviewCycles = context.Stage.Setting("review_cycles", 1);
        var (verdict, transcript, unverified) = await ReviewAsync(context, cancellationToken).ConfigureAwait(false);
        if (verdict is null)
        {
            return StageResult.Fail(unverified is null
                ? "the plan reviewer did not give a verdict; run again to retry"
                : $"the plan reviewer passed the plan twice without verifying it (Relay denied: {unverified}); a gate never passes unchecked", context.PlanFile, transcript);
        }

        if (verdict.Pass)
        {
            // review_cycles bounds the back and forth over one plan. Once a plan passes, a later revision (answers, a
            // plan problem, a changed source) is a new plan and gets its own cycles, instead of sending every finding
            // straight to a human (found in the pilot: the one cycle was spent hours earlier on a plan that passed).
            lock (context.State)
            {
                context.State.PlanReviews = 0;
            }

            context.Save();
            return StageResult.Ok("plan review passed", context.PlanFile, transcript);
        }

        var blocking = verdict.Findings.Where(f => f.Blocking).ToList();
        bool askHuman;
        lock (context.State)
        {
            context.State.PlanRevisions.Add(Prompts.PlanCritique(string.Join("\n", blocking.Select(f => f.ToString()))));
            askHuman = context.State.PlanReviews >= reviewCycles;
            if (askHuman)
            {
                context.State.OpenQuestions.AddRange(blocking.Select(f => new Question
                {
                    Stage = Id,
                    Text = $"The plan review still finds: {f.Problem} ({f.Location}). How should the plan handle it?",
                    Why = "An independent reviewer judged this blocking, and the planner did not resolve it.",
                    Recommendation = string.IsNullOrWhiteSpace(f.Fix) ? "Resolve it as the reviewer describes." : f.Fix,
                }));
            }
            else
            {
                context.State.PlanReviews++;
            }
        }

        context.Save();
        if (askHuman)
        {
            throw new AwaitingAnswersException($"[{Id}] {blocking.Count} plan finding(s) need a human decision.");
        }

        return StageResult.SendBack(
            $"{blocking.Count} blocking finding(s); the plan goes back to Understand (revision {context.State.PlanReviews}/{reviewCycles})",
            context.PlanFile, transcript);
    }

    /// <summary>
    /// The critic's verdict, or null when it gave none (it failed, timed out, or did not call the verdict tool twice in a
    /// row), or passed twice after Relay denied some of its commands (<paramref name="Unverified"/> lists them): a pass
    /// that could not check what it judged is no pass. Either is a Relay or infrastructure failure, not a plan defect,
    /// so the plan is not sent back for it.
    /// </summary>
    private static async Task<(ReviewVerdict? Verdict, string Transcript, string? Unverified)> ReviewAsync(StageContext context, CancellationToken cancellationToken)
    {
        var transcript = "";
        string? unverified = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            transcript = Path.Combine(context.LogsDirectory, $"agent-plan-review-{context.State.PlanReviews}-{attempt}.log");
            var before = ReadPlanFiles(context);
            var result = await context.Agent.RunAsync(new AgentRequest
            {
                Label = "plan-review",
                Prompt = Prompts.PlanReview(context) + (unverified is null ? "" : "\n\n" + Prompts.ReviewUnverified(unverified)),
                WorkingDirectory = context.RunDirectory,
                ReadOnlyDirectories = [context.Config.Workspace],
                SkillDirectories = RepositoryGuidance.SkillFolders(context.State.Targets),
                Tools = AgentTools.RecordAssumption | AgentTools.ReviewVerdict,
                ReadOnly = true,
                Timeout = context.AgentTimeout,
                TranscriptFile = transcript,
            }, cancellationToken).ConfigureAwait(false);
            RestorePlanFiles(context, before);
            context.RecordAgent(result);
            if (result.Verdict is { Pass: true } && result.DeniedActions.Count > 0)
            {
                unverified = string.Join("; ", result.DeniedActions);
                continue;
            }

            if (result.Verdict is not null || !result.Completed)
            {
                return (result.Verdict, transcript, null);
            }
        }

        return (null, transcript, unverified);
    }

    /// <summary>What the critic judges and must not change: plan.md and the run's deliverables.</summary>
    private static Dictionary<string, byte[]> ReadPlanFiles(StageContext context)
    {
        var deliverables = Path.Combine(context.RunDirectory, "deliverables");
        return new[] { context.PlanFile }.Where(File.Exists)
            .Concat(Directory.Exists(deliverables) ? Directory.EnumerateFiles(deliverables, "*", SearchOption.AllDirectories) : [])
            .ToDictionary(f => f, File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Backstop for the read-only rule: anything the critic changed is put back, so it never edits the plan it judges.
    /// </summary>
    private static void RestorePlanFiles(StageContext context, Dictionary<string, byte[]> before)
    {
        var after = ReadPlanFiles(context);
        var added = after.Keys.Except(before.Keys).ToList();
        var changed = before.Where(b => !after.TryGetValue(b.Key, out var now) || !now.AsSpan().SequenceEqual(b.Value)).ToList();
        added.ForEach(File.Delete);
        foreach (var (file, content) in changed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, content);
        }

        if (added.Count + changed.Count > 0)
        {
            context.Log($"[{Phases.PlanReviewGate}] the plan reviewer changed {added.Count + changed.Count} file(s); changes discarded");
        }
    }
}
