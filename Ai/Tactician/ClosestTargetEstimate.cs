using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Stages;
using FDG.Utilities;

namespace FDG.Ai.Tactician
{
    /// <summary>
    /// #480 (OPR 3.6.1 "shoots/charges the closest valid target"): the estimators' answer to "would this attack be at the
    /// attacker's closest valid target?" - the input <see cref="AttackContext.IsClosestTarget"/> /
    /// <see cref="CombatMath.EstimateMelee"/>'s <c>chargeIsClosestTarget</c> - from positions, for boards that have not
    /// happened yet (a candidate endpoint, a deployment spot, a unit about to activate). The live stages decide the fact
    /// themselves (<see cref="ClosestValidTarget"/>); this mirrors them with the SAME measure, tie tolerance and charge
    /// core, and approximates only what needs the stage's request:
    /// <list type="bullet">
    /// <item><b>Shooting</b> - per weapon profile, the targets some living carrier could hit (range after range rules
    /// and a sight line per model: <see cref="ShotEligibility.CanHitAny(Position, IBaseShape, Float2, IReadOnlyList{IModel}, IReadOnlyList{ITerrain}, float)"/>,
    /// the chooser's own per-model test); the closest of them is that weapon's closest valid target. An estimate prices
    /// the whole unit's volley at one target with ONE flag, so a target counts as closest only when EVERY weapon able to
    /// fire at it judges it closest (conservative: a mixed-range unit's bonus is never over-assumed). Not modelled - the
    /// chooser's action gates (split-fire limit, spent Limited, resolve-first, Quick Shot marks, Instinctive), which
    /// only remove targets, and the sight-blocking of OTHER enemy units' bases (the caller's blocker list decides).</item>
    /// <item><b>Charging</b> - <see cref="ClosestValidTarget.IsClosestChargeTargetAmong"/> itself, with the caller's
    /// distances, and the engine's own per-model reach test (<see cref="ClosestValidTarget.CouldReachToCharge"/>): each
    /// living model's distance to the enemy against that model's own charge budget (a joined Fast hero) less the enemy's
    /// charge-range debuffs, plus the 3" melee range (#480 review: first built as the unit's minimum distance against
    /// the largest per-model budget, which over-counted reach).</item>
    /// </list>
    /// The disagreement with the stage's own marks is measured by <c>ClosestTargetEstimateParityTests</c>.
    /// </summary>
    public static class ClosestTargetEstimate
    {
        /// <summary>
        /// Whether any rule of <paramref name="unit"/> reads the fact (<see cref="ConditionReadership.ClosestTargetReaders"/>,
        /// what applies now). When none does the flag cannot change an estimate, so callers skip the work and pass false -
        /// which also keeps the Tactician's shot memo from splitting entries on an input nothing reads.
        /// </summary>
        public static bool Reads(IUnit unit, RuleEvaluator evaluator) =>
            ConditionReadership.ClosestTargetReaders(unit, evaluator.RuleResolver, melee: null).Count > 0;

        /// <summary>
        /// The enemy units that would be <paramref name="attacker"/>'s closest valid target for a shot, with the attacker's
        /// models shifted by (<paramref name="dx"/>, <paramref name="dz"/>) (the planner's rigid-formation endpoint; 0, 0 =
        /// where they stand). <paramref name="blockersFor"/> gives the sight blockers against one enemy (null: the table's
        /// terrain plus every other unit's bases, the stage's own list from where the units stand now). <paramref name="rangeOf"/>
        /// lets a caller memoise <see cref="RangeRuleQueries.EffectiveRange"/> per (profile, enemy).
        /// </summary>
        public static HashSet<UnitID> ClosestShootingTargets(ITableState table, RuleEvaluator evaluator, IUnit attacker,
            bool attackerMoved, float dx = 0f, float dz = 0f, System.Func<IUnit, IReadOnlyList<ITerrain>?>? blockersFor = null,
            bool seeThroughFriendlyUnits = false, System.Func<Weapon, IUnit, float>? rangeOf = null)
        {
            var result = new HashSet<UnitID>();
            List<IUnit> enemies = Enemies(table, attacker.PlayerID);
            if (enemies.Count == 0) return result;

            // Distinct ranged profiles and their living carriers.
            var profiles = new Dictionary<string, (Weapon Weapon, List<IModel> Carriers)>();
            foreach (IModel model in attacker.Models)
            {
                if (!model.GetIsAlive()) continue;
                foreach (Weapon weapon in model.Weapons)
                {
                    if (weapon.RangeInches <= 0f) continue;
                    string key = WeaponProfileKey.For(weapon);
                    if (!profiles.TryGetValue(key, out var entry)) profiles[key] = entry = (weapon, new List<IModel>());
                    if (!entry.Carriers.Contains(model)) entry.Carriers.Add(model);
                }
            }
            if (profiles.Count == 0) return result;

            var distance = new Dictionary<UnitID, float>();
            foreach (IUnit enemy in enemies) distance[enemy.ID] = ShiftedDistance(attacker, enemy, dx, dz);

            var firesAt = new Dictionary<UnitID, int>();
            var closestFor = new Dictionary<UnitID, int>();
            var blockerMemo = new Dictionary<UnitID, IReadOnlyList<ITerrain>>();
            IReadOnlyList<ITerrain> Blockers(IUnit enemy)
            {
                if (!blockerMemo.TryGetValue(enemy.ID, out IReadOnlyList<ITerrain>? list))
                {
                    list = blockersFor?.Invoke(enemy)
                        ?? ShotEligibility.BuildBlockers(table, attacker, enemy, seeThroughFriendlyUnits);
                    blockerMemo[enemy.ID] = list;
                }
                return list;
            }

            foreach ((Weapon weapon, List<IModel> carriers) in profiles.Values)
            {
                bool ignoresSight = SightRuleQueries.IgnoresTerrain(attacker, weapon, evaluator, attackerMoved);
                var valid = new List<IUnit>();
                foreach (IUnit enemy in enemies)
                {
                    float range = rangeOf?.Invoke(weapon, enemy)
                        ?? RangeRuleQueries.EffectiveRange(attacker, weapon, enemy, evaluator);
                    if (range <= 0f || distance[enemy.ID] > range) continue; // no carrier can be in range
                    IReadOnlyList<ITerrain>? blockers = ignoresSight ? null : Blockers(enemy);
                    foreach (IModel carrier in carriers)
                    {
                        if (!ShotEligibility.CanHitAny(Shifted(carrier.Position, dx, dz), carrier.BaseShape,
                                carrier.Facing, enemy.Models, blockers, range)) continue;
                        valid.Add(enemy);
                        break;
                    }
                }
                if (valid.Count == 0) continue;
                float closest = valid.Min(enemy => distance[enemy.ID]);
                foreach (IUnit enemy in valid)
                {
                    firesAt[enemy.ID] = firesAt.GetValueOrDefault(enemy.ID) + 1;
                    if (distance[enemy.ID] <= closest + ClosestValidTarget.TieToleranceInches)
                        closestFor[enemy.ID] = closestFor.GetValueOrDefault(enemy.ID) + 1;
                }
            }

            foreach ((UnitID enemy, int weapons) in firesAt)
            {
                if (closestFor.GetValueOrDefault(enemy) == weapons) result.Add(enemy);
            }
            return result;
        }

        /// <summary>
        /// Whether <paramref name="target"/> would be <paramref name="charger"/>'s closest valid target for a charge launched
        /// from where both stand now (the activation-start geometry the engine judges from) - the engine's charge core and
        /// its per-model reach test with these distances. <paramref name="startDistance"/> overrides the measured distance
        /// per unit and <paramref name="modelStartDistance"/> per (enemy, own model) (the planner's activation-start
        /// snapshot, kept across an activation-start free move); null measures now (per model with the engine's measure,
        /// none for an embarked charger, whose transport's distance stands for every model, as in the engine).
        /// </summary>
        public static bool IsClosestChargeTarget(ITableState table, RuleEvaluator evaluator, IUnit charger, IUnit target,
            System.Func<IUnit, float?>? startDistance = null, IReadOnlyList<ITerrain>? terrain = null,
            System.Func<IUnit, IModel, float?>? modelStartDistance = null)
        {
            float? Measure(IUnit unit) => startDistance?.Invoke(unit)
                ?? (TacticalAnalysis.AreAllied(table, charger.PlayerID, unit.PlayerID) || !unit.GetIsOnBattlefield()
                    ? null
                    : TacticalAnalysis.ChargeOriginDistance(table, charger, unit));
            if (Measure(target) is not float targetDistance) return false;

            modelStartDistance ??= ModelDistanceNow(charger);
            ChargeBudget? budget = null;
            return ClosestValidTarget.IsClosestChargeTargetAmong(charger, target, targetDistance, table.Units.Objects,
                Measure,
                (enemy, distance) => ClosestValidTarget.CouldReachToCharge(charger, enemy, distance,
                    budget ??= ChargeBudgetOf(charger, evaluator, terrain), model => modelStartDistance(enemy, model),
                    evaluator),
                out _);
        }

        /// <summary>
        /// Each own model's distance to an enemy now - the engine's per-model snapshot measure
        /// (<see cref="UnitCompareUtilities.MinDistanceFromModelToUnit"/>, 3D) - or none for an embarked unit.
        /// </summary>
        public static System.Func<IUnit, IModel, float?> ModelDistanceNow(IUnit charger) =>
            TransportUtilities.GetTransportId(charger) != null
                ? (_, _) => null
                : (enemy, model) => UnitCompareUtilities.MinDistanceFromModelToUnit(model, enemy, includeVertical: true);

        /// <summary>The unit's charge budget as the AI computes it - the unit scalar and each living model's own (#093),
        /// the engine's <see cref="ChargeBudget"/> shape.</summary>
        public static ChargeBudget ChargeBudgetOf(IUnit unit, RuleEvaluator evaluator,
            IReadOnlyList<ITerrain>? terrain = null)
        {
            var perModel = new Dictionary<ModelID, float>();
            foreach (var (model, budget) in MovementRuleQueries.PerModelMoveBudgets(unit, evaluator, terrain))
                perModel[model] = budget.Charge;
            return new ChargeBudget(TacticalAnalysis.ChargeBudget(unit, evaluator, terrain), perModel);
        }

        /// <summary>
        /// Whether <paramref name="target"/> (standing at its own centroid moved to <paramref name="targetCentroid"/>) is
        /// <paramref name="attacker"/>'s nearest candidate among the target's own side - "would that enemy pick US as its
        /// closest valid target?", the planner's incoming-fire question. Edge gaps from centroids (each unit's spread taken
        /// off, as the planner's other forecasts do); a friendly counts as nearer only when it stands within
        /// <paramref name="reachInches"/> of the attacker and on the table. A forecast, not a ruling: ties and doubt go to
        /// "we are the closest", the pessimistic side for the unit being priced.
        /// </summary>
        public static bool IsNearestOfItsSide(ITableState table, IUnit attacker, IUnit target, Position targetCentroid,
            float reachInches)
        {
            Position from = CentroidOf(attacker);
            float spreadAttacker = TacticalAnalysis.Spread(attacker);
            float ours = Gap(from, targetCentroid, spreadAttacker, TacticalAnalysis.Spread(target));
            foreach (IUnit other in table.Units.Objects)
            {
                if (other.ID.Equals(target.ID) || !TacticalAnalysis.AreAllied(table, other.PlayerID, target.PlayerID)) continue;
                if (other.GetIsDead() || !other.GetIsOnBattlefield()) continue;
                float gap = Gap(from, CentroidOf(other), spreadAttacker, TacticalAnalysis.Spread(other));
                if (gap > reachInches) continue;
                if (gap < ours - 0.5f) return false; // clearly nearer than us
            }
            return true;
        }

        private static Position CentroidOf(IUnit unit)
        {
            float x = 0f, z = 0f;
            int n = 0;
            foreach (IModel model in unit.Models)
            {
                if (!model.GetIsAlive()) continue;
                x += model.Position.x;
                z += model.Position.z;
                n++;
            }
            return n == 0 ? new Position(0f, 0f) : new Position(x / n, z / n);
        }

        private static float Gap(Position a, Position b, float spreadA, float spreadB)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return System.Math.Max(0f, System.MathF.Sqrt(dx * dx + dz * dz) - spreadA - spreadB);
        }

        private static List<IUnit> Enemies(ITableState table, PlayerID us)
        {
            var enemies = new List<IUnit>();
            foreach (IUnit unit in table.Units.Objects)
            {
                if (TacticalAnalysis.AreAllied(table, us, unit.PlayerID)) continue;
                if (unit.GetIsDead() || !unit.GetIsOnBattlefield()) continue;
                enemies.Add(unit);
            }
            return enemies;
        }

        private static Position Shifted(Position p, float dx, float dz) =>
            dx == 0f && dz == 0f ? p : new Position(p.x + dx, p.y, p.z + dz);

        // ClosestValidTarget.Distance (closest living models, 3D base edge) with the attacker's models shifted.
        private static float ShiftedDistance(IUnit attacker, IUnit enemy, float dx, float dz)
        {
            if (dx == 0f && dz == 0f) return ClosestValidTarget.Distance(attacker, enemy);
            float best = float.PositiveInfinity;
            foreach (IModel a in attacker.Models)
            {
                if (!a.GetIsAlive()) continue;
                Position from = Shifted(a.Position, dx, dz);
                foreach (IModel b in enemy.Models)
                {
                    if (!b.GetIsAlive()) continue;
                    float d = DistanceUtilities.GetBaseToBaseDistanceInches_3D(from, b.Position, a.BaseShape, a.Facing,
                        b.BaseShape, b.Facing);
                    if (d < best) best = d;
                }
            }
            return best;
        }
    }
}
