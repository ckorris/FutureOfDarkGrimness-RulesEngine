using System.Linq;
using FDG.Data;
using FDG.Players;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Stages;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Tests.RulesHarness;
using NUnit.Framework;

namespace FDG.Tests
{
    // #479 - the OPR 3.6.1 "as long as they haven't activated and moved during their activation this round" family through
    // the REAL stages, for every shape: Changebound's -1 to hit (DetermineHitRollStage), Guarded's +1 to Defense
    // (RollToHitStage -> DetermineSaveRollsNeededStage, and the spell pipeline), Knightborn's 6+ ignore (AssignWoundsStage,
    // histogram mode), Hive Bond's +1 Morale (ResolveRangedMoraleStage / RollForMoraleStage / a rule-driven test), Darkborn's
    // range and charge debuff (RangeRuleQueries / MovementRuleQueries), Versatile Defense's two picks; plus each Enhanced
    // complement, which applies either way and never stacks with its base.
    //
    // Each defender is prepared in one of four states before it is attacked:
    //  - Unmoved;
    //  - Advanced - its own Advance through the REAL MovementStage (stamps MovedThisRound);
    //  - ForcedByEnemy - moved 3" by an enemy's Mind Control through the real MoraleTestThen path (does not stamp);
    //  - FreeMove - only its own Wolfborn-shaped activation-start move through the real ActivationStartStage (stamps:
    //    Chris's D4 amendment, "free extra moves also count as moving").
    // Pile-in / consolidation never stamp (MovedThisRound361StampTests), so a piled-in unit is in the Unmoved state.
    // The defender is placed for the attack AFTER it is prepared, so the geometry is identical in every state.
    [TestFixture]
    public class NotMoved361RuleIntegrationTests
    {
        public enum EState { Unmoved, Advanced, ForcedByEnemy, FreeMove }

        private const float BaseRadius = 0.5f;

        private GameDataStore _store = null!;
        private WoundTestContext _ctx = null!;
        private PlayerID _attackerPlayer;
        private PlayerID _defenderPlayer;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _ctx = new WoundTestContext(_store, new CapturingWoundRequester(), new ProbabilisticDiceRoller());
            _attackerPlayer = new PlayerID(System.Guid.NewGuid());
            _defenderPlayer = new PlayerID(System.Guid.NewGuid());
        }

        private static bool LosesIt(EState state) => state is EState.Advanced or EState.FreeMove;

        // --- Changebound (and Machine-Fog / Screened / Empyrean Spirit): -1 to hit when shot or charged -----------

        [TestCase(EState.Unmoved, 5)]
        [TestCase(EState.Advanced, 4)]
        [TestCase(EState.ForcedByEnemy, 5)]
        [TestCase(EState.FreeMove, 4)]
        public async Task Changebound_Shot_MinusOneToHit_OnlyWhileUnmoved(EState state, int expected)
        {
            DataBinding<UnitData> daemons = await Prepared(state, models: 3, NotMoved361Definitions.MinusHit());

            Assert.That(await HitNeeded(daemons, distance: 4f), Is.EqualTo(expected),
                "Quality 4; no distance gate any more - a shot from 4\" counts");
        }

        [TestCase(7f)]
        [TestCase(2f)]
        // #479 follow-up: a charge from base contact (a 0" activation-start gap) is still a charge.
        [TestCase(0f)]
        public async Task Changebound_Charged_MinusOneToHit_AtAnyChargeDistance(float origin)
        {
            DataBinding<UnitData> daemons = await Prepared(EState.Unmoved, models: 3, NotMoved361Definitions.MinusHit());

            Assert.That(await HitNeeded(daemons, 0.5f, charging: true, origin: origin), Is.EqualTo(5));
        }

        [Test]
        public async Task Changebound_StruckBack_GetsNothing_ItIsNeitherShotNorCharged()
        {
            DataBinding<UnitData> daemons = await Prepared(EState.Unmoved, models: 3, NotMoved361Definitions.MinusHit());

            Assert.That(await HitNeeded(daemons, 0.5f, melee: true), Is.EqualTo(4),
                "\"enemy units shooting/charging them\" (D2) - a strike-back is neither");
        }

        [Test]
        public async Task Changebound_OnAMinority_DoesNothing()
        {
            DataBinding<UnitData> daemons = await Prepared(EState.Unmoved, models: 3);
            Carrier(daemons).AttachRuleDefinition(new ResolvedRule("Changebound", NotMoved361Definitions.MinusHit()));

            Assert.That(await HitNeeded(daemons, 4f), Is.EqualTo(4), "1 of 3 models: most-models gate");
        }

        [TestCase(EState.Unmoved, false, 5)]
        [TestCase(EState.Advanced, false, 5)]
        [TestCase(EState.Unmoved, true, 5)]
        [TestCase(EState.Advanced, true, 5)]
        public async Task EnhancedChangebound_WithChangebound_MinusOneAlways_AndOnlyOnce(EState state, bool strikeBack,
            int expected)
        {
            DataBinding<UnitData> daemons = await Prepared(state, models: 3, NotMoved361Definitions.MinusHit(),
                NotMoved361Definitions.EnhancedMinusHit());

            Assert.That(await HitNeeded(daemons, strikeBack ? 0.5f : 4f, melee: strikeBack), Is.EqualTo(expected),
                "\"enemies attacking them always get -1\": every attack, moved or not, never -2");
        }

        [Test]
        public async Task EnhancedChangebound_WithoutChangebound_IsInert()
        {
            DataBinding<UnitData> daemons = await Prepared(EState.Advanced, models: 3,
                NotMoved361Definitions.EnhancedMinusHit());

            Assert.That(await HitNeeded(daemons, 4f), Is.EqualTo(4));
        }

        // --- Guarded (and Sturdy): +1 to Defense rolls - every Defense roll while unmoved ---------------------------

        [TestCase(EState.Unmoved, 3)]
        [TestCase(EState.Advanced, 4)]
        [TestCase(EState.ForcedByEnemy, 3)]
        [TestCase(EState.FreeMove, 4)]
        public async Task Guarded_PlusOneDefense_OnlyWhileUnmoved(EState state, int expected)
        {
            DataBinding<UnitData> guards = await Prepared(state, models: 1, NotMoved361Definitions.PlusDefense());

            Assert.That(await SaveNeeded(guards, distance: 4f), Is.EqualTo(expected), "Defense 4");
        }

        [TestCase(false, TestName = "Guarded_InMelee_Charged_PlusOne")]
        [TestCase(true, TestName = "Guarded_InMelee_NotACharge_PlusOneToo")]
        public async Task Guarded_InMelee_PlusOne(bool strikeBack)
        {
            // No shot/charged qualifier in 3.6.1 (D3): any melee attack on an unmoved Guarded unit.
            DataBinding<UnitData> guards = await Prepared(EState.Unmoved, models: 1, NotMoved361Definitions.PlusDefense());

            Assert.That(await SaveNeeded(guards, 0.5f, charging: !strikeBack, origin: strikeBack ? 0f : 4f,
                isMelee: true), Is.EqualTo(3));
        }

        [TestCase(EState.Unmoved, 1)]
        [TestCase(EState.Advanced, 0)]
        public async Task Guarded_AgainstASpell_PlusOneWhileUnmoved(EState state, int expected)
        {
            DataBinding<UnitData> guards = await Prepared(state, models: 1, NotMoved361Definitions.PlusDefense());
            DataBinding<UnitData> caster = MakeUnit(_attackerPlayer, "Caster", 1, z: 0f);
            Place(guards, 10f);

            SyntheticHitResolution.Result spell = SyntheticHitResolution.Resolve(_ctx, caster.GetValue(),
                guards.GetValue(), baseHits: 1, new Weapon("Spell", 0f, 1, 0), isSpell: true);

            Assert.That(spell.SaveModifier, Is.EqualTo(expected), "a spell's hits are Defense rolls too (D3)");
        }

        [Test]
        public async Task Guarded_OnAMinority_DoesNothing()
        {
            DataBinding<UnitData> guards = await Prepared(EState.Unmoved, models: 3);
            Carrier(guards).AttachRuleDefinition(new ResolvedRule("Guarded", NotMoved361Definitions.PlusDefense()));

            Assert.That(await SaveNeeded(guards, 4f), Is.EqualTo(4));
        }

        [TestCase(EState.Unmoved)]
        [TestCase(EState.Advanced)]
        [TestCase(EState.FreeMove)]
        public async Task EnhancedGuarded_WithGuarded_PlusOneAlways_AndOnlyOnce(EState state)
        {
            DataBinding<UnitData> guards = await Prepared(state, models: 1, NotMoved361Definitions.PlusDefense(),
                NotMoved361Definitions.EnhancedPlusDefense());

            Assert.That(await SaveNeeded(guards, 4f), Is.EqualTo(3), "always 3+, never 2+");
        }

        // --- Knightborn (and Warding / Angelic Blessing): spells on 2+, other wounds on 6+ while unmoved ------------

        [TestCase(EState.Unmoved, 5f / 6f)]
        [TestCase(EState.Advanced, 1f)]
        [TestCase(EState.ForcedByEnemy, 5f / 6f)]
        [TestCase(EState.FreeMove, 1f)]
        public async Task Knightborn_ShootingWound_IgnoredOnSixPlus_OnlyWhileUnmoved(EState state, float expected)
        {
            DataBinding<UnitData> knights = await Prepared(state, models: 1, NotMoved361Definitions.Ward());

            Assert.That(await WoundsFromOneFailedSave(knights, distance: 4f), Is.EqualTo(expected).Within(0.0001f));
        }

        [TestCase(EState.Unmoved)]
        [TestCase(EState.Advanced)]
        public async Task Knightborn_SpellWound_IgnoredOnTwoPlus_MovedOrNot(EState state)
        {
            DataBinding<UnitData> knights = await Prepared(state, models: 1, NotMoved361Definitions.Ward());

            Assert.That(await WoundsFromOneFailedSave(knights, 4f, isSpell: true), Is.EqualTo(1f / 6f).Within(0.0001f),
                "the spell arm is not move-gated - and the 6+ arm does not join it (isNotSpell)");
        }

        [Test]
        public async Task Knightborn_AStrikeBackWound_IsIgnoredToo_WhileUnmoved()
        {
            // "If the wound was not from a spell, and the models haven't activated and moved": any non-spell wound.
            DataBinding<UnitData> knights = await Prepared(EState.Unmoved, models: 1, NotMoved361Definitions.Ward());

            Assert.That(await WoundsFromOneFailedSave(knights, 0.5f, melee: true, charging: false),
                Is.EqualTo(5f / 6f).Within(0.0001f));
        }

        [TestCase(EState.Unmoved, false, 5f / 6f)]
        [TestCase(EState.Advanced, false, 5f / 6f)]
        [TestCase(EState.Unmoved, true, 5f / 6f)]
        [TestCase(EState.Advanced, true, 1f)]
        public async Task EnhancedKnightborn_ShootingAndChargingWounds_Always_StrikeBacksOnlyUnmoved(EState state,
            bool strikeBack, float expected)
        {
            // "always ignore shooting/charging wounds on rolls of 6+ (instead of only as long as they haven't ... moved)":
            // a moved unit keeps the 6+ against shots and charges; a strike-back's wound is left to the unmoved base.
            DataBinding<UnitData> knights = await Prepared(state, models: 1, NotMoved361Definitions.Ward(),
                NotMoved361Definitions.EnhancedWard());

            float wounds = strikeBack
                ? await WoundsFromOneFailedSave(knights, 0.5f, melee: true, charging: false)
                : await WoundsFromOneFailedSave(knights, 4f);
            Assert.That(wounds, Is.EqualTo(expected).Within(0.0001f));
        }

        [Test]
        public async Task EnhancedKnightborn_Charged_AfterMoving_StillIgnoresOnSixPlus()
        {
            DataBinding<UnitData> knights = await Prepared(EState.Advanced, models: 1, NotMoved361Definitions.Ward(),
                NotMoved361Definitions.EnhancedWard());

            Assert.That(await WoundsFromOneFailedSave(knights, 0.5f, melee: true, charging: true, origin: 3f),
                Is.EqualTo(5f / 6f).Within(0.0001f));
        }

        // --- #479 follow-up: "shooting/charging" is a fact of the attack, not "launched from over 0 inches" ----------
        // The 3.6.1 data used to spell it attackedFromOver {0, 0}: a charge whose activation-start gap was 0" (the charger
        // already in base contact; also a defender missing from the snapshot) then read as no charge at all. These drive
        // the REAL charge path - UnitActionContext's snapshot -> CombatActionContext -> the stage - from base contact.

        [TestCase(EState.Unmoved, 5)]
        [TestCase(EState.Advanced, 4)]
        public async Task Changebound_ChargedFromBaseContact_ThroughTheRealChargePath(EState state, int expected)
        {
            DataBinding<UnitData> daemons = await Prepared(state, models: 3, NotMoved361Definitions.MinusHit());
            ICombatMetadata swing = ChargeFromBaseContact(daemons);

            var stage = new DetermineHitRollStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            await stage.Enter(swing);
            Assert.That(swing.QueryForResult(out DetermineHitRollResults result), Is.True);

            Assert.That(result.HitRollNeeded, Is.EqualTo(expected),
                "\"enemy units shooting/charging them get -1\": a charge from 0\" is a charge (unmoved only)");
        }

        [TestCase(EState.Unmoved)]
        [TestCase(EState.Advanced)]
        public async Task EnhancedChangebound_ChargedFromBaseContact_MinusOneOnce(EState state)
        {
            DataBinding<UnitData> daemons = await Prepared(state, models: 3, NotMoved361Definitions.MinusHit(),
                NotMoved361Definitions.EnhancedMinusHit());
            ICombatMetadata swing = ChargeFromBaseContact(daemons);

            var stage = new DetermineHitRollStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            await stage.Enter(swing);
            Assert.That(swing.QueryForResult(out DetermineHitRollResults result), Is.True);

            Assert.That(result.HitRollNeeded, Is.EqualTo(5), "the base arm unmoved, the Enhanced arm moved - never both");
        }

        [TestCase(EState.Unmoved)]
        [TestCase(EState.Advanced)]
        public async Task KnightbornWithEnhanced_ChargedFromBaseContact_IgnoresOnSixPlus_MovedOrNot(EState state)
        {
            // The case the {0, 0} spelling broke: moved (so the base's 6+ is off) and charged from 0" - the Enhanced arm
            // ("always ignore shooting/charging wounds on 6+") used to read the charge as neither shot nor charge.
            DataBinding<UnitData> knights = await Prepared(state, models: 1, NotMoved361Definitions.Ward(),
                NotMoved361Definitions.EnhancedWard());
            ICombatMetadata swing = ChargeFromBaseContact(knights);
            swing.AddResult(new RollToSaveResults(new List<SuccessfulSaveInfo>(), new List<FailedSaveInfo>
            {
                new FailedSaveInfo(TestDice.Faces(2), new PendingSaveRolls(TestDice.Faces(2), 4)),
            }));

            var stage = new AssignWoundsStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            await stage.Enter(swing);
            Assert.That(swing.QueryForResult(out AssignWoundsResults result), Is.True);

            Assert.That(result.TotalWoundsToAssign, Is.EqualTo(5f / 6f).Within(0.0001f),
                "one of the two arms ignores the wound on a 6+, exactly once");
        }

        // A one-model charger standing in base contact with the defender when its activation begins (the snapshot reads
        // 0"), charging it through the real CombatActionContext. Returns the charger's swing.
        private ICombatMetadata ChargeFromBaseContact(DataBinding<UnitData> defender)
        {
            DataBinding<UnitData> charger = MakeUnit(_attackerPlayer, "Charger", 1, z: 0f);
            _store.Create(new ArmyData(_attackerPlayer, new List<DataBinding<UnitData>> { charger }));
            Place(defender, 0f);

            var unitContext = new UnitActionContext(_ctx, charger);
            unitContext.Reset(charger);
            var combat = new CombatActionContext(_ctx, charger, isMelee: true, attackerMoved: true, isCharging: true,
                activationContext: unitContext);
            combat.SetDefender(defender);
            combat.SetAttackWeapon(charger.GetValue().GetMeleeWeapons().Single(), out _);
            ICombatMetadata swing = combat.ConsumeAttackIntoContext(_ctx);

            Assert.That(swing.IsCharging, Is.True, "precondition: the charger's swing");
            Assert.That(swing.ChargeOriginDistanceInches, Is.EqualTo(0f).Within(0.001f),
                "precondition: a 0\" activation-start gap");
            return swing;
        }

        // --- Hive Bond (and Hold the Line / Valiant): +1 to every Morale Test while unmoved -------------------------
        // Quality 4 and every die shows 3: the test fails at 4+ and passes only with the +1.

        [TestCase(EState.Unmoved, true)]
        [TestCase(EState.Advanced, false)]
        [TestCase(EState.ForcedByEnemy, true)]
        [TestCase(EState.FreeMove, false)]
        public async Task HiveBond_ShootingMorale_PlusOne_OnlyWhileUnmoved(EState state, bool expectedPass)
        {
            DataBinding<UnitData> swarm = await Prepared(state, models: 4, NotMoved361Definitions.Morale());

            Assert.That(await PassesShootingMorale(swarm, distance: 4f), Is.EqualTo(expectedPass),
                "shot from 4\": no distance gate any more");
        }

        [TestCase(EState.Unmoved, true)]
        [TestCase(EState.Advanced, false)]
        public async Task HiveBond_ARuleDrivenMoraleTest_GetsItToo(EState state, bool expectedPass)
        {
            // Mind Control's "must take a Morale Test": the 3.6.0 rule read no attack here; 3.6.1 has no qualifier (D4).
            DataBinding<UnitData> swarm = await Prepared(state, models: 1, NotMoved361Definitions.Morale());

            Assert.That(await PassesRuleDrivenMorale(swarm), Is.EqualTo(expectedPass));
        }

        [Test]
        public async Task HiveBond_OnAMinority_DoesNothing()
        {
            DataBinding<UnitData> swarm = await Prepared(EState.Unmoved, models: 4);
            Carrier(swarm).AttachRuleDefinition(new ResolvedRule("Hive Bond", NotMoved361Definitions.Morale()));

            Assert.That(await PassesShootingMorale(swarm, 4f), Is.False);
        }

        [TestCase(EState.Unmoved, 3, true)]
        [TestCase(EState.Advanced, 3, true)]
        [TestCase(EState.Unmoved, 2, false)]
        [TestCase(EState.Advanced, 2, false)]
        public async Task EnhancedHiveBond_WithHiveBond_PlusOneAlways_AndOnlyOnce(EState state, int die, bool expectedPass)
        {
            // A 2 would pass only at +2: never.
            DataBinding<UnitData> swarm = await Prepared(state, models: 4, NotMoved361Definitions.Morale(),
                NotMoved361Definitions.EnhancedMorale());

            Assert.That(await PassesShootingMorale(swarm, 4f, die), Is.EqualTo(expectedPass));
        }

        // --- Darkborn (and Shadowborn / Shrouded / Wild Veil): -4"/-2" range to a min. of 6" while unmoved ---------

        [TestCase(EState.Unmoved, 20f, 10f)]
        [TestCase(EState.Advanced, 24f, 12f)]
        [TestCase(EState.ForcedByEnemy, 20f, 10f)]
        [TestCase(EState.FreeMove, 24f, 12f)]
        public async Task Darkborn_ShrinksRangeAndChargeReach_OnlyWhileUnmoved(EState state, float range, float charge)
        {
            DataBinding<UnitData> dark = await Prepared(state, models: 1, NotMoved361Definitions.Shroud());
            (float shot, float reach) = RangeAndReachAgainst(dark);

            Assert.That(shot, Is.EqualTo(range), "a 24\" rifle");
            Assert.That(reach, Is.EqualTo(charge), "a 12\" charge");
        }

        [TestCase(EState.Unmoved)]
        [TestCase(EState.Advanced)]
        public async Task EnhancedDarkborn_WithDarkborn_AlwaysMinusFour_NeverMinusEight(EState state)
        {
            // 3.6.1 changed the effect: "always get -4"/-2" (instead of only as long as they haven't moved)" - the
            // 3.6.0 "-8"/-4"" (a second stacked delta) can no longer occur.
            DataBinding<UnitData> dark = await Prepared(state, models: 1, NotMoved361Definitions.Shroud(),
                NotMoved361Definitions.EnhancedShroud());
            (float shot, float reach) = RangeAndReachAgainst(dark);

            Assert.That(shot, Is.EqualTo(20f), "never 16\"");
            Assert.That(reach, Is.EqualTo(10f), "never 8\"");
        }

        [Test]
        public async Task Darkborn_OnAMinority_DoesNothing()
        {
            DataBinding<UnitData> dark = await Prepared(EState.Unmoved, models: 3);
            Carrier(dark).AttachRuleDefinition(new ResolvedRule("Darkborn", NotMoved361Definitions.Shroud()));

            Assert.That(RangeAndReachAgainst(dark), Is.EqualTo((24f, 12f)));
        }

        [TestCase(EState.Unmoved, 20f, 10f)]
        [TestCase(EState.Advanced, 24f, 12f)]
        [TestCase(EState.FreeMove, 24f, 12f)]
        public async Task CatalogShrouding_RangedAndMelee_OnlyWhileUnmoved(EState state, float range, float charge)
        {
            // The catalog's Ranged Shrouding (shooting -4") and Melee Shrouding (charging -2"), live now (no re-bake).
            DataBinding<UnitData> ranged = await Prepared(state, models: 1, CoreRuleCatalog.RangedShrouding);
            DataBinding<UnitData> melee = await PreparedAt(40f, state, models: 1, CoreRuleCatalog.MeleeShrouding);

            Assert.That(RangeAndReachAgainst(ranged), Is.EqualTo((range, 12f)));
            Assert.That(RangeAndReachAgainst(melee), Is.EqualTo((24f, charge)));
        }

        // --- Versatile Defense: either pick, only while unmoved ("is attacked" - every attack) ------------------------

        [TestCase(EState.Unmoved, 3)]
        [TestCase(EState.Advanced, 4)]
        [TestCase(EState.FreeMove, 4)]
        public async Task VersatileDefense_TheGuardPick_PlusOneDefense_OnlyWhileUnmoved(EState state, int expected)
        {
            DataBinding<UnitData> unit = await Prepared(state, models: 1, NotMoved361Definitions.VersatileGuard());

            Assert.That(await SaveNeeded(unit, 4f), Is.EqualTo(expected));
        }

        [TestCase(EState.Unmoved, false, 5)]
        [TestCase(EState.Unmoved, true, 5)]
        [TestCase(EState.Advanced, false, 4)]
        [TestCase(EState.FreeMove, false, 4)]
        public async Task VersatileDefense_TheEvasionPick_MinusOneToHit_OnlyWhileUnmoved(EState state, bool strikeBack,
            int expected)
        {
            DataBinding<UnitData> unit = await Prepared(state, models: 1, NotMoved361Definitions.VersatileEvasion());

            Assert.That(await HitNeeded(unit, strikeBack ? 0.5f : 4f, melee: strikeBack), Is.EqualTo(expected));
        }

        // --- preparing the defender ---------------------------------------------------------------------------

        private Task<DataBinding<UnitData>> Prepared(EState state, int models, params SpecialRuleDefinition[] rules) =>
            PreparedAt(30f, state, models, rules);

        // z: a second defender in the same test starts on its own row, so neither one's move is blocked by the other.
        private async Task<DataBinding<UnitData>> PreparedAt(float z, EState state, int models,
            params SpecialRuleDefinition[] rules)
        {
            DataBinding<UnitData> unit = MakeUnit(_defenderPlayer, "Defenders", models, z, rules);
            // The triggered-move seam resolves the unit's binding through its army.
            _store.Create(new ArmyData(_defenderPlayer, new List<DataBinding<UnitData>> { unit }));
            switch (state)
            {
                case EState.Advanced:
                {
                    var ctx = new TriggeredMoveTestContext(_store, new ResolvingMoveRequester(3f), new FixedDiceRoller(4));
                    var movement = new MovementStage(ctx, new NoOpLayer<IUnitActionContext>());
                    movement.BackToChooseAction.Bind("backToChooseAction");
                    movement.OnFinishedMovement.Bind("finishedMovement");
                    await movement.Enter(new UnitActionContext(ctx, unit));
                    break;
                }
                case EState.ForcedByEnemy:
                {
                    // A die fixed to 1 fails the Quality 4 test; the enemy then moves the unit 3".
                    var ctx = new TriggeredMoveTestContext(_store, new ResolvingMoveRequester(3f), new FixedDiceRoller(1));
                    DataBinding<UnitData> caster = MakeUnit(_attackerPlayer, "Mind Controller", 1, z: 0f);
                    await OperationExecutor.Execute(new List<RuleOperation>
                    {
                        new RuleOperation.InvokeMoraleTestThen(caster.GetValue(), unit.GetValue(),
                            new Effect.TriggeredMove(6f, IsOptional: false, "Mind Control")),
                    }, new GameOperationServices(ctx));
                    break;
                }
                case EState.FreeMove:
                {
                    unit.GetValue().AttachRuleDefinition(new ResolvedRule("Wolfborn", WolfbornShape()));
                    var ctx = new TriggeredMoveTestContext(_store, new ResolvingMoveRequester(1f), new FixedDiceRoller(2));
                    var activation = new UnitActionContext(ctx, unit);
                    activation.Reset(unit);
                    var stage = new ActivationStartStage(ctx, new NoOpLayer<IUnitActionContext>());
                    stage.OnFinished.Bind("done");
                    await stage.Enter(activation);
                    break;
                }
            }

            Assert.That(unit.GetValue().Tokens.HasToken(TokenType.MovedThisRound), Is.EqualTo(LosesIt(state)),
                $"precondition: {state} {(LosesIt(state) ? "stamps" : "does not stamp")} MovedThisRound");
            if (state != EState.Unmoved)
            {
                Assert.That(unit.GetValue().Models[0].Position.x, Is.Not.EqualTo(0f).Within(0.001f),
                    "precondition: the unit really moved");
            }
            return unit;
        }

        // Wolfborn 3.6: "When this unit is activated, you may move all models with this rule in it by up to D3"."
        private static SpecialRuleDefinition WolfbornShape() => new("Wolfborn",
            new[]
            {
                new HookEntry(EHookID.Activation_OnActivationStart, new Condition.Always(),
                    new Effect.RepositionAtActivation(new DiceExpression.D3(), 0, Move: true), ELifetime.ThisActivation),
            },
            System.Array.Empty<ActivatedAbility>());

        // --- the attacks ------------------------------------------------------------------------------------------

        private async Task<int> HitNeeded(DataBinding<UnitData> defender, float distance, bool charging = false,
            float origin = 0f, bool melee = false)
        {
            DataBinding<UnitData> attacker = MakeUnit(_attackerPlayer, "Attacker", 1, z: 0f);
            Place(defender, distance);
            bool isMelee = melee || charging;

            var stage = new DetermineHitRollStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            var metadata = new CombatMetadata(_ctx, attacker, defender,
                new Weapon("Gun", isMelee ? 0f : 24f, 1, 0), weaponCount: 1, attackerMoved: false,
                isMelee: isMelee, isCharging: charging, chargeOriginDistanceInches: origin);
            await stage.Enter(metadata);

            Assert.That(metadata.QueryForResult(out DetermineHitRollResults result), Is.True);
            return result.HitRollNeeded;
        }

        private async Task<int> SaveNeeded(DataBinding<UnitData> defender, float distance, bool charging = false,
            float origin = 0f, bool isMelee = false)
        {
            DataBinding<UnitData> attacker = MakeUnit(_attackerPlayer, "Attacker", 1, z: 0f);
            Place(defender, distance);
            bool melee = isMelee || charging;
            var weapon = new Weapon("Gun", melee ? 0f : 24f, 1, 0);

            var hitStage = new RollToHitStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            hitStage.NextStage.Bind("done");
            var hitMetadata = new CombatMetadata(_ctx, attacker, defender, weapon, weaponCount: 1,
                attackerMoved: false, isMelee: melee, isCharging: charging, chargeOriginDistanceInches: origin);
            hitMetadata.AddResult(new DetermineHitRollResults(4, 1));
            await hitStage.Enter(hitMetadata);
            Assert.That(hitMetadata.QueryForResult(out RollToHitResults hits), Is.True);

            var saveStage = new DetermineSaveRollsNeededStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            saveStage.NextStage.Bind("done");
            var metadata = new CombatMetadata(_ctx, attacker, defender, weapon, weaponCount: 1);
            metadata.AddResult(hits);
            metadata.AddResult(new CoverCheckResults(0));
            await saveStage.Enter(metadata);

            Assert.That(metadata.QueryForResult(out DetermineSaveRollNeededResults result), Is.True);
            return result.PendingSaveRollsList.Max(p => p.SaveNeeded);
        }

        private async Task<float> WoundsFromOneFailedSave(DataBinding<UnitData> defender, float distance,
            bool melee = false, bool? charging = null, float origin = 0f, bool isSpell = false)
        {
            DataBinding<UnitData> attacker = MakeUnit(_attackerPlayer, "Attacker", 1, z: 0f);
            Place(defender, distance);

            var stage = new AssignWoundsStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            var metadata = new CombatMetadata(_ctx, attacker, defender, new Weapon("Gun", 24f, 1, 0), weaponCount: 1,
                attackerMoved: false, isMelee: melee, isCharging: charging ?? melee, isSpell: isSpell,
                chargeOriginDistanceInches: origin);
            var failed = new List<FailedSaveInfo>
            {
                new FailedSaveInfo(TestDice.Faces(2), new PendingSaveRolls(TestDice.Faces(2), 4)),
            };
            metadata.AddResult(new RollToSaveResults(new List<SuccessfulSaveInfo>(), failed));
            await stage.Enter(metadata);

            Assert.That(metadata.QueryForResult(out AssignWoundsResults result), Is.True);
            return result.TotalWoundsToAssign;
        }

        // The wound-driven test after a volley leaves the unit at half strength (the RangeConditionalMorale harness).
        private async Task<bool> PassesShootingMorale(DataBinding<UnitData> swarm, float distance, int die = 3)
        {
            var ctx = new TestGameContext(_store, new FixedDiceRoller(die));
            DataBinding<UnitData> shooter = MakeUnit(_attackerPlayer, "Shooters", 1, z: 0f);
            Place(swarm, distance);
            var shoot = new CombatActionContext(ctx, shooter, isMelee: false);
            shoot.RegisterAttackedDefender(swarm);
            int half = swarm.GetValue().ModelBindings.Count / 2;
            for (int i = 0; i < half; i++)
            {
                ModelData model = swarm.GetValue().ModelBindings[i].GetValue();
                model.DealWounds(model.TotalWounds);
            }

            var stage = new ResolveRangedMoraleStage(ctx, new NoOpLayer<ICombatActionContext>());
            stage.ToFinished.Bind("ToFinished");
            await stage.Enter(shoot);
            return !swarm.GetValue().Tokens.HasToken(TokenType.Shaken);
        }

        private async Task<bool> PassesRuleDrivenMorale(DataBinding<UnitData> unit)
        {
            var ctx = new TestGameContext(_store, new FixedDiceRoller(3));
            MoraleUtilities.MoraleTestOutcome outcome = await MoraleUtilities.TakeMoraleTest(ctx, unit.GetValue(),
                MoraleUtilities.ResolveMoraleQuality(ctx, unit.GetValue()));
            return outcome.Passed;
        }

        private (float Shot, float Reach) RangeAndReachAgainst(DataBinding<UnitData> target)
        {
            UnitData shooter = MakeUnit(_attackerPlayer, "Shooter", 1, z: 0f).GetValue();
            var evaluator = new RuleEvaluator(new FixedDiceRoller(4));
            return (RangeRuleQueries.EffectiveRange(shooter, new Weapon("Rifle", 24f, 1, 0), target.GetValue(), evaluator),
                MovementRuleQueries.EffectiveChargeDistanceAgainst(shooter, target.GetValue(), 12f, evaluator));
        }

        // --- units --------------------------------------------------------------------------------------------

        private static ModelData Carrier(DataBinding<UnitData> unit) => unit.GetValue().ModelBindings[0].GetValue();

        private DataBinding<UnitData> MakeUnit(PlayerID player, string name, int models, float z,
            params SpecialRuleDefinition[] rules)
        {
            var bindings = new List<DataBinding<ModelData>>();
            for (int i = 0; i < models; i++)
            {
                var model = new ModelData(BaseRadius, new List<Weapon> { new Weapon("Claws", 0f, 1, 0) },
                    new Position(i * 1.5f, z), _store);
                bindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }

            var unit = new UnitData(player, name, quality: 4, defense: 4, modelBindings: bindings);
            foreach (SpecialRuleDefinition rule in rules) unit.AttachRuleDefinition(new ResolvedRule(rule.Name, rule));
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
        }

        private static void Place(DataBinding<UnitData> unit, float edgeDistance)
        {
            List<DataBinding<ModelData>> models = unit.GetValue().ModelBindings;
            for (int i = 0; i < models.Count; i++)
            {
                models[i].GetValue().SetPosition(new Position(i * 1.5f, edgeDistance + 2f * BaseRadius));
            }
        }
    }
}
