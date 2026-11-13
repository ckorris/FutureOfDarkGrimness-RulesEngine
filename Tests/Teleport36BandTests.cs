using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FDG.Data;
using FDG.Players;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Dispatch.Contexts;
using FDG.Rules.Foundation;
using FDG.SaveLoad;
using FDG.Stages;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Utilities;
using NUnit.Framework;

namespace FDG.Tests
{
    // #471 - Teleport, Core Rules v3.6.0: "place this model anywhere fully within 3in of its position when using
    // Advance/Charge actions, or fully within 6in of its position when using Rush actions."
    //
    // The engine has no "declare the action" step (a Move is an Advance or a Rush by its distance), so the
    // teleport's distance decides the same way (owner ruling 2026-11-13): within 3in costs nothing; past 3in the
    // activation is a Rush - no shooting, no charging - whether the teleport comes before or after the Move. A
    // Rush-band teleport may not end inside an enemy's 1in standoff (the unit would owe a charge it cannot make),
    // and a unit that teleported at all is not Holding. Mirrors TeleportRuleIntegrationTests (the 3.5-era
    // mechanics: offer, cost, cancel) and CumbersomeRuleIntegrationTests (the action menu fixture).
    [TestFixture]
    public class Teleport36BandTests
    {
        private static readonly TokenType UsedMarker = new("AbilityUsed:Teleport");

        private GameDataStore _store = null!;
        private PlayerID _player;
        private PlayerID _enemyPlayer;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _player = new PlayerID(Guid.NewGuid());
            _enemyPlayer = new PlayerID(Guid.NewGuid());
            _store.Create(new TeamData(0, new List<PlayerID> { _player }));
            _store.Create(new TeamData(1, new List<PlayerID> { _enemyPlayer }));
        }

        // --- the request ---

        [Test]
        public async Task Request_CarriesTheThreeInchFreeBand_InsideTheSixInchReach_WithBothNotes()
        {
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(10f, 10f));

            await Teleport(world);

            PlaceObjectsRequest<ModelData> request = world.Requester.LastPlacement!;
            Assert.That(request.MaxDistanceFromStartInches, Is.EqualTo(6f).Within(0.001f), "Rush reach.");
            Assert.That(request.FreeDistanceFromStartInches, Is.EqualTo(3f).Within(0.001f), "Advance/Charge reach.");
            Assert.That(request.BeyondFreeDistanceNote, Is.EqualTo(TeleportStage.RUSH_BAND_NOTE));
            Assert.That(request.BeyondFreeDistanceStandoffNote, Is.EqualTo(TeleportStage.RUSH_STANDOFF_NOTE));
        }

        [Test]
        public async Task AdvanceOnlyUnit_GetsThreeInches_AndNoRushBand()
        {
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(14f, 10f),
                extraRule: CoreRuleCatalog.Cumbersome);

            await Teleport(world);

            PlaceObjectsRequest<ModelData> request = world.Requester.LastPlacement!;
            Assert.That(request.MaxDistanceFromStartInches, Is.EqualTo(3f).Within(0.001f),
                "Cumbersome: Hold or Advance only - the Rush reach is not available.");
            Assert.That(request.FreeDistanceFromStartInches, Is.EqualTo(0f), "one band, nothing to commit to.");
            Assert.That(request.BeyondFreeDistanceNote, Is.Empty);
            Assert.That(world.Model.Position.x, Is.EqualTo(10f).Within(0.001f),
                "and the 4in reply is past its reach - asked again, then the unit stays where it is.");
            Assert.That(world.Requester.PlacementRequests, Is.EqualTo(ValidatedRequesting.MaxAttempts));
        }

        // --- the bands ---

        [Test]
        public async Task WithinThreeInches_NoRushCommitment_ButTheUnitIsNoLongerHolding()
        {
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(12.5f, 10f));

            await Teleport(world);

            Assert.That(world.Model.Position.x, Is.EqualTo(12.5f).Within(0.001f));
            Assert.That(world.UnitContext.HasTeleported, Is.True);
            Assert.That(world.UnitContext.RushCommitted, Is.False, "2.5in is inside the Advance/Charge band.");
            Assert.That(world.UnitContext.HasMoved, Is.False, "layered - the Move itself is not spent.");
            Assert.That(world.UnitContext.IsNotHolding, Is.True,
                "Teleport only exists with a moving action, so its attacks are made after moving.");
            Assert.That(world.Unit.GetValue().Tokens.HasToken(TokenType.MovedThisRound), Is.True,
                "and the round-scoped 'has moved' fact (3.6 Artillery / Entrenched) is stamped as a move stamps it.");
        }

        [Test]
        public async Task ExactlyThreeInches_IsStillTheFreeBand()
        {
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(13f, 10f));

            await Teleport(world);

            Assert.That(world.UnitContext.HasTeleported, Is.True);
            Assert.That(world.UnitContext.RushCommitted, Is.False, "'fully within 3in' includes 3in.");
        }

        [Test]
        public async Task StandingStill_IsNotATeleport()
        {
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(10f, 10f));

            await Teleport(world);

            Assert.That(world.UnitContext.HasTeleported, Is.False);
            Assert.That(world.UnitContext.IsNotHolding, Is.False, "a unit that did not move is still Holding.");
            Assert.That(world.Unit.GetValue().Tokens.HasToken(TokenType.MovedThisRound), Is.False);
        }

        [Test]
        public async Task PastThreeInches_CommitsToARush_AndTheMenuGreysShootAndChargeWithTheReason()
        {
            // Lands 1.5in (base to base) from the enemy: inside the 3in strike range, outside the 1in standoff.
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(14.5f, 10f),
                enemyAt: new Position(17f, 10f));

            await Teleport(world);
            ChooseActionRequest menu = await DriveChooseAction(world);

            Assert.That(world.UnitContext.RushCommitted, Is.True, "4.5in is the Rush band.");
            Assert.That(menu.ValidOptions, Does.Not.Contain(ChooseActionStage.CHARGE_CHOICE_NAME));
            Assert.That(menu.ValidOptions, Does.Not.Contain(ChooseActionStage.SHOOT_CHOICE_NAME));
            Assert.That(Reason(menu, ChooseActionStage.CHARGE_CHOICE_NAME), Is.EqualTo(TeleportStage.RUSH_NO_CHARGE_REASON));
            Assert.That(Reason(menu, ChooseActionStage.SHOOT_CHOICE_NAME), Is.EqualTo(TeleportStage.RUSH_NO_SHOOT_REASON));
            Assert.That(menu.ValidOptions, Does.Contain(ChooseActionStage.MOVEMENT_CHOICE_NAME),
                "the Move is still there - a Rush moves.");
        }

        [Test]
        public async Task Control_TheSameSpotReachedWithinThreeInches_KeepsShootAndCharge()
        {
            World world = BuildWorld(start: new Position(12f, 10f), placeAt: new Position(14.5f, 10f),
                enemyAt: new Position(17f, 10f));

            await Teleport(world);
            ChooseActionRequest menu = await DriveChooseAction(world);

            Assert.That(world.UnitContext.RushCommitted, Is.False);
            Assert.That(menu.ValidOptions, Does.Contain(ChooseActionStage.CHARGE_CHOICE_NAME));
            Assert.That(menu.ValidOptions, Does.Contain(ChooseActionStage.SHOOT_CHOICE_NAME));
        }

        // --- the standoff rule ---

        [Test]
        public async Task RushBandTeleport_EndingWithinOneInchOfAnEnemy_IsRefused_AndTheUnitStaysPut()
        {
            // 4.3in teleport, landing 0.3in (base to base) from the enemy: it would owe a charge a Rush forbids.
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(14.3f, 10f),
                enemyAt: new Position(15.6f, 10f));

            await Teleport(world);

            Assert.That(world.Requester.PlacementRequests, Is.EqualTo(ValidatedRequesting.MaxAttempts),
                "asked again each time, like a rejected move.");
            Assert.That(world.Model.Position.x, Is.EqualTo(10f).Within(0.001f), "then the unit stays where it is.");
            Assert.That(world.UnitContext.HasTeleported, Is.False);
            Assert.That(world.UnitContext.RushCommitted, Is.False);
            Assert.That(world.Unit.GetValue().Tokens.HasToken(UsedMarker), Is.True,
                "the stand-still fallback spends the teleport, so a scripted resolver cannot loop on it.");
        }

        [Test]
        public async Task FreeBandTeleport_EndingWithinOneInchOfAnEnemy_IsAllowed_ItCanStillCharge()
        {
            World world = BuildWorld(start: new Position(12f, 10f), placeAt: new Position(14.3f, 10f),
                enemyAt: new Position(15.6f, 10f));

            await Teleport(world);
            ChooseActionRequest menu = await DriveChooseAction(world);

            Assert.That(world.Model.Position.x, Is.EqualTo(14.3f).Within(0.001f));
            Assert.That(world.Requester.PlacementRequests, Is.EqualTo(1));
            Assert.That(menu.ValidOptions, Does.Contain(ChooseActionStage.CHARGE_CHOICE_NAME),
                "within 3in it is an Advance/Charge teleport - the charge it now owes is available.");
        }

        // --- the Move that follows a Rush-band teleport ---

        [Test]
        public async Task MoveAfterARushTeleport_HasNoChargeBand_AndTheRequestSaysWhy()
        {
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(14.5f, 10f));
            world.Requester.MoveDx = 1f;

            await Teleport(world);
            await Move(world);

            DefineMovementPathRequest request = world.Requester.LastMove!;
            Assert.That(request.NoChargeNote, Is.EqualTo(TeleportStage.RUSH_MOVE_NOTE));
            Assert.That(request.MaxDistanceInches, Is.EqualTo(request.MaxRushDistance).Within(0.001f),
                "no charge-only reach past the Rush.");
            Assert.That(world.Model.Position.x, Is.EqualTo(15.5f).Within(0.001f), "an ordinary move still goes through.");
        }

        [Test]
        public async Task MoveAfterARushTeleport_EndingWithinOneInchOfAnEnemy_IsRefused_AndTheUnitHolds()
        {
            // The move would end 0.3in (base to base) from the enemy: for any other unit that is a charge.
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(14.5f, 10f),
                enemyAt: new Position(20f, 10f));
            world.Requester.MoveDx = 4.2f;

            await Teleport(world);
            await Move(world);

            Assert.That(world.Requester.MoveRequests, Is.EqualTo(ValidatedRequesting.MaxAttempts));
            Assert.That(world.Model.Position.x, Is.EqualTo(14.5f).Within(0.001f),
                "refused each time, then the unit stays where the teleport left it.");
        }

        [Test]
        public async Task Control_MoveAfterAThreeInchTeleport_MayEndInAnEnemysFace_ItCanCharge()
        {
            World world = BuildWorld(start: new Position(12f, 10f), placeAt: new Position(14.5f, 10f),
                enemyAt: new Position(20f, 10f));
            world.Requester.MoveDx = 4.2f;

            await Teleport(world);
            await Move(world);

            Assert.That(world.Requester.LastMove!.NoChargeNote, Is.Null);
            Assert.That(world.Requester.MoveRequests, Is.EqualTo(1));
            Assert.That(world.Model.Position.x, Is.EqualTo(18.7f).Within(0.001f));
        }

        // --- not Holding ---

        [Test]
        public async Task ACumbersomeUnitThatTeleported_CannotShoot_ItMoved()
        {
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(12f, 10f),
                enemyAt: new Position(30f, 10f), extraRule: CoreRuleCatalog.Cumbersome);

            Assert.That(ChooseActionStage.GetCanShoot(world.Context, world.UnitContext, out _), Is.True,
                "control: before the teleport it Holds and shoots.");

            await Teleport(world);

            Assert.That(ChooseActionStage.GetCanShoot(world.Context, world.UnitContext, out string reason), Is.False);
            Assert.That(reason, Is.EqualTo("Cumbersome - can't shoot when moving."));
        }

        [Test]
        public async Task HoldOnlyUnit_IsNotOfferedTeleport()
        {
            // An enemy in rifle range keeps Shoot on the menu, so the menu is asked rather than auto-passed.
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(10f, 10f),
                enemyAt: new Position(30f, 10f), extraRule: CoreRuleCatalog.Immobile);

            ChooseActionRequest menu = await DriveChooseAction(world);

            Assert.That(menu.ValidOptions, Does.Contain(ChooseActionStage.SHOOT_CHOICE_NAME), "it still Holds and shoots.");
            Assert.That(menu.ValidOptions, Does.Not.Contain(CoreRuleCatalog.TeleportRuleName),
                "Teleport comes with Advance, Charge or Rush - an Immobile unit has none of them.");
        }

        [Test]
        public async Task Reset_ClearsTheTeleportFlagsForTheNextActivation()
        {
            World world = BuildWorld(start: new Position(10f, 10f), placeAt: new Position(15f, 10f));
            await Teleport(world);
            Assert.That(world.UnitContext.RushCommitted, Is.True);

            world.UnitContext.Reset(world.Unit);

            Assert.That(world.UnitContext.HasTeleported, Is.False);
            Assert.That(world.UnitContext.RushCommitted, Is.False);
            Assert.That(world.UnitContext.IsNotHolding, Is.False);
        }

        // --- the shared band helper (what the resolvers preview with) ---

        [Test]
        public void PlacementBandRules_FreeDistance_IsInclusive_AndOffWhenZero()
        {
            var start = new Position(10f, 10f);
            Assert.That(PlacementBandRules.IsPastFreeDistance(new Position(13f, 10f), start, 3f), Is.False);
            Assert.That(PlacementBandRules.IsPastFreeDistance(new Position(13.01f, 10f), start, 3f), Is.True);
            Assert.That(PlacementBandRules.IsPastFreeDistance(new Position(40f, 10f), start, 0f), Is.False,
                "no free band on the request = one band, never 'past' it.");
            Assert.That(PlacementBandRules.AnyPastFreeDistance(new[]
            {
                (start, new Position(11f, 10f)),
                (new Position(20f, 10f), new Position(24f, 10f)),
            }, 3f), Is.True, "one model in the outer band puts the whole placement there.");
        }

        [Test]
        public void PlacementBandRules_Standoff_OnlyBindsTheOuterBand()
        {
            IBaseShape shape = new ModelData(0.5f, new List<Weapon>(), new Position(0f, 0f), _store).BaseShape;
            var mover = new List<ForcedChargeUtilities.StandoffPose>
                { new(new Position(10f, 10f), shape, new Float2(0f, 1f)) };
            var near = new List<ForcedChargeUtilities.StandoffPose>
                { new(new Position(11.5f, 10f), shape, new Float2(0f, 1f)) };
            var far = new List<ForcedChargeUtilities.StandoffPose>
                { new(new Position(13f, 10f), shape, new Float2(0f, 1f)) };

            Assert.That(PlacementBandRules.OuterBandEndsInStandoff(true, mover, near), Is.True);
            Assert.That(PlacementBandRules.OuterBandEndsInStandoff(false, mover, near), Is.False,
                "the free band may end in an enemy's face - that is a charge.");
            Assert.That(PlacementBandRules.OuterBandEndsInStandoff(true, mover, far), Is.False);
        }

        // --- fixture ---

        private sealed record World(TriggeredMoveTestContext Context, UnitActionContext UnitContext,
            DataBinding<UnitData> Unit, ScriptedRequester Requester)
        {
            public IModel Model => Unit.GetValue().Models[0];
        }

        private World BuildWorld(Position start, Position placeAt, Position? enemyAt = null,
            SpecialRuleDefinition? extraRule = null)
        {
            DataBinding<UnitData> unit = MakeUnit(_player, "Blink Squad", start,
                new Weapon("Rifle", rangeInches: 24f, attacks: 1, armorPenetration: 0),
                new Weapon("Blade", rangeInches: 0f, attacks: 1, armorPenetration: 0));
            unit.GetValue().AttachRuleDefinition(
                new ResolvedRule(CoreRuleCatalog.TeleportRuleName, CoreRuleCatalog.Teleport));
            if (extraRule != null)
                unit.GetValue().AttachRuleDefinition(new ResolvedRule(extraRule.Name, extraRule));
            _store.Create(new ArmyData(_player, new List<DataBinding<UnitData>> { unit }));

            DataBinding<UnitData> enemy = MakeUnit(_enemyPlayer, "Grunts", enemyAt ?? new Position(40f, 10f),
                new Weapon("Blade", rangeInches: 0f, attacks: 1, armorPenetration: 0));
            _store.Create(new ArmyData(_enemyPlayer, new List<DataBinding<UnitData>> { enemy }));

            var requester = new ScriptedRequester(placeAt);
            var ctx = new TriggeredMoveTestContext(_store, requester);
            var unitCtx = new UnitActionContext(ctx, unit);
            unitCtx.Reset(unit);
            return new World(ctx, unitCtx, unit, requester);
        }

        private static async Task Teleport(World world)
        {
            world.UnitContext.SetPendingCustomAction(world.Context.RuleEvaluator
                .GatherOffers(new ActionChoiceContext(world.Unit.GetValue()))
                .Single(o => o.RuleName == CoreRuleCatalog.TeleportRuleName));
            var stage = new TeleportStage(world.Context, new NoOpLayer<IUnitActionContext>());
            stage.OnFinished.Bind("OnFinished");
            await stage.Enter(world.UnitContext);
        }

        private static async Task Move(World world)
        {
            var movement = new MovementStage(world.Context, new NoOpLayer<IUnitActionContext>());
            movement.BackToChooseAction.Bind("backToChooseAction");
            movement.OnFinishedMovement.Bind("finishedMovement");
            await movement.Enter(world.UnitContext);
        }

        private static async Task<ChooseActionRequest> DriveChooseAction(World world)
        {
            var stage = new ChooseActionStage(world.Context, new NoOpLayer<IUnitActionContext>());
            stage.ToMovement.Bind("Move");
            stage.ToCharge.Bind("Charge");
            stage.ToShoot.Bind("Shoot");
            stage.ToCast.Bind("Cast");
            stage.ToCustomAction.Bind("Custom");
            stage.ToDisembark.Bind("Disembark");
            stage.ToEmbark.Bind("Embark");
            stage.ToTeleport.Bind("Teleport");
            stage.ToReconcileEndOfActivation.Bind("Done");
            await stage.Enter(world.UnitContext);
            return world.Requester.LastMenu!;
        }

        private static string? Reason(ChooseActionRequest menu, string option) =>
            menu.InvalidOptions.FirstOrDefault(o => o.Option == option)?.Reason;

        private DataBinding<UnitData> MakeUnit(PlayerID player, string name, Position position, params Weapon[] weapons)
        {
            var model = new ModelData(0.5f, weapons.ToList(), position, _store);
            var unit = new UnitData(player, name, quality: 4, defense: 4, modelBindings:
                new List<DataBinding<ModelData>> { _store.GetDataBinding<ModelData>(_store.Create(model)) });
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
        }

        /// <summary>Places every model at one spot (every time it is asked), moves it MoveDx along +x when a Move
        /// is asked for, and answers the action menu with Pass - recording each request.</summary>
        private sealed class ScriptedRequester : IPlayerRequestByID
        {
            private readonly Position _placeAt;

            public ScriptedRequester(Position placeAt) => _placeAt = placeAt;

            public PlaceObjectsRequest<ModelData>? LastPlacement { get; private set; }
            public int PlacementRequests { get; private set; }
            public ChooseActionRequest? LastMenu { get; private set; }

            /// <summary>How far along +x every model is moved when a Move is asked for.</summary>
            public float MoveDx { get; set; }
            public DefineMovementPathRequest? LastMove { get; private set; }
            public int MoveRequests { get; private set; }

            public Task<TReply> RequestDecision<TRequest, TReply>(TRequest request)
                where TRequest : IStageTaskRequest<TReply>
            {
                if (request is PlaceObjectsRequest<ModelData> place)
                {
                    LastPlacement = place;
                    PlacementRequests++;
                    List<PlacedObjectEntry<ModelData>> placements = place.ModelsToPlace
                        .Select(binding => new PlacedObjectEntry<ModelData>(binding, _placeAt))
                        .ToList();
                    return Task.FromResult((TReply)(object)new Selected<List<PlacedObjectEntry<ModelData>>>(placements));
                }
                if (request is DefineMovementPathRequest move)
                {
                    LastMove = move;
                    MoveRequests++;
                    List<ModelMoveEntry> entries = move.UnitDataBinding.GetValue().ModelBindings
                        .Select(model => new ModelMoveEntry(model, new List<Position>
                        {
                            new Position(model.GetValue().Position.x + MoveDx, model.GetValue().Position.z),
                        }))
                        .ToList();
                    return Task.FromResult((TReply)(object)new Selected<List<ModelMoveEntry>>(entries));
                }
                if (request is ChooseActionRequest menu)
                {
                    LastMenu = menu;
                    // Pass when it is offered; a unit that owes a charge has no Pass, so take what there is.
                    string choice = menu.ValidOptions.Contains(ChooseActionStage.PASS_CHOICE_NAME)
                        ? ChooseActionStage.PASS_CHOICE_NAME
                        : menu.ValidOptions.First();
                    return Task.FromResult((TReply)(object)choice);
                }
                throw new InvalidOperationException("Unexpected request type: " + request.GetType());
            }
        }
    }
}
