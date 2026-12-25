using FDG.Data;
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
        /// Last round only: the markers where one more body changes the count (an empty neutral marker, or
        /// one projected to an enemy) that this unit is not already standing on and can put a body on this
        /// activation (rush reach plus the seizure radius, straight line - an upper bound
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
                // A neutral marker with anybody in range is contested: one more body changes nothing. Only an
                // empty neutral marker (we seize it) or an enemy-projected one (we deny it) is a gain.
                if (!projection.ProjectedOwner.HasValue && projection.PlayersInRange.Count > 0) continue;
                float distance = TacticalAnalysis.MinBaseEdgeDistanceToPoint(unit, projection.Objective.Position);
                if (distance <= TacticalAnalysis.ObjectiveSeizureRadiusInches || distance > reach) continue;
                open.Add(projection);
            }
            return open;
        }

        /// <summary>
        /// The audit line for move building at one decision: how many of the unit's candidate moves the
        /// validation ladder had to cut to under half the step asked for (<c>short</c>), how many of those
        /// ended as a stay (<c>stay</c>), and which fault kinds the first attempt of each short one carried.
        /// Null when the unit built no moves. Re-enumerates the candidates, so only call it when logging.
        /// </summary>
        public static string? AuditStalls(ITableState state, RuleEvaluator evaluator, DataBinding<UnitData> binding,
            MacroAction? chosen, bool routeAroundUnits = true, bool refineLadder = false)
        {
            var runs = new List<MovementPlanner.LadderRun>();
            List<MacroAction> offered = new();
            MovementPlanner.LadderTrace = runs;
            try
            {
                offered = MacroActionGenerator.Enumerate(evaluator, state, binding, candidateBudget: 1000,
                    routeAroundUnits: routeAroundUnits, refineLadder: refineLadder);
            }
            finally { MovementPlanner.LadderTrace = null; MovementPlanner.LadderTag = null; }
            if (runs.Count == 0) return null;

            int shortRuns = 0, stays = 0;
            var faults = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (MovementPlanner.LadderRun run in runs)
            {
                if ((run.Ending != "halved" && run.Ending != "refined") || run.GotInches >= 0.5f * run.AskedInches) continue;
                shortRuns++;
                if (run.GotInches <= 0f) stays++;
                string kinds = run.Tag + "/" + run.FirstFaults.ToString().Replace(", ", "+");
                faults[kinds] = faults.TryGetValue(kinds, out int seen) ? seen + 1 : 1;
            }
            string detail = faults.Count == 0 ? "-" : string.Join(" ", faults.Select(pair => $"{pair.Key}:{pair.Value}"));
            // Outcome per intent, before pruning: candidates graded Blocked out of those built.
            var byIntent = new SortedDictionary<string, (int Blocked, int Total)>(StringComparer.Ordinal);
            foreach (MacroAction action in offered)
            {
                if (action.Intent == EMacroIntent.Hold) continue;
                string key = action.Intent.ToString();
                (int blocked, int total) = byIntent.TryGetValue(key, out var seenIntent) ? seenIntent : (0, 0);
                byIntent[key] = (blocked + (action.Feasibility == EFeasibility.Blocked ? 1 : 0), total + 1);
            }
            string outcome = byIntent.Count == 0 ? "-"
                : string.Join(",", byIntent.Select(pair => $"{pair.Key}:{pair.Value.Blocked}/{pair.Value.Total}"));
            return $"audit stalls {binding.GetValue().Name}: ladders={runs.Count} short={shortRuns} stay={stays} " +
                   $"chosen={chosen?.Intent.ToString() ?? "none"}/{chosen?.Feasibility.ToString() ?? "-"} " +
                   $"blocked={outcome} faults={detail}";
        }

        /// <summary>
        /// The audit line for one last-round decision, or null when the unit has no open marker in reach:
        /// which markers were open, whether the generator offers a move that ends a body on one
        /// (<c>offered</c>), whether the chosen move does (<c>took</c>), whether the unit stands on a marker
        /// of its own side, and how many units each side still has to activate after this one
        /// (<c>enemyLeft=0</c> is the plain case: nobody can answer the move).
        /// </summary>
        public static string? AuditLastRound(ITableState state, RuleEvaluator evaluator, DataBinding<UnitData> binding,
            PlayerID player, MacroAction? chosen, bool routeAroundUnits = true)
        {
            UnitData unit = binding.GetValue();
            List<ObjectiveProjection> open = LastRoundOpenMarkers(state, evaluator, unit, player);
            if (open.Count == 0) return null;
            bool Takes(MacroAction? action) => action?.Move != null && open.Any(projection =>
                TacticalAnalysis.MinEndBaseEdgeDistanceToPoint(action.Move, projection.Objective.Position)
                <= TacticalAnalysis.ObjectiveSeizureRadiusInches);
            bool offered = MacroActionGenerator.Enumerate(evaluator, state, binding,
                routeAroundUnits: routeAroundUnits).Any(Takes);
            // "yes" = standing on a marker projected ours that we do not own yet (leaving gives it up);
            // "sticky" = standing on one we already own (it stays ours unless an enemy walks on).
            string onOwn = "no";
            foreach (ObjectiveProjection projection in TacticalAnalysis.ProjectObjectives(state))
            {
                if (!TacticalAnalysis.IsProjectedOwnerAllied(state, projection, player)
                    || TacticalAnalysis.MinBaseEdgeDistanceToPoint(unit, projection.Objective.Position)
                        > TacticalAnalysis.ObjectiveSeizureRadiusInches) continue;
                bool owned = projection.Objective.OwnerID is { } owner && TacticalAnalysis.AreAllied(state, player, owner);
                if (!owned) { onOwn = "yes"; break; }
                onOwn = "sticky";
            }
            // Why a marker in straight-line reach has no arriving candidate: "terrain" = the route around
            // impassible/difficult ground is itself too long; "bodies" = the terrain route fits the rush, so
            // what stopped the move is units in the lane (or the formation); "-" when a move was offered.
            string why = "-";
            if (!offered)
            {
                var living = unit.ModelBindings.Where(model => model.GetValue().GetIsAlive()).ToList();
                float radius = MovementPlanner.TerrainClearanceRadius(living);
                var from = new Position(living.Average(model => model.GetValue().Position.x),
                    living.Average(model => model.GetValue().Position.z));
                List<ITerrain> terrain = TacticalAnalysis.TerrainOf(state).ToList();
                bool flies = MovementRuleQueries.IgnoresAllTerrain(unit, evaluator);
                bool strider = MovementRuleQueries.IgnoresDifficultTerrain(unit, evaluator);
                float rush = TacticalAnalysis.RushDistance(unit, evaluator, terrain);
                bool fits = open.Any(projection =>
                {
                    Position goal = projection.Objective.Position;
                    float length = flies
                        ? MathF.Sqrt((goal.x - from.x) * (goal.x - from.x) + (goal.z - from.z) * (goal.z - from.z))
                        : RouteMetrics.Length(RouteMetrics.Route(terrain,
                            () => TerrainGridCache.Get(terrain, radius, strider), from, goal, radius, strider));
                    return length - TacticalAnalysis.ObjectiveSeizureRadiusInches - radius <= rush;
                });
                why = fits ? "bodies" : "terrain";
            }
            int friendsLeft = 0, enemyLeft = 0;
            foreach (IArmy army in state.Armies.Objects)
            {
                if (army is not ArmyData data) continue;
                bool allied = TacticalAnalysis.AreAllied(state, player, army.PlayerID);
                foreach (DataBinding<UnitData> other in data.UnitBindings)
                {
                    UnitData candidate = other.GetValue();
                    if (ReferenceEquals(candidate, unit) || !candidate.Models.Any(model => model.GetIsAlive())
                        || candidate.Tokens.HasToken(Rules.Foundation.TokenType.ActivatedThisRound)) continue;
                    if (allied) friendsLeft++; else enemyLeft++;
                }
            }
            string markers = string.Join(" ", open.Select(projection =>
                $"({projection.Objective.Position.x:F0},{projection.Objective.Position.z:F0})" +
                (projection.ProjectedOwner.HasValue ? "enemy" : "neutral")));
            return $"audit last-round {unit.Name}: open={markers} offered={(offered ? "yes" : "no")} why={why} " +
                   $"took={(Takes(chosen) ? "yes" : "no")} onOwn={onOwn} " +
                   $"friendsLeft={friendsLeft} enemyLeft={enemyLeft} intent={chosen?.Intent.ToString() ?? "none"}";
        }
    }
}
