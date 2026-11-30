using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Process;
using Relay.Core.Runs;
using Relay.Core.Stages;
using YamlDotNet.Serialization;

namespace Relay.Cli;

/// <summary>Relay has two commands: 'init' (one-time setup) and 'run' (start or resume a work item).</summary>
public static class Program
{
    private const string Usage = """
        relay init [--workspace DIR] [--artifacts DIR] [--config FILE]
            Create or update relay.yaml, set up Relay's own Copilot profile, and check prerequisites.

        relay run WORK_ITEM [--profile NAME] [--until STAGE] [--approve STAGE[,STAGE]] [--config FILE]
            Run, or resume, a work item: an ADO work item id, a GitHub issue URL, or a markdown file.
            --approve publish pre-approves publishing; --approve clarify accepts the clarifying agent's
            recommendations when nobody is at the terminal.
        """;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        var options = ParseOptions(args.Skip(1).ToArray(), out var positional);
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
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
        {
            return Fail(ex.Message);
        }
    }

    private static async Task<int> RunAsync(string configPath, string workItem, Dictionary<string, string> options)
    {
        if (!File.Exists(configPath))
        {
            return Fail($"No config at {configPath}. Run 'relay init' first.");
        }

        var config = ConfigLoader.Load(configPath);
        var approved = options.TryGetValue("approve", out var list)
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        await using var agent = new CopilotAgentRunner(new PolicyEngine(config.Policies), config.Agent, config.CopilotHome);
        var engine = new RelayEngine(config, BuiltInStages.All(), agent, new ConsoleHuman(approved), Log);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var state = await engine.RunAsync(new RunOptions
        {
            WorkItem = workItem,
            ProfileName = options.GetValueOrDefault("profile"),
            UntilStage = options.GetValueOrDefault("until"),
        }, cts.Token).ConfigureAwait(false);

        Console.WriteLine();
        Console.WriteLine($"Status: {state.Status}{(state.Message is null ? "" : " - " + state.Message)}");
        Console.WriteLine($"Report: {Path.Combine(new RunStore(config.Artifacts).RunDirectory(state.RunId), "report.md")}");
        return state.Status switch
        {
            RunStatus.Succeeded or RunStatus.Paused => 0,
            RunStatus.AwaitingApproval or RunStatus.AwaitingAnswers => 2,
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
        foreach (var key in new[] { "workspace", "artifacts" })
        {
            if (options.TryGetValue(key, out var value))
            {
                var full = Path.GetFullPath(value);
                changed |= !string.Equals(yaml.GetValueOrDefault(key)?.ToString(), full, StringComparison.OrdinalIgnoreCase);
                yaml[key] = full;
            }
        }

        if (!yaml.ContainsKey("workspace") || !yaml.ContainsKey("artifacts"))
        {
            return Fail("First-time setup needs --workspace DIR (where repositories are cloned) and --artifacts DIR (where run reports go).");
        }

        // Relay's own Copilot profile: per machine, unsynced, safe to delete.
        if (yaml.TryAdd("copilot_home", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "relay", "copilot-home")))
        {
            changed = true;
        }

        if (changed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(configPath))!);
            File.WriteAllText(configPath, "# Relay config. Any key in Relay's config/defaults.yaml can be overridden here.\n" + new SerializerBuilder().Build().Serialize(yaml));
        }

        Console.WriteLine($"Config: {configPath}");
        var config = ConfigLoader.Load(configPath);
        Directory.CreateDirectory(config.Workspace);
        Directory.CreateDirectory(config.Artifacts);
        Directory.CreateDirectory(config.CopilotHome!);

        var temp = RelayEngine.TempDirectory(config, "init");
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
            await TryAsync(runner, "copilot", ["plugin", "marketplace", "add", plugin.Marketplace], env).ConfigureAwait(false);
            var installed = await TryAsync(runner, "copilot", ["plugin", "install", plugin.Name], env).ConfigureAwait(false);
            Console.WriteLine($"  {(installed ? "ok     " : "FAILED ")} plugin {plugin.Name}");
            ok &= installed;
        }

        RelayEngine.TryDelete(temp);
        Console.WriteLine(ok ? "Relay is ready." : "Fix the items above, then run 'relay init' again.");
        return ok ? 0 : 1;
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

    private static Dictionary<string, string> ParseOptions(string[] args, out List<string> positional)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        positional = [];
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length)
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
/// The console as the human in the loop. Approves stages passed with --approve, otherwise asks; answers questions
/// interactively (Enter accepts the recommendation). Unattended, it declines and leaves questions open, except that
/// --approve clarify accepts the clarifying agent's recommendations. Mid-run questions always wait for a person.
/// </summary>
internal sealed class ConsoleHuman(HashSet<string> preApproved) : IHuman
{
    public Task<bool> ApproveAsync(string stage, string description, CancellationToken cancellationToken)
    {
        if (preApproved.Contains(stage))
        {
            return Task.FromResult(true);
        }

        if (Console.IsInputRedirected)
        {
            return Task.FromResult(false);
        }

        Console.WriteLine();
        Console.WriteLine($"Approval needed: {description}");
        Console.Write($"Approve '{stage}'? [y/N] ");
        return Task.FromResult(string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase));
    }

    public Task<IReadOnlyList<Decision>?> AnswerAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected)
        {
            IReadOnlyList<Decision>? accepted = preApproved.Contains("clarify") && questions.All(q => q.Stage == "clarify")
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
