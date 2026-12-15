using FDG.Ai.Tactician.Learning;
using FDG.Data;
using FDG.Players;
using FDG.Rules.Dispatch;
using FDG.Simulation;

namespace FDG.Ai.Tactician.Search
{
    /// <summary>
    /// A token net steering one search (#191 Phase D step D6, plan sec 11.5). Null on
    /// <see cref="UctOptions.Net"/> - every lobby game and every bench that does not ask - is the
    /// Strategist exactly as it was; so is a guidance with both blends at 0, which never runs the net.
    /// </summary>
    /// <param name="PolicyBlend">Share of the net in both prior levels: the search's prior becomes
    /// blend x net + (1 - blend) x hand, and widening follows that order. The hand prior stays on
    /// <see cref="UnitBranch.Prior"/> / <see cref="SearchEdge.Prior"/> (what the exporter writes and
    /// the net reads as an input, fork F6); only SearchPrior moves.</param>
    /// <param name="ValueBlend">Share of the net's value head in the leaf value; the rest is the
    /// evaluator the search was given.</param>
    public sealed record NetGuidance(TokenNet Net, float PolicyBlend, float ValueBlend)
    {
        public bool GuidesPolicy => PolicyBlend > 0f;
        public bool GuidesValue => ValueBlend > 0f;

        public static NetGuidance Create(TokenNet net, float policyBlend, float valueBlend)
        {
            if (!(policyBlend >= 0f && policyBlend <= 1f))
                throw new ArgumentOutOfRangeException(nameof(policyBlend), policyBlend, "Blend must be in [0, 1].");
            if (!(valueBlend >= 0f && valueBlend <= 1f))
                throw new ArgumentOutOfRangeException(nameof(valueBlend), valueBlend, "Blend must be in [0, 1].");
            return new NetGuidance(net ?? throw new ArgumentNullException(nameof(net)), policyBlend, valueBlend);
        }

        /// <summary>The leaf a search with this guidance scores positions with.</summary>
        public IPositionEvaluator Leaf(IPositionEvaluator given) =>
            !GuidesValue ? given
            : ValueBlend >= 1f ? new TokenNetEvaluator(Net)
            : new BlendedPositionEvaluator(new TokenNetEvaluator(Net), given, ValueBlend);
    }

    /// <summary>
    /// One board as the token net sees it, for one player: the tokens exactly as the self-play
    /// exporter wrote them (same encoders, a bare evaluator, granted rules through a separate lookup)
    /// and the trunk's output over them.
    /// <para>
    /// One deliberate difference from a training row: the two globals that describe the activation
    /// boundary (activation_frac, acting_side_is_first - <see cref="PositionEncoder"/> indices 5 and
    /// 6) are served as 0, and <c>d_train.py</c> zeroes the same two columns. A node inside a tree
    /// has no observed activation order to read them from (the C3 precedent,
    /// <see cref="PositionEncoder.EncodeForEvaluation"/>).
    /// </para>
    /// </summary>
    public sealed class TokenNetBoard
    {
        /// <summary>The indices of <see cref="PositionEncoder.Encode"/>'s vector served as zero.</summary>
        public const int ActivationFracIndex = 5;
        public const int ActingSideIsFirstIndex = 6;

        public TokenNet.Hidden Hidden { get; }
        public TokenEncoder.UnitTokens Units { get; }
        public IReadOnlyList<float[]> Objectives { get; }

        private TokenNetBoard(TokenNet.Hidden hidden, TokenEncoder.UnitTokens units, IReadOnlyList<float[]> objectives)
        {
            Hidden = hidden;
            Units = units;
            Objectives = objectives;
        }

        /// <summary>What a search shares across its nodes: rule definitions and terrain never change in a game.</summary>
        public sealed class Shared
        {
            // Never rolls. Bare on purpose: the exporter's evaluator had no rule resolver, and one
            // here would move the features the net was trained on.
            internal readonly RuleEvaluator Evaluator = new(new ProbabilisticDiceRoller());
            private TacticianRuleLookup? _rules;
            private List<float[]>? _terrain;

            internal TacticianRuleLookup Rules(ITableState table)
            {
                if (_rules == null)
                    System.Threading.Interlocked.CompareExchange(ref _rules, new TacticianRuleLookup(table), null);
                return _rules!;
            }

            internal List<float[]> Terrain(ITableState table)
            {
                if (_terrain == null)
                    System.Threading.Interlocked.CompareExchange(ref _terrain, TokenEncoder.EncodeTerrain(table), null);
                return _terrain!;
            }
        }

        public static TokenNetBoard Encode(TokenNet net, ITableState table, PlayerID player, Shared shared)
        {
            float[] global = PositionEncoder.Encode(table, shared.Evaluator, player, boundaryIndexInRound: 0,
                expectedBoundariesThisRound: 1, actingSideIsFirst: false, PositionEncoder.TotalGamePoints(table));
            TokenEncoder.UnitTokens units = TokenEncoder.EncodeUnits(table, shared.Evaluator, player, shared.Rules(table));
            List<float[]> objectives = TokenEncoder.EncodeObjectives(table, player);
            TokenNet.Hidden hidden = net.Trunk(global, units.Rows, objectives, shared.Terrain(table));
            return new TokenNetBoard(hidden, units, objectives);
        }
    }

    /// <summary>
    /// The token net's value head as a leaf (#191 Phase D step D6). Like
    /// <see cref="MlpPositionEvaluator"/>: one read per side from one member's seat, and two sides
    /// are averaged into a complementary pair - the head is trained per player and its two answers
    /// need not sum to one.
    /// </summary>
    public sealed class TokenNetEvaluator : IPositionEvaluator
    {
        private readonly TokenNet _net;
        private readonly TokenNetBoard.Shared _shared = new();

        public TokenNetEvaluator(TokenNet net) => _net = net ?? throw new ArgumentNullException(nameof(net));

        public SideValues Evaluate(ITableState state, RuleEvaluator evaluator, SideMap sides)
        {
            var seat = new PlayerID?[sides.Count];
            foreach (PlayerID player in sides.Players.OrderBy(p => p.ToString(), StringComparer.Ordinal))
                seat[sides.SideOf(player)] ??= player;

            var raw = new float[sides.Count];
            for (int side = 0; side < sides.Count; side++)
            {
                raw[side] = seat[side] is { } player
                    ? _net.Value(TokenNetBoard.Encode(_net, state, player, _shared).Hidden).Result
                    : 0.5f;
            }

            var values = new SideValues(sides.Count);
            if (sides.Count == 2)
            {
                float value = (raw[0] + 1f - raw[1]) / 2f;
                values[0] = Math.Clamp(value, 0f, 1f);
                values[1] = Math.Clamp(1f - value, 0f, 1f);
                return values;
            }

            float total = raw.Sum();
            for (int side = 0; side < sides.Count; side++)
                values[side] = total <= 0f ? 1f / sides.Count : Math.Clamp(raw[side] / total, 0f, 1f);
            return values;
        }
    }
}
