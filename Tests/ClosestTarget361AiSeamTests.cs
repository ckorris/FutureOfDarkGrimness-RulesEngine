using System;
using System.Reflection;
using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using NUnit.Framework;

namespace FDG.Tests
{
    // #478 - what the estimators know about "the closest valid target". An estimate cannot see the other units, so
    // CombatMath takes the fact as an explicit input, AttackContext.IsClosestTarget, defaulting to FALSE (the bonus is
    // never assumed) - and the Tactician's shot memo must key on it, because DistanceThresholdProbe's intervals only
    // cover distances. Wiring a real value per candidate into the planner, the Calculator tick and the forecast's
    // closest marker are #480's (the item file lists them); these pin the seam they will use.
    [TestFixture]
    public class ClosestTarget361AiSeamTests
    {
        private GameDataStore _store = null!;
        private RuleEvaluator _evaluator = null!;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
        }

        [Test]
        public void TheDefault_IsNotTheClosestTarget()
        {
            Assert.That(new AttackContext(6f).IsClosestTarget, Is.False);
        }

        [Test]
        public void EstimateShooting_PricesBrutal_OnlyWhenToldTheTargetIsTheClosest()
        {
            DataBinding<UnitData> brutes = MakeUnit(new Position(10f, 10f), ClosestTarget361Definitions.ExtraHit());
            DataBinding<UnitData> target = MakeUnit(new Position(10f, 20f));

            float plain = Wounds(brutes, target, new AttackContext(6f));
            float closest = Wounds(brutes, target, new AttackContext(6f, IsClosestTarget: true));

            // 3 models x 2 attacks at Quality 4: 3 hits, plus 1/6 of 6 dice = 1 extra hit; Defense 4 halves both.
            Assert.That(plain, Is.EqualTo(1.5f).Within(0.0001f), "the default prices no bonus");
            Assert.That(closest, Is.EqualTo(2f).Within(0.0001f), "told it is the closest: Brutal's extra hits");
        }

        [Test]
        public void EstimateShooting_EnhancedBrutal_PricesTheComplement_AtTheDefault()
        {
            DataBinding<UnitData> veterans = MakeUnit(new Position(10f, 10f), ClosestTarget361Definitions.ExtraHit(),
                ClosestTarget361Definitions.EnhancedExtraHit());
            DataBinding<UnitData> target = MakeUnit(new Position(10f, 20f));

            Assert.That(Wounds(veterans, target, new AttackContext(6f)),
                Is.EqualTo(Wounds(veterans, target, new AttackContext(6f, IsClosestTarget: true))).Within(0.0001f),
                "Enhanced 'always' makes the fact irrelevant - priced once either way");
        }

        [Test]
        public void EstimateMelee_PricesTheChargeAtTheClosest_OnlyWhenTold()
        {
            DataBinding<UnitData> brutes = MakeUnit(new Position(10f, 10f), ClosestTarget361Definitions.ExtraHit());
            DataBinding<UnitData> target = MakeUnit(new Position(10f, 12f));

            float plain = CombatMath.EstimateMelee(_evaluator, brutes, target).AttackerAttack.ExpectedWounds;
            float closest = CombatMath.EstimateMelee(_evaluator, brutes, target, chargeIsClosestTarget: true)
                .AttackerAttack.ExpectedWounds;

            Assert.That(closest, Is.GreaterThan(plain + 0.0001f));
        }

        [Test]
        public void TheTacticianShotMemo_KeysOnTheClosestTargetInput()
        {
            // The interval memo (#474) reuses an estimate for every distance between two thresholds; a closest-target
            // arm is not a distance, so the key itself must carry it or a cached volley would answer for the other value.
            Type? key = typeof(TacticianPlanner).GetNestedType("ShotKey", BindingFlags.NonPublic);
            Assert.That(key, Is.Not.Null);
            Assert.That(key!.GetProperty("IsClosestTarget"), Is.Not.Null,
                "ShotKey must include AttackContext.IsClosestTarget");
        }

        private float Wounds(DataBinding<UnitData> attacker, DataBinding<UnitData> defender, AttackContext context) =>
            CombatMath.EstimateShooting(_evaluator, attacker, defender, context).ExpectedWounds;

        private DataBinding<UnitData> MakeUnit(Position position, params SpecialRuleDefinition[] rules)
        {
            var bindings = new System.Collections.Generic.List<DataBinding<ModelData>>();
            for (int i = 0; i < 3; i++)
            {
                var model = new ModelData(0.5f,
                    new System.Collections.Generic.List<Weapon>
                    {
                        new Weapon("Rifle", 24f, 2, 0), new Weapon("Blade", 0f, 2, 0),
                    },
                    new Position(position.x + i * 1.1f, position.z), _store);
                bindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(new PlayerID(Guid.NewGuid()), "Unit", quality: 4, defense: 4, modelBindings: bindings);
            foreach (SpecialRuleDefinition rule in rules) unit.AttachRuleDefinition(new ResolvedRule(rule.Name, rule));
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
        }
    }
}
