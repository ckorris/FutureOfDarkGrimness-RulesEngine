using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.Stages;
using FDG.Utilities;
using NUnit.Framework;

namespace FDG.Tests
{
    /// <summary>
    /// #474 phase 3e: a free move that comes AFTER the attack (Harassing - up to 3" after shooting or melee) is
    /// aimed by the planner. It went to the solo-rules fallback, which mostly declined it: a Dark Elf army was
    /// offered about 22 of these a game and stood still for nearly all of them.
    /// </summary>
    [TestFixture]
    [NonParallelizable] // flips the process-wide PostAttackMove switch
    public class TacticianPostAttackMoveTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private TacticianPlanner _planner = null!;
        private DataBinding<UnitData> _us = null!;
        private float _shipped;

        [SetUp]
        public void SetUp()
        {
            _shipped = TacticianWeights.PostAttackMove;
            TacticianWeights.PostAttackMove = 1f;
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            // Three rifles around (18, 10); an unclaimed marker 5" up the table at (18, 15) - outside the 3"
            // seizure radius from where they stand, inside it after a 3" step. A distant enemy keeps it a game.
            _us = Line(new PlayerID(Guid.NewGuid()), new[] { 16.9f, 18f, 19.1f }, 10f);
            Line(new PlayerID(Guid.NewGuid()), new[] { 16.9f, 18f, 19.1f }, 60f);
            _store.Create(new ObjectiveData(new Position(18f, 15f), _store));
            _planner = new TacticianPlanner(_tableState, new RuleEvaluator(new ProbabilisticDiceRoller()));
        }

        [TearDown]
        public void TearDown() => TacticianWeights.PostAttackMove = _shipped;

        [Test]
        public void AfterItsAttack_TheUnitStepsOntoTheMarker()
        {
            _planner.BeginActivation(_us);
            _planner.ChooseAction(new[] { ChooseActionStage.SHOOT_CHOICE_NAME, ChooseActionStage.PASS_CHOICE_NAME });
            Assume.That(_planner.LastAction, Is.Not.Null);
            // Whatever it chose above, tell the planner the attack happened the way the game does: a Shoot answer.
            _planner.ChooseAction(new[] { ChooseActionStage.SHOOT_CHOICE_NAME });

            List<Position>? goals = _planner.AimPostAttackMove(_us, 3f);
            Assert.That(goals, Is.Not.Null.And.Not.Empty, "something beats standing 5\" short of a free marker");
            Assert.That(goals![0].z, Is.GreaterThan(12f), $"the best endpoint is toward the marker, got ({goals[0].x:F1},{goals[0].z:F1})");
            Assert.That(_planner.ActiveUnit, Is.SameAs(_us), "the activation frame is put back");
        }

        [Test]
        public void BeforeItsAttack_ThePlannerMakesNoClaim()
        {
            _planner.BeginActivation(_us);
            Assert.That(_planner.AimPostAttackMove(_us, 3f), Is.Null,
                "a free move before the shot would be aimed blind to the shot - the fallback keeps it");
        }

        [Test]
        public void SwitchedOff_ThePlannerMakesNoClaim()
        {
            TacticianWeights.PostAttackMove = 0f;
            _planner.BeginActivation(_us);
            _planner.ChooseAction(new[] { ChooseActionStage.SHOOT_CHOICE_NAME });
            Assert.That(_planner.AimPostAttackMove(_us, 3f), Is.Null);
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
