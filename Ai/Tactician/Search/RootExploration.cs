namespace FDG.Ai.Tactician.Search
{
    /// <summary>
    /// Self-play exploration for ONE search (#191 Phase D, plan sec 11.3): Dirichlet noise mixed into
    /// the root's priors at both levels, and optionally a played edge SAMPLED from the root visits
    /// instead of the most-visited one. Null on <see cref="UctOptions.RootNoise"/> = no exploration,
    /// which is every search outside generation self-play - lobby play and benches never set it.
    /// <para>
    /// The noise touches only <see cref="UnitBranch.SearchPrior"/> / <see cref="SearchEdge.SearchPrior"/>
    /// (what widening order and PUCT read) at the root. The hand priors themselves stay as computed,
    /// because the exporter records them and the policy net reads them as an input.
    /// </para>
    /// <para>
    /// One draw per search, shared by every worker: independent draws per worker would average out
    /// in the merged root and explore nothing. Deterministic in <see cref="Seed"/>.
    /// </para>
    /// </summary>
    /// <param name="Epsilon">Weight of the noise: prior' = (1 - eps) * prior + eps * Dirichlet. 0 = none.</param>
    /// <param name="Alpha">Dirichlet concentration; lower = spikier (a root has few candidates, so well under 1).</param>
    /// <param name="Temperature">
    /// 0 = play the most-visited edge as always. Above 0 the played unit, then its edge, is sampled
    /// in proportion to visits^(1/Temperature).
    /// </param>
    /// <param name="Seed">This search's exploration seed.</param>
    public sealed record RootExploration(float Epsilon, float Alpha, float Temperature, int Seed)
    {
        /// <summary>The priors mixed with one Dirichlet draw. <paramref name="key"/> separates the draws of one search.</summary>
        public float[] Mix(IReadOnlyList<float> priors, int key)
        {
            var mixed = new float[priors.Count];
            if (Epsilon <= 0f || priors.Count < 2)
            {
                for (int i = 0; i < mixed.Length; i++) mixed[i] = priors[i];
                return mixed;
            }
            var random = new Random(SearchSeeds.Derive(Seed, 0, key + 1, 7));
            var noise = new double[priors.Count];
            double total = 0;
            for (int i = 0; i < noise.Length; i++) total += noise[i] = Gamma(random, Alpha);
            for (int i = 0; i < mixed.Length; i++)
                mixed[i] = (1f - Epsilon) * priors[i] + Epsilon * (float)(total > 0 ? noise[i] / total : 1.0 / noise.Length);
            return mixed;
        }

        /// <summary>An index drawn in proportion to weight^(1/Temperature); -1 when nothing has weight.</summary>
        public int Sample(IReadOnlyList<int> weights, int key)
        {
            var random = new Random(SearchSeeds.Derive(Seed, 1, key + 1, 11));
            var scaled = new double[weights.Count];
            double total = 0;
            for (int i = 0; i < scaled.Length; i++)
                total += scaled[i] = weights[i] <= 0 ? 0 : Math.Pow(weights[i], 1.0 / Temperature);
            if (total <= 0) return -1;
            double pick = random.NextDouble() * total;
            int last = -1;
            for (int i = 0; i < scaled.Length; i++)
            {
                if (scaled[i] <= 0) continue;
                last = i;
                pick -= scaled[i];
                if (pick < 0) return i;
            }
            return last;
        }

        // Marsaglia-Tsang, with the alpha < 1 boost.
        private static double Gamma(Random random, double alpha)
        {
            if (alpha < 1) return Gamma(random, alpha + 1) * Math.Pow(1 - random.NextDouble(), 1 / alpha);
            double d = alpha - 1.0 / 3, c = 1 / Math.Sqrt(9 * d);
            while (true)
            {
                double u1 = 1 - random.NextDouble(), u2 = random.NextDouble();
                double x = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
                double v = 1 + c * x;
                if (v <= 0) continue;
                v = v * v * v;
                double u = 1 - random.NextDouble();
                if (Math.Log(u) < 0.5 * x * x + d - d * v + d * Math.Log(v)) return d * v;
            }
        }
    }

    /// <summary>
    /// A self-play run's exploration settings for a whole GAME (#191 Phase D): the resolver turns it
    /// into one <see cref="RootExploration"/> per search, sampling the played edge only in the first
    /// <see cref="SampleRounds"/> rounds and playing the most-visited edge after.
    /// </summary>
    public sealed record ExplorationPlan(float Epsilon = 0.25f, float Alpha = 0.5f, int SampleRounds = 1,
        float Temperature = 0.5f, int Seed = 0)
    {
        public RootExploration ForSearch(int round, int searchIndex) =>
            new(Epsilon, Alpha, round <= SampleRounds ? Temperature : 0f,
                SearchSeeds.Derive(Seed, round, searchIndex, 3));

        public string Label => FormattableString.Invariant(
            $"explore(eps {Epsilon}, alpha {Alpha}, sample rounds {SampleRounds}, temp {Temperature})");
    }
}
