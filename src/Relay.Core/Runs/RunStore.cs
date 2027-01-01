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

    /// <summary>
    /// Stable, readable run id per task file: its name plus a short hash of its full path, so running the same file
    /// again resumes its run and two files with the same name never share one.
    /// </summary>
    /// <summary>The hash a run id ends with, unique per task file: the short form of the id, for paths.</summary>
    public static string Hash(string runId) => runId[(runId.LastIndexOf('-') + 1)..];

    public static string RunIdFor(string taskFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskFile);
        var path = Path.GetFullPath(taskFile);
        var name = new string(Path.GetFileNameWithoutExtension(path).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? char.ToLowerInvariant(c) : '-').ToArray()).Trim('-');
        if (name.Length > 40)
        {
            name = name[..40].Trim('-');
        }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..6].ToLowerInvariant();
        return $"{name}-{hash}";
    }

    public RunState? TryLoad(string runId)
    {
        var path = Path.Combine(RunDirectory(runId), "run.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<RunState>(File.ReadAllText(path), Json) : null;
    }

    /// <summary>
    /// Opens the run's lock file exclusively, so one process at a time drives a run; null when it is held. The operating
    /// system releases it when the holder ends, also when it crashes, so a crashed run never blocks the next. A run folder
    /// synced between machines does not share the lock.
    /// </summary>
    public FileStream? TryLock(string runId)
    {
        Directory.CreateDirectory(RunDirectory(runId));
        try
        {
            return new FileStream(Path.Combine(RunDirectory(runId), LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public const string LockFile = "run.lock";

    internal event Action? Saved;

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

        Saved?.Invoke();
    }

    /// <summary>
    /// Sync clients (OneDrive) and antivirus briefly lock a file they are reading, which fails a write or rename with
    /// IOException or UnauthorizedAccessException. Waits and retries for up to about 10 seconds before giving up.
    /// </summary>
    internal static void Retry(Action write) => Retry(() => { write(); return true; });

    /// <summary>The same for a read of a file a sync client or antivirus may hold.</summary>
    internal static T Retry<T>(Func<T> access)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return access();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(Math.Min(1000, 50 * attempt));
            }
        }
    }
}
