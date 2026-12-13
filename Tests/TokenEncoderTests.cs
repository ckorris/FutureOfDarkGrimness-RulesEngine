using FDG.Ai.Tactician;
using FDG.Ai.Tactician.Learning;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Simulation;
using FDG.Stages;
using NUnit.Framework;

namespace FDG.Tests
{
    // #191 Phase D (schema v4, docs/ai-agent-plan.md sec 11.2-11.3): pins for the per-unit token
    // encoder - the layout a trained net depends on, the perspective rule, and the stable rule hash.
    [TestFixture]
    public class TokenEncoderTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private RuleEvaluator _evaluator = null!;
        private PlayerID _us;
        private PlayerID _them;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            _us = new PlayerID(Guid.NewGuid());
            _them = new PlayerID(Guid.NewGuid());
        }

        [Test]
        public void Layout_IsSchemaV4()
        {
            Assert.That(TokenEncoder.SchemaVersion, Is.EqualTo(4));
            Assert.That(TokenEncoder.UnitWidth, Is.EqualTo(328));
            Assert.That(RuleEffectVocabulary.Slots, Is.EqualTo(96));
            Assert.That(TokenEncoder.UnitEffectOffset, Is.EqualTo(40));
            Assert.That(TokenEncoder.WeaponEffectOffset, Is.EqualTo(136));
            Assert.That(TokenEncoder.UnitRuleBucketOffset, Is.EqualTo(232));
            Assert.That(TokenEncoder.WeaponRuleBucketOffset, Is.EqualTo(296));
            Assert.That(TokenEncoder.ObjectiveWidth, Is.EqualTo(8));
            Assert.That(TokenEncoder.TerrainWidth, Is.EqualTo(10));
            Assert.That(TokenEncoder.CandidateWidth, Is.EqualTo(34));
        }

        [Test]
        public void Units_AreReadFromTheActingPlayersSide_AndEveryLivingUnitGetsARow()
        {
            DataBinding<UnitData> ours = MakeUnit(_us, 5, atX: 18f, atZ: 12f);
            DataBinding<UnitData> theirs = MakeUnit(_them, 3, atX: 54f, atZ: 36f);

            TokenEncoder.UnitTokens fromUs = TokenEncoder.EncodeUnits(_tableState, _evaluator, _us);
            TokenEncoder.UnitTokens fromThem = TokenEncoder.EncodeUnits(_tableState, _evaluator, _them);

            Assert.That(fromUs.Rows, Has.Count.EqualTo(2));
            int ourRow = fromUs.IndexOf(ours.GetValue().ID);
            int theirRow = fromUs.IndexOf(theirs.GetValue().ID);
            Assert.That(fromUs.Rows[ourRow][0], Is.EqualTo(1f), "our unit is SELF from our side");
            Assert.That(fromUs.Rows[theirRow][2], Is.EqualTo(1f), "their unit is ENEMY from our side");
            Assert.That(fromThem.Rows[fromThem.IndexOf(ours.GetValue().ID)][2], Is.EqualTo(1f),
                "and the same unit is ENEMY from theirs");

            foreach (float[] row in fromUs.Rows)
            {
                Assert.That(row, Has.Length.EqualTo(TokenEncoder.UnitWidth));
                Assert.That(row, Is.All.InRange(0f, 1f), "every feature is a fraction, a share or a flag");
            }

            // Position is a table fraction in the table's own frame, the same from either side.
            Assert.That(fromUs.Rows[ourRow][3], Is.EqualTo(fromThem.Rows[fromThem.IndexOf(ours.GetValue().ID)][3]));
            Assert.That(fromUs.Rows[ourRow][3], Is.InRange(18f / 72f, 20f / 72f));
            Assert.That(fromUs.Rows[ourRow][4], Is.InRange(12f / 48f, 15f / 48f));
            Assert.That(fromUs.Rows[ourRow][5], Is.EqualTo(1f), "on the table");

            // One unit a side: each holds its whole side's wounds and value.
            Assert.That(fromUs.Rows[ourRow][15], Is.EqualTo(1f).Within(1e-6f));
            Assert.That(fromUs.Rows[ourRow][16], Is.EqualTo(1f).Within(1e-6f));
            Assert.That(fromUs.Rows[ourRow][17] + fromUs.Rows[theirRow][17], Is.EqualTo(1f).Within(1e-5f),
                "value shares of the game sum to one");
            Assert.That(fromUs.Rows[ourRow][39], Is.EqualTo(5f / 20f).Within(1e-6f), "body count");
        }

        [Test]
        public void Units_AreByteIdentical_AcrossTwoCalls()
        {
            MakeUnit(_us, 5, atX: 18f, atZ: 12f);
            MakeUnit(_them, 3, atX: 54f, atZ: 36f);
            _store.Create(new ObjectiveData(new Position(36f, 24f), _store));

            TokenEncoder.UnitTokens a = TokenEncoder.EncodeUnits(_tableState, _evaluator, _us);
            TokenEncoder.UnitTokens b = TokenEncoder.EncodeUnits(_tableState, _evaluator, _us);

            Assert.That(b.Ids, Is.EqualTo(a.Ids));
            for (int i = 0; i < a.Rows.Count; i++)
                Assert.That(b.Rows[i], Is.EqualTo(a.Rows[i]));
        }

        [Test]
        public void Objectives_CarryPositionOwnerAndWhoIsNear()
        {
            MakeUnit(_us, 5, atX: 30f, atZ: 30f);
            _store.Create(new ObjectiveData(new Position(30f, 30f), _store));
            _store.Create(new ObjectiveData(new Position(60f, 10f), _store));

            List<float[]> rows = TokenEncoder.EncodeObjectives(_tableState, _us);

            Assert.That(rows, Has.Count.EqualTo(2));
            Assert.That(rows[0][0], Is.EqualTo(30f / 72f).Within(1e-6f));
            Assert.That(rows[0][1], Is.EqualTo(30f / 48f).Within(1e-6f));
            Assert.That(rows[0][5], Is.EqualTo(1f), "nobody owns a fresh marker");
            Assert.That(rows[0][6], Is.EqualTo(1f), "our unit stands on the first marker");
            Assert.That(rows[0][7], Is.EqualTo(0f));
            Assert.That(rows[1][6], Is.EqualTo(0f), "and nobody is near the second");
        }

        // The hash must not move between processes or releases: trained weights are tied to it.
        [Test]
        public void RuleBucket_IsStable_AndIgnoresTheArgument()
        {
            Assert.That(TokenEncoder.Bucket("Tough(3)", 64), Is.EqualTo(TokenEncoder.Bucket("tough(6)", 64)));
            Assert.That(TokenEncoder.Bucket("Tough", 64), Is.EqualTo(12));
            Assert.That(TokenEncoder.Bucket("Caster(2)", 64), Is.EqualTo(57));
            Assert.That(TokenEncoder.Bucket("AP(1)", 32), Is.EqualTo(20));
        }

        // The slot order is frozen (trained weights are tied to it): every Effect type the engine has
        // must be listed, exactly once. A new effect type fails here until it is APPENDED to Names.
        [Test]
        public void EffectVocabulary_ListsEveryEngineEffectType_ExactlyOnce()
        {
            List<string> engine = typeof(Effect).GetNestedTypes()
                .Where(t => !t.IsAbstract && typeof(Effect).IsAssignableFrom(t))
                .Select(t => t.Name)
                .ToList();

            Assert.That(engine, Is.Not.Empty);
            Assert.That(engine.Except(RuleEffectVocabulary.Names), Is.Empty,
                "append new Effect types to the END of RuleEffectVocabulary.Names - never insert, never reorder");
            Assert.That(RuleEffectVocabulary.Names, Is.Unique);
            Assert.That(RuleEffectVocabulary.Names.Count, Is.LessThan(RuleEffectVocabulary.Slots),
                "the last slot stays reserved for unlisted types");
            // Pins on the order itself: these positions are what a trained net reads.
            Assert.That(RuleEffectVocabulary.Names[0], Is.EqualTo("StatModifier"));
            Assert.That(RuleEffectVocabulary.Names[32], Is.EqualTo("IgnoreWoundOnRoll"));
            Assert.That(RuleEffectVocabulary.Names[83], Is.EqualTo("MarkTarget"));
        }

        [Test]
        public void Units_EncodeWhatTheirRulesDo_OwnWeaponAndHeld()
        {
            DataBinding<UnitData> ours = MakeUnit(_us, 5, atX: 18f, atZ: 12f);
            DataBinding<UnitData> plain = MakeUnit(_them, 3, atX: 54f, atZ: 36f);
            SpecialRuleDefinition regeneration = CoreRuleCatalog.Regeneration;
            ours.GetValue().AttachRuleDefinition(new ResolvedRule(regeneration.Name, regeneration));
            var expected = new float[RuleEffectVocabulary.Slots];
            RuleEffectVocabulary.Mark(regeneration, expected, 0);
            Assert.That(expected.Sum(), Is.GreaterThan(0f), "the fixture rule has at least one effect");

            TokenEncoder.UnitTokens units = TokenEncoder.EncodeUnits(_tableState, _evaluator, _us);
            float[] row = units.Rows[units.IndexOf(ours.GetValue().ID)];
            float[] other = units.Rows[units.IndexOf(plain.GetValue().ID)];

            Assert.That(row.Skip(TokenEncoder.UnitEffectOffset).Take(RuleEffectVocabulary.Slots), Is.EqualTo(expected),
                "the unit's effect slots are exactly its rule's effects");
            Assert.That(row[TokenEncoder.UnitRuleBucketOffset + TokenEncoder.Bucket(regeneration.Name, TokenEncoder.UnitRuleBuckets)],
                Is.EqualTo(1f), "and the rule's name bucket is set");
            Assert.That(other.Skip(TokenEncoder.UnitEffectOffset).Take(RuleEffectVocabulary.Slots).Sum(), Is.EqualTo(0f),
                "a unit with no rules has no effect slots set");
            Assert.That(row.Skip(TokenEncoder.WeaponEffectOffset).Take(RuleEffectVocabulary.Slots).Sum(), Is.EqualTo(0f),
                "a plain rifle carries no weapon-rule effects");
        }

        [Test]
        public void Candidate_WithAMacro_PointsAtItsTargetTokens()
        {
            DataBinding<UnitData> ours = MakeUnit(_us, 5, atX: 18f, atZ: 12f);
            DataBinding<UnitData> theirs = MakeUnit(_them, 3, atX: 54f, atZ: 36f);
            _store.Create(new ObjectiveData(new Position(10f, 10f), _store));
            _store.Create(new ObjectiveData(new Position(36f, 24f), _store));
            TokenEncoder.UnitTokens units = TokenEncoder.EncodeUnits(_tableState, _evaluator, _us);
            List<float[]> objectives = TokenEncoder.EncodeObjectives(_tableState, _us);
            int actingRow = units.IndexOf(ours.GetValue().ID);

            var macro = new MacroAction(EMacroIntent.ChargeToContact, "intent=ChargeToContact", EActionType.Charge,
                new List<StageResolution.Requests.ModelMoveEntry>(), EFeasibility.Reachable, new Position(36f, 24f),
                TargetEnemy: theirs.GetValue(), TargetObjective: _tableState.Objectives.Objects.Last());
            TokenEncoder.CandidateTokens candidate = TokenEncoder.EncodeCandidate(
                new SimulationService.Prescription(ours.Reference, "Charge", macro), units, objectives, actingRow);

            Assert.That(candidate.Features, Has.Length.EqualTo(TokenEncoder.CandidateWidth));
            Assert.That(candidate.Features[(int)EMacroIntent.ChargeToContact], Is.EqualTo(1f));
            Assert.That(candidate.Features[TokenEncoder.IntentSlots + 3], Is.EqualTo(1f), "Charge");
            Assert.That(candidate.TargetEnemy, Is.EqualTo(units.IndexOf(theirs.GetValue().ID)));
            Assert.That(candidate.TargetObjective, Is.EqualTo(1), "the marker at the table centre");
            Assert.That(candidate.TargetAlly, Is.EqualTo(-1));
            Assert.That(candidate.Features.Sum(), Is.GreaterThan(4f), "intent, action, feasibility, band and geometry are all set");
        }

        [Test]
        public void Candidate_WithoutAMacro_IsCastOrARuleAction()
        {
            DataBinding<UnitData> ours = MakeUnit(_us, 5, atX: 18f, atZ: 12f);
            TokenEncoder.UnitTokens units = TokenEncoder.EncodeUnits(_tableState, _evaluator, _us);

            TokenEncoder.CandidateTokens cast = TokenEncoder.EncodeCandidate(
                new SimulationService.Prescription(ours.Reference, ChooseActionStage.CAST_CHOICE_NAME),
                units, new List<float[]>(), 0);
            TokenEncoder.CandidateTokens other = TokenEncoder.EncodeCandidate(
                new SimulationService.Prescription(ours.Reference, "Disembark"), units, new List<float[]>(), 0);

            Assert.That(cast.Features[TokenEncoder.IntentSlots - 1], Is.EqualTo(1f), "no macro");
            Assert.That(cast.Features[TokenEncoder.IntentSlots + 4], Is.EqualTo(1f), "Cast");
            Assert.That(other.Features[TokenEncoder.IntentSlots + 5], Is.EqualTo(1f), "any other rule action");
            Assert.That(cast.TargetEnemy, Is.EqualTo(-1));
        }

        private DataBinding<UnitData> MakeUnit(PlayerID owner, int modelCount, float atX, float atZ,
            int quality = 4, int defense = 4)
        {
            var weapon = new Weapon("Rifle", rangeInches: 24f, attacks: 1, armorPenetration: 0);
            var modelBindings = new List<DataBinding<ModelData>>(modelCount);
            for (int i = 0; i < modelCount; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon> { weapon },
                    new Position(atX + (i % 2) * 1.1f, atZ + (i / 2) * 1.1f), _store);
                modelBindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(owner, $"U{owner}_{atX}_{atZ}", quality, defense, modelBindings: modelBindings);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }
    }
}
