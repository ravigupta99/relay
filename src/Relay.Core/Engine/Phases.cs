namespace Relay.Core.Engine;

/// <summary>
/// Which step belongs to which phase. Steps keep their own ids, records and agents; a phase only says which steps loop
/// together and which gate a phase must pass before the run moves on (docs/DESIGN.md, "Phases, gates and back-edges").
/// </summary>
public static class Phases
{
    public const string Intake = "intake";

    /// <summary>Loops until the clarifier finds nothing material open: the plan's gaps decide what to ask.</summary>
    public static readonly string[] Understand = ["provision", "plan", "clarify"];

    /// <summary>The independent plan critic. Findings send the run back to <see cref="Understand"/>.</summary>
    public const string PlanReviewGate = "plan_review";

    public static readonly string[] Build = ["implement", "verify"];

    /// <summary>The independent rubber-duck reviewer. Findings send a target back to <see cref="Build"/>.</summary>
    public const string CodeReviewGate = "review";

    public const string Ci = "ci";

    public static readonly string[] Ship = ["publish", Ci];

    public const string Wrapup = "wrapup";

    /// <summary>The steps each target passes on its own, in order; a target runs one only after passing those before it.</summary>
    public static readonly string[] TargetSteps = ["provision", .. Build, CodeReviewGate, .. Ship];

    /// <summary>
    /// The only steps config may disable. Every other step feeds a later one (the gates review what Build verified,
    /// publish needs a verified, reviewed commit), so disabling it would stall the flow instead of shortening it.
    /// </summary>
    public static readonly string[] Optional = ["clarify", "publish", "ci", Wrapup];

    /// <summary>Times a Build agent's report may send the run back to Understand; after that a human decides.</summary>
    public const int MaxPlanProblems = 2;

    /// <summary>Steps whose agents may report that the plan itself is wrong (the back-edge from Build to Understand).</summary>
    public static bool CanReportPlanProblem(string stepId) => Build.Contains(stepId) || stepId == CodeReviewGate;
}
