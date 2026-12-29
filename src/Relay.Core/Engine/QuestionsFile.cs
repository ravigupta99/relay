using System.Text;
using System.Text.RegularExpressions;
using Relay.Core.Runs;

namespace Relay.Core.Engine;

/// <summary>
/// questions.md in the run folder: Relay's open questions as a markdown file the developer answers in place, then runs
/// 'relay run' on the task file again. Inputs to Relay are markdown files the developer edits (the task file, and this),
/// so a run waiting for answers needs no terminal: an unattended run, or an agent driving Relay, gets its answers the
/// same way. Each question carries its id in its heading, so answers are matched to questions by id: Relay adds new
/// questions to the file and keeps every answer already written in it. It takes answers by group, a target's questions
/// once all of that target's are answered (they hold back only that target), the run's own questions together.
/// </summary>
public static partial class QuestionsFile
{
    public const string Name = "questions.md";

    /// <summary>An answer that takes the question's recommendation.</summary>
    private const string Recommended = "recommended";

    /// <summary>Gives each open question that has none the run's next id.</summary>
    public static void Number(RunState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        foreach (var question in state.OpenQuestions.Where(q => q.Id.Length == 0))
        {
            question.Id = $"Q{++state.QuestionsAsked}";
        }
    }

    /// <summary>
    /// Writes the file for the open questions, with the answers already written in it for those still open; deletes it
    /// when nothing is open, since the answers are then decisions in run.json and the report.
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

        Number(state);
        var existing = File.Exists(path) ? RunStore.Retry(() => File.ReadAllText(path)) : null;
        var written = existing is null ? new Dictionary<string, string>() : Answers(existing);
        var text = new StringBuilder("# Questions from Relay\n\n")
            .AppendLine($"Run `{state.RunId}` is waiting for these answers. Write each answer after its \"Answer:\" line (more lines are fine), save this file, then run again:")
            .AppendLine()
            .AppendLine($"    relay run \"{state.TaskFile}\"")
            .AppendLine()
            .AppendLine($"An empty answer keeps its question open. To take Relay's recommendation, write \"{Recommended}\". A question about a target holds back "
                + "only that target, and Relay takes a target's answers once all of its questions are answered; the run's own questions are taken together.");
        foreach (var q in state.OpenQuestions)
        {
            // Agent-written text is quoted line by line, so none of its lines can pass for a heading or an answer.
            text.AppendLine().AppendLine($"## Question {q.Id} ({q.Stage}{(q.Target is null ? "" : ", " + q.Target)})").AppendLine()
                .AppendLine(Quote(q.Text)).AppendLine();
            if (!string.IsNullOrWhiteSpace(q.Why))
            {
                text.AppendLine($"- Why it matters: {OneLine(q.Why)}");
            }

            if (q.Options.Count > 0)
            {
                text.AppendLine($"- Options: {string.Join(" · ", q.Options.Select(OneLine))}");
            }

            text.AppendLine($"- Recommended: {OneLine(q.Recommendation ?? "")}").AppendLine()
                .AppendLine(("Answer: " + written.GetValueOrDefault(q.Id, "")).TrimEnd());
        }

        var content = text.ToString();
        if (content != existing)
        {
            RunStore.Retry(() => File.WriteAllText(path, content));
        }
    }

    /// <summary>
    /// The answers the file holds, taken by group: a target's questions once every one of them is answered, the run's own
    /// questions together. <paramref name="started"/> is true when the file answers some, not all, of a group: the
    /// developer is answering there, so nothing else (a prompt, accepted recommendations) may decide those questions.
    /// </summary>
    public static IReadOnlyList<(Question Question, string Answer)> Read(IReadOnlyList<Question> open, string runDirectory, out bool started)
    {
        ArgumentNullException.ThrowIfNull(open);
        started = false;
        var path = Path.Combine(runDirectory, Name);
        if (open.Count == 0 || !File.Exists(path))
        {
            return [];
        }

        var written = Answers(RunStore.Retry(() => File.ReadAllText(path)));
        var taken = new List<(Question, string)>();
        foreach (var group in open.GroupBy(q => q.Target))
        {
            var answers = group.Select(q => (Question: q, Answer: written.GetValueOrDefault(q.Id, ""))).ToList();
            if (answers.All(a => a.Answer.Length > 0))
            {
                taken.AddRange(answers.Select(a => (a.Question,
                    a.Answer.Equals(Recommended, StringComparison.OrdinalIgnoreCase) ? a.Question.Recommendation ?? a.Answer : a.Answer)));
            }
            else
            {
                started |= answers.Any(a => a.Answer.Length > 0);
            }
        }

        return taken;
    }

    /// <summary>The text after each question's "Answer:" up to the next question heading, by question id.</summary>
    private static Dictionary<string, string> Answers(string text)
    {
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        string? id = null;
        StringBuilder? current = null;
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (Heading().Match(line) is { Success: true } heading)
            {
                Close();
                id = heading.Groups["id"].Value;
                continue;
            }

            if (id is not null && current is null && line.StartsWith("Answer:", StringComparison.Ordinal))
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
            if (id is not null && current is not null)
            {
                answers[id] = current.ToString().Trim();
            }

            current = null;
        }
    }

    [GeneratedRegex(@"^## Question (?<id>Q\d+) ")]
    private static partial Regex Heading();

    private static string Quote(string text) => string.Join("\n", text.Trim().ReplaceLineEndings("\n").Split('\n').Select(l => "> " + l));

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();
}
