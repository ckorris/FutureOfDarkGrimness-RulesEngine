using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.StageResolution.Requests;
using FDG.Stages;
using FDG.Utilities;
using NUnit.Framework;

namespace FDG.Tests
{
    // #466 facet (b) - the move-scorer half. Chris's 2026-11-04 game: the Strategist's Biker Sisters
    // activated in their own Sunken mire (Difficult + Dangerous), tested, then moved 3.7" sideways INSIDE
    // it and tested again next round. Two causes, both pinned here: no candidate aimed at the mire's edge
    // (every objective / enemy goal lay across more mire than the Difficult-capped 6" covers, so each
    // candidate ended in it and the any-base-overlaps cost cancelled between them), and the cost itself
    // was flat, so getting most of the unit out earned nothing.
    [TestFixture]
    public class TacticianDangerousTerrainTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private RuleEvaluator _evaluator = null!;
        private PlayerID _us;
        private PlayerID _them;
        private List<string> _decisions = null!;

        private static readonly string[] MoveShootPass =
        {
            ChooseActionStage.MOVEMENT_CHOICE_NAME, ChooseActionStage.SHOOT_CHOICE_NAME,
            ChooseActionStage.PASS_CHOICE_NAME,
        };

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            _us = new PlayerID(Guid.NewGuid());
            _them = new PlayerID(Guid.NewGuid());
            _decisions = new List<string>();
        }

        // The replay's shape: the mire against our back edge (x 13-24, z 0-10), three models standing
        // near its middle, the nearest objective straight up-table (17.4, 23.6) - 7.4" of mire away, more
        // than the 6" Difficult cap - and the enemy far off at z~40. The near edge is 4" to the left.
        private DataBinding<UnitData> MakeMireScene()
        {
            _store.Create(new TerrainData(ETerrainType.Difficult | ETerrainType.Dangerous,
                new RectangularZone(13f, 24f, 0f, 10f)));
            _store.Create(new ObjectiveData(new Position(17.4f, 23.6f), _store));
            _store.Create(new ObjectiveData(new Position(61f, 24f), _store));
            MakeUnitAt(_them, 5, Rifle(), i => new Position(34f + i * 1.1f, 42f));
            return MakeUnitAt(_us, 3, Rifle(), i => new Position(16.1f + i * 1.1f, 2.6f));
        }

        [Test]
        public void UnitInDangerousTerrain_IsOfferedAMoveThatLeavesIt()
        {
            DataBinding<UnitData> unit = MakeMireScene();

            List<MacroAction> candidates = MacroActionGenerator.Enumerate(_evaluator, _tableState, unit);

            Assert.That(candidates.Any(c => c.Intent == EMacroIntent.LeaveDangerousTerrain
                    && ModelsInDangerous(unit, c.Move) == 0),
                Is.True, "a unit standing in Dangerous terrain must get a candidate that ends clear of it\n"
                    + string.Join("\n", candidates.Select(c =>
                        $"{c.Rationale} end=({c.ProjectedCentroid.x:F1},{c.ProjectedCentroid.z:F1}) in={ModelsInDangerous(unit, c.Move)}")));
        }

        [Test]
        public void UnitInDangerousTerrain_LeavesItOnItsFirstMove()
        {
            DataBinding<UnitData> unit = MakeMireScene();
            var planner = new TacticianPlanner(_tableState, _evaluator, _decisions.Add);
            planner.BeginActivation(unit);

            string? action = planner.ChooseAction(MoveShootPass);

            Assert.That(action, Is.EqualTo(ChooseActionStage.MOVEMENT_CHOICE_NAME),
                "standing in the mire owes another test next activation - walk out\n" + DecisionTable());
            List<ModelMoveEntry>? move = planner.TakePlannedMove(unit);
            Assert.That(move, Is.Not.Null, "the movement action must carry a planned move\n" + DecisionTable());
            Assert.That(ModelsInDangerous(unit, move!), Is.EqualTo(0),
                "every base must end clear of the mire\n" + DecisionTable());
        }

        // A unit deployed flush against its own table edge (where a mire in a deployment zone catches
        // it) must still find the sideways exit: the search shifts the formation as it stands, so the edge
        // it is already touching does not rule out every direction that runs along it.
        [Test]
        public void UnitInDangerousTerrain_FlushAgainstTheTableEdge_StillFindsTheWayOut()
        {
            _store.Create(new TerrainData(ETerrainType.Difficult | ETerrainType.Dangerous,
                new RectangularZone(13f, 24f, 0f, 10f)));
            _store.Create(new ObjectiveData(new Position(17.4f, 23.6f), _store));
            MakeUnitAt(_them, 5, Rifle(), i => new Position(34f + i * 1.1f, 42f));
            DataBinding<UnitData> unit = MakeUnitAt(_us, 6, Rifle(),
                i => new Position(14.2f + (i % 3) * 1.1f, 0.5f + (i / 3) * 1.1f));

            List<MacroAction> candidates = MacroActionGenerator.Enumerate(_evaluator, _tableState, unit);

            Assert.That(candidates.Any(c => c.Intent == EMacroIntent.LeaveDangerousTerrain
                    && ModelsInDangerous(unit, c.Move) == 0),
                Is.True, "the exit along the table edge must be offered\n"
                    + string.Join("\n", candidates.Select(c => $"{c.Rationale} in={ModelsInDangerous(unit, c.Move)}")));
        }

        // The Strategist's search scores candidates by a leaf evaluator that cannot see a test owed past
        // its horizon, so the planner's cost alone did not stop it (the replay re-run). When an exit
        // exists, no MOVING candidate may end in the piece; standing still stays the planner's call.
        [Test]
        public void UnitInDangerousTerrain_WithAWayOut_HasNoMoveThatEndsInIt()
        {
            DataBinding<UnitData> unit = MakeMireScene();

            List<MacroAction> candidates = MacroActionGenerator.Enumerate(_evaluator, _tableState, unit);

            List<MacroAction> stillIn = candidates
                .Where(c => c.Intent != EMacroIntent.Hold && ModelsInDangerous(unit, c.Move) > 0).ToList();
            Assert.That(stillIn, Is.Empty, "moves that end in the mire must be dropped when an exit exists: "
                + string.Join("; ", stillIn.Select(c => c.Rationale)));
            Assert.That(candidates.Any(c => c.Intent == EMacroIntent.Hold), Is.True, "Hold is always offered");
            Assert.That(candidates.Any(c => c.Intent == EMacroIntent.AdvanceOnObjective
                    || c.Intent == EMacroIntent.RushObjective), Is.False,
                "scene check: the objective moves (6in of mire short of the edge) are the ones dropped");
        }

        // The test is owed at the unit's NEXT activation. In the last round there is none, so the mire
        // costs nothing and the unit plays its ordinary game (here: toward the objective).
        [Test]
        public void LastRound_UnitInDangerousTerrain_PlaysItsOrdinaryGame()
        {
            DataBinding<UnitData> unit = MakeMireScene();
            _store.Create(new GameProgressData(EResumeStage.MainPhase, GameWideConstants.NUMBER_OF_ROUNDS,
                new List<int>(), new List<int>(), 0, new Dictionary<int, int>(),
                new List<DataBinding<UnitData>>(), GameSettings.GetDefault()));

            List<MacroAction> candidates = MacroActionGenerator.Enumerate(_evaluator, _tableState, unit);

            Assert.That(candidates.Any(c => c.Intent == EMacroIntent.LeaveDangerousTerrain), Is.False,
                "no further activation, no further test - nothing to flee");
            Assert.That(candidates.Any(c => c.Intent == EMacroIntent.RushObjective), Is.True,
                "the objective moves are back on the list");
        }

        [Test]
        public void UnitClearOfDangerousTerrain_GetsNoLeaveCandidates()
        {
            _store.Create(new TerrainData(ETerrainType.Difficult | ETerrainType.Dangerous,
                new RectangularZone(13f, 24f, 0f, 10f)));
            _store.Create(new ObjectiveData(new Position(17.4f, 23.6f), _store));
            MakeUnitAt(_them, 5, Rifle(), i => new Position(34f + i * 1.1f, 42f));
            DataBinding<UnitData> unit = MakeUnitAt(_us, 3, Rifle(), i => new Position(30f + i * 1.1f, 2.6f));

            List<MacroAction> candidates = MacroActionGenerator.Enumerate(_evaluator, _tableState, unit);

            Assert.That(candidates.Any(c => c.Intent == EMacroIntent.LeaveDangerousTerrain), Is.False,
                "nothing to leave - keep the candidate budget lean");
        }

        [Test]
        public void FlyingUnitInDangerousTerrain_GetsNoLeaveCandidates()
        {
            DataBinding<UnitData> unit = MakeMireScene();
            unit.GetValue().AttachRuleDefinition(new ResolvedRule("Flying", CoreRuleCatalog.Flying));

            List<MacroAction> candidates = MacroActionGenerator.Enumerate(_evaluator, _tableState, unit);

            Assert.That(candidates.Any(c => c.Intent == EMacroIntent.LeaveDangerousTerrain), Is.False,
                "Flying takes no Dangerous terrain test, so it has nothing to flee");
        }

        // --- helpers (the TacticianLaneClearTests construction) --------------------------------------

        private int ModelsInDangerous(DataBinding<UnitData> unit, IReadOnlyList<ModelMoveEntry>? move) =>
            TacticalAnalysis.ModelsEndingInDangerousTerrain(unit.GetValue(), move,
                _tableState.Terrain.Objects.ToList());

        private static Weapon Rifle() => new Weapon("Rifle", rangeInches: 24f, attacks: 1, armorPenetration: 0);

        private DataBinding<UnitData> MakeUnitAt(PlayerID owner, int modelCount, Weapon weapon,
            Func<int, Position> positionFor)
        {
            var modelBindings = new List<DataBinding<ModelData>>(modelCount);
            for (int i = 0; i < modelCount; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon> { weapon }, positionFor(i), _store);
                modelBindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(owner, $"U{owner.GetHashCode() % 100}-{modelCount}", quality: 4,
                defense: 4, modelBindings: modelBindings);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }

        private string DecisionTable() =>
            _decisions.Count == 0 ? "(no decision log)" : string.Join("\n", _decisions);
    }
}
