using System;
using FDG.Ai.Tactician.Resolvers;
using FDG.Data;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Stages;
using NUnit.Framework;

namespace FDG.Tests
{
    // #501 facet 3 - a shooter deploys out of sight of the enemy guns that could reach it in round 1
    // (Chris's call: hide properly, come out when it suits you). Units that must cross the table
    // anyway keep their lane, and nothing moves when hiding gains nothing.
    [TestFixture]
    public class TacticianDeploymentHidingTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private PlayerID _player;
        private PlayerID _enemy;
        private TerrainData _wall = null!;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _player = new PlayerID(Guid.NewGuid());
            _enemy = new PlayerID(Guid.NewGuid());
            _store.Create(new ObjectiveData(new Position(30f, 24f), _store));
            // A sight-blocking wall just ahead of the zone, off to the right of the objective lane.
            _wall = new TerrainData(ETerrainType.Blocking | ETerrainType.Impassible,
                new RectangularZone(36f, 44f, 13f, 15f));
            _store.Create(_wall);
        }

        [Test]
        public async Task Shooter_HidesFromADeployedEnemyGun()
        {
            Position gun = EnemyUnit(Cannon(), new Position(30f, 40f));

            var placed = await Deploy(MakeModels(4, Rifle()));

            Assert.That(SeenFrom(gun, placed), Is.EqualTo(0), "no model in the gun's sight");
        }

        [Test]
        public async Task Shooter_HidesFromGunsTheEnemyHasYetToDeploy()
        {
            EnemyUnit(Cannon(), new Position(0f, 0f)); // not on the table yet

            var placed = await Deploy(MakeModels(4, Rifle()));

            Assert.That(placed.Average(p => p.Position.x), Is.InRange(36f, 44f), "tucked behind the wall");
            Assert.That(SeenFrom(new Position(36f, 39f), placed), Is.EqualTo(0), "unseen from the enemy edge opposite");
        }

        [Test]
        public async Task Shooter_KeepsItsLane_WhenNoEnemyGunReaches()
        {
            EnemyUnit(Rifle(range: 12f), new Position(30f, 40f));

            var placed = await Deploy(MakeModels(4, Rifle()));

            Assert.That(placed.Average(p => p.Position.x), Is.EqualTo(30f).Within(2.5f));
        }

        [Test]
        public async Task MeleeUnit_KeepsItsLane_UnderEnemyGuns()
        {
            EnemyUnit(Cannon(), new Position(30f, 40f));

            var placed = await Deploy(MakeModels(4, Blade()));

            Assert.That(placed.Average(p => p.Position.x), Is.EqualTo(30f).Within(2.5f));
            Assert.That(placed.Average(p => p.Position.z), Is.GreaterThanOrEqualTo(9f), "melee crowds the forward edge");
        }

        [Test]
        public async Task Shooter_KeepsItsLane_WhenTheOnlyHidingPlaceIsOutOfReach()
        {
            Position gun = EnemyUnit(Cannon(), new Position(4f, 40f));
            // From that corner the wall's shadow falls beyond the 12" the unit will go.
            var placed = await Deploy(MakeModels(4, Rifle()));

            Assert.That(SeenFrom(gun, placed), Is.GreaterThan(0));
            Assert.That(placed.Average(p => p.Position.x), Is.EqualTo(30f).Within(2.5f));
        }

        // The bench switch (ESetupFacet): with hiding off the shooter deploys as it did before facet 3.
        [Test]
        public async Task HidingSwitchedOff_ShooterKeepsItsLane()
        {
            EnemyUnit(Cannon(), new Position(30f, 40f));
            var resolver = new TacticianPlaceObjectsResolver<ModelData>(_tableState,
                setupOff: FDG.Ai.Tactician.ESetupFacet.Hide);
            var reply = await resolver.Resolve(new PlaceObjectsRequest<ModelData>(_player,
                TacticianPlaceObjectsResolver<ModelData>.DeploymentTaskName,
                new RectangularZone(left: 0f, right: 48f, bottom: 0f, top: 12f), MakeModels(4, Rifle())));
            var placed = ((Selected<List<PlacedObjectEntry<ModelData>>>)reply).Value;

            Assert.That(placed.Average(p => p.Position.x), Is.EqualTo(30f).Within(2.5f));
        }

        // Hiding lost games in the 2026-12-26 bench, so the registry the bot plays with leaves it off
        // (SetupFacets.OffInPlay); the resolver built directly, as the tests above do, still hides.
        [Test]
        public async Task HidingIsOffInPlay_TheBuiltRegistryKeepsTheShooterInItsLane()
        {
            EnemyUnit(Cannon(), new Position(30f, 40f));
            var registry = FDG.Ai.Tactician.TacticianResolverRegistryFactory.Build(_tableState, _player,
                new FDG.Ai.Tactician.TacticianOptions { Seed = 1 });
            var reply = await registry.ResolveRequest<PlaceObjectsRequest<ModelData>,
                CancellableResult<List<PlacedObjectEntry<ModelData>>>>(new PlaceObjectsRequest<ModelData>(_player,
                TacticianPlaceObjectsResolver<ModelData>.DeploymentTaskName,
                new RectangularZone(left: 0f, right: 48f, bottom: 0f, top: 12f), MakeModels(4, Rifle())));
            var placed = ((Selected<List<PlacedObjectEntry<ModelData>>>)reply).Value;

            Assert.That(placed.Average(p => p.Position.x), Is.EqualTo(30f).Within(2.5f));
        }

        // --- fixtures ---

        private int SeenFrom(Position watcher, List<PlacedObjectEntry<ModelData>> placed) =>
            placed.Count(e => LineOfSightUtilities.HasLineOfSight(watcher, e.Position,
                _tableState.Terrain.Objects.ToList()));

        private async Task<List<PlacedObjectEntry<ModelData>>> Deploy(List<DataBinding<ModelData>> models)
        {
            var resolver = new TacticianPlaceObjectsResolver<ModelData>(_tableState);
            var zone = new RectangularZone(left: 0f, right: 48f, bottom: 0f, top: 12f);
            var reply = await resolver.Resolve(new PlaceObjectsRequest<ModelData>(
                _player, TacticianPlaceObjectsResolver<ModelData>.DeploymentTaskName, zone, models));
            return ((Selected<List<PlacedObjectEntry<ModelData>>>)reply).Value;
        }

        private static Weapon Rifle(float range = 24f) => new Weapon("Rifle", range, 1, 0);
        private static Weapon Cannon() => new Weapon("Cannon", 36f, 3, 2);
        private static Weapon Blade() => new Weapon("Blade", 0f, 2, 0);

        private List<DataBinding<ModelData>> MakeModels(int count, Weapon weapon) =>
            MakeUnit(_player, count, weapon, new Position(0f, 0f));

        private Position EnemyUnit(Weapon weapon, Position at)
        {
            MakeUnit(_enemy, 1, weapon, at);
            return at;
        }

        private List<DataBinding<ModelData>> MakeUnit(PlayerID owner, int count, Weapon weapon, Position at)
        {
            var models = new List<DataBinding<ModelData>>();
            for (int i = 0; i < count; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon> { weapon }, at, _store);
                models.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(owner, "U", quality: 4, defense: 4, modelBindings: models);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return models;
        }
    }
}
