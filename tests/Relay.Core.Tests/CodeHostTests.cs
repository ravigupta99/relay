using Relay.Core.Connectors;

namespace Relay.Core.Tests;

/// <summary>
/// What Relay reads from a code host itself: which repository a pull request belongs to, and how the host's own data
/// sorts checks into CI and checks that wait on people. The JSON is the shape gh and az return (checked live).
/// </summary>
[TestClass]
public sealed class CodeHostTests
{
    [TestMethod]
    public void PullRequestUrls_BelongOnlyToTheirOwnRepository_WhicheverWayTheHostSpellsIt()
    {
        var github = CodeHost.For("git@github.com:octo-org/octo-repo.git")!;
        Assert.AreEqual("https://github.com/octo-org/octo-repo/pull/12", github.PullRequestUrl("https://github.com/Octo-Org/octo-repo/pull/12#issuecomment-5"),
            "gh pr comment prints the comment's URL; Relay records the pull request's");
        Assert.IsNull(github.PullRequestUrl("https://github.com/octo-org/other-repo/pull/12"));
        Assert.IsNull(github.PullRequestUrl("https://github.com/octo-org/octo-repo"), "a repository is not a pull request");

        var ado = CodeHost.For("https://contoso@dev.azure.com/contoso/Orders%20Team/_git/orders-api")!;
        Assert.AreEqual("https://dev.azure.com/contoso/Orders%20Team/_git/orders-api/pullrequest/7",
            ado.PullRequestUrl("https://contoso.visualstudio.com/DefaultCollection/Orders%20Team/_git/orders-api/pullrequest/7?_a=overview"),
            "az returns the visualstudio.com spelling of the same repository");
        Assert.IsNull(ado.PullRequestUrl("https://dev.azure.com/contoso/Orders%20Team/_git/orders-client/pullrequest/7"));
        Assert.IsNotNull(CodeHost.For("git@ssh.dev.azure.com:v3/contoso/Orders%20Team/orders-api")?.PullRequestUrl(
            "https://dev.azure.com/contoso/Orders%20Team/_git/orders-api/pullrequest/7"), "an ssh remote is the same repository");

        Assert.IsNull(CodeHost.For(@"D:\remotes\app.git"), "a plain git remote has no pull requests");
    }

    [TestMethod]
    public void Links_RelayFollowsItself_AreRecognizedByShape_OnEitherAzureDevOpsHostName()
    {
        var links = Links.InText("See [the item](https://dev.azure.com/msazure/One/_workitems/edit/40868157), "
            + "https://msazure.visualstudio.com/One/_workitems/edit/12/. And https://github.com/Azure/azure-sdk-for-net/issues/9.");
        CollectionAssert.AreEqual(new[]
        {
            "https://dev.azure.com/msazure/One/_workitems/edit/40868157",
            "https://msazure.visualstudio.com/One/_workitems/edit/12/",
            "https://github.com/Azure/azure-sdk-for-net/issues/9",
        }, links.ToList(), "markdown brackets and trailing punctuation are not part of a link");
        Assert.AreEqual(new WorkItemRef("msazure", "40868157"), Links.WorkItem(links[0]));
        Assert.AreEqual(new WorkItemRef("msazure", "12"), Links.WorkItem(links[1]));
        Assert.IsNull(Links.WorkItem(links[2]));
        Assert.AreEqual(new GitHubItem("Azure", "azure-sdk-for-net", false, "9"), Links.GitHubIssueOrPullRequest(links[2]));

        Assert.AreEqual(new Pipeline("https://dev.azure.com/contoso/Orders%20Team/_build?definitionId=42", false, "contoso", "Orders Team", "42"),
            Links.Pipeline("https://dev.azure.com/contoso/Orders%20Team/_build?definitionId=42"));
        Assert.AreEqual("release.yml", Links.Pipeline("https://github.com/o/r/actions/workflows/release.yml")?.Id);
        Assert.IsNull(Links.Pipeline("https://dev.azure.com/azure-sdk/public/_build/results?buildId=7"), "a single run is not a pipeline");
        Assert.AreEqual(new AzureBuildRef("azure-sdk", "public", "7"), Links.AzureBuildRun("https://dev.azure.com/azure-sdk/public/_build/results?buildId=7&view=logs"),
            "a GitHub check can link a run in Azure Pipelines");
        Assert.AreEqual(new GitHubRunRef("o/r", "5", "6"), Links.GitHubRun("https://github.com/o/r/actions/runs/5/job/6"));
    }

    [TestMethod]
    public void GitHubChecks_AreAllCi_ExceptRunsWaitingForSomeoneToApproveThem()
    {
        var checks = CodeHost.GitHub.Parse("""
            {"state": "OPEN", "headRefOid": "abc123", "statusCheckRollup": [
              {"__typename": "CheckRun", "name": "build", "status": "COMPLETED", "conclusion": "SUCCESS", "detailsUrl": "https://x/1"},
              {"__typename": "CheckRun", "name": "lint", "status": "COMPLETED", "conclusion": "SKIPPED", "detailsUrl": "https://x/2"},
              {"__typename": "CheckRun", "name": "test", "status": "COMPLETED", "conclusion": "FAILURE", "detailsUrl": "https://x/3"},
              {"__typename": "CheckRun", "name": "e2e", "status": "IN_PROGRESS", "conclusion": "", "detailsUrl": "https://x/4"},
              {"__typename": "CheckRun", "name": "deploy-preview", "status": "COMPLETED", "conclusion": "ACTION_REQUIRED", "detailsUrl": "https://x/5"},
              {"__typename": "CheckRun", "name": "deploy-staging", "status": "WAITING", "conclusion": "", "detailsUrl": "https://x/7"},
              {"__typename": "StatusContext", "context": "license/cla", "state": "PENDING", "targetUrl": "https://x/6"}
            ]}
            """);

        Assert.AreEqual(PullRequestOutcome.Open, checks.Outcome);
        CollectionAssert.AreEqual(new[] { "test" }, checks.Failed.Select(c => c.Name).ToArray());
        Assert.IsTrue(checks.Pending, "e2e is still running and license/cla has not reported");
        CollectionAssert.AreEqual(new[] { "deploy-preview", "deploy-staging" }, checks.WaitingOnPeople.ToArray(),
            "a run someone must approve, or whose protected environment someone must release, waits on people");
        Assert.AreEqual("abc123", checks.HeadCommit, "the checks are tied to the commit they ran on");
        Assert.AreEqual(PullRequestOutcome.Merged, CodeHost.GitHub.Parse("""{"state": "MERGED", "statusCheckRollup": []}""").Outcome);
    }

    [TestMethod]
    public void FailingChecksAPersonSaidWaitOnPeople_AreNoLongerCiToFix_WhileOtherFailuresStay()
    {
        // Job names repeat across workflows; the decision covers only the workflow's own job.
        var checks = CodeHost.GitHub.Parse("""
            {"state": "OPEN", "headRefOid": "abc123", "statusCheckRollup": [
              {"__typename": "CheckRun", "workflowName": "ARM API Review", "name": "conclusion", "status": "COMPLETED", "conclusion": "FAILURE", "detailsUrl": "https://x/1"},
              {"__typename": "CheckRun", "workflowName": "Data-Plane API Review", "name": "conclusion", "status": "COMPLETED", "conclusion": "FAILURE", "detailsUrl": "https://x/2"}
            ]}
            """).WithWaitingOnPeople(new HashSet<string> { "ARM API Review / conclusion" });

        CollectionAssert.AreEqual(new[] { "Data-Plane API Review / conclusion" }, checks.Failed.Select(c => c.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "ARM API Review / conclusion" }, checks.WaitingOnPeople.ToArray());
    }

    [TestMethod]
    public void AzureDevOpsPolicies_BlockingBuildsAreCi_TheRestWaitsOnPeople()
    {
        var checks = CodeHost.AzureDevOps.Parse("""{"status": "active"}""", """
            [
              {"status": "rejected", "configuration": {"isBlocking": true, "type": {"displayName": "Build"}, "settings": {"buildDefinitionId": 7}},
               "context": {"buildDefinitionName": "orders-api-pr", "buildId": 101}},
              {"status": "running", "configuration": {"isBlocking": true, "type": {"displayName": "Status"}, "settings": {"defaultDisplayName": "Component Governance"}}},
              {"status": "rejected", "configuration": {"isBlocking": false, "type": {"displayName": "Build"}, "settings": {"buildDefinitionId": 8}}},
              {"status": "notApplicable", "configuration": {"isBlocking": true, "type": {"displayName": "Build"}, "settings": {"buildDefinitionId": 9}}},
              {"status": "queued", "configuration": {"isBlocking": true, "type": {"displayName": "Build"}, "settings": {"buildDefinitionId": 10, "manualQueueOnly": true}},
               "context": {"buildDefinitionName": "orders-api-perf"}},
              {"status": "running", "configuration": {"isBlocking": true, "type": {"displayName": "Build"}, "settings": {"buildDefinitionId": 11}},
               "context": {"buildDefinitionName": "orders-api-integration"}},
              {"status": "queued", "configuration": {"isBlocking": true, "type": {"displayName": "Required reviewers"}, "settings": {}}},
              {"status": "approved", "configuration": {"isBlocking": true, "type": {"displayName": "Work item linking"}, "settings": {}}}
            ]
            """, "https://dev.azure.com/contoso/Orders");

        var failed = checks.Failed.Single();
        Assert.AreEqual("orders-api-pr", failed.Name);
        Assert.AreEqual("https://dev.azure.com/contoso/Orders/_build/results?buildId=101", failed.Link);
        Assert.IsTrue(checks.Pending, "the integration build is still running");
        Assert.HasCount(2, checks.Ci, "optional and not-applicable policies never hold the pull request");
        CollectionAssert.AreEqual(new[] { "Component Governance", "orders-api-perf (queued by hand)", "Required reviewers" }, checks.WaitingOnPeople.ToArray(),
            "status policies are mostly governance gates that clear on approval");
    }
}
