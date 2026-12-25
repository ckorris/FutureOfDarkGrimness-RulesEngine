using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Dispatch.Contexts;
using FDG.Rules.Foundation;

namespace FDG.Ai
{
    /// <summary>
    /// Whether a unit gains anything from riding a transport it is offered at deployment (#490). The
    /// #191 A5-10 default stands - "during deployment, it's almost always best to put something in
    /// transports" - but the exception is a passenger the ride only slows down: cargo cannot act
    /// until it gets out, so a unit that outruns the transport under its own power (or flies, or has
    /// its own Scout / Ambush deployment) pays a round of doing nothing for no distance gained.
    /// Shared by the solo resolver and the Tactician's, so every AI profile answers the same way.
    /// </summary>
    public static class DeployEmbarkPolicy
    {
        // Float slack on the speed comparison: "as fast as" (which rides) must not flip on rounding.
        private const float SpeedEpsilonInches = 0.01f;

        public static bool GainsFromRide(IUnit passenger, IUnit transport, RuleEvaluator evaluator,
            IReadOnlyList<ITerrain>? terrain = null)
        {
            // A transport held off the table (Ambush) lands wherever it is needed and brings its
            // cargo along - a delivery no amount of the passenger's own speed buys.
            if (ReserveRules.IsInReserve(transport)) return true;

            // Flying: nothing on the table slows it, so the hold is only a delay.
            if (MovementRuleQueries.IgnoresAllTerrain(passenger, evaluator)) return false;

            // Scout / Ambush: embarking forfeits a better deployment of its own. (Scout units are set
            // aside before this prompt and Ambush units asked first, so this is a backstop for a
            // profile that chose to deploy one normally.)
            foreach ((RuleOperation op, string _) in evaluator.EvaluateAllNamed(
                         new PreDeploymentSelectContext(passenger), RuleParticipant.Actor(passenger)))
            {
                if (op is RuleOperation.DeferDeployment) return false;
            }

            // Strictly faster than the transport: it gets there sooner on foot and can act on the way.
            // At EQUAL speed the ride still stands (A5-10): it costs no distance and the hull takes
            // the fire - the "protection" half of the #490 goal, see the item's Decisions.
            float passengerReach = MovementRuleQueries.EffectiveMaxRushDistance(passenger, evaluator, terrain);
            float transportReach = MovementRuleQueries.EffectiveMaxRushDistance(transport, evaluator, terrain);
            return passengerReach <= transportReach + SpeedEpsilonInches;
        }

        /// <summary>
        /// The offers worth taking for <paramref name="request"/>'s deploying unit, in list order. With
        /// no subject on the request or no evaluator to ask (older callers, tests) every offer stands,
        /// which is the pre-#490 behavior.
        /// </summary>
        public static List<StageResolution.Requests.SelectionRequest<UnitData>.ValidOption> WorthwhileOffers(
            StageResolution.Requests.SelectionRequest<UnitData> request, RuleEvaluator? evaluator,
            IReadOnlyList<ITerrain>? terrain = null)
        {
            var offers = request.ValidOptions.ToList();
            if (evaluator == null || request.Subject == null) return offers;

            IUnit passenger = request.Subject.GetValue();
            return offers
                .Where(offer => GainsFromRide(passenger, offer.Option.GetValue(), evaluator, terrain))
                .ToList();
        }
    }
}
