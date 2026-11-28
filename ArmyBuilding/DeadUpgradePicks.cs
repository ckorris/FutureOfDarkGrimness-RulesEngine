using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using FDG.SaveLoad;

namespace FDG.ArmyBuilding
{
    /// <summary>How a Replace section fares across the loadouts its unit can build (#461).</summary>
    public enum ReplaceReach
    {
        /// <summary>It applies on the unit as it comes, no other pick needed.</summary>
        Base,
        /// <summary>It applies only once another section's pick has bought its target.</summary>
        WithOtherPicks,
        /// <summary>No loadout of the unit holds its targets together: a pick here can never land.</summary>
        Never,
    }

    /// <summary>One Replace section that can never apply on its unit - an importer or source-data defect.</summary>
    public sealed record DeadReplaceSection(string Book, string Unit, string SectionId, string SectionLabel,
        IReadOnlyList<string> Targets)
    {
        public override string ToString() =>
            $"{Book} / {Unit}: '{SectionLabel}' can never apply (no loadout holds {string.Join(" and ", Targets)})";
    }

    /// <summary>One pick that turns a Replace section's pick into nothing - legal data the validator reports.</summary>
    public sealed record StrippedReplaceSection(string Book, string Unit, string SectionLabel, string StrippedByLabel)
    {
        public override string ToString() =>
            $"{Book} / {Unit}: '{SectionLabel}' applies nothing once '{StrippedByLabel}' is taken";
    }

    /// <summary>
    /// #461 — whether a Replace pick can land at all. A chosen Replace whose target is absent compiles to
    /// nothing and charges nothing (<see cref="UnappliedReplace"/>); this tells the two reasons apart: the unit
    /// can never hold the target (a data defect, or a pick that was never legal), or another pick in the same
    /// unit took it. Every answer comes from compiling candidate loadouts with <see cref="ListCompiler"/> itself,
    /// so the plural / quantity-prefix / item-bundle matching and the #323/#324 yield rules are the real ones
    /// rather than a second copy of them.
    /// </summary>
    public static class DeadUpgradePicks
    {
        /// <summary>Loadouts tried per section before giving up and answering "reachable" - a wrong Error is
        /// worse than a missed one, and no bundled unit comes near this.</summary>
        internal const int MaxLoadouts = 4096;

        private sealed class Cache : Dictionary<(string Unit, string Section), ReplaceReach> { }
        private static readonly ConditionalWeakTable<BookFile, Cache> Cached = new();

        /// <summary>Cached per book instance: the Forge validates every frame.</summary>
        public static ReplaceReach Reach(BookFile book, RosterUnit roster, UpgradeSection section)
        {
            Cache cache = Cached.GetOrCreateValue(book);
            lock (cache)
            {
                if (cache.TryGetValue((roster.Id, section.Id), out ReplaceReach known)) return known;
            }
            ReplaceReach reach = Compute(book, roster, section, out _);
            lock (cache) cache[(roster.Id, section.Id)] = reach;
            return reach;
        }

        /// <summary>Every Replace section in the book that no loadout can satisfy.</summary>
        public static IReadOnlyList<DeadReplaceSection> NeverApplicable(BookFile book)
        {
            var dead = new List<DeadReplaceSection>();
            foreach (RosterUnit roster in book.Units)
                foreach (UpgradeSection section in roster.Sections)
                    if (IsAuditable(section) && Reach(book, roster, section) == ReplaceReach.Never)
                        dead.Add(new DeadReplaceSection(book.Name, roster.Name, section.Id, Label(section),
                            section.Targets.ToList()));
            return dead;
        }

        /// <summary>Every (Replace section, other single pick) pair where the other pick leaves the section
        /// nothing to replace. Legal data: the validator's warning is what tells the player.</summary>
        public static IReadOnlyList<StrippedReplaceSection> StrippedByAnotherPick(BookFile book)
        {
            var stripped = new List<StrippedReplaceSection>();
            foreach (RosterUnit roster in book.Units)
                foreach (UpgradeSection section in roster.Sections)
                {
                    if (!IsAuditable(section)) continue;
                    if (Compute(book, roster, section, out List<UpgradeChoice>? working) == ReplaceReach.Never) continue;

                    foreach (UpgradeSection other in roster.Sections)
                    {
                        if (other.Id == section.Id || working!.Any(c => c.SectionId == other.Id)) continue;
                        foreach (UpgradeOption option in other.Options)
                        {
                            var picks = new List<UpgradeChoice>(working!) { Pick(other, option, 1) };
                            if (!Applies(book, roster, section, picks))
                                stripped.Add(new StrippedReplaceSection(book.Name, roster.Name, Label(section),
                                    $"{Label(other)} -> {option.Label}"));
                        }
                    }
                }
            return stripped;
        }

        private static bool IsAuditable(UpgradeSection section) =>
            section.Variant == UpgradeVariant.Replace && section.Targets.Count > 0 && section.Options.Count > 0;

        private static string Label(UpgradeSection section) =>
            string.IsNullOrWhiteSpace(section.Label) ? "Replace " + string.Join(" and ", section.Targets) : section.Label;

        private static ReplaceReach Compute(BookFile book, RosterUnit roster, UpgradeSection section,
            out List<UpgradeChoice>? working)
        {
            working = new List<UpgradeChoice>();
            if (Applies(book, roster, section, working)) return ReplaceReach.Base;

            // Only sections that can put a wanted name on the unit matter, and what THEY replace is wanted in
            // turn (a target bought by a swap that itself needs buying).
            var wanted = new List<string>(section.Targets.Select(t => ListCompiler.ParseTarget(t).Name));
            var contributors = new List<(UpgradeSection Section, List<UpgradeOption> Options)>();
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (UpgradeSection other in roster.Sections)
                {
                    if (other.Id == section.Id || contributors.Any(c => c.Section.Id == other.Id)) continue;
                    List<UpgradeOption> gaining = other.Options.Where(o => Gains(o, wanted)).ToList();
                    if (gaining.Count == 0) continue;

                    contributors.Add((other, gaining));
                    if (other.Variant == UpgradeVariant.Replace)
                        foreach (string target in other.Targets)
                        {
                            string name = ListCompiler.ParseTarget(target).Name;
                            if (!wanted.Any(w => ListCompiler.TargetMatches(w, name))) wanted.Add(name);
                        }
                    grew = true;
                }
            }
            if (contributors.Count == 0) { working = null; return ReplaceReach.Never; }

            // Each contributor: not taken, or one gaining option - once, and (a stepper) as often as it goes.
            var perSection = new List<List<UpgradeChoice?>>();
            long loadouts = 1;
            foreach ((UpgradeSection other, List<UpgradeOption> options) in contributors)
            {
                var picks = new List<UpgradeChoice?> { null };
                foreach (UpgradeOption option in options)
                {
                    picks.Add(Pick(other, option, 1));
                    if (other.IsCounted)
                    {
                        int most = other.MaxApplications > 0 ? other.MaxApplications : Math.Max(1, roster.MaxModels);
                        if (most > 1) picks.Add(Pick(other, option, most));
                    }
                }
                perSection.Add(picks);
                loadouts *= picks.Count;
                if (loadouts > MaxLoadouts) return ReplaceReach.WithOtherPicks;
            }

            var index = new int[perSection.Count];
            while (true)
            {
                var picks = new List<UpgradeChoice>();
                for (int i = 0; i < index.Length; i++)
                    if (perSection[i][index[i]] is { } pick) picks.Add(pick);
                if (picks.Count > 0 && Applies(book, roster, section, picks))
                {
                    working = picks;
                    return ReplaceReach.WithOtherPicks;
                }

                int at = 0;
                while (at < index.Length && ++index[at] == perSection[at].Count) index[at++] = 0;
                if (at == index.Length) break;
            }

            working = null;
            return ReplaceReach.Never;
        }

        private static bool Gains(UpgradeOption option, List<string> wanted) =>
            option.WeaponsGained.Select(w => w.Name)
                .Concat(option.ItemsGained.Select(i => i.Name))
                .Concat(option.ItemsGained.SelectMany(i => i.Weapons ?? new List<WeaponFileEntry>()).Select(w => w.Name))
                .Any(name => wanted.Any(w => ListCompiler.TargetMatches(name, w)));

        private static UpgradeChoice Pick(UpgradeSection section, UpgradeOption option, int count) =>
            new() { SectionId = section.Id, OptionId = option.Id, Count = count };

        /// <summary>Whether one application of <paramref name="section"/> lands on top of these picks.</summary>
        private static bool Applies(BookFile book, RosterUnit roster, UpgradeSection section, List<UpgradeChoice> others)
        {
            var unit = new BuilderUnit { RosterUnitId = roster.Id, ModelCount = roster.BaseModelCount };
            unit.Choices.AddRange(others);
            unit.Choices.Add(Pick(section, section.Options[0], 1));

            var unapplied = new List<UnappliedReplace>();
            ListCompiler.CompileUnitDetailed(book, unit, unapplied);
            return !unapplied.Any(u => u.SectionId == section.Id);
        }
    }
}
