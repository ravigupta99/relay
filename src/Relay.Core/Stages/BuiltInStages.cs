using Relay.Core.Engine;

namespace Relay.Core.Stages;

/// <summary>Every stage Relay knows. config/defaults.yaml (or relay.yaml) lists which ones run, and in what order.</summary>
public static class BuiltInStages
{
    public static IStage[] All() =>
    [
        new IntakeStage(), new ClarifyStage(), new PlanStage(), new ProvisionStage(), new ImplementStage(), new VerifyStage(),
        new ReviewStage(), new PublishStage(), new CiStage(), new WrapUpStage(),
    ];
}
