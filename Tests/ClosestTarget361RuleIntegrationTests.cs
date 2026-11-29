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

using static FDG.StageResolution.Requests.ChooseRangedAttackRequest;

namespace FDG.Tests
{
    // #478 - the OPR 3.6.1 "closest valid target" family through the REAL stages, for every shape: the extra hit on a 6
    // (Brutal / Devout / Ferocious / Lucky), the extra wound on a 1 to block (Infected / Violent / Warbound / Destroyer),
    // AP(+1) (Havocbound / Piercing Warrior), the Versatile picks' AP / +1 to hit, and the shooting-only Brutal Gunner
    // (Targeting Visor / Buccaneer), plus each Enhanced complement.
    //
    // The FACT is computed where the engine computes it, never hand-set: a shot goes through ChooseRangedAttackStage (the
    // requester picks a weapon x target row; the stage marks the rows and queues the chosen row's mark), then
    // CombatActionContext.ConsumeAttackIntoContext, then the hit / save stages; a charge goes through UnitActionContext's
    // activation-start snapshot, the charge move, CombatActionContext and the stages. Every die is a 6 (Quality 4 /
    // Defense 4, one model each, 0.5" bases), so an extra hit reads as 2 hits instead of 1. Distances are base edge to
    // base edge: each enemy stands in its own compass direction from the attacker, so none blocks another's line.
    [TestFixture]
    public class ClosestTarget361RuleIntegrationTests
    {
        private const float BaseRadius = 0.5f;
        private static readonly Position Origin = new Position(30f, 30f);

        private GameDataStore _store = null!;
        private PickingRequester _requester = null!;
        private RecordingTextOutput _log = null!;
        private WoundTestContext _ctx = null!;
        private PlayerID _us;
        private PlayerID _them;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _requester = new PickingRequester();
            _log = new RecordingTextOutput();
            _ctx = new WoundTestContext(_store, _requester, new FixedDiceRoller(6), textOutput: _log);
            _us = new PlayerID(System.Guid.NewGuid());
            _them = new PlayerID(System.Guid.NewGuid());
            _store.Create(new TeamData(0, new List<PlayerID> { _us }));
            _store.Create(new TeamData(1, new List<PlayerID> { _them }));
        }

        // --- shooting: the extra hit on a 6 ---------------------------------------------------------------------

        [TestCase("Near", 2f, TestName = "Brutal_ShootingTheClosestValidTarget_ScoresTheExtraHit")]
        [TestCase("Far", 1f, TestName = "Brutal_ShootingAFartherTarget_ScoresNoExtraHit")]
        public async Task Brutal_Shooting(string target, float expectedHits)
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.ExtraHit());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, _) = await Shoot(shooter, "Rifle", target);

            Assert.That(await Hits(shot), Is.EqualTo(expectedHits));
        }

        [Test]
        public async Task Brutal_ATie_CountsAsTheClosest_ForBothTargets()
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.ExtraHit());
            Enemy("Left", 8f, 0);
            Enemy("Right", 8f, 1);

            (ICombatMetadata atLeft, ChooseRangedAttackRequest request) = await Shoot(shooter, "Rifle", "Left");

            Assert.That(Row(request, "Rifle", "Right").IsClosestValidTarget, Is.True, "ties count as closest");
            Assert.That(await Hits(atLeft), Is.EqualTo(2f));
        }

        [Test]
        public async Task ANearerEnemy_OutOfRangeAfterRangeRules_IsNotAValidTarget()
        {
            // Ranged Shrouding (catalog, unmoved) shortens a 24" gun to 20" against the nearer unit at 21": out of range for
            // this weapon, so the farther unit at 23" IS the closest valid target.
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.ExtraHit());
            Enemy("Shrouded", 21f, 0, CoreRuleCatalog.RangedShrouding);
            Enemy("Open", 23f, 1);

            (ICombatMetadata shot, ChooseRangedAttackRequest request) = await Shoot(shooter, "Rifle", "Open");

            Assert.That(Row(request, "Rifle", "Shrouded").modelsThatCanShoot, Is.Empty, "precondition: out of range");
            Assert.That(await Hits(shot), Is.EqualTo(2f));
        }

        [Test]
        public async Task ANearerEnemy_OutOfLineOfSight_IsNotAValidTarget()
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.ExtraHit());
            Enemy("Hidden", 6f, 0);
            Enemy("Seen", 12f, 1);
            WallEastOfTheShooter();

            (ICombatMetadata shot, ChooseRangedAttackRequest request) = await Shoot(shooter, "Rifle", "Seen");

            Assert.That(Row(request, "Rifle", "Hidden").modelsThatCanShoot, Is.Empty, "precondition: no line of sight");
            Assert.That(await Hits(shot), Is.EqualTo(2f), "the farther, visible unit is the closest VALID target");
        }

        [Test]
        public async Task TwoWeapons_AreJudgedEachOnItsOwnValidTargets()
        {
            // The mortar (Indirect, on a Hold) may fire at the unit behind the wall; the rifle may not. So for the rifle the
            // visible unit is the closest valid target, for the mortar it is not.
            var mortar = Gun("Mortar", 30f);
            mortar.AttachRuleDefinition(new ResolvedRule("Indirect", CoreRuleCatalog.Indirect));
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f), mortar },
                ClosestTarget361Definitions.ExtraHit());
            Enemy("Hidden", 6f, 0);
            Enemy("Seen", 12f, 1);
            WallEastOfTheShooter();

            (ICombatMetadata rifleShot, ChooseRangedAttackRequest request) = await Shoot(shooter, "Rifle", "Seen");

            Assert.Multiple(() =>
            {
                Assert.That(Row(request, "Rifle", "Seen").IsClosestValidTarget, Is.True);
                Assert.That(Row(request, "Mortar", "Hidden").IsClosestValidTarget, Is.True);
                Assert.That(Row(request, "Mortar", "Seen").IsClosestValidTarget, Is.False);
            });
            Assert.That(await Hits(rifleShot), Is.EqualTo(2f));

            (ICombatMetadata mortarShot, _) = await Shoot(shooter, "Mortar", "Seen");
            Assert.That(await Hits(mortarShot), Is.EqualTo(1f), "for the mortar the hidden unit is nearer and valid");
        }

        // --- shooting: the other shapes --------------------------------------------------------------------------

        [TestCase("Near", 5, TestName = "Havocbound_ShootingTheClosest_GetsApPlusOne")]
        [TestCase("Far", 4, TestName = "Havocbound_ShootingAFartherTarget_GetsNothing")]
        public async Task Havocbound_Shooting(string target, int expectedSave)
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.ApPlusOne());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, _) = await Shoot(shooter, "Rifle", target);

            Assert.That(await SaveNeeded(shot), Is.EqualTo(expectedSave), "Defense 4, AP(+1) only at the closest");
        }

        [TestCase("Near", 2f, TestName = "Infected_ShootingTheClosest_OnesToBlockDealAnExtraWound")]
        [TestCase("Far", 1f, TestName = "Infected_ShootingAFartherTarget_DealsNoExtraWound")]
        public async Task Infected_Shooting(string target, float expectedWounds)
        {
            // Weapon scope: "hits from weapons" - the rule rides the gun.
            Weapon gun = Gun("Rifle", 24f);
            SpecialRuleDefinition infected = ClosestTarget361Definitions.ExtraWound();
            gun.AttachRuleDefinition(new ResolvedRule(infected.Name, infected));
            DataBinding<UnitData> shooter = Shooter(new[] { gun });
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, _) = await Shoot(shooter, "Rifle", target);

            Assert.That(await WoundsFromAFailedOne(shot), Is.EqualTo(expectedWounds));
        }

        [TestCase("Near", 3, TestName = "VersatilePrecision_ShootingTheClosest_PlusOneToHit")]
        [TestCase("Far", 4, TestName = "VersatilePrecision_ShootingAFartherTarget_NoBonus")]
        public async Task VersatilePrecision_Shooting(string target, int expectedNeeded)
        {
            // The "(Precision)" helper is what the Versatile Warrior pick grants for the activation.
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.PickPrecision());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, ChooseRangedAttackRequest request) = await Shoot(shooter, "Rifle", target);

            Assert.That(await HitNeeded(shot), Is.EqualTo(expectedNeeded));
            Assert.That(Row(request, "Rifle", target).Forecast!.HitRollNeeded, Is.EqualTo(expectedNeeded),
                "the targeting forecast prices the row exactly as the dice will");
        }

        [TestCase("Near", 5, TestName = "VersatilePiercing_ShootingTheClosest_ApPlusOne")]
        [TestCase("Far", 4, TestName = "VersatilePiercing_ShootingAFartherTarget_NoBonus")]
        public async Task VersatilePiercing_Shooting(string target, int expectedSave)
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.PickPiercing());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, ChooseRangedAttackRequest request) = await Shoot(shooter, "Rifle", target);

            Assert.That(await SaveNeeded(shot), Is.EqualTo(expectedSave));
            Assert.That(Row(request, "Rifle", target).Forecast!.SaveRollNeeded, Is.EqualTo(expectedSave));
        }

        [TestCase("Near", 2f, TestName = "BrutalGunner_ShootingTheClosest_ScoresTheExtraHit")]
        [TestCase("Far", 1f, TestName = "BrutalGunner_ShootingAFartherTarget_ScoresNoExtraHit")]
        public async Task BrutalGunner_Shooting(string target, float expectedHits)
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.Gunner());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, _) = await Shoot(shooter, "Rifle", target);

            Assert.That(await Hits(shot), Is.EqualTo(expectedHits));
        }

        // (#478 correction 0c: "TargetingVisor_No361PlusOneToHit_AnExtraHitInstead" was deleted - it ran a twin authored
        // without the +1, so it could not fail. The shipped Targeting Visor / Buccaneer are pinned through the evaluator by
        // the app's RangeConditional36ShippedDataTests.ShippedTargetingVisorAndBuccaneer_NoPlusOneOverNine_ExtraHitAtTheClosest.)

        // --- charging: measured before the move, among the enemies the unit could legally charge -------------------

        [TestCase("Near", 2f, TestName = "Brutal_ChargingTheClosestChargeableEnemy_ScoresTheExtraHit")]
        [TestCase("Far", 1f, TestName = "Brutal_ChargingAFartherEnemy_ScoresNoExtraHit")]
        public async Task Brutal_Charging(string target, float expectedHits)
        {
            DataBinding<UnitData> charger = Charger(ClosestTarget361Definitions.ExtraHit());
            var units = new Dictionary<string, DataBinding<UnitData>>
            {
                ["Near"] = Enemy("Near", 4f, 0),
                ["Far"] = Enemy("Far", 7f, 1),
            };

            ICombatMetadata swing = Charge(charger, units[target]);

            Assert.That(await Hits(swing), Is.EqualTo(expectedHits),
                "measured from the activation-start snapshot: after the move the target is in base contact either way");
        }

        [Test]
        public async Task Charging_ANearerAircraft_DoesNotCount()
        {
            DataBinding<UnitData> charger = Charger(ClosestTarget361Definitions.ExtraHit());
            Enemy("Flyer", 3f, 0, CoreRuleCatalog.Aircraft);
            DataBinding<UnitData> walkers = Enemy("Walkers", 7f, 1);

            Assert.That(await Hits(Charge(charger, walkers)), Is.EqualTo(2f), "an Aircraft can't be charged");
        }

        [TestCase(true, 2f, TestName = "Charging_ANearerEnemyOutOfChargeReach_MeleeShrouding_DoesNotCount")]
        [TestCase(false, 1f, TestName = "Charging_TheSameNearerEnemyWithinReach_Counts")]
        public async Task Charging_ReachIsPerEnemy(bool shrouded, float expectedHits)
        {
            // Charge reach 12" + 3" melee range = 15"; Melee Shrouding (catalog, unmoved) takes 2" off it against its bearer,
            // so the unit 14" away cannot be charged while the target 14.5" away can.
            DataBinding<UnitData> charger = Charger(ClosestTarget361Definitions.ExtraHit());
            if (shrouded) Enemy("Shrouded", 14f, 0, CoreRuleCatalog.MeleeShrouding);
            else Enemy("Shrouded", 14f, 0);
            DataBinding<UnitData> target = Enemy("Target", 14.5f, 1);

            Assert.That(await Hits(Charge(charger, target)), Is.EqualTo(expectedHits));
        }

        // Off the table is a TOKEN (IUnit.GetIsOnBattlefield): a unit in reserve or riding a transport keeps its models'
        // last positions here - nearer than the target - and still is not chargeable (#478 correction 0c: the case used
        // to park the model at the origin, the "never placed" fallback, not the reserve / embarked state).
        [TestCase("reserve", TestName = "Charging_ANearerEnemyInReserve_DoesNotCount")]
        [TestCase("embarked", TestName = "Charging_ANearerEnemyEmbarkedInATransport_DoesNotCount")]
        public async Task Charging_ANearerEnemyOffTheTable_DoesNotCount(string state)
        {
            DataBinding<UnitData> charger = Charger(ClosestTarget361Definitions.ExtraHit());
            DataBinding<UnitData> offTable = Enemy("OffTable", 4f, 0);
            DataBinding<UnitData> target = Enemy("Target", 6f, 1);
            if (state == "reserve")
            {
                ReserveRules.PlaceInReserve(offTable.GetValue());
            }
            else
            {
                DataBinding<UnitData> transport = Enemy("Transport", 20f, 2);
                offTable.GetValue().Tokens.AddToken(new Rules.Tokens.Token(TokenType.EmbarkedIn, 1,
                    new TokenClearTrigger.ManualOnly(), OwnerUnitID: transport.GetValue().ID));
            }
            Assert.That(offTable.GetValue().GetIsOnBattlefield(), Is.False, "precondition: off the table by its token");

            Assert.That(await Hits(Charge(charger, target)), Is.EqualTo(2f));
        }

        [Test]
        public async Task ADefenderMissingFromTheSnapshot_IsNotTheClosest()
        {
            DataBinding<UnitData> charger = Charger(ClosestTarget361Definitions.ExtraHit());
            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            // Created after the activation began (spawned mid-activation): not in the snapshot.
            DataBinding<UnitData> spawned = Enemy("Spawned", 1f, 0);

            ICombatMetadata swing = ChargeWith(activation, charger, spawned);

            Assert.That(swing.IsClosestValidTarget, Is.False, "#478 D6: not judged closest");
            Assert.That(await Hits(swing), Is.EqualTo(1f));
        }

        [Test]
        public async Task StrikingBack_NeverReadsTheClosestTarget()
        {
            DataBinding<UnitData> defender = Charger(ClosestTarget361Definitions.ExtraHit());
            DataBinding<UnitData> charger = Enemy("Attacker", 4f, 0, meleeWeapon: true);
            MoveIntoContact(defender, charger);

            var strikeBack = new CombatActionContext(_ctx, defender, isMelee: true, attackerMoved: false,
                isCharging: false);
            strikeBack.SetDefender(charger);
            strikeBack.SetAttackWeapon(defender.GetValue().GetMeleeWeapons().Single(), out _);
            ICombatMetadata swing = strikeBack.ConsumeAttackIntoContext(_ctx);

            Assert.That(await Hits(swing), Is.EqualTo(1f), "\"shoots/charges\" - a strike-back is neither");
        }

        [Test]
        public void ASpell_IsNeitherAShotNorACharge()
        {
            DataBinding<UnitData> caster = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.ExtraHit(),
                ClosestTarget361Definitions.EnhancedExtraHit());
            DataBinding<UnitData> target = Enemy("Target", 6f, 0);

            SyntheticHitResolution.Result spell = SyntheticHitResolution.Resolve(_ctx, caster.GetValue(),
                target.GetValue(), baseHits: 1, new Weapon("Spell", 0f, 1, 0), isSpell: true);

            Assert.That(spell.HitGroups.Sum(g => g.HitCount), Is.EqualTo(1f), "neither the base nor its Enhanced arm");
        }

        // --- Enhanced: always, once -------------------------------------------------------------------------------

        [TestCase("Near", TestName = "EnhancedBrutal_WithBrutal_AtTheClosest_OneExtraHit_NeverTwo")]
        [TestCase("Far", TestName = "EnhancedBrutal_WithBrutal_AtAFartherTarget_StillOneExtraHit")]
        public async Task EnhancedBrutal_Shooting(string target)
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.ExtraHit(),
                ClosestTarget361Definitions.EnhancedExtraHit());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, _) = await Shoot(shooter, "Rifle", target);

            Assert.That(await Hits(shot), Is.EqualTo(2f));
        }

        [Test]
        public async Task EnhancedBrutal_WithBrutal_OnAStrikeBack_OneExtraHit()
        {
            DataBinding<UnitData> defender = Charger(ClosestTarget361Definitions.ExtraHit(),
                ClosestTarget361Definitions.EnhancedExtraHit());
            DataBinding<UnitData> charger = Enemy("Attacker", 4f, 0, meleeWeapon: true);
            MoveIntoContact(defender, charger);

            var strikeBack = new CombatActionContext(_ctx, defender, isMelee: true, isCharging: false);
            strikeBack.SetDefender(charger);
            strikeBack.SetAttackWeapon(defender.GetValue().GetMeleeWeapons().Single(), out _);

            Assert.That(await Hits(strikeBack.ConsumeAttackIntoContext(_ctx)), Is.EqualTo(2f),
                "\"always\" covers every attack the base misses (#478 D7)");
        }

        [Test]
        public async Task EnhancedBrutal_WithoutBrutal_IsInert()
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) },
                ClosestTarget361Definitions.EnhancedExtraHit());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, _) = await Shoot(shooter, "Rifle", "Far");

            Assert.That(await Hits(shot), Is.EqualTo(1f));
        }

        [TestCase("Near", 5)]
        [TestCase("Far", 5)]
        public async Task EnhancedHavocbound_WithHavocbound_ApPlusOneAlways_Once(string target, int expectedSave)
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.ApPlusOne(),
                ClosestTarget361Definitions.EnhancedApPlusOne());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, _) = await Shoot(shooter, "Rifle", target);

            Assert.That(await SaveNeeded(shot), Is.EqualTo(expectedSave), "AP(+1) once, never AP(+2)");
        }

        [TestCase("Near", 2f)]
        [TestCase("Far", 2f)]
        public async Task EnhancedInfected_WithInfected_ExtraWoundAlways_Once(string target, float expectedWounds)
        {
            Weapon gun = Gun("Rifle", 24f);
            SpecialRuleDefinition infected = ClosestTarget361Definitions.ExtraWound();
            gun.AttachRuleDefinition(new ResolvedRule(infected.Name, infected));
            DataBinding<UnitData> shooter = Shooter(new[] { gun }, ClosestTarget361Definitions.EnhancedExtraWound());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, _) = await Shoot(shooter, "Rifle", target);

            Assert.That(await WoundsFromAFailedOne(shot), Is.EqualTo(expectedWounds));
        }

        [TestCase("Near", 3)]
        [TestCase("Far", 3)]
        public async Task EnhancedVersatile_WithThePrecisionPick_PlusOneAlways_Once(string target, int expectedNeeded)
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.PickPrecision(),
                ClosestTarget361Definitions.EnhancedPick());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (ICombatMetadata shot, _) = await Shoot(shooter, "Rifle", target);

            Assert.That(await HitNeeded(shot), Is.EqualTo(expectedNeeded), "+1 to hit once, never +2");
        }

        [Test]
        public async Task BrutalGunner_IsShootingOnly_ItsEnhancedAlsoCoversMelee()
        {
            // Base: "when this model SHOOTS the closest valid target" - a charge at the closest enemy gets nothing.
            DataBinding<UnitData> gunners = Charger(ClosestTarget361Definitions.Gunner());
            DataBinding<UnitData> near = Enemy("Near", 4f, 0);
            Assert.That(await Hits(Charge(gunners, near)), Is.EqualTo(1f), "the base is shooting only");

            // Enhanced: "always" removes the whole condition (#433 D5's reading kept) - melee included.
            DataBinding<UnitData> veterans = Charger(ClosestTarget361Definitions.Gunner(),
                ClosestTarget361Definitions.EnhancedGunner(), at: new Position(60f, 60f));
            DataBinding<UnitData> other = Enemy("Other", 4f, 0, at: new Position(60f, 60f));
            Assert.That(await Hits(Charge(veterans, other)), Is.EqualTo(2f), "the Enhanced arm covers the charge");
        }

        // --- the fact's carriage: Declare First, the request, the log ---------------------------------------------

        [Test]
        public async Task DeclareFirst_EachDeclarationKeepsTheMarkItWasAimedWith()
        {
            var declareFirst = new ChooseRangedAttackStageTests.TestGameContextWithRequester(_store, _requester);
            declareFirst.Settings = declareFirst.Settings with { ShootingMode = EShootingMode.DeclareFirst };
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f), Gun("Pistol", 24f) },
                ClosestTarget361Definitions.ExtraHit());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);
            _requester.Picks.Enqueue(("Pistol", "Near"));
            _requester.Picks.Enqueue(("Rifle", "Far"));

            var combat = new CombatActionContext(declareFirst, shooter, isMelee: false);
            var stage = new ChooseRangedAttackStage(declareFirst, new NoOpLayer<ICombatActionContext>());
            BindAll(stage);
            await stage.Enter(combat);

            ICombatMetadata first = combat.ConsumeAttackIntoContext(declareFirst);
            ICombatMetadata second = combat.ConsumeAttackIntoContext(declareFirst);
            Assert.Multiple(() =>
            {
                Assert.That((first.WeaponType.Name, first.IsClosestValidTarget), Is.EqualTo(("Pistol", true)));
                Assert.That((second.WeaponType.Name, second.IsClosestValidTarget), Is.EqualTo(("Rifle", false)));
            });
        }

        [Test]
        public async Task TheRequest_NamesTheReaders_AndTheLogSaysWhichWayItWent()
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) }, ClosestTarget361Definitions.ExtraHit(),
                ClosestTarget361Definitions.EnhancedExtraHit());
            Enemy("Near", 6f, 0);
            Enemy("Far", 12f, 1);

            (_, ChooseRangedAttackRequest request) = await Shoot(shooter, "Rifle", "Far");

            Assert.That(request.ClosestTargetReaders, Is.EqualTo("Brutal, Enhanced Brutal"));
            Assert.That(Row(request, "Rifle", "Near").IsClosestValidTarget, Is.True);
            Assert.That(Row(request, "Rifle", "Far").IsClosestValidTarget, Is.False);
            Assert.That(_log.Entries.Select(e => e.Message), Has.Member(
                "Rifle at Far: not the closest valid target - Near is nearer (read by Brutal, Enhanced Brutal)."));
        }

        [Test]
        public async Task AUnitWithNoReader_GetsNoReadersAndNoLine()
        {
            DataBinding<UnitData> shooter = Shooter(new[] { Gun("Rifle", 24f) });
            Enemy("Near", 6f, 0);

            (_, ChooseRangedAttackRequest request) = await Shoot(shooter, "Rifle", "Near");

            Assert.That(request.ClosestTargetReaders, Is.Null, "resolvers say nothing about closeness");
            Assert.That(Row(request, "Rifle", "Near").IsClosestValidTarget, Is.True, "the engine still marks the row");
            Assert.That(_log.Entries.Select(e => e.Message), Has.None.Contains("closest valid target"));
        }

        [Test]
        public void TheChargeLog_SaysWhichWayItWent()
        {
            DataBinding<UnitData> charger = Charger(ClosestTarget361Definitions.ExtraHit());
            Enemy("Near", 4f, 0);
            DataBinding<UnitData> far = Enemy("Far", 7f, 1);

            Charge(charger, far);

            Assert.That(_log.Entries.Select(e => e.Message), Has.Member(
                "Charger charges Far, not the closest valid target - Near was nearer when the activation began " +
                "(read by Brutal)."));
        }

        // --- helpers --------------------------------------------------------------------------------------------

        private static Weapon Gun(string name, float range) => new Weapon(name, range, 1, 0);

        private DataBinding<UnitData> Shooter(Weapon[] weapons, params SpecialRuleDefinition[] rules) =>
            MakeUnit(_us, "Shooter", Origin, weapons.ToList(), rules);

        private DataBinding<UnitData> Charger(params SpecialRuleDefinition[] rules) => Charger(rules, Origin);

        private DataBinding<UnitData> Charger(SpecialRuleDefinition rule, Position at) => Charger(new[] { rule }, at);

        private DataBinding<UnitData> Charger(SpecialRuleDefinition first, SpecialRuleDefinition second, Position at) =>
            Charger(new[] { first, second }, at);

        private DataBinding<UnitData> Charger(SpecialRuleDefinition[] rules, Position at) =>
            MakeUnit(_us, "Charger", at, new List<Weapon> { new Weapon("Blade", 0f, 1, 0) }, rules);

        // Enemy k stands in compass direction k (east, north, west, south) from `at`, `gap` inches base edge to base edge.
        private DataBinding<UnitData> Enemy(string name, float gap, int direction, SpecialRuleDefinition? rule = null,
            Position? at = null, bool meleeWeapon = false)
        {
            Position from = at ?? Origin;
            float centre = gap + 2f * BaseRadius;
            (float dx, float dz) = (direction % 4) switch { 0 => (1f, 0f), 1 => (0f, 1f), 2 => (-1f, 0f), _ => (0f, -1f) };
            var weapons = meleeWeapon ? new List<Weapon> { new Weapon("Claws", 0f, 1, 0) } : new List<Weapon>();
            return MakeUnit(_them, name, new Position(from.x + dx * centre, from.z + dz * centre), weapons,
                rule == null ? System.Array.Empty<SpecialRuleDefinition>() : new[] { rule });
        }

        private DataBinding<UnitData> Enemy(string name, float gap, int direction, Position at) =>
            Enemy(name, gap, direction, null, at);

        private DataBinding<UnitData> MakeUnit(PlayerID player, string name, Position at, List<Weapon> weapons,
            SpecialRuleDefinition[] rules)
        {
            var model = new ModelData(BaseRadius, weapons, at, _store);
            var unit = new UnitData(player, name, quality: 4, defense: 4,
                modelBindings: new List<DataBinding<ModelData>> { _store.GetDataBinding<ModelData>(_store.Create(model)) });
            foreach (SpecialRuleDefinition rule in rules) unit.AttachRuleDefinition(new ResolvedRule(rule.Name, rule));
            DataBinding<UnitData> binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(player, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }

        // A wall between the shooter and the enemy standing east of it.
        private void WallEastOfTheShooter() =>
            _store.Create(new TerrainData(ETerrainType.Blocking,
                new RectangularZone(Origin.x + 2f, Origin.x + 3f, Origin.z - 1.5f, Origin.z + 1.5f)));

        private async Task<(ICombatMetadata Shot, ChooseRangedAttackRequest Request)> Shoot(
            DataBinding<UnitData> shooter, string weapon, string target)
        {
            _requester.Picks.Enqueue((weapon, target));
            var combat = new CombatActionContext(_ctx, shooter, isMelee: false);
            var stage = new ChooseRangedAttackStage(_ctx, new NoOpLayer<ICombatActionContext>());
            BindAll(stage);
            await stage.Enter(combat);

            Assert.That(combat.HasPendingAttack, Is.True, "precondition: the chosen row was fireable");
            return (combat.ConsumeAttackIntoContext(_ctx), _requester.Captured!);
        }

        private static void BindAll(ChooseRangedAttackStage stage)
        {
            stage.OnChoseWeapon.Bind("chose");
            stage.BackToChooseAction.Bind("back");
            stage.OnNoValidShots.Bind("none");
        }

        private static WeaponTargetStats Row(ChooseRangedAttackRequest request, string weapon, string target) =>
            request.WeaponOptions.Single(o => o.Weapon.Name == weapon).WeaponTargetStats
                .Single(s => s.TargetUnit.GetValue().Name == target);

        // The charge: the snapshot is taken as the activation begins, then the charger moves into base contact.
        private ICombatMetadata Charge(DataBinding<UnitData> charger, DataBinding<UnitData> target)
        {
            var activation = new UnitActionContext(_ctx, charger);
            activation.Reset(charger);
            return ChargeWith(activation, charger, target);
        }

        private ICombatMetadata ChargeWith(IUnitActionContext activation, DataBinding<UnitData> charger,
            DataBinding<UnitData> target)
        {
            MoveIntoContact(charger, target);
            var combat = new CombatActionContext(_ctx, charger, isMelee: true, attackerMoved: true, isCharging: true,
                activationContext: activation);
            combat.SetDefender(target);
            combat.SetAttackWeapon(charger.GetValue().GetMeleeWeapons().Single(), out _);
            return combat.ConsumeAttackIntoContext(_ctx);
        }

        private static void MoveIntoContact(DataBinding<UnitData> mover, DataBinding<UnitData> target)
        {
            ModelData model = mover.GetValue().ModelBindings[0].GetValue();
            Position t = target.GetValue().ModelBindings[0].GetValue().Position;
            Position m = model.Position;
            float dx = m.x - t.x, dz = m.z - t.z;
            float length = System.MathF.Sqrt(dx * dx + dz * dz);
            float centre = 2f * BaseRadius + 0.05f;
            model.SetPosition(new Position(t.x + dx / length * centre, t.z + dz / length * centre));
        }

        private async Task<float> Hits(ICombatMetadata attack)
        {
            var stage = new RollToHitStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            attack.AddResult(new DetermineHitRollResults(4, 1));
            await stage.Enter(attack);
            Assert.That(attack.QueryForResult(out RollToHitResults result), Is.True);
            return result.SuccessfulHitList.Sum(h => h.HitCount);
        }

        private async Task<int> HitNeeded(ICombatMetadata attack)
        {
            var stage = new DetermineHitRollStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            await stage.Enter(attack);
            Assert.That(attack.QueryForResult(out DetermineHitRollResults result), Is.True);
            return result.HitRollNeeded;
        }

        private async Task<int> SaveNeeded(ICombatMetadata attack)
        {
            var hitStage = new RollToHitStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            hitStage.NextStage.Bind("done");
            attack.AddResult(new DetermineHitRollResults(4, 1));
            await hitStage.Enter(attack);
            Assert.That(attack.QueryForResult(out RollToHitResults hits), Is.True);

            var stage = new DetermineSaveRollsNeededStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            var metadata = new CombatMetadata(_ctx, attack.AttackingUnit, attack.DefendingUnit, attack.WeaponType, 1);
            metadata.AddResult(hits);
            metadata.AddResult(new CoverCheckResults(0));
            await stage.Enter(metadata);
            Assert.That(metadata.QueryForResult(out DetermineSaveRollNeededResults result), Is.True);
            return result.PendingSaveRollsList.Max(p => p.SaveNeeded);
        }

        private async Task<float> WoundsFromAFailedOne(ICombatMetadata attack)
        {
            var stage = new AssignWoundsStage<ICombatMetadata>(_ctx, new NoOpLayer<ICombatMetadata>());
            stage.NextStage.Bind("done");
            attack.AddResult(new RollToSaveResults(new List<SuccessfulSaveInfo>(), new List<FailedSaveInfo>
            {
                new FailedSaveInfo(TestDice.Faces(1), new PendingSaveRolls(TestDice.Faces(1), 4)),
            }));
            await stage.Enter(attack);
            Assert.That(attack.QueryForResult(out AssignWoundsResults result), Is.True);
            return result.TotalWoundsToAssign;
        }

        // Answers each ChooseRangedAttackRequest with the next queued (weapon, target) - the row must be offered.
        private sealed class PickingRequester : IPlayerRequestByID
        {
            public readonly Queue<(string Weapon, string Target)> Picks = new();
            public ChooseRangedAttackRequest? Captured { get; private set; }

            public Task<TReply> RequestDecision<TRequest, TReply>(TRequest request)
                where TRequest : IStageTaskRequest<TReply>
            {
                if (request is not ChooseRangedAttackRequest ranged)
                    throw new System.InvalidOperationException("Unexpected request: " + request.GetType());

                Captured = ranged;
                (string weapon, string target) = Picks.Dequeue();
                WeaponOption option = ranged.WeaponOptions.Single(o => o.Weapon.Name == weapon);
                WeaponTargetStats row = option.WeaponTargetStats.Single(s => s.TargetUnit.GetValue().Name == target);
                Assert.That(row.UnselectableReason == null && row.modelsThatCanShoot.Count > 0, Is.True,
                    $"precondition: {weapon} -> {target} is offered");
                object reply = new Selected<RangedAttackChoice>(new RangedAttackChoice(option.Weapon, row.TargetUnit));
                return Task.FromResult((TReply)reply);
            }
        }
    }
}
