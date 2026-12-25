using FDG.Data;
using FDG.Stages;
using FDG.StageResolution.Requests;
using FDG.Utilities;

namespace FDG.Ai.Tactician
{
    /// <summary>
    /// Shared movement-construction primitives (#191 A3a): candidate building (formation re-pack at a
    /// translated centroid), gap-targeted step refinement, and the validate-with-backoff ladder that
    /// guarantees a submitted move is one the engine accepts (plan G3 - an invalid move makes
    /// DefinePathStage throw with no retry).
    /// <para>
    /// Extracted verbatim from AiDefineMovementResolver so the solo-rules bot and the Tactician's
    /// macro-action generator (A3c) drive the same machinery. The solo-rules bot's BEHAVIOR is pinned
    /// (plan D1) by its resolver tests plus the 200-game benchmark outcome hashes recorded in the
    /// #191 ledger. #256 deliberately moved that baseline (measure-and-correct budgets, the S2
    /// re-aim, the S4 snake); #264 issue 6 moved it again (the solo skirt capped at +/-60 degrees,
    /// was +/-100 - past perpendicular a skirt is a retreat, and it was taken at the full rush
    /// budget). The re-pinned 2026-07-23 hashes are F82D5A91B0119955 (builtin mirror, 27/27/146)
    /// / A7EEB33FD9CEFC6A (builtin vs builtin-basic, 36/25/139), zero faults, zero timeouts,
    /// reproducible across duplicate runs at DOP 16. The previous pins were 3674C906996F34CC /
    /// CE3DC8150005FF2C - every hash reference older than this note refers to those.
    /// </para>
    /// </summary>
    public static class MovementPlanner
    {
        /// <summary>
        /// Destination layout for a multi-model candidate. <see cref="Grid"/> is CohesiveFormation's
        /// tight block (the solo-rules shape). <see cref="Line"/> is a thin rank spread along a given
        /// axis - what M8 Block(e, asset) wants for a barrier (Appendix A note: a block formation
        /// cannot wall a lane; a line can).
        /// </summary>
        public enum EFormation { Grid, Line }

        // Backoff bounds: halve the step up to this many times before giving up and standing still.
        public const int MaxBackoffAttempts = 6;
        public const float MinBackoffStepInches = 0.05f;

        // #256 S2 re-aim: when a centered re-pack's ONLY fault is ending stacked on a friendly, side-step
        // the pack anchor perpendicular to the move (in these multiples of a base width) before conceding
        // distance to the halving ladder. Nearest offset first, alternating sides - deterministic order.
        // Reaches 4 base widths (clearing a blocker takes ~pack-half-width + blocker-half-width; an
        // 11-model pack is already ~1.7 widths from center to edge), in HALF-width steps past 2: the
        // WayTooManyInBack reconstruction probe showed the clearing window can be under half a width wide
        // (2.2 collided, 2.8 cleared, 3.0+ blew the budget), so whole-width jumps stride right over it.
        private static readonly float[] ReaimLateralWidthMultiples =
            { 1f, -1f, 2f, -2f, 2.5f, -2.5f, 3f, -3f, 3.5f, -3.5f, 4f, -4f };

        // #256 measure-and-correct bounds: pack-build attempts per candidate, and the safety margin
        // taken off each correction (the step<->per-model-move response is ~1:1, but slot
        // reassignment can wobble it slightly between attempts). 8 attempts, not 4: with an S2
        // lateral offset in play the response flattens (the offset's cost doesn't shrink with the
        // step) and pairing flips can bump the measure back up mid-descent - 4 attempts gave up on
        // feasible side-steps and degraded them to stays (probed, WayTooManyInBack reconstruction).
        public const int RepackCorrectionAttempts = 8;
        public const float RepackCorrectionSlackInches = 0.01f;

        // #366: the shortest arc a snake rank may be given ON the route. A rank whose stagger leaves it
        // less than this is seated BEHIND the route's start instead, extending the file backwards, rather
        // than being floored onto the start on top of its neighbours (see BuildSnakeToSide).
        public const float MinSnakeRankArcInches = 0.05f;

        // #366: how far a rank may be backed off (in quarter-spacings) hunting for a full base width of
        // real clearance from the rank ahead when the route bends under it. 16 covers four spacings.
        public const int SnakeRankBackoffSteps = 16;

        // #366: the share of the arc a snake must actually gain to be worth taking. The old bar was the
        // bare MinBackoffStepInches (0.05"), which let a big unit spend its whole activation stringing
        // itself out for a token nudge - and the reported save's collapse cleared it easily, because
        // piling the tail on the route start dragged those models forward and read as progress. Measured
        // across the suite, every legitimate snake lands at 0.44-0.95 of its arc and the degenerate ones
        // at 0.04, so a quarter separates them with room to spare. Below the bar the halving ladder (or
        // a hold) is simply the better move.
        public const float SnakeMinProgressFraction = 0.25f;

        // Aim tuning. A charge targets just inside base contact (still < the validator's contact
        // tolerance, so it reads as engaged, not standoff-band loitering); an advance targets just past
        // the standoff line. A few measure-and-correct passes converge thanks to the ~1:1 step<->gap
        // response of a translated formation.
        public const float ChargeContactTargetGapInches = 0.05f;
        public const float StandoffTargetMarginInches = 0.05f;
        public const float TargetGapToleranceInches = 0.05f;
        public const int TargetRefineIterations = 3;

        /// <summary>
        /// The move candidate for a given step along (<paramref name="ndx"/>, <paramref name="ndz"/>):
        /// a single living model steps straight; multiple models re-pack into a cohesive formation at
        /// the translated centroid (a rigid translate would preserve casualty holes and break the 1"
        /// rule), the step corrected so each model's actual move stays within
        /// <paramref name="maxDistanceInches"/> (#256). A non-positive step degrades to
        /// <see cref="StayInPlace"/> (which is why the unit binding is a parameter - that fallback
        /// includes dead models' zero-length paths when 0-1 live).
        /// <para>
        /// <paramref name="lateralOffsetInches"/> (#256 S2) shifts the pack anchor perpendicular to the
        /// move direction - the side-step the ladder tries when a centered re-pack would end stacked on a
        /// friendly. It adds to each model's travel, so the measure-and-correct loop below shrinks the
        /// forward step to keep the worst per-model move within budget (a side-step trades advance for
        /// clearance, never exceeding the allowance).
        /// </para>
        /// </summary>
        public static List<ModelMoveEntry> BuildCandidate(DataBinding<UnitData> unit,
            List<DataBinding<ModelData>> living,
            float cx, float cz, float ndx, float ndz, float step, float maxDistanceInches,
            EFormation formation = EFormation.Grid, float lateralOffsetInches = 0f)
        {
            if (step <= 0f) return StayInPlace(unit);

            // The perpendicular to the (unit-length) move direction; a positive offset side-steps one way.
            float ax = cx + lateralOffsetInches * -ndz;
            float az = cz + lateralOffsetInches * ndx;

            if (living.Count == 1)
            {
                var only = living[0].GetValue();
                var dest = new Position(
                    only.Position.x + ndx * step + lateralOffsetInches * -ndz,
                    only.Position.z + ndz * step + lateralOffsetInches * ndx);
                return new List<ModelMoveEntry> { new ModelMoveEntry(living[0], new List<Position> { dest }) };
            }

            // #256 measure-and-correct (replaces the worst-case ClampRepackStep pre-clamp, which
            // subtracted spread + grid radius from the budget and zeroed big units' moves entirely -
            // an 11-model combined unit could not advance at all): pack at the desired step, measure
            // the actual worst per-model move, and shrink the step by the overshoot. PackGrid's
            // nearest-model-to-slot assignment makes a translation cost ~step per model, so a few
            // passes converge; any residue is caught by the ladder's ValidatePaths.
            for (int attempt = 0; attempt < RepackCorrectionAttempts; attempt++)
            {
                float destX = ax + ndx * step;
                float destZ = az + ndz * step;
                List<ModelMoveEntry> candidate = formation == EFormation.Line
                    // A barrier line runs PERPENDICULAR to the move direction (across the lane being walled).
                    ? PackLine(living, destX, destZ, -ndz, ndx)
                    : CohesiveFormation.PackGrid(living, destX, destZ);
                candidate = ImprovePairing(candidate);
                float overshoot = MaxModelMove(candidate) - maxDistanceInches;
                if (overshoot <= 0f) return candidate;
                step -= overshoot + RepackCorrectionSlackInches;
                if (step <= 0f) break;
            }
            // Even a near-zero-step re-pack exceeds the budget (casualty holes wider than the move
            // allowance): stay put and let the ladder's own fallbacks take over.
            return StayInPlace(unit);
        }

        /// <summary>
        /// #361: the inflation radius PLANNING geometry (route grids, straight-clear probes, route
        /// crossing metrics) must use for terrain clearance - the CIRCUMSCRIBED base radius, not
        /// <see cref="IModel.BaseRadiusInches"/>. The authoritative validator sweeps the true oriented
        /// base (#341), whose corners reach the circumscribed circle; the inscribed BaseRadiusInches
        /// (#149's deliberate approximation) plans corridors the swept base cannot take, and the ladder
        /// then collapses every arc to a stand-still. The Hive Lord save: a 3.6"x4.7" rect base parked
        /// 0.03" from a rotated tank-trap bar graded EVERY candidate Blocked at its own centroid, because
        /// routes threaded a gap the disc cleared and the base could not. Conservative by construction
        /// (swept disc contains the swept base, whatever the facing), so a planned route always
        /// validates; circles are unchanged (circumscribed == radius).
        /// </summary>
        public static float TerrainClearanceRadius(List<DataBinding<ModelData>> living)
            => living.Count == 0
                ? 0.5f
                : living.Max(mb => mb.GetValue().BaseShape.CircumscribedRadiusInches);

        /// <summary>How far outside contact a routed charge may land and still be pulled in by
        /// <see cref="NudgeToContact"/>. Larger shortfalls are real (budget or blockage) and must
        /// grade as the partial approaches they are.</summary>
        private const float NudgeToContactWindowInches = 1.5f;

        /// <summary>
        /// #361: close a routed charge's final fraction to base contact. A route arrives
        /// grid-quantized, and its goal is placed with circumscribed radii (conservative, so a rect
        /// base never lands inside the target) - both leave the arrived formation a hair to ~1"
        /// outside the contact grade, demoting a fighting charge to a rush-to-standoff (the Hive
        /// Lord save's squad charge missed contact by 0.01"). Translates the whole arrived formation
        /// toward <paramref name="target"/>'s nearest model until the measured base-to-base gap hits
        /// <see cref="ChargeContactTargetGapInches"/>, and keeps the extension only if the full move
        /// still validates (budgets, terrain, enemies, friendlies) - otherwise the honest shortfall
        /// stands. Gap is measured against the TARGET's models only: contact with a bystander must
        /// not read as the charge arriving.
        /// </summary>
        /// <summary>
        /// One unit's living model footprints (#361) - the target-only view for measuring whether a
        /// charge actually reached the unit it is charging, as opposed to the all-enemies lists that
        /// drive collision and standoff validity. Reserve-parked models at (0,0) excluded by the
        /// same convention as <see cref="LiveEnemyFootprints"/>.
        /// </summary>
        public static List<EnemyModelFootprint> UnitFootprints(IUnit unit)
        {
            var footprints = new List<EnemyModelFootprint>();
            foreach (IModel m in unit.Models)
            {
                if (m is ModelData md && md.GetIsAlive() && (md.Position.x != 0f || md.Position.z != 0f))
                    footprints.Add(new EnemyModelFootprint(md.Position, md.BaseRadiusInches, 0,
                        false, md.BaseShape, md.Facing));
            }
            return footprints;
        }

        public static List<ModelMoveEntry> NudgeToContact(List<ModelMoveEntry> move,
            DataBinding<UnitData> unit, List<DataBinding<ModelData>> living, ITableState tableState,
            IUnit target, Func<ModelMoveEntry, ModelMoveBudget> budgetFor,
            List<EnemyModelFootprint> allEnemies, bool canMoveThroughEnemies,
            bool ignoresDifficultTerrain, bool ignoresImpassibleTerrain, List<ITerrain> terrain,
            PlanningScene? scene = null)
        {
            List<EnemyModelFootprint> targetFootprints = UnitFootprints(target);
            if (targetFootprints.Count == 0 || living.Count == 0) return move;

            float targetGap = ChargeContactTargetGapInches;
            float gap = MinEnemyGap(move, targetFootprints);
            if (gap <= targetGap || gap > NudgeToContactWindowInches) return move;

            (float ex, float ez) = EndCentroid(move);
            IModel? nearest = null;
            float best = float.MaxValue;
            foreach (IModel m in target.Models)
            {
                if (!m.GetIsAlive()) continue;
                float mdx = m.Position.x - ex, mdz = m.Position.z - ez;
                float d = mdx * mdx + mdz * mdz;
                if (d < best) { best = d; nearest = m; }
            }
            if (nearest == null) return move;
            float dx = nearest.Position.x - ex, dz = nearest.Position.z - ez;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 1e-6f) return move;
            (dx, dz) = (dx / len, dz / len);

            List<ModelMoveEntry> BuildNudged(float offset)
            {
                var extended = new List<ModelMoveEntry>(move.Count);
                foreach (ModelMoveEntry entry in move)
                {
                    if (entry.Positions.Count == 0) { extended.Add(entry); continue; }
                    var positions = new List<Position>(entry.Positions);
                    Position last = positions[^1];
                    positions.Add(new Position(last.x + dx * offset, last.z + dz * offset));
                    extended.Add(new ModelMoveEntry(entry.Model, positions));
                }
                return extended;
            }

            // Translation toward the nearest model closes the gap roughly one-for-one; a couple of
            // measure-and-correct rounds absorb the shape-dependent error (rect faces, diagonals).
            float delta = 0f;
            float measured = gap;
            List<ModelMoveEntry> nudged = move;
            for (int i = 0; i < TargetRefineIterations && MathF.Abs(measured - targetGap) > TargetGapToleranceInches; i++)
            {
                delta = Math.Clamp(delta + (measured - targetGap), 0f, NudgeToContactWindowInches);
                nudged = BuildNudged(delta);
                measured = MinEnemyGap(nudged, targetFootprints);
            }
            if (delta <= 0f) return move;

            bool valid = MovementUtilities.ValidatePathsForPlanning(nudged, budgetFor, allEnemies,
                canMoveThroughEnemies, ignoresDifficultTerrain, ignoresImpassibleTerrain, terrain,
                scene?.Friendlies ?? LiveFriendlyFootprints(tableState, unit.GetValue().PlayerID, unit.GetValue().ID),
                lenientCoherency: true) == MovementUtilities.EMoveFaultKinds.None;
            return valid ? nudged : move;
        }

        /// <summary>
        /// Measure-and-correct refinement toward a target end gap: probes Grid candidates and nudges the
        /// step until the closest moving model's base-to-base gap to any enemy is within tolerance of
        /// <paramref name="targetGap"/> (or iterations run out). Returns the refined step.
        /// </summary>
        public static float RefineStepTowardGap(DataBinding<UnitData> unit,
            List<DataBinding<ModelData>> living,
            float cx, float cz, float ndx, float ndz, float initialStep, float maxStep,
            float targetGap, List<EnemyModelFootprint> enemies, float maxDistanceInches)
        {
            float step = initialStep;
            for (int i = 0; i < TargetRefineIterations; i++)
            {
                var probe = BuildCandidate(unit, living, cx, cz, ndx, ndz, step, maxDistanceInches);
                float achievedGap = MinEnemyGap(probe, enemies);
                float error = achievedGap - targetGap;
                if (Math.Abs(error) <= TargetGapToleranceInches) break;
                step = Math.Clamp(step + error, 0f, maxStep);
            }
            return step;
        }

        /// <summary>
        /// Smallest base-to-base gap between any moving model's end position and any enemy model - how
        /// close the move actually gets, the quantity the move-through / standoff validator keys on.
        /// Shape- and facing-aware (#150).
        /// </summary>
        public static float MinEnemyGap(List<ModelMoveEntry> moves, List<EnemyModelFootprint> enemies)
        {
            float min = float.PositiveInfinity;
            foreach (var move in moves)
            {
                if (move.Positions.Count == 0) continue;
                Position end = move.Positions[move.Positions.Count - 1];
                ModelData m = move.Model.GetValue();
                foreach (var enemy in enemies)
                {
                    float gap = BaseShapeGeometry.SurfaceGap2D(m.BaseShape, end, m.Facing,
                        enemy.BaseShape, enemy.Center, enemy.Facing);
                    if (gap < min) min = gap;
                }
            }
            return min;
        }

        /// <summary>One run of the G3 ladder, for measurement (<see cref="LadderTrace"/>): the step asked
        /// for, the step that validated (0 = stayed in place), what was wrong with the first attempt, and
        /// how it ended ("first", "halved", "snake", "reaim").</summary>
        internal readonly record struct LadderRun(float AskedInches, float GotInches,
            MovementUtilities.EMoveFaultKinds FirstFaults, string Ending)
        {
            /// <summary>The intent being planned (<see cref="LadderTag"/> when the run was recorded).</summary>
            public string Tag { get; } = LadderTag ?? "?";
        }

        /// <summary>Measurement only: the intent the generator is planning, stamped onto each <see cref="LadderRun"/>.</summary>
        [ThreadStatic] internal static string? LadderTag;

        /// <summary>Measurement only (PlainCases.AuditStalls): when set on this thread, every ladder run
        /// appends itself. Null in play and in the search.</summary>
        [ThreadStatic] internal static List<LadderRun>? LadderTrace;

        /// <summary>#191 Phase D: when set on this thread (by <see cref="MacroActionGenerator.Enumerate"/>,
        /// for its duration), a ladder that had to halve then searches back up between the step that
        /// validated and the one above it that did not (<see cref="LadderRefineSteps"/> bisections), so a
        /// blocked move stops near the obstacle instead of at half the distance.</summary>
        [ThreadStatic] internal static bool RefineLadder;

        /// <summary>#191 measurement switch: build moves as the shipped (pre-Phase-D) bot did - none of the #489
        /// formation fixes. Set per enumeration by <see cref="MacroActionGenerator.Enumerate"/> for one side of a
        /// lab bench (bench --old-bot), so the whole set of fixes can be scored against the old bot. Never set in play.</summary>
        [ThreadStatic] internal static bool Legacy;
        public const int LadderRefineSteps = 2;

        /// <summary>
        /// The G3 ladder: validate the candidate with the same MovementUtilities.ValidatePaths the stage
        /// uses (#159: lenientCoherency, matching DefinePathStage - a unit already broken by a casualty may
        /// hold rather than be rejected for a coherency it can't restore), halving the step until it passes;
        /// then reform-in-place; then hold exact positions (zero-length paths can't move through anything, so
        /// the last resort is always valid). The returned move is one the engine will accept.
        /// </summary>
        public static List<ModelMoveEntry> ValidateWithBackoff(
            Func<float, List<ModelMoveEntry>> candidateAt, float initialStep,
            DataBinding<UnitData> unit, List<DataBinding<ModelData>> living,
            Func<ModelMoveEntry, ModelMoveBudget> budgetFor, List<EnemyModelFootprint> enemies,
            bool canMoveThroughEnemies, bool ignoresDifficultTerrain, bool ignoresImpassibleTerrain,
            List<ITerrain> terrain, IReadOnlyList<EnemyModelFootprint>? friendlies = null,
            Func<float, float, List<ModelMoveEntry>>? reaimAt = null,
            Func<float, List<ModelMoveEntry>>? snakeAt = null)
        {
            // #191 search perf pass 3: the ladder reads only WHICH fault kinds a candidate has (the three
            // tests below), so the planner path reports the set and each validator stops at the first
            // fault of every kind it can produce - the same answers, a fraction of the geometry.
            MovementUtilities.EMoveFaultKinds Faults(List<ModelMoveEntry> c) =>
                MovementUtilities.ValidatePathsForPlanning(c, budgetFor, enemies, canMoveThroughEnemies,
                    ignoresDifficultTerrain, ignoresImpassibleTerrain, terrain, friendlies,
                    lenientCoherency: true);

            float step = initialStep;
            List<ModelMoveEntry> candidate = candidateAt(step);
            MovementUtilities.EMoveFaultKinds errors = Faults(candidate);
            bool valid = errors == MovementUtilities.EMoveFaultKinds.None;
            MovementUtilities.EMoveFaultKinds firstFaults = errors;

            int attempts = 0;
            while (!valid && attempts < MaxBackoffAttempts)
            {
                bool impassiblePresent = (errors & MovementUtilities.EMoveFaultKinds.MovingThroughImpassibleTerrain) != 0;
                bool friendlyPresent = (errors & MovementUtilities.EMoveFaultKinds.EndedOnFriendlyUnit) != 0;

                // #256 S4 + #264 issue 5: the on-path snake goes FIRST and fires whenever ANY impassible
                // fault is PRESENT (not only when it is the SOLE fault). The impassible fault is the
                // structural one - the formation is wider than the corridor the route threads (the walled
                // pocket's grid pack needed 0.19" of a 12" budget) - and the snake, whose files ride the
                // route clear-by-construction, is the tool that fixes it. Round-1 density mixes it with an
                // EndedOnFriendly fault (a friendly parked in the pocket); the old errors.All gate then
                // stayed shut and the ladder halved to a sub-inch shuffle. The snake re-validates below, so
                // a co-occurring friendly fault only means it may find no valid arc, never that it returns
                // an illegal move.
                if (snakeAt != null && step >= MinBackoffStepInches && living.Count > 0
                    && impassiblePresent)
                {
                    List<ModelMoveEntry> snake = snakeAt(step);
                    // Gate: the head must really thread the corridor (not a degenerate stay), and the
                    // unit must gain SOME ground - the first snake move stretches more than it advances,
                    // so the S2-style half-forward gate would wrongly reject it.
                    if (MaxModelMove(snake) >= 0.5f * step
                        && ForwardProgress(living, candidate, snake)
                            > Math.Max(MinBackoffStepInches, SnakeMinProgressFraction * step)
                        && Faults(snake) == MovementUtilities.EMoveFaultKinds.None)
                    {
                        global::FDG.Ai.Tactician.Search.SearchTiming.Note("plan: snake accepted");
                        LadderTrace?.Add(new LadderRun(initialStep, step, firstFaults, "snake"));
                        return snake;
                    }
                }

                // #256 S2 + #264 issue 5: side-step the pack anchor to clear a friendly parked on the
                // arrival spot rather than halve toward zero. Fires when friendly-stacking is the SOLE
                // fault (the original #256 WayTooManyInBack case - all callers, INCLUDING the solo bot),
                // or - only when a snake exists to have taken the impassible fault first, i.e. the
                // Tactician - on the friendly RESIDUE of a mixed fault the snake could not thread. The
                // snakeAt guard on that second arm keeps the solo bot's re-aim gate exactly
                // FriendlyStackingIsSoleObstacle, so its pinned D1 baseline does not move. TryLateralReaim
                // re-validates every offset, so widening when it fires cannot submit an illegal move.
                if (reaimAt != null && step >= MinBackoffStepInches && living.Count > 0
                    && (FriendlyStackingIsSoleObstacle(errors)
                        || (snakeAt != null && friendlyPresent && impassiblePresent)))
                {
                    List<ModelMoveEntry>? reaimed = TryLateralReaim(reaimAt, step, living, candidate,
                        c => Faults(c) == MovementUtilities.EMoveFaultKinds.None);
                    if (reaimed != null)
                    {
                        global::FDG.Ai.Tactician.Search.SearchTiming.Note("plan: lateral reaim accepted");
                        LadderTrace?.Add(new LadderRun(initialStep, step, firstFaults, "reaim"));
                        return reaimed;
                    }
                }

                step *= 0.5f;
                candidate = step < MinBackoffStepInches
                    ? StayInPlace(unit)
                    : candidateAt(step);
                errors = Faults(candidate);
                valid = errors == MovementUtilities.EMoveFaultKinds.None;
                attempts++;
            }

            bool refined = false;
            if (RefineLadder && valid && attempts > 0 && step >= MinBackoffStepInches)
            {
                float low = step, high = 2f * step;
                for (int i = 0; i < LadderRefineSteps; i++)
                {
                    float mid = 0.5f * (low + high);
                    List<ModelMoveEntry> longer = candidateAt(mid);
                    if (Faults(longer) == MovementUtilities.EMoveFaultKinds.None)
                    {
                        low = mid; candidate = longer; refined = true;
                    }
                    else high = mid;
                }
                step = low;
            }

            if (!valid)
            {
                // Reform in place to close any casualty gaps...
                candidate = StayInPlace(unit);
                valid = Faults(candidate) == MovementUtilities.EMoveFaultKinds.None;

                // ...but if even that is rejected (a unit intermingled with enemies can't re-pack without
                // a model crossing an enemy base), hold exact positions.
                if (!valid)
                    candidate = HoldExactPositions(living);
            }

            if (global::FDG.Ai.Tactician.Search.SearchTiming.Enabled) global::FDG.Ai.Tactician.Search.SearchTiming.Note($"plan: backoff attempts={attempts} valid={valid}");
            LadderTrace?.Add(new LadderRun(initialStep, step < MinBackoffStepInches || !valid ? 0f : step, firstFaults,
                attempts == 0 ? "first" : refined ? "refined" : "halved"));
            return candidate;
        }

        /// <summary>
        /// True when the move is rejected ONLY because one or more models would end stacked on a friendly
        /// (#256 S2) - the case a lateral side-step of the pack can clear. A mix that also carries a
        /// terrain, enemy, budget, or coherency fault is left to the halving ladder (a side-step can't fix
        /// those and might worsen them).
        /// </summary>
        private static bool FriendlyStackingIsSoleObstacle(MovementUtilities.EMoveFaultKinds faults)
            => faults == MovementUtilities.EMoveFaultKinds.EndedOnFriendlyUnit;

        /// <summary>
        /// Probe a few lateral offsets of the pack anchor, returning the first that validates AND keeps
        /// at least half the blocked candidate's forward progress (nearest offset first, alternating
        /// sides), or null if none clear. Each probe shortens the forward step to sqrt(step^2 - lat^2) -
        /// the side-step trades forward advance for clearance INSIDE the same budget circle. Probing the
        /// full step with the offset stacked on top instead makes the builder's measure-and-correct loop
        /// absorb the whole lateral cost, and past ~3 base widths it fails to converge and degrades to a
        /// valid-but-useless stay (probed on the WayTooManyInBack reconstruction: an 11-model advance
        /// collapsed to 0.1"). The forward-progress gate rejects any such degenerate candidate - the
        /// halving ladder is the better fallback then.
        /// </summary>
        private static List<ModelMoveEntry>? TryLateralReaim(
            Func<float, float, List<ModelMoveEntry>> reaimAt, float step,
            List<DataBinding<ModelData>> living, List<ModelMoveEntry> blockedCandidate,
            Func<List<ModelMoveEntry>, bool> isValid)
        {
            // Forward = the blocked candidate's own centroid displacement (the direction the caller is
            // actually trying to go, whatever the candidate shape). A near-zero displacement means the
            // blocked candidate itself was already a stay - nothing worth re-aiming.
            float sx = living.Average(mb => mb.GetValue().Position.x);
            float sz = living.Average(mb => mb.GetValue().Position.z);
            (float bx, float bz) = EndCentroid(blockedCandidate);
            float fx = bx - sx, fz = bz - sz;
            float forwardLength = MathF.Sqrt(fx * fx + fz * fz);
            if (forwardLength < MinBackoffStepInches) return null;
            (fx, fz) = (fx / forwardLength, fz / forwardLength);

            float baseWidth = 2f * living.Max(mb => mb.GetValue().BaseRadiusInches);
            foreach (float multiple in ReaimLateralWidthMultiples)
            {
                float lat = multiple * baseWidth;
                if (Math.Abs(lat) >= step) continue; // no forward room left inside the budget circle
                float forwardStep = MathF.Sqrt(step * step - lat * lat);
                List<ModelMoveEntry> candidate = reaimAt(forwardStep, lat);
                (float ex, float ez) = EndCentroid(candidate);
                float forwardProgress = (ex - sx) * fx + (ez - sz) * fz;
                if (forwardProgress >= 0.5f * forwardLength && isValid(candidate)) return candidate;
            }
            return null;
        }

        /// <summary>
        /// How far <paramref name="candidate"/> moves the unit's centroid along the direction the
        /// BLOCKED candidate was trying to go (#256 S4's gate; 0 when the blocked candidate itself
        /// went nowhere - nothing to make progress toward).
        /// </summary>
        private static float ForwardProgress(List<DataBinding<ModelData>> living,
            List<ModelMoveEntry> blockedCandidate, List<ModelMoveEntry> candidate)
        {
            float sx = living.Average(mb => mb.GetValue().Position.x);
            float sz = living.Average(mb => mb.GetValue().Position.z);
            (float bx, float bz) = EndCentroid(blockedCandidate);
            float fx = bx - sx, fz = bz - sz;
            float length = MathF.Sqrt(fx * fx + fz * fz);
            if (length < MinBackoffStepInches) return 0f;
            (float ex, float ez) = EndCentroid(candidate);
            return ((ex - sx) * fx + (ez - sz) * fz) / length;
        }

        /// <summary>Centroid of a candidate's end positions (models with empty paths stay put).</summary>
        private static (float X, float Z) EndCentroid(List<ModelMoveEntry> moves)
        {
            float x = 0f, z = 0f;
            int count = 0;
            foreach (ModelMoveEntry move in moves)
            {
                Position end = move.Positions.Count > 0
                    ? move.Positions[^1]
                    : move.Model.GetValue().Position;
                x += end.x; z += end.z; count++;
            }
            return count == 0 ? (0f, 0f) : (x / count, z / count);
        }

        /// <summary>
        /// The G3-safe stand-still: <see cref="StayInPlace"/>'s reform validated like any ladder result,
        /// degrading to <see cref="HoldExactPositions"/> when even the re-pack is illegal - its slots can
        /// land on an adjacent friendly (#205's end-overlap rule). Callers that answer a movement request
        /// with a stay WITHOUT running the ladder must use this, not raw StayInPlace: the bench's seed-1051
        /// fault was the solo resolver's every-enemy-dead early-out submitting an unvalidated reform whose
        /// slot overlapped a teammate, faulting DefinePathStage.
        /// </summary>
        public static List<ModelMoveEntry> StayInPlaceValidated(DataBinding<UnitData> unit,
            List<DataBinding<ModelData>> living, Func<ModelMoveEntry, ModelMoveBudget> budgetFor,
            List<EnemyModelFootprint> enemies, bool canMoveThroughEnemies, bool ignoresDifficultTerrain,
            bool ignoresImpassibleTerrain, List<ITerrain> terrain,
            IReadOnlyList<EnemyModelFootprint>? friendlies)
        {
            List<ModelMoveEntry> stay = StayInPlace(unit);
            bool valid = MovementUtilities.ValidatePathsForPlanning(stay, budgetFor, enemies, canMoveThroughEnemies,
                ignoresDifficultTerrain, ignoresImpassibleTerrain, terrain, friendlies,
                lenientCoherency: true) == MovementUtilities.EMoveFaultKinds.None;
            return valid ? stay : HoldExactPositions(living);
        }

        /// <summary>
        /// "Stay put", but reform the living models into a cohesive grid at their current centroid: after
        /// casualties the survivors can be >1" apart, so a literal stay would submit a cohesion-breaking
        /// move that DefinePathStage rejects with no retry. 0-1 living models keep exact positions (dead
        /// ones included in the entries, as the stage expects a path per model there).
        /// </summary>
        public static List<ModelMoveEntry> StayInPlace(DataBinding<UnitData> unit)
        {
            List<DataBinding<ModelData>> living = unit.GetValue().ModelBindings
                .Where(mb => mb.GetValue().GetIsAlive()).ToList();

            if (living.Count <= 1)
            {
                return unit.GetValue().ModelBindings
                    .Select(mb => new ModelMoveEntry(mb, new List<Position> { mb.GetValue().Position }))
                    .ToList();
            }

            float cx = living.Average(mb => mb.GetValue().Position.x);
            float cz = living.Average(mb => mb.GetValue().Position.z);
            // #256: without the pairing cleanup a stay can scramble models across rows when the
            // current and canonical row counts mismatch (measured 2.9" of churn on a parked grid).
            return ImprovePairing(CohesiveFormation.PackGrid(living, cx, cz));
        }

        /// <summary>
        /// A path-following candidate (#191 A3b): the unit travels <paramref name="arcLengthInches"/>
        /// along <paramref name="path"/>, every model sharing the path's interior waypoints (so the
        /// whole unit funnels through corridors) and fanning out into the formation at the endpoint.
        /// The arc length is the ladder's backoff knob, exactly like the straight candidate's step.
        /// <paramref name="lateralOffsetInches"/> (#256 S2) shifts the formation anchor perpendicular
        /// to the path's final segment - the endpoint fan-out side-steps a friendly parked on the
        /// arrival spot while the funnelled waypoints stay on the route.
        /// </summary>
        public static List<ModelMoveEntry> BuildPathCandidate(DataBinding<UnitData> unit,
            List<DataBinding<ModelData>> living, List<Position> path, float arcLengthInches,
            IReadOnlyList<ITerrain> terrain, float baseRadiusInches, float maxDistanceInches,
            EFormation formation = EFormation.Grid, (float X, float Z)? lineAxis = null,
            float lateralOffsetInches = 0f, TerrainGrid? routeGrid = null)
        {
            var __probe = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            try
            {
            if (arcLengthInches <= 0f || path.Count < 2) return StayInPlace(unit);

            // #256 measure-and-correct, same scheme as BuildCandidate (the worst-case pre-clamp here
            // cost wide combined units their whole budget). The endpoint - and with it the formation
            // anchor - moves with the arc, so the pack is rebuilt per attempt.
            float arc = arcLengthInches;
            for (int attempt = 0; attempt < RepackCorrectionAttempts; attempt++)
            {
                List<ModelMoveEntry> candidate = PathCandidateAt(unit, living, path, arc, terrain,
                    baseRadiusInches, formation, lineAxis, lateralOffsetInches, routeGrid);
                float overshoot = MaxModelMove(candidate) - maxDistanceInches;
                if (overshoot <= 0f) return candidate;
                arc -= overshoot + RepackCorrectionSlackInches;
                if (arc <= 0f) break;
            }
            return StayInPlace(unit);
        }
            finally { global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.PlanCandidate, __probe); }
        }

        /// <summary>
        /// The #256 S4 corridor shape: every model's destination lies ON the pathfound polyline,
        /// staggered back from the head by base-width spacing - a snake that is clear-by-construction
        /// wherever the route itself is clear for one base. The endpoint packers (grid and straight
        /// line) place flank slots geometrically, so in a wall corridor they embed slots in terrain
        /// and every arc fails "moves through impassible" (the walled Battle Brothers pocket: the
        /// grid pack needed a 0.19" arc where the snake cleared at 3"). Units too long for one file
        /// under the 9" all-models rule wrap into parallel files (11 models: 2 files, ~1.75" wide vs
        /// the ~4.5" grid). The first snake move mostly STRETCHES the unit into the file (small
        /// centroid gain); from the next activation it flows down the route at ~full arc.
        /// </summary>
        public static List<ModelMoveEntry> BuildSnakeCandidate(DataBinding<UnitData> unit,
            List<DataBinding<ModelData>> living, List<Position> path, float arcLengthInches,
            IReadOnlyList<ITerrain> terrain, float baseRadiusInches, float maxDistanceInches,
            TerrainGrid? routeGrid = null, float? rankSpacingInches = null, float? rankBackoffStepInches = null)
        {
            var __probe = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            try
            {
            if (arcLengthInches <= 0f || path.Count < 2 || living.Count == 0) return StayInPlace(unit);

            float tightSpacing = 2f * baseRadiusInches + 0.1f; // cohesion-safe 0.1" gap, as PackLine
            // P4 sliver: a caller may string the ranks out to (nearly) the 1" cohesion gap so the file
            // reaches as far back from its head as the rules allow. Parallel files always sit at the
            // tight across-spacing, which keeps the file's diagonal inside the 9" all-models rule up
            // to three files; wider units fall back to the tight file (the mass is the point there).
            float spacing = rankSpacingInches ?? tightSpacing;
            // Wrap into parallel files when a single file would stretch past the 9" all-models rule.
            const float maxFileSpanInches = 8.5f;
            int ranksInOneFile = living.Count;
            int files = Math.Max(1, (int)MathF.Ceiling((ranksInOneFile - 1) * spacing / maxFileSpanInches));
            if (files > 3 && rankSpacingInches.HasValue)
            {
                spacing = tightSpacing;
                files = Math.Max(1, (int)MathF.Ceiling((ranksInOneFile - 1) * spacing / maxFileSpanInches));
            }
            float backoffStep = rankBackoffStepInches ?? spacing / 4f;
            int ranks = (int)MathF.Ceiling(living.Count / (float)files);

            // The model nearest the first bend leads; stable order keeps the pairing deterministic.
            Position bend = path[Math.Min(1, path.Count - 1)];
            List<DataBinding<ModelData>> order = living
                .OrderBy(mb =>
                {
                    Position p = mb.GetValue().Position;
                    return (p.x - bend.x) * (p.x - bend.x) + (p.z - bend.z) * (p.z - bend.z);
                })
                .ToList();

            // #264 issue 4: the extra files used to STRADDLE the route (offsets -w/2 and +w/2). A
            // pathfound route only guarantees one base-width of clearance, so at a wall corner - where
            // the route grazes the piece by design - the inboard file lands INSIDE the wall and every
            // arc faults, snake included (measured: 11 models at a corner faulted at 12", 6" and 3",
            // validating only at a 1.06" shuffle of a 12" rush). Keep the lead file ON the route,
            // which is clear by construction, and fan the rest to whichever side is actually open.
            List<ModelMoveEntry>? fallback = null;
            foreach (float side in new[] { 1f, -1f })
            {
                List<ModelMoveEntry> candidate = BuildSnakeToSide(unit, living, order, path,
                    arcLengthInches, terrain, baseRadiusInches, maxDistanceInches, spacing, tightSpacing,
                    backoffStep, files, side, routeGrid);
                // #489: a file hard against the table edge fanned its extra files off the board and never
                // tried the other side - the edge is as closed as a wall.
                if (files == 1 || (!ClipsImpassible(candidate, terrain, baseRadiusInches)
                    && (Legacy || !EndsOffTable(candidate)))) return candidate;
                fallback ??= candidate;
            }
            return fallback ?? StayInPlace(unit);
        }
            finally { global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.PlanCandidate, __probe); }
        }

        // One side-choice of the snake: file 0 rides the route, file k sits k spacings to `side`.
        private static List<ModelMoveEntry> BuildSnakeToSide(DataBinding<UnitData> unit,
            List<DataBinding<ModelData>> living, List<DataBinding<ModelData>> order,
            List<Position> path, float arcLengthInches, IReadOnlyList<ITerrain> terrain,
            float baseRadiusInches, float maxDistanceInches, float spacing, float acrossSpacing,
            float backoffStep, int files, float side, TerrainGrid? routeGrid)
        {
            float arc = arcLengthInches;
            int rankCount = (order.Count + files - 1) / files;

            // #489: `spacing` is sized for the unit's LARGEST base. In a unit that mixes base sizes (a
            // joined hero) that strings the troopers out past the 1" cohesion gap, so every snake and
            // sliver failed coherency and the unit's single-file moves graded Blocked. Space each rank
            // off the one ahead by the bases actually standing in the two ranks, keeping the same
            // edge-to-edge gap. A uniform unit keeps `spacing` verbatim.
            float edgeGap = spacing - 2f * baseRadiusInches;
            // Non-round bases (ovals, rectangles): the spacing is laid out with circumscribed radii, so the
            // real edge-to-edge gap can exceed the nominal one by each base's (circumscribed - inscribed)
            // slack - a sliver strung at 0.9" then breaks the 1" rule. Take the slack out of the gap.
            var rankRadius = new float[rankCount];
            var rankSlack = new float[rankCount];
            for (int i = 0; i < order.Count; i++)
            {
                ModelData m = order[i].GetValue();
                float circumscribed = m.BaseShape.CircumscribedRadiusInches;
                rankRadius[i / files] = Math.Max(rankRadius[i / files], circumscribed);
                rankSlack[i / files] = Math.Max(rankSlack[i / files], circumscribed - m.BaseRadiusInches);
            }
            var rankSpacings = new float[rankCount];
            for (int rank = 1; rank < rankCount; rank++)
            {
                float slack = rankSlack[rank - 1] + rankSlack[rank];
                bool uniform = slack < 1e-4f && MathF.Abs(rankRadius[rank] - baseRadiusInches) < 1e-4f
                    && MathF.Abs(rankRadius[rank - 1] - baseRadiusInches) < 1e-4f;
                rankSpacings[rank] = uniform || Legacy
                    ? spacing
                    : rankRadius[rank - 1] + rankRadius[rank] + Math.Max(Math.Min(edgeGap, 0.1f), edgeGap - slack);
            }
            for (int attempt = 0; attempt < RepackCorrectionAttempts; attempt++)
            {
                RankAnchor[] anchors = SnakeRankAnchors(path, arc, rankCount, rankSpacings, backoffStep,
                    terrain, baseRadiusInches);
                var candidate = new List<ModelMoveEntry>(order.Count);
                for (int i = 0; i < order.Count; i++)
                {
                    RankAnchor anchor = anchors[i / files];
                    int file = i % files;
                    Position endI = anchor.Position;

                    if (files > 1)
                    {
                        // Offset parallel files perpendicular to the local path direction.
                        // #489: a small base beside big ones sits off its neighbour by their two radii,
                        // not by the unit's largest base twice (which stranded it past the 1" rule).
                        float offset = 0f;
                        bool sameBases = true;
                        for (int f = 1; f <= file; f++)
                        {
                            float r0 = order[i - file + f - 1].GetValue().BaseShape.CircumscribedRadiusInches;
                            float r1 = order[i - file + f].GetValue().BaseShape.CircumscribedRadiusInches;
                            if (MathF.Abs(r0 - baseRadiusInches) > 1e-4f || MathF.Abs(r1 - baseRadiusInches) > 1e-4f)
                                sameBases = false;
                            offset += r0 + r1 + (acrossSpacing - 2f * baseRadiusInches);
                        }
                        float across = (sameBases || Legacy ? file * acrossSpacing : offset) * side;
                        endI = new Position(endI.x + across * -anchor.DirZ, endI.z + across * anchor.DirX);
                    }

                    // #264 issue 4: join the route where this model actually stands, rather than
                    // hopping to its first bend - for a rank drawn up across the route's mouth that
                    // hop grazes the very piece the route detours around.
                    candidate.Add(new ModelMoveEntry(order[i],
                        RouteLegsFor(order[i].GetValue().Position, path, anchor.Passed,
                            new List<Position> { endI }, terrain, baseRadiusInches, routeGrid)));
                }

                float overshoot = MaxModelMove(candidate) - maxDistanceInches;
                if (overshoot <= 0f) return candidate;
                arc -= overshoot + RepackCorrectionSlackInches;
                if (arc <= 0f) break;
            }
            return StayInPlace(unit);
        }

        /// <summary>One rank's place in the file: where it stands, the route waypoints it funnels through
        /// to get there, and the local direction of travel the parallel files offset perpendicular to.</summary>
        private readonly struct RankAnchor
        {
            public readonly Position Position;
            public readonly List<Position> Passed;
            public readonly float DirX, DirZ;

            public RankAnchor(Position position, List<Position> passed, float dirX, float dirZ)
            {
                Position = position; Passed = passed; DirX = dirX; DirZ = dirZ;
            }
        }

        /// <summary>
        /// Where each rank of the snake stands, head first. Two #366 fixes over the original
        /// "arc - rank * spacing, floored at 0.05":
        ///
        /// <para>Ranks are staggered by their spacing (<paramref name="rankSpacings"/>, per rank) of REAL distance, not of arc length.
        /// Around a bend the same arc separation is a much shorter straight-line gap, so pure arc
        /// staggering bunched consecutive ranks into each other at exactly the corners the snake exists to
        /// round; each rank now backs off along the route until it clears the rank ahead by a full base
        /// width. Nothing caught this before because no validator checked a unit against its own models.</para>
        ///
        /// <para>Ranks that run out of route fall BEHIND the start, extending the file backwards along the
        /// first segment - what forming a column out of a blob actually costs. The old floor put every
        /// such rank on the SAME point, which stacked them and, because piling the rear models onto the
        /// start dragged them forward, read as free progress to the ladder's forward-progress gate. An
        /// honest tail lets that gate see a net retreat for what it is.</para>
        /// </summary>
        private static RankAnchor[] SnakeRankAnchors(List<Position> path, float arc, int rankCount,
            float[] rankSpacings, float backoffStep, IReadOnlyList<ITerrain> terrain, float baseRadiusInches)
        {
            // The first segment's forward direction - the axis the file extends back along once the
            // route runs out.
            float bx = path[1].x - path[0].x, bz = path[1].z - path[0].z;
            float blen = MathF.Sqrt(bx * bx + bz * bz);
            (bx, bz) = blen < 1e-6f ? (1f, 0f) : (bx / blen, bz / blen);

            RankAnchor At(float a)
            {
                if (a < MinSnakeRankArcInches)
                    return new RankAnchor(new Position(path[0].x + bx * a, path[0].z + bz * a),
                        new List<Position>(), bx, bz);

                (Position pos, List<Position> passed, _) =
                    GridPathfinder.AdvanceAlongPath(path, a, terrain, baseRadiusInches);
                Position prev = passed.Count > 0 ? passed[^1] : path[0];
                float dx = pos.x - prev.x, dz = pos.z - prev.z;
                float len = MathF.Sqrt(dx * dx + dz * dz);
                (dx, dz) = len < 1e-6f ? (bx, bz) : (dx / len, dz / len);
                return new RankAnchor(pos, passed, dx, dz);
            }

            var anchors = new RankAnchor[rankCount];
            anchors[0] = At(arc);
            float arcR = arc;
            for (int rank = 1; rank < rankCount; rank++)
            {
                float spacing = rankSpacings[rank];
                arcR -= spacing;
                RankAnchor a = At(arcR);
                // Bounded back-off: a hairpin can need well over one spacing of arc to open a full base
                // width of real gap. If it never opens, the validator rejects the snake and the halving
                // ladder takes over - the same outcome as any other unbuildable shape.
                for (int guard = 0; guard < SnakeRankBackoffSteps
                    && Dist(a.Position, anchors[rank - 1].Position) < spacing - 0.001f; guard++)
                {
                    arcR -= backoffStep;
                    a = At(arcR);
                }
                anchors[rank] = a;
            }
            return anchors;
        }

        /// <summary>Whether any leg of the candidate sweeps through impassible terrain - the fault the
        /// snake exists to avoid, cheap to check here without the full validator (#264 issue 4).</summary>
        private static bool EndsOffTable(List<ModelMoveEntry> candidate)
        {
            foreach (ModelMoveEntry entry in candidate)
            {
                if (entry.Positions.Count == 0) continue;
                ModelData m = entry.Model.GetValue();
                if (MovementUtilities.OverhangInches(m.BaseShape, entry.Positions[^1], m.Facing) > 0.001f)
                    return true;
            }
            return false;
        }

        private static bool ClipsImpassible(List<ModelMoveEntry> candidate,
            IReadOnlyList<ITerrain> terrain, float baseRadiusInches)
        {
            foreach (ModelMoveEntry entry in candidate)
            {
                Position previous = entry.Model.GetValue().Position;
                foreach (Position leg in entry.Positions)
                {
                    if (!GridPathfinder.SegmentClear(terrain, previous, leg, baseRadiusInches)) return true;
                    previous = leg;
                }
            }
            return false;
        }

        /// <summary>One un-clamped path-following pack at a given arc length (#256's measure loop).</summary>
        private static List<ModelMoveEntry> PathCandidateAt(DataBinding<UnitData> unit,
            List<DataBinding<ModelData>> living, List<Position> path, float arcLengthInches,
            IReadOnlyList<ITerrain> terrain, float baseRadiusInches,
            EFormation formation, (float X, float Z)? lineAxis, float lateralOffsetInches = 0f,
            TerrainGrid? routeGrid = null)
        {
            (Position endpoint, List<Position> passed, _) =
                GridPathfinder.AdvanceAlongPath(path, arcLengthInches, terrain, baseRadiusInches);

            Position previous = passed.Count > 0 ? passed[^1] : path[0];
            float dirX = endpoint.x - previous.x;
            float dirZ = endpoint.z - previous.z;
            float length = MathF.Sqrt(dirX * dirX + dirZ * dirZ);
            (dirX, dirZ) = length < 1e-6f ? (1f, 0f) : (dirX / length, dirZ / length);

            // #256 S2: the re-aim shifts the arrival anchor perpendicular to the final segment.
            endpoint = new Position(
                endpoint.x + lateralOffsetInches * -dirZ,
                endpoint.z + lateralOffsetInches * dirX);

            List<ModelMoveEntry> destinations;
            if (living.Count == 1)
            {
                destinations = new List<ModelMoveEntry>
                    { new ModelMoveEntry(living[0], new List<Position> { endpoint }) };
            }
            else
            {
                // A Line spreads along the caller's axis when given (M8: perpendicular to the lane
                // being walled, regardless of approach direction); default: across the move.
                (float lineX, float lineZ) = lineAxis ?? (-dirZ, dirX);
                destinations = formation == EFormation.Line
                    ? PackLine(living, endpoint.x, endpoint.z, lineX, lineZ)
                    : CohesiveFormation.PackGrid(living, endpoint.x, endpoint.z);
                destinations = ImprovePairing(destinations);
            }

            if (passed.Count == 0) return destinations;
            return destinations
                .Select(entry => new ModelMoveEntry(entry.Model,
                    RouteLegsFor(entry.Model.GetValue().Position, path, passed,
                        entry.Positions, terrain, baseRadiusInches, routeGrid)))
                .ToList();
        }

        /// <summary>
        /// The legs ONE model walks to its destination: onto the route at the point nearest it, then
        /// the route's waypoints ahead of that join, string-pulled so a model that can reach a later
        /// waypoint directly does not walk the dogleg.
        /// <para>
        /// #264 issue 4: every model used to be prefixed with the SAME traversed-waypoint list, which
        /// means jumping straight to the route's first bend. For a rank drawn up across the route's
        /// mouth that hop is both long and, at a wall corner, ILLEGAL - the far-flank model's line to
        /// the bend grazes the piece the route went around. So the pack was invalid at every arc
        /// until halving shrank it to nothing, and the #256 S4 snake inherited the same bad hop and
        /// could not rescue it (measured: pack and snake both faulted at 12", 6" and 3"; the snake
        /// only validated at a 1.06" shuffle). Joining at the nearest point keeps every leg on or
        /// alongside the route, where it is clear by construction.
        /// </para>
        /// </summary>
        private static List<Position> RouteLegsFor(Position from, List<Position> path,
            List<Position> passed, List<Position> tail, IReadOnlyList<ITerrain> terrain,
            float baseRadiusInches, TerrainGrid? routeGrid)
        {
            if (tail.Count == 0) return new List<Position>(passed);

            (Position join, float joinArc) = NearestPointOnRoute(path, from);
            var legs = new List<Position> { from, join };

            float arc = 0f;
            for (int i = 1; i <= passed.Count && i < path.Count; i++)
            {
                arc += Dist(path[i - 1], path[i]);
                if (arc > joinArc + 1e-3f) legs.Add(path[i]);
            }
            legs.AddRange(tail);

            // #281: the per-model pull shares the route's difficult-weighted metric - with the
            // impassible-only test every model's legs collapsed straight back through the mud the
            // route just paid to avoid (nothing impassible forces the bend, by construction).
            List<Position> pulled = GridPathfinder.StringPull(terrain, legs, baseRadiusInches, routeGrid);
            pulled.RemoveAt(0); // the anchor is the model's own position, not a leg
            return pulled;
        }

        /// <summary>The point on the route closest to <paramref name="from"/>, with its arc position
        /// along the route (#264 issue 4: where a model off the route should join it).</summary>
        private static (Position Point, float Arc) NearestPointOnRoute(List<Position> path, Position from)
        {
            Position best = path[0];
            float bestArc = 0f;
            float bestDistanceSq = float.PositiveInfinity;
            float arcSoFar = 0f;

            for (int i = 1; i < path.Count; i++)
            {
                Position a = path[i - 1], b = path[i];
                float abx = b.x - a.x, abz = b.z - a.z;
                float lengthSq = abx * abx + abz * abz;
                float t = lengthSq <= 1e-8f
                    ? 0f
                    : Math.Clamp(((from.x - a.x) * abx + (from.z - a.z) * abz) / lengthSq, 0f, 1f);
                var point = new Position(a.x + t * abx, a.z + t * abz);
                float dx = point.x - from.x, dz = point.z - from.z;
                float distanceSq = dx * dx + dz * dz;
                float segment = MathF.Sqrt(lengthSq);
                if (distanceSq < bestDistanceSq)
                {
                    bestDistanceSq = distanceSq;
                    best = point;
                    bestArc = arcSoFar + t * segment;
                }
                arcSoFar += segment;
            }
            return (best, bestArc);
        }

        /// <summary>
        /// The A3b composition: pathfind around impassible terrain toward <paramref name="goal"/>,
        /// advance up to the move budget (applying the engine's 6" whole-move cap when the route
        /// crosses difficult ground), and hand the result through the G3 ladder - the returned move
        /// is always one the engine accepts. Falls back to the straight line when no route exists
        /// (the ladder then shortens it), or when the unit flies over terrain anyway.
        /// </summary>
        public static List<ModelMoveEntry> PlanMoveToward(DataBinding<UnitData> unit,
            List<DataBinding<ModelData>> living, ITableState tableState, Position goal,
            float moveBudgetInches, float maxDistanceInches,
            Func<ModelMoveEntry, ModelMoveBudget> budgetFor,
            bool canMoveThroughEnemies, bool ignoresDifficultTerrain, bool ignoresImpassibleTerrain,
            EFormation formation = EFormation.Grid, (float X, float Z)? lineAxis = null,
            Func<TerrainGrid>? sharedGrid = null, PlanningScene? scene = null, bool routeAroundUnits = true)
            => PlanMoveAlongRoute(unit, living, tableState, goal, moveBudgetInches, maxDistanceInches,
                budgetFor, canMoveThroughEnemies, ignoresDifficultTerrain, ignoresImpassibleTerrain,
                formation, lineAxis, sharedGrid, scene, routeAroundUnits).Move;

        /// <summary>
        /// <see cref="PlanMoveToward"/>, additionally handing back the ROUTE it followed (the
        /// start -> goal polyline, detouring around impassible terrain and - #281 - difficult ground
        /// whose clear alternative prices comparably). Callers that grade how much
        /// progress a candidate made need route distance, not straight-line distance: rounding a
        /// large wall closes ~zero straight-line gap and its first leg can point away from the goal
        /// (#264 issue 1). The route is already computed here, so this costs the caller nothing.
        /// </summary>
        public static (List<ModelMoveEntry> Move, List<Position> Route) PlanMoveAlongRoute(
            DataBinding<UnitData> unit,
            List<DataBinding<ModelData>> living, ITableState tableState, Position goal,
            float moveBudgetInches, float maxDistanceInches,
            Func<ModelMoveEntry, ModelMoveBudget> budgetFor,
            bool canMoveThroughEnemies, bool ignoresDifficultTerrain, bool ignoresImpassibleTerrain,
            EFormation formation = EFormation.Grid, (float X, float Z)? lineAxis = null,
            Func<TerrainGrid>? sharedGrid = null, PlanningScene? scene = null, bool routeAroundUnits = true)
        {
            var __probe = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            try
            {
            List<ITerrain> terrain = scene?.Terrain ?? tableState.Terrain.Objects.ToList();
            List<EnemyModelFootprint> enemies = scene?.Enemies ?? LiveEnemyFootprints(tableState, unit.GetValue().PlayerID);
            List<EnemyModelFootprint> friendlies = scene?.Friendlies
                ?? LiveFriendlyFootprints(tableState, unit.GetValue().PlayerID, unit.GetValue().ID);
            (List<Position> path, TerrainGrid? routeGrid, float budget, float baseRadius) = RouteToward(
                living, tableState, terrain, goal, moveBudgetInches, ignoresDifficultTerrain,
                ignoresImpassibleTerrain, sharedGrid);
            List<ModelMoveEntry> Build(List<Position> onPath, TerrainGrid? onGrid, float withBudget) => ValidateWithBackoff(
                arc => BuildPathCandidate(unit, living, onPath, arc, terrain, baseRadius,
                    maxDistanceInches, formation, lineAxis, routeGrid: onGrid),
                withBudget, unit, living, budgetFor, enemies,
                canMoveThroughEnemies, ignoresDifficultTerrain, ignoresImpassibleTerrain, terrain, friendlies,
                // #256 S2: a friendly parked on the arrival spot side-steps the endpoint fan-out
                // instead of halving the arc toward a stall (the Warriors-toward-(7,30) row).
                (arc, lat) => BuildPathCandidate(unit, living, onPath, arc, terrain, baseRadius,
                    maxDistanceInches, formation, lineAxis, lat, onGrid),
                // #256 S4: a formation too wide for the route's corridor falls back to the on-path
                // snake instead of halving to a crawl (the walled Battle Brothers pocket).
                arc => BuildSnakeCandidate(unit, living, onPath, arc, terrain, baseRadius,
                    maxDistanceInches, onGrid));

            List<ModelMoveEntry> move = Build(path, routeGrid, budget);
            if (routeAroundUnits && scene is { RouteAroundUnits: true } && !canMoveThroughEnemies)
            {
                // The route around units is an ALTERNATIVE, kept only when it ends nearer the goal than the
                // terrain-only move did: the padded zones can send it the long way round a crowd.
                List<Position> aroundPath = path;
                TerrainGrid? aroundGrid = routeGrid;
                float aroundBudget = budget;
                IReadOnlyList<GridPathfinder.RouteObstacle>? obstacles = RouteAroundEnemies(ref aroundPath,
                    ref aroundGrid, ref aroundBudget, living, terrain, enemies, goal, moveBudgetInches, baseRadius,
                    ignoresDifficultTerrain, ignoresImpassibleTerrain);
                if (obstacles != null)
                {
                    GridPathfinder.AmbientObstacles = obstacles;
                    try
                    {
                        List<ModelMoveEntry> around = Build(aroundPath, aroundGrid, aroundBudget);
                        (float X, float Z) was = EndCentroid(move), now = EndCentroid(around);
                        if (Dist(new Position(now.X, now.Z), goal) < Dist(new Position(was.X, was.Z), goal) - 0.25f)
                        {
                            move = around;
                            path = aroundPath;
                        }
                    }
                    finally { GridPathfinder.AmbientObstacles = null; }
                }
            }
            return (move, path);
        }
            finally { global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.PlanMove, __probe); }
        }

        /// <summary>
        /// The route <see cref="PlanMoveAlongRoute"/> walks (start -> goal polyline, detouring around
        /// impassible terrain and - #281 - difficult ground whose clear alternative prices comparably),
        /// the grid it was found on (null when the straight lane is clear), the move budget after the
        /// engine's 6" whole-move cap when the route crosses difficult ground, and the clearance radius
        /// the route was planned with.
        /// </summary>
        private static (List<Position> Path, TerrainGrid? Grid, float Budget, float BaseRadius) RouteToward(
            List<DataBinding<ModelData>> living, ITableState tableState, List<ITerrain> terrain,
            Position goal, float moveBudgetInches, bool ignoresDifficultTerrain,
            bool ignoresImpassibleTerrain, Func<TerrainGrid>? sharedGrid)
        {
            var __probe = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            try
            {
            float cx = living.Average(mb => mb.GetValue().Position.x);
            float cz = living.Average(mb => mb.GetValue().Position.z);
            var start = new Position(cx, cz);
            // #361: circumscribed, not inscribed - routing with the inscribed radius plans corridors
            // the swept-base validator rejects, and the ladder then stalls the whole move (see
            // TerrainClearanceRadius).
            float baseRadius = TerrainClearanceRadius(living);

            // Grid construction is the expensive part (thousands of point tests), so: straight-clear
            // paths never touch it, and callers planning MANY candidates in one activation share one
            // build via sharedGrid (the A4-2 hot path - per-candidate builds cost ~0.5s per decision).
            // #281: DIFFICULT ground on the straight lane is also a reason to route, not just
            // impassible - the A* prices it at 2x, so a comparably-priced clear detour wins and the
            // unit stops walking into the 6" whole-move cap. Strider units skip that trigger (their
            // grid marks no difficult cells, so the search could never bend anyway).
            List<Position>? path = null;
            TerrainGrid? routeGrid = null;
            var startPoint = new Float2(start.x, start.z);
            var goalPoint = new Float2(goal.x, goal.z);
            bool straightBlocked = terrain.Any(t => t.TerrainType.HasFlag(ETerrainType.Impassible)
                && t.Shape.DoesPathIntersectZone(startPoint, goalPoint, baseRadius));
            bool straightThroughDifficult = !ignoresDifficultTerrain
                && terrain.Any(t => t.TerrainType.HasFlag(ETerrainType.Difficult)
                    && t.Shape.DoesPathIntersectZone(startPoint, goalPoint, baseRadius));
            if (!ignoresImpassibleTerrain && (straightBlocked || straightThroughDifficult))
            {
                routeGrid = sharedGrid?.Invoke()
                    ?? TerrainGridCache.Get(terrain, baseRadius, ignoresDifficultTerrain);
                path = GridPathfinder.FindPath(routeGrid, terrain, start, goal, baseRadius);
                // #264 issue 3: no route to the goal is not a reason to walk INTO the wall. Head for
                // the reachable point closest to it instead - the straight line below remains only
                // for the case where standing still is genuinely as close as the unit can get.
                path ??= GridPathfinder.FindPathToNearestReachable(routeGrid, terrain, start, goal, baseRadius);
            }
            path ??= new List<Position> { start, goal };

            float budget = moveBudgetInches;
            (_, _, bool crossesDifficult) =
                GridPathfinder.AdvanceAlongPath(path, budget, terrain, baseRadius);
            if (crossesDifficult && !ignoresDifficultTerrain)
                budget = Math.Min(budget, GameWideConstants.DIFFICULT_TERRAIN_MOVE_CAP_INCHES - 0.001f);
            return (path, routeGrid, budget, baseRadius);
        }
            finally { global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.PlanRoute, __probe); }
        }

        /// <summary>Slack kept between the formation's edge and an enemy base along a re-routed path:
        /// covers the 1" grid's quantization so the swept bases validate.</summary>
        public const float UnitRouteMarginInches = 0.5f;
        /// <summary>Cap on the formation half-width used to inflate enemy bases: a wide block is planned
        /// as if this narrow, and the ladder (snake, halving) handles what still clips.</summary>
        public const float UnitRouteMaxFormationRadiusInches = 3.5f;
        /// <summary>Margin for a single-file (sliver) route, whose head is aimed beside enemy bases.</summary>
        public const float SingleFileRouteMarginInches = 0.1f;

        /// <summary>
        /// #191 Phase D (2026-12-24): the terrain route ignores units, so an enemy standing in the lane
        /// failed validation and the ladder halved the move toward nothing (16in to 1in in the traced
        /// case). When an enemy base lies within the formation's sweep of the part of the route this move
        /// would walk, plan the route again with enemy bases as obstacles and use it if one exists.
        /// A clear lane costs one distance test per enemy model and changes nothing.
        /// </summary>
        private static IReadOnlyList<GridPathfinder.RouteObstacle>? RouteAroundEnemies(ref List<Position> path, ref TerrainGrid? routeGrid,
            ref float budget, List<DataBinding<ModelData>> living, List<ITerrain> terrain,
            List<EnemyModelFootprint> enemies, Position goal, float moveBudgetInches, float baseRadius,
            bool ignoresDifficultTerrain, bool ignoresImpassibleTerrain, bool singleFile = false)
        {
            if (enemies.Count == 0 || living.Count == 0 || path.Count < 2) return null;
            Position start = path[0];
            float formationRadius = baseRadius;
            foreach (DataBinding<ModelData> binding in living)
            {
                ModelData model = binding.GetValue();
                float reach = Dist(model.Position, start) + model.BaseShape.CircumscribedRadiusInches;
                if (reach > formationRadius) formationRadius = reach;
            }
            formationRadius = Math.Min(formationRadius, Math.Max(baseRadius, UnitRouteMaxFormationRadiusInches));
            // A sliver walks the route in single file and aims its head right beside enemy bases: only the
            // model's own width has to clear, with a thin margin.
            float clearance = singleFile ? baseRadius + SingleFileRouteMarginInches : formationRadius + UnitRouteMarginInches;

            // Is any enemy base inside the sweep of the walked part of the route?
            bool blocked = false;
            float walked = 0f;
            for (int i = 1; i < path.Count && !blocked && walked < budget; i++)
            {
                Position from = path[i - 1], to = path[i];
                float leg = Dist(from, to);
                if (walked + leg > budget && leg > 1e-4f)
                {
                    float t = (budget - walked) / leg;
                    to = new Position(from.x + (to.x - from.x) * t, from.z + (to.z - from.z) * t);
                }
                foreach (EnemyModelFootprint enemy in enemies)
                {
                    if (enemy.Uncontactable) continue;
                    if (GridPathfinder.PointSegmentDistance(enemy.Center.x, enemy.Center.z, from, to)
                        >= enemy.BaseShape.CircumscribedRadiusInches + clearance) continue;
                    blocked = true;
                    break;
                }
                walked += leg;
            }
            if (!blocked) return null;

            var obstacles = new List<GridPathfinder.RouteObstacle>(enemies.Count);
            foreach (EnemyModelFootprint enemy in enemies)
                if (!enemy.Uncontactable)
                    obstacles.Add(new GridPathfinder.RouteObstacle(enemy.Center.x, enemy.Center.z,
                        enemy.BaseShape.CircumscribedRadiusInches + clearance));
            TerrainGrid grid = routeGrid ?? TerrainGridCache.Get(terrain, baseRadius, ignoresDifficultTerrain);
            List<Position>? around = GridPathfinder.FindPathAroundUnits(grid, terrain, start, goal, baseRadius,
                obstacles, ignoreTerrain: ignoresImpassibleTerrain);
            if (around == null || around.Count < 2) return null;
            global::FDG.Ai.Tactician.Search.SearchTiming.Note("plan: routed around units");

            path = around;
            if (!ignoresImpassibleTerrain) routeGrid = grid;
            budget = moveBudgetInches;
            (_, _, bool crossesDifficult) = GridPathfinder.AdvanceAlongPath(path, budget, terrain, baseRadius);
            if (crossesDifficult && !ignoresDifficultTerrain)
                budget = Math.Min(budget, GameWideConstants.DIFFICULT_TERRAIN_MOVE_CAP_INCHES - 0.001f);
            return obstacles;
        }

        /// <summary>Edge gap between the ranks of a sliver file: the 1" cohesion limit less slack for
        /// the anchor back-off's overshoot and float noise (#191 step 10 P4).</summary>
        public const float SliverRankGapInches = 0.9f;
        /// <summary>The sliver file's anchor back-off resolution: with ranks strung out near the cohesion
        /// limit, the default quarter-spacing step overshoots the 1" rule at every bend.</summary>
        public const float SliverRankBackoffStepInches = 0.08f;

        /// <summary>
        /// #191 step 10 P4 (the M14 Contest macro): the same route as <see cref="PlanMoveAlongRoute"/>,
        /// walked as a SLIVER - an on-path file whose head goes to <paramref name="goal"/> and whose
        /// ranks string back along the route at (nearly) the 1" cohesion gap, so one model ends where
        /// the caller aimed and the unit's mass ends as far behind it as the rules allow (with a short
        /// route the tail extends BEHIND the start). Ladder: the sliver at halving arcs, then
        /// reform-in-place, then hold - no grid fallback, because a grid on the marker is exactly what
        /// M2/M3 already offer.
        /// </summary>
        public static (List<ModelMoveEntry> Move, List<Position> Route) PlanSliverAlongRoute(
            DataBinding<UnitData> unit,
            List<DataBinding<ModelData>> living, ITableState tableState, Position goal,
            float moveBudgetInches, float maxDistanceInches,
            Func<ModelMoveEntry, ModelMoveBudget> budgetFor,
            bool canMoveThroughEnemies, bool ignoresDifficultTerrain, bool ignoresImpassibleTerrain,
            Func<TerrainGrid>? sharedGrid = null, PlanningScene? scene = null)
        {
            List<ITerrain> terrain = scene?.Terrain ?? tableState.Terrain.Objects.ToList();
            List<EnemyModelFootprint> enemies = scene?.Enemies ?? LiveEnemyFootprints(tableState, unit.GetValue().PlayerID);
            List<EnemyModelFootprint> friendlies = scene?.Friendlies
                ?? LiveFriendlyFootprints(tableState, unit.GetValue().PlayerID, unit.GetValue().ID);
            (List<Position> path, TerrainGrid? routeGrid, float budget, float baseRadius) = RouteToward(
                living, tableState, terrain, goal, moveBudgetInches, ignoresDifficultTerrain,
                ignoresImpassibleTerrain, sharedGrid);
            // Rank spacing is center-to-center along the file: the model's own base plus the gap. The
            // file's models share one clearance radius here (TerrainClearanceRadius is the unit's max).
            float rankSpacing = 2f * baseRadius + SliverRankGapInches;
            // The head stops AT the goal, never past it: the rank anchors are arc positions along the
            // route, and an arc beyond the route's end clamps every rank onto the head (the file
            // collapses, fails cohesion, and the ladder halves the head short of the marker).
            List<ModelMoveEntry> Build(List<Position> onPath, TerrainGrid? onGrid, float withBudget) => ValidateWithBackoff(
                arc => BuildSnakeCandidate(unit, living, onPath, arc, terrain, baseRadius,
                    maxDistanceInches, onGrid, rankSpacing, SliverRankBackoffStepInches),
                Math.Min(withBudget, RouteMetrics.Length(onPath)), unit, living, budgetFor, enemies,
                canMoveThroughEnemies, ignoresDifficultTerrain, ignoresImpassibleTerrain, terrain, friendlies);
            float HeadGap(List<ModelMoveEntry> entries)
            {
                float best = float.MaxValue;
                foreach (ModelMoveEntry entry in entries)
                {
                    Position end = entry.Positions.Count > 0 ? entry.Positions[^1] : entry.Model.GetValue().Position;
                    best = Math.Min(best, Dist(end, goal));
                }
                return best;
            }

            List<ModelMoveEntry> move = Build(path, routeGrid, budget);
            if (scene is { RouteAroundUnits: true } && !canMoveThroughEnemies)
            {
                List<Position> aroundPath = path;
                TerrainGrid? aroundGrid = routeGrid;
                float aroundBudget = budget;
                IReadOnlyList<GridPathfinder.RouteObstacle>? obstacles = RouteAroundEnemies(ref aroundPath,
                    ref aroundGrid, ref aroundBudget, living, terrain, enemies, goal, moveBudgetInches, baseRadius,
                    ignoresDifficultTerrain, ignoresImpassibleTerrain, singleFile: true);
                if (obstacles != null)
                {
                    GridPathfinder.AmbientObstacles = obstacles;
                    try
                    {
                        List<ModelMoveEntry> around = Build(aroundPath, aroundGrid, aroundBudget);
                        if (HeadGap(around) < HeadGap(move) - 0.25f)
                        {
                            move = around;
                            path = aroundPath;
                        }
                    }
                    finally { GridPathfinder.AmbientObstacles = null; }
                }
            }
            return (move, path);
        }

        /// <summary>
        /// Local-search cleanup of a pack's model-to-slot pairing (#256): repeatedly swap two
        /// models' slots while that lowers the pair's WORST move (the quantity the per-model
        /// budget caps), with the pair's summed distance as tie-break. The packers' greedy
        /// nearest-model-to-slot assignment is fine near zero translation but REVERSES rank order
        /// once the step exceeds the grid spacing (the front model grabs the rearmost slot), and
        /// any fixed rank-pairing trades that for cross-row leaps when the current and canonical
        /// row counts mismatch - bottleneck-2-opt fixes both (a pure translation relaxes to the
        /// identity pairing). The slot set - and with it cohesion and enemy gaps - is unchanged;
        /// fixed scan order + strict improvement + bounded passes keep it deterministic.
        /// </summary>
        private static List<ModelMoveEntry> ImprovePairing(List<ModelMoveEntry> packed)
        {
            if (packed.Count <= 1) return packed;
            Position[] starts = packed.Select(e => e.Model.GetValue().Position).ToArray();
            Position[] slots = packed.Select(e => e.Positions[^1]).ToArray();
            // #489: PackGrid sizes each cell for the model it placed there, so two slots are only
            // interchangeable between models with the same footprint. Swapping a joined hero's big base
            // into a trooper's cell overlapped its neighbours, every step of the ladder failed with
            // EndedOnOwnUnitModel, and the unit could not move at all.
            (float x, float z)[] extents = packed.Select(e =>
            {
                ModelData m = e.Model.GetValue();
                return BaseShapeGeometry.FootprintHalfExtents(m.BaseShape, m.Facing);
            }).ToArray();

            const float eps = 1e-4f;
            bool improved = true;
            for (int pass = 0; pass < 32 && improved; pass++)
            {
                improved = false;
                for (int i = 0; i < slots.Length; i++)
                {
                    for (int j = i + 1; j < slots.Length; j++)
                    {
                        if (!Legacy && (MathF.Abs(extents[i].x - extents[j].x) > 1e-3f
                            || MathF.Abs(extents[i].z - extents[j].z) > 1e-3f)) continue;
                        float di = Dist(starts[i], slots[i]), dj = Dist(starts[j], slots[j]);
                        float si = Dist(starts[i], slots[j]), sj = Dist(starts[j], slots[i]);
                        float keptMax = Math.Max(di, dj), swappedMax = Math.Max(si, sj);
                        if (swappedMax < keptMax - eps
                            || (swappedMax < keptMax + eps && si + sj + eps < di + dj))
                        {
                            (slots[i], slots[j]) = (slots[j], slots[i]);
                            improved = true;
                        }
                    }
                }
            }

            var entries = new List<ModelMoveEntry>(packed.Count);
            for (int i = 0; i < packed.Count; i++)
                entries.Add(new ModelMoveEntry(packed[i].Model, new List<Position> { slots[i] }));
            return entries;
        }

        private static float Dist(Position a, Position b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }

        /// <summary>
        /// Worst per-model total path length of a candidate (start -> waypoints -> slot), the
        /// quantity ValidateOutOfMoveRange caps - what the #256 correction loops measure against.
        /// </summary>
        private static float MaxModelMove(List<ModelMoveEntry> moves)
        {
            float max = 0f;
            foreach (ModelMoveEntry move in moves)
            {
                Position previous = move.Model.GetValue().Position;
                float total = 0f;
                foreach (Position p in move.Positions)
                {
                    float dx = p.x - previous.x, dz = p.z - previous.z;
                    total += MathF.Sqrt(dx * dx + dz * dz);
                    previous = p;
                }
                if (total > max) max = total;
            }
            return max;
        }

        /// <summary>Zero-length paths for the living models - always move-through-valid.</summary>
        public static List<ModelMoveEntry> HoldExactPositions(List<DataBinding<ModelData>> living)
            => living.Select(mb => new ModelMoveEntry(mb, new List<Position> { mb.GetValue().Position })).ToList();

        /// <summary>
        /// Living enemy model footprints tagged with a per-unit key (so the validator can tell which
        /// models share an enemy unit); Aircraft marked uncontactable (#029); reserve-parked models at
        /// (0,0) excluded by convention. Team-aware (#296), matching the authoritative
        /// <see cref="MovementUtilities.GetEnemyModelFootprints"/> - the old player-based split put a
        /// 2v2 TEAMMATE's models in BOTH lists, so ally bases carried the enemy 1" standoff and
        /// no-move-through on top of their real friendly end-overlap constraint.
        /// </summary>
        /// <summary>
        /// #191 search perf pass 3: what every plan of one enumeration reads from the board - the terrain
        /// list and the enemy and friendly footprints (each with its hull and zone). The board is frozen
        /// while an enumeration runs, so building these once and handing them to every plan changes no
        /// answer; without a scene each plan builds its own, as before.
        /// </summary>
        public sealed class PlanningScene
        {
            public List<ITerrain> Terrain { get; }
            public List<EnemyModelFootprint> Enemies { get; }
            public List<EnemyModelFootprint> Friendlies { get; }

            /// <summary>#191 Phase D: re-route a move around enemy units when one sits in its lane
            /// (<see cref="RouteAroundEnemies"/>). Off = the shipped terrain-only routes.</summary>
            public bool RouteAroundUnits { get; init; }

            public PlanningScene(List<ITerrain> terrain, List<EnemyModelFootprint> enemies,
                List<EnemyModelFootprint> friendlies)
            {
                Terrain = terrain;
                Enemies = enemies;
                Friendlies = friendlies;
            }
        }

        public static List<EnemyModelFootprint> LiveEnemyFootprints(ITableState tableState, PlayerID playerID)
        {
            var __probe = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            try
            {
            ITeam? team = tableState.Teams.Objects.FirstOrDefault(t => t.Players.Contains(playerID));
            IReadOnlyList<PlayerID> allied = team != null ? team.Players : new List<PlayerID> { playerID };

            var footprints = new List<EnemyModelFootprint>();
            int unitKey = 0;
            foreach (var unit in tableState.Units.Objects)
            {
                if (allied.Contains(unit.PlayerID)) continue;
                bool uncontactable = Rules.Dispatch.AircraftRules.IsAircraft(unit);
                bool anyLiving = false;
                foreach (var model in unit.Models)
                {
                    if (model is ModelData md && md.GetIsAlive() && (md.Position.x != 0f || md.Position.z != 0f))
                    {
                        footprints.Add(new EnemyModelFootprint(md.Position, md.BaseRadiusInches, unitKey,
                            uncontactable, md.BaseShape, md.Facing));
                        anyLiving = true;
                    }
                }
                if (anyLiving) unitKey++;
            }
            return footprints;
        }
            finally { global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.PlanFootprints, __probe); }
        }

        /// <summary>
        /// Living friendly model footprints (same team as <paramref name="playerID"/>, EXCLUDING the moving
        /// unit) - the #205 end-overlap obstacles the AI must not stack on. Team-based so it matches the
        /// authoritative <see cref="MovementUtilities.GetFriendlyModelFootprints"/> (in the 1v1 pool that is
        /// just "my other units"); reserve-parked models at (0,0) are excluded by convention, exactly like
        /// <see cref="LiveEnemyFootprints"/>. Reuses EnemyModelFootprint purely as a base-footprint carrier.
        /// </summary>
        public static List<EnemyModelFootprint> LiveFriendlyFootprints(ITableState tableState, PlayerID playerID,
            UnitID excludeUnitId)
        {
            var __probe = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            try
            {
            ITeam? team = tableState.Teams.Objects.FirstOrDefault(t => t.Players.Contains(playerID));
            IReadOnlyList<PlayerID> allied = team != null ? team.Players : new List<PlayerID> { playerID };

            var footprints = new List<EnemyModelFootprint>();
            int unitKey = 0;
            foreach (var unit in tableState.Units.Objects)
            {
                if (!allied.Contains(unit.PlayerID)) continue;
                if (unit.ID.Equals(excludeUnitId)) continue;
                bool anyLiving = false;
                foreach (var model in unit.Models)
                {
                    if (model is ModelData md && md.GetIsAlive() && (md.Position.x != 0f || md.Position.z != 0f))
                    {
                        footprints.Add(new EnemyModelFootprint(md.Position, md.BaseRadiusInches, unitKey,
                            false, md.BaseShape, md.Facing));
                        anyLiving = true;
                    }
                }
                if (anyLiving) unitKey++;
            }
            return footprints;
        }
            finally { global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.PlanFootprints, __probe); }
        }

        /// <summary>
        /// Packs the living models into a thin rank along the axis (<paramref name="axisDx"/>,
        /// <paramref name="axisDz"/>) centred on (<paramref name="centerX"/>, <paramref name="centerZ"/>) -
        /// the M8 barrier shape. Models sit edge-to-edge (0.1" base-to-base, cohesion-safe); when a single
        /// rank would stretch past the 9" all-models coherency limit the line wraps into parallel ranks,
        /// so the result is always cohesion-valid. Nearest-model-to-slot assignment keeps per-model moves
        /// small (the same idea as PackGrid's cell assignment).
        /// </summary>
        public static List<ModelMoveEntry> PackLine(IReadOnlyList<DataBinding<ModelData>> models,
            float centerX, float centerZ, float axisDx, float axisDz)
        {
            if (models.Count == 0) return new List<ModelMoveEntry>();
            float axisLen = MathF.Sqrt(axisDx * axisDx + axisDz * axisDz);
            if (axisLen < 1e-6f) { axisDx = 1f; axisDz = 0f; axisLen = 1f; }
            float ax = axisDx / axisLen, az = axisDz / axisLen;

            const float gap = 0.1f;
            // Uniform spacing from the largest footprint (mirrors GridSpacingXZ's worst-case approach).
            float maxHalf = 0f, maxHalfPerp = 0f;
            foreach (var mb in models)
            {
                var m = mb.GetValue();
                var (hx, hz) = BaseShapeGeometry.FootprintHalfExtents(m.BaseShape, m.Facing);
                maxHalf = MathF.Max(maxHalf, MathF.Max(hx, hz));
                maxHalfPerp = MathF.Max(maxHalfPerp, MathF.Min(hx, hz));
            }
            float spacing = 2f * maxHalf + gap;

            // Cap rank length under the 9" all-models rule (with margin); wrap the excess into
            // parallel ranks stacked along the perpendicular.
            const float maxRankSpanInches = 8.5f;
            int perRank = Math.Max(2, (int)(maxRankSpanInches / spacing) + 1);
            int rankCount = (int)MathF.Ceiling(models.Count / (float)perRank);
            int columns = (int)MathF.Ceiling(models.Count / (float)rankCount);
            float perpSpacing = 2f * maxHalf + gap;

            // Slot positions, rank-major, centred on the requested point.
            var slots = new List<Position>(models.Count);
            for (int i = 0; i < models.Count; i++)
            {
                int rank = i / columns;
                int col = i % columns;
                int inThisRank = Math.Min(columns, models.Count - rank * columns);
                float along = (col - (inThisRank - 1) / 2f) * spacing;
                float across = (rank - (rankCount - 1) / 2f) * perpSpacing;
                slots.Add(new Position(
                    centerX + ax * along - az * across,
                    centerZ + az * along + ax * across));
            }

            // Greedy nearest-model-to-slot assignment.
            var entries = new List<ModelMoveEntry>(models.Count);
            var used = new bool[models.Count];
            foreach (Position slot in slots)
            {
                int best = -1;
                float bestDist = float.MaxValue;
                for (int m = 0; m < models.Count; m++)
                {
                    if (used[m]) continue;
                    var p = models[m].GetValue().Position;
                    float d = (p.x - slot.x) * (p.x - slot.x) + (p.z - slot.z) * (p.z - slot.z);
                    if (d < bestDist) { bestDist = d; best = m; }
                }
                used[best] = true;
                entries.Add(new ModelMoveEntry(models[best], new List<Position> { slot }));
            }

            // #489: the uniform spacing above is sized for the largest base, which leaves the troopers of a
            // mixed-base unit (a joined hero) more than 1" apart - the line failed coherency at every step.
            // Re-space each rank along the axis by the bases actually standing next to each other, keeping
            // the rank centred where it was. A uniform unit is untouched.
            float[] half = entries.Select(e =>
            {
                ModelData m = e.Model.GetValue();
                var (hx, hz) = BaseShapeGeometry.FootprintHalfExtents(m.BaseShape, m.Facing);
                return MathF.Max(hx, hz);
            }).ToArray();
            if (!Legacy && half.Max() - half.Min() > 1e-3f)
            {
                for (int first = 0; first < entries.Count; first += columns)
                {
                    int count = Math.Min(columns, entries.Count - first);
                    var along = new float[count];
                    for (int k = 1; k < count; k++)
                        along[k] = along[k - 1] + half[first + k - 1] + half[first + k] + gap;
                    float across = (first / columns - (rankCount - 1) / 2f) * perpSpacing;
                    for (int k = 0; k < count; k++)
                    {
                        float a = along[k] - along[count - 1] / 2f;
                        entries[first + k] = new ModelMoveEntry(entries[first + k].Model, new List<Position>
                        {
                            new Position(centerX + ax * a - az * across, centerZ + az * a + ax * across),
                        });
                    }
                }
            }
            return entries;
        }

    }
}
