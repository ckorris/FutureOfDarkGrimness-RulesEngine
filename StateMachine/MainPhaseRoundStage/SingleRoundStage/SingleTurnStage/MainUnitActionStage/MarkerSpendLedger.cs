using System.Collections.Generic;
using FDG.Rules.Definitions;

namespace FDG.Stages
{
    /// <summary>
    /// #470: what the attacking player claimed from a defender's spendable markers (Spotters, Tags) during ONE
    /// attack, per defender and roll kind. The rules buy the bonus "on their weapons" - removed Spotter
    /// markers give +AP(X) / +X to hit to every weapon of the attacking unit against that target, and a removed
    /// Tag token gives its +1 the same way. The engine resolves an attack weapon group by weapon group, so the
    /// first group's roll asks (<see cref="TargetMarkerSpend.ConsumeNet"/>) and records the answer here, and
    /// every later group against the same defender folds the same bonus without asking again or removing more.
    /// Before #470 the first weapon took the bonus and the rest showed <c>markers +0</c>.
    /// <para>Lives on <see cref="ICombatActionContext"/> beside <see cref="ParryBudget"/>, which already exists
    /// per attack: a strike-back builds a new context (a new attack, a new decision), and a Counter role swap
    /// <see cref="Reset"/>s it because the attacking side changes. Paths with no context (spell damage, Impact
    /// hits, synthetic hits) pass no ledger and keep the one-decision-per-roll behaviour - each of those is its
    /// own attack.</para>
    /// </summary>
    public sealed class MarkerSpendLedger
    {
        private readonly Dictionary<(UnitID defender, ERollKind roll), int> _claimed = new();

        /// <summary>True when this attack has already decided the spendable markers for this defender and roll;
        /// <paramref name="claimed"/> is the bonus that decision bought (0 when the player kept them).</summary>
        public bool TryGetClaimed(UnitID defender, ERollKind roll, out int claimed) =>
            _claimed.TryGetValue((defender, roll), out claimed);

        public void RecordClaimed(UnitID defender, ERollKind roll, int claimed) =>
            _claimed[(defender, roll)] = claimed;

        /// <summary>Forget every decision - the attacking side changed (a Counter role swap).</summary>
        public void Reset() => _claimed.Clear();
    }
}
