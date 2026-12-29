namespace Relay.Core.Engine;

/// <summary>
/// Thrown when the run's budget is spent (<see cref="Budget"/>). It is not a stage or target failure: neither catches it,
/// and the engine stops the run with the reason, so the developer raises the budget in relay.yaml and runs again.
/// </summary>
public sealed class BudgetSpentException : Exception
{
    public BudgetSpentException()
        : base("The run's budget is spent.")
    {
    }

    public BudgetSpentException(string message)
        : base(message)
    {
    }

    public BudgetSpentException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
