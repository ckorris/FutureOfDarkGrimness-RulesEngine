using System;
using FDG.Ai.Tactician.Resolvers;
using FDG.Data;
using FDG.StageResolution.Requests;
using NUnit.Framework;

namespace FDG.Tests
{
    // #501 facet 1 - side choice: the roll winner picks after terrain and objectives are down, so the
    // Tactician scores each zone (objective routes, obstructed ground, cover for shooters) instead of
    // taking the first one offered.
    [TestFixture]
    public class TacticianSideChoiceTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private PlayerID _player;
        private PlayerID _enemy;
        private DataBinding<RectangularZone> _bottom = null!;
        private DataBinding<RectangularZone> _top = null!;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _player = new PlayerID(Guid.NewGuid());
            _enemy = new PlayerID(Guid.NewGuid());
            _bottom = Zone(new RectangularZone(0f, 72f, 0f, 9f));
            _top = Zone(new RectangularZone(0f, 72f, 39f, 48f));
        }

        [Test]
        public async Task SymmetricTable_KeepsTheFirstZone()
        {
            MakeArmy(_player, Rifle());
            MakeArmy(_enemy, Rifle());
            Objective(24f, 24f);
            Objective(48f, 24f);

            Assert.That(await Choose(_bottom, _top), Is.SameAs(_bottom));
            Assert.That(await Choose(_top, _bottom), Is.SameAs(_top), "a tie keeps whichever zone is offered first");
        }

        [Test]
        public async Task TakesTheSideNearerTheObjectives()
        {
            MakeArmy(_player, Rifle());
            MakeArmy(_enemy, Rifle());
            Objective(24f, 29f);
            Objective(48f, 29f);

            Assert.That(await Choose(_bottom, _top), Is.SameAs(_top));
            Assert.That(await Choose(_top, _bottom), Is.SameAs(_top), "the order offered does not decide it");
        }

        [Test]
        public async Task AWallAcrossOneSidesRoutes_SendsItToTheOtherSide()
        {
            MakeArmy(_player, Rifle());
            MakeArmy(_enemy, Rifle());
            Objective(36f, 24f);
            // Straight distances are equal; the bottom side has to walk round a 60"-wide wall.
            _store.Create(new TerrainData(ETerrainType.Impassible, new RectangularZone(6f, 66f, 14f, 16f)));

            Assert.That(await Choose(_bottom, _top), Is.SameAs(_top));
        }

        [Test]
        public async Task DangerousGroundInAZone_SendsItToTheOtherSide()
        {
            MakeArmy(_player, Rifle());
            MakeArmy(_enemy, Rifle());
            Objective(36f, 24f);
            _store.Create(new TerrainData(ETerrainType.Difficult | ETerrainType.Dangerous,
                new RectangularZone(10f, 40f, 0f, 9f)));

            Assert.That(await Choose(_bottom, _top), Is.SameAs(_top));
        }

        [Test]
        public async Task ShootingArmy_TakesTheSideWithCover()
        {
            MakeArmy(_player, Rifle());
            MakeArmy(_enemy, Blade());
            Objective(36f, 24f);
            _store.Create(new TerrainData(ETerrainType.Cover, new RectangularZone(20f, 50f, 36f, 44f)));

            Assert.That(await Choose(_bottom, _top), Is.SameAs(_top));
        }

        [Test]
        public async Task MeleeArmy_DeniesAGunlineTheCover()
        {
            MakeArmy(_player, Blade());
            MakeArmy(_enemy, Rifle());
            Objective(36f, 24f);
            _store.Create(new TerrainData(ETerrainType.Cover, new RectangularZone(20f, 50f, 36f, 44f)));

            Assert.That(await Choose(_bottom, _top), Is.SameAs(_top),
                "cover is worth nothing to us, but taking that side leaves their guns in the open");
        }

        [Test]
        public async Task MeleeArmies_IgnoreCover()
        {
            MakeArmy(_player, Blade());
            MakeArmy(_enemy, Blade());
            Objective(36f, 24f);
            _store.Create(new TerrainData(ETerrainType.Cover, new RectangularZone(20f, 50f, 36f, 44f)));

            Assert.That(await Choose(_bottom, _top), Is.SameAs(_bottom));
        }

        [Test]
        public async Task OneZoneLeft_TakesIt()
        {
            MakeArmy(_player, Rifle());
            var resolver = new TacticianChooseDeploymentZoneResolver(_tableState);
            DataBinding<RectangularZone> choice = await resolver.Resolve(new ChooseDeploymentZoneRequest(
                _player, "Choosing a Deployment Zone",
                new List<DataBinding<RectangularZone>> { _top },
                new List<DataBinding<RectangularZone>> { _bottom }));

            Assert.That(choice, Is.SameAs(_top));
        }

        // The bench switch end to end: the registry a Strategist is built with honours UctOptions.SetupOff,
        // and without it the same registry picks by the table.
        [Test]
        public async Task Registry_HonoursTheSetupSwitch()
        {
            MakeArmy(_player, Rifle());
            MakeArmy(_enemy, Rifle());
            Objective(24f, 29f);
            Objective(48f, 29f);
            var request = new ChooseDeploymentZoneRequest(_player, "Choosing a Deployment Zone",
                new List<DataBinding<RectangularZone>> { _bottom, _top }, new List<DataBinding<RectangularZone>>());

            async Task<DataBinding<RectangularZone>> Pick(FDG.Ai.Tactician.ESetupFacet off)
            {
                var registry = FDG.Ai.Tactician.TacticianResolverRegistryFactory.Build(_tableState, _player,
                    new FDG.Ai.Tactician.TacticianOptions
                    {
                        Seed = 1,
                        Search = new FDG.Ai.Tactician.Search.UctOptions { SetupOff = off },
                    });
                return await registry.ResolveRequest<ChooseDeploymentZoneRequest, DataBinding<RectangularZone>>(request);
            }

            Assert.That(await Pick(FDG.Ai.Tactician.ESetupFacet.None), Is.SameAs(_top));
            Assert.That(await Pick(FDG.Ai.Tactician.ESetupFacet.SideChoice), Is.SameAs(_bottom));
        }

        // --- fixtures ---

        private Task<DataBinding<RectangularZone>> Choose(params DataBinding<RectangularZone>[] offered)
        {
            var resolver = new TacticianChooseDeploymentZoneResolver(_tableState);
            return resolver.Resolve(new ChooseDeploymentZoneRequest(_player, "Choosing a Deployment Zone",
                offered.ToList(), new List<DataBinding<RectangularZone>>()));
        }

        private DataBinding<RectangularZone> Zone(RectangularZone zone) =>
            _store.GetDataBinding<RectangularZone>(_store.Create(zone));

        private void Objective(float x, float z) => _store.Create(new ObjectiveData(new Position(x, z), _store));

        private static Weapon Rifle() => new Weapon("Rifle", 24f, 1, 0);
        private static Weapon Blade() => new Weapon("Blade", 0f, 2, 0);

        private void MakeArmy(PlayerID owner, Weapon weapon)
        {
            var models = new List<DataBinding<ModelData>>();
            for (int i = 0; i < 5; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon> { weapon },
                    new Position(10f + i, 5f), _store);
                models.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(owner, "Army", quality: 4, defense: 4, modelBindings: models);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
        }
    }
}
