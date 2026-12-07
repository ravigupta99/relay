using System.Diagnostics;
using System.Text;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Relay.Core.Config;
using Relay.Core.Engine;

namespace Relay.Core.Agents;

#pragma warning disable MCPSDK001 // PermissionDecision and related APIs are experimental in the SDK.

/// <summary>
/// Runs agent tasks with the Microsoft Copilot SDK, the same runtime as Copilot CLI, in-process. This is the only
/// file that uses the SDK. Each task gets its own session in the target checkout with Relay's own Copilot profile
/// (plugins installed by 'relay init') and the MCP servers in relay.yaml, and every tool call passes through <see cref="Decide"/>, where Relay's
/// policy is enforced. The SDK also reports tokens and credits per call, which feed the run report.
/// </summary>
public sealed class CopilotAgentRunner : IAgentRunner, IAsyncDisposable
{
    private readonly PolicyEngine _policy;
    private readonly AgentSettings _settings;
    private readonly string? _configDirectory;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private CopilotClient? _client;

    public CopilotAgentRunner(PolicyEngine policy, AgentSettings settings, string? configDirectory)
    {
        _policy = policy;
        _settings = settings;
        _configDirectory = configDirectory;
    }

    public async Task<AgentResult> RunAsync(AgentRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        var denied = new List<string>();
        var toolbox = new RelayToolbox();
        var transcript = new Transcript(request.TranscriptFile);
        var usageGate = new Lock();
        long inputTokens = 0, outputTokens = 0;
        double credits = 0;

        var options = new CreateSessionOptions
        {
            Name = $"relay-{request.Label}".Replace(':', '-'),
            Model = _settings.Model,
            WorkingDirectory = request.WorkingDirectory,
            ConfigDirectory = _configDirectory,
            Permissions = new SessionPermissionOptions
            {
                OnRequest = (permission, _) => Task.FromResult(Decide(permission, request, denied, transcript)),
            },
            Interaction = new SessionInteractionOptions
            {
                OnUserInputRequest = (question, _) => Task.FromResult(Answer(question.Question, request.Tools, toolbox, transcript)),
            },
        };
        var tools = toolbox.Create(request.Tools);
        if (tools.Count > 0)
        {
            options.Tools = new SessionToolOptions { Definitions = [.. tools] };
        }

        // Skill loading is off unless enabled. Config discovery stays off, so nothing from the developer's environment is
        // picked up: sessions get the skills and plugins 'relay init' installed in Relay's own profile, plus the skill
        // folders a stage passes (the target repositories' own skills).
        var profileSkills = _configDirectory is null ? [] : new[] { Path.Combine(_configDirectory, "skills") };
        options.Skills = new SessionSkillOptions { Enabled = true, Directories = [.. request.SkillDirectories.Concat(profileSkills).Where(Directory.Exists)] };
        var plugins = InstalledPlugins(_configDirectory);
        if (plugins.Count > 0)
        {
            options.Plugins = new SessionPluginOptions { Directories = plugins };
        }

        var readable = request.AdditionalDirectories.Concat(request.ReadOnlyDirectories).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (readable.Count > 0)
        {
            options.Filesystem = new CreateSessionFilesystemOptions { AdditionalDirectories = readable };
        }

        if (_settings.McpServers.Count > 0)
        {
            options.Mcp = new SessionMcpOptions
            {
                Servers = _settings.McpServers.ToDictionary(s => s.Key, McpServerConfig (s) => s.Value.Url is not null
                    ? new McpHttpServerConfig { Url = s.Value.Url }
                    : new McpStdioServerConfig
                    {
                        Command = s.Value.Command ?? throw new InvalidOperationException($"MCP server '{s.Key}' in relay.yaml needs a command or a url."),
                        Args = [.. s.Value.Args],
                    }),
            };
        }

        var watch = Stopwatch.StartNew();
        try
        {
            await using var session = await client.CreateSessionAsync(options, cancellationToken).ConfigureAwait(false);
            session.On<SessionEvent>(evt =>
            {
                switch (evt)
                {
                    case AssistantMessageEvent msg when !string.IsNullOrWhiteSpace(msg.Data.Content):
                        transcript.Append("assistant: " + msg.Data.Content);
                        break;
                    case ToolExecutionStartEvent tool:
                        transcript.Append($"tool: {tool.Data.ToolName} {Shorten(tool.Data.Arguments?.ToString())}");
                        break;
                    case ToolExecutionCompleteEvent done:
                        transcript.Append(done.Data.Success
                            ? $"  -> {Shorten(done.Data.Result?.Content, fromEnd: true)}"
                            : $"  -> FAILED: {Shorten(done.Data.Error?.Message)}");
                        break;
                    case SessionSkillsLoadedEvent loaded:
                        transcript.Append("skills: " + string.Join(", ", (loaded.Data.Skills ?? []).Select(s => s.Enabled ? s.Name : s.Name + " (disabled)")));
                        break;
                    case AssistantUsageEvent usage:
                        Interlocked.Add(ref inputTokens, (long)(usage.Data.InputTokens ?? 0));
                        Interlocked.Add(ref outputTokens, (long)(usage.Data.OutputTokens ?? 0));
                        lock (usageGate) { credits += usage.Data.Cost ?? 0; }
                        break;
                }
            });

            var reply = await session.SendAndWaitAsync(request.Prompt, request.Timeout, cancellationToken).ConfigureAwait(false);
            watch.Stop();
            var final = reply?.Data.Content ?? "";
            await transcript.CompleteAsync(final).ConfigureAwait(false);
            return new AgentResult
            {
                Completed = reply is not null,
                FinalMessage = final,
                Duration = watch.Elapsed,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
                AiCredits = credits,
                DeniedActions = denied,
                Assumptions = toolbox.Assumptions,
                Questions = toolbox.Questions,
                Verdict = toolbox.Verdict,
                ProposedTargets = toolbox.Targets,
                ProposedPipelines = toolbox.Pipelines,
                DecisionMap = toolbox.DecisionMap,
                Understanding = toolbox.Understanding,
                PlanProblem = toolbox.PlanProblem,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            watch.Stop();
            await transcript.CompleteAsync("ERROR: " + ex.Message).ConfigureAwait(false);
            return new AgentResult
            {
                Completed = false,
                Duration = watch.Elapsed,
                Error = ex.Message,
                DeniedActions = denied,
                Assumptions = toolbox.Assumptions,
                Questions = toolbox.Questions,
            };
        }
    }

    /// <summary>One line of at most 300 characters; <paramref name="fromEnd"/> keeps the end (where command errors are).</summary>
    /// <summary>Plugin folders under the profile's installed-plugins/&lt;marketplace&gt;/&lt;plugin&gt;.</summary>
    internal static List<string> InstalledPlugins(string? configDirectory)
    {
        var root = configDirectory is null ? null : Path.Combine(configDirectory, "installed-plugins");
        return root is null || !Directory.Exists(root) ? [] : [.. Directory.GetDirectories(root).SelectMany(Directory.GetDirectories)];
    }

    private static string Shorten(string? text, bool fromEnd = false) =>
        string.IsNullOrWhiteSpace(text) ? ""
        : (text.Length <= 300 ? text : fromEnd ? "…" + text[^300..] : text[..300] + "…").ReplaceLineEndings(" ");

    /// <summary>
    /// Every tool call an agent makes comes here first. Shell commands are checked against Relay's policy. Read-only
    /// sessions (the reviewer) may not edit files, and may only run commands the SDK itself classifies as read-only.
    /// </summary>
    private PermissionDecision Decide(PermissionRequest permission, AgentRequest request, List<string> denied, Transcript transcript)
    {
        var readOnly = request.ReadOnly;
        var decision = permission switch
        {
            PermissionRequestShell shell when readOnly && !ReadsOnly(shell) =>
                PolicyDecision.Deny("read-only session: Relay allows only commands it can tell are read-only: reads such as git -C <path> log/show/diff/ls-tree/cat-file/grep, gh and az view/list, and simple commands the runtime classifies as read-only, without redirection. Run them one at a time, or use the view, grep and glob tools"),
            PermissionRequestShell shell => _policy.EvaluateShell(shell.FullCommandText ?? ""),
            PermissionRequestWrite when readOnly => PolicyDecision.Deny("read-only session: file edits are not allowed"),
            PermissionRequestWrite write when !IsInside(write.ResolvedPath ?? write.FileName, request) =>
                PolicyDecision.Deny($"agents may only write inside their working folder ({request.WorkingDirectory}) and the run folder"),
            // The runtime approves tools that declare themselves read-only without asking; the rest come here. No agent
            // changes a code host or tracker: Relay itself pushes, opens pull requests and comments (PublishStage).
            // relay.yaml marks servers whose tools only read without saying so.
            PermissionRequestMcp mcp when !mcp.ReadOnly && _settings.McpServers.GetValueOrDefault(mcp.ServerName ?? "") is not { ReadOnly: true } =>
                PolicyDecision.Deny("this tool can change external state; agents only read code hosts and trackers, and Relay publishes after the checks and review pass"),
            _ => PolicyDecision.Allow,
        };
        if (decision.Allowed)
        {
            return PermissionDecision.ApproveOnce();
        }

        var subject = permission switch
        {
            PermissionRequestShell shell => shell.FullCommandText,
            PermissionRequestMcp mcp => mcp.ToolName,
            _ => null,
        };
        var note = $"{permission.Kind}: {subject} -> {decision.Reason}";
        lock (denied) { denied.Add(note); }
        transcript.Append("denied: " + note);
        return PermissionDecision.Reject(decision.Reason);
    }

    /// <summary>
    /// A command line a read-only session may run: no file redirection, and every command in it either classified
    /// read-only by the runtime or one Relay knows only reads (<see cref="PolicyEngine.IsKnownRead"/>).
    /// </summary>
    private static bool ReadsOnly(PermissionRequestShell shell)
    {
        if (shell.HasWriteFileRedirection)
        {
            return false;
        }

        // Trusted by name only when every command of that name in the line is read-only, so a read-only "git status"
        // never vouches for a "git commit" next to it; that one must be a known read on its own.
        var readOnly = shell.Commands.GroupBy(c => c.Identifier, StringComparer.OrdinalIgnoreCase).Where(g => g.All(c => c.ReadOnly))
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (shell.CommandSegments is not { } segments)
        {
            return shell.Commands.All(c => c.ReadOnly);
        }

        // Every command the runtime found must be accounted for: read-only by its classification, or a segment Relay
        // knows only reads. A command it parsed out of a segment (a substitution) is never waved through by that segment.
        var knownReads = segments.Where(s => PolicyEngine.IsKnownRead(s.FullCommandText ?? "")).Select(s => s.Identifier).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return shell.Commands.All(c => c.ReadOnly || knownReads.Contains(c.Identifier))
            && segments.All(s => readOnly.Contains(s.Identifier) || PolicyEngine.IsKnownRead(s.FullCommandText ?? ""));
    }

    /// <summary>Writes go only to the working folder and the additional folders; read-only folders are excluded.</summary>
    private static bool IsInside(string? path, AgentRequest request)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var full = Path.GetFullPath(path, request.WorkingDirectory);
        return new[] { request.WorkingDirectory }.Concat(request.AdditionalDirectories)
            .Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar)
            .Any(root => full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full + Path.DirectorySeparatorChar == root);
    }

    /// <summary>
    /// Runs are unattended, so the SDK's ask-the-user tool gets the triage rule back: decide reversible, low-risk choices
    /// (recorded as assumptions); for irreversible, security or contract decisions, use Relay's question tool.
    /// </summary>
    private static UserInputResponse Answer(string question, AgentTools tools, RelayToolbox toolbox, Transcript transcript)
    {
        if (tools.HasFlag(AgentTools.MapDecisions))
        {
            // The clarifier's questions are for the developer: deciding them here would hide exactly what it must surface.
            transcript.Append("question (to the decision map): " + question);
            return new UserInputResponse
            {
                Answer = $"No human is watching this session, so do not decide it: list it as an open decision, with why it matters, options and a recommendation, in {RelayToolbox.MapDecisionsName}. Relay asks the developer.",
                WasFreeform = true,
            };
        }

        var answer = "No human is watching this session. If the choice is reversible and low-risk, choose the most reasonable option, "
            + (tools.HasFlag(AgentTools.RecordAssumption) ? $"record it with {RelayToolbox.RecordAssumptionName}, " : "state it in your final summary, ")
            + "and continue."
            + (tools.HasFlag(AgentTools.AskQuestions)
                ? $" If it is irreversible, security-relevant, or changes a contract (public API, schema, data format, shared config), call {RelayToolbox.AskQuestionsName}; Relay will ask a human and run you again with the answer."
                : "");
        toolbox.AddAssumption("(asked, decided unattended) " + question);
        transcript.Append("question (auto-answered): " + question);
        return new UserInputResponse { Answer = answer, WasFreeform = true };
    }

    /// <summary>
    /// The agent's transcript, appended as the session runs so progress is visible from outside. The file may live in a
    /// synced folder that briefly locks it; lines that cannot be written yet are kept and written with the next line,
    /// and the whole transcript is rewritten when the session ends.
    /// </summary>
    private sealed class Transcript(string? file)
    {
        private readonly StringBuilder _all = new();
        private readonly StringBuilder _unwritten = new();
        private readonly Lock _gate = new();
        private bool _started;

        public void Append(string line)
        {
            lock (_gate)
            {
                _all.AppendLine(line);
                _unwritten.AppendLine(line);
                if (file is null)
                {
                    return;
                }

                try
                {
                    KeepPrevious();
                    File.AppendAllText(file, _unwritten.ToString());
                    _unwritten.Clear();
                }
                catch (IOException)
                {
                    // Kept in _unwritten; written with the next line or at the end.
                }
            }
        }

        public async Task CompleteAsync(string final)
        {
            if (file is null)
            {
                return;
            }

            string text;
            lock (_gate)
            {
                text = _all + "\n--- final ---\n" + final;
                KeepPrevious();
            }

            await Task.Run(() => Runs.RunStore.Retry(() => File.WriteAllText(file, text))).ConfigureAwait(false);
        }

        /// <summary>
        /// A rerun of the same agent task (a resumed run) writes the same file name; the earlier transcript is kept
        /// as name.1.log, name.2.log, and so on. Runs once, under the lock, before the first write.
        /// </summary>
        private void KeepPrevious()
        {
            if (_started || file is null)
            {
                return;
            }

            _started = true;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (!File.Exists(file))
            {
                return;
            }

            var stem = Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file));
            var n = 1;
            while (File.Exists($"{stem}.{n}{Path.GetExtension(file)}"))
            {
                n++;
            }

            try
            {
                File.Move(file, $"{stem}.{n}{Path.GetExtension(file)}");
            }
            catch (IOException)
            {
                // Best effort: if the old transcript is locked, it is overwritten as before.
            }
        }
    }

    private async Task<CopilotClient> GetClientAsync(CancellationToken cancellationToken)
    {
        if (_client is not null)
        {
            return _client;
        }

        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_client is null)
            {
                IsolateFromHostSession(_configDirectory);
                var client = new CopilotClient(new CopilotClientOptions { Mode = CopilotClientMode.CodingAgent });
                await client.StartAsync(cancellationToken).ConfigureAwait(false);
                _client = client;
            }

            return _client;
        }
        finally
        {
            _startLock.Release();
        }
    }

    /// <summary>
    /// Relay agents must not inherit the launching developer's Copilot session (personal instructions,
    /// CLI path, session ids). Clears inherited COPILOT_* variables except an explicit auth token and
    /// pins COPILOT_HOME to Relay's isolated profile.
    /// </summary>
    internal static void IsolateFromHostSession(string? configDirectory)
    {
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(n => n.StartsWith("COPILOT_", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(n, "COPILOT_GITHUB_TOKEN", StringComparison.OrdinalIgnoreCase))
            .ToList())
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        if (!string.IsNullOrWhiteSpace(configDirectory))
        {
            Environment.SetEnvironmentVariable("COPILOT_HOME", configDirectory);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }

        _startLock.Dispose();
    }
}
