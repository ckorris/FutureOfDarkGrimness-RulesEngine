using FDG.ArmyBuilding;
using NUnit.Framework;

namespace FDG.Tests;

// #461: the importer's deliberate departures from Army Forge data (OprDataCorrections), on a synthetic book of
// the Pathfinder Bikers shape - the foot unit and the bikers share one package, as they do in OPR's data.
[TestFixture]
public class OprDataCorrectionsTests
{
    private static string Book(string sergeantTargets) => $$"""
    {
      "name": "Test Brothers", "versionString": "3.6.0",
      "units": [
        { "id": "foot", "name": "Pathfinders", "size": 5, "cost": 100, "quality": 4, "defense": 4,
          "weapons": [ { "name": "Heavy Rifle", "count": 5, "range": 18, "attacks": 1 },
                       { "name": "Hand Weapon", "count": 5, "attacks": 1 } ],
          "upgrades": ["SGT"] },
        { "id": "bike", "name": "Test Pathfinder Bikers", "size": 3, "cost": 185, "quality": 4, "defense": 4,
          "weapons": [ { "name": "Assault Grenade Launcher", "count": 3, "range": 12, "attacks": 1 },
                       { "name": "Hand Weapon", "count": 3, "attacks": 1 } ],
          "upgrades": ["BIKE", "SGT"] }
      ],
      "upgradePackages": [
        { "uid": "BIKE", "sections": [
          { "uid":"all", "label":"Replace all Assault Grenade Launchers and Hand Weapons", "variant":"replace",
            "affects":{"type":"all"}, "targets":["Assault Grenade Launchers","Hand Weapons"],
            "options":[ { "uid":"rifle", "label":"Grenade Launcher, Heavy Rifle, Strike", "cost":10, "gains":[
              {"type":"ArmyBookWeapon","name":"Grenade Launcher","count":1,"range":24,"attacks":1},
              {"type":"ArmyBookWeapon","name":"Heavy Rifle","count":1,"range":18,"attacks":1},
              {"type":"ArmyBookWeapon","name":"Strike","count":1,"attacks":1} ] } ] } ] },
        { "uid": "SGT", "sections": [
          { "uid":"KdpDRSHe", "label":"Replace one Heavy Rifle and Hand Weapon", "variant":"replace",
            "targets":[{{sergeantTargets}}],
            "options":[ { "uid":"sgt", "label":"Sgt. Heavy Pistol, Sgt. Hand Weapon", "cost":5, "gains":[
              {"type":"ArmyBookWeapon","name":"Sgt. Heavy Pistol","count":1,"range":9,"attacks":1},
              {"type":"ArmyBookWeapon","name":"Sgt. Hand Weapon","count":1,"attacks":1} ] } ] } ] }
      ]
    }
    """;

    private const string Published = "\"Heavy Rifle\",\"Hand Weapon\"";

    private static UpgradeSection Sergeant(BookFile book, string unitId) =>
        book.Units.Single(u => u.Id == unitId).Sections.Single(s => s.Id == "KdpDRSHe");

    [Test]
    public void TheBikersSergeantSwap_IsRetargeted_AndTheFootUnitsIsNot()
    {
        var warnings = new List<string>();
        BookFile book = OprBookImporter.Import(Book(Published), "src", "lic", warnings.Add);

        UpgradeSection bikers = Sergeant(book, "bike");
        Assert.That(bikers.Targets, Is.EqualTo(new[] { "Heavy Rifle", "Strike" }));
        Assert.That(bikers.Label, Is.EqualTo("Replace one Heavy Rifle and Strike"));

        UpgradeSection foot = Sergeant(book, "foot");
        Assert.That(foot.Targets, Is.EqualTo(new[] { "Heavy Rifle", "Hand Weapon" }), "same package, right for this unit");
        Assert.That(foot.Label, Is.EqualTo("Replace one Heavy Rifle and Hand Weapon"));

        Assert.That(warnings.Where(w => w.StartsWith("Corrected OPR data:")), Is.EqualTo(new[]
        {
            "Corrected OPR data: Test Pathfinder Bikers 'Replace one Heavy Rifle and Hand Weapon' -> " +
            "'Replace one Heavy Rifle and Strike' (no loadout of the unit holds the published targets).",
        }));
    }

    [Test]
    public void TheCorrectedSwap_CanLand()
    {
        BookFile book = OprBookImporter.Import(Book(Published), "src", "lic");

        Assert.That(DeadUpgradePicks.NeverApplicable(book), Is.Empty);
    }

    // If OPR changes the section, the correction must not write over the new data.
    [Test]
    public void ASectionThatNoLongerReadsAsPublished_IsLeftAlone()
    {
        var warnings = new List<string>();
        BookFile book = OprBookImporter.Import(Book("\"Heavy Pistol\",\"Hand Weapon\""), "src", "lic", warnings.Add);

        Assert.That(Sergeant(book, "bike").Targets, Is.EqualTo(new[] { "Heavy Pistol", "Hand Weapon" }));
        Assert.That(warnings.Where(w => w.StartsWith("Corrected OPR data:")), Is.Empty);
    }
}
