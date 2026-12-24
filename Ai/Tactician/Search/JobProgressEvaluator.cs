using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;

namespace FDG.Ai.Tactician.Search
{
    /// <summary>
    /// #191 plan layer (2026-12-24): a leaf evaluator that adds how much nearer one side's units stand
    /// to their jobs than the other's (<see cref="JobPlan.Closeness"/>, each side's plan built on the
    /// leaf's own board). The inner evaluator reads who holds what; this pays for the walk toward a
    /// marker two or three rounds before it shows up there. With two sides
    /// <c>shift = weight x (closeness[0] - closeness[1]) / 2</c>, added to one side and taken from the
    /// other (the pair keeps its sum); with more, each side's closeness has the mean removed.
    /// Weight 0 returns the inner evaluator's answer untouched.
    /// </summary>
    public sealed class JobProgressEvaluator : IPositionEvaluator
    {
        private readonly IPositionEvaluator _inner;
        private readonly float _weight;

        public float Weight => _weight;

        public JobProgressEvaluator(IPositionEvaluator inner, float weight)
        {
            if (!(weight >= 0f && weight <= 2f))
                throw new ArgumentOutOfRangeException(nameof(weight), weight, "Job-progress weight must be in [0, 2].");
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _weight = weight;
        }

        public SideValues Evaluate(ITableState state, RuleEvaluator evaluator, SideMap sides)
        {
            SideValues given = _inner.Evaluate(state, evaluator, sides);
            int count = sides.Count;
            if (_weight <= 0f || count < 2 || given.Count != count) return given;

            var closeness = new float[count];
            var seen = new bool[count];
            foreach (PlayerID player in sides.Players)
            {
                int side = sides.SideOf(player);
                if (seen[side]) continue; // one plan covers a whole side
                seen[side] = true;
                closeness[side] = JobPlan.Build(state, evaluator, player).Closeness();
            }

            var result = new SideValues(count);
            if (count == 2)
            {
                float first = Math.Clamp(given[0] + _weight * (closeness[0] - closeness[1]) / 2f, 0f, 1f);
                result[0] = first;
                result[1] = Math.Clamp(given[0] + given[1] - first, 0f, 1f);
                return result;
            }

            float mean = closeness.Average();
            for (int side = 0; side < count; side++)
                result[side] = Math.Clamp(given[side] + _weight * (closeness[side] - mean), 0f, 1f);
            return result;
        }
    }
}
