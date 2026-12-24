using FDG.Data;
using FDG.GameModel;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;

namespace FDG.Ai.Tactician
{
    /// <summary>
    /// The plan layer's knobs (#191, 2026-12-24). Null on a planner or a search = off, the play as it
    /// shipped. A lab knob: no shipped profile sets it.
    /// </summary>
    /// <param name="PriorWeight">Score added to a candidate per unit of progress on the unit's job
    /// (<see cref="JobPlan.Progress"/>, in [-0.5, 1]). Scores feed a softmax, so 1.0 is about e-fold
    /// more prior for a full move toward the job.</param>
    /// <param name="FocusWeight">Weight on the incoming damage BEYOND the single worst reply the
    /// retaliation term already charges: every further enemy that reaches the endpoint, at full
    /// price if it has yet to activate this round and at half if it has.</param>
    /// <param name="LeafWeight">How much of the sides' difference in job closeness
    /// (<see cref="JobPlan.Closeness"/>) is added to every leaf value. 0 = the leaf untouched.</param>
    /// <param name="JobLanes">Advance lanes point at each friendly's job marker (none for a holder)
    /// instead of at the enemy mass, and a friendly that has already activated keeps a half-weight
    /// lane for its next move.</param>
    public sealed record PlanOptions(float PriorWeight = 1f, float FocusWeight = 1f, float LeafWeight = 0f,
        bool JobLanes = true)
    {
        /// <summary>
        /// "PRIOR[,FOCUS[,LEAF]]" in invariant culture (the lab's <c>--plan</c> argument); each in [0, 4],
        /// LEAF in [0, 2]. Missing fields keep their defaults. Null when the text is not that.
        /// </summary>
        public static PlanOptions? Parse(string text)
        {
            string[] parts = text.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 1 || parts.Length > 3) return null;
            var values = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!float.TryParse(parts[i], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out values[i])
                    || values[i] < 0f || values[i] > (i == 2 ? 2f : 4f))
                    return null;
            }
            var options = new PlanOptions(values[0]);
            if (values.Length > 1) options = options with { FocusWeight = values[1] };
            if (values.Length > 2) options = options with { LeafWeight = values[2] };
            return options;
        }

        public override string ToString() => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"plan prior {PriorWeight:0.##}, focus {FocusWeight:0.##}, leaf {LeafWeight:0.##}");
    }

    public enum EUnitJob
    {
        /// <summary>No marker job: the unit cannot seize (Aircraft), cannot move, is off the table, or no marker is reachable in time.</summary>
        None,
        /// <summary>Walk to the marker and take it.</summary>
        Take,
        /// <summary>Already standing on the marker: stay on it.</summary>
        Hold,
    }

    /// <summary>One unit's job. <see cref="Rounds"/> is rush moves still needed to stand on the marker (0 for a holder).</summary>
    public readonly record struct UnitJob(EUnitJob Kind, IObjective? Objective, float Rounds);

    /// <summary>
    /// A job for every unit of one side (#191 plan layer, option A as signed off 2026-12-24): which
    /// marker each unit is for. The search scores one activation at a time and the hand scorer's
    /// marker gradient takes the best marker per candidate, so a unit's top goal changed from round to
    /// round and its candidates' priors were flat (the 2026-12-08 replay: a Triceratops with sixteen
    /// candidates at 0.05-0.08 and a different marker on top every round). A job is the missing
    /// commitment: one marker per unit, credited in the prior and, optionally, on the leaf.
    /// <para>
    /// Stateless on purpose: the plan is a pure function of the table, rebuilt wherever it is read
    /// (every search node materialises its own store, so there is nowhere to keep one). It persists
    /// across rounds because the assignment is by travel time - a unit that walked toward its marker
    /// is nearer to it next time and keeps it. Known coarseness, recorded in the #191 ledger:
    /// straight-line travel (a wall between a unit and its marker is not seen here; the prior credit
    /// itself is measured along the walking route), and no jobs other than markers.
    /// </para>
    /// <para>
    /// Assignment, greedy and deterministic, O(units x markers): units choose in order of how near
    /// their nearest marker is (so the unit already on a marker claims it first). A unit takes the
    /// marker with the lowest cost = rounds to reach it + <see cref="CrowdRounds"/> per unit already
    /// assigned beyond the marker's need, where need is the number of opposing units within one rush
    /// of it (at least one, at most <see cref="MaxNeed"/>). Markers the unit cannot reach before the
    /// game ends are not offered.
    /// </para>
    /// </summary>
    public sealed class JobPlan
    {
        /// <summary>Extra cost, in rounds of travel, of joining a marker that already has the units it needs.</summary>
        public const float CrowdRounds = 1f;
        public const int MaxNeed = 3;
        /// <summary>Closeness falls to zero at this many rounds of travel.</summary>
        public const float ClosenessHorizonRounds = 3f;
        /// <summary>A centroid this close to a marker counts as standing on it (the seizure radius plus formation slack - the planner's own "on it").</summary>
        public const float OnMarkerInches = TacticalAnalysis.ObjectiveSeizureRadiusInches + 1.5f;

        private static readonly UnitJob NoJob = new(EUnitJob.None, null, 0f);

        private readonly Dictionary<UnitData, UnitJob> _jobs = new(ReferenceEqualityComparer.Instance);

        private JobPlan() { }

        public UnitJob JobOf(UnitData unit) => _jobs.TryGetValue(unit, out UnitJob job) ? job : NoJob;

        public IEnumerable<KeyValuePair<UnitData, UnitJob>> Jobs => _jobs;

        /// <summary>Jobs for every unit on <paramref name="perspective"/>'s side (teammates included).</summary>
        public static JobPlan Build(ITableState tableState, RuleEvaluator evaluator, PlayerID perspective)
        {
            var plan = new JobPlan();
            List<IObjective> markers = tableState.Objectives.Objects.ToList();
            if (markers.Count == 0) return plan;

            IReadOnlyList<ITerrain> terrain = TacticalAnalysis.TerrainOf(tableState);
            int round = tableState.Progress.RoundCount ?? 1;
            float roundsLeft = Math.Max(1, tableState.Progress.TotalRounds - round + 1);

            var movers = new List<(UnitData Unit, Position At, float Rush)>();
            var needs = new int[markers.Count];
            foreach (IArmy army in tableState.Armies.Objects)
            {
                if (army is not ArmyData data) continue;
                bool allied = TacticalAnalysis.AreAllied(tableState, perspective, army.PlayerID);
                foreach (DataBinding<UnitData> binding in data.UnitBindings)
                {
                    UnitData unit = binding.GetValue();
                    if (!Eligible(unit)) continue;
                    float rush = TacticalAnalysis.RushDistance(unit, evaluator, terrain);
                    Position at = Centroid(unit);
                    if (allied)
                    {
                        if (rush > 0f) movers.Add((unit, at, rush));
                        else AssignStationary(plan, unit, at, markers);
                        continue;
                    }
                    for (int m = 0; m < markers.Count; m++)
                        if (RoundsTo(at, markers[m].Position, Math.Max(1f, rush)) <= 1f) needs[m]++;
                }
            }
            for (int m = 0; m < markers.Count; m++) needs[m] = Math.Clamp(needs[m], 1, MaxNeed);

            // Nearest-to-a-marker first; the order of the armies' unit lists breaks ties (stable sort).
            var order = movers
                .Select((mover, index) => (mover, index,
                    best: markers.Min(marker => RoundsTo(mover.At, marker.Position, mover.Rush))))
                .OrderBy(entry => entry.best).ThenBy(entry => entry.index)
                .Select(entry => entry.mover);

            var assigned = new int[markers.Count];
            foreach ((UnitData unit, Position at, float rush) in order)
            {
                int pick = -1;
                float pickCost = float.MaxValue, pickRounds = 0f;
                for (int m = 0; m < markers.Count; m++)
                {
                    float rounds = RoundsTo(at, markers[m].Position, rush);
                    if (rounds > roundsLeft) continue; // cannot stand on it before the game ends
                    float cost = rounds + CrowdRounds * Math.Max(0, assigned[m] - needs[m] + 1);
                    if (cost < pickCost) { pick = m; pickCost = cost; pickRounds = rounds; }
                }
                if (pick < 0) { plan._jobs[unit] = NoJob; continue; }
                assigned[pick]++;
                plan._jobs[unit] = new UnitJob(pickRounds <= 0f ? EUnitJob.Hold : EUnitJob.Take, markers[pick], pickRounds);
            }
            return plan;
        }

        /// <summary>
        /// How far a move from <paramref name="gapNow"/> to <paramref name="gapEnd"/> (inches still to
        /// walk before standing on the job marker, measured by the caller along the unit's route)
        /// serves the job, in [-0.5, 1]: 1 for a full <paramref name="rush"/> toward it or for arriving,
        /// negative for walking away. A holder (gapNow 0) scores 1 for staying on the marker and -0.5 for leaving.
        /// Unlike the scorer's marker gradient this is per MOVE, not per share of the whole gap - a
        /// unit four moves out earns the same for its first step as for its last.
        /// </summary>
        public static float Progress(float gapNow, float gapEnd, float rush)
        {
            if (gapNow <= 0f) return gapEnd <= 0f ? 1f : -0.5f;
            float stride = Math.Max(1f, Math.Min(gapNow, rush));
            return Math.Clamp((gapNow - gapEnd) / stride, -0.5f, 1f);
        }

        /// <summary>
        /// The side's value-weighted mean closeness to its jobs, in [0, 1]: 1 with every unit on its
        /// marker, 0 with every unit <see cref="ClosenessHorizonRounds"/> or more away. Units without
        /// a job are left out; a side with none reads 0.
        /// </summary>
        public float Closeness()
        {
            float weight = 0f, total = 0f;
            foreach ((UnitData unit, UnitJob job) in _jobs)
            {
                if (job.Kind == EUnitJob.None) continue;
                float value = TacticalAnalysis.UnitValue(unit);
                weight += value;
                total += value * Math.Clamp(1f - job.Rounds / ClosenessHorizonRounds, 0f, 1f);
            }
            return weight <= 0f ? 0f : total / weight;
        }

        // On the table, alive, and able to count toward a marker at all (Aircraft never do; Shaken and
        // fresh-from-reserve are this round's states, not the unit's nature, so they keep a job).
        private static bool Eligible(UnitData unit) =>
            unit.Models.Any(model => model.GetIsAlive())
            && unit.GetIsOnBattlefield()
            && !TransportUtilities.IsEmbarked(unit)
            && !AircraftRules.IsAircraft(unit);

        // A unit that cannot move holds the marker it stands on, if any.
        private static void AssignStationary(JobPlan plan, UnitData unit, Position at, List<IObjective> markers)
        {
            foreach (IObjective marker in markers)
            {
                if (Distance(at, marker.Position) > OnMarkerInches) continue;
                plan._jobs[unit] = new UnitJob(EUnitJob.Hold, marker, 0f);
                return;
            }
            plan._jobs[unit] = NoJob;
        }

        private static float RoundsTo(Position from, Position marker, float rush) =>
            Math.Max(0f, Distance(from, marker) - OnMarkerInches) / Math.Max(1f, rush);

        private static Position Centroid(UnitData unit)
        {
            float x = 0f, z = 0f;
            int alive = 0;
            foreach (IModel model in unit.Models)
            {
                if (!model.GetIsAlive()) continue;
                x += model.Position.x; z += model.Position.z; alive++;
            }
            return alive == 0 ? new Position(0f, 0f) : new Position(x / alive, z / alive);
        }

        private static float Distance(Position a, Position b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }
    }
}
