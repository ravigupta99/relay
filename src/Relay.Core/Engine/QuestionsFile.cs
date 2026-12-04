using System.Security.Cryptography;
using System.Text;
using Relay.Core.Runs;

namespace Relay.Core.Engine;

/// <summary>
/// questions.md in the run folder: Relay's open questions as a markdown file the developer answers in place, then runs
/// 'relay run' on the task file again. Inputs to Relay are markdown files the developer edits (the task file, and this),
/// so a run waiting for answers needs no terminal: an unattended run, or an agent driving Relay, gets its answers the
/// same way. The file carries a hash of the questions it was written for, so answers to an earlier set never answer a
/// later one, and Relay never overwrites a file that still matches (the developer may be halfway through it).
/// </summary>
public static class QuestionsFile
{
    public const string Name = "questions.md";

    /// <summary>An answer that takes the question's recommendation.</summary>
    private const string Recommended = "recommended";

    private const string Marker = "<!-- relay-questions: ";

    /// <summary>
    /// Writes the file for the open questions unless it already holds them; deletes it when nothing is open, since the
    /// answers are then decisions in run.json and the report.
    /// </summary>
    public static void Sync(RunState state, string runDirectory)
    {
        ArgumentNullException.ThrowIfNull(state);
        var path = Path.Combine(runDirectory, Name);
        if (state.OpenQuestions.Count == 0)
        {
            RunStore.Retry(() => File.Delete(path));
            return;
        }

        var hash = Hash(state.OpenQuestions);
        if (File.Exists(path) && RunStore.Retry(() => File.ReadAllText(path)).Contains(Marker + hash, StringComparison.Ordinal))
        {
            return;
        }

        var text = new StringBuilder("# Questions from Relay\n\n")
            .AppendLine($"Run `{state.RunId}` is waiting for these answers. Write each answer after its \"Answer:\" line (more lines are fine), save this file, then run again:")
            .AppendLine()
            .AppendLine($"    relay run \"{state.TaskFile}\"")
            .AppendLine()
            .AppendLine($"An empty answer keeps the run waiting. To take Relay's recommendation, write \"{Recommended}\".")
            .AppendLine()
            .AppendLine($"{Marker}{hash} -->");
        for (var i = 0; i < state.OpenQuestions.Count; i++)
        {
            var q = state.OpenQuestions[i];
            // Agent-written text is quoted line by line, so none of its lines can pass for a heading or an answer.
            text.AppendLine().AppendLine($"## Question {i + 1} ({q.Stage}{(q.Target is null ? "" : ", " + q.Target)})").AppendLine()
                .AppendLine(Quote(q.Text)).AppendLine();
            if (!string.IsNullOrWhiteSpace(q.Why))
            {
                text.AppendLine($"- Why it matters: {OneLine(q.Why)}");
            }

            if (q.Options.Count > 0)
            {
                text.AppendLine($"- Options: {string.Join(" · ", q.Options.Select(OneLine))}");
            }

            text.AppendLine($"- Recommended: {OneLine(q.Recommendation ?? "")}").AppendLine().AppendLine("Answer:");
        }

        RunStore.Retry(() => File.WriteAllText(path, text.ToString()));
    }

    /// <summary>
    /// The developer's answers, one per open question in order, or null when the file is missing, was written for other
    /// questions, is untouched, or is partly answered (then <paramref name="missing"/> says which answers are empty). A file that is read is used
    /// up: it is deleted, so its answers can never answer a question asked again later with the same text.
    /// </summary>
    public static IReadOnlyList<Decision>? Read(IReadOnlyList<Question> questions, string runDirectory, out string? missing)
    {
        ArgumentNullException.ThrowIfNull(questions);
        missing = null;
        var path = Path.Combine(runDirectory, Name);
        if (questions.Count == 0 || !File.Exists(path))
        {
            return null;
        }

        var lines = RunStore.Retry(() => File.ReadAllLines(path));
        if (!lines.Any(l => l.Contains(Marker + Hash(questions), StringComparison.Ordinal)))
        {
            return null;
        }

        var answers = AnswerBlocks(lines);
        var empty = Enumerable.Range(0, questions.Count).Where(i => i >= answers.Count || answers[i].Length == 0).Select(i => i + 1).ToList();
        if (empty.Count == questions.Count)
        {
            // Untouched: the developer answers some other way (at the terminal).
            return null;
        }

        if (empty.Count > 0)
        {
            missing = $"{Name} has no answer for question(s) {string.Join(", ", empty)}";
            return null;
        }

        RunStore.Retry(() => File.Delete(path));
        return [.. questions.Select((q, i) => new Decision
        {
            Stage = q.Stage,
            Question = q.Text,
            Answer = answers[i].Equals(Recommended, StringComparison.OrdinalIgnoreCase) ? q.Recommendation ?? answers[i] : answers[i],
            By = "human",
        })];
    }

    /// <summary>The text after each "Answer:" up to the next question heading, in question order.</summary>
    private static List<string> AnswerBlocks(string[] lines)
    {
        var answers = new List<string>();
        StringBuilder? current = null;
        foreach (var line in lines)
        {
            if (line.StartsWith("## Question ", StringComparison.Ordinal))
            {
                Close();
                continue;
            }

            if (current is null && line.StartsWith("Answer:", StringComparison.Ordinal))
            {
                current = new StringBuilder(line["Answer:".Length..].Trim());
            }
            else
            {
                current?.Append('\n').Append(line);
            }
        }

        Close();
        return answers;

        void Close()
        {
            if (current is not null)
            {
                answers.Add(current.ToString().Trim());
                current = null;
            }
        }
    }

    private static string Quote(string text) => string.Join("\n", text.Trim().ReplaceLineEndings("\n").Split('\n').Select(l => "> " + l));

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();

    private static string Hash(IEnumerable<Question> questions) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n\u0000", questions.Select(q => q.Text)))))[..16];
}
