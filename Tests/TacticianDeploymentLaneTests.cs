using System;
using FDG.Ai.Tactician;
using FDG.Ai.Tactician.Resolvers;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Utilities;
using NUnit.Framework;

namespace FDG.Tests
{
    // #501 facet 7 - deployment lanes by the walk they leave and by the unit's own speed. A wall across a
    // lane costs a Slow unit more of a round than a standard one, so it gives the lane up sooner; and when a
    // lane is given up, the replacement is the lane with the shortest walk to the marker, counting the ground
    // the sideways step itself adds (the earlier rule took the nearest lane whose detour, measured from the
    // lane itself, was within tolerance - usually the same lane).
    [TestFixture]
    public class TacticianDeploymentLaneTests
    {
        private static readonly Position Marker = new Position(30f, 24f);

        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private PlayerID _player;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _player = new PlayerID(Guid.NewGuid());
            _store.Create(new ObjectiveData(Marker, _store));
        }

        // A 6"-wide wall just ahead of the lane: rounding it adds about 3", between two thirds of a Slow move (2.7") and two
        // thirds of a standard one (4").
        private void ShortWallAcrossTheLane() =>
            _store.Create(new TerrainData(ETerrainType.Impassible, new RectangularZone(27f, 33f, 15f, 17f)));

        [Test]
        public async Task StandardUnit_KeepsALaneWithASmallDetour()
        {
            ShortWallAcrossTheLane();

            var placed = await Deploy(MakeModels(4, slow: false));

            Assert.That(placed.Average(p => p.Position.x), Is.EqualTo(30f).Within(2.5f), "still on the objective lane");
        }

        [Test]
        public async Task SlowUnit_LeavesALaneAStandardUnitKeeps()
        {
            ShortWallAcrossTheLane();

            var placed = await Deploy(MakeModels(4, slow: true));

            Assert.That(Math.Abs(placed.Average(p => p.Position.x) - 30f), Is.GreaterThan(2.5f),
                "the same detour is too much of a Slow unit's move: it deploys beside the wall, not behind it");
        }

        [Test]
        public async Task SlowUnit_KeepsItsLane_WhenTheFacetIsSwitchedOff()
        {
            ShortWallAcrossTheLane();

            var placed = await Deploy(MakeModels(4, slow: true), ESetupFacet.LaneSpeed);

            Assert.That(placed.Average(p => p.Position.x), Is.EqualTo(30f).Within(2.5f));
        }

        [Test]
        public async Task ABlockedLane_IsReplacedByOneWithAShorterWalk()
        {
            // A wall from x 20 to 38 across the lane at x 30: the unit deploys past the wall's end, and its
            // walk to the marker is no longer than under the earlier rule (the nearest lane whose detour,
            // measured from the lane itself, was within tolerance).
            _store.Create(new TerrainData(ETerrainType.Impassible, new RectangularZone(20f, 38f, 15f, 17f)));

            var before = await Deploy(MakeModels(4, slow: false), ESetupFacet.LaneSpeed);
            var after = await Deploy(MakeModels(4, slow: false));

            Assert.That(after.Average(p => p.Position.x), Is.GreaterThan(38f), "past the end of the wall");
            Assert.That(WalkToMarker(after), Is.LessThanOrEqualTo(WalkToMarker(before) + 0.01f));
        }

        [Test]
        public async Task OpenTable_DeploysOnTheObjectiveLaneAsBefore()
        {
            var slow = await Deploy(MakeModels(4, slow: true));
            var standard = await Deploy(MakeModels(4, slow: false), ESetupFacet.LaneSpeed);

            Assert.That(slow.Average(p => p.Position.x), Is.EqualTo(standard.Average(p => p.Position.x)).Within(0.01f));
            Assert.That(slow.Average(p => p.Position.z), Is.EqualTo(standard.Average(p => p.Position.z)).Within(0.01f));
        }

        // --- fixtures ---

        private float WalkToMarker(List<PlacedObjectEntry<ModelData>> placed)
        {
            var from = new Position(placed.Average(p => p.Position.x), placed.Average(p => p.Position.z));
            var walls = _tableState.Terrain.Objects.Where(t => t.TerrainType.HasFlag(ETerrainType.Impassible)).ToList();
            List<Position>? route = GridPathfinder.FindPath(TerrainGridCache.Get(walls, 0.5f), walls, from, Marker, 0.5f);
            Assert.That(route, Is.Not.Null, "the deployed unit can walk to the marker");
            return RouteMetrics.Length(route!);
        }

        private async Task<List<PlacedObjectEntry<ModelData>>> Deploy(List<DataBinding<ModelData>> models,
            ESetupFacet setupOff = ESetupFacet.None)
        {
            var resolver = new TacticianPlaceObjectsResolver<ModelData>(_tableState, setupOff: setupOff);
            var zone = new RectangularZone(left: 0f, right: 48f, bottom: 0f, top: 12f);
            var reply = await resolver.Resolve(new PlaceObjectsRequest<ModelData>(
                _player, TacticianPlaceObjectsResolver<ModelData>.DeploymentTaskName, zone, models));
            return ((Selected<List<PlacedObjectEntry<ModelData>>>)reply).Value;
        }

        // A melee unit, so it deploys on the forward edge of its zone with the wall straight ahead.
        private List<DataBinding<ModelData>> MakeModels(int count, bool slow)
        {
            var models = new List<DataBinding<ModelData>>();
            for (int i = 0; i < count; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon> { new Weapon("Blade", 0f, 2, 0) },
                    new Position(0f, 0f), _store);
                models.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(_player, "U", quality: 4, defense: 4, modelBindings: models);
            if (slow) unit.AttachRuleDefinition(new ResolvedRule("Slow", CoreRuleCatalog.Slow));
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(_player, new List<DataBinding<UnitData>> { binding }));
            return models;
        }
    }
}
