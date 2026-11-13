using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using FDG.StageResolution.Requests;
using FDG.Utilities;
using NUnit.Framework;

namespace FDG.Tests
{
    /// <summary>
    /// #474 phase 3c: a volley is priced for the Morale Test it forces. Shooting that leaves a unit at half
    /// strength or less makes it test, and a failure Shakes it; the move / action scorer valued the volley on
    /// its wounds alone (only the target pick knew, through MoraleBreakBonus).
    /// </summary>
    [TestFixture]
    [NonParallelizable] // sets the process-wide ShootingMorale weight
    public class TacticianShootingMoraleTests
    {
        private GameDataStore _store = null!;
        private float _shipped;

        [SetUp]
        public void SetUp() => _shipped = TacticianWeights.ShootingMorale;

        [TearDown]
        public void TearDown() => TacticianWeights.ShootingMorale = _shipped;

        // Five rifles hold and fire at a ten-model Quality 5 mob 20" away of which `alive` still stand.
        private float HoldScore(int alive, float weight)
        {
            TacticianWeights.ShootingMorale = weight;
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            var tableState = new TableState(_store);
            var evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            DataBinding<UnitData> us = Squad(new PlayerID(Guid.NewGuid()), 5, 5, 10f, quality: 3);
            Squad(new PlayerID(Guid.NewGuid()), 10, alive, 30f, quality: 5);
            var planner = new TacticianPlanner(tableState, evaluator);
            planner.BeginActivation(us);
            return planner.Score(new MacroAction(EMacroIntent.Hold, "test", EActionType.Hold,
                new List<ModelMoveEntry>(), EFeasibility.Reachable, new Position(15.2f, 10f)));
        }

        [Test]
        public void AVolleyThatBringsTheTargetToHalf_IsWorthMoreThanItsWounds()
        {
            // Six of ten standing: one casualty puts the mob at half strength and makes it test on 5+.
            float woundsOnly = HoldScore(alive: 6, weight: 0f);
            float withTest = HoldScore(alive: 6, weight: 1f);
            Assert.That(withTest, Is.GreaterThan(woundsOnly + 0.002f), $"woundsOnly={woundsOnly:F4} withTest={withTest:F4}");
        }

        [Test]
        public void AVolleyThatLeavesTheTargetWellAboveHalf_GainsLittle()
        {
            // Ten of ten standing: five rifles would have to fell five models for a test to be due. The spread is
            // an approximation, so the tail is not exactly zero - but it is a fraction of the near-half case.
            float gainFresh = HoldScore(10, 1f) - HoldScore(10, 0f);
            float gainNearHalf = HoldScore(6, 1f) - HoldScore(6, 0f);
            Assert.That(gainFresh, Is.LessThan(gainNearHalf * 0.4f), $"fresh +{gainFresh:F4}, near half +{gainNearHalf:F4}");
        }

        [Test]
        public void BreakShare_NeedsTheTest_AndAUnitThatCanStillBeShaken()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            UnitData atHalf = Squad(new PlayerID(Guid.NewGuid()), 10, 5, 10f, quality: 4).GetValue();
            UnitData fresh = Squad(new PlayerID(Guid.NewGuid()), 10, 10, 20f, quality: 4).GetValue();
            UnitData shaken = Squad(new PlayerID(Guid.NewGuid()), 10, 5, 30f, quality: 4).GetValue();
            shaken.Tokens.AddToken(new Token(TokenType.Shaken, 1, new TokenClearTrigger.ManualOnly()));

            // Already at half: two wounds almost surely include one, the test fails half the time, three remain.
            Assert.That(TacticianPlanner.ShootingBreakShare(atHalf, wounds: 2f, passChance: 0.5f),
                Is.EqualTo((1f - MathF.Exp(-2f)) * 0.5f * 0.6f * TacticianWeights.ShakenValue).Within(0.0001f));
            Assert.That(TacticianPlanner.ShootingBreakShare(fresh, wounds: 1f, passChance: 0.5f), Is.LessThan(0.001f),
                "one wound on ten models is nowhere near half strength");
            Assert.That(TacticianPlanner.ShootingBreakShare(shaken, 2f, 0f), Is.EqualTo(0f), "already Shaken");
            Assert.That(TacticianPlanner.ShootingBreakShare(atHalf, 5f, 0f), Is.EqualTo(0f), "destroyed by the wounds");
            Assert.That(TacticianPlanner.ShootingBreakShare(atHalf, 2f, 1f), Is.EqualTo(0f), "cannot fail");
        }

        [Test]
        public void MeleeLoss_AnAlreadyShakenLoser_OnlyCountsTheRout()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            UnitData shaken = Squad(new PlayerID(Guid.NewGuid()), 10, 10, 10f, quality: 4).GetValue();
            shaken.Tokens.AddToken(new Token(TokenType.Shaken, 1, new TokenClearTrigger.ManualOnly()));
            Assert.That(TacticianPlanner.MeleeLossShare(shaken, woundsTaken: 1f, passChance: 0f), Is.LessThan(0.001f),
                "ten standing, one falls: no Rout, and Shaken twice is still Shaken");
        }

        private DataBinding<UnitData> Squad(PlayerID owner, int size, int alive, float z, int quality)
        {
            var models = new List<DataBinding<ModelData>>(size);
            for (int i = 0; i < size; i++)
            {
                var rifle = new Weapon("Rifle", rangeInches: 24f, attacks: 1, armorPenetration: 0);
                DataBinding<ModelData> model = _store.GetDataBinding<ModelData>(_store.Create(
                    new ModelData(0.5f, new List<Weapon> { rifle }, new Position(13f + i * 1.1f, z), _store)));
                if (i >= alive) model.GetValue().DealWounds(model.GetValue().TotalWounds);
                models.Add(model);
            }
            var unit = new UnitData(owner, $"U{Guid.NewGuid().ToString()[..4]}", quality: quality, defense: 5,
                modelBindings: models);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }
    }
}
