using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using FDG.StageResolution.Requests;
using FDG.Utilities;
using NUnit.Framework;

namespace FDG.Tests
{
    /// <summary>
    /// #474 phase 3d: the Tactician's estimates read rules a unit holds through a RuleGrant token (an aura's
    /// Regeneration, a spell's buff). Its evaluator was built without a rule resolver since #191, and
    /// <see cref="RuleEvaluator"/> only walks grants when it has one - so a volley into a Regeneration aura was
    /// priced as if the aura were not there.
    /// </summary>
    [TestFixture]
    [NonParallelizable] // flips the process-wide ReadGrantedRules switch
    public class TacticianGrantedRulesTests
    {
        private GameDataStore _store = null!;
        private float _shipped;

        [SetUp]
        public void SetUp() => _shipped = TacticianWeights.ReadGrantedRules;

        [TearDown]
        public void TearDown() => TacticianWeights.ReadGrantedRules = _shipped;

        // Five rifles hold and fire at three models 20" away; the target holds Regeneration by grant, or not.
        // The planner comes from the SHIPPED factory, so this is the evaluator a game's Tactician gets.
        private float HoldScore(bool targetHasGrantedRegeneration)
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            var tableState = new TableState(_store);
            var owner = new PlayerID(Guid.NewGuid());
            DataBinding<UnitData> us = Line(owner, new[] { 14f, 16f, 18f, 20f, 22f }, 10f);
            DataBinding<UnitData> target = Line(new PlayerID(Guid.NewGuid()), new[] { 16.9f, 18f, 19.1f }, 30f);
            if (targetHasGrantedRegeneration)
                target.GetValue().Tokens.AddToken(new Token(TokenType.RuleGrant, 1, new TokenClearTrigger.ManualOnly(),
                    new TokenPayload.RuleGrant(CoreRuleCatalog.Regeneration.Name, ELifetime.Aura)));

            TacticianResolverRegistryFactory.Build(tableState, owner, new TacticianOptions { Seed = 1 },
                out TacticianPlanner planner);
            planner.BeginActivation(us);
            return planner.Score(new MacroAction(EMacroIntent.Hold, "test", EActionType.Hold,
                new List<ModelMoveEntry>(), EFeasibility.Reachable, new Position(18f, 10f)));
        }

        [Test]
        public void AVolleyIntoGrantedRegeneration_IsWorthLess()
        {
            TacticianWeights.ReadGrantedRules = 1f;
            float plain = HoldScore(false);
            float regenerating = HoldScore(true);
            Assert.That(regenerating, Is.LessThan(plain - 0.001f),
                $"the grant ignores a share of the wounds. plain={plain:F4} regenerating={regenerating:F4}");
        }

        [Test]
        public void SwitchedOff_TheGrantIsInvisible_AsItWasBefore()
        {
            TacticianWeights.ReadGrantedRules = 0f;
            Assert.That(HoldScore(true), Is.EqualTo(HoldScore(false)).Within(0.00001f));
        }

        [Test]
        public void ReadingAOneShotGrant_DoesNotSpendIt()
        {
            // A "next time" grant (FirstTrigger) is spent when the rule FIRES in the game. The planner only prices
            // with it: every evaluator call it makes is a read-only query, and that has to stay true now that the
            // evaluator can see grants at all - an estimate that used up the enemy's buff would be a cheat.
            TacticianWeights.ReadGrantedRules = 1f;
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            var tableState = new TableState(_store);
            var owner = new PlayerID(Guid.NewGuid());
            DataBinding<UnitData> us = Line(owner, new[] { 14f, 16f, 18f, 20f, 22f }, 10f);
            DataBinding<UnitData> target = Line(new PlayerID(Guid.NewGuid()), new[] { 16.9f, 18f, 19.1f }, 30f);
            foreach (DataBinding<UnitData> unit in new[] { us, target })
                unit.GetValue().Tokens.AddToken(new Token(TokenType.RuleGrant, 1, new TokenClearTrigger.FirstTrigger(),
                    new TokenPayload.RuleGrant(CoreRuleCatalog.Regeneration.Name, ELifetime.NextTrigger)));

            TacticianResolverRegistryFactory.Build(tableState, owner, new TacticianOptions { Seed = 1 },
                out TacticianPlanner planner);
            planner.BeginActivation(us);
            foreach (float z in new[] { 10f, 14f, 16f })
                planner.Score(new MacroAction(z == 10f ? EMacroIntent.Hold : EMacroIntent.AdvanceOnObjective, "test",
                    z == 10f ? EActionType.Hold : EActionType.Advance, new List<ModelMoveEntry>(),
                    EFeasibility.Reachable, new Position(18f, z)));
            planner.Score(new MacroAction(EMacroIntent.ChargeToContact, "test", EActionType.Charge,
                new List<ModelMoveEntry>(), EFeasibility.Reachable, new Position(18f, 28f), TargetEnemy: target.GetValue()));

            Assert.That(us.GetValue().Tokens.HasToken(TokenType.RuleGrant), "our own one-shot grant survives");
            Assert.That(target.GetValue().Tokens.HasToken(TokenType.RuleGrant), "the enemy's one-shot grant survives");
        }

        private DataBinding<UnitData> Line(PlayerID owner, float[] xs, float z)
        {
            var models = new List<DataBinding<ModelData>>(xs.Length);
            foreach (float x in xs)
            {
                var rifle = new Weapon("Rifle", rangeInches: 24f, attacks: 1, armorPenetration: 0);
                models.Add(_store.GetDataBinding<ModelData>(
                    _store.Create(new ModelData(0.5f, new List<Weapon> { rifle }, new Position(x, z), _store))));
            }
            var unit = new UnitData(owner, $"U{Guid.NewGuid().ToString()[..4]}", quality: 4, defense: 4,
                modelBindings: models);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }
    }
}
