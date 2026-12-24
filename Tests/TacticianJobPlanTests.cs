using FDG.Ai.Tactician;
using FDG.Ai.Tactician.Search;
using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using NUnit.Framework;

namespace FDG.Tests
{
    // #191 plan layer (2026-12-24): every unit gets one marker job (JobPlan), the scorer credits a
    // candidate for progress on it and charges for replies beyond the worst one, lanes point at the
    // job, and an optional leaf term reads job closeness. All of it is off unless PlanOptions is set.
    [TestFixture]
    public class TacticianJobPlanTests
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

        [Test]
        public void AUnitOnAMarker_Holds_AndTheOtherIsSentToTheFreeMarker()
        {
            DataBinding<UnitData> holder = MakeUnit(_us, 3, 20f, 20f);
            DataBinding<UnitData> walker = MakeUnit(_us, 3, 22f, 14f);
            MakeUnit(_them, 3, 60f, 20f);
            ObjectiveData near = Marker(20f, 20f);
            ObjectiveData far = Marker(30f, 14f);

            JobPlan plan = JobPlan.Build(_tableState, _evaluator, _us);

            UnitJob held = plan.JobOf(holder.GetValue());
            Assert.That(held.Kind, Is.EqualTo(EUnitJob.Hold));
            Assert.That(held.Objective, Is.SameAs(near));
            // The walker stands nearer the held marker than the free one; the crowd cost sends it on.
            UnitJob sent = plan.JobOf(walker.GetValue());
            Assert.That(sent.Kind, Is.EqualTo(EUnitJob.Take));
            Assert.That(sent.Objective, Is.SameAs(far));
        }

        [Test]
        public void AJobIsKeptAsTheUnitWalksTowardIt()
        {
            DataBinding<UnitData> walker = MakeUnit(_us, 3, 10f, 10f);
            MakeUnit(_them, 3, 60f, 40f);
            ObjectiveData left = Marker(10f, 22f);
            Marker(23f, 10f);
            Assert.That(JobPlan.Build(_tableState, _evaluator, _us).JobOf(walker.GetValue()).Objective, Is.SameAs(left));

            MoveTo(walker, 10f, 15f);

            UnitJob after = JobPlan.Build(_tableState, _evaluator, _us).JobOf(walker.GetValue());
            Assert.That(after.Objective, Is.SameAs(left), "a unit nearer its marker than before keeps that marker");
        }

        [Test]
        public void Progress_PaysAFullStrideTheSameNearOrFar_AndChargesForLeaving()
        {
            Assert.That(JobPlan.Progress(gapNow: 40f, gapEnd: 28f, rush: 12f), Is.EqualTo(1f).Within(1e-5f));
            Assert.That(JobPlan.Progress(gapNow: 5f, gapEnd: 0f, rush: 12f), Is.EqualTo(1f).Within(1e-5f));
            Assert.That(JobPlan.Progress(gapNow: 40f, gapEnd: 34f, rush: 12f), Is.EqualTo(0.5f).Within(1e-5f));
            Assert.That(JobPlan.Progress(gapNow: 40f, gapEnd: 52f, rush: 12f), Is.EqualTo(-0.5f).Within(1e-5f));
            Assert.That(JobPlan.Progress(gapNow: 0f, gapEnd: 0f, rush: 12f), Is.EqualTo(1f));
            Assert.That(JobPlan.Progress(gapNow: 0f, gapEnd: 6f, rush: 12f), Is.EqualTo(-0.5f));
        }

        [Test]
        public void TheScorer_CreditsTheMoveTowardTheJob_OnlyWhenThePlanIsOn()
        {
            DataBinding<UnitData> walker = MakeUnit(_us, 3, 10f, 10f);
            MakeUnit(_them, 3, 70f, 44f);
            Marker(10f, 30f);

            var plain = new TacticianPlanner(_tableState, _evaluator);
            var planned = new TacticianPlanner(_tableState, _evaluator) { Plan = new PlanOptions(PriorWeight: 1f) };
            plain.BeginActivation(walker);
            planned.BeginActivation(walker);

            List<MacroAction> candidates = MacroActionGenerator.Enumerate(_evaluator, _tableState, walker);
            MacroAction rush = candidates.First(c => c.Intent == EMacroIntent.RushObjective);
            MacroAction hold = candidates.First(c => c.Intent == EMacroIntent.Hold);

            plain.Score(rush);
            Assert.That(plain.LastScoreTerms.Job, Is.EqualTo(0f), "off by default");
            planned.Score(rush);
            Assert.That(planned.LastScoreTerms.Job, Is.GreaterThan(0.9f), "a full rush at the job marker is a full stride");
            planned.Score(hold);
            Assert.That(planned.LastScoreTerms.Job, Is.EqualTo(0f), "standing still makes no progress");
        }

        [Test]
        public void TheScorer_ChargesForTheSecondGunOnTheEndpoint()
        {
            DataBinding<UnitData> ours = MakeUnit(_us, 3, 10f, 10f);
            MakeUnit(_them, 5, 10f, 26f);
            var planned = new TacticianPlanner(_tableState, _evaluator) { Plan = new PlanOptions(PriorWeight: 0f) };
            planned.BeginActivation(ours);
            MacroAction hold = MacroActionGenerator.Enumerate(_evaluator, _tableState, ours)
                .First(c => c.Intent == EMacroIntent.Hold);
            planned.Score(hold);
            Assert.That(planned.LastScoreTerms.Focus, Is.EqualTo(0f).Within(1e-6f), "one enemy: the worst reply is the only one");

            MakeUnit(_them, 5, 18f, 24f);
            planned.BeginActivation(ours);
            hold = MacroActionGenerator.Enumerate(_evaluator, _tableState, ours).First(c => c.Intent == EMacroIntent.Hold);
            planned.Score(hold);
            Assert.That(planned.LastScoreTerms.Focus, Is.LessThan(0f), "a second gun in reach is charged on top");
        }

        [Test]
        public void Lanes_PointAtTheJobMarker_AndAHolderOwnsNone()
        {
            DataBinding<UnitData> self = MakeUnit(_us, 3, 40f, 10f);
            DataBinding<UnitData> walker = MakeUnit(_us, 3, 10f, 10f);
            DataBinding<UnitData> holder = MakeUnit(_us, 3, 30f, 30f);
            MakeUnit(_them, 3, 60f, 10f); // the enemy mass lies along +x; the walker's job along +z
            Marker(10f, 30f);
            Marker(30f, 30f);
            JobPlan plan = JobPlan.Build(_tableState, _evaluator, _us);
            Assert.That(plan.JobOf(holder.GetValue()).Kind, Is.EqualTo(EUnitJob.Hold), "scene check");

            List<LaneGeometry.AdvanceLane> shipped = LaneGeometry.Build(_tableState, _evaluator, self.GetValue());
            List<LaneGeometry.AdvanceLane> planned = LaneGeometry.Build(_tableState, _evaluator, self.GetValue(), plan);

            Assert.That(shipped.Count, Is.EqualTo(2));
            Assert.That(planned.Count, Is.EqualTo(1), "the holder is going nowhere and owns no lane");
            var ahead = new Position(10.5f, 17f); // straight up the walker's road to its marker
            Assert.That(LaneGeometry.BlockValue(planned, ahead), Is.GreaterThan(0f));
            Assert.That(LaneGeometry.BlockValue(shipped, ahead), Is.EqualTo(0f).Within(1e-6f),
                "the shipped lane runs toward the enemy mass and misses the road to the marker");
        }

        [Test]
        public void TheLeafTerm_RisesAsOurUnitsCloseOnTheirJobs_AndStaysComplementary()
        {
            DataBinding<UnitData> walker = MakeUnit(_us, 3, 10f, 10f);
            MakeUnit(_them, 3, 70f, 10f);
            Marker(40f, 10f);
            SideMap sides = SideMap.FromSlots(new[] { (_us, 0), (_them, 1) });
            var leaf = new JobProgressEvaluator(new TerminalOnlyEvaluator(), 0.5f);
            int us = sides.SideOf(_us);

            SideValues before = leaf.Evaluate(_tableState, _evaluator, sides);
            MoveTo(walker, 28f, 10f);
            SideValues after = leaf.Evaluate(_tableState, _evaluator, sides);

            Assert.That(after[us], Is.GreaterThan(before[us]));
            Assert.That(after[0] + after[1], Is.EqualTo(1f).Within(1e-5f));
            SideValues off = new JobProgressEvaluator(new TerminalOnlyEvaluator(), 0f).Evaluate(_tableState, _evaluator, sides);
            Assert.That(off[us], Is.EqualTo(0.5f));
        }

        [Test]
        public void PlanOptions_Parse()
        {
            Assert.That(PlanOptions.Parse("1.5"), Is.EqualTo(new PlanOptions(1.5f)));
            Assert.That(PlanOptions.Parse("1,0.5,0.25"), Is.EqualTo(new PlanOptions(1f, 0.5f, 0.25f)));
            Assert.That(PlanOptions.Parse("x"), Is.Null);
            Assert.That(PlanOptions.Parse("1,1,3"), Is.Null);
        }

        private ObjectiveData Marker(float x, float z)
        {
            var marker = new ObjectiveData(new Position(x, z), _store);
            _store.Create(marker);
            return marker;
        }

        private static void MoveTo(DataBinding<UnitData> unit, float x, float z)
        {
            int i = 0;
            foreach (DataBinding<ModelData> model in unit.GetValue().ModelBindings)
            {
                model.GetValue().PositionBinding.SetValue(new Position(x + (i % 2) * 1.1f, z + (i / 2) * 1.1f));
                i++;
            }
        }

        private DataBinding<UnitData> MakeUnit(PlayerID owner, int modelCount, float atX, float atZ)
        {
            var weapon = new Weapon("Rifle", rangeInches: 24f, attacks: 1, armorPenetration: 0);
            var modelBindings = new List<DataBinding<ModelData>>(modelCount);
            for (int i = 0; i < modelCount; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon> { weapon },
                    new Position(atX + (i % 2) * 1.1f, atZ + (i / 2) * 1.1f), _store);
                modelBindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(owner, $"U{owner}_{atX}_{atZ}", 4, 4, modelBindings: modelBindings);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }
    }
}
