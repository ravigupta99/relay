using Relay.Core.Agents;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// Understand phase, after each plan draft (on by default; turn off with stages: { clarify: { enabled: false } }). A
/// read-only agent, using the grilling skill that 'relay init' installs, reads the brief and the draft plan and maps
/// the decisions they involve (relay_map_decisions): each settled, and by what, or open, with a recommendation. Relay
/// asks every open decision, a round at a time; in the first round it also asks the developer to confirm the
/// understanding the agent states. The map is required and checked in code, so a clarifier that skips the work cannot
/// pass for one that found nothing open. Answers send the plan back for revision, and the loop goes on until nothing
/// material is open or 'max_rounds' is reached; after that the planner decides what is still open and records it as
/// assumptions for the plan review gate.
/// </summary>
public sealed class ClarifyStage : IStage
{
    public string Id => "clarify";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var maxRounds = context.Stage.Setting("max_rounds", 10);
        // The limit counts rounds that asked something, not passes: every plan revision gets a clarifier pass, and one
        // that finds nothing open must not use up the rounds (found in the pilot: later plans went unchecked).
        if (context.State.ClarifyQuestionRounds >= maxRounds)
        {
            return StageResult.Ok($"{context.State.ClarifyQuestionRounds} question round(s); round limit reached, the plan's own assumptions cover the rest");
        }

        var round = context.State.ClarifyRounds + 1;
        var transcript = Path.Combine(context.LogsDirectory, $"agent-clarify-{round}.log");
        string? missing = null;
        AgentResult result;
        // One retry: an agent that ends its turn without the map is told what is missing and runs again.
        for (var attempt = 0; ; attempt++)
        {
            result = await context.Agent.RunAsync(new AgentRequest
            {
                Label = "clarify",
                Prompt = Prompts.Clarify(context, firstRound: round == 1) + (missing is null ? "" : "\n\n" + Prompts.ClarifyIncomplete(missing)),
                WorkingDirectory = context.RunDirectory,
                ReadOnlyDirectories = [context.Config.Workspace],
                SkillDirectories = RepositoryGuidance.SkillFolders(context.State.Targets),
                Tools = AgentTools.MapDecisions | AgentTools.RecordAssumption,
                ReadOnly = true,
                Timeout = context.AgentTimeout,
                TranscriptFile = transcript,
            }, cancellationToken).ConfigureAwait(false);
            if (!result.Completed)
            {
                return StageResult.Fail(result.Error ?? "the clarifying agent did not complete", transcript);
            }

            missing = result.DecisionMap is null ? $"you ended your turn without calling {RelayToolbox.MapDecisionsName}"
                : round == 1 && result.Understanding is null ? $"this is the first round, and your {RelayToolbox.MapDecisionsName} call gave no understanding"
                : null;
            if (missing is null)
            {
                break;
            }

            // An incomplete attempt's questions are not asked; its time and tokens still count.
            context.RecordAgent(result with { Questions = [] });
            if (attempt == 1)
            {
                return StageResult.Fail($"the clarifying agent gave no complete decision map: {missing}", transcript);
            }
        }

        if (round == 1)
        {
            // Relay words the confirmation itself and asks it first, in the first round only, so every run asks it the
            // same way and a later round's restated understanding never reopens the loop.
            result = result with { Questions = [Confirmation(result.Understanding!), .. result.Questions] };
        }

        var map = Path.Combine(context.LogsDirectory, $"clarify-{round}-decisions.md");
        RunStore.Retry(() => File.WriteAllText(map, $"# Clarify round {round}: decision map\n\n"
            + (round == 1 ? $"Understanding to confirm: {result.Understanding}\n\n" : "")
            + string.Join("\n", result.DecisionMap!) + "\n"));
        lock (context.State)
        {
            context.State.ClarifyRounds = round;
            if (result.Questions.Count > 0)
            {
                context.State.ClarifyQuestionRounds++;
                // Recorded before the questions are asked, so a run resumed after the answers revises the plan first.
                context.State.PlanRevisions.Add(Prompts.ClarifyAnswers(round));
            }
        }

        // Throws AwaitingAnswersException when this round has questions; the engine asks them and returns to the planner.
        context.RecordAgent(result);
        return StageResult.Ok($"{context.State.Decisions.Count(d => d.Stage == Id)} decision(s) in {round} round(s); "
            + $"{result.DecisionMap!.Count} mapped, nothing material open", map, transcript);
    }

    /// <summary>Marks the confirmation of Relay's understanding and its answer (<see cref="Question.Key"/>).</summary>
    internal const string UnderstandingKey = "understanding";

    private const string Confirmed = "Yes, as stated";

    /// <summary>A misread task is the costliest mistake, so the developer confirms Relay's understanding once, up front.</summary>
    private static Question Confirmation(string understanding) => new()
    {
        Key = UnderstandingKey,
        Text = $"Is Relay's understanding right? {understanding}",
        Why = "This confirms the goal and acceptance criteria before anything is built.",
        Recommendation = Confirmed,
        Options = [Confirmed, "No: say what to change"],
    };

    /// <summary>Answers that only agree. Anything longer may carry a correction ("yes, except ...").</summary>
    private static readonly HashSet<string> Agreements = new(StringComparer.OrdinalIgnoreCase)
    {
        "yes, as stated", "yes as stated", "yes", "y", "ok", "okay", "correct", "right", "confirmed", "agreed",
    };

    /// <summary>
    /// True when the developer corrected Relay's understanding rather than confirming it. Only a plain agreement
    /// confirms: a missed correction would leave text the developer ruled out in the plan, while a needless rewrite only
    /// costs one planner pass.
    /// </summary>
    internal static bool UnderstandingCorrected(RunState state) =>
        state.Decisions.Any(d => d.Key == UnderstandingKey && !Agreements.Contains(d.Answer.Trim().TrimEnd('.', '!')));
}
