using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Connectors;
using Relay.Core.Engine;
using Relay.Core.Process;
using Relay.Core.Runs;

namespace Relay.Core.Tests;

/// <summary>
/// A comment is the write a read of the host cannot always settle: its hidden marker shows it was posted, but a missing
/// marker does not show it was not. The host here is scripted; pushes are covered end to end against a real git remote.
/// </summary>
[TestClass]
public sealed class OutboundWritesTests
{
    private const string Url = "https://github.com/o/r/pull/1";
    private static readonly TargetDefinition Target = new() { Id = "app", Repo = "https://github.com/o/r" };
    private string _root = "";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "relay-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup() => RelayEngine.TryDelete(_root);

    [TestMethod]
    public async Task CommentWhoseAttemptFailedAfterItReachedTheHost_IsFoundByItsMarker_AndNotPostedAgain()
    {
        var (context, record) = Arrange();
        var host = new ScriptedHost { FailNextComment = true };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => context.Outbound.CommentAsync(Target, record, host, Url, "update", default));
        Assert.AreEqual(WriteStatus.Unknown, context.State.Writes.Single().Status);

        await context.Outbound.CommentAsync(Target, record, host, Url, "update", default);

        Assert.HasCount(1, host.Comments, "the comment reached the host once and is not posted again");
        Assert.AreEqual(WriteStatus.Done, context.State.Writes.Single().Status);
        Assert.IsEmpty(context.State.OpenQuestions);
    }

    [TestMethod]
    public async Task CommentTheHostDoesNotShowAfterAnInterruptedAttempt_IsAskedAbout_AndPostedOnlyWhenAPersonSaysSo()
    {
        var (context, record) = Arrange();
        var host = new ScriptedHost();
        // As run.json is when Relay stopped while posting the comment.
        context.State.Writes.Add(new WriteRecord { Key = $"comment:app:{record.HeadCommit}", Status = WriteStatus.Intended, Attempts = 1 });

        await Assert.ThrowsExactlyAsync<AwaitingAnswersException>(() => context.Outbound.CommentAsync(Target, record, host, Url, "update", default));

        Assert.IsEmpty(host.Comments, "a missing marker does not prove the comment was not posted");
        var question = context.State.OpenQuestions.Single();
        Assert.AreEqual("app", question.Target, "the question is about its target");

        context.State.OpenQuestions.Clear();
        context.State.Decisions.Add(new Decision { Key = question.Key, Answer = question.Recommendation! });
        await context.Outbound.CommentAsync(Target, record, host, Url, "update", default);
        await context.Outbound.CommentAsync(Target, record, host, Url, "update", default);

        StringAssert.Contains(host.Comments.Single(), $"<!-- relay-write comment:app:{record.HeadCommit} -->", "posted once, carrying its key");
        var write = context.State.Writes.Single();
        Assert.AreEqual(WriteStatus.Done, write.Status);
        Assert.AreEqual(2, write.Attempts);
    }

    private (StageContext Context, TargetRecord Record) Arrange()
    {
        var config = new RelayConfig();
        var state = new RunState { RunId = "test-run" };
        var store = new RunStore(_root);
        var context = new StageContext
        {
            Config = config, State = state, Store = store, RunDirectory = store.RunDirectory(state.RunId), TempDirectory = Path.Combine(_root, "tmp"),
            Policy = new PolicyEngine(config.Policies), Budget = new Budget(state, config.Limits, new NoAgent(), () => store.Save(state)),
            Commands = new CommandRunner(Path.Combine(_root, "tmp")), Targets = [Target], Pipeline = [], Stage = new StageDefinition { Id = "publish" }, Log = _ => { },
        };
        return (context, new TargetRecord { Id = "app", Branch = "relay/test-run/app", HeadCommit = "0123456789abcdef0123456789abcdef01234567" });
    }

    /// <summary>Holds the comments that reached it; a failing call can still have reached it, as a timeout can.</summary>
    private sealed class ScriptedHost : CodeHost
    {
        public List<string> Comments { get; } = [];
        public bool FailNextComment { get; set; }

        public override Task CommentAsync(CommandRunner commands, string pullRequestUrl, string text, string workingDirectory, string logsDirectory, CancellationToken cancellationToken)
        {
            Comments.Add(text);
            if (FailNextComment)
            {
                FailNextComment = false;
                throw new InvalidOperationException("gh pr comment failed (exit -1): timed out");
            }

            return Task.CompletedTask;
        }

        public override Task<bool> HasCommentAsync(CommandRunner commands, string pullRequestUrl, string marker, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(Comments.Any(c => c.Contains(marker, StringComparison.Ordinal)));

        public override string? PullRequestUrl(string url) => throw new NotSupportedException();
        public override Task<PullRequestChecks> ReadAsync(CommandRunner commands, string pullRequestUrl, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<bool> CanPushAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<Fork?> FindForkAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task CreateForkAsync(CommandRunner commands, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<FoundPullRequest?> FindPullRequestAsync(CommandRunner commands, string? headOwner, string branch, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<string> OpenDraftPullRequestAsync(CommandRunner commands, PullRequestDraft draft, string workingDirectory, string logsDirectory, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoAgent : IAgentRunner
    {
        public string CostUnit => "ai_credits";

        public Task<AgentResult> RunAsync(AgentRequest request, Action<AgentUsage> onUsage, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
