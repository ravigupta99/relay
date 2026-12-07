using System.Text.Json;
using Microsoft.Extensions.AI;
using Relay.Core.Agents;
using Relay.Core.Runs;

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
        var tools = toolbox.Create(AgentTools.AskQuestions | AgentTools.RecordAssumption | AgentTools.ReviewVerdict | AgentTools.ProposeTargets)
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
            {"pass": true, "findings": [{"blocking": true, "kind": "Tests", "location": "a.cs:3", "problem": "test was disabled"}]}
            """)));
        Assert.IsNull(toolbox.Verdict, "pass with a blocking finding is rejected");
        await tools[RelayToolbox.ReviewVerdictName].InvokeAsync(Args("""
            {"pass": false, "findings": [{"blocking": true, "kind": "Tests", "location": "a.cs:3", "problem": "test was disabled"}]}
            """));
        Assert.IsFalse(toolbox.Verdict!.Pass);
        await Assert.ThrowsAsync<ArgumentException>(async () => await tools[RelayToolbox.ReviewVerdictName].InvokeAsync(Args("""
            {"pass": true, "findings": [{"blocking": false, "kind": "conflict", "location": "plan.md", "problem": "still describes the branch the developer ruled out"}]}
            """)));
        Assert.IsFalse(toolbox.Verdict.Pass, "a conflict with the brief or a decision is always blocking, whatever the reviewer marks");
        Assert.AreEqual("a.cs:3", toolbox.Verdict.Findings.Single().Location);

        await tools[RelayToolbox.ProposeTargetsName].InvokeAsync(Args("""
            {"targets": [{"id": "api", "repo": "https://example.com/api.git", "contribution": "fork", "contributionSource": "CONTRIBUTING.md",
                          "paths": ["sdk/api/**"], "dependsOn": ["specs"], "checks": [{"name": "build", "command": "dotnet build"}]}],
             "pipelines": ["https://github.com/o/r/actions/workflows/release.yml"]}
            """));
        var target = toolbox.Targets.Single();
        Assert.AreEqual("api", target.Id);
        Assert.AreEqual(Contribution.Fork, target.Contribution, "the contribution model binds from its name, whatever the case");
        Assert.IsTrue(target.PullRequest, "a pull request unless the planner says the task wants the branch only");
        CollectionAssert.AreEqual(new[] { "specs" }, target.DependsOn);
        Assert.AreEqual(30, target.Checks.Single().TimeoutMinutes);
        CollectionAssert.AreEqual(new[] { "https://github.com/o/r/actions/workflows/release.yml" }, toolbox.Pipelines.ToList());

        var clarifier = new RelayToolbox();
        var map = clarifier.Create(AgentTools.MapDecisions).Single();
        await Assert.ThrowsAsync<ArgumentException>(async () => await map.InvokeAsync(Args("""
            {"decisions": [{"decision": "Which api-version?", "open": false}]}
            """)));
        Assert.IsNull(clarifier.DecisionMap, "a settled decision must say what settles it");
        await map.InvokeAsync(Args("""
            {"understanding": "Ship the stable SDK at 2026-10-01.",
             "decisions": [{"decision": "Which api-version?", "open": false, "settledBy": "brief"},
                           {"decision": "Major or minor version?", "open": true, "why": "breaking changes", "recommendation": "major"}]}
            """));
        CollectionAssert.AreEqual(new[] { "Major or minor version?" }, clarifier.Questions.Select(q => q.Text).ToList(), "every open decision is asked, and only those");
        Assert.AreEqual("Ship the stable SDK at 2026-10-01.", clarifier.Understanding);
        Assert.HasCount(2, clarifier.DecisionMap!);
    }

    private static AIFunctionArguments Args(string json) =>
        new(JsonSerializer.Deserialize<Dictionary<string, object?>>(json)!);
}
