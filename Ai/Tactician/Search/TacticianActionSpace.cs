using FDG.Ai.Tactician.Learning;
using FDG.Ai.Tactician.Resolvers;
using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.SaveLoad;
using FDG.Simulation;
using FDG.Stages;

namespace FDG.Ai.Tactician.Search
{
    /// <summary>
    /// The real action space (#191 B2 sec 3): level 1 is the acting player's unactivated, living
    /// units ordered by the A policy's own activation ranking (<see
    /// cref="TacticianActivationResolver.ActivationScores"/>); level 2 is
    /// <see cref="MacroActionGenerator.Enumerate"/> for one unit, each candidate mapped to its action
    /// with the planner's own <see cref="TacticianPlanner.ActionNameFor"/> and ordered by the
    /// planner's <see cref="TacticianPlanner.Score"/>. Both priors are computed on a SCRATCH planner
    /// over the node's loaded store, never on a live game's planner.
    /// <para>
    /// Why this makes B a superset of A: the first unit opened is A's unit and the first edge opened
    /// under it is A's macro-action, so a tree allowed one expansion plays exactly A's move (the
    /// design doc's test 4). Every further edge costs a line, not a policy think.
    /// </para>
    /// </summary>
    public sealed class TacticianActionSpace : IActionSpace
    {
        private readonly SearchOptions _options;
        private TacticianRuleLookup? _rules; // #474 phase 3d: shared by the search's workers
        private readonly TokenNetBoard.Shared _netShared = new();

        public TacticianActionSpace(SearchOptions options) => _options = options;

        /// <summary>
        /// The actions the stage COULD offer this unit, for mapping candidates to actions. What the
        /// stage actually offers is only known at play; a mismatch is caught by the honored flag
        /// (sec 4.3), not predicted here.
        /// </summary>
        private static List<string> OfferableActions(UnitData unit, RuleEvaluator evaluator)
        {
            var offered = new List<string>
            {
                ChooseActionStage.MOVEMENT_CHOICE_NAME,
                ChooseActionStage.CHARGE_CHOICE_NAME,
                ChooseActionStage.PASS_CHOICE_NAME,
            };
            if (unit.GetRangedWeapons().Count > 0) offered.Add(ChooseActionStage.SHOOT_CHOICE_NAME);
            if (CapabilityRuleQueries.CanCast(unit, evaluator)) offered.Add(ChooseActionStage.CAST_CHOICE_NAME);
            return offered;
        }

        public IReadOnlyList<UnitBranch> EnumerateUnits(SearchNode node)
        {
            var timing = SearchTiming.Start();
            try { return EnumerateUnitsCore(node); }
            finally { SearchTiming.Stop(SearchTiming.Stage.EnumerateUnits, timing); }
        }

        private IReadOnlyList<UnitBranch> EnumerateUnitsCore(SearchNode node)
        {
            Scratch scratch = Load(node);

            // The stage's own offer: the acting player's armies in binding order, filtered to the
            // unactivated pool and the living (ChooseUnitToActivateStage) - so ties resolve to the
            // same "first option" the resolver would pick.
            var pool = new HashSet<DataReference>(scratch.Progress.UnactivatedUnits.Select(u => u.Reference));
            var units = new List<DataBinding<UnitData>>();
            foreach (ArmyData army in scratch.Store.GetAllValues<ArmyData>())
            {
                if (!army.IsOwnedBy(node.ActingPlayer)) continue;
                foreach (DataBinding<UnitData> unit in army.UnitBindings)
                {
                    if (unit.GetValue().GetIsDead() || !pool.Contains(unit.Reference)) continue;
                    units.Add(unit);
                }
            }
            if (units.Count == 0) return Array.Empty<UnitBranch>();

            IReadOnlyList<TacticianActivationResolver.ActivationScore> scores = scratch.Activation.ActivationScores(units);
            float[] priors = Softmax(scores.Select(s => s.Score).ToArray());

            // Stable descending sort: equal scores keep offer order (the resolver's strict-greater rule).
            var order = Enumerable.Range(0, units.Count)
                .OrderByDescending(i => scores[i].Score)
                .ThenBy(i => i)
                .ToList();

            var branches = new List<UnitBranch>(units.Count);
            for (int rank = 0; rank < order.Count; rank++)
            {
                int i = order[rank];
                branches.Add(new UnitBranch(rank, units[i].Reference, units[i].GetValue().Name, priors[i]));
            }
            return GuideUnits(node, scratch, branches);
        }

        // #191 Phase D step D6: the net's unit head blended into the search prior. Prior (the hand
        // softmax, what the exporter writes and the net reads) and Index (hand order, what workers
        // merge by) do not move; SearchPrior and the widening order do.
        private List<UnitBranch> GuideUnits(SearchNode node, Scratch scratch, List<UnitBranch> branches)
        {
            if (_options.Net is not { GuidesPolicy: true } guide || branches.Count < 2) return branches;
            TokenNetBoard board = Board(node, scratch, guide);
            var logits = new float[branches.Count];
            for (int i = 0; i < branches.Count; i++)
            {
                int row = board.Units.IndexOf(scratch.Store.GetDataBinding<UnitData>(branches[i].Unit).GetValue().ID);
                if (row < 0) return branches; // a unit the tokens do not describe: the hand order stands
                logits[i] = guide.Net.UnitLogit(board.Hidden, row, branches[i].Prior);
            }
            float[] net = Softmax(logits);
            for (int i = 0; i < branches.Count; i++)
                branches[i].SearchPrior = guide.PolicyBlend * net[i] + (1f - guide.PolicyBlend) * branches[i].Prior;
            return branches.OrderByDescending(b => b.SearchPrior).ThenBy(b => b.Index).ToList();
        }

        // The move head, same rule. The hand priors of a branch need not sum to one (Cast and
        // Disembark take the mean prior on top), so the net's share is scaled to the hand total and
        // the branch keeps the prior mass PUCT saw before.
        private List<SearchEdge> GuideEdges(SearchNode node, Scratch scratch, UnitBranch unit, List<SearchEdge> edges)
        {
            if (_options.Net is not { GuidesPolicy: true } guide || edges.Count < 2) return edges;
            TokenNetBoard board = Board(node, scratch, guide);
            int row = board.Units.IndexOf(scratch.Store.GetDataBinding<UnitData>(unit.Unit).GetValue().ID);
            if (row < 0) return edges;
            var logits = new float[edges.Count];
            float handTotal = 0f;
            for (int i = 0; i < edges.Count; i++)
            {
                TokenEncoder.CandidateTokens candidate =
                    TokenEncoder.EncodeCandidate(edges[i].Prescription, board.Units, board.Objectives, row);
                logits[i] = guide.Net.MoveLogit(board.Hidden, row, candidate.Features, candidate.TargetEnemy,
                    candidate.TargetObjective, candidate.TargetAlly, edges[i].Prior);
                handTotal += edges[i].Prior;
            }
            float[] net = Softmax(logits);
            for (int i = 0; i < edges.Count; i++)
                edges[i].SearchPrior = guide.PolicyBlend * net[i] * handTotal + (1f - guide.PolicyBlend) * edges[i].Prior;
            return edges.OrderByDescending(e => e.SearchPrior).ThenBy(e => e.Index).ToList();
        }

        private TokenNetBoard Board(SearchNode node, Scratch scratch, NetGuidance guide)
        {
            var timing = SearchTiming.Start();
            scratch.Board ??= TokenNetBoard.Encode(guide.Net, scratch.Table, node.ActingPlayer, _netShared);
            SearchTiming.Stop(SearchTiming.Stage.Scoring, timing);
            return scratch.Board;
        }

        public IReadOnlyList<SearchEdge> EnumerateEdges(SearchNode node, UnitBranch unit)
        {
            var timing = SearchTiming.Start();
            try { return EnumerateEdgesCore(node, unit); }
            finally { SearchTiming.Stop(SearchTiming.Stage.EnumerateEdges, timing); }
        }

        private IReadOnlyList<SearchEdge> EnumerateEdgesCore(SearchNode node, UnitBranch unit)
        {
            Scratch scratch = Load(node);
            DataBinding<UnitData> binding = scratch.Store.GetDataBinding<UnitData>(unit.Unit);
            UnitData self = binding.GetValue();

            // #191 search perf pass 2: a Shaken unit's activation is decided by the engine before it
            // asks anyone - it stays idle and recovers (ChooseActionStage on StartedActivationShaken).
            // Every plan-bearing edge for such a unit closed at play (16 simulations per node on board A,
            // 44% of all expansions wasted). One unit-only edge is the whole action space: activate it,
            // it idles.
            if (self.Tokens.HasToken(global::FDG.Rules.Foundation.TokenType.Shaken))
            {
                return new List<SearchEdge>
                {
                    new SearchEdge(0, new SimulationService.Prescription(unit.Unit), 1f,
                        $"{self.Name}: Shaken - idles and recovers"),
                };
            }

            // Score needs the planner's per-activation state - exactly what a natural activation
            // establishes first.
            scratch.Planner.BeginActivation(binding);
            var candidatesTiming = SearchTiming.Start();
            // #474: pruned by the planner's score within each family (the scorer's best always survives);
            // the scores are kept so the kept candidates are not scored twice below.
            var ranked = new Dictionary<MacroAction, float>(ReferenceEqualityComparer.Instance);
            List<MacroAction> candidates = MacroActionGenerator.Enumerate(scratch.Evaluator, scratch.Table,
                binding, _options.CandidateBudget, scratch.SeeThroughFriendlyUnits,
                rank: c => ranked[c] = scratch.Planner.Score(c), routeAroundUnits: _options.RouteAroundUnits,
                refineLadder: _options.RefineLadder, legacy: _options.Legacy);
            SearchTiming.Stop(SearchTiming.Stage.Candidates, candidatesTiming);
            List<string> offered = OfferableActions(self, scratch.Evaluator);

            // Plan-bearing edges: candidate x its action, scored by the planner.
            // #473: a Hold is ONE edge - Shoot when the unit has something to shoot from where it stands
            // (the planner's per-model check, the shoot stage's own test), Pass when it has not. It used to be
            // Shoot plus a Pass twin at the same score, "in case the stage does not offer Shoot": with a
            // narrow tree those two took both of a unit's opened edges, so no move was ever simulated for it,
            // and the twin could out-visit a Shoot that WAS on offer and pass a loaded gun.
            List<string> holdOffered = offered;
            if (offered.Contains(ChooseActionStage.SHOOT_CHOICE_NAME) && !scratch.Planner.ActiveHasFireableTarget())
                holdOffered = offered.Where(o => o != ChooseActionStage.SHOOT_CHOICE_NAME).ToList();
            var plan = new List<(MacroAction Macro, string Action, float Score, int Order)>();
            for (int i = 0; i < candidates.Count; i++)
            {
                MacroAction candidate = candidates[i];
                string? action = TacticianPlanner.ActionNameFor(candidate,
                    candidate.Intent == EMacroIntent.Hold ? holdOffered : offered);
                // #191 search perf pass 2: the engine's Charge menu entry means "fight the enemy you are
                // already touching" (ChooseActionStage.GetCanCharge: an enemy within the 3" melee
                // cylinder). A charge FROM RANGE is a Move that ends in contact, then Charge on the
                // re-entry. Prescribing "Charge" at the first entry fell through every time, the
                // simulated unit re-decided naturally (a full Enumerate + scoring inside the
                // simulation), and the edge survived only when that move happened to end adjacent.
                // So a reachable charge is prescribed as the Move it is; the planner's re-entry branch
                // takes Charge once the engine offers it.
                if (action == ChooseActionStage.CHARGE_CHOICE_NAME
                    && candidate.TargetEnemy != null
                    && !MeleeRangeUtilities.AreUnitsInMeleeRange(self, candidate.TargetEnemy))
                {
                    action = ChooseActionStage.MOVEMENT_CHOICE_NAME;
                }
                if (action == null) continue;
                var scoreTiming = SearchTiming.Start();
                float score = ranked.TryGetValue(candidate, out float rankedScore)
                    ? rankedScore : scratch.Planner.Score(candidate);
                SearchTiming.Stop(SearchTiming.Stage.Scoring, scoreTiming);
                plan.Add((candidate, action, score, plan.Count));
            }

            float[] priors = Softmax(plan.Select(p => p.Score).ToArray());
            var ordered = plan.Select((p, i) => (Entry: p, Prior: priors[i]))
                .OrderByDescending(x => x.Entry.Score)
                .ThenBy(x => x.Entry.Order)
                .ToList();

            var edges = new List<SearchEdge>();
            foreach ((var entry, float prior) in ordered)
            {
                edges.Add(new SearchEdge(edges.Count,
                    new SimulationService.Prescription(unit.Unit, entry.Action, entry.Macro), prior,
                    $"{self.Name}: {entry.Action} / {entry.Macro.Rationale}"));
            }

            // Non-plan edges (5b handles them without a macro): Cast for a caster, Disembark for
            // cargo. The planner prices these by a different path, so they take the mean prior and
            // search sorts out their worth.
            float meanPrior = edges.Count == 0 ? 1f : priors.Average();
            if (offered.Contains(ChooseActionStage.CAST_CHOICE_NAME))
            {
                edges.Add(new SearchEdge(edges.Count,
                    new SimulationService.Prescription(unit.Unit, ChooseActionStage.CAST_CHOICE_NAME), meanPrior,
                    $"{self.Name}: Cast"));
            }
            if (TransportUtilities.IsEmbarked(self))
            {
                edges.Add(new SearchEdge(edges.Count,
                    new SimulationService.Prescription(unit.Unit, CoreRuleCatalog.DisembarkRuleName), meanPrior,
                    $"{self.Name}: Disembark"));
            }
            return GuideEdges(node, scratch, unit, edges);
        }

        private static float[] Softmax(float[] scores)
        {
            if (scores.Length == 0) return Array.Empty<float>();
            float max = scores.Max();
            var exp = scores.Select(s => MathF.Exp(s - max)).ToArray();
            float sum = exp.Sum();
            return exp.Select(e => e / sum).ToArray();
        }

        private sealed class Scratch
        {
            public GameDataStore Store = null!;
            public TableState Table = null!;
            public GameProgressData Progress = null!;
            public RuleEvaluator Evaluator = null!;
            public TacticianPlanner Planner = null!;
            public TacticianActivationResolver Activation = null!;
            public bool SeeThroughFriendlyUnits;
            public TokenNetBoard? Board;
        }

        private Scratch Load(SearchNode node)
        {
            if (node.Scratch is Scratch cached) return cached;
            if (node.Snapshot == null)
                throw new InvalidOperationException("TacticianActionSpace: a terminal node has no action space.");

            var materializeTiming = SearchTiming.Start();
            GameDataStore store = node.Snapshot.Materialize();
            SearchTiming.Stop(SearchTiming.Stage.ScratchMaterialize, materializeTiming);
            var plannerTiming = SearchTiming.Start();
            GameProgressData progress = GameProgressUtilities.TryGetProgress(store)
                ?? throw new InvalidOperationException("TacticianActionSpace: the snapshot carries no GameProgressData.");
            var table = new TableState(store);
            // The same evaluator the Tactician's own registry builds (TacticianResolverRegistryFactory). #474
            // phase 3d: with a rule resolver, so granted rules are read. Rule definitions do not change during a
            // game, so one lookup - built from the first node materialised - serves every node of this search.
            if (_rules == null && TacticianWeights.ReadGrantedRules > 0f)
                System.Threading.Interlocked.CompareExchange(ref _rules, new TacticianRuleLookup(table), null);
            var evaluator = new RuleEvaluator(new ProbabilisticDiceRoller(), ruleResolver: _rules);
            bool seeThrough = progress.Settings.SeeThroughFriendlyUnits;
            var planner = new TacticianPlanner(table, evaluator, decisionLog: null, seeThrough) { Plan = _options.Plan, Legacy = _options.Legacy };
            var scratch = new Scratch
            {
                Store = store,
                Table = table,
                Progress = progress,
                Evaluator = evaluator,
                Planner = planner,
                Activation = new TacticianActivationResolver(table, evaluator, planner, null, seeThrough),
                SeeThroughFriendlyUnits = seeThrough,
            };
            node.Scratch = scratch;
            SearchTiming.Stop(SearchTiming.Stage.ScratchPlanner, plannerTiming);
            return scratch;
        }
    }
}
