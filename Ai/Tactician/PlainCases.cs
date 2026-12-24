using FDG.Rules.Dispatch;

namespace FDG.Ai.Tactician
{
    /// <summary>
    /// #191 Phase D (2026-12-24, from Chris's "sometimes an opportunity or a threat is so plain that I
    /// don't have to weigh anything"): detectors for cases specific enough to be recognised rather than
    /// scored. Nothing here changes a decision yet - each detector is first used to AUDIT how often the
    /// shipped bot meets the case and what it does (the <c>audit</c> lines in the decision log), so a
    /// trigger is only built for a case the bot measurably gets wrong.
    /// </summary>
    public static class PlainCases
    {
        /// <summary>
        /// Last round only: the markers this unit does not own, is not already standing on, and can put
        /// a body on this activation (rush reach plus the seizure radius, straight line - an upper bound
        /// on reach, so an audit miss still needs a look at the route). Empty outside the last round and
        /// for a unit that cannot seize.
        /// </summary>
        public static List<ObjectiveProjection> LastRoundOpenMarkers(ITableState state, RuleEvaluator evaluator,
            IUnit unit, PlayerID player)
        {
            var open = new List<ObjectiveProjection>();
            if (!RoundEndProjection.IsLastRound(state) || !TacticalAnalysis.CanSeizeObjectives(unit)) return open;
            float reach = TacticalAnalysis.RushDistance(unit, evaluator, TacticalAnalysis.TerrainOf(state))
                + TacticalAnalysis.ObjectiveSeizureRadiusInches;
            foreach (ObjectiveProjection projection in TacticalAnalysis.ProjectObjectives(state))
            {
                if (TacticalAnalysis.IsProjectedOwnerAllied(state, projection, player)) continue;
                float distance = TacticalAnalysis.MinBaseEdgeDistanceToPoint(unit, projection.Objective.Position);
                if (distance <= TacticalAnalysis.ObjectiveSeizureRadiusInches || distance > reach) continue;
                open.Add(projection);
            }
            return open;
        }

        /// <summary>
        /// The audit line for one last-round decision, or null when the unit has no open marker in reach:
        /// which markers were open, whether the chosen move ends a body on one, and whether the unit was
        /// standing on a marker of its own side (leaving that can cost it).
        /// </summary>
        public static string? AuditLastRound(ITableState state, RuleEvaluator evaluator, IUnit unit,
            PlayerID player, MacroAction? chosen)
        {
            List<ObjectiveProjection> open = LastRoundOpenMarkers(state, evaluator, unit, player);
            if (open.Count == 0) return null;
            bool took = chosen?.Move != null && open.Any(projection =>
                TacticalAnalysis.MinEndBaseEdgeDistanceToPoint(chosen.Move, projection.Objective.Position)
                <= TacticalAnalysis.ObjectiveSeizureRadiusInches);
            bool onOwn = TacticalAnalysis.ProjectObjectives(state).Any(projection =>
                TacticalAnalysis.IsProjectedOwnerAllied(state, projection, player)
                && TacticalAnalysis.MinBaseEdgeDistanceToPoint(unit, projection.Objective.Position)
                    <= TacticalAnalysis.ObjectiveSeizureRadiusInches);
            string markers = string.Join(" ", open.Select(projection =>
                $"({projection.Objective.Position.x:F0},{projection.Objective.Position.z:F0})" +
                (projection.ProjectedOwner.HasValue ? "enemy" : "neutral")));
            return $"audit last-round {unit.Name}: open={markers} took={(took ? "yes" : "no")} " +
                   $"onOwn={(onOwn ? "yes" : "no")} intent={chosen?.Intent.ToString() ?? "none"}";
        }
    }
}
