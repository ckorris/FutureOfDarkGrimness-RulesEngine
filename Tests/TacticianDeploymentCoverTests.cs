using System;
using FDG.Ai.Tactician.Resolvers;
using FDG.Data;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Utilities;
using NUnit.Framework;

namespace FDG.Tests
{
    // #501 facet 2 - cover-aware deployment (the centre choice #191 A4b deferred): a deploying unit
    // steps a bounded distance off its objective lane to stand in cover, never into Dangerous ground,
    // never into a pocket it cannot walk out of, and a unit that walks to its fight never into
    // Difficult ground or far off the forward edge.
    [TestFixture]
    public class TacticianDeploymentCoverTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private PlayerID _player;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _player = new PlayerID(Guid.NewGuid());
            _store.Create(new ObjectiveData(new Position(30f, 24f), _store));
        }

        [Test]
        public async Task Shooter_StepsIntoCoverBesideItsLane()
        {
            TerrainData woods = Terrain(ETerrainType.Cover | ETerrainType.Difficult, 33f, 39f, 2f, 10f);

            var placed = await Deploy(MakeModels(4, Rifle()));

            Assert.That(ModelsIn(woods, placed), Is.EqualTo(4), "the whole squad stands in the woods");
        }

        [Test]
        public async Task Shooter_KeepsItsLane_WhenCoverIsOutOfReach()
        {
            TerrainData woods = Terrain(ETerrainType.Cover, 40f, 46f, 2f, 10f);

            var placed = await Deploy(MakeModels(4, Rifle()));

            Assert.That(ModelsIn(woods, placed), Is.EqualTo(0));
            Assert.That(placed.Average(p => p.Position.x), Is.EqualTo(30f).Within(2.5f), "still on the objective lane");
        }

        [Test]
        public async Task Shooter_RefusesDangerousCover()
        {
            TerrainData mire = Terrain(ETerrainType.Cover | ETerrainType.Dangerous, 33f, 39f, 2f, 10f);

            var placed = await Deploy(MakeModels(4, Rifle()));

            Assert.That(ModelsIn(mire, placed), Is.EqualTo(0));
        }

        [Test]
        public async Task Shooter_RefusesCoverInAWalledPocket()
        {
            // The cover sits in a pocket closed by a wall beside the lane, a wall across the front and
            // the table edge behind: standing there, nothing walks to the objective.
            TerrainData ruins = Terrain(ETerrainType.Cover, 35f, 41f, 2f, 10f);
            Terrain(ETerrainType.Impassible, 33f, 34f, 0f, 14f);
            Terrain(ETerrainType.Impassible, 33f, 72f, 12.5f, 14.5f);

            var placed = await Deploy(MakeModels(4, Rifle()));

            Assert.That(ModelsIn(ruins, placed), Is.EqualTo(0));
            Assert.That(placed.Average(p => p.Position.x), Is.EqualTo(30f).Within(2.5f), "still on the objective lane");
        }

        [Test]
        public async Task MeleeUnit_TakesOpenCoverOnTheForwardEdge()
        {
            TerrainData ruins = Terrain(ETerrainType.Cover, 33f, 39f, 8f, 12f);

            var placed = await Deploy(MakeModels(4, Blade()));

            Assert.That(ModelsIn(ruins, placed), Is.EqualTo(4));
        }

        [Test]
        public async Task MeleeUnit_StaysOutOfDifficultCover()
        {
            TerrainData woods = Terrain(ETerrainType.Cover | ETerrainType.Difficult, 33f, 39f, 8f, 12f);

            var placed = await Deploy(MakeModels(4, Blade()));

            Assert.That(ModelsIn(woods, placed), Is.EqualTo(0), "woods would cost a walker its first move");
        }

        [Test]
        public async Task MeleeUnit_DoesNotGiveUpTheForwardEdgeForCover()
        {
            TerrainData ruins = Terrain(ETerrainType.Cover, 27f, 33f, 0f, 6f);

            var placed = await Deploy(MakeModels(4, Blade()));

            Assert.That(ModelsIn(ruins, placed), Is.EqualTo(0));
            Assert.That(placed.Average(p => p.Position.z), Is.GreaterThanOrEqualTo(9f), "melee crowds the forward edge");
        }

        // The bench switch (ESetupFacet): with cover off the unit deploys as it did before facet 2.
        [Test]
        public async Task CoverSwitchedOff_ShooterKeepsItsLane()
        {
            TerrainData woods = Terrain(ETerrainType.Cover | ETerrainType.Difficult, 33f, 39f, 2f, 10f);
            var resolver = new TacticianPlaceObjectsResolver<ModelData>(_tableState,
                setupOff: FDG.Ai.Tactician.ESetupFacet.Cover);
            var reply = await resolver.Resolve(new PlaceObjectsRequest<ModelData>(_player,
                TacticianPlaceObjectsResolver<ModelData>.DeploymentTaskName,
                new RectangularZone(left: 0f, right: 48f, bottom: 0f, top: 12f), MakeModels(4, Rifle())));
            var placed = ((Selected<List<PlacedObjectEntry<ModelData>>>)reply).Value;

            Assert.That(ModelsIn(woods, placed), Is.EqualTo(0));
        }

        // Cover rarely acted and leaned negative in the 2026-12-26 benches, so the registry the bot plays with
        // leaves it off (SetupFacets.OffInPlay); the resolver built directly, as the tests above do, still takes it.
        [Test]
        public async Task CoverIsOffInPlay_TheBuiltRegistryKeepsTheShooterInItsLane()
        {
            TerrainData woods = Terrain(ETerrainType.Cover | ETerrainType.Difficult, 33f, 39f, 2f, 10f);
            var registry = FDG.Ai.Tactician.TacticianResolverRegistryFactory.Build(_tableState, _player,
                new FDG.Ai.Tactician.TacticianOptions { Seed = 1 });
            var reply = await registry.ResolveRequest<PlaceObjectsRequest<ModelData>,
                CancellableResult<List<PlacedObjectEntry<ModelData>>>>(new PlaceObjectsRequest<ModelData>(_player,
                TacticianPlaceObjectsResolver<ModelData>.DeploymentTaskName,
                new RectangularZone(left: 0f, right: 48f, bottom: 0f, top: 12f), MakeModels(4, Rifle())));
            var placed = ((Selected<List<PlacedObjectEntry<ModelData>>>)reply).Value;

            Assert.That(ModelsIn(woods, placed), Is.EqualTo(0));
        }

        // --- fixtures ---

        private TerrainData Terrain(ETerrainType type, float left, float right, float bottom, float top)
        {
            var piece = new TerrainData(type, new RectangularZone(left, right, bottom, top));
            _store.Create(piece);
            return piece;
        }

        private static int ModelsIn(ITerrain piece, List<PlacedObjectEntry<ModelData>> placed) =>
            placed.Count(e => piece.Shape.IsPointWithinZone(new Float2(e.Position.x, e.Position.z)));

        private async Task<List<PlacedObjectEntry<ModelData>>> Deploy(List<DataBinding<ModelData>> models)
        {
            var resolver = new TacticianPlaceObjectsResolver<ModelData>(_tableState);
            var zone = new RectangularZone(left: 0f, right: 48f, bottom: 0f, top: 12f);
            var reply = await resolver.Resolve(new PlaceObjectsRequest<ModelData>(
                _player, TacticianPlaceObjectsResolver<ModelData>.DeploymentTaskName, zone, models));
            return ((Selected<List<PlacedObjectEntry<ModelData>>>)reply).Value;
        }

        private static Weapon Rifle() => new Weapon("Rifle", 24f, 1, 0);
        private static Weapon Blade() => new Weapon("Blade", 0f, 2, 0);

        private List<DataBinding<ModelData>> MakeModels(int count, Weapon weapon)
        {
            var models = new List<DataBinding<ModelData>>();
            for (int i = 0; i < count; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon> { weapon }, new Position(0f, 0f), _store);
                models.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(_player, "U", quality: 4, defense: 4, modelBindings: models);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(_player, new List<DataBinding<UnitData>> { binding }));
            return models;
        }
    }
}
