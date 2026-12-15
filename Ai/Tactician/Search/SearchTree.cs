using FDG.Data;
using FDG.SaveLoad;
using FDG.Simulation;

namespace FDG.Ai.Tactician.Search
{
    /// <summary>
    /// The tree (#191 B2): nodes, two-level edges, progressive widening, child creation, max^n
    /// backup. NOT the search loop - B4 owns selection, time budgets and root parallelism and is
    /// written against <see cref="SearchEdge.QFor"/> / <see cref="SearchEdge.Prior"/> and the widening
    /// queries here (<see cref="ExpansionScaffold"/> is the test-only loop that exercises this).
    /// </summary>
    public sealed class SearchTree
    {
        public SearchNode Root { get; }
        public SideMap Sides { get; }
        public SearchOptions Options { get; }

        private readonly IActionSpace _space;
        private readonly INodeExpander _expander;

        public SearchTree(SearchNode root, SideMap sides, SearchOptions options,
            IActionSpace space, INodeExpander expander)
        {
            Root = root;
            Sides = sides;
            Options = options;
            _space = space;
            _expander = expander;
        }

        /// <summary>
        /// A tree rooted at a snapshot: the engine itself says who is about to activate there
        /// (<see cref="SimulationService.Probe"/>), and the root's snapshot is the engine's re-saved
        /// state at that boundary so every child is consistent with it.
        /// </summary>
        public static Task<SearchTree> FromSnapshotAsync(string snapshot, SearchOptions options,
            IActionSpace space, IPositionEvaluator evaluator) =>
            FromSnapshotAsync(new JsonSnapshot(snapshot), options, space, evaluator);

        public static async Task<SearchTree> FromSnapshotAsync(IStoreSnapshot snapshot, SearchOptions options,
            IActionSpace space, IPositionEvaluator evaluator) =>
            FromRoot(await ProbeRootAsync(snapshot, options, evaluator), options, space, evaluator);

        /// <summary>
        /// The engine's own answer to "where does this snapshot resume, and who acts there" - one
        /// resume-and-re-save. Split out from <see cref="FromSnapshotAsync"/> for B4's root
        /// parallelism: N worker trees over the same root share ONE probe, since the boundary state
        /// and the root estimate are identical for every worker (only the simulation seeds differ).
        /// </summary>
        public static Task<RootBoundary> ProbeRootAsync(string snapshot, SearchOptions options,
            IPositionEvaluator evaluator) =>
            ProbeRootAsync(new JsonSnapshot(snapshot), options, evaluator);

        public static async Task<RootBoundary> ProbeRootAsync(IStoreSnapshot snapshot, SearchOptions options,
            IPositionEvaluator evaluator)
        {
            var probeService = new SimulationService(new SimulationService.SimulationOptions
            {
                Profile = options.InSimProfile,
                Seed = options.WorkerSeed,
                Randomness = options.Randomness,
                TimeoutSeconds = options.TimeoutSeconds,
                Cancellation = options.Cancellation,
            });
            SimulationService.SimulationResult probe = await probeService.Probe(snapshot);
            if (!probe.ReachedEndOfLine || probe.ActingPlayerAtEnd is not { } acting)
                throw new SearchUnavailableException($"SearchTree: the root snapshot has no activation boundary ({probe.Note}).");

            GameDataStore store = probe.State!.Materialize();
            SideMap sides = SideMap.FromStore(store);
            // A plain rule evaluator for the leaf evaluator's own use (#191 B3): never rolls, so an
            // unseeded dice roller behind it is inert - see IPositionEvaluator's contract note.
            var ruleEvaluator = new Rules.Dispatch.RuleEvaluator(new ProbabilisticDiceRoller());
            SideValues rootEstimate = evaluator.Evaluate(new TableState(store), ruleEvaluator, sides);
            return new RootBoundary(probe.State!, acting, sides, rootEstimate);
        }

        /// <summary>One tree over an already-probed root. The estimate is cloned, so trees never alias.</summary>
        public static SearchTree FromRoot(RootBoundary boundary, SearchOptions options,
            IActionSpace space, IPositionEvaluator evaluator)
        {
            var root = new SearchNode(boundary.Snapshot, boundary.ActingPlayer,
                boundary.Sides.SideOf(boundary.ActingPlayer), null, boundary.Estimate.Clone(),
                depth: 0, parent: null, parentEdge: null);
            return new SearchTree(root, boundary.Sides, options, space,
                new SimulationExpander(options, evaluator, boundary.Sides));
        }

        /// <summary>The engine-probed root state every worker's tree is built on.</summary>
        public sealed record RootBoundary(IStoreSnapshot Snapshot, PlayerID ActingPlayer, SideMap Sides,
            SideValues Estimate);

        /// <summary>
        /// The root could not be established, so there is no tree to search - the resumed game
        /// faulted or timed out before reaching a boundary. Its own type because it is EXPECTED
        /// (a simulated resume is a whole game engine and can fault), and the caller's answer is
        /// plan G3's fallback to the A-greedy policy, not a crash: <see cref="UctSearch"/> turns
        /// this into a result with no choice.
        /// </summary>
        public sealed class SearchUnavailableException : Exception
        {
            public SearchUnavailableException(string message) : base(message) { }
        }

        // --- widening (sec 4.1) ------------------------------------------------------------------

        /// <summary>Enumerates the node's level-1 branches on first use.</summary>
        public IReadOnlyList<UnitBranch> UnitsOf(SearchNode node)
        {
            if (node.IsTerminal) return Array.Empty<UnitBranch>();
            if (node.Units == null)
            {
                List<UnitBranch> units = _space.EnumerateUnits(node).ToList();
                if (node.Depth == 0 && Options.RootNoise is { Epsilon: > 0f } noise && units.Count > 1)
                {
                    // Self-play exploration (#191 Phase D): the noisy prior decides the ORDER units are
                    // widened in. Index stays the action space's own, so workers still merge by it.
                    float[] mixed = noise.Mix(units.Select(u => u.SearchPrior).ToList(), key: -1);
                    for (int i = 0; i < units.Count; i++) units[i].SearchPrior = mixed[i];
                    units = units.OrderByDescending(u => u.SearchPrior).ToList();
                }
                node.Units = units;
            }
            return node.Units;
        }

        /// <summary>Whether widening lets this node open one more unit branch (enumerate its edges).</summary>
        public bool CanOpenUnit(SearchNode node)
        {
            IReadOnlyList<UnitBranch> units = UnitsOf(node);
            int opened = units.Count(u => u.Edges != null);
            return opened < units.Count && opened < Options.AllowedChildren(node.Visits);
        }

        /// <summary>The next unit branch in prior order whose edges are not enumerated yet.</summary>
        public UnitBranch? NextUnitToOpen(SearchNode node) => UnitsOf(node).FirstOrDefault(u => u.Edges == null);

        /// <summary>Enumerates a branch's edges (the expensive step, once per (node, unit)).</summary>
        public IReadOnlyList<SearchEdge> EdgesOf(SearchNode node, UnitBranch unit)
        {
            if (unit.Edges == null)
            {
                List<SearchEdge> edges = _space.EnumerateEdges(node, unit).ToList();
                if (node.Depth == 0 && Options.RootNoise is { Epsilon: > 0f } noise && edges.Count > 1)
                {
                    float[] mixed = noise.Mix(edges.Select(e => e.SearchPrior).ToList(), key: unit.Index);
                    for (int i = 0; i < edges.Count; i++) edges[i].SearchPrior = mixed[i];
                    edges = edges.OrderByDescending(e => e.SearchPrior).ToList();
                }
                unit.Edges = edges;
                if (node.Units != null && node.Units.All(u => u.Edges != null)) node.ReleaseScratch();
            }
            return unit.Edges;
        }

        /// <summary>Whether widening lets this branch try one more edge.</summary>
        public bool CanOpenEdge(UnitBranch unit)
        {
            if (unit.Edges == null || unit.NextUntried() == null) return false;
            // Closed edges do not hold a widening slot (sec 4.3): the next in prior order takes it.
            int opened = unit.Edges.Count(e => e.Child != null);
            return opened < Options.AllowedChildren(unit.Visits);
        }

        // --- child creation (sec 4.2-4.3, 5.2-5.3, 6) -----------------------------------------------

        /// <summary>
        /// Opens an edge: one line under a seed derived from (worker, depth, unit, edge). Returns the
        /// child, or null when the edge was closed (fell through, faulted, timed out) - a closed edge
        /// is never credited and the caller moves to the next in prior order.
        /// </summary>
        public async Task<SearchNode?> OpenAsync(SearchNode node, UnitBranch unit, SearchEdge edge)
        {
            if (edge.Child != null) return edge.Child;
            if (edge.Closed) return null;

            if (Options.Cancellation.IsCancellationRequested) return null;

            int seed = SearchSeeds.Derive(Options.WorkerSeed, node.Depth, unit.Index, edge.Index);
            ExpansionOutcome outcome = await _expander.Expand(node, edge, seed);
            if (!outcome.Succeeded)
            {
                // A line cut short by the search's deadline is not a failed edge: leave it untried so
                // a later search (or a merged worker) can still credit it. Only a real fall-through or
                // fault closes.
                if (Options.Cancellation.IsCancellationRequested) return null;

                edge.Closed = true;
                edge.ClosedReason = outcome.Note;
                return null;
            }

            SearchNode child;
            if (outcome.Terminal is { } terminal)
            {
                // A terminal node has no acting player; it inherits the parent's for bookkeeping.
                child = new SearchNode(null, node.ActingPlayer, node.ActingSide, terminal,
                    SideValues.FromResult(terminal, Sides), node.Depth + 1, node, edge);
            }
            else
            {
                if (outcome.ActingPlayer is not { } acting || outcome.Leaf == null)
                    throw new InvalidOperationException("SearchTree: a non-terminal expansion must report its acting player and leaf value.");
                child = new SearchNode(outcome.Snapshot, acting, Sides.SideOf(acting), null, outcome.Leaf,
                    node.Depth + 1, node, edge);
            }
            edge.Child = child;
            return child;
        }

        // --- backup (sec 7.3) ---------------------------------------------------------------------

        /// <summary>Adds the leaf's values unchanged to every node from the leaf to the root.</summary>
        public static void Backup(SearchNode leaf, SideValues values)
        {
            for (SearchNode? node = leaf; node != null; node = node.Parent)
            {
                node.Visits++;
                node.ValueSum.AddInPlace(values);
            }
        }

        /// <summary>
        /// The root's answer: the opened root edge with the most visits (ties: the acting side's Q,
        /// then prior order). Null before any child exists.
        /// </summary>
        public SearchEdge? RootChoice()
        {
            SearchEdge? best = null;
            foreach (SearchEdge edge in Root.OpenEdges())
            {
                if (best == null
                    || edge.Visits > best.Visits
                    || (edge.Visits == best.Visits && edge.QFor(Root.ActingSide) > best.QFor(Root.ActingSide)))
                {
                    best = edge;
                }
            }
            return best;
        }
    }
}
