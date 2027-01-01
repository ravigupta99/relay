using System.Text.Json;
using Microsoft.Security.Utilities;
using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Engine;
using Relay.Core.Process;
using Relay.Core.Runs;
using Relay.Core.Stages;

namespace Relay.Core.Tests;

/// <summary>
/// Runs the real pipeline (built-in defaults, every stage, real git) against a local bare repository.
/// Only the agent is scripted, so the test is fast, offline and deterministic.
/// </summary>
[TestClass]
public sealed class EndToEndTests
{
    private string _root = "";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "relay-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        // Isolate git from the developer's own config (signing, hooks, credential helpers).
        var gitConfig = Path.Combine(_root, "gitconfig");
        File.WriteAllText(gitConfig, "[user]\n\tname = Relay Test\n\temail = relay@example.com\n[init]\n\tdefaultBranch = main\n");
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", gitConfig);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", null);
        RelayEngine.TryDelete(_root);
    }

    [TestMethod]
    public async Task Task_AsksQuestions_ThenPublishesADraftPullRequestWithoutAnApprovalGate()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        bool? planLeftForRewrite = null;
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:app", 1) => await Task.FromResult(Ask("Rename the public Hello API?", "keep the name")),
            // The planner's first pass after the answers: the developer corrected the understanding.
            ("plan", 3) => Observe(() => planLeftForRewrite = File.Exists(Path.Combine(request.WorkingDirectory, "plan.md"))),
            _ => null,
        });
        var correcting = (Question q) => q.Text.StartsWith("Is Relay's understanding right?", StringComparison.Ordinal) ? "No: greet the world too." : q.Recommendation ?? "";

        var first = await Run(config, taskFile, agent, new ScriptedHuman(answer: false));

        Assert.AreEqual(RunStatus.AwaitingAnswers, first.Status, first.Message);
        var firstReport = File.ReadAllText(Path.Combine(RunDirectory(first), "report.md"));
        StringAssert.Contains(firstReport, "## Questions for you");
        StringAssert.Contains(firstReport, "## Next steps for you\n\n- Answer 2 question(s) (below) in [questions.md](questions.md)".ReplaceLineEndings(), "what the run needs from you comes first");

        var second = await Run(config, taskFile, agent, new ScriptedHuman(answer: true, correcting));

        Assert.AreEqual(RunStatus.Succeeded, second.Status, second.Message);
        Assert.IsFalse(planLeftForRewrite, "a corrected understanding removes the plan, so none of it carries over");
        StringAssert.Contains(agent.LastPrompt["plan"], "Which greeting?", "the clarify decision reaches later agents");
        StringAssert.Contains(agent.LastPrompt["implement:app"], "keep the name", "a mid-run answer reaches the rerun agent");
        CollectionAssert.AreEqual(new[]
            {
                "intake", "plan", "plan", "clarify",
                "plan", "clarify", "plan-review", "implement:app", "implement:app", "review:app",
            }, agent.Labels,
            "intake's agent runs again only when the task file or a fetched source changed; the plan comes first and is revised against the "
            + "target it proposed once cloned; the clarifier's answers send it back for revision; completed steps never run again; a step "
            + "that asked runs again once answered; publishing and the status update are Relay's own code");
        StringAssert.Contains(agent.LastPrompt["plan"], "AGENTS.md", "the planner is pointed at the cloned target's agent guidance");
        StringAssert.Contains(agent.LastPrompt["plan"], "Write the plan from the beginning", "answers that correct the understanding make the planner start over");
        StringAssert.Contains(agent.LastPrompt["clarify"], "plan.md", "the clarifier reads the draft plan");
        Assert.IsTrue(agent.ReviewWasReadOnly);
        Assert.HasCount(2, second.Invocations);
        Assert.HasCount(3, second.Decisions, "the confirmation of Relay's understanding, the clarifier's open decision and the implementer's question");

        var branch = $"relay/{second.RunId}/app";
        var pushed = await Git(_root, "--git-dir", remote, "cat-file", "-e", $"{branch}:hello.txt");
        Assert.IsTrue(pushed.Succeeded, $"{branch} on the remote should contain hello.txt");
        var target = second.Targets.Single();
        Assert.IsNull(target.PullRequest, "a plain git remote gets the push only: no pull request, no CI to watch");
        CollectionAssert.DoesNotContain(agent.Labels, "publish:app");
        StringAssert.Contains(target.Checkout, Path.Combine("worktrees", RunStore.Hash(second.RunId)), "each run works in its own worktree");
        Assert.IsFalse(Directory.Exists(target.Checkout), "a pushed, clean worktree is removed at wrapup");
        Assert.IsTrue(Directory.Exists(target.Source), "the shared clone stays for the next run");

        var runDirectory = RunDirectory(second);
        CollectionAssert.AreEquivalent(new[] { "brief.md", "intake-notes.md", "plan.md", "report.html", "report.md", "run.json", "run.lock" }, Directory.GetFiles(runDirectory).Select(Path.GetFileName).ToArray());
        var report = File.ReadAllText(Path.Combine(runDirectory, "report.md"));
        StringAssert.Contains(report, "## Draft: status-update");
        StringAssert.Contains(report, $"- app: branch {branch} pushed; no pull request", "the status update states what Relay did");
        Assert.IsFalse(Directory.Exists(RelayEngine.TempDirectory(config, second.RunId)), "scratch files are removed when a run ends");
    }

    [TestMethod]
    public async Task BriefFromIntake_ReachesEveryAgent_ProposedTargetsAreProvisionedForTheClarifier_AndTheCriticSendsThePlanBack()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("intake", _) => await Write(Path.Combine(request.WorkingDirectory, "intake-notes.md"), "## Further sources\n\nRelease policy: preview APIs ship as beta.\n"),
            ("clarify", _) => Clarified(),
            ("plan-review", 1) => Verdict(pass: false, "the plan ignores AGENTS.md's release rule"),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "plan_review");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        StringAssert.Contains(agent.LastPrompt["intake"], "Create hello.txt at the repository root.", "intake gets the task file");
        StringAssert.Contains(agent.LastPrompt["plan"], "Release policy: preview APIs ship as beta.", "what intake fetched reaches every agent");
        StringAssert.Contains(agent.LastPrompt["plan"], "Create hello.txt at the repository root.", "and the task file, as written");
        StringAssert.Contains(agent.LastPrompt["clarify"], "Release policy: preview APIs ship as beta.");
        var checkout = state.Targets.Single().Checkout!;
        StringAssert.Contains(agent.LastPrompt["clarify"], checkout, "clarify sees the checkout of the target the planner proposed");
        StringAssert.Contains(agent.LastPrompt["clarify"], "AGENTS.md", "and the repository's own agent guidance");
        CollectionAssert.AreEqual(new[] { "intake", "plan", "plan", "clarify", "plan", "clarify", "plan-review", "plan", "clarify", "plan-review" }, agent.Labels,
            "the confirmed understanding revises the plan; a blocking plan finding sends the run back to Understand once: the planner revises and the clarifier looks again");
        StringAssert.Contains(agent.LastPrompt["plan"], "the plan ignores AGENTS.md's release rule");
    }

    [TestMethod]
    public async Task SourceThatChangedAfterTheRunShipped_ReworksAndPushesAgain_WithoutUsingTheAgentsPlanProblemBudget()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var changed = (int call) => Reply("the work item changed") with { PlanProblem = $"Acceptance criteria changed (relay run {call})." };
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("clarify", _) => Clarified(),
            ("intake", >= 2) => await Write(Path.Combine(request.WorkingDirectory, "intake-notes.md"), $"## Further sources\n\nAdd hello and world ({call}).\n").ContinueWith(_ => changed(call)),
            ("implement:app", 2) => await Write(Path.Combine(request.WorkingDirectory, "world.txt")),
            _ => null,
        });

        var shipped = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));
        Assert.AreEqual(RunStatus.Succeeded, shipped.Status, shipped.Message);
        Assert.IsFalse(agent.Requests.First(r => r.Label == "intake").Tools.HasFlag(AgentTools.ReportPlanProblem), "with no plan yet, nothing can be wrong with it");

        File.AppendAllText(taskFile, "Also create world.txt.\n");
        var reworked = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));

        Assert.AreEqual(RunStatus.Succeeded, reworked.Status, reworked.Message);
        StringAssert.Contains(agent.LastPrompt["intake"], "brief.previous.md", "intake compares with the previous brief");
        StringAssert.Contains(agent.LastPrompt["plan"], "Acceptance criteria changed (relay run 2).");
        StringAssert.Contains(agent.LastPrompt["plan"], "Add hello and world (2).", "the new brief is what the planner revises against");
        Assert.AreEqual(2, agent.Labels.Count(l => l == "implement:app"), "the target is built again for the revised plan");

        var target = reworked.Targets.Single();
        Assert.IsTrue((await Git(_root, "--git-dir", remote, "cat-file", "-e", $"{target.Branch}:world.txt")).Succeeded, "the rework is pushed");
        Assert.AreEqual(0, reworked.PlanProblems, "intake's reports do not count against the agents' plan-problem budget");

        File.AppendAllText(taskFile, "And keep both files short.\n");
        var paused = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "intake");

        Assert.AreEqual(RunStatus.Paused, paused.Status, paused.Message);
        Assert.AreEqual("intake", agent.Labels.Last(), "--until intake stops after intake even when it sends the run back");
    }

    [TestMethod]
    public async Task PlanFindingsTheCriticKeepsRaising_GoToAHuman_AndTheResumedRunStillProvisionsProposedTargets()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("clarify", _) => Clarified(),
            ("plan-review", <= 2) => await Task.FromResult(Verdict(pass: false, "the plan never says which release type ships")),
            _ => null,
        });

        var first = await Run(config, taskFile, agent, new NoAnswersFor("plan_review", new ScriptedHuman(answer: true)), until: "implement");

        Assert.AreEqual(RunStatus.AwaitingAnswers, first.Status, first.Message);
        StringAssert.Contains(first.OpenQuestions.Single().Text, "the plan never says which release type ships");

        var second = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "implement");

        Assert.AreEqual(RunStatus.Paused, second.Status, second.Message);
        var target = second.Targets.Single();
        Assert.AreEqual(StepStatus.Succeeded, target.Steps["implement"], "targets proposed before the pause are provisioned and worked after the resume");
        StringAssert.Contains(agent.LastPrompt["plan"], "the plan never says which release type ships", "the human's answer reaches the planner");
    }

    [TestMethod]
    public async Task TargetTheRevisedPlanDrops_IsRemovedWithItsWorktree_AndThePlannerSeesEveryTargetItKeeps()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("clarify", _) => Clarified(),
            ("plan", 1) => await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "plan.md"), "# Plan\n").ContinueWith(_ => Reply("planned") with
            {
                ProposedTargets = [Target("guess", remote, check)],
            }),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "plan_review");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        CollectionAssert.AreEqual(new[] { "intake", "plan", "plan", "plan", "clarify", "plan", "clarify", "plan-review" }, agent.Labels,
            "each newly proposed target is cloned and planned against before the critic runs");
        CollectionAssert.AreEqual(new[] { "app" }, state.Targets.Select(t => t.Id).ToArray(), "the dropped target leaves the run");
        Assert.IsFalse(Directory.Exists(Path.Combine(config.Workspace, "worktrees", RunStore.Hash(state.RunId), "guess")), "and so does its worktree");
    }

    [TestMethod]
    public async Task ImplementerThatShowsThePlanIsWrong_SendsTheRunBackToPlanning_TwiceAtMost_ThenAHumanDecides()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("clarify", _) => Clarified(),
            ("implement:app", <= 3) => await Task.FromResult(Reply("stopped") with { PlanProblem = $"report {call}: the plan edits a file that does not exist" }),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));

        Assert.AreEqual(RunStatus.Succeeded, state.Status, state.Message);
        Assert.AreEqual(2, state.PlanProblems, "two reports send the run back on their own");
        StringAssert.Contains(state.Decisions.Single(d => d.Stage != "clarify").Question, "report 3", "the third goes to a human");
        Assert.AreEqual(4, agent.Labels.Count(l => l == "implement:app"));
        Assert.AreEqual(4, agent.Labels.Count(l => l == "plan-review"), "the first plan and each of the three revisions pass the plan review gate");
        StringAssert.Contains(agent.LastPrompt["plan"], "report 3: the plan edits a file that does not exist", "the report reaches the planner");
    }

    [TestMethod]
    public async Task ClarifierThatGivesNoDecisionMap_RunsAgainWithTheReason_AndItsMapIsKept()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("clarify", 1) => await Task.FromResult(Reply("Nothing is open.")),
            ("clarify", 2) => Clarified(),
            ("clarify", _) => Clarified(),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "plan_review");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        StringAssert.Contains(agent.Requests.Where(r => r.Label == "clarify").ElementAt(1).Prompt, $"without calling {RelayToolbox.MapDecisionsName}",
            "a clarifier that skips the map is told so, instead of passing for one that found nothing open");
        StringAssert.StartsWith(state.Decisions.First().Question, "Is Relay's understanding right?", "the retry's confirmation is asked");
        StringAssert.Contains(File.ReadAllText(Path.Combine(RunDirectory(state), "logs", "clarify-1-decisions.md")), "[settled: brief] Which file?");
    }

    [TestMethod]
    public async Task QuestionsAnsweredInQuestionsMd_ReachTheRun_WithoutATerminal()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote);
        var nobody = new ScriptedHuman(answer: false);

        var waiting = await Run(config, taskFile, agent, nobody, until: "plan_review");
        var file = Path.Combine(RunDirectory(waiting), QuestionsFile.Name);
        Assert.AreEqual(RunStatus.AwaitingAnswers, waiting.Status, waiting.Message);
        Answer(file, 0, "recommended");
        var partial = await Run(config, taskFile, agent, nobody, until: "plan_review");
        Assert.AreEqual(RunStatus.AwaitingAnswers, partial.Status, "an empty answer keeps the run waiting");
        StringAssert.Contains(File.ReadAllText(file), "Answer: recommended", "Relay never overwrites answers to the questions still open");

        Answer(file, 1, "Say hi instead.\nAnd keep it short.");
        var answered = await Run(config, taskFile, agent, nobody, until: "plan_review");

        Assert.AreEqual(RunStatus.Paused, answered.Status, answered.Message);
        CollectionAssert.AreEqual(new[] { "Yes, as stated", "Say hi instead.\nAnd keep it short." }, answered.Decisions.Select(d => d.Answer.ReplaceLineEndings("\n")).ToList(),
            "'recommended' takes the recommendation; an answer may span lines");
        StringAssert.Contains(agent.LastPrompt["plan"], "Say hi instead.", "the answers reach the planner");
        Assert.IsFalse(File.Exists(file), "answered questions are decisions in run.json; the file goes");

        static void Answer(string path, int question, string text)
        {
            var lines = File.ReadAllLines(path).ToList();
            var at = lines.Select((l, i) => (l, i)).Where(x => x.l.StartsWith("Answer:", StringComparison.Ordinal)).ElementAt(question).i;
            lines[at] = "Answer: " + text;
            File.WriteAllLines(path, lines);
        }
    }

    [TestMethod]
    public async Task ReviewerThatPassesAfterRelayDeniedItsChecks_RunsAgain_AndASecondUncheckedPassFailsTheTarget()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var unchecked_ = Verdict(pass: true) with { DeniedActions = ["Shell: git ls-tree HEAD -> read-only session"] };
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("review:app", _) => await Task.FromResult(unchecked_),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "review");

        Assert.AreEqual(RunStatus.Failed, state.Status, "a gate never passes what it could not check");
        Assert.AreEqual(2, agent.Labels.Count(l => l == "review:app"));
        StringAssert.Contains(agent.LastPrompt["review:app"], "Relay denied these commands", "the second review is told what it could not check");
        StringAssert.Contains(state.Targets.Single().Note, "passed twice without verifying");
        Assert.IsNull(state.Targets.Single().ReviewedCommit);
    }

    [TestMethod]
    public async Task TargetBuiltOnABaseTheRevisedPlanDrops_MovesToTheNewBase_AndKeepsItsEarlierWork()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var seed = Path.Combine(_root, "seed");
        foreach (var args in new[] { new[] { "checkout", "-b", "generated" }, ["commit", "--allow-empty", "-m", "generated on the old base"], ["push", remote, "generated"] })
        {
            Assert.IsTrue((await Git(seed, args)).Succeeded);
        }

        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var onGenerated = Target("app", remote, check);
        onGenerated.BaseBranch = "generated";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            // The first plan, its revision against the checkout, and its revision after clarify all keep the old base.
            ("plan", <= 3) => await Plan(request, onGenerated),
            // The implementer builds on the old base, then shows the plan is wrong; the revision moves the target to main.
            ("implement:app", 1) => (await Write(Path.Combine(request.WorkingDirectory, "hello.txt"))) with { PlanProblem = "the generated branch is stale; start from main" },
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        var target = state.Targets.Single();
        var generated = (await Git(target.Checkout!, "rev-parse", "origin/generated")).Output.Trim();
        Assert.IsFalse((await Git(target.Checkout!, "merge-base", "--is-ancestor", generated, "HEAD")).Succeeded, "the target is rebuilt on main, not on the dropped base");
        var previous = (await Git(target.Checkout!, "branch", "--list", "--format=%(refname:short)", $"{target.Branch}-previous-*")).Output.Trim();
        Assert.IsTrue((await Git(target.Checkout!, "cat-file", "-e", $"{previous}:hello.txt")).Succeeded, "the work done on the old base is kept");
        StringAssert.Contains(agent.LastPrompt["implement:app"], previous, "the implementer is pointed at it");

        static async Task<AgentResult> Plan(AgentRequest request, TargetDefinition target)
        {
            await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "plan.md"), "# Plan\n");
            return Reply("planned") with { ProposedTargets = [target] };
        }
    }

    [TestMethod]
    public async Task CheckThatAlreadyFailsOnTheUnchangedCode_GoesBackToThePlannerOnce_AndAgentsAreToldItFailedBefore()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var app = Target("app", remote, check);
        app.Checks.Add(new Check { Name = "regression", Command = check });   // declared as a regression check, but it fails before any work
        var agent = new ScriptedAgent(remote, targets: [app]);

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        var replans = agent.Requests.Where(r => r.Label == "plan").Select(r => r.Prompt).ToList();
        Assert.IsTrue(replans.Any(p => p.Contains("'regression' already fails on the unchanged code", StringComparison.Ordinal)), "the planner is told");
        Assert.AreEqual(1, agent.Labels.Count(l => l == "implement:app"), "a plan that keeps the check after being told goes on: no loop");
        StringAssert.Contains(agent.LastPrompt["implement:app"], "fails on the unchanged code too", "the implementer knows the failure predates the work");
    }

    [TestMethod]
    public async Task AnswerToABuildQuestionThatChangesThePlan_GoesToThePlanner_WithoutUsingTheAgentsBudget()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:app", 1) => await Task.FromResult(Reply("stopped") with
            {
                Questions = [new Question { Text = "Drop the lint check that fails on generated code?", Recommendation = "drop it", ChangesPlan = true }],
            }),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        StringAssert.Contains(agent.LastPrompt["plan"], "A person answered a question that changes the plan", "the answer reaches the planner, not only the agent that asked");
        Assert.AreEqual(0, state.PlanProblems, "a person's decision does not use the agents' budget");
    }

    [TestMethod]
    public async Task TwoTargetsReportingThePlanWrongInOneRound_CountOnce_AndNobodyIsAsked()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Stages["clarify"].Enabled = false;
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:a", 1) or ("implement:b", 1) => await Task.FromResult(Reply("stopped") with { PlanProblem = "the shared generator config is wrong" }),
            _ => null,
        }, targets: [Target("a", remote, check), Target("b", remote, check)]);

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: false), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        Assert.AreEqual(1, state.PlanProblems, "one root cause reported by two targets in one round uses the budget once");
        Assert.IsEmpty(state.Decisions);
    }

    [TestMethod]
    public async Task PlanRevisedAfterItPassedReview_GetsItsOwnReviewCycle_InsteadOfGoingToAHuman()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            // The first plan uses its one review cycle, then passes; a later revision fails review again.
            ("plan-review", 1) => await Task.FromResult(Verdict(pass: false, "the first draft misses a deliverable")),
            ("implement:app", 1) => Reply("stopped") with { PlanProblem = "the plan edits the wrong file" },
            ("plan-review", 3) => Verdict(pass: false, "the revision left a stale instruction"),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new NoAnswersFor("plan_review", new ScriptedHuman(answer: true)), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, "the finding on the revised plan went back to the planner, not to a human");
        Assert.AreEqual(4, agent.Labels.Count(l => l == "plan-review"));
        StringAssert.Contains(agent.LastPrompt["plan"], "the revision left a stale instruction");
    }

    [TestMethod]
    public async Task ChecksARevisionGivesATargetAlreadyBuilt_AreBaselinedBesideIt_WithoutTouchingTheWork()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var revised = Target("app", remote, check);
        revised.Checks.Add(new Check { Name = "regression", Command = check });   // the revision declares it a regression check, but it fails before any work
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:app", 1) => (await Write(Path.Combine(request.WorkingDirectory, "hello.txt"))) with { PlanProblem = "the check is mislabelled" },
            ("plan", >= 4) => await Plan(request, revised),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        Assert.IsTrue(agent.Requests.Where(r => r.Label == "plan").Any(r => r.Prompt.Contains("'regression' already fails on the unchanged code", StringComparison.Ordinal)),
            "the revised check is baselined although the target already has work");
        var target = state.Targets.Single();
        Assert.IsTrue(File.Exists(Path.Combine(target.Checkout!, "hello.txt")), "the work in the checkout is untouched");
        Assert.IsFalse(Directory.Exists(target.Checkout + ".base"), "the temporary worktree is removed");

        static async Task<AgentResult> Plan(AgentRequest request, TargetDefinition target)
        {
            await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "plan.md"), "# Plan\n");
            return Reply("planned") with { ProposedTargets = [target] };
        }
    }

    [TestMethod]
    public async Task ProvingCheckThatPassesOnTheUnchangedCode_KeptByThePlanner_GoesToAPersonOnce()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote, targets: [Target("app", remote, "exit 0")]);

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        Assert.AreEqual(1, state.Decisions.Count(d => d.Key?.StartsWith("baseline:app:", StringComparison.Ordinal) == true), "asked once for this base and these checks");
        StringAssert.Contains(agent.LastPrompt["plan"], "No check of 'app' shows the work is done", "the person's answer reaches the planner");
    }

    [TestMethod]
    public async Task RecordedPlanWithoutAProvingCheck_GoesBackToThePlannerOnTheNextRun()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote);
        var first = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "plan");
        Assert.AreEqual(RunStatus.Paused, first.Status, first.Message);

        // A plan accepted before Relay required a proving check.
        var store = new RunStore(Path.Combine(_root, "artifacts"));
        var recorded = store.TryLoad(first.RunId)!;
        recorded.PlannedTargets.Single().Checks.Single().FailsBeforeWork = false;
        store.Save(recorded);

        var second = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "plan");

        Assert.AreEqual(RunStatus.Paused, second.Status, second.Message);
        StringAssert.Contains(agent.LastPrompt["plan"], "give at least one check that proves the work is done");
        Assert.IsTrue(second.PlannedTargets.Single().Checks.Single().FailsBeforeWork, "the revised plan replaces the recorded one");
    }

    [TestMethod]
    public async Task ClarifierPassesThatAskNothing_DoNotUseUpTheRounds_SoRevisedPlansAreStillClarified()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Stages["clarify"].With["max_rounds"] = "2";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:app", 1) => await Task.FromResult(Reply("stopped") with { PlanProblem = "the plan edits the wrong file" }),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        Assert.AreEqual(3, agent.Labels.Count(l => l == "clarify"), "one round asked, one asked nothing; the revised plan still gets a pass, since only asking rounds count");
    }

    [TestMethod]
    public async Task StepsLaterStepsDependOn_IncludingBothReviewGates_CannotBeDisabled()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Stages["review"].Enabled = false;
        config.Stages["verify"].Enabled = false;

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run(config, taskFile, new ScriptedAgent(remote), new ScriptedHuman(answer: true)));

        StringAssert.Contains(error.Message, "verify, review cannot be disabled");
    }

    [TestMethod]
    public async Task ReviewFixThatBreaksChecks_IsNeverPublished_AndResumePublishesOnlyAVerifiedReviewedCommit()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var hello = (AgentRequest r) => Path.Combine(r.WorkingDirectory, "hello.txt");
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("review:app", 1) => Verdict(pass: false, "hello.txt should say more."),
            // The fix still changes something, but breaks the check; the verify fix cycles do not repair it the first time.
            ("review-fix-1:app", _) => Run(() => { File.Delete(hello(request)); File.WriteAllText(Path.Combine(request.WorkingDirectory, "other.txt"), "x\n"); }),
            ("fix-1:app", 2) => await Write(hello(request)),
            _ => null,
        });

        var first = await new RelayEngine(config, BuiltInStages.All(), agent, new ScriptedHuman(answer: true), _ => { }).RunAsync(new RunOptions { TaskFile = taskFile });

        Assert.AreEqual(RunStatus.Failed, first.Status, "the review fix broke the checks and no fix cycle repaired it");
        Assert.IsEmpty(first.Writes, "nothing may be pushed");

        var second = await new RelayEngine(config, BuiltInStages.All(), agent, new ScriptedHuman(answer: true), _ => { }).RunAsync(new RunOptions { TaskFile = taskFile });

        Assert.AreEqual(RunStatus.Succeeded, second.Status, second.Message);
        StringAssert.Contains(agent.LastPrompt["review:app"], "hello.txt should say more", "a blocking finding from an earlier review is re-checked by the next reviewer");
        var target = second.Targets.Single();
        Assert.IsEmpty(target.OpenFindings, "findings clear once a review passes");
        Assert.AreEqual(target.HeadCommit, target.VerifiedCommit);
        Assert.AreEqual(target.HeadCommit, target.ReviewedCommit);
        Assert.IsTrue((await Git(_root, "--git-dir", remote, "cat-file", "-e", $"{target.HeadCommit}:hello.txt")).Succeeded, "the published commit passed the checks");
        Assert.IsTrue((await Git(_root, "--git-dir", remote, "merge-base", "--is-ancestor", target.HeadCommit!, target.Branch!)).Succeeded);
    }

    [TestMethod]
    public async Task TargetTheCodeReviewGateSendsBack_IsFixedAndReviewedAgain_WhileAnotherTargetWaitsForAnswers()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Stages["clarify"].Enabled = false;
        // The check also writes a results file, as many test runners do; it is check output, not part of the change.
        var check = OperatingSystem.IsWindows()
            ? "Set-Content results.txt (Get-Date -Format o); if (!(Test-Path hello.txt)) { exit 1 }"
            : "date > results.txt; test -f hello.txt";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("review:a", 1) => Verdict(pass: false, "hello.txt needs a newline at the end."),
            ("review:b", 1) => await Task.FromResult(Ask("Keep the greeting informal?", "yes")),
            _ => null,
        }, targets: [Target("a", remote, check), Target("b", remote, check)]);

        var first = await Run(config, taskFile, agent, new ScriptedHuman(answer: false));

        Assert.AreEqual(RunStatus.AwaitingAnswers, first.Status, first.Message);
        CollectionAssert.Contains(agent.Labels, "review-fix-1:a", "the findings went to a fix agent without waiting for b's answer");
        Assert.IsLessThan(agent.Labels.LastIndexOf("review:a"), agent.Labels.IndexOf("review-fix-1:a"), "a is fixed before it is reviewed again");
        Assert.AreEqual(StepStatus.Succeeded, first.Targets.Single(t => t.Id == "a").Steps["publish"], "and is published");
        Assert.AreNotEqual(StepStatus.Succeeded, first.Targets.Single(t => t.Id == "b").Steps.GetValueOrDefault("publish"));

        var second = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));

        Assert.AreEqual(RunStatus.Succeeded, second.Status, second.Message);
        Assert.AreEqual(1, agent.Labels.Count(l => l == "review-fix-1:a"), "a is done; only b goes on");
        foreach (var target in second.Targets)
        {
            Assert.IsFalse((await Git(_root, "--git-dir", remote, "cat-file", "-e", $"{target.Branch}:results.txt")).Succeeded,
                "check output is never committed or published");
        }
    }

    [TestMethod]
    public async Task TargetsQuestionAnsweredInQuestionsMd_ReleasesOnlyThatTarget_AndTheOtherKeepsItsQuestionUnderItsId()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Stages["clarify"].Enabled = false;
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:a", 1) => await Task.FromResult(Ask("Greet formally?", "no")),
            ("implement:b", 1) => Ask("Add a farewell too?", "no"),
            _ => null,
        }, targets: [Target("a", remote, check), Target("b", remote, check)]);
        var nobody = new ScriptedHuman(answer: false);

        var first = await Run(config, taskFile, agent, nobody);

        Assert.AreEqual(RunStatus.AwaitingAnswers, first.Status, first.Message);
        var file = Path.Combine(RunDirectory(first), QuestionsFile.Name);
        var a = first.OpenQuestions.Single(q => q.Target == "a").Id;
        var b = first.OpenQuestions.Single(q => q.Target == "b").Id;
        AnswerInFile(file, b, "recommended");

        var second = await Run(config, taskFile, agent, nobody);

        Assert.AreEqual(RunStatus.AwaitingAnswers, second.Status, second.Message);
        Assert.AreEqual(StepStatus.Succeeded, second.Targets.Single(t => t.Id == "b").Steps["publish"], "b's answer released b, which went on to publish");
        Assert.AreEqual(a, second.OpenQuestions.Single().Id, "a's question stays open under its id");
        var text = File.ReadAllText(file);
        StringAssert.Contains(text, $"## Question {a} ");
        Assert.IsFalse(text.Contains($"## Question {b} ", StringComparison.Ordinal), "b's answered question left the file");

        AnswerInFile(file, a, "Yes, formally.");
        var third = await Run(config, taskFile, agent, nobody);

        Assert.AreEqual(RunStatus.Succeeded, third.Status, third.Message);
        StringAssert.Contains(agent.LastPrompt["implement:a"], "Yes, formally.");
        Assert.IsFalse(File.Exists(file));
    }

    [TestMethod]
    public async Task DependencyWaitingForAnswersAtTheCodeReviewGate_HoldsBackItsDependent_UntilItIsAnswered()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Stages["clarify"].Enabled = false;
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("review:api", 1) => await Task.FromResult(Ask("Is the error format final?", "yes")),
            _ => null,
        }, targets: [Target("api", remote, check), Target("client", remote, check, "api")]);

        var first = await Run(config, taskFile, agent, new ScriptedHuman(answer: false));

        Assert.AreEqual(RunStatus.AwaitingAnswers, first.Status, first.Message);
        var client = first.Targets.Single(t => t.Id == "client");
        Assert.AreEqual(StepStatus.Succeeded, client.Steps["verify"], "verified before its dependency's question was asked");
        Assert.IsFalse(client.Steps.ContainsKey("review"), "but not reviewed or published while its dependency waits");
        Assert.IsFalse(client.Steps.ContainsKey("publish"));

        var second = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));

        Assert.AreEqual(RunStatus.Succeeded, second.Status, second.Message);
        Assert.IsTrue(second.Targets.All(t => t.Steps.GetValueOrDefault("publish") == StepStatus.Succeeded));
    }

    [TestMethod]
    public async Task AnswerGivenAfterTheStepThatAsked_StillTakesTheTargetThroughEveryLaterStep_InTheSameRun()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Stages["clarify"].Enabled = false;
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:a", 1) => await Task.FromResult(Ask("Greet formally?", "no")),
            _ => null,
        }, targets: [Target("a", remote, check), Target("b", remote, check)]);

        // Declines when implement asks, answers when verify starts: by then b has passed implement.
        var state = await Run(config, taskFile, agent, new AnswersFromCall(2));

        Assert.AreEqual(RunStatus.Succeeded, state.Status, state.Message);
        Assert.IsTrue(state.Targets.All(t => t.Steps.GetValueOrDefault("publish") == StepStatus.Succeeded), "a went through verify, review and publish too");
        Assert.AreEqual(1, agent.Labels.Count(l => l == "implement:b"), "b is not built again");
    }

    /// <summary>Writes an answer under the question with this id in questions.md, as the developer does.</summary>
    private static void AnswerInFile(string path, string id, string text)
    {
        var lines = File.ReadAllLines(path).ToList();
        var question = lines.FindIndex(l => l.StartsWith($"## Question {id} ", StringComparison.Ordinal));
        var answer = lines.FindIndex(question, l => l.StartsWith("Answer:", StringComparison.Ordinal));
        lines[answer] = "Answer: " + text;
        File.WriteAllLines(path, lines);
    }

    [TestMethod]
    public async Task QuestionFromOneTarget_DoesNotStopTheOthers_AndADependentWaitsThenReadsItsDependency()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Stages["clarify"].Enabled = false;
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("clarify", _) => Clarified(),
            ("implement:api", 1) => await Task.FromResult(Ask("Change the wire format? </script>", "no")),
            _ => null,
        }, targets: [Target("api", remote, check), Target("docs", remote, check), Target("client", remote, check, "api")]);

        var first = await Run(config, taskFile, agent, new ScriptedHuman(answer: false), until: "review");

        Assert.AreEqual(RunStatus.AwaitingAnswers, first.Status, first.Message);
        Assert.AreEqual("api", first.OpenQuestions.Single().Target);
        CollectionAssert.DoesNotContain(agent.Labels, "clarify", "a disabled stage does not run");
        Assert.AreEqual(StepStatus.Succeeded, first.Targets.Single(t => t.Id == "docs").Steps["implement"], "an independent target finishes");
        Assert.AreEqual(StepStatus.Succeeded, first.Targets.Single(t => t.Id == "docs").Steps["review"], "and goes on through the code review gate");
        Assert.IsFalse(first.Targets.Single(t => t.Id == "api").Steps.ContainsKey("verify"), "the target that asked waits for its answer");
        CollectionAssert.DoesNotContain(agent.Labels, "implement:client", "a dependent waits for its dependency's answers");
        var waiting = Report(first);
        Assert.AreEqual("Change the wire format? </script>", waiting.GetProperty("questions")[0].GetProperty("text").GetString());
        var client = waiting.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "client");
        Assert.AreEqual("api", client.GetProperty("dependsOn")[0].GetString());
        var docs = waiting.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "docs");
        Assert.AreEqual("Review passed", docs.GetProperty("status").GetString());

        var second = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "review");

        Assert.AreEqual(RunStatus.Paused, second.Status, second.Message);
        Assert.AreEqual(1, agent.Labels.Count(l => l == "implement:docs"), "a finished target is not implemented again");
        Assert.IsLessThan(agent.Labels.IndexOf("implement:client"), agent.Labels.LastIndexOf("implement:api"), "dependencies are implemented first");
        var api = second.Targets.Single(t => t.Id == "api").Checkout!;
        CollectionAssert.Contains(agent.LastRequest["implement:client"].ReadOnlyDirectories.ToList(), api, "the dependent can read its dependency's checkout");
        StringAssert.Contains(agent.LastPrompt["implement:client"], api);
        StringAssert.Contains(agent.LastPrompt["implement:client"], "agent-implement-api.log", "and what its dependency's agent found, in full");
        Assert.IsTrue(second.Targets.All(t => t.Steps.GetValueOrDefault("review") == StepStatus.Succeeded));
        StringAssert.Contains(agent.LastPrompt["implement:api"], "Change the wire format? </script> -> no", "the answer reaches the rerun agent");
        var resumed = Report(second);
        Assert.AreEqual(0, resumed.GetProperty("questions").GetArrayLength());
        Assert.IsTrue(resumed.GetProperty("targets").EnumerateArray().All(t => t.GetProperty("status").GetString() == "Review passed"));
        Assert.AreEqual(second.Units.Count, resumed.GetProperty("units").GetArrayLength());
    }

    private JsonElement Report(RunState state)
    {
        var html = File.ReadAllText(Path.Combine(RunDirectory(state), "report.html"));
        const string tag = "<script type=\"application/json\" id=\"snapshot\">";
        var start = html.IndexOf(tag, StringComparison.Ordinal) + tag.Length;
        return JsonSerializer.Deserialize<JsonElement>(html[start..html.IndexOf("</script>", start, StringComparison.Ordinal)]);
    }

    [TestMethod]
    public async Task LiveReport_ShowsUsageBeforeTheAgentReturns_AndFinishesWithTheOfflineSnapshot()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var agent = new ScriptedAgent(remote, async (_, _) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(timeout.Token);
            return null;
        }) { CostPerCall = 7 };
        const string prefix = "Live dashboard: ";
        Uri? dashboard = null;
        var engine = new RelayEngine(config, BuiltInStages.All(), agent, new ScriptedHuman(answer: true), message =>
        {
            if (message.StartsWith(prefix, StringComparison.Ordinal))
            {
                dashboard = new Uri(message[prefix.Length..]);
            }
        });
        var run = engine.RunAsync(new RunOptions { TaskFile = taskFile, UntilStage = "intake", LiveReport = new Cli.LiveReport() }, timeout.Token);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            Assert.IsNotNull(dashboard);
            using var http = new HttpClient { BaseAddress = dashboard };
            var shell = await http.GetStringAsync("/", timeout.Token);
            Assert.DoesNotContain("Add a hello file", shell);
            Assert.DoesNotContain(dashboard.Fragment[5..], shell);
            using var denied = await http.GetAsync("/events?key=incorrect", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.IsFalse(denied.IsSuccessStatusCode);
            var events = "/events?" + dashboard.Fragment[1..];
            using var crossOrigin = new HttpRequestMessage(HttpMethod.Get, events);
            crossOrigin.Headers.Add("Origin", "https://example.com");
            using var forbidden = await http.SendAsync(crossOrigin, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.IsFalse(forbidden.IsSuccessStatusCode);
            using var first = new StreamReader(await http.GetStreamAsync(events, timeout.Token));
            using var second = new StreamReader(await http.GetStreamAsync(events, timeout.Token));
            foreach (var reader in new[] { first, second })
            {
                var snapshot = await ReadEvent(reader, "snapshot");
                Assert.AreEqual(100, snapshot.GetProperty("inputTokens").GetInt32());
                var unit = snapshot.GetProperty("units")[0];
                Assert.IsTrue(unit.GetProperty("running").GetBoolean());
                Assert.AreEqual(7, unit.GetProperty("cost").GetInt32());
            }

            release.SetResult();
            var final = await ReadEvent(first, "final");
            var state = await run;
            Assert.AreEqual("Paused", final.GetProperty("status").GetString());
            Assert.IsTrue(JsonElement.DeepEquals(final, Report(state)));
            Assert.DoesNotContain(dashboard.Fragment[5..], File.ReadAllText(Path.Combine(RunDirectory(state), "report.html")));
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("/", timeout.Token));
        }
        finally
        {
            release.TrySetResult();
            await run;
        }

        async Task<JsonElement> ReadEvent(StreamReader reader, string name)
        {
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line == "event: " + name)
                {
                    var data = await reader.ReadLineAsync(timeout.Token);
                    Assert.IsNotNull(data);
                    return JsonSerializer.Deserialize<JsonElement>(data["data: ".Length..]);
                }
            }

            throw new AssertFailedException($"Missing {name} event");
        }
    }

    [TestMethod]
    public async Task LiveReportUnavailable_StillWritesTheOfflineReport()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var engine = new RelayEngine(config, BuiltInStages.All(), new ScriptedAgent(remote), new ScriptedHuman(answer: true), _ => { });
        var run = await engine.RunAsync(new RunOptions { TaskFile = taskFile, UntilStage = "intake", LiveReport = new UnavailableReport() });

        Assert.AreEqual(RunStatus.Paused, run.Status);
        Assert.AreEqual("Paused", Report(run).GetProperty("status").GetString());
    }

    private sealed class UnavailableReport : Core.Report.ILiveReport
    {
        public Task StartAsync(string html, Action<string> log) => throw new IOException("No listener available");
        public void Publish(Func<string> snapshot, bool final) => throw new InvalidOperationException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task UnwritableHtmlReport_DoesNotChangeTheOutcomeOrPreventResume()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var directory = new RunStore(config.Artifacts).RunDirectory(RunStore.RunIdFor(taskFile));
        Directory.CreateDirectory(Path.Combine(directory, "report.html"));
        var agent = new ScriptedAgent(remote);
        var first = await Run(config, taskFile, agent, new ScriptedHuman(answer: false));
        Assert.AreEqual(RunStatus.AwaitingAnswers, first.Status);
        Assert.IsTrue(File.Exists(Path.Combine(directory, "report.md")));
        Assert.IsTrue(File.Exists(Path.Combine(directory, "questions.md")));
        Directory.Delete(Path.Combine(directory, "report.html"));
        var resumed = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "plan_review");
        Assert.AreEqual("Paused", Report(resumed).GetProperty("status").GetString());
    }

    [TestMethod]
    public async Task ChangeThatDisablesATest_FailsVerification_UntilTheTestIsRestored()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var test = (AgentRequest r) => Path.Combine(r.WorkingDirectory, "tests", "HelloTests.cs");
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:app", 1) => await Write((Path.Combine(request.WorkingDirectory, "hello.txt"), "hello\n"), (test(request), "[TestMethod, Ignore]\n")),
            ("fix-1:app", 1) => await Write(test(request), "[TestMethod]\n"),
            _ => null,
        });

        config.Agent.Instructions = "Fetch packages through the corporate feed.";
        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        StringAssert.Contains(agent.LastPrompt["implement:app"], "Fetch packages through the corporate feed.", "relay.yaml agent instructions reach every agent");
        StringAssert.Contains(agent.LastPrompt["fix-1:app"], "Fetch packages through the corporate feed.", "including fix agents");
        StringAssert.Contains(agent.LastPrompt["fix-1:app"], "change guards");
        Assert.IsFalse(agent.LastRequest["fix-1:app"].Tools.HasFlag(AgentTools.AskQuestions),
            "guard findings are Relay's to ask about, so an answer can allow exactly them; the fix agent explains instead");
        StringAssert.Contains(agent.LastPrompt["fix-1:app"], "tests/HelloTests.cs: adds `[TestMethod, Ignore]`");
        var target = state.Targets.Single();
        Assert.AreEqual(target.HeadCommit, target.VerifiedCommit, "the restored test passes the guard");
    }

    [TestMethod]
    public async Task ChangeOutsideItsPaths_ToAPackageFile_OrAddingASecret_FailsVerification_UntilFixed()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var app = Target("app", remote, check);
        app.Paths = ["./hello.txt", "src"];
        // A key in the shape Microsoft's scanner recognizes, generated so no key-shaped literal lives in this repository.
        var secret = WellKnownRegexPatterns.PreciselyClassifiedSecurityKeys.First(p => p.Name == "AzureStorageAccountIdentifiableKey").GenerateTruePositiveExamples().First();
        string In(AgentRequest r, string file) => Path.Combine(r.WorkingDirectory, file);
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:app", 1) => await Write((In(request, "hello.txt"), "hello\n"), (In(request, "notes.txt"), "scratch\n"),
                (In(request, "src/nuget.config"), "<configuration />\n"), (In(request, "src/app.config"), $"key={secret}\n")),
            ("fix-1:app", 1) => Run(() =>
            {
                File.Delete(In(request, "notes.txt"));
                File.Delete(In(request, "src/nuget.config"));
                File.WriteAllText(In(request, "src/app.config"), "key=read from the environment\n");
            }),
            _ => null,
        }, targets: [app]);

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        var fix = agent.LastPrompt["fix-1:app"];
        StringAssert.Contains(fix, "changes notes.txt, outside the target's paths (./hello.txt, src)");
        StringAssert.Contains(fix, "changes package-manager file src/nuget.config, which the plan does not name");
        StringAssert.Contains(fix, "src/app.config: adds what looks like a secret (AzureStorageAccountIdentifiableKey");
        Assert.DoesNotContain(secret, fix, "the secret itself never reaches a prompt");
        var target = state.Targets.Single();
        Assert.AreEqual(target.HeadCommit, target.VerifiedCommit, "the fixed change passes the guards");
    }

    [TestMethod]
    public async Task ProposedTargetsThatFailRelaysChecks_GoBackToThePlanner_BeforeAnythingIsCloned()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
        var wrongBase = Target("app", remote, check);
        wrongBase.BaseBranch = "release/9";
        var wrongSource = Target("app", remote, check);
        wrongSource.ContributionSource = "CONTRIBUTING.md";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("clarify", _) => Clarified(),
            ("plan", 1) => await Plan(request, wrongBase),
            ("plan", 3) => await Plan(request, wrongSource),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "plan_review");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        var prompts = agent.Requests.Where(r => r.Label == "plan").Select(r => r.Prompt).ToList();
        StringAssert.Contains(prompts[1], "has no branch 'release/9'", "the planner gets the problems to correct");
        StringAssert.Contains(prompts[3], "contributionSource 'CONTRIBUTING.md' is not a file in the checkout", "the cited file is checked against the clone");
        Assert.AreEqual("none", state.PlannedTargets.Single().ContributionSource, "the corrected proposal is the one recorded");

        static async Task<AgentResult> Plan(AgentRequest request, TargetDefinition target)
        {
            await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "plan.md"), "# Plan\n");
            return Reply("planned") with { ProposedTargets = [target] };
        }
    }

    [TestMethod]
    public async Task TestsDisabledUpstream_AndMergedIntoTheWorkBranch_DoNotTripTheGuard()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var upstream = Path.Combine(_root, "upstream");
        Assert.IsTrue((await Git(_root, "clone", remote, upstream)).Succeeded);
        Directory.CreateDirectory(Path.Combine(upstream, "tests"));
        File.WriteAllText(Path.Combine(upstream, "tests", "UpstreamTests.cs"), "[Ignore(\"flaky upstream\")]\n");
        foreach (var args in new[] { new[] { "checkout", "-b", "upstream" }, ["add", "-A"], ["commit", "-m", "upstream disables a test"], ["push", "origin", "upstream"] })
        {
            Assert.IsTrue((await Git(upstream, args)).Succeeded);
        }

        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:app", _) => await MergeUpstreamAndWriteHello(request.WorkingDirectory),
            _ => null,
        });

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "verify");

        Assert.AreEqual(RunStatus.Paused, state.Status, state.Message);
        CollectionAssert.DoesNotContain(agent.Labels, "fix-1:app", "upstream code a merge brings in is not the run's change");

        async Task<AgentResult> MergeUpstreamAndWriteHello(string checkout)
        {
            Assert.IsTrue((await Git(checkout, "fetch", "origin", "upstream")).Succeeded);
            Assert.IsTrue((await Git(checkout, "merge", "--no-ff", "-m", "merge upstream", "FETCH_HEAD")).Succeeded);
            return await Write(Path.Combine(checkout, "hello.txt"));
        }
    }
    [TestMethod]
    public async Task TestChangeTheFixAgentKeeps_GoesToAHuman_AndPassesOnlyOnceAllowed()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("implement:app", 1) => await Write((Path.Combine(request.WorkingDirectory, "hello.txt"), "hello\n"),
                (Path.Combine(request.WorkingDirectory, "tests", "HelloTests.cs"), "[Ignore]\n")),
            _ => null,
        });

        var asked = await Run(config, taskFile, agent, new NoAnswersFor("verify", new ScriptedHuman(answer: true)), until: "verify");

        Assert.AreEqual(RunStatus.AwaitingAnswers, asked.Status, asked.Message);
        var question = asked.OpenQuestions.Single();
        StringAssert.Contains(question.Text, "tests/HelloTests.cs: adds `[Ignore]`");
        StringAssert.Contains(question.Why, "agent-fix-2-app.log", "the human sees the fix agent's reasoning in full");
        Assert.AreEqual("app", question.Target);

        var allowed = await Run(config, taskFile, agent, new ScriptedHuman(answer: true, _ => "allow these test changes"), until: "verify");

        Assert.AreEqual(RunStatus.Paused, allowed.Status, allowed.Message);
        Assert.AreEqual(allowed.Targets.Single().HeadCommit, allowed.Targets.Single().VerifiedCommit);
    }
    [TestMethod]
    public async Task FixThatUndoesTheWholeChange_IsDiscarded_AndTheTargetFails()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var check = OperatingSystem.IsWindows() ? "if (!(Test-Path world.txt)) { exit 1 }" : "test -f world.txt";
        var agent = new ScriptedAgent(remote, async (request, call) => (request.Label, call) switch
        {
            ("fix-1:app", _) => await Task.FromResult(Run(() => File.Delete(Path.Combine(request.WorkingDirectory, "hello.txt")))),
            _ => null,
        }, targets: [Target("app", remote, check)]);

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "verify");

        Assert.AreEqual(RunStatus.Failed, state.Status, state.Message);
        var target = state.Targets.Single();
        StringAssert.Contains(target.Note, "undid the whole change");
        Assert.AreEqual(1, agent.Labels.Count(l => l.StartsWith("fix-", StringComparison.Ordinal)), "no further fix cycles after a discarded fix");
        Assert.IsTrue(File.Exists(Path.Combine(target.Checkout!, "hello.txt")), "the change is back in the checkout");
        Assert.AreEqual(target.HeadCommit, (await Git(target.Checkout!, "rev-parse", "HEAD")).Output.Trim());
    }

    [TestMethod]
    public async Task CostBudgetSpentWhileAnAgentRuns_CancelsIt_RecordsWhatItSpent_AndTheNextRunStartsNoAgent()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Limits.MaxCost = new CostBudget { Amount = 150, Unit = "ai_credits" };
        var agent = new ScriptedAgent(remote) { CostPerCall = 100, Hang = "plan" };

        var first = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));

        Assert.AreEqual(RunStatus.Failed, first.Status);
        StringAssert.Contains(first.Message, "Budget spent: 200 of 150 ai_credits");
        Assert.AreEqual(100, first.Units.Single(u => u.Label == "plan").Cost, "the cancelled call's spending is counted");
        var snapshot = Report(first);
        Assert.AreEqual(200, snapshot.GetProperty("cost").GetProperty("ai_credits").GetInt32());
        Assert.AreEqual(150, snapshot.GetProperty("maxCost").GetProperty("amount").GetInt32());
        Assert.IsFalse(snapshot.GetProperty("units").EnumerateArray().Any(u => u.GetProperty("running").GetBoolean()));
        StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(RunDirectory(first), "report.md")), "200 of 150 ai_credits, 50 over");

        var calls = agent.Labels.Count;
        var second = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));

        Assert.AreEqual(RunStatus.Failed, second.Status);
        Assert.HasCount(calls, agent.Labels, "the budget holds across invocations: no agent starts");
    }

    [TestMethod]
    public async Task AgentTimeBudget_CancelsAnAgentThatRunsPastIt()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Limits.MaxAgentMinutes = 0.02;
        var agent = new ScriptedAgent(remote) { Hang = "intake" };

        var state = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));

        Assert.AreEqual(RunStatus.Failed, state.Status);
        StringAssert.Contains(state.Message, "agent minutes");
        Assert.IsGreaterThanOrEqualTo(1200L, state.Units.Single().AgentMilliseconds);
    }

    [TestMethod]
    public async Task CostBudgetInAnotherUnitThanTheRunnerReports_IsRefusedBeforeAnythingRuns()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        config.Limits.MaxCost = new CostBudget { Amount = 5, Unit = "usd" };
        var agent = new ScriptedAgent(remote);

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run(config, taskFile, agent, new ScriptedHuman(answer: true)));

        StringAssert.Contains(error.Message, "ai_credits");
        Assert.IsEmpty(agent.Labels);
    }

    [TestMethod]
    public async Task PushTheRemoteRefuses_IsJournaledAsUnknown_AndTheNextRunPushesOnceTheRemoteAccepts()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var hook = Path.Combine(remote, "hooks", "pre-receive");
        File.WriteAllText(hook, "#!/bin/sh\necho refused >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, File.GetUnixFileMode(hook) | UnixFileMode.UserExecute);
        }

        var agent = new ScriptedAgent(remote);

        var first = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));

        Assert.AreEqual(RunStatus.Failed, first.Status, first.Message);
        Assert.AreEqual("Failed", Report(first).GetProperty("status").GetString());
        var refused = first.Writes.Single();
        Assert.AreEqual(WriteStatus.Unknown, refused.Status, "a failed attempt may still have reached the host");
        StringAssert.Contains(refused.Error, "git push");
        StringAssert.Contains(File.ReadAllText(Path.Combine(RunDirectory(first), "report.md")), "**outcome unknown**");

        File.Delete(hook);
        var second = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));

        Assert.AreEqual(RunStatus.Succeeded, second.Status, second.Message);
        var pushed = second.Writes.Single();
        Assert.AreEqual(WriteStatus.Done, pushed.Status);
        Assert.AreEqual(2, pushed.Attempts, "the remote showed the commit missing, so the push was made again");
        Assert.IsTrue((await Git(_root, "--git-dir", remote, "cat-file", "-e", $"relay/{second.RunId}/app:hello.txt")).Succeeded);
    }

    [TestMethod]
    public async Task PushInterruptedBeforeItWasConfirmed_IsReconciledFromTheRemote_NotMadeAgain()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var agent = new ScriptedAgent(remote);
        var first = await Run(config, taskFile, agent, new ScriptedHuman(answer: true), until: "publish");
        Assert.AreEqual(RunStatus.Paused, first.Status, first.Message);

        // As run.json is when Relay stops after the push reached the remote but before the remote confirmed it.
        var store = new RunStore(Path.Combine(_root, "artifacts"));
        var state = store.TryLoad(first.RunId)!;
        state.Writes.Single().Status = WriteStatus.Intended;
        state.GetOrAddStage("publish").Status = StepStatus.Pending;
        store.Save(state);
        var pushLog = Path.Combine(RunDirectory(first), "logs", "git-push-app.log");
        File.Delete(pushLog);

        var second = await Run(config, taskFile, agent, new ScriptedHuman(answer: true));

        Assert.AreEqual(RunStatus.Succeeded, second.Status, second.Message);
        var push = second.Writes.Single();
        Assert.AreEqual(WriteStatus.Done, push.Status, "the remote branch holds the commit, so the push happened");
        Assert.AreEqual(1, push.Attempts);
        Assert.IsFalse(File.Exists(pushLog), "and git push did not run again");
    }

    [TestMethod]
    public async Task SecondRelayRunOnARunThatIsRunning_IsRefusedSayingWhichProcessDrivesIt_AndRunsOnceThatProcessEnds()
    {
        var (config, taskFile, remote) = await ArrangeAsync();
        var hanging = new ScriptedAgent(remote) { Hang = "intake" };
        using var stop = new CancellationTokenSource();
        var first = new RelayEngine(config, BuiltInStages.All(), hanging, new ScriptedHuman(answer: true), _ => { })
            .RunAsync(new RunOptions { TaskFile = taskFile }, stop.Token);
        for (var wait = 0; wait < 600 && !hanging.Called("intake"); wait++)
        {
            await Task.Delay(100);
        }

        Assert.IsTrue(hanging.Called("intake"), "the first run is inside its intake agent");

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run(config, taskFile, new ScriptedAgent(remote), new ScriptedHuman(answer: true)));

        StringAssert.Contains(error.Message, $"process {Environment.ProcessId} on {Environment.MachineName}");
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        var interrupted = new RunStore(config.Artifacts).TryLoad(RunStore.RunIdFor(taskFile));
        Assert.IsNotNull(interrupted);
        Assert.AreEqual(RunStatus.Paused, interrupted.Status);
        Assert.AreEqual("Paused", Report(interrupted).GetProperty("status").GetString());
        StringAssert.Contains(File.ReadAllText(Path.Combine(RunDirectory(interrupted), "report.md")), "Paused");
        var resumed = await Run(config, taskFile, new ScriptedAgent(remote), new ScriptedHuman(answer: true));
        Assert.AreEqual(RunStatus.Paused, resumed.Invocations[0].Outcome);
        Assert.AreEqual(RunStatus.Succeeded, resumed.Status, "the lock is released when its holder ends");
        Assert.AreEqual("Succeeded", Report(resumed).GetProperty("status").GetString());
    }

    private static Task<RunState> Run(RelayConfig config, string taskFile, IAgentRunner agent, IHuman human, string? until) =>
        new RelayEngine(config, BuiltInStages.All(), agent, human, _ => { }).RunAsync(new RunOptions { TaskFile = taskFile, UntilStage = until });
    private static Task<RunState> Run(RelayConfig config, string taskFile, IAgentRunner agent, IHuman human) =>
        new RelayEngine(config, BuiltInStages.All(), agent, human, _ => { }).RunAsync(new RunOptions { TaskFile = taskFile });

    /// <summary>A target as the planner proposes it: a check, paths covering the whole repository, and no contribution documentation (the seed has none).</summary>
    private static TargetDefinition Target(string id, string remote, string check, params string[] dependsOn) => new()
    {
        Id = id, Repo = remote, DependsOn = [.. dependsOn], Checks = [new Check { Name = "check", Command = check, FailsBeforeWork = true }], Paths = ["**"], ContributionSource = "none",
    };

    private string RunDirectory(RunState state) => Path.Combine(_root, "artifacts", "runs", state.RunId);

    /// <summary>
    /// A clarifier's decision map as relay_map_decisions records it: every open decision becomes a question, and the
    /// first call states the understanding, which Relay asks the developer to confirm. Later calls restate it too, which
    /// Relay must ignore.
    /// </summary>
    private static AgentResult Clarified(params (string Question, string Recommendation)[] open) =>
        Reply("Mapped.") with
        {
            Understanding = "Create hello.txt at the repository root.",
            DecisionMap = [new MappedDecision("Which file?", false, "brief"), .. open.Select(o => new MappedDecision(o.Question, true, null))],
            Questions = [.. open.Select(o => new Question { Text = o.Question, Why = "contract", Recommendation = o.Recommendation })],
        };

    private static AgentResult Ask(string question, string recommendation) =>
        Reply("Stopping for a decision.") with { Questions = [new Question { Text = question, Why = "contract", Recommendation = recommendation }] };

    private static AgentResult Verdict(bool pass, string? problem = null) =>
        Reply(pass ? "No blocking findings." : "Blocking findings.") with
        {
            Verdict = new ReviewVerdict { Pass = pass, Findings = problem is null ? [] : [new ReviewFinding(true, "hello.txt:1", problem, null)] },
        };

    private static AgentResult Reply(string text) => new() { Completed = true, FinalMessage = text };

    private async Task<(RelayConfig Config, string TaskFile, string Remote)> ArrangeAsync()
    {
        var remote = await CreateRemoteAsync();
        var userConfig = Path.Combine(_root, "relay.yaml");
        File.WriteAllText(userConfig, $"workspace: '{Path.Combine(_root, "ws")}'\nartifacts: '{Path.Combine(_root, "artifacts")}'\n");
        var taskFile = Path.Combine(_root, "add-hello.md");
        File.WriteAllText(taskFile, "# Add a hello file\n\nCreate hello.txt at the repository root.\n");
        return (ConfigLoader.Load(userConfig), taskFile, remote);
    }

    /// <summary>Runs <paramref name="action"/> and leaves the reply to the scripted default.</summary>
    private static AgentResult? Observe(Action action)
    {
        action();
        return null;
    }

    private static AgentResult Run(Action action)
    {
        action();
        return Reply("done");
    }

    private static Task<AgentResult> Write(string file, string text = "hello\n") => Write((file, text));

    private static async Task<AgentResult> Write(params (string File, string Text)[] files)
    {
        foreach (var (file, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, text);
        }

        return Reply("done");
    }

    private async Task<string> CreateRemoteAsync()
    {
        var seed = Path.Combine(_root, "seed");
        Directory.CreateDirectory(seed);
        File.WriteAllText(Path.Combine(seed, "README.md"), "seed\n");
        File.WriteAllText(Path.Combine(seed, "AGENTS.md"), "Release rule: preview APIs ship as beta.\n");
        foreach (var args in new[] { new[] { "init" }, ["add", "-A"], ["commit", "-m", "seed"] })
        {
            Assert.IsTrue((await Git(seed, args)).Succeeded);
        }

        var remote = Path.Combine(_root, "app.git");
        Assert.IsTrue((await Git(_root, "clone", "--bare", seed, remote)).Succeeded);
        return remote;
    }

    private Task<CommandResult> Git(string cwd, params string[] args) =>
        new CommandRunner(Path.Combine(_root, "tmp")).RunAsync("git", args, cwd, TimeSpan.FromMinutes(1));

    /// <summary>
    /// Plays each agent role: the planner proposes the targets (one 'app' target unless given), each implementer adds
    /// hello.txt, the reviewer passes. A test can override any call with <paramref name="script"/> (label and 1-based call
    /// number; null keeps the default).
    /// </summary>
    private sealed class ScriptedAgent(string remote, Func<AgentRequest, int, Task<AgentResult?>>? script = null,
        IReadOnlyList<TargetDefinition>? targets = null) : IAgentRunner
    {
        public List<string> Labels { get; } = [];
        public Dictionary<string, string> LastPrompt { get; } = [];
        public Dictionary<string, AgentRequest> LastRequest { get; } = [];
        public List<AgentRequest> Requests { get; } = [];
        public bool ReviewWasReadOnly { get; private set; }

        /// <summary>Cost every call reports when it starts.</summary>
        public double CostPerCall { get; init; }

        /// <summary>A label whose calls never finish on their own: they wait until Relay cancels them.</summary>
        public string? Hang { get; init; }

        public string CostUnit => "ai_credits";

        public bool Called(string label)
        {
            lock (Labels)
            {
                return Labels.Contains(label);
            }
        }

        public async Task<AgentResult> RunAsync(AgentRequest request, Action<AgentUsage> onUsage, CancellationToken cancellationToken = default)
        {
            int call;
            lock (Labels)
            {
                Labels.Add(request.Label);
                LastPrompt[request.Label] = request.Prompt;
                LastRequest[request.Label] = request;
                Requests.Add(request);
                ReviewWasReadOnly |= request.Label.StartsWith("review:", StringComparison.Ordinal) && request.ReadOnly;
                call = Labels.Count(l => l == request.Label);
            }

            onUsage(new AgentUsage(100, 10, CostPerCall));
            if (request.Label == Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            var reply = script is null ? null : await script(request, call);
            reply ??= await DefaultAsync(request, call, cancellationToken);

            if (request.TranscriptFile is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(request.TranscriptFile)!);
                await File.WriteAllTextAsync(request.TranscriptFile, $"--- final ---\n{reply.FinalMessage}", cancellationToken);
            }

            return reply;
        }

        private async Task<AgentResult> DefaultAsync(AgentRequest request, int call, CancellationToken cancellationToken)
        {
            var check = OperatingSystem.IsWindows() ? "if (!(Test-Path hello.txt)) { exit 1 }" : "test -f hello.txt";
            switch (request.Label.Split(':')[0])
            {
                case "intake":
                    return await Write(Path.Combine(request.WorkingDirectory, "intake-notes.md"), "## Further sources\n\nnone\n");
                case "plan":
                    await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "plan.md"), "# Plan\n", cancellationToken);
                    return Reply("planned") with
                    {
                        ProposedTargets = targets ?? [Target("app", remote, check)],
                    };
                case "implement":
                    return await Write(Path.Combine(request.WorkingDirectory, "hello.txt"));
                case "review":
                case "plan-review":
                    return Verdict(pass: true);
                case "clarify":
                    // First round asks one open decision with the confirmation; the next round finds nothing open.
                    return call == 1 ? Clarified(("Which greeting?", "hello")) : Clarified();
                default:
                    return Reply("done");
            }
        }
    }
    /// <summary>Answers like <paramref name="inner"/>, except that questions from <paramref name="stage"/> go unanswered.</summary>
    private sealed class NoAnswersFor(string stage, IHuman inner) : IHuman
    {

        public Task<IReadOnlyList<Decision>?> AnswerAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken) =>
            questions.Any(q => q.Stage == stage) ? Task.FromResult<IReadOnlyList<Decision>?>(null) : inner.AnswerAsync(questions, cancellationToken);
    }

    /// <summary>Nobody answers the first calls; from call <paramref name="first"/> on, every question gets its recommendation.</summary>
    private sealed class AnswersFromCall(int first) : IHuman
    {
        private int _calls;

        public Task<IReadOnlyList<Decision>?> AnswerAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken) =>
            ++_calls < first ? Task.FromResult<IReadOnlyList<Decision>?>(null) : new ScriptedHuman(answer: true).AnswerAsync(questions, cancellationToken);
    }

    /// <summary>Answers (with the recommendation) only when told to; otherwise behaves like nobody is there.</summary>
    private sealed class ScriptedHuman(bool answer, Func<Question, string>? answerWith = null) : IHuman
    {

        public Task<IReadOnlyList<Decision>?> AnswerAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Decision>?>(answer
                ? questions.Select(q => new Decision { Stage = q.Stage, Question = q.Text, Answer = answerWith?.Invoke(q) ?? q.Recommendation ?? "", By = "human" }).ToList()
                : null);
    }
}
