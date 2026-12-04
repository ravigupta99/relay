using System.Text;
using System.Text.Json;
using Relay.Core.Process;
using static Relay.Core.Connectors.Cli;

namespace Relay.Core.Connectors;

/// <summary>
/// Reads pipeline runs on GitHub Actions and Azure Pipelines, recognized by the shape of their links (<see cref="Links"/>)
/// rather than by the repository's host: a GitHub pull request's checks can run in Azure DevOps. Done in code because
/// the steps are fixed, and the result must be the log as written, not a model's retelling of it.
/// </summary>
public static class Pipelines
{
    /// <summary>Last part of each failed step's log a fix agent gets inline; the full logs are files it can read.</summary>
    private const int TailLines = 80;

    /// <summary>
    /// What a failed CI check's run reports: each failed step, its errors and the end of its log, with the full logs
    /// saved under <paramref name="logStem"/> (logs/ci-target-cycle-n). Throws when the link is not a run Relay can read,
    /// or the host cannot be read; the fix agent then gets the link and reads it itself.
    /// </summary>
    public static async Task<string> FailureAsync(CommandRunner commands, string link, string workingDirectory, string logStem,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (Links.GitHubRun(link) is { } run)
        {
            // --log-failed prints only the failed steps' logs, each line as "job<TAB>step<TAB>text".
            string[] args = run.JobId is null
                ? ["run", "view", run.RunId, "--repo", run.Repository, "--log-failed"]
                : ["run", "view", "--job", run.JobId, "--repo", run.Repository, "--log-failed"];
            var log = logStem + ".log";
            var output = await JsonAsync(commands, "gh", args, workingDirectory, log, cancellationToken).ConfigureAwait(false);
            return $"Failed steps' log (full: {log}), last {TailLines} lines:\n{Tail(output.Split('\n'))}";
        }

        if (Links.AzureBuildRun(link) is { } build)
        {
            return await AzureFailureAsync(commands, build, workingDirectory, logStem, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Relay reads GitHub Actions and Azure Pipelines runs only.");
    }

    /// <summary>
    /// The build's timeline lists every stage, job and task with its result and errors; each failed task's log is read
    /// by its id. Tasks are the leaves, so they say where it failed; jobs and stages are used only when no task failed
    /// (a job that could not start, for example).
    /// </summary>
    private static async Task<string> AzureFailureAsync(CommandRunner commands, AzureBuildRef build, string workingDirectory, string logStem,
        CancellationToken cancellationToken)
    {
        var org = $"https://dev.azure.com/{build.Org}";
        string[] route = ["--route-parameters", $"project={build.Project}", $"buildId={build.BuildId}"];
        var timeline = await JsonAsync(commands, Az, ["devops", "invoke", "--org", org, "--area", "build", "--resource", "timeline", .. route,
            "--api-version", "7.1", "--output", "json"], workingDirectory, logStem + "-timeline.log", cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(timeline);
        var failed = doc.RootElement.GetProperty("records").EnumerateArray()
            .Where(r => Text(r, "result") is "failed" or "canceled")
            .ToList();
        var steps = failed.Where(r => Text(r, "type") == "Task").ToList();
        if (steps.Count == 0)
        {
            steps = failed;
        }

        var text = new StringBuilder();
        foreach (var (step, n) in steps.Take(5).Select((s, i) => (s, i + 1)))
        {
            text.AppendLine($"Failed step '{Text(step, "name")}' ({Text(step, "type")}, {Text(step, "result")}):");
            if (step.TryGetProperty("issues", out var issues) && issues.ValueKind == JsonValueKind.Array)
            {
                foreach (var issue in issues.EnumerateArray().Where(i => Text(i, "type") == "error").Take(10))
                {
                    text.AppendLine($"  error: {Text(issue, "message")}");
                }
            }

            if (step.TryGetProperty("log", out var logRef) && logRef.ValueKind == JsonValueKind.Object && Text(logRef, "id") is { } logId)
            {
                var raw = await JsonAsync(commands, Az, ["devops", "invoke", "--org", org, "--area", "build", "--resource", "logs", .. route,
                    $"logId={logId}", "--api-version", "7.1", "--output", "json"], workingDirectory, null, cancellationToken).ConfigureAwait(false);
                var lines = LogLines(raw);
                var file = $"{logStem}-{n}.log";
                await File.WriteAllLinesAsync(file, lines, cancellationToken).ConfigureAwait(false);
                text.AppendLine($"  Full log: {file}. Last {TailLines} lines:").AppendLine(Tail(lines));
            }
        }

        return text.Length == 0 ? "The build's timeline shows no failed step." : text.ToString().TrimEnd();
    }

    /// <summary>The build logs API answers JSON requests with {"count": n, "value": [lines]}; plain text is taken as it is.</summary>
    private static string[] LogLines(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
            {
                return [.. value.EnumerateArray().Select(l => l.GetString() ?? "")];
            }
        }
        catch (JsonException)
        {
            // Not JSON: the log itself.
        }

        return raw.Split('\n');
    }

    /// <summary>
    /// The latest run of a pipeline, as one line for the status update: its result, what it ran on, when, and its link.
    /// Throws when the link is not a pipeline or the host cannot be read.
    /// </summary>
    public static async Task<string> LatestRunAsync(CommandRunner commands, Pipeline pipeline, string workingDirectory, string logsDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(pipeline);
        var log = Path.Combine(logsDirectory, $"pipeline-{pipeline.Owner}-{pipeline.Id}.log".Replace('/', '-'));
        if (pipeline.IsGitHub)
        {
            var json = await JsonAsync(commands, "gh", ["run", "list", "--repo", $"{pipeline.Owner}/{pipeline.Name}", "--workflow", pipeline.Id, "--limit", "1",
                "--json", "status,conclusion,url,createdAt,headBranch,displayTitle"], workingDirectory, log, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var run = doc.RootElement.EnumerateArray().FirstOrDefault();
            return run.ValueKind != JsonValueKind.Object ? "no runs"
                : $"{(Text(run, "status") == "completed" ? Text(run, "conclusion") : Text(run, "status"))}: \"{Text(run, "displayTitle")}\" on {Text(run, "headBranch")}, {Text(run, "createdAt")} ({Text(run, "url")})";
        }

        var org = $"https://dev.azure.com/{pipeline.Owner}";
        var runs = await JsonAsync(commands, Az, ["pipelines", "runs", "list", "--org", org, "--project", pipeline.Name, "--pipeline-ids", pipeline.Id,
            "--top", "1", "--output", "json"], workingDirectory, log, cancellationToken).ConfigureAwait(false);
        using var list = JsonDocument.Parse(runs);
        var latest = list.RootElement.EnumerateArray().FirstOrDefault();
        return latest.ValueKind != JsonValueKind.Object ? "no runs"
            : $"{Text(latest, "result") ?? Text(latest, "status")}: {Text(latest, "buildNumber")} on {Text(latest, "sourceBranch")}, "
                + $"{Text(latest, "finishTime") ?? "started " + Text(latest, "startTime")} ({org}/{Uri.EscapeDataString(pipeline.Name)}/_build/results?buildId={Text(latest, "id")})";
    }

    private static string Tail(IReadOnlyList<string> lines) =>
        string.Join("\n", lines.Skip(Math.Max(0, lines.Count - TailLines)).Select(l => l.TrimEnd('\r')));
}
