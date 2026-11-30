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

        // Default denied_commands: agents read code hosts and trackers but never change them.
        Assert.IsFalse(policy.EvaluateShell("gh pr comment 42 --repo octo-org/octo-repo --body hi").Allowed);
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
}
