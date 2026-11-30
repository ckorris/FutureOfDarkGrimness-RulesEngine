using System;
using FDG.SaveLoad;

namespace FDG.ArmyBuilding
{
    /// <summary>
    /// #440 (plan Q5) - the one backward-compatibility promise of the OPR 3.6 upgrade is that an army saved under an
    /// older ruleset still loads and plays: its embedded book definitions keep working and anything the current
    /// catalog dropped degrades through the #168 diagnostic. What the player is owed is a heads-up that the list
    /// plays under the CURRENT rules - a one-line, non-blocking notice wherever an army is fielded (the lobby roster,
    /// the CLI army prompt).
    ///
    /// The ruleset an army was built for is the version stamp of the book embedded in a Forge-built army
    /// (<see cref="BuiltArmyFile.Book"/>, "OPR v3.5.3"). A hand-authored list carries no book and so no stamp, and
    /// gets no notice: there is nothing to say it is old.
    /// </summary>
    public static class LegacyArmyNotice
    {
        /// <summary>The OPR ruleset this build plays (major.minor, "3.6"), derived from the one engine stamp
        /// <see cref="OprRulesVersion.CurrentStamp"/> so the army notice, the save notice and the stamp written
        /// into saves cannot drift apart (#444 D2).</summary>
        public static string CurrentRules => OprRulesVersion.CurrentMajorMinor;

        /// <summary>The ruleset stamp of the book embedded in <paramref name="army"/>, or null when it embeds
        /// none (a hand-authored list, or a file read as the base type).</summary>
        public static string? RulesVersionOf(ArmyListFile? army) =>
            army is BuiltArmyFile { Book: { } book } && !string.IsNullOrWhiteSpace(book.Version)
                ? book.Version.Trim()
                : null;

        /// <summary>True when <paramref name="rulesVersion"/> names a ruleset other than
        /// <see cref="CurrentRules"/>. Null, empty or unparseable stamps are not legacy - nothing says so.</summary>
        public static bool IsLegacy(string? rulesVersion) => IsLegacy(rulesVersion, OprRulesVersion.CurrentStamp);

        /// <summary><see cref="IsLegacy(string?)"/> against an explicit current stamp (#482: tests pin the
        /// comparison without depending on what <see cref="OprRulesVersion.CurrentStamp"/> says today).</summary>
        public static bool IsLegacy(string? rulesVersion, string currentStamp) =>
            OprRulesVersion.MajorMinorOf(rulesVersion) is string majorMinor
            && !string.Equals(majorMinor, OprRulesVersion.MajorMinorOf(currentStamp), StringComparison.Ordinal);

        /// <summary>
        /// #482 (plan D6, Chris 2026-11-28): an army built on an OLDER PATCH of the current ruleset (OPR v3.6.0 in a
        /// v3.6.1 build). Not legacy - it is the same ruleset - but it still plays its own embedded 3.6.0 points,
        /// profiles and rule texts, so it gets its own amber, non-blocking line. A newer patch than the build's gets
        /// nothing (a list forged on newer data has nothing to update).
        /// </summary>
        public static bool IsOlderPatch(string? rulesVersion, string currentStamp) =>
            OprRulesVersion.IsOlderPatch(rulesVersion, currentStamp);

        /// <summary>The notice for one army, or null when it is current. ASCII only (it is game text).</summary>
        public static string? Line(string? armyName, string? rulesVersion) =>
            Line(armyName, rulesVersion, OprRulesVersion.CurrentStamp);

        /// <summary><see cref="Line(string?, string?)"/> against an explicit current stamp: the legacy line when the
        /// major.minor differs, the #482 patch line when only an older patch does, else null.</summary>
        public static string? Line(string? armyName, string? rulesVersion, string currentStamp)
        {
            if (IsLegacy(rulesVersion, currentStamp))
                return $"Army '{armyName}' was built for {rulesVersion}; it plays with "
                    + $"{OprRulesVersion.MajorMinorOf(currentStamp)} rules";
            if (IsOlderPatch(rulesVersion, currentStamp))
                return $"Army '{armyName}' was built on {rulesVersion!.Trim()}; it keeps the army rules and points of that version";
            return null;
        }

        /// <summary><see cref="Line(string?, string?)"/> for a loaded army file.</summary>
        public static string? Line(ArmyListFile? army) => Line(army, OprRulesVersion.CurrentStamp);

        /// <summary><see cref="Line(ArmyListFile?)"/> against an explicit current stamp.</summary>
        public static string? Line(ArmyListFile? army, string currentStamp) =>
            army is null ? null : Line(army.Name, RulesVersionOf(army), currentStamp);
    }
}
