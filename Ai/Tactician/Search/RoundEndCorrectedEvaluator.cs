using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;

namespace FDG.Ai.Tactician.Search
{
    /// <summary>
    /// #191 (2026-12-17, Chris's "obviously gives up an objective after a few activations"): a leaf
    /// evaluator that reads a position as if the ROUND had been played out. The inner evaluator scores
    /// what is on the table now; <see cref="RoundEndProjection"/> counts what the units still to
    /// activate can take or deny before the round ends, in ANY round (the hand evaluator only asked in
    /// the last one, and the shipped learned leaf never did). The correction is the change in objective
    /// margin that count predicts:
    /// <c>weight x ((projected own - projected enemy) - (own now - enemy now)) / markers / 2</c>,
    /// a threatened projected marker counting half. One marker changing hands outright at weight 1 is
    /// 1/markers of value (0.2 on five markers).
    /// <para>
    /// Two sides stay complementary by construction (one margin, added to one side and taken from the
    /// other, clamped once). With more sides each side's own correction has the mean removed, so the
    /// total is unchanged before clamping. Weight 0 returns the inner evaluator's answer untouched.
    /// </para>
    /// </summary>
    public sealed class RoundEndCorrectedEvaluator : IPositionEvaluator
    {
        private const float ThreatenedDiscount = 0.5f;

        private readonly IPositionEvaluator _inner;
        private readonly float _weight;

        public float Weight => _weight;

        public RoundEndCorrectedEvaluator(IPositionEvaluator inner, float weight)
        {
            if (!(weight >= 0f && weight <= 2f))
                throw new ArgumentOutOfRangeException(nameof(weight), weight, "Round-end weight must be in [0, 2].");
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _weight = weight;
        }

        public SideValues Evaluate(ITableState state, RuleEvaluator evaluator, SideMap sides)
        {
            SideValues given = _inner.Evaluate(state, evaluator, sides);
            int count = sides.Count;
            if (_weight <= 0f || count < 2 || given.Count != count) return given;
            int markers = state.Objectives.Objects.Count();
            if (markers == 0) return given;

            var members = new List<IReadOnlyList<PlayerID>>(count);
            for (int side = 0; side < count; side++)
            {
                int wanted = side;
                members.Add(sides.Players.Where(player => sides.SideOf(player) == wanted).ToList());
            }
            RoundEndProjection.SideTally[] tallies = RoundEndProjection.Project(state, evaluator, members, out int[] heldNow);

            // Per side: projected holdings minus current ones, then own change minus the best rival's.
            var change = new float[count];
            for (int side = 0; side < count; side++)
                change[side] = tallies[side].Held - ThreatenedDiscount * tallies[side].Threatened - heldNow[side];

            var result = new SideValues(count);
            if (count == 2)
            {
                float shift = _weight * (change[0] - change[1]) / markers / 2f;
                float first = Math.Clamp(given[0] + shift, 0f, 1f);
                // Keep whatever sum the inner pair had (1 for a complementary evaluator).
                result[0] = first;
                result[1] = Math.Clamp(given[0] + given[1] - first, 0f, 1f);
                return result;
            }

            float mean = change.Average();
            for (int side = 0; side < count; side++)
                result[side] = Math.Clamp(given[side] + _weight * (change[side] - mean) / markers, 0f, 1f);
            return result;
        }
    }
}
