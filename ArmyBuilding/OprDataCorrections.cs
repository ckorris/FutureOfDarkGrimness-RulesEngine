
namespace FDG.ArmyBuilding
{
    /// <summary>
    /// #461: the places where a book deliberately departs from the Army Forge data it was imported from, because
    /// the published data cannot work as written. Applied by <see cref="OprBookImporter"/> on every import, so a
    /// re-bake keeps the correction; each one is reported through the importer's warn callback. Keep this list
    /// short and each entry argued - a book that disagrees with Army Forge has to be able to say why.
    /// </summary>
    internal static class OprDataCorrections
    {
        /// <summary>One retargeted Replace section, on the units whose name ends with <see cref="UnitNameSuffix"/>.</summary>
        private sealed record Retarget(string UnitNameSuffix, string SectionId, string[] From, string[] To, string Label);

        private static readonly Retarget[] Retargets =
        {
            // The Pathfinder Bikers sergeant swap (Battle, Blood, Dark and Wolf Brothers, OPR 3.6.0). OPR hangs the
            // foot Pathfinders' package on the bikers: "Replace one Heavy Rifle and Hand Weapon -> Sgt. Heavy
            // Pistol, Sgt. Hand Weapon" (5 pts). Pathfinders carry Heavy Rifle + Hand Weapon; a biker who buys a
            // Heavy Rifle carries it with a Strike, so no biker loadout ever holds the pair and the swap, plus the
            // two "Replace Sgt. ..." sections behind it, could never be taken. Every other biker unit in the corpus
            // words the same swap at the same price as "Replace one Heavy Rifle and Strike" (Havoc Bikers and the
            // Disciples' copies, with the identical gains), so that is what it is corrected to.
            new("Pathfinder Bikers", "KdpDRSHe",
                From: new[] { "Heavy Rifle", "Hand Weapon" },
                To: new[] { "Heavy Rifle", "Strike" },
                Label: "Replace one Heavy Rifle and Strike"),
        };

        /// <summary>
        /// Applies every correction that matches <paramref name="unit"/>. A correction only fires while the
        /// section still reads as it did when the correction was written - if OPR fixes or changes it, the entry
        /// goes quiet instead of overwriting the new data.
        /// </summary>
        internal static void Apply(RosterUnit unit, Action<string>? warn = null)
        {
            foreach (Retarget fix in Retargets)
            {
                if (!unit.Name.EndsWith(fix.UnitNameSuffix, StringComparison.Ordinal)) continue;
                foreach (UpgradeSection section in unit.Sections)
                {
                    if (section.Id != fix.SectionId || !section.Targets.SequenceEqual(fix.From)) continue;
                    warn?.Invoke($"Corrected OPR data: {unit.Name} '{section.Label}' -> '{fix.Label}' " +
                        "(no loadout of the unit holds the published targets).");
                    section.Targets = fix.To.ToList();
                    section.Label = fix.Label;
                }
            }
        }
    }
}
