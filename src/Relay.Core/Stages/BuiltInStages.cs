using Relay.Core.Engine;

namespace Relay.Core.Stages;

/// <summary>
/// Every stage Relay has, in the order the report lists them. Which steps loop together is decided in <see cref="Phases"/>;
/// config enables or disables each step (gates excepted) and sets its settings.
/// </summary>
public static class BuiltInStages
{
    public static IStage[] All() =>
    [
        new IntakeStage(), new ProvisionStage(), new PlanStage(), new ClarifyStage(), new PlanReviewStage(),
        new ImplementStage(), new VerifyStage(), new ReviewStage(), new PublishStage(), new CiStage(), new WrapUpStage(),
    ];
}