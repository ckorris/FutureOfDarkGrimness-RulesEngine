using System;
using System.Collections.Generic;
using System.Linq;
using FDG.Data;
using FDG.GameModel;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Dispatch.Contexts;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using FDG.SaveLoad;
using FDG.Stages;
using FDG.Utilities;

namespace FDG.Calculator
{
    /// <summary>
    /// #397: works out what happens when one unit attacks another, by BUILDING A REAL GAME WORLD and
    /// running the REAL combat stages in it - never by mirroring their arithmetic.
    ///
    /// <para>
    /// The project's standing rule is that a preview and the resolution it previews share one
    /// implementation (#325), because a second copy of the maths is a second thing to keep honest and
    /// it always loses. This takes that to its conclusion: a throwaway <c>GameDataStore</c>, both
    /// armies built through <see cref="GameBootstrap.CreateArmy"/> (so hero joins, combined units and
    /// rule attachment are the real ones), the models placed at the requested distance, and then
    /// <c>BuildTargetList -> DetermineHitRoll -> RollToHit -> DetermineSaveRollsNeeded -> RollToSave ->
    /// AssignWounds -> ApplyWounds</c> per weapon batch. Under the
    /// <see cref="ProbabilisticDiceRoller"/> every roll is its own expected value, so one pass through
    /// the real stages IS the forecast. Every special rule in the corpus - core, book-embedded, or
    /// authored tomorrow - prices itself for free, and there is nothing to drift.
    /// </para>
    ///
    /// <para>
    /// Wounds are APPLIED between batches, so a unit's second weapon fires into the casualties its
    /// first one caused and cannot over-kill a dead target. What the sandbox cannot know is listed in
    /// <see cref="CombatReport.Notes"/> rather than quietly assumed away: no terrain, clear line of
    /// sight, and no spendable markers or one-shot granted buffs (an empty world has none).
    /// </para>
    /// </summary>
    public static class CombatCalculator
    {
        /// <summary>
        /// Fixed so the same inputs always give the same report. Only decisive rolls consume it - the
        /// probabilistic roller's ordinary <c>Roll</c> never touches randomness.
        /// </summary>
        internal const int SandboxSeed = 3970397;

        private static readonly PlayerID AttackerID = new PlayerID(new Guid("39700000-0000-0000-0000-0000000000a0"));
        private static readonly PlayerID DefenderID = new PlayerID(new Guid("39700000-0000-0000-0000-0000000000d0"));

        // Well inside a notional table and far from the (0,0) sentinel that GetIsOnBattlefield and
        // ShotEligibility both read as "not placed yet".
        private const float OriginX = 24f;
        private const float LaneZ = 24f;

        // A separation comfortably past any base, used once to measure what the bases themselves span.
        private const float ProbeSeparation = 40f;

        /// <inheritdoc cref="RunAsync"/>
        public static CombatReport Run(ArmyListFile attackerArmy, ArmyListFile defenderArmy,
            CombatSituation situation)
            => RunAsync(attackerArmy, defenderArmy, situation).GetAwaiter().GetResult();

        /// <summary>
        /// Simulates the first army's single unit attacking the second's, under <paramref name="situation"/>.
        /// Each army is expected to hold the one unit being tested (a joined hero rides along in its host's
        /// list and is merged by army creation).
        /// </summary>
        public static async Task<CombatReport> RunAsync(ArmyListFile attackerArmy, ArmyListFile defenderArmy,
            CombatSituation situation)
        {
            ArgumentNullException.ThrowIfNull(attackerArmy);
            ArgumentNullException.ThrowIfNull(defenderArmy);
            ArgumentNullException.ThrowIfNull(situation);

            var notes = new List<string>();
            var warnings = new List<string>();

            GameDataStore store = GameDataStore.GameDataStoreBuilder.GetDefault();

            // Core rules first, then each army's embedded definitions - the precedence army load uses,
            // so a book that redefines a core rule by name behaves here exactly as it will in play.
            RuleResolver resolver = CoreRuleCatalog.CreateResolver();
            ArmyListRuleResolution.RegisterEmbeddedDefinitions(resolver, attackerArmy);
            ArmyListRuleResolution.RegisterEmbeddedDefinitions(resolver, defenderArmy);

            var context = new SandboxGameContext(store, new ProbabilisticDiceRoller(SandboxSeed), resolver,
                SandboxSeed, AttackerID, DefenderID);

            GameBootstrap.CreateArmy(AttackerID, attackerArmy, store, resolver);
            GameBootstrap.CreateArmy(DefenderID, defenderArmy, store, resolver);

            // CreateArmy does NOT apply Tough / Armor(X) / a joined hero's wounds / creation auras -
            // FDGServer and ScenarioCompiler each run this loop themselves once the armies exist. Skip
            // it and every model silently has one wound, which would be wrong everywhere at once.
            foreach (DataBinding<UnitData> binding in store.GetAllDataBindings<UnitData>())
            {
                UnitCreationRules.Apply(binding.GetValue(), context.RuleEvaluator);
            }

            List<DataBinding<UnitData>> attackerUnits = UnitsOf(store, AttackerID);
            List<DataBinding<UnitData>> defenderUnits = UnitsOf(store, DefenderID);
            if (attackerUnits.Count == 0 || defenderUnits.Count == 0)
            {
                warnings.Add("Both sides need a unit before anything can be worked out.");
                return new CombatReport(situation.Mode, attackerArmy.Name, defenderArmy.Name,
                    0f, 0f, Array.Empty<VolleyReport>(), 0f, 0f, notes, warnings);
            }

            DataBinding<UnitData> attacker = PickCombatant(attackerUnits, "Attacker", warnings);
            DataBinding<UnitData> defender = PickCombatant(defenderUnits, "Defender", warnings);
            UnitData attackingUnit = attacker.GetValue();
            UnitData defendingUnit = defender.GetValue();

            bool melee = situation.Mode == ECombatMode.Melee;
            PlaceAtGap(attacker, defender, melee ? 0f : MathF.Max(0f, situation.DistanceInches));

            if (situation.AttackerFatigued)
            {
                FatigueUtilities.ApplyFatigued(attackingUnit);
            }

            // #459 D4: a defender that moved this round carries the real token MovementStage would have stamped,
            // so Artillery's Subject arm (and any other reader of the target's moved state) answers through the
            // real stages. Whether anything on this defender reads it is reported so the front end offers the
            // input only when it changes something.
            // #479: through the resolver, so a defender holding a reader by grant (Melee Shrouding Aura, Versatile
            // Defense's pick) counts too.
            bool defenderMovedMatters = TokenReadership.IsReadByAnyRule(defendingUnit, TokenType.MovedThisRound,
                context.RuleEvaluator.RuleResolver);
            if (situation.DefenderMoved && !defendingUnit.Tokens.HasToken(TokenType.MovedThisRound))
            {
                defendingUnit.Tokens.AddToken(TokenDefinitionCatalog.Create(TokenType.MovedThisRound));
            }

            // #480 (OPR 3.6.1): who reads "the closest valid target" on the attacker - the front end offers the input only
            // then. What applies now (an unpicked Versatile option is not named: the calculator makes no activation pick),
            // for this attack kind (a shooting-only Brutal Gunner is no reader in the melee pane, a melee-only one none in
            // the shooting pane).
            IReadOnlyList<string> closestReaders = ConditionReadership.ClosestTargetReaders(attackingUnit,
                context.RuleEvaluator.RuleResolver, melee);

            float woundsBefore = defendingUnit.RemainingWounds;

            // Batches are taken once, before a shot is fired: a volley is declared with the unit as it
            // stands, and pooling matches what CombatActionContext would build for the live action.
            var volleys = new List<VolleyReport>();

            // A charge lands its impact hits before anyone swings.
            if (melee && situation.AttackerCharging)
            {
                VolleyReport? impact = await ResolveImpact(context, attacker, defender);
                if (impact is not null) volleys.Add(impact);
            }

            // #442 (#434): then the striker's own pre-strike dice - Ravage, Regenerative Strength's tokens - through
            // the real ResolveRavageWoundsStage, "when it's this model's turn to strike in melee" (charge or not).
            if (melee)
            {
                VolleyReport? ravage = await ResolveRavage(context, attacker, defender, situation.AttackerCharging);
                if (ravage is not null) volleys.Add(ravage);
            }

            // #423 B1: one Parry pool for the whole attack - the defender's X x carriers, sized when the first volley's
            // hits land and spent across every weapon profile, exactly as CombatActionContext hands it to each swing.
            var parryBudget = new ParryBudget();
            foreach ((Weapon weapon, int copies) in Batches(attackingUnit, melee))
            {
                volleys.Add(await ResolveVolley(context, attacker, defender, weapon, copies, situation, melee, parryBudget));
            }

            float woundsAfter = defendingUnit.RemainingWounds;

            if (volleys.Count == 0)
            {
                notes.Add(melee
                    ? $"{attackingUnit.Name} has no melee weapons."
                    : $"{attackingUnit.Name} has no ranged weapons.");
            }

            notes.Add("Assumes no terrain, a clear line of sight, and no spent markers or one-shot buffs.");
            if (melee)
            {
                notes.Add("Assumes every model reaches base contact. Strike-back is not included.");
            }

            return new CombatReport(situation.Mode, attackingUnit.Name, defendingUnit.Name,
                woundsBefore, woundsAfter, volleys,
                volleys.Sum(volley => volley.ExpectedHits), woundsBefore - woundsAfter, notes, warnings,
                defenderMovedMatters, closestReaders.Count == 0 ? null : string.Join(", ", closestReaders));
        }

        /// <summary>Runs one weapon profile's batch through the real stage chain.</summary>
        private static async Task<VolleyReport> ResolveVolley(SandboxGameContext context,
            DataBinding<UnitData> attacker, DataBinding<UnitData> defender, Weapon weapon, int copies,
            CombatSituation situation, bool melee, ParryBudget parryBudget)
        {
            UnitData attackingUnit = attacker.GetValue();
            UnitData defendingUnit = defender.GetValue();
            var volleyNotes = new List<string>();

            float effectiveRange = melee
                ? 0f
                : RangeRuleQueries.EffectiveRange(attackingUnit, weapon, defendingUnit, context.RuleEvaluator);

            // Shooting asks each carrier whether IT can reach, which is the question the live targeting
            // stage asks. Melee assumes the pile-in put every carrier in contact (noted on the report).
            int firing = melee
                ? copies
                : CarriersInRange(attackingUnit, defendingUnit, weapon, effectiveRange);

            if (firing <= 0)
            {
                volleyNotes.Add($"Out of range - reaches {effectiveRange:0.##}in.");
                return new VolleyReport(weapon, copies, InRange: false, effectiveRange, 0f, 0,
                    Array.Empty<string>(), 0f, Array.Empty<SaveBucket>(), Array.Empty<string>(), 0f,
                    volleyNotes);
            }

            if (firing < copies)
            {
                volleyNotes.Add($"{firing} of {copies} carriers in range.");
            }

            // Cover is geometry, which this world does not have, so it is seeded exactly as
            // CoverCheckStage would have produced it - including the engine's own ignore-cover query.
            int coverBonus = !melee && situation.DefenderInCover
                && !SightRuleQueries.IgnoresCover(attackingUnit, weapon, context.RuleEvaluator, situation.AttackerMoved)
                ? 1
                : 0;

            // #442 (#432): a charging swing carries the charge's launch distance, as CombatActionContext snapshots it.
            bool charging = melee && situation.AttackerCharging;
            var metadata = new CombatMetadata(context, attacker, defender, weapon, firing,
                attackerMoved: situation.AttackerMoved,
                isMelee: melee,
                isCharging: charging,
                chargeOriginDistanceInches: charging ? MathF.Max(0f, situation.ChargeFromInches) : 0f,
                parryBudget: melee ? parryBudget : null,
                // #480: the closest-valid-target fact rides the same metadata the live stages fill - for a shot, or a
                // charging swing (CombatMetadata reports it only while shooting or charging, as in the engine).
                isClosestValidTarget: situation.TargetIsClosestValidTarget);
            metadata.AddResult(new CoverCheckResults(coverBonus));

            float woundsBefore = defendingUnit.RemainingWounds;

            var layer = new PassThroughLayer<ICombatMetadata>();
            await RunStage(new BuildTargetListStage<ICombatMetadata>(context, layer), metadata);
            await RunStage(new DetermineHitRollStage<ICombatMetadata>(context, layer), metadata);
            await RunStage(new RollToHitStage<ICombatMetadata>(context, layer), metadata);
            // #423: the defender's Parry step, as in SwingMeleeWeaponStage (a no-op for shooting).
            await RunStage(new ParryHitsStage<ICombatMetadata>(context, layer), metadata);
            await RunStage(new DetermineSaveRollsNeededStage<ICombatMetadata>(context, layer), metadata);
            await RunStage(new RollToSaveStage<ICombatMetadata>(context, layer), metadata);
            await RunStage(new AssignWoundsStage<ICombatMetadata>(context, layer), metadata);
            await RunStage(new ApplyWoundsStage<ICombatMetadata>(context, layer), metadata);

            // #376 / #499: the follow-up attacks the batch earned (Bloodthirsty's block-roll 1s; Primal / Royal
            // Warrior's own 6s to hit), run through the engine's own child batch exactly as the swing and fire
            // chains do. Their wounds are part of `dealt` below; the hit and save rows describe the base batch.
            float followUps = ResolveBonusAttacksStage.EarnedAttacks(metadata);
            if (followUps > 0f)
            {
                var bonusStage = new ResolveBonusAttacksStage(context, layer);
                bonusStage.OnBonusAttacksResolved.Bind("done");
                await bonusStage.Enter(metadata);
                volleyNotes.Add($"Wounds include {followUps:0.##} follow-up attack(s) rolled with the same weapon.");
            }

            metadata.QueryForResult(out DetermineHitRollResults hitRoll);
            metadata.QueryForResult(out RollToHitResults toHit);
            metadata.QueryForResult(out DetermineSaveRollNeededResults saveNeeded);

            // #423: the hits that LANDED - the Parry step has already taken its ignored hits out of the groups, so the
            // save buckets below carry fewer; the ParrySummary says how many and why (#441 F4: a chip, not a note).
            float hitsAfterParry = toHit.SuccessfulHitList?.Sum(hit => hit.HitCount) ?? 0f;
            metadata.QueryForResult(out ParryResults parry);
            float expectedHits = hitsAfterParry + (parry?.HitsIgnored ?? 0f);
            ParrySummary? parrySummary = parry != null && parry.DiceRolled > 0f
                ? new ParrySummary(parry.DiceRolled, parry.HitsIgnored, expectedHits)
                : null;

            List<SaveBucket> buckets = (saveNeeded.PendingSaveRollsList ?? new List<PendingSaveRolls>())
                .Select(pending => new SaveBucket(pending.SaveNeeded, pending.HitCount,
                    BucketLabel(pending.Source)))
                .ToList();

            // What the defender actually lost - the honest figure, already capped by what it had left
            // and net of everything the wound stages did (Deadly, Regeneration, allocation).
            float dealt = woundsBefore - defendingUnit.RemainingWounds;

            return new VolleyReport(weapon, copies, InRange: true, effectiveRange,
                hitRoll.AttackCount, hitRoll.HitRollNeeded,
                hitRoll.ThresholdTags ?? (IReadOnlyList<string>)Array.Empty<string>(),
                expectedHits, buckets,
                saveNeeded.ThresholdTags ?? (IReadOnlyList<string>)Array.Empty<string>(),
                dealt, volleyNotes, parrySummary);
        }

        /// <summary>
        /// The charge's impact hits (#027 Impact / Heavy Impact), run through the engine's own
        /// <see cref="ResolveImpactHitsStage"/> - auto-hits that land before any weapon swings.
        /// Returns null when the charger has no Impact rule, so nothing appears for a charge that has none.
        /// </summary>
        private static async Task<VolleyReport?> ResolveImpact(SandboxGameContext context,
            DataBinding<UnitData> attacker, DataBinding<UnitData> defender)
        {
            UnitData attackingUnit = attacker.GetValue();
            UnitData defendingUnit = defender.GetValue();

            // Ask what the charge brings using the READ-ONLY evaluation (no logging, no one-shot grants
            // spent) - the stage below does the real, live one. Same question, asked twice on purpose, with
            // the stage's own participants (#447: the charger's living models, so Impact sums per model).
            var named = context.RuleEvaluator.EvaluateAllNamed(
                new ChargeContactContext(attackingUnit, defendingUnit),
                ResolveImpactHitsStage.ChargeContactParticipants(attackingUnit, defendingUnit));

            var sink = new ImpactSink();
            sink.ApplyFrom(named.Select(n => n.Op).ToList());

            if (sink.TotalDice <= 0)
            {
                return null;
            }

            float woundsBefore = defendingUnit.RemainingWounds;

            var actionContext = new CombatActionContext(context, attacker, isMelee: true, isCharging: true);
            actionContext.SetDefender(defender);

            var stage = new ResolveImpactHitsStage(context, new PassThroughLayer<ICombatActionContext>());
            stage.OnImpactResolved.Bind("done");
            await stage.Enter(actionContext);

            float dealt = woundsBefore - defendingUnit.RemainingWounds;

            // Each die hits on a 2+; the stage rolls them the same way.
            float expectedHits = sink.TotalDice * (5f / 6f);
            var weapon = new Weapon("Impact", rangeInches: 0f, attacks: 0, armorPenetration: sink.ArmorPenetration);

            return new VolleyReport(weapon, Copies: 1, InRange: true, EffectiveRangeInches: 0f,
                AttackDice: sink.TotalDice, HitRollNeeded: 2,
                HitTags: new[] { "Impact, hits on 2+", ResolveImpactHitsStage.DescribeDicePool(named) },
                ExpectedHits: expectedHits, Saves: Array.Empty<SaveBucket>(),
                SaveTags: Array.Empty<string>(), ExpectedWounds: dealt,
                Notes: new[] { "Auto-hits on the charge, before any weapon swings." });
        }

        /// <summary>
        /// #442 (#434): the striker's pre-strike auto-wound pools (Ravage at 6+, Regenerative Strength's tokens at 4+),
        /// run through the engine's own <see cref="ResolveRavageWoundsStage"/> - unsaveable wounds that land before
        /// the swings. Null when the striker has none (or is Fatigued, which each rule's own condition reads).
        /// </summary>
        private static async Task<VolleyReport?> ResolveRavage(SandboxGameContext context,
            DataBinding<UnitData> attacker, DataBinding<UnitData> defender, bool charging)
        {
            UnitData attackingUnit = attacker.GetValue();
            UnitData defendingUnit = defender.GetValue();

            // The stage's participant shape, read-only, to know whether there is a row at all and what it rolls.
            var participants = new List<RuleParticipant> { ResolveImpactHitsStage.ChargerParticipant(attackingUnit) };
            participants.AddRange(DetermineStrikeOrderStage.SubjectWithMeleeWeapons(defendingUnit));
            var pools = context.RuleEvaluator.EvaluateAllNamed(new ChargeContactContext(attackingUnit, defendingUnit),
                    participants.ToArray())
                .Select(n => n.Op).OfType<RuleOperation.InvokeDealAutoWounds>()
                .Where(op => op.DiceCount > 0).ToList();
            if (pools.Count == 0)
            {
                return null;
            }

            float woundsBefore = defendingUnit.RemainingWounds;
            var actionContext = new CombatActionContext(context, attacker, isMelee: true, isCharging: charging);
            actionContext.SetDefender(defender);
            var stage = new ResolveRavageWoundsStage(context, new PassThroughLayer<ICombatActionContext>());
            stage.OnRavageResolved.Bind("done");
            await stage.Enter(actionContext);
            float dealt = woundsBefore - defendingUnit.RemainingWounds;

            int dice = pools.Sum(pool => pool.DiceCount);
            float expected = pools.Sum(pool => pool.DiceCount * (7 - pool.SuccessThreshold) / 6f);
            List<string> tags = pools.GroupBy(pool => pool.SuccessThreshold)
                .Select(g => $"{g.Sum(p => p.DiceCount)} dice, wounds on {g.Key}+")
                .Prepend("Pre-strike dice, no save")
                .ToList();
            var weapon = new Weapon("Ravage", rangeInches: 0f, attacks: 0, armorPenetration: 0);
            return new VolleyReport(weapon, Copies: 1, InRange: true, EffectiveRangeInches: 0f,
                AttackDice: dice, HitRollNeeded: pools.Min(pool => pool.SuccessThreshold), HitTags: tags,
                ExpectedHits: expected, Saves: Array.Empty<SaveBucket>(), SaveTags: Array.Empty<string>(),
                ExpectedWounds: dealt,
                Notes: new[] { "Rolled before the swings, once per round; the wounds take no armor save." });
        }

        /// <summary>Binds the stage's exit to a sink and runs exactly that stage.</summary>
        private static Task RunStage<TResult, TSelf>(CombatStage<TResult, TSelf, ICombatMetadata> stage,
            CombatMetadata metadata)
            where TSelf : CombatStage<TResult, TSelf, ICombatMetadata>
        {
            stage.NextStage.Bind("done");
            return stage.Enter(metadata);
        }

        /// <summary>
        /// Puts both units on the table so the measured distance between them is exactly
        /// <paramref name="targetGap"/> inches, edge to edge.
        /// <para>
        /// Models are stacked rather than lined up, on purpose. Distance is measured base-to-base, so a
        /// stack means every carrier is the same distance from the target and casualties never shift it
        /// - with a line, the far models drift out of range as the near ones die. Nothing in the attack
        /// chain reads intra-unit geometry (no occlusion blockers, no cover shapes; wounds are allocated
        /// by wound state, not position), so the overlap is inert.
        /// </para>
        /// <para>
        /// The bases are measured, not calculated: at the probe separation the nearest points lie along
        /// X, so the engine's own distance function reveals the combined half-extents in one reading.
        /// That works for any base shape, including ones added later.
        /// </para>
        /// </summary>
        private static void PlaceAtGap(DataBinding<UnitData> attacker, DataBinding<UnitData> defender,
            float targetGap)
        {
            PlaceAll(attacker, OriginX);
            PlaceAll(defender, OriginX + ProbeSeparation);

            float probed = UnitCompareUtilities.MinDistanceBetweenUnits(attacker.GetValue(),
                defender.GetValue(), out _, out _, includeVertical: true);
            float combinedHalfExtents = ProbeSeparation - probed;

            PlaceAll(defender, OriginX + targetGap + combinedHalfExtents);
        }

        private static void PlaceAll(DataBinding<UnitData> unit, float x)
        {
            foreach (IModel model in unit.GetValue().Models)
            {
                model.SetPosition(new Position(x, LaneZ));
            }
        }

        /// <summary>
        /// How many copies of <paramref name="weapon"/> can actually reach: the per-model question
        /// <c>ChooseRangedAttackStage</c> asks, so a weapon whose carriers are all too far away reports
        /// nothing firing rather than rolling dice it would never get to roll.
        /// </summary>
        private static int CarriersInRange(UnitData attacker, UnitData defender, Weapon weapon,
            float rangeInches)
        {
            var comparer = new WeaponComparer();
            int firing = 0;

            foreach (IModel model in attacker.Models)
            {
                if (!model.GetIsAlive())
                {
                    continue;
                }

                int copiesOnModel = model.Weapons.Count(carried => comparer.Equals(carried, weapon));
                if (copiesOnModel == 0)
                {
                    continue;
                }

                if (ShotEligibility.CanHitAny(model.Position, model.BaseShape, model.Facing,
                        defender.Models, blockers: null, rangeInches))
                {
                    firing += copiesOnModel;
                }
            }

            return firing;
        }

        /// <summary>
        /// The unit's weapons pooled by profile, exactly as the live combat context pools them, in a
        /// stable order - #209's profile key, so two runs never disagree about which weapon fires first.
        /// </summary>
        private static List<(Weapon Weapon, int Copies)> Batches(UnitData unit, bool melee)
        {
            List<Weapon> weapons = melee ? unit.GetMeleeWeapons() : unit.GetRangedWeapons();

            return WeaponPool.GroupByProfile(weapons)
                .Select(pair => (Weapon: pair.Key, Copies: pair.Value))
                .OrderBy(batch => WeaponProfileKey.For(batch.Weapon), StringComparer.Ordinal)
                .ToList();
        }

        private static string BucketLabel(HitGroupSource source) => source.Kind switch
        {
            EHitSourceKind.BaseRolled => string.Empty,
            EHitSourceKind.BlastMultiplier => $"{source.RuleName} x{source.Amount:0.##}",
            EHitSourceKind.PerHitAp => $"{source.RuleName} AP+{source.Amount:0.##}",
            _ => source.RuleName,
        };

        private static List<DataBinding<UnitData>> UnitsOf(GameDataStore store, PlayerID player)
        {
            var units = new List<DataBinding<UnitData>>();
            if (!store.IsTypeAssigned<ArmyData>())
            {
                return units;
            }

            foreach (ArmyData army in store.GetAllValues<ArmyData>())
            {
                if (army.PlayerID == player)
                {
                    units.AddRange(army.UnitBindings);
                }
            }

            return units;
        }

        /// <summary>
        /// The unit that fights. Normally there is exactly one: a joined hero is absorbed into its host
        /// by army creation. More than one means a join was REFUSED (Tough over the cap, an ineligible
        /// host), so the host fights and the leftover is named rather than silently ignored.
        /// </summary>
        private static DataBinding<UnitData> PickCombatant(List<DataBinding<UnitData>> units, string side,
            List<string> warnings)
        {
            if (units.Count == 1)
            {
                return units[0];
            }

            DataBinding<UnitData> host = units
                .OrderByDescending(unit => unit.GetValue().Models.Count)
                .First();

            foreach (DataBinding<UnitData> unit in units)
            {
                if (!ReferenceEquals(unit.GetValue(), host.GetValue()))
                {
                    warnings.Add($"{side}: \"{unit.GetValue().Name}\" did not join the unit and is left out.");
                }
            }

            return host;
        }
    }
}
