namespace Relay.Core.Engine;

/// <summary>
/// Thrown when an agent reported that the plan itself is wrong (relay_report_plan_problem). The report is already in
/// run.json as a plan revision; stages that work several targets catch it per target, and the engine sends the run
/// back to the Understand phase.
/// </summary>
public sealed class PlanProblemException : Exception
{
    public PlanProblemException()
        : base("An agent reported that the plan is wrong.")
    {
    }

    public PlanProblemException(string message)
        : base(message)
    {
    }

    public PlanProblemException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
