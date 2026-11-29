using System;
using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using NUnit.Framework;

namespace FDG.Tests
{
    // #479 - the OPR 3.6.1 "haven't activated and moved" family is a plain TokenPresent read, so the #459 assumed-token
    // overlay should price it with no new condition type. Verified hook by hook here through CombatMath (the Tactician's
    // estimates and the Combat Calculator's sibling): the hit modifier (Changebound), hit complete (Guarded's +1 Defense),
    // save complete (Knightborn's 6+), the range check (Darkborn - this seam did NOT honour the overlay before #479:
    // CombatMath's per-weapon range gate read the live tokens), and the pre-morale test (Hive Bond - MoralePassChance
    // took no overlay before #479). A move candidate's "as if moved" must price exactly like the plain unit.
    [TestFixture]
    public class NotMoved361AiSeamTests
    {
        private static readonly Position Near = new(10f, 10f);
        private static readonly Position Far = new(10f, 40f);

        private GameDataStore _store = null!;
        private RuleEvaluator _evaluator = null!;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
        }

        private static readonly object[] Shapes =
        {
            new object[] { "Changebound" },
            new object[] { "Guarded" },
            new object[] { "Knightborn" },
        };

        private static SpecialRuleDefinition Shape(string name) => name switch
        {
            "Changebound" => NotMoved361Definitions.MinusHit(),
            "Guarded" => NotMoved361Definitions.PlusDefense(),
            "Knightborn" => NotMoved361Definitions.Ward(),
            "Darkborn" => NotMoved361Definitions.Shroud(),
            _ => throw new ArgumentException(name),
        };

        [TestCaseSource(nameof(Shapes))]
        public void EstimateShooting_AsMoved_PricesTheRuleAway_AsHeld_KeepsIt(string rule)
        {
            DataBinding<UnitData> shooter = MakeUnit(Near, models: 3);
            DataBinding<UnitData> bearer = MakeUnit(Far, models: 3, Shape(rule));
            DataBinding<UnitData> plain = MakeUnit(Far, models: 3);

            float held = Shoot(shooter, bearer, 12f, defenderMoved: null);
            float asMoved = Shoot(shooter, bearer, 12f, defenderMoved: true);
            float plainHeld = Shoot(shooter, plain, 12f, defenderMoved: null);

            Assert.Multiple(() =>
            {
                Assert.That(held, Is.LessThan(plainHeld - 0.0001f), $"an unmoved {rule} unit is harder to hurt");
                Assert.That(asMoved, Is.EqualTo(plainHeld).Within(0.0001f), "as if moved: exactly a plain unit");
                Assert.That(bearer.GetValue().Tokens.HasToken(TokenType.MovedThisRound), Is.False, "nothing written");
            });
        }

        [Test]
        public void EstimateShooting_TheRangeGate_HonoursTheOverlay_ForDarkborn()
        {
            // A 24" rifle at 22": an unmoved Darkborn target shrinks it to 20" (out of reach); a moved one does not.
            DataBinding<UnitData> shooter = MakeUnit(Near, models: 3);
            DataBinding<UnitData> darkborn = MakeUnit(Far, models: 3, Shape("Darkborn"));
            DataBinding<UnitData> plain = MakeUnit(Far, models: 3);

            Assert.Multiple(() =>
            {
                Assert.That(Shoot(shooter, darkborn, 22f, defenderMoved: null), Is.EqualTo(0f), "held: out of range");
                Assert.That(Shoot(shooter, darkborn, 22f, defenderMoved: true),
                    Is.EqualTo(Shoot(shooter, plain, 22f, defenderMoved: null)).Within(0.0001f),
                    "as moved: in range, priced as the plain unit");
                Assert.That(TacticalAnalysis.MaxWeaponRange(shooter.GetValue(), darkborn.GetValue(), _evaluator),
                    Is.EqualTo(20f));
                Assert.That(TacticalAnalysis.MaxWeaponRange(shooter.GetValue(), darkborn.GetValue(), _evaluator,
                    AssumedTokens.Present(darkborn.GetValue(), TokenType.MovedThisRound)), Is.EqualTo(24f),
                    "the planner's max-range shortcut reads the same assumption");
                Assert.That(TacticalAnalysis.ChargeDistanceAgainst(shooter.GetValue(), darkborn.GetValue(), _evaluator,
                        assumed: AssumedTokens.Present(darkborn.GetValue(), TokenType.MovedThisRound)),
                    Is.EqualTo(TacticalAnalysis.ChargeDistanceAgainst(shooter.GetValue(), plain.GetValue(), _evaluator)),
                    "and the charge reach against it");
            });
        }

        [Test]
        public void MoralePassChance_HonoursTheOverlay_ForHiveBond()
        {
            var tableState = new TableState(_store);
            DataBinding<UnitData> swarm = MakeUnit(Far, models: 3, NotMoved361Definitions.Morale());
            UnitData unit = swarm.GetValue();

            float held = TacticalAnalysis.MoralePassChance(tableState, _evaluator, unit, EMoraleTestCause.Shooting,
                shotFromInches: 4f);
            float asMoved = TacticalAnalysis.MoralePassChance(tableState, _evaluator, unit, EMoraleTestCause.Shooting,
                shotFromInches: 4f, assumed: AssumedTokens.Present(unit, TokenType.MovedThisRound));
            unit.Tokens.AddToken(TokenDefinitionCatalog.Create(TokenType.MovedThisRound));
            float liveMoved = TacticalAnalysis.MoralePassChance(tableState, _evaluator, unit, EMoraleTestCause.Shooting,
                shotFromInches: 4f);

            Assert.Multiple(() =>
            {
                Assert.That(held, Is.EqualTo(4f / 6f).Within(0.0001f), "Quality 4 with +1: 3+");
                Assert.That(asMoved, Is.EqualTo(3f / 6f).Within(0.0001f), "as if moved: the plain 4+");
                Assert.That(liveMoved, Is.EqualTo(asMoved).Within(0.0001f), "the live token agrees");
            });
        }

        private float Shoot(DataBinding<UnitData> attacker, DataBinding<UnitData> defender, float distance,
            bool? defenderMoved) =>
            CombatMath.EstimateShooting(_evaluator, attacker, defender,
                new AttackContext(distance, AttackerMoved: false, DefenderMoved: defenderMoved)).ExpectedWounds;

        private DataBinding<UnitData> MakeUnit(Position position, int models, SpecialRuleDefinition? rule = null)
        {
            var bindings = new System.Collections.Generic.List<DataBinding<ModelData>>();
            for (int i = 0; i < models; i++)
            {
                var model = new ModelData(0.5f,
                    new System.Collections.Generic.List<Weapon> { new Weapon("Rifle", 24f, 2, 0) },
                    new Position(position.x + i * 1.1f, position.z), _store);
                bindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(new PlayerID(Guid.NewGuid()), "Unit", quality: 4, defense: 4, modelBindings: bindings);
            if (rule != null) unit.AttachRuleDefinition(new ResolvedRule(rule.Name, rule));
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
        }
    }
}
