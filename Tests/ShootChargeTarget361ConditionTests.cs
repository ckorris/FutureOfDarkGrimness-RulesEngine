using System.Linq;
using System.Text.Json;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Dispatch.Contexts;
using FDG.Rules.Foundation;
using FDG.Rules.Serialization;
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

        private static SpecialRuleDefinition Probe(EHookID hook, Condition condition) => new("Probe",
            new[]
            {
                new HookEntry(hook, new Condition.And(condition, new Condition.MostModelsHaveThisRule()),
                    new Effect.RollModifier(ERollKind.Morale, 1), ELifetime.ThisAttack),
            },
            System.Array.Empty<ActivatedAbility>());
    }
}
