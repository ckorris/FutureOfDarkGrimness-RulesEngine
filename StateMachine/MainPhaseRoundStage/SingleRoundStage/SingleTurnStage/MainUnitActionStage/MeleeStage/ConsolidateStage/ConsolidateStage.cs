using FDG.Data;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Utilities;

namespace FDG.Stages
{
    public class ConsolidateStage : StageBase<ICombatActionContext>
    {
        // Core Rules v3.6.0: "If either unit is destroyed, the other may move by up to 3", else chargers
        // must move back and separate by 1" (if possible)." Both figures unchanged from v3.5.1 (re-checked
        // in #417); #339 lets the survivor of a wipeout consolidate from either seat.
        public const float WIPEOUT_MAX_DISTANCE_INCHES = 3f;
        public const float DISENGAGE_MAX_DISTANCE_INCHES = 1f;

        public StageBinding OnConsolidated;

        public ConsolidateStage(IGameContext gameContext, IStateMachineLayer<ICombatActionContext> parent)
            : base(gameContext, parent)
        {
            OnConsolidated = new StageBinding(this);
        }

        public override async Task Enter(ICombatActionContext context)
        {
            bool attackerAlive = AnyAlive(context.AttackingUnit.GetValue());
            bool defenderAlive = AnyAlive(context.DefendingUnit.GetValue());

            if (!attackerAlive && !defenderAlive)
            {
                GameContext.Log("Consolidation: no living models on either side - skipping.");
                await OnConsolidated.Activate(context);
                return;
            }

            // #339: the SURVIVOR of a wipeout consolidates, whichever seat it sat in. A defender that
            // strikes back and kills the charger has won the melee exactly as a charger that wipes out its
            // defender has, and gets the same 3" move. This stage used to key off the attacker alone, so a
            // dead attacker skipped consolidation entirely and the unit that won never moved.
            // (The disengage case stays one-sided: only the CHARGER falls back when both sides survive.)
            //
            // #485: "else chargers must move back" - the charger, read from the immutable ChargingUnit capture, as
            // PileInStage, ApplyFatigueStage and PostMeleeStage read it. DetermineStrikeOrderStage swaps
            // AttackingUnit / DefendingUnit for the rest of the melee when a Counter defender strikes first or an
            // Unwieldy charger strikes last, so the attacker seat named the CHARGED unit here and the charger never
            // separated. The wipeout survivor stays seat-neutral (whoever is alive). A melee with no charge capture
            // keeps the attacker seat, as before.
            bool wipeout = !attackerAlive || !defenderAlive;
            DataBinding<UnitData> consolidatingUnit = wipeout
                ? (attackerAlive ? context.AttackingUnit : context.DefendingUnit)
                : context.ChargingUnit ?? context.AttackingUnit;
            EConsolidationReason reason = wipeout ? EConsolidationReason.Wipeout : EConsolidationReason.Disengage;
            float maxDist = wipeout ? WIPEOUT_MAX_DISTANCE_INCHES : DISENGAGE_MAX_DISTANCE_INCHES;

            // #477: OPR 3.6.1 Immobile "May not move or be moved" - the survivor (or the disengaging side) holds.
            string? forbiddenBy = Rules.Dispatch.CapabilityRuleQueries.MovementForbiddenBy(
                consolidatingUnit.GetValue(), context.GameContext.RuleEvaluator);
            if (forbiddenBy != null)
            {
                GameContext.Log(Rules.Dispatch.CapabilityRuleQueries.DescribeRefusedMove(consolidatingUnit.GetValue(),
                    forbiddenBy, "it does not consolidate"));
                await OnConsolidated.Activate(context);
                return;
            }

            GameContext.Log($"Consolidation: {consolidatingUnit.GetValue().Name} - {reason} (up to {maxDist}\").");

            PlayerID playerID = consolidatingUnit.GetValue().PlayerID;

            // #090: enemy-check the consolidation move (no charge semantics). The fly-over flag lets a
            // Strafing unit consolidate through an enemy; it still may not end stacked on one.
            bool canMoveThroughEnemies = Rules.Dispatch.MovementRuleQueries.CanMoveThroughEnemies(
                consolidatingUnit.GetValue(), context.GameContext.RuleEvaluator);
            bool ignoresDifficultTerrain = Rules.Dispatch.MovementRuleQueries.IgnoresDifficultTerrain(
                consolidatingUnit.GetValue(), context.GameContext.RuleEvaluator);
            bool ignoresImpassibleTerrain = Rules.Dispatch.MovementRuleQueries.IgnoresAllTerrain(
                consolidatingUnit.GetValue(), context.GameContext.RuleEvaluator);
            List<EnemyModelFootprint> enemyFootprints =
                MovementUtilities.GetEnemyModelFootprints(consolidatingUnit, context.GameContext);
            // #205: a consolidation move may not end stacked on a friendly unit either.
            List<EnemyModelFootprint> friendlyFootprints =
                MovementUtilities.GetFriendlyModelFootprints(consolidatingUnit, context.GameContext);

            string title = reason == EConsolidationReason.Wipeout
                ? "Consolidating After a Wipeout" : "Consolidating After Disengaging";

            // Validate against the cap, terrain, and enemy footprints. Coherency is LENIENT here (#159): a unit
            // left out of coherency by a mid-unit casualty can't always re-form within the 1-3" consolidation
            // cap, so the move is only rejected for coherency if it makes coherency WORSE than it already was.
            // (The resolvers still re-form toward the group within the cap — this just keeps a badly-holed unit
            // from being trapped with no legal consolidation.)
            // A rejected reply is asked again rather than thrown (a throw ends the game); once the attempts run
            // out the unit holds, which is always available - the "Stay in place" reply.
            IEnumerable<ITerrain>? terrain = context.GameContext.TableState.Terrain.Objects;
            List<ModelMoveEntry> movements = await ValidatedRequesting.RequestUntilValid<ConsolidationMoveRequest, List<ModelMoveEntry>>(
                context.GameContext,
                () => new ConsolidationMoveRequest(playerID, title, consolidatingUnit, maxDist, reason,
                    canMoveThroughEnemies, ignoresDifficultTerrain, ignoresImpassibleTerrain),
                reply => MovementUtilities.ValidateConsolidationPaths(reply, maxDist, enemyFootprints, canMoveThroughEnemies,
                        ignoresDifficultTerrain, ignoresImpassibleTerrain, terrain, out List<ReasonForInvalidMove> errors,
                        friendlyFootprints)
                    ? null : MovementUtilities.DescribeErrors(errors),
                () => new List<ModelMoveEntry>(),
                consolidatingUnit.GetValue().Name, "stays where it is");

            ApplyMovements(movements);
            await OnConsolidated.Activate(context);
        }

        private static bool AnyAlive(UnitData unit)
        {
            foreach (var binding in unit.ModelBindings)
                if (binding.GetValue().GetIsAlive()) return true;
            return false;
        }

        private static void ApplyMovements(List<ModelMoveEntry> movements)
        {
            foreach (ModelMoveEntry entry in movements)
            {
                if (entry.Positions.Count == 0) continue;
                for (int i = 0; i < entry.Positions.Count; i++)
                {
                    entry.Model.GetValue().SetPosition(entry.Positions[i]);
                    // #283: apply per-waypoint facings when the entry carries them (the GUI's group-mode
                    // rotation), same contract as MovementExecutor. Entries without facings keep the
                    // model's resting facing (CLI/AI resolvers).
                    if (entry.Facings != null && i < entry.Facings.Count)
                        entry.Model.GetValue().SetFacing(entry.Facings[i]);
                }
            }
        }
    }
}
