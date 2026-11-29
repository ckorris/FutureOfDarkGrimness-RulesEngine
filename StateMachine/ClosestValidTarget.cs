using System.Collections.Generic;
using System.Linq;
using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.Utilities;

using static FDG.StageResolution.Requests.ChooseRangedAttackRequest;

namespace FDG.Stages
{
    /// <summary>
    /// #478 (OPR 3.6.1, plan D3): THE decision "is this attack's target the closest valid target?" behind
    /// <see cref="Rules.Foundation.IHasShootChargeTarget.IsClosestValidTarget"/>. Rule contexts carry no table state, so
    /// the fact is decided here, where the target is declared, and rides the attack's metadata to the hit / save hooks.
    /// <list type="bullet">
    /// <item><b>Shooting</b> (<see cref="MarkShootingRows"/>): per weapon profile, among the rows
    /// <c>ChooseRangedAttackStage</c> OFFERS as fireable after every gate (in range after range rules, at least one model
    /// with line of sight, not unselectable for any reason - target limit, Limited spent, resolve-first, Quick Shot mark,
    /// Instinctive). The mark is written onto those very rows (<see cref="WeaponTargetStats.IsClosestValidTarget"/>), and
    /// the stage reads the chosen row's mark back when it queues the attack, so the chooser's "closest" and the rule's
    /// fact are one value, never two computations that could drift.</item>
    /// <item><b>Charging</b> (<see cref="IsClosestChargeTarget"/>): among the enemies the unit could legally charge, by
    /// the activation-start snapshot (before the charge move).</item>
    /// </list>
    /// Distances are unit to unit, closest living models, 3D base edge (<see cref="Distance"/>: the measure the hit stages
    /// and the charge snapshot use). Evaluated per unit, not per model.
    /// </summary>
    public static class ClosestValidTarget
    {
        /// <summary>
        /// Ties count as closest: a target within this of the closest distance is "the closest valid target" too. The same
        /// tolerance Instinctive's closest-target gating has always used (which keeps its own 2D measure - see #478 D4).
        /// </summary>
        public const float TieToleranceInches = 0.001f;

        /// <summary>The measure: closest living models, base edge to base edge, vertical included.</summary>
        public static float Distance(IUnit from, IUnit to) =>
            UnitCompareUtilities.MinDistanceBetweenUnits(from, to, out _, out _, includeVertical: true);

        /// <summary>A row the chooser offers as fireable - the same test its own "anything fireable?" gate reads.</summary>
        public static bool IsOffered(WeaponTargetStats stats) =>
            stats.UnselectableReason == null && stats.modelsThatCanShoot.Count > 0;

        /// <summary>
        /// Stamps <see cref="WeaponTargetStats.IsClosestValidTarget"/> on every row of every weapon option: true exactly for
        /// the offered rows of that weapon whose target is within <see cref="TieToleranceInches"/> of the closest offered
        /// one. Run after the gating pipeline, on the list the request carries. A weapon with no offered row marks none.
        /// </summary>
        public static void MarkShootingRows(List<WeaponOption> weaponOptions, IUnit attacker)
        {
            var distanceByTarget = new Dictionary<DataReference, float>();
            float DistanceTo(WeaponTargetStats stats)
            {
                if (!distanceByTarget.TryGetValue(stats.TargetUnit.Reference, out float distance))
                {
                    distance = Distance(attacker, stats.TargetUnit.GetValue());
                    distanceByTarget[stats.TargetUnit.Reference] = distance;
                }
                return distance;
            }

            foreach (WeaponOption option in weaponOptions)
            {
                float closest = float.PositiveInfinity;
                foreach (WeaponTargetStats stats in option.WeaponTargetStats)
                {
                    if (IsOffered(stats)) closest = System.Math.Min(closest, DistanceTo(stats));
                }

                for (int i = 0; i < option.WeaponTargetStats.Count; i++)
                {
                    WeaponTargetStats stats = option.WeaponTargetStats[i];
                    bool isClosest = IsOffered(stats) && DistanceTo(stats) <= closest + TieToleranceInches;
                    if (stats.IsClosestValidTarget != isClosest)
                    {
                        option.WeaponTargetStats[i] = stats with { IsClosestValidTarget = isClosest };
                    }
                }
            }
        }

        /// <summary>
        /// The charge half. <paramref name="defender"/> is the closest valid target when no OTHER enemy the charger could
        /// legally charge stood nearer (by more than <see cref="TieToleranceInches"/>) in the activation-start snapshot.
        /// "Could legally charge", before the move (#478 D2, corrected 0a): in the snapshot (an opponent alive at activation
        /// start, measured from the transport for an embarked charger), still alive and on the table, not an Aircraft
        /// (which can't be charged), and within reach of SOME model of the charger: that model's activation-start distance
        /// to the enemy is at most its own charge budget as it stood when the move was declared
        /// (<see cref="IUnitActionContext.ChargeBudgetAtMove"/> - one-shot movement grants included; the live budget when
        /// the unit has not moved), less the enemy's charge-range debuffs (Melee Shrouding, Darkborn) via
        /// <see cref="MovementRuleQueries.EffectiveChargeDistanceAgainst"/>, plus the 3" melee range a charge must end in.
        /// Line of sight is not asked (a charge does not need it). A defender missing from the snapshot (spawned
        /// mid-activation) is not judged closest (D6). <paramref name="closerEnemyName"/> names the nearest valid enemy that
        /// beat it, for the log.
        /// </summary>
        public static bool IsClosestChargeTarget(IGameContext gameContext, DataBinding<UnitData> chargerBinding,
            IUnit defender, IUnitActionContext activation, out string? closerEnemyName)
        {
            closerEnemyName = null;
            if (!activation.TryGetActivationStartDistanceTo(defender.ID, out float defenderDistance)) return false;

            IUnit charger = chargerBinding.GetValue();
            ChargeBudget? budget = activation.ChargeBudgetAtMove;
            return IsClosestChargeTargetAmong(charger, defender, defenderDistance,
                gameContext.GameDataStore().GetAllValues<UnitData>(),
                enemy => activation.TryGetActivationStartDistanceTo(enemy.ID, out float d) ? d : null,
                (enemy, distance) =>
                {
                    budget ??= ChargeBudget.From(new MovementActionContext(gameContext, chargerBinding), charger);
                    return CouldHaveCharged(charger, enemy, distance, budget, activation, gameContext.RuleEvaluator);
                },
                out closerEnemyName);
        }

        /// <summary>
        /// #480: the charge judgement's core, shared by the engine (above) and the AI's estimates
        /// (<c>ClosestTargetEstimate</c>), so both use ONE definition of "nearer" and "valid": <paramref name="defender"/> is
        /// the closest valid target unless some OTHER unit in <paramref name="units"/> with a distance
        /// (<paramref name="distanceOf"/>, null = not an enemy / not measured) stood nearer by more than
        /// <see cref="TieToleranceInches"/>, is alive and on the table (its tokens - reserve, embarked, off-table - decide),
        /// is not an Aircraft, and <paramref name="couldCharge"/> (the caller's reach test at that distance) says the charger
        /// could have charged it. Cheap tests first; the reach test runs only for a nearer candidate.
        /// </summary>
        public static bool IsClosestChargeTargetAmong(IUnit charger, IUnit defender, float defenderDistance,
            IEnumerable<IUnit> units, System.Func<IUnit, float?> distanceOf, System.Func<IUnit, float, bool> couldCharge,
            out string? closerEnemyName)
        {
            closerEnemyName = null;
            float nearest = float.PositiveInfinity;
            foreach (IUnit enemy in units)
            {
                if (enemy.ID.Equals(defender.ID) || enemy.ID.Equals(charger.ID)) continue;
                if (distanceOf(enemy) is not float distance) continue;
                if (distance >= defenderDistance - TieToleranceInches) continue; // not nearer: a tie keeps the defender closest
                if (enemy.GetIsDead() || !enemy.GetIsOnBattlefield()) continue;
                if (AircraftRules.IsAircraft(enemy)) continue;
                if (!couldCharge(enemy, distance)) continue;

                if (distance < nearest)
                {
                    nearest = distance;
                    closerEnemyName = enemy.Name;
                }
            }
            return closerEnemyName == null;
        }

        /// <summary>
        /// #478 0a: whether some living model of <paramref name="charger"/> could have reached melee range of
        /// <paramref name="enemy"/> from where it stood at activation start, on its own budget. Without per-model
        /// distances (an embarked charger) the unit distance stands for every model.
        /// </summary>
        private static bool CouldHaveCharged(IUnit charger, IUnit enemy, float unitDistance, ChargeBudget budget,
            IUnitActionContext activation, RuleEvaluator evaluator) =>
            CouldReachToCharge(charger, enemy, unitDistance, budget,
                model => activation.TryGetActivationStartModelDistanceTo(enemy.ID, model.ID, out float d) ? d : null,
                evaluator);

        /// <summary>
        /// #480 review: <see cref="CouldHaveCharged"/>'s core, shared with the AI's estimate (<c>ClosestTargetEstimate</c>)
        /// so both ask "could SOME model reach melee range of <paramref name="enemy"/> on its OWN budget" the same way:
        /// each living model's distance (<paramref name="modelDistance"/>, null = not measured) against its own
        /// <see cref="ChargeBudget.For"/> less the enemy's charge-range debuffs, plus the 3" melee range; with no per-model
        /// distance at all (an embarked charger) the unit distance against the largest budget.
        /// </summary>
        public static bool CouldReachToCharge(IUnit charger, IUnit enemy, float unitDistance, ChargeBudget budget,
            System.Func<IModel, float?> modelDistance, RuleEvaluator evaluator)
        {
            Dictionary<float, float>? reachByBudget = null;
            float ReachOn(float modelBudget)
            {
                reachByBudget ??= new Dictionary<float, float>();
                if (!reachByBudget.TryGetValue(modelBudget, out float reach))
                {
                    reach = MovementRuleQueries.EffectiveChargeDistanceAgainst(charger, enemy, modelBudget, evaluator)
                        + GameWideConstants.MELEE_RANGE_INCHES_HORIZONTAL;
                    reachByBudget[modelBudget] = reach;
                }
                return reach;
            }

            bool anyPerModel = false;
            foreach (IModel model in charger.Models)
            {
                if (!model.GetIsAlive()) continue;
                if (modelDistance(model) is not float distance) continue;
                anyPerModel = true;
                if (distance <= ReachOn(budget.For(model.ID))) return true;
            }
            return !anyPerModel && unitDistance <= ReachOn(budget.Max);
        }
    }

    /// <summary>
    /// #478 correction (0a): a unit's charge budget at one instant - the unit scalar and each living model's own (a joined
    /// hero's Fast / Slow; #093), exactly as <see cref="IMovementActionContext"/> computed them. Captured by
    /// <c>MovementStage</c> when a move is declared (<see cref="IUnitActionContext.ChargeBudgetAtMove"/>) because the move
    /// spends one-shot grants when it resolves.
    /// </summary>
    public sealed record ChargeBudget(float Unit, IReadOnlyDictionary<ModelID, float> PerModel)
    {
        /// <summary>A model's own budget, the unit scalar for a model the record does not name.</summary>
        public float For(ModelID model) => PerModel.TryGetValue(model, out float budget) ? budget : Unit;

        /// <summary>The largest budget of any model (or the unit scalar).</summary>
        public float Max => PerModel.Count == 0 ? Unit : System.Math.Max(Unit, PerModel.Values.Max());

        public static ChargeBudget From(IMovementActionContext move, IUnit unit)
        {
            var perModel = new Dictionary<ModelID, float>();
            foreach (IModel model in unit.Models)
            {
                if (!model.GetIsAlive()) continue;
                if (move.TryGetModelMoveBudget(model, out _, out _, out float charge)) perModel[model.ID] = charge;
            }
            return new ChargeBudget(move.MaxChargeDistance, perModel);
        }
    }
}
