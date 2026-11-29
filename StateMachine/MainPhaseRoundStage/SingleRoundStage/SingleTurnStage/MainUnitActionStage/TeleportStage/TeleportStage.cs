using System.Collections.Generic;
using System.Linq;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Utilities;

namespace FDG.Stages
{
    /// <summary>
    /// #197 Teleport: "once per activation, before attacking, you may place this model anywhere fully within
    /// 6&quot; of its position." Modelled as a PLACEMENT, not a move (the same ruling as reposition-at-
    /// activation): nothing is asked of the path, only the destination, so it rides
    /// <see cref="PlaceObjectsRequest{T}"/> with the per-model <c>MaxDistanceFromStartInches</c> radius rather
    /// than a triggered move.
    ///
    /// <c>ChooseActionStage</c> routes the "Teleport" menu offer here by name (like Disembark/Embark), stashing
    /// the <see cref="AbilityOffer"/> on the context. This stage resolves that offer to pay the
    /// <see cref="Cost.OncePerActivation"/> (the <see cref="Effect.Teleport"/> marker itself is a no-op, so the
    /// only operation is the "used" marker token that stops it being re-offered this activation), then runs the
    /// placement and loops back to Choose Action via <see cref="OnFinished"/>. Layered - it sets neither
    /// HasMoved nor HasAttacked - so the unit re-evaluates Charge/Shoot/Pass from its new position (#206's
    /// proximity Pass gate is what makes "teleport clear of an enemy -> Pass returns" fall out for free).
    /// </summary>
    public class TeleportStage : StageBase<IUnitActionContext>
    {
        /// <summary>The reach with a Rush action - the placement's outer radius.</summary>
        public const float TELEPORT_RANGE_INCHES = 6f;

        /// <summary>#471: the reach with an Advance or Charge action - the placement's free radius. A model
        /// placed past it makes the activation a Rush (<see cref="IUnitActionContext.RushCommitted"/>).</summary>
        public const float TELEPORT_ADVANCE_RANGE_INCHES = 3f;

        // #471: player-facing wording, here once so the menu reasons, the placement panel and the log agree.
        // ASCII only (game text).
        public const string RUSH_BAND_NOTE =
            "Beyond 3\": counts as a Rush - no shooting or charging this activation.";
        public const string RUSH_STANDOFF_NOTE =
            "A teleport beyond 3\" can't end within 1\" of an enemy - the unit would have to charge, and a Rush can't.";
        public const string RUSH_NO_CHARGE_REASON = "Teleported beyond 3\" (a Rush) - can't charge.";
        public const string RUSH_NO_SHOOT_REASON = "Teleported beyond 3\" (a Rush) - can't shoot.";
        public const string RUSH_MOVE_NOTE =
            "Teleported beyond 3\" (a Rush): no charge, so this move can't end within 1\" of an enemy.";

        public StageBinding OnFinished;

        public TeleportStage(IGameContext gameContext, IStateMachineLayer<IUnitActionContext> parent)
            : base(gameContext, parent)
        {
            OnFinished = new StageBinding(this);
        }

        public override async Task Enter(IUnitActionContext context)
        {
            GameContext.LogDebug("Entered Teleport.");

            IUnit unit = context.ActivatingUnit.GetValue();

            // The chooser stashes the offer before routing here; consume it now, but DON'T pay its cost yet -
            // the once-per-activation gate is spent only if the placement is actually accepted (below), so
            // backing out of the prompt leaves Teleport available. (The CLI/AI resolvers default to a
            // stand-still Selected, not a cancel, so an automated run still pays and can't re-loop.)
            AbilityOffer? offer = context.PendingCustomAction;
            context.ClearPendingCustomAction();

            List<DataBinding<ModelData>> livingModels = context.ActivatingUnit.GetValue().ModelBindings
                .Where(binding => binding.GetValue().GetIsAlive()).ToList();

            if (livingModels.Count == 0)
            {
                await OnFinished.Activate(context);
                return;
            }

            // #471 (3.6): 3" with Advance/Charge, 6" with Rush. The engine has no "declare the action" step - a
            // Move is an Advance or a Rush by its distance - so the teleport's distance decides the same way
            // (owner ruling 2026-11-13): within 3" costs nothing; past 3" the activation is a Rush, before or
            // after the Move. A unit that may not Rush (Cumbersome: Hold/Advance only) gets the 3" band alone.
            IReadOnlySet<Rules.Definitions.EActionType>? allowedActions = Rules.Dispatch.ActionRestrictionQueries
                .AllowedActions(unit, GameContext.RuleEvaluator, out string? restrictingRule);
            bool rushAllowed = allowedActions == null || allowedActions.Contains(Rules.Definitions.EActionType.Rush);
            float maxReach = rushAllowed ? TELEPORT_RANGE_INCHES : TELEPORT_ADVANCE_RANGE_INCHES;
            float freeReach = rushAllowed ? TELEPORT_ADVANCE_RANGE_INCHES : 0f;

            GameContext.Log(rushAllowed
                ? $"{unit.Name} may teleport each model up to {TELEPORT_ADVANCE_RANGE_INCHES:0.##}\", or up to " +
                  $"{TELEPORT_RANGE_INCHES:0.##}\" as a Rush (no shooting or charging after)."
                : $"{unit.Name} may teleport each model up to {TELEPORT_ADVANCE_RANGE_INCHES:0.##}\" " +
                  $"({restrictingRule ?? "restricted"} - no Rush).");

            var wholeTable = new RectangularZone(0f, GameWideConstants.DEFAULT_TABLE_WIDTH_INCHES,
                0f, GameWideConstants.DEFAULT_TABLE_HEIGHT_INCHES);

            PlaceObjectsRequest<ModelData> BuildRequest() => new PlaceObjectsRequest<ModelData>(unit.PlayerID,
                $"Teleporting {unit.Name}",
                wholeTable, livingModels, allowCancel: true, maxDistanceFromStartInches: maxReach,
                cancelHint: "Cancel the teleport and pick a different action.",
                freeDistanceFromStartInches: freeReach,
                beyondFreeDistanceNote: rushAllowed ? RUSH_BAND_NOTE : "",
                beyondFreeDistanceStandoffNote: rushAllowed ? RUSH_STANDOFF_NOTE : "");

            // The reply is checked here, not only by the resolver that produced it: a model past its reach, or
            // a Rush-band teleport that ends in an enemy's face (it would owe a charge it may not make), is
            // asked for again; when the attempts run out the unit stays where it is - a legal answer that
            // still spends the teleport, like the resolvers' own stand-still default.
            CancellableResult<List<PlacedObjectEntry<ModelData>>> result = await ValidatedRequesting
                .RequestUntilValid<PlaceObjectsRequest<ModelData>, CancellableResult<List<PlacedObjectEntry<ModelData>>>>(
                    GameContext, BuildRequest,
                    reply => reply is Selected<List<PlacedObjectEntry<ModelData>>> chosen
                        ? WhyInvalid(unit, livingModels, chosen.Value, maxReach, freeReach)
                        : null,
                    () => new Selected<List<PlacedObjectEntry<ModelData>>>(livingModels
                        .Select(binding => new PlacedObjectEntry<ModelData>(binding, binding.GetValue().Position))
                        .ToList()),
                    unit.Name, "stays where it is");

            if (result is not Selected<List<PlacedObjectEntry<ModelData>>> selected)
            {
                // Backed out - the teleport was not used, so its once-per-activation cost stays unspent and it
                // remains available if the unit re-enters Choose Action.
                GameContext.Log($"{unit.Name} did not teleport.");
                await OnFinished.Activate(context);
                return;
            }

            // #248: the placement is about to land and the cost about to be paid — irreversible. The
            // backed-out branch above returns before this, so a declined teleport stays pristine.
            context.MarkIrreversibleAction();

            // Accepted: pay the once-per-activation cost now (the Effect.Teleport marker is a no-op, so resolving
            // the offer yields only the "used" marker token that stops it being re-offered this activation).
            if (offer != null)
            {
                IReadOnlyList<RuleOperation> ops = GameContext.RuleEvaluator.ResolveAbility(offer, new[] { unit });
                OperationApplier.ApplyTokenOperations(ops);
            }

            // Standing still is a legal answer (the "you MAY place" wording), and the CLI/AI resolvers give it
            // by default - so report what actually happened rather than claiming a teleport that never occurred.
            bool anyMoved = false;
            bool pastAdvanceBand = false;
            foreach (PlacedObjectEntry<ModelData> placement in selected.Value)
            {
                ModelData model = placement.Binding.GetValue();
                if (Position.GetDistance2D(model.Position, placement.Position) > 0.001f) anyMoved = true;
                if (PlacementBandRules.IsPastFreeDistance(placement.Position, model.Position, freeReach))
                    pastAdvanceBand = true;

                model.SetPosition(placement.Position);
                if (placement.Facing.HasValue) model.SetFacing(placement.Facing.Value);
            }

            // #435: a placement that moved a model is the teleport rules key on (3.6 Ethereal's "If you do, this model
            // moves -6\" ... until the end of that activation"); standing still is not "you do".
            if (anyMoved)
            {
                unit.Tokens.AddToken(TokenDefinitionCatalog.Create(TokenType.TeleportedThisActivation));

                // #471: Teleport exists only "when using Advance/Charge ... or Rush actions", so a unit that
                // teleported has moved this activation even if it never takes its Move: its shots are not Hold
                // shots, and the round-scoped "has moved" fact the far side of the table reads (3.6 Artillery /
                // Entrenched) is stamped as a move stamps it. Past 3" it is a Rush.
                context.RegisterTeleported(pastAdvanceBand);
                if (!unit.Tokens.HasToken(TokenType.MovedThisRound))
                {
                    unit.Tokens.AddToken(TokenDefinitionCatalog.Create(TokenType.MovedThisRound));
                }
            }

            GameContext.Log(!anyMoved ? $"{unit.Name} held its position."
                : pastAdvanceBand ? $"{unit.Name} teleported beyond {TELEPORT_ADVANCE_RANGE_INCHES:0.##}\" - " +
                                    "a Rush: it can't shoot or charge this activation."
                : $"{unit.Name} teleported.");

            await OnFinished.Activate(context);
        }

        /// <summary>
        /// #471: why a teleport reply cannot stand, or null. Two checks only - the ones this rule owns: each
        /// model within its reach, and no Rush-band teleport that leaves the unit inside an enemy's 1"
        /// standoff. Overlap, terrain and table bounds stay with the resolvers, as for every placement.
        /// </summary>
        private string? WhyInvalid(IUnit unit, IReadOnlyList<DataBinding<ModelData>> livingModels,
            IReadOnlyList<PlacedObjectEntry<ModelData>> placements, float maxReach, float freeReach)
        {
            var destinations = new Dictionary<ModelData, PlacedObjectEntry<ModelData>>();
            foreach (PlacedObjectEntry<ModelData> placement in placements)
            {
                destinations[placement.Binding.GetValue()] = placement;
            }

            bool pastAdvanceBand = false;
            var finalPoses = new List<ForcedChargeUtilities.StandoffPose>(livingModels.Count);
            foreach (DataBinding<ModelData> binding in livingModels)
            {
                ModelData model = binding.GetValue();
                Position end = model.Position;
                Float2 facing = model.Facing;
                if (destinations.TryGetValue(model, out PlacedObjectEntry<ModelData>? placement))
                {
                    end = placement.Position;
                    if (placement.Facing.HasValue) facing = placement.Facing.Value;
                }

                if (!PlacementUtilities.IsWithinStartRadius(end, model.Position, maxReach))
                {
                    return $"a model was placed more than {maxReach:0.##}\" from where it stood";
                }
                if (PlacementBandRules.IsPastFreeDistance(end, model.Position, freeReach)) pastAdvanceBand = true;
                finalPoses.Add(new ForcedChargeUtilities.StandoffPose(end, model.BaseShape, facing));
            }

            if (PlacementBandRules.OuterBandEndsInStandoff(pastAdvanceBand, finalPoses,
                    ForcedChargeUtilities.EnemyPoses(GameContext, unit.PlayerID)))
            {
                return "a teleport beyond 3\" can't end within 1\" of an enemy";
            }

            return null;
        }
    }
}
