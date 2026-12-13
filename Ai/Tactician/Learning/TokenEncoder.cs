using FDG.Ai.Tactician.Search;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Simulation;
using FDG.Stages;

namespace FDG.Ai.Tactician.Learning
{
    /// <summary>
    /// The Phase D per-unit encoding (#191, docs/ai-agent-plan.md sec 11.2-11.3, schema v4): the board
    /// as a SET of tokens instead of <see cref="PositionEncoder"/>'s side totals - one row per living
    /// unit of every player (on the table, embarked or in reserve), one per objective, one per terrain
    /// piece - plus the features of each macro-action candidate the search weighed, so a policy net
    /// can be trained on what the search preferred.
    /// <para>
    /// <b>Stats, never identity.</b> No army id, unit name or roster index is a feature: a net that
    /// reads these rows must be able to read an army it never trained on.
    /// </para>
    /// <para>
    /// <b>Special rules are encoded by what they DO</b> (Chris, 2026-12-12: the first cut's 36 name
    /// buckets shared each slot between 3-18 unrelated rules). A rule is data - hooks, conditions and
    /// <see cref="Effect"/>s from a fixed vocabulary - so each unit carries a multi-hot over effect
    /// TYPES for its own rules (held ones included: aura and spell grants) and a second one for its
    /// weapons' rules, which a rule the net never saw still lights up correctly. The name buckets stay,
    /// wider, to tell apart rules of the same effect type. Not captured: magnitudes and conditions.
    /// </para>
    /// <para>
    /// Board coordinates are table fractions in the table's own frame (x / 72, z / 48). The encoder
    /// does not turn the board to face the acting player; training mirrors rows on both axes instead,
    /// which needs no knowledge of who deployed where. Relation (self / ally / enemy) is always from
    /// the acting player's side.
    /// </para>
    /// Pure function of the table state: never rolls, never mutates (the PositionEncoder contract).
    /// </summary>
    public static class TokenEncoder
    {
        public const int SchemaVersion = 4;

        public const int UnitRuleBuckets = 64;
        public const int WeaponRuleBuckets = 32;
        public const int UnitBaseWidth = 40;
        public const int UnitEffectOffset = UnitBaseWidth;                                   // 40
        public const int WeaponEffectOffset = UnitEffectOffset + RuleEffectVocabulary.Slots; // 136
        public const int UnitRuleBucketOffset = WeaponEffectOffset + RuleEffectVocabulary.Slots; // 232
        public const int WeaponRuleBucketOffset = UnitRuleBucketOffset + UnitRuleBuckets;    // 296
        public const int UnitWidth = WeaponRuleBucketOffset + WeaponRuleBuckets;             // 328
        public const int ObjectiveWidth = 8;
        public const int TerrainWidth = 10;

        // Candidate: 16 intent (15 macro intents + "no macro"), 6 action, 4 feasibility (3 + none),
        // 4 band (3 + none), projected centroid x/z, has-centroid, displacement.
        public const int IntentSlots = 16;
        public const int ActionSlots = 6;
        public const int CandidateWidth = IntentSlots + ActionSlots + 4 + 4 + 4; // 34

        private const float TableWidth = GameWideConstants.DEFAULT_TABLE_WIDTH_INCHES;
        private const float TableHeight = GameWideConstants.DEFAULT_TABLE_HEIGHT_INCHES;
        private static readonly float TableDiagonal = MathF.Sqrt(TableWidth * TableWidth + TableHeight * TableHeight);

        /// <summary>The unit rows plus the unit each row describes, in row order.</summary>
        public sealed record UnitTokens(IReadOnlyList<float[]> Rows, IReadOnlyList<UnitID> Ids)
        {
            /// <summary>Row index of a unit, or -1 (dead, or not in this table).</summary>
            public int IndexOf(UnitID id)
            {
                for (int i = 0; i < Ids.Count; i++)
                    if (Ids[i].Equals(id)) return i;
                return -1;
            }
        }

        /// <summary>One candidate's features and the token rows it points at (-1 = none).</summary>
        public sealed record CandidateTokens(float[] Features, int TargetEnemy, int TargetObjective, int TargetAlly);

        /// <summary>
        /// One row per LIVING unit of every player, in army then roster order (deterministic for a
        /// fixed state). Units off the table (reserve, embarked) are included with their flags set
        /// and a centred position.
        /// </summary>
        /// <param name="grantedRules">Resolves the names on a unit's RuleGrant tokens (aura and spell
        /// grants) to definitions so their effects are encoded too; null = their names are still
        /// bucketed but their effects are not. Separate from <paramref name="evaluator"/> on purpose:
        /// the exporter's evaluator is bare, and giving IT a resolver would move the v3 rows.</param>
        public static UnitTokens EncodeUnits(ITableState tableState, RuleEvaluator evaluator, PlayerID actingPlayer,
            IRuleResolver? grantedRules = null)
        {
            IReadOnlyList<ITerrain> terrain = TacticalAnalysis.TerrainOf(tableState);
            List<IObjective> objectives = tableState.Objectives.Objects.ToList();

            var all = new List<(IUnit Unit, PlayerID Owner, int Relation)>();
            foreach (IArmy army in tableState.Armies.Objects)
            {
                if (army is not ArmyData data) continue;
                int relation = army.PlayerID.Equals(actingPlayer) ? 0
                    : TacticalAnalysis.AreAllied(tableState, actingPlayer, army.PlayerID) ? 1 : 2;
                foreach (DataBinding<UnitData> binding in data.UnitBindings)
                {
                    UnitData unit = binding.GetValue();
                    if (unit.GetIsAlive()) all.Add((unit, army.PlayerID, relation));
                }
            }

            // Side totals are per SIDE (friends = self + allies), so a share means the same in 1v1 and 2v2.
            float[] sideWounds = new float[2], sideValue = new float[2];
            float gameValue = 0f, rangedTotal = 0f, meleeTotal = 0f;
            var values = new float[all.Count];
            var ranged = new float[all.Count];
            var melee = new float[all.Count];
            for (int i = 0; i < all.Count; i++)
            {
                IUnit unit = all[i].Unit;
                int side = all[i].Relation == 2 ? 1 : 0;
                values[i] = TacticalAnalysis.UnitValue(unit);
                ranged[i] = TacticalAnalysis.RangedOutputWounds(unit);
                melee[i] = TacticalAnalysis.MeleeOutputWounds(unit);
                sideWounds[side] += unit.RemainingWounds;
                sideValue[side] += values[i];
                gameValue += values[i];
                rangedTotal += ranged[i];
                meleeTotal += melee[i];
            }

            var onTable = new bool[all.Count];
            var centroids = new Position[all.Count];
            for (int i = 0; i < all.Count; i++)
            {
                onTable[i] = all[i].Unit.GetIsOnBattlefield();
                centroids[i] = onTable[i] ? Centroid(all[i].Unit) : new Position(TableWidth / 2f, TableHeight / 2f);
            }

            var rows = new List<float[]>(all.Count);
            var ids = new List<UnitID>(all.Count);
            for (int i = 0; i < all.Count; i++)
            {
                IUnit unit = all[i].Unit;
                int relation = all[i].Relation;
                int side = relation == 2 ? 1 : 0;
                Position at = centroids[i];
                var row = new float[UnitWidth];

                row[relation] = 1f; // 0 self, 1 ally, 2 enemy
                row[3] = Math.Clamp(at.x / TableWidth, 0f, 1f);
                row[4] = Math.Clamp(at.z / TableHeight, 0f, 1f);
                row[5] = onTable[i] ? 1f : 0f;
                row[6] = ReserveRules.IsInReserve(unit) ? 1f : 0f;
                row[7] = TransportUtilities.IsEmbarked(unit) ? 1f : 0f;
                row[8] = Has(unit, TokenType.ActivatedThisRound);
                row[9] = Has(unit, TokenType.Shaken);
                row[10] = Has(unit, TokenType.Fatigued);
                row[11] = Has(unit, TokenType.MovedThisRound);
                row[12] = Has(unit, TokenType.WasInMeleeThisRound);

                int alive = 0, total = 0, bestAp = 0;
                float maxRange = 0f;
                foreach (IModel model in unit.Models)
                {
                    total++;
                    if (!model.GetIsAlive()) continue;
                    alive++;
                    foreach (Weapon weapon in model.Weapons)
                    {
                        if (weapon.RangeInches > maxRange) maxRange = weapon.RangeInches;
                        if (weapon.ArmorPenetration > bestAp) bestAp = weapon.ArmorPenetration;
                    }
                }
                row[13] = Frac(alive, total);
                row[14] = Frac(unit.RemainingWounds, unit.MaxWounds);
                row[15] = Frac(unit.RemainingWounds, sideWounds[side]);
                row[16] = Frac(values[i], sideValue[side]);
                row[17] = Frac(values[i], gameValue);
                row[18] = (7 - DiceUtilities.ClampSuccessRollNeeded(unit.Quality)) / 6f; // chance to hit
                row[19] = (7 - DiceUtilities.ClampSuccessRollNeeded(unit.Defense)) / 6f; // chance to save at AP 0
                row[20] = total == 0 ? 0f : Math.Clamp(unit.MaxWounds / total / 12f, 0f, 1f); // wounds per model

                float advance = TacticalAnalysis.AdvanceDistance(unit, evaluator, terrain);
                bool fights = ChargeContactRules.CanFightInMelee(unit);
                row[21] = Math.Clamp(advance / TableWidth, 0f, 1f);
                row[22] = fights
                    ? Math.Clamp(TacticalAnalysis.ChargeBudget(unit, evaluator, terrain) / TableWidth, 0f, 1f)
                    : 0f;
                row[23] = Math.Clamp(maxRange / TableWidth, 0f, 1f);
                row[24] = Frac(ranged[i], rangedTotal);
                row[25] = Frac(melee[i], meleeTotal);
                row[26] = Math.Clamp(bestAp / 4f, 0f, 1f);
                row[27] = TacticalAnalysis.CanSeizeObjectives(unit) ? 1f : 0f;

                if (onTable[i])
                {
                    float nearestObjective = float.MaxValue;
                    foreach (IObjective objective in objectives)
                        nearestObjective = Math.Min(nearestObjective,
                            TacticalAnalysis.MinBaseEdgeDistanceToPoint(unit, objective.Position));
                    row[28] = nearestObjective == float.MaxValue ? 1f
                        : Math.Clamp(nearestObjective / TableDiagonal, 0f, 1f);

                    float reach = PositionEncoder.CheapThreatReach(unit, evaluator, terrain);
                    float nearestEnemy = float.MaxValue;
                    int opposing = 0, covered = 0;
                    for (int j = 0; j < all.Count; j++)
                    {
                        bool opposes = (all[j].Relation == 2) != (relation == 2);
                        if (!opposes || !onTable[j]) continue;
                        opposing++;
                        nearestEnemy = Math.Min(nearestEnemy, Distance(at, centroids[j]));
                        if (reach >= TacticalAnalysis.MinBaseEdgeDistanceToPoint(all[j].Unit, at)) covered++;
                    }
                    row[29] = nearestEnemy == float.MaxValue ? 1f : Math.Clamp(nearestEnemy / TableDiagonal, 0f, 1f);
                    row[30] = Frac(covered, opposing);

                    var point = new Float2(at.x, at.z);
                    foreach (ITerrain piece in terrain)
                    {
                        if (!piece.IsPointWithinZone(point)) continue;
                        if (piece.TerrainType.HasFlag(ETerrainType.Cover)) row[36] = 1f;
                        if (piece.TerrainType.HasFlag(ETerrainType.Dangerous)) row[37] = 1f;
                        if (piece.TerrainType.HasFlag(ETerrainType.Difficult)) row[38] = 1f;
                    }
                }
                else
                {
                    row[28] = 1f;
                    row[29] = 1f;
                }

                row[31] = unit.RuleDefinitions.Any(r =>
                    r.RequestedName.Contains("Caster", StringComparison.OrdinalIgnoreCase)) ? 1f : 0f;
                row[32] = TransportUtilities.IsTransport(unit, evaluator) ? 1f : 0f;
                row[33] = unit.JoinedHeroModelId.HasValue ? 1f : 0f;
                row[34] = unit.GetIsAtHalfStrength() ? 1f : 0f;
                row[35] = fights ? 1f : 0f;
                // The one absolute in the row (G13 exception, like v1's points_norm): how many bodies.
                // Seizing, contesting and melee mass all turn on a count, and no share recovers it.
                row[39] = Math.Clamp(alive / 20f, 0f, 1f);

                foreach (ResolvedRule rule in unit.RuleDefinitions)
                {
                    row[UnitRuleBucketOffset + Bucket(rule.RequestedName, UnitRuleBuckets)] = 1f;
                    RuleEffectVocabulary.Mark(rule.Definition, row, UnitEffectOffset);
                }
                // Rules the unit HOLDS right now (aura and spell grants) ride RuleGrant tokens, not
                // RuleDefinitions - the same read RuleEvaluator.CollectGrantedRules does.
                if (unit.Tokens.HasToken(TokenType.RuleGrant))
                {
                    foreach (Rules.Tokens.Token token in unit.Tokens.GetAllTokens(TokenType.RuleGrant))
                    {
                        if (token.Payload is not Rules.Tokens.TokenPayload.RuleGrant grant) continue;
                        row[UnitRuleBucketOffset + Bucket(grant.RuleName, UnitRuleBuckets)] = 1f;
                        if (grantedRules != null && grantedRules.TryResolve(grant.RuleName, out ResolvedRule held))
                            RuleEffectVocabulary.Mark(held.Definition, row, UnitEffectOffset);
                    }
                }
                foreach (IModel model in unit.Models)
                {
                    if (!model.GetIsAlive()) continue;
                    foreach (Weapon weapon in model.Weapons)
                    {
                        foreach (ResolvedRule rule in weapon.RuleDefinitions)
                        {
                            row[WeaponRuleBucketOffset + Bucket(rule.RequestedName, WeaponRuleBuckets)] = 1f;
                            RuleEffectVocabulary.Mark(rule.Definition, row, WeaponEffectOffset);
                        }
                    }
                }

                rows.Add(row);
                ids.Add(unit.ID);
            }

            return new UnitTokens(rows, ids);
        }

        /// <summary>
        /// One row per objective in table order: position, owner relative to the acting player
        /// (self / ally / enemy / nobody), and whether each side has a seizing unit in range.
        /// </summary>
        public static List<float[]> EncodeObjectives(ITableState tableState, PlayerID actingPlayer)
        {
            var rows = new List<float[]>();
            foreach (IObjective objective in tableState.Objectives.Objects)
            {
                var row = new float[ObjectiveWidth];
                row[0] = Math.Clamp(objective.Position.x / TableWidth, 0f, 1f);
                row[1] = Math.Clamp(objective.Position.z / TableHeight, 0f, 1f);
                if (objective.OwnerID is { } owner)
                {
                    if (owner.Equals(actingPlayer)) row[2] = 1f;
                    else if (TacticalAnalysis.AreAllied(tableState, actingPlayer, owner)) row[3] = 1f;
                    else row[4] = 1f;
                }
                else
                {
                    row[5] = 1f;
                }
                foreach (PlayerID near in TacticalAnalysis.PlayersNearObjective(tableState, objective.Position))
                {
                    bool friendly = near.Equals(actingPlayer) || TacticalAnalysis.AreAllied(tableState, actingPlayer, near);
                    row[friendly ? 6 : 7] = 1f;
                }
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>
        /// One row per terrain piece in table order: bounding box (centre and half extents, table
        /// fractions) and the six type flags. Terrain does not change during a game, so the exporter
        /// writes this once per game. A piece with no cheap bounds is measured on a 1" grid.
        /// </summary>
        public static List<float[]> EncodeTerrain(ITableState tableState)
        {
            var rows = new List<float[]>();
            foreach (ITerrain piece in TacticalAnalysis.TerrainOf(tableState))
            {
                if (!TryBounds(piece, out float left, out float right, out float bottom, out float top)) continue;
                var row = new float[TerrainWidth];
                row[0] = Math.Clamp((left + right) / 2f / TableWidth, 0f, 1f);
                row[1] = Math.Clamp((bottom + top) / 2f / TableHeight, 0f, 1f);
                row[2] = Math.Clamp((right - left) / 2f / TableWidth, 0f, 1f);
                row[3] = Math.Clamp((top - bottom) / 2f / TableHeight, 0f, 1f);
                row[4] = piece.TerrainType.HasFlag(ETerrainType.Cover) ? 1f : 0f;
                row[5] = piece.TerrainType.HasFlag(ETerrainType.Impassible) ? 1f : 0f;
                row[6] = piece.TerrainType.HasFlag(ETerrainType.Difficult) ? 1f : 0f;
                row[7] = piece.TerrainType.HasFlag(ETerrainType.Dangerous) ? 1f : 0f;
                row[8] = piece.TerrainType.HasFlag(ETerrainType.Blocking) ? 1f : 0f;
                row[9] = piece.TerrainType.HasFlag(ETerrainType.Elevated) ? 1f : 0f;
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>
        /// One search candidate (a root edge's prescription) as features, with its targets resolved
        /// to token rows. Reads only values off the macro (ids, positions), so a macro built against
        /// the SEARCH's copy of the store is fine here - nothing is rebound into the live game.
        /// </summary>
        /// <param name="actingUnitToken">Row of the unit this candidate activates, or -1.</param>
        public static CandidateTokens EncodeCandidate(SimulationService.Prescription prescription,
            UnitTokens units, IReadOnlyList<float[]> objectiveRows, int actingUnitToken)
        {
            var row = new float[CandidateWidth];
            MacroAction? macro = prescription.Macro;

            row[macro == null ? IntentSlots - 1 : Math.Min((int)macro.Intent, IntentSlots - 2)] = 1f;
            row[IntentSlots + ActionSlot(prescription.Action, macro)] = 1f;

            int feasibility = IntentSlots + ActionSlots;
            row[feasibility + (macro == null ? 3 : (int)macro.Feasibility)] = 1f;
            int band = feasibility + 4;
            row[band + (macro?.Band is { } b ? (int)b : 3)] = 1f;

            int geometry = band + 4;
            int targetEnemy = -1, targetObjective = -1, targetAlly = -1;
            if (macro != null)
            {
                float x = Math.Clamp(macro.ProjectedCentroid.x / TableWidth, 0f, 1f);
                float z = Math.Clamp(macro.ProjectedCentroid.z / TableHeight, 0f, 1f);
                row[geometry] = x;
                row[geometry + 1] = z;
                row[geometry + 2] = 1f;
                if (actingUnitToken >= 0)
                {
                    float dx = (x - units.Rows[actingUnitToken][3]) * TableWidth;
                    float dz = (z - units.Rows[actingUnitToken][4]) * TableHeight;
                    row[geometry + 3] = Math.Clamp(MathF.Sqrt(dx * dx + dz * dz) / TableDiagonal, 0f, 1f);
                }

                if (macro.TargetEnemy != null) targetEnemy = units.IndexOf(macro.TargetEnemy.ID);
                if (macro.TargetAlly != null) targetAlly = units.IndexOf(macro.TargetAlly.ID);
                if (macro.TargetObjective != null)
                    targetObjective = NearestObjectiveRow(macro.TargetObjective.Position, objectiveRows);
            }

            return new CandidateTokens(row, targetEnemy, targetObjective, targetAlly);
        }

        // Hold / Advance / Rush / Charge come from the macro's own action type when there is one (the
        // Choose Action string is a display name); the two macro-less edges are Cast and Disembark.
        private static int ActionSlot(string? action, MacroAction? macro)
        {
            if (macro != null)
            {
                switch (macro.ActionType)
                {
                    case EActionType.Hold: return 0;
                    case EActionType.Advance: return 1;
                    case EActionType.Rush: return 2;
                    case EActionType.Charge: return 3;
                }
            }
            if (action == ChooseActionStage.CAST_CHOICE_NAME) return 4;
            return 5; // Disembark and any other rule-offered action
        }

        private static int NearestObjectiveRow(Position position, IReadOnlyList<float[]> objectiveRows)
        {
            float x = position.x / TableWidth, z = position.z / TableHeight;
            int best = -1;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < objectiveRows.Count; i++)
            {
                float dx = objectiveRows[i][0] - x, dz = objectiveRows[i][1] - z;
                float distance = dx * dx + dz * dz;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = i;
                }
            }
            return best;
        }

        /// <summary>
        /// Stable bucket for a rule name: FNV-1a over the lower-cased name with any "(...)" argument
        /// stripped, so "Tough(3)" and "Tough(6)" share a bucket and the value does not depend on the
        /// process (string.GetHashCode is randomized per run and must never be used here).
        /// </summary>
        public static int Bucket(string ruleName, int buckets)
        {
            int cut = ruleName.IndexOf('(');
            ReadOnlySpan<char> name = (cut < 0 ? ruleName : ruleName[..cut]).AsSpan().Trim();
            uint hash = 2166136261;
            foreach (char c in name)
            {
                hash ^= char.ToLowerInvariant(c);
                hash *= 16777619;
            }
            return (int)(hash % (uint)buckets);
        }

        private static bool TryBounds(ITerrain piece, out float left, out float right, out float bottom, out float top)
        {
            if (piece.Shape is IBoundedZone bounded)
            {
                ZoneBounds b = bounded.Bounds;
                (left, right, bottom, top) = (b.Left, b.Right, b.Bottom, b.Top);
                return true;
            }

            left = bottom = float.MaxValue;
            right = top = float.MinValue;
            for (float x = 0.5f; x < TableWidth; x += 1f)
            {
                for (float z = 0.5f; z < TableHeight; z += 1f)
                {
                    if (!piece.IsPointWithinZone(new Float2(x, z))) continue;
                    left = Math.Min(left, x - 0.5f);
                    right = Math.Max(right, x + 0.5f);
                    bottom = Math.Min(bottom, z - 0.5f);
                    top = Math.Max(top, z + 0.5f);
                }
            }
            return right > left;
        }

        private static float Has(IUnit unit, TokenType token) => unit.Tokens.HasToken(token) ? 1f : 0f;

        private static Position Centroid(IUnit unit)
        {
            float x = 0f, z = 0f;
            int count = 0;
            foreach (IModel model in unit.Models)
            {
                if (!model.GetIsAlive()) continue;
                x += model.Position.x;
                z += model.Position.z;
                count++;
            }
            return count == 0 ? new Position(TableWidth / 2f, TableHeight / 2f) : new Position(x / count, z / count);
        }

        private static float Distance(Position a, Position b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }

        private static float Frac(float numerator, float denominator) =>
            denominator <= 0f ? 0f : Math.Clamp(numerator / denominator, 0f, 1f);
    }
}
