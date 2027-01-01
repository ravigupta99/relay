using System.Text.Json;
using Relay.Core.Engine;
using Relay.Core.Runs;

namespace Relay.Core.Report;

internal sealed class HtmlReportWriter(RunState state, Budget budget, ILiveReport? live, Action<string> log) : IAsyncDisposable
{
    private const string SnapshotTag = "<script type=\"application/json\" id=\"snapshot\">";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Lazy<string> Shell = new(() => Resource("Dashboard.html")
        .Replace("/*STYLE*/", Resource("Dashboard.css"), StringComparison.Ordinal)
        .Replace("/*DASHBOARD*/", Resource("Dashboard.js"), StringComparison.Ordinal)
        .Replace("/*ECHARTS*/", $"/*\n{Resource("NOTICE")}\n{Resource("LICENSE")}\n{Resource("LICENSE-d3")}\n*/\n{Resource("echarts.min.js")}", StringComparison.Ordinal));
    private ILiveReport? _active;

    private static string Resource(string name)
    {
        using var reader = new StreamReader(typeof(HtmlReportWriter).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    public async Task StartAsync(RunStore store)
    {
        if (live is null)
        {
            return;
        }

        try
        {
            await live.StartAsync(Shell.Value, log).ConfigureAwait(false);
            _active = live;
            store.Saved += Update;
            budget.UsageChanged += Update;
            Update();
        }
        catch (Exception ex)
        {
            log($"Could not start live dashboard: {ex.Message}");
        }
    }

    private void Update()
    {
        try
        {
            lock (state)
            {
                if (_active is not null)
                {
                    var snapshot = Capture(final: false);
                    _active.Publish(() => JsonSerializer.Serialize(snapshot, Json), final: false);
                }
            }
        }
        catch (Exception ex)
        {
            log($"Could not update live dashboard: {ex.Message}");
        }
    }

    public void Finish(string directory)
    {
        var path = Path.Combine(directory, "report.html");
        var temp = path + ".tmp";
        try
        {
            object snapshot;
            lock (state)
            {
                snapshot = Capture(final: true);
            }

            var json = JsonSerializer.Serialize(snapshot, Json);
            try
            {
                _active?.Publish(() => json, final: true);
            }
            catch (Exception ex)
            {
                log($"Could not finish live dashboard: {ex.Message}");
            }

            try
            {
                File.WriteAllText(temp, Shell.Value.Replace(SnapshotTag + "null", SnapshotTag + json, StringComparison.Ordinal));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }

            log($"HTML report: {path}");
        }
        catch (Exception ex)
        {
            log($"Could not write report.html: {ex.Message}");
        }
    }

    private static string TargetStatus(TargetRecord target, string? stage)
    {
        if (target.Status != StepStatus.Running ||
            (stage is not null && Phases.TargetSteps.Contains(stage) && target.Steps.GetValueOrDefault(stage) != StepStatus.Succeeded))
        {
            return target.Status.ToString();
        }

        // Running also means the target has more work on a later pass, even after this invocation stops.
        return Phases.TargetSteps.LastOrDefault(step => target.Steps.GetValueOrDefault(step) == StepStatus.Succeeded) switch
        {
            "provision" => "Provisioned",
            "implement" => "Implemented",
            "verify" => "Checks passed",
            Phases.CodeReviewGate => "Review passed",
            "publish" => "Published",
            Phases.Ci => "CI passed",
            _ => "Pending",
        };
    }

    // Copy only display fields. Serialization may happen on a viewer's thread after the run has advanced.
    private object Capture(bool final)
    {
        var now = DateTimeOffset.UtcNow;
        var usage = state.Usage;
        var stage = final ? null : state.Stages.FirstOrDefault(s => s.Status == StepStatus.Running)?.Id;
        var plans = state.PlannedTargets.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        return new
        {
            state.Title,
            state.Status,
            Stage = stage,
            At = now,
            ElapsedMs = state.Invocations.Sum(i => ((i.EndedAt ?? now) - i.StartedAt).TotalMilliseconds),
            AgentMs = usage.AgentMilliseconds,
            usage.MaxAgentMinutes,
            MaxCost = usage.MaxCost is { } limit ? new { limit.Unit, limit.Amount } : null,
            usage.InputTokens,
            usage.OutputTokens,
            Cost = new Dictionary<string, double>(usage.Cost),
            Questions = state.OpenQuestions.Select(q => new { q.Id, q.Target, q.Text }).ToArray(),
            Targets = state.Targets.Select(t => new
            {
                t.Id,
                DependsOn = plans.GetValueOrDefault(t.Id)?.DependsOn.ToArray() ?? [],
                Status = TargetStatus(t, stage),
                t.Note,
                t.PullRequest,
                t.PullRequestState,
            }).ToArray(),
            Units = state.Units.Select(u => new
            {
                u.Label,
                Target = u.Label.Split(':', 2).ElementAtOrDefault(1),
                u.Attempt,
                u.StartedAt,
                u.AgentMilliseconds,
                Running = !final && budget.IsRunning(u),
                u.InputTokens,
                u.OutputTokens,
                u.Cost,
                u.CostUnit,
            }).ToArray(),
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (live is not null)
        {
            try
            {
                await live.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log($"Could not stop live dashboard: {ex.Message}");
            }
        }
    }
}
