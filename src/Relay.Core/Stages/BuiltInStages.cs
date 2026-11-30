using Relay.Core.Engine;

namespace Relay.Core.Stages;

/// <summary>Every stage Relay has, in the order they run. Config enables or disables each one and sets its settings.</summary>
public static class BuiltInStages
{
    public static IStage[] All() =>
    [
        new IntakeStage(), new ProvisionStage(), new ClarifyStage(), new PlanStage(), new ImplementStage(), new VerifyStage(),
        new ReviewStage(), new PublishStage(), new CiStage(), new WrapUpStage(),
    ];
}
