using FDG.Ai.Resolvers;
using FDG.Data;
using FDG.SaveLoad;
using FDG.StageResolution.Requests;
using FDG.Stages;
using NUnit.Framework;

namespace FDG.Tests
{
    // #467 - the AI terrain placer used to take the first legal spot of a uniform draw over the whole
    // table. Chris's 2026-11-04 game: a Long wall 1.2" from a back edge, a Stream inside a deployment
    // zone, the AI's own Sunken mire in its own zone (#466). Zones are rolled after terrain, so what is
    // pinned here is side-agnostic: off the edges, in the band between the two possible zones, Dangerous
    // pieces out of both zone strips - and still a legal placement when the table leaves nothing better.
    [TestFixture]
    public class AiPlaceOneTerrainResolverTests
    {
        private const float TableW = 72f;
        private const float TableH = 48f;
        private const float ZoneDepth = GameWideConstants.DEPLOYMENT_DISTANCE_INCHES;
        private const int Seeds = 40;
        private const int PiecesPerTable = 10;

        [Test]
        public async Task SeededTables_KeepEveryPieceOffTheEdges_AndMostOfThemMidTable()
        {
            IReadOnlyList<TerrainPieceEntry> pool = DefaultTerrainPool.GetPalette();
            int placed = 0, midBand = 0;

            for (int seed = 0; seed < Seeds; seed++)
            {
                foreach ((TerrainPieceEntry template, IZone shape) in await PlaceTable(pool, seed))
                {
                    (float lx, float hx, float ly, float hy) = shape.GetAABB();
                    float cx = (lx + hx) / 2f, cy = (ly + hy) / 2f;
                    string where = $"seed {seed}: {template.Name} centre ({cx:F1},{cy:F1}) "
                        + $"x {lx:F1}-{hx:F1} y {ly:F1}-{hy:F1}";

                    Assert.That(MathF.Min(MathF.Min(cx, TableW - cx), MathF.Min(cy, TableH - cy)),
                        Is.GreaterThanOrEqualTo(3f - 0.001f), "centred in an edge strip - " + where);
                    Assert.That(MathF.Min(ly, TableH - hy), Is.GreaterThanOrEqualTo(3f - 0.001f),
                        "footprint in the dead strip by a deployment edge - " + where);
                    if (template.TerrainType.HasFlag(ETerrainType.Dangerous))
                        Assert.That(ly >= ZoneDepth && hy <= TableH - ZoneDepth, Is.True,
                            "Dangerous piece reaching into a possible deployment zone - " + where);

                    placed++;
                    if (cy >= ZoneDepth + 3f && cy <= TableH - ZoneDepth - 3f) midBand++;
                }
            }

            Assert.That(placed, Is.EqualTo(Seeds * PiecesPerTable));
            // A uniform draw puts about half the centres in this band (24 of 48 inches).
            Assert.That(midBand / (float)placed, Is.GreaterThanOrEqualTo(0.9f),
                $"only {midBand} of {placed} pieces centred in the mid-table band");
        }

        [Test]
        public async Task SeededTables_VaryBySeed()
        {
            // The scoring picks among random samples; it must not collapse every table onto one layout.
            IReadOnlyList<TerrainPieceEntry> pool = DefaultTerrainPool.GetPalette();
            var firstCentres = new HashSet<(int, int)>();
            for (int seed = 0; seed < 12; seed++)
            {
                (float lx, float hx, float ly, float hy) = (await PlaceTable(pool, seed))[0].Shape.GetAABB();
                firstCentres.Add(((int)MathF.Round((lx + hx) / 2f), (int)MathF.Round((ly + hy) / 2f)));
            }
            Assert.That(firstCentres.Count, Is.GreaterThanOrEqualTo(8),
                "twelve seeds should open on (nearly) twelve different spots");
        }

        [Test]
        public async Task CrowdedTable_StillPlacesLegally_InTheEdgeStripIfThatIsAllThereIs()
        {
            // "Unless the validator leaves no other choice": one slab covers everything except a 4" strip
            // along one long edge. The margin sampling can never succeed; the piece must still go down,
            // legally, in the strip.
            var store = GameDataStore.GameDataStoreBuilder.GetDefault();
            var slab = new TerrainData(ETerrainType.Impassible, new RectangularZone(0f, TableW, 4f, TableH));
            store.Create(slab);
            var pool = new List<TerrainPieceEntry>
            {
                new TerrainPieceEntry { Name = "Crate", TerrainType = ETerrainType.Cover,
                    Shape = new RectangularZone(0f, 2f, 0f, 2f) },
            };

            TerrainPlacementResult result = await new AiPlaceOneTerrainResolver(new TableState(store), new Random(7))
                .Resolve(new PlaceOneTerrainRequest(new PlayerID(Guid.NewGuid()), "Terrain", 0, 1, pool, TableW, TableH));

            IZone shape = Shape(pool, result);
            Assert.That(TerrainPlacementValidator.Check(shape, TableW, TableH, new List<ITerrain> { slab }),
                Is.EqualTo(TerrainPlacementValidity.Valid));
        }

        [Test]
        public void Score_PrefersMidTable_AndPunishesADangerousPieceInAZone()
        {
            var none = new List<ITerrain>();
            IZone mid = new RectangularZone(30f, 36f, 22f, 26f);
            IZone inZone = new RectangularZone(30f, 36f, 3f, 7f);

            float midScore = AiPlaceOneTerrainResolver.Score(mid, ETerrainType.Cover, TableW, TableH, none);
            float zoneScore = AiPlaceOneTerrainResolver.Score(inZone, ETerrainType.Cover, TableW, TableH, none);
            float mireInZone = AiPlaceOneTerrainResolver.Score(inZone,
                ETerrainType.Difficult | ETerrainType.Dangerous, TableW, TableH, none);

            Assert.That(midScore, Is.GreaterThan(zoneScore), "mid-table beats a deployment strip");
            Assert.That(zoneScore, Is.GreaterThan(mireInZone), "a Dangerous piece in a zone is worse still");
            // Side-agnostic: the mirror spot by the other long edge scores the same.
            IZone mirrored = new RectangularZone(30f, 36f, TableH - 7f, TableH - 3f);
            Assert.That(AiPlaceOneTerrainResolver.Score(mirrored, ETerrainType.Cover, TableW, TableH, none),
                Is.EqualTo(zoneScore).Within(0.0001f));
        }

        [Test]
        public void Score_PrefersAnOpenLane_OverStackingBehindAnEarlierPiece()
        {
            var existing = new List<ITerrain>
            {
                new TerrainData(ETerrainType.Impassible, new RectangularZone(30f, 36f, 14f, 18f)),
            };
            IZone stacked = new RectangularZone(30f, 36f, 28f, 32f);
            IZone openLane = new RectangularZone(50f, 56f, 28f, 32f);

            Assert.That(AiPlaceOneTerrainResolver.Score(openLane, ETerrainType.Cover, TableW, TableH, existing),
                Is.GreaterThan(AiPlaceOneTerrainResolver.Score(stacked, ETerrainType.Cover, TableW, TableH, existing)),
                "the piece that closes a clear run between the zones beats one behind an earlier piece");
        }

        // --- helpers ---------------------------------------------------------------------------------

        private static async Task<List<(TerrainPieceEntry Template, IZone Shape)>> PlaceTable(
            IReadOnlyList<TerrainPieceEntry> pool, int seed)
        {
            var store = GameDataStore.GameDataStoreBuilder.GetDefault();
            var tableState = new TableState(store);
            var resolver = new AiPlaceOneTerrainResolver(tableState, new Random(seed));
            var player = new PlayerID(Guid.NewGuid());
            var placed = new List<(TerrainPieceEntry, IZone)>();

            for (int i = 0; i < PiecesPerTable; i++)
            {
                TerrainPlacementResult result = await resolver.Resolve(
                    new PlaceOneTerrainRequest(player, "Terrain", i, PiecesPerTable, pool, TableW, TableH));
                TerrainPieceEntry template = pool[result.TemplateIndex];
                IZone shape = Shape(pool, result);
                Assert.That(TerrainPlacementValidator.Check(shape, TableW, TableH,
                        tableState.Terrain.Objects.ToList()),
                    Is.EqualTo(TerrainPlacementValidity.Valid), $"seed {seed}, piece {i}: illegal placement");
                store.Create(new TerrainData(template.TerrainType, shape, template.HeightInches, template.Name));
                placed.Add((template, shape));
            }
            return placed;
        }

        private static IZone Shape(IReadOnlyList<TerrainPieceEntry> pool, TerrainPlacementResult result) =>
            TerrainTemplateUtilities.TranslateToCenter(
                TerrainTemplateUtilities.Rotate(pool[result.TemplateIndex].Shape, result.RotationDegrees),
                result.Center);
    }
}
