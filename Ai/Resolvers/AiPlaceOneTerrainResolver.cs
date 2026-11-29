using FDG.SaveLoad;
using FDG.Stages;
using FDG.StageResolution;
using FDG.StageResolution.Requests;

namespace FDG.Ai.Resolvers
{
    /// <summary>
    /// Picks a random template from the pool, then the best of a handful of random legal spots for it.
    /// <para>
    /// #467: it used to take the FIRST legal spot of a uniform draw over the whole table (#002's "deliberately
    /// dumb" placer), which put a Long wall 1.2" from a back edge and a Stream inside a deployment zone in
    /// Chris's 2026-11-04 game - pieces nothing moved or shot around all game - and the AI's own Sunken mire
    /// in what became its own zone (#466). The template draw is unchanged (same pool odds, so the mix of
    /// pieces on the table is what it was); only WHERE the piece goes is now chosen, by
    /// <see cref="Score"/> over up to <see cref="ScoredCandidates"/> legal samples.
    /// </para>
    /// <para>
    /// The heuristic is side-agnostic by necessity: deployment zones are rolled AFTER terrain, so the
    /// placer cannot know which long edge will be its own. It favours the band between the two possible
    /// zones, keeps footprints off the table edges, keeps Dangerous pieces out of both zone strips, and
    /// prefers a spot that closes a lane across the middle no earlier piece stands in. It does not place
    /// to suit its own army.
    /// </para>
    /// </summary>
    public class AiPlaceOneTerrainResolver : IStageResolver<PlaceOneTerrainRequest, TerrainPlacementResult>
    {
        private const int MaxAttempts = 200;

        // How many legal samples of the chosen template are scored before the best is taken. Enough that
        // a good spot is all but certain to be among them; few enough that layouts still vary by seed.
        private const int ScoredCandidates = 16;
        // Attempts that sample with the edge margin before the placer gives up on it and takes any legal
        // spot on the table (a crowded table, or a template too big for the margin).
        private const int MarginAttempts = 150;
        // No footprint within this of a long (deployment) edge, no centre within it of a short edge:
        // the strip by an edge is where nothing ever moves or shoots.
        private const float EdgeMarginInches = 3f;
        // The band that plays starts this far in front of a deployment zone.
        private const float MidBandStandoffInches = 3f;

        // Score terms (see Score). Depth is in inches short of the mid band; the rest are sized against it.
        private const float InZonePenalty = 3f;
        private const float DangerousInZonePenalty = 8f;
        private const float OpenLaneBonus = 3f;
        private const float AcrossTheLineBonus = 2f;

        private readonly ITableState _tableState;
        private readonly Random _rng;

        /// <param name="rng">
        /// The player's seeded random stream (#193). Null keeps the historical unseeded behavior; the
        /// distribution of layouts is unchanged either way, only its reproducibility.
        /// </param>
        public AiPlaceOneTerrainResolver(ITableState tableState, Random? rng = null)
        {
            _tableState = tableState;
            _rng = rng ?? new Random();
        }

        public Task<TerrainPlacementResult> Resolve(PlaceOneTerrainRequest request)
        {
            if (request.Pool.Count == 0)
                throw new InvalidOperationException($"{nameof(AiPlaceOneTerrainResolver)} received empty pool.");

            var existing = _tableState.Terrain.Objects.ToList();
            IReadOnlyList<int> candidates = CandidateIndices(request);

            // Try repeatedly: random template, random rotation (45° steps), random center. The first legal
            // sample fixes the template (so the pool odds are exactly the old first-legal-draw's); the
            // remaining attempts re-sample rotation and centre for THAT template, and the best-scoring of
            // up to ScoredCandidates legal samples is placed.
            int? chosenTemplate = null;
            TerrainPlacementResult? best = null;
            float bestScore = float.NegativeInfinity;
            int scored = 0;
            for (int attempt = 0; attempt < MaxAttempts && scored < ScoredCandidates; attempt++)
            {
                int templateIndex = chosenTemplate ?? candidates[_rng.Next(candidates.Count)];
                float rotationDeg = _rng.Next(8) * 45f;
                TerrainPieceEntry template = request.Pool[templateIndex];

                IZone rotated = TerrainTemplateUtilities.Rotate(template.Shape, rotationDeg);
                // The margin holds until a template has gone MarginAttempts without one legal spot inside it.
                bool withMargin = chosenTemplate != null || attempt < MarginAttempts;
                Float2 center = RandomInteriorPoint(rotated, request.TableWidthInches, request.TableHeightInches,
                    withMargin ? EdgeMarginInches : 0f);
                IZone candidate = TerrainTemplateUtilities.TranslateToCenter(rotated, center);

                var validity = TerrainPlacementValidator.Check(
                    candidate, request.TableWidthInches, request.TableHeightInches, existing);
                if (validity != TerrainPlacementValidity.Valid) continue;

                chosenTemplate = templateIndex;
                scored++;
                float score = Score(candidate, template.TerrainType, request.TableWidthInches,
                    request.TableHeightInches, existing);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = new TerrainPlacementResult(templateIndex, center, rotationDeg);
                }
            }
            if (best != null) return Task.FromResult(best);

            // Fell through — likely a very crowded table. Find the smallest template
            // and brute-force a grid search; if even that fails, the engine's
            // re-prompt loop will catch the resulting invalid result.
            return Task.FromResult(GridSearchFallback(request, candidates, existing));
        }

        /// <summary>
        /// #301 points mode: only templates the budget allows, preferring debt-free picks so the dumb
        /// AI never borrows from its next turn (it falls back to debt-eligible picks only if a custom
        /// pool has nothing it can afford outright). One Per mode: the whole pool, in pool order, so
        /// the RNG consumption — and therefore seeded determinism — is unchanged from before #301.
        /// </summary>
        private static IReadOnlyList<int> CandidateIndices(PlaceOneTerrainRequest request)
        {
            var all = Enumerable.Range(0, request.Pool.Count).ToList();
            if (request.PointsBudget is not TerrainPointsBudget budget)
                return all;

            var debtFree = new List<int>();
            var playable = new List<int>();
            foreach (int i in all)
            {
                var verdict = budget.Evaluate(TerrainPointsBudget.CostOf(request.Pool[i]));
                if (!verdict.Playable) continue;
                playable.Add(i);
                if (verdict.DebtIncurred == 0) debtFree.Add(i);
            }

            if (debtFree.Count > 0) return debtFree;
            if (playable.Count > 0) return playable;
            return all;  // Nothing affordable — shouldn't happen (the stage skips such turns); let the re-prompt loop sort it out.
        }

        /// <summary>
        /// How good a legal spot is; higher is better. Side-agnostic (zones are rolled after terrain), so
        /// every term is symmetric between the two long edges:
        /// <list type="bullet">
        /// <item>Depth: inches the centre falls short of the mid band (the table between the two possible
        /// deployment zones, <see cref="MidBandStandoffInches"/> clear of each). 0 anywhere inside it.</item>
        /// <item>A footprint reaching into a zone strip costs <see cref="InZonePenalty"/> more - half the
        /// time that is the placer's own deployment room - and a Dangerous one
        /// <see cref="DangerousInZonePenalty"/> on top (#466: the AI's own mire in its own zone).</item>
        /// <item>Open lane: the share of the footprint's width (along the long edges) that no earlier
        /// piece in the middle of the table already stands in front of, times
        /// <see cref="OpenLaneBonus"/> - a piece that closes a clear run between the zones beats one
        /// stacked behind another.</item>
        /// <item>Across the line: how much of the footprint lies ALONG the long edges rather than toward
        /// them (a wall square to the line of advance stops more than one end-on), up to
        /// <see cref="AcrossTheLineBonus"/> either way.</item>
        /// </list>
        /// </summary>
        internal static float Score(IZone candidate, ETerrainType type, float tableW, float tableH,
            IReadOnlyList<ITerrain> existing)
        {
            (float lx, float hx, float ly, float hy) = candidate.GetAABB();
            float centerY = (ly + hy) * 0.5f;
            float zoneDepth = MathF.Min(GameWideConstants.DEPLOYMENT_DISTANCE_INCHES, tableH * 0.25f);
            float midBandStart = zoneDepth + MidBandStandoffInches;

            float score = 0f;
            float depth = MathF.Min(centerY, tableH - centerY);
            score -= MathF.Max(0f, midBandStart - depth);

            if (ly < zoneDepth || hy > tableH - zoneDepth)
            {
                score -= InZonePenalty;
                if (type.HasFlag(ETerrainType.Dangerous)) score -= DangerousInZonePenalty;
            }

            float width = hx - lx, height = hy - ly;
            if (width > 0.001f)
            {
                // Earlier pieces that reach into the middle of the table, as intervals along the long edge.
                var covered = new List<(float From, float To)>();
                foreach (ITerrain piece in existing)
                {
                    (float plx, float phx, float ply, float phy) = piece.Shape.GetAABB();
                    if (phy <= zoneDepth || ply >= tableH - zoneDepth) continue;
                    if (phx <= lx || plx >= hx) continue;
                    covered.Add((MathF.Max(plx, lx), MathF.Min(phx, hx)));
                }
                covered.Sort((a, b) => a.From.CompareTo(b.From));
                float coveredLength = 0f, cursor = lx;
                foreach ((float from, float to) in covered)
                {
                    float start = MathF.Max(from, cursor);
                    if (to > start) { coveredLength += to - start; cursor = to; }
                }
                score += OpenLaneBonus * (1f - coveredLength / width);
            }

            if (width + height > 0.001f)
                score += AcrossTheLineBonus * (width / (width + height) - 0.5f) * 2f;

            return score;
        }

        /// <summary>
        /// Random table-interior point that keeps the template's footprint inside the table, and - with
        /// an <paramref name="edgeMargin"/> - the footprint that far from the long edges and the centre
        /// that far from the short ones. A template too big for the margin on an axis just fits the
        /// table on that axis.
        /// </summary>
        private Float2 RandomInteriorPoint(IZone template, float tableW, float tableH, float edgeMargin)
        {
            (float halfW, float halfH) = GetHalfExtents(template);
            float minX = MathF.Max(halfW, edgeMargin);
            float maxX = tableW - minX;
            float minY = halfH + edgeMargin;
            float maxY = tableH - minY;
            if (minX >= maxX) { minX = halfW; maxX = tableW - halfW; }
            if (minY >= maxY) { minY = halfH; maxY = tableH - halfH; }

            // Degenerate (template too big for table): just return the table center;
            // the validator will reject it and we'll fall through to GridSearchFallback.
            if (minX >= maxX || minY >= maxY)
                return new Float2(tableW * 0.5f, tableH * 0.5f);

            return new Float2(
                minX + (float)_rng.NextDouble() * (maxX - minX),
                minY + (float)_rng.NextDouble() * (maxY - minY));
        }

        private static (float halfW, float halfH) GetHalfExtents(IZone zone)
        {
            (float lx, float hx, float ly, float hy) = zone.GetAABB();
            return ((hx - lx) * 0.5f, (hy - ly) * 0.5f);
        }

        private TerrainPlacementResult GridSearchFallback(PlaceOneTerrainRequest request,
            IReadOnlyList<int> candidates, List<ITerrain> existing)
        {
            const float StepInches = 2f;

            // Smallest template first — most likely to fit somewhere.
            var templatesBySize = candidates
                .OrderBy(i => FootprintArea(request.Pool[i].Shape))
                .ToList();

            foreach (int idx in templatesBySize)
            {
                IZone template = request.Pool[idx].Shape;
                (float halfW, float halfH) = GetHalfExtents(template);

                // #467: the best-scoring cell this template fits, not the first (which was always the
                // low-x, low-y corner). Still whatever the validator leaves: on a table this crowded the
                // edge strip may be all there is.
                TerrainPlacementResult? best = null;
                float bestScore = float.NegativeInfinity;
                for (float x = halfW; x <= request.TableWidthInches - halfW; x += StepInches)
                {
                    for (float y = halfH; y <= request.TableHeightInches - halfH; y += StepInches)
                    {
                        var center = new Float2(x, y);
                        var candidate = TerrainTemplateUtilities.TranslateToCenter(template, center);
                        var validity = TerrainPlacementValidator.Check(
                            candidate, request.TableWidthInches, request.TableHeightInches, existing);
                        if (validity != TerrainPlacementValidity.Valid) continue;
                        float score = Score(candidate, request.Pool[idx].TerrainType,
                            request.TableWidthInches, request.TableHeightInches, existing);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = new TerrainPlacementResult(idx, center);
                        }
                    }
                }
                if (best != null) return best;
            }

            // Nothing fits — return template 0 at table center; the engine's re-prompt
            // loop will reject it and re-emit, which will land here again. Acceptable
            // failure mode for the v1 dumb AI.
            return new TerrainPlacementResult(
                0, new Float2(request.TableWidthInches * 0.5f, request.TableHeightInches * 0.5f));
        }

        private static float FootprintArea(IZone zone)
        {
            // AABB area — used only to order "smallest first" in the grid fallback,
            // so exact area isn't important.
            (float lx, float hx, float ly, float hy) = zone.GetAABB();
            return (hx - lx) * (hy - ly);
        }
    }
}
