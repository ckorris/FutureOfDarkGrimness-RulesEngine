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
    /// #474 perf: the scorer's shooting-estimate memo answers for a whole distance interval - the span between
    /// two thresholds the estimate compared its distance against (<see cref="FDG.Rules.Foundation.DistanceThresholdProbe"/>).
    /// It must give exactly what a fresh computation gives, on both sides of every threshold: a weapon's reach,
    /// and a rule's "over 9 inches" (Stealth here).
    /// </summary>
    [TestFixture]
    public class TacticianShotMemoTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private RuleEvaluator _evaluator = null!;
        private DataBinding<UnitData> _us = null!;

        // Five rifles (24") at z=10 facing three Stealth rifles (24") at z=40. Endpoints walk the gap from 30"
        // down to 4": out of reach, in reach beyond Stealth's 9", and inside it.
        private static readonly float[] EndZ = { 10f, 12f, 15.9f, 16f, 16.1f, 20f, 24f, 30.9f, 31f, 31.1f, 33f, 36f };

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            _us = Line(new PlayerID(Guid.NewGuid()), new[] { 14f, 16f, 18f, 20f, 22f }, 10f);
            DataBinding<UnitData> them = Line(new PlayerID(Guid.NewGuid()), new[] { 16.9f, 18f, 19.1f }, 40f);
            them.GetValue().AttachRuleDefinition(new ResolvedRule("Stealth", CoreRuleCatalog.Stealth));
        }

        [TearDown]
        public void TearDown() => TacticianPlanner.VerifyShotMemo = false;

        [Test]
        public void OnePlannerAcrossManyEndpoints_ScoresExactlyWhatAFreshPlannerDoes()
        {
            var shared = new TacticianPlanner(_tableState, _evaluator);
            shared.BeginActivation(_us);
            var scores = new List<float>();
            foreach (float z in EndZ)
            {
                float memoized = shared.Score(Candidate(z));

                var fresh = new TacticianPlanner(_tableState, _evaluator);
                fresh.BeginActivation(_us);
                Assert.That(memoized, Is.EqualTo(fresh.Score(Candidate(z))),
                    $"endpoint z={z}: the interval memo must not change a score");
                scores.Add(memoized);
            }
            Assert.That(scores.Distinct().Count(), Is.GreaterThan(3),
                "the endpoints must actually cross thresholds (reach, Stealth), or this proves nothing");
        }

        [Test]
        public void VerifyMode_FindsNoIntervalAnswerThatDiffersFromADirectEstimate()
        {
            TacticianPlanner.VerifyShotMemo = true;
            var planner = new TacticianPlanner(_tableState, _evaluator);
            planner.BeginActivation(_us);
            // Twice over: the second pass is all memo hits, each recomputed and compared by the verify hook.
            int before = TacticianPlanner.MemoMismatches;
            for (int pass = 0; pass < 2; pass++)
                foreach (float z in EndZ)
                    Assert.DoesNotThrow(() => planner.Score(Candidate(z)));
            Assert.That(TacticianPlanner.MemoMismatches, Is.EqualTo(before));
        }

        private static MacroAction Candidate(float endZ) =>
            new MacroAction(endZ == 10f ? EMacroIntent.Hold : EMacroIntent.AdvanceOnObjective, "test",
                EActionType.Advance, new List<ModelMoveEntry>(), EFeasibility.Reachable, new Position(18f, endZ));

        private DataBinding<UnitData> Line(PlayerID owner, float[] xs, float z)
        {
            var models = new List<DataBinding<ModelData>>(xs.Length);
            foreach (float x in xs)
            {
                var rifle = new Weapon("Rifle", rangeInches: 24f, attacks: 1, armorPenetration: 0);
                models.Add(_store.GetDataBinding<ModelData>(
                    _store.Create(new ModelData(0.5f, new List<Weapon> { rifle }, new Position(x, z), _store))));
            }
            var unit = new UnitData(owner, $"U{Guid.NewGuid().ToString()[..4]}", quality: 4, defense: 4,
                modelBindings: models);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }
    }
}
