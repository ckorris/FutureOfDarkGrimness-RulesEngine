using System.Linq;
using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.StageResolution.Requests;
using NUnit.Framework;

namespace FDG.Tests
{
    // #480 - the Tactician planner under the two OPR 3.6.1 conditions, through Score (the scorer every policy uses):
    //  * "shoots/charges the closest valid target" (#478): our volley / our charge priced with the bonus only where the
    //    target IS the closest valid one (ClosestTargetEstimate), and identically to a plain twin for a non-reader;
    //  * "haven't activated and moved" (#479): a moving candidate is charged and tested as moved - its Guarded-style
    //    Defense, its Melee Shrouding reach debuff and its Hive Bond-style morale are forfeit; a Hold keeps them;
    //  * the memos stay exact (a shared planner scores what a fresh one does) when only the closest-target fact differs.
    // Quality 4 / Defense 4 units of 0.5" bases; every enemy stands well inside or well outside the reaches involved.
    [TestFixture]
    [NonParallelizable] // two cases flip process-wide Tactician weights (restored in TearDown)
    public class Ai361PlannerSeamTests
    {
        private GameDataStore _store = null!;
        private TableState _table = null!;
        private RuleEvaluator _evaluator = null!;
        private PlayerID _us;
        private PlayerID _them;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _table = new TableState(_store);
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            _us = new PlayerID(System.Guid.NewGuid());
            _them = new PlayerID(System.Guid.NewGuid());
        }

        private float _chargedResult;
        private float _postAttackMove;
        private float _objectiveApproach;

        [OneTimeSetUp]
        public void Remember()
        {
            _chargedResult = TacticianWeights.ChargedResult;
            _postAttackMove = TacticianWeights.PostAttackMove;
            _objectiveApproach = TacticianWeights.MoveObjectiveApproach;
        }

        [TearDown]
        public void TearDown()
        {
            TacticianPlanner.VerifyShotMemo = false;
            TacticianWeights.ChargedResult = _chargedResult;
            TacticianWeights.PostAttackMove = _postAttackMove;
            TacticianWeights.MoveObjectiveApproach = _objectiveApproach;
        }

        // --- our shots ------------------------------------------------------------------------------------------

        [Test]
        public void OurVolley_AtALoneEnemy_IsAtTheClosestValidTarget_AReaderPricesTheBonus()
        {
            // The only enemy is trivially the closest valid target: Brutal's extra hit on a 6 is priced; the plain twin
            // (same unit, no rule) is not. (Before #480 the planner passed "not the closest" for every shot.)
            float brutal = HoldOffense(withBrutal: true, decoy: false);
            float plain = HoldOffense(withBrutal: false, decoy: false);
            Assert.That(brutal, Is.GreaterThan(plain + 0.0001f), $"brutal={brutal:F4} plain={plain:F4}");
        }

        [Test]
        public void OurVolley_AtTheBestTarget_WhenANearerEnemyIsValid_IsPricedAsForAPlainUnit()
        {
            // A small, harmless enemy stands nearer: the big unit the volley is worth most against is NOT the closest
            // valid target, so a Brutal unit's best volley is priced exactly as its plain twin's.
            float brutal = HoldOffense(withBrutal: true, decoy: true);
            float plain = HoldOffense(withBrutal: false, decoy: true);
            Assert.That(brutal, Is.EqualTo(plain).Within(0.0001f), $"brutal={brutal:F4} plain={plain:F4}");
        }

        // Our five rifles at (30, 10); the target, five armed models, 14" north; the decoy, one unarmed model, 7" west.
        private float HoldOffense(bool withBrutal, bool decoy)
        {
            SetUp(); // a fresh world per call: the twin must not share the board
            DataBinding<UnitData> self = Line(_us, "Shooters", 30f, 10f, 5, Rifle(), withBrutal
                ? new[] { ClosestTarget361Definitions.ExtraHit() } : System.Array.Empty<SpecialRuleDefinition>());
            Line(_them, "Target", 30f, 24f, 5, Rifle());
            if (decoy) Line(_them, "Decoy", 23f, 10f, 1, null);

            var planner = new TacticianPlanner(_table, _evaluator);
            planner.BeginActivation(self);
            planner.Score(Hold(self));
            return planner.LastScoreTerms.Offense;
        }

        // --- our charge -----------------------------------------------------------------------------------------

        [TestCase("Near", true, TestName = "OurCharge_AtTheClosestChargeableEnemy_AReaderPricesTheBonus")]
        [TestCase("Far", false, TestName = "OurCharge_AtAFartherEnemy_IsPricedAsForAPlainUnit")]
        public void OurCharge_ClosestOrNot(string target, bool bonus)
        {
            float brutal = ChargeOffense(withBrutal: true, target);
            float plain = ChargeOffense(withBrutal: false, target);
            if (bonus) Assert.That(brutal, Is.GreaterThan(plain + 0.0001f), $"brutal={brutal:F4} plain={plain:F4}");
            else Assert.That(brutal, Is.EqualTo(plain).Within(0.0001f), $"brutal={brutal:F4} plain={plain:F4}");
        }

        private float ChargeOffense(bool withBrutal, string targetName)
        {
            SetUp();
            DataBinding<UnitData> self = Line(_us, "Chargers", 30f, 10f, 5, Blade(), withBrutal
                ? new[] { ClosestTarget361Definitions.ExtraHit() } : System.Array.Empty<SpecialRuleDefinition>());
            DataBinding<UnitData> near = Line(_them, "Near", 30f, 15f, 3, Blade());
            DataBinding<UnitData> far = Line(_them, "Far", 36f, 16f, 3, Blade());
            UnitData target = (targetName == "Near" ? near : far).GetValue();

            var planner = new TacticianPlanner(_table, _evaluator);
            planner.BeginActivation(self);
            planner.Score(new MacroAction(EMacroIntent.ChargeToContact, "test", EActionType.Charge,
                new List<ModelMoveEntry>(), EFeasibility.Reachable, Centroid(target), TargetEnemy: target));
            return planner.LastScoreTerms.Offense;
        }

        // --- what a move forfeits (#479 "haven't moved") ----------------------------------------------------------

        // A melee-only enemy that can charge both endpoints. Our Guarded (+1 Defense while unmoved) / Hive Bond (+1 to
        // Morale Tests while unmoved) unit pays less retaliation than a plain twin while it HOLDS, and exactly as much
        // once it MOVES (the move stamps MovedThisRound before the charge arrives).
        [TestCase("Guarded")]
        [TestCase("Hive Bond")]
        public void BeingCharged_AMovingCandidate_ForfeitsTheUnmovedBonus_AHoldKeepsIt(string rule)
        {
            SpecialRuleDefinition definition = rule == "Guarded"
                ? NotMoved361Definitions.PlusDefense() : NotMoved361Definitions.Morale();
            // Our Morale Test after losing the melee is priced only by the #474 phase 3b term, shipped at 0: switch it on
            // to prove the seam (at the shipped weight the Hive Bond case is inert in Score).
            if (rule == "Hive Bond") TacticianWeights.ChargedResult = 1f;
            (float hold, float move) bonus = HoldAndSideStepRetaliation(definition);
            (float hold, float move) plain = HoldAndSideStepRetaliation(null);

            Assert.Multiple(() =>
            {
                Assert.That(bonus.hold, Is.GreaterThan(plain.hold + 0.00001f),
                    $"Hold keeps {rule}: less retaliation (bonus={bonus.hold:F5} plain={plain.hold:F5})");
                Assert.That(bonus.move, Is.EqualTo(plain.move).Within(0.00001f),
                    $"a move forfeits it (bonus={bonus.move:F5} plain={plain.move:F5})");
            });
        }

        // Retaliation terms (negative numbers: higher = less retaliation) of a Hold and of a sideways step that keeps the
        // same distance to the enemy, for a fresh world per call.
        private (float Hold, float Move) HoldAndSideStepRetaliation(SpecialRuleDefinition? rule)
        {
            SetUp();
            DataBinding<UnitData> self = Line(_us, "Defenders", 30f, 10f, 5, null,
                rule == null ? System.Array.Empty<SpecialRuleDefinition>() : new[] { rule });
            Line(_them, "Brutes", 31.1f, 20f, 2, Blade());

            var planner = new TacticianPlanner(_table, _evaluator);
            planner.BeginActivation(self);
            planner.Score(Hold(self));
            float hold = planner.LastScoreTerms.Retaliation;
            planner.Score(SideStep(self, 2f));
            return (hold, planner.LastScoreTerms.Retaliation);
        }

        // Catalog Melee Shrouding ("-2" range to enemies charging it while unmoved"): an enemy whose charge reach is 15"
        // (12" + the 3" melee range) stands 15.5" (centroids; the scorer allows 1" of slack) from our unit - in reach with
        // the debuff off, out of reach with it on (13"). A Hold keeps the
        // debuff (no melee threat priced); a sideways step of the same distance forfeits it (the charge is priced).
        [Test]
        public void ChargeReach_AMovingCandidate_ForfeitsMeleeShrouding()
        {
            DataBinding<UnitData> self = Line(_us, "Bikes", 30f, 10f, 1, null, CoreRuleCatalog.MeleeShrouding);
            Line(_them, "Brutes", 30f, 25.5f, 1, Blade());

            var planner = new TacticianPlanner(_table, _evaluator);
            planner.BeginActivation(self);
            planner.Score(Hold(self));
            float hold = planner.LastScoreTerms.Retaliation;
            planner.Score(SideStep(self, 0.5f));
            float move = planner.LastScoreTerms.Retaliation;

            Assert.That(hold, Is.EqualTo(0f).Within(0.00001f), "unmoved: the shrouded unit is out of the enemy's reach");
            Assert.That(move, Is.LessThan(-0.00001f), "moved: the charge reaches it and is priced");
        }

        // --- free moves count as moving (#479 D4 amendment): the aim prices what one forfeits ---------------------------

        // Three rifles under the guns of a gunline in range of every spot, a marker far behind it. The 3" step toward the
        // marker is worth a little (the objective-approach weight is turned down here so the step is worth LESS than the
        // +1 Defense a Guarded unit gives up by moving: 0.017 against 0.025 in this scene). With the post-attack switch
        // at its shipped 0, a plain unit's free move is not the planner's (the solo fallback keeps it); a Guarded unit's
        // is - it would forfeit - and it declines. With the switch on, the plain unit (nothing to forfeit) takes the step.
        [Test]
        public void AFreeMove_ThatForfeitsMoreThanItGains_IsDeclined_WhileAPlainUnitTakesIt()
        {
            TacticianWeights.PostAttackMove = 0f;
            TacticianWeights.MoveObjectiveApproach = 0.06f;
            (TacticianPlanner guarded, DataBinding<UnitData> guards) = PostAttackScene(NotMoved361Definitions.PlusDefense());
            List<Position>? guardedGoals = guarded.AimPostAttackMove(guards, 3f);
            (TacticianPlanner plain, DataBinding<UnitData> plains) = PostAttackScene(null);
            List<Position>? plainGoalsOff = plain.AimPostAttackMove(plains, 3f);
            TacticianWeights.PostAttackMove = 1f;
            List<Position>? plainGoalsOn = plain.AimPostAttackMove(plains, 3f);

            Assert.Multiple(() =>
            {
                Assert.That(plainGoalsOff, Is.Null, "switch off, nothing to forfeit: the fallback keeps the move");
                Assert.That(guardedGoals, Is.Not.Null.And.Empty,
                    "the Guarded unit's move is aimed, and staying (keeping +1 Defense) beats the marker");
                Assert.That(plainGoalsOn, Is.Not.Null.And.Not.Empty, "the plain unit steps toward the marker");
            });
        }

        private (TacticianPlanner Planner, DataBinding<UnitData> Unit) PostAttackScene(SpecialRuleDefinition? rule,
            bool decide = true)
        {
            SetUp();
            DataBinding<UnitData> self = Line(_us, "Riflemen", 16.9f, 10f, 3, Rifle(),
                rule == null ? System.Array.Empty<SpecialRuleDefinition>() : new[] { rule });
            Line(_them, "Gunline", 12f, 30f, 5, new Weapon("Long Rifle", 36f, 1, 0));
            _store.Create(new ObjectiveData(new Position(18f, 40f), _store));
            var planner = new TacticianPlanner(_table, _evaluator);
            planner.BeginActivation(self);
            if (decide) planner.ChooseAction(new[] { Stages.ChooseActionStage.SHOOT_CHOICE_NAME });
            return (planner, self);
        }

        // --- #480 review ------------------------------------------------------------------------------------------

        // Finding 2: our charge move stamps MovedThisRound before the enemy strikes back, so a Guarded charger (+1 Defense
        // while unmoved) takes the strike-backs exactly as a plain twin does - its charge is priced so. (Before: the
        // estimate read the live, unmoved token and priced the Guarded charger's exchange better.)
        [Test]
        public void OurCharge_AGuardedCharger_TakesTheStrikeBacksAsMoved_LikeAPlainTwin()
        {
            float guarded = GuardedChargeOffense(NotMoved361Definitions.PlusDefense());
            float plain = GuardedChargeOffense(null);
            Assert.That(guarded, Is.EqualTo(plain).Within(0.0001f), $"guarded={guarded:F4} plain={plain:F4}");
        }

        private float GuardedChargeOffense(SpecialRuleDefinition? rule)
        {
            SetUp();
            DataBinding<UnitData> self = Line(_us, "Chargers", 30f, 10f, 5, Blade(),
                rule == null ? System.Array.Empty<SpecialRuleDefinition>() : new[] { rule });
            DataBinding<UnitData> enemy = Line(_them, "Blades", 30f, 15f, 5, Blade());
            var planner = new TacticianPlanner(_table, _evaluator);
            planner.BeginActivation(self);
            planner.Score(new MacroAction(EMacroIntent.ChargeToContact, "test", EActionType.Charge,
                new List<ModelMoveEntry>(), EFeasibility.Reachable, Centroid(enemy.GetValue()),
                TargetEnemy: enemy.GetValue()));
            return planner.LastScoreTerms.Offense;
        }

        // Finding 2, the mirror: an enemy's charge into our holding unit moves it, so OUR strike-backs hit it as moved -
        // a Guarded enemy charger is no harder to strike back at than a plain one. Priced through the #474 phase 3b term
        // (our Morale Test after losing that melee reads the exchange margin), switched on here as in the Hive Bond case.
        [Test]
        public void BeingCharged_OurStrikeBacks_HitAGuardedChargerAsMoved()
        {
            TacticianWeights.ChargedResult = 1f;
            float guarded = HoldRetaliationFrom(NotMoved361Definitions.PlusDefense());
            float plain = HoldRetaliationFrom(null);
            Assert.That(guarded, Is.EqualTo(plain).Within(0.00001f), $"guarded={guarded:F5} plain={plain:F5}");
        }

        private float HoldRetaliationFrom(SpecialRuleDefinition? enemyRule)
        {
            SetUp();
            DataBinding<UnitData> self = Line(_us, "Defenders", 30f, 10f, 5, Blade());
            Line(_them, "Brutes", 31.1f, 20f, 3, Blade(),
                enemyRule == null ? System.Array.Empty<SpecialRuleDefinition>() : new[] { enemyRule });
            var planner = new TacticianPlanner(_table, _evaluator);
            planner.BeginActivation(self);
            planner.Score(Hold(self));
            return planner.LastScoreTerms.Retaliation;
        }

        // Finding 3: the approach term prices NEXT round's charge, so it takes no closest-target verdict from this
        // activation (#480 D7). Both enemies stand beyond our 15" charge reach (A 18" north, B 28" east); the engine's
        // charge core judged each "closest" (nothing nearer is chargeable), so both approaches were priced with Brutal's
        // extra hits. Now a Brutal unit's approach is worth exactly what its plain twin's is.
        [TestCase("A", TestName = "TheApproach_ToAnOutOfReachEnemy_PricesNoClosestBonus_A")]
        [TestCase("B", TestName = "TheApproach_ToAnOutOfReachEnemy_PricesNoClosestBonus_B")]
        public void TheApproach_PricesNoClosestTargetBonus(string toward)
        {
            float brutal = ApproachToward(withBrutal: true, toward);
            float plain = ApproachToward(withBrutal: false, toward);
            Assert.That(plain, Is.GreaterThan(0.0001f), "precondition: the approach is worth something");
            Assert.That(brutal, Is.EqualTo(plain).Within(0.0001f), $"brutal={brutal:F4} plain={plain:F4}");
        }

        private float ApproachToward(bool withBrutal, string toward)
        {
            SetUp();
            DataBinding<UnitData> self = Line(_us, "Chargers", 30f, 10f, 3, Blade(), withBrutal
                ? new[] { ClosestTarget361Definitions.ExtraHit() } : System.Array.Empty<SpecialRuleDefinition>());
            // Five unarmed models each, so the extra hits are not capped away by the target's remaining wounds.
            Line(_them, "A", 28.9f, 29f, 5, null);
            Line(_them, "B", 59.1f, 10f, 5, null);
            Position from = Centroid(self.GetValue());
            Position end = toward == "A" ? new Position(from.x, from.z + 6f) : new Position(from.x + 6f, from.z);
            var planner = new TacticianPlanner(_table, _evaluator);
            planner.BeginActivation(self);
            planner.Score(Advance(self, end));
            return planner.LastScoreTerms.Approach;
        }

        // D10 (untested before the review): the end-of-activation free move (Dash) - the activation is decided (a plan
        // exists) and no attack was chosen. With the post-attack switch at its shipped 0, a Guarded unit's free move is
        // the planner's (it would forfeit +1 Defense) and it declines; before the activation is decided there is no claim
        // (the move would be aimed blind); a plain unit's stays with the fallback.
        [Test]
        public void TheEndOfActivationFreeMove_ADecidedActivationWithoutAnAttack_IsAimed()
        {
            TacticianWeights.PostAttackMove = 0f;
            TacticianWeights.MoveObjectiveApproach = 0.06f;
            (TacticianPlanner guarded, DataBinding<UnitData> guards) = PostAttackScene(NotMoved361Definitions.PlusDefense(),
                decide: false);
            List<Position>? undecided = guarded.AimPostAttackMove(guards, 3f);
            string? action = guarded.ChooseAction(new[]
            {
                Stages.ChooseActionStage.MOVEMENT_CHOICE_NAME, Stages.ChooseActionStage.PASS_CHOICE_NAME,
            });
            List<Position>? decided = guarded.AimPostAttackMove(guards, 3f);
            (TacticianPlanner plain, DataBinding<UnitData> plains) = PostAttackScene(null, decide: false);
            plain.ChooseAction(new[] { Stages.ChooseActionStage.MOVEMENT_CHOICE_NAME, Stages.ChooseActionStage.PASS_CHOICE_NAME });
            List<Position>? plainDecided = plain.AimPostAttackMove(plains, 3f);

            Assert.Multiple(() =>
            {
                Assert.That(action, Is.Not.EqualTo(Stages.ChooseActionStage.SHOOT_CHOICE_NAME)
                    .And.Not.EqualTo(Stages.ChooseActionStage.CHARGE_CHOICE_NAME), "precondition: no attack chosen");
                Assert.That(undecided, Is.Null, "no plan yet: no claim");
                Assert.That(decided, Is.Not.Null.And.Empty,
                    "decided without an attack: aimed, and staying (keeping +1 Defense) beats the marker");
                Assert.That(plainDecided, Is.Null, "switch off, nothing to forfeit: the fallback keeps the move");
            });
        }

        // --- memo exactness -------------------------------------------------------------------------------------

        // Two endpoints the same distance from the target, one nearer the decoy (target not the closest) and one not (it
        // is). Equal distance = the same shot-memo interval, so only the key's closest-target flag tells the two apart:
        // a shared planner must score exactly what a fresh one does, and the two must differ (or this proves nothing).
        [Test]
        public void TheShotMemo_KeysOnTheClosestTargetFact_ASharedPlannerScoresAsAFreshOne()
        {
            TacticianPlanner.VerifyShotMemo = true;
            DataBinding<UnitData> self = Line(_us, "Shooters", 30f, 10f, 3, Rifle(), ClosestTarget361Definitions.ExtraHit());
            Line(_them, "Target", 30f, 26f, 5, Rifle());
            Line(_them, "Decoy", 16f, 12f, 1, null);
            MacroAction west = Advance(self, new Position(26f, 12f));
            MacroAction east = Advance(self, new Position(34f, 12f));

            var shared = new TacticianPlanner(_table, _evaluator);
            shared.BeginActivation(self);
            int before = TacticianPlanner.MemoMismatches;
            float sharedWest = shared.Score(west);
            float westOffense = shared.LastScoreTerms.Offense;
            float sharedEast = shared.Score(east);
            float eastOffense = shared.LastScoreTerms.Offense;

            Assert.Multiple(() =>
            {
                Assert.That(sharedWest, Is.EqualTo(Fresh(self).Score(west)), "west, shared vs fresh");
                Assert.That(sharedEast, Is.EqualTo(Fresh(self).Score(east)), "east, shared vs fresh");
                Assert.That(eastOffense, Is.GreaterThan(westOffense + 0.0001f),
                    $"precondition: the target is the closest valid target only from the east endpoint " +
                    $"(east={eastOffense:F4} west={westOffense:F4})");
                Assert.That(TacticianPlanner.MemoMismatches, Is.EqualTo(before));
            });
        }

        private TacticianPlanner Fresh(DataBinding<UnitData> self)
        {
            var planner = new TacticianPlanner(_table, _evaluator);
            planner.BeginActivation(self);
            return planner;
        }

        // --- helpers --------------------------------------------------------------------------------------------

        private static Weapon Rifle() => new Weapon("Rifle", rangeInches: 24f, attacks: 2, armorPenetration: 0);
        private static Weapon Blade() => new Weapon("Blade", rangeInches: 0f, attacks: 2, armorPenetration: 0);

        private static MacroAction Hold(DataBinding<UnitData> self) => new(EMacroIntent.Hold, "test", EActionType.Hold,
            new List<ModelMoveEntry>(), EFeasibility.Reachable, Centroid(self.GetValue()));

        private static MacroAction Advance(DataBinding<UnitData> self, Position end) => new(EMacroIntent.AdvanceOnObjective,
            "test", EActionType.Advance, new List<ModelMoveEntry>(), EFeasibility.Reachable, end);

        // A sideways (x) step: the distance to an enemy straight north barely changes.
        private static MacroAction SideStep(DataBinding<UnitData> self, float dx)
        {
            Position c = Centroid(self.GetValue());
            return new MacroAction(EMacroIntent.SideStep, "test", EActionType.Advance, new List<ModelMoveEntry>(),
                EFeasibility.Reachable, new Position(c.x + dx, c.z));
        }

        private static Position Centroid(UnitData unit)
        {
            var alive = unit.Models.Where(m => m.GetIsAlive()).ToList();
            return new Position(alive.Average(m => m.Position.x), alive.Average(m => m.Position.z));
        }

        // `count` models in a row along x from (x, z), 1.1" apart, each carrying `weapon` (none when null).
        private DataBinding<UnitData> Line(PlayerID owner, string name, float x, float z, int count, Weapon? weapon,
            params SpecialRuleDefinition[] rules)
        {
            var models = new List<DataBinding<ModelData>>();
            for (int i = 0; i < count; i++)
            {
                var weapons = weapon == null ? new List<Weapon>()
                    : new List<Weapon> { new Weapon(weapon.Name, weapon.RangeInches, weapon.Attacks, weapon.ArmorPenetration) };
                models.Add(_store.GetDataBinding<ModelData>(_store.Create(
                    new ModelData(0.5f, weapons, new Position(x + i * 1.1f, z), _store))));
            }
            var unit = new UnitData(owner, name, quality: 4, defense: 4, modelBindings: models);
            foreach (SpecialRuleDefinition rule in rules) unit.AttachRuleDefinition(new ResolvedRule(rule.Name, rule));
            DataBinding<UnitData> binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }
    }
}
