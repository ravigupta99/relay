using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// An agent researches the work item and the standards that govern it (each target's own agent guidance, the references
/// the task names) and writes plan.md. A separate read-only critic reviews the plan; blocking findings go back to the
/// planner, up to 'review_cycles' times, and any still open then go to a human as questions. When the profile names no
/// repositories, the planner also proposes the targets (relay_propose_targets), which Relay provisions.
/// </summary>
public sealed class PlanStage : IStage
{
    public string Id => "plan";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        // From the profile, not the resolved targets: on a resumed run those include the planner's earlier proposal.
        var proposeTargets = context.Config.Profiles.GetValueOrDefault(context.State.Profile ?? "default") is not { Targets.Count: > 0 };
        var reviewCycles = context.Stage.Setting("review_cycles", 1);
        var transcript = Path.Combine(context.LogsDirectory, "agent-plan.log");
        IReadOnlyList<TargetDefinition> targets = context.Targets;
        string? critique = null;
        for (var cycle = 0; ; cycle++)
        {
            var result = await context.Agent.RunAsync(new AgentRequest
            {
                Label = "plan",
                Prompt = Prompts.Plan(context, proposeTargets, critique),
                WorkingDirectory = context.RunDirectory,
                ReadOnlyDirectories = [context.Config.Workspace],
                SkillDirectories = RepositoryGuidance.SkillFolders(context.State.Targets),
                Tools = AgentTools.AskQuestions | AgentTools.RecordAssumption | (proposeTargets ? AgentTools.ProposeTargets : AgentTools.None),
                Timeout = context.AgentTimeout,
                TranscriptFile = transcript,
            }, cancellationToken).ConfigureAwait(false);
            context.RecordAgent(result);

            if (!result.Completed || !File.Exists(context.PlanFile))
            {
                return StageResult.Fail(result.Error ?? "plan.md was not written", transcript);
            }

            if (proposeTargets && result.ProposedTargets.Count > 0)
            {
                targets = result.ProposedTargets;
                context.State.PlannedTargets = [.. targets];
                context.Save();
            }

            if (proposeTargets && targets.Count == 0)
            {
                return StageResult.Fail($"the planner proposed no targets ({RelayToolbox.ProposeTargetsName} was not called)", context.PlanFile, transcript);
            }

            var verdict = await ReviewPlanAsync(context, cycle, cancellationToken).ConfigureAwait(false);
            if (verdict is null)
            {
                return StageResult.Fail("the plan reviewer did not give a verdict; run again to retry", context.PlanFile);
            }

            if (verdict.Pass)
            {
                break;
            }

            var blocking = verdict.Findings.Where(f => f.Blocking).ToList();
            if (cycle >= reviewCycles)
            {
                AskAboutOpenFindings(context, blocking);
            }

            context.Log($"[plan] the plan review found {blocking.Count} blocking issue(s); revision {cycle + 1}/{reviewCycles}");
            critique = string.Join("\n", blocking.Select(f => f.ToString()));
        }

        foreach (var target in targets.Where(t => t.Stretch))
        {
            var record = context.State.GetOrAddTarget(target.Id);
            record.Status = StepStatus.Skipped;
            record.Note = "stretch: planned, not worked in this run";
        }

        context.Save();
        // Proposed targets are only known now; provision them (idempotent: targets already provisioned are skipped).
        var provisioned = await ProvisionStage.ProvisionAsync(context, StageContext.TopologicalOrder([.. targets.Where(t => !t.Stretch)])).ConfigureAwait(false);
        if (!provisioned.Succeeded)
        {
            return provisioned;
        }

        var deliverables = Path.Combine(context.RunDirectory, "deliverables");
        return StageResult.Ok($"{targets.Count} target(s); plan reviewed",
            Directory.Exists(deliverables) ? [context.PlanFile, deliverables] : [context.PlanFile]);
    }

    /// <summary>
    /// The critic's verdict on plan.md, or null when it gave none (it failed, timed out, or did not call the verdict
    /// tool twice in a row). That is a Relay or infrastructure failure, not a plan defect, so the planner is not rerun.
    /// </summary>
    private static async Task<ReviewVerdict?> ReviewPlanAsync(StageContext context, int cycle, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await context.Agent.RunAsync(new AgentRequest
            {
                Label = "plan-review",
                Prompt = Prompts.PlanReview(context),
                WorkingDirectory = context.RunDirectory,
                ReadOnlyDirectories = [context.Config.Workspace],
                SkillDirectories = RepositoryGuidance.SkillFolders(context.State.Targets),
                Tools = AgentTools.RecordAssumption | AgentTools.ReviewVerdict,
                ReadOnly = true,
                Timeout = context.AgentTimeout,
                TranscriptFile = Path.Combine(context.LogsDirectory, $"agent-plan-review-{cycle}.log"),
            }, cancellationToken).ConfigureAwait(false);
            context.RecordAgent(result);
            if (result.Verdict is not null || !result.Completed)
            {
                return result.Verdict;
            }
        }

        return null;
    }

    /// <summary>Blocking plan findings the planner did not resolve go to a human, each with the critic's suggested fix.</summary>
    private static void AskAboutOpenFindings(StageContext context, IReadOnlyList<ReviewFinding> findings)
    {
        lock (context.State)
        {
            context.State.OpenQuestions.AddRange(findings.Select(f => new Question
            {
                Stage = context.Stage.Id,
                Text = $"The plan review still finds: {f.Problem} ({f.Location}). How should the plan handle it?",
                Why = "An independent reviewer judged this blocking, and the planner did not resolve it.",
                Recommendation = string.IsNullOrWhiteSpace(f.Fix) ? "Resolve it as the reviewer describes." : f.Fix,
            }));
        }

        context.Save();
        throw new AwaitingAnswersException($"[{context.Stage.Id}] {findings.Count} plan finding(s) need a human decision.");
    }
}
