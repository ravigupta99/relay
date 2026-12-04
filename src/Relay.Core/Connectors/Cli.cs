using System.ComponentModel;
using System.Text.Json;
using Relay.Core.Process;

namespace Relay.Core.Connectors;

/// <summary>How Relay calls the gh and az CLIs: the developer's own sign-in, JSON on standard output, a log per call.</summary>
internal static class Cli
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    /// <summary>az is a batch script on Windows; CommandRunner runs .cmd files through cmd.exe.</summary>
    public static string Az => OperatingSystem.IsWindows() ? "az.cmd" : "az";

    /// <summary>
    /// Runs a CLI and returns its standard output (hints and warnings go to standard error). Throws when it fails. The
    /// output is also written to <paramref name="log"/>, unless the caller writes it in a better form itself.
    /// </summary>
    public static async Task<string> JsonAsync(CommandRunner commands, string tool, string[] args, string workingDirectory,
        string? log, CancellationToken cancellationToken)
    {
        CommandResult result;
        try
        {
            result = await commands.RunAsync(tool, args, workingDirectory, Timeout, log, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            // Callers fall back on a failed call (the agent reads the link itself); a missing tool is one more failure.
            throw new InvalidOperationException($"{tool} could not be started ({ex.Message}); install it or put it on PATH.", ex);
        }

        return result.Succeeded
            ? result.StandardOutput
            : throw new InvalidOperationException($"{tool} {string.Join(' ', args.Take(3))} failed (exit {result.ExitCode}): {result.Output.Trim()}");
    }

    /// <summary>A string property, or null when the element is not an object or the property is missing or null.</summary>
    public static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ToString()
            : null;

    /// <summary>
    /// A file for text too long or too free-form to pass as a command-line argument, in the working directory (Relay
    /// passes its scratch folder, which is deleted when the invocation ends).
    /// </summary>
    public static async Task<string> ScratchFileAsync(string workingDirectory, string name, string text, CancellationToken cancellationToken)
    {
        var path = Path.Combine(workingDirectory, $"{Path.GetFileNameWithoutExtension(name)}-{Guid.NewGuid():N}{Path.GetExtension(name)}");
        await File.WriteAllTextAsync(path, text, cancellationToken).ConfigureAwait(false);
        return path;
    }
}
