using FDG.Data;
using FDG.Players;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Stages;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using NUnit.Framework;

namespace FDG.Tests
{
    // #485 - Core Rules v3.6.0 (unchanged in 3.6.1): "If either unit is destroyed, the other may move by up to 3", else
    // CHARGERS must move back and separate by 1" (if possible)." DetermineStrikeOrderStage swaps AttackingUnit /
    // DefendingUnit on the combat context for the rest of the melee when the defender strikes first (Counter) or the
    // charger strikes last (Unwieldy), and ConsolidateStage picked the disengaging unit from the AttackingUnit seat - so
    // after a swap the CHARGED unit was asked to fall back and the charger never separated. Driven through the real
    // MeleeStage graph (charge, strike order, swings, strike-back, result, fatigue, consolidation), the
    // StrikeBackConsolidationTests harness; the no-swap case is the control.
    //
    // Every die lands on a 4 and both sides are Defense 2 with AP(0) weapons, so every hit is saved and both units
    // survive - the disengage branch.
    [TestFixture]
    public class RoleSwapConsolidationRuleIntegrationTests
    {
        [TestCase("Counter")]
        [TestCase("Unwieldy")]
        [TestCase("None")]
        public async Task WhenBothSurvive_TheChargerFallsBack_WhoeverStruckFirst(string swap)
        {
            var (ctx, requester, charger, defender) = BuildMelee(swap);

            var melee = new MeleeStage(ctx, new NoOpLayer<IUnitActionContext>());
            melee.OnFinishedMelee.Bind("finishedMelee");
            melee.BackToChooseAction.Bind("backToChooseAction");
            await melee.Enter(new UnitActionContext(ctx, charger));

            Assert.That(charger.GetValue().GetIsAlive() && defender.GetValue().GetIsAlive(), Is.True,
                "premise: both units survive, so this is the disengage case");
            Assert.That(requester.Consolidation, Is.Not.Null, "a disengage move is requested");
            Assert.Multiple(() =>
            {
                Assert.That(requester.Consolidation!.Reason, Is.EqualTo(EConsolidationReason.Disengage));
                Assert.That(requester.Consolidation.UnitDataBinding.Reference, Is.EqualTo(charger.Reference),
                    "'chargers must move back' - the CHARGER is asked, not the unit it charged");
                Assert.That(requester.Consolidation.TargetPlayerID, Is.EqualTo(charger.GetValue().PlayerID));
            });
        }

        private static (WoundTestContext ctx, MeleeRequester requester, DataBinding<UnitData> charger,
            DataBinding<UnitData> defender) BuildMelee(string swap)
        {
            var store = GameDataStore.GameDataStoreBuilder.GetDefault();
            var requester = new MeleeRequester();
            var ctx = new WoundTestContext(store, requester, new FixedFaceDiceRoller(4));

            var chargerPlayer = new PlayerID(Guid.NewGuid());
            var defenderPlayer = new PlayerID(Guid.NewGuid());
            store.Create(new TeamData(0, new List<PlayerID> { chargerPlayer }));
            store.Create(new TeamData(1, new List<PlayerID> { defenderPlayer }));

            var blade = new Weapon("Blade", rangeInches: 0f, attacks: 1, armorPenetration: 0);
            if (swap == "Unwieldy") blade.AttachRuleDefinition(new ResolvedRule("Unwieldy", WeaponRules36Definitions.Unwieldy));
            var spear = new Weapon("Spear", rangeInches: 0f, attacks: 1, armorPenetration: 0);

            DataBinding<UnitData> charger = MakeUnit(store, chargerPlayer, "Charger", blade, new Position(20f, 20f));
            DataBinding<UnitData> defender = MakeUnit(store, defenderPlayer, "Defender", spear, new Position(21.6f, 20f));
            if (swap == "Counter")
            {
                defender.GetValue().AttachRuleDefinition(new ResolvedRule("Counter", CoreRuleCatalog.Counter));
            }

            store.Create(new ArmyData(chargerPlayer, new List<DataBinding<UnitData>> { charger }));
            store.Create(new ArmyData(defenderPlayer, new List<DataBinding<UnitData>> { defender }));
            return (ctx, requester, charger, defender);
        }

        private static DataBinding<UnitData> MakeUnit(GameDataStore store, PlayerID player, string name, Weapon weapon,
            Position position)
        {
            var model = new ModelData(baseRadiusInches: 0.75f, weapons: new List<Weapon> { weapon },
                initialPosition: position, gameDataStore: store);
            var unit = new UnitData(player, name, quality: 4, defense: 2,
                new List<DataBinding<ModelData>> { store.GetDataBinding<ModelData>(store.Create(model)) });
            return store.GetDataBinding<UnitData>(store.Create(unit));
        }

        // First defender, first weapon, always strike back; the disengage request is captured and answered by
        // standing still (any legal answer will do - the question is WHO is asked).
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
                        Consolidation ??= consolidation;
                        return Reply<TReply>(new List<ModelMoveEntry>());
                }

                throw new InvalidOperationException("Unexpected request type: " + request.GetType());
            }

            private static Task<TReply> Reply<TReply>(object reply) => Task.FromResult((TReply)reply);
        }
    }
}
