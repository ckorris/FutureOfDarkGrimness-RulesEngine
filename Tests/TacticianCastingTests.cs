using System;
using FDG.Ai.Tactician;
using FDG.Ai.Tactician.Resolvers;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using FDG.StageResolution.Requests;
using FDG.Stages;
using NUnit.Framework;

namespace FDG.Tests
{
    // #191 A5 - casting policy: cast whenever the expected value is positive (Cast is layered, so
    // it costs the activation nothing), pick the best spell and the juiciest target, never cancel
    // into the Choose Action loop, and spend assist tokens only when the one-face threshold shift
    // is worth more than the token.
    [TestFixture]
    public class TacticianCastingTests
    {
        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private RuleEvaluator _evaluator = null!;
        private TacticianPlanner _planner = null!;
        private PlayerID _us;
        private PlayerID _them;
        private Dictionary<PlayerID, List<DataBinding<UnitData>>> _units = null!;

        private static readonly string[] CastableActions =
        {
            ChooseActionStage.MOVEMENT_CHOICE_NAME, ChooseActionStage.CAST_CHOICE_NAME,
            ChooseActionStage.PASS_CHOICE_NAME,
        };

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller());
            _planner = new TacticianPlanner(_tableState, _evaluator);
            _us = new PlayerID(Guid.NewGuid());
            _them = new PlayerID(Guid.NewGuid());
            _units = new Dictionary<PlayerID, List<DataBinding<UnitData>>>();
        }

        [Test]
        public void ChooseAction_TakesCast_WhenADamageSpellHasAJuicyTarget()
        {
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            GiveTokens(caster, 3);
            MakeUnit(_them, 5, Blade(), 30f, 24f); // 10" away, inside the 18" spell
            BuildArmies(DamageSpell("Zap", threshold: 2, hits: 6));
            _planner.BeginActivation(caster);

            Assert.That(_planner.ChooseAction(CastableActions),
                Is.EqualTo(ChooseActionStage.CAST_CHOICE_NAME));
        }

        [Test]
        public void ChooseAction_SkipsCast_WhenNoTargetIsInRange()
        {
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            GiveTokens(caster, 3);
            MakeUnit(_them, 5, Blade(), 60f, 24f); // 40" away - far outside the 18" spell
            BuildArmies(DamageSpell("Zap", threshold: 2, hits: 6));
            _planner.BeginActivation(caster);

            Assert.That(_planner.ChooseAction(CastableActions),
                Is.Not.EqualTo(ChooseActionStage.CAST_CHOICE_NAME));
        }

        // #429 - Core Rules v3.6.0 put "in line of sight" into each spell's text, so the valuation mirror must read
        // the SPELL's flag (TargetSelector.RequireLineOfSight), never assume one for the caster: a juicy target
        // behind a wall is worth casting at with a no-LoS spell and worth nothing to a LoS one.
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void Casting_ReadsLineOfSightFromTheSpell_NotTheCaster(bool spellNeedsLineOfSight, bool expectCast)
        {
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            GiveTokens(caster, 3);
            DataBinding<UnitData> target = MakeUnit(_them, 5, Blade(), 30f, 24f); // 10" away, inside 18"
            _store.Create(new TerrainData(ETerrainType.Blocking, new RectangularZone(24f, 26f, 14f, 34f)));
            RuntimeSpell zap = DamageSpell("Zap", threshold: 2, hits: 6, lineOfSight: spellNeedsLineOfSight);
            BuildArmies(zap);
            _planner.BeginActivation(caster);

            var ranked = SpellValuation.RankEligibleTargets(_evaluator, _tableState, caster, zap,
                seeThroughFriendlyUnits: false);
            Assert.That(ranked.Any(r => r.Unit.Reference.Equals(target.Reference)), Is.EqualTo(expectCast),
                spellNeedsLineOfSight ? "the wall hides the only target from a LoS spell"
                                      : "no 'in line of sight' clause: the hidden target is fair game");
            Assert.That(_planner.ChooseAction(CastableActions) == ChooseActionStage.CAST_CHOICE_NAME,
                Is.EqualTo(expectCast));
        }

        [Test]
        public void SpellPicker_TakesTheHighestValueSpell_NotTheFirst_AndNeverCancels()
        {
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            GiveTokens(caster, 4);
            MakeUnit(_them, 5, Blade(), 30f, 24f);
            BuildArmies(
                DamageSpell("Spark", threshold: 1, hits: 1),
                DamageSpell("Doom", threshold: 2, hits: 6, ap: 2));
            _planner.BeginActivation(caster);

            string? pick = _planner.ChooseSpell(new[] { "Spark (1)", "Doom (2)", "Cancel" });

            Assert.That(pick, Is.EqualTo("Doom (2)"));
        }

        [Test]
        public void TargetPick_TakesTheJuiciestEnemy_AndNeverCancelsTheFirstPick()
        {
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            GiveTokens(caster, 3);
            var chaff = MakeUnit(_them, 1, Blade(), 26f, 24f);
            var blob = MakeUnit(_them, 5, Blade(), 30f, 24f);
            BuildArmies(DamageSpell("Zap", threshold: 2, hits: 6));
            _planner.BeginActivation(caster);

            bool handled = _planner.TryChooseSpellTarget("Choose target for Zap (1 of up to 1)",
                OptionsFor(chaff, blob), out DataBinding<UnitData>? choice);

            Assert.That(handled, Is.True);
            Assert.That(choice, Is.Not.Null,
                "the first pick never cancels - that would abort the cast unspent and loop Choose Action");
            Assert.That(choice!.Reference.Equals(blob.Reference), Is.True,
                "the bigger unit is the more valuable target");
        }

        [Test]
        public void TargetPick_DeclinesExtraTargets_OnceValueRunsOut()
        {
            // Any-affinity damage spell, up to 3 targets, minimum 1: with the minimum already met,
            // a pick whose best remaining option is a FRIEND (negative value) cancels instead.
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            GiveTokens(caster, 3);
            var friend = MakeUnit(_us, 3, Blade(), 22f, 24f);
            BuildArmies(new RuntimeSpell(new SpellDefinition("Storm", 2,
                new TargetSelector(18f, 1, 3, ETargetAffinity.Any, RequireLineOfSight: false),
                new Effect.DealHits(6, Array.Empty<string>())), Array.Empty<ResolvedRule>()));
            _planner.BeginActivation(caster);

            bool handled = _planner.TryChooseSpellTarget("Choose target for Storm (2 of up to 3)",
                OptionsFor(friend), out DataBinding<UnitData>? choice);

            Assert.That(handled, Is.True);
            Assert.That(choice, Is.Null,
                "damaging our own unit is worse than stopping at the targets already chosen");
        }

        [Test]
        public void Assist_SpendsTokens_OnAValuableCast_AndDeclinesAnUnknownSpell()
        {
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            var helper = MakeUnit(_us, 1, Rifle(), 22f, 24f);
            GiveTokens(caster, 3);
            GiveTokens(helper, 3);
            MakeUnit(_them, 5, Blade(), 30f, 24f);
            BuildArmies(DamageSpell("Zap", threshold: 2, hits: 6, ap: 1));
            var resolver = new TacticianCastAssistResolver(_tableState, _evaluator);

            int spent = resolver.Resolve(new CastAssistRequest(_us, helper, caster,
                isFriendly: true, availableTokens: 3, spellName: "Zap")).Result;
            int declined = resolver.Resolve(new CastAssistRequest(_us, helper, caster,
                isFriendly: true, availableTokens: 3, spellName: "NoSuchSpell")).Result;

            Assert.That(spent, Is.GreaterThan(0), "a 1/6 shift on a valuable cast is worth a token");
            Assert.That(spent, Is.LessThanOrEqualTo(TacticianWeights.CastAssistMaxTokens));
            Assert.That(declined, Is.Zero);
        }

        // --- #442 (#429's casting gaps): the engine's own threshold, relay origins, the assist clamp ---------------

        [Test]
        public void CastChance_IsTheEnginesThreshold_SpellAmplifierAndGrantedTokens_ClampedAtTwo()
        {
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            BuildArmies();
            Assert.That(SpellValuation.CastSuccessChance(_evaluator, caster.GetValue()), Is.EqualTo(3f / 6f),
                "the base 4+");

            caster.GetValue().AttachRuleDefinition(new ResolvedRule("Spell Amplifier", CoreRuleCatalog.SpellAmplifier));
            Assert.That(SpellValuation.CastThreshold(_evaluator, caster.GetValue()), Is.EqualTo(3),
                "Spell Amplifier: +1 to casting rolls");

            caster.GetValue().Tokens.AddToken(new Token(TokenType.CastRollModifier, 1,
                new TokenClearTrigger.ManualOnly(), Payload: new TokenPayload.StatModifier(3)));
            Assert.That(SpellValuation.CastThreshold(_evaluator, caster.GetValue()), Is.EqualTo(2),
                "a granted +3 on top clamps at the 2+ floor");
            Assert.That(SpellValuation.CastSuccessChance(_evaluator, caster.GetValue(), relayBonus: 1),
                Is.EqualTo(5f / 6f), "and a relay bonus past the floor buys nothing");
        }

        [Test]
        public void NetCastValue_RisesWithTheCastersOwnBonus()
        {
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            GiveTokens(caster, 3);
            MakeUnit(_them, 5, Blade(), 30f, 24f);
            RuntimeSpell zap = DamageSpell("Zap", threshold: 2, hits: 6);
            BuildArmies(zap);
            float plain = SpellValuation.NetCastValue(_evaluator, _tableState, caster, zap, false);

            caster.GetValue().AttachRuleDefinition(new ResolvedRule("Spell Amplifier", CoreRuleCatalog.SpellAmplifier));
            float amplified = SpellValuation.NetCastValue(_evaluator, _tableState, caster, zap, false);

            float gross = SpellValuation.GrossCastValue(_evaluator, _tableState, caster, zap, false);
            Assert.That(amplified - plain, Is.EqualTo(gross / 6f).Within(0.0001f), "one face of the 4+ is 1/6 of the effect");
        }

        // A Spell Conduit relays range and sight from ITS position, +1 to the roll when the targets need it.
        [Test]
        public void ATargetOnlyARelayReaches_IsValued_AtTheRelaysBonus()
        {
            var caster = MakeUnit(_us, 1, Rifle(), 10f, 24f);
            GiveTokens(caster, 3);
            var conduit = MakeUnit(_us, 1, Rifle(), 20f, 24f); // 9" from the caster: inside the 12" relay
            conduit.GetValue().AttachRuleDefinition(new ResolvedRule("Spell Conduit", SpellConduit()));
            var far = MakeUnit(_them, 5, Blade(), 36f, 24f); // 26" from the caster, 15" from the conduit
            RuntimeSpell zap = DamageSpell("Zap", threshold: 2, hits: 6);
            BuildArmies(zap);

            var ranked = SpellValuation.RankEligibleTargets(_evaluator, _tableState, caster, zap, false);
            Assert.That(ranked.Any(r => r.Unit.Reference.Equals(far.Reference)), Is.True,
                "out of the caster's 18\", inside the conduit's");

            float gross = SpellValuation.GrossCastValue(_evaluator, _tableState, caster, zap, false);
            float net = SpellValuation.NetCastValue(_evaluator, _tableState, caster, zap, false);
            Assert.That(net + 2 * TacticianWeights.CastTokenValue, Is.EqualTo(gross * 4f / 6f).Within(0.0001f),
                "cast from the relay: 3+ instead of 4+");
        }

        // #191: found in a High Elf game - four helpers each paid +2 on a 4+ cast ("assists +8") because none
        // knew what the others had spent. The request now carries the running modifier.
        [Test]
        public void Assist_CountsWhatEarlierHelpersAlreadySpent()
        {
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            var helper = MakeUnit(_us, 1, Rifle(), 22f, 24f);
            GiveTokens(caster, 3);
            GiveTokens(helper, 3);
            MakeUnit(_them, 5, Blade(), 30f, 24f);
            BuildArmies(DamageSpell("Zap", threshold: 2, hits: 6, ap: 1));
            var resolver = new TacticianCastAssistResolver(_tableState, _evaluator);

            int first = resolver.Resolve(new CastAssistRequest(_us, helper, caster,
                isFriendly: true, availableTokens: 3, spellName: "Zap")).Result;
            int afterOne = resolver.Resolve(new CastAssistRequest(_us, helper, caster,
                isFriendly: true, availableTokens: 3, spellName: "Zap", priorModifier: 1)).Result;
            int afterTwo = resolver.Resolve(new CastAssistRequest(_us, helper, caster,
                isFriendly: true, availableTokens: 3, spellName: "Zap", priorModifier: 2)).Result;
            int hinderOverBoosted = resolver.Resolve(new CastAssistRequest(_us, helper, caster,
                isFriendly: false, availableTokens: 1, spellName: "Zap", priorModifier: 3)).Result;

            Assert.That(first, Is.EqualTo(2), "4+ to the 2+ floor");
            Assert.That(afterOne, Is.EqualTo(1), "one face left to buy");
            Assert.That(afterTwo, Is.Zero, "already at the floor: nothing left to buy");
            Assert.That(hinderOverBoosted, Is.Zero, "one token only undoes the over-boost: 1+ to 2+ is the same roll");
        }

        [Test]
        public void Assist_NeverPushesPastTheClamp()
        {
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            var helper = MakeUnit(_us, 1, Rifle(), 22f, 24f);
            GiveTokens(caster, 3);
            GiveTokens(helper, 3);
            MakeUnit(_them, 5, Blade(), 30f, 24f);
            BuildArmies(DamageSpell("Zap", threshold: 2, hits: 6, ap: 1));
            caster.GetValue().AttachRuleDefinition(new ResolvedRule("Spell Amplifier", CoreRuleCatalog.SpellAmplifier));
            caster.GetValue().Tokens.AddToken(new Token(TokenType.CastRollModifier, 1,
                new TokenClearTrigger.ManualOnly(), Payload: new TokenPayload.StatModifier(1)));
            var resolver = new TacticianCastAssistResolver(_tableState, _evaluator);

            int boost = resolver.Resolve(new CastAssistRequest(_us, helper, caster,
                isFriendly: true, availableTokens: 3, spellName: "Zap")).Result;
            Assert.That(boost, Is.Zero, "already at the 2+ floor: a boost token buys nothing");

            int hinder = resolver.Resolve(new CastAssistRequest(_us, helper, caster,
                isFriendly: false, availableTokens: 3, spellName: "Zap")).Result;
            Assert.That(hinder, Is.GreaterThan(0));
            Assert.That(hinder, Is.LessThanOrEqualTo(TacticianWeights.CastAssistMaxTokens));
        }

        // --- #491: one-shot buffs and marks are priced by whether they will be used ---------------------
        // Chris's 3k game, round 1: Celestial Roar ("next time" Enhanced Primal) went on a melee unit with
        // no charge in reach, and Toxin Mist (a mark for the next friendly attacker) on an Aircraft the one
        // shooter in range needed 5+ to hit. Neither effect expires, but spell tokens carry over too - so a
        // cast nobody can use this round is worth little, and holding the tokens beats it.

        [Test]
        public void OneShotAttackBuff_IsWorthLittle_OnAUnitWithNoAttackThisRound()
        {
            UseRuleAwareEvaluator();
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            var shooters = MakeUnit(_us, 3, Rifle(), 22f, 30f);   // rifles reach the enemy 12" away
            var brawlers = MakeUnit(_us, 10, Blade(), 12f, 24f);  // melee only, 20" from the enemy: no charge
            MakeUnit(_them, 5, Blade(), 34f, 24f);
            RuntimeSpell buff = BuffSpell("War Cry", threshold: 1, rule: "Relentless", maxTargets: 3);
            BuildArmies(buff);
            _planner.BeginActivation(caster);

            float onShooters = SpellValuation.TargetValue(_evaluator, caster, buff, shooters, true, _tableState);
            float onBrawlers = SpellValuation.TargetValue(_evaluator, caster, buff, brawlers, true, _tableState);
            float flatOnBrawlers = SpellValuation.TargetValue(_evaluator, caster, buff, brawlers, true);

            Assert.Multiple(() =>
            {
                Assert.That(onBrawlers, Is.EqualTo(
                    flatOnBrawlers * TacticianWeights.CastNoUseThisRoundFraction).Within(1e-5f),
                    "no weapon in reach and no charge in reach: only the floor share of the flat value");
                Assert.That(onShooters, Is.GreaterThan(onBrawlers),
                    "the unit that can use it now outranks the bigger unit that cannot");
            });

            Assert.That(_planner.TryChooseSpellTarget("Choose target for War Cry (1 of up to 3)",
                OptionsFor(brawlers, shooters), out DataBinding<UnitData>? pick), Is.True);
            Assert.That(pick!.Reference, Is.EqualTo(shooters.Reference));
        }

        [Test]
        public void OneShotAttackBuff_IsWorthLittle_OnAUnitThatAlreadyActivated_ButNotOnTheCaster()
        {
            UseRuleAwareEvaluator();
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            var done = MakeUnit(_us, 3, Rifle(), 22f, 30f);
            MakeUnit(_them, 5, Blade(), 34f, 24f);
            RuntimeSpell buff = BuffSpell("War Cry", threshold: 1, rule: "Relentless", maxTargets: 3);
            BuildArmies(buff);
            foreach (DataBinding<UnitData> unit in new[] { caster, done })
                unit.GetValue().Tokens.AddToken(new Token(
                    TokenType.ActivatedThisRound, 1, new TokenClearTrigger.RoundEnd()));

            Assert.Multiple(() =>
            {
                Assert.That(SpellValuation.UseThisRoundFactor(_evaluator, _tableState, caster, buff, done, true),
                    Is.EqualTo(TacticianWeights.CastNoUseThisRoundFraction), "its attack this round is spent");
                Assert.That(SpellValuation.UseThisRoundFactor(_evaluator, _tableState, caster, buff, caster, true),
                    Is.EqualTo(1f), "the caster is mid-activation and can still shoot");
            });
        }

        // The buff has to improve an attack the unit can actually make: Furious (extra hits when CHARGING)
        // does nothing for riflemen who can only shoot, and everything for the brawlers once a charge is on.
        [Test]
        public void OneShotAttackBuff_MustMatchTheAttackTheUnitCanMake()
        {
            UseRuleAwareEvaluator();
            var caster = MakeUnit(_us, 1, Rifle(), 4f, 4f);
            var shooters = MakeUnit(_us, 3, Rifle(), 22f, 30f);   // 12" out: shots only, no charge
            var brawlers = MakeUnit(_us, 4, Blade(), 26f, 24f);   // 8" out: a charge is on
            // Big enough that neither attack already wipes it out - a buff on overkill adds nothing.
            MakeUnit(_them, 20, Blade(), 34f, 24f);
            RuntimeSpell chargeBuff = BuffSpell("Battle Rage", threshold: 1, rule: "Furious", maxTargets: 2);
            BuildArmies(chargeBuff);

            Assert.Multiple(() =>
            {
                Assert.That(SpellValuation.UseThisRoundFactor(_evaluator, _tableState, caster, chargeBuff, shooters, true),
                    Is.EqualTo(TacticianWeights.CastNoUseThisRoundFraction), "a charge buff on a unit that will only shoot");
                Assert.That(SpellValuation.UseThisRoundFactor(_evaluator, _tableState, caster, chargeBuff, brawlers, true),
                    Is.EqualTo(1f), "the same buff on a unit with a charge in reach");
            });
        }

        // Only a buff the bearer uses BY ATTACKING is tied to having an attack: a defensive grant (Stealth -
        // the bearer is the one shot at) keeps the flat value wherever the unit stands.
        [Test]
        public void OneShotDefensiveBuff_KeepsTheFlatValue()
        {
            UseRuleAwareEvaluator();
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            var brawlers = MakeUnit(_us, 10, Blade(), 12f, 24f);
            MakeUnit(_them, 5, Blade(), 34f, 24f);
            RuntimeSpell ward = BuffSpell("Shroud", threshold: 1, rule: "Stealth", maxTargets: 1);
            BuildArmies(ward);

            Assert.That(SpellValuation.UseThisRoundFactor(_evaluator, _tableState, caster, ward, brawlers, true),
                Is.EqualTo(1f));
        }

        [Test]
        public void Mark_IsWorthLittle_OnATargetNoFriendlyCanAttackThisRound()
        {
            UseRuleAwareEvaluator();
            var caster = MakeUnit(_us, 1, Blade(), 20f, 24f);           // no gun, and 15" short of a charge
            MakeUnit(_us, 5, Rifle(), 4f, 60f);                          // the army's guns: far out of reach
            var inReachOfNobody = MakeUnit(_them, 10, Blade(), 36f, 24f);
            RuntimeSpell mark = MarkSpell("Hex", threshold: 1, rule: "Furious");
            BuildArmies(mark);
            _planner.BeginActivation(caster);

            Assert.That(SpellValuation.UseThisRoundFactor(_evaluator, _tableState, caster, mark, inReachOfNobody, false),
                Is.EqualTo(TacticianWeights.CastNoUseThisRoundFraction));
            Assert.That(_planner.ChooseAction(CastableActions), Is.Not.EqualTo(ChooseActionStage.CAST_CHOICE_NAME),
                "nothing worth casting: the token is held, not burned on a mark nobody can claim");
        }

        // The mark is claimed by the FIRST friendly attack, so it is worth what that attack is worth: a
        // single rifle plinking a ten-model unit earns a sliver, a firing line earns the lot.
        [Test]
        public void Mark_ScalesWithTheBestAttackThatCanStillBeMadeIntoIt()
        {
            UseRuleAwareEvaluator();
            var caster = MakeUnit(_us, 1, Blade(), 4f, 4f);
            var lonePlinker = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            var plinked = MakeUnit(_them, 10, Blade(), 36f, 24f);
            var firingLine = MakeUnit(_us, 10, Rifle(), 20f, 60f);
            var raked = MakeUnit(_them, 2, Blade(), 36f, 60f);
            RuntimeSpell mark = MarkSpell("Hex", threshold: 1, rule: "Furious");
            BuildArmies(mark);

            float weak = SpellValuation.UseThisRoundFactor(_evaluator, _tableState, caster, mark, plinked, false);
            float strong = SpellValuation.UseThisRoundFactor(_evaluator, _tableState, caster, mark, raked, false);

            Assert.Multiple(() =>
            {
                Assert.That(weak, Is.GreaterThan(TacticianWeights.CastNoUseThisRoundFraction).And.LessThan(0.5f),
                    $"one rifle into ten models ({lonePlinker.GetValue().Name}): a real but small share");
                Assert.That(strong, Is.EqualTo(1f),
                    $"ten rifles into two models ({firingLine.GetValue().Name}): the whole flat value");
            });
        }

        // Same pricing, no activation left to claim it: a shooter that already activated cannot exploit a mark.
        [Test]
        public void Mark_IgnoresFriendliesThatAlreadyActivated()
        {
            UseRuleAwareEvaluator();
            var caster = MakeUnit(_us, 1, Blade(), 4f, 4f);
            var firingLine = MakeUnit(_us, 10, Rifle(), 20f, 24f);
            var target = MakeUnit(_them, 2, Blade(), 36f, 24f);
            RuntimeSpell mark = MarkSpell("Hex", threshold: 1, rule: "Furious");
            BuildArmies(mark);
            firingLine.GetValue().Tokens.AddToken(new Token(
                TokenType.ActivatedThisRound, 1, new TokenClearTrigger.RoundEnd()));

            Assert.That(SpellValuation.UseThisRoundFactor(_evaluator, _tableState, caster, mark, target, false),
                Is.EqualTo(TacticianWeights.CastNoUseThisRoundFraction));
        }

        [TestCase(60f, false, TestName = "ChooseAction_HoldsTokens_WhenTheOnlyBuffTargetCannotAttackThisRound")]
        [TestCase(34f, true, TestName = "ChooseAction_CastsTheBuff_WhenItsTargetCanAttackThisRound")]
        public void ChooseAction_CastsAOneShotBuff_OnlyWhenItWillBeUsed(float enemyX, bool expectCast)
        {
            UseRuleAwareEvaluator();
            // Ten models, so the flat value of buffing the unit clearly pays for one token when it counts.
            var caster = MakeUnit(_us, 10, Rifle(), 20f, 24f);
            GiveTokens(caster, 3);
            MakeUnit(_them, 5, Blade(), enemyX, 24f);
            BuildArmies(BuffSpell("War Cry", threshold: 1, rule: "Relentless", maxTargets: 1));
            _planner.BeginActivation(caster);

            Assert.That(_planner.ChooseAction(CastableActions) == ChooseActionStage.CAST_CHOICE_NAME,
                Is.EqualTo(expectCast));
        }

        // --- #500: a one-shot attack buff / debuff is worth the damage it adds / prevents ------------------
        // Eight recorded 2k High Elf games: 69 buffs / debuffs cast, 7 damage spells. The flat placeholder
        // priced "next time, a little better" on a big unit at 20% of that unit, which no damage spell in
        // the list could match - so 495 points of casters handed out range bonuses.

        [Test]
        public void OneShotAttackBuff_IsPricedByTheDamageItAdds_NotByTheSizeOfItsBearer()
        {
            UseRuleAwareEvaluator();
            var caster = MakeUnit(_us, 1, Blade(), 4f, 4f);
            var firingLine = MakeUnit(_us, 10, Rifle(), 22f, 30f);
            MakeUnit(_them, 20, Blade(), 34f, 24f); // in rifle reach, far too big to be overkilled
            RuntimeSpell buff = BuffSpell("War Cry", threshold: 1, rule: "Relentless", maxTargets: 1);
            BuildArmies(buff);

            float flat = SpellValuation.TargetValue(_evaluator, caster, buff, firingLine, true);
            float priced = SpellValuation.TargetValue(_evaluator, caster, buff, firingLine, true, _tableState);
            Assert.That(SpellValuation.TryMeasureOneShotAttackEffect(_evaluator, _tableState, caster, buff,
                firingLine, true, out float measured), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(measured, Is.GreaterThan(0f), "Relentless adds hits to this volley");
                Assert.That(priced, Is.EqualTo(measured).Within(1e-5f), "the cast is worth what it adds");
                Assert.That(priced, Is.LessThan(flat), "and that is less than a fifth of a ten-model unit");
            });
        }

        [Test]
        public void ChooseSpell_PrefersTheDamageSpell_OverAOneShotBuffOnABigUnit()
        {
            UseRuleAwareEvaluator();
            var caster = MakeUnit(_us, 10, Rifle(), 20f, 24f); // a big unit: the flat buff price was its strength
            GiveTokens(caster, 3);
            var enemy = MakeUnit(_them, 20, Blade(), 34f, 24f);
            RuntimeSpell buff = BuffSpell("War Cry", threshold: 2, rule: "Relentless", maxTargets: 1);
            RuntimeSpell zap = DamageSpell("Zap", threshold: 2, hits: 3);
            BuildArmies(buff, zap);
            _planner.BeginActivation(caster);

            float flatBuff = SpellValuation.TargetValue(_evaluator, caster, buff, caster, true);
            float damage = SpellValuation.TargetValue(_evaluator, caster, zap, enemy, false, _tableState);
            Assert.That(flatBuff, Is.GreaterThan(damage), "the old price: the buff outbid three hits");

            Assert.That(_planner.ChooseSpell(new[] { "War Cry (2)", "Zap (2)" }), Is.EqualTo("Zap (2)"));
        }

        // The same measure from the other side: a rule put on an ENEMY is worth the damage it takes off the
        // attack that enemy can still make into us - nothing when it has no attack left, or when the rule
        // does not weaken the attack at all.
        [Test]
        public void OneShotAttackDebuff_IsPricedByTheDamageItPrevents()
        {
            SpecialRuleDefinition dazed = new SpecialRuleDefinition("Dazed",
                new[]
                {
                    new HookEntry(EHookID.Shooting_OnHitRollModifier, new Condition.Always(),
                        new Effect.RollModifier(ERollKind.Hit, Delta: -1), ELifetime.ThisAttack),
                },
                Array.Empty<ActivatedAbility>());
            RuleResolver resolver = CoreRuleCatalog.CreateResolver();
            resolver.Register(dazed);
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller(), ruleResolver: resolver);

            var caster = MakeUnit(_us, 1, Blade(), 4f, 4f);
            MakeUnit(_us, 10, Blade(), 20f, 24f);                      // what the enemy guns can shoot
            var gunners = MakeUnit(_them, 10, Rifle(), 34f, 24f);       // 14" out: in rifle reach of ours
            var spent = MakeUnit(_them, 10, Rifle(), 34f, 30f);
            spent.GetValue().Tokens.AddToken(new Token(
                TokenType.ActivatedThisRound, 1, new TokenClearTrigger.RoundEnd()));
            RuntimeSpell daze = new RuntimeSpell(new SpellDefinition("Daze", 1,
                new TargetSelector(48f, 1, 1, ETargetAffinity.Foe, RequireLineOfSight: false),
                new Effect.AddRule("Dazed", ELifetime.NextTrigger)), Array.Empty<ResolvedRule>());
            RuntimeSpell goad = new RuntimeSpell(new SpellDefinition("Goad", 1,
                new TargetSelector(48f, 1, 1, ETargetAffinity.Foe, RequireLineOfSight: false),
                new Effect.AddRule("Relentless", ELifetime.NextTrigger)), Array.Empty<ResolvedRule>());
            BuildArmies(daze, goad);

            float flat = SpellValuation.TargetValue(_evaluator, caster, daze, gunners, false);
            float onGunners = SpellValuation.TargetValue(_evaluator, caster, daze, gunners, false, _tableState);
            float onSpent = SpellValuation.TargetValue(_evaluator, caster, daze, spent, false, _tableState);
            float helpingThem = SpellValuation.TargetValue(_evaluator, caster, goad, gunners, false, _tableState);
            float floor = flat * TacticianWeights.CastNoUseThisRoundFraction;

            Assert.Multiple(() =>
            {
                Assert.That(onGunners, Is.GreaterThan(floor).And.LessThan(flat),
                    "-1 to hit on ten rifles saves real wounds, but not a fifth of the gunners' worth");
                Assert.That(onSpent, Is.EqualTo(floor).Within(1e-5f), "that unit will not shoot again this round");
                Assert.That(helpingThem, Is.EqualTo(floor).Within(1e-5f), "a rule that makes their volley better");
            });
        }

        // What is NOT measured keeps the flat price: a defensive grant is not used by attacking.
        [Test]
        public void OneShotDefensiveBuff_IsNotMeasured()
        {
            UseRuleAwareEvaluator();
            var caster = MakeUnit(_us, 1, Rifle(), 20f, 24f);
            var brawlers = MakeUnit(_us, 10, Blade(), 12f, 24f);
            MakeUnit(_them, 5, Blade(), 34f, 24f);
            RuntimeSpell ward = BuffSpell("Shroud", threshold: 1, rule: "Stealth", maxTargets: 1);
            BuildArmies(ward);

            Assert.That(SpellValuation.TryMeasureOneShotAttackEffect(_evaluator, _tableState, caster, ward,
                brawlers, true, out _), Is.False);
            Assert.That(SpellValuation.TargetValue(_evaluator, caster, ward, brawlers, true, _tableState),
                Is.EqualTo(SpellValuation.TargetValue(_evaluator, caster, ward, brawlers, true)).Within(1e-5f));
        }

        // The granted rule has to be LOOKED UP to know it is used by attacking - the game's Tactician
        // evaluator carries a resolver (TacticianRuleLookup); the fixture's default one is bare.
        private void UseRuleAwareEvaluator()
        {
            _evaluator = new RuleEvaluator(new ProbabilisticDiceRoller(),
                ruleResolver: CoreRuleCatalog.CreateResolver());
            _planner = new TacticianPlanner(_tableState, _evaluator);
        }

        private static RuntimeSpell BuffSpell(string name, int threshold, string rule, int maxTargets) =>
            new RuntimeSpell(new SpellDefinition(name, threshold,
                new TargetSelector(18f, 1, maxTargets, ETargetAffinity.Friend, RequireLineOfSight: false),
                new Effect.AddRule(rule, ELifetime.NextTrigger)), Array.Empty<ResolvedRule>());

        private static RuntimeSpell MarkSpell(string name, int threshold, string rule) =>
            new RuntimeSpell(new SpellDefinition(name, threshold,
                new TargetSelector(18f, 1, 1, ETargetAffinity.Foe, RequireLineOfSight: false),
                new Effect.MarkTarget(rule)), Array.Empty<ResolvedRule>());

        private static SpecialRuleDefinition SpellConduit() => new("Spell Conduit",
            new[]
            {
                new HookEntry(EHookID.Lifecycle_OnCapabilityQuery,
                    new Condition.Not(new Condition.TokenPresent(TokenType.Shaken)),
                    new Effect.EnableSpellRelay(12f, 1), ELifetime.UntilEndOfGame),
            },
            Array.Empty<ActivatedAbility>());

        // --- fixtures ---

        private static RuntimeSpell DamageSpell(string name, int threshold, int hits, int ap = 0,
            bool lineOfSight = false) =>
            new RuntimeSpell(new SpellDefinition(name, threshold,
                new TargetSelector(18f, 1, 1, ETargetAffinity.Foe, RequireLineOfSight: lineOfSight),
                new Effect.DealHits(hits, Array.Empty<string>(), ap)), Array.Empty<ResolvedRule>());

        private static void GiveTokens(DataBinding<UnitData> unit, int count) =>
            unit.GetValue().Tokens.AddToken(new Token(
                TokenType.SpellTokens, count, new TokenClearTrigger.ManualOnly()));

        private static List<SelectionRequest<UnitData>.ValidOption> OptionsFor(
            params DataBinding<UnitData>[] units) =>
            units.Select(u => new SelectionRequest<UnitData>.ValidOption(u, u.GetValue().Name)).ToList();

        private static Weapon Rifle() => new Weapon("Rifle", 24f, 1, 0);
        private static Weapon Blade() => new Weapon("Blade", 0f, 2, 0);

        private DataBinding<UnitData> MakeUnit(PlayerID owner, int modelCount, Weapon weapon,
            float atX, float atZ)
        {
            var modelBindings = new List<DataBinding<ModelData>>(modelCount);
            for (int i = 0; i < modelCount; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon> { weapon },
                    new Position(atX + (i % 2) * 1.1f, atZ + (i / 2) * 1.1f), _store);
                modelBindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(owner, $"U{atX}", quality: 4, defense: 4, modelBindings: modelBindings);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            if (!_units.TryGetValue(owner, out List<DataBinding<UnitData>>? list))
                _units[owner] = list = new List<DataBinding<UnitData>>();
            list.Add(binding);
            return binding;
        }

        // One army per player (like a real game), OUR spells attached - created after all units so
        // SpellValuation.ArmyOf's first-match lookup always sees the right army.
        private void BuildArmies(params RuntimeSpell[] ourSpells)
        {
            foreach ((PlayerID owner, List<DataBinding<UnitData>> list) in _units)
            {
                var army = new ArmyData(owner, list);
                if (owner == _us && ourSpells.Length > 0)
                    army.SetSpells(ourSpells.ToList());
                _store.Create(army);
            }
        }
    }
}
