using System;
using System.Collections.Generic;
using System.Linq;
using FDG.Data;
using FDG.Players;
using FDG.Rules.Definitions;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Stages;
using NUnit.Framework;

namespace FDG.Tests
{
    // #470 (2026-11-04 game, R2 #104-#107): the Shifters shot an Assault Walker carrying one Piercing Spotter marker.
    // The first weapon's save prompt spent it (`markers +1`) and the unit's second and third weapons at the same target
    // showed `markers +0`. The rules give the bonus "on their weapons": Piercing Spotter "+AP(X) on their weapons",
    // Precision Spotter "+X to hit rolls when attacking", and both 3.6 Tags the same, so one removal covers every weapon
    // of the attack against that target. Driven through a real CombatActionContext (the per-attack scope) and the real
    // hit / save stages, one weapon group at a time, as the shoot loop fires them.
    [TestFixture]
    public class MarkerSpendPerAttackRuleIntegrationTests
    {
        private GameDataStore _store = null!;

        [SetUp]
        public void SetUp() => _store = GameDataStore.GameDataStoreBuilder.GetDefault();

        [Test]
        public async Task PiercingSpotter_OneMarker_RaisesEverySaveOfTheAttack_AndIsRemovedOnce()
        {
            var requester = new CountingRequester(pickIndex: 0); // spend all
            var ctx = new TestGameContext(_store, new FixedDiceRoller(4), playerRequester: requester);
            DataBinding<UnitData> shooter = MakeUnit("Shifters", "Phaser Blaster", "Heavy Phaser Blaster");
            DataBinding<UnitData> walker = MakeUnit("Assault Walker");
            AddTokens(walker, TokenType.SpendableApBonus, 1);
            int unmarked = await SaveNeededWithoutMarkers();

            var combat = new CombatActionContext(ctx, shooter, isMelee: false);
            List<int> saves = new();
            foreach (Weapon weapon in combat.AvailableWeapons.Keys.ToList())
                saves.Add(await FireSaveStage(ctx, combat, weapon, walker));

            Assert.That(saves, Is.EqualTo(new[] { unmarked + 1, unmarked + 1 }),
                "the removed marker gives AP(+1) to BOTH weapons of the attack, not just the first");
            Assert.That(requester.Asked, Is.EqualTo(1), "one decision per attack, asked by the first weapon");
            Assert.That(walker.GetValue().Tokens.HasToken(TokenType.SpendableApBonus), Is.False);
        }

        [Test]
        public async Task PrecisionSpotter_TwoMarkers_LowerEveryHitRollOfTheAttack()
        {
            var requester = new CountingRequester(pickIndex: 0); // spend both
            var ctx = new TestGameContext(_store, new FixedDiceRoller(4), playerRequester: requester);
            DataBinding<UnitData> shooter = MakeUnit("Shifters", "Phaser Blaster", "Heavy Phaser Blaster");
            DataBinding<UnitData> walker = MakeUnit("Assault Walker");
            AddTokens(walker, TokenType.SpendableHitBonus, 2);

            var combat = new CombatActionContext(ctx, shooter, isMelee: false);
            List<int> needed = new();
            foreach (Weapon weapon in combat.AvailableWeapons.Keys.ToList())
                needed.Add(await FireHitStage(ctx, combat, weapon, walker));

            Assert.That(needed, Is.EqualTo(new[] { 2, 2 }), "Quality 4, +2 to hit for both weapons");
            Assert.That(requester.Asked, Is.EqualTo(1));
            Assert.That(walker.GetValue().Tokens.HasToken(TokenType.SpendableHitBonus), Is.False,
                "two markers removed in all - not two for the first weapon and none left for the second");
        }

        [Test]
        public async Task KeepingTheMarkers_HoldsForTheWholeAttack_LaterWeaponsAreNotAskedAgain()
        {
            // "Spend 0" is the attack's decision too: re-asking on the second weapon would let the bonus land on
            // one weapon of a multi-weapon attack, which the rule does not allow.
            var requester = new CountingRequester(pickIndex: 1); // options: spend 1, spend 0
            var ctx = new TestGameContext(_store, new FixedDiceRoller(4), playerRequester: requester);
            DataBinding<UnitData> shooter = MakeUnit("Shifters", "Phaser Blaster", "Heavy Phaser Blaster");
            DataBinding<UnitData> walker = MakeUnit("Assault Walker");
            AddTokens(walker, TokenType.SpendableApBonus, 1);
            int unmarked = await SaveNeededWithoutMarkers();

            var combat = new CombatActionContext(ctx, shooter, isMelee: false);
            List<int> saves = new();
            foreach (Weapon weapon in combat.AvailableWeapons.Keys.ToList())
                saves.Add(await FireSaveStage(ctx, combat, weapon, walker));

            Assert.That(saves, Is.EqualTo(new[] { unmarked, unmarked }));
            Assert.That(requester.Asked, Is.EqualTo(1));
            Assert.That(walker.GetValue().Tokens.GetTokenCount(TokenType.SpendableApBonus), Is.EqualTo(1),
                "the kept marker stays for a later attack");
        }

        [Test]
        public async Task SplitFire_EachTargetDecidesItsOwnMarkers()
        {
            var requester = new CountingRequester(pickIndex: 0);
            var ctx = new TestGameContext(_store, new FixedDiceRoller(4), playerRequester: requester);
            DataBinding<UnitData> shooter = MakeUnit("Shifters", "Phaser Blaster", "Heavy Phaser Blaster");
            DataBinding<UnitData> walker = MakeUnit("Assault Walker");
            DataBinding<UnitData> squad = MakeUnit("Battle Sisters");
            AddTokens(walker, TokenType.SpendableApBonus, 1);
            AddTokens(squad, TokenType.SpendableApBonus, 1);
            int unmarked = await SaveNeededWithoutMarkers();

            var combat = new CombatActionContext(ctx, shooter, isMelee: false);
            List<Weapon> weapons = combat.AvailableWeapons.Keys.ToList();
            int atWalker = await FireSaveStage(ctx, combat, weapons[0], walker);
            int atSquad = await FireSaveStage(ctx, combat, weapons[1], squad);

            Assert.That((atWalker, atSquad), Is.EqualTo((unmarked + 1, unmarked + 1)));
            Assert.That(requester.Asked, Is.EqualTo(2), "a different target is a different decision");
            Assert.That(walker.GetValue().Tokens.HasToken(TokenType.SpendableApBonus), Is.False);
            Assert.That(squad.GetValue().Tokens.HasToken(TokenType.SpendableApBonus), Is.False);
        }

        [Test]
        public async Task PiercingTag_OneTokenRemoved_CoversEveryWeaponOfTheAttack()
        {
            var requester = new CountingRequester(pickIndex: 0); // "Remove 1 Tag token"
            var ctx = new TestGameContext(_store, new FixedDiceRoller(4), playerRequester: requester);
            DataBinding<UnitData> shooter = MakeUnit("Shifters", "Phaser Blaster", "Heavy Phaser Blaster");
            DataBinding<UnitData> walker = MakeUnit("Assault Walker");
            AddTokens(walker, TokenType.SingleSpendApBonus, 2);
            int unmarked = await SaveNeededWithoutMarkers();

            var combat = new CombatActionContext(ctx, shooter, isMelee: false);
            List<int> saves = new();
            foreach (Weapon weapon in combat.AvailableWeapons.Keys.ToList())
                saves.Add(await FireSaveStage(ctx, combat, weapon, walker));

            Assert.That(saves, Is.EqualTo(new[] { unmarked + 1, unmarked + 1 }));
            Assert.That(walker.GetValue().Tokens.GetTokenCount(TokenType.SingleSpendApBonus), Is.EqualTo(1),
                "one Tag token per attack, not one per weapon");
        }

        [Test]
        public async Task ANewAttack_DecidesAfresh()
        {
            // The ledger lives on the action context: the next activation's shooting (or a strike-back) is a new
            // context and asks again.
            // Two Tag tokens, one removed per attack: each attack must ask for its own.
            var requester = new CountingRequester(pickIndex: 0); // "Remove 1 Tag token"
            var ctx = new TestGameContext(_store, new FixedDiceRoller(4), playerRequester: requester);
            DataBinding<UnitData> shooter = MakeUnit("Shifters", "Phaser Blaster");
            DataBinding<UnitData> walker = MakeUnit("Assault Walker");
            AddTokens(walker, TokenType.SingleSpendApBonus, 2);

            Weapon blaster = new CombatActionContext(ctx, shooter, isMelee: false).AvailableWeapons.Keys.Single();
            await FireSaveStage(ctx, new CombatActionContext(ctx, shooter, isMelee: false), blaster, walker);
            await FireSaveStage(ctx, new CombatActionContext(ctx, shooter, isMelee: false), blaster, walker);

            Assert.That(requester.Asked, Is.EqualTo(2));
            Assert.That(walker.GetValue().Tokens.HasToken(TokenType.SingleSpendApBonus), Is.False);
        }

        [Test]
        public void CounterRoleSwap_ForgetsTheChargersDecisions()
        {
            var ctx = new TestGameContext(_store, new FixedDiceRoller(4), playerRequester: new CountingRequester(0));
            DataBinding<UnitData> charger = MakeUnit("Charger");
            DataBinding<UnitData> counter = MakeUnit("Counter");
            var combat = new CombatActionContext(ctx, charger, isMelee: true, isCharging: true);
            combat.SetDefender(counter);
            combat.MarkerSpends.RecordClaimed(counter.GetValue().ID, ERollKind.Hit, 1);

            combat.SwapCombatRoles();

            Assert.That(combat.MarkerSpends.TryGetClaimed(counter.GetValue().ID, ERollKind.Hit, out _), Is.False,
                "the Counter unit attacking now makes its own marker decisions");
        }

        // --- helpers -----------------------------------------------------------------------------------------------

        private static async Task<int> FireSaveStage(TestGameContext ctx, CombatActionContext combat, Weapon weapon,
            DataBinding<UnitData> target)
        {
            combat.SetDefender(target);
            combat.SetAttackWeaponAtTarget(weapon, target, out _);
            ICombatMetadata metadata = combat.ConsumeAttackIntoContext(ctx);
            metadata.AddResult(new RollToHitResults(
                new List<SuccessfulHitInfo> { new(new DiceResults(new float[] { 0f, 0f, 0f, 0f, 0f, 1f }), 0) },
                new List<FailedHitInfo>()));
            metadata.AddResult(new CoverCheckResults(0));

            var stage = new DetermineSaveRollsNeededStage<ICombatMetadata>(ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            await stage.Enter(metadata);

            Assert.That(metadata.QueryForResult(out DetermineSaveRollNeededResults result), Is.True);
            return result.PendingSaveRollsList.Single().SaveNeeded;
        }

        private static async Task<int> FireHitStage(TestGameContext ctx, CombatActionContext combat, Weapon weapon,
            DataBinding<UnitData> target)
        {
            combat.SetDefender(target);
            combat.SetAttackWeaponAtTarget(weapon, target, out _);
            ICombatMetadata metadata = combat.ConsumeAttackIntoContext(ctx);

            var stage = new DetermineHitRollStage<ICombatMetadata>(ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            await stage.Enter(metadata);

            Assert.That(metadata.QueryForResult(out DetermineHitRollResults result), Is.True);
            return result.HitRollNeeded;
        }

        // The same AP(0) weapon against an unmarked target, so the assertions read as "+1 over no markers" rather than
        // a magic save number.
        private async Task<int> SaveNeededWithoutMarkers()
        {
            var ctx = new TestGameContext(_store, new FixedDiceRoller(4), playerRequester: new CountingRequester(0));
            DataBinding<UnitData> shooter = MakeUnit("Baseline", "Phaser Blaster");
            DataBinding<UnitData> target = MakeUnit("Baseline Target");
            var combat = new CombatActionContext(ctx, shooter, isMelee: false);
            return await FireSaveStage(ctx, combat, combat.AvailableWeapons.Keys.Single(), target);
        }

        private static void AddTokens(DataBinding<UnitData> unit, TokenType type, int count) =>
            unit.GetValue().Tokens.AddToken(new Token(type, count, new TokenClearTrigger.ManualOnly()));

        // One model per weapon name, each carrying a distinct AP(0) ranged weapon, so the unit's attack fires one
        // weapon group per model.
        private DataBinding<UnitData> MakeUnit(string name, params string[] weaponNames)
        {
            var modelBindings = new List<DataBinding<ModelData>>();
            IEnumerable<string> perModel = weaponNames.Length > 0 ? weaponNames : new[] { (string?)null! };
            int i = 0;
            foreach (string? weaponName in perModel)
            {
                var weapons = weaponName == null
                    ? new List<Weapon>()
                    : new List<Weapon> { new(weaponName, rangeInches: 24f, attacks: 1 + i, armorPenetration: 0) };
                var model = new ModelData(baseRadiusInches: 0.5f, weapons: weapons,
                    initialPosition: new Position(0, 0), gameDataStore: _store);
                modelBindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
                i++;
            }

            var unit = new UnitData(new PlayerID(Guid.NewGuid()), name, quality: 4, defense: 4,
                modelBindings: modelBindings);
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
        }

        /// <summary>Answers every StringSelectionRequest with a fixed option index and counts the prompts.</summary>
        private sealed class CountingRequester : IPlayerRequestByID
        {
            private readonly int _pickIndex;
            public int Asked { get; private set; }

            public CountingRequester(int pickIndex) => _pickIndex = pickIndex;

            public Task<TReply> RequestDecision<TRequest, TReply>(TRequest request)
                where TRequest : IStageTaskRequest<TReply>
            {
                var selection = (StringSelectionRequest)(object)request;
                Asked++;
                return Task.FromResult((TReply)(object)selection.ValidOptions[_pickIndex]);
            }
        }
    }
}
