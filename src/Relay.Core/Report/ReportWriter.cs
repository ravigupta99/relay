using System.Globalization;
using System.Text;
using Relay.Core.Runs;

namespace Relay.Core.Report;

/// <summary>
/// Renders run.json as report.md: the one human-readable view of a run. Mermaid diagrams render in VS Code,
/// GitHub and Azure DevOps.
/// </summary>
public static class ReportWriter
{
    public static void Write(RunState state, string runDirectory)
    {
        var report = Build(state);
        Runs.RunStore.Retry(() => File.WriteAllText(Path.Combine(runDirectory, "report.md"), report));
    }

    /// <summary>What was spent of a budget, and by how much it was overshot (cost is counted after it is incurred).</summary>
    private static string Spent(double spent, double? budget, string unit) =>
        budget is not > 0 ? Inv($"{spent:0.##} {unit}")
        : Inv($"{spent:0.##} of {budget:0.##} {unit}") + (spent > budget ? Inv($", {spent - budget:0.##} over") : "");

    /// <summary>Cost per unit, never added across units; the budget shown against its own unit.</summary>
    private static string Cost(UsageTotals usage) => usage.Cost.Count == 0 && usage.MaxCost is null ? "" : string.Join("<br>",
        usage.Cost.Keys.Union(usage.MaxCost is null ? [] : [usage.MaxCost.Unit], StringComparer.OrdinalIgnoreCase)
            .Select(unit => Spent(usage.Cost.GetValueOrDefault(unit),
                string.Equals(unit, usage.MaxCost?.Unit, StringComparison.OrdinalIgnoreCase) ? usage.MaxCost!.Amount : null, unit)));

    public static string Build(RunState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var sb = new StringBuilder();
        var humanMinutes = state.HumanTouches.Sum(h => h.Minutes);
        var agentMinutes = state.Usage.AgentMilliseconds / 60000.0;
        var activeMinutes = state.Invocations.Sum(i => ((i.EndedAt ?? DateTimeOffset.UtcNow) - i.StartedAt).TotalMinutes);

        sb.AppendLine(Inv($"# {state.Title}"));
        sb.AppendLine();
        sb.AppendLine(Inv($"**Run** `{state.RunId}` · **Task file** {state.TaskFile} · **Status** {Icon(state.Status)} {state.Status}"));
        if (!string.IsNullOrWhiteSpace(state.Message))
        {
            sb.AppendLine().AppendLine(Inv($"> {state.Message}"));
        }

        var nextSteps = NextSteps(state);
        if (nextSteps.Count > 0)
        {
            sb.AppendLine().AppendLine("## Next steps for you").AppendLine();
            nextSteps.ForEach(s => sb.AppendLine("- " + s));
        }

        if (state.OpenQuestions.Count > 0)
        {
            sb.AppendLine().AppendLine("## Questions for you").AppendLine();
            for (var i = 0; i < state.OpenQuestions.Count; i++)
            {
                var q = state.OpenQuestions[i];
                sb.AppendLine(Inv($"{i + 1}. **{q.Text}** ({q.Id}, {q.Stage}{(q.Target is null ? "" : ", " + q.Target)})"));
                if (!string.IsNullOrWhiteSpace(q.Why))
                {
                    sb.AppendLine(Inv($"   - Why it matters: {q.Why}"));
                }

                if (q.Options.Count > 0)
                {
                    sb.AppendLine(Inv($"   - Options: {string.Join(" · ", q.Options)}"));
                }

                sb.AppendLine(Inv($"   - Recommended: {q.Recommendation}"));
            }
        }

        sb.AppendLine();
        sb.AppendLine("| Human time | Agent time (budget) | Relay running time | Runs | Tokens in / out | Cost (budget) |");
        sb.AppendLine("|---:|---:|---:|---:|---:|---:|");
        sb.AppendLine(Inv($"| {humanMinutes:0.#} min | {Spent(agentMinutes, state.Usage.MaxAgentMinutes, "min")} | {activeMinutes:0.#} min | {state.Invocations.Count} | {state.Usage.InputTokens:N0} / {state.Usage.OutputTokens:N0} | {Cost(state.Usage)} |"));

        sb.AppendLine().AppendLine("## Flow").AppendLine().AppendLine("```mermaid").Append(Flow(state)).AppendLine("```");

        sb.AppendLine().AppendLine("## Stages").AppendLine();
        sb.AppendLine("| Stage | Status | Attempts | Minutes | Agent min | Summary | Evidence |");
        sb.AppendLine("|---|---|---:|---:|---:|---|---|");
        foreach (var s in state.Stages)
        {
            var minutes = s.StartedAt is null ? "" : Inv($"{((s.EndedAt ?? DateTimeOffset.UtcNow) - s.StartedAt.Value).TotalMinutes:0.#}");
            var evidence = string.Join("<br>", s.Evidence.Select(e => $"[{e}]({e.Replace('\\', '/')})"));
            sb.AppendLine(Inv($"| {s.Id} | {Icon(s.Status)} {s.Status} | {s.Attempts} | {minutes} | {s.AgentMilliseconds / 60000.0:0.#} | {Cell(s.Error ?? s.Summary)} | {evidence} |"));
        }

        if (state.Targets.Count > 0)
        {
            sb.AppendLine().AppendLine("## Targets").AppendLine();
            sb.AppendLine("| Target | Status | Branch | Commits | PR | Note |");
            sb.AppendLine("|---|---|---|---|---|---|");
            foreach (var t in state.Targets)
            {
                var commits = t.BaseCommit == t.HeadCommit ? Short(t.HeadCommit) : $"{Short(t.BaseCommit)}..{Short(t.HeadCommit)}";
                var pr = t.PullRequestState is null ? t.PullRequest : $"{t.PullRequest} ({t.PullRequestState})";
                sb.AppendLine(Inv($"| {t.Id} | {Icon(t.Status)} {t.Status} | {t.Branch} | {commits} | {Cell(pr)} | {Cell(t.Note)} |"));
            }
        }

        foreach (var (name, text) in state.Drafts)
        {
            sb.AppendLine().AppendLine(Inv($"## Draft: {name}")).AppendLine().AppendLine("```text").AppendLine(text.Trim()).AppendLine("```");
        }

        if (state.Decisions.Count > 0)
        {
            sb.AppendLine().AppendLine("## Decisions").AppendLine();
            sb.AppendLine("| Stage | Question | Answer | By |");
            sb.AppendLine("|---|---|---|---|");
            state.Decisions.ForEach(d => sb.AppendLine(Inv($"| {d.Stage} | {Cell(d.Question)} | {Cell(d.Answer)} | {d.By} |")));
        }

        if (state.Assumptions.Count > 0)
        {
            sb.AppendLine().AppendLine("## Assumptions agents made instead of asking").AppendLine();
            state.Assumptions.ForEach(a => sb.AppendLine("- " + Cell(a)));
        }

        sb.AppendLine().AppendLine("## Human touches").AppendLine();
        state.HumanTouches.ForEach(h => sb.AppendLine(Inv($"- {h.At:yyyy-MM-dd HH:mm} UTC · **{h.Kind}** · {h.Minutes:0.#} min · {h.Detail}")));

        if (state.Writes.Count > 0)
        {
            // A write that is not done may or may not be on the host: the next run reads the host before making it again.
            sb.AppendLine().AppendLine("## External writes").AppendLine();
            state.Writes.ForEach(w => sb.AppendLine(Inv($"- {w.At:yyyy-MM-dd HH:mm} UTC · {w.Detail}") + w.Status switch
            {
                WriteStatus.Done => "",
                WriteStatus.Intended => " · **interrupted, not confirmed**",
                _ => Inv($" · **outcome unknown**: {Cell(w.Error)}"),
            }));
        }

        sb.AppendLine().AppendLine("## Runs").AppendLine();
        state.Invocations.ForEach(i => sb.AppendLine(Inv($"- {i.StartedAt:yyyy-MM-dd HH:mm} UTC · {((i.EndedAt ?? DateTimeOffset.UtcNow) - i.StartedAt).TotalMinutes:0.#} min · {i.Outcome?.ToString() ?? (i.EndedAt is null ? "running" : "interrupted")}")));

        if (!string.IsNullOrWhiteSpace(state.Brief))
        {
            sb.AppendLine().AppendLine("<details><summary>Brief as given to the agents</summary>").AppendLine().AppendLine(state.Brief.Trim()).AppendLine().AppendLine("</details>");
        }

        return sb.ToString();
    }

    /// <summary>Everything the run needs from a person, in the order to do it; the details are in the sections below.</summary>
    private static List<string> NextSteps(RunState state)
    {
        var steps = new List<string>();
        var rerun = Inv($"`relay run \"{state.TaskFile}\"`");
        if (state.OpenQuestions.Count > 0)
        {
            steps.Add(Inv($"Answer {state.OpenQuestions.Count} question(s) (below) in [{Engine.QuestionsFile.Name}]({Engine.QuestionsFile.Name}), then run {rerun} again; or run it in a terminal and answer there."));
        }

        if (state.Status == RunStatus.Failed)
        {
            steps.Add(Inv($"Fix what stopped the run (above), then run {rerun} again; it resumes where it stopped."));
        }

        foreach (var t in state.Targets.Where(t => t.PullRequest is not null))
        {
            steps.Add(Inv($"Review `{t.Id}`'s draft pull request and merge it with your team: {t.PullRequest}{(t.PullRequestState is null ? "" : $" ({t.PullRequestState})")}"));
        }

        foreach (var t in state.Targets.Where(t => t.Status == StepStatus.Failed))
        {
            steps.Add(Inv($"`{t.Id}` failed: {Cell(t.Note)}"));
        }

        if (state.Assumptions.Count > 0)
        {
            steps.Add(Inv($"Check the {state.Assumptions.Count} assumption(s) agents made instead of asking (below); correct any you disagree with in review."));
        }

        if (state.Drafts.Count > 0)
        {
            steps.Add(Inv($"Send the drafted message(s) if useful (below): {string.Join(", ", state.Drafts.Keys)}."));
        }

        return steps;
    }

    private static string Flow(RunState state)
    {
        var sb = new StringBuilder("flowchart LR\n");
        string? previous = null;
        foreach (var s in state.Stages)
        {
            var id = "s_" + Sanitize(s.Id);
            sb.AppendLine(Inv($"  {id}[\"{s.Id}\"]:::{s.Status.ToString().ToLowerInvariant()}"));
            if (previous is not null)
            {
                sb.AppendLine(Inv($"  {previous} --> {id}"));
            }

            previous = id;
        }

        foreach (var t in state.Targets)
        {
            sb.AppendLine(Inv($"  t_{Sanitize(t.Id)}([\"{t.Id}\"]):::{t.Status.ToString().ToLowerInvariant()}"));
        }

        sb.AppendLine("  classDef succeeded fill:#d4f7d4,stroke:#2e7d32");
        sb.AppendLine("  classDef failed fill:#fdd,stroke:#c62828");
        sb.AppendLine("  classDef running fill:#fff4c2,stroke:#f9a825");
        sb.AppendLine("  classDef pending fill:#eee,stroke:#999");
        sb.AppendLine("  classDef skipped fill:#eee,stroke:#999,stroke-dasharray: 3 3");
        return sb.ToString();
    }

    private static string Icon(StepStatus status) => status switch
    {
        StepStatus.Succeeded => "✅",
        StepStatus.Failed => "❌",
        StepStatus.Running => "⏳",
        StepStatus.Skipped => "⏭️",
        _ => "•",
    };

    private static string Icon(RunStatus status) => status switch
    {
        RunStatus.Succeeded => "✅",
        RunStatus.Failed => "❌",
        RunStatus.AwaitingAnswers => "❓",
        RunStatus.Paused => "⏸️",
        _ => "⏳",
    };

    private static string Short(string? sha) => string.IsNullOrEmpty(sha) ? "" : sha[..Math.Min(8, sha.Length)];

    private static string Cell(string? text)
    {
        var cell = (text ?? "").Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" ").Trim();
        return cell.Length > 300 ? cell[..300] + "…" : cell;
    }

    private static string Sanitize(string value) => new(value.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    private static string Inv(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
