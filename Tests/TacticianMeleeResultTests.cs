using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.StageResolution.Requests;
using FDG.Utilities;
using NUnit.Framework;

namespace FDG.Tests
{
    /// <summary>
    /// #474 phase 3a (Chris: "is it the mechanisms, not the weights?"): a charge is priced for the melee's
    /// RESULT, not only its wound exchange. The loser - whoever took more wounds this activation - tests
    /// Morale; a failure Routs a unit at half strength or less and leaves any other Shaken. The engine has
    /// done that since #419; <see cref="TacticianPlanner.Score"/> read none of it.
    /// </summary>
    [TestFixture]
    [NonParallelizable] // sets the process-wide MeleeResult weight
    public class TacticianMeleeResultTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private RuleEvaluator _evaluator = null!;
        private float _shipped;

        [SetUp]
        public void SetUp() => _shipped = TacticianWeights.MeleeResult;

        [TearDown]
        public void TearDown() => TacticianWeights.MeleeResult = _shipped;

        // Five swordsmen (3 attacks each, Quality 3) charge a ten-model Quality 5 mob of which `mobAlive` still
        // stand, 4" away. The score of that reachable charge.
        private float ChargeScore(int mobAlive, float weight)
        {
            TacticianWeights.MeleeResult = weight;
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            DataBinding<UnitData> us = Squad(new PlayerID(Guid.NewGuid()), 5, 5, z: 10f, quality: 3, attacks: 3);
            DataBinding<UnitData> mob = Squad(new PlayerID(Guid.NewGuid()), 10, mobAlive, z: 15f, quality: 5, attacks: 1);
            var planner = new TacticianPlanner(_tableState, _evaluator);
            planner.BeginActivation(us);
            return planner.Score(new MacroAction(EMacroIntent.ChargeToContact, "test", EActionType.Charge,
                new List<ModelMoveEntry>(), EFeasibility.Reachable, new Position(18f, 14f), TargetEnemy: mob.GetValue()));
        }

        [Test]
        public void ChargingAMobThatWillLoseAndTest_IsWorthMoreThanTheWoundsAlone()
        {
            float woundsOnly = ChargeScore(mobAlive: 10, weight: 0f);
            float withResult = ChargeScore(mobAlive: 10, weight: 1f);
            Assert.That(withResult, Is.GreaterThan(woundsOnly + 0.005f),
                $"the mob takes more wounds than it deals and tests on 5+. woundsOnly={woundsOnly:F4} withResult={withResult:F4}");
        }

        [Test]
        public void LosingCosts_TheWholeRemainder_AtHalfStrength_AndAShakenShare_AboveIt()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            UnitData atHalf = Squad(new PlayerID(Guid.NewGuid()), 10, 4, z: 10f, quality: 4, attacks: 1).GetValue();
            UnitData fresh = Squad(new PlayerID(Guid.NewGuid()), 10, 10, z: 20f, quality: 4, attacks: 1).GetValue();

            // Four of ten standing, one more falls, the test is failed half the time: Rout takes the other three.
            Assert.That(TacticianPlanner.MeleeLossShare(atHalf, woundsTaken: 1f, passChance: 0.5f),
                Is.EqualTo(0.5f * 0.75f).Within(0.0001f));
            // Ten standing, one falls: nowhere near half, so a failure only Shakes the nine left.
            Assert.That(TacticianPlanner.MeleeLossShare(fresh, woundsTaken: 1f, passChance: 0.5f),
                Is.EqualTo(0.5f * 0.9f * TacticianWeights.ShakenValue).Within(0.001f));
            // Wiped out by the wounds themselves: the exchange already paid for all of it.
            Assert.That(TacticianPlanner.MeleeLossShare(atHalf, woundsTaken: 4f, passChance: 0f), Is.EqualTo(0f));
            // A unit that cannot fail loses nothing by losing.
            Assert.That(TacticianPlanner.MeleeLossShare(atHalf, woundsTaken: 1f, passChance: 1f), Is.EqualTo(0f));

            Assert.That(TacticianPlanner.WoundsToHalfStrength(atHalf), Is.EqualTo(0f));
            Assert.That(TacticianPlanner.WoundsToHalfStrength(fresh), Is.EqualTo(5f).Within(0.0001f));
        }

        // #474 phase 3b: ten Quality 5 models stand 6" from five Quality 3 swordsmen with two attacks each - inside
        // their charge reach, and a fight we lose without being wiped out. The score of holding there, with the receiving-side result priced or not.
        private float HoldInChargeReach(float weight)
        {
            float shipped = TacticianWeights.ChargedResult;
            try
            {
                TacticianWeights.ChargedResult = weight;
                _store = GameDataStore.GameDataStoreBuilder.GetDefault();
                _tableState = new TableState(_store);
                _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
                DataBinding<UnitData> us = Squad(new PlayerID(Guid.NewGuid()), 10, 10, z: 10f, quality: 5, attacks: 1);
                Squad(new PlayerID(Guid.NewGuid()), 5, 5, z: 17f, quality: 3, attacks: 2);
                var planner = new TacticianPlanner(_tableState, _evaluator);
                planner.BeginActivation(us);
                return planner.Score(new MacroAction(EMacroIntent.Hold, "test", EActionType.Hold,
                    new List<ModelMoveEntry>(), EFeasibility.Reachable, new Position(15.2f, 10f)));
            }
            finally { TacticianWeights.ChargedResult = shipped; }
        }

        [Test]
        public void StandingWhereAMobCanChargeAndBreakUs_CostsMoreThanItsWounds()
        {
            float woundsOnly = HoldInChargeReach(0f);
            float withResult = HoldInChargeReach(1f);
            Assert.That(withResult, Is.LessThan(woundsOnly - 0.002f),
                $"we lose that melee and test on 5+. woundsOnly={woundsOnly:F4} withResult={withResult:F4}");
        }

        [Test]
        public void WinChance_ATieTestsNobody_AndFearDecidesAScratchFight()
        {
            Assert.That(TacticianPlanner.MeleeWinChance(0f, 0.05f, 0.05f), Is.LessThan(0.1f),
                "two units that barely wound each other mostly tie");
            Assert.That(TacticianPlanner.MeleeWinChance(2f, 0.05f, 0.05f), Is.GreaterThan(0.95f),
                "Fear(2) wins the same fight");
            Assert.That(TacticianPlanner.MeleeWinChance(3f, 5f, 2f) + TacticianPlanner.MeleeWinChance(-3f, 5f, 2f),
                Is.LessThanOrEqualTo(1f), "winning and losing cannot both happen");
        }

        [Test]
        public void NormalCdf_MatchesTheTable()
        {
            Assert.That(TacticianPlanner.NormalCdf(0f), Is.EqualTo(0.5f).Within(0.0001f));
            Assert.That(TacticianPlanner.NormalCdf(1f), Is.EqualTo(0.8413f).Within(0.0005f));
            Assert.That(TacticianPlanner.NormalCdf(-1.96f), Is.EqualTo(0.025f).Within(0.0005f));
        }

        private DataBinding<UnitData> Squad(PlayerID owner, int size, int alive, float z, int quality, int attacks)
        {
            var models = new List<DataBinding<ModelData>>(size);
            for (int i = 0; i < size; i++)
            {
                var blade = new Weapon("Blade", rangeInches: 0f, attacks: attacks, armorPenetration: 0);
                var model = new ModelData(0.5f, new List<Weapon> { blade }, new Position(13f + i * 1.1f, z), _store);
                DataBinding<ModelData> binding_ = _store.GetDataBinding<ModelData>(_store.Create(model));
                if (i >= alive) binding_.GetValue().DealWounds(binding_.GetValue().TotalWounds);
                models.Add(binding_);
            }
            var unit = new UnitData(owner, $"U{Guid.NewGuid().ToString()[..4]}", quality: quality, defense: 5,
                modelBindings: models);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }
    }
}
