using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FDG.Rules.Definitions;
using FDG.Rules.Foundation;
using FDG.SaveLoad;

namespace FDG.ArmyBuilding
{
    // #153 (P0b) — one-time importer: OnePageRules Army Forge JSON (/api/army-books/<uid>) → our BookFile.
    // Captures FUNCTIONAL game data only (unit stats, weapons, point costs, upgrade options, rule names). It
    // never reads the book's background/lore prose. Imported data is OPR's, used under CC-BY-SA — Import stamps
    // Source + License on the book. Special rules import as name references; the engine already skips rules it
    // doesn't implement (so unimplemented OPR rules are inert, not errors). The importer emits RuleDefinitions
    // only for spell-synthesized effects (see the Spells section); curated definitions for faction rules come
    // from a rule-supplement file merged by BookRuleSupplement (Apply here via the optional import argument).
    //
    // Fidelity notes (v1 — recorded, not silently dropped):
    //   • affects "exactly N" / "up to N" → mapped to Any (user picks the count); the exact/max bound is not
    //     yet enforced (P4 validation).
    //   • Model-count upgrades (combined units / "+N models") are not synthesized as AddModels — units import
    //     at their base size.
    public static class OprBookImporter
    {
        // OPR's JSON types numeric fields loosely — a rating/count can arrive as a number OR a string (and a
        // string field like a base size could plausibly arrive as a bare number). Tolerant converters keep the
        // import from throwing on that. Shared with OprListImporter (#241) — same corpus, same looseness.
        internal static readonly JsonSerializerOptions ReadOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new LooseIntConverter(), new LooseNullableIntConverter(), new LooseStringConverter() },
        };

        private sealed class LooseIntConverter : JsonConverter<int>
        {
            public override int Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => ReadLooseInt(ref r) ?? 0;
            public override void Write(Utf8JsonWriter w, int v, JsonSerializerOptions o) => w.WriteNumberValue(v);
        }

        private sealed class LooseNullableIntConverter : JsonConverter<int?>
        {
            public override int? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => ReadLooseInt(ref r);
            public override void Write(Utf8JsonWriter w, int? v, JsonSerializerOptions o)
            {
                if (v.HasValue) w.WriteNumberValue(v.Value); else w.WriteNullValue();
            }
        }

        private static int? ReadLooseInt(ref Utf8JsonReader r) => r.TokenType switch
        {
            JsonTokenType.Number => r.TryGetInt32(out int i) ? i : (int)r.GetDouble(),
            JsonTokenType.String => int.TryParse(r.GetString(), out int v) ? v : null,
            _ => null,
        };

        private sealed class LooseStringConverter : JsonConverter<string?>
        {
            public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
            {
                switch (r.TokenType)
                {
                    case JsonTokenType.String: return r.GetString();
                    case JsonTokenType.Number: return r.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture);
                    case JsonTokenType.True: return "true";
                    case JsonTokenType.False: return "false";
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        r.Skip(); return null;
                    default: return null;
                }
            }

            public override void Write(Utf8JsonWriter w, string? v, JsonSerializerOptions o)
            {
                if (v is null) w.WriteNullValue(); else w.WriteStringValue(v);
            }
        }

        public static BookFile Import(string oprJson, string source, string license, Action<string>? warn = null)
        {
            // Game text is ASCII-only (see CLAUDE.md) — the app's font atlas bakes no glyphs beyond Latin-1,
            // so OPR's typographic characters (em-dashes, curly quotes, macrons like the i-macron in some
            // Alien Hives text) would render as '?'. Fold every string VALUE in the document up front so all
            // imported text lands ASCII. Value-by-value via JsonNode, NOT on the raw text: folding a curly
            // double quote to '"' inside raw JSON would terminate the string and corrupt the document.
            OprBook opr;
            try
            {
                oprJson = AsciiFoldJsonValues(oprJson, warn);
                opr = JsonSerializer.Deserialize<OprBook>(oprJson, ReadOpts)
                    ?? throw new InvalidOperationException("OPR army-book JSON did not deserialize.");
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Malformed OPR army-book JSON: {ex.Message}", ex);
            }

            var packages = (opr.UpgradePackages ?? new()).Where(p => p.Uid is not null)
                .ToDictionary(p => p.Uid!, p => p);

            var book = new BookFile
            {
                Name = opr.Name ?? "Imported Book",
                Faction = opr.Name ?? string.Empty,
                Version = opr.VersionString is null ? string.Empty : $"OPR v{opr.VersionString}",
                Source = source,
                License = license,
                // #378: which OPR game system the book belongs to. Absent in the JSON leaves the field
                // null, which every consumer reads as Grimdark Future (GameSystems.Normalize).
                GameSystem = string.IsNullOrWhiteSpace(opr.GameSystemSlug) ? null : opr.GameSystemSlug,
            };

            // #239: stamp the faction's default effect sets so armies forged from this book inherit
            // them (no-op for a faction the assigner's table doesn't know).
            WeaponEffectAssigner.ApplyToBook(book);

            foreach (OprUnit unit in opr.Units ?? new())
                book.Units.Add(MapUnit(unit, packages, warn));

            DisambiguateAmbiguousRuleNames(book);

            foreach (OprSpell spell in opr.Spells ?? new())
            {
                SpellDefinition? parsed = TryParseSpell(spell, out SpecialRuleDefinition? synthesized);
                if (parsed is null)
                {
                    warn?.Invoke(DescribeSkippedSpell(spell));
                    continue;
                }

                book.Spells.Add(parsed);
                if (synthesized is not null && !book.RuleDefinitions.Any(d =>
                        string.Equals(d.Name, synthesized.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    book.RuleDefinitions.Add(synthesized);
                }
            }

            // #437: OPR 3.6 lists a 0-unit PARENT entry per daemon family ("Wormhole Daemons", "Rift Daemons") beside
            // the real "Daemons of X" books. It imports cleanly to an empty book, which is never what a caller wants -
            // say so (the --import-opr tool then refuses to write it; see IsParentEntry).
            if (IsParentEntry(book))
                warn?.Invoke($"Book '{book.Name}' has no units and no spells - an Army Forge parent entry, not a playable army book.");

            return book;
        }

        /// <summary>#437: true for an Army Forge PARENT entry - a book with no units and no spells (OPR 3.6's
        /// "Wormhole Daemons" / "Rift Daemons", whose content lives in the "Daemons of X" books). Index-driven fetches
        /// and the bake skip these; the index carries the same fact as <c>unitCount: 0</c>.</summary>
        public static bool IsParentEntry(BookFile book) => book.Units.Count == 0 && book.Spells.Count == 0;

        /// <summary>
        /// Re-parses ONLY the spells of <paramref name="book"/> from its OPR source JSON, leaving every
        /// other facet untouched (#377). The bundled books carry post-bake passes pulled from the live
        /// API (#219 per-unit prices, #383 per-model section shapes), so a full re-import would regress
        /// them — spell re-parsing gets the same targeted-stamp treatment those passes got. Replaces
        /// <see cref="BookFile.Spells"/> wholesale and swaps each synthesized "&lt;Spell&gt; Effect"
        /// definition by name (other rule definitions, including supplement embeds, are untouched).
        /// Returns the number of spells stamped; unparseable spells warn and drop, exactly as import does.
        /// </summary>
        public static int RestampSpells(BookFile book, string oprJson, Action<string>? warn = null)
        {
            OprBook opr;
            try
            {
                oprJson = AsciiFoldJsonValues(oprJson, warn);
                opr = JsonSerializer.Deserialize<OprBook>(oprJson, ReadOpts)
                    ?? throw new InvalidOperationException("OPR army-book JSON did not deserialize.");
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Malformed OPR army-book JSON: {ex.Message}", ex);
            }

            book.Spells.Clear();
            foreach (OprSpell spell in opr.Spells ?? new())
            {
                SpellDefinition? parsed = TryParseSpell(spell, out SpecialRuleDefinition? synthesized);
                if (parsed is null)
                {
                    warn?.Invoke(DescribeSkippedSpell(spell));
                    continue;
                }

                book.Spells.Add(parsed);
                if (synthesized is not null)
                {
                    // Replace in place (not remove+append) so an unchanged synthesized definition keeps
                    // its position and the re-stamped file diffs only where spells actually changed.
                    int existing = book.RuleDefinitions.FindIndex(d =>
                        string.Equals(d.Name, synthesized.Name, StringComparison.OrdinalIgnoreCase));
                    if (existing >= 0)
                    {
                        book.RuleDefinitions[existing] = synthesized;
                    }
                    else
                    {
                        book.RuleDefinitions.Add(synthesized);
                    }
                }
            }

            return book.Spells.Count;
        }

        /// <summary>Parses the JSON and ASCII-folds every string value (leaves, not property names — those
        /// are ASCII schema keys), then re-serializes. The serializer re-escapes any quote the fold
        /// introduced, so the document stays well-formed.</summary>
        internal static string AsciiFoldJsonValues(string json, Action<string>? warn = null)
        {
            if (json.All(c => c <= 127)) return json;

            System.Text.Json.Nodes.JsonNode? root = System.Text.Json.Nodes.JsonNode.Parse(json);
            if (root is null) return json;
            FoldNode(root, warn);
            return root.ToJsonString();
        }

        private static void FoldNode(System.Text.Json.Nodes.JsonNode node, Action<string>? warn)
        {
            switch (node)
            {
                case System.Text.Json.Nodes.JsonObject obj:
                    foreach (var pair in obj.ToList())
                    {
                        if (pair.Value is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out string? s))
                            obj[pair.Key] = AsciiFold(s, warn);
                        else if (pair.Value is not null)
                            FoldNode(pair.Value, warn);
                    }
                    break;
                case System.Text.Json.Nodes.JsonArray arr:
                    for (int i = 0; i < arr.Count; i++)
                    {
                        if (arr[i] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out string? s))
                            arr[i] = AsciiFold(s, warn);
                        else if (arr[i] is not null)
                            FoldNode(arr[i]!, warn);
                    }
                    break;
            }
        }

        /// <summary>
        /// Folds text to ASCII: typographic punctuation maps to its plain equivalent, accented letters lose
        /// their diacritics via NFD decomposition (i-macron -> i). Anything still non-ASCII after both passes
        /// is kept as-is and reported through <paramref name="warn"/> — never silently mangled.
        /// </summary>
        internal static string AsciiFold(string text, Action<string>? warn = null)
        {
            if (text.All(c => c <= 127)) return text;

            var sb = new System.Text.StringBuilder(text.Length);
            foreach (char c in text.Normalize(System.Text.NormalizationForm.FormD))
            {
                if (c <= 127) { sb.Append(c); continue; }
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) ==
                    System.Globalization.UnicodeCategory.NonSpacingMark) continue; // combining accent from NFD
                sb.Append(c switch
                {
                    '‐' or '‑' or '‒' or '–' or '—' or '―' or '−' => "-",
                    '‘' or '’' or 'ʼ' => "'",
                    '“' or '”' => "\"",
                    '…' => "...",
                    ' ' => " ",  // no-break space
                    // #437: zero-width format characters (the 3.6.0 AoF snapshots carry U+200D in seven books'
                    // text) have no visible form, so they fold to nothing rather than survive as '?'.
                    '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF' => "",
                    '×' => "x",  // multiplication sign
                    '→' => "->",
                    '≤' => "<=",
                    '≥' => ">=",
                    _ => c.ToString(),
                });
            }

            string folded = sb.ToString().Normalize(System.Text.NormalizationForm.FormC);
            char[] leftovers = folded.Where(c => c > 127).Distinct().ToArray();
            if (leftovers.Length > 0)
            {
                warn?.Invoke("Non-ASCII characters survived the import fold (will render as '?' in-game): " +
                    string.Join(", ", leftovers.Select(c => $"U+{(int)c:X4} '{c}'")));
            }
            return folded;
        }

        private static RosterUnit MapUnit(OprUnit unit, IReadOnlyDictionary<string, OprPackage> packages,
            Action<string>? warn = null)
        {
            // Mapped up front: #225 defect B estimates a missing base from the unit's rules (Hero + Tough).
            List<SpecialRuleEntry> rules = (unit.Rules ?? new()).Select(MapRule).ToList();

            var roster = new RosterUnit
            {
                Id = unit.Id ?? Guid.NewGuid().ToString("N")[..8],
                Name = unit.Name ?? "Unit",
                Quality = unit.Quality,
                Defense = unit.Defense,
                BaseModelCount = Math.Max(1, unit.Size),
                MinModels = Math.Max(1, unit.Size),
                MaxModels = Math.Max(1, unit.Size),
                BasePointCost = unit.Cost,
                Base = MapBase(unit.Bases, rules, unit.Name, warn),
                Weapons = (unit.Weapons ?? new()).Select(MapWeapon).ToList(),
                Rules = rules,
                Items = (unit.Items ?? new()).Select(MapItem).ToList(),
            };

            // #438: a base-loadout item's nested weapons fight too (OPR 3.6 mounts and crews - the Jackals Charger Beast
            // has NO weapon outside its "Beast Rider", the Goblin Pump Plane's Bombing Run rides in its "Bomber Plane").
            // They used to be dropped here; one copy per item.
            foreach (OprGain item in unit.Items ?? new())
                foreach (OprGain inner in (item.Content ?? new()).Where(c => c.Type == "ArmyBookWeapon"))
                {
                    WeaponFileEntry weapon = WeaponFromGain(inner);
                    weapon.Quantity *= Math.Max(1, item.Count ?? 1);
                    roster.Weapons.Add(weapon);
                }

            // Resolve the unit's referenced upgrade packages → their sections.
            foreach (string pkgUid in unit.Upgrades ?? new())
                if (packages.TryGetValue(pkgUid, out OprPackage? pkg))
                    foreach (OprSection section in pkg.Sections ?? new())
                        roster.Sections.Add(MapSection(section, roster.Id));

            // #461: the few places the published data cannot work as written (see OprDataCorrections).
            OprDataCorrections.Apply(roster, warn);

            return roster;
        }

        private static WeaponFileEntry MapWeapon(OprWeapon w)
        {
            var weapon = new WeaponFileEntry
            {
                Name = w.Name ?? "Weapon",
                Quantity = Math.Max(1, w.Count ?? 1),
                RangeInches = w.Range ?? 0,
                Attacks = w.Attacks ?? 0,
            };
            ApplyRules(weapon, w.SpecialRules);
            return weapon;
        }

        // AP folds into the numeric ArmorPenetration field; every other rule rides SpecialRules.
        private static void ApplyRules(WeaponFileEntry weapon, List<OprRule>? rules)
        {
            foreach (OprRule r in rules ?? new())
            {
                if (r.Name == "AP" && int.TryParse(r.Rating, out int ap)) weapon.ArmorPenetration = ap;
                else weapon.SpecialRules.Add(MapRule(r));
            }
        }

        // #197 P17: a non-numeric, non-empty rating is a TEXT argument (Spawn(Spores [5])); flattening
        // it to the bare name is how Spawn shipped dead.
        private static SpecialRuleEntry MapRule(OprRule r) =>
            int.TryParse(r.Rating, out int rating)
                ? new SpecialRuleEntry_CoreNumeric(r.Name ?? "Rule", rating)
                : !string.IsNullOrWhiteSpace(r.Rating)
                    ? new SpecialRuleEntry_Text(r.Name ?? "Rule", r.Rating!.Trim())
                    : new SpecialRuleEntry_Core(r.Name ?? "Rule");

        // #197 (Darkborn) -> #432: OPR 3.5 reused the bare name "Darkborn" for two different rules (Dark
        // Brothers' defensive debuff, Dark Prime Brothers' offensive self-buff), so the importer routed it to the
        // catalog's "Darkborn (Defensive)" / "Darkborn (Offensive)" by army. OPR 3.6 gives both books the same
        // rule ("...that enemy unit gets -4"/-2" range to a min. of 6""), defined under the bare name in the GDF
        // supplement, so the bare name is no longer rewritten. The two catalog entries stay only for pre-3.6 army
        // files and the not-yet-rebaked books that name them (#436 removes them).
        //
        // #197 P8 (Dangerous Terrain Debuff) -> #434: OPR 3.5 reused the name six armies wide - four books printed
        // the deferred "counts as being in Dangerous Terrain once (next time the effect would apply)", while Lust
        // Disciples and War Disciples printed an IMMEDIATE "must take a Dangerous Terrain test", which the importer
        // renamed to "Dangerous Terrain Debuff (Immediate)" for those two armies. OPR 3.6 prints the deferred text
        // ("... in line of sight, which counts as being in Dangerous terrain once ...") in all six GDF books (and
        // all five AoF ones), so nothing is renamed any more. The "(Immediate)" definition stays only for the
        // not-yet-rebaked 3.5 books and pre-3.6 army files that name it (#436 removes it, #438 re-bakes). The map
        // and its plumbing stay: a future book that reuses a name for two rules needs exactly this.
        // Keyed by the book's CURRENT OPR name (#437: callers pass OprBookNames.Current, so a renamed book keeps its row).
        private static readonly Dictionary<(string Army, string Rule), string> AmbiguousRuleNames = new();

        private static void DisambiguateAmbiguousRuleNames(BookFile book)
        {
            string current = OprBookNames.Current(book.Name, book.GameSystem);
            void Fix(List<SpecialRuleEntry> rules)
            {
                for (int i = 0; i < rules.Count; i++)
                    rules[i] = Disambiguate(current, rules[i]);
            }

            foreach (RosterUnit unit in book.Units)
            {
                Fix(unit.Rules);
                foreach (WeaponFileEntry w in unit.Weapons) Fix(w.SpecialRules);
                foreach (ItemEntry item in unit.Items) Fix(item.Rules);
                foreach (UpgradeSection section in unit.Sections)
                    foreach (UpgradeOption option in section.Options)
                    {
                        Fix(option.RulesGained);
                        foreach (WeaponFileEntry w in option.WeaponsGained) Fix(w.SpecialRules);
                        foreach (ItemEntry item in option.ItemsGained) Fix(item.Rules);
                    }
            }
        }

        internal static SpecialRuleEntry Disambiguate(string armyName, SpecialRuleEntry entry)
        {
            string? name = entry switch
            {
                SpecialRuleEntry_Core core => core.Name,
                SpecialRuleEntry_CoreNumeric numeric => numeric.Name,
                _ => null,
            };
            if (name is null || !AmbiguousRuleNames.TryGetValue((armyName, name), out string? canonical))
                return entry;

            return entry switch
            {
                SpecialRuleEntry_CoreNumeric numeric => new SpecialRuleEntry_CoreNumeric(canonical, numeric.NumericValue),
                _ => new SpecialRuleEntry_Core(canonical),
            };
        }

        private static UpgradeSection MapSection(OprSection s, string unitId)
        {
            // OPR affects: "all" (every matched target), "any" (0..present), "exactly N"/"up to N" (bounded),
            // or null ("replace one" = up to 1). A bound of 1 collapses to the One toggle; >1 is a capped stepper.
            string? type = s.Affects?.Type;
            int value = s.Affects?.Value ?? 0;
            UpgradeAffects affects;
            int maxApplications = 0;
            switch (type)
            {
                case "all": affects = UpgradeAffects.All; break;
                case "any": affects = UpgradeAffects.Any; break;
                case "exactly" or "up to":
                    if (value <= 1) affects = UpgradeAffects.One;
                    else { affects = UpgradeAffects.Any; maxApplications = value; }
                    break;
                default: affects = UpgradeAffects.One; break;
            }

            // OPR select: the PICK bound — "Upgrade with one:" ({exactly,1}), "up to two", or "any" (every
            // option may be taken). Distinct from affects (how many MODELS an application touches). Absent →
            // one pick. Corpus-wide, non-"exactly 1" selects appear on upgrade/attachment sections and on
            // counted replace sections (where the stepper, not MaxPicks, is the bound — harmless either way).
            int maxPicks = s.Select?.Type switch
            {
                "any" => Math.Max(1, (s.Options ?? new()).Count),
                "exactly" or "up to" => Math.Max(1, s.Select?.Value ?? 1),
                _ => 1,
            };

            // #383: "Any model may replace/take ..." — select "any" + model:true on a replace/attachment
            // section means each MODEL may make this pick once, repeatable across models: a counted stepper
            // (Affects=Any, charged per application) whose section-wide total is capped at the unit's
            // current model count (PerModelBudget). Distinct from the identically-selected plain-upgrade
            // shapes, which are option SUBSETS: "Upgrade with any" (no model flag — each option once) and
            // "Upgrade all models / one model with any" (variant upgrade + model:true — each option once,
            // applied to all/one model). On the model sections, `affects` describes what one application
            // CONSUMES ("exactly 1" target, or absent = the model's whole set), not a count bound, so the
            // One it mapped to above is overridden; maxApplications stays as mapped (0 corpus-wide here).
            bool perModelBudget = s.Select?.Type == "any" && s.Model == true
                && (s.Variant == "replace" || s.Variant == "attachment");
            if (perModelBudget)
            {
                affects = UpgradeAffects.Any;
            }

            return new UpgradeSection
            {
                // #438: the section `uid` first. Army Forge regenerates a section's `id` on EVERY request (two fetches
                // of the same unchanged book disagree on all of them), while `uid` is stable and unique per unit across
                // the whole 3.6.0 corpus - so a re-fetch no longer re-keys every saved Forge pick, and a share list's
                // selectedUpgrades (which carry the uid) match the section directly.
                Id = s.Uid ?? s.Id ?? Guid.NewGuid().ToString("N")[..8],
                Label = s.Label ?? string.Empty,
                // "attachment" ("Take one X attachment") is additive like upgrade — only "replace" swaps.
                Variant = s.Variant == "replace" ? UpgradeVariant.Replace : UpgradeVariant.Upgrade,
                Affects = affects,
                MaxApplications = maxApplications,
                MaxPicks = maxPicks,
                PerModelBudget = perModelBudget,
                Targets = s.Targets ?? new(),
                Options = (s.Options ?? new()).Select(o => MapOption(o, unitId)).ToList(),
            };
        }

        private static UpgradeOption MapOption(OprOption o, string unitId)
        {
            // #261: the per-unit `costs` entry WINS; the flat scalar is only a fallback. Both keys are
            // usually present and they usually disagree (3314 of 8434 (unit, option) pairs across the 47
            // bundled books), because the same option costs differently on different units - the flat
            // number is a leftover generic price, and Army Forge itself charges the per-unit one. Reading
            // flat-first (#219's original order) mispriced 39% of the corpus: e.g. High Elf Fleets'
            // Anti-Gravity Tank charged 65 for a Hologram Field that Army Forge prices at 30, and 55 for a
            // 45-point Prism Cannon. Only an option with NEITHER key stays CostUnpriced.
            int? resolvedCost = o.Costs?.FirstOrDefault(c => c.UnitId == unitId)?.Cost ?? o.Cost;
            var option = new UpgradeOption
            {
                Id = o.Id ?? o.Uid ?? Guid.NewGuid().ToString("N")[..8],
                Label = o.Label ?? string.Empty,
                Cost = resolvedCost ?? 0,
                CostUnpriced = resolvedCost is null,
            };
            foreach (OprGain g in o.Gains ?? new())
                AddGain(option, g);
            return option;
        }

        // A gain is a weapon, a rule, or a named item bundling rules (kept as an ItemEntry so the name survives
        // for display and Replace targeting; any weapon nested in an item's content is routed to WeaponsGained).
        private static void AddGain(UpgradeOption option, OprGain g)
        {
            switch (g.Type)
            {
                case "ArmyBookWeapon":
                    option.WeaponsGained.Add(WeaponFromGain(g));
                    break;
                case "ArmyBookRule":
                    option.RulesGained.Add(MapRule(new OprRule { Name = g.Name, Rating = g.Rating }));
                    break;
                case "ArmyBookItem":
                    var item = MapItem(g);
                    foreach (OprGain inner in (g.Content ?? new()).Where(c => c.Type == "ArmyBookWeapon"))
                        AddGain(option, inner);
                    option.ItemsGained.Add(item);
                    break;
            }
        }

        // ── Spells ───────────────────────────────────────────────────────────────────────────────────────
        // OPR spell effects are formulaic prose; the corpus shapes map onto the #033/#034 vocabulary:
        //   "…which takes 4 hits with AP(2)."                                      → Effect.DealHits
        //   "…which get X once (next time the effect would apply)."                → Effect.AddRule (NextTrigger)
        //   "…which friendly units get X against once…"                            → Effect.MarkTarget
        //   "…which must take a morale test. If failed, it becomes fatigued."      → Effect.MoraleTestThen(ApplyFatigue)
        //   "…must take a morale test. If failed you may move it by up to 6\"…"    → Effect.MoraleTestThen(TriggeredMove)
        //   "…which moves +2\" when using Advance actions and +4\" when using      → AddRule of a SYNTHESIZED
        //    Rush/Charge actions once…" / "…which loses AP(1) on its weapons        book-embedded rule (below)
        //    when shooting once…"
        //   "…which loses 2 spell tokens. Note that the target may not spend…"     → Effect.ConsumeToken(SpellTokens)
        //
        // #439 (OPR 3.6.0): grants and marks are worded "gets X ON ITS/THEIR WEAPONS when shooting / in melee / when
        // attacking" (or bare "on their weapons"). The suffix is a scope, not part of the rule's name:
        // CanonicalGrantName folds it onto the catalog's grant names ("X when shooting", "X in melee", "X when
        // attacking", bare "X"), and "+6\" range on its weapons when shooting" onto Increased Shooting Range - the
        // names the auras, the supplement's Buff/Mark abilities and the units already grant. Damage spells name 3.6
        // weapon rules (Smash, Fracture, Pierce, Purge, ...) in their "with" clause; those ride WithRules unchanged,
        // and "Roll as many dice as hits to see if \"on rolls of 6\" effects trigger" needs no flag (the spell
        // pipeline always rolls its hits as dice for the on-6 fold - SyntheticHitResolution).
        // A "model" target maps to TargetSelector.SingleModel (the "unit of [1]" wording). AP folds into
        // DealHits.ArmorPenetration like weapon import; other rule names ride WithRules and resolve at army
        // load with the usual skip-unknown tolerance. Anything that doesn't match is SKIPPED with a warning —
        // never silently, and never imported half-wrong.
        //
        // Synthesized rules: the movement/AP shapes have no core rule to grant, so the importer emits a
        // "<Spell Name> Effect" SpecialRuleDefinition into book.RuleDefinitions (the #059 embedded channel —
        // regenerated with the book, so nothing to hand-maintain) and the spell grants it by name with
        // NextTrigger, exactly like the grant family. Each synthesized definition is RuleValidator-checked
        // here; a violation skips the spell rather than shipping a book that fails the load gate.
        //
        // Line of sight (#429, Core Rules v3.6.0): the Caster rule no longer requires the target to be in line of
        // sight - each spell says so itself ("Pick one enemy unit within 18\" in line of sight, ..."). So
        // TargetSelector.RequireLineOfSight is true exactly when the spell's text carries an "in line of sight"
        // clause (any casing), whatever its effect shape; a spell without one may target out of sight. In the
        // 3.6.0 snapshots every such clause sits in the opening "Pick ... within N\"" target clause.

        private static readonly Regex SpellShape = new(
            "^pick (?<count>one|two|three|up to two|up to three) (?<aff>enemy|friendly) (?<kind>units?|models?) within (?<range>\\d+)\"",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // #429 - the per-spell LoS clause. Matched anywhere in the text: the corpus only ever writes it in the
        // target clause, and a looser anchor costs nothing while a stricter one would silently drop a variant.
        private static readonly Regex LineOfSightClause = new(
            "\\bin line of sight\\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>#429 - true when an OPR spell's text demands line of sight to its target (the 3.6 "in line
        /// of sight" clause). Internal for the importer tests.</summary>
        internal static bool SpellTextRequiresLineOfSight(string spellText) =>
            LineOfSightClause.IsMatch(spellText ?? string.Empty);

        private static readonly Regex DamageShape = new(
            "which takes? (?<hits>\\d+) hits?(?: with (?<rules>[^.]+))?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // #439: the OPR 3.6 weapon-scoped grant suffix - "Shred on its weapons when shooting", "Rending on their weapons
        // in melee", "Bane on their weapons when attacking", "Indirect on their weapons". Anchored at both ends: it
        // reads the whole captured grant phrase.
        private static readonly Regex WeaponScopedGrant = new(
            "^(?<rule>.+?) on (?:its|their) weapons(?: (?<kind>when shooting|in melee|when attacking))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RangeBonusGrant = new(
            "^\\+(?<inches>\\d+)\" range$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>#439 - the rule NAME a spell's grant or mark phrase stands for. OPR 3.6 writes the scope into the
        /// phrase ("gets Shred on its weapons when shooting"); the catalog names the same rules without it ("Shred
        /// when shooting", "Rending in melee", "Bane when attacking", bare "Indirect" / "Surge" for "on their weapons"),
        /// and "+6\" range on its weapons when shooting" is Increased Shooting Range (the supplement's Buff / Mark grant
        /// it under that name too). Phrases without the suffix come back unchanged. Internal for the importer tests.
        /// </summary>
        internal static string CanonicalGrantName(string phrase)
        {
            string trimmed = (phrase ?? string.Empty).Trim();
            Match scoped = WeaponScopedGrant.Match(trimmed);
            if (!scoped.Success) return trimmed;

            string rule = scoped.Groups["rule"].Value.Trim();
            string kind = scoped.Groups["kind"].Success ? scoped.Groups["kind"].Value.ToLowerInvariant() : string.Empty;
            if (kind == "when shooting" && RangeBonusGrant.Match(rule) is { Success: true } range)
            {
                // Increased Shooting Range is the +6" member; another bonus keeps its phrase name, which resolves
                // nowhere and so fails BookSpellCoverageTests loudly instead of granting the wrong number.
                return range.Groups["inches"].Value == "6"
                    ? "Increased Shooting Range"
                    : $"+{range.Groups["inches"].Value}\" range when shooting";
            }

            return kind.Length == 0 ? rule : $"{rule} {kind}";
        }

        private static readonly Regex GrantShape = new(
            "which gets? (?<rule>.+?) once",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // The UNGATED numeric-roll-modifier subset of the grant family ("gets -1 to morale test rolls
        // once", "gets -3 to casting rolls once", "gets -1 to hit rolls when attacking once"): emitted as
        // Effect.StatModifier — the engine's token primitive the hit/save/morale/cast stages consume
        // directly (#197 P6) — NOT as an addRule of the phrase. The cast roll makes this mandatory: it
        // folds GrantedRollModifiers tokens only (no rule hook fires there), so a rule-shaped "-3 to
        // casting rolls" could never fire. Combat-kind-GATED phrases ("+1 to hit rolls in melee",
        // "+1 to hit rolls when shooting") deliberately fail this regex and stay addRule grants — their
        // gate lives in the #377 core catalog phrase rules. "when attacking" is not a gate: every roll
        // the Hit token folds into IS an attack.
        private static readonly Regex StatModifierShape = new(
            "^(?<delta>[+-]\\d+) to (?<roll>hit|defense|morale test|casting) rolls( when attacking)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // "...which friendly units get X against once" — the mark family (#034): the rule lands on friendlies
        // ATTACKING the picked target, i.e. Effect.MarkTarget.
        // #439: the verb is optional - AoF Dragon Empire's Ancestral Guidance reads "which friendly units Indirect on
        // their weapons against once" in the 3.6.0 source (the "get" dropped); the mark is the only reading.
        private static readonly Regex MarkShape = new(
            "which friendly units (?:gets? )?(?<rule>.+?) against",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // "...which moves +2\" when using Advance actions and +4\" when using Rush/Charge actions once" —
        // Shock Speed / Deceleration Rune. No core rule carries arbitrary signed bonuses, so this synthesizes one.
        private static readonly Regex MoveShape = new(
            "which moves? (?<adv>[+-]?\\d+)\" when using Advance actions and (?<rc>[+-]?\\d+)\" when using Rush/Charge actions once",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // "...which loses AP(1) on its weapons when shooting once" — Corrode Weapons (3.5 wrote it without "on its
        // weapons"; #439 accepts both). Synthesizes an attacker-side ReduceArmorPenetration rule (same
        // floored-at-AP(0) primitive Fortified uses defender-side).
        private static readonly Regex ApLossShape = new(
            "which loses AP\\((?<ap>\\d+)\\)(?: on (?:its|their) weapons)? when shooting once",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // #439: "...which loses 2 spell tokens. Note that the target may not spend those spell tokens to prevent this
        // effect." — OPR 3.6 Shifting Form / Burn the Heretic / Aether-Cloud Rune. Effect.ConsumeToken(SpellTokens) on
        // the target (Spell Drain's primitive); the note is enforced by CastSpellStage's cast-assist collection.
        private static readonly Regex SpellTokenLossShape = new(
            "which loses? (?<count>\\d+) spell tokens?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // #439: "Units may only be moved once per round in this way." after a morale-test move (Deep Hypnosis,
        // Seductive Invocation) - the limit Mind Control carries since #434. #477: OPR 3.6.1 reworded it "Each unit may
        // only be moved once per round in this way." (same meaning); without this the 3.6.1 re-bake would silently
        // drop the limit from both spells. Either wording parses.
        private static readonly Regex OncePerRoundMoveClause = new(
            "(?:units|each unit) may only be moved once per round in this way",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // "...which counts as being in Dangerous/Difficult Terrain once" — Cursed Stride / Aura of
        // Pestilence. Synthesizes a counts-as rule (the #153 terrain primitive).
        private static readonly Regex TerrainShape = new(
            "which counts as being in (?<kind>Dangerous|Difficult) Terrain once",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // "...which must take a morale test. If failed <consequence>" — the #034 conditional family
        // (Effect.MoraleTestThen). Two corpus consequences: fatigue and a caster-directed move.
        private static readonly Regex MoraleTestShape = new(
            "which must take a morale test\\. If failed(?<tail>[^.]*)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MoraleFatigueTail = new(
            "^,? it becomes fatigued", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MoraleMoveTail = new(
            "^,? you may move it by up to (?<inches>\\d+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static SpellDefinition? TryParseSpell(OprSpell spell, out SpecialRuleDefinition? synthesized)
        {
            synthesized = null;
            // Trimmed — the corpus has a spell name with a trailing space ("Deceleration Rune "), and the
            // synthesized-rule name derives from it.
            string spellName = (spell.Name ?? "Spell").Trim();
            string text = (spell.Effect ?? string.Empty).Trim();
            Match shape = SpellShape.Match(text);
            if (!shape.Success) return null;

            int range = int.Parse(shape.Groups["range"].Value);
            int maxCount = shape.Groups["count"].Value.ToLowerInvariant() switch
            {
                "two" or "up to two" => 2,
                "three" or "up to three" => 3,
                _ => 1,
            };
            ETargetAffinity affinity = shape.Groups["aff"].Value.StartsWith("f", StringComparison.OrdinalIgnoreCase)
                ? ETargetAffinity.Friend
                : ETargetAffinity.Foe;
            bool singleModel = shape.Groups["kind"].Value.StartsWith("model", StringComparison.OrdinalIgnoreCase);
            // #429: from the spell's own text, never from its shape (3.6 moved LoS out of Caster into each spell).
            bool lineOfSight = SpellTextRequiresLineOfSight(text);

            Match damage = DamageShape.Match(text);
            if (damage.Success)
            {
                int hits = int.Parse(damage.Groups["hits"].Value);
                int ap = 0;
                var withRules = new List<string>();
                if (damage.Groups["rules"].Success)
                {
                    foreach (string raw in damage.Groups["rules"].Value
                                 .Split(new[] { ", ", " and " }, StringSplitOptions.RemoveEmptyEntries)
                                 .Select(r => r.Trim()).Where(r => r.Length > 0))
                    {
                        if (SpecialRuleEntryParser.Parse(raw) is SpecialRuleEntry_CoreNumeric { Name: "AP" } apRule)
                            ap = apRule.NumericValue;
                        else
                            withRules.Add(raw);
                    }
                }
                return new SpellDefinition(spellName, spell.Threshold ?? 1,
                    new TargetSelector(range, 1, maxCount, affinity, RequireLineOfSight: lineOfSight, SingleModel: singleModel),
                    new Effect.DealHits(hits, withRules, ap));
            }

            // Mark before grant: "which friendly units gets X against once" also contains "gets ... once",
            // but the buff belongs to attackers of the target, not the target itself.
            Match mark = MarkShape.Match(text);
            if (mark.Success)
            {
                return new SpellDefinition(spellName, spell.Threshold ?? 1,
                    new TargetSelector(range, 1, maxCount, affinity, RequireLineOfSight: lineOfSight),
                    new Effect.MarkTarget(CanonicalGrantName(mark.Groups["rule"].Value)));
            }

            Match tokenLoss = SpellTokenLossShape.Match(text);
            if (tokenLoss.Success)
            {
                return new SpellDefinition(spellName, spell.Threshold ?? 1,
                    new TargetSelector(range, 1, maxCount, affinity, RequireLineOfSight: lineOfSight),
                    new Effect.ConsumeToken(TokenType.SpellTokens, int.Parse(tokenLoss.Groups["count"].Value)));
            }

            Match move = MoveShape.Match(text);
            if (move.Success)
            {
                int advance = int.Parse(move.Groups["adv"].Value);
                int rushCharge = int.Parse(move.Groups["rc"].Value);
                synthesized = SynthesizeMovementRule(spellName, advance, rushCharge);
                return SynthesizedGrantOrSkip(spell, spellName, range, maxCount, affinity, lineOfSight, ref synthesized);
            }

            Match apLoss = ApLossShape.Match(text);
            if (apLoss.Success)
            {
                synthesized = SynthesizeApLossRule(spellName, int.Parse(apLoss.Groups["ap"].Value));
                return SynthesizedGrantOrSkip(spell, spellName, range, maxCount, affinity, lineOfSight, ref synthesized);
            }

            Match terrain = TerrainShape.Match(text);
            if (terrain.Success)
            {
                ECountAsTerrain kind = terrain.Groups["kind"].Value.Equals("Dangerous", StringComparison.OrdinalIgnoreCase)
                    ? ECountAsTerrain.Dangerous
                    : ECountAsTerrain.Difficult;
                synthesized = SynthesizeCountAsTerrainRule(spellName, kind);
                return SynthesizedGrantOrSkip(spell, spellName, range, maxCount, affinity, lineOfSight, ref synthesized);
            }

            Match moraleTest = MoraleTestShape.Match(text);
            if (moraleTest.Success)
            {
                string tail = moraleTest.Groups["tail"].Value;
                // #439: "Units (3.6.1: Each unit) may only be moved once per round in this way" keys the move by the spell's own name
                // (D entry in WorkItems/439: the limit is per ability, not shared with the Mind Control rule).
                string? oncePerRoundKey = OncePerRoundMoveClause.IsMatch(text) ? spellName : null;
                Effect? onFailure =
                    MoraleFatigueTail.IsMatch(tail) ? new Effect.ApplyFatigue()
                    : MoraleMoveTail.Match(tail) is { Success: true } moveTail
                        ? new Effect.TriggeredMove(int.Parse(moveTail.Groups["inches"].Value), IsOptional: true,
                            OncePerRoundKey: oncePerRoundKey)
                        : null;
                if (onFailure is null) return null; // unknown consequence — skip whole spell, never half-wrong

                return new SpellDefinition(spellName, spell.Threshold ?? 1,
                    new TargetSelector(range, 1, maxCount, affinity, RequireLineOfSight: lineOfSight),
                    new Effect.MoraleTestThen(onFailure));
            }

            Match grant = GrantShape.Match(text);
            if (grant.Success)
            {
                string granted = grant.Groups["rule"].Value.Trim();

                Match statModifier = StatModifierShape.Match(granted);
                if (statModifier.Success)
                {
                    ERollKind roll = statModifier.Groups["roll"].Value.ToLowerInvariant() switch
                    {
                        "hit" => ERollKind.Hit,
                        "defense" => ERollKind.Save,
                        "morale test" => ERollKind.Morale,
                        _ => ERollKind.Cast,
                    };
                    return new SpellDefinition(spellName, spell.Threshold ?? 1,
                        new TargetSelector(range, 1, maxCount, affinity, RequireLineOfSight: lineOfSight),
                        new Effect.StatModifier(roll, int.Parse(statModifier.Groups["delta"].Value,
                            System.Globalization.NumberStyles.AllowLeadingSign), ELifetime.NextTrigger));
                }

                return new SpellDefinition(spellName, spell.Threshold ?? 1,
                    new TargetSelector(range, 1, maxCount, affinity, RequireLineOfSight: lineOfSight),
                    new Effect.AddRule(CanonicalGrantName(granted), ELifetime.NextTrigger));
            }

            return null;
        }

        // #439: the target clause with nothing after it - AoF Shadow Stalkers' Combat Possession reads only "Pick up to
        // two friendly units within 12\", which" in the 3.6.0 source (its generation block has no effect either).
        private static readonly Regex TruncatedSpellText = new(
            "^pick [^,]+,\\s*which\\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>#439 - the import warning for a spell <see cref="TryParseSpell"/> could not read. Two kinds, kept
        /// apart because they mean different things: a source text that stops after its target clause (an OPR data
        /// defect - nothing to parse) vs. an effect the grammar does not know (a parser gap - scripts/bake-books.sh fails
        /// the bake on it, so it can never ship as a silently missing spell).</summary>
        internal static string DescribeSkippedSpell(string? name, string? effect)
        {
            string text = (effect ?? string.Empty).Trim();
            return TruncatedSpellText.IsMatch(text)
                ? $"Spell '{name}' skipped: {TruncatedSpellWarning} \"{effect}\"."
                : $"Spell '{name}' skipped: {UnrecognizedSpellWarning} \"{effect}\".";
        }

        private static string DescribeSkippedSpell(OprSpell spell) => DescribeSkippedSpell(spell.Name, spell.Effect);

        /// <summary>#439 - the warning phrase for a spell effect the grammar does not recognise (the bake fails on it).</summary>
        public const string UnrecognizedSpellWarning = "unrecognized effect text";

        /// <summary>#439 - the warning phrase for an OPR source spell whose text ends after its target clause.</summary>
        public const string TruncatedSpellWarning = "the OPR source text is truncated after its target clause";

        /// <summary>The grant-family spell wrapper for a synthesized rule: the spell grants
        /// "&lt;Spell&gt; Effect" once (NextTrigger), like any other grant spell. If the synthesized
        /// definition fails validation, the whole spell is skipped (null) — never shipped half-wrong.</summary>
        private static SpellDefinition? SynthesizedGrantOrSkip(OprSpell spell, string spellName, int range,
            int maxCount, ETargetAffinity affinity, bool lineOfSight, ref SpecialRuleDefinition? synthesized)
        {
            if (synthesized is null || new Rules.Dispatch.RuleValidator().Validate(synthesized).Count > 0)
            {
                synthesized = null;
                return null;
            }

            return new SpellDefinition(spellName, spell.Threshold ?? 1,
                new TargetSelector(range, 1, maxCount, affinity, RequireLineOfSight: lineOfSight),
                new Effect.AddRule(synthesized.Name, ELifetime.NextTrigger));
        }

        private static string Signed(int value) => value >= 0 ? $"+{value}" : value.ToString();

        private static SpecialRuleDefinition SynthesizeMovementRule(string spellName, int advance, int rushCharge)
        {
            HookEntry Entry(EActionType action, int inches) => new(
                EHookID.Movement_OnMoveActionDeclared,
                new Condition.ActionTypeIs(action),
                new Effect.MovementBonus(action, inches),
                ELifetime.ThisActivation);

            return new SpecialRuleDefinition($"{spellName} Effect",
                new[]
                {
                    Entry(EActionType.Advance, advance),
                    Entry(EActionType.Rush, rushCharge),
                    Entry(EActionType.Charge, rushCharge),
                },
                Array.Empty<ActivatedAbility>(),
                Valence: advance >= 0 ? EValence.Positive : EValence.Negative,
                Description: $"Moves {Signed(advance)}\" when using Advance, and {Signed(rushCharge)}\" when using Rush/Charge (from {spellName}).");
        }

        private static SpecialRuleDefinition SynthesizeCountAsTerrainRule(string spellName, ECountAsTerrain kind)
        {
            string consequence = kind == ECountAsTerrain.Dangerous
                ? "the unit rolls a die per wound it would take to destroy it, taking a wound on each 1"
                : $"its move is capped at {FDG.GameWideConstants.DIFFICULT_TERRAIN_MOVE_CAP_INCHES:0}\"";
            return new SpecialRuleDefinition($"{spellName} Effect",
                new[]
                {
                    // Read by MovementRuleQueries.CountsAsInTerrain throughout the move; the one-shot grant
                    // is spent by ExecuteMoveStage when the move resolves.
                    new HookEntry(EHookID.Movement_OnMoveThroughTerrain,
                        new Condition.Always(),
                        new Effect.CountAsInTerrain(kind),
                        ELifetime.ThisActivation),
                },
                Array.Empty<ActivatedAbility>(),
                Valence: EValence.Negative,
                Description: $"This unit counts as being in {kind} Terrain on its next move - {consequence} (from {spellName}).");
        }

        private static SpecialRuleDefinition SynthesizeApLossRule(string spellName, int apLoss)
        {
            return new SpecialRuleDefinition($"{spellName} Effect",
                new[]
                {
                    // Attacker-side AP reduction on the shooter's own weapon, floored at AP(0) by the save
                    // stage (the same primitive Fortified applies defender-side). Not(IsMelee) keeps it to
                    // shooting, per the spell text.
                    // #439: "on its weapons" (OPR 3.6) - the bearer's own spell hits are not its weapons, so they keep
                    // their AP (the #434 IsNotSpell gate the catalog's "when shooting" grants carry).
                    new HookEntry(EHookID.Shooting_OnHitRollComplete,
                        new Condition.And(new Condition.Not(new Condition.IsMelee()), new Condition.IsNotSpell()),
                        new Effect.ReduceArmorPenetration(apLoss),
                        ELifetime.ThisAttack),
                },
                Array.Empty<ActivatedAbility>(),
                Valence: EValence.Negative,
                Description: $"This unit's shooting has its AP reduced by {apLoss}, to a minimum of AP(0) (from {spellName}).");
        }

        private const float MmPerInch = 25.4f;

        // OPR bases come as {round, square} in millimetres — "25", "120x92" (an oval), "none", or "". Prefer
        // the round basing (GDF standard): a single number → Circle; "LxW" → our Rectangle footprint (the
        // engine has no oval; #149's rectangle is the dimension-faithful stand-in). Fall back to the square
        // spec, else ESTIMATE one from the unit's rules (#225 defect B).
        //
        // #225: OPR writes the pair LENGTH-first ("60x35" is a 60mm-long, 35mm-wide bike base), while our
        // RectangleBase runs its local +Z (HeightInches) along the facing and +X (WidthInches) across the
        // frontage. So length maps to Height, width to Width — mapping them positionally faced every
        // rectangular model along its short axis, inflating frontage for LoS/overlap/coherency.
        internal static BaseFileEntry MapBase(OprBases? bases, IEnumerable<SpecialRuleEntry>? rules = null,
            string? unitName = null, Action<string>? warn = null)
        {
            BaseFileEntry? declared = TryParseBase(bases?.Round, preferCircle: true)
                ?? TryParseBase(bases?.Square, preferCircle: false);
            if (declared != null) return declared;

            // #225 defect B: OPR emits "none" for vehicles/superheavies, so there is nothing to import.
            // Estimating beats the old silent 28mm-circle fallback, which put every titan and tank on an
            // infantry dot — but it IS an estimate, so say so rather than letting it pass unnoticed.
            BaseFileEntry estimated = DefaultBaseEstimator.Estimate(
                rules ?? Enumerable.Empty<SpecialRuleEntry>(), out string describe);
            warn?.Invoke($"no base declared for '{unitName ?? "unit"}' - estimated {describe}");
            return estimated;
        }

        private static BaseFileEntry? TryParseBase(string? spec, bool preferCircle)
        {
            spec = spec?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(spec) || spec == "none") return null;

            int x = spec.IndexOf('x');
            if (x < 0)
            {
                if (!float.TryParse(spec, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float mm) || mm <= 0) return null;
                return preferCircle
                    ? new BaseFileEntry { Shape = EBaseShapeKind.Circle, DiameterInches = mm / MmPerInch }
                    : new BaseFileEntry { Shape = EBaseShapeKind.Rectangle, WidthInches = mm / MmPerInch, HeightInches = mm / MmPerInch };
            }

            // Length first, width second (see #225 note on MapBase): length is the facing axis → Height.
            if (!float.TryParse(spec[..x], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float lengthMm) || lengthMm <= 0) return null;
            if (!float.TryParse(spec[(x + 1)..], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float widthMm) || widthMm <= 0) return null;
            return new BaseFileEntry { Shape = EBaseShapeKind.Rectangle, WidthInches = widthMm / MmPerInch, HeightInches = lengthMm / MmPerInch };
        }

        /// <summary>Maps an OPR item (unit-level or gain) to an <see cref="ItemEntry"/>: name + its rule content, plus
        /// (#438) a record of its nested weapons. Putting those weapons in the weapon list is the caller's job.</summary>
        private static ItemEntry MapItem(OprGain g)
        {
            List<WeaponFileEntry> weapons = (g.Content ?? new())
                .Where(c => c.Type == "ArmyBookWeapon").Select(WeaponFromGain).ToList();
            return new ItemEntry
            {
                Name = g.Name ?? "Item",
                Quantity = Math.Max(1, g.Count ?? 1),
                Rules = (g.Content ?? new())
                    .Where(c => c.Type == "ArmyBookRule")
                    .Select(c => MapRule(new OprRule { Name = c.Name, Rating = c.Rating }))
                    .ToList(),
                // #438: recorded so removing the item removes its weapons (ListCompiler.RemoveTarget).
                Weapons = weapons.Count > 0 ? weapons : null,
            };
        }

        private static WeaponFileEntry WeaponFromGain(OprGain g)
        {
            var weapon = new WeaponFileEntry
            {
                Name = g.Name ?? "Weapon",
                Quantity = Math.Max(1, g.Count ?? 1),
                RangeInches = g.Range ?? 0,
                Attacks = g.Attacks ?? 0,
            };
            ApplyRules(weapon, g.SpecialRules);
            return weapon;
        }

        // ── OPR JSON DTOs (only the fields we consume; lore/image/meta fields are ignored) ──────────────────

        private sealed class OprBook
        {
            public string? Name { get; set; }
            public string? VersionString { get; set; }
            public string? GameSystemSlug { get; set; }
            public List<OprUnit>? Units { get; set; }
            public List<OprPackage>? UpgradePackages { get; set; }
            public List<OprSpell>? Spells { get; set; }
        }

        // #437: 3.6.0 spells also carry effectSkirmish (the Skirmish-variant text) and costFormula/generation; none
        // is read - effect + threshold are the whole contract.
        private sealed class OprSpell
        {
            public string? Name { get; set; }
            public int? Threshold { get; set; }
            public string? Effect { get; set; }
        }

        private sealed class OprUnit
        {
            public string? Id { get; set; }
            public string? Name { get; set; }
            public int Size { get; set; }
            public int Cost { get; set; }
            public int Quality { get; set; }
            public int Defense { get; set; }
            public List<OprWeapon>? Weapons { get; set; }
            public List<OprRule>? Rules { get; set; }
            public List<OprGain>? Items { get; set; }
            public List<string>? Upgrades { get; set; }
            public OprBases? Bases { get; set; }
        }

        internal sealed class OprBases
        {
            public string? Round { get; set; }
            public string? Square { get; set; }
        }

        // #437 (3.6.0 shape check): attacksMultiplier, originalCount and label ride every weapon but are not read -
        // `attacks` is already the multiplied figure ("Overrun (A5, Thrust)" is attacks 5, attacksMultiplier 5; the
        // label agrees with `attacks` on every labelled 3.6.0 weapon) and `count` is the unit total.
        private sealed class OprWeapon
        {
            public string? Name { get; set; }
            public int? Count { get; set; }
            public int? Range { get; set; }
            public int? Attacks { get; set; }
            public List<OprRule>? SpecialRules { get; set; }
        }

        private sealed class OprRule
        {
            public string? Name { get; set; }
            // #197 P17: a rating can be text ("Spores [5]" on Spawn/Split), so it reads as a string;
            // numeric ratings arrive as "3" via LooseStringConverter and parse back out in MapRule.
            public string? Rating { get; set; }
        }

        private sealed class OprPackage
        {
            public string? Uid { get; set; }
            public List<OprSection>? Sections { get; set; }
        }

        private sealed class OprSection
        {
            public string? Id { get; set; }
            public string? Uid { get; set; }
            public string? Label { get; set; }
            public string? Variant { get; set; }
            public OprAffects? Affects { get; set; }
            public OprAffects? Select { get; set; } // same {type,value} shape as affects
            // #383: OPR's marker that the section is about MODELS ("Any model may ...", "Upgrade all
            // models with ..."), the field that tells a per-model repeatable section apart from the
            // identically-selected "Upgrade with any" option-subset sections.
            public bool? Model { get; set; }
            public List<string>? Targets { get; set; }
            public List<OprOption>? Options { get; set; }
        }

        private sealed class OprAffects
        {
            public string? Type { get; set; }
            public int? Value { get; set; }
        }

        private sealed class OprOption
        {
            public string? Id { get; set; }
            public string? Uid { get; set; }
            public string? Label { get; set; }
            // Nullable on purpose (#219): OPR omits `cost` entirely on options it prices in its own points
            // algorithm rather than publishing a static number, and writes an explicit 0 for genuinely free
            // ones. A non-nullable int collapsed both onto 0 and made unpriced upgrades look free.
            public int? Cost { get; set; }
            // #219: when the flat `cost` scalar above is absent, OPR still publishes the price here, keyed by
            // the referencing unit's id - the SAME option can cost differently on different units (a pistol
            // swap that is 10 pts on one hero, 5 on another), which is exactly why this is a per-unit array
            // and not one number. Recovers what looked "unpriced" when only `cost` was read.
            public List<OprOptionCost>? Costs { get; set; }
            public List<OprGain>? Gains { get; set; }
        }

        // #437: 3.6.0 costs[] entries also carry exactCost (the unrounded algorithm value) and questCost (campaign
        // pricing); Army Forge charges `cost`, so only it is read.
        internal sealed class OprOptionCost
        {
            public int? Cost { get; set; }
            public string? UnitId { get; set; }
        }

        private sealed class OprGain
        {
            public string? Type { get; set; }
            public string? Name { get; set; }
            public int? Count { get; set; }
            public int? Range { get; set; }
            public int? Attacks { get; set; }
            // String for the same reason as OprRule.Rating (#197 P17) — gains feed MapRule verbatim.
            public string? Rating { get; set; }
            public List<OprRule>? SpecialRules { get; set; }
            public List<OprGain>? Content { get; set; }
        }
    }
}
