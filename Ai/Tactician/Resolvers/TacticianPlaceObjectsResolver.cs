using FDG.Ai.Resolvers;
using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.StageResolution.Requests;
using FDG.Stages;
using FDG.Utilities;

namespace FDG.Ai.Tactician.Resolvers
{
    /// <summary>
    /// Objective-aware deployment (#191 A4b): the solo resolver's placement machinery already
    /// guarantees legality (cohesive block, in-zone, terrain/overlap/enemy clearance) and exposes
    /// exactly one strategy knob - the preferred block centre. This subclass re-aims that knob for
    /// DEPLOYMENT requests only: units spread across the objectives (nearest to the zone first)
    /// instead of marching blind lanes, melee units crowd the zone's forward edge, shooters hang
    /// back but stay in reach. Every other PlaceObjectsRequest (disembark, spillout, ambush
    /// arrival, reposition) and every fallback path keeps solo behavior via the base class.
    /// Cover-aware centre choice (deferred from A4b) is #501 facet 2: <see cref="CoverSpotNear"/>.
    /// </summary>
    public class TacticianPlaceObjectsResolver<T> : AiPlaceObjectsResolver<T>
    {
        /// <summary>DeployUnitStage's literal TaskName - the deployment discriminator.</summary>
        public const string DeploymentTaskName = "Place Unit Models";
        /// <summary>PlaceDeferredUnitsStage's literal - Scout placement into the forward-extended
        /// zone works exactly like deployment (#191 A5-2). #426: the request also carries keep-out discs
        /// (over 9" from non-Scout enemies), which the base class's block search honours like any other.</summary>
        public const string ScoutTaskName = Stages.PlaceDeferredUnitsStage.ScoutTaskName;
        /// <summary>StartOfRoundExtraActionStage's literal - Ambush arrival over the whole table.</summary>
        public const string AmbushTaskName = "Ambush Deploy";

        // How far behind the zone's forward edge a unit prefers to stand, by weapon reach.
        private const float LongRangeDepthInches = 6f;
        private const float MidRangeDepthInches = 3f;

        private readonly ITableState _tableState;
        // #376 (Grounded Speed): terrain snapshot for the mobility queries - see TacticianPlanner.
        private IReadOnlyList<ITerrain>? _terrainSnapshot;
        private IReadOnlyList<ITerrain> Terrain =>
            _terrainSnapshot ??= TacticalAnalysis.TerrainOf(_tableState);
        private readonly RuleEvaluator _evaluator;

        // #501: setup facets a bench has switched off (ESetupFacet.Cover / Hide / LaneSpeed / MatchupLane are read here).
        private readonly ESetupFacet _setupOff;

        public TacticianPlaceObjectsResolver(ITableState tableState, RuleEvaluator? evaluator = null,
            ESetupFacet setupOff = ESetupFacet.None)
            : base(tableState)
        {
            _setupOff = setupOff;
            _tableState = tableState;
            _evaluator = evaluator ?? new RuleEvaluator(new ProbabilisticDiceRoller());
        }

        protected override Position PreferredBlockCenter(PlaceObjectsRequest<T> request, ZoneBounds bounds,
            int deployIndex, float maxRadius, float gridWidth, float gridHeight, float spacingX)
        {
            bool deploymentShaped = request.TaskName == DeploymentTaskName
                || request.TaskName == ScoutTaskName;
            if (!deploymentShaped && request.TaskName != AmbushTaskName)
                return base.PreferredBlockCenter(request, bounds, deployIndex, maxRadius,
                    gridWidth, gridHeight, spacingX);

            List<IObjective> objectives = _tableState.Objectives.Objects.ToList();
            if (objectives.Count == 0)
                return base.PreferredBlockCenter(request, bounds, deployIndex, maxRadius,
                    gridWidth, gridHeight, spacingX);

            // Ambush arrival (#191 A5-2, revised A5-8 - Chris: "in real games they'll always pop
            // up right behind a unit that they'll do lots of damage to"): aim at the spot behind
            // the best STRIKE victim when one is worth it (gross damage over the bar, exchange
            // net-positive after retaliation); otherwise at the most winnable objective (not
            // ours, fewest enemies nearby, central as the tie break). The unit cannot score the
            // round it arrives, so a strike costs no scoring tempo. The engine enforces the
            // rule's enemy clearance (the caller spiral-searches off the aim).
            if (request.TaskName == AmbushTaskName)
            {
                Position? strike = BestStrikePosition(request);
                return strike ?? BestAmbushObjective(objectives, request).Position;
            }

            // Spread successive units across the objectives, closest to our zone first, so the army
            // fans out over what decides the game instead of over empty table.
            var zoneCenter = new Position(bounds.CenterX, bounds.CenterZ);
            objectives.Sort((a, b) =>
                DistSq(a.Position, zoneCenter).CompareTo(DistSq(b.Position, zoneCenter)));
            IObjective aim = objectives[deployIndex % objectives.Count];

            // A5-9 (Chris's option 2): matchup-weighted lane choice. Score each objective lane by
            // the VISIBLE enemy units roughly opposite it (favorability of us-vs-them, faded over
            // 18" of lateral offset); when some lane clearly beats the round-robin spread, take
            // it - the Deadly platform drifts opposite their Tough units, the gauss line opposite
            // the horde. With nothing deployed yet (or no clear signal) the spread stands.
            if (deploymentShaped && !_setupOff.HasFlag(ESetupFacet.MatchupLane))
            {
                IObjective? counter = BestMatchupLane(request, objectives, out float edge);
                if (counter != null && edge > MatchupLaneEdgeThreshold) aim = counter;
            }

            // Depth: the forward edge is the one facing the table centre (DefaultDeployFacing.Y is
            // the +-1 Z direction the zone looks toward). Melee crowds the line; shooters step back
            // without leaving reach of the mid-table.
            Float2 facing = PlacementUtilities.DefaultDeployFacing(bounds,
                GameWideConstants.DEFAULT_TABLE_HEIGHT_INCHES);
            float forwardZ = facing.Y >= 0f ? bounds.Top : bounds.Bottom;
            float z = forwardZ - facing.Y * DepthFor(MaxWeaponRange(request));

            // The caller clamps into the zone and spiral-searches for a clear block, so a raw aim
            // (the objective's X, our chosen depth) is safe even when the objective is off-zone.
            Position lane = ClearestRouteLane(new Position(aim.Position.x, z), aim.Position, bounds, request);
            Position spot = CoverSpotNear(lane, aim.Position, request, bounds, maxRadius, gridWidth, gridHeight);
            return HiddenSpotNear(spot, lane, aim.Position, request, bounds, facing, maxRadius, gridWidth, gridHeight);
        }

        // #501 facet 3 (Chris, 2026-12-25: "under proper cover, you control when you come out and shoot.
        // You have four rounds at that point to get the objective. You can afford to be a little safe as a
        // shooter and give your opponent a chance to expose some units"). How far off its lane a shooter
        // goes to deploy out of sight, the search step, the detour to its marker it accepts for it, and
        // the exchange rate: this many inches off the lane cost as much as one enemy gun unit seeing it.
        private const float HideLateralReachInches = 12f;
        private const float HideSampleStepInches = 1.5f;
        private const float HideDetourToleranceInches = 8f;
        private const float HideInchesPerWatcher = 24f;
        // A watched spot in cover is this much less bad than a watched spot in the open.
        private const float WatchedInCoverFactor = 0.5f;
        // A spot must beat the default by this much exposure to move the unit.
        private const float HideMinGain = 0.1f;
        // Enemy guns not yet on the table are stood along their forward edge, this far apart.
        private const float EdgeWatcherStepInches = 6f;

        private readonly record struct Watcher(Position At, float Reach, float Weight);

        /// <summary>
        /// The deployment spot for a shooter that enemy guns cannot see in round 1, or
        /// <paramref name="fallback"/> (the lane / cover spot) when hiding gains nothing (#501 facet 3).
        /// <para>
        /// Watchers are the enemy gun units already on the table (each at its centroid, reaching its
        /// advance plus longest range) and, while the enemy still has guns to deploy, points along
        /// their forward edge that together count as one more. A spot's exposure is the weight of the
        /// watchers in reach with a sight line to the block; cover halves it. The spot with the least
        /// exposure plus distance off the lane wins, provided a model can still walk from it to the
        /// marker without a long detour. Only sight-blocking terrain can change the answer, so a table
        /// without any returns the fallback at once. Units without a 12"+ gun keep the fallback: they
        /// have to cross the table whatever they do.
        /// </para>
        /// </summary>
        private Position HiddenSpotNear(Position fallback, Position lane, Position aim,
            PlaceObjectsRequest<T> request, ZoneBounds bounds, Float2 facing,
            float maxRadius, float gridWidth, float gridHeight)
        {
            if (_setupOff.HasFlag(ESetupFacet.Hide)) return fallback;
            if (MaxWeaponRange(request) < CoverShooterRangeInches) return fallback;
            if (!Terrain.Any(t => t.TerrainType.HasFlag(ETerrainType.Blocking))) return fallback;
            DataBinding<UnitData>? us = OwningUnit(request);
            if (us == null) return fallback;
            List<Watcher> watchers = Watchers(request, us, facing);
            if (watchers.Count == 0) return fallback;

            bool ignoresDangerous = IgnoresDangerousTerrain(request);
            var cover = new List<ITerrain>();
            var hazards = new List<ITerrain>();
            foreach (ITerrain piece in Terrain)
            {
                ETerrainType type = piece.TerrainType;
                if (type.HasFlag(ETerrainType.Impassible)
                    || (!ignoresDangerous && type.HasFlag(ETerrainType.Dangerous))) hazards.Add(piece);
                else if (type.HasFlag(ETerrainType.Cover)) cover.Add(piece);
            }

            float Cost(Position at)
            {
                float exposure = Exposure(at, gridWidth, watchers);
                if (exposure > 0f && FootprintInCover(at.x, at.z, gridWidth, gridHeight, cover, hazards))
                    exposure *= WatchedInCoverFactor;
                return exposure + MathF.Sqrt(DistSq(at, lane)) / HideInchesPerWatcher;
            }

            float fallbackCost = Cost(fallback);
            if (fallbackCost - MathF.Sqrt(DistSq(fallback, lane)) / HideInchesPerWatcher <= 0f)
                return fallback; // nobody sees it as it is

            float xMin = Math.Max(bounds.Left + maxRadius + gridWidth / 2f, lane.x - HideLateralReachInches);
            float xMax = Math.Min(bounds.Right - maxRadius - gridWidth / 2f, lane.x + HideLateralReachInches);
            float zMin = bounds.Bottom + maxRadius + gridHeight / 2f;
            float zMax = bounds.Top - maxRadius - gridHeight / 2f;

            var better = new List<(float Cost, Position At)>();
            for (float x = xMin; x <= xMax; x += HideSampleStepInches)
                for (float z = zMin; z <= zMax; z += HideSampleStepInches)
                {
                    var at = new Position(x, z);
                    if (!FootprintClear(x, z, gridWidth, gridHeight, hazards)) continue;
                    float cost = Cost(at);
                    if (cost < fallbackCost - HideMinGain) better.Add((cost, at));
                }
            // Stable order: cost, then the sweep order the loop produced.
            foreach ((float _, Position at) in better.OrderBy(c => c.Cost))
                if (RouteIsOpen(at, aim, HideDetourToleranceInches)) return at;
            return fallback;
        }

        // Who could shoot a spot in round 1: deployed enemy gun units, and - while they still have guns
        // to place - their forward edge, which is where those guns will stand.
        private List<Watcher> Watchers(PlaceObjectsRequest<T> request, DataBinding<UnitData> us, Float2 facing)
        {
            var watchers = new List<Watcher>();
            float undeployedReach = 0f;
            foreach (DataBinding<UnitData> enemy in DeploymentMatchup.EnemyBindings(_tableState, request.TargetPlayerID))
            {
                UnitData unit = enemy.GetValue();
                float range = TacticalAnalysis.MaxWeaponRange(unit, us.GetValue(), _evaluator);
                if (range <= 0f) continue;
                float reach = range + TacticalAnalysis.AdvanceDistance(unit, _evaluator, Terrain);
                if (unit.GetIsOnBattlefield()) watchers.Add(new Watcher(Centroid(unit), reach, 1f));
                else if (!unit.Tokens.HasToken(Rules.Foundation.TokenType.EmbarkedIn))
                    undeployedReach = Math.Max(undeployedReach, reach);
            }
            if (undeployedReach > 0f)
            {
                float edgeZ = facing.Y >= 0f
                    ? GameWideConstants.DEFAULT_TABLE_HEIGHT_INCHES - GameWideConstants.DEPLOYMENT_DISTANCE_INCHES
                    : GameWideConstants.DEPLOYMENT_DISTANCE_INCHES;
                var edge = new List<Position>();
                for (float x = EdgeWatcherStepInches / 2f; x < GameWideConstants.DEFAULT_TABLE_WIDTH_INCHES;
                     x += EdgeWatcherStepInches)
                    edge.Add(new Position(x, edgeZ));
                foreach (Position at in edge) watchers.Add(new Watcher(at, undeployedReach, 1f / edge.Count));
            }
            return watchers;
        }

        // The weight of the watchers in reach that can see the block (its centre or either end).
        private float Exposure(Position at, float gridWidth, List<Watcher> watchers)
        {
            float exposure = 0f;
            foreach (Watcher watcher in watchers)
            {
                if (DistSq(watcher.At, at) > watcher.Reach * watcher.Reach) continue;
                for (int i = -1; i <= 1; i++)
                {
                    var point = new Position(at.x + i * gridWidth / 2f, at.z);
                    if (!LineOfSightUtilities.HasLineOfSight(watcher.At, point, Terrain)) continue;
                    exposure += watcher.Weight;
                    break;
                }
            }
            return exposure;
        }

        // No part of the block's footprint on Impassible or (for a unit that tests) Dangerous ground.
        private static bool FootprintClear(float cx, float cz, float gridWidth, float gridHeight,
            List<ITerrain> hazards)
        {
            for (int ix = -1; ix <= 1; ix++)
                for (int iz = -1; iz <= 1; iz++)
                {
                    var point = new Float2(cx + ix * gridWidth / 2f, cz + iz * gridHeight / 2f);
                    foreach (ITerrain piece in hazards)
                        if (piece.Shape.IsPointWithinZone(point)) return false;
                }
            return true;
        }

        // #501 facet 2: how far off its lane a deploying unit steps to stand in cover. Sideways for
        // anyone; in depth a shooter may use the whole zone (its guns reach anyway), a unit that has
        // to walk to its fight gives up only this much of the forward edge.
        private const float CoverLateralReachInches = 6f;
        private const float CoverDepthGiveInches = 2f;
        private const float CoverSampleStepInches = 1f;
        // A unit whose best gun reaches this far counts as a shooter for cover purposes (DepthFor's bands).
        private const float CoverShooterRangeInches = 12f;

        /// <summary>
        /// The block centre nearest <paramref name="lane"/> that stands the unit in cover, or the lane
        /// itself when none is in reach (#501 facet 2, the cover-aware centre #191 A4b deferred).
        /// <para>
        /// Cover as a habit (#365), not a plan: a bounded step off the lane, never at the price of the
        /// route - a spot whose walk to the aim is walled off when the lane's is open is refused.
        /// Dangerous cover is never taken (#466, unless the unit ignores it); Difficult cover only by
        /// shooters, since it would cost a walker its first move. "In cover" is the engine's majority
        /// rule approximated over the block's footprint: most of it inside a Cover piece.
        /// </para>
        /// </summary>
        private Position CoverSpotNear(Position lane, Position aim, PlaceObjectsRequest<T> request,
            ZoneBounds bounds, float maxRadius, float gridWidth, float gridHeight)
        {
            if (_setupOff.HasFlag(ESetupFacet.Cover)) return lane;
            bool shooter = MaxWeaponRange(request) >= CoverShooterRangeInches;
            bool ignoresDangerous = IgnoresDangerousTerrain(request);
            var cover = new List<ITerrain>();
            var hazards = new List<ITerrain>();
            foreach (ITerrain piece in _tableState.Terrain.Objects)
            {
                ETerrainType type = piece.TerrainType;
                bool hazard = type.HasFlag(ETerrainType.Impassible)
                    || (!ignoresDangerous && type.HasFlag(ETerrainType.Dangerous));
                if (hazard) hazards.Add(piece);
                else if (type.HasFlag(ETerrainType.Cover)
                    && (shooter || !type.HasFlag(ETerrainType.Difficult))) cover.Add(piece);
            }
            if (cover.Count == 0) return lane;

            // Centres that keep the whole block inside the zone (the caller's own clamp range).
            float xMin = Math.Max(bounds.Left + maxRadius + gridWidth / 2f, lane.x - CoverLateralReachInches);
            float xMax = Math.Min(bounds.Right - maxRadius - gridWidth / 2f, lane.x + CoverLateralReachInches);
            float zMin = bounds.Bottom + maxRadius + gridHeight / 2f;
            float zMax = bounds.Top - maxRadius - gridHeight / 2f;
            if (!shooter)
            {
                zMin = Math.Max(zMin, lane.z - CoverDepthGiveInches);
                zMax = Math.Min(zMax, lane.z + CoverDepthGiveInches);
            }

            Position? best = null;
            float bestDistSq = float.PositiveInfinity;
            for (float x = xMin; x <= xMax; x += CoverSampleStepInches)
                for (float z = zMin; z <= zMax; z += CoverSampleStepInches)
                {
                    float distSq = DistSq(new Position(x, z), lane);
                    if (distSq >= bestDistSq) continue;
                    if (!FootprintInCover(x, z, gridWidth, gridHeight, cover, hazards)) continue;
                    bestDistSq = distSq;
                    best = new Position(x, z);
                }
            if (best == null) return lane;
            if (!RouteIsOpen(best.Value, aim) && RouteIsOpen(lane, aim)) return lane;
            return best.Value;
        }

        // The block's footprint (model centres span gridWidth x gridHeight) sampled on a 5x5 lattice:
        // no point on a hazard, and enough of it inside Cover that the models standing there are a
        // clear majority whatever the block's exact rows turn out to be.
        private const float CoverFootprintShare = 0.7f;
        private static bool FootprintInCover(float cx, float cz, float gridWidth, float gridHeight,
            List<ITerrain> cover, List<ITerrain> hazards)
        {
            const int perAxis = 5;
            int inCover = 0;
            for (int ix = 0; ix < perAxis; ix++)
                for (int iz = 0; iz < perAxis; iz++)
                {
                    var point = new Float2(cx + (ix / (perAxis - 1f) - 0.5f) * gridWidth,
                        cz + (iz / (perAxis - 1f) - 0.5f) * gridHeight);
                    foreach (ITerrain piece in hazards)
                        if (piece.Shape.IsPointWithinZone(point)) return false;
                    foreach (ITerrain piece in cover)
                        if (piece.Shape.IsPointWithinZone(point)) { inCover++; break; }
                }
            return inCover >= CoverFootprintShare * perAxis * perAxis;
        }

        // Whether one model base can walk from the spot to the aim within the lane detour tolerance.
        private bool RouteIsOpen(Position from, Position aim, float tolerance = LaneDetourToleranceInches)
        {
            var terrain = _tableState.Terrain.Objects
                .Where(t => t.TerrainType.HasFlag(ETerrainType.Impassible)).ToList();
            if (terrain.Count == 0) return true;
            List<Position>? route = GridPathfinder.FindPath(
                TerrainGridCache.Get(terrain, LaneProbeRadiusInches), terrain, from, aim, LaneProbeRadiusInches);
            return route != null && RouteMetrics.Length(route) - Dist(from, aim) <= tolerance;
        }

        // #264 issue 8a: how much detour to the aim a lane may carry before it counts as walled off,
        // and the lateral probe pattern used to find a better one (the zone is 48" wide at most, so
        // 8 probes each way at 3" reach every part of it).
        private const float LaneDetourToleranceInches = 4f;
        private const float LaneProbeStepInches = 3f;
        private const int LaneProbeCount = 8;
        // Routes are judged for ONE model base, not the whole block: the question is whether the lane
        // exists at all, and the block's own legality is the caller's spiral search to settle.
        private const float LaneProbeRadiusInches = 0.5f;

        /// <summary>
        /// The deployment lane whose ROUTE to the aim is not walled off, nearest the preferred one.
        /// <para>
        /// #264 issue 8a: deployment aimed at objective lanes but only avoided terrain it would
        /// OVERLAP, so a big unit happily parked in a pocket behind a piece spanning its lane -
        /// self-trapping on turn zero, which is how Chris's Knight Brothers game started. Scoring the
        /// lane by path distance vs straight-line distance is the same measure the movement gradient
        /// uses (#264 issue 1), so deployment and movement now agree about what "toward the marker"
        /// means. Probes only run when there is impassible terrain to trip over.
        /// </para>
        /// </summary>
        private Position ClearestRouteLane(Position preferred, Position aim, ZoneBounds bounds,
            PlaceObjectsRequest<T> request)
        {
            var terrain = _tableState.Terrain.Objects
                .Where(t => t.TerrainType.HasFlag(ETerrainType.Impassible)).ToList();
            if (terrain.Count == 0) return preferred;

            TerrainGrid? grid = null;
            float RouteLength(Position from)
            {
                grid ??= TerrainGridCache.Get(terrain, LaneProbeRadiusInches);
                List<Position>? route = GridPathfinder.FindPath(grid, terrain, from, aim,
                    LaneProbeRadiusInches);
                return route == null ? float.PositiveInfinity : RouteMetrics.Length(route); // null: no lane at all
            }

            bool bySpeed = !_setupOff.HasFlag(ESetupFacet.LaneSpeed);
            float tolerance = bySpeed ? LaneToleranceFor(request) : LaneDetourToleranceInches;
            float preferredRoute = RouteLength(preferred);
            if (preferredRoute - Dist(preferred, aim) <= tolerance) return preferred;

            Position best = preferred;
            float bestRoute = preferredRoute;
            float bestDetour = preferredRoute - Dist(preferred, aim);
            for (int step = 1; step <= LaneProbeCount; step++)
            {
                foreach (float sign in new[] { 1f, -1f })
                {
                    float x = Math.Clamp(preferred.x + sign * step * LaneProbeStepInches,
                        bounds.Left, bounds.Right);
                    var probe = new Position(x, preferred.z);
                    float route = RouteLength(probe);
                    if (bySpeed)
                    {
                        // #501 facet 7: the lane that leaves the shortest walk. The route is measured from
                        // the probe, so the ground a sideways lane adds counts against it; a tie keeps the
                        // lane nearer the preferred one.
                        if (route < bestRoute - LaneRouteTieInches) { bestRoute = route; best = probe; }
                        continue;
                    }
                    // Before facet 7 (a bench switch only): the nearest lane whose detour, measured against
                    // the straight line from the probe itself, is within the fixed tolerance.
                    float detour = route - Dist(probe, aim);
                    if (detour < bestDetour)
                    {
                        bestDetour = detour;
                        best = probe;
                    }
                    if (bestDetour <= LaneDetourToleranceInches) return best;
                }
            }
            return best;
        }

        // #501 facet 7: the standard Advance the fixed 4" tolerance was set for, and how much shorter a
        // probe's walk must be before it replaces a nearer lane.
        private const float StandardAdvanceInches = 6f;
        private const float LaneRouteTieInches = 0.25f;

        /// <summary>
        /// The detour a unit accepts before it looks for another lane, scaled to its own Advance (#501 facet
        /// 7): 4" is two thirds of a standard move, and a Slow unit (4") gives up on its lane at the same
        /// two thirds of ITS move, since the same detour costs it more of a round. A quicker unit keeps the
        /// standard tolerance - it was never the unit that lost a turn behind a wall.
        /// </summary>
        private float LaneToleranceFor(PlaceObjectsRequest<T> request)
        {
            DataBinding<UnitData>? unit = OwningUnit(request);
            if (unit == null) return LaneDetourToleranceInches;
            float advance = TacticalAnalysis.AdvanceDistance(unit.GetValue(), _evaluator, Terrain);
            if (advance <= 0f || advance >= StandardAdvanceInches) return LaneDetourToleranceInches;
            return LaneDetourToleranceInches * advance / StandardAdvanceInches;
        }

        private static float Dist(Position a, Position b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }

        // A lane must beat the default spread by a real margin before it overrides (score units:
        // fractions of a reference-100 unit's value).
        private const float MatchupLaneEdgeThreshold = 0.05f;
        private const float LaneHalfWidthInches = 18f;

        // A5-9: the matchup-best objective lane for the deploying unit, judged against enemies
        // already ON the battlefield. `edge` is best-lane score minus second-best - the override
        // only fires when the choice is clear, so blind early placements keep the spread.
        private IObjective? BestMatchupLane(PlaceObjectsRequest<T> request,
            List<IObjective> objectives, out float edge)
        {
            edge = 0f;
            DataBinding<UnitData>? us = OwningUnit(request);
            if (us == null) return null;

            var visibleEnemies = DeploymentMatchup.EnemyBindings(_tableState, request.TargetPlayerID)
                .Where(e => e.GetValue().GetIsOnBattlefield()).ToList();
            if (visibleEnemies.Count == 0) return null;

            // #501 facet 4: the override may only pick among the lanes our army has covered least, so it
            // decides WHICH thin lane a unit takes and never stacks a lane while another stands empty. (As
            // first built it chose among all lanes, piled units opposite the best matchup, and cost about 4
            // points in the 2026-12-26 bench.)
            List<IObjective> open = LeastCoveredLanes(request, objectives, us);

            IObjective? best = null;
            float bestScore = float.MinValue, second = float.MinValue;
            foreach (IObjective objective in open)
            {
                float score = 0f;
                foreach (DataBinding<UnitData> enemy in visibleEnemies)
                {
                    float lateral = Math.Abs(Centroid(enemy.GetValue()).x - objective.Position.x);
                    float weight = Math.Clamp(1f - lateral / LaneHalfWidthInches, 0f, 1f);
                    if (weight <= 0f) continue;
                    score += weight * DeploymentMatchup.Favorability(_evaluator, us, enemy);
                }
                if (score > bestScore) { second = bestScore; bestScore = score; best = objective; }
                else if (score > second) { second = score; }
            }
            edge = open.Count < 2 ? bestScore : bestScore - second;
            return best;
        }

        // The objective lanes holding the fewest of our units already on the table (a unit counts for the
        // marker nearest it sideways).
        private List<IObjective> LeastCoveredLanes(PlaceObjectsRequest<T> request, List<IObjective> objectives,
            DataBinding<UnitData> deploying)
        {
            ArmyData? army = SpellValuation.ArmyOf(_tableState, request.TargetPlayerID);
            if (army == null || objectives.Count < 2) return objectives;
            var covered = new int[objectives.Count];
            foreach (DataBinding<UnitData> unit in army.UnitBindings)
            {
                if (unit.Reference.Equals(deploying.Reference) || !unit.GetValue().GetIsOnBattlefield()) continue;
                float x = Centroid(unit.GetValue()).x;
                int nearest = 0;
                for (int i = 1; i < objectives.Count; i++)
                    if (Math.Abs(objectives[i].Position.x - x) < Math.Abs(objectives[nearest].Position.x - x))
                        nearest = i;
                covered[nearest]++;
            }
            int fewest = covered.Min();
            return objectives.Where((_, i) => covered[i] == fewest).ToList();
        }

        // A5-8: the strike aim - for each enemy unit, a landing spot just over the rule's enemy
        // clearance on the side AWAY from the rest of their army ("right behind it"), scored by
        // what the arriver does to the victim next activation (best of shooting from the spot and
        // a charge if the victim is in charge-threat reach) minus the usual retaliation price.
        // Null when no victim clears the gross-damage bar with a net-positive exchange.
        private Position? BestStrikePosition(PlaceObjectsRequest<T> request)
        {
            DataBinding<UnitData>? arriver = OwningUnit(request);
            if (arriver == null) return null;

            var enemies = new List<DataBinding<UnitData>>();
            foreach (IArmy army in _tableState.Armies.Objects)
            {
                if (TacticalAnalysis.AreAllied(_tableState, request.TargetPlayerID, army.PlayerID)
                    || army is not ArmyData data) continue; // #296: never ambush-strike a teammate
                foreach (DataBinding<UnitData> unit in data.UnitBindings)
                    if (unit.GetValue().GetIsAlive() && unit.GetValue().GetIsOnBattlefield())
                        enemies.Add(unit);
            }
            if (enemies.Count == 0) return null;

            float clearance = Math.Max(1f, request.MinDistanceFromEnemiesInches) + 0.6f;
            Position? best = null;
            float bestNet = 0f;
            foreach (DataBinding<UnitData> victim in enemies)
            {
                // #197 P22: a Repel Ambushers victim pushes the arrival further out - aim past ITS
                // keep-away, not the generic clearance, or the spot is illegal before the spiral
                // search even starts and the "right behind it" strike drifts wherever the search
                // shoves it.
                float victimClearance = Math.Max(clearance,
                    CapabilityRuleQueries.AmbushRepelDistance(victim.GetValue(), _evaluator) + 0.6f);
                Position spot = SpotBehind(victim, enemies, victimClearance);
                float distance = MathF.Sqrt(DistSq(spot, Centroid(victim.GetValue())));

                float damage = 0f;
                // #480 (OPR 3.6.1 "shoots/charges the closest valid target"): the strike lands right behind the victim,
                // so its next attack is at the closest valid target when no other enemy stands nearer the spot
                // (centroids - a landing spot has no formation yet). Only for an arriver whose rules read it.
                bool victimIsClosest = ClosestTargetEstimate.Reads(arriver.GetValue(), _evaluator)
                    && NearestEnemyTo(spot, enemies) == victim;
                AttackEstimate shot = CombatMath.EstimateShooting(_evaluator, arriver, victim,
                    new AttackContext(distance, AttackerMoved: true, IsClosestTarget: victimIsClosest));
                damage = Math.Max(damage, ValueFraction(shot.ExpectedWounds, victim.GetValue()));
                if (TacticalAnalysis.MeleeThreatReach(arriver.GetValue(), victim.GetValue(), _evaluator,
                        Terrain) >= distance)
                {
                    // #442: the next activation's charge launches from about here (arriver not yet on the table:
                    // the victim's spread and a base off the centroid distance).
                    // #480 review: that charge is a move, so the victim's strike-backs hit the arriver as moved.
                    float origin = Math.Max(0f, distance - TacticalAnalysis.Spread(victim.GetValue()) - 1f);
                    MeleeEstimate melee = CombatMath.EstimateMelee(_evaluator, arriver, victim,
                        chargeOriginInches: origin, chargeIsClosestTarget: victimIsClosest,
                        chargerMoved: CombatMath.ChargerMovedFrom(origin));
                    damage = Math.Max(damage,
                        ValueFraction(melee.AttackerAttack.ExpectedWounds, victim.GetValue())
                        - ValueFraction(melee.DefenderReturn.ExpectedWounds, arriver.GetValue()));
                }
                if (damage < TacticianWeights.AmbushStrikeMinDamageValue) continue;

                float net = damage - TacticianWeights.MoveRetaliation * RetaliationAt(spot, arriver, enemies);
                if (net <= bestNet) continue;
                bestNet = net;
                best = spot;
            }
            return best;
        }

        // #480: the enemy whose centroid is nearest the spot (null for none).
        private static DataBinding<UnitData>? NearestEnemyTo(Position spot, List<DataBinding<UnitData>> enemies)
        {
            DataBinding<UnitData>? nearest = null;
            float best = float.PositiveInfinity;
            foreach (DataBinding<UnitData> enemy in enemies)
            {
                float d = DistSq(spot, Centroid(enemy.GetValue()));
                if (d < best) { best = d; nearest = enemy; }
            }
            return nearest;
        }

        // The landing spot: just past the clearance from the victim, on the side facing away from
        // the mass of the REST of their army (their backfield); away from the table centre when
        // the victim is their only unit.
        private static Position SpotBehind(DataBinding<UnitData> victim,
            List<DataBinding<UnitData>> enemies, float clearance)
        {
            Position victimPos = Centroid(victim.GetValue());
            float massX = 0f, massZ = 0f;
            int others = 0;
            foreach (DataBinding<UnitData> enemy in enemies)
            {
                if (ReferenceEquals(enemy, victim)) continue;
                Position p = Centroid(enemy.GetValue());
                massX += p.x; massZ += p.z; others++;
            }
            Position awayFrom = others > 0
                ? new Position(massX / others, massZ / others)
                : new Position(GameWideConstants.DEFAULT_TABLE_WIDTH_INCHES / 2f,
                    GameWideConstants.DEFAULT_TABLE_HEIGHT_INCHES / 2f);

            float dx = victimPos.x - awayFrom.x, dz = victimPos.z - awayFrom.z;
            float length = MathF.Sqrt(dx * dx + dz * dz);
            if (length < 1e-3f) { dx = 1f; dz = 0f; length = 1f; }
            return new Position(
                Math.Clamp(victimPos.x + dx / length * clearance, 0f, GameWideConstants.DEFAULT_TABLE_WIDTH_INCHES),
                Math.Clamp(victimPos.z + dz / length * clearance, 0f, GameWideConstants.DEFAULT_TABLE_HEIGHT_INCHES));
        }

        // The planner's retaliation term, reshaped for a landing spot: the worst single enemy
        // answer (their shooting with their advance folded in; half the melee margin if the spot
        // is inside their charge-threat reach).
        private float RetaliationAt(Position spot, DataBinding<UnitData> arriver,
            List<DataBinding<UnitData>> enemies)
        {
            float worst = 0f;
            foreach (DataBinding<UnitData> enemy in enemies)
            {
                float distance = MathF.Sqrt(DistSq(spot, Centroid(enemy.GetValue())));
                float reach = Math.Max(1f, distance
                    - TacticalAnalysis.AdvanceDistance(enemy.GetValue(), _evaluator, Terrain));
                // #480: the arriver would be this enemy's closest valid target at the spot unless one of our units on the
                // table is clearly nearer it (ClosestTargetEstimate.IsNearestOfItsSide - pessimistic).
                bool atClosest(float threatReach) => ClosestTargetEstimate.Reads(enemy.GetValue(), _evaluator)
                    && ClosestTargetEstimate.IsNearestOfItsSide(_tableState, enemy.GetValue(), arriver.GetValue(), spot,
                        threatReach);
                AttackEstimate incoming = CombatMath.EstimateShooting(_evaluator, enemy, arriver,
                    new AttackContext(reach, AttackerMoved: true,
                        IsClosestTarget: atClosest(TacticalAnalysis.MaxWeaponRange(enemy.GetValue(), arriver.GetValue(),
                            _evaluator))));
                float value = ValueFraction(incoming.ExpectedWounds, arriver.GetValue());
                if (enemy.GetValue().GetMeleeWeapons().Count > 0
                    && TacticalAnalysis.MayCharge(enemy.GetValue(), _evaluator) // #442 (#425)
                    && TacticalAnalysis.MeleeThreatReach(enemy.GetValue(), arriver.GetValue(), _evaluator,
                        Terrain) >= distance - 1f)
                {
                    value = Math.Max(value, 0.5f * ValueFraction(
                        CombatMath.EstimateMelee(_evaluator, enemy, arriver,
                            chargeOriginInches: Math.Max(0f, distance - TacticalAnalysis.Spread(enemy.GetValue()) - 1f),
                            chargeIsClosestTarget: atClosest(TacticalAnalysis.MeleeThreatReach(enemy.GetValue(),
                                arriver.GetValue(), _evaluator, Terrain)))
                            .AttackerAttack.ExpectedWounds,
                        arriver.GetValue()));
                }
                worst = Math.Max(worst, value);
            }
            return worst;
        }

        // #466: Flying / Aircraft take no Dangerous terrain test, so their deployment need not steer
        // round a piece (the waiver RollActivationDangerousTerrain applies).
        protected override bool IgnoresDangerousTerrain(PlaceObjectsRequest<T> request) =>
            OwningUnit(request) is DataBinding<UnitData> unit
            && MovementRuleQueries.IgnoresAllTerrain(unit.GetValue(), _evaluator);

        private DataBinding<UnitData>? OwningUnit(PlaceObjectsRequest<T> request)
        {
            ArmyData? army = SpellValuation.ArmyOf(_tableState, request.TargetPlayerID);
            if (army == null || request.ModelsToPlace.Count == 0) return null;
            if (request.ModelsToPlace[0] is not DataBinding<ModelData> firstModel) return null;
            foreach (DataBinding<UnitData> unit in army.UnitBindings)
                foreach (DataBinding<ModelData> model in unit.GetValue().ModelBindings)
                    if (model.Reference.Equals(firstModel.Reference))
                        return unit;
            return null;
        }

        private static float ValueFraction(float expectedWounds, UnitData target)
        {
            float remaining = Math.Max(1f, target.RemainingWounds);
            return Math.Min(1f, expectedWounds / remaining) * TacticalAnalysis.UnitValue(target) / 100f;
        }

        private static Position Centroid(UnitData unit)
        {
            float x = 0f, z = 0f;
            int living = 0;
            foreach (IModel model in unit.Models)
            {
                if (!model.GetIsAlive()) continue;
                x += model.Position.x; z += model.Position.z; living++;
            }
            return living == 0 ? new Position(0f, 0f) : new Position(x / living, z / living);
        }

        // Not-ours first, then fewest living enemy models within the contest radius, then nearest
        // the table centre - all deterministic comparisons on live state.
        private IObjective BestAmbushObjective(List<IObjective> objectives, PlaceObjectsRequest<T> request)
        {
            var tableCentre = new Position(GameWideConstants.DEFAULT_TABLE_WIDTH_INCHES / 2f,
                GameWideConstants.DEFAULT_TABLE_HEIGHT_INCHES / 2f);
            IObjective best = objectives[0];
            (int Ours, int Enemies, float CentreDistSq) bestKey = (int.MaxValue, int.MaxValue, float.MaxValue);
            foreach (IObjective objective in objectives)
            {
                (int, int, float) key = (
                    objective.OwnerID.HasValue && objective.OwnerID.Value == request.TargetPlayerID ? 1 : 0,
                    EnemiesNear(objective.Position, request.TargetPlayerID),
                    DistSq(objective.Position, tableCentre));
                if (key.CompareTo(bestKey) < 0)
                {
                    bestKey = key;
                    best = objective;
                }
            }
            return best;
        }

        private int EnemiesNear(Position point, PlayerID us)
        {
            const float contestRadiusInches = 9f;
            int count = 0;
            foreach (IUnit unit in _tableState.Units.Objects)
            {
                if (ITeamExtensions.AreAllied(_tableState.Teams.Objects, us, unit.PlayerID)
                    || !unit.GetIsOnBattlefield()) continue;
                foreach (IModel model in unit.Models)
                {
                    if (!model.GetIsAlive()) continue;
                    if (DistSq(model.Position, point) <= contestRadiusInches * contestRadiusInches)
                        count++;
                }
            }
            return count;
        }

        private static float DepthFor(float maxWeaponRange) => maxWeaponRange switch
        {
            >= 18f => LongRangeDepthInches,
            >= 12f => MidRangeDepthInches,
            _ => 0f,
        };

        private static float MaxWeaponRange(PlaceObjectsRequest<T> request)
        {
            float max = 0f;
            foreach (DataBinding<T> binding in request.ModelsToPlace)
            {
                if (binding.GetValue() is not ModelData model) continue;
                foreach (Weapon weapon in model.Weapons)
                    if (weapon.RangeInches > max) max = weapon.RangeInches;
            }
            return max;
        }

        private static float DistSq(Position a, Position b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return dx * dx + dz * dz;
        }
    }
}
