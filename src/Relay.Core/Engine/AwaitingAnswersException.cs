namespace Relay.Core.Engine;

/// <summary>
/// Thrown when an agent asked questions (relay_ask_questions). The questions are already stored in run.json. Stages that
/// work several targets catch it per target, so the other targets still run; otherwise the engine stops the stage,
/// asks a human, and runs it again with the answers recorded as decisions.
/// </summary>
public sealed class AwaitingAnswersException : Exception
{
    public AwaitingAnswersException()
        : base("Waiting for answers to open questions.")
    {
    }

    public AwaitingAnswersException(string message)
        : base(message)
    {
    }

    public AwaitingAnswersException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
