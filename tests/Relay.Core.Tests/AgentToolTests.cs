using System.Text.Json;
using Microsoft.Extensions.AI;
using Relay.Core.Agents;

namespace Relay.Core.Tests;

/// <summary>
/// Relay's tools as the model calls them: JSON arguments through the real AIFunction binding into typed results, with
/// invalid calls rejected so the model can correct them (the end-to-end tests script the agent and skip this layer).
/// </summary>
[TestClass]
public sealed class AgentToolTests
{
    [TestMethod]
    public async Task Tools_BindJsonArguments_AndRejectInconsistentCalls()
    {
        var toolbox = new RelayToolbox();
        var tools = toolbox.Create(AgentTools.AskQuestions | AgentTools.RecordAssumption | AgentTools.ReviewVerdict | AgentTools.ProposeTargets | AgentTools.ReportPullRequest)
            .ToDictionary(t => t.Name);

        await tools[RelayToolbox.AskQuestionsName].InvokeAsync(Args("""
            {"questions": [{"question": "Rename the API?", "why": "public contract", "recommendation": "no", "options": ["no", "yes"]}]}
            """));
        var question = toolbox.Questions.Single();
        Assert.AreEqual("Rename the API?", question.Text);
        Assert.AreEqual("no", question.Recommendation);
        CollectionAssert.AreEqual(new[] { "no", "yes" }, question.Options);

        await Assert.ThrowsAsync<ArgumentException>(async () => await tools[RelayToolbox.AskQuestionsName].InvokeAsync(Args("""
            {"questions": [{"question": "Which name?", "why": null, "recommendation": ""}]}
            """)));
        Assert.HasCount(1, toolbox.Questions, "a question without a recommendation is rejected");

        await tools[RelayToolbox.RecordAssumptionName].InvokeAsync(Args("""{"assumption": "Kept the default timeout"}"""));
        CollectionAssert.AreEqual(new[] { "Kept the default timeout" }, toolbox.Assumptions.ToList());

        await Assert.ThrowsAsync<ArgumentException>(async () => await tools[RelayToolbox.ReviewVerdictName].InvokeAsync(Args("""
            {"pass": true, "findings": [{"blocking": true, "location": "a.cs:3", "problem": "test was disabled"}]}
            """)));
        Assert.IsNull(toolbox.Verdict, "pass with a blocking finding is rejected");
        await tools[RelayToolbox.ReviewVerdictName].InvokeAsync(Args("""
            {"pass": false, "findings": [{"blocking": true, "location": "a.cs:3", "problem": "test was disabled"}]}
            """));
        Assert.IsFalse(toolbox.Verdict!.Pass);
        Assert.AreEqual("a.cs:3", toolbox.Verdict.Findings.Single().Location);

        await tools[RelayToolbox.ProposeTargetsName].InvokeAsync(Args("""
            {"targets": [{"id": "api", "repo": "https://example.com/api.git", "dependsOn": ["specs"], "checks": [{"name": "build", "command": "dotnet build"}]}]}
            """));
        var target = toolbox.Targets.Single();
        Assert.AreEqual("api", target.Id);
        CollectionAssert.AreEqual(new[] { "specs" }, target.DependsOn);
        Assert.AreEqual(30, target.Checks.Single().TimeoutMinutes);

        await Assert.ThrowsAsync<ArgumentException>(async () => await tools[RelayToolbox.ReportPullRequestName].InvokeAsync(Args("""
            {"url": "https://example.com/pr/1", "status": "CiFailed", "details": ""}
            """)));
        Assert.IsNull(toolbox.PullRequest, "a CI failure without its details is rejected: the fix agent would have nothing to act on");
        await tools[RelayToolbox.ReportPullRequestName].InvokeAsync(Args("""
            {"url": "https://example.com/pr/1", "status": "CiFailed", "details": "build: step 'test' failed"}
            """));
        Assert.AreEqual(PullRequestStatus.CiFailed, toolbox.PullRequest!.Status);
    }

    private static AIFunctionArguments Args(string json) =>
        new(JsonSerializer.Deserialize<Dictionary<string, object?>>(json)!);
}
