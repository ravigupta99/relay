using System.Security.Cryptography;
using System.Text;
using Relay.Core.Agents;
using Relay.Core.Connectors;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Stages;

/// <summary>
/// The task's starting point, split between code and an agent. Relay itself reads the developer's task file, fetches
/// the tracker items it links (work items, issues, pull requests; <see cref="Sources"/>) verbatim into sources/, and
/// records the work items its pull requests link to. The agent fetches what else bears on the work (documentation
/// pages, items those sources link to) and writes its notes. Relay assembles brief.md from the task file, its own
/// fetches and the notes; every later agent gets the brief. Intake runs on every 'relay run' of the same file and
/// fetches again; the agent runs again only when the task file or a fetched item changed, and then, when a plan
/// exists and the change affects it, reports a plan problem so the run goes back to planning.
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
        var links = Links.InText(task);
        state.WorkItems = [.. links.Where(l => Links.WorkItem(l) is not null)];
        state.Sources = await FetchAsync(context, links, cancellationToken).ConfigureAwait(false);
        var hash = Hash(task + string.Concat(state.Sources.Select(s => $"\n{s.Url}={s.Hash ?? s.Error}")));
        context.Save();

        if (hash == state.IntakeHash && state.Brief is not null && File.Exists(context.BriefFile))
        {
            return StageResult.Ok($"'{state.Title}': task file and fetched sources unchanged; brief kept", context.BriefFile);
        }

        // A plan already exists only when this is a later 'relay run'; only then can a changed source make it wrong. The
        // accepted brief (the one in run.json) is the baseline the agent compares against.
        var planExists = File.Exists(context.PlanFile);
        var previous = Path.Combine(context.RunDirectory, "brief.previous.md");
        if (state.Brief is not null && File.Exists(context.BriefFile))
        {
            File.Move(context.BriefFile, previous, overwrite: true);
        }

        File.Delete(context.IntakeNotesFile);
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

        // A finished agent's notes make the brief, also when it reports a plan problem: the revised plan is made from it.
        var written = result.Completed && result.Questions.Count == 0 && File.Exists(context.IntakeNotesFile);
        if (written)
        {
            var brief = Brief(context, task, await File.ReadAllTextAsync(context.IntakeNotesFile, cancellationToken).ConfigureAwait(false));
            await File.WriteAllTextAsync(context.BriefFile, brief, cancellationToken).ConfigureAwait(false);
            state.Brief = brief;
            state.IntakeHash = hash;
            context.Save();
        }

        context.RecordAgent(result);
        return written
            ? StageResult.Ok($"'{state.Title}': brief written", context.BriefFile, transcript)
            : StageResult.Fail(result.Error ?? $"{Path.GetFileName(context.IntakeNotesFile)} was not written", transcript);
    }

    /// <summary>Fetches every link Relay reads itself into sources/; a failed fetch is recorded for the agent to try its way.</summary>
    private static async Task<List<SourceRecord>> FetchAsync(StageContext context, IReadOnlyList<string> links, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(context.RunDirectory, "sources");
        var records = new List<SourceRecord>();
        foreach (var (url, n) in links.Select((l, i) => (l, i + 1)))
        {
            var record = new SourceRecord { Url = url };
            try
            {
                var content = await Sources.FetchAsync(context.Commands, url, context.TempDirectory,
                    Path.Combine(context.LogsDirectory, $"source-{n}.log"), cancellationToken).ConfigureAwait(false);
                if (content is null)
                {
                    continue;
                }

                Directory.CreateDirectory(folder);
                record.File = Path.Combine("sources", $"source-{n}.md");
                await File.WriteAllTextAsync(Path.Combine(context.RunDirectory, record.File), content, cancellationToken).ConfigureAwait(false);
                record.Hash = Hash(content);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
            {
                record.Error = Prompts.FirstLine(ex.Message);
                context.Log($"[intake] could not fetch {url}: {record.Error}");
            }

            records.Add(record);
        }

        return records;
    }

    /// <summary>The brief every agent gets: the task file and Relay's fetches exactly as they are, then the agent's notes.</summary>
    private static string Brief(StageContext context, string task, string notes)
    {
        var brief = new StringBuilder("## Task\n\n").AppendLine(task.Trim()).AppendLine();
        if (context.State.Sources.Count > 0)
        {
            brief.AppendLine("## Sources fetched by Relay").AppendLine();
            foreach (var source in context.State.Sources)
            {
                brief.AppendLine($"### {source.Url}").AppendLine().AppendLine(source.File is null
                    ? $"Relay could not fetch this link ({source.Error}); the intake notes below say what the agent found."
                    : File.ReadAllText(Path.Combine(context.RunDirectory, source.File)).Trim()).AppendLine();
            }
        }

        return brief.AppendLine(notes.Trim()).ToString();
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
