using System.Collections.Generic;
using System.Linq;
using FDG.ArmyBuilding;
using FDG.SaveLoad;
using NUnit.Framework;

namespace FDG.Tests;

// #461 — a chosen Replace whose target is absent compiles to nothing at 0 pts. The compiler already names the
// pick (UnappliedReplace, #438 D3); these pin the two things built on it: whether a section can EVER apply on its
// unit (asked of the compiler itself, loadout by loadout), and the validator line that makes the pick loud.
[TestFixture]
public class DeadUpgradePicksTests
{
    private static WeaponFileEntry W(string name, int quantity = 1) => new() { Name = name, Quantity = quantity };

    private static UpgradeSection Replace(string id, string label, UpgradeAffects affects, string[] targets,
        params UpgradeOption[] options)
    {
        var section = new UpgradeSection
        {
            Id = id, Label = label, Variant = UpgradeVariant.Replace, Affects = affects, Targets = targets.ToList(),
        };
        section.Options.AddRange(options);
        return section;
    }

    private static UpgradeOption Gain(string id, int cost, params string[] weapons)
    {
        var option = new UpgradeOption { Id = id, Label = string.Join(", ", weapons), Cost = cost };
        option.WeaponsGained.AddRange(weapons.Select(w => W(w)));
        return option;
    }

    // The Battle Brothers Pathfinder Bikers shape as OPR 3.6.0 publishes it (verbatim structure; the importer now
    // corrects the real one - OprDataCorrections - so this is the surviving specimen): the sergeant swap wants
    // a Heavy Rifle AND a Hand Weapon, but every option that buys a Heavy Rifle turns the Hand Weapon into a
    // Strike, and the one swap that brings the Hand Weapon back takes the Heavy Rifle with it.
    private static BookFile Bikers() => new()
    {
        Name = "B",
        Units =
        {
            new RosterUnit
            {
                Id = "bikers", Name = "Pathfinder Bikers", Quality = 3, Defense = 3, BaseModelCount = 3,
                MinModels = 3, MaxModels = 3, BasePointCost = 150,
                Weapons = { W("Assault Grenade Launcher", 3), W("Hand Weapon", 3) },
                Sections =
                {
                    Replace("all", "Replace all Assault Grenade Launchers and Hand Weapons", UpgradeAffects.All,
                        new[] { "Assault Grenade Launchers", "Hand Weapons" },
                        Gain("rifle", 10, "Grenade Launcher", "Heavy Rifle", "Strike"),
                        Gain("pistol", 20, "Assault Grenade Launcher", "Heavy Pistol")),
                    Replace("back", "Replace all Heavy Rifles and Strikes", UpgradeAffects.All,
                        new[] { "Heavy Rifles", "Strikes" },
                        Gain("hw", 5, "Heavy Pistol", "Hand Weapon")),
                    Replace("sgt", "Replace one Heavy Rifle and Hand Weapon", UpgradeAffects.One,
                        new[] { "Heavy Rifle", "Hand Weapon" },
                        Gain("sgt", 5, "Sgt. Heavy Pistol", "Sgt. Hand Weapon")),
                    Replace("sgtpistol", "Replace Sgt. Heavy Pistol", UpgradeAffects.One,
                        new[] { "Sgt. Heavy Pistol" },
                        Gain("plasma", 5, "Plasma Pistol")),
                    Replace("one", "Replace one Heavy Rifle", UpgradeAffects.One, new[] { "Heavy Rifle" },
                        Gain("melta", 15, "Fusion Rifle")),
                    Replace("any", "Replace any Hand Weapon", UpgradeAffects.Any, new[] { "Hand Weapon" },
                        Gain("sword", 5, "Energy Sword")),
                },
            },
        },
    };

    private static UpgradeChoice Pick(string section, string option, int count = 1) =>
        new() { SectionId = section, OptionId = option, Count = count };

    private static IReadOnlyList<ListIssue> Check(BookFile book, params UpgradeChoice[] choices)
    {
        var unit = new BuilderUnit { RosterUnitId = book.Units[0].Id, ModelCount = book.Units[0].BaseModelCount };
        unit.Choices.AddRange(choices);
        var list = new BuilderList { PointsLimit = 100000 };
        list.Units.Add(unit);
        return ListValidator.Validate(book, list, ListCompiler.Compile(book, list));
    }

    private static ReplaceReach Reach(BookFile book, string sectionId) =>
        DeadUpgradePicks.Reach(book, book.Units[0], book.Units[0].Sections.Single(s => s.Id == sectionId));

    [Test]
    public void Reach_TellsBaseFromBoughtFromNever()
    {
        BookFile book = Bikers();
        Assert.Multiple(() =>
        {
            Assert.That(Reach(book, "all"), Is.EqualTo(ReplaceReach.Base));
            Assert.That(Reach(book, "any"), Is.EqualTo(ReplaceReach.Base));
            Assert.That(Reach(book, "back"), Is.EqualTo(ReplaceReach.WithOtherPicks), "needs the rifle option");
            Assert.That(Reach(book, "one"), Is.EqualTo(ReplaceReach.WithOtherPicks));
            Assert.That(Reach(book, "sgt"), Is.EqualTo(ReplaceReach.Never),
                "both targets exist on the unit, never on the same loadout");
            Assert.That(Reach(book, "sgtpistol"), Is.EqualTo(ReplaceReach.Never),
                "its only source is a section that can never apply");
        });
    }

    [Test]
    public void NeverApplicable_ListsTheDeadSections_AndNothingElse()
    {
        IReadOnlyList<DeadReplaceSection> dead = DeadUpgradePicks.NeverApplicable(Bikers());

        Assert.That(dead.Select(d => d.SectionId), Is.EqualTo(new[] { "sgt", "sgtpistol" }));
        Assert.That(dead[0].ToString(), Is.EqualTo(
            "B / Pathfinder Bikers: 'Replace one Heavy Rifle and Hand Weapon' can never apply " +
            "(no loadout holds Heavy Rifle and Hand Weapon)"));
    }

    [Test]
    public void StrippedByAnotherPick_NamesThePickThatTakesTheTarget()
    {
        IReadOnlyList<StrippedReplaceSection> stripped = DeadUpgradePicks.StrippedByAnotherPick(Bikers());

        // "Replace any Hand Weapon" works on the base loadout and dies with either all-swap.
        Assert.That(stripped.Where(s => s.SectionLabel == "Replace any Hand Weapon").Select(s => s.StrippedByLabel),
            Is.EquivalentTo(new[]
            {
                "Replace all Assault Grenade Launchers and Hand Weapons -> Grenade Launcher, Heavy Rifle, Strike",
                "Replace all Assault Grenade Launchers and Hand Weapons -> Assault Grenade Launcher, Heavy Pistol",
            }));
        Assert.That(stripped.Any(s => s.SectionLabel == "Replace one Heavy Rifle and Hand Weapon"), Is.False,
            "a never-applicable section is the other list's business");
    }

    [Test]
    public void APickThatCanNeverLand_IsAnError_OnItsUnit()
    {
        IReadOnlyList<ListIssue> issues = Check(Bikers(), Pick("all", "rifle"), Pick("sgt", "sgt"));

        ListIssue issue = issues.Single();
        Assert.That(issue.Severity, Is.EqualTo(ListIssueSeverity.Error));
        Assert.That(issue.UnitIndex, Is.EqualTo(0));
        Assert.That(issue.Message, Is.EqualTo(
            "Pathfinder Bikers: 'Replace one Heavy Rifle and Hand Weapon -> Sgt. Heavy Pistol, Sgt. Hand Weapon' " +
            "not applied (needs 1 more Hand Weapon). No loadout of this unit has it - remove the pick."));
        Assert.That(issue.Message.All(c => c < 0x80), Is.True, "ASCII");
    }

    [Test]
    public void APickAnotherPickConsumed_IsAWarning()
    {
        // The swap back to Hand Weapons takes every Heavy Rifle, so the specialist rifle swap has nothing left.
        IReadOnlyList<ListIssue> issues = Check(Bikers(), Pick("all", "rifle"), Pick("back", "hw"), Pick("one", "melta"));

        ListIssue issue = issues.Single();
        Assert.That(issue.Severity, Is.EqualTo(ListIssueSeverity.Warning));
        Assert.That(issue.Message, Is.EqualTo(
            "Pathfinder Bikers: 'Replace one Heavy Rifle -> Fusion Rifle' not applied (needs 1 more Heavy Rifle). " +
            "It costs 0 pts and changes nothing."));
    }

    [Test]
    public void AStepperThatLandedInPart_IsAWarning_ForTheShortfall()
    {
        // Three Hand Weapons, five asked for: three land and are charged, two are reported.
        IReadOnlyList<ListIssue> issues = Check(Bikers(), Pick("any", "sword", 5));

        ListIssue issue = issues.Single();
        Assert.That(issue.Severity, Is.EqualTo(ListIssueSeverity.Warning));
        Assert.That(issue.Message, Does.Contain("needs 2 more Hand Weapon"));
    }

    [Test]
    public void PicksThatLand_RaiseNothing()
    {
        Assert.That(Check(Bikers(), Pick("all", "rifle"), Pick("one", "melta")), Is.Empty);
        Assert.That(Check(Bikers(), Pick("any", "sword", 3)), Is.Empty);
    }

    // A wrong Error is worse than a missed one: past the loadout budget the answer is "reachable".
    [Test]
    public void Reach_GivesUpTowardReachable_WhenTheLoadoutSpaceIsTooLarge()
    {
        BookFile book = Bikers();
        RosterUnit roster = book.Units[0];
        for (int i = 0; i < 14; i++)
            roster.Sections.Add(Replace($"feed{i}", $"Feed {i}", UpgradeAffects.All, new[] { "Hand Weapons" },
                Gain("a", 0, "Heavy Rifle"), Gain("b", 0, "Heavy Rifle")));

        Assert.That(Reach(book, "sgt"), Is.EqualTo(ReplaceReach.WithOtherPicks));
    }
}
