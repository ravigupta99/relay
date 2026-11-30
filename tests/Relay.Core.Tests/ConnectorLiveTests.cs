using Relay.Core.Connectors;
using Relay.Core.Config;
using Relay.Core.Process;

namespace Relay.Core.Tests;

/// <summary>
/// Read-only checks of the connectors against real hosts, using the developer's az and gh sign-in. Skipped unless
/// the environment names what to read, for example:
///   RELAY_LIVE_ADO_REPO=https://dev.azure.com/contoso/Project/_git/repo RELAY_LIVE_ADO_PR=123
///   RELAY_LIVE_ADO_WORKITEM=456 RELAY_LIVE_ADO_ORG=https://dev.azure.com/contoso RELAY_LIVE_ADO_BUILD=789
///   RELAY_LIVE_ADO_PIPELINE=repo-ci RELAY_LIVE_GH_REPO=https://github.com/octo-org/octo-repo RELAY_LIVE_GH_PR=42
/// </summary>
[TestClass]
[TestCategory("live")]
public sealed class ConnectorLiveTests
{
    private string _root = "";

    [TestInitialize]
    public void Setup() => _root = Directory.CreateTempSubdirectory("relay-live-").FullName;

    [TestCleanup]
    public void Cleanup() => Engine.RelayEngine.TryDelete(_root);

    [TestMethod]
    public async Task AzureDevOps_ReadsWorkItemPullRequestFailedBuildAndPipeline()
    {
        var repoUrl = Require("RELAY_LIVE_ADO_REPO");
        var repo = RepoRef.Parse(repoUrl);
        var connector = Connector.For(repo, Commands(), _root, _root)!;
        var config = new RelayConfig { AdoOrg = Environment.GetEnvironmentVariable("RELAY_LIVE_ADO_ORG") };

        var item = await Connector.ForWorkItem(Require("RELAY_LIVE_ADO_WORKITEM"), config, Commands(), _root, _root).ReadWorkItemAsync(Require("RELAY_LIVE_ADO_WORKITEM"), default);
        var pr = await connector.GetPullRequestAsync(repo, Require("RELAY_LIVE_ADO_PR"), default);
        var failure = await connector.GetFailureDetailsAsync(repo,
            new PullRequestCheck("build", CheckState.Failed, $"{repo.AdoOrg}/{repo.Project}/_build/results?buildId={Require("RELAY_LIVE_ADO_BUILD")}", IsCi: true), default);
        var run = await connector.GetLatestPipelineRunAsync(repo, Require("RELAY_LIVE_ADO_PIPELINE"), null, default);

        Console.WriteLine($"work item: {item.Title} ({item.Type})\nPR: {pr.Summary()}\n{failure}\npipeline: {run?.Status} {run?.Result} {string.Join(", ", run?.Stages ?? [])}");
        Assert.IsFalse(string.IsNullOrWhiteSpace(item.Title));
        Assert.IsFalse(string.IsNullOrWhiteSpace(pr.State));
        StringAssert.Contains(failure, "Failed step:");
        Assert.IsNotNull(run);
    }

    /// <summary>
    /// Writes to ADO: opens a draft PR from RELAY_LIVE_ADO_WRITE_BRANCH (an existing throwaway branch), comments, reads it
    /// back, and always abandons it. Optional RELAY_LIVE_ADO_WORKITEM is linked to the PR.
    /// </summary>
    [TestMethod]
    public async Task AzureDevOps_CreatesCommentsAndAbandonsDraftPullRequest()
    {
        var repo = RepoRef.Parse(Require("RELAY_LIVE_ADO_REPO"));
        var branch = Require("RELAY_LIVE_ADO_WRITE_BRANCH");
        var connector = Connector.For(repo, Commands(), _root, _root)!;
        var body = "Relay connector test.\n\n- line two\n- line three: this PR is abandoned automatically.";

        var id = await connector.CreatePullRequestAsync(repo, new PullRequestRequest(branch, null, "[Relay test] connector write path (abandon)", body,
            Environment.GetEnvironmentVariable("RELAY_LIVE_ADO_WORKITEM")), default);
        try
        {
            await connector.CommentAsync(repo, id, "Relay connector test comment.\nSecond line.", default);
            var pr = await connector.GetPullRequestAsync(repo, id, default);
            var show = await Commands().RunAsync("az", ["repos", "pr", "show", "--id", id, "--org", repo.AdoOrg!, "--output", "json"], _root, TimeSpan.FromMinutes(2));

            Console.WriteLine($"PR {id}: {pr.Summary()}");
            StringAssert.Contains(pr.State, "draft");
            StringAssert.Contains(show.Output, "line three", "the multi-line description arrives whole");
        }
        finally
        {
            var abandon = await Commands().RunAsync("az", ["repos", "pr", "update", "--id", id, "--status", "abandoned", "--org", repo.AdoOrg!, "--output", "json"], _root, TimeSpan.FromMinutes(2));
            Console.WriteLine($"abandoned PR {id}: exit {abandon.ExitCode}");
        }
    }

    [TestMethod]
    public async Task GitHub_ReadsPullRequest()
    {
        var repo = RepoRef.Parse(Require("RELAY_LIVE_GH_REPO"));
        var pr = await Connector.For(repo, Commands(), _root, _root)!.GetPullRequestAsync(repo, Require("RELAY_LIVE_GH_PR"), default);

        Console.WriteLine($"PR: {pr.Summary()}");
        Assert.IsFalse(string.IsNullOrWhiteSpace(pr.State));
    }

    private CommandRunner Commands() => new(Path.Combine(_root, "tmp"));

    private static string Require(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new AssertInconclusiveException($"Set {name} to run this live test.");
}
