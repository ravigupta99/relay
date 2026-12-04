using Relay.Core.Config;
using Relay.Core.Engine;

namespace Relay.Core.Tests;

/// <summary>The safety rules: agents never push or change a code host, and Relay pushes only to allow-listed branches.</summary>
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

        // Agents only read code hosts and trackers, whatever relay.yaml says: Relay itself opens and updates pull requests.
        Assert.IsFalse(policy.EvaluateShell("gh pr comment 42 --repo octo-org/octo-repo --body hi").Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh pr create --draft --title x").Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh pr review 42 --approve").Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh repo fork Azure/azure-sdk-for-net --clone=false").Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh pr edit 42 --title x").Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh api repos/octo-org/octo-repo/issues/42/comments -f body=hi").Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh api -X PATCH repos/o/r/pulls/1").Allowed);
        Assert.IsFalse(policy.EvaluateShell("gh api graphql -f query='mutation { mergePullRequest(input: {}) { clientMutationId } }'").Allowed);
        Assert.IsFalse(policy.EvaluateShell("az repos pr create --draft true --title x").Allowed);
        Assert.IsFalse(policy.EvaluateShell("az repos pr update --id 1 --status abandoned").Allowed);
        Assert.IsFalse(policy.EvaluateShell("az repos pr set-vote --id 1 --vote approve").Allowed);
        Assert.IsFalse(policy.EvaluateShell("az boards work-item update --id 1 --state Done").Allowed);
        Assert.IsFalse(policy.EvaluateShell("az devops invoke --area git --resource pullRequestThreads --http-method POST").Allowed);
        Assert.IsFalse(policy.EvaluateShell("az pipelines run --id 12").Allowed);
        Assert.IsTrue(policy.EvaluateShell("gh pr view 42 --json state").Allowed);
        Assert.IsTrue(policy.EvaluateShell("gh run view 7 --repo o/r --log-failed").Allowed);
        Assert.IsTrue(policy.EvaluateShell("gh api repos/o/r/pulls/1").Allowed);
        Assert.IsTrue(policy.EvaluateShell("az repos pr show --id 1").Allowed);
        Assert.IsTrue(policy.EvaluateShell("az pipelines runs list --pipeline-ids 12").Allowed);
        Assert.IsTrue(policy.EvaluateShell("az devops invoke --area build --resource timeline --route-parameters project=p buildId=1").Allowed);

        // Writes however the flags are spelled; reads through the same REST commands stay allowed.
        foreach (var write in new[]
        {
            "gh api --method=DELETE repos/o/r/git/refs/heads/main", "gh api repos/o/r/pulls --input=body.json", "gh api repos/o/r/issues/1/comments -fbody=hi",
            "az devops invoke --area git --resource pullRequests --http-method=POST --in-file x.json", "az rest --method post --uri https://dev.azure.com/o/p/_apis/git/pullrequests",
            "gh pr -R o/r comment 1 --body hi", "gh.exe pr comment 1 --body hi", "gh api graphql -f query='mutation { addComment(input: {}) { clientMutationId } }'",
            "az rest --uri \"https://dev.azure.com/o/p/_apis/git/repositories/r/pullrequests/1/threads?api-version=7.1&x=1\" --method post --body @t.json",
            "gh api repos/o/r/issues/1/comments --jq \".x | .y\" -f body=hi", "gh api graphql -F query=@m.graphql", "gh api graphql --input body.json",
        })
        {
            Assert.IsFalse(policy.EvaluateShell(write).Allowed, write);
        }

        foreach (var read in new[]
        {
            "gh api graphql -f query='query { repository(owner: \"o\", name: \"r\") { pullRequest(number: 1) { reviewThreads(first: 50) { nodes { isResolved } } } } }'",
            "gh api -X GET search/issues -f q=repo:o/r", "az rest --uri https://management.azure.com/subscriptions?api-version=2022-12-01",
        })
        {
            Assert.IsTrue(policy.EvaluateShell(read).Allowed, read);
        }

        Assert.IsTrue(policy.EvaluatePush("relay/wi-1/net").Allowed);
        Assert.IsTrue(policy.EvaluatePush("release/2.0").Allowed);
        Assert.IsFalse(policy.EvaluatePush("main").Allowed);
    }

}
