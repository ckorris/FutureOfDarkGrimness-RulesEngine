using System;
using System.Collections.Generic;
using System.Linq;
using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Dispatch.Contexts;
using FDG.Rules.Foundation;
using FDG.Stages;
using FDG.StageResolution.Requests;
using NUnit.Framework;

namespace FDG.Tests
{
    // #498 - Swift, OPR 3.6.1: "This model may ignore the Slow rule." Until this item the supplement's Swift was a
    // copy of Strider (ignore Difficult terrain), so a Slow unit with Swift stayed at 4" / 8" and got a terrain
    // benefit the book does not give. The rule is pure data: one Movement_OnMoveActionDeclared entry whose effect is
    // Effect.IgnoreRule("Slow"). The evaluator's suppression pass removes every operation whose origin rule is
    // "Slow" from the same evaluation, and every reader of a move budget goes through that evaluation - the REAL
    // MovementActionContext (unit scalars and per-model budgets), the shoot-after-advance gate and the Tactician's
    // charge budget - so none of them needed a change. Mirrors MovementRuleIntegrationTests and
    // PerModelMovementBudgetTests. The app-side SwiftShippedDataTests pin the same over the shipped JSON.
    [TestFixture]
    public class SwiftRuleIntegrationTests
    {
        /// <summary>The supplement's Swift, in the shape it ships.</summary>
        public static SpecialRuleDefinition Swift() => new("Swift",
            new[]
            {
                new HookEntry(EHookID.Movement_OnMoveActionDeclared, new Condition.Always(),
                    new Effect.IgnoreRule(CoreRuleCatalog.Slow.Name), ELifetime.ThisActivation),
            },
            Array.Empty<ActivatedAbility>());

        /// <summary>The supplement's Swift Aura ("This model and its unit get Swift."), in the shape it ships.</summary>
        public static SpecialRuleDefinition SwiftAura() => new("Swift Aura",
            new[]
            {
                new HookEntry(EHookID.Lifecycle_OnUnitCreated, new Condition.Always(),
                    new Effect.Aura("Swift"), ELifetime.UntilEndOfGame),
            },
            Array.Empty<ActivatedAbility>());

        // A movement penalty that is NOT the Slow rule (the spell-made "Rune of Spite Effect" shape).
        private static SpecialRuleDefinition OtherPenalty() => new("Rune of Spite Effect",
            new[]
            {
                new HookEntry(EHookID.Movement_OnMoveActionDeclared, new Condition.ActionTypeIs(EActionType.Advance),
                    new Effect.MovementBonus(EActionType.Advance, -2f), ELifetime.ThisActivation),
            },
            Array.Empty<ActivatedAbility>());

        private GameDataStore _store = null!;
        private TestGameContext _ctx = null!;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            RuleResolver resolver = CoreRuleCatalog.CreateResolver();
            resolver.RegisterOrReplace(Swift());
            resolver.RegisterOrReplace(SwiftAura());
            _ctx = new TestGameContext(_store, new FixedDiceRoller(4), ruleResolver: resolver);
        }

        [Test]
        public void SlowUnitWithSwift_MovesAtTheBaseBudgets()
        {
            var baseline = new MovementActionContext(_ctx, MakeUnit(MakeModel(0f)));

            DataBinding<UnitData> slowOnly = MakeUnit(MakeModel(0f));
            Attach(slowOnly, "Slow", CoreRuleCatalog.Slow);
            var slowContext = new MovementActionContext(_ctx, slowOnly);
            Assert.That(slowContext.MaxAdvanceDistance, Is.EqualTo(baseline.MaxAdvanceDistance - 2f).Within(0.001f),
                "control: Slow alone still costs 2\" of Advance.");

            DataBinding<UnitData> unit = MakeUnit(MakeModel(0f));
            Attach(unit, "Slow", CoreRuleCatalog.Slow);
            Attach(unit, "Swift", Swift());
            var context = new MovementActionContext(_ctx, unit);

            Assert.That(context.MaxAdvanceDistance, Is.EqualTo(baseline.MaxAdvanceDistance).Within(0.001f),
                "Swift ignores Slow: Advance is the base distance.");
            Assert.That(context.MaxRushDistance, Is.EqualTo(baseline.MaxRushDistance).Within(0.001f),
                "Swift ignores Slow: Rush is the base distance.");
            Assert.That(context.MaxChargeDistance, Is.EqualTo(baseline.MaxChargeDistance).Within(0.001f),
                "Swift ignores Slow: Charge is the base distance.");
        }

        [Test]
        public void EveryMoveBudgetReader_AgreesASwiftUnitIsNotSlow()
        {
            DataBinding<UnitData> unit = MakeUnit(MakeModel(0f));
            Attach(unit, "Slow", CoreRuleCatalog.Slow);
            Attach(unit, "Swift", Swift());

            Assert.That(MovementRuleQueries.EffectiveMoveShootDistance(unit.GetValue(), _ctx.RuleEvaluator),
                Is.EqualTo(GameWideConstants.MOVE_SHOOT_DISTANCE_INCHES).Within(0.001f),
                "the shoot-after-advance gate reads the same un-slowed Advance.");
            Assert.That(TacticalAnalysis.ChargeBudget(unit.GetValue(), _ctx.RuleEvaluator),
                Is.EqualTo(GameWideConstants.CHARGE_DISTANCE_INCHES).Within(0.001f),
                "the Tactician plans the same un-slowed charge.");
        }

        [Test]
        public void Swift_WithoutSlow_ChangesNothing_AndNoLongerIgnoresTerrain()
        {
            var baseline = new MovementActionContext(_ctx, MakeUnit(MakeModel(0f)));
            DataBinding<UnitData> unit = MakeUnit(MakeModel(0f));
            Attach(unit, "Swift", Swift());
            var context = new MovementActionContext(_ctx, unit);

            Assert.That(context.MaxAdvanceDistance, Is.EqualTo(baseline.MaxAdvanceDistance).Within(0.001f));
            Assert.That(context.MaxRushDistance, Is.EqualTo(baseline.MaxRushDistance).Within(0.001f));
            Assert.That(context.MaxChargeDistance, Is.EqualTo(baseline.MaxChargeDistance).Within(0.001f));

            IReadOnlyList<RuleOperation> terrainOps = _ctx.RuleEvaluator.EvaluateAll(
                new MoveThroughTerrainContext(unit.GetValue()), RuleParticipant.Actor(unit.GetValue()));
            Assert.That(terrainOps, Is.Empty,
                "Swift says nothing about terrain - the old Strider copy's ignore-Difficult is gone.");
        }

        [Test]
        public void Swift_CancelsOnlySlow_NotOtherPenaltiesOrBonuses()
        {
            var baseline = new MovementActionContext(_ctx, MakeUnit(MakeModel(0f)));
            DataBinding<UnitData> unit = MakeUnit(MakeModel(0f));
            Attach(unit, "Slow", CoreRuleCatalog.Slow);
            Attach(unit, "Swift", Swift());
            Attach(unit, "Fast", CoreRuleCatalog.Fast);
            Attach(unit, "Rune of Spite Effect", OtherPenalty());
            var context = new MovementActionContext(_ctx, unit);

            Assert.That(context.MaxAdvanceDistance, Is.EqualTo(baseline.MaxAdvanceDistance + 2f - 2f).Within(0.001f),
                "Fast's +2\" and the other rule's -2\" both stand; only Slow's -2\" is ignored.");
            Assert.That(context.MaxRushDistance, Is.EqualTo(baseline.MaxRushDistance + 4f).Within(0.001f),
                "Fast's +4\" stands; Slow's -4\" is ignored.");
        }

        // "This MODEL may ignore the Slow rule": a Swift model in a Slow unit (a hero that took a mount, joined to
        // Slow infantry) ignores it for its own budget only - its unitmates stay Slow, and coherency reins it in.
        [Test]
        public void ASwiftModelInASlowUnit_IgnoresSlowForItsOwnBudgetOnly()
        {
            var baseline = new MovementActionContext(_ctx, MakeUnit(MakeModel(0f)));

            DataBinding<ModelData> swift = MakeModel(0f);
            DataBinding<ModelData> mate = MakeModel(2f);
            swift.GetValue().AttachRuleDefinition(new ResolvedRule("Swift", Swift()));
            DataBinding<UnitData> unit = MakeUnit(swift, mate);
            Attach(unit, "Slow", CoreRuleCatalog.Slow);
            var context = new MovementActionContext(_ctx, unit);

            context.TryGetModelMoveBudget(swift.GetValue(), out float swiftAdvance, out float swiftRush, out float swiftCharge);
            context.TryGetModelMoveBudget(mate.GetValue(), out float mateAdvance, out float mateRush, out float mateCharge);

            Assert.That(swiftAdvance, Is.EqualTo(baseline.MaxAdvanceDistance).Within(0.001f), "the Swift model's Advance");
            Assert.That(swiftRush, Is.EqualTo(baseline.MaxRushDistance).Within(0.001f), "the Swift model's Rush");
            Assert.That(swiftCharge, Is.EqualTo(baseline.MaxChargeDistance).Within(0.001f), "the Swift model's Charge");
            Assert.That(mateAdvance, Is.EqualTo(baseline.MaxAdvanceDistance - 2f).Within(0.001f), "its unitmate is still Slow");
            Assert.That(mateRush, Is.EqualTo(baseline.MaxRushDistance - 4f).Within(0.001f), "its unitmate is still Slow");
            Assert.That(mateCharge, Is.EqualTo(baseline.MaxChargeDistance - 4f).Within(0.001f), "its unitmate is still Slow");
        }

        // Swift Aura ("This model and its unit get Swift") reaches the unit as an Aura-lifetime grant, Swift Buff as
        // a one-shot one. Both are read back at the move hook, so the whole unit ignores Slow.
        [Test]
        public void SwiftGrantedToTheUnit_UnslowsEveryModel()
        {
            var baseline = new MovementActionContext(_ctx, MakeUnit(MakeModel(0f)));

            DataBinding<ModelData> first = MakeModel(0f);
            DataBinding<ModelData> second = MakeModel(2f);
            DataBinding<UnitData> unit = MakeUnit(first, second);
            Attach(unit, "Slow", CoreRuleCatalog.Slow);
            Grant(unit, "Swift", ELifetime.Aura, new TokenClearTrigger.ManualOnly());
            var context = new MovementActionContext(_ctx, unit);

            Assert.That(context.MaxAdvanceDistance, Is.EqualTo(baseline.MaxAdvanceDistance).Within(0.001f));
            Assert.That(context.MaxRushDistance, Is.EqualTo(baseline.MaxRushDistance).Within(0.001f));
            foreach (DataBinding<ModelData> model in new[] { first, second })
            {
                context.TryGetModelMoveBudget(model.GetValue(), out float advance, out float rush, out float charge);
                Assert.That(advance, Is.EqualTo(baseline.MaxAdvanceDistance).Within(0.001f));
                Assert.That(rush, Is.EqualTo(baseline.MaxRushDistance).Within(0.001f));
                Assert.That(charge, Is.EqualTo(baseline.MaxChargeDistance).Within(0.001f));
            }
        }

        // The shape two shipped bot lists field (#497): a Slow hero with Swift Aura joined to a Slow unit, through the
        // REAL army setup - HeroJoinResolver.Apply (the hero's rules move onto its model), then UnitCreationRules.Apply
        // (the aura grants Swift to the merged unit). Hero and host both move at the base distance.
        [Test]
        public void ASlowHeroWithSwiftAura_JoinedToASlowUnit_UnslowsHeroAndHost()
        {
            var baseline = new MovementActionContext(_ctx, MakeUnit(MakeModel(0f)));

            UnitData host = MakeUnit(MakeModel(0f), MakeModel(2f), MakeModel(4f)).GetValue();
            host.AttachRuleDefinition(new ResolvedRule("Slow", CoreRuleCatalog.Slow));
            UnitData hero = MakeUnit(MakeModel(6f)).GetValue();
            hero.AttachRuleDefinition(new ResolvedRule("Hero", CoreRuleCatalog.Hero));
            hero.AttachRuleDefinition(new ResolvedRule("Slow", CoreRuleCatalog.Slow));
            hero.AttachRuleDefinition(new ResolvedRule("Swift Aura", SwiftAura()));

            HeroJoinResolver.Apply(new List<(SaveLoad.UnitFileEntry, UnitData)>
            {
                (new SaveLoad.UnitFileEntry { Id = "host" }, host),
                (new SaveLoad.UnitFileEntry { JoinsUnitId = "host" }, hero),
            });
            Assert.That(host.Models, Has.Count.EqualTo(4), "the hero joined the host.");
            UnitCreationRules.Apply(host, _ctx.RuleEvaluator);

            DataBinding<UnitData> merged = _store.GetDataBinding<UnitData>(_store.Create(host));
            var context = new MovementActionContext(_ctx, merged);

            Assert.That(context.MaxAdvanceDistance, Is.EqualTo(baseline.MaxAdvanceDistance).Within(0.001f));
            Assert.That(context.MaxRushDistance, Is.EqualTo(baseline.MaxRushDistance).Within(0.001f));
            Assert.That(context.MaxChargeDistance, Is.EqualTo(baseline.MaxChargeDistance).Within(0.001f));
            foreach (IModel model in host.Models)
            {
                context.TryGetModelMoveBudget(model, out float advance, out float rush, out float charge);
                Assert.That(advance, Is.EqualTo(baseline.MaxAdvanceDistance).Within(0.001f), "every model, hero included");
                Assert.That(rush, Is.EqualTo(baseline.MaxRushDistance).Within(0.001f));
                Assert.That(charge, Is.EqualTo(baseline.MaxChargeDistance).Within(0.001f));
            }
        }

        [Test]
        public async System.Threading.Tasks.Task SwiftBuff_LastsOneMove()
        {
            var baseline = new MovementActionContext(_ctx, MakeUnit(MakeModel(0f)));

            DataBinding<UnitData> unit = MakeUnit(MakeModel(0f));
            Attach(unit, "Slow", CoreRuleCatalog.Slow);
            Grant(unit, "Swift", ELifetime.NextTrigger, new TokenClearTrigger.FirstTrigger());

            var first = new MovementActionContext(_ctx, unit);
            var second = new MovementActionContext(_ctx, unit);
            Assert.That(first.MaxAdvanceDistance, Is.EqualTo(baseline.MaxAdvanceDistance).Within(0.001f));
            Assert.That(second.MaxAdvanceDistance, Is.EqualTo(baseline.MaxAdvanceDistance).Within(0.001f),
                "projecting the move does not spend the buff.");

            second.SubmitValidPathTemplate(new List<ModelMoveEntry>
            {
                new ModelMoveEntry(unit.GetValue().ModelBindings[0], new List<Position> { new Position(1f, 0f) }),
            });
            var stage = new ExecuteMoveStage(_ctx, new NoOpLayer<IMovementActionContext>());
            stage.OnMoveExecuted.Bind("done");
            await stage.Enter(second);

            Assert.That(unit.GetValue().Tokens.GetTokenCount(TokenType.RuleGrant), Is.EqualTo(0),
                "the move spends the once-only Swift.");
            var after = new MovementActionContext(_ctx, unit);
            Assert.That(after.MaxAdvanceDistance, Is.EqualTo(baseline.MaxAdvanceDistance - 2f).Within(0.001f),
                "the next move is Slow again.");
        }

        [Test]
        public void Swift_PassesTheValidatorAndTheFireLint()
        {
            Assert.That(new RuleValidator().Validate(Swift()), Is.Empty);
            Assert.That(RuleFireLint.Check(Swift()), Is.Empty);
        }

        private static void Attach(DataBinding<UnitData> unit, string name, SpecialRuleDefinition definition) =>
            unit.GetValue().AttachRuleDefinition(new ResolvedRule(name, definition));

        private static void Grant(DataBinding<UnitData> unit, string ruleName, ELifetime lifetime,
            TokenClearTrigger clear) =>
            unit.GetValue().Tokens.AddToken(new Rules.Tokens.Token(TokenType.RuleGrant, 1, clear,
                Payload: new Rules.Tokens.TokenPayload.RuleGrant(ruleName, lifetime)));

        private DataBinding<ModelData> MakeModel(float x)
        {
            var model = new ModelData(0.75f, new List<Weapon>(), new Position(x, 0), _store);
            return _store.GetDataBinding<ModelData>(_store.Create(model));
        }

        private DataBinding<UnitData> MakeUnit(params DataBinding<ModelData>[] models)
        {
            var unit = new UnitData(new PlayerID(Guid.NewGuid()), "TestUnit", quality: 4, defense: 4,
                modelBindings: models.ToList());
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
        }
    }
}
