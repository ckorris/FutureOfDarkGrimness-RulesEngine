using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Stages;
using FDG.Utilities;

namespace FDG.Ai.Tactician
{
    /// <summary>
    /// Spell pricing for the Tactician (#191 A5) - what a cast is WORTH, before choosing to make
    /// it. Damage spells (<see cref="Effect.DealHits"/>) price through CombatMath's save/wound
    /// mirror; every other effect (buff, debuff, conditional, forced move) prices a crude static
    /// fraction of the target's value - the documented A5 placeholder (plan sec. 8): anticipatory
    /// buff valuation arrives with Phase C's learned evaluator.
    /// <para>
    /// Target eligibility mirrors <see cref="Stages.SpellTargeting"/> (affinity + any-living-model
    /// range, base-to-base 3D + line of sight when required) - reimplemented here because
    /// SpellTargeting needs the IGameContext resolvers do not receive (the same recorded gap as
    /// the planner's bare RuleEvaluator). The mirror only VALUES casts; what is actually picked
    /// always comes from the engine's own option lists, so a divergence can cost value but never
    /// legality.
    /// </para>
    /// <para>
    /// #429 (Core Rules v3.6.0): line of sight is read from each spell's own
    /// <see cref="TargetSelector.RequireLineOfSight"/> (the importer sets it from the spell's "in line of sight"
    /// clause) - there is no caster-level LoS assumption, so a spell without the clause values targets behind
    /// terrain.
    /// </para>
    /// <para>
    /// #442 (#429's casting gaps): the success chance is the engine's own threshold
    /// (<see cref="CastThreshold"/>: the base 4+ less Spell Amplifier's passive bonus, the caster's granted cast
    /// tokens and a relay's bonus, clamped 2-6 - what <c>CastSpellStage</c> puts in the picker), and targets are
    /// reached from every cast origin <see cref="SpellRelay.OriginsFor"/> offers (a Spell Conduit relay measures range
    /// and sight from ITS models, and adds its bonus when the chosen targets need it). Still unpriced: a self-boost
    /// (the bots reply 0) and other casters' assists / hindrance, which are not known at the choice.
    /// </para>
    /// </summary>
    public static class SpellValuation
    {
        /// <summary>
        /// #442: the casting roll <paramref name="caster"/> needs from an origin worth <paramref name="relayBonus"/>
        /// - exactly <c>CastSpellStage</c>'s threshold before any boost or assist: 4+ less the passive cast modifier
        /// (<see cref="CastRollRules.Net"/>, read-only) and the granted cast tokens (peeked, not spent), clamped.
        /// </summary>
        public static int CastThreshold(RuleEvaluator evaluator, IUnit caster, int relayBonus = 0) =>
            DiceUtilities.ClampSuccessRollNeeded(CastSpellStage.CastSuccessThreshold
                - CastRollRules.Net(caster, evaluator, live: false)
                - GrantedRollModifiers.PeekNet(caster, ERollKind.Cast) - relayBonus);

        /// <summary>#442: the chance the cast succeeds at <see cref="CastThreshold"/> - (7 - threshold) / 6.</summary>
        public static float CastSuccessChance(RuleEvaluator evaluator, IUnit caster, int relayBonus = 0) =>
            (7 - CastThreshold(evaluator, caster, relayBonus)) / 6f;

        /// <summary>
        /// The player's army, by the engine's own lookup (first match) so spell enumeration agrees
        /// with ChooseActionStage.GetCanCast.
        /// </summary>
        public static ArmyData? ArmyOf(ITableState tableState, PlayerID player)
        {
            foreach (IArmy army in tableState.Armies.Objects)
            {
                if (army.PlayerID == player && army is ArmyData data) return data;
            }
            return null;
        }

        /// <summary>Finds a spell by the cast stage's picker label, "{Name} ({Threshold})".</summary>
        public static RuntimeSpell? FindByLabel(ArmyData army, string label)
        {
            foreach (RuntimeSpell spell in army.Spells)
            {
                if ($"{spell.Name} ({spell.Threshold})" == label) return spell;
            }
            return null;
        }

        public static RuntimeSpell? FindByName(ArmyData army, string name)
        {
            foreach (RuntimeSpell spell in army.Spells)
            {
                if (spell.Name == name) return spell;
            }
            return null;
        }

        // Team-aware friendliness, mirroring SpellTargeting: teammates count as friendly; with no
        // registered team, only the player itself does.
        public static bool IsFriendlyTo(ITableState tableState, PlayerID player, PlayerID other)
        {
            foreach (ITeam team in tableState.Teams.Objects)
            {
                if (team.IsPlayerOnTeam(player)) return team.IsPlayerOnTeam(other);
            }
            return player == other;
        }

        /// <summary>
        /// Value of the spell landing on one target, in the planner's value-fraction currency
        /// (fraction of the unit killed x UnitValue / 100). Damage into a friendly target prices
        /// NEGATIVE; any non-damage effect prices the static placeholder fraction of the target.
        /// </summary>
        /// <para>#491: with a <paramref name="tableState"/> a one-shot attack buff and a target mark are scaled by
        /// whether they will be USED (<see cref="UseThisRoundFactor"/>); without one (callers that only hold the
        /// two units) the flat placeholder stands. #500: a one-shot attack-side rule that can be used is then
        /// priced by the damage it adds (on a friend) or prevents (on a foe) - see
        /// <see cref="TryMeasureOneShotAttackEffect"/> - never below the unused-effect floor.</para>
        public static float TargetValue(RuleEvaluator evaluator, DataBinding<UnitData> caster,
            RuntimeSpell spell, DataBinding<UnitData> target, bool targetIsFriendlyToCaster,
            ITableState? tableState = null)
        {
            UnitData unit = target.GetValue();
            if (spell.Effect is Effect.DealHits)
            {
                AttackEstimate estimate = CombatMath.EstimateSpellDamage(evaluator, caster, target, spell);
                float fraction = Math.Min(1f, estimate.ExpectedWounds / Math.Max(1f, unit.RemainingWounds));
                float value = fraction * TacticalAnalysis.UnitValue(unit) / 100f;
                return targetIsFriendlyToCaster ? -value : value;
            }
            // #477: a spell whose only consequence is moving the target (Deep Hypnosis, Seductive Invocation:
            // "Morale Test; if failed you may move it") does nothing to a unit that may not be moved (OPR 3.6.1
            // Immobile) - the engine refuses the move - so it is worth nothing there, not the static placeholder.
            if (OnlyMovesTheTarget(spell.Effect)
                && !Rules.Dispatch.CapabilityRuleQueries.CanBeMoved(unit, evaluator))
                return 0f;
            float placeholder = TacticianWeights.CastEffectStaticFraction * TacticalAnalysis.UnitValue(unit) / 100f;
            if (tableState == null) return placeholder;
            float floor = placeholder * TacticianWeights.CastNoUseThisRoundFraction;
            float used = UseThisRoundFactor(evaluator, tableState, caster, spell, target, targetIsFriendlyToCaster);
            if (used <= TacticianWeights.CastNoUseThisRoundFraction) return floor;
            // #500: a one-shot attack buff / debuff is worth the damage it adds / prevents, not a share of its bearer.
            return TryMeasureOneShotAttackEffect(evaluator, tableState, caster, spell, target,
                    targetIsFriendlyToCaster, out float measured)
                ? Math.Max(measured, floor)
                : placeholder * used;
        }

        // --- #500: what a one-shot attack rule is worth ------------------------------------------------
        // The flat placeholder priced "+4\" range once" on a 475-point unit at 20% of that unit - several
        // times what any damage spell in the same list could earn - so over 8 recorded High Elf games the
        // bot cast 69 buffs / debuffs and 7 damage spells. A "next time" rule its bearer uses by attacking
        // changes exactly one attack, and CombatMath can price that attack with and without the rule; the
        // difference, in the same currency a damage spell earns (share of the victim removed x its value),
        // is what the cast is worth.

        /// <summary>
        /// #500: the value of a one-shot ("next time") attack-side rule landing on <paramref name="target"/>, measured
        /// instead of assumed. On a friendly unit: the most extra damage the rule adds to an attack that unit can
        /// still make this round. On an enemy: the most damage the rule takes OFF an attack that enemy can still
        /// make this round into one of ours. False when the effect is not of that shape (a defensive, morale or
        /// movement grant, a lasting rule, a rule the evaluator cannot look up) - those keep the flat placeholder.
        /// </summary>
        public static bool TryMeasureOneShotAttackEffect(RuleEvaluator evaluator, ITableState tableState,
            DataBinding<UnitData> caster, RuntimeSpell spell, DataBinding<UnitData> target,
            bool targetIsFriendlyToCaster, out float value)
        {
            value = 0f;
            if (spell.Effect is not Effect.AddRule { Scope: ELifetime.NextTrigger } grant
                || !TryGetAttackSideRule(evaluator, grant.RuleName, out ResolvedRule rule))
                return false;

            PlayerID bearer = target.GetValue().PlayerID;
            foreach (DataBinding<UnitData> victim in LivingOnTable(tableState))
            {
                UnitData victimUnit = victim.GetValue();
                if (IsFriendlyTo(tableState, bearer, victimUnit.PlayerID)) continue;
                EAttackReach reach = AttackReach(evaluator, tableState, caster, target, victim);
                if (reach == EAttackReach.None) continue;
                float remaining = Math.Max(1f, victimUnit.RemainingWounds);
                float with = Math.Min(1f, ExpectedAttackWounds(evaluator, target, victim, reach, rule) / remaining);
                float without = Math.Min(1f, ExpectedAttackWounds(evaluator, target, victim, reach, null) / remaining);
                float gain = (targetIsFriendlyToCaster ? with - without : without - with)
                    * TacticalAnalysis.UnitValue(victimUnit) / 100f;
                value = Math.Max(value, gain);
            }
            return true;
        }

        // --- #491: will the effect be used? -----------------------------------------------------------
        // "Next time" grants and marks do not expire - they wait for their trigger - but spell tokens
        // carry over too, so a cast nobody can use this round is at best an early payment and at worst
        // (the bearer dies first, a better target shows up) a wasted one. Chris's 3k game: Enhanced Primal
        // on a melee unit with no charge in reach, and Bane marked on an Aircraft the one shooter in
        // range needed 5+ to hit.

        /// <summary>
        /// The share of the flat placeholder a non-damage effect keeps on this target. A one-shot ATTACK
        /// buff on a friendly unit keeps it all when that unit can make an attack this round that the granted
        /// rule improves, and <see cref="TacticianWeights.CastNoUseThisRoundFraction"/> otherwise. A mark on an enemy scales
        /// with the best attack any friendly unit can still make into it this round (the first friendly
        /// attack claims the mark): the full placeholder at
        /// <see cref="TacticianWeights.CastMarkFullValueKillFraction"/> of the target expected removed,
        /// proportionally less below that, down to the same floor. Everything else: 1.
        /// </summary>
        public static float UseThisRoundFactor(RuleEvaluator evaluator, ITableState tableState,
            DataBinding<UnitData> caster, RuntimeSpell spell, DataBinding<UnitData> target,
            bool targetIsFriendlyToCaster)
        {
            float floor = TacticianWeights.CastNoUseThisRoundFraction;
            switch (spell.Effect)
            {
                case Effect.AddRule { Scope: ELifetime.NextTrigger } grant
                    when targetIsFriendlyToCaster && TryGetAttackSideRule(evaluator, grant.RuleName, out ResolvedRule rule):
                {
                    foreach (DataBinding<UnitData> enemy in LivingOnTable(tableState))
                    {
                        if (IsFriendlyTo(tableState, target.GetValue().PlayerID, enemy.GetValue().PlayerID)) continue;
                        EAttackReach reach = AttackReach(evaluator, tableState, caster, target, enemy);
                        if (reach != EAttackReach.None && ImprovesAttack(evaluator, target, enemy, reach, rule))
                            return 1f;
                    }
                    return floor;
                }
                case Effect.MarkTarget when !targetIsFriendlyToCaster:
                {
                    UnitData marked = target.GetValue();
                    PlayerID us = caster.GetValue().PlayerID;
                    float best = 0f;
                    foreach (DataBinding<UnitData> friend in LivingOnTable(tableState))
                    {
                        if (!IsFriendlyTo(tableState, us, friend.GetValue().PlayerID)) continue;
                        EAttackReach reach = AttackReach(evaluator, tableState, caster, friend, target);
                        if (reach == EAttackReach.None) continue;
                        float wounds = ExpectedAttackWounds(evaluator, friend, target, reach, null);
                        best = Math.Max(best, Math.Min(1f, wounds / Math.Max(1f, marked.RemainingWounds)));
                    }
                    return Math.Clamp(best / TacticianWeights.CastMarkFullValueKillFraction, floor, 1f);
                }
                default:
                    return 1f;
            }
        }

        [Flags]
        private enum EAttackReach { None = 0, Shoot = 1, Charge = 2 }

        // How <paramref name="attacker"/> could still attack <paramref name="enemy"/> this round: a ranged weapon
        // that reaches after an Advance, a charge that reaches (never onto an Aircraft, #488). A unit that has
        // already activated attacks no more this round - except the caster, whose activation this is. Line of
        // sight is not asked: where the unit ends its move is not known yet.
        private static EAttackReach AttackReach(RuleEvaluator evaluator, ITableState tableState,
            DataBinding<UnitData> caster, DataBinding<UnitData> attacker, DataBinding<UnitData> enemy)
        {
            UnitData unit = attacker.GetValue();
            UnitData foe = enemy.GetValue();
            if (unit.Tokens.HasToken(TokenType.ActivatedThisRound) && !attacker.Reference.Equals(caster.Reference))
                return EAttackReach.None;

            IReadOnlyList<ITerrain> terrain = TacticalAnalysis.TerrainOf(tableState);
            float distance = UnitCompareUtilities.MinDistanceBetweenUnits(unit, foe, out _, out _,
                includeVertical: true);
            EAttackReach reach = EAttackReach.None;
            float range = TacticalAnalysis.MaxWeaponRange(unit, foe, evaluator);
            if (range > 0f && range + TacticalAnalysis.AdvanceDistance(unit, evaluator, terrain) >= distance)
                reach |= EAttackReach.Shoot;
            if (ChargeContactRules.CanFightInMelee(unit) && TacticalAnalysis.MayCharge(unit, evaluator)
                && !AircraftRules.IsAircraft(foe)
                && TacticalAnalysis.ChargeDistanceAgainst(unit, foe, evaluator, terrain) >= distance)
                reach |= EAttackReach.Charge;
            return reach;
        }

        // The better of the attacks <paramref name="reach"/> allows, in expected wounds - priced as if the
        // attacker also had <paramref name="withRule"/> when one is given (CombatMath's hypothetical carrier).
        private static float ExpectedAttackWounds(RuleEvaluator evaluator, DataBinding<UnitData> attacker,
            DataBinding<UnitData> enemy, EAttackReach reach, ResolvedRule? withRule)
        {
            UnitData unit = attacker.GetValue();
            UnitData foe = enemy.GetValue();
            float distance = UnitCompareUtilities.MinDistanceBetweenUnits(unit, foe, out _, out _,
                includeVertical: true);
            float wounds = 0f;
            if (reach.HasFlag(EAttackReach.Shoot))
            {
                float range = TacticalAnalysis.MaxWeaponRange(unit, foe, evaluator);
                wounds = CombatMath.EstimateShooting(evaluator, attacker, enemy, new AttackContext(
                    Math.Max(1f, Math.Min(distance, range)), AttackerMoved: distance > range), withRule).ExpectedWounds;
            }
            if (reach.HasFlag(EAttackReach.Charge))
            {
                wounds = Math.Max(wounds, CombatMath.EstimateMelee(evaluator, attacker, enemy,
                    chargeOriginInches: distance, hypotheticalAttackerRule: withRule).AttackerAttack.ExpectedWounds);
            }
            return wounds;
        }

        // Whether the granted rule would add anything to an attack the unit can make into this enemy: a
        // charge-only rule (Furious) does nothing for a unit that can only shoot, a shooting rule nothing
        // for one that can only charge. Shots and the charge are asked separately - the rule need only help one.
        private static bool ImprovesAttack(RuleEvaluator evaluator, DataBinding<UnitData> attacker,
            DataBinding<UnitData> enemy, EAttackReach reach, ResolvedRule rule)
        {
            const float epsilon = 1e-4f;
            foreach (EAttackReach kind in new[] { EAttackReach.Shoot, EAttackReach.Charge })
            {
                if (!reach.HasFlag(kind)) continue;
                if (ExpectedAttackWounds(evaluator, attacker, enemy, kind, rule)
                    > ExpectedAttackWounds(evaluator, attacker, enemy, kind, null) + epsilon)
                    return true;
            }
            return false;
        }

        // A rule its bearer uses by ATTACKING: some passive entry sits in the attacker's seat on a shooting
        // or melee hook (Furious, Enhanced Primal, a +1-to-hit). Defensive grants (the bearer is the one
        // attacked), movement grants and anything the evaluator cannot look up are not - they keep the flat
        // placeholder.
        private static bool TryGetAttackSideRule(RuleEvaluator evaluator, string ruleName, out ResolvedRule rule)
        {
            rule = null!;
            if (evaluator.RuleResolver == null || !evaluator.RuleResolver.TryResolve(ruleName, out rule))
                return false;
            foreach (HookEntry entry in rule.Definition.Passive)
            {
                if (entry.Seat != ERuleSeat.Actor) continue;
                string hook = entry.HookID.ToString();
                if (hook.StartsWith("Shooting_", StringComparison.Ordinal)
                    || hook.StartsWith("Melee_", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static IEnumerable<DataBinding<UnitData>> LivingOnTable(ITableState tableState)
        {
            foreach (IArmy army in tableState.Armies.Objects)
            {
                if (army is not ArmyData data) continue;
                foreach (DataBinding<UnitData> unit in data.UnitBindings)
                {
                    UnitData value = unit.GetValue();
                    if (value.GetIsAlive() && value.GetIsOnBattlefield()) yield return unit;
                }
            }
        }

        // #477: the forced-move spell shape - a bare triggered move, or one behind a Morale Test.
        private static bool OnlyMovesTheTarget(Effect effect) => effect switch
        {
            Effect.TriggeredMove => true,
            Effect.MoraleTestThen { OnFailure: Effect.TriggeredMove } => true,
            _ => false,
        };

        /// <summary>
        /// Expected value of the spell's effect if the cast succeeds: the best-first eligible
        /// targets' summed value, up to MaxCount, never adding a losing target beyond MinCount.
        /// 0 when the spell has no eligible target at all.
        /// </summary>
        public static float GrossCastValue(RuleEvaluator evaluator, ITableState tableState,
            DataBinding<UnitData> caster, RuntimeSpell spell, bool seeThroughFriendlyUnits)
            => Gross(evaluator, tableState, caster, spell, seeThroughFriendlyUnits).Value;

        /// <summary>
        /// Net expected value of ATTEMPTING the spell now: success chance x effect value, minus
        /// the tokens the attempt burns win or lose. #442: the chance is the engine's own
        /// (<see cref="CastSuccessChance"/>), from the best-bonus origin that reaches every target the value counts.
        /// </summary>
        public static float NetCastValue(RuleEvaluator evaluator, ITableState tableState,
            DataBinding<UnitData> caster, RuntimeSpell spell, bool seeThroughFriendlyUnits)
        {
            (float gross, int relayBonus) = Gross(evaluator, tableState, caster, spell, seeThroughFriendlyUnits);
            return CastSuccessChance(evaluator, caster.GetValue(), relayBonus) * gross
                - spell.Threshold * TacticianWeights.CastTokenValue;
        }

        // The best-first targets' summed value (see GrossCastValue) and the largest relay bonus among the origins
        // that reach ALL of them - CastSpellStage narrows the viable origins to the ones covering every pick.
        private static (float Value, int RelayBonus) Gross(RuleEvaluator evaluator, ITableState tableState,
            DataBinding<UnitData> caster, RuntimeSpell spell, bool seeThroughFriendlyUnits)
        {
            IReadOnlyList<SpellRelay.CastOrigin> origins = SpellRelay.OriginsFor(tableState, evaluator,
                caster.GetValue());
            List<(DataBinding<UnitData> Unit, float Value, ulong Origins)> ranked =
                Rank(evaluator, tableState, caster, spell, seeThroughFriendlyUnits, origins);
            if (ranked.Count < Math.Max(1, spell.Target.MinCount)) return (0f, 0);

            float total = 0f;
            ulong covering = ulong.MaxValue;
            for (int i = 0; i < ranked.Count && i < spell.Target.MaxCount; i++)
            {
                if (ranked[i].Value <= 0f && i >= spell.Target.MinCount) break;
                total += ranked[i].Value;
                covering &= ranked[i].Origins;
            }

            int bonus = 0;
            for (int o = 0; o < origins.Count && o < 64; o++)
                if ((covering & (1UL << o)) != 0) bonus = Math.Max(bonus, origins[o].RollBonus);
            return (total, bonus);
        }

        /// <summary>Eligible targets with their values, best first. #442: eligible from any cast origin (relays).</summary>
        public static List<(DataBinding<UnitData> Unit, float Value)> RankEligibleTargets(
            RuleEvaluator evaluator, ITableState tableState, DataBinding<UnitData> caster,
            RuntimeSpell spell, bool seeThroughFriendlyUnits)
            => Rank(evaluator, tableState, caster, spell, seeThroughFriendlyUnits,
                    SpellRelay.OriginsFor(tableState, evaluator, caster.GetValue()))
                .Select(r => (r.Unit, r.Value)).ToList();

        // Each eligible target with its value and the bit set of origins (by index in `origins`) that reach it.
        private static List<(DataBinding<UnitData> Unit, float Value, ulong Origins)> Rank(
            RuleEvaluator evaluator, ITableState tableState, DataBinding<UnitData> caster,
            RuntimeSpell spell, bool seeThroughFriendlyUnits, IReadOnlyList<SpellRelay.CastOrigin> origins)
        {
            PlayerID casterPlayer = caster.GetValue().PlayerID;
            var ranked = new List<(DataBinding<UnitData> Unit, float Value, ulong Origins)>();
            foreach (IArmy army in tableState.Armies.Objects)
            {
                if (army is not ArmyData data) continue;
                foreach (DataBinding<UnitData> unit in data.UnitBindings)
                {
                    UnitData candidate = unit.GetValue();
                    if (!candidate.GetIsAlive() || !candidate.GetIsOnBattlefield()) continue;
                    bool friendly = IsFriendlyTo(tableState, casterPlayer, candidate.PlayerID);
                    if (!MatchesAffinity(spell.Target.TargetAffinity, caster, unit, friendly)) continue;
                    ulong reach = 0;
                    for (int o = 0; o < origins.Count && o < 64; o++)
                        if (WithinRangeAndSight(tableState, origins[o].Unit, unit, spell.Target, seeThroughFriendlyUnits))
                            reach |= 1UL << o;
                    if (reach == 0) continue;
                    ranked.Add((unit, TargetValue(evaluator, caster, spell, unit, friendly, tableState), reach));
                }
            }
            ranked.Sort((a, b) => b.Value.CompareTo(a.Value));
            return ranked;
        }

        private static bool MatchesAffinity(ETargetAffinity affinity, DataBinding<UnitData> caster,
            DataBinding<UnitData> candidate, bool friendly)
        {
            bool self = candidate.Reference.Equals(caster.Reference);
            return affinity switch
            {
                ETargetAffinity.Self => self,
                ETargetAffinity.Friend => friendly,
                ETargetAffinity.Foe => !friendly,
                ETargetAffinity.Any => true,
                _ => false,
            };
        }

        // SpellTargeting.WithinRangeAndSight's test, verbatim: some living ORIGIN model (the caster's own, or a
        // Spell Conduit relay's - #442) within range (base-to-base, 3D) of some living target model, with line of
        // sight when required; the origin's own models are the ones that cannot block.
        internal static bool WithinRangeAndSight(ITableState tableState, IUnit origin,
            DataBinding<UnitData> target, TargetSelector selector, bool seeThroughFriendlyUnits)
        {
            List<ITerrain> terrain = tableState.Terrain.Objects.ToList();
            IReadOnlyList<ITerrain> blockers = selector.RequireLineOfSight
                ? terrain.Concat(LineOfSightUtilities.BuildModelBlockers(tableState, origin, (IUnit)target.GetValue(),
                    seeThroughFriendlyUnits)).ToList()
                : terrain;

            foreach (IModel cm in origin.Models)
            {
                if (!cm.GetIsAlive()) continue;
                Position casterPos = cm.Position;
                foreach (DataBinding<ModelData> targetModel in target.GetValue().ModelBindings
                    .Where(m => m.GetValue().GetIsAlive()))
                {
                    ModelData tm = targetModel.GetValue();
                    Position targetPos = tm.PositionBinding.GetValue();
                    float distance = DistanceUtilities.GetBaseToBaseDistanceInches_3D(
                        casterPos, targetPos, cm.BaseShape, cm.Facing, tm.BaseShape, tm.Facing);
                    if (distance > selector.RangeInches) continue;
                    if (!selector.RequireLineOfSight) return true;
                    if (LineOfSightUtilities.HasLineOfSight(casterPos, targetPos, blockers)) return true;
                }
            }
            return false;
        }
    }
}
