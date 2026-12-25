using System.Collections.Generic;
using System.Linq;
using FDG.Calculator;
using FDG.SaveLoad;
using NUnit.Framework;

namespace FDG.Tests
{
    // #397: the Combat Calculator runs the REAL combat stages in a throwaway world, so these tests are
    // as much a pin on that world being built correctly as on the arithmetic. Every case goes in through
    // ArmyListFile - the same door a real army walks through - so army creation, rule attachment and the
    // unit-creation rules are all exercised, not bypassed.
    //
    // Expected values are hand-computed from the rules: under the probabilistic roller a roll of N dice
    // needing X+ yields exactly N * (7-X)/6 successes, so every number below is checkable by eye.
    [TestFixture]
    public class CombatCalculatorTests
    {
        [Test]
        public void TenRifles_Quality4_IntoDefense4_IsFiveHitsAndHalfOfThemWound()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Shooters", models: 10, quality: 4, defense: 4, Rifle(quantity: 10))),
                Army(Unit("Targets", models: 10, quality: 4, defense: 4)),
                new CombatSituation(DistanceInches: 12f));

            Assert.That(report.Volleys, Has.Count.EqualTo(1));
            VolleyReport volley = report.Volleys[0];

            Assert.Multiple(() =>
            {
                Assert.That(volley.InRange, Is.True);
                Assert.That(volley.AttackDice, Is.EqualTo(10f).Within(Tolerance), "one die per carrier");
                Assert.That(volley.HitRollNeeded, Is.EqualTo(4), "Quality 4+");
                Assert.That(volley.ExpectedHits, Is.EqualTo(5f).Within(Tolerance), "10 dice on 4+");
                Assert.That(volley.Saves.Single().SaveNeeded, Is.EqualTo(4), "Defense 4+, no AP");
                Assert.That(report.ExpectedWounds, Is.EqualTo(2.5f).Within(Tolerance), "5 hits, half saved");
                Assert.That(report.DefenderWoundsBefore, Is.EqualTo(10f).Within(Tolerance));
                Assert.That(report.DefenderWoundsAfter, Is.EqualTo(7.5f).Within(Tolerance));
            });
        }

        [Test]
        public void Cover_ImprovesTheSaveByOne()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Shooters", 10, 4, 4, Rifle(10))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(DistanceInches: 12f, DefenderInCover: true));

            Assert.That(report.Volleys[0].Saves.Single().SaveNeeded, Is.EqualTo(3), "Defense 4+ with cover");
            // 5 hits, saved on 3+ (two thirds), so a third get through.
            Assert.That(report.ExpectedWounds, Is.EqualTo(5f / 3f).Within(Tolerance));
        }

        [Test]
        public void ArmorPenetration_WorsensTheSave()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Shooters", 10, 4, 4, Rifle(10, ap: 1))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(DistanceInches: 12f));

            Assert.That(report.Volleys[0].Saves.Single().SaveNeeded, Is.EqualTo(5), "Defense 4+ and AP(1)");
            // 5 hits, saved on 5+ (a third), so two thirds get through.
            Assert.That(report.ExpectedWounds, Is.EqualTo(5f * 4f / 6f).Within(Tolerance));
        }

        [Test]
        public void BeyondItsRange_TheWeaponFiresNothing()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Shooters", 10, 4, 4, Rifle(10, range: 24))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(DistanceInches: 30f));

            VolleyReport volley = report.Volleys.Single();
            Assert.Multiple(() =>
            {
                Assert.That(volley.InRange, Is.False);
                Assert.That(volley.EffectiveRangeInches, Is.EqualTo(24f).Within(Tolerance));
                Assert.That(volley.AttackDice, Is.EqualTo(0f).Within(Tolerance), "no dice are rolled at all");
                Assert.That(report.ExpectedWounds, Is.EqualTo(0f).Within(Tolerance));
                Assert.That(report.DefenderWoundsAfter, Is.EqualTo(report.DefenderWoundsBefore).Within(Tolerance));
            });
        }

        [Test]
        public void TheRequestedDistanceIsWhatTheRulesMeasure_StealthTurnsOnPastNineInches()
        {
            // Stealth is -1 to hit beyond 9". It reads the distance the placement produced, so this is a
            // pin on the geometry as much as on the rule: get the placement wrong and it fires on the
            // wrong side of the line.
            ArmyListFile shooters = Army(Unit("Shooters", 10, 4, 4, Rifle(10)));
            ArmyListFile sneaks = Army(Unit("Sneaks", 10, 4, 4, rules: new[] { "Stealth" }));

            CombatReport far = CombatCalculator.Run(shooters, sneaks, new CombatSituation(DistanceInches: 10f));
            CombatReport near = CombatCalculator.Run(shooters, sneaks, new CombatSituation(DistanceInches: 8f));

            Assert.Multiple(() =>
            {
                Assert.That(far.Volleys[0].HitRollNeeded, Is.EqualTo(5), "Stealth applies past 9in");
                Assert.That(near.Volleys[0].HitRollNeeded, Is.EqualTo(4), "and not within it");
                Assert.That(far.Volleys[0].ExpectedHits, Is.EqualTo(10f * 2f / 6f).Within(Tolerance));
                Assert.That(near.Volleys[0].ExpectedHits, Is.EqualTo(5f).Within(Tolerance));
            });
        }

        [Test]
        public void ADefenderMoved_DropsArtillerysMinusOne_AndTheReportSaysTheInputMatters()
        {
            // #459 D4: 3.6 Artillery's Subject arm is -1 to hit for shooters over 12" away, as long as the
            // artillery unit has not moved this round. The calculator stamps the real MovedThisRound token on the
            // scratch defender, so the real stage drops the -1; a plain target reports that the input is moot.
            ArmyListFile shooters = Army(Unit("Shooters", 10, 4, 4, Rifle(10)));
            ArmyListFile guns = Army(Unit("Guns", 10, 4, 4, rules: new[] { "Artillery" }));
            ArmyListFile plain = Army(Unit("Targets", 10, 4, 4));

            CombatReport held = CombatCalculator.Run(shooters, guns, new CombatSituation(DistanceInches: 18f));
            CombatReport moved = CombatCalculator.Run(shooters, guns,
                new CombatSituation(DistanceInches: 18f, DefenderMoved: true));
            CombatReport plainMoved = CombatCalculator.Run(shooters, plain,
                new CombatSituation(DistanceInches: 18f, DefenderMoved: true));

            Assert.Multiple(() =>
            {
                Assert.That(held.Volleys[0].HitRollNeeded, Is.EqualTo(5), "Artillery that held: -1 to hit it");
                Assert.That(moved.Volleys[0].HitRollNeeded, Is.EqualTo(4), "Artillery that moved: a plain target");
                Assert.That(held.DefenderMovedMatters, Is.True, "a rule on the defender reads MovedThisRound");
                Assert.That(moved.DefenderMovedMatters, Is.True);
                Assert.That(plainMoved.DefenderMovedMatters, Is.False, "nothing on a plain target reads it");
                Assert.That(plainMoved.Volleys[0].HitRollNeeded, Is.EqualTo(4), "and the token changes nothing");
            });
        }

        [Test]
        public void ADefenderMoved_DropsRangedShroudingsMinusFour_AndAReaderHeldByAuraCounts()
        {
            // #479: OPR 3.6.1 Ranged Shrouding (catalog): "as long as they haven't activated and moved during their
            // activation this round, ... the enemy unit gets -4" range". The tick stamps the real token; a defender that
            // only carries Ranged Shrouding AURA holds the reader by grant, and the report must still offer the tick.
            ArmyListFile shooters = Army(Unit("Shooters", 10, 4, 4, Rifle(10)));
            ArmyListFile veiled = Army(Unit("Veiled", 10, 4, 4, rules: new[] { "Ranged Shrouding" }));
            ArmyListFile auraVeiled = Army(Unit("Veiled", 10, 4, 4, rules: new[] { "Ranged Shrouding Aura" }));

            CombatReport held = CombatCalculator.Run(shooters, veiled, new CombatSituation(DistanceInches: 22f));
            CombatReport moved = CombatCalculator.Run(shooters, veiled,
                new CombatSituation(DistanceInches: 22f, DefenderMoved: true));
            CombatReport auraHeld = CombatCalculator.Run(shooters, auraVeiled, new CombatSituation(DistanceInches: 22f));

            Assert.Multiple(() =>
            {
                Assert.That(held.Volleys[0].EffectiveRangeInches, Is.EqualTo(20f), "unmoved: 24 - 4");
                Assert.That(held.Volleys[0].InRange, Is.False, "so a 22\" target is out of reach");
                Assert.That(moved.Volleys[0].EffectiveRangeInches, Is.EqualTo(24f), "moved: the full range");
                Assert.That(moved.Volleys[0].InRange, Is.True);
                Assert.That(held.DefenderMovedMatters, Is.True);
                Assert.That(auraHeld.Volleys[0].EffectiveRangeInches, Is.EqualTo(20f), "the aura confers the rule");
                Assert.That(auraHeld.DefenderMovedMatters, Is.True,
                    "the readership walk follows the grant, so the tick is offered");
            });
        }

        [Test]
        public void ToughIsApplied_SoAModelCanSoakMoreThanOneWound()
        {
            // The regression this guards: GameBootstrap.CreateArmy does NOT run the unit-creation rules,
            // so a calculator that forgets to would give every model exactly one wound and be wrong about
            // every tough unit in the game, silently.
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Shooters", 1, 4, 4, Rifle(1))),
                Army(Unit("Brute", models: 1, quality: 4, defense: 4, rules: new[] { "Tough(3)" })),
                new CombatSituation(DistanceInches: 12f));

            Assert.That(report.DefenderWoundsBefore, Is.EqualTo(3f).Within(Tolerance),
                "Tough(3) must survive army creation");
        }

        [Test]
        public void WoundsCarryBetweenWeapons_SoASecondWeaponCannotOverkill()
        {
            // One fragile model, two heavy weapons: the second fires into what the first left, and the
            // total can never exceed what there was to lose.
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Shooters", 10, 2, 4,
                    Rifle(10, attacks: 3, ap: 3, name: "Alpha Gun"),
                    Rifle(10, attacks: 3, ap: 3, name: "Beta Gun"))),
                Army(Unit("Victim", models: 1, quality: 6, defense: 6)),
                new CombatSituation(DistanceInches: 6f));

            Assert.Multiple(() =>
            {
                Assert.That(report.Volleys, Has.Count.EqualTo(2), "two profiles, two rows");
                Assert.That(report.ExpectedWounds, Is.LessThanOrEqualTo(1f + Tolerance),
                    "cannot deal more wounds than the target had");
                Assert.That(report.DefenderWoundsAfter, Is.GreaterThanOrEqualTo(-Tolerance));
                Assert.That(report.Volleys[1].ExpectedWounds, Is.LessThan(report.Volleys[0].ExpectedWounds),
                    "the second weapon finds less left to kill than the first did");
            });
        }

        [Test]
        public void WeaponRowsAreOrderedStably_WhateverThePoolHandsBack()
        {
            // The live pool is a ConcurrentDictionary (#209), so row order has to be imposed, not taken.
            ArmyListFile attacker = Army(Unit("Mixed", 6, 4, 4,
                Rifle(2, name: "Zeta Gun"), Rifle(2, name: "Alpha Gun"), Rifle(2, name: "Mu Gun")));
            ArmyListFile defender = Army(Unit("Targets", 10, 4, 4));

            for (int run = 0; run < 3; run++)
            {
                CombatReport report = CombatCalculator.Run(attacker, defender, new CombatSituation());
                Assert.That(report.Volleys.Select(volley => volley.Weapon.Name),
                    Is.EqualTo(new[] { "Alpha Gun", "Mu Gun", "Zeta Gun" }));
            }
        }

        [Test]
        public void TheSameQuestionAlwaysGetsTheSameAnswer()
        {
            ArmyListFile attacker = Army(Unit("Shooters", 10, 4, 4, Rifle(10, ap: 1)));
            ArmyListFile defender = Army(Unit("Targets", 10, 4, 4, rules: new[] { "Tough(3)" }));
            var situation = new CombatSituation(DistanceInches: 11f, DefenderInCover: true);

            CombatReport first = CombatCalculator.Run(attacker, defender, situation);
            CombatReport second = CombatCalculator.Run(attacker, defender, situation);

            Assert.Multiple(() =>
            {
                Assert.That(second.ExpectedHits, Is.EqualTo(first.ExpectedHits).Within(Tolerance));
                Assert.That(second.ExpectedWounds, Is.EqualTo(first.ExpectedWounds).Within(Tolerance));
                Assert.That(second.DefenderWoundsAfter, Is.EqualTo(first.DefenderWoundsAfter).Within(Tolerance));
            });
        }

        [Test]
        public void RunningTwiceDoesNotLetTheFirstFightBleedIntoTheSecond()
        {
            // Each run builds its own world; a defender killed in one must be untouched in the next.
            ArmyListFile attacker = Army(Unit("Shooters", 10, 2, 4, Rifle(10, attacks: 3, ap: 3)));
            ArmyListFile defender = Army(Unit("Targets", 3, 4, 6));

            CombatReport first = CombatCalculator.Run(attacker, defender, new CombatSituation());
            CombatReport second = CombatCalculator.Run(attacker, defender, new CombatSituation());

            Assert.That(second.DefenderWoundsBefore, Is.EqualTo(first.DefenderWoundsBefore).Within(Tolerance));
        }

        [Test]
        public void AUnitWithNoRangedWeapons_ReportsNothingRatherThanThrowing()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Brawlers", 5, 4, 4, Blade(5))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(DistanceInches: 12f));

            Assert.Multiple(() =>
            {
                Assert.That(report.Volleys, Is.Empty);
                Assert.That(report.ExpectedWounds, Is.EqualTo(0f).Within(Tolerance));
                Assert.That(report.Notes, Has.Some.Contains("no ranged weapons"));
            });
        }


        // ---- melee ----------------------------------------------------------------------------------

        [Test]
        public void MeleeSwingsTheMeleeWeapons_AndLeavesTheGunsAlone()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Brawlers", 5, 4, 4, Rifle(5), Blade(5))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(Mode: ECombatMode.Melee));

            Assert.Multiple(() =>
            {
                Assert.That(report.Volleys.Select(volley => volley.Weapon.Name), Is.EqualTo(new[] { "Blade" }));
                // 5 blades x 2 attacks on 4+ = 5 hits, half of them saved.
                Assert.That(report.Volleys[0].ExpectedHits, Is.EqualTo(5f).Within(Tolerance));
                Assert.That(report.ExpectedWounds, Is.EqualTo(2.5f).Within(Tolerance));
            });
        }

        [Test]
        public void AFatiguedAttackerOnlyHitsOnSixes()
        {
            CombatSituation melee = new(Mode: ECombatMode.Melee);
            ArmyListFile brawlers = Army(Unit("Brawlers", 5, 4, 4, Blade(5)));
            ArmyListFile targets = Army(Unit("Targets", 10, 4, 4));

            CombatReport fresh = CombatCalculator.Run(brawlers, targets, melee);
            CombatReport tired = CombatCalculator.Run(brawlers, targets, melee with { AttackerFatigued = true });

            Assert.Multiple(() =>
            {
                Assert.That(fresh.Volleys[0].HitRollNeeded, Is.EqualTo(4));
                Assert.That(tired.Volleys[0].HitRollNeeded, Is.EqualTo(6), "fatigue means 6s only");
                Assert.That(tired.Volleys[0].ExpectedHits, Is.EqualTo(10f / 6f).Within(Tolerance));
            });
        }

        // #418: the calculator runs the real stages, so a fatigued charge's 6s add no Furious hits there
        // either. 10 dice: fresh = 5 hits on 4+ plus 10/6 Furious extras; fatigued = only the 10/6 sixes.
        [Test]
        public void AFatiguedFuriousCharger_GetsNoExtraHitsFromItsSixes()
        {
            CombatSituation charge = new(Mode: ECombatMode.Melee, AttackerCharging: true);
            ArmyListFile brawlers = Army(Unit("Brawlers", 5, 4, 4, new[] { "Furious" }, Blade(5)));
            ArmyListFile targets = Army(Unit("Targets", 10, 4, 4));

            CombatReport fresh = CombatCalculator.Run(brawlers, targets, charge);
            CombatReport tired = CombatCalculator.Run(brawlers, targets, charge with { AttackerFatigued = true });

            Assert.Multiple(() =>
            {
                Assert.That(fresh.Volleys[0].ExpectedHits, Is.EqualTo(5f + 10f / 6f).Within(Tolerance),
                    "fresh: Furious adds one hit per natural 6");
                Assert.That(tired.Volleys[0].ExpectedHits, Is.EqualTo(10f / 6f).Within(Tolerance),
                    "fatigued: the 6s hit but don't count as 6s for Furious");
            });
        }

        [Test]
        public void AChargingImpactUnit_LandsItsHitsBeforeAnythingSwings()
        {
            CombatReport charging = CombatCalculator.Run(
                Army(Unit("Ram", 1, 4, 4, new[] { "Impact(6)" }, Blade(1))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(Mode: ECombatMode.Melee, AttackerCharging: true));

            VolleyReport impact = charging.Volleys[0];
            Assert.Multiple(() =>
            {
                Assert.That(impact.Weapon.Name, Is.EqualTo("Impact"), "impact resolves first");
                Assert.That(impact.AttackDice, Is.EqualTo(6f).Within(Tolerance));
                Assert.That(impact.ExpectedHits, Is.EqualTo(5f).Within(Tolerance), "6 dice hitting on 2+");
                Assert.That(impact.ExpectedWounds, Is.EqualTo(2.5f).Within(Tolerance), "half of them saved");
            });
        }

        // #447: Impact(X) is per model - the calculator asks with the stage's own participants and runs the real
        // stage, so a 5-model Impact(1) unit brings 5 dice, and the row says where they came from.
        [Test]
        public void AMultiModelImpactUnit_RollsOneDiePerModel()
        {
            CombatReport charging = CombatCalculator.Run(
                Army(Unit("Riders", 5, 4, 4, new[] { "Impact(1)" }, Blade(5))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(Mode: ECombatMode.Melee, AttackerCharging: true));

            VolleyReport impact = charging.Volleys[0];
            Assert.Multiple(() =>
            {
                Assert.That(impact.Weapon.Name, Is.EqualTo("Impact"));
                Assert.That(impact.AttackDice, Is.EqualTo(5f).Within(Tolerance), "5 models x Impact(1)");
                Assert.That(impact.ExpectedWounds, Is.EqualTo(5f * 5f / 6f * 0.5f).Within(Tolerance));
                Assert.That(impact.HitTags, Does.Contain("5 models x Impact(1)"));
            });
        }

        [Test]
        public void AJoinedHerosImpact_AddsItsDiceToTheHosts()
        {
            UnitFileEntry knights = Unit("Knights", 3, 4, 4, new[] { "Impact(1)" }, Blade(3));
            knights.Id = "host";
            UnitFileEntry hero = Unit("Hero", 1, 4, 4, new[] { "Hero", "Impact(3)" }, Blade(1));
            hero.JoinsUnitId = "host";

            CombatReport charging = CombatCalculator.Run(Army(knights, hero), Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(Mode: ECombatMode.Melee, AttackerCharging: true));

            VolleyReport impact = charging.Volleys[0];
            Assert.Multiple(() =>
            {
                Assert.That(impact.AttackDice, Is.EqualTo(6f).Within(Tolerance), "3 x Impact(1) + the hero's Impact(3)");
                Assert.That(impact.HitTags, Does.Contain("3 models x Impact(1) + 1 model x Impact(3)"));
            });
        }

        // #422: the calculator runs the real ResolveImpactHitsStage, so a fatigued charger's Impact rolls no
        // dice there either ("..., unless this unit is Fatigued") and no Impact row appears.
        [Test]
        public void AFatiguedImpactCharger_GetsNoImpactRow()
        {
            CombatReport tired = CombatCalculator.Run(
                Army(Unit("Ram", 1, 4, 4, new[] { "Impact(6)" }, Blade(1))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(Mode: ECombatMode.Melee, AttackerCharging: true, AttackerFatigued: true));

            Assert.That(tired.Volleys.Select(volley => volley.Weapon.Name), Is.EqualTo(new[] { "Blade" }));
        }

        // #423: the calculator runs the real ParryHitsStage, so a Parry defender's hit-ignore roll prices itself - the
        // hits that landed stay on the row, the save buckets carry what was left after Parry, and the volley's
        // ParrySummary says why (#441 F4: shown as a "Parry" chip whose hover carries the numbers, not as a note).
        [Test]
        public void AParryDefender_IgnoresHitsBeforeTheSaves_AndTheRowSaysSo()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Swords", 4, 4, 4, Blade(4))),
                Army(Unit("Elves", 5, 4, 4, HandWeapon(5, parry: 1))),
                new CombatSituation(Mode: ECombatMode.Melee));

            VolleyReport volley = report.Volleys.Single();
            Assert.Multiple(() =>
            {
                Assert.That(volley.ExpectedHits, Is.EqualTo(4f).Within(Tolerance), "8 attacks at 4+ landed 4 hits");
                Assert.That(volley.Saves.Sum(bucket => bucket.Hits), Is.EqualTo(4f - 4f / 6f).Within(Tolerance),
                    "5 x Parry(1) capped at the 4 hits: 4 dice, 2/3 of a hit ignored before the saves");
                Assert.That(report.ExpectedWounds, Is.EqualTo((4f - 4f / 6f) / 2f).Within(Tolerance), "half of the rest saved");
                Assert.That(volley.Parry, Is.Not.Null);
                Assert.That(volley.Parry!.Describe(), Is.EqualTo("4 dice ignored 0.67 of 4 hits before the saves."));
                Assert.That(volley.Notes.Any(n => n.StartsWith("Parry")), Is.False, "#441 F4: a chip, not a note");
            });
        }

        // #423 B1: one Parry pool per attack, shared across the attacker's weapon profiles (as CombatActionContext does).
        [Test]
        public void ATwoProfileAttacker_SpendsOneParryPoolAcrossBothRows()
        {
            UnitFileEntry beast = Unit("Beast", 1, 4, 4, Blade(1, attacks: 4), Rifle(1, range: 0, attacks: 4, name: "Fangs"));
            CombatReport report = CombatCalculator.Run(
                Army(beast),
                Army(Unit("Elves", 3, 4, 4, HandWeapon(3, parry: 1))),
                new CombatSituation(Mode: ECombatMode.Melee));

            Assert.That(report.Volleys, Has.Count.EqualTo(2));
            Assert.Multiple(() =>
            {
                Assert.That(report.Volleys[0].Parry?.Describe(), Is.EqualTo("2 dice ignored 0.33 of 2 hits before the saves."),
                    "the first profile's 2 hits take 2 of the 3 dice");
                Assert.That(report.Volleys[1].Parry?.Describe(), Is.EqualTo("1 dice ignored 0.17 of 2 hits before the saves."),
                    "the second profile gets the one die left, not a fresh pool");
            });
        }

        [Test]
        public void ANonParryDefender_GetsNoParrySummary()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Swords", 4, 4, 4, Blade(4))),
                Army(Unit("Targets", 5, 4, 4)),
                new CombatSituation(Mode: ECombatMode.Melee));

            Assert.That(report.Volleys.Single().Parry, Is.Null);
            Assert.That(report.Volleys.Single().Notes.Any(n => n.StartsWith("Parry")), Is.False);
        }

        [Test]
        public void WithoutACharge_ThereIsNoImpactRow()
        {
            ArmyListFile ram = Army(Unit("Ram", 1, 4, 4, new[] { "Impact(6)" }, Blade(1)));
            ArmyListFile targets = Army(Unit("Targets", 10, 4, 4));

            CombatReport standing = CombatCalculator.Run(ram, targets,
                new CombatSituation(Mode: ECombatMode.Melee, AttackerCharging: false));

            Assert.That(standing.Volleys.Any(volley => volley.Weapon.Name == "Impact"), Is.False);
        }

        [Test]
        public void AChargerWithNoImpactRule_GetsNoImpactRowEither()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Brawlers", 5, 4, 4, Blade(5))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(Mode: ECombatMode.Melee, AttackerCharging: true));

            Assert.That(report.Volleys.Select(volley => volley.Weapon.Name), Is.EqualTo(new[] { "Blade" }));
        }

        [Test]
        public void MeleeSaysWhatItIsAssuming()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Brawlers", 5, 4, 4, Blade(5))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(Mode: ECombatMode.Melee));

            Assert.That(report.Notes, Has.Some.Contains("Strike-back"),
                "the missing half of a melee must be stated, not silently omitted");
        }

        // #499: Primal / Royal Warrior's "+1 attack with that weapon" on each natural 6 - the Calculator runs the engine's
        // own follow-up batch, so the wounds include it and a note says so. 12 rifles at 4+ into Defense 4: 6 hits and 3
        // wounds; the 2 natural 6s earn 2 attacks -> 1 hit -> 0.5 wounds more. The hit row stays the base volley's.
        [Test]
        public void FollowUpAttacksOnSixes_AreRolledAndCounted()
        {
            ArmyListFile plain = Army(Unit("Raptors", 12, 4, 4, Rifle(12)));
            ArmyListFile primal = Army(Unit("Raptors", 12, 4, 4, new[] { "Primal" }, Rifle(12)));
            primal.RuleDefinitions.Add(BonusAttackOnHitDefinitions.Attacking());
            ArmyListFile targets = Army(Unit("Targets", 20, 4, 4));

            CombatReport without = CombatCalculator.Run(plain, targets, new CombatSituation(DistanceInches: 12f));
            CombatReport with = CombatCalculator.Run(primal, targets, new CombatSituation(DistanceInches: 12f));

            Assert.That(without.ExpectedWounds, Is.EqualTo(3f).Within(Tolerance));
            Assert.That(with.ExpectedWounds, Is.EqualTo(3.5f).Within(Tolerance));
            Assert.That(with.Volleys.Single().ExpectedHits, Is.EqualTo(6f).Within(Tolerance), "the base volley's hits");
            Assert.That(with.Volleys.Single().Notes, Has.Some.Contains("2 follow-up attack(s)"));
            Assert.That(without.Volleys.Single().Notes, Has.None.Contains("follow-up"));
        }

        // #442 (#432): the charge's launch distance is an input now, and it reaches the real stages - so a Ferocious
        // charger's extra hit on each natural 6 appears charging from 7" and not from 5" (or when no distance is given).
        [Test]
        public void ChargeFrom_ReachesTheChargeArms()
        {
            ArmyListFile chargers = Army(Unit("Raiders", 5, 4, 4, new[] { "Ferocious" }, Blade(5, attacks: 3)));
            chargers.RuleDefinitions.Add(RangeConditional36Definitions.ExtraHit("Ferocious"));
            ArmyListFile targets = Army(Unit("Targets", 20, 4, 6));

            float Wounds(float from) => CombatCalculator.Run(chargers, targets,
                new CombatSituation(ECombatMode.Melee, AttackerCharging: true, ChargeFromInches: from)).ExpectedWounds;

            // 15 attacks at 4+ = 7.5 hits, +1/6 per die (2.5) from over 6"; Defense 6 lets 5/6 through.
            Assert.That(Wounds(7f), Is.EqualTo(10f * 5f / 6f).Within(Tolerance));
            Assert.That(Wounds(5f), Is.EqualTo(7.5f * 5f / 6f).Within(Tolerance));
            Assert.That(Wounds(0f), Is.EqualTo(Wounds(5f)).Within(Tolerance), "no distance given: no charge arm");
        }

        // #480 (OPR 3.6.1 "shoots/charges the closest valid target"): the input rides CombatMetadata.IsClosestValidTarget
        // into the real stages - Brutal's extra hit on a 6 appears with the tick (the default) and not without it, for a
        // shot and for a charge; a non-charging swing never carries it; the report names the reader so the screen offers
        // the tick, and a plain attacker reports nothing. (The "a farther target", unticked-charge, "swing" and plain-attacker
        // asserts are controls - they hold without the #480 input; the ticked asserts and the reader name are what fail
        // without it.)
        [Test]
        public void TheClosestTargetInput_ReachesTheRealStages_AndTheReportNamesTheReader()
        {
            ArmyListFile brutes = Army(Unit("Brutes", 10, 4, 4, new[] { "Brutal" }, Rifle(10), Blade(10, attacks: 1)));
            brutes.RuleDefinitions.Add(ClosestTarget361Definitions.ExtraHit());
            ArmyListFile plain = Army(Unit("Shooters", 10, 4, 4, Rifle(10)));
            ArmyListFile targets = Army(Unit("Targets", 20, 4, 6));

            float Wounds(ArmyListFile attacker, CombatSituation situation) =>
                CombatCalculator.Run(attacker, targets, situation).ExpectedWounds;
            var shot = new CombatSituation(DistanceInches: 12f);
            var charge = new CombatSituation(ECombatMode.Melee, AttackerCharging: true);
            var swing = new CombatSituation(ECombatMode.Melee, AttackerCharging: false);

            // 10 dice at 4+ = 5 hits, + 1/6 per die (10/6) at the closest; Defense 6 lets 5/6 through.
            Assert.Multiple(() =>
            {
                Assert.That(Wounds(brutes, shot), Is.EqualTo((5f + 10f / 6f) * 5f / 6f).Within(Tolerance), "shot, ticked");
                Assert.That(Wounds(brutes, shot with { TargetIsClosestValidTarget = false }),
                    Is.EqualTo(5f * 5f / 6f).Within(Tolerance), "shot, a farther target");
                Assert.That(Wounds(brutes, charge), Is.EqualTo((5f + 10f / 6f) * 5f / 6f).Within(Tolerance), "charge");
                Assert.That(Wounds(brutes, charge with { TargetIsClosestValidTarget = false }),
                    Is.EqualTo(5f * 5f / 6f).Within(Tolerance));
                Assert.That(Wounds(brutes, swing), Is.EqualTo(5f * 5f / 6f).Within(Tolerance),
                    "a swing that is not a charge is never at the closest valid target");
                Assert.That(CombatCalculator.Run(brutes, targets, shot).ClosestTargetReaders, Is.EqualTo("Brutal"));
                Assert.That(CombatCalculator.Run(plain, targets, shot).ClosestTargetMatters, Is.False);
            });
        }

        // #480 review (finding 1): the readers are asked for the pane's attack kind - a shooting-only Brutal Gunner offers
        // the tick in the shooting pane and not in the melee pane (charging or not), where its rule can never apply; its
        // wounds there are the same either way. Brutal is offered in both.
        [Test]
        public void TheClosestTargetTick_IsOfferedOnlyForTheAttackKindAReaderCanApplyTo()
        {
            ArmyListFile gunners = Army(Unit("Gunners", 10, 4, 4, new[] { "Brutal Gunner" }, Rifle(10), Blade(10, attacks: 1)));
            gunners.RuleDefinitions.Add(ClosestTarget361Definitions.Gunner());
            ArmyListFile brutes = Army(Unit("Brutes", 10, 4, 4, new[] { "Brutal" }, Rifle(10), Blade(10, attacks: 1)));
            brutes.RuleDefinitions.Add(ClosestTarget361Definitions.ExtraHit());
            ArmyListFile targets = Army(Unit("Targets", 20, 4, 6));
            var shot = new CombatSituation(DistanceInches: 12f);
            var charge = new CombatSituation(ECombatMode.Melee, AttackerCharging: true);

            Assert.Multiple(() =>
            {
                Assert.That(CombatCalculator.Run(gunners, targets, shot).ClosestTargetReaders, Is.EqualTo("Brutal Gunner"));
                Assert.That(CombatCalculator.Run(gunners, targets, charge).ClosestTargetReaders, Is.Null,
                    "shooting only: nothing to offer in the melee pane");
                Assert.That(CombatCalculator.Run(gunners, targets, charge).ExpectedWounds,
                    Is.EqualTo(CombatCalculator.Run(gunners, targets, charge with { TargetIsClosestValidTarget = false })
                        .ExpectedWounds).Within(Tolerance), "precondition: the fact changes nothing in melee");
                Assert.That(CombatCalculator.Run(brutes, targets, shot).ClosestTargetReaders, Is.EqualTo("Brutal"));
                Assert.That(CombatCalculator.Run(brutes, targets, charge).ClosestTargetReaders, Is.EqualTo("Brutal"));
            });
        }

        // #480: the "Defender moved this round" tick covers the #479 family too - a 3.6.1 Guarded defender gets +1 Defense
        // only while unmoved (the same token Artillery reads), and the report offers the tick for it. A PIN, not a #480
        // change: the tick and its token overlay exist since #459 / #479 and this passes without any #480 code.
        [Test]
        public void TheDefenderMovedTick_CoversThe361HaventMovedFamily()
        {
            ArmyListFile shooters = Army(Unit("Shooters", 10, 4, 4, Rifle(10)));
            ArmyListFile guards = Army(Unit("Guards", 10, 4, 4, rules: new[] { "Guarded" }));
            guards.RuleDefinitions.Add(NotMoved361Definitions.PlusDefense());

            CombatReport held = CombatCalculator.Run(shooters, guards, new CombatSituation(DistanceInches: 12f));
            CombatReport moved = CombatCalculator.Run(shooters, guards,
                new CombatSituation(DistanceInches: 12f, DefenderMoved: true));

            Assert.Multiple(() =>
            {
                Assert.That(held.DefenderMovedMatters, Is.True, "Guarded reads MovedThisRound");
                Assert.That(held.ExpectedWounds, Is.EqualTo(5f / 3f).Within(Tolerance), "unmoved: saves on 3+");
                Assert.That(moved.ExpectedWounds, Is.EqualTo(2.5f).Within(Tolerance), "moved: saves on 4+");
            });
        }

        // #442 (#434): Ravage's pre-strike dice run through the real ResolveRavageWoundsStage and get their own row -
        // unsaveable wounds, before the swings.
        [Test]
        public void ARavageUnit_GetsAPreStrikeRow_WithNoSave()
        {
            CombatReport report = CombatCalculator.Run(
                Army(Unit("Brutes", 2, 4, 4, new[] { "Ravage(3)" }, Blade(2))),
                Army(Unit("Knights", 10, 4, 2)),
                new CombatSituation(ECombatMode.Melee, AttackerCharging: true));

            VolleyReport ravage = report.Volleys.Single(v => v.Weapon.Name == "Ravage");
            Assert.Multiple(() =>
            {
                Assert.That(ravage.AttackDice, Is.EqualTo(6f).Within(Tolerance), "2 models x Ravage(3)");
                Assert.That(ravage.ExpectedWounds, Is.EqualTo(1f).Within(Tolerance), "6 dice at 6+, Defense 2 never rolled");
                Assert.That(report.Volleys.ToList().IndexOf(ravage), Is.LessThan(report.Volleys.Count - 1), "before the swings");
            });
        }

        // #424 Assault: one weapon in both reports. The calculator batches through the unit's two pools, so a
        // Heavy Pistol unit volleys at 10" in shooting mode AND swings the same pistols in melee mode - 5 dice on
        // 4+ either way, the same stat line, no split copy and no double count of anything.
        [Test]
        public void AnAssaultPistolUnit_IsVolleyedInBothModes_WithTheSameWeapon()
        {
            WeaponFileEntry pistols = Rifle(5, range: 12, attacks: 1, ap: 1, name: "Heavy Pistol");
            pistols.SpecialRules.Add(new SpecialRuleEntry_Core("Assault"));
            ArmyListFile pistoleers = Army(Unit("Pistoleers", 5, 4, 4, pistols));
            pistoleers.RuleDefinitions.Add(AssaultDefinitions.Assault);

            CombatReport shot = CombatCalculator.Run(pistoleers, Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(DistanceInches: 10f));
            CombatReport swing = CombatCalculator.Run(pistoleers, Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(Mode: ECombatMode.Melee));

            Assert.Multiple(() =>
            {
                Assert.That(shot.Volleys.Select(v => v.Weapon.Name), Is.EqualTo(new[] { "Heavy Pistol" }));
                Assert.That(shot.Volleys[0].InRange, Is.True, "10\" is within the pistol's 12\"");
                Assert.That(shot.Volleys[0].ExpectedHits, Is.EqualTo(2.5f).Within(Tolerance));
                Assert.That(swing.Volleys.Select(v => v.Weapon.Name), Is.EqualTo(new[] { "Heavy Pistol" }),
                    "the melee report swings the same pistols");
                Assert.That(swing.Volleys[0].ExpectedHits, Is.EqualTo(2.5f).Within(Tolerance));
                Assert.That(swing.Volleys[0].Saves.Single().SaveNeeded, Is.EqualTo(5), "Defense 4 + the pistol's AP 1");
            });
        }

        [Test]
        public void APlainPistolUnit_StillHasNoMeleeVolley()
        {
            CombatReport swing = CombatCalculator.Run(
                Army(Unit("Riflemen", 5, 4, 4, Rifle(5, range: 12, name: "Pistol"))),
                Army(Unit("Targets", 10, 4, 4)),
                new CombatSituation(Mode: ECombatMode.Melee));

            Assert.That(swing.Volleys, Is.Empty, "control: without the grant a pistol is not swung");
        }

        // ---- fixture helpers ---------------------------------------------------------------------

        private const float Tolerance = 0.001f;

        private static ArmyListFile Army(params UnitFileEntry[] units) => new ArmyListFile
        {
            Name = "Sandbox",
            Faction = "Test",
            Units = new List<UnitFileEntry>(units),
        };

        private static UnitFileEntry Unit(string name, int models, int quality, int defense,
            params WeaponFileEntry[] weapons)
            => Unit(name, models, quality, defense, null, weapons);

        private static UnitFileEntry Unit(string name, int models, int quality, int defense,
            string[]? rules, params WeaponFileEntry[] weapons) => new UnitFileEntry
            {
                Name = name,
                ModelCount = models,
                Quality = quality,
                Defense = defense,
                PointCost = 100,
                Weapons = new List<WeaponFileEntry>(weapons),
                SpecialRules = (rules ?? System.Array.Empty<string>()).Select(ToEntry).ToList(),
            };

        // "Tough(3)" -> the numeric entry the army file would carry; a bare name -> the plain one.
        private static SpecialRuleEntry ToEntry(string rule)
        {
            int open = rule.IndexOf('(');
            if (open < 0)
            {
                return new SpecialRuleEntry_Core(rule);
            }

            string name = rule[..open];
            int value = int.Parse(rule[(open + 1)..rule.IndexOf(')')]);
            return new SpecialRuleEntry_CoreNumeric(name, value);
        }

        // Quantity is the unit's TOTAL copies (they are dealt round-robin across models), so a weapon
        // for every model in a 10-model unit is Quantity 10.
        private static WeaponFileEntry Rifle(int quantity, int range = 24, int attacks = 1, int ap = 0,
            string name = "Rifle") => new WeaponFileEntry
            {
                Name = name,
                Quantity = quantity,
                RangeInches = range,
                Attacks = attacks,
                ArmorPenetration = ap,
            };

        private static WeaponFileEntry Blade(int quantity, int attacks = 2, int ap = 0)
            => Rifle(quantity, range: 0, attacks: attacks, ap: ap, name: "Blade");

        // #423: the AoF Hand Weapon shape - a melee weapon entry carrying Parry(X) as the book writes it.
        private static WeaponFileEntry HandWeapon(int quantity, int parry)
        {
            WeaponFileEntry weapon = Rifle(quantity, range: 0, attacks: 1, name: "Hand Weapon");
            weapon.SpecialRules.Add(new SpecialRuleEntry_CoreNumeric("Parry", parry));
            return weapon;
        }
    }
}
