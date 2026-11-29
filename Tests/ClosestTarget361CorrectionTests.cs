using System.Linq;
using FDG.Ai.Tactician.Resolvers;
using FDG.Data;
using FDG.Players;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using FDG.Stages;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Utilities;
using NUnit.Framework;

using static FDG.StageResolution.Requests.ChooseRangedAttackRequest;

namespace FDG.Tests
{
    // #478 corrections (2026-11-28, the #480 session's Part 0). Each case drives the REAL stages the finding was about:
    //  0a - the charge's "could legally charge" reach is the budget declared before the move (MovementStage records it,
    //       ExecuteMoveStage then spends one-shot grants), per model (a joined Fast hero);
    //  0b - the shooting extra-attack window (Takedown Shot) carries the chosen row's mark;
    //  0c - a real StrikeBackStage and a real Counter swap never read as "charging the closest"; One At A Time re-marks
    //       after the nearest unit dies; the split-fire limit, Quick Shot, Instinctive and resolve-first gates decide
    //       what is "valid" (so a marked far enemy can be the closest valid target - #478 file, ruling consequence ii);
    //       the Tactician's ranged resolver prices the row's mark;
    //  0d - the charge's closest-target line is logged when the defender is chosen, before any swing.
    // Dice are expected values (ProbabilisticDiceRoller) where wounds are compared: one attack at Quality 4 hits 1/2 and
    // Brutal's "extra hit on a 6" adds 1/6; Defense 4 lets half through - 0.25 wounds plain, 1/3 with the bonus.
    [TestFixture]
    public class ClosestTarget361CorrectionTests
    {
        private const float BaseRadius = 0.5f;
        private const float PlainWounds = 0.25f;
        private const float BonusWounds = 1f / 3f;
        private static readonly Position Origin = new Position(20f, 15f);

        private GameDataStore _store = null!;
        private ScriptedRequester _requester = null!;
        private RecordingTextOutput _log = null!;
        private RuleResolver _resolver = null!;
        private TriggeredMoveTestContext _ctx = null!;
        private PlayerID _us;
        private PlayerID _them;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _requester = new ScriptedRequester();
            _log = new RecordingTextOutput();
            _resolver = CoreRuleCatalog.CreateResolver();
            _resolver.Register(QuickShotRule);
            _ctx = new TriggeredMoveTestContext(_store, _requester, new ProbabilisticDiceRoller(),
                ruleResolver: _resolver, textOutput: _log);
            _us = new PlayerID(System.Guid.NewGuid());
            _them = new PlayerID(System.Guid.NewGuid());
            _store.Create(new TeamData(0, new List<PlayerID> { _us }));
            _store.Create(new TeamData(1, new List<PlayerID> { _them }));
        }

        // --- 0a: the charge budget is the one declared before the move -------------------------------------------

        // Charge 12" + a one-shot Fast grant (+4" Rush / Charge): the real reach is 16 + 3 = 19". The defender stood 17"
        // away at activation start, a rival 16" (or, in the control, 20"). The move (14.5" - legal only with the grant)
        // goes through the real MovementStage, whose ExecuteMoveStage spends the grant; a budget recomputed afterwards was
        // 12" (reach 15"), which dropped the rival as "not chargeable" and wrongly judged the defender the closest.
        [TestCase(16f, false, TestName = "Charge_AOneShotFastGrant_ARivalWithinTheDeclaredReach_BeatsTheDefender")]
        [TestCase(20f, true, TestName = "Charge_AOneShotFastGrant_ARivalBeyondTheDeclaredReach_DoesNotCount")]
        public async Task Charge_TheReachIsTheBudgetDeclaredBeforeTheMove(float rivalGap, bool expectedClosest)
        {
            DataBinding<UnitData> charger = Unit(_us, "Charger", Origin, Blade(), ClosestTarget361Definitions.ExtraHit());
            GrantOnce(charger, "Fast");
            DataBinding<UnitData> defender = Enemy("Defender", 17f, 0);
            Enemy("Rival", rivalGap, 1);

            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            _requester.MoveEastInches = 14.5f;
            await Move(activation);
            Assert.That(charger.GetValue().Tokens.GetTokenCount(TokenType.RuleGrant), Is.EqualTo(0),
                "precondition: the move resolved and spent its one-shot grant");
            Assert.That(activation.ChargeBudgetAtMove!.Unit, Is.EqualTo(16f).Within(0.001f),
                "the budget the move was declared with is recorded");

            ICombatMetadata swing = await ChooseDefenderAndSwing(activation, charger, "Defender");

            Assert.That(swing.IsClosestValidTarget, Is.EqualTo(expectedClosest));
            Assert.That(await HitWounds(swing), Is.EqualTo(expectedClosest ? BonusWounds : PlainWounds).Within(0.0001f));
            Assert.That(defender.GetValue().Name, Is.EqualTo("Defender"));
        }

        // #480: the main move's request carries the charge preview's mark - which enemy a charge launched by this move
        // would be at the closest valid target (with this move's budget, the one-shot grant included) - for a reader only.
        // (The no-reader case is a control: it holds without #480's code.)
        [TestCase(true, TestName = "TheMoveRequest_MarksTheClosestChargeTarget_ForAReader")]
        [TestCase(false, TestName = "TheMoveRequest_MarksNothing_WithoutAReader")]
        public async Task TheMoveRequest_CarriesTheChargePreviewMark(bool brutal)
        {
            DataBinding<UnitData> charger = brutal
                ? Unit(_us, "Charger", Origin, Blade(), ClosestTarget361Definitions.ExtraHit())
                : Unit(_us, "Charger", Origin, Blade());
            GrantOnce(charger, "Fast");
            Enemy("Defender", 17f, 0);
            DataBinding<UnitData> rival = Enemy("Rival", 16f, 1);
            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            _requester.MoveEastInches = 1f;
            await Move(activation);

            DefineMovementPathRequest request = _requester.Move!;
            if (!brutal)
            {
                Assert.That(request.ClosestChargeTargets, Is.Null);
                return;
            }
            Assert.That(request.ClosestChargeTargets, Is.EquivalentTo(new[] { rival.GetValue().ID }),
                "the rival (16in, within the Fast-boosted 19in reach) is the closest valid charge target; the defender is not");
            Assert.That(request.ClosestTargetReaders, Is.EqualTo("Brutal"));
        }

        // A joined Fast hero (a MODEL rule, #093): its own charge budget is 16" while the unit's is 12". The rival stands
        // 17" from the hero (its unit distance) - out of the unit scalar's 15" reach, inside the hero's 19".
        [Test]
        public async Task Charge_AJoinedFastHero_ReachesARivalTheUnitScalarCannot()
        {
            var trooper = Model(Origin, Blade());
            var hero = Model(new Position(Origin.x + 2f, Origin.z), Blade());
            hero.GetValue().AttachRuleDefinition(new ResolvedRule("Fast", CoreRuleCatalog.Fast));
            DataBinding<UnitData> charger = Unit(_us, "Charger", new[] { trooper, hero }, ClosestTarget361Definitions.ExtraHit());
            Position heroAt = hero.GetValue().Position;
            DataBinding<UnitData> defender = Enemy("Defender", 17.5f, 0, at: heroAt);
            Enemy("Rival", 17f, 1, at: heroAt);

            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            Assert.That(new MovementActionContext(_ctx, charger).MaxChargeDistance, Is.EqualTo(12f).Within(0.001f),
                "precondition: the unit scalar does not carry the hero's Fast");
            // No move this activation (live budget); stand both models in contact with the defender.
            Position d = defender.GetValue().Models[0].Position;
            hero.GetValue().SetPosition(new Position(d.x - 2f * BaseRadius - 0.5f, d.z));
            trooper.GetValue().SetPosition(new Position(d.x - 4f * BaseRadius - 1.5f, d.z));

            ICombatMetadata swing = await ChooseDefenderAndSwing(activation, charger, "Defender");

            Assert.That(swing.IsClosestValidTarget, Is.False, "the hero could have charged the nearer rival");
        }

        // --- 0d: the charge line is logged when the defender is chosen ------------------------------------------

        [Test]
        public async Task TheChargeLine_IsLoggedWhenTheDefenderIsChosen_BeforeAnySwing()
        {
            DataBinding<UnitData> charger = Unit(_us, "Charger", Origin, Blade(), ClosestTarget361Definitions.ExtraHit());
            DataBinding<UnitData> near = Enemy("Near", 4f, 0);
            Enemy("Far", 7f, 1);
            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            MoveIntoContact(charger, near);

            var combat = new CombatActionContext(_ctx, charger, isMelee: true, attackerMoved: true, isCharging: true,
                activationContext: activation);
            await ChooseDefender(combat, "Near");

            List<string> lines = _log.Entries.Select(e => e.Message).ToList();
            int chose = lines.IndexOf("Chose Near as defender.");
            int verdict = lines.IndexOf("Charger charges the closest valid target, Near (read by Brutal).");
            Assert.That(chose, Is.GreaterThanOrEqualTo(0));
            Assert.That(verdict, Is.GreaterThan(chose), "logged at the choice - no swing has been consumed yet");
            combat.SetAttackWeapon(charger.GetValue().GetMeleeWeapons().Single(), out _);
            Assert.That(combat.ConsumeAttackIntoContext(_ctx).IsClosestValidTarget, Is.True);
            Assert.That(_log.Entries.Count(e => e.Message.Contains("closest valid target")), Is.EqualTo(1),
                "decided once - the swing reads the cached answer and logs nothing more");
        }

        // --- 0b: the shooting extra attack carries the chosen row's mark ----------------------------------------

        [TestCase("Near", BonusWounds, TestName = "TakedownShot_AtTheClosestValidTarget_GetsBrutalsExtraHit")]
        [TestCase("Far", PlainWounds, TestName = "TakedownShot_AtAFartherTarget_GetsNone")]
        public async Task TakedownShot_CarriesTheChosenRowsMark(string target, float expectedWounds)
        {
            DataBinding<UnitData> shooter = Unit(_us, "Shooter", Origin, Gun("Rifle"), ClosestTarget361Definitions.ExtraHit(),
                ExtraShot());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);
            _requester.Shots.Enqueue(("Rifle", target));

            var combat = new CombatActionContext(_ctx, shooter, isMelee: false);
            await Choose(combat);
            var window = new ResolveRangedExtraAttackStage(_ctx, new NoOpLayer<ICombatActionContext>());
            window.OnExtraAttackResolved.Bind("done");
            await window.Enter(combat);

            Assert.That(_requester.YesNoAsked, Is.True, "precondition: the window offered the extra shot");
            Assert.That(_requester.Wounds.Single().TotalWoundsToAssign, Is.EqualTo(expectedWounds).Within(0.0001f));
        }

        // --- 0c: strike-backs and the Counter swap through the real stages --------------------------------------

        [TestCase(false, PlainWounds, TestName = "StrikeBackStage_TheStrikerBack_NeverReadsTheClosestTarget")]
        [TestCase(true, BonusWounds, TestName = "StrikeBackStage_EnhancedBrutal_CoversTheStrikeBack_Once")]
        public async Task StrikeBack_ThroughTheRealStage(bool enhanced, float expectedWounds)
        {
            SpecialRuleDefinition[] rules = enhanced
                ? new[] { ClosestTarget361Definitions.ExtraHit(), ClosestTarget361Definitions.EnhancedExtraHit() }
                : new[] { ClosestTarget361Definitions.ExtraHit() };
            DataBinding<UnitData> defender = Unit(_us, "Defenders", Origin, Blade(), rules);
            DataBinding<UnitData> charger = Enemy("Chargers", 4f, 0, melee: true);
            MoveIntoContact(charger, defender);

            var melee = new CombatActionContext(_ctx, charger, isMelee: true, isCharging: true);
            melee.SetDefender(defender);
            melee.SetInRangeAttackers(charger.ModelBindings());
            melee.SetInRangeDefenders(defender.ModelBindings());
            await StrikeBack(melee);

            Assert.That(_requester.Wounds.Single().UnitReceivingWounds.GetValue().Name, Is.EqualTo("Chargers"));
            Assert.That(_requester.Wounds.Single().TotalWoundsToAssign, Is.EqualTo(expectedWounds).Within(0.0001f));
        }

        // The charger charged its only (so the closest) enemy, which Counters: DetermineStrikeOrderStage swaps the roles,
        // the swap clears the charging flag (pre-existing, #485 D3), and the charger's swings come through StrikeBackStage
        // - no longer "charging", so Brutal's closest-target arm never fires (#478 file, ruling consequence iii).
        [TestCase(true, TestName = "CounterSwap_TheCharger_LosesTheClosestTargetBonus")]
        [TestCase(false, TestName = "NoCounter_TheChargersSwing_IsAtTheClosestValidTarget")]
        public async Task CounterSwap_ThroughTheRealStrikeOrderStage(bool counter)
        {
            DataBinding<UnitData> charger = Unit(_us, "Charger", Origin, Blade(), ClosestTarget361Definitions.ExtraHit());
            DataBinding<UnitData> defender = Enemy("Defender", 4f, 0, melee: true);
            if (counter) defender.GetValue().AttachRuleDefinition(new ResolvedRule("Counter", CoreRuleCatalog.Counter));
            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            MoveIntoContact(charger, defender);

            var combat = new CombatActionContext(_ctx, charger, isMelee: true, attackerMoved: true, isCharging: true,
                activationContext: activation);
            await ChooseDefender(combat, "Defender");
            combat.SetInRangeAttackers(charger.ModelBindings());
            combat.SetInRangeDefenders(defender.ModelBindings());
            var order = new DetermineStrikeOrderStage(_ctx, new NoOpLayer<ICombatActionContext>());
            order.OnStrikeOrderDetermined.Bind("done");
            await order.Enter(combat);

            if (!counter)
            {
                combat.SetAttackWeapon(charger.GetValue().GetMeleeWeapons().Single(), out _);
                Assert.That(combat.ConsumeAttackIntoContext(_ctx).IsClosestValidTarget, Is.True);
                return;
            }

            Assert.That(combat.AttackingUnit.GetValue().Name, Is.EqualTo("Defender"), "precondition: Counter swapped");
            await StrikeBack(combat);
            Assert.That(_requester.Wounds.Single().UnitReceivingWounds.GetValue().Name, Is.EqualTo("Defender"));
            Assert.That(_requester.Wounds.Single().TotalWoundsToAssign, Is.EqualTo(PlainWounds).Within(0.0001f),
                "the swapped charger is not charging: no closest-target bonus");
        }

        // --- 0c: what "valid" means at each pass of the chooser --------------------------------------------------

        [Test]
        public async Task OneAtATime_TheNextWeapon_IsRemarked_AfterTheNearestUnitDies()
        {
            DataBinding<UnitData> shooter = Unit(_us, "Shooter", Origin, new[] { Gun("Rifle"), Gun("Pistol") },
                ClosestTarget361Definitions.ExtraHit());
            DataBinding<UnitData> near = Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);
            var combat = new CombatActionContext(_ctx, shooter, isMelee: false);

            _requester.Shots.Enqueue(("Rifle", "Near"));
            await Choose(combat);
            Assert.That(combat.ConsumeAttackIntoContext(_ctx).IsClosestValidTarget, Is.True);
            foreach (IModel model in near.GetValue().Models) model.DealWounds(10f);
            Assert.That(near.GetValue().GetIsDead(), Is.True, "precondition");

            _requester.Shots.Enqueue(("Pistol", "Far"));
            await Choose(combat);
            Assert.That(Row(_requester.Ranged!, "Pistol", "Far").IsClosestValidTarget, Is.True,
                "with Near gone, Far is the closest valid target for the next weapon");
            Assert.That(combat.ConsumeAttackIntoContext(_ctx).IsClosestValidTarget, Is.True);
        }

        [Test]
        public async Task TheSplitFireLimit_MakesTheNearestEngagedUnit_TheClosestValidTarget()
        {
            DataBinding<UnitData> shooter = Unit(_us, "Shooter", Origin, Gun("Rifle"), ClosestTarget361Definitions.ExtraHit());
            Enemy("Nearest", 4f, 0);
            DataBinding<UnitData> middle = Enemy("Middle", 8f, 1);
            DataBinding<UnitData> far = Enemy("Far", 12f, 2);
            var combat = new CombatActionContext(_ctx, shooter, isMelee: false);
            combat.RegisterAttackedDefender(middle);
            combat.RegisterAttackedDefender(far); // the limit (2) is reached: only Middle and Far may still be shot

            _requester.Shots.Enqueue(("Rifle", "Middle"));
            await Choose(combat);

            Assert.Multiple(() =>
            {
                Assert.That(Row(_requester.Ranged!, "Rifle", "Nearest").UnselectableReason, Is.Not.Null);
                Assert.That(Row(_requester.Ranged!, "Rifle", "Nearest").IsClosestValidTarget, Is.False);
                Assert.That(Row(_requester.Ranged!, "Rifle", "Middle").IsClosestValidTarget, Is.True,
                    "valid = offered: the nearer enemy is not a valid target any more");
                Assert.That(Row(_requester.Ranged!, "Rifle", "Far").IsClosestValidTarget, Is.False);
            });
            Assert.That(combat.ConsumeAttackIntoContext(_ctx).IsClosestValidTarget, Is.True);
        }

        [Test]
        public async Task AQuickShotMarkedFarEnemy_IsTheClosestValidTarget_ForARushedUnit()
        {
            DataBinding<UnitData> shooter = Unit(_us, "Shooter", Origin, Gun("Rifle"), ClosestTarget361Definitions.ExtraHit());
            Enemy("Near", 6f, 0);
            DataBinding<UnitData> far = Enemy("Far", 12f, 1);
            far.GetValue().Tokens.AddToken(new Token(TokenType.Mark, 1, new TokenClearTrigger.ManualOnly(),
                Payload: new TokenPayload.RuleGrant(QuickShotRule.Name, ELifetime.ThisAttack)));
            var combat = new CombatActionContext(_ctx, shooter, isMelee: false, attackerMoved: true,
                markedTargetsOnly: true);

            _requester.Shots.Enqueue(("Rifle", "Far"));
            await Choose(combat);

            Assert.That(Row(_requester.Ranged!, "Rifle", "Near").UnselectableReason, Is.Not.Null, "precondition");
            Assert.That(Row(_requester.Ranged!, "Rifle", "Far").IsClosestValidTarget, Is.True);
            Assert.That(combat.ConsumeAttackIntoContext(_ctx).IsClosestValidTarget, Is.True);
        }

        [Test]
        public async Task Instinctive_TheCompelledClosestTarget_IsMarked_TheOthersAreNot()
        {
            DataBinding<UnitData> shooter = Unit(_us, "Shooter", Origin, Gun("Rifle"), ClosestTarget361Definitions.ExtraHit(),
                InstinctiveRule);
            shooter.GetValue().Tokens.AddToken(new Token(TokenType.CompelledToAttack, 1, new TokenClearTrigger.ManualOnly()));
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            _requester.Shots.Enqueue(("Rifle", "Near"));
            var combat = new CombatActionContext(_ctx, shooter, isMelee: false);
            await Choose(combat);

            Assert.That(Row(_requester.Ranged!, "Rifle", "Far").UnselectableReason, Does.Contain("closest"), "precondition");
            Assert.That(Row(_requester.Ranged!, "Rifle", "Far").IsClosestValidTarget, Is.False);
            Assert.That(Row(_requester.Ranged!, "Rifle", "Near").IsClosestValidTarget, Is.True);
        }

        [Test]
        public async Task ResolveFirst_ALockedWeapon_HasNoClosestTarget_UntilItIsOffered()
        {
            var lascannon = new Weapon("Lascannon", 24f, 1, 0);
            lascannon.AttachRuleDefinition(new ResolvedRule("Deadly", CoreRuleCatalog.Deadly,
                new RuleArgument[] { new RuleArgument.Int(3) }));
            DataBinding<UnitData> shooter = Unit(_us, "Shooter", Origin, new[] { lascannon, Gun("Rifle") },
                ClosestTarget361Definitions.ExtraHit());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);
            var combat = new CombatActionContext(_ctx, shooter, isMelee: false);

            _requester.Shots.Enqueue(("Lascannon", "Far"));
            await Choose(combat);
            Assert.Multiple(() =>
            {
                Assert.That(Row(_requester.Ranged!, "Rifle", "Near").UnselectableReason, Does.Contain("Deadly"));
                Assert.That(Row(_requester.Ranged!, "Rifle", "Near").IsClosestValidTarget, Is.False,
                    "locked out right now: no closest target right now (#478 D3)");
                Assert.That(Row(_requester.Ranged!, "Lascannon", "Near").IsClosestValidTarget, Is.True);
            });
            Assert.That(combat.ConsumeAttackIntoContext(_ctx).IsClosestValidTarget, Is.False);

            _requester.Shots.Enqueue(("Rifle", "Near"));
            await Choose(combat);
            Assert.That(Row(_requester.Ranged!, "Rifle", "Near").IsClosestValidTarget, Is.True, "judged when offered");
        }

        // --- 0c: the Tactician's ranged resolver prices the row's mark -------------------------------------------

        // Two identical, harmless enemies in range; the farther is created first so it is the first row the resolver sees.
        // Without a reader the two rows tie and the first wins; with Brutal the closest row is worth 1/6 hit more - which the
        // resolver can only know from the row's mark.
        [TestCase(false, "Far", TestName = "TacticianRangedResolver_NoReader_RowsTie_TheFirstWins")]
        [TestCase(true, "Near", TestName = "TacticianRangedResolver_Brutal_PrefersTheRowMarkedClosest")]
        public async Task TheTacticianRangedResolver_ConsumesTheRowMark(bool brutal, string expected)
        {
            DataBinding<UnitData> shooter = brutal
                ? Unit(_us, "Shooter", Origin, Gun("Rifle"), ClosestTarget361Definitions.ExtraHit())
                : Unit(_us, "Shooter", Origin, Gun("Rifle"));
            Enemy("Far", 12f, 1);
            Enemy("Near", 6f, 0);
            _requester.Tactician = new TacticianRangedAttackResolver(_ctx.RuleEvaluator, new NeverFallback(),
                _ctx.TableState);

            var combat = new CombatActionContext(_ctx, shooter, isMelee: false);
            await Choose(combat);

            Assert.That(combat.DefendingUnit.GetValue().Name, Is.EqualTo(expected));
        }

        // --- #480: the defender chooser carries the mark --------------------------------------------------------

        // A charge that contacts two units: the request marks the one a charge at would be at the closest valid target
        // (the engine's judgement, from the activation-start snapshot) and names the readers; the swing then carries the
        // same value. No reader: neither the marks nor the readers are sent (a control - it holds without #480's code).
        [TestCase(true, TestName = "TheDefenderChooser_MarksTheClosestValidTarget_AndNamesTheReaders")]
        [TestCase(false, TestName = "TheDefenderChooser_SaysNothing_ForAChargerWithoutAReader")]
        public async Task TheDefenderChooser_CarriesTheMark(bool brutal)
        {
            DataBinding<UnitData> charger = brutal
                ? Unit(_us, "Charger", Origin, Blade(), ClosestTarget361Definitions.ExtraHit())
                : Unit(_us, "Charger", Origin, Blade());
            DataBinding<UnitData> near = Enemy("Near", 4f, 0);
            DataBinding<UnitData> far = Enemy("Far", 0.5f, 1, at: NearCentre);
            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            StandBetween(charger, near, far);

            var combat = new CombatActionContext(_ctx, charger, isMelee: true, attackerMoved: true, isCharging: true,
                activationContext: activation);
            await ChooseDefender(combat, "Far");
            ChooseMeleeDefenderRequest request = _requester.Melee!;

            if (!brutal)
            {
                Assert.That((request.ClosestValidTargets, request.ClosestTargetReaders), Is.EqualTo(((IReadOnlyList<UnitID>?)null, (string?)null)));
                return;
            }
            Assert.Multiple(() =>
            {
                Assert.That(request.ValidOptions.Select(o => o.Name), Is.EquivalentTo(new[] { "Near", "Far" }),
                    "precondition: the charge contacts both");
                Assert.That(request.IsClosestValidTarget(near), Is.True);
                Assert.That(request.IsClosestValidTarget(far), Is.False);
                Assert.That(request.ClosestTargetReaders, Is.EqualTo("Brutal"));
            });
            combat.SetAttackWeapon(charger.GetValue().GetMeleeWeapons().Single(), out _);
            Assert.That(combat.ConsumeAttackIntoContext(_ctx).IsClosestValidTarget, Is.False,
                "the swing at the unmarked option carries the same verdict");
        }

        // Two identical contacted defenders; the farther one is the first option. Without a reader the Tactician's
        // exchange estimates tie and it keeps the first; with Brutal the marked (closest) option is worth the extra hits.
        // (The no-reader tie is a control - it holds without #480's code; the Brutal case is the one that fails without it.)
        [TestCase(false, "Far", TestName = "TacticianDefenderPick_NoReader_TheOptionsTie")]
        [TestCase(true, "Near", TestName = "TacticianDefenderPick_PrefersThePickThatEarnsTheBonus")]
        public async Task TheTacticianDefenderPick_PrefersTheMarkedOption(bool brutal, string expected)
        {
            DataBinding<UnitData> charger = brutal
                ? Unit(_us, "Charger", Origin, Blade(), ClosestTarget361Definitions.ExtraHit())
                : Unit(_us, "Charger", Origin, Blade());
            DataBinding<UnitData> far = Enemy("Far", 0.5f, 1, at: NearCentre);
            DataBinding<UnitData> near = Enemy("Near", 4f, 0);
            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            StandBetween(charger, near, far);
            var planner = new FDG.Ai.Tactician.TacticianPlanner(_ctx.TableState, _ctx.RuleEvaluator);
            planner.BeginActivation(charger);
            _requester.MeleeAi = new TacticianMeleeDefenderResolver(_ctx.TableState, _ctx.RuleEvaluator, planner);

            var combat = new CombatActionContext(_ctx, charger, isMelee: true, attackerMoved: true, isCharging: true,
                activationContext: activation);
            var stage = new ChooseMeleeDefenderStage(_ctx, new NoOpLayer<ICombatActionContext>());
            stage.OnDefenderChosen.Bind("chosen");
            stage.BackToChooseAction.Bind("back");
            await stage.Enter(combat);

            Assert.That(_requester.Melee!.ValidOptions[0].Name, Is.EqualTo("Far"), "precondition: Far is listed first");
            Assert.That(combat.DefendingUnit.GetValue().Name, Is.EqualTo(expected));
        }

        // The new request fields cross the wire (and into a replay) and old JSON without them still loads.
        [Test]
        public void TheDefenderRequest_RoundTrips_WithAndWithoutTheNewFields()
        {
            DataBinding<UnitData> near = Enemy("Near", 4f, 0);
            DataBinding<UnitData> far = Enemy("Far", 5f, 1);
            var options = new[]
            {
                new CancellableSelectionRequest<UnitData>.ValidOption(near, "Near"),
                new CancellableSelectionRequest<UnitData>.ValidOption(far, "Far"),
            };
            var marked = new ChooseMeleeDefenderRequest(_us, "Choose defending unit", options,
                System.Array.Empty<CancellableSelectionRequest<UnitData>.InvalidOption>(),
                new List<UnitID> { near.GetValue().ID }, "Brutal");
            var plain = new ChooseMeleeDefenderRequest(_us, "Choose defending unit", options,
                System.Array.Empty<CancellableSelectionRequest<UnitData>.InvalidOption>());

            string json = Newtonsoft.Json.JsonConvert.SerializeObject(marked, _store.GetJsonSettings());
            var back = Newtonsoft.Json.JsonConvert.DeserializeObject<ChooseMeleeDefenderRequest>(json, _store.GetJsonSettings())!;
            var oldJson = Newtonsoft.Json.Linq.JObject.Parse(
                Newtonsoft.Json.JsonConvert.SerializeObject(plain, _store.GetJsonSettings()));
            oldJson.Remove("ClosestValidTargets");
            oldJson.Remove("ClosestTargetReaders");
            var old = Newtonsoft.Json.JsonConvert.DeserializeObject<ChooseMeleeDefenderRequest>(oldJson.ToString(),
                _store.GetJsonSettings())!;

            Assert.Multiple(() =>
            {
                Assert.That(back.TaskID, Is.EqualTo(marked.TaskID));
                Assert.That(back.IsClosestValidTarget(near), Is.True);
                Assert.That(back.IsClosestValidTarget(far), Is.False);
                Assert.That(back.ClosestTargetReaders, Is.EqualTo("Brutal"));
                Assert.That((back.DisplayName, old.DisplayName),
                    Is.EqualTo((ChooseMeleeDefenderRequest.DISPLAY_NAME, ChooseMeleeDefenderRequest.DISPLAY_NAME)),
                    "#480 review: the wording survives the trip (it fell back to the generic task name)");
                Assert.That(old.ValidOptions, Has.Count.EqualTo(2), "a pre-#480 request still loads");
                Assert.That((old.ClosestValidTargets, old.ClosestTargetReaders),
                    Is.EqualTo(((IReadOnlyList<UnitID>?)null, (string?)null)), "and says nothing");
                Assert.That(old.IsClosestValidTarget(near), Is.False);
            });
        }

        // #484: the same requests under the WIRE settings a remote client deserializes with (WireJsonSettings: the
        // allowlist binder, #186), not only the store's permissive ones above - the new IReadOnlyList<UnitID> fields carry
        // a $type under TypeNameHandling.Auto, which the binder must accept or the client could not read the request.
        [Test]
        public void TheNewRequestFields_CrossTheWireSettings()
        {
            DataBinding<UnitData> near = Enemy("Near", 4f, 0);
            DataBinding<UnitData> far = Enemy("Far", 5f, 1);
            var options = new[]
            {
                new CancellableSelectionRequest<UnitData>.ValidOption(near, "Near"),
                new CancellableSelectionRequest<UnitData>.ValidOption(far, "Far"),
            };
            var defender = new ChooseMeleeDefenderRequest(_us, "Choose defending unit", options,
                System.Array.Empty<CancellableSelectionRequest<UnitData>.InvalidOption>(),
                new List<UnitID> { near.GetValue().ID }, "Brutal");
            var move = new DefineMovementPathRequest(_us, "Moving Near", near, 6f, 12f, 12f,
                mainActivationMove: true, closestChargeTargets: new List<UnitID> { far.GetValue().ID }, closestTargetReaders: "Ferocious");
            Newtonsoft.Json.JsonSerializerSettings wire = FDG.Network.WireJsonSettings.For(_store);

            string defenderJson = Newtonsoft.Json.JsonConvert.SerializeObject(defender, wire);
            string moveJson = Newtonsoft.Json.JsonConvert.SerializeObject(move, wire);
            var defenderBack = Newtonsoft.Json.JsonConvert.DeserializeObject<ChooseMeleeDefenderRequest>(defenderJson, wire)!;
            var moveBack = Newtonsoft.Json.JsonConvert.DeserializeObject<DefineMovementPathRequest>(moveJson, wire)!;

            Assert.Multiple(() =>
            {
                Assert.That(defenderBack.IsClosestValidTarget(near), Is.True);
                Assert.That(defenderBack.IsClosestValidTarget(far), Is.False);
                Assert.That(defenderBack.ClosestTargetReaders, Is.EqualTo("Brutal"));
                Assert.That(moveBack.ClosestChargeTargets, Is.EqualTo(new[] { far.GetValue().ID }));
                Assert.That(moveBack.ClosestTargetReaders, Is.EqualTo("Ferocious"));
            });
        }

        // "Near" 4" east of the charger (its first model's centre); "Far" stands 0.5" north of it, 4.22" from the charger.
        private static readonly Position NearCentre = new Position(Origin.x + 4f + 2f * BaseRadius, Origin.z);

        // After the snapshot, stand the (one-model) charger within melee range of both units' nearest models.
        private static void StandBetween(DataBinding<UnitData> charger, DataBinding<UnitData> near, DataBinding<UnitData> far) =>
            charger.GetValue().ModelBindings[0].GetValue().SetPosition(new Position(NearCentre.x - 1.2f, NearCentre.z + 0.75f));

        // --- #480: the shooting forecast prices both 3.6.1 conditions per row --------------------------------------

        // The row forecast (the numbers the shoot panel shows before the commit) runs after the gating and the marks, so a
        // "haven't moved" defence prices on the target's live token - Guarded's +1 Defense and Changebound's -1 to hit while
        // the target is unmoved, neither once it moved - and a closest-target arm prices on the row's own mark (pinned in
        // ClosestTarget361RuleIntegrationTests' Versatile cases). A PIN of pre-#480 behaviour (#479's forecast already read
        // the live token): it passes without any #480 code and guards against a regression, it does not prove a #480 change.
        [TestCase(false, 3, 5, TestName = "TheForecast_AnUnmovedGuardedChangeboundTarget_SaveThreeHitFive")]
        [TestCase(true, 4, 4, TestName = "TheForecast_TheSameTargetAfterItMoved_SaveFourHitFour")]
        public async Task TheForecast_PricesTheTargetsMovedState(bool moved, int expectedSave, int expectedHit)
        {
            DataBinding<UnitData> shooter = Unit(_us, "Shooter", Origin, Gun("Rifle"));
            DataBinding<UnitData> target = Enemy("Target", 8f, 0);
            target.GetValue().AttachRuleDefinition(new ResolvedRule("Guarded", NotMoved361Definitions.PlusDefense()));
            target.GetValue().AttachRuleDefinition(new ResolvedRule("Changebound", NotMoved361Definitions.MinusHit()));
            if (moved) target.GetValue().Tokens.AddToken(TokenDefinitionCatalog.Create(TokenType.MovedThisRound));

            _requester.Shots.Enqueue(("Rifle", "Target"));
            await Choose(new CombatActionContext(_ctx, shooter, isMelee: false));

            AttackForecast forecast = Row(_requester.Ranged!, "Rifle", "Target").Forecast!;
            Assert.That((forecast.SaveRollNeeded, forecast.HitRollNeeded), Is.EqualTo((expectedSave, expectedHit)));
        }

        // --- #480 review, finding 1: a reader is named only for the attack kind it can apply to ------------------

        // A charge that contacts two units, through the real ChooseMeleeDefenderStage. Brutal Gunner (and its Enhanced
        // complement, always true in melee) is shooting-only: a charger whose only closest-target rules are those gets no
        // marks, no readers and no log line - before this, the request carried "Brutal Gunner" and a mark. A melee-capable
        // rule beside it (Brutal) is still named, alone.
        [TestCase("Gunner", null, TestName = "TheDefenderChooser_AGunnerOnlyCharger_SaysNothing")]
        [TestCase("Gunner+Enhanced", null, TestName = "TheDefenderChooser_TheEnhancedGunnerComplement_IsNoReaderInMelee")]
        [TestCase("Gunner+Brutal", "Brutal", TestName = "TheDefenderChooser_BrutalBesideAGunner_IsNamedAlone")]
        public async Task TheDefenderChooser_NamesOnlyRulesThatCanApplyToACharge(string rules, string? expectedReaders)
        {
            DataBinding<UnitData> charger = Unit(_us, "Charger", Origin, Blade(), ChargerRules(rules));
            DataBinding<UnitData> near = Enemy("Near", 4f, 0);
            DataBinding<UnitData> far = Enemy("Far", 0.5f, 1, at: NearCentre);
            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            StandBetween(charger, near, far);

            var combat = new CombatActionContext(_ctx, charger, isMelee: true, attackerMoved: true, isCharging: true,
                activationContext: activation);
            await ChooseDefender(combat, "Far");
            ChooseMeleeDefenderRequest request = _requester.Melee!;

            Assert.Multiple(() =>
            {
                Assert.That(request.ValidOptions, Has.Count.EqualTo(2), "precondition: the charge contacts both");
                Assert.That(request.ClosestTargetReaders, Is.EqualTo(expectedReaders));
                if (expectedReaders == null)
                {
                    Assert.That(request.ClosestValidTargets, Is.Null, "no marks");
                    Assert.That(_log.Entries.Where(e => e.Message.Contains("closest valid target")), Is.Empty,
                        "no charge line");
                }
                else
                {
                    Assert.That(request.IsClosestValidTarget(near), Is.True);
                    Assert.That(_log.Entries.Select(e => e.Message), Has.Some.EqualTo(
                        "Charger charges Far, not the closest valid target - Near was nearer when the activation began " +
                        "(read by Brutal)."));
                }
            });
        }

        // The charge preview (the main move request, through the real MovementStage) likewise: a Gunner-only mover gets no
        // "- closest" marks; Brutal beside it does.
        [TestCase("Gunner", null, TestName = "TheMoveRequest_AGunnerOnlyMover_MarksNothing")]
        [TestCase("Gunner+Brutal", "Brutal", TestName = "TheMoveRequest_BrutalBesideAGunner_IsNamedAlone")]
        public async Task TheMoveRequest_NamesOnlyRulesThatCanApplyToACharge(string rules, string? expectedReaders)
        {
            DataBinding<UnitData> charger = Unit(_us, "Charger", Origin, Blade(), ChargerRules(rules));
            DataBinding<UnitData> near = Enemy("Near", 6f, 0);
            Enemy("Far", 9f, 1);
            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            _requester.MoveEastInches = 1f;
            await Move(activation);

            DefineMovementPathRequest request = _requester.Move!;
            Assert.That(request.ClosestTargetReaders, Is.EqualTo(expectedReaders));
            if (expectedReaders == null) Assert.That(request.ClosestChargeTargets, Is.Null);
            else Assert.That(request.ClosestChargeTargets, Is.EquivalentTo(new[] { near.GetValue().ID }));
        }

        // The other way round: a melee-only closest-target rule (none ships; and(isMelee, closest)) is not named on a shot,
        // so the shoot rows carry no "closest" text for it; Brutal still is.
        [TestCase(false, null, TestName = "TheShootRequest_AMeleeOnlyReader_IsNotNamed")]
        [TestCase(true, "Brutal", TestName = "TheShootRequest_BrutalBesideAMeleeOnlyReader_IsNamedAlone")]
        public async Task TheShootRequest_NamesOnlyRulesThatCanApplyToAShot(bool brutal, string? expectedReaders)
        {
            SpecialRuleDefinition[] rules = brutal
                ? new[] { MeleeOnlyReader(), ClosestTarget361Definitions.ExtraHit() }
                : new[] { MeleeOnlyReader() };
            DataBinding<UnitData> shooter = Unit(_us, "Shooter", Origin, Gun("Rifle"), rules);
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);
            _requester.Shots.Enqueue(("Rifle", "Far"));

            await Choose(new CombatActionContext(_ctx, shooter, isMelee: false));

            Assert.That(_requester.Ranged!.ClosestTargetReaders, Is.EqualTo(expectedReaders));
            if (expectedReaders == null)
                Assert.That(_log.Entries.Where(e => e.Message.Contains("closest valid target")), Is.Empty);
        }

        // --- #480 review, test gap: the defender chooser after a REAL charge move ------------------------------------

        // The charger (Charge 12" + a one-shot Fast grant: declared reach 16 + 3 = 19") moves 14.5" east through the real
        // MovementStage (which records the declared budget, then spends the grant) into contact with A (17" at activation
        // start) and B (just beyond A). A rival R stood 16" north - inside the declared reach, outside the 15" a budget
        // recomputed after the move would give. The defender chooser's marks are the engine's judgement on the RECORDED
        // budget: R was nearer and chargeable, so neither contacted unit is marked; with R at 20" (out of any reach) A is.
        [TestCase(16f, false, TestName = "TheDefenderChooser_AfterARealMove_ReadsTheRecordedBudget_ARivalInReachWins")]
        [TestCase(20f, true, TestName = "TheDefenderChooser_AfterARealMove_ARivalOutOfReach_LeavesTheNearerContactMarked")]
        public async Task TheDefenderChooser_AfterARealMove(float rivalGap, bool expectAMarked)
        {
            DataBinding<UnitData> charger = Unit(_us, "Charger", Origin, Blade(), ClosestTarget361Definitions.ExtraHit());
            GrantOnce(charger, "Fast");
            DataBinding<UnitData> a = Enemy("A", 17f, 0);
            Position aFront = a.GetValue().ModelBindings[0].GetValue().Position;
            DataBinding<UnitData> b = Enemy("B", 0.5f, 1, at: aFront);
            Enemy("Rival", rivalGap, 1);
            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            _requester.MoveEastInches = 14.5f;
            await Move(activation);
            Assert.That(activation.ChargeBudgetAtMove!.Unit, Is.EqualTo(16f).Within(0.001f),
                "precondition: the real move recorded the declared budget");

            var combat = new CombatActionContext(_ctx, charger, isMelee: true, attackerMoved: true, isCharging: true,
                activationContext: activation);
            await ChooseDefender(combat, "A");
            ChooseMeleeDefenderRequest request = _requester.Melee!;

            Assert.Multiple(() =>
            {
                Assert.That(request.ValidOptions.Select(o => o.Name), Is.EquivalentTo(new[] { "A", "B" }),
                    "precondition: the move contacts both");
                Assert.That(request.IsClosestValidTarget(a), Is.EqualTo(expectAMarked));
                Assert.That(request.IsClosestValidTarget(b), Is.False, "B was farther than A");
            });
        }

        // --- #480 review, finding 2: the strike-back estimate prices the charger as moved --------------------------

        // Engine parity. A Guarded (+1 Defense while unmoved) charger of three models without melee weapons - so its own swings kill
        // nothing and the estimate's survivor step is out of the comparison - charges three Claws models 4" away. The
        // estimate is taken BEFORE the charge, as the planner takes it; then the real MovementStage moves the charger
        // (stamping MovedThisRound) and the real StrikeBackStage resolves the three Claws attacks: 1.5 hits at Defense 4,
        // Guarded forfeit - 0.75 wounds. The estimate with chargerMoved (from the launch distance) says the same; the old
        // default (the live, unmoved token) said 0.5.
        [Test]
        public async Task TheStrikeBackEstimate_MatchesTheRealStages_ForAGuardedCharger()
        {
            // Three models (so the wound allocation is a real choice and raises its request), in a file going west.
            DataBinding<UnitData> charger = Unit(_us, "Guards", Enumerable.Range(0, 3)
                    .Select(i => Model(new Position(Origin.x - i * 1.5f, Origin.z), Gun("Rifle"))).ToArray(),
                NotMoved361Definitions.PlusDefense());
            DataBinding<UnitData> claws = Enemy("Claws", 4f, 0, melee: true);
            const float origin = 4f;
            float Estimate(bool? chargerMoved) => FDG.Ai.Tactician.CombatMath.EstimateMelee(_ctx.RuleEvaluator, charger,
                claws, chargeOriginInches: origin, chargerMoved: chargerMoved).DefenderReturn.ExpectedWounds;
            float planned = Estimate(FDG.Ai.Tactician.CombatMath.ChargerMovedFrom(origin));
            float live = Estimate(null);

            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            _requester.MoveEastInches = 2f;
            await Move(activation);
            Assert.That(charger.GetValue().Tokens.HasToken(TokenType.MovedThisRound), Is.True,
                "precondition: the charge move stamped the token");
            MoveIntoContact(charger, claws); // the scripted path stops short; stand it in base contact
            var melee = new CombatActionContext(_ctx, charger, isMelee: true, isCharging: true);
            melee.SetDefender(claws);
            melee.SetInRangeAttackers(charger.ModelBindings());
            melee.SetInRangeDefenders(claws.ModelBindings());
            await StrikeBack(melee);
            float resolved = _requester.Wounds.Single().TotalWoundsToAssign;

            Assert.Multiple(() =>
            {
                Assert.That(_requester.Wounds.Single().UnitReceivingWounds.GetValue().Name, Is.EqualTo("Guards"));
                Assert.That(resolved, Is.EqualTo(0.75f).Within(0.0001f), "the strike-backs at a moved Guarded unit");
                Assert.That(planned, Is.EqualTo(resolved).Within(0.0001f), "the pre-charge estimate agrees");
                Assert.That(live, Is.EqualTo(0.5f).Within(0.0001f), "control: the unmoved token prices Guarded's +1");
            });
        }

        private static SpecialRuleDefinition[] ChargerRules(string rules) => rules switch
        {
            "Gunner" => new[] { ClosestTarget361Definitions.Gunner() },
            "Gunner+Enhanced" => new[] { ClosestTarget361Definitions.Gunner(), ClosestTarget361Definitions.EnhancedGunner() },
            "Gunner+Brutal" => new[] { ClosestTarget361Definitions.Gunner(), ClosestTarget361Definitions.ExtraHit() },
            _ => throw new System.ArgumentException(rules),
        };

        // A hypothetical melee-only closest-target rule (no supplement ships one): +1 extra hit on a 6 when charging the
        // closest valid target.
        private static SpecialRuleDefinition MeleeOnlyReader() => new("Melee Probe",
            new[]
            {
                new HookEntry(EHookID.Shooting_OnHitRollComplete,
                    new Condition.And(new Condition.IsMelee(), ClosestTarget361Definitions.Closest),
                    new Effect.AddExtraHit(6, 1), ELifetime.ThisAttack),
            },
            System.Array.Empty<ActivatedAbility>());

        // --- helpers --------------------------------------------------------------------------------------------

        private static Weapon Gun(string name) => new Weapon(name, 24f, 1, 0);
        private static Weapon Blade() => new Weapon("Blade", 0f, 1, 0);

        private DataBinding<ModelData> Model(Position at, params Weapon[] weapons) =>
            _store.GetDataBinding<ModelData>(_store.Create(new ModelData(BaseRadius, weapons.ToList(), at, _store)));

        private DataBinding<UnitData> Unit(PlayerID player, string name, Position at, Weapon weapon,
            params SpecialRuleDefinition[] rules) => Unit(player, name, at, new[] { weapon }, rules);

        private DataBinding<UnitData> Unit(PlayerID player, string name, Position at, Weapon[] weapons,
            params SpecialRuleDefinition[] rules) => Unit(player, name, new[] { Model(at, weapons) }, rules);

        private DataBinding<UnitData> Unit(PlayerID player, string name, DataBinding<ModelData>[] models,
            params SpecialRuleDefinition[] rules)
        {
            var unit = new UnitData(player, name, quality: 4, defense: 4, modelBindings: models.ToList());
            foreach (SpecialRuleDefinition rule in rules) unit.AttachRuleDefinition(new ResolvedRule(rule.Name, rule));
            DataBinding<UnitData> binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(player, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }

        // Enemy k stands in compass direction k (east, north, west, south) from `at`, `gap` inches base edge to base edge.
        // Three models in a file going away from `at` (so a wound allocation is a real choice and raises its request); the
        // nearest one sets the unit's distance.
        private DataBinding<UnitData> Enemy(string name, float gap, int direction, Position? at = null, bool melee = false)
        {
            Position from = at ?? Origin;
            float centre = gap + 2f * BaseRadius;
            (float dx, float dz) = (direction % 4) switch { 0 => (1f, 0f), 1 => (0f, 1f), 2 => (-1f, 0f), _ => (0f, -1f) };
            Weapon[] weapons = melee ? new[] { new Weapon("Claws", 0f, 1, 0) } : System.Array.Empty<Weapon>();
            DataBinding<ModelData>[] models = Enumerable.Range(0, 3)
                .Select(i => Model(new Position(from.x + dx * (centre + i * 1.5f), from.z + dz * (centre + i * 1.5f)),
                    weapons))
                .ToArray();
            return Unit(_them, name, models);
        }

        private static void GrantOnce(DataBinding<UnitData> unit, string ruleName) =>
            unit.GetValue().Tokens.AddToken(new Token(TokenType.RuleGrant, 1, new TokenClearTrigger.FirstTrigger(),
                Payload: new TokenPayload.RuleGrant(ruleName, ELifetime.NextTrigger)));

        private static void MoveIntoContact(DataBinding<UnitData> mover, DataBinding<UnitData> target)
        {
            ModelData model = mover.GetValue().ModelBindings[0].GetValue();
            Position t = target.GetValue().ModelBindings[0].GetValue().Position;
            Position m = model.Position;
            float dx = m.x - t.x, dz = m.z - t.z;
            float length = System.MathF.Sqrt(dx * dx + dz * dz);
            float centre = 2f * BaseRadius + 0.05f;
            model.SetPosition(new Position(t.x + dx / length * centre, t.z + dz / length * centre));
        }

        private async Task Move(UnitActionContext activation)
        {
            var movement = new MovementStage(_ctx, new NoOpLayer<IUnitActionContext>());
            movement.BackToChooseAction.Bind("back");
            movement.OnFinishedMovement.Bind("moved");
            await movement.Enter(activation);
        }

        private async Task ChooseDefender(CombatActionContext combat, string defender)
        {
            _requester.Defender = defender;
            var stage = new ChooseMeleeDefenderStage(_ctx, new NoOpLayer<ICombatActionContext>());
            stage.OnDefenderChosen.Bind("chosen");
            stage.BackToChooseAction.Bind("back");
            await stage.Enter(combat);
            Assert.That(combat.DefendingUnit.GetValue().Name, Is.EqualTo(defender), "precondition: the defender is chosen");
        }

        private async Task<ICombatMetadata> ChooseDefenderAndSwing(IUnitActionContext activation,
            DataBinding<UnitData> charger, string defender)
        {
            var combat = new CombatActionContext(_ctx, charger, isMelee: true, attackerMoved: true, isCharging: true,
                activationContext: activation);
            await ChooseDefender(combat, defender);
            combat.SetAttackWeapon(charger.GetValue().GetMeleeWeapons().First(), out _);
            return combat.ConsumeAttackIntoContext(_ctx);
        }

        private async Task Choose(CombatActionContext combat)
        {
            var stage = new ChooseRangedAttackStage(_ctx, new NoOpLayer<ICombatActionContext>());
            stage.OnChoseWeapon.Bind("chose");
            stage.BackToChooseAction.Bind("back");
            stage.OnNoValidShots.Bind("none");
            await stage.Enter(combat);
        }

        private async Task StrikeBack(ICombatActionContext melee)
        {
            var stage = new StrikeBackStage(_ctx, new NoOpLayer<ICombatActionContext>());
            stage.FinishedStrikingBack.Bind("done");
            stage.OnAttackerKilled.Bind("killed");
            await stage.Enter(melee);
        }

        // The swing's expected hits through the real hit stage (one attack, Quality 4), halved for Defense 4 - comparable
        // with the wound totals the other cases read off the allocation request.
        private async Task<float> HitWounds(ICombatMetadata attack)
        {
            var hit = new RollToHitStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            hit.NextStage.Bind("done");
            attack.AddResult(new DetermineHitRollResults(4, 1));
            await hit.Enter(attack);
            Assert.That(attack.QueryForResult(out RollToHitResults hits), Is.True);
            return hits.SuccessfulHitList.Sum(h => h.HitCount) * 0.5f;
        }

        private static WeaponTargetStats Row(ChooseRangedAttackRequest request, string weapon, string target) =>
            request.WeaponOptions.Single(o => o.Weapon.Name == weapon).WeaponTargetStats
                .Single(s => s.TargetUnit.GetValue().Name == target);

        // A Takedown-Shot-shaped extra shot: once per game, at the chosen target, one plain attack (no profile rules).
        private static SpecialRuleDefinition ExtraShot() => new SpecialRuleDefinition("Extra Shot",
            System.Array.Empty<HookEntry>(),
            new[]
            {
                new ActivatedAbility(EHookID.Combat_OnAttackWindow, new Cost.OncePerGame(),
                    new TargetSelector(0f, 1, 1, ETargetAffinity.Foe, false),
                    new Effect.ExtraAttack("Extra Shot", Attacks: 1, ArmorPenetration: 0,
                        WithRules: System.Array.Empty<string>()),
                    new Condition.Not(new Condition.IsMelee())),
            },
            ERuleScope.Unit);

        // The shipped Quick Shot shape (QuickShotRuleIntegrationTests).
        private static readonly SpecialRuleDefinition QuickShotRule = new("Quick Shot",
            new[]
            {
                new HookEntry(EHookID.Activation_OnActionChoice, new Condition.Always(), new Effect.ShootAfterRush(),
                    ELifetime.ThisActivation),
            },
            System.Array.Empty<ActivatedAbility>());

        // Instinctive's compulsion (CompelClosestTargetRuleIntegrationTests' shape, the capability entry only).
        private static readonly SpecialRuleDefinition InstinctiveRule = new("Instinctive",
            new[]
            {
                new HookEntry(EHookID.Lifecycle_OnCapabilityQuery, new Condition.MostModelsHaveThisRule(),
                    new Effect.CompelClosestTarget(), ELifetime.UntilEndOfGame),
            },
            System.Array.Empty<ActivatedAbility>());

        private sealed class NeverFallback
            : IStageResolver<ChooseRangedAttackRequest, CancellableResult<RangedAttackChoice>>
        {
            public Task<CancellableResult<RangedAttackChoice>> Resolve(ChooseRangedAttackRequest request) =>
                throw new System.InvalidOperationException("the Tactician found nothing selectable");
        }

        // Answers every request the cases above raise: the path prompt (straight east), the ranged chooser (the next
        // queued weapon x target, or the Tactician resolver when one is set), the defender chooser (by name), the
        // extra-attack yes/no (yes), the melee weapon menu (first), and the wound allocation (captured, auto-filled).
        private sealed class ScriptedRequester : IPlayerRequestByID
        {
            public float MoveEastInches;
            public string? Defender;
            public readonly Queue<(string Weapon, string Target)> Shots = new();
            public TacticianRangedAttackResolver? Tactician;
            public TacticianMeleeDefenderResolver? MeleeAi;
            public ChooseRangedAttackRequest? Ranged { get; private set; }
            public ChooseMeleeDefenderRequest? Melee { get; private set; }
            public DefineMovementPathRequest? Move { get; private set; }
            public bool YesNoAsked { get; private set; }
            public readonly List<AssignWoundsRequest> Wounds = new();

            public async Task<TReply> RequestDecision<TRequest, TReply>(TRequest request)
                where TRequest : IStageTaskRequest<TReply>
            {
                switch (request)
                {
                    case DefineMovementPathRequest move:
                    {
                        Move = move;
                        List<ModelMoveEntry> entries = move.UnitDataBinding.GetValue().ModelBindings
                            .Where(m => m.GetValue().GetIsAlive())
                            .Select(m => new ModelMoveEntry(m, new List<Position>
                            {
                                new Position(m.GetValue().Position.x + MoveEastInches, m.GetValue().Position.z),
                            }))
                            .ToList();
                        return (TReply)(object)new Selected<List<ModelMoveEntry>>(entries);
                    }
                    case ChooseRangedAttackRequest ranged:
                    {
                        Ranged = ranged;
                        if (Tactician != null) return (TReply)(object)await Tactician.Resolve(ranged);
                        (string weapon, string target) = Shots.Dequeue();
                        WeaponOption option = ranged.WeaponOptions.Single(o => o.Weapon.Name == weapon);
                        WeaponTargetStats row = option.WeaponTargetStats.Single(s => s.TargetUnit.GetValue().Name == target);
                        Assert.That(ClosestValidTarget.IsOffered(row), Is.True, $"precondition: {weapon} -> {target} is offered");
                        return (TReply)(object)new Selected<RangedAttackChoice>(new RangedAttackChoice(option.Weapon, row.TargetUnit));
                    }
                    case ChooseMeleeDefenderRequest melee:
                    {
                        Melee = melee;
                        if (MeleeAi != null) return (TReply)(object)await MeleeAi.Resolve(melee);
                        var pick = melee.ValidOptions.Single(o => o.Name == Defender);
                        return (TReply)(object)new Selected<DataBinding<UnitData>>(pick.Option);
                    }
                    case YesNoRequest:
                        YesNoAsked = true;
                        return (TReply)(object)true;
                    case StringSelectionRequest menu:
                        return (TReply)(object)menu.ValidOptions[0];
                    case AssignWoundsRequest wounds:
                    {
                        Wounds.Add(wounds);
                        var result = new AssignWoundsResults(wounds.UnitReceivingWounds, wounds.TotalWoundsToAssign);
                        result.AutoFill();
                        return (TReply)(object)result;
                    }
                    case SelectionRequest<ModelData> selection:
                        return (TReply)(object)selection.ValidOptions[0].Option;
                }
                throw new System.InvalidOperationException("Unexpected request: " + request.GetType());
            }
        }
    }
}
