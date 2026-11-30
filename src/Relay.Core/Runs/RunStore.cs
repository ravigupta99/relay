using System.Text.Json;

namespace Relay.Core.Runs;

/// <summary>Persists run state to {artifacts_root}/runs/{runId}/run.json with atomic replace.</summary>
public sealed class RunStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();

    public RunStore(string artifactsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactsRoot);
        RunsRoot = Path.Combine(artifactsRoot, "runs");
    }

    public string RunsRoot { get; }

    public string RunDirectory(string runId) => Path.Combine(RunsRoot, runId);

    /// <summary>Stable, readable run id per work item, so re-running the same item resumes it.</summary>
    public static string RunIdFor(string workItem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workItem);
        var basis = workItem.Trim();
        var isPath = basis.IndexOfAny(['\\', '/']) >= 0;
        var name = isPath ? Path.GetFileNameWithoutExtension(basis.TrimEnd('/', '\\')) : basis;
        var safe = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? char.ToLowerInvariant(c) : '-').ToArray()).Trim('-');
        if (safe.Length > 40)
        {
            safe = safe[..40].Trim('-');
        }

        if (!isPath)
        {
            return $"wi-{safe}";
        }

        // Paths and URLs: readable name plus a short hash of the full input to keep ids unique.
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(basis.ToUpperInvariant())))[..6].ToLowerInvariant();
        return $"wi-{safe}-{hash}";
    }

    public RunState? TryLoad(string runId)
    {
        var path = Path.Combine(RunDirectory(runId), "run.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RunState>(File.ReadAllText(path), Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{path} cannot be read by this version of Relay ({ex.Message}). Move the run folder aside to start the work item fresh.", ex);
        }
    }

    public void Save(RunState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
        {
            var dir = RunDirectory(state.RunId);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "run.json");
            var temp = path + ".tmp";
            var json = JsonSerializer.Serialize(state, Json);
            Retry(() => File.WriteAllText(temp, json));
            Retry(() => File.Move(temp, path, overwrite: true));
        }
    }

    /// <summary>
    /// Sync clients (OneDrive) and antivirus briefly lock a file they are reading, which fails a write or rename with
    /// IOException or UnauthorizedAccessException. Waits and retries for up to about 10 seconds before giving up.
    /// </summary>
    internal static void Retry(Action write)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                write();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(Math.Min(1000, 50 * attempt));
            }
        }
    }
}
