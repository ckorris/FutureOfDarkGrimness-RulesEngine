using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Players;
using FDG.Presentation;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Dispatch.Contexts;
using FDG.Rules.Foundation;
using FDG.Stages;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using NUnit.Framework;

namespace FDG.Tests
{
    // #477 - OPR 3.6.1 Immobile: "May not move or be moved, and may only use Hold actions." (3.6.0: "May only use Hold
    // actions."). The new half is a capability answer (Effect.CannotBeMoved at Lifecycle_OnCapabilityQuery, read through
    // CapabilityRuleQueries.MovementForbiddenBy) that every path moving a unit outside its own declared action asks:
    //  - GameOperationServices.MoveUnit - every triggered move: an enemy's forced move (Mind Control, Deep Hypnosis,
    //    Seductive Invocation) and the unit's own (Harassing / Hit & Run / Guerrilla);
    //  - PileInStage - a charged Immobile defender does not pile in, and the melee still resolves;
    //  - ConsolidateStage - an Immobile survivor does not consolidate;
    //  - RepositionPlacement at activation start / end (the 3.6 move family and the older placement shape).
    // Placement is not movement (plan D5): deployment, the deploy-time Vanguard reposition and Ambush arrival stay
    // (pinned in VanguardRuleIntegrationTests / AmbushRuleIntegrationTests). Each refusal is logged, never silent.
    // Every case has a non-Immobile control through the same path.
    [TestFixture]
    public class Immobile361RuleIntegrationTests
    {
        private const string MindControlKey = "Mind Control";

        private GameDataStore _store = null!;
        private PlayerID _owner;
        private PlayerID _victim;
        private CapturingLog _log = null!;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _owner = new PlayerID(System.Guid.NewGuid());
            _victim = new PlayerID(System.Guid.NewGuid());
            _log = new CapturingLog();
        }

        // --- the catalog entry ----------------------------------------------------------------------------------

        [Test]
        public void Catalog_Immobile_Carries361Text_AndBothAnswers()
        {
            Assert.That(CoreRuleCatalog.Immobile.Description,
                Is.EqualTo("May not move or be moved, and may only use Hold actions."));
            Assert.That(CoreRuleCatalog.Immobile.Passive.Select(entry => (entry.HookID, entry.Effect.GetType())),
                Is.EquivalentTo(new[]
                {
                    (EHookID.Activation_OnActionChoice, typeof(Effect.RestrictActions)),
                    (EHookID.Lifecycle_OnCapabilityQuery, typeof(Effect.CannotBeMoved)),
                }));
        }

        [Test]
        public void TheQuery_ReadsTheOperation_NotTheName()
        {
            var evaluator = new RuleEvaluator(new FixedDiceRoller(4));
            DataBinding<UnitData> immobile = MakeUnit(_victim, 10f, CoreRuleCatalog.Immobile);
            DataBinding<UnitData> rooted = MakeUnit(_victim, 20f, new SpecialRuleDefinition("Rooted",
                new[]
                {
                    new HookEntry(EHookID.Lifecycle_OnCapabilityQuery, new Condition.Always(),
                        new Effect.CannotBeMoved(), ELifetime.UntilEndOfGame),
                },
                System.Array.Empty<ActivatedAbility>()));
            DataBinding<UnitData> plain = MakeUnit(_victim, 30f);

            Assert.Multiple(() =>
            {
                Assert.That(CapabilityRuleQueries.MovementForbiddenBy(immobile.GetValue(), evaluator), Is.EqualTo("Immobile"));
                Assert.That(CapabilityRuleQueries.MovementForbiddenBy(rooted.GetValue(), evaluator), Is.EqualTo("Rooted"),
                    "any rule authoring the op is honoured, under its own name");
                Assert.That(CapabilityRuleQueries.CanBeMoved(plain.GetValue(), evaluator), Is.True);
            });
        }

        // --- forced / triggered moves through GameOperationServices.MoveUnit ------------------------------------

        [Test]
        public async Task MindControl_OnAnImmobileUnit_DoesNotMoveIt_AndTheLogSaysWhy()
        {
            var requester = new PushRequester(dx: 3f);
            DataBinding<UnitData> pod = MakeUnit(_victim, 10f, CoreRuleCatalog.Immobile, name: "Drop Pod");

            await FailTestThen(requester, MakeUnit(_owner, 0f), pod, MindControlMove());

            Assert.Multiple(() =>
            {
                Assert.That(requester.MovesAsked, Is.EqualTo(0), "the caster is never asked for a path");
                Assert.That(X(pod), Is.EqualTo(10f).Within(0.001f), "it stays put");
                Assert.That(pod.GetValue().Tokens.HasToken(
                        RuleOperation.InvokeTriggeredMove.OncePerRoundMoveToken(MindControlKey)), Is.False,
                    "nothing moved, so the once-per-round marker is not spent");
                Assert.That(_log.Lines, Does.Contain("Drop Pod is Immobile (may not move or be moved) - it is not moved."));
            });
        }

        [Test]
        public async Task MindControl_OnAPlainUnit_StillMovesIt()
        {
            var requester = new PushRequester(dx: 3f);
            DataBinding<UnitData> victim = MakeUnit(_victim, 10f);

            await FailTestThen(requester, MakeUnit(_owner, 0f), victim, MindControlMove());

            Assert.That(requester.MovesAsked, Is.EqualTo(1));
            Assert.That(X(victim), Is.EqualTo(13f).Within(0.001f), "the control: moved 3\"");
        }

        [Test]
        public async Task AnImmobileUnitsOwnTriggeredMove_IsRefusedToo()
        {
            // Harassing / Hit & Run / Guerrilla on an Immobile unit (a self-move, no controller): "may not move".
            var requester = new PushRequester(dx: 2f);
            DataBinding<UnitData> pod = MakeUnit(_victim, 10f, CoreRuleCatalog.Immobile, name: "Drop Pod");
            var ctx = new TriggeredMoveTestContext(_store, requester, textOutput: _log);

            await OperationExecutor.Execute(new List<RuleOperation>
            {
                new RuleOperation.InvokeTriggeredMove(pod.GetValue(), 3f, IsOptional: true),
            }, new GameOperationServices(ctx));

            Assert.That(requester.MovesAsked, Is.EqualTo(0));
            Assert.That(X(pod), Is.EqualTo(10f).Within(0.001f));
            Assert.That(_log.Lines, Does.Contain("Drop Pod is Immobile (may not move or be moved) - it is not moved."));
        }

        [Test]
        public async Task APlainUnitsOwnTriggeredMove_StillMoves()
        {
            // The control for the case above.
            var requester = new PushRequester(dx: 2f);
            DataBinding<UnitData> unit = MakeUnit(_victim, 10f);
            var ctx = new TriggeredMoveTestContext(_store, requester, textOutput: _log);

            await OperationExecutor.Execute(new List<RuleOperation>
            {
                new RuleOperation.InvokeTriggeredMove(unit.GetValue(), 3f, IsOptional: true),
            }, new GameOperationServices(ctx));

            Assert.That(requester.MovesAsked, Is.EqualTo(1));
            Assert.That(X(unit), Is.EqualTo(12f).Within(0.001f));
        }

        [Test]
        public async Task MindControl_OnAMultiModelImmobileUnit_MovesNoModel()
        {
            var requester = new PushRequester(dx: 3f);
            DataBinding<UnitData> battery = MakeUnit(_victim, 10f, CoreRuleCatalog.Immobile, name: "Gun Battery",
                models: 3);

            await FailTestThen(requester, MakeUnit(_owner, 0f), battery, MindControlMove());

            Assert.That(requester.MovesAsked, Is.EqualTo(0));
            Assert.That(battery.GetValue().ModelBindings.Select(m => m.GetValue().Position.x),
                Is.EqualTo(new[] { 10f, 10f, 10f }), "no model of the unit moves");
            Assert.That(_log.Lines, Does.Contain("Gun Battery is Immobile (may not move or be moved) - it is not moved."));
        }

        // --- activation-time repositions -------------------------------------------------------------------------

        [TestCase(true, TestName = "ActivationMove_TheThreeSixMoveShape_IsRefused")]
        [TestCase(false, TestName = "ActivationMove_TheOlderPlacementShape_IsRefused")]
        public async Task AnActivationTimeReposition_IsRefusedForAnImmobileUnit(bool asMove)
        {
            var requester = new PushRequester(dx: 2f);
            DataBinding<UnitData> pod = MakeUnit(_victim, 10f, CoreRuleCatalog.Immobile, name: "Drop Pod");
            var ctx = new TriggeredMoveTestContext(_store, requester, textOutput: _log);

            await RepositionPlacement.OfferFromOperations(ctx, pod.GetValue(),
                new List<RuleOperation> { new RuleOperation.RepositionModels(3f, AsMove: asMove) });

            Assert.That(requester.MovesAsked + requester.PlacementsAsked, Is.EqualTo(0), "nothing is offered");
            Assert.That(X(pod), Is.EqualTo(10f).Within(0.001f));
            Assert.That(_log.Lines, Does.Contain("Drop Pod is Immobile (may not move or be moved) - it does not reposition."));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task AnActivationTimeReposition_IsStillOfferedToAPlainUnit(bool asMove)
        {
            var requester = new PushRequester(dx: 2f);
            DataBinding<UnitData> unit = MakeUnit(_victim, 10f);
            var ctx = new TriggeredMoveTestContext(_store, requester, textOutput: _log);

            await RepositionPlacement.OfferFromOperations(ctx, unit.GetValue(),
                new List<RuleOperation> { new RuleOperation.RepositionModels(3f, AsMove: asMove) });

            Assert.That(asMove ? requester.MovesAsked : requester.PlacementsAsked, Is.EqualTo(1), "the control");
        }

        [Test]
        public async Task TheDeployTimeReposition_IsPlacement_AndStillOffered()
        {
            // Vanguard / Fanatic: "may be placed anywhere fully within 9" of its position" right after deploying - part
            // of placing the unit (plan D5), so an Immobile unit is still asked.
            var requester = new PushRequester(dx: 2f);
            DataBinding<UnitData> pod = MakeUnit(_victim, 10f, CoreRuleCatalog.Immobile);
            var ctx = new TriggeredMoveTestContext(_store, requester, textOutput: _log);

            await RepositionPlacement.OfferFromOperations(ctx, pod.GetValue(),
                new List<RuleOperation> { new RuleOperation.RepositionModels(9f, 9f, "Vanguard") },
                RepositionPlacement.DeployRepositionTaskName, atDeployment: true);

            Assert.That(requester.PlacementsAsked, Is.EqualTo(1));
        }

        // --- melee: pile-in and consolidation (the real MeleeStage graph) ---------------------------------------

        // The StrikeBackConsolidationTests geometry: every die a 4, the charger's swing bounces, the defender's
        // strike-back kills the one-model charger, and the surviving defender is owed a 3" wipeout consolidation.
        [Test]
        public async Task AChargedImmobileDefender_DoesNotPileIn_FightsAnyway_AndDoesNotConsolidate()
        {
            var (ctx, requester, charger, defender) = BuildMelee(defenderRule: CoreRuleCatalog.Immobile);

            await RunMelee(ctx, charger);

            Assert.Multiple(() =>
            {
                Assert.That(charger.GetValue().GetIsAlive(), Is.False,
                    "the melee still resolved: the Immobile defender's in-range model struck back and killed the charger");
                Assert.That(defender.GetValue().ModelBindings[0].GetValue().Position.x, Is.EqualTo(22f).Within(0.0001f),
                    "no pile-in toward the charger");
                Assert.That(defender.GetValue().ModelBindings[0].GetValue().Position.z, Is.EqualTo(20f).Within(0.0001f),
                    "and no consolidation");
                Assert.That(requester.Consolidation, Is.Null, "the survivor is never asked to consolidate");
                Assert.That(_log.Lines, Does.Contain("Bastion is Immobile (may not move or be moved) - it does not pile in."));
                Assert.That(_log.Lines,
                    Does.Contain("Bastion is Immobile (may not move or be moved) - it does not consolidate."));
                Assert.That(_log.Lines.Any(line => line.StartsWith("Pile in:")), Is.False);
            });
        }

        [Test]
        public async Task AChargedPlainDefender_PilesIn_AndConsolidates()
        {
            var (ctx, requester, charger, defender) = BuildMelee(defenderRule: null);

            await RunMelee(ctx, charger);

            Assert.That(charger.GetValue().GetIsAlive(), Is.False);
            Assert.That(_log.Lines.Any(line => line.StartsWith("Pile in: 1 defender model(s)")), Is.True,
                "the control piles in");
            Assert.That(requester.Consolidation, Is.Not.Null, "and is offered the wipeout consolidation");
        }

        // A three-model Immobile charge target in a coherent line, its third model out of strike range: nothing piles
        // in, so only the two models already within 3" strike back (2 wounds on the Tough(6) charger); the plain
        // control piles the far model in and it strikes too. Every die a 4; the halberds' AP(3) wounds on every hit.
        [Test]
        public async Task AMultiModelImmobileDefender_OnlyItsInRangeModelsStrike_AndNoneMove()
        {
            var (ctx, _, charger, defender) = BuildMelee(defenderRule: CoreRuleCatalog.Immobile, defenderPositions:
                FarSpread, chargerTough: 6);
            List<(float x, float z)> before = Footprint(defender);

            await RunMelee(ctx, charger);

            Assert.Multiple(() =>
            {
                Assert.That(Footprint(defender), Is.EqualTo(before), "no defender model moved");
                Assert.That(charger.GetValue().ModelBindings[0].GetValue().WoundsDealt, Is.EqualTo(2),
                    "only the two in-range models struck back");
                Assert.That(_log.Lines, Does.Contain("Bastion is Immobile (may not move or be moved) - it does not pile in."));
            });
        }

        [Test]
        public async Task AMultiModelPlainDefender_PilesItsFarModelsIn_AndTheyStrike()
        {
            var (ctx, _, charger, defender) = BuildMelee(defenderRule: null, defenderPositions: FarSpread,
                chargerTough: 6);
            List<(float x, float z)> before = Footprint(defender);

            await RunMelee(ctx, charger);

            Assert.That(Footprint(defender), Is.Not.EqualTo(before), "the control piles in");
            Assert.That(charger.GetValue().ModelBindings[0].GetValue().WoundsDealt, Is.EqualTo(3),
                "and the piled-in model strikes too");
        }

        // r = 0.75 bases in a line from the charger at (20, 20): 0.5" and 2.1" edge gaps (inside 3") and 3.7" (outside
        // 3", inside a 3" pile-in), 0.1" apart so the unit is coherent.
        private static readonly Position[] FarSpread =
        {
            new Position(22f, 20f), new Position(23.6f, 20f), new Position(25.2f, 20f),
        };

        private static List<(float x, float z)> Footprint(DataBinding<UnitData> unit) =>
            unit.GetValue().Models.Select(m => (m.Position.x, m.Position.z)).ToList();

        // --- activation start / end through the real stages, with Wolfborn- and Dash-shaped rules ---------------

        // Wolfborn 3.6: "When this unit is activated, you may move all models with this rule in it by up to D3"."
        private static SpecialRuleDefinition WolfbornShape() => new("Wolfborn",
            new[]
            {
                new HookEntry(EHookID.Activation_OnActivationStart, new Condition.MostModelsHaveThisRule(),
                    new Effect.RepositionAtActivation(new DiceExpression.D3(), 0, Move: true), ELifetime.ThisActivation),
            },
            System.Array.Empty<ActivatedAbility>());

        // A "you may" activation-start move ability (the Speed Feat shape, once per game).
        private static SpecialRuleDefinition SprintShape() => new("Sprint",
            System.Array.Empty<HookEntry>(),
            new[]
            {
                new ActivatedAbility(EHookID.Activation_OnActivationStart, new Cost.OncePerGame(),
                    new TargetSelector(0f, 1, 1, ETargetAffinity.Self, RequireLineOfSight: false),
                    new Effect.TriggeredMove(3f, IsOptional: true), new Condition.Always(), Label: "Sprint"),
            });

        // Dash 3.6: "Once per round, at the end of this unit's activation, you may move ... by up to D3+1"."
        private static SpecialRuleDefinition DashShape() => new("Dash",
            System.Array.Empty<HookEntry>(),
            new[]
            {
                new ActivatedAbility(EHookID.Activation_OnEndOfActivation, new Cost.OncePerRound(),
                    new TargetSelector(0f, 1, 1, ETargetAffinity.Self, RequireLineOfSight: false),
                    new Effect.RepositionAtActivation(new DiceExpression.D3(), PlusInches: 1, Move: true),
                    new Condition.MostModelsHaveThisRule(), Label: "Dash"),
            });

        [Test]
        public async Task WolfDropPod_TakesNoActivationStartMove_RollsNoDie_AndKeepsItsBackOut()
        {
            var requester = new PushRequester(dx: 1f) { ThrowOnYesNo = true };
            var dice = new CountingDiceRoller(2);
            DataBinding<UnitData> pod = MakeUnit(_victim, 10f, CoreRuleCatalog.Immobile, name: "Wolf Drop Pod");
            Attach(pod, WolfbornShape());

            UnitActionContext activation = await RunActivationStart(pod, requester, dice);

            Assert.Multiple(() =>
            {
                Assert.That(requester.MovesAsked + requester.PlacementsAsked, Is.EqualTo(0), "no move is offered");
                Assert.That(dice.Rolls, Is.EqualTo(0), "the D3 is not rolled");
                Assert.That(activation.IrreversibleActionTaken, Is.False, "nothing happened, so Back still works");
                Assert.That(_log.Lines.Any(line => line.Contains("may not move or be moved")), Is.False,
                    "a passive the unit can never use is not logged (D19)");
            });
        }

        [Test]
        public async Task APlainWolfbornUnit_StillGetsItsActivationStartMove()
        {
            var requester = new PushRequester(dx: 1f);
            var dice = new CountingDiceRoller(2);
            DataBinding<UnitData> pack = MakeUnit(_victim, 10f, WolfbornShape(), name: "Pack");

            await RunActivationStart(pack, requester, dice);

            Assert.That(dice.Rolls, Is.EqualTo(1));
            Assert.That(requester.MovesAsked, Is.EqualTo(1));
            Assert.That(X(pack), Is.EqualTo(11f).Within(0.001f));
        }

        [Test]
        public async Task AnActivationStartMoveAbility_IsNotOffered_ToAnImmobileUnit_AndKeepsItsCost()
        {
            var requester = new PushRequester(dx: 1f) { ThrowOnYesNo = true };
            DataBinding<UnitData> pod = MakeUnit(_victim, 10f, CoreRuleCatalog.Immobile, name: "Drop Pod");
            Attach(pod, SprintShape());

            await RunActivationStart(pod, requester, new FixedDiceRoller(2));

            Assert.That(requester.YesNosAsked, Is.EqualTo(0), "no \"Use Sprint on Drop Pod?\"");
            Assert.That(requester.MovesAsked, Is.EqualTo(0));
            var evaluator = new RuleEvaluator(new FixedDiceRoller(2));
            Assert.That(evaluator.GatherOffers(new ActivationStartContext(pod.GetValue())).Select(o => o.RuleName),
                Does.Contain("Sprint"), "the once-per-game cost was not spent");
        }

        [Test]
        public async Task AnActivationStartMoveAbility_IsStillOffered_ToAPlainUnit()
        {
            var requester = new PushRequester(dx: 1f);
            DataBinding<UnitData> unit = MakeUnit(_victim, 10f, SprintShape(), name: "Runners");

            await RunActivationStart(unit, requester, new FixedDiceRoller(2));

            Assert.That(requester.YesNosAsked, Is.EqualTo(1));
            Assert.That(requester.MovesAsked, Is.EqualTo(1));
        }

        [Test]
        public async Task Dash_IsNotResolved_ForAnImmobileUnit_SoItsRoundIsNotSpent()
        {
            var requester = new PushRequester(dx: 1f) { ThrowOnYesNo = true };
            DataBinding<UnitData> pod = MakeUnit(_victim, 10f, CoreRuleCatalog.Immobile, name: "Drop Pod");
            Attach(pod, DashShape());

            await RunEndOfActivation(pod, requester);

            Assert.That(requester.MovesAsked, Is.EqualTo(0));
            Assert.That(_log.Lines.Any(line => line.Contains("Dash applies")), Is.False, "nothing was resolved");
            var evaluator = new RuleEvaluator(new FixedDiceRoller(2));
            Assert.That(evaluator.GatherOffers(new ActivationEndContext(pod.GetValue())).Select(o => o.RuleName),
                Does.Contain("Dash"), "the once-per-round cost was not spent");
        }

        [Test]
        public async Task Dash_IsStillResolved_ForAPlainUnit()
        {
            var requester = new PushRequester(dx: 1f);
            DataBinding<UnitData> unit = MakeUnit(_victim, 10f, DashShape(), name: "Runners");

            await RunEndOfActivation(unit, requester);

            Assert.That(requester.MovesAsked, Is.EqualTo(1));
            Assert.That(_log.Lines, Does.Contain("Runners: Dash applies."));
        }

        // --- the validator: the op alone would leave the unit free to walk -----------------------------------

        [Test]
        public void TheValidator_RejectsCannotBeMoved_WithoutAHoldRestriction()
        {
            var halfImmobile = new SpecialRuleDefinition("Half-Immobile",
                new[]
                {
                    new HookEntry(EHookID.Lifecycle_OnCapabilityQuery, new Condition.Always(),
                        new Effect.CannotBeMoved(), ELifetime.UntilEndOfGame),
                },
                System.Array.Empty<ActivatedAbility>());
            var validator = new RuleValidator();

            Assert.That(validator.ValidateAuthoring(halfImmobile).Select(v => v.Describe()),
                Has.One.Contains("'cannotBeMoved' stops forced moves only"));
            Assert.That(validator.ValidateAuthoring(CoreRuleCatalog.Immobile), Is.Empty, "Immobile pairs it with [Hold]");
        }

        // --- the AI does not value a forced move it cannot make -------------------------------------------------

        [Test]
        public void Tactician_PricesAForcedMoveSpell_AtNothing_OnAnImmobileTarget()
        {
            // Seductive Invocation / Deep Hypnosis: "Morale Test; if failed you may move it by up to 6"".
            var evaluator = new RuleEvaluator(new FixedDiceRoller(4));
            var spell = new RuntimeSpell(new SpellDefinition("Seductive Invocation", 1,
                    new TargetSelector(18f, 1, 1, ETargetAffinity.Foe, RequireLineOfSight: true),
                    new Effect.MoraleTestThen(new Effect.TriggeredMove(6f, IsOptional: true, "Seductive Invocation"))),
                System.Array.Empty<ResolvedRule>());
            DataBinding<UnitData> caster = MakeUnit(_owner, 0f);

            float onPod = SpellValuation.TargetValue(evaluator, caster, spell,
                MakeUnit(_victim, 10f, CoreRuleCatalog.Immobile), targetIsFriendlyToCaster: false);
            float onPlain = SpellValuation.TargetValue(evaluator, caster, spell,
                MakeUnit(_victim, 12f), targetIsFriendlyToCaster: false);

            Assert.That(onPod, Is.EqualTo(0f), "the engine refuses the move, so the cast buys nothing");
            Assert.That(onPlain, Is.GreaterThan(0f), "the control keeps the placeholder value");
        }

        // --- helpers --------------------------------------------------------------------------------------------

        private static Effect MindControlMove() => new Effect.TriggeredMove(6f, IsOptional: true, MindControlKey);

        private async Task FailTestThen(IPlayerRequestByID requester, DataBinding<UnitData> owner,
            DataBinding<UnitData> victim, Effect onFailure)
        {
            // Quality 4 needs a 4+; a die fixed to 1 fails (the MindControlOncePerRoundRuleIntegrationTests harness).
            var ctx = new TriggeredMoveTestContext(_store, requester, new FixedDiceRoller(1), textOutput: _log);
            await OperationExecutor.Execute(new List<RuleOperation>
            {
                new RuleOperation.InvokeMoraleTestThen(owner.GetValue(), victim.GetValue(), onFailure),
            }, new GameOperationServices(ctx));
        }

        private static float X(DataBinding<UnitData> unit) =>
            unit.GetValue().ModelBindings[0].GetValue().PositionBinding.GetValue().x;

        private DataBinding<UnitData> MakeUnit(PlayerID player, float x, SpecialRuleDefinition? rule = null,
            string name = "Test Unit", int models = 1)
        {
            var modelBindings = new List<DataBinding<ModelData>>();
            for (int i = 0; i < models; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon>(), new Position(x, 10f + i * 1.2f), _store);
                modelBindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(player, name, quality: 4, defense: 4, modelBindings: modelBindings);
            DataBinding<UnitData> binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            if (rule != null) binding.GetValue().AttachRuleDefinition(new ResolvedRule(rule.Name, rule));
            _store.Create(new ArmyData(player, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }

        private static void Attach(DataBinding<UnitData> unit, SpecialRuleDefinition rule) =>
            unit.GetValue().AttachRuleDefinition(new ResolvedRule(rule.Name, rule));

        private async Task<UnitActionContext> RunActivationStart(DataBinding<UnitData> unit, IPlayerRequestByID requester,
            IDiceRoller dice)
        {
            var ctx = new TriggeredMoveTestContext(_store, requester, dice, textOutput: _log);
            var activation = new UnitActionContext(ctx, unit);
            activation.Reset(unit);
            var stage = new ActivationStartStage(ctx, new NoOpLayer<IUnitActionContext>());
            stage.OnFinished.Bind("done");
            await stage.Enter(activation);
            return activation;
        }

        private async Task RunEndOfActivation(DataBinding<UnitData> unit, IPlayerRequestByID requester)
        {
            var ctx = new TriggeredMoveTestContext(_store, requester, new FixedDiceRoller(2), textOutput: _log);
            var turn = new SingleTurnContext(ctx, unit.GetValue().PlayerID, new List<DataBinding<UnitData>> { unit });
            turn.ChooseUnitToActivate(unit);
            var stage = new ReconcileEndOfActivationStage(ctx, new NoOpLayer<ISingleTurnContext>());
            stage.OnFinished.Bind("done");
            await stage.Enter(turn);
        }

        private (WoundTestContext ctx, MeleeRequester requester, DataBinding<UnitData> charger,
            DataBinding<UnitData> defender) BuildMelee(SpecialRuleDefinition? defenderRule,
            Position[]? defenderPositions = null, int chargerTough = 1)
        {
            var requester = new MeleeRequester();
            var ctx = new WoundTestContext(_store, requester, new FixedFaceDiceRoller(4), textOutput: _log);

            var chargerPlayer = new PlayerID(System.Guid.NewGuid());
            var defenderPlayer = new PlayerID(System.Guid.NewGuid());
            _store.Create(new TeamData(0, new List<PlayerID> { chargerPlayer }));
            _store.Create(new TeamData(1, new List<PlayerID> { defenderPlayer }));

            DataBinding<UnitData> charger = MakeMeleeUnit(chargerPlayer, "Charger", defense: 4,
                new Weapon("Blade", rangeInches: 0f, attacks: 1, armorPenetration: 0), new Position(20f, 20f));
            if (chargerTough > 1) charger.GetValue().ModelBindings[0].GetValue().SetMaxWounds(chargerTough);
            // Bases r = 0.75 with centres 2" apart: 0.5" edge to edge - inside strike range, short of base contact, so
            // a pile-in would visibly move it.
            DataBinding<UnitData> defender = MakeMeleeUnit(defenderPlayer, "Bastion", defense: 2,
                new Weapon("Halberd", rangeInches: 0f, attacks: 1, armorPenetration: 3),
                defenderPositions ?? new[] { new Position(22f, 20f) });
            if (defenderRule != null)
            {
                defender.GetValue().AttachRuleDefinition(new ResolvedRule(defenderRule.Name, defenderRule));
            }

            _store.Create(new ArmyData(chargerPlayer, new List<DataBinding<UnitData>> { charger }));
            _store.Create(new ArmyData(defenderPlayer, new List<DataBinding<UnitData>> { defender }));
            return (ctx, requester, charger, defender);
        }

        private static async Task RunMelee(WoundTestContext ctx, DataBinding<UnitData> charger)
        {
            var melee = new MeleeStage(ctx, new NoOpLayer<IUnitActionContext>());
            melee.OnFinishedMelee.Bind("finishedMelee");
            melee.BackToChooseAction.Bind("backToChooseAction");
            await melee.Enter(new UnitActionContext(ctx, charger));
        }

        private DataBinding<UnitData> MakeMeleeUnit(PlayerID player, string name, int defense, Weapon weapon,
            params Position[] positions)
        {
            var models = positions.Select(position => _store.GetDataBinding<ModelData>(_store.Create(
                new ModelData(baseRadiusInches: 0.75f, weapons: new List<Weapon> { weapon },
                    initialPosition: position, gameDataStore: _store)))).ToList();
            var unit = new UnitData(player, name, quality: 4, defense: defense, models);
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
        }

        // Counts every roll, so a test can say "no die was rolled".
        private sealed class CountingDiceRoller : IDiceRoller
        {
            private readonly FixedDiceRoller _inner;
            public int Rolls;

            public CountingDiceRoller(int value) => _inner = new FixedDiceRoller(value);

            public IDiceResults Roll(int sideCount, float rollCount)
            {
                Rolls++;
                return _inner.Roll(sideCount, rollCount);
            }
        }

        private sealed class CapturingLog : ITextOutput
        {
            public List<string> Lines { get; } = new();

            public void Log(string message, TextColor? color = null) => Lines.Add(message);

            public void LogDebug(string message, TextColor? color = null) { }
        }

        // Answers a triggered move by shifting every model dx, and a placement by leaving each model where it is.
        private sealed class PushRequester : IPlayerRequestByID
        {
            private readonly float _dx;
            public int MovesAsked;
            public int PlacementsAsked;
            public int YesNosAsked;
            public bool ThrowOnYesNo;

            public PushRequester(float dx) => _dx = dx;

            public Task<TReply> RequestDecision<TRequest, TReply>(TRequest request)
                where TRequest : IStageTaskRequest<TReply>
            {
                switch (request)
                {
                    case DefineMovementPathRequest move:
                        MovesAsked++;
                        return Task.FromResult((TReply)(object)new Selected<List<ModelMoveEntry>>(
                            move.UnitDataBinding.GetValue().ModelBindings
                                .Select(m => new ModelMoveEntry(m, new List<Position>
                                {
                                    new Position(m.GetValue().PositionBinding.GetValue().x + _dx,
                                        m.GetValue().PositionBinding.GetValue().z),
                                }))
                                .ToList()));
                    case PlaceObjectsRequest<ModelData> place:
                        PlacementsAsked++;
                        return Task.FromResult((TReply)(object)new Cancelled<List<PlacedObjectEntry<ModelData>>>());
                    case YesNoRequest:
                        YesNosAsked++;
                        if (ThrowOnYesNo) throw new System.InvalidOperationException("A Yes/No was asked.");
                        return Task.FromResult((TReply)(object)true);
                    default:
                        throw new System.InvalidOperationException("Unexpected request: " + request.GetType());
                }
            }
        }

        // The StrikeBackConsolidationTests answers: first defender, first weapon, always strike back, consolidate 2".
        private sealed class MeleeRequester : IPlayerRequestByID
        {
            public ConsolidationMoveRequest? Consolidation { get; private set; }

            public Task<TReply> RequestDecision<TRequest, TReply>(TRequest request)
                where TRequest : IStageTaskRequest<TReply>
            {
                switch (request)
                {
                    case CancellableSelectionRequest<UnitData> defenderPick:
                        return Reply<TReply>(new Selected<DataBinding<UnitData>>(defenderPick.ValidOptions[0].Option));
                    case StringSelectionRequest weaponPick:
                        return Reply<TReply>(weaponPick.ValidOptions[0]);
                    case YesNoRequest:
                        return Reply<TReply>(true);
                    case ConsolidationMoveRequest consolidation:
                        Consolidation = consolidation;
                        return Reply<TReply>(consolidation.UnitDataBinding.GetValue().ModelBindings
                            .Where(mb => mb.GetValue().GetIsAlive())
                            .Select(mb =>
                            {
                                Position p = mb.GetValue().Position;
                                return new ModelMoveEntry(mb, new List<Position> { new Position(p.x, p.z - 2f) });
                            })
                            .ToList());
                }

                throw new System.InvalidOperationException("Unexpected request type: " + request.GetType());
            }

            private static Task<TReply> Reply<TReply>(object reply) => Task.FromResult((TReply)reply);
        }
    }
}
