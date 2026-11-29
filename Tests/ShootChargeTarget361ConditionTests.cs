using System.Linq;
using System.Text.Json;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Dispatch.Contexts;
using FDG.Rules.Foundation;
using FDG.Rules.Serialization;
using FDG.Rules.Tokens;
using FDG.Tests.RulesHarness;
using NUnit.Framework;

namespace FDG.Tests
{
    // OPR 3.6.1 - the per-attack TARGETING facts of IHasShootChargeTarget against hand-built contexts: what each attack
    // context reports, the JSON kinds and the validator. The stage plumbing that fills them is pinned by
    // NotMoved361RuleIntegrationTests (the #479 follow-up: a charge from base contact) and the #478 suite.
    [TestFixture]
    public class ShootChargeTarget361ConditionTests
    {
        private TestRuleHarness _harness = null!;
        private IUnit _attacker = null!;
        private IUnit _target = null!;

        [SetUp]
        public void SetUp()
        {
            _harness = new TestRuleHarness();
            _attacker = _harness.BuildUnit("P1", 1);
            _target = _harness.BuildUnit("P2", 1);
        }

        private static bool Holds(Condition condition, IHookContext context, IUnit bearer) =>
            condition.Evaluate(new RuleInvocation(context, bearer, System.Array.Empty<RuleArgument>()));

        // --- #479 follow-up: isShootingOrCharging ------------------------------------------------------------------

        [Test]
        public void IsShootingOrCharging_OnTheHitModifierHook()
        {
            var shot = new HitRollModifierContext(_attacker, _target, 12f);
            var chargeFromContact = new HitRollModifierContext(_attacker, _target, 0.5f, IsMelee: true, IsCharging: true,
                ChargeOriginDistanceInches: 0f);
            var strikeBack = new HitRollModifierContext(_attacker, _target, 0.5f, IsMelee: true);

            Assert.Multiple(() =>
            {
                Assert.That(Holds(new Condition.IsShootingOrCharging(), shot, _target), Is.True);
                Assert.That(Holds(new Condition.IsShootingOrCharging(), chargeFromContact, _target), Is.True,
                    "a charge launched from base contact is a charge");
                Assert.That(Holds(new Condition.IsShootingOrCharging(), strikeBack, _target), Is.False);
                Assert.That(Holds(new Condition.AttackedFromOver(0f, 0f), chargeFromContact, _target), Is.False,
                    "the legacy {0, 0} spelling it replaced misses exactly that case");
            });
        }

        [Test]
        public void IsShootingOrCharging_OnTheHitCompleteHook()
        {
            Assert.Multiple(() =>
            {
                Assert.That(Holds(new Condition.IsShootingOrCharging(),
                    new HitRollCompleteContext(_attacker, _target, TestDice.Faces(6), 12f), _attacker), Is.True);
                Assert.That(Holds(new Condition.IsShootingOrCharging(),
                    new HitRollCompleteContext(_attacker, _target, TestDice.Faces(6), 12f, IsSpell: true), _attacker),
                    Is.False, "spell damage is not shooting");
                Assert.That(Holds(new Condition.IsShootingOrCharging(),
                    new HitRollCompleteContext(_attacker, _target, TestDice.Faces(6), 0.5f, IsMelee: true,
                        IsCharging: true), _attacker), Is.True);
                Assert.That(Holds(new Condition.IsShootingOrCharging(),
                    new HitRollCompleteContext(_attacker, _target, TestDice.Faces(6), 0.5f, IsMelee: true), _attacker),
                    Is.False, "a strike-back is neither");
            });
        }

        [Test]
        public void IsShootingOrCharging_OnTheSaveCompleteHook_ReadsTheChargeFlag_NotTheOrigin()
        {
            Assert.Multiple(() =>
            {
                Assert.That(Holds(new Condition.IsShootingOrCharging(),
                    new SaveRollCompleteContext(_attacker, _target, TestDice.Faces(2), DistanceInches: 12f), _target),
                    Is.True);
                Assert.That(Holds(new Condition.IsShootingOrCharging(),
                    new SaveRollCompleteContext(_attacker, _target, TestDice.Faces(2), IsSpell: true), _target), Is.False);
                Assert.That(Holds(new Condition.IsShootingOrCharging(),
                    new SaveRollCompleteContext(_attacker, _target, TestDice.Faces(2), IsMelee: true,
                        ChargeOriginDistanceInches: 0f, IsCharging: true), _target), Is.True,
                    "the charger's swing from base contact");
                Assert.That(Holds(new Condition.IsShootingOrCharging(),
                    new SaveRollCompleteContext(_attacker, _target, TestDice.Faces(2), IsMelee: true), _target),
                    Is.False, "a strike-back");
            });
        }

        [Test]
        public void IsShootingOrCharging_RoundTrips()
        {
            Condition condition = new Condition.IsShootingOrCharging();
            string json = JsonSerializer.Serialize(condition, RuleJson.Options);

            Assert.That(json, Does.Contain("\"kind\": \"isShootingOrCharging\""));
            Assert.That(JsonSerializer.Deserialize<Condition>(json, RuleJson.Options), Is.EqualTo(condition));
        }

        [TestCase(EHookID.Shooting_OnHitRollModifier)]
        [TestCase(EHookID.Shooting_OnHitRollComplete)]
        [TestCase(EHookID.Shooting_OnSaveRollComplete)]
        public void TheValidator_AcceptsIsShootingOrCharging_OnTheAttackHooks(EHookID hook)
        {
            Assert.That(new RuleValidator().Validate(Probe(hook, new Condition.IsShootingOrCharging())), Is.Empty);
        }

        [Test]
        public void TheValidator_RefusesIsShootingOrCharging_AtTheMoraleHook()
        {
            Assert.That(new RuleValidator().Validate(Probe(EHookID.Morale_OnPreMoraleTest,
                    new Condition.IsShootingOrCharging())).Select(v => v.MissingCapability),
                Has.Member(typeof(IHasShootChargeTarget)), "no morale rule reads it, so the morale context does not carry it");
        }

        // --- #478: attackingClosestValidTarget ------------------------------------------------------------------

        [Test]
        public void AttackingClosestValidTarget_ReadsTheEngineDecision_OnEveryAttackHook()
        {
            var closest = new Condition.AttackingClosestValidTarget();
            Assert.Multiple(() =>
            {
                Assert.That(Holds(closest, new HitRollModifierContext(_attacker, _target, 12f, ClosestValidTarget: true),
                    _attacker), Is.True);
                Assert.That(Holds(closest, new HitRollModifierContext(_attacker, _target, 12f), _attacker), Is.False,
                    "the default: not the closest");
                Assert.That(Holds(closest, new HitRollCompleteContext(_attacker, _target, TestDice.Faces(6), 0.5f,
                    IsMelee: true, IsCharging: true, ClosestValidTarget: true), _attacker), Is.True, "a charge");
                Assert.That(Holds(closest, new SaveRollCompleteContext(_attacker, _target, TestDice.Faces(1),
                    DistanceInches: 6f, ClosestValidTarget: true), _attacker), Is.True);
            });
        }

        [Test]
        public void AttackingClosestValidTarget_IsNeverTrue_ForAnAttackThatIsNotAShotOrACharge()
        {
            // A stray flag on a strike-back or a spell context must not read as "shoots/charges the closest valid target".
            var closest = new Condition.AttackingClosestValidTarget();
            Assert.Multiple(() =>
            {
                Assert.That(Holds(closest, new HitRollModifierContext(_attacker, _target, 0.5f, IsMelee: true,
                    ClosestValidTarget: true), _attacker), Is.False, "a strike-back");
                Assert.That(Holds(closest, new HitRollCompleteContext(_attacker, _target, TestDice.Faces(6), 6f,
                    IsSpell: true, ClosestValidTarget: true), _attacker), Is.False, "spell damage");
                Assert.That(Holds(closest, new SaveRollCompleteContext(_attacker, _target, TestDice.Faces(1),
                    IsMelee: true, ClosestValidTarget: true), _attacker), Is.False, "a strike-back's wounds");
            });
        }

        [Test]
        public void AttackingClosestValidTarget_RoundTrips()
        {
            Condition condition = new Condition.AttackingClosestValidTarget();
            string json = JsonSerializer.Serialize(condition, RuleJson.Options);

            Assert.That(json, Does.Contain("\"kind\": \"attackingClosestValidTarget\""));
            Assert.That(JsonSerializer.Deserialize<Condition>(json, RuleJson.Options), Is.EqualTo(condition));
        }

        [TestCase(EHookID.Shooting_OnHitRollModifier)]
        [TestCase(EHookID.Shooting_OnHitRollComplete)]
        [TestCase(EHookID.Shooting_OnSaveRollComplete)]
        public void TheValidator_AcceptsAttackingClosestValidTarget_OnTheAttackHooks(EHookID hook)
        {
            Assert.That(new RuleValidator().Validate(Probe(hook, new Condition.AttackingClosestValidTarget())), Is.Empty);
        }

        [Test]
        public void TheValidator_RefusesAttackingClosestValidTarget_WhereNoAttackIsInFlight()
        {
            Assert.That(new RuleValidator().Validate(Probe(EHookID.Movement_OnMoveActionDeclared,
                    new Condition.AttackingClosestValidTarget())).Select(v => v.MissingCapability),
                Has.Member(typeof(IHasShootChargeTarget)));
        }

        [Test]
        public void TheReaders_AreTheRulesWhoseConditionsHoldTheLeaf_InAnyPolarity_ThroughGrants()
        {
            // Brutal reads it, Enhanced Brutal reads its negation, an aura grants a reader to the unit.
            var harness = new TestRuleHarness();
            harness.Register(ClosestTarget361Definitions.ExtraHit());
            harness.Register(ClosestTarget361Definitions.EnhancedExtraHit());
            var aura = new SpecialRuleDefinition("Enhanced Brutal Aura",
                new[]
                {
                    new HookEntry(EHookID.Lifecycle_OnUnitCreated, new Condition.Always(),
                        new Effect.Aura("Enhanced Brutal"), ELifetime.UntilEndOfGame),
                },
                System.Array.Empty<ActivatedAbility>());
            harness.Register(aura);
            IUnit unit = harness.BuildUnit("P1", 1, ClosestTarget361Definitions.ExtraHit().Name);
            ((UnitData)unit).AttachRuleDefinition(new ResolvedRule(aura.Name, aura));

            Assert.That(ConditionReadership.ClosestTargetReaders(unit, harness.Resolver),
                Is.EqualTo(new[] { "Brutal", "Enhanced Brutal" }));
            Assert.That(ConditionReadership.ClosestTargetReaders(_attacker, harness.Resolver), Is.Empty);
        }

        // #478 correction 0d: "read by ..." names only what can apply. An unpicked Versatile option is not named (the pick
        // is what grants it); a made pick is (a RuleGrant token); an Enhanced rule without its base is inert.
        [Test]
        public void TheReaders_NameAPickOnlyOnceMade_AndNoInertEnhancedRule()
        {
            var harness = new TestRuleHarness();
            harness.Register(ClosestTarget361Definitions.Pick());
            harness.Register(ClosestTarget361Definitions.PickPiercing());
            harness.Register(ClosestTarget361Definitions.PickPrecision());
            harness.Register(ClosestTarget361Definitions.EnhancedPick());
            harness.Register(ClosestTarget361Definitions.EnhancedExtraHit());

            IUnit versatile = harness.BuildUnit("P1", 1, "Versatile Warrior", "Enhanced Versatile Warrior");
            Assert.That(ConditionReadership.ClosestTargetReaders(versatile, harness.Resolver), Is.Empty,
                "nothing picked yet: neither helper applies, so the Enhanced complement has no base either");
            Assert.That(ConditionReadership.ClosestTargetReaders(versatile, harness.Resolver, includeUnpickedOptions: true),
                Is.EquivalentTo(new[] { "Enhanced Versatile Warrior", "Versatile Warrior (Piercing)",
                    "Versatile Warrior (Precision)" }), "what a pick COULD make relevant (the Calculator's question)");

            versatile.Tokens.AddToken(new Token(TokenType.RuleGrant, 1, new TokenClearTrigger.ManualOnly(),
                Payload: new TokenPayload.RuleGrant("Versatile Warrior (Precision)", ELifetime.ThisActivation)));
            Assert.That(ConditionReadership.ClosestTargetReaders(versatile, harness.Resolver),
                Is.EquivalentTo(new[] { "Enhanced Versatile Warrior", "Versatile Warrior (Precision)" }), "the pick made");

            IUnit enhancedOnly = harness.BuildUnit("P1", 1, "Enhanced Brutal");
            Assert.That(ConditionReadership.ClosestTargetReaders(enhancedOnly, harness.Resolver), Is.Empty,
                "Enhanced Brutal without Brutal is inert");
        }

        private static SpecialRuleDefinition Probe(EHookID hook, Condition condition) => new("Probe",
            new[]
            {
                new HookEntry(hook, new Condition.And(condition, new Condition.MostModelsHaveThisRule()),
                    new Effect.RollModifier(ERollKind.Morale, 1), ELifetime.ThisAttack),
            },
            System.Array.Empty<ActivatedAbility>());
    }
}
