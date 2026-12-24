using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using NUnit.Framework;

namespace FDG.Tests
{
    // #191 Phase D (2026-12-24): PlainCases detectors. Measurement only so far - the last-round audit
    // names the markers a unit could still put a body on and whether the chosen move does.
    [TestFixture]
    public class TacticianPlainCasesTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private RuleEvaluator _evaluator = null!;
        private PlayerID _us;
        private PlayerID _them;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            _us = new PlayerID(Guid.NewGuid());
            _them = new PlayerID(Guid.NewGuid());
        }

        [Test]
        public void LastRound_AMarkerInRushReachIsOpen_AndTheAuditSaysWhetherTheMoveTakesIt()
        {
            DataBinding<UnitData> walker = MakeUnit(_us, 3, 10f, 10f);
            MakeUnit(_them, 3, 70f, 44f);
            Marker(10f, 20f);
            Marker(10f, 46f); // out of reach
            SetRound(GameWideConstants.NUMBER_OF_ROUNDS);

            List<ObjectiveProjection> open = PlainCases.LastRoundOpenMarkers(_tableState, _evaluator, walker.GetValue(), _us);
            Assert.That(open, Has.Count.EqualTo(1));
            Assert.That(open[0].Objective.Position.z, Is.EqualTo(20f));

            List<MacroAction> candidates = MacroActionGenerator.Enumerate(_evaluator, _tableState, walker);
            MacroAction rush = candidates.First(c => c.Intent == EMacroIntent.RushObjective);
            MacroAction hold = candidates.First(c => c.Intent == EMacroIntent.Hold);
            Assert.That(PlainCases.AuditLastRound(_tableState, _evaluator, walker, _us, rush),
                Does.Contain("offered=yes why=- took=yes").And.Contain("enemyLeft=1"));
            Assert.That(PlainCases.AuditLastRound(_tableState, _evaluator, walker, _us, hold), Does.Contain("took=no"));
        }

        [Test]
        public void NothingIsOpen_BeforeTheLastRound_OrOnAMarkerTheUnitAlreadyStandsOn()
        {
            DataBinding<UnitData> walker = MakeUnit(_us, 3, 10f, 10f);
            MakeUnit(_them, 3, 70f, 44f);
            Marker(10f, 20f);
            SetRound(GameWideConstants.NUMBER_OF_ROUNDS - 1);
            Assert.That(PlainCases.LastRoundOpenMarkers(_tableState, _evaluator, walker.GetValue(), _us), Is.Empty);
            Assert.That(PlainCases.AuditLastRound(_tableState, _evaluator, walker, _us, null), Is.Null);

            SetRound(GameWideConstants.NUMBER_OF_ROUNDS);
            Marker(10f, 11f); // the unit is standing on this one
            List<ObjectiveProjection> open = PlainCases.LastRoundOpenMarkers(_tableState, _evaluator, walker.GetValue(), _us);
            Assert.That(open.Select(p => p.Objective.Position.z), Is.EquivalentTo(new[] { 20f }));
        }

        // The planner's routes were terrain-only: an enemy in the lane failed validation and the ladder
        // halved the move. With RouteAroundUnits the candidate goes around and arrives.
        [Test]
        public void AnEnemyInTheLane_StallsTheRush_UnlessTheRouteGoesAroundUnits()
        {
            DataBinding<UnitData> walker = MakeUnit(_us, 1, 10f, 10f);
            MakeUnit(_them, 4, 9.5f, 15f); // a 2x2 block squarely between the walker and the marker
            ObjectiveData marker = Marker(10f, 21f);

            MacroAction Rush(bool around) => MacroActionGenerator.Enumerate(_evaluator, _tableState, walker,
                    candidateBudget: 1000, routeAroundUnits: around)
                .First(c => c.Intent == EMacroIntent.RushObjective && ReferenceEquals(c.TargetObjective, marker));

            MacroAction shipped = Rush(around: false);
            MacroAction routed = Rush(around: true);

            Assert.That(TacticalAnalysis.MinEndBaseEdgeDistanceToPoint(shipped.Move, marker.Position),
                Is.GreaterThan(TacticalAnalysis.ObjectiveSeizureRadiusInches), "terrain-only route stalls behind the block");
            Assert.That(TacticalAnalysis.MinEndBaseEdgeDistanceToPoint(routed.Move, marker.Position),
                Is.LessThanOrEqualTo(TacticalAnalysis.ObjectiveSeizureRadiusInches), "the detour arrives");
            Assert.That(routed.Feasibility, Is.EqualTo(EFeasibility.Reachable));
        }

        [Test]
        public void AClearLane_IsTheSameMove_WithOrWithoutRoutingAroundUnits()
        {
            DataBinding<UnitData> walker = MakeUnit(_us, 3, 10f, 10f);
            MakeUnit(_them, 3, 40f, 30f);
            Marker(10f, 21f);

            List<MacroAction> shipped = MacroActionGenerator.Enumerate(_evaluator, _tableState, walker, candidateBudget: 1000);
            List<MacroAction> routed = MacroActionGenerator.Enumerate(_evaluator, _tableState, walker,
                candidateBudget: 1000, routeAroundUnits: true);

            Assert.That(routed.Select(c => (c.Rationale, c.ProjectedCentroid.x, c.ProjectedCentroid.z)),
                Is.EqualTo(shipped.Select(c => (c.Rationale, c.ProjectedCentroid.x, c.ProjectedCentroid.z))));
        }

        private void SetRound(int round)
        {
            var progress = new GameProgressData(EResumeStage.MainPhase, round,
                new List<int>(), new List<int>(), 0, new Dictionary<int, int>(),
                new List<DataBinding<UnitData>>(), GameSettings.GetDefault());
            GameProgressUtilities.WriteProgress(_store, progress);
        }

        private ObjectiveData Marker(float x, float z)
        {
            var marker = new ObjectiveData(new Position(x, z), _store);
            _store.Create(marker);
            return marker;
        }

        private DataBinding<UnitData> MakeUnit(PlayerID owner, int modelCount, float atX, float atZ)
        {
            var weapon = new Weapon("Rifle", rangeInches: 24f, attacks: 1, armorPenetration: 0);
            var modelBindings = new List<DataBinding<ModelData>>(modelCount);
            for (int i = 0; i < modelCount; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon> { weapon },
                    new Position(atX + (i % 2) * 1.1f, atZ + (i / 2) * 1.1f), _store);
                modelBindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(owner, $"U{owner}_{atX}_{atZ}", 4, 4, modelBindings: modelBindings);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }
    }
}
