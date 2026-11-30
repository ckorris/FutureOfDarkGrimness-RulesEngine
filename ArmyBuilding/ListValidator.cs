using System.Collections.Generic;
using System.Linq;
using FDG.Rules.Dispatch;
using FDG.SaveLoad;

namespace FDG.ArmyBuilding
{
    // #153 (P4) — legality/validation for a catalog-built list. Pure and headless-testable. Reuses the engine's
    // ForceOrgValidator for army-composition caps (points / hero / copy / all-heroes) and adds the checks that
    // need the book: per-unit model-count range and per-section pick caps. Advisory — it reports issues; it does
    // not block. (The builder surfaces them; hard launch-blocking is a separate concern.)
    public enum ListIssueSeverity { Error, Warning }

    /// <param name="UnitIndex">Index into the list's units this issue is about, or -1 for army-wide.</param>
    public sealed record ListIssue(string Message, ListIssueSeverity Severity, int UnitIndex = -1);

    public static class ListValidator
    {
        public static IReadOnlyList<ListIssue> Validate(BookFile book, BuilderList list, BuiltArmyFile compiled)
        {
            var issues = new List<ListIssue>();

            // Points limit — an Error (the hard legality line).
            if (compiled.TotalPoints > list.PointsLimit)
                issues.Add(new ListIssue($"Over points limit: {compiled.TotalPoints} / {list.PointsLimit} pts.",
                    ListIssueSeverity.Error));

            // Per-unit compiles for the catalog checks: `compiled.Units` no longer aligns positionally with
            // `list.Units` once #107 combined pairs merge, so each list row is compiled individually here
            // (also what the author sees per row). Rows that fail to compile are flagged as unknown-roster.
            var perUnit = new List<UnitFileEntry?>(list.Units.Count);
            var unappliedPerUnit = new List<List<UnappliedReplace>>(list.Units.Count);
            foreach (BuilderUnit bu in list.Units)
            {
                RosterUnit? roster = book.Units.FirstOrDefault(u => u.Id == bu.RosterUnitId);
                var unapplied = new List<UnappliedReplace>();
                perUnit.Add(roster is null ? null : ListCompiler.CompileUnitDetailed(book, bu, unapplied).Unit);
                unappliedPerUnit.Add(unapplied);
            }

            // Catalog checks that ForceOrgValidator can't do — they need the roster.
            for (int i = 0; i < list.Units.Count; i++)
            {
                BuilderUnit bu = list.Units[i];
                RosterUnit? roster = book.Units.FirstOrDefault(u => u.Id == bu.RosterUnitId);
                if (roster is null || perUnit[i] is null)
                {
                    issues.Add(new ListIssue($"Unknown roster unit '{bu.RosterUnitId}'.", ListIssueSeverity.Error, i));
                    continue;
                }

                int models = perUnit[i]!.ModelCount;
                if (models < roster.MinModels || models > roster.MaxModels)
                    issues.Add(new ListIssue(
                        $"{roster.Name}: {models} models (allowed {roster.MinModels}-{roster.MaxModels}).",
                        ListIssueSeverity.Error, i));

                // Unique Hero (#430, 3.6) - "this model may only be taken once per army." An absolute
                // list-building rule (unlike the size-dependent force-org caps below, which stay Warnings), so
                // each copy beyond the first is an Error. (#438: the 3.5 "Unique" arm left with the 3.5 books.)
                string? uniqueRule = HasRule(roster.Rules, CoreRuleCatalog.UniqueHeroName) ? CoreRuleCatalog.UniqueHeroName
                    : null;
                if (uniqueRule != null
                    && list.Units.Take(i).Any(prev => prev.RosterUnitId == bu.RosterUnitId))
                    issues.Add(new ListIssue(
                        $"{roster.Name}: {uniqueRule} - the army may only include one copy.",
                        ListIssueSeverity.Error, i));

                foreach (UpgradeSection section in roster.Sections)
                {
                    if (section.IsCounted)
                    {
                        // #383: a per-model section ("Any model may replace/take ...") spends one pick per
                        // MODEL, so its total applications across all options are capped at the unit's
                        // current size. Other counted sections stay bounded by their steppers alone.
                        if (section.PerModelBudget)
                        {
                            int applications = bu.Choices.Where(c => c.SectionId == section.Id)
                                .Sum(c => Math.Max(0, c.Count));
                            if (applications > models)
                                issues.Add(new ListIssue(
                                    $"{roster.Name}: \"{section.Label}\" applied {applications} times for " +
                                    $"{models} models (one per model).",
                                    ListIssueSeverity.Error, i));
                        }
                        continue;
                    }
                    int picks = bu.Choices.Count(c => c.SectionId == section.Id);
                    int max = section.MaxPicks < 1 ? 1 : section.MaxPicks;
                    if (picks > max)
                        issues.Add(new ListIssue(
                            $"{roster.Name}: too many options in \"{section.Label}\" ({picks}/{max}).",
                            ListIssueSeverity.Error, i));
                }

                // #461 dead picks: a chosen Replace whose target is absent compiles to nothing and charges
                // nothing, so the unit lacks the weapon and the total reads short with no line to say why.
                // An Error when no loadout of the unit could ever hold the target (the pick was never legal
                // here); a Warning when another pick in the same unit took it, or it landed only in part -
                // that list plays fine, just not as written.
                foreach (UnappliedReplace dead in unappliedPerUnit[i])
                {
                    UpgradeSection? section = roster.Sections.FirstOrDefault(s => s.Id == dead.SectionId);
                    bool never = section != null && !LandedInPart(bu, section, dead)
                        && DeadUpgradePicks.Reach(book, roster, section) == ReplaceReach.Never;
                    issues.Add(never
                        ? new ListIssue($"{dead.Message}. No loadout of this unit has it - remove the pick.",
                            ListIssueSeverity.Error, i)
                        : new ListIssue($"{dead.Message}. It costs 0 pts and changes nothing.",
                            ListIssueSeverity.Warning, i));
                }

                // #219 unpriced upgrades: OPR omits the price on options it costs inside its own points
                // algorithm, so we import them as 0 and flag them CostUnpriced (the real number is on no
                // OPR endpoint). They play fine, but the compiled total counts them as free and reads short
                // of the true value - a Warning so that shortfall is a known data gap, not a silent bug.
                var unpriced = new List<string>();
                foreach (UpgradeChoice choice in bu.Choices)
                {
                    UpgradeSection? section = roster.Sections.FirstOrDefault(s => s.Id == choice.SectionId);
                    UpgradeOption? option = section?.Options.FirstOrDefault(o => o.Id == choice.OptionId);
                    if (option is { CostUnpriced: true })
                        unpriced.Add(option.Label);
                }
                if (unpriced.Count > 0)
                    issues.Add(new ListIssue(
                        $"{roster.Name}: {unpriced.Count} selected upgrade(s) have no published points cost " +
                        $"and count as free ({string.Join(", ", unpriced)}); the list total may be under the " +
                        "true value.",
                        ListIssueSeverity.Warning, i));
            }

            ValidateCombinedLinks(book, list, issues);

            // Hero-join checks run on the UNMERGED per-row units: join targets are authored against
            // row ids (the compiler remaps a join into a merged host at compile time).
            var unmerged = new BuiltArmyFile { PointsLimit = list.PointsLimit };
            unmerged.Units.AddRange(perUnit.Where(u => u is not null)!);

            ValidateHeroJoins(unmerged, issues);

            // Army-composition caps (reuse the engine validator) as Warnings, on the MERGED output:
            // a combined pair is ONE squad toward the copy cap (Chris, 2026-07-10 - doubled-up
            // squads must not count twice; supersedes the earlier count-as-two-copies reading).
            // The points cap is already an Error above, so drop its duplicate from the warning set; so is the
            // Unique Hero duplicate (an Error per row above, where this validator only has the name).
            foreach (string warning in ForceOrgValidator.Validate(compiled))
                if (!warning.StartsWith("Over points limit") && !warning.StartsWith("Unique Hero"))
                    issues.Add(new ListIssue(warning, ListIssueSeverity.Warning));

            return issues;
        }

        // #461: a stepper that landed some of its applications is short, not dead.
        private static bool LandedInPart(BuilderUnit bu, UpgradeSection section, UnappliedReplace dead)
        {
            if (section.Affects != UpgradeAffects.Any) return false;
            int asked = bu.Choices.Where(c => c.SectionId == section.Id && c.OptionId == dead.OptionId)
                .Sum(c => Math.Max(0, c.Count));
            if (section.MaxApplications > 0) asked = Math.Min(asked, section.MaxApplications);
            return dead.Shortfall < asked;
        }

        // #107 combined squads: flag link shapes the compiler deliberately refuses to merge (dangling id,
        // different roster unit) or that GDF disallows (more than two copies in one combine; single-model
        // units). Warnings — the list still compiles and plays, just as separate units.
        private static void ValidateCombinedLinks(BookFile book, BuilderList list, List<ListIssue> issues)
        {
            for (int i = 0; i < list.Units.Count; i++)
            {
                BuilderUnit bu = list.Units[i];
                if (string.IsNullOrEmpty(bu.CombinedWithId)) continue;

                RosterUnit? roster = book.Units.FirstOrDefault(u => u.Id == bu.RosterUnitId);
                string name = roster?.Name ?? bu.RosterUnitId;

                BuilderUnit? host = list.Units.FirstOrDefault(other =>
                    other != bu && other.Id == bu.CombinedWithId);
                if (host is null || bu.CombinedWithId == bu.Id)
                {
                    issues.Add(new ListIssue($"{name}: combine target no longer exists; it stays a separate unit.",
                        ListIssueSeverity.Warning, i));
                    continue;
                }

                if (host.RosterUnitId != bu.RosterUnitId)
                {
                    issues.Add(new ListIssue(
                        $"{name}: only two copies of the SAME unit may combine; it stays a separate unit.",
                        ListIssueSeverity.Warning, i));
                    continue;
                }

                if (roster is not null && roster.BaseModelCount <= 1)
                    issues.Add(new ListIssue($"{name}: single-model units can't combine.",
                        ListIssueSeverity.Warning, i));

                // More than two copies in one combine: the host is itself combined into something, or a
                // third copy also targets the same host.
                if (!string.IsNullOrEmpty(host.CombinedWithId)
                    || list.Units.Any(other => other != bu && other != host && other.CombinedWithId == bu.CombinedWithId))
                    issues.Add(new ListIssue($"{name}: only two copies may combine into one unit.",
                        ListIssueSeverity.Warning, i));
            }
        }

        // #006 hero-join eligibility, mirrored so the builder can't author a join that silently deploys solo
        // at game time. Warnings, not Errors — the engine tolerates all of these (the hero just stays solo).
        private static void ValidateHeroJoins(BuiltArmyFile compiled, List<ListIssue> issues)
        {
            for (int i = 0; i < compiled.Units.Count; i++)
            {
                UnitFileEntry unit = compiled.Units[i];
                if (string.IsNullOrEmpty(unit.JoinsUnitId)) continue;

                if (!ForceOrgValidator.IsHero(unit))
                {
                    issues.Add(new ListIssue($"{unit.Name}: has a join target but no Hero rule.",
                        ListIssueSeverity.Warning, i));
                    continue;
                }
                if (unit.ModelCount != 1)
                    issues.Add(new ListIssue($"{unit.Name}: a Hero must be a single model to join a unit.",
                        ListIssueSeverity.Warning, i));
                if (TryGetToughValue(unit, out int tough) && tough > HeroJoinResolver.MaxHeroToughForJoin)
                    issues.Add(new ListIssue(
                        $"{unit.Name}: Tough({tough}) exceeds the join cap (Tough({HeroJoinResolver.MaxHeroToughForJoin})); it will deploy solo.",
                        ListIssueSeverity.Warning, i));

                UnitFileEntry? host = compiled.Units.FirstOrDefault(u =>
                    !ReferenceEquals(u, unit) && u.Id == unit.JoinsUnitId);
                if (host is null)
                    issues.Add(new ListIssue($"{unit.Name}: join target no longer exists; it will deploy solo.",
                        ListIssueSeverity.Warning, i));
                else if (host.ModelCount <= 1 || ForceOrgValidator.IsHero(host))
                    issues.Add(new ListIssue(
                        $"{unit.Name}: join target \"{host.Name}\" is ineligible (must be a multi-model unit without another Hero).",
                        ListIssueSeverity.Warning, i));
            }
        }

        /// <summary>Whether any entry carries the named rule (alias-aware: matches the alias's own name
        /// and recurses into the aliased rule). Case-insensitive, like the rule resolver.</summary>
        private static bool HasRule(IEnumerable<SpecialRuleEntry> rules, string name) =>
            rules.Any(entry => EntryMatches(entry, name));

        private static bool EntryMatches(SpecialRuleEntry entry, string name) => entry switch
        {
            SpecialRuleEntry_Core core => string.Equals(core.Name, name, System.StringComparison.OrdinalIgnoreCase),
            SpecialRuleEntry_CoreNumeric num => string.Equals(num.Name, name, System.StringComparison.OrdinalIgnoreCase),
            SpecialRuleEntry_Alias alias => string.Equals(alias.Name, name, System.StringComparison.OrdinalIgnoreCase)
                || EntryMatches(alias.AliasedRule, name),
            _ => false,
        };

        /// <summary>Reads a unit's Tough(X) value from its special rules (alias-aware). Shared with the
        /// builder UI. False when the unit has no Tough rule.</summary>
        public static bool TryGetToughValue(UnitFileEntry unit, out int tough)
        {
            foreach (SpecialRuleEntry entry in unit.SpecialRules)
                if (TryGetTough(entry, out tough))
                    return true;
            tough = 0;
            return false;
        }

        /// <summary>Reads the Tough(X) value of one rule entry (alias-aware). False for any other rule.</summary>
        internal static bool TryGetToughRule(SpecialRuleEntry entry, out int tough) => TryGetTough(entry, out tough);

        private static bool TryGetTough(SpecialRuleEntry entry, out int tough)
        {
            switch (entry)
            {
                case SpecialRuleEntry_CoreNumeric num when num.Name == "Tough":
                    tough = num.NumericValue; return true;
                case SpecialRuleEntry_Alias alias:
                    return TryGetTough(alias.AliasedRule, out tough);
                default:
                    tough = 0; return false;
            }
        }
    }
}
