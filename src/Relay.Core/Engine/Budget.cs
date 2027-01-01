using Relay.Core.Agents;
using Relay.Core.Config;
using Relay.Core.Runs;

namespace Relay.Core.Engine;

/// <summary>
/// The one way agents run (DESIGN "Foundation contracts: usage and budgets"): records every agent call as a unit with
/// what it spent, checks the run's budget before each call, and cancels running calls as soon as it is spent. Cost is
/// counted as the runner reports it, after it is incurred, so a run can overshoot its cost budget by what its running
/// calls spend before the cancellation lands; the report shows by how much. Agent time is enforced by a timer. Totals
/// live in run.json, so the budget holds across invocations.
/// </summary>
public sealed class Budget : IDisposable
{
    private readonly RunState _state;
    private readonly IAgentRunner _agent;
    private readonly Action _save;
    private readonly CancellationTokenSource _spent = new();
    private readonly Dictionary<UnitRecord, DateTimeOffset> _running = [];
    private readonly Timer _timer;

    internal event Action? UsageChanged;

    internal bool IsRunning(UnitRecord unit) => _running.ContainsKey(unit);

    public Budget(RunState state, Limits limits, IAgentRunner agent, Action save)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(limits);
        _state = state;
        _agent = agent;
        _save = save;
        lock (_state)
        {
            _state.Usage.MaxAgentMinutes = limits.MaxAgentMinutes;

            // Recorded in the runner's spelling of its unit (Validate checked they are the same unit), so the budget is
            // compared with exactly the totals the runner's usage is added to.
            _state.Usage.MaxCost = limits.MaxCost is { } cost ? new CostBudget { Amount = cost.Amount, Unit = agent.CostUnit } : null;
        }

        _timer = new Timer(_ => CancelIfSpent(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>A cost budget must be in the runner's unit: credits and dollars are never compared or converted.</summary>
    public static void Validate(Limits limits, IAgentRunner agent)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(agent);
        if (limits.MaxAgentMinutes <= 0)
        {
            throw new InvalidOperationException("limits.max_agent_minutes in relay.yaml must be more than 0.");
        }

        if (limits.MaxCost is { } cost && (cost.Amount <= 0 || !string.Equals(cost.Unit, agent.CostUnit, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"limits.max_cost in relay.yaml must be more than 0 and in '{agent.CostUnit}', the unit the agent runner "
                + $"reports cost in; it is {cost.Amount} '{cost.Unit}'.");
        }
    }

    /// <summary>
    /// Runs one agent call. Throws <see cref="BudgetSpentException"/> instead when the budget is already spent, and after the
    /// call when the budget ran out while it ran and the call did not finish (it was cancelled; what it spent is recorded).
    /// A call that finished returns its result even when the budget ran out meanwhile, so its work is kept; the next call
    /// is refused.
    /// </summary>
    public async Task<AgentResult> RunAsync(AgentRequest request, string stageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        UnitRecord unit;
        lock (_state)
        {
            if (Spent() is { } reason)
            {
                throw new BudgetSpentException(reason);
            }

            unit = new UnitRecord
            {
                Label = request.Label,
                Attempt = _state.Units.Count(u => u.Label == request.Label) + 1,
                StartedAt = DateTimeOffset.UtcNow,
                CostUnit = _agent.CostUnit,
            };
            _state.Units.Add(unit);
            _running[unit] = unit.StartedAt;
        }

        _save();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _spent.Token);
        AgentResult? result = null;
        try
        {
            result = await _agent.RunAsync(request, usage => Add(unit, usage), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_spent.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Cancelled because the budget ran out; reported below with what the call spent.
        }
        finally
        {
            lock (_state)
            {
                var milliseconds = (long)(DateTimeOffset.UtcNow - _running[unit]).TotalMilliseconds;
                _running.Remove(unit);
                unit.AgentMilliseconds = milliseconds;
                _state.Usage.AgentMilliseconds += milliseconds;
                _state.GetOrAddStage(stageId).AgentMilliseconds += milliseconds;
            }

            _save();
        }

        if (result is null || (!result.Completed && _spent.IsCancellationRequested))
        {
            lock (_state)
            {
                throw new BudgetSpentException(Spent() ?? "Budget spent.");
            }
        }

        return result;
    }

    private void Add(UnitRecord unit, AgentUsage usage)
    {
        lock (_state)
        {
            unit.InputTokens += usage.InputTokens;
            unit.OutputTokens += usage.OutputTokens;
            unit.Cost += usage.Cost;
            _state.Usage.InputTokens += usage.InputTokens;
            _state.Usage.OutputTokens += usage.OutputTokens;
            _state.Usage.Cost[unit.CostUnit] = _state.Usage.Cost.GetValueOrDefault(unit.CostUnit) + usage.Cost;
        }

        CancelIfSpent();
        UsageChanged?.Invoke();
    }

    /// <summary>Why the budget is spent, counting the time of calls still running, or null while it is not.</summary>
    private string? Spent()
    {
        var now = DateTimeOffset.UtcNow;
        var minutes = (_state.Usage.AgentMilliseconds + _running.Values.Sum(start => (now - start).TotalMilliseconds)) / 60000.0;
        if (minutes >= _state.Usage.MaxAgentMinutes)
        {
            return $"Budget spent: {minutes:0.#} of {_state.Usage.MaxAgentMinutes:0.#} agent minutes. Raise limits.max_agent_minutes in relay.yaml and run again to continue.";
        }

        if (_state.Usage.MaxCost is { } cost && _state.Usage.Cost.GetValueOrDefault(cost.Unit) is var spent && spent >= cost.Amount)
        {
            return $"Budget spent: {spent:0.##} of {cost.Amount:0.##} {cost.Unit}. Raise limits.max_cost in relay.yaml and run again to continue.";
        }

        return null;
    }

    private void CancelIfSpent()
    {
        bool spent;
        lock (_state)
        {
            spent = _running.Count > 0 && Spent() is not null;
        }

        // Outside the lock: cancellation runs the runners' callbacks synchronously.
        if (spent && !_spent.IsCancellationRequested)
        {
            _spent.Cancel();
        }
    }

    public void Dispose()
    {
        // Waits for a tick already running, so it never uses the cancellation source after it is disposed.
        using (var stopped = new ManualResetEvent(false))
        {
            if (_timer.Dispose(stopped))
            {
                stopped.WaitOne();
            }
        }

        _spent.Dispose();
    }
}
