using Relay.Core.Agents;
using Relay.Core.Engine;

namespace Relay.Core.Stages;

/// <summary>
/// The task's starting point. An agent reads the developer's task file, fetches what it references (work items,
/// issues, pull requests, pipelines, documentation pages) through MCP servers or read-only az and gh, and writes
/// brief.md: the task file plus that material. Every later agent gets the brief. Intake runs again on every
/// 'relay run' of the same file, so the brief follows changes to the task file and its sources; when a change affects
/// a plan that already exists, the agent reports a plan problem and the run goes back to planning.
/// </summary>
public sealed class IntakeStage : IStage
{
    public string Id => "intake";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var state = context.State;
        var task = await File.ReadAllTextAsync(state.TaskFile, cancellationToken).ConfigureAwait(false);
        state.Title = task.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith('#'))?.TrimStart().TrimStart('#').Trim()
            ?? Path.GetFileNameWithoutExtension(state.TaskFile);

        // A plan already exists only when this is a later 'relay run'; only then can a changed source make it wrong. The
        // accepted brief (the one in run.json) becomes the baseline the agent compares against. A brief.md that differs
        // from it is left from an attempt that did not finish (it asked, failed or crashed), so the baseline stays.
        var planExists = File.Exists(context.PlanFile);
        var previous = Path.Combine(context.RunDirectory, "brief.previous.md");
        if (File.Exists(context.BriefFile))
        {
            var accepted = state.Brief == await File.ReadAllTextAsync(context.BriefFile, cancellationToken).ConfigureAwait(false);
            if (accepted)
            {
                File.Move(context.BriefFile, previous, overwrite: true);
            }
            else
            {
                File.Delete(context.BriefFile);
            }
        }

        var transcript = Path.Combine(context.LogsDirectory, "agent-intake.log");
        var result = await context.Agent.RunAsync(new AgentRequest
        {
            Label = "intake",
            Prompt = Prompts.Intake(context, task, File.Exists(previous) ? previous : null, planExists),
            WorkingDirectory = context.RunDirectory,
            Tools = AgentTools.AskQuestions | AgentTools.RecordAssumption | (planExists ? AgentTools.ReportPlanProblem : AgentTools.None),
            Timeout = context.AgentTimeout,
            TranscriptFile = transcript,
        }, cancellationToken).ConfigureAwait(false);

        // A finished agent's brief is accepted, also when it reports a plan problem: the revised plan is made from it.
        if (result.Completed && result.Questions.Count == 0 && File.Exists(context.BriefFile))
        {
            state.Brief = await File.ReadAllTextAsync(context.BriefFile, cancellationToken).ConfigureAwait(false);
            context.Save();
        }

        context.RecordAgent(result);
        return !result.Completed || !File.Exists(context.BriefFile)
            ? StageResult.Fail(result.Error ?? "brief.md was not written", transcript)
            : StageResult.Ok($"'{state.Title}': brief written", context.BriefFile, transcript);
    }
}
