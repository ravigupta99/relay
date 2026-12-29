using Relay.Core.Runs;

namespace Relay.Core.Engine;

/// <summary>
/// Outcomes of a stage that works several targets. A target whose agent asks questions waits for the answers, and a
/// target sent back (by a gate's findings or because its agent showed the plan is wrong) waits for that rework, while
/// the others carry on; an error fails only that target. The stage ends with <see cref="Result"/>.
/// </summary>
public sealed class TargetOutcomes(StageContext context)
{
    private readonly Lock _gate = new();
    private readonly List<TargetRecord> _failed = [];
    private readonly List<TargetRecord> _waiting = [];
    private readonly List<TargetRecord> _sentBack = [];

    /// <summary>Runs one target's work. Work that returns false or throws fails the target.</summary>
    public async Task RunAsync(TargetRecord record, Func<Task<bool>> work)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(work);
        try
        {
            if (!await work().ConfigureAwait(false))
            {
                Fail(record);
            }
        }
        catch (AwaitingAnswersException)
        {
            Wait(record, "waiting for answers");
        }
        catch (PlanProblemException)
        {
            SendBack(record, "the plan is being revised");
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or BudgetSpentException))
        {
            Fail(record, ex.Message);
        }
    }

    /// <summary>Fails the target's step; <paramref name="note"/> replaces its note when given.</summary>
    public void Fail(TargetRecord record, string? note = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        Set(record, StepStatus.Failed, note, _failed);
    }

    /// <summary>Leaves the target's step pending, so it runs again once whatever it waits for is done.</summary>
    public void Wait(TargetRecord record, string note)
    {
        ArgumentNullException.ThrowIfNull(record);
        Set(record, StepStatus.Pending, note, _waiting);
    }

    /// <summary>Leaves the target's step pending and sends the stage back to an earlier phase for rework.</summary>
    public void SendBack(TargetRecord record, string note)
    {
        ArgumentNullException.ThrowIfNull(record);
        Set(record, StepStatus.Pending, note, _sentBack);
    }

    /// <summary>
    /// Fails the stage when a target failed (naming each with its note); otherwise sends it back when a target was sent
    /// back, so its rework starts now; otherwise pauses it when a target waits (the engine lets the other targets go on
    /// when only targets' questions are open); otherwise succeeds.
    /// </summary>
    public StageResult Result(string summary, string failure, params string[] evidence)
    {
        lock (_gate)
        {
            var waiting = _waiting.Count == 0 ? "" : $"waiting: {string.Join(", ", _waiting.Select(r => $"{r.Id} ({r.Note})"))}";
            var failed = string.Join(", ", _failed.Select(r => r.Note is null ? r.Id : $"{r.Id} ({r.Note})"));
            return _failed.Count > 0 ? StageResult.Fail($"{failure}: {failed}" + (waiting.Length == 0 ? "" : "; " + waiting), evidence)
                : _sentBack.Count > 0 ? StageResult.SendBack($"sent back for rework: {string.Join(", ", _sentBack.Select(r => $"{r.Id} ({r.Note})"))}", evidence)
                : _waiting.Count > 0 ? new StageResult(false, waiting, evidence, RunStatus.AwaitingAnswers)
                : StageResult.Ok(summary, evidence);
        }
    }

    private void Set(TargetRecord record, StepStatus status, string? note, List<TargetRecord> list)
    {
        lock (context.State)
        {
            record.Steps[context.Stage.Id] = status;
            record.Status = status;
            record.Note = note ?? record.Note;
        }

        context.Save();
        lock (_gate)
        {
            list.Add(record);
        }
    }
}