using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Process;
using Relay.Core.Runs;
using Relay.Core.Stages;
using YamlDotNet.Serialization;

namespace Relay.Cli;

/// <summary>Relay has two commands: 'init' (one-time setup) and 'run' (start or resume a task).</summary>
public static class Program
{
    /// <summary>The one option without a value.</summary>
    private const string AcceptRecommendations = "accept-recommendations";

    private static readonly string[] KnownOptions = ["config", "workspace", "artifacts", "until", AcceptRecommendations];

    private const string Usage = """
        relay init [--workspace DIR] [--artifacts DIR] [--config FILE]
            Create or update relay.yaml, install or update Relay's own Copilot profile (plugins and skills), and check
            prerequisites. Run it again at any time to update. Relay's state defaults to .local in this clone:
            relay.yaml, workspace (clones), runs (reports) and copilot-home.

        relay run TASK_FILE [--until STAGE] [--accept-recommendations] [--config FILE]
            Run, or resume, the task a markdown file describes: what to do, plus links to the work items, pages and
            pipelines that define it (Relay fetches them). Running the same file again resumes its run and picks up
            changes to the file and its sources.
            Relay opens a draft PR per repository once its checks and review pass; people review and merge it.
            --accept-recommendations accepts the clarifying agent's recommended answers when nobody is at the terminal.
        """;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        var options = ParseOptions(args.Skip(1).ToArray(), out var positional);
        var unknown = options.Keys.Except(KnownOptions, StringComparer.OrdinalIgnoreCase).ToList();
        if (unknown.Count > 0)
        {
            return Fail($"Unknown option(s): {string.Join(", ", unknown.Select(o => "--" + o))}.\n\n{Usage}");
        }

        var configPath = ConfigLoader.UserConfigPath(options.GetValueOrDefault("config"));
        try
        {
            return args[0] switch
            {
                "init" => await InitAsync(configPath, options).ConfigureAwait(false),
                "run" when positional.Count == 1 => await RunAsync(configPath, positional[0], options).ConfigureAwait(false),
                _ => Fail(Usage),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return Fail(ex.Message);
        }
    }

    private static async Task<int> RunAsync(string configPath, string taskFile, Dictionary<string, string> options)
    {
        if (!File.Exists(configPath))
        {
            return Fail($"No config at {configPath}. Run 'relay init' first.");
        }

        var config = ConfigLoader.Load(configPath);
        var acceptRecommendations = options.ContainsKey(AcceptRecommendations);
        await using var agent = new CopilotAgentRunner(new PolicyEngine(config.Policies), config.Agent, config.CopilotHome);
        var engine = new RelayEngine(config, BuiltInStages.All(), agent, new ConsoleHuman(acceptRecommendations), Log);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var state = await engine.RunAsync(new RunOptions
        {
            TaskFile = taskFile,
            LiveReport = new LiveReport(),
            UntilStage = options.GetValueOrDefault("until"),
        }, cts.Token).ConfigureAwait(false);

        Console.WriteLine();
        Console.WriteLine($"Status: {state.Status}{(state.Message is null ? "" : " - " + state.Message)}");
        Console.WriteLine($"Report: {Path.Combine(new RunStore(config.Artifacts).RunDirectory(state.RunId), "report.md")}");
        foreach (var target in state.Targets.Where(t => t.PullRequest is not null))
        {
            Console.WriteLine($"PR ({target.Id}): {target.PullRequest}");
        }

        return state.Status switch
        {
            RunStatus.Succeeded or RunStatus.Paused => 0,
            RunStatus.AwaitingAnswers => 2,
            _ => 1,
        };
    }

    private static async Task<int> InitAsync(string configPath, Dictionary<string, string> options)
    {
        // Update only the keys passed on the command line and keep everything else in the developer's file.
        var yaml = File.Exists(configPath)
            ? new DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(File.ReadAllText(configPath)) ?? []
            : new Dictionary<string, object?>();
        var changed = !File.Exists(configPath);

        // Relay's state defaults to .local in the Relay clone wherever relay.yaml lives (see ConfigLoader.LocalStateDirectory).
        var home = ConfigLoader.LocalStateDirectory();
        foreach (var (key, folder) in new[] { ("workspace", "workspace"), ("artifacts", "runs"), ("copilot_home", "copilot-home") })
        {
            if (options.TryGetValue(key, out var value))
            {
                var full = Path.GetFullPath(value);
                changed |= !string.Equals(yaml.GetValueOrDefault(key)?.ToString(), full, StringComparison.OrdinalIgnoreCase);
                yaml[key] = full;
            }
            else
            {
                changed |= yaml.TryAdd(key, Path.Combine(home, folder));
            }
        }

        if (changed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(configPath))!);
            File.WriteAllText(configPath, "# Relay config. Any key in Relay's config/defaults.yaml can be overridden here.\n" + new SerializerBuilder().Build().Serialize(yaml));
        }

        Console.WriteLine($"Config: {configPath}");
        var config = ConfigLoader.Load(configPath);
        Directory.CreateDirectory(config.Workspace);
        if (WorkspaceFence.Write(config.Workspace, Path.GetDirectoryName(ConfigLoader.LocalStateDirectory())!))
        {
            Console.WriteLine("  ok      workspace fenced from Relay's own build settings");
        }

        Directory.CreateDirectory(config.Artifacts);
        Directory.CreateDirectory(config.CopilotHome!);

        var temp = RelayEngine.TempDirectory(config, "init");
        try
        {
            var runner = new CommandRunner(temp);
            var ok = true;
            foreach (var (tool, arg) in new[] { ("git", "--version"), ("gh", "--version"), (OperatingSystem.IsWindows() ? "az.cmd" : "az", "version"), ("pwsh", "--version"), ("copilot", "--version") })
            {
                var found = await TryAsync(runner, tool, [arg]).ConfigureAwait(false);
                ok &= found;
                Console.WriteLine($"  {(found ? "ok     " : "MISSING")} {tool}");
            }

            Console.WriteLine($"  {(await TryAsync(runner, "gh", ["auth", "status"]).ConfigureAwait(false) ? "ok     " : "CHECK  ")} gh signed in");
            var env = new Dictionary<string, string> { ["COPILOT_HOME"] = config.CopilotHome! };
            foreach (var plugin in config.Agent.Plugins)
            {
                // Installing again fetches the latest version, so re-running init also updates every plugin.
                await TryAsync(runner, "copilot", ["plugin", "marketplace", "add", plugin.Marketplace], env).ConfigureAwait(false);
                var installed = await TryAsync(runner, "copilot", ["plugin", "install", plugin.Name], env).ConfigureAwait(false);
                Console.WriteLine($"  {(installed ? "ok     " : "FAILED ")} plugin {plugin.Name}");
                ok &= installed;
            }

            // Each skill is downloaded into a staging profile first and swapped in only on success, so a failed download keeps
            // the previous version. Only the configured skills' folders are replaced; nothing else in the profile is touched.
            var skillsFolder = Path.Combine(config.CopilotHome!, "skills");
            for (var i = 0; i < config.Agent.Skills.Count; i++)
            {
                var skill = config.Agent.Skills[i];
                var staging = Path.Combine(temp, $"skill-{i}");

                // copilot refuses to overwrite a skill, so a staging folder left by an interrupted init must go first.
                RelayEngine.TryDelete(staging);
                var added = await TryAsync(runner, "copilot", ["skill", "add", skill], new() { ["COPILOT_HOME"] = staging }).ConfigureAwait(false)
                    && Directory.Exists(Path.Combine(staging, "skills"));
                if (added)
                {
                    foreach (var downloaded in Directory.GetDirectories(Path.Combine(staging, "skills")))
                    {
                        ReplaceFolder(downloaded, Path.Combine(skillsFolder, Path.GetFileName(downloaded)));
                    }
                }

                Console.WriteLine($"  {(added ? "ok     " : "FAILED ")} skill {skill}");
                ok &= added;
            }

            Console.WriteLine(ok ? "Relay is ready." : "Fix the items above, then run 'relay init' again.");
            return ok ? 0 : 1;
        }
        finally
        {
            RelayEngine.TryDelete(temp);
        }
    }

    private static async Task<bool> TryAsync(CommandRunner runner, string tool, string[] args, Dictionary<string, string>? env = null)
    {
        try
        {
            return (await runner.RunAsync(tool, args, Environment.CurrentDirectory, TimeSpan.FromMinutes(5), environment: env).ConfigureAwait(false)).Succeeded;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Copies next to the destination first (the staging folder may be on another drive), then swaps.</summary>
    private static void ReplaceFolder(string source, string destination)
    {
        var incoming = destination + ".relay-new";
        RelayEngine.TryDelete(incoming);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(incoming, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        if (Directory.Exists(destination))
        {
            Directory.Delete(destination, recursive: true);
        }

        Directory.Move(incoming, destination);
    }

    private static Dictionary<string, string> ParseOptions(string[] args, out List<string> positional)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        positional = [];
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--" + AcceptRecommendations)
            {
                options[AcceptRecommendations] = "true";
            }
            else if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                options[args[i][2..]] = args[++i];
            }
            else
            {
                positional.Add(args[i]);
            }
        }

        return options;
    }

    private static void Log(string message) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}

/// <summary>
/// The console as the human in the loop: answers questions interactively (Enter accepts the recommendation).
/// Unattended, it leaves questions open, except that --accept-recommendations accepts the clarifying agent's
/// recommendations. Mid-run questions always wait for a person.
/// </summary>
internal sealed class ConsoleHuman(bool acceptRecommendations) : IHuman
{
    public Task<IReadOnlyList<Decision>?> AnswerAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected)
        {
            IReadOnlyList<Decision>? accepted = acceptRecommendations && questions.All(q => q.Stage == "clarify")
                ? questions.Select(q => new Decision { Stage = q.Stage, Question = q.Text, Answer = q.Recommendation ?? "(no recommendation)", By = "recommendation" }).ToList()
                : null;
            return Task.FromResult(accepted);
        }

        Console.WriteLine();
        Console.WriteLine($"{questions.Count} question(s). Press Enter to accept the recommendation, or type your answer.");
        var decisions = new List<Decision>();
        for (var i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            Console.WriteLine();
            Console.WriteLine($"Q{i + 1} [{q.Stage}] {q.Text}");
            if (!string.IsNullOrWhiteSpace(q.Why))
            {
                Console.WriteLine($"   Why it matters: {q.Why}");
            }

            if (q.Options.Count > 0)
            {
                Console.WriteLine($"   Options: {string.Join(" | ", q.Options)}");
            }

            Console.Write($"   Recommended: {q.Recommendation}\n   > ");
            var typed = Console.ReadLine()?.Trim();
            decisions.Add(new Decision
            {
                Stage = q.Stage,
                Question = q.Text,
                Answer = string.IsNullOrEmpty(typed) ? q.Recommendation ?? "" : typed,
                By = "human",
            });
        }

        return Task.FromResult<IReadOnlyList<Decision>?>(decisions);
    }
}
