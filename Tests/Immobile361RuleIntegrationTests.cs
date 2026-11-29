using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Players;
using FDG.Presentation;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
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
            string name = "Test Unit")
        {
            var model = new ModelData(0.5f, new List<Weapon>(), new Position(x, 10f), _store);
            var unit = new UnitData(player, name, quality: 4, defense: 4,
                modelBindings: new List<DataBinding<ModelData>> { _store.GetDataBinding<ModelData>(_store.Create(model)) });
            DataBinding<UnitData> binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            if (rule != null) binding.GetValue().AttachRuleDefinition(new ResolvedRule(rule.Name, rule));
            _store.Create(new ArmyData(player, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }

        private (WoundTestContext ctx, MeleeRequester requester, DataBinding<UnitData> charger,
            DataBinding<UnitData> defender) BuildMelee(SpecialRuleDefinition? defenderRule)
        {
            var requester = new MeleeRequester();
            var ctx = new WoundTestContext(_store, requester, new FixedFaceDiceRoller(4), textOutput: _log);

            var chargerPlayer = new PlayerID(System.Guid.NewGuid());
            var defenderPlayer = new PlayerID(System.Guid.NewGuid());
            _store.Create(new TeamData(0, new List<PlayerID> { chargerPlayer }));
            _store.Create(new TeamData(1, new List<PlayerID> { defenderPlayer }));

            DataBinding<UnitData> charger = MakeMeleeUnit(chargerPlayer, "Charger", defense: 4,
                new Weapon("Blade", rangeInches: 0f, attacks: 1, armorPenetration: 0), new Position(20f, 20f));
            // Bases r = 0.75 with centres 2" apart: 0.5" edge to edge - inside strike range, short of base contact, so
            // a pile-in would visibly move it.
            DataBinding<UnitData> defender = MakeMeleeUnit(defenderPlayer, "Bastion", defense: 2,
                new Weapon("Halberd", rangeInches: 0f, attacks: 1, armorPenetration: 3), new Position(22f, 20f));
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
            Position position)
        {
            var model = new ModelData(baseRadiusInches: 0.75f, weapons: new List<Weapon> { weapon },
                initialPosition: position, gameDataStore: _store);
            var unit = new UnitData(player, name, quality: 4, defense: defense,
                new List<DataBinding<ModelData>> { _store.GetDataBinding<ModelData>(_store.Create(model)) });
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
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
