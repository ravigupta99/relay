using Relay.Core.Agents;
using Relay.Core.Engine;

namespace Relay.Core.Stages;

/// <summary>
/// On by default (turn off with stages: { clarify: { enabled: false } }). Grills the developer before anything is
/// planned. A read-only agent, using the grilling skill that 'relay init' installs, finds the open decisions in the
/// work item and asks them a round at a time (the whole frontier per round, each with a recommendation). Relay asks
/// the developer, records the answers as decisions every later agent sees, and runs the next round, until nothing
/// material is open or 'max_rounds' is reached. When nothing is unclear it asks nothing.
/// </summary>
public sealed class ClarifyStage : IStage
{
    public string Id => "clarify";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.State.Stages.Any(s => s.Id == "plan" && s.Status == Runs.StepStatus.Succeeded))
        {
            return StageResult.Ok("skipped: this run was planned before clarify ran");
        }

        var maxRounds = context.Stage.Setting("max_rounds", 3);
        if (context.State.ClarifyRounds >= maxRounds)
        {
            return StageResult.Ok($"{context.State.Decisions.Count(d => d.Stage == Id)} decision(s) in {context.State.ClarifyRounds} round(s); round limit reached");
        }

        var transcript = Path.Combine(context.LogsDirectory, $"agent-clarify-{context.State.ClarifyRounds + 1}.log");
        var result = await context.Agent.RunAsync(new AgentRequest
        {
            Label = "clarify",
            Prompt = Prompts.Clarify(context),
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

        // RecordAgent throws AwaitingAnswersException when this round has questions; the engine asks them and runs the next round.
        context.State.ClarifyRounds++;
        context.RecordAgent(result);
        return StageResult.Ok($"{context.State.Decisions.Count(d => d.Stage == Id)} decision(s) in {context.State.ClarifyRounds} round(s); nothing material open", transcript);
    }
}
