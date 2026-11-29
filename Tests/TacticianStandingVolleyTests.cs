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
    /// #474: a stand-still volley is worth the rifles that can take it. <see cref="TacticianPlanner.Score"/> used
    /// one centroid-to-centroid sight line for the whole unit, so a unit with most of its models behind a wall
    /// was credited a full volley as long as its CENTROID had a lane - and holding in a corner out-scored
    /// walking to an objective (2026-11-11 replay, round 1). A candidate that does not move the unit is the one
    /// case where every model's firing position is known, so it is now priced per model.
    /// </summary>
    [TestFixture]
    public class TacticianStandingVolleyTests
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

        // Our five rifles stand in a line at x = 10, 14, 18, 22, 26 (centroid x = 18); the enemy squad is at
        // (26, 30), 20-odd inches away and inside every rifle's 24". A wall along z 19-20 from x = 0 to
        // `wallEndX` sits between the two.
        private float HoldScore(float? wallEndX)
        {
            if (wallEndX is float end) Wall(0f, end, 19f, 20f);
            DataBinding<UnitData> us = Line(_us, new[] { 10f, 14f, 18f, 22f, 26f }, z: 10f);
            Line(_them, new[] { 24.9f, 26f, 27.1f }, z: 30f);
            var planner = new TacticianPlanner(_tableState, _evaluator);
            planner.BeginActivation(us);
            return planner.Score(new MacroAction(EMacroIntent.Hold, "test hold", EActionType.Advance,
                new List<ModelMoveEntry>(), EFeasibility.Reachable, new Position(18f, 10f)));
        }

        [Test]
        public void Hold_WithSomeRiflesWalledOff_IsWorthLessThanAClearVolley_ThoughTheCentroidSeesTheTarget()
        {
            float open = HoldScore(wallEndX: null);
            SetUp();
            // Wall to x = 20: the models at x = 10 and 14 have every line cut, the ones at 22 and 26 see the
            // whole squad, and the centroid (18, 10) -> (26, 30) crosses z = 19.5 at x = 21.8 - a clear lane.
            float partial = HoldScore(wallEndX: 20f);

            Assert.That(partial, Is.LessThan(open - 0.005f),
                $"two of five rifles cannot fire, so the Hold is worth less than the open-field Hold even though " +
                $"the centroid has a lane. open={open:F4} partial={partial:F4}");
        }

        [Test]
        public void Hold_BehindAWallThatCutsNoRifle_IsWorthTheClearVolley()
        {
            float open = HoldScore(wallEndX: null);
            SetUp();
            // Wall to x = 2: left of every line between the two units.
            float aside = HoldScore(wallEndX: 2f);

            Assert.That(aside, Is.EqualTo(open).Within(1e-4f),
                $"a wall off to the side cuts no model's line and must not discount the volley. " +
                $"open={open:F4} aside={aside:F4}");
        }

        private void Wall(float x0, float x1, float z0, float z1) =>
            _store.Create(new TerrainData(ETerrainType.Blocking | ETerrainType.Impassible,
                new RectangularZone(x0, x1, z0, z1)));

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
