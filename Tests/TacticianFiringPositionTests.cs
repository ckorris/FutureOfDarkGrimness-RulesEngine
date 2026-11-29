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
    /// #474 slice 2b (Chris): a move is paid for the firing position it reaches, not only for the volley it
    /// takes this activation. <see cref="TacticianPlanner.Score"/> priced the enemy's projected threat to us
    /// next round but never our own next-round shot, so walking into range of an approaching enemy scored
    /// below standing still out of range.
    /// </summary>
    [TestFixture]
    public class TacticianFiringPositionTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private RuleEvaluator _evaluator = null!;

        // Five rifles (24") around (18, 10); three enemy rifles at (18, 52), 42" away. Nobody shoots this
        // activation from anywhere within an advance. With no markers the enemy is projected a 12" rush
        // toward us, to (18, 40): 30" from where we stand, 24" from 6" forward.
        private float Score(float endZ)
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            DataBinding<UnitData> us = Line(new PlayerID(Guid.NewGuid()), new[] { 14f, 16f, 18f, 20f, 22f }, 10f);
            Line(new PlayerID(Guid.NewGuid()), new[] { 16.9f, 18f, 19.1f }, 52f);
            var planner = new TacticianPlanner(_tableState, _evaluator);
            planner.BeginActivation(us);
            bool hold = endZ == 10f;
            return planner.Score(new MacroAction(hold ? EMacroIntent.Hold : EMacroIntent.AdvanceOnObjective, "test",
                EActionType.Advance, new List<ModelMoveEntry>(), EFeasibility.Reachable, new Position(18f, endZ)));
        }

        [Test]
        public void AdvancingIntoRangeOfWhereTheEnemyWillStand_BeatsHoldingOutOfRange()
        {
            float hold = Score(10f);
            float forward = Score(16f);
            Assert.That(forward, Is.GreaterThan(hold + 0.005f),
                $"6\" forward puts the projected enemy inside rifle range for next round. hold={hold:F4} forward={forward:F4}");
        }

        [Test]
        public void AdvancingAwayFromTheEnemy_EarnsNoFiringPosition()
        {
            float forward = Score(16f);
            float back = Score(4f);
            Assert.That(forward, Is.GreaterThan(back + 0.005f), $"forward={forward:F4} back={back:F4}");
        }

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
