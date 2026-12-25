using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FDG.Data;
using FDG.Players;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Dispatch.Contexts;
using FDG.Rules.Foundation;
using FDG.Rules.Serialization;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Stages;
using FDG.Tests.RulesHarness;
using FDG.Utilities;
using NUnit.Framework;

namespace FDG.Tests
{
    /// <summary>The supplements' extra-attack-on-a-6 family, in the shapes they ship (#499).</summary>
    public static class BonusAttackOnHitDefinitions
    {
        /// <summary>Primal; also Bloodborn, Clan Warrior, Predator, Royal Warrior: "For each unmodified roll of 6 to
        /// hit when attacking, this model may roll +1 attack with that weapon."</summary>
        public static SpecialRuleDefinition Attacking(string name = "Primal") => new(name,
            new[]
            {
                new HookEntry(EHookID.Shooting_OnHitRollComplete, new Condition.UnmodifiedRollEquals(6),
                    new Effect.AddBonusAttackOnHit(OnRollValue: 6, Count: 1), ELifetime.ThisAttack),
            },
            Array.Empty<ActivatedAbility>());

        /// <summary>Predator Fighter: "... to hit in melee ...".</summary>
        public static SpecialRuleDefinition Fighter() => new("Predator Fighter",
            new[]
            {
                new HookEntry(EHookID.Shooting_OnHitRollComplete,
                    new Condition.And(new Condition.IsMelee(), new Condition.UnmodifiedRollEquals(6)),
                    new Effect.AddBonusAttackOnHit(OnRollValue: 6, Count: 1), ELifetime.ThisAttack),
            },
            Array.Empty<ActivatedAbility>());

        /// <summary>Predator Shooter: "... to hit when shooting ...".</summary>
        public static SpecialRuleDefinition Shooter() => new("Predator Shooter",
            new[]
            {
                new HookEntry(EHookID.Shooting_OnHitRollComplete,
                    new Condition.And(new Condition.Not(new Condition.IsMelee()), new Condition.UnmodifiedRollEquals(6)),
                    new Effect.AddBonusAttackOnHit(OnRollValue: 6, Count: 1), ELifetime.ThisAttack),
            },
            Array.Empty<ActivatedAbility>());
    }

    // #499 - OPR 3.6.1 Primal / Royal Warrior / Bloodborn / Clan Warrior / Predator (Fighter, Shooter): "For each
    // unmodified roll of 6 to hit when attacking, this model may roll +1 attack with that weapon. This rule doesn't
    // apply to newly generated attacks." Until this item the definitions used AddExtraHit - an automatic hit - which
    // skipped the roll the extra attack still has to make. Effect.AddBonusAttackOnHit emits the same
    // RuleOperation.AddBonusAttacks Bloodthirsty Fighter's block-roll trigger does (#376); RollToHitStage carries the
    // count on RollToHitResults.BonusAttacks and ResolveBonusAttacksStage rolls it as a real child batch after the base
    // batch's wounds land. Mirrors BloodthirstyFighterRuleIntegrationTests: scripted faces, one per roll call, so an
    // unexpected extra roll throws - the no-chaining guard is proven by termination.
    [TestFixture]
    public class BonusAttackOnHitRuleIntegrationTests
    {
        private GameDataStore _store = null!;

        [SetUp]
        public void SetUp() => _store = GameDataStore.GameDataStoreBuilder.GetDefault();

        // ---- The effect ---------------------------------------------------------------------------------------------

        [Test]
        public void TheEffect_CountsTheAttackersOwnSixes_AsFollowUpAttacks_NotHits()
        {
            DataBinding<UnitData> attacker = MakeUnit(1, Rifle(), 0f, BonusAttackOnHitDefinitions.Attacking());
            DataBinding<UnitData> defender = MakeUnit(1, null, 12f);
            var evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());

            IReadOnlyList<RuleOperation> ops = evaluator.EvaluateAll(
                new HitRollCompleteContext(attacker.GetValue(), defender.GetValue(), TestDice.Faces(6, 6, 4, 1), 12f),
                RuleParticipant.Actor(attacker.GetValue()));

            var bonus = new BonusAttackSink();
            bonus.ApplyFrom(ops);
            var hits = new HitInjectionSink();
            hits.ApplyFrom(ops);
            Assert.That(bonus.TotalBonusAttacks, Is.EqualTo(2f), "two natural 6s = two attacks to roll");
            Assert.That(hits.TotalExtraHits, Is.Zero, "they are attacks that still have to hit, not hits");
        }

        [Test]
        public void TheEffect_SkipsAFatiguedMeleeSwingsSixes()
        {
            DataBinding<UnitData> attacker = MakeUnit(1, Blade(), 0f, BonusAttackOnHitDefinitions.Attacking());
            DataBinding<UnitData> defender = MakeUnit(1, null, 1f);
            var evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());

            var bonus = new BonusAttackSink();
            bonus.ApplyFrom(evaluator.EvaluateAll(
                new HitRollCompleteContext(attacker.GetValue(), defender.GetValue(), TestDice.Faces(6, 6), 0.5f,
                    IsMelee: true, SixesCountForSpecialRules: false),
                RuleParticipant.Actor(attacker.GetValue())));

            Assert.That(bonus.TotalBonusAttacks, Is.Zero, "#418: those 6s don't count as 6s for special rules");
        }

        [Test]
        public void TheGatedVariants_FireOnlyInTheirOwnKindOfAttack()
        {
            var evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            float Earned(SpecialRuleDefinition rule, bool melee)
            {
                DataBinding<UnitData> attacker = MakeUnit(1, Rifle(), 0f, rule);
                DataBinding<UnitData> defender = MakeUnit(1, null, 1f);
                var sink = new BonusAttackSink();
                sink.ApplyFrom(evaluator.EvaluateAll(
                    new HitRollCompleteContext(attacker.GetValue(), defender.GetValue(), TestDice.Faces(6), 0.5f,
                        IsMelee: melee),
                    RuleParticipant.Actor(attacker.GetValue())));
                return sink.TotalBonusAttacks;
            }

            Assert.That(Earned(BonusAttackOnHitDefinitions.Fighter(), melee: true), Is.EqualTo(1f));
            Assert.That(Earned(BonusAttackOnHitDefinitions.Fighter(), melee: false), Is.Zero);
            Assert.That(Earned(BonusAttackOnHitDefinitions.Shooter(), melee: false), Is.EqualTo(1f));
            Assert.That(Earned(BonusAttackOnHitDefinitions.Shooter(), melee: true), Is.Zero);
        }

        [Test]
        public void TheDefinitions_RoundTripAsJson_AndPassTheValidatorAndTheFireLint()
        {
            foreach (SpecialRuleDefinition rule in new[]
                     {
                         BonusAttackOnHitDefinitions.Attacking(), BonusAttackOnHitDefinitions.Fighter(),
                         BonusAttackOnHitDefinitions.Shooter(), Enhanced36Definitions.HitsOnFive("Primal"),
                     })
            {
                string json = JsonSerializer.Serialize(rule, RuleJson.Options);
                Assert.That(json, Does.Contain("\"addBonusAttackOnHit\""), rule.Name);
                SpecialRuleDefinition back = JsonSerializer.Deserialize<SpecialRuleDefinition>(json, RuleJson.Options)!;
                Assert.That(back.Passive.Single().Effect, Is.EqualTo(rule.Passive.Single().Effect), rule.Name);

                Assert.That(new RuleValidator().Validate(rule), Is.Empty, rule.Name);
                Assert.That(RuleFireLint.Check(rule), Is.Empty, rule.Name);
            }
        }

        // ---- Shooting, through the real FireStage ---------------------------------------------------------------------

        // 2 attacks: hit roll all 6s (2 hits, 2 follow-ups earned) -> block roll all 1s (2 wounds) -> follow-up hit roll
        // all 6s (2 hits, whose 6s must earn NOTHING) -> block roll all 1s (2 wounds). A fifth roll would throw.
        [Test]
        public async Task Shooting_RollsTheEarnedAttacksOnce_AndNeverChains()
        {
            var requester = new Requester();
            var roller = new ScriptedFaceRoller(6, 1, 6, 1);
            var ctx = new WoundTestContext(_store, requester, roller);
            DataBinding<UnitData> shooter = MakeUnit(1, Rifle(attacks: 2), 0f, BonusAttackOnHitDefinitions.Attacking());
            DataBinding<UnitData> target = MakeUnit(10, null, 12f);

            await Fire(ctx, shooter, target);

            Assert.That(target.RemainingWounds(), Is.EqualTo(6f),
                "2 base wounds + 2 follow-up wounds = 4 of 10; more means the follow-ups chained, fewer means they " +
                "never rolled.");
            Assert.That(roller.RollsMade, Is.EqualTo(4), "hit, block, follow-up hit, follow-up block - and nothing after.");
            Assert.That(requester.WoundRequests.Select(r => r.TotalWoundsToAssign), Is.EqualTo(new[] { 2f, 2f }),
                "two separate batches of 2 wounds each.");
        }

        [Test]
        public async Task Shooting_WithoutTheRule_TheSameSixesEarnNothing()
        {
            var roller = new ScriptedFaceRoller(6, 1);
            var ctx = new WoundTestContext(_store, new Requester(), roller);
            DataBinding<UnitData> shooter = MakeUnit(1, Rifle(attacks: 2), 0f);
            DataBinding<UnitData> target = MakeUnit(10, null, 12f);

            await Fire(ctx, shooter, target);

            Assert.That(target.RemainingWounds(), Is.EqualTo(8f));
            Assert.That(roller.RollsMade, Is.EqualTo(2));
        }

        // The difference from the old extra-hit approximation: the generated attacks have to HIT. Here they all roll 1s.
        [Test]
        public async Task TheEarnedAttacks_StillHaveToHit()
        {
            var requester = new Requester();
            var roller = new ScriptedFaceRoller(6, 1, 1, 1);
            var ctx = new WoundTestContext(_store, requester, roller);
            DataBinding<UnitData> shooter = MakeUnit(1, Rifle(attacks: 2), 0f, BonusAttackOnHitDefinitions.Attacking());
            DataBinding<UnitData> target = MakeUnit(10, null, 12f);

            await Fire(ctx, shooter, target);

            Assert.That(target.RemainingWounds(), Is.EqualTo(8f), "the two follow-up attacks rolled 1s and missed");
            Assert.That(roller.RollsMade, Is.GreaterThanOrEqualTo(3), "the follow-up hit roll was made");
        }

        [Test]
        public async Task TheEarnedAttacks_Lapse_WhenTheBaseVolleyDestroysTheTarget()
        {
            var roller = new ScriptedFaceRoller(6, 1);
            var ctx = new WoundTestContext(_store, new Requester(), roller);
            DataBinding<UnitData> shooter = MakeUnit(1, Rifle(attacks: 2), 0f, BonusAttackOnHitDefinitions.Attacking());
            DataBinding<UnitData> target = MakeUnit(2, null, 12f);

            await Fire(ctx, shooter, target);

            Assert.That(target.RemainingWounds(), Is.EqualTo(0f));
            Assert.That(roller.RollsMade, Is.EqualTo(2), "no follow-up hit roll against a destroyed target.");
        }

        // "+1 attack with that weapon": the weapon's own rules apply to the follow-up dice (Surge's extra hit on a 6),
        // only the generation itself does not repeat.
        [Test]
        public async Task TheWeaponsOwnRules_ApplyToTheFollowUpDice()
        {
            var requester = new Requester();
            // Per batch: the hit roll, then one block roll per hit group (the rolled hit, Surge's extra hit).
            var roller = new ScriptedFaceRoller(6, 1, 1, 6, 1, 1);
            var ctx = new WoundTestContext(_store, requester, roller);
            Weapon rifle = Rifle(attacks: 1);
            DataBinding<UnitData> shooter = MakeUnit(1, rifle, 0f, BonusAttackOnHitDefinitions.Attacking());
            foreach (Weapon weapon in shooter.GetValue().GetRangedWeapons())
                weapon.AttachRuleDefinition(new ResolvedRule("Surge", CoreRuleCatalog.Surge));
            DataBinding<UnitData> target = MakeUnit(10, null, 12f);

            await Fire(ctx, shooter, target);

            Assert.That(requester.WoundRequests.Select(r => r.TotalWoundsToAssign), Is.EqualTo(new[] { 2f, 2f }),
                "each batch: the 6 hits and Surge adds a hit - and the follow-up's 6 earns no third batch.");
            Assert.That(roller.RollsMade, Is.EqualTo(6));
            Assert.That(target.RemainingWounds(), Is.EqualTo(6f));
        }

        // ---- Melee, through the real SwingMeleeWeaponStage ------------------------------------------------------------

        [Test]
        public async Task Melee_RollsTheEarnedAttacksOnce_AndNeverChains()
        {
            var requester = new Requester();
            var roller = new ScriptedFaceRoller(6, 1, 6, 1);
            var ctx = new WoundTestContext(_store, requester, roller);
            DataBinding<UnitData> charger = MakeUnit(1, Blade(attacks: 2), 0f, BonusAttackOnHitDefinitions.Attacking("Royal Warrior"));
            DataBinding<UnitData> target = MakeUnit(10, null, 1f);

            var attack = new CombatActionContext(ctx, charger, isMelee: true, isCharging: true);
            attack.SetDefender(target);
            attack.SetInRangeAttackers(charger.ModelBindings());
            attack.SetInRangeDefenders(target.ModelBindings());
            attack.SetAttackWeapon(attack.AvailableWeapons.Keys.Single(), out _);
            var swing = new SwingMeleeWeaponStage(ctx, new NoOpLayer<ICombatActionContext>());
            swing.FinishedSwinging.Bind("done");
            await swing.Enter(attack);

            Assert.That(target.RemainingWounds(), Is.EqualTo(6f));
            Assert.That(roller.RollsMade, Is.EqualTo(4));
            Assert.That(requester.WoundRequests.Select(r => r.TotalWoundsToAssign), Is.EqualTo(new[] { 2f, 2f }));
        }

        // ---- The hit stage ------------------------------------------------------------------------------------------

        [Test]
        public async Task TheHitStage_CarriesTheCount_AndABonusBatchCarriesNone()
        {
            var ctx = new WoundTestContext(_store, new Requester(), new FixedFaceDiceRoller(6));
            DataBinding<UnitData> shooter = MakeUnit(1, Rifle(attacks: 3), 0f, BonusAttackOnHitDefinitions.Attacking());
            DataBinding<UnitData> target = MakeUnit(10, null, 12f);
            Weapon rifle = shooter.GetValue().GetRangedWeapons().First();

            async Task<RollToHitResults> Roll(bool isBonusAttack)
            {
                var metadata = new CombatMetadata(ctx, shooter, target, rifle, weaponCount: 1,
                    isBonusAttack: isBonusAttack);
                metadata.AddResult(new DetermineHitRollResults(4, attackCount: 3));
                var stage = new RollToHitStage<ICombatMetadata>(ctx, new NoOpLayer<ICombatMetadata>());
                stage.NextStage.Bind("done");
                await stage.Enter(metadata);
                Assert.That(metadata.QueryForResult(out RollToHitResults results), Is.True);
                Assert.That(ResolveBonusAttacksStage.EarnedAttacks(metadata), Is.EqualTo(results.BonusAttacks));
                return results;
            }

            RollToHitResults first = await Roll(isBonusAttack: false);
            Assert.That(first.SuccessfulHitList.Sum(hit => hit.HitCount), Is.EqualTo(3f), "three 6s are three hits, no more");
            Assert.That(first.BonusAttacks, Is.EqualTo(3f));

            RollToHitResults followUp = await Roll(isBonusAttack: true);
            Assert.That(followUp.SuccessfulHitList.Sum(hit => hit.HitCount), Is.EqualTo(3f));
            Assert.That(followUp.BonusAttacks, Is.Zero, "this rule doesn't apply to newly generated attacks");
        }

        [Test]
        public void TheHitBeat_NamesTheEarnedAttacks_AndABonusBatchsBeatDoesNot()
        {
            var named = new List<(RuleOperation Op, string RuleName)>
            {
                (new RuleOperation.AddBonusAttacks(2f), "Primal"),
            };

            Assert.That(RollToHitStage<ICombatMetadata>.ComposeProcTags(named), Is.EqualTo(new[] { "Primal +2 attacks" }));
            Assert.That(RollToHitStage<ICombatMetadata>.ComposeProcTags(
                new List<(RuleOperation Op, string RuleName)> { (new RuleOperation.AddBonusAttacks(1f), "Primal") }),
                Is.EqualTo(new[] { "Primal +1 attack" }));
            Assert.That(RollToHitStage<ICombatMetadata>.ComposeProcTags(named, isBonusAttack: true), Is.Empty);
        }

        // ---- Helpers --------------------------------------------------------------------------------------------------

        private static async Task Fire(WoundTestContext ctx, DataBinding<UnitData> shooter, DataBinding<UnitData> target)
        {
            var attack = new CombatActionContext(ctx, shooter, isMelee: false);
            attack.SetDefender(target);
            attack.SetAttackWeaponAtTarget(attack.AvailableWeapons.Keys.Single(), target, out _);
            var fire = new FireStage(ctx, new NoOpLayer<ICombatActionContext>());
            fire.OnFinishedFiring.Bind("done");
            await fire.Enter(attack);
        }

        private static Weapon Rifle(int attacks = 1) =>
            new Weapon("Rifle", rangeInches: 24f, attacks: attacks, armorPenetration: 0);

        private static Weapon Blade(int attacks = 1) =>
            new Weapon("Blade", rangeInches: 0f, attacks: attacks, armorPenetration: 0);

        private DataBinding<UnitData> MakeUnit(int modelCount, Weapon? weapon, float x,
            params SpecialRuleDefinition[] rules)
        {
            var modelBindings = new List<DataBinding<ModelData>>(modelCount);
            for (int i = 0; i < modelCount; i++)
            {
                var model = new ModelData(baseRadiusInches: 0.5f,
                    weapons: weapon == null
                        ? new List<Weapon>()
                        : new List<Weapon> { new Weapon(weapon.Name, weapon.RangeInches, weapon.Attacks,
                            weapon.ArmorPenetration) },
                    // Never (0, 0): the shooting gates read that as "not on the table yet".
                    initialPosition: new Position(x + 1f, 1f + i * 1.1f),
                    gameDataStore: _store);
                modelBindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(new PlayerID(Guid.NewGuid()), "Unit", quality: 4, defense: 4,
                modelBindings: modelBindings);
            foreach (SpecialRuleDefinition rule in rules)
                unit.AttachRuleDefinition(new ResolvedRule(rule.Name, rule));
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
        }

        /// <summary>Answers the chains' menus; records wound assignments in order.</summary>
        private sealed class Requester : IPlayerRequestByID
        {
            public List<AssignWoundsRequest> WoundRequests { get; } = new List<AssignWoundsRequest>();

            public Task<TReply> RequestDecision<TRequest, TReply>(TRequest request)
                where TRequest : IStageTaskRequest<TReply>
            {
                switch (request)
                {
                    case AssignWoundsRequest woundRequest:
                        WoundRequests.Add(woundRequest);
                        var result = new AssignWoundsResults(woundRequest.UnitReceivingWounds,
                            woundRequest.TotalWoundsToAssign);
                        result.AutoFill();
                        return Task.FromResult((TReply)(object)result);
                    case StringSelectionRequest menu:
                        return Task.FromResult((TReply)(object)menu.ValidOptions[0]);
                    case YesNoRequest:
                        return Task.FromResult((TReply)(object)false);
                    default:
                        throw new InvalidOperationException("Unexpected request: " + request.GetType());
                }
            }
        }

        /// <summary>One scripted face per ROLL CALL (all dice of that call land on it); throws when the
        /// script is exhausted, so an unexpected extra roll fails loudly instead of silently looping.</summary>
        private sealed class ScriptedFaceRoller : IDiceRoller
        {
            private readonly int[] _faces;
            public int RollsMade { get; private set; }

            public ScriptedFaceRoller(params int[] faces) => _faces = faces;

            public IDiceResults Roll(int sideCount, float rollCount)
            {
                if (RollsMade >= _faces.Length)
                    throw new InvalidOperationException(
                        $"Roll #{RollsMade + 1} was not scripted - an unexpected extra dice roll.");
                float[] perSide = new float[sideCount];
                perSide[_faces[RollsMade++] - 1] = rollCount;
                return new DiceResults(perSide);
            }
        }
    }
}
