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
    // #479 - who stamps MovedThisRound. OPR 3.6.1's "as long as they haven't activated and moved during their activation
    // this round" family reads the token, and Chris amended plan D4: "I'd make free extra moves also count as moving".
    // So besides the declared move (MovementBackOutTests) and a Teleport (Teleport36BandTests), the unit's OWN free moves
    // stamp it, and nothing an enemy or the game does to the unit's position does. "Own" is structural (the moving unit
    // is the rule's bearer), never a rule name. Every path has a test here or an assertion beside its existing test:
    //  stamps   - activation-start passive move (Wolfborn) and placement shape, a "you may" move ability at activation
    //             start (self TriggeredMove), Dash at end of activation, an own triggered move, the post-combat family
    //             through PostCombatMoveGate (Harassing);
    //  does not - a zero-length own move, a declined one, Mind Control's forced move (bearer = the caster), a deploy-time
    //             reposition in either shape and a deploy-time triggered move, defender pile-in, consolidation and the
    //             charger's 1" disengage (the real MeleeStage); disembark / embark / spillout / spawn / reinforcements /
    //             Ambush arrival assert it beside their own tests (TransportDisembarkTests, ..., AmbushRuleIntegrationTests).
    [TestFixture]
    public class MovedThisRound361StampTests
    {
        private GameDataStore _store = null!;
        private PlayerID _owner;
        private PlayerID _enemy;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _owner = new PlayerID(System.Guid.NewGuid());
            _enemy = new PlayerID(System.Guid.NewGuid());
        }

        // --- the unit's own free moves stamp it ------------------------------------------------------------------

        [Test]
        public async Task AnActivationStartPassiveMove_Wolfborn_Stamps()
        {
            DataBinding<UnitData> pack = MakeUnit(_owner, 10f, WolfbornShape());

            await RunActivationStart(pack, new PushRequester(dx: 1f));

            Assert.That(X(pack), Is.EqualTo(11f).Within(0.001f), "the free move happened");
            Assert.That(Moved(pack), Is.True, "\"free extra moves also count as moving\"");
        }

        [Test]
        public async Task AnActivationStartPassiveMove_Declined_DoesNotStamp()
        {
            DataBinding<UnitData> pack = MakeUnit(_owner, 10f, WolfbornShape());

            await RunActivationStart(pack, new PushRequester(dx: 0f));

            Assert.That(X(pack), Is.EqualTo(10f).Within(0.001f));
            Assert.That(Moved(pack), Is.False, "a zero move is not a move (#333)");
        }

        [Test]
        public async Task AnActivationStartMoveAbility_Sprint_Stamps()
        {
            DataBinding<UnitData> runners = MakeUnit(_owner, 10f, SprintShape());

            await RunActivationStart(runners, new PushRequester(dx: 2f));

            Assert.That(X(runners), Is.EqualTo(12f).Within(0.001f));
            Assert.That(Moved(runners), Is.True, "a self-targeted move ability is the unit's own move");
        }

        [TestCase(true, TestName = "AnActivationTimeReposition_MoveShape_Stamps")]
        [TestCase(false, TestName = "AnActivationTimeReposition_PlacementShape_Stamps")]
        public async Task AnActivationTimeReposition_Stamps(bool asMove)
        {
            DataBinding<UnitData> unit = MakeUnit(_owner, 10f);
            var ctx = new TriggeredMoveTestContext(_store, new PushRequester(dx: 2f));

            await RepositionPlacement.OfferFromOperations(ctx, unit.GetValue(),
                new List<RuleOperation> { new RuleOperation.RepositionModels(3f, AsMove: asMove) });

            Assert.That(X(unit), Is.EqualTo(12f).Within(0.001f));
            Assert.That(Moved(unit), Is.True);
        }

        [Test]
        public async Task Dash_AtTheEndOfTheActivation_Stamps()
        {
            DataBinding<UnitData> unit = MakeUnit(_owner, 10f, DashShape(), name: "Runners");

            await RunEndOfActivation(unit, new PushRequester(dx: 1f));

            Assert.That(X(unit), Is.EqualTo(11f).Within(0.001f));
            Assert.That(Moved(unit), Is.True);
        }

        [Test]
        public async Task AnOwnTriggeredMove_FromTheBearersOwnRule_Stamps()
        {
            // Effect.TriggeredMove on a passive entry: the bearer moves itself, so OwnMove is set structurally.
            DataBinding<UnitData> unit = MakeUnit(_owner, 10f);
            var ctx = new TriggeredMoveTestContext(_store, new PushRequester(dx: 2f));
            var operations = new List<RuleOperation>();
            new Effect.TriggeredMove(3f, IsOptional: true).Apply(
                new RuleInvocation(null, unit.GetValue(), System.Array.Empty<RuleArgument>()), operations);

            Assert.That(((RuleOperation.InvokeTriggeredMove)operations.Single()).OwnMove, Is.True);
            await OperationExecutor.Execute(operations, new GameOperationServices(ctx));

            Assert.That(Moved(unit), Is.True);
        }

        [Test]
        public async Task Harassing_ThroughThePostCombatGate_Stamps()
        {
            DataBinding<UnitData> raiders = MakeUnit(_owner, 10f, CoreRuleCatalog.Harassing, models: 3);
            var ctx = new TriggeredMoveTestContext(_store, new PushRequester(dx: 2f));
            IUnit u = raiders.GetValue();

            bool moved = await PostCombatMoveGate.OfferIfAvailable(ctx, u,
                ctx.RuleEvaluator.EvaluateAll(new PostShootActionContext(u), RuleParticipant.Actor(u)));

            Assert.That(moved, Is.True);
            Assert.That(Moved(raiders), Is.True, "Harassing / Hit & Run / Guerrilla are the unit's own moves");
        }

        [Test]
        public async Task Harassing_Declined_DoesNotStamp()
        {
            DataBinding<UnitData> raiders = MakeUnit(_owner, 10f, CoreRuleCatalog.Harassing, models: 3);
            var ctx = new TriggeredMoveTestContext(_store, new PushRequester(dx: 0f));
            IUnit u = raiders.GetValue();

            await PostCombatMoveGate.OfferIfAvailable(ctx, u,
                ctx.RuleEvaluator.EvaluateAll(new PostShootActionContext(u), RuleParticipant.Actor(u)));

            Assert.That(Moved(raiders), Is.False);
        }

        // --- moves that are not the unit's own do not -----------------------------------------------------------

        [Test]
        public async Task MindControl_ForcedMove_DoesNotStampTheVictim()
        {
            var requester = new PushRequester(dx: 3f);
            DataBinding<UnitData> caster = MakeUnit(_enemy, 0f);
            DataBinding<UnitData> victim = MakeUnit(_owner, 10f);
            // Quality 4 needs a 4+; a die fixed to 1 fails the test (the Immobile361 / MindControlOncePerRound harness).
            var ctx = new TriggeredMoveTestContext(_store, requester, new FixedDiceRoller(1));

            await OperationExecutor.Execute(new List<RuleOperation>
            {
                new RuleOperation.InvokeMoraleTestThen(caster.GetValue(), victim.GetValue(),
                    new Effect.TriggeredMove(6f, IsOptional: true, "Mind Control")),
            }, new GameOperationServices(ctx));

            Assert.Multiple(() =>
            {
                Assert.That(X(victim), Is.EqualTo(13f).Within(0.001f), "the enemy moved it 3\"");
                Assert.That(Moved(victim), Is.False, "a move an enemy forces is not the unit having moved");
                Assert.That(Moved(caster), Is.False, "and the caster did not move either");
            });
        }

        [Test]
        public void ACrossUnitTriggeredMove_IsNotAnOwnMove()
        {
            DataBinding<UnitData> caster = MakeUnit(_enemy, 0f);
            DataBinding<UnitData> victim = MakeUnit(_owner, 10f);
            var operations = new List<RuleOperation>();
            new Effect.TriggeredMove(6f, IsOptional: true).Apply(
                new RuleInvocation(null, caster.GetValue(), System.Array.Empty<RuleArgument>(), victim.GetValue()),
                operations);

            Assert.That(((RuleOperation.InvokeTriggeredMove)operations.Single()).OwnMove, Is.False,
                "who the bearer is decides it, not the rule's name");
        }

        [TestCase(true, TestName = "TheDeployTimeReposition_MoveShape_DoesNotStamp")]
        [TestCase(false, TestName = "TheDeployTimeReposition_PlacementShape_DoesNotStamp")]
        public async Task TheDeployTimeReposition_DoesNotStamp(bool asMove)
        {
            // Vanguard / Fanatic / Drakesworn: part of placing the unit, before round 1 - nothing may carry into it.
            DataBinding<UnitData> unit = MakeUnit(_owner, 10f);
            var ctx = new TriggeredMoveTestContext(_store, new PushRequester(dx: 2f));

            await RepositionPlacement.OfferFromOperations(ctx, unit.GetValue(),
                new List<RuleOperation> { new RuleOperation.RepositionModels(9f, AsMove: asMove) },
                RepositionPlacement.DeployRepositionTaskName, atDeployment: true);

            Assert.That(X(unit), Is.EqualTo(12f).Within(0.001f), "it was repositioned");
            Assert.That(Moved(unit), Is.False);
        }

        [Test]
        public async Task ADeployTimeTriggeredMove_DoesNotStamp()
        {
            DataBinding<UnitData> unit = MakeUnit(_owner, 10f);
            var ctx = new TriggeredMoveTestContext(_store, new PushRequester(dx: 2f));

            await OperationExecutor.Execute(new List<RuleOperation>
            {
                new RuleOperation.InvokeTriggeredMove(unit.GetValue(), 3f, IsOptional: true, OwnMove: true),
            }, new GameOperationServices(ctx, atDeployment: true));

            Assert.That(X(unit), Is.EqualTo(12f).Within(0.001f));
            Assert.That(Moved(unit), Is.False);
        }

        // --- melee: pile-in, consolidation and the charger's disengage (the real MeleeStage graph) ---------------

        [Test]
        public async Task PileInAndWipeoutConsolidation_DoNotStampTheDefender()
        {
            // The Immobile361 geometry: every die a 4, the charger's swing bounces, the defender piles in, strikes back,
            // kills the one-model charger and consolidates.
            var (ctx, requester, charger, defender) = BuildMelee(chargerTough: 1);
            List<Position> before = MovedThisRoundStamp.Snapshot(defender.GetValue());

            await RunMelee(ctx, charger);

            Assert.That(charger.GetValue().GetIsAlive(), Is.False);
            Assert.That(requester.Consolidations, Is.EqualTo(1), "the survivor consolidated");
            Assert.That(MovedThisRoundStamp.Snapshot(defender.GetValue()), Is.Not.EqualTo(before), "it moved twice");
            Assert.That(Moved(defender), Is.False, "pile-in and consolidation are not the unit's own move");
        }

        [Test]
        public async Task TheChargersDisengage_DoesNotStampAnyone()
        {
            // Both survive (Tough(6) charger): the charger makes the 1" move back (#485), nobody else moves after.
            var (ctx, requester, charger, defender) = BuildMelee(chargerTough: 6);
            List<Position> chargerBefore = MovedThisRoundStamp.Snapshot(charger.GetValue());

            await RunMelee(ctx, charger);

            Assert.That(charger.GetValue().GetIsAlive() && defender.GetValue().GetIsAlive(), Is.True);
            Assert.That(MovedThisRoundStamp.Snapshot(charger.GetValue()), Is.Not.EqualTo(chargerBefore),
                "the charger disengaged");
            Assert.That(Moved(charger), Is.False, "the disengage is not a move (its charge move stamped it already, " +
                "in MovementStage - not modelled here)");
            Assert.That(Moved(defender), Is.False);
        }

        [Test]
        public async Task TheChargedUnitsOwnHitAndRun_InTheEnemysActivation_Stamps()
        {
            // #479 D15 (flag): the charged unit's own post-combat move, made in the CHARGER's activation, stamps it too -
            // Chris listed Hit & Run / Harassing / Guerrilla by name; "during their activation" would have excluded it.
            // Both survive (Tough(6) charger), so PostMeleeStage offers the defender its Hit & Run Fighter move.
            var (ctx, requester, charger, defender) = BuildMelee(chargerTough: 6);
            defender.GetValue().AttachRuleDefinition(new ResolvedRule(CoreRuleCatalog.HitAndRunFighter.Name,
                CoreRuleCatalog.HitAndRunFighter));
            List<Position> before = MovedThisRoundStamp.Snapshot(defender.GetValue());

            await RunMelee(ctx, charger);

            Assert.That(requester.TriggeredMoves, Is.EqualTo(1), "the defender was offered its own move");
            Assert.That(MovedThisRoundStamp.Snapshot(defender.GetValue()), Is.Not.EqualTo(before));
            Assert.That(Moved(defender), Is.True, "its own Hit & Run move, even in the enemy's activation (D15)");
            Assert.That(Moved(charger), Is.False, "the charger only disengaged (its charge move is not modelled here)");
        }

        // --- consequence: Artillery and Entrenched read the same token ------------------------------------------

        // "as long as they haven't moved during this round" - a free move now costs them the unmoved -1 (owner ruling,
        // plan D4; shipped units with both: the #479 item file lists them).
        [TestCase("Artillery")]
        [TestCase("Entrenched")]
        public async Task ArtilleryAndEntrenched_LoseTheirUnmovedMinusOne_AfterAFreeMove(string which)
        {
            SpecialRuleDefinition holder = which == "Artillery" ? CoreRuleCatalog.Artillery : GdfSweep36Definitions.Entrenched();
            DataBinding<UnitData> gun = MakeUnit(_owner, 10f, holder, name: "Gun");
            gun.GetValue().AttachRuleDefinition(new ResolvedRule("Wolfborn", WolfbornShape()));
            DataBinding<UnitData> shooter = MakeUnit(_enemy, 40f);
            var evaluator = new RuleEvaluator(new FixedDiceRoller(4));

            int before = NetHit(evaluator, shooter.GetValue(), gun.GetValue(), 20f);
            await RunActivationStart(gun, new PushRequester(dx: 1f));
            int after = NetHit(evaluator, shooter.GetValue(), gun.GetValue(), 20f);

            Assert.That(before, Is.EqualTo(-1), "unmoved: the shooter gets -1 from over 12\"");
            Assert.That(after, Is.EqualTo(0), "after the Wolfborn free move the unit has moved");
        }

        private static int NetHit(RuleEvaluator evaluator, UnitData shooter, UnitData target, float distance)
        {
            var sink = new RollModifierSink();
            sink.ApplyFrom(evaluator.EvaluateAll(new HitRollModifierContext(shooter, target, distance),
                RuleParticipant.Actor(shooter),
                RuleParticipant.Subject(target, models: HeroStatRules.LivingModels(target))));
            return sink.Net(ERollKind.Hit);
        }

        // --- helpers --------------------------------------------------------------------------------------------

        private static bool Moved(DataBinding<UnitData> unit) => unit.GetValue().Tokens.HasToken(TokenType.MovedThisRound);

        private static float X(DataBinding<UnitData> unit) =>
            unit.GetValue().ModelBindings[0].GetValue().PositionBinding.GetValue().x;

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

        private async Task RunActivationStart(DataBinding<UnitData> unit, IPlayerRequestByID requester)
        {
            var ctx = new TriggeredMoveTestContext(_store, requester, new FixedDiceRoller(2));
            var activation = new UnitActionContext(ctx, unit);
            activation.Reset(unit);
            var stage = new ActivationStartStage(ctx, new NoOpLayer<IUnitActionContext>());
            stage.OnFinished.Bind("done");
            await stage.Enter(activation);
        }

        private async Task RunEndOfActivation(DataBinding<UnitData> unit, IPlayerRequestByID requester)
        {
            var ctx = new TriggeredMoveTestContext(_store, requester, new FixedDiceRoller(2));
            var turn = new SingleTurnContext(ctx, unit.GetValue().PlayerID, new List<DataBinding<UnitData>> { unit });
            turn.ChooseUnitToActivate(unit);
            var stage = new ReconcileEndOfActivationStage(ctx, new NoOpLayer<ISingleTurnContext>());
            stage.OnFinished.Bind("done");
            await stage.Enter(turn);
        }

        private (WoundTestContext ctx, MeleeRequester requester, DataBinding<UnitData> charger,
            DataBinding<UnitData> defender) BuildMelee(int chargerTough)
        {
            var requester = new MeleeRequester();
            var ctx = new WoundTestContext(_store, requester, new FixedFaceDiceRoller(4));

            var chargerPlayer = new PlayerID(System.Guid.NewGuid());
            var defenderPlayer = new PlayerID(System.Guid.NewGuid());
            _store.Create(new TeamData(0, new List<PlayerID> { chargerPlayer }));
            _store.Create(new TeamData(1, new List<PlayerID> { defenderPlayer }));

            DataBinding<UnitData> charger = MakeMeleeUnit(chargerPlayer, "Charger", defense: 4,
                new Weapon("Blade", rangeInches: 0f, attacks: 1, armorPenetration: 0), new Position(20f, 20f));
            if (chargerTough > 1) charger.GetValue().ModelBindings[0].GetValue().SetMaxWounds(chargerTough);
            // r = 0.75 bases, centres 2" apart: 0.5" edge to edge - in strike range, short of contact, so the pile-in
            // visibly moves the defender.
            DataBinding<UnitData> defender = MakeMeleeUnit(defenderPlayer, "Bastion", defense: 2,
                new Weapon("Halberd", rangeInches: 0f, attacks: 1, armorPenetration: 3), new Position(22f, 20f));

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

        // Answers a triggered move by shifting every model dx, a placement likewise, and every Yes/No with Yes.
        private sealed class PushRequester : IPlayerRequestByID
        {
            private readonly float _dx;

            public PushRequester(float dx) => _dx = dx;

            public Task<TReply> RequestDecision<TRequest, TReply>(TRequest request)
                where TRequest : IStageTaskRequest<TReply>
            {
                switch (request)
                {
                    case DefineMovementPathRequest move:
                        return Task.FromResult((TReply)(object)new Selected<List<ModelMoveEntry>>(
                            move.UnitDataBinding.GetValue().ModelBindings
                                .Select(m => new ModelMoveEntry(m, new List<Position>
                                {
                                    new Position(m.GetValue().PositionBinding.GetValue().x + _dx,
                                        m.GetValue().PositionBinding.GetValue().z),
                                }))
                                .ToList()));
                    case PlaceObjectsRequest<ModelData> place:
                        return Task.FromResult((TReply)(object)new Selected<List<PlacedObjectEntry<ModelData>>>(
                            place.ModelsToPlace
                                .Select(m => new PlacedObjectEntry<ModelData>(m, new Position(
                                    m.GetValue().Position.x + _dx, m.GetValue().Position.z)))
                                .ToList()));
                    case YesNoRequest:
                        return Task.FromResult((TReply)(object)true);
                    default:
                        throw new System.InvalidOperationException("Unexpected request: " + request.GetType());
                }
            }
        }

        // First defender, first weapon, always strike back, every consolidation / disengage 1" back in z, every own
        // triggered move (a post-melee Hit & Run) 1" further along x.
        private sealed class MeleeRequester : IPlayerRequestByID
        {
            public int Consolidations { get; private set; }

            public int TriggeredMoves { get; private set; }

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
                    case DefineMovementPathRequest move:
                        TriggeredMoves++;
                        return Reply<TReply>(new Selected<List<ModelMoveEntry>>(move.UnitDataBinding.GetValue()
                            .ModelBindings.Where(mb => mb.GetValue().GetIsAlive())
                            .Select(mb =>
                            {
                                Position p = mb.GetValue().Position;
                                return new ModelMoveEntry(mb, new List<Position> { new Position(p.x + 1f, p.z) });
                            })
                            .ToList()));
                    case ConsolidationMoveRequest consolidation:
                        Consolidations++;
                        return Reply<TReply>(consolidation.UnitDataBinding.GetValue().ModelBindings
                            .Where(mb => mb.GetValue().GetIsAlive())
                            .Select(mb =>
                            {
                                Position p = mb.GetValue().Position;
                                return new ModelMoveEntry(mb, new List<Position> { new Position(p.x, p.z - 1f) });
                            })
                            .ToList());
                }

                throw new System.InvalidOperationException("Unexpected request type: " + request.GetType());
            }

            private static Task<TReply> Reply<TReply>(object reply) => Task.FromResult((TReply)reply);
        }
    }
}
