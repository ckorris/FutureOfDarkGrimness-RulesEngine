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
        public async Task AMinefieldOnTheWayToAMarker_SendsItToTheOtherSide()
        {
            MakeArmy(_player, Rifle());
            MakeArmy(_enemy, Rifle());
            // The marker is a little nearer the top side, but a minefield as wide as the table lies between.
            Objective(36f, 25f);
            _store.Create(new TerrainData(ETerrainType.Dangerous, new RectangularZone(0f, 72f, 30f, 34f)));

            Assert.That(await Choose(_top, _bottom), Is.SameAs(_bottom));
        }

        [Test]
        public void ARouteThroughDifficultGround_ScoresWorseThanOpenGround()
        {
            var objectives = new List<Position> { new Position(36f, 24f) };
            var zone = new RectangularZone(0f, 72f, 0f, 9f);
            var mud = new List<ITerrain>
            {
                new TerrainData(ETerrainType.Difficult, new RectangularZone(0f, 72f, 12f, 18f)),
            };

            float open = TacticianChooseDeploymentZoneResolver.ZoneScore(zone, new List<ITerrain>(), objectives, 0.5f);
            float muddy = TacticianChooseDeploymentZoneResolver.ZoneScore(zone, mud, objectives, 0.5f);

            Assert.That(muddy, Is.EqualTo(open - 3f).Within(0.3f), "6 inches of mud at half an inch each");
        }

        // The table of bench seed 90005 (2026-12-26), where the first version took the top side in all 64 games
        // and did worse for it: the top is under an inch nearer the markers on average, but a minefield sits
        // in front of the left marker and a forest in front of the centre-right one.
        [Test]
        public void BenchTable90005_BottomSideScoresHigher()
        {
            const ETerrainType wall = ETerrainType.Impassible | ETerrainType.Blocking;
            var terrain = new List<ITerrain>
            {
                new TerrainData(wall, new RectangularZone(42f, 50f, 6f, 8f)),
                new TerrainData(wall, new RectangularZone(45f, 47f, 8f, 13f)),
                new TerrainData(wall, new RectangularZone(58f, 60f, 5f, 11f)),
                new TerrainData(wall, new RectangularZone(58f, 67f, 5f, 7f)),
                new TerrainData(wall, new RectangularZone(65f, 67f, 5f, 11f)),
                new TerrainData(wall, new RectangularZone(56f, 61f, 38f, 40f)),
                new TerrainData(wall, new RectangularZone(59f, 64f, 40f, 42f)),
                new TerrainData(wall, new RectangularZone(62f, 67f, 42f, 44f)),
                new TerrainData(wall, new RectangularZone(30.4f, 36.4f, 23f, 27f)),
                new TerrainData(ETerrainType.Cover | ETerrainType.Difficult, new CircularZone(17.33f, 16.2f, 5f)),
                new TerrainData(ETerrainType.Cover | ETerrainType.Difficult, new CircularZone(52.3f, 32.47f, 5f)),
                new TerrainData(ETerrainType.Cover, new RectangularZone(23.5f, 31.5f, 19.2f, 20.2f)),
                new TerrainData(ETerrainType.Cover, new RectangularZone(37.5f, 45.5f, 38f, 39f)),
                new TerrainData(ETerrainType.Dangerous, new RectangularZone(1.6f, 7.6f, 28.3f, 34.3f)),
                new TerrainData(ETerrainType.Difficult, new RectangularZone(53.2f, 61.2f, 12.9f, 18.9f)),
            };
            var objectives = new List<Position>
            {
                new Position(3f, 18f), new Position(68f, 28f), new Position(4f, 27f), new Position(48f, 24f),
            };

            foreach (float shootingShare in new[] { 0f, 0.5f, 1f })
            {
                float bottom = TacticianChooseDeploymentZoneResolver.ZoneScore(_bottom.GetValue(), terrain, objectives, shootingShare);
                float top = TacticianChooseDeploymentZoneResolver.ZoneScore(_top.GetValue(), terrain, objectives, shootingShare);
                Assert.That(bottom, Is.GreaterThan(top), $"shooting share {shootingShare}");
            }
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

        // The plain Tactician (no search) takes the switch through the profile factory's budget argument.
        [Test]
        public async Task TacticianProfile_HonoursTheSetupSwitch()
        {
            MakeArmy(_player, Rifle());
            MakeArmy(_enemy, Rifle());
            Objective(24f, 29f);
            Objective(48f, 29f);
            var request = new ChooseDeploymentZoneRequest(_player, "Choosing a Deployment Zone",
                new List<DataBinding<RectangularZone>> { _bottom, _top }, new List<DataBinding<RectangularZone>>());

            async Task<DataBinding<RectangularZone>> Pick(FDG.Ai.Tactician.ESetupFacet off)
            {
                var registry = FDG.Ai.AiProfileFactory.BuildRegistry(FDG.Ai.EAiProfile.Tactician, _tableState, _player,
                    seed: 1, searchBudget: new FDG.Ai.Tactician.Search.UctOptions { SetupOff = off });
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
