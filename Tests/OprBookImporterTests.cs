using System.Collections.Generic;
using System.Linq;
using FDG.ArmyBuilding;
using FDG.Rules.Definitions;
using FDG.Rules.Foundation;
using FDG.SaveLoad;
using NUnit.Framework;

namespace FDG.Tests;

// #153 (P0b) — the OPR Army Forge JSON → BookFile mapping, on a small synthetic book (our own, not OPR data):
// stat/cost mapping, AP folded into ArmorPenetration, a string-typed rating tolerated, replace/any section
// semantics, and an item gain flattened into its bundled rule. Then the imported book compiles as expected.
[TestFixture]
public class OprBookImporterTests
{
    // Minimal OPR-shaped JSON. "Tough":"3" is a string on purpose — OPR types ratings loosely and the importer
    // must not throw on it.
    private const string OprJson = """
    {
      "name": "Test Legion", "versionString": "9.9",
      "units": [
        { "id": "u1", "name": "Grunts", "size": 5, "cost": 100, "quality": 4, "defense": 4,
          "weapons": [
            { "name": "Blaster", "count": 5, "range": 24, "attacks": 1, "specialRules": [{"name":"AP","rating":1}] },
            { "name": "Claw", "count": 5, "range": null, "attacks": 2, "specialRules": [] }
          ],
          "rules": [ {"name":"Tough","rating":"3"} ],
          "items": [ {"name":"Combat Shields","count":5,"content":[{"type":"ArmyBookRule","name":"Shield Wall"}]} ],
          "upgrades": ["P1"] }
      ],
      "upgradePackages": [
        { "uid": "P1", "sections": [
          { "id":"s1", "label":"Replace any Blaster", "variant":"replace", "affects":{"type":"any"}, "targets":["Blaster"],
            "options":[
              { "id":"o1", "label":"Heavy Blaster", "cost":10, "gains":[
                {"type":"ArmyBookWeapon","name":"Heavy Blaster","count":1,"range":30,"attacks":1,"specialRules":[{"name":"AP","rating":2}]},
                {"type":"ArmyBookItem","name":"Targeter","content":[{"type":"ArmyBookRule","name":"Reliable"}]}
              ] }
            ] }
        ] }
      ]
    }
    """;

    private static BookFile Import() => OprBookImporter.Import(OprJson, "TestSource", "CC-BY-SA 4.0");

    // #378: the game-system slug rides the book (and compiled armies copy it); absent stays null,
    // which every consumer reads as Grimdark Future - pre-#378 snapshots must not change meaning.
    [Test]
    public void Import_StampsGameSystemSlug_AbsentStaysNull()
    {
        string json = """{"name":"Fantasy Book","versionString":"3.6.0","gameSystemSlug":"age-of-fantasy","units":[]}""";
        Assert.That(OprBookImporter.Import(json, "src", "lic").GameSystem, Is.EqualTo(GameSystems.AgeOfFantasy));
        Assert.That(Import().GameSystem, Is.Null, "no gameSystemSlug in the JSON leaves the field null (= GDF)");
    }

    [Test]
    public void Compile_CopiesGameSystemOntoArmy()
    {
        string json = """{"name":"Fantasy Book","versionString":"3.6.0","gameSystemSlug":"age-of-fantasy","units":[]}""";
        BookFile book = OprBookImporter.Import(json, "src", "lic");
        BuiltArmyFile army = ListCompiler.Compile(book, new BuilderList { BookName = book.Name });
        Assert.That(army.GameSystem, Is.EqualTo(GameSystems.AgeOfFantasy));

        BuiltArmyFile legacy = ListCompiler.Compile(Import(), new BuilderList { BookName = "Test Legion" });
        Assert.That(legacy.GameSystem, Is.Null, "a system-less book compiles a system-less (= GDF) army");
    }

    [Test]
    public void Import_AsciiFoldsBookText()
    {
        // Game text is ASCII-only (CLAUDE.md): the font atlas has no glyphs beyond Latin-1, so OPR's
        // typographic characters must fold at import. Corpus-verbatim shapes: the em-dash, curly quotes,
        // and the i-macron (Alien Hives). The curly DOUBLE quotes are the treacherous case — they fold to
        // '"', so the fold must run on parsed string values, never on the raw JSON text (folding raw text
        // would inject an unescaped quote and corrupt the document — 29/47 corpus books hit exactly that).
        // Truly unfoldable characters warn instead of mangling.
        // (#437: one unit, so the book is not read as a 0-unit Army Forge parent entry, which warns.)
        string json = """{"name":"Kī’s “Legion” — Elite","versionString":"1.0","units":[{"id":"u","name":"U","size":1,"cost":1,"bases":{"round":"25"}}]}""";
        var warnings = new List<string>();

        BookFile book = OprBookImporter.Import(json, "src", "lic", warnings.Add);

        Assert.That(book.Name, Is.EqualTo("Ki's \"Legion\" - Elite"));
        Assert.That(warnings, Is.Empty);

        Assert.That(OprBookImporter.AsciiFold("世"), Is.EqualTo("世"),
            "an unfoldable character is preserved, not mangled");
        var leftoverWarnings = new List<string>();
        OprBookImporter.AsciiFold("世", leftoverWarnings.Add);
        Assert.That(leftoverWarnings, Has.Count.EqualTo(1));
    }

    [Test]
    public void Import_MapsUnitStats_AndStampsAttribution()
    {
        BookFile book = Import();
        Assert.That(book.Name, Is.EqualTo("Test Legion"));
        Assert.That(book.Version, Is.EqualTo("OPR v9.9"));
        Assert.That(book.Source, Is.EqualTo("TestSource"));
        Assert.That(book.License, Is.EqualTo("CC-BY-SA 4.0"));

        RosterUnit grunts = book.Units.Single();
        Assert.That(grunts.BaseModelCount, Is.EqualTo(5));
        Assert.That(grunts.Quality, Is.EqualTo(4));
        Assert.That(grunts.Defense, Is.EqualTo(4));
        Assert.That(grunts.BasePointCost, Is.EqualTo(100));
    }

    [Test]
    public void Import_FoldsAP_KeepsOtherRules_AndToleratesStringRating()
    {
        RosterUnit grunts = Import().Units.Single();

        WeaponFileEntry blaster = grunts.Weapons.Single(w => w.Name == "Blaster");
        Assert.That(blaster.ArmorPenetration, Is.EqualTo(1)); // AP folded out of specialRules
        Assert.That(blaster.SpecialRules, Is.Empty);
        Assert.That(blaster.Quantity, Is.EqualTo(5));

        WeaponFileEntry claw = grunts.Weapons.Single(w => w.Name == "Claw");
        Assert.That(claw.RangeInches, Is.EqualTo(0)); // melee (null range → 0)

        // Tough(3) survives despite the rating arriving as the string "3".
        Assert.That(grunts.Rules, Has.One.EqualTo(new SpecialRuleEntry_CoreNumeric("Tough", 3)));
    }

    // #197 P17: a NON-numeric rating is a TEXT argument (Spawn's "Spores [5]" names the unit it places),
    // kept as a coreText entry - flattening it to the bare name is how Spawn shipped dead.
    [Test]
    public void Import_KeepsATextRating_AsATextEntry()
    {
        const string json = """
        {
          "name": "Spawners", "versionString": "9.9",
          "units": [
            { "id": "u1", "name": "Beast", "size": 1, "cost": 100, "quality": 4, "defense": 4,
              "weapons": [], "rules": [ {"name":"Spawn","rating":"Spores [5]"} ], "items": [], "upgrades": [] }
          ]
        }
        """;

        BookFile book = OprBookImporter.Import(json, "src", "lic");

        Assert.That(book.Units.Single().Rules.Single(),
            Is.EqualTo(new SpecialRuleEntry_Text("Spawn", "Spores [5]")));
    }

    [Test]
    public void Import_MapsUnitItems_WithNameAndRules()
    {
        ItemEntry shields = Import().Units.Single().Items.Single();
        Assert.That(shields.Name, Is.EqualTo("Combat Shields"));
        Assert.That(shields.Quantity, Is.EqualTo(5));
        Assert.That(shields.Rules, Has.One.EqualTo(new SpecialRuleEntry_Core("Shield Wall")));
    }

    [Test]
    public void Import_MapsSection_AndKeepsItemGainNamed()
    {
        UpgradeSection section = Import().Units.Single().Sections.Single();
        Assert.That(section.Variant, Is.EqualTo(UpgradeVariant.Replace));
        Assert.That(section.Affects, Is.EqualTo(UpgradeAffects.Any));
        Assert.That(section.Targets, Is.EqualTo(new[] { "Blaster" }));

        UpgradeOption option = section.Options.Single();
        Assert.That(option.Cost, Is.EqualTo(10));
        Assert.That(option.WeaponsGained.Single().Name, Is.EqualTo("Heavy Blaster"));
        Assert.That(option.WeaponsGained.Single().ArmorPenetration, Is.EqualTo(2));
        // The "Targeter" item keeps its name (for display + Replace targeting), carrying its rule.
        ItemEntry targeter = option.ItemsGained.Single();
        Assert.That(targeter.Name, Is.EqualTo("Targeter"));
        Assert.That(targeter.Rules, Has.One.EqualTo(new SpecialRuleEntry_Core("Reliable")));
    }

    // #219: when OPR omits the flat `cost` scalar, the real price lives in a per-unit `costs` array keyed by
    // unit id - the SAME shared option costs 10 pts on one hero and 5 on another. The importer must read this
    // unit's entry, not treat the option as free. A genuinely uncosted option (no cost, no costs) stays flagged.
    // #261 extends this with the case #219 never covered: both keys present and DISAGREEING ("holo"), which
    // is the common shape (3314 of the corpus's 8434 pairs) - and the one the original flat-first order got
    // wrong. "generic" pins the fallback when a unit has no per-unit entry at all.
    private const string PerUnitCostJson = """
    {
      "name": "Cost Legion", "versionString": "3.6.0",
      "units": [
        { "id": "noble",   "name": "Noble",   "size": 1, "cost": 45, "quality": 3, "defense": 4, "upgrades": ["P1"] },
        { "id": "protector","name": "Protector","size": 1, "cost": 35, "quality": 4, "defense": 5, "upgrades": ["P1"] }
      ],
      "upgradePackages": [
        { "uid": "P1", "sections": [
          { "id":"s1", "label":"Wargear",
            "options":[
              { "id":"pistol", "label":"Master Laser Pistol",
                "costs":[ {"cost":10,"unitId":"noble"}, {"cost":5,"unitId":"protector"} ] },
              { "id":"holo", "label":"Hologram Field", "cost":65,
                "costs":[ {"cost":30,"unitId":"noble"}, {"cost":15,"unitId":"protector"} ] },
              { "id":"onlynoble", "label":"Noble's Own", "costs":[ {"cost":20,"unitId":"noble"} ] },
              { "id":"generic", "label":"Generic Only", "cost":40 },
              { "id":"free", "label":"Trinket", "cost":0 },
              { "id":"mystery", "label":"Unknowable" }
            ] }
        ] }
      ]
    }
    """;

    [Test]
    public void Import_ResolvesPerUnitOptionCost_FromCostsArray()
    {
        BookFile book = OprBookImporter.Import(PerUnitCostJson, "src", "lic");
        UpgradeOption Opt(string unitName, string id) =>
            book.Units.Single(u => u.Name == unitName).Sections.Single().Options.Single(o => o.Id == id);

        // Same option, different price per unit - and neither is "unpriced".
        Assert.That(Opt("Noble", "pistol").Cost, Is.EqualTo(10));
        Assert.That(Opt("Noble", "pistol").CostUnpriced, Is.False);
        Assert.That(Opt("Protector", "pistol").Cost, Is.EqualTo(5));
        Assert.That(Opt("Protector", "pistol").CostUnpriced, Is.False);

        // Explicit 0 stays free; an option with neither cost nor costs stays flagged unpriced.
        Assert.That(Opt("Noble", "free").CostUnpriced, Is.False);
        Assert.That(Opt("Noble", "mystery").CostUnpriced, Is.True);
        Assert.That(Opt("Noble", "mystery").Cost, Is.EqualTo(0));
    }

    // #197 (Darkborn): OPR 3.5 used the bare name "Darkborn" for two different rules across armies, and the
    // importer routed it to the catalog's disambiguated variants by army name. #432: 3.6 has one Darkborn, so the
    // bare name is kept at every rule-reference site (unit, weapon, upgrade option).
    private const string DarkbornJson = """
    {
      "name": "%ARMY%", "versionString": "1.0",
      "units": [
        { "id": "u1", "name": "Reaver", "size": 1, "cost": 50, "quality": 3, "defense": 3,
          "weapons": [ {"name":"Blade","count":1,"range":null,"attacks":2,"specialRules":[{"name":"Darkborn"}]} ],
          "rules": [ {"name":"Darkborn"} ],
          "upgrades": ["P1"] }
      ],
      "upgradePackages": [
        { "uid": "P1", "sections": [
          { "id":"s1", "label":"Blessing", "variant":"upgrade", "affects":{"type":"all"},
            "options":[ { "id":"o1", "label":"Dark Gift", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Darkborn"}] } ] }
        ] }
      ]
    }
    """;

    // #432: OPR 3.6 prints one Darkborn for both Dark Brothers books ("...that enemy unit gets -4"/-2" range to a
    // min. of 6""), defined under the bare name in the GDF supplement, so the importer no longer rewrites it to the
    // catalog's 3.5 "Darkborn (Defensive)" / "Darkborn (Offensive)" (those stay for old army files until #436).
    [TestCase("Dark Brothers")]
    [TestCase("Dark Prime Brothers")]
    [TestCase("Some Other Legion")]
    public void Import_KeepsTheBareDarkbornName_AtEverySite(string army)
    {
        BookFile book = OprBookImporter.Import(DarkbornJson.Replace("%ARMY%", army), "src", "lic");
        RosterUnit reaver = book.Units.Single();
        var bare = new SpecialRuleEntry_Core("Darkborn");

        Assert.That(reaver.Rules, Has.One.EqualTo(bare), "unit-level Darkborn keeps its 3.6 name");
        Assert.That(reaver.Weapons.Single().SpecialRules, Has.One.EqualTo(bare), "weapon-level too");
        Assert.That(reaver.Sections.Single().Options.Single().RulesGained, Has.One.EqualTo(bare),
            "upgrade-gained too");
        Assert.That(book.Units.SelectMany(u => u.Rules).Select(r => r.PrintableName),
            Has.None.StartsWith("Darkborn ("), "no 3.5 variant name is introduced");
    }

    // #197 P8: the same reuse, six armies wide in 3.5 - four books said the picked enemy "counts as being in
    // Dangerous Terrain once (next time the effect would apply)"; Lust Disciples and War Disciples said it
    // "must immediately take a Dangerous Terrain test", renamed to "(Immediate)". #434: 3.6 prints the deferred
    // text in all six, so the importer renames nothing. The references sit on a wargear item gained from an
    // upgrade, which is the site this fixture uses.
    private const string TerrainDebuffJson = """
    {
      "name": "%ARMY%", "versionString": "1.0",
      "units": [
        { "id": "u1", "name": "Sorcerer", "size": 1, "cost": 50, "quality": 3, "defense": 3,
          "upgrades": ["P1"] }
      ],
      "upgradePackages": [
        { "uid": "P1", "sections": [
          { "id":"s1", "label":"Upgrade with", "variant":"upgrade", "affects":{"type":"all"},
            "options":[ { "id":"o1", "label":"Summoned Tendrils", "cost":35, "gains":[
              {"type":"ArmyBookItem","name":"Summoned Tendrils",
               "content":[{"type":"ArmyBookRule","name":"Dangerous Terrain Debuff"}]}
            ] } ] }
        ] }
      ]
    }
    """;

    // #434: OPR 3.6 prints the deferred Dangerous Terrain Debuff in all six books, so no army is renamed any more
    // (3.5 renamed Lust / War Disciples' immediate variant to "Dangerous Terrain Debuff (Immediate)").
    [TestCase("Lust Disciples", "Dangerous Terrain Debuff")]
    [TestCase("War Disciples", "Dangerous Terrain Debuff")]
    [TestCase("Change Disciples", "Dangerous Terrain Debuff")]
    [TestCase("Havoc Brothers", "Dangerous Terrain Debuff")]
    [TestCase("Plague Disciples", "Dangerous Terrain Debuff")]
    [TestCase("Goblin Reclaimers", "Dangerous Terrain Debuff")]
    public void Import_DisambiguatesDangerousTerrainDebuff_ByArmy(string army, string expected)
    {
        BookFile book = OprBookImporter.Import(TerrainDebuffJson.Replace("%ARMY%", army), "src", "lic");

        ItemEntry item = book.Units.Single().Sections.Single().Options.Single().ItemsGained.Single();

        Assert.That(item.Rules, Has.One.EqualTo(new SpecialRuleEntry_Core(expected)),
            $"{army} prints the deferred wording in 3.6");
    }

    // Every bases variant observed in the real books: round number, round oval "WxH", round "none" with a
    // square fallback, both empty, and the field absent entirely.
    private const string BasesJson = """
    {
      "name": "Bases", "versionString": "1",
      "units": [
        { "id":"a", "name":"A", "size":1, "cost":10, "quality":4, "defense":4, "bases":{"round":"32","square":"30"} },
        { "id":"b", "name":"B", "size":1, "cost":10, "quality":4, "defense":4, "bases":{"round":"120x92","square":"100x60"} },
        { "id":"c", "name":"C", "size":1, "cost":10, "quality":4, "defense":4, "bases":{"round":"none","square":"175x125"} },
        { "id":"f", "name":"F", "size":1, "cost":10, "quality":4, "defense":4, "bases":{"round":"60x35","square":""} },
        { "id":"d", "name":"D", "size":1, "cost":10, "quality":4, "defense":4, "bases":{"round":"","square":""} },
        { "id":"e", "name":"E", "size":1, "cost":10, "quality":4, "defense":4 }
      ],
      "upgradePackages": []
    }
    """;

    [Test]
    public void Import_MapsBaseSizes_RoundOvalSquareFallbackAndDefault()
    {
        const float MmPerInch = 25.4f;
        var units = OprBookImporter.Import(BasesJson, "TestSource", "CC-BY-SA 4.0").Units;
        BaseFileEntry Base(string id) => units.Single(u => u.Id == id).Base;

        // round "32" → 32mm circle.
        Assert.That(Base("a").Shape, Is.EqualTo(EBaseShapeKind.Circle));
        Assert.That(Base("a").DiameterInches, Is.EqualTo(32f / MmPerInch).Within(0.001f));

        // round "120x92" — an oval → our rectangle footprint. #225: OPR writes LENGTH first, and the
        // engine runs HeightInches along the facing, so 120 (length) is the Height and 92 the Width.
        Assert.That(Base("b").Shape, Is.EqualTo(EBaseShapeKind.Rectangle));
        Assert.That(Base("b").HeightInches, Is.EqualTo(120f / MmPerInch).Within(0.001f));
        Assert.That(Base("b").WidthInches, Is.EqualTo(92f / MmPerInch).Within(0.001f));

        // round "none" → fall back to the square "175x125".
        Assert.That(Base("c").Shape, Is.EqualTo(EBaseShapeKind.Rectangle));
        Assert.That(Base("c").HeightInches, Is.EqualTo(175f / MmPerInch).Within(0.001f));
        Assert.That(Base("c").WidthInches, Is.EqualTo(125f / MmPerInch).Within(0.001f));

        // A 60x35 bike base is the unambiguous case: a bike is 60mm long and 35mm wide, so it must face
        // along its 60mm axis. Height > Width here is the invariant every real rectangular base satisfies.
        Assert.That(Base("f").Shape, Is.EqualTo(EBaseShapeKind.Rectangle));
        Assert.That(Base("f").HeightInches, Is.EqualTo(60f / MmPerInch).Within(0.001f));
        Assert.That(Base("f").WidthInches, Is.EqualTo(35f / MmPerInch).Within(0.001f));
        Assert.That(Base("f").HeightInches, Is.GreaterThan(Base("f").WidthInches),
            "a rectangular base must be longer along its facing axis than it is wide");

        // Both empty, or no bases field at all → #225 defect B ESTIMATES a base from the unit's rules
        // rather than silently falling through to the 28mm circle, which used to put tanks and titans on
        // an infantry dot. These fixtures carry no rules, so they estimate as the smallest vehicle.
        // (DefaultBaseEstimatorTests covers the estimate itself; this pins that the importer routes to it.)
        foreach (string id in new[] { "d", "e" })
        {
            Assert.That(DefaultBaseEstimator.IsUnsizedDefault(Base(id)), Is.False,
                "an undeclared base must be estimated, never left as the 28mm placeholder");
            Assert.That(Base(id).Shape, Is.EqualTo(EBaseShapeKind.Rectangle));
            Assert.That(Base(id).HeightInches, Is.EqualTo(90f / MmPerInch).Within(0.001f));
            Assert.That(Base(id).WidthInches, Is.EqualTo(52f / MmPerInch).Within(0.001f));
        }
    }

    [Test]
    public void Import_WarnsForEveryEstimatedBase_SoGuessesAreNeverSilent()
    {
        var warnings = new List<string>();
        OprBookImporter.Import(BasesJson, "TestSource", "CC-BY-SA 4.0", warnings.Add);

        // Units "d" and "e" declare no base; "a"/"b"/"c" all resolve from real specs.
        Assert.That(warnings.FindAll(w => w.Contains("no base declared")), Has.Count.EqualTo(2));
    }

    // The real corpus shapes verbatim (High Elf Fleets / Alien Hives v3.5.3), plus one unparseable.
    private const string SpellsJson = """
    {
      "name": "Spells", "versionString": "1", "units": [], "upgradePackages": [],
      "spells": [
        { "name": "Psychic Blast", "threshold": 2,
          "effect": "Pick one enemy unit within 12\", which takes 4 hits with AP(2)." },
        { "name": "Elemental Seeker", "threshold": 1,
          "effect": "Pick one enemy unit within 18\", which takes 1 hit with Blast(3)." },
        { "name": "Psy-Destruction", "threshold": 2,
          "effect": "Pick one enemy model within 24\", which takes 2 hits with AP(4). This effect is resolved as if the target was a unit of [1]." },
        { "name": "Hidden Spirits", "threshold": 2,
          "effect": "Pick up to two friendly units within 12\", which get Unpredictable Shooter once (next time the effect would apply)." },
        { "name": "Terror Seeker", "threshold": 2,
          "effect": "Pick up to three enemy units within 18\", which friendly units gets Unpredictable Fighter against once (next time the effect would apply)." },
        { "name": "Weirdness", "threshold": 1,
          "effect": "Something entirely unlike the corpus shapes." }
      ]
    }
    """;

    [Test]
    public void Import_ParsesSpells_DamageBuffAndSingleModel_SkippingUnparseable()
    {
        var warnings = new List<string>();
        BookFile book = OprBookImporter.Import(SpellsJson, "TestSource", "CC-BY-SA 4.0", warnings.Add);

        Assert.That(book.Spells, Has.Count.EqualTo(5));
        Assert.That(warnings, Has.One.Contains("Weirdness"));

        // "friendly units get X against" → the mark family: three enemy targets, attackers gain the rule.
        SpellDefinition terror = book.Spells.Single(s => s.Name == "Terror Seeker");
        Assert.That(terror.Target.MaxCount, Is.EqualTo(3));
        Assert.That(terror.Target.TargetAffinity, Is.EqualTo(ETargetAffinity.Foe));
        Assert.That(((Effect.MarkTarget)terror.Effect).RuleName, Is.EqualTo("Unpredictable Fighter"));

        // Damage: AP folds into ArmorPenetration; targeting is one enemy unit. #429: this 3.5 text has no "in line
        // of sight" clause, so under the 3.6 contract it needs none - LoS follows the text, not the damage shape.
        SpellDefinition blast = book.Spells.Single(s => s.Name == "Psychic Blast");
        Assert.That(blast.Threshold, Is.EqualTo(2));
        Assert.That(blast.Target.RangeInches, Is.EqualTo(12f));
        Assert.That(blast.Target.TargetAffinity, Is.EqualTo(ETargetAffinity.Foe));
        Assert.That(blast.Target.RequireLineOfSight, Is.False);
        var blastHits = (Effect.DealHits)blast.Effect;
        Assert.That(blastHits.Count, Is.EqualTo(4));
        Assert.That(blastHits.ArmorPenetration, Is.EqualTo(2));
        Assert.That(blastHits.WithRules, Is.Empty);

        // Non-AP weapon rules ride WithRules for load-time resolution.
        var seekerHits = (Effect.DealHits)book.Spells.Single(s => s.Name == "Elemental Seeker").Effect;
        Assert.That(seekerHits.WithRules, Is.EqualTo(new[] { "Blast(3)" }));

        // "model" target → SingleModel confinement (the 'unit of [1]' wording).
        SpellDefinition psy = book.Spells.Single(s => s.Name == "Psy-Destruction");
        Assert.That(psy.Target.SingleModel, Is.True);
        Assert.That(((Effect.DealHits)psy.Effect).ArmorPenetration, Is.EqualTo(4));

        // Buff: up-to-two friendly units, granted "once" → NextTrigger, no LoS requirement.
        SpellDefinition spirits = book.Spells.Single(s => s.Name == "Hidden Spirits");
        Assert.That(spirits.Target.MaxCount, Is.EqualTo(2));
        Assert.That(spirits.Target.TargetAffinity, Is.EqualTo(ETargetAffinity.Friend));
        var grant = (Effect.AddRule)spirits.Effect;
        Assert.That(grant.RuleName, Is.EqualTo("Unpredictable Shooter"));
        Assert.That(grant.Scope, Is.EqualTo(ELifetime.NextTrigger));
    }

    // #429 - Core Rules v3.6.0 moved "target in line of sight" out of Caster and into each spell's own text
    // ("Pick one enemy unit within 18\" in line of sight, ..."). The importer's contract: RequireLineOfSight is
    // true iff the text carries that clause, for EVERY effect shape (it used to be true for damage spells and
    // false for everything else). Invented spells in the 3.6 grammar, one per shape, with and without the clause.
    private const string LineOfSightSpellsJson = """
    {
      "name": "Spells36", "versionString": "1", "units": [], "upgradePackages": [],
      "spells": [
        { "name": "Seen Bolt", "threshold": 1,
          "effect": "Pick one enemy unit within 18\" in line of sight, which takes 2 hits with AP(1)." },
        { "name": "Unseen Bolt", "threshold": 1,
          "effect": "Pick one enemy unit within 18\", which takes 2 hits with AP(1)." },
        { "name": "Seen Lance", "threshold": 2,
          "effect": "Pick one enemy model within 24\" In Line Of Sight, which takes 1 hit with AP(4). This effect is resolved as if the target was a unit of [1]." },
        { "name": "Seen Ward", "threshold": 1,
          "effect": "Pick up to two friendly units within 12\" in line of sight, which get Unpredictable Shooter once (next time the effect would apply)." },
        { "name": "Unseen Ward", "threshold": 1,
          "effect": "Pick up to two friendly units within 12\", which get Unpredictable Shooter once (next time the effect would apply)." },
        { "name": "Seen Dread", "threshold": 2,
          "effect": "Pick one enemy unit within 18\" in line of sight, which must take a morale test. If failed, it becomes fatigued." },
        { "name": "Seen Mark", "threshold": 2,
          "effect": "Pick up to three enemy units within 18\" in line of sight, which friendly units gets Unpredictable Fighter against once (next time the effect would apply)." },
        { "name": "Seen Hex", "threshold": 2,
          "effect": "Pick one enemy unit within 18\" in line of sight, which gets -1 to hit rolls when attacking once (next time the effect would apply)." },
        { "name": "Seen Mire", "threshold": 1,
          "effect": "Pick one enemy unit within 18\" in line of sight, which counts as being in Difficult Terrain once (next time the effect would apply)." }
      ]
    }
    """;

    [Test]
    public void Import_SpellLineOfSight_FollowsTheSpellsOwnClause_NotItsEffectShape()
    {
        var warnings = new List<string>();
        BookFile book = OprBookImporter.Import(LineOfSightSpellsJson, "TestSource", "CC-BY-SA 4.0", warnings.Add);

        Assert.That(book.Spells, Has.Count.EqualTo(9), "the clause must not break any shape's parse");
        Assert.That(warnings, Is.Empty);

        bool Los(string name) => book.Spells.Single(s => s.Name == name).Target.RequireLineOfSight;

        // With the clause - damage, single-model damage (any casing), buff grant, morale test, mark, stat
        // modifier and a synthesized-rule grant all require LoS.
        foreach (string name in new[] { "Seen Bolt", "Seen Lance", "Seen Ward", "Seen Dread", "Seen Mark", "Seen Hex",
                     "Seen Mire" })
        {
            Assert.That(Los(name), Is.True, $"{name}: the text says 'in line of sight'");
        }

        // Without it - a damage spell no longer needs LoS just for being a damage spell, and a buff stays free.
        Assert.That(Los("Unseen Bolt"), Is.False, "no clause, no LoS - even for a damage spell");
        Assert.That(Los("Unseen Ward"), Is.False);

        // The clause is part of the target text only: range and count still parse around it.
        SpellDefinition lance = book.Spells.Single(s => s.Name == "Seen Lance");
        Assert.That(lance.Target.RangeInches, Is.EqualTo(24f));
        Assert.That(lance.Target.SingleModel, Is.True);
        Assert.That(book.Spells.Single(s => s.Name == "Seen Mark").Target.MaxCount, Is.EqualTo(3));
    }

    [TestCase("Pick one enemy unit within 18\" in line of sight, which takes 1 hit.", true)]
    [TestCase("Pick one enemy unit within 18\" IN LINE OF SIGHT, which takes 1 hit.", true)]
    [TestCase("Pick one enemy unit within 18\", which takes 1 hit.", false)]
    [TestCase("Pick one enemy unit within 18\" out of sight lines, which takes 1 hit.", false)]
    [TestCase("", false)]
    public void SpellTextRequiresLineOfSight_IsTheClauseTest(string text, bool expected)
    {
        Assert.That(OprBookImporter.SpellTextRequiresLineOfSight(text), Is.EqualTo(expected));
    }

    // The five remaining corpus shapes verbatim (Dwarf Guilds / HDF / Machine Cults / War Disciples /
    // Soul-Snatcher Cults / Plague Disciples v3.5.3): movement-modifier + AP-loss (synthesized rules),
    // morale-test-then (fatigue / move), and the still-unparseable counts-as-terrain family.
    private const string ExtendedSpellsJson = """
    {
      "name": "Spells2", "versionString": "1", "units": [], "upgradePackages": [],
      "spells": [
        { "name": "Shock Speed", "threshold": 1,
          "effect": "Pick up to three friendly units within 12\", which moves +2\" when using Advance actions and +4\" when using Rush/Charge actions once (next time the effect would apply)." },
        { "name": "Deceleration Rune ", "threshold": 2,
          "effect": "Pick up to three enemy units within 18\", which moves -2\" when using Advance actions and -4\" when using Rush/Charge actions once (next time the effect would apply)." },
        { "name": "Corrode Weapons", "threshold": 2,
          "effect": "Pick up to three enemy units within 18\", which loses AP(1) when shooting once (next time the effect would apply)." },
        { "name": "Terrifying Fury", "threshold": 2,
          "effect": "Pick one enemy unit within 18\", which must take a morale test. If failed, it becomes fatigued." },
        { "name": "Deep Hypnosis", "threshold": 3,
          "effect": "Pick up to two enemy units within 18\", which must take a morale test. If failed you may move it by up to 6\" in a straight line in any direction." },
        { "name": "Aura of Pestilence", "threshold": 1,
          "effect": "Pick one enemy unit within 18\", which counts as being in Difficult Terrain once (next time the effect would apply)." },
        { "name": "Cursed Stride", "threshold": 1,
          "effect": "Pick one enemy unit within 18\", which counts as being in Dangerous Terrain once (next time the effect would apply)." }
      ]
    }
    """;

    // #377 — the ungated numeric-roll-modifier subset of the grant family imports as Effect.StatModifier
    // (the token primitive the roll stages consume), while combat-kind-GATED phrases stay addRule grants
    // of the core catalog phrase rules.
    private const string StatModifierSpellsJson = """
    {
      "name": "Spells3", "versionString": "1", "units": [], "upgradePackages": [],
      "spells": [
        { "name": "Psy-Injected Courage", "threshold": 1,
          "effect": "Pick up to two friendly units within 12\", which get +1 to morale test rolls once (next time the effect would apply)." },
        { "name": "Banishing Sigil", "threshold": 2,
          "effect": "Pick one enemy unit within 18\", which gets -1 to defense rolls once (next time the effect would apply)." },
        { "name": "Shifting Form", "threshold": 2,
          "effect": "Pick one enemy unit within 18\", which gets -3 to casting rolls once (next time the effect would apply)." },
        { "name": "Brain Infestation", "threshold": 3,
          "effect": "Pick one enemy unit within 18\", which gets -1 to hit rolls when attacking once (next time the effect would apply)." },
        { "name": "Vicious Spirits", "threshold": 1,
          "effect": "Pick up to two friendly units within 12\", which get +1 to hit rolls in melee once (next time the effect would apply)." }
      ]
    }
    """;

    [Test]
    public void Import_UngatedRollModifierSpells_BecomeStatModifiers_GatedStayGrants()
    {
        var warnings = new List<string>();
        BookFile book = OprBookImporter.Import(StatModifierSpellsJson, "TestSource", "CC-BY-SA 4.0", warnings.Add);

        Assert.That(book.Spells, Has.Count.EqualTo(5));
        Assert.That(warnings, Is.Empty);

        var courage = (Effect.StatModifier)book.Spells.Single(s => s.Name == "Psy-Injected Courage").Effect;
        Assert.That((courage.Roll, courage.Delta), Is.EqualTo((ERollKind.Morale, 1)));
        Assert.That(courage.LifetimeScope, Is.EqualTo(ELifetime.NextTrigger));

        var sigil = (Effect.StatModifier)book.Spells.Single(s => s.Name == "Banishing Sigil").Effect;
        Assert.That((sigil.Roll, sigil.Delta), Is.EqualTo((ERollKind.Save, -1)),
            "'defense rolls' is the save roll.");

        var shifting = (Effect.StatModifier)book.Spells.Single(s => s.Name == "Shifting Form").Effect;
        Assert.That((shifting.Roll, shifting.Delta), Is.EqualTo((ERollKind.Cast, -3)),
            "the cast roll folds tokens only - this shape MUST be a StatModifier, a rule could never fire.");

        var infestation = (Effect.StatModifier)book.Spells.Single(s => s.Name == "Brain Infestation").Effect;
        Assert.That((infestation.Roll, infestation.Delta), Is.EqualTo((ERollKind.Hit, -1)),
            "'when attacking' is not a gate - every hit roll is an attack.");

        var spirits = book.Spells.Single(s => s.Name == "Vicious Spirits").Effect;
        Assert.That(spirits, Is.InstanceOf<Effect.AddRule>(),
            "'in melee' IS a gate - the phrase stays a grant of the core catalog phrase rule.");
        Assert.That(((Effect.AddRule)spirits).RuleName, Is.EqualTo("+1 to hit rolls in melee"));
    }

    [Test]
    public void Import_ParsesMovementApLossAndMoraleTestSpells_SynthesizingRules()
    {
        var warnings = new List<string>();
        BookFile book = OprBookImporter.Import(ExtendedSpellsJson, "TestSource", "CC-BY-SA 4.0", warnings.Add);

        Assert.That(book.Spells, Has.Count.EqualTo(7), "every corpus spell shape now parses");
        Assert.That(warnings, Is.Empty);

        // Counts-as-terrain (#153 primitive): both kinds synthesize a CountAsInTerrain rule.
        SpellDefinition pestilence = book.Spells.Single(s => s.Name == "Aura of Pestilence");
        Assert.That(((Effect.AddRule)pestilence.Effect).RuleName, Is.EqualTo("Aura of Pestilence Effect"));
        SpecialRuleDefinition pestilenceRule = book.RuleDefinitions.Single(d => d.Name == "Aura of Pestilence Effect");
        Assert.That(((Effect.CountAsInTerrain)pestilenceRule.Passive[0].Effect).Terrain,
            Is.EqualTo(ECountAsTerrain.Difficult));
        SpecialRuleDefinition strideRule = book.RuleDefinitions.Single(d => d.Name == "Cursed Stride Effect");
        Assert.That(((Effect.CountAsInTerrain)strideRule.Passive[0].Effect).Terrain,
            Is.EqualTo(ECountAsTerrain.Dangerous));

        // Movement grant: spell grants a synthesized "<Spell> Effect" rule once; the rule carries the
        // three signed MovementBonus entries and is embedded in the book.
        SpellDefinition shock = book.Spells.Single(s => s.Name == "Shock Speed");
        Assert.That(((Effect.AddRule)shock.Effect).RuleName, Is.EqualTo("Shock Speed Effect"));
        Assert.That(((Effect.AddRule)shock.Effect).Scope, Is.EqualTo(ELifetime.NextTrigger));
        SpecialRuleDefinition shockRule = book.RuleDefinitions.Single(d => d.Name == "Shock Speed Effect");
        Assert.That(shockRule.Passive, Has.Count.EqualTo(3));
        Assert.That(shockRule.Valence, Is.EqualTo(EValence.Positive));
        var advance = (Effect.MovementBonus)shockRule.Passive[0].Effect;
        Assert.That((advance.ActionType, advance.DistanceInches), Is.EqualTo((EActionType.Advance, 2f)));
        var charge = (Effect.MovementBonus)shockRule.Passive[2].Effect;
        Assert.That((charge.ActionType, charge.DistanceInches), Is.EqualTo((EActionType.Charge, 4f)));

        // Negative variant: trailing-space name trimmed, negative bonuses, Negative valence, enemy target.
        SpellDefinition rune = book.Spells.Single(s => s.Name == "Deceleration Rune");
        Assert.That(rune.Target.TargetAffinity, Is.EqualTo(ETargetAffinity.Foe));
        Assert.That(rune.Target.MaxCount, Is.EqualTo(3));
        SpecialRuleDefinition runeRule = book.RuleDefinitions.Single(d => d.Name == "Deceleration Rune Effect");
        Assert.That(runeRule.Valence, Is.EqualTo(EValence.Negative));
        Assert.That(((Effect.MovementBonus)runeRule.Passive[1].Effect).DistanceInches, Is.EqualTo(-4f));

        // AP loss: synthesized attacker-side ReduceArmorPenetration, shooting-only.
        SpellDefinition corrode = book.Spells.Single(s => s.Name == "Corrode Weapons");
        Assert.That(((Effect.AddRule)corrode.Effect).RuleName, Is.EqualTo("Corrode Weapons Effect"));
        SpecialRuleDefinition corrodeRule = book.RuleDefinitions.Single(d => d.Name == "Corrode Weapons Effect");
        Assert.That(((Effect.ReduceArmorPenetration)corrodeRule.Passive[0].Effect).Amount, Is.EqualTo(1));
        // #439: shooting only, and never the bearer's own spell hits ("on its weapons", 3.6).
        Assert.That(corrodeRule.Passive[0].Condition,
            Is.EqualTo(new Condition.And(new Condition.Not(new Condition.IsMelee()), new Condition.IsNotSpell())));

        // Morale-test-then: the #034 conditional family, both corpus consequences.
        SpellDefinition fury = book.Spells.Single(s => s.Name == "Terrifying Fury");
        Assert.That(((Effect.MoraleTestThen)fury.Effect).OnFailure, Is.InstanceOf<Effect.ApplyFatigue>());
        SpellDefinition hypnosis = book.Spells.Single(s => s.Name == "Deep Hypnosis");
        var hypnosisMove = (Effect.TriggeredMove)((Effect.MoraleTestThen)hypnosis.Effect).OnFailure;
        Assert.That((hypnosisMove.MaxInches, hypnosisMove.IsOptional), Is.EqualTo((6f, true)));
        Assert.That(hypnosis.Target.MaxCount, Is.EqualTo(2));

        // Only the synthesized rules land in the book; parse-only spells embed nothing.
        Assert.That(book.RuleDefinitions.Select(d => d.Name),
            Is.EquivalentTo(new[]
            {
                "Shock Speed Effect", "Deceleration Rune Effect", "Corrode Weapons Effect",
                "Aura of Pestilence Effect", "Cursed Stride Effect",
            }));
    }

    // #439 - the OPR 3.6.0 spell grammar, verbatim from the 2026-10-30 snapshots (one spell per new phrasing): the
    // weapon-scoped grant suffix on grants and marks, the +6" range grant/mark, the 3.6 Corrode Weapons, the
    // spell-token drain, the once-per-round morale move, 3.6 damage-rule names, a mark with its verb dropped, and the
    // truncated Combat Possession. #477: plus Deep Hypnosis in its OPR 3.6.1 wording ("Each unit may only be moved ...").
    private const string Spells36Json = """
    {
      "name": "Spells36Grammar", "versionString": "3.6.0", "units": [], "upgradePackages": [],
      "spells": [
        { "name": "Blessed Ammo", "threshold": 3,
          "effect": "Pick up to three friendly units within 18\", which get Shred on its weapons when shooting once (next time the effect would apply)." },
        { "name": "Elemental Form", "threshold": 3,
          "effect": "Pick up to three friendly units within 18\", which get AP(+1) on its weapons in melee once (next time the effect would apply)." },
        { "name": "Creator of Illusions", "threshold": 1,
          "effect": "Pick one enemy unit within 18\" in line of sight, which gets Unwieldy on its weapons in melee once (next time the effect would apply)." },
        { "name": "Toxin Mist", "threshold": 1,
          "effect": "Pick one enemy unit within 18\" in line of sight, which friendly units gets Bane on their weapons when attacking against once (next time the effect would apply)." },
        { "name": "Head Bang", "threshold": 2,
          "effect": "Pick up to two enemy units within 18\" in line of sight, which friendly units gets Rending on their weapons in melee against once (next time the effect would apply)." },
        { "name": "Coordinated Aggression", "threshold": 2,
          "effect": "Pick up to two enemy units within 18\" in line of sight, which friendly units gets AP(1) on their weapons when shooting against once (next time the effect would apply)." },
        { "name": "Triangulation Bots", "threshold": 1,
          "effect": "Pick one enemy unit within 18\" in line of sight, which friendly units gets Indirect on their weapons against once (next time the effect would apply)." },
        { "name": "Ancestral Guidance", "threshold": 2,
          "effect": "Pick up to two enemy units within 18\" in line of sight, which friendly units Indirect on their weapons against once (next time the effect would apply)." },
        { "name": "Battle Rune ", "threshold": 2,
          "effect": "Pick up to two friendly units within 12\", which get +6\" range on its weapons when shooting once (next time the effect would apply)." },
        { "name": "Eternal Guidance", "threshold": 2,
          "effect": "Pick up to two enemy units within 18\" in line of sight, which friendly units get +6\" range on their weapons when shooting against once (next time the effect would apply)." },
        { "name": "Corrode Weapons", "threshold": 2,
          "effect": "Pick up to two enemy units within 18\" in line of sight, which loses AP(1) on its weapons when shooting once (next time the effect would apply)." },
        { "name": "Burn the Heretic", "threshold": 1,
          "effect": "Pick one enemy unit within 18\" in line of sight, which loses 2 spell tokens. Note that the target may not spend those spell tokens to prevent this effect." },
        { "name": "Seductive Invocation", "threshold": 1,
          "effect": "Pick one enemy unit within 18\" in line of sight, which must take a Morale Test. If failed you may move it by up to 6\" in a straight line in any direction. Units may only be moved once per round in this way." },
        { "name": "Deep Hypnosis", "threshold": 3,
          "effect": "Pick one enemy unit within 18\" in line of sight, which must take a Morale Test. If failed you may move it by up to 6\" in a straight line in any direction. Each unit may only be moved once per round in this way." },
        { "name": "Cerebral Trauma", "threshold": 3,
          "effect": "Pick one enemy unit within 24\" in line of sight, which takes 6 hits with AP(1) and Smash." },
        { "name": "Shattering Curse", "threshold": 2,
          "effect": "Pick one enemy unit within 18\" in line of sight, which takes 4 hits with Fracture. Roll as many dice as hits to see if \"on rolls of 6\" effects trigger." },
        { "name": "Headtaker Strike", "threshold": 2,
          "effect": "Pick up to two enemy units within 6\", which take 4 hits with AP(2) each." },
        { "name": "Asphyxiating Fog", "threshold": 1,
          "effect": "Pick one friendly unit within 12\", which gets Counter in Melee once (next time the effect would apply)." },
        { "name": "Lust Boon", "threshold": 2,
          "effect": "Pick up to two friendly units within 12\", which get Enhanced Lustbound once (next time the effect would apply)." },
        { "name": "Combat Possession", "threshold": 2,
          "effect": "Pick up to two friendly units within 12\", which" }
      ]
    }
    """;

    [Test]
    public void Import36_SpellGrammar_EveryNewPhrasingParses_ToCanonicalNames()
    {
        var warnings = new List<string>();
        BookFile book = OprBookImporter.Import(Spells36Json, "TestSource", "CC-BY-SA 4.0", warnings.Add);

        // Everything but the truncated source text parses; that one warns as a SOURCE defect, not a parser gap.
        Assert.That(book.Spells, Has.Count.EqualTo(19));
        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0], Does.Contain("Combat Possession").And.Contain(OprBookImporter.TruncatedSpellWarning));
        Assert.That(warnings[0], Does.Not.Contain(OprBookImporter.UnrecognizedSpellWarning));

        Effect EffectOf(string name) => book.Spells.Single(s => s.Name == name).Effect;
        string Granted(string name) => ((Effect.AddRule)EffectOf(name)).RuleName;
        string Marked(string name) => ((Effect.MarkTarget)EffectOf(name)).RuleName;

        // The weapon-scope suffix folds onto the catalog's grant names - the ones auras and units grant.
        Assert.That(Granted("Blessed Ammo"), Is.EqualTo("Shred when shooting"));
        Assert.That(Granted("Elemental Form"), Is.EqualTo("AP(+1) in melee"));
        Assert.That(Granted("Creator of Illusions"), Is.EqualTo("Unwieldy in melee"));
        Assert.That(Marked("Toxin Mist"), Is.EqualTo("Bane when attacking"));
        Assert.That(Marked("Head Bang"), Is.EqualTo("Rending in melee"));
        Assert.That(Marked("Coordinated Aggression"), Is.EqualTo("AP(1) when shooting"));
        Assert.That(Marked("Triangulation Bots"), Is.EqualTo("Indirect"), "bare 'on their weapons' is the rule itself");
        Assert.That(Marked("Ancestral Guidance"), Is.EqualTo("Indirect"), "the source dropped the verb - still a mark");
        Assert.That(book.Spells.Single(s => s.Name == "Ancestral Guidance").Target.MaxCount, Is.EqualTo(2));

        // "+6\" range on its weapons when shooting" is Increased Shooting Range, as a grant and as a mark.
        Assert.That(Granted("Battle Rune"), Is.EqualTo("Increased Shooting Range"));
        Assert.That(Marked("Eternal Guidance"), Is.EqualTo("Increased Shooting Range"));

        // Phrases without the suffix are unchanged ("once (next time the effect would apply)" -> NextTrigger).
        Assert.That(Granted("Asphyxiating Fog"), Is.EqualTo("Counter in Melee"));
        Assert.That(Granted("Lust Boon"), Is.EqualTo("Enhanced Lustbound"));
        Assert.That(((Effect.AddRule)EffectOf("Lust Boon")).Scope, Is.EqualTo(ELifetime.NextTrigger));

        // 3.6 Corrode Weapons: the synthesized AP-loss rule, still shooting-only and not on its own spells.
        Assert.That(Granted("Corrode Weapons"), Is.EqualTo("Corrode Weapons Effect"));
        SpecialRuleDefinition corrode = book.RuleDefinitions.Single(d => d.Name == "Corrode Weapons Effect");
        Assert.That(((Effect.ReduceArmorPenetration)corrode.Passive[0].Effect).Amount, Is.EqualTo(1));

        // The spell-token drain: ConsumeToken(SpellTokens, 2) on one enemy unit in line of sight.
        SpellDefinition burn = book.Spells.Single(s => s.Name == "Burn the Heretic");
        Assert.That(burn.Effect, Is.EqualTo(new Effect.ConsumeToken(TokenType.SpellTokens, 2)));
        Assert.That((burn.Target.TargetAffinity, burn.Target.RequireLineOfSight), Is.EqualTo((ETargetAffinity.Foe, true)));

        // The once-per-round move keys on the spell's own name.
        var invocation = (Effect.TriggeredMove)((Effect.MoraleTestThen)EffectOf("Seductive Invocation")).OnFailure;
        Assert.That((invocation.MaxInches, invocation.IsOptional, invocation.OncePerRoundKey),
            Is.EqualTo((6f, true, "Seductive Invocation")));
        // #477: OPR 3.6.1 says "Each unit may only be moved once per round in this way" - the same limit.
        var hypnosis = (Effect.TriggeredMove)((Effect.MoraleTestThen)EffectOf("Deep Hypnosis")).OnFailure;
        Assert.That((hypnosis.MaxInches, hypnosis.IsOptional, hypnosis.OncePerRoundKey),
            Is.EqualTo((6f, true, "Deep Hypnosis")));

        // 3.6 damage-rule names ride WithRules; AP folds; the roll-dice sentence and "each" change nothing.
        Assert.That(EffectOf("Cerebral Trauma"), Is.EqualTo(new Effect.DealHits(6, new[] { "Smash" }, 1))
            .Using<Effect>((a, b) => a is Effect.DealHits x && b is Effect.DealHits y && x.Count == y.Count
                && x.ArmorPenetration == y.ArmorPenetration && x.WithRules.SequenceEqual(y.WithRules)));
        var curse = (Effect.DealHits)EffectOf("Shattering Curse");
        Assert.That((curse.Count, curse.ArmorPenetration, string.Join("|", curse.WithRules)), Is.EqualTo((4, 0, "Fracture")));
        var headtaker = (Effect.DealHits)EffectOf("Headtaker Strike");
        Assert.That((headtaker.Count, headtaker.ArmorPenetration, headtaker.WithRules.Count), Is.EqualTo((4, 2, 0)));
        Assert.That(book.Spells.Single(s => s.Name == "Headtaker Strike").Target.MaxCount, Is.EqualTo(2));
    }

    [TestCase("Shred on its weapons when shooting", "Shred when shooting")]
    [TestCase("Unstoppable on their weapons when shooting", "Unstoppable when shooting")]
    [TestCase("Rending on their weapons in melee", "Rending in melee")]
    [TestCase("Shred on their weapons when attacking", "Shred when attacking")]
    [TestCase("Surge on their weapons", "Surge")]
    [TestCase("+6\" range on its weapons when shooting", "Increased Shooting Range")]
    [TestCase("+3\" range on its weapons when shooting", "+3\" range when shooting")]
    [TestCase("Bane when Shooting", "Bane when Shooting")]
    [TestCase("Enhanced Wolfborn", "Enhanced Wolfborn")]
    [TestCase("Counter in Melee", "Counter in Melee")]
    public void CanonicalGrantName_FoldsTheWeaponScopeSuffix(string phrase, string expected)
    {
        Assert.That(OprBookImporter.CanonicalGrantName(phrase), Is.EqualTo(expected));
    }

    [TestCase("Pick up to two friendly units within 12\", which", true)]
    [TestCase("Pick one enemy unit within 18\" in line of sight, which ", true)]
    [TestCase("Something entirely unlike the corpus shapes.", false)]
    [TestCase("Pick one enemy unit within 18\", which dances.", false)]
    public void DescribeSkippedSpell_TellsATruncatedSourceFromAParserGap(string text, bool truncated)
    {
        string warning = OprBookImporter.DescribeSkippedSpell("X", text);
        Assert.That(warning, Does.Contain(truncated
            ? OprBookImporter.TruncatedSpellWarning
            : OprBookImporter.UnrecognizedSpellWarning));
    }

    // OPR "select" is the pick bound per section ("Upgrade with one/any/up to two:"), distinct from
    // "affects" (models touched per application). Unconsumed before this test existed, every section
    // defaulted to one pick — mis-bounding the 118 "any" + 4 "up to two" sections in the corpus.
    private const string SelectJson = """
    {
      "name": "Select", "versionString": "1",
      "units": [ { "id": "u1", "name": "Squad", "size": 5, "cost": 100, "quality": 4, "defense": 4,
                   "weapons": [], "rules": [], "upgrades": ["P1"] } ],
      "upgradePackages": [
        { "uid": "P1", "sections": [
          { "id":"any", "label":"Upgrade with any", "variant":"upgrade", "select":{"type":"any"},
            "options":[
              { "id":"a1", "label":"A", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Fast"}] },
              { "id":"a2", "label":"B", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Furious"}] },
              { "id":"a3", "label":"C", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Stealth"}] }
            ] },
          { "id":"upto", "label":"Upgrade with up to two", "variant":"upgrade", "select":{"type":"up to","value":2},
            "options":[
              { "id":"b1", "label":"D", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Scout"}] },
              { "id":"b2", "label":"E", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Strider"}] },
              { "id":"b3", "label":"F", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Agile"}] }
            ] },
          { "id":"one", "label":"Upgrade with one", "variant":"upgrade", "select":{"type":"exactly","value":1},
            "options":[ { "id":"c1", "label":"G", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Hero"}] } ] },
          { "id":"none", "label":"No select key", "variant":"upgrade",
            "options":[ { "id":"d1", "label":"H", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Slow"}] } ] }
        ] }
      ]
    }
    """;

    [Test]
    public void Import_MapsSelectToMaxPicks()
    {
        BookFile book = OprBookImporter.Import(SelectJson, "TestSource", "CC-BY-SA 4.0");
        RosterUnit squad = book.Units.Single();

        Assert.That(squad.Sections.Single(s => s.Id == "any").MaxPicks, Is.EqualTo(3),
            "'any' → every option may be picked");
        Assert.That(squad.Sections.Single(s => s.Id == "upto").MaxPicks, Is.EqualTo(2));
        Assert.That(squad.Sections.Single(s => s.Id == "one").MaxPicks, Is.EqualTo(1));
        Assert.That(squad.Sections.Single(s => s.Id == "none").MaxPicks, Is.EqualTo(1),
            "absent select keeps the one-pick default");
    }

    // #383 — OPR's "Any model may replace/take ..." sections: select "any" + model:true on a replace or
    // attachment section means each MODEL makes the pick once, repeatable across models — a counted
    // stepper (Affects=Any) with a per-model section budget. The treacherous part is that the plain
    // "Upgrade with any" subset sections carry the IDENTICAL select, so the model flag + variant are what
    // separate a 3-model unit taking 3x Ravager Gun from a tank taking each of its options once. Shapes
    // verbatim from the live army-books API (Alien Hives, Robot Legions, Change Disciples, 2026-08-22).
    private const string PerModelJson = """
    {
      "name": "PerModel", "versionString": "1",
      "units": [ { "id": "u1", "name": "Squad", "size": 3, "cost": 100, "quality": 4, "defense": 4,
                   "weapons": [ { "name": "Claw", "count": 3, "range": null, "attacks": 2, "specialRules": [] } ],
                   "rules": [], "upgrades": ["P1"] } ],
      "upgradePackages": [
        { "uid": "P1", "sections": [
          { "id":"pm-one", "label":"Any model may replace one Claw", "variant":"replace",
            "select":{"type":"any"}, "affects":{"type":"exactly","value":1}, "model":true, "targets":["Claw"],
            "options":[ { "id":"a1", "label":"Gun", "cost":10, "gains":[
              {"type":"ArmyBookWeapon","name":"Gun","count":1,"range":18,"attacks":3,"specialRules":[]} ] } ] },
          { "id":"pm-all", "label":"Any model may replace Claws", "variant":"replace",
            "select":{"type":"any"}, "model":true, "targets":["Claw"],
            "options":[ { "id":"b1", "label":"Fangs", "cost":5, "gains":[
              {"type":"ArmyBookWeapon","name":"Fangs","count":1,"range":null,"attacks":2,"specialRules":[]} ] } ] },
          { "id":"pm-att", "label":"Any model may take one Rifle attachment", "variant":"attachment",
            "select":{"type":"any"}, "affects":{"type":"exactly","value":1}, "model":true,
            "options":[ { "id":"c1", "label":"Launcher", "cost":5, "gains":[
              {"type":"ArmyBookWeapon","name":"Launcher","count":1,"range":24,"attacks":1,"specialRules":[]} ] } ] },
          { "id":"subset", "label":"Upgrade with any", "variant":"upgrade", "select":{"type":"any"},
            "options":[ { "id":"d1", "label":"A", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Fast"}] },
                        { "id":"d2", "label":"B", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Scout"}] } ] },
          { "id":"all-models", "label":"Upgrade all models with any", "variant":"upgrade",
            "select":{"type":"any"}, "affects":{"type":"all"}, "model":true,
            "options":[ { "id":"e1", "label":"C", "cost":5, "gains":[{"type":"ArmyBookRule","name":"Strider"}] } ] }
        ] }
      ]
    }
    """;

    [Test]
    public void Import_ClassifiesPerModelSections_AsCountedWithBudget()
    {
        BookFile book = OprBookImporter.Import(PerModelJson, "TestSource", "CC-BY-SA 4.0");
        RosterUnit squad = book.Units.Single();

        foreach (string id in new[] { "pm-one", "pm-all", "pm-att" })
        {
            UpgradeSection section = squad.Sections.Single(s => s.Id == id);
            Assert.That(section.Affects, Is.EqualTo(UpgradeAffects.Any), $"{id}: a counted stepper");
            Assert.That(section.PerModelBudget, Is.True, $"{id}: one application per model");
            Assert.That(section.IsCounted, Is.True, id);
        }

        Assert.That(squad.Sections.Single(s => s.Id == "subset").PerModelBudget, Is.False,
            "'Upgrade with any' is an option subset - each option once, no model budget");
        Assert.That(squad.Sections.Single(s => s.Id == "subset").Affects, Is.EqualTo(UpgradeAffects.One));
        Assert.That(squad.Sections.Single(s => s.Id == "all-models").PerModelBudget, Is.False,
            "'Upgrade all models with any' stays the whole-unit subset shape");
        Assert.That(squad.Sections.Single(s => s.Id == "all-models").Affects, Is.EqualTo(UpgradeAffects.All));
    }

    // #383 — the reported scenario end-to-end through the compiler: 3 models may EACH replace their Claw
    // with the same Gun, so a count of 3 on one option compiles to 3 guns (and is charged 3 times) —
    // impossible under the old one-per-option checkbox import.
    [Test]
    public void ImportedPerModelSection_CompilesRepeatedOption_OncePerModel()
    {
        BookFile book = OprBookImporter.Import(PerModelJson, "TestSource", "CC-BY-SA 4.0");
        var list = new BuilderList { Name = "L", BookName = book.Name, PointsLimit = 1000 };
        list.Units.Add(new BuilderUnit
        {
            RosterUnitId = "u1", ModelCount = 3,
            Choices = { new UpgradeChoice { SectionId = "pm-one", OptionId = "a1", Count = 3 } },
        });

        BuiltArmyFile compiled = ListCompiler.Compile(book, list);
        UnitFileEntry unit = compiled.Units.Single();

        Assert.That(unit.Weapons.Single(w => w.Name == "Gun").Quantity, Is.EqualTo(3));
        Assert.That(unit.Weapons.Any(w => w.Name == "Claw"), Is.False, "all three claws were traded in");
        Assert.That(unit.PointCost, Is.EqualTo(100 + 3 * 10), "each application is charged");
        Assert.That(ListValidator.Validate(book, list, compiled)
            .Where(issue => issue.Severity == ListIssueSeverity.Error), Is.Empty);
    }

    // #383 — the budget's other half: a fourth application on a 3-model unit is an Error, not a silent clamp.
    [Test]
    public void PerModelSection_OverBudget_IsAValidationError()
    {
        BookFile book = OprBookImporter.Import(PerModelJson, "TestSource", "CC-BY-SA 4.0");
        var list = new BuilderList { Name = "L", BookName = book.Name };
        list.Units.Add(new BuilderUnit
        {
            RosterUnitId = "u1", ModelCount = 3,
            Choices =
            {
                new UpgradeChoice { SectionId = "pm-att", OptionId = "c1", Count = 4 },
            },
        });

        Assert.That(ListValidator.Validate(book, list, ListCompiler.Compile(book, list)).Any(issue =>
            issue.Severity == ListIssueSeverity.Error && issue.Message.Contains("one per model")), Is.True);
    }

    // #219 (2026-07-19): OPR writes an explicit "cost": 0 for a genuinely free option, and OMITS the key
    // entirely on options it prices inside its own points algorithm rather than publishing a number. A
    // non-nullable int collapsed both onto 0, so unpriced upgrades imported as free and every list carrying
    // one silently came in light. Verified against the real High Elf Fleets book, which mixes both shapes.
    private const string CostShapeJson = """
    {
      "name": "Costs", "versionString": "1",
      "units": [ { "id": "u1", "name": "Squad", "size": 5, "cost": 100, "quality": 4, "defense": 4,
                   "weapons": [], "rules": [], "upgrades": ["P1"] } ],
      "upgradePackages": [
        { "uid": "P1", "sections": [
          { "id":"s1", "label":"Upgrade with", "variant":"upgrade",
            "options":[
              { "id":"priced",   "label":"Priced",   "cost":15, "gains":[{"type":"ArmyBookRule","name":"Fast"}] },
              { "id":"free",     "label":"Free",     "cost":0,  "gains":[{"type":"ArmyBookRule","name":"Scout"}] },
              { "id":"unpriced", "label":"Unpriced",            "gains":[{"type":"ArmyBookRule","name":"Stealth"}] }
            ] }
        ] }
      ]
    }
    """;

    [Test]
    public void Import_DistinguishesUnpricedOptionFromGenuinelyFreeOption()
    {
        BookFile book = OprBookImporter.Import(CostShapeJson, "TestSource", "CC-BY-SA 4.0");
        List<UpgradeOption> options = book.Units.Single().Sections.Single().Options;

        UpgradeOption priced = options.Single(o => o.Id == "priced");
        Assert.That(priced.Cost, Is.EqualTo(15));
        Assert.That(priced.CostUnpriced, Is.False);

        UpgradeOption free = options.Single(o => o.Id == "free");
        Assert.That(free.Cost, Is.EqualTo(0));
        Assert.That(free.CostUnpriced, Is.False, "an explicit 0 means free, and must stay distinguishable");

        UpgradeOption unpriced = options.Single(o => o.Id == "unpriced");
        Assert.That(unpriced.Cost, Is.EqualTo(0), "we have no number to charge - but see the flag");
        Assert.That(unpriced.CostUnpriced, Is.True, "an ABSENT cost key is 'OPR never published a price'");
    }

    // #261: OPR publishes BOTH a flat generic `cost` and a per-unit `costs[]` array on most options, and
    // they usually disagree - the flat number is a leftover generic price, and Army Forge charges the
    // per-unit one. #219 read flat-first, which mispriced 3314 of the 8434 (unit, option) pairs across the
    // 47 bundled books (e.g. High Elf Fleets' Anti-Gravity Tank billed 65 for a 30-point Hologram Field).
    [Test]
    public void Import_PerUnitCost_BeatsTheFlatGenericCost()
    {
        BookFile book = OprBookImporter.Import(PerUnitCostJson, "src", "lic");
        UpgradeOption Opt(string unitName, string id) =>
            book.Units.Single(u => u.Name == unitName).Sections.Single().Options.Single(o => o.Id == id);

        Assert.That(Opt("Noble", "holo").Cost, Is.EqualTo(30), "the Noble's own price, not the flat 65");
        Assert.That(Opt("Protector", "holo").Cost, Is.EqualTo(15), "same option, cheaper on the Protector");
        Assert.That(Opt("Noble", "holo").CostUnpriced, Is.False);
    }

    [Test]
    public void Import_FallsBackToTheFlatCost_WhenThisUnitHasNoPerUnitEntry()
    {
        BookFile book = OprBookImporter.Import(PerUnitCostJson, "src", "lic");
        UpgradeOption Opt(string unitName, string id) =>
            book.Units.Single(u => u.Name == unitName).Sections.Single().Options.Single(o => o.Id == id);

        // No costs[] at all - the flat number is all there is, on both units.
        Assert.That(Opt("Noble", "generic").Cost, Is.EqualTo(40));
        Assert.That(Opt("Protector", "generic").Cost, Is.EqualTo(40));

        // costs[] lists only the Noble, so the Protector falls through - and with no flat cost either it is
        // genuinely unpriced rather than silently free.
        Assert.That(Opt("Noble", "onlynoble").Cost, Is.EqualTo(20));
        Assert.That(Opt("Protector", "onlynoble").CostUnpriced, Is.True);
    }

    [Test]
    public void ImportedBook_Compiles_WithChosenUpgrade()
    {
        BookFile book = Import();
        var list = new BuilderList
        {
            Units = { new BuilderUnit
            {
                RosterUnitId = "u1", ModelCount = 5,
                Choices = { new UpgradeChoice { SectionId = "s1", OptionId = "o1", Count = 2 } },
            } },
        };

        UnitFileEntry unit = ListCompiler.Compile(book, list).Units.Single();
        Assert.That(unit.PointCost, Is.EqualTo(120));                       // 100 + 10×2
        Assert.That(unit.Weapons.Single(w => w.Name == "Blaster").Quantity, Is.EqualTo(3));  // 5 − 2 replaced
        Assert.That(unit.Weapons.Single(w => w.Name == "Heavy Blaster").Quantity, Is.EqualTo(2));
    }

    // #437 - the 3.6.0 snapshot shape, on a hand-trimmed excerpt of the High Elf Fleets 3.6.0 book (one unit, one
    // package, two spells; lore and product fields dropped, a few typographic characters kept on purpose). Pins:
    // the version stamp comes from versionString; an Assault weapon is ONE entry with the rule (#424); Overrun is a
    // range-0 melee weapon carrying Thrust; attacks is read as-is (already multiplied - attacksMultiplier,
    // originalCount and label are not applied); per-unit costs[] wins over the flat cost and its exactCost /
    // questCost are ignored; spells' effectSkirmish / costFormula / generation are ignored; none of it warns.
    // #477: the cannons' rule carries its OPR 3.6.1 name, Ignores Cover (3.6.0 "Anti-Cover", same rule id).
    private const string HighElfExcerpt36 = """
    {
      "uid": "7i7blhft75q9zfdc", "name": "High Elf Fleets", "versionString": "3.6.0", "gameEngine": 1,
      "gameSystemId": 2, "gameSystemSlug": "grimdark-future", "manualUnitSorting": false, "raceGroup": "Elves",
      "background": "They fled the Great War‍ - “never again”, they swore…",
      "units": [
        { "id": "NNVOyAx", "name": "Anti-Gravity Tank", "size": 1, "sizeSkirmish": 1, "cost": 535, "quality": 3, "defense": 2,
          "rules": [ {"id":"KdgwlPb8LuD2","name":"Fast","label":"Fast"}, {"id":"a0YtInGiUDd6","name":"Tough","rating":12,"label":"Tough(12)"} ],
          "weapons": [
            { "id": "_o11SyDX", "name": "Shard Cannon", "type": "ArmyBookWeapon", "count": 2, "range": 24, "attacks": 6,
              "weaponId": "RuWZrJpV", "attacksMultiplier": 2, "originalCount": 2, "label": "2x Shard Cannon (24\", A6, Ignores Cover, Fracture)",
              "specialRules": [ {"type":"ArmyBookRule","id":"efmjJPTe0Yzd","name":"Ignores Cover","label":"Ignores Cover"},
                                {"type":"ArmyBookRule","id":"JSnFcm3SCiMD","name":"Fracture","label":"Fracture"} ] },
            { "id": "i6kCRfk3", "name": "Hull Shard Cannon", "type": "ArmyBookWeapon", "count": 1, "range": 12, "attacks": 3,
              "weaponId": "Oglu9AuE", "attacksMultiplier": 1, "originalCount": 1, "label": "Hull Shard Cannon (12\", A3, Ignores Cover, Assault, Fracture)",
              "specialRules": [ {"type":"ArmyBookRule","id":"efmjJPTe0Yzd","name":"Ignores Cover","label":"Ignores Cover"},
                                {"type":"ArmyBookRule","id":"FF5ddXgx75lI","name":"Assault","label":"Assault"},
                                {"type":"ArmyBookRule","id":"JSnFcm3SCiMD","name":"Fracture","label":"Fracture"} ] },
            { "id": "mmIw7lbH", "name": "Overrun", "type": "ArmyBookWeapon", "count": 1, "range": 0, "attacks": 4,
              "weaponId": "9yR1y88z", "attacksMultiplier": 4, "originalCount": 1, "label": "Overrun (A4, Thrust)",
              "specialRules": [ {"type":"ArmyBookRule","id":"umbiz4tnEyF8","name":"Thrust","label":"Thrust"} ] }
          ],
          "items": [], "upgrades": ["D2"], "bases": { "round": "120x92", "square": "150x100" } }
      ],
      "upgradePackages": [
        { "uid": "D2", "calcErrorReason": null, "sections": [
          { "uid": "-1b_g", "id": "CinFtiX", "label": "Replace 2x Shard Cannon", "variant": "replace", "targets": ["2x Shard Cannon"],
            "options": [
              { "uid": "s7mp3", "id": "s7mp3", "cost": 55, "label": "Heavy Focal Cannon (36\", A2, AP(4), Deadly(6))",
                "costs": [ {"cost":80,"unitId":"NNVOyAx","exactCost":78.78,"questCost":235} ],
                "gains": [ {"id":null,"name":"Heavy Focal Cannon","type":"ArmyBookWeapon","count":1,"range":36,"attacks":2,
                            "attacksMultiplier":2,"weaponId":"dfhsdKVE","parentId":"x1","label":"Heavy Focal Cannon (36\", A2, AP(4), Deadly(6))",
                            "specialRules":[{"id":"17crjK7P6_w6","name":"AP","type":"ArmyBookRule","rating":4},
                                            {"id":"_mrPya5SXSqW","name":"Deadly","type":"ArmyBookRule","rating":6}]} ] }
            ] },
          { "uid": "Gz6Ba", "id": "TQrtsBr", "label": "Replace Hull Shard Cannon", "variant": "replace", "targets": ["Hull Shard Cannon"],
            "options": [
              { "uid": "hs1", "id": "hs1", "label": "Hull Shardguns (6\", A3, AP(1), Assault, Fracture)",
                "costs": [ {"cost":5,"unitId":"NNVOyAx","exactCost":4.94,"questCost":15} ],
                "gains": [ {"id":null,"name":"Hull Shardguns","type":"ArmyBookWeapon","count":1,"range":6,"attacks":3,
                            "attacksMultiplier":1,"weaponId":"hsg","label":"Hull Shardguns (6\", A3, AP(1), Assault, Fracture)",
                            "specialRules":[{"name":"AP","type":"ArmyBookRule","rating":1},{"name":"Assault","type":"ArmyBookRule"},
                                            {"name":"Fracture","type":"ArmyBookRule"}]} ] }
            ] }
        ] }
      ],
      "spells": [
        { "id": "Hql50", "cost": 15, "name": "Elemental Seeker", "type": 0, "threshold": 1, "spellbookId": "sb",
          "effect": "Pick one enemy unit within 18\" in line of sight, which takes 1 hit with Blast(3).",
          "effectSkirmish": "Pick one enemy model within 18\" in line of sight, which takes 1 hit.",
          "generation": { "effect": { "id": "QFjxWsOHTCSi", "parameters": [] } },
          "costFormula": [ { "type": "cost", "value": "return 1;", "params": { "assignment": { "inLoS": true } } } ] },
        { "id": "UVq_l", "cost": 5, "name": "Creator of Illusions", "type": 2, "threshold": 1,
          "effect": "Pick one enemy unit within 18\" in line of sight, which gets Unwieldy on its weapons in melee once (next time the effect would apply).",
          "effectSkirmish": "Pick one enemy model within 18\" in line of sight, which gets Unwieldy once.",
          "costFormula": [] }
      ]
    }
    """;

    [Test]
    public void Import36_StampsTheVersionString_AndImportsWithoutWarnings()
    {
        var warnings = new List<string>();
        BookFile book = OprBookImporter.Import(HighElfExcerpt36, "TestSource", "CC-BY-SA 4.0", warnings.Add);

        Assert.That(book.Version, Is.EqualTo("OPR v3.6.0"));
        Assert.That(book.Name, Is.EqualTo("High Elf Fleets"));
        Assert.That(book.GameSystem, Is.EqualTo(GameSystems.GrimdarkFuture));
        Assert.That(book.Spells.Select(sp => sp.Name), Is.EqualTo(new[] { "Elemental Seeker", "Creator of Illusions" }));
        Assert.That(book.Spells[0].Threshold, Is.EqualTo(1), "threshold is read as before");
        Assert.That(warnings, Is.Empty,
            "the new 3.6 fields (effectSkirmish, questCost, exactCost, attacksMultiplier, sizeSkirmish, ...) are ignored silently");
    }

    [Test]
    public void Import36_AssaultIsOneEntry_OverrunIsMeleeWithThrust_AttacksReadAsIs()
    {
        RosterUnit tank = OprBookImporter.Import(HighElfExcerpt36, "TestSource", "CC-BY-SA 4.0").Units.Single();

        Assert.That(tank.Weapons.Select(w => w.Name), Is.EqualTo(new[] { "Shard Cannon", "Hull Shard Cannon", "Overrun" }),
            "one entry per OPR weapon - no Assault copy");
        WeaponFileEntry shard = tank.Weapons[0];
        Assert.That((shard.Quantity, shard.Attacks, shard.RangeInches), Is.EqualTo((2, 6, 24)),
            "2x A6 each: attacks is the per-weapon figure already multiplied, count is the copy count");

        WeaponFileEntry hull = tank.Weapons[1];
        Assert.That(hull.RangeInches, Is.EqualTo(12));
        Assert.That(hull.SpecialRules, Does.Contain(new SpecialRuleEntry_Core("Assault")));

        WeaponFileEntry overrun = tank.Weapons[2];
        Assert.That((overrun.RangeInches, overrun.Attacks), Is.EqualTo((0, 4)));
        Assert.That(overrun.SpecialRules, Is.EqualTo(new SpecialRuleEntry[] { new SpecialRuleEntry_Core("Thrust") }));

        WeaponFileEntry shardguns = tank.Sections.Single(sec => sec.Label == "Replace Hull Shard Cannon")
            .Options.Single().WeaponsGained.Single();
        Assert.That(shardguns.ArmorPenetration, Is.EqualTo(1));
        Assert.That(shardguns.SpecialRules, Is.EqualTo(new SpecialRuleEntry[]
            { new SpecialRuleEntry_Core("Assault"), new SpecialRuleEntry_Core("Fracture") }), "a gained Assault weapon too");
    }

    // #438: a base-loadout item that bundles weapons (3.6 mounts and crews - Jackals' Charger Beast, Goblins' Spider
    // Mounts) keeps them: they join the unit's weapons (one copy per item) and are recorded on the item, so a Replace
    // that removes the item removes them too. A "Replace <weapon>" target now finds the weapon.
    private const string BeastJson = """
    {
      "name": "Beast Book", "versionString": "3.6.0",
      "units": [
        { "id": "rid", "name": "Spider Riders", "size": 5, "cost": 100, "quality": 5, "defense": 5,
          "weapons": [ { "name": "Hand Weapon", "count": 5, "range": 0, "attacks": 1, "specialRules": [] } ],
          "items": [ { "name": "Spider Mounts", "type": "ArmyBookItem", "count": 5, "content": [
            { "type": "ArmyBookRule", "name": "Strider" },
            { "type": "ArmyBookWeapon", "name": "Poison Fangs", "count": 1, "range": 0, "attacks": 1,
              "specialRules": [ { "name": "Poison" } ] } ] } ],
          "upgrades": ["P1"] }
      ],
      "upgradePackages": [
        { "uid": "P1", "sections": [
          { "uid": "mounts", "label": "Replace all Spider Mounts", "variant": "replace", "affects": {"type": "all"},
            "targets": ["Spider Mounts"],
            "options": [ { "uid": "wolves", "label": "Wolf Mounts (Fast)", "cost": 10, "gains": [
              { "type": "ArmyBookItem", "name": "Wolf Mounts", "count": 1, "content": [ { "type": "ArmyBookRule", "name": "Fast" } ] } ] } ] }
        ] }
      ]
    }
    """;

    [Test]
    public void Import36_ABaseItemsNestedWeapons_JoinTheUnit_AndAreRecordedOnTheItem()
    {
        RosterUnit riders = OprBookImporter.Import(BeastJson, "TestSource", "CC-BY-SA 4.0").Units.Single();

        WeaponFileEntry fangs = riders.Weapons.Single(w => w.Name == "Poison Fangs");
        Assert.That(fangs.Quantity, Is.EqualTo(5), "one per mount");
        Assert.That(fangs.SpecialRules, Is.EqualTo(new SpecialRuleEntry[] { new SpecialRuleEntry_Core("Poison") }));

        ItemEntry mounts = riders.Items.Single();
        Assert.That(mounts.Rules, Is.EqualTo(new SpecialRuleEntry[] { new SpecialRuleEntry_Core("Strider") }));
        Assert.That(mounts.Weapons!.Select(w => (w.Name, w.Quantity)), Is.EqualTo(new[] { ("Poison Fangs", 1) }),
            "per ONE item");
    }

    [Test]
    public void Compile_ReplacingAWeaponBundlingItem_RemovesItsWeaponsToo()
    {
        BookFile book = OprBookImporter.Import(BeastJson, "TestSource", "CC-BY-SA 4.0");
        RosterUnit riders = book.Units.Single();
        var bu = new BuilderUnit { RosterUnitId = riders.Id, ModelCount = 5 };

        (UnitFileEntry before, _) = ListCompiler.CompileUnitDetailed(book, bu);
        Assert.That(before.Weapons.Single(w => w.Name == "Poison Fangs").Quantity, Is.EqualTo(5));

        bu.Choices.Add(new UpgradeChoice { SectionId = "mounts", OptionId = "wolves", Count = 1 });
        (UnitFileEntry after, List<ItemEntry> items) = ListCompiler.CompileUnitDetailed(book, bu);
        Assert.That(after.Weapons.Any(w => w.Name == "Poison Fangs"), Is.False, "the spiders' fangs leave with them");
        Assert.That(after.Weapons.Single(w => w.Name == "Hand Weapon").Quantity, Is.EqualTo(5));
        Assert.That(items.Select(i => i.Name), Is.EqualTo(new[] { "Wolf Mounts" }));
        Assert.That(after.PointCost, Is.EqualTo(110));
    }

    // #438: Army Forge regenerates every section `id` per request (two fetches of an unchanged book disagree on all of
    // them); the section `uid` is stable, so it keys the section and a re-bake keeps saved Forge picks valid.
    [Test]
    public void Import36_SectionIdIsTheStableUid_NotThePerRequestId()
    {
        RosterUnit tank = OprBookImporter.Import(HighElfExcerpt36, "TestSource", "CC-BY-SA 4.0").Units.Single();

        Assert.That(tank.Sections.Select(sec => sec.Id), Is.EqualTo(new[] { "-1b_g", "Gz6Ba" }));
    }

    [Test]
    public void Import36_PricesEachOptionFromTheUnitsCostsEntry()
    {
        RosterUnit tank = OprBookImporter.Import(HighElfExcerpt36, "TestSource", "CC-BY-SA 4.0").Units.Single();

        UpgradeOption focal = tank.Sections.Single(sec => sec.Label == "Replace 2x Shard Cannon").Options.Single();
        Assert.That((focal.Cost, focal.CostUnpriced), Is.EqualTo((80, false)), "costs[].cost, not the flat 55 nor exactCost 78.78");
        UpgradeOption shardguns = tank.Sections.Single(sec => sec.Label == "Replace Hull Shard Cannon").Options.Single();
        Assert.That((shardguns.Cost, shardguns.CostUnpriced), Is.EqualTo((5, false)), "no flat cost at all - costs[] alone prices it");
    }

    [Test]
    public void Import36_FoldsZeroWidthAndTypographicCharacters()
    {
        Assert.That(OprBookImporter.AsciiFold("War‍ - “never”…"), Is.EqualTo("War - \"never\"..."));
        foreach (char zeroWidth in new[] { '​', '‌', '‍', '⁠', '﻿' })
        {
            var leftovers = new List<string>();
            Assert.That(OprBookImporter.AsciiFold($"a{zeroWidth}b", leftovers.Add), Is.EqualTo("ab"));
            Assert.That(leftovers, Is.Empty, $"U+{(int)zeroWidth:X4} folds to nothing, it does not survive as '?'");
        }
    }

    // #437: OPR 3.6's index lists a 0-unit PARENT entry per daemon family beside the real "Daemons of X" books.
    [Test]
    public void Import_AParentEntry_WarnsAndIsDetectable()
    {
        const string parent = """
        { "uid": "i4ZEAmqeFSfAcw3f", "name": "Wormhole Daemons", "versionString": "3.6.0", "gameSystemSlug": "grimdark-future",
          "factionName": "Wormhole Daemons", "units": [], "upgradePackages": [], "spells": [] }
        """;
        var warnings = new List<string>();
        BookFile book = OprBookImporter.Import(parent, "src", "lic", warnings.Add);

        Assert.That(OprBookImporter.IsParentEntry(book), Is.True);
        Assert.That(warnings, Has.One.Contains("parent entry"));
        Assert.That(OprBookImporter.IsParentEntry(OprBookImporter.Import(HighElfExcerpt36, "src", "lic")), Is.False);
    }
}
