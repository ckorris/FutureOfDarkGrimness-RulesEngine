using System;
using FDG.Ai.Tactician;
using FDG.Ai.Tactician.Resolvers;
using FDG.Data;
using FDG.Players;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Stages;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using NUnit.Framework;

namespace FDG.Tests
{
    // #191 A5-10 (owner's reversal of the #335 decline, 2026-08-15): every AI profile loads its
    // transports at deploy time; the Tactician's edition adds the tightest-fit transport pick on
    // top of the solo first-offer accept (TransportDeploymentChoiceTests pins the solo side, and
    // AiStringSelectionResolverTests pins the solo get-out rule). Also covered here: transports
    // deploy before potential cargo - the embark offer only exists for a hold already on the table.
    [TestFixture]
    public class TacticianDeployEmbarkTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private RuleEvaluator _evaluator = null!;
        private TeamData _team = null!;
        private PlayerID _player;
        private Dictionary<ITeam, DataBinding<RectangularZone>> _zones = null!;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            _player = new PlayerID(Guid.NewGuid());
            _team = new TeamData(0, new List<PlayerID> { _player });

            var zone = new RectangularZone(0f, GameWideConstants.DEFAULT_TABLE_WIDTH_INCHES,
                0f, GameWideConstants.DEPLOYMENT_DISTANCE_INCHES);
            _zones = new Dictionary<ITeam, DataBinding<RectangularZone>>
            {
                [_team] = _store.GetDataBinding<RectangularZone>(_store.Create(zone)),
            };
        }

        // Driven through the REAL ChooseDeployActionStage with the real Tactician resolver - the
        // A5-10 mirror of TransportDeploymentChoiceTests.DeployAction_AiPlayer_NeverEmbarksAndDeploysNormally.
        [Test]
        public async Task DeployAction_Tactician_EmbarksAtDeployment()
        {
            DataBinding<UnitData> transport = MakeTransport("Rhino", capacity: 6);
            Deploy(transport);
            DataBinding<UnitData> squad = MakeUnit("Grunts", modelCount: 2);
            MakeArmy(transport, squad);

            var requester = new TacticianRequester(MakeResolver());
            (var deployment, bool finished, bool embarked) =
                await RunChooseDeployAction(requester, squad);

            Assert.That(embarked, Is.True, "the Tactician takes the ride (A5-10).");
            Assert.That(finished, Is.False, "and skips ordinary placement.");
            Assert.That(TransportUtilities.IsEmbarked(squad.GetValue()), Is.True);
            Assert.That(TransportUtilities.GetTransportId(squad.GetValue()),
                Is.EqualTo(transport.GetValue().ID));
            Assert.That(deployment.CurrentDeployingUnit, Is.Null,
                "the embarked unit is set aside, not left pending placement.");
        }

        [Test]
        public async Task EmbarkPrompt_PicksTheTightestFit()
        {
            // Both holds fit the squad; the big one is listed FIRST so an option-0 fallback would
            // take it. Tightest fit picks the small hold, leaving the big one for bigger cargo.
            DataBinding<UnitData> bigHold = MakeTransport("Land Barge", capacity: 8);
            DataBinding<UnitData> smallHold = MakeTransport("Buggy", capacity: 4);
            Deploy(bigHold); Deploy(smallHold);
            DataBinding<UnitData> squad = MakeUnit("Grunts", modelCount: 2);
            MakeArmy(bigHold, smallHold, squad);
            TacticianUnitSelectionResolver resolver = MakeResolver();

            DataBinding<UnitData> pick = await resolver.Resolve(EmbarkPrompt(squad, bigHold, smallHold));

            Assert.That(pick.Reference, Is.EqualTo(smallHold.Reference),
                "the least remaining capacity that still fits wins");
        }

        [Test]
        public async Task DeployOrder_TransportDeploysBeforeItsCargo()
        {
            // The squad is listed first, so the solo front-of-list order (and the A5-9 tie rule)
            // would deploy it before its ride - and cargo deployed before its transport never gets
            // the embark offer. The A5-10 bias puts the hold on the table first.
            DataBinding<UnitData> squad = MakeUnit("Grunts", modelCount: 2);
            DataBinding<UnitData> transport = MakeTransport("Rhino", capacity: 6);
            MakeArmy(squad, transport);
            TacticianUnitSelectionResolver resolver = MakeResolver();

            DataBinding<UnitData> pick = await resolver.Resolve(new SelectionRequest<UnitData>(
                _player, TacticianUnitSelectionResolver.DeployOrderInstructions,
                new List<SelectionRequest<UnitData>.ValidOption> { new(squad, "Grunts"), new(transport, "Rhino") },
                new List<SelectionRequest<UnitData>.InvalidOption>(), allowCancel: false));

            Assert.That(pick.Reference, Is.EqualTo(transport.Reference),
                "the transport deploys first so later cargo can be offered the ride");
        }

        // G3 fallback discipline: built without a table state (the A0 scaffold shape), the embark
        // prompt falls through to the solo resolver - which also embarks since A5-10 extended the
        // accept to every profile, just first-offer instead of tightest-fit.
        [Test]
        public async Task EmbarkPrompt_WithoutTableState_FallsThroughToTheSoloAccept()
        {
            DataBinding<UnitData> bigHold = MakeTransport("Land Barge", capacity: 8);
            DataBinding<UnitData> smallHold = MakeTransport("Buggy", capacity: 4);
            Deploy(bigHold); Deploy(smallHold);
            DataBinding<UnitData> squad = MakeUnit("Grunts", modelCount: 2);
            MakeArmy(bigHold, smallHold, squad);
            var resolver = new TacticianUnitSelectionResolver(
                new TacticianPlanner(_tableState, _evaluator),
                new FDG.Ai.Resolvers.AiSelectionResolver<UnitData>());

            DataBinding<UnitData> pick = await resolver.Resolve(EmbarkPrompt(squad, bigHold, smallHold));

            Assert.That(pick.Reference, Is.EqualTo(bigHold.Reference),
                "no table state means no capacity read - the solo first-offer accept stands in");
        }

        // #490: Chris's 3k game - Vulturedactyls (fast flyers) were loaded into a Triceratops at
        // deployment, rode sideways for a round and died without attacking. A passenger the ride
        // only slows down deploys on the table. Driven through the real stage, so the prompt's
        // Subject (how the AI learns WHICH unit is deploying) is part of what is pinned.
        [Test]
        public async Task DeployAction_FastFlyer_DeploysOnTheTableNotInTheTransport()
        {
            DataBinding<UnitData> transport = MakeTransport("Triceratops", capacity: 6);
            Deploy(transport);
            DataBinding<UnitData> flyers = MakeUnit("Vulturedactyls", modelCount: 3);
            AttachRule(flyers, "Fast", CoreRuleCatalog.Fast);
            AttachRule(flyers, "Flying", CoreRuleCatalog.Flying);
            MakeArmy(transport, flyers);

            (var deployment, bool finished, bool embarked) =
                await RunChooseDeployAction(new TacticianRequester(MakeResolver()), flyers);

            Assert.That(embarked, Is.False, "nothing to gain from the ride");
            Assert.That(finished, Is.True, "so the unit goes on to ordinary placement");
            Assert.That(TransportUtilities.IsEmbarked(flyers.GetValue()), Is.False);
            Assert.That(deployment.CurrentDeployingUnit, Is.EqualTo(flyers));
        }

        // Each reason on its own, on both AI layers (the solo resolver is every other profile's answer).
        [TestCase("Fast", false, TestName = "EmbarkPrompt_FasterThanTheTransport_Declines")]
        [TestCase("Flying", false, TestName = "EmbarkPrompt_Flying_Declines")]
        [TestCase("Ambush", false, TestName = "EmbarkPrompt_AmbushCapable_Declines")]
        [TestCase("Scout", false, TestName = "EmbarkPrompt_ScoutCapable_Declines")]
        [TestCase(null, true, TestName = "EmbarkPrompt_SameSpeedAsTheTransport_StillRides")]
        public async Task EmbarkPrompt_WeighsWhatThePassengerGains(string? passengerRule, bool rides)
        {
            DataBinding<UnitData> transport = MakeTransport("Rhino", capacity: 6);
            Deploy(transport);
            DataBinding<UnitData> squad = MakeUnit("Squad", modelCount: 2);
            if (passengerRule != null) AttachRule(squad, passengerRule, CatalogRule(passengerRule));
            MakeArmy(transport, squad);

            DataBinding<UnitData>? tactician = await MakeResolver().Resolve(EmbarkPrompt(squad, transport));
            DataBinding<UnitData>? solo = await new FDG.Ai.Resolvers.AiSelectionResolver<UnitData>(_evaluator)
                .Resolve(EmbarkPrompt(squad, transport));

            Assert.Multiple(() =>
            {
                Assert.That(tactician != null, Is.EqualTo(rides), "Tactician");
                Assert.That(solo != null, Is.EqualTo(rides), "solo");
            });
        }

        [Test]
        public async Task EmbarkPrompt_SlowerThanAFastTransport_Rides()
        {
            DataBinding<UnitData> transport = MakeTransport("Skimmer", capacity: 6);
            AttachRule(transport, "Fast", CoreRuleCatalog.Fast);
            Deploy(transport);
            DataBinding<UnitData> squad = MakeUnit("Grunts", modelCount: 2);
            MakeArmy(transport, squad);

            DataBinding<UnitData>? pick = await MakeResolver().Resolve(EmbarkPrompt(squad, transport));

            Assert.That(pick?.Reference, Is.EqualTo(transport.Reference));
        }

        // A transport held in Ambush delivers its cargo wherever it lands - worth it even for a unit
        // that would outrun it on the table.
        [Test]
        public async Task EmbarkPrompt_FastUnit_StillRidesATransportHeldInReserve()
        {
            DataBinding<UnitData> transport = MakeTransport("Drop Pod", capacity: 6);
            ReserveRules.PlaceInReserve(transport.GetValue());
            DataBinding<UnitData> squad = MakeUnit("Runners", modelCount: 2);
            AttachRule(squad, "Fast", CoreRuleCatalog.Fast);
            MakeArmy(transport, squad);

            DataBinding<UnitData>? pick = await MakeResolver().Resolve(EmbarkPrompt(squad, transport));

            Assert.That(pick?.Reference, Is.EqualTo(transport.Reference));
        }

        // Several offers: the worthless ones drop out and tightest-fit runs over what is left.
        [Test]
        public async Task EmbarkPrompt_FastUnit_TakesOnlyTheTransportThatIsFaster()
        {
            DataBinding<UnitData> slowHold = MakeTransport("Buggy", capacity: 4);
            DataBinding<UnitData> fastHold = MakeTransport("Jet Barge", capacity: 8);
            AttachRule(fastHold, "Fast", CoreRuleCatalog.Fast);
            AttachRule(fastHold, "Very Fast", CoreRuleCatalog.Fast);
            Deploy(slowHold); Deploy(fastHold);
            DataBinding<UnitData> squad = MakeUnit("Runners", modelCount: 2);
            AttachRule(squad, "Fast", CoreRuleCatalog.Fast);
            MakeArmy(slowHold, fastHold, squad);

            DataBinding<UnitData>? pick = await MakeResolver().Resolve(EmbarkPrompt(squad, slowHold, fastHold));

            Assert.That(pick?.Reference, Is.EqualTo(fastHold.Reference),
                "the tighter Buggy is slower than the squad, so it is not an offer worth taking");
        }

        // --- fixtures ---

        private static void AttachRule(DataBinding<UnitData> unit, string name,
            Rules.Definitions.SpecialRuleDefinition definition) =>
            unit.GetValue().AttachRuleDefinition(new ResolvedRule(name, definition));

        private static Rules.Definitions.SpecialRuleDefinition CatalogRule(string name) => name switch
        {
            "Fast" => CoreRuleCatalog.Fast,
            "Flying" => CoreRuleCatalog.Flying,
            "Ambush" => CoreRuleCatalog.Ambush,
            "Scout" => CoreRuleCatalog.Scout,
            _ => throw new ArgumentException(name),
        };

        private TacticianUnitSelectionResolver MakeResolver() => new(
            new TacticianPlanner(_tableState, _evaluator),
            new FDG.Ai.Resolvers.AiSelectionResolver<UnitData>(), _tableState, _evaluator);

        // The prompt exactly as ChooseDeployActionStage.PromptEmbarkChoice words it - keyed by the
        // DEPLOY_NORMALLY_CHOICE cancel label, the discriminator both AI layers match on.
        private SelectionRequest<UnitData> EmbarkPrompt(DataBinding<UnitData> unit,
            params DataBinding<UnitData>[] transports)
        {
            var options = new List<SelectionRequest<UnitData>.ValidOption>();
            foreach (DataBinding<UnitData> transport in transports)
                options.Add(new(transport, $"Embark into {transport.GetValue().Name}"));

            return new SelectionRequest<UnitData>(_player,
                $"Deploy {unit.GetValue().Name} inside a transport, or on the table?",
                options, new List<SelectionRequest<UnitData>.InvalidOption>(), allowCancel: true,
                displayName: $"Deploying {unit.GetValue().Name}",
                cancelLabel: ChooseUnitToDeployStage.DEPLOY_NORMALLY_CHOICE, subject: unit);
        }

        private async Task<(DeploymentTurnContext Context, bool Finished, bool Embarked)> RunChooseDeployAction(
            IPlayerRequestByID requester, DataBinding<UnitData> currentUnit)
        {
            var ctx = new TriggeredMoveTestContext(_store, requester);
            var deployment = new DeploymentTurnContext(ctx, new List<ITeam> { _team }, _zones)
            {
                CurrentDeployingUnit = currentUnit,
            };

            var stage = new ChooseDeployActionStage(ctx, new NoOpLayer<IDeploymentTurnContext>());
            bool finished = false, embarked = false;
            stage.OnFinish.Bind("finish"); stage.OnFinish.OnWillActivate += _ => finished = true;
            stage.OnEmbarked.Bind("embarked"); stage.OnEmbarked.OnWillActivate += _ => embarked = true;

            await stage.Enter(deployment);
            return (deployment, finished, embarked);
        }

        private DataBinding<UnitData> MakeUnit(string name, int modelCount)
        {
            var modelBindings = new List<DataBinding<ModelData>>();
            for (int i = 0; i < modelCount; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon>(), new Position(0f, 0f), _store);
                modelBindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }

            var unit = new UnitData(_player, name, quality: 4, defense: 4, modelBindings: modelBindings);
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
        }

        private DataBinding<UnitData> MakeTransport(string name, int capacity)
        {
            DataBinding<UnitData> binding = MakeUnit(name, modelCount: 1);
            binding.GetValue().AttachRuleDefinition(new ResolvedRule(
                TransportUtilities.TransportRuleName, CoreRuleCatalog.Transport,
                new RuleArgument[] { new RuleArgument.Int(capacity) }));
            return binding;
        }

        private static void Deploy(DataBinding<UnitData> unit)
        {
            foreach (DataBinding<ModelData> model in unit.GetValue().ModelBindings)
                model.GetValue().SetPosition(new Position(10f, 10f));
        }

        private void MakeArmy(params DataBinding<UnitData>[] units)
        {
            _store.Create(new ArmyData(_player, units.ToList()));
        }
    }

    // Routes the stage's embark selection through the REAL Tactician resolver, mirroring
    // TransportDeploymentChoiceTests.AiRequester so the accept is proven end to end.
    internal sealed class TacticianRequester : IPlayerRequestByID
    {
        private readonly TacticianUnitSelectionResolver _resolver;

        public TacticianRequester(TacticianUnitSelectionResolver resolver) => _resolver = resolver;

        public Task<TReply> RequestDecision<TRequest, TReply>(TRequest request)
            where TRequest : IStageTaskRequest<TReply>
        {
            if (request is SelectionRequest<UnitData> selection)
            {
                return _resolver.Resolve(selection)
                    .ContinueWith(t => (TReply)(object)t.Result!);
            }

            throw new InvalidOperationException("Unexpected request type: " + request.GetType());
        }
    }
}
