using System.Text.Json;
using Relay.Core.Config;
using Relay.Core.Engine;

namespace Relay.Core.Tests;

/// <summary>The safety rules: agents never push or merge, and Relay pushes only to allow-listed branches.</summary>
[TestClass]
public sealed class PolicyTests
{
    [TestMethod]
    public void Policy_BlocksAgentPushMergeAndDeniedCommands_AndLimitsRelayPushes()
    {
        // The shipped defaults (config/defaults.yaml), with one extra push pattern as a developer's relay.yaml might add.
        var policies = ConfigLoader.Load(Path.Combine(Path.GetTempPath(), "no-relay-yaml-here.yaml")).Policies;
        policies.PushAllow.Add("release/*");
        var policy = new PolicyEngine(policies);

        Assert.IsFalse(policy.EvaluateShell("git push origin HEAD").Allowed);
        Assert.IsFalse(policy.EvaluateShell("git -C repo push").Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh pr merge 12 --squash").Allowed);
        Assert.IsFalse(policy.EvaluateShell("az group delete -n rg").Allowed);
        Assert.IsFalse(policy.EvaluateShell("Send-MailMessage -To x@y").Allowed);
        Assert.IsTrue(policy.EvaluateShell("dotnet test").Allowed);
        Assert.IsTrue(policy.EvaluateShell("git commit -m fix").Allowed);

        // Default policies: only the publish agent may change code hosts and trackers; other agents only read them.
        Assert.IsFalse(policy.EvaluateShell("gh pr comment 42 --repo octo-org/octo-repo --body hi").Allowed);
        Assert.IsTrue(policy.EvaluateShell("gh pr comment 42 --repo octo-org/octo-repo --body hi", externalWrites: true).Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh pr review 42 --approve", externalWrites: true).Allowed, "approving stays human, even for the publish agent");
        Assert.IsFalse(policy.EvaluateShell("gh pr merge 12 --squash", externalWrites: true).Allowed);
        Assert.IsFalse(policy.EvaluateShell("az repos pr create --draft true --auto-complete true", externalWrites: true).Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh api graphql -f query='mutation { mergePullRequest(input: {}) { clientMutationId } }'", externalWrites: true).Allowed);
        Assert.IsTrue(policy.EvaluateShell("az repos pr create --draft true --title x", externalWrites: true).Allowed, "opening a draft PR is the publish agent's job");
        Assert.IsFalse(policy.EvaluateShell("gh pr create --title x --body-file b.md", externalWrites: true).Allowed, "a PR Relay opens is always a draft");
        Assert.IsTrue(policy.EvaluateShell("gh pr create --title \"x\" --draft --body-file b.md", externalWrites: true).Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh pr new --title x", externalWrites: true).Allowed, "gh pr new is gh pr create");
        Assert.IsFalse(policy.EvaluateShell("gh pr create --draft=false --title x", externalWrites: true).Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh pr create --title x --body \"drops the -d flag\"", externalWrites: true).Allowed,
            "a flag mentioned in PR text is not the flag");
        Assert.IsFalse(policy.EvaluateShell("az repos pr create --title x -d \"Body text\"", externalWrites: true).Allowed,
            "az's -d is --description, not the draft flag");
        Assert.IsFalse(PolicyEngine.EvaluateMcpWrite("ado-repo_pull_request_write", Json("""{"action": "create", "title": "x"}""")).Allowed,
            "the ADO tool opens a ready PR unless isDraft is set");
        Assert.IsTrue(PolicyEngine.EvaluateMcpWrite("ado-repo_pull_request_thread_write", Json("""{"action": "create", "content": "Relay update"}""")).Allowed,
            "commenting on the PR is the publish agent's job");
        Assert.IsFalse(PolicyEngine.EvaluateMcpWrite("ado-repo_pull_request_write", Json("""{"action": "vote", "vote": "Approved"}""")).Allowed);
        Assert.IsFalse(PolicyEngine.EvaluateMcpWrite("ado-repo_pull_request_write", Json("""{"action": "update", "autoComplete": true}""")).Allowed);
        Assert.IsFalse(PolicyEngine.EvaluateMcpWrite("github-merge_pull_request", null).Allowed);
        Assert.IsTrue(PolicyEngine.EvaluateMcpWrite("ado-repo_pull_request_write",
            Json("""{"action": "create", "isDraft": true, "description": "Resolves the \"draft\": false merge conflict"}""")).Allowed,
            "opening a draft PR is the publish agent's job, whatever its text says");
        Assert.IsFalse(policy.EvaluateShell("gh pr edit 42 --title x").Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh api repos/octo-org/octo-repo/issues/42/comments -f body=hi").Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh api -X PATCH repos/o/r/pulls/1").Allowed);
        Assert.IsFalse(policy.EvaluateShell("az repos pr update --id 1 --status abandoned").Allowed);
        Assert.IsFalse(policy.EvaluateShell("az boards work-item update --id 1 --state Done").Allowed);
        Assert.IsFalse(policy.EvaluateShell("az devops invoke --area git --resource pullRequestThreads --http-method POST").Allowed);
        Assert.IsTrue(policy.EvaluateShell("gh pr view 42 --json state").Allowed);
        Assert.IsTrue(policy.EvaluateShell("gh api repos/o/r/pulls/1").Allowed);
        Assert.IsTrue(policy.EvaluateShell("az repos pr show --id 1").Allowed);

        Assert.IsTrue(policy.EvaluatePush("relay/wi-1/net").Allowed);
        Assert.IsTrue(policy.EvaluatePush("release/2.0").Allowed);
        Assert.IsFalse(policy.EvaluatePush("main").Allowed);
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
}
