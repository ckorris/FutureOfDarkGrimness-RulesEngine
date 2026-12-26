using FDG.Data;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Utilities;

namespace FDG.Ai.Tactician.Resolvers
{
    /// <summary>
    /// Side choice by looking at the table (#501 facet 1). The roll winner picks in ChooseMapSideStage
    /// AFTER terrain and objectives are placed, so a side can be judged; solo takes the first zone
    /// offered. Each zone is scored in inches-equivalent:
    /// <list type="bullet">
    /// <item>the mean WALKING distance from its forward edge to each objective (the route measure
    /// deployment and movement use, #264) - shorter is better, and each inch through Dangerous or
    /// Difficult ground on the way costs extra;</item>
    /// <item>the share of its ground under Impassible or Dangerous terrain (#466) - room the army
    /// cannot stand on, or stands on at a price;</item>
    /// <item>the share of ground in or just ahead of it that gives cover, weighted by how much of the
    /// army's output is shooting.</item>
    /// </list>
    /// With exactly two zones the enemy gets the other one, so the pick is our score for a zone minus
    /// THEIR score for the one we leave them: a melee army facing a gunline takes the side with the
    /// cover to deny it. The objective and ground terms are the same for either army, so that
    /// subtraction only moves the choice through the army-specific cover term.
    /// <para>
    /// No lane term: a route across the table is the same length from either end, so "open lanes for
    /// a fast army" reduces to the objective routes already measured. A tie keeps the first zone
    /// (solo's answer), so a symmetric table plays exactly as before.
    /// </para>
    /// </summary>
    public class TacticianChooseDeploymentZoneResolver
        : IStageResolver<ChooseDeploymentZoneRequest, DataBinding<RectangularZone>>
    {
        // Objective routes: starts sampled along the zone's forward edge, judged for one model base.
        private const float EdgeSampleStepInches = 3f;
        private const float RouteProbeRadiusInches = 0.5f;
        // A marker no sampled start can walk to still counts, as its straight distance plus this.
        private const float NoRoutePenaltyInches = 24f;
        // Extra inches charged per inch of a route that crosses Dangerous / Difficult ground: the army either
        // pays for it or walks round. Without this a minefield in front of a marker read as open ground (the
        // seed 90005 table of the 2026-12-26 bench, where that sent the bot to the worse side).
        private const float DangerousRouteCostPerInch = 2f;
        private const float DifficultRouteCostPerInch = 0.5f;
        private const float RouteHazardSampleStepInches = 0.5f;

        // Ground sampling grid, and how far ahead of the zone cover is still "reachable in round 1".
        private const float GroundSampleStepInches = 1.5f;
        private const float CoverReachInches = 6f;

        // Inches-equivalent of a zone entirely obstructed / entirely in cover (for an all-shooting army).
        private const float ObstructedGroundWeightInches = 10f;
        private const float CoverWeightInches = 10f;

        // A later zone must beat the incumbent by this much to displace it (float noise is not a reason).
        private const float DecisiveMarginInches = 0.25f;

        private readonly ITableState _tableState;

        public TacticianChooseDeploymentZoneResolver(ITableState tableState)
        {
            _tableState = tableState;
        }

        public Task<DataBinding<RectangularZone>> Resolve(ChooseDeploymentZoneRequest request)
        {
            IReadOnlyList<DataBinding<RectangularZone>> zones = request.AvailableZones;
            if (zones.Count == 0)
                throw new InvalidOperationException("AI received a deployment zone request with no available zones.");
            if (zones.Count == 1) return Task.FromResult(zones[0]);

            List<ITerrain> terrain = _tableState.Terrain.Objects.ToList();
            List<Position> objectives = _tableState.Objectives.Objects.Select(o => o.Position).ToList();
            float ourShooting = ShootingShare(request.TargetPlayerID, allied: true);
            float enemyShooting = ShootingShare(request.TargetPlayerID, allied: false);

            // Two zones and nobody placed yet: the enemy takes whichever we leave.
            bool enemyGetsTheOther = zones.Count == 2 && request.UnavailableZones.Count == 0;

            int best = 0;
            float bestScore = float.NegativeInfinity;
            for (int i = 0; i < zones.Count; i++)
            {
                float score = ZoneScore(zones[i].GetValue(), terrain, objectives, ourShooting);
                if (enemyGetsTheOther)
                    score -= ZoneScore(zones[1 - i].GetValue(), terrain, objectives, enemyShooting);
                if (score > bestScore + (i == 0 ? 0f : DecisiveMarginInches))
                {
                    bestScore = score;
                    best = i;
                }
            }
            return Task.FromResult(zones[best]);
        }

        /// <summary>The inches-equivalent worth of deploying in <paramref name="zone"/> for an army
        /// whose output is <paramref name="shootingShare"/> shooting. Higher is better.</summary>
        public static float ZoneScore(RectangularZone zone, IReadOnlyList<ITerrain> terrain,
            IReadOnlyList<Position> objectives, float shootingShare)
        {
            (float obstructed, float cover) = GroundShares(zone, terrain);
            return -MeanObjectiveRoute(zone, terrain, objectives)
                - ObstructedGroundWeightInches * obstructed
                + CoverWeightInches * shootingShare * cover;
        }

        // The forward edge is the one facing the table's centre line.
        private static bool FacesUp(RectangularZone zone) =>
            (zone.Bottom + zone.Top) / 2f < GameWideConstants.DEFAULT_TABLE_HEIGHT_INCHES / 2f;

        private static float MeanObjectiveRoute(RectangularZone zone, IReadOnlyList<ITerrain> terrain,
            IReadOnlyList<Position> objectives)
        {
            if (objectives.Count == 0) return 0f;

            List<ITerrain> impassible = terrain
                .Where(t => t.TerrainType.HasFlag(ETerrainType.Impassible)).ToList();
            List<ITerrain> hazards = terrain
                .Where(t => !t.TerrainType.HasFlag(ETerrainType.Impassible)
                    && (t.TerrainType.HasFlag(ETerrainType.Dangerous) || t.TerrainType.HasFlag(ETerrainType.Difficult)))
                .ToList();
            float forwardZ = FacesUp(zone) ? zone.Top : zone.Bottom;

            var starts = new List<Position>();
            for (float x = zone.Left + 1f; x <= zone.Right - 1f; x += EdgeSampleStepInches)
            {
                var start = new Position(x, forwardZ);
                if (!InAny(impassible, start)) starts.Add(start);
            }

            TerrainGrid? grid = null;
            float total = 0f;
            foreach (Position objective in objectives)
            {
                float best = float.PositiveInfinity;
                // Nearest starts first: a route never costs less than the straight line, so once the
                // straight line cannot beat the best route found the rest are skipped.
                foreach (Position start in starts.OrderBy(s => Dist(s, objective)))
                {
                    float straight = Dist(start, objective);
                    if (straight >= best) break;
                    if (impassible.Count == 0
                        || GridPathfinder.SegmentClear(impassible, start, objective, RouteProbeRadiusInches))
                    {
                        best = Math.Min(best, straight + HazardCost(hazards, start, objective));
                        continue;
                    }
                    grid ??= TerrainGridCache.Get(impassible, RouteProbeRadiusInches);
                    List<Position>? route = GridPathfinder.FindPath(grid, impassible, start, objective,
                        RouteProbeRadiusInches);
                    if (route == null) continue;
                    float cost = RouteMetrics.Length(route);
                    for (int i = 1; i < route.Count; i++) cost += HazardCost(hazards, route[i - 1], route[i]);
                    best = Math.Min(best, cost);
                }
                if (float.IsPositiveInfinity(best))
                {
                    var edgeCentre = new Position((zone.Left + zone.Right) / 2f, forwardZ);
                    best = Dist(edgeCentre, objective) + NoRoutePenaltyInches;
                }
                total += best;
            }
            return total / objectives.Count;
        }

        // The surcharge for the Dangerous / Difficult ground one leg of a route crosses.
        private static float HazardCost(List<ITerrain> hazards, Position from, Position to)
        {
            if (hazards.Count == 0) return 0f;
            float length = Dist(from, to);
            int steps = Math.Max(1, (int)MathF.Ceiling(length / RouteHazardSampleStepInches));
            float inchesPerStep = length / steps;
            float cost = 0f;
            for (int i = 0; i < steps; i++)
            {
                float t = (i + 0.5f) / steps;
                var point = new Float2(from.x + (to.x - from.x) * t, from.z + (to.z - from.z) * t);
                bool dangerous = false, difficult = false;
                foreach (ITerrain piece in hazards)
                {
                    if (!piece.Shape.IsPointWithinZone(point)) continue;
                    dangerous |= piece.TerrainType.HasFlag(ETerrainType.Dangerous);
                    difficult |= piece.TerrainType.HasFlag(ETerrainType.Difficult);
                }
                if (dangerous) cost += DangerousRouteCostPerInch * inchesPerStep;
                else if (difficult) cost += DifficultRouteCostPerInch * inchesPerStep;
            }
            return cost;
        }

        // Obstructed: the share of the zone's own ground under Impassible or Dangerous terrain.
        // Cover: the share of the zone plus the strip just ahead of it that is cover a unit can
        // actually stand in (not also Impassible or Dangerous).
        private static (float Obstructed, float Cover) GroundShares(RectangularZone zone,
            IReadOnlyList<ITerrain> terrain)
        {
            if (terrain.Count == 0) return (0f, 0f);

            bool up = FacesUp(zone);
            float bottom = up ? zone.Bottom : zone.Bottom - CoverReachInches;
            float top = up ? zone.Top + CoverReachInches : zone.Top;

            int zonePoints = 0, obstructedPoints = 0, reachPoints = 0, coverPoints = 0;
            for (float x = zone.Left + GroundSampleStepInches / 2f; x < zone.Right; x += GroundSampleStepInches)
                for (float z = bottom + GroundSampleStepInches / 2f; z < top; z += GroundSampleStepInches)
                {
                    var point = new Float2(x, z);
                    bool blocked = false, cover = false;
                    foreach (ITerrain piece in terrain)
                    {
                        if (!piece.Shape.IsPointWithinZone(point)) continue;
                        if (piece.TerrainType.HasFlag(ETerrainType.Impassible)
                            || piece.TerrainType.HasFlag(ETerrainType.Dangerous)) blocked = true;
                        if (piece.TerrainType.HasFlag(ETerrainType.Cover)) cover = true;
                    }
                    reachPoints++;
                    if (cover && !blocked) coverPoints++;
                    if (z < zone.Bottom || z > zone.Top) continue;
                    zonePoints++;
                    if (blocked) obstructedPoints++;
                }
            return (zonePoints == 0 ? 0f : (float)obstructedPoints / zonePoints,
                reachPoints == 0 ? 0f : (float)coverPoints / reachPoints);
        }

        // How much of a side's output is shooting (reference-target wounds, the UnitValue measure):
        // 1 for a pure gunline, 0 for a pure melee army, 0.5 when there is nothing to judge by.
        private float ShootingShare(PlayerID us, bool allied)
        {
            float ranged = 0f, melee = 0f;
            foreach (IArmy army in _tableState.Armies.Objects)
            {
                if (TacticalAnalysis.AreAllied(_tableState, us, army.PlayerID) != allied
                    || army is not ArmyData data) continue;
                foreach (DataBinding<UnitData> unit in data.UnitBindings)
                {
                    if (!unit.GetValue().GetIsAlive()) continue;
                    ranged += TacticalAnalysis.RangedOutputWounds(unit.GetValue());
                    melee += TacticalAnalysis.MeleeOutputWounds(unit.GetValue());
                }
            }
            return ranged + melee <= 0f ? 0.5f : ranged / (ranged + melee);
        }

        private static bool InAny(List<ITerrain> pieces, Position point)
        {
            var p = new Float2(point.x, point.z);
            foreach (ITerrain piece in pieces)
                if (piece.Shape.IsPointWithinZone(p)) return true;
            return false;
        }

        private static float Dist(Position a, Position b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }
    }
}
