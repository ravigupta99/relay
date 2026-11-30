using Relay.Core.Agents;
using Relay.Core.Engine;

namespace Relay.Core.Stages;

/// <summary>
/// Understand phase, after each plan draft (on by default; turn off with stages: { clarify: { enabled: false } }). A
/// read-only agent, using the grilling skill that 'relay init' installs, reads the work item and the draft plan and asks
/// the decisions they leave open, a round at a time (the whole frontier per round, each with a recommendation). The first
/// round also asks the developer to confirm Relay's understanding of the work item. Answers send the plan back for
/// revision, and the loop goes on until nothing material is open or 'max_rounds' is reached; after that the planner
/// decides what is still open and records it as assumptions for the plan review gate.
/// </summary>
public sealed class ClarifyStage : IStage
{
    public string Id => "clarify";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var maxRounds = context.Stage.Setting("max_rounds", 10);
        if (context.State.ClarifyRounds >= maxRounds)
        {
            return StageResult.Ok($"{context.State.ClarifyRounds} round(s); round limit reached, the plan's own assumptions cover the rest");
        }

        var round = context.State.ClarifyRounds + 1;
        var transcript = Path.Combine(context.LogsDirectory, $"agent-clarify-{round}.log");
        var result = await context.Agent.RunAsync(new AgentRequest
        {
            Label = "clarify",
            Prompt = Prompts.Clarify(context, firstRound: round == 1),
            WorkingDirectory = context.RunDirectory,
            ReadOnlyDirectories = [context.Config.Workspace],
            SkillDirectories = RepositoryGuidance.SkillFolders(context.State.Targets),
            ReadOnly = true,
            Timeout = context.AgentTimeout,
            TranscriptFile = transcript,
        }, cancellationToken).ConfigureAwait(false);
        if (!result.Completed)
        {
            return StageResult.Fail(result.Error ?? "the clarifying agent did not complete", transcript);
        }

        lock (context.State)
        {
            context.State.ClarifyRounds = round;
            if (result.Questions.Count > 0)
            {
                // Recorded before the questions are asked, so a run resumed after the answers revises the plan first.
                context.State.PlanRevisions.Add(Prompts.ClarifyAnswers(round));
            }
        }

        // Throws AwaitingAnswersException when this round has questions; the engine asks them and returns to the planner.
        context.RecordAgent(result);
        return StageResult.Ok($"{context.State.Decisions.Count(d => d.Stage == Id)} decision(s) in {round} round(s); nothing material open", transcript);
    }
}