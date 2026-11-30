using System.Diagnostics;
using System.Text;

namespace Relay.Core.Process;

/// <param name="Output">Standard output and error, interleaved as written (for logs and error messages).</param>
/// <param name="StandardOutput">Standard output only (for parsing; tools print hints and warnings on standard error).</param>
public sealed record CommandResult(int ExitCode, string Output, TimeSpan Duration, bool TimedOut, string StandardOutput = "")
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

/// <summary>Runs external commands with a timeout, a redirected temp directory and a log file.</summary>
public sealed class CommandRunner
{
    private readonly string _tempDirectory;

    public CommandRunner(string tempDirectory)
    {
        _tempDirectory = tempDirectory;
        Directory.CreateDirectory(tempDirectory);
    }

    /// <summary>Runs an executable with arguments (no shell interpretation).</summary>
    public Task<CommandResult> RunAsync(string fileName, IEnumerable<string> arguments, string workingDirectory,
        TimeSpan timeout, string? logFile = null, IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(fileName) { WorkingDirectory = workingDirectory };
        var azurePython = OperatingSystem.IsWindows() && fileName is "az" or "az.cmd" ? AzurePython() : null;
        if (azurePython is not null)
        {
            // az.cmd only forwards to the CLI's bundled Python. Calling it directly keeps multi-line
            // arguments (PR text) intact, which cmd.exe would cut at the first newline.
            info = new ProcessStartInfo(azurePython) { WorkingDirectory = workingDirectory };
            info.ArgumentList.Add("-IBm");
            info.ArgumentList.Add("azure.cli");
            info.Environment["AZ_INSTALLER"] = "MSI";
        }
        else if (OperatingSystem.IsWindows() && (fileName == "az" || fileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)))
        {
            // Batch scripts (az.cmd, npm.cmd) cannot be started directly; run them through cmd.exe.
            info = new ProcessStartInfo("cmd.exe") { WorkingDirectory = workingDirectory };
            info.ArgumentList.Add("/d");
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(fileName == "az" ? "az.cmd" : fileName);
        }

        foreach (var arg in arguments)
        {
            info.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            info.Environment[key] = value;
        }

        return ExecuteAsync(info, timeout, logFile, cancellationToken);
    }

    /// <summary>Runs a shell command line: pwsh on Windows when available, otherwise the platform shell.</summary>
    public Task<CommandResult> RunShellAsync(string commandLine, string workingDirectory, TimeSpan timeout,
        string? logFile = null, CancellationToken cancellationToken = default)
    {
        ProcessStartInfo info;
        if (OperatingSystem.IsWindows())
        {
            info = new ProcessStartInfo("pwsh") { WorkingDirectory = workingDirectory };
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-NonInteractive");
            info.ArgumentList.Add("-Command");
            info.ArgumentList.Add(commandLine);
        }
        else
        {
            info = new ProcessStartInfo("/bin/bash") { WorkingDirectory = workingDirectory };
            info.ArgumentList.Add("-lc");
            info.ArgumentList.Add(commandLine);
        }

        return ExecuteAsync(info, timeout, logFile, cancellationToken);
    }

    private async Task<CommandResult> ExecuteAsync(ProcessStartInfo info, TimeSpan timeout, string? logFile,
        CancellationToken cancellationToken)
    {
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardErrorEncoding = Encoding.UTF8;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.Environment["TEMP"] = _tempDirectory;
        info.Environment["TMP"] = _tempDirectory;
        info.Environment["TMPDIR"] = _tempDirectory;
        info.Environment["PYTHONIOENCODING"] = "utf-8";

        var output = new StringBuilder();
        var stdout = new StringBuilder();
        var watch = Stopwatch.StartNew();
        using var process = new System.Diagnostics.Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (output) { output.AppendLine(e.Data); stdout.AppendLine(e.Data); } } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (output) { output.AppendLine(e.Data); } } };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            process.Kill(entireProcessTree: true);
            if (!timedOut)
            {
                throw;
            }
        }

        watch.Stop();
        string text, standardOutput;
        lock (output)
        {
            text = output.ToString();
            standardOutput = stdout.ToString();
        }

        if (logFile is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
            await File.WriteAllTextAsync(logFile,
                $"> {info.FileName} {string.Join(' ', info.ArgumentList)}\n> cwd: {info.WorkingDirectory}\n\n{text}",
                CancellationToken.None).ConfigureAwait(false);
        }

        return new CommandResult(timedOut ? -1 : process.ExitCode, text, watch.Elapsed, timedOut, standardOutput);
    }

    /// <summary>The Azure CLI's bundled python.exe (next to wbin\az.cmd), or null when az is not an MSI install.</summary>
    private static string? AzurePython()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(dir, "az.cmd")) && Path.GetFullPath(Path.Combine(dir, "..", "python.exe")) is var python && File.Exists(python))
            {
                return python;
            }
        }

        return null;
    }
}
