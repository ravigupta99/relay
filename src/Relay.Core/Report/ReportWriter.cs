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

    public static string Build(RunState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var sb = new StringBuilder();
        var humanMinutes = state.HumanTouches.Sum(h => h.Minutes);
        var agentMinutes = state.Usage.AgentMilliseconds / 60000.0;
        var activeMinutes = state.Invocations.Sum(i => ((i.EndedAt ?? DateTimeOffset.UtcNow) - i.StartedAt).TotalMinutes);

        sb.AppendLine(Inv($"# {state.Title ?? state.WorkItem}"));
        sb.AppendLine();
        sb.AppendLine(Inv($"**Run** `{state.RunId}` · **Work item** {state.WorkItem} · **Profile** {state.Profile ?? "default"} · **Status** {Icon(state.Status)} {state.Status}"));
        if (!string.IsNullOrWhiteSpace(state.Message))
        {
            sb.AppendLine().AppendLine(Inv($"> {state.Message}"));
        }

        if (state.OpenQuestions.Count > 0)
        {
            sb.AppendLine().AppendLine("## Questions for you").AppendLine();
            sb.AppendLine("Run `relay run` on this work item again to answer them.").AppendLine();
            for (var i = 0; i < state.OpenQuestions.Count; i++)
            {
                var q = state.OpenQuestions[i];
                sb.AppendLine(Inv($"{i + 1}. **{q.Text}** ({q.Stage})"));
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
        sb.AppendLine("| Human time | Agent time | Relay running time | Runs | Tokens in / out | AI credits |");
        sb.AppendLine("|---:|---:|---:|---:|---:|---:|");
        sb.AppendLine(Inv($"| {humanMinutes:0.#} min | {agentMinutes:0.#} min | {activeMinutes:0.#} min | {state.Invocations.Count} | {state.Usage.InputTokens:N0} / {state.Usage.OutputTokens:N0} | {state.Usage.AiCredits:0.##} |"));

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
            sb.AppendLine().AppendLine("## External writes").AppendLine();
            state.Writes.ForEach(w => sb.AppendLine(Inv($"- {w.At:yyyy-MM-dd HH:mm} UTC · {w.Detail}")));
        }

        sb.AppendLine().AppendLine("## Runs").AppendLine();
        state.Invocations.ForEach(i => sb.AppendLine(Inv($"- {i.StartedAt:yyyy-MM-dd HH:mm} UTC · {((i.EndedAt ?? DateTimeOffset.UtcNow) - i.StartedAt).TotalMinutes:0.#} min · {i.Outcome?.ToString() ?? "running"}")));

        if (!string.IsNullOrWhiteSpace(state.Brief))
        {
            sb.AppendLine().AppendLine("<details><summary>Work item as given to the agents</summary>").AppendLine().AppendLine(state.Brief.Trim()).AppendLine().AppendLine("</details>");
        }

        return sb.ToString();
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
        sb.AppendLine("  classDef held fill:#e3e3ff,stroke:#3949ab");
        sb.AppendLine("  classDef pending fill:#eee,stroke:#999");
        sb.AppendLine("  classDef skipped fill:#eee,stroke:#999,stroke-dasharray: 3 3");
        return sb.ToString();
    }

    private static string Icon(StepStatus status) => status switch
    {
        StepStatus.Succeeded => "✅",
        StepStatus.Failed => "❌",
        StepStatus.Running => "⏳",
        StepStatus.Held => "⏸️",
        StepStatus.Skipped => "⏭️",
        _ => "•",
    };

    private static string Icon(RunStatus status) => status switch
    {
        RunStatus.Succeeded => "✅",
        RunStatus.Failed => "❌",
        RunStatus.AwaitingApproval => "✋",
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
