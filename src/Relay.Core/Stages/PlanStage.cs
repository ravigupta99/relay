using Relay.Core.Agents;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Understand phase. An agent researches the task and the standards that govern it (each target's own agent guidance,
/// the references the brief names) and writes plan.md, or revises it for the reasons pending in
/// <see cref="RunState.PlanRevisions"/>. The planner also proposes the repositories (relay_propose_targets). Relay checks
/// the proposal in code (<see cref="PlanChecks"/>) and returns problems for the planner to correct, clones each new
/// target and has the planner revise against it, then checks the proposal against the clones; so the plan never names
/// a repository the planner has not read, nor a contribution model the repository does not document.
/// </summary>
public sealed class PlanStage : IStage
{
    public string Id => "plan";

    /// <summary>Times one plan step clones newly proposed targets and revises against them before it ends.</summary>
    private const int MaxGroundings = 2;

    /// <summary>Times one plan step returns check problems to the planner before it fails with them.</summary>
    private const int MaxCorrections = 2;

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var transcript = Path.Combine(context.LogsDirectory, "agent-plan.log");
        IReadOnlyList<TargetDefinition> targets = context.Targets;
        List<string> revisions;
        lock (context.State)
        {
            revisions = [.. context.State.PlanRevisions];
        }

        string? revise = null;
        if (revisions.Contains(Prompts.ClarifyAnswers(1)) && ClarifyStage.UnderstandingCorrected(context.State))
        {
            // The developer corrected Relay's understanding: a plan built on the wrong one is removed, not patched, so
            // none of its text carries over into the plan written for the right one.
            File.Delete(context.PlanFile);
            context.Log("[plan] the understanding was corrected; the planner writes the plan from the beginning");
            revise = Prompts.PlanRewrite(revisions);
        }
        else if (revisions.Count > 0)
        {
            revise = Prompts.PlanRevisions(context, revisions);
        }
        for (int groundings = 0, corrections = 0; ;)
        {
            var seen = context.State.Targets.Where(r => r.Checkout is not null).Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var result = await context.Agent.RunAsync(new AgentRequest
            {
                Label = "plan",
                Prompt = Prompts.Plan(context, revise),
                WorkingDirectory = context.RunDirectory,
                ReadOnlyDirectories = [context.Config.Workspace],
                SkillDirectories = RepositoryGuidance.SkillFolders(context.State.Targets),
                Tools = AgentTools.AskQuestions | AgentTools.RecordAssumption | AgentTools.ProposeTargets,
                Timeout = context.AgentTimeout,
                TranscriptFile = transcript,
            }, cancellationToken).ConfigureAwait(false);
            context.RecordAgent(result);

            if (!result.Completed || !File.Exists(context.PlanFile))
            {
                return StageResult.Fail(result.Error ?? "plan.md was not written", transcript);
            }

            if (result.ProposedTargets.Count > 0)
            {
                targets = result.ProposedTargets;
            }

            if (targets.Count == 0)
            {
                return StageResult.Fail($"the planner proposed no targets ({RelayToolbox.ProposeTargetsName} was not called)", context.PlanFile, transcript);
            }

            // Nothing is cloned or recorded from a proposal that fails its checks.
            var problems = await PlanChecks.ProposalAsync(context, targets, cancellationToken).ConfigureAwait(false);
            if (problems.Count == 0)
            {
                if (result.ProposedTargets.Count > 0)
                {
                    context.Targets = targets;
                    context.State.PlannedTargets = [.. targets];
                    context.State.Pipelines = [.. result.ProposedPipelines];
                    await DropUnplannedTargetsAsync(context, targets).ConfigureAwait(false);
                    context.Save();
                }

                var provisioned = await ProvisionStage.ProvisionAsync(context, targets).ConfigureAwait(false);
                if (!provisioned.Succeeded)
                {
                    return provisioned;
                }

                var unseen = targets.Where(t => !seen.Contains(t.Id)).Select(t => t.Id).ToList();
                if (unseen.Count > 0 && groundings++ < MaxGroundings)
                {
                    context.Log($"[plan] cloned {string.Join(", ", unseen)}; the planner revises the plan against them");
                    revise = Prompts.PlanAgainstCheckouts(unseen);
                    continue;
                }

                problems = PlanChecks.InCheckouts(context, targets);
                if (problems.Count == 0)
                {
                    break;
                }
            }

            if (corrections++ >= MaxCorrections)
            {
                return StageResult.Fail("the proposed targets still fail Relay's checks: " + string.Join(" ", problems), context.PlanFile, transcript);
            }

            context.Log($"[plan] {problems.Count} problem(s) with the proposed targets; the planner corrects them");
            revise = Prompts.PlanCheckProblems(problems);
        }

        lock (context.State)
        {
            context.State.PlanRevisions.Clear();
        }

        context.Save();
        var deliverables = Path.Combine(context.RunDirectory, "deliverables");
        return StageResult.Ok($"{targets.Count} target(s){(revisions.Count == 0 ? "" : $"; revised for {revisions.Count} reason(s)")}",
            Directory.Exists(deliverables) ? [context.PlanFile, deliverables] : [context.PlanFile]);
    }
    /// <summary>
    /// A target an earlier proposal had (and Relay may have cloned) that the revised plan no longer names is out of
    /// scope: its clean, unpublished worktree is removed and its record dropped, so no later agent sees its guidance.
    /// </summary>
    private static async Task DropUnplannedTargetsAsync(StageContext context, IReadOnlyList<TargetDefinition> targets)
    {
        var dropped = context.State.Targets.Where(r => !targets.Any(t => string.Equals(t.Id, r.Id, StringComparison.OrdinalIgnoreCase))).ToList();
        var git = new GitOps(context.Commands, context.LogsDirectory);
        foreach (var record in dropped)
        {
            // Work already done on it (commits, a PR) is never thrown away: the target is kept, skipped, with a note.
            if (record.HeadCommit != record.BaseCommit || record.PullRequest is not null)
            {
                record.Status = StepStatus.Skipped;
                record.Note = "the revised plan no longer names this target; its branch and work are kept";
                continue;
            }

            if (record.Source is not null && record.Checkout is not null)
            {
                await git.RemoveWorktreeAsync(record.Source, record.Checkout, record.Id).ConfigureAwait(false);
            }

            context.State.Targets.Remove(record);
            context.Log($"[plan] the revised plan no longer names '{record.Id}'; dropped it");
        }
    }
}
