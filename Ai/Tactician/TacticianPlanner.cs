using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.StageResolution.Requests;
using FDG.Stages;
using FDG.Utilities;

namespace FDG.Ai.Tactician
{
    /// <summary>
    /// Per-activation decision state shared by the Tactician's resolvers (#191 A4-2). The engine
    /// asks for the ACTION first (Choose Action) and the movement AFTER (DefineMovementPathRequest),
    /// but a good decision is the (action x macro-action) PAIR - so the action resolver plans once,
    /// caches the winning candidate here, and the movement resolver plays it out. One planner per
    /// controller; the engine thread runs a player's requests sequentially, so no locking.
    /// </summary>
    public sealed class TacticianPlanner : IMovePlanSource
    {
        private readonly ITableState _tableState;
        private readonly RuleEvaluator _evaluator;
        // Analysis sink (#191 tooling): when set, every Choose Action plan is narrated - the full
        // scored candidate table, not just the winner - so headless games are replayable decisions,
        // not just outcomes. Null in normal play; costs nothing when unset.
        private readonly Action<string>? _decisionLog;

        // Belt-and-braces livelock guard on casting: every attempt burns tokens (win or lose), so
        // this can never bind in a legal game (the pool caps at 6) - it only bounds a broken loop.
        private const int MaxCastAttemptsPerActivation = 8;

        private DataBinding<UnitData>? _activeUnit;
        private MacroAction? _plan;
        private int _castAttempts;
        // Melee exchange margin + charge reach per enemy; both are endpoint-independent, so one
        // computation serves every candidate of the activation.
        private readonly Dictionary<DataReference, (float Margin, float Reach)> _meleeApproach = new();
        // A5-4 screening pair for this activation (most valuable OTHER friendly + the melee threat
        // nearest it, with the ward's threatened value) - endpoint-independent, computed lazily.
        private (Position ThreatPos, Position WardPos, float WardThreatValue)? _screenLane;
        private bool _screenLaneComputed;
        // Whether any enemy can still reach the marker before game end, per objective (keyed by
        // marker position) - endpoint-independent, computed lazily per activation.
        private readonly Dictionary<(float X, float Z), bool> _markerContestable = new();
        // Each enemy's best alternative target among our OTHER friendlies (value-weighted damage
        // at their current positions) - the one-ply reply the retaliation term prices against.
        // Endpoint-independent, computed lazily per activation.
        private readonly Dictionary<DataReference, float> _enemyAltTarget = new();

        // Where each enemy will plausibly stand after its next activation (one rush toward its
        // nearest attractive goal) + its longest effective weapon range against us - both feed
        // the arriving-pressure term. Endpoint-independent, computed lazily per activation.
        private readonly Dictionary<DataReference, Position> _enemyProjected = new();
        // #479: keyed on the defender-moved assumption too - against a 3.6.1 Darkborn active unit the enemy's reach is
        // longer once we have moved, and ShotEstimate's shortcut must agree with the estimate it skips.
        private readonly Dictionary<(DataReference, bool?), float> _enemyMaxRange = new();
        private readonly Dictionary<DataReference, float> _ourMaxRange = new();
        // Round-scaled projected-objective deficit in [-1, 1] (positive = losing the race) -
        // the risk-posture tilt. Endpoint-independent, computed lazily per activation.
        private float? _posture;
        // #264 issue 1: one WALKING route per objective, from this activation's start - the gradient
        // measures against it instead of straight-line distance. Both are activation-scoped: the
        // routes start at the unit's current centroid, and the grid only depends on the terrain and
        // the unit's base size. One A* per objective, one grid build, per activation.
        private readonly Dictionary<(float X, float Z), List<Position>> _objectiveRoutes = new();
        // The same, per ENEMY, for the melee approach gradient (issue 1's melee half). Keyed by the
        // enemy rather than its centroid because that centroid is fixed for the activation anyway.
        private readonly Dictionary<DataReference, List<Position>> _enemyRoutes = new();
        // #191 search perf pass: facts about an enemy that no candidate changes - its centroid, whether
        // it has melee weapons, its advance distance and its melee threat reach against us - were
        // recomputed for every one of the ~16 candidates scored per activation (each a rule dispatch
        // or a list build), as were the two melee exchange estimates. Per activation, like the caches
        // above; the search's scratch planner begins an activation per unit it enumerates.
        private readonly Dictionary<DataReference, EnemyFacts> _enemyFacts = new();
        private readonly Dictionary<DataReference, MeleeEstimate> _meleeSelfVsEnemy = new();
        // #480 review: the approach term's own estimate (next round's charge: no closest-target verdict; charger moved).
        private readonly Dictionary<DataReference, MeleeEstimate> _meleeApproachEstimate = new();
        // #474 phase 3a; #480 review: keyed by (enemy, approach) - this activation's charge vs the approach forecast.
        private readonly Dictionary<(DataReference Enemy, bool Approach), float> _meleeResult = new();
        private readonly Dictionary<DataReference, List<(float Low, float High, float Pass)>> _shotMoralePass = new(); // 3c
        // #474 phase 3b; #480: keyed by the moved assumption too (our own move switches Hive Bond-style +1 off).
        private readonly Dictionary<int, List<(float Low, float High, float Pass)>> _ownChargedPass = new(); // key: null / true / false = 0 / 1 / 2
        // #442: the enemy's charge into us is keyed by its launch distance too (half-inch buckets), because the
        // "charged from over 6"" arms (a Changebound defender, a Ferocious charger) depend on where the endpoint is.
        // #474: an interval memo like _shotEstimates - the charge-origin distance is read only through threshold
        // comparisons ("charged from over 6 inches"), so one estimate answers for the whole span between two.
        // #480: and by whether we would be that enemy's closest valid target (its Brutal / Havocbound ... arms) and by
        // our hypothetical moved state (our Guarded / Changebound ... arms) - both depend on the candidate, not the enemy.
        // #480 review: and the enemy's own moved state on our strike-backs (ChargerMoved - CombatMath.ChargerMovedFrom of
        // the origin: a charge from beyond contact is a move). It is a function of the origin, but a step function at
        // MovedThisRoundStamp.MinDistanceInches that DistanceThresholdProbe does not report, so it is keyed, not intervalled.
        private readonly Dictionary<(DataReference Enemy, bool Closest, bool? DefenderMoved, bool? ChargerMoved),
            List<MeleeInterval>> _meleeEnemyVsSelf = new();

        private readonly record struct MeleeInterval(float Low, float High, MeleeEstimate Estimate);
        // #442: base-to-base distance from the active unit (its transport while embarked) to each enemy at
        // activation START - the engine's charge-origin snapshot (UnitActionContext.SnapshotDistancesToEnemies).
        // Survives the activation-start move's memo reset, since the engine measured before that move too.
        private readonly Dictionary<DataReference, float> _chargeOrigins = new();
        // #480 review: and per own model (UnitActionContext's per-model snapshot, #478 0a) - what the charge's "could
        // legally charge" asks each model on its own budget. Null for an embarked unit (the transport's distance stands for
        // every model, as in the engine). Kept across the activation-start move like _chargeOrigins.
        private readonly Dictionary<DataReference, Dictionary<ModelID, float>?> _chargeModelOrigins = new();

        // #191 search perf: the three shooting estimates Score asks for per (candidate x enemy). Unlike
        // the melee pair above they are NOT board-fixed - each carries the candidate's endpoint through
        // AttackContext.DistanceInches - so the distance is part of the key. The estimate is a pure
        // function of the two units' state and the context, and unit state is frozen for the same window
        // the pass-6 memos rely on, so identical keys give identical answers. Whether that repeats often
        // enough to pay is measured, not assumed - see the ledger.
        //
        // #474: measured at 7% hits - 30 endpoints are 30 distances. But the estimate reads its distance only
        // through strict comparisons against thresholds (a reach, half a range, a rule's "over 9 inches"), so it
        // is constant between two neighbouring thresholds. The key therefore carries everything BUT the
        // distance, and each entry is an interval (Low, High] with its answer: the thresholds the computation
        // actually consulted bracket the distance it ran at (DistanceThresholdProbe).
        private readonly Dictionary<ShotKey, List<ShotInterval>> _shotEstimates = new();

        // #478: IsClosestTarget is part of the key - the closest-target arms (Brutal's extra hit, Havocbound's AP ...) read
        // it, and it is not a distance, so DistanceThresholdProbe's intervals cannot see it. #480 computes it per candidate
        // (OurShotIsClosest / WeAreItsClosest); Ai361PlannerSeamTests pins that two endpoints differing only in it score
        // apart on a shared planner exactly as on fresh ones.
        private readonly record struct ShotKey(DataReference Enemy, bool Incoming, bool AttackerMoved,
            bool DefenderInCover, bool IsMelee, bool IsCharging, float SightFactor, float ChargeOriginInches,
            bool? DefenderMoved, bool IsClosestTarget);

        private readonly record struct ShotInterval(float Low, float High, AttackEstimate Estimate);

        private readonly List<float> _shotThresholds = new();

        /// <summary>
        /// #474 test hook: recompute every interval-memo hit and throw if the direct answer differs - the check
        /// that every reader of an attack's distance honours <see cref="DistanceThresholdProbe"/>'s contract.
        /// </summary>
        internal static bool VerifyShotMemo = Environment.GetEnvironmentVariable("FDG_VERIFY_SHOT_MEMO") == "1";

        // #480: ThreatReachIfWeMove - the same reach against us as moved (our Melee Shrouding / Darkborn charge debuff is
        // "as long as they haven't moved", so a moving candidate forfeits it); ThreatReach reads our live tokens.
        private readonly record struct EnemyFacts(Position Centroid, bool HasMelee, float Advance, float ThreatReach,
            float ThreatReachIfWeMove)
        {
            public float ThreatReachFor(bool weMove) => weMove ? ThreatReachIfWeMove : ThreatReach;
        }

        // #480 (OPR 3.6.1 "shoots/charges the closest valid target", ClosestTargetEstimate): per activation, does a rule
        // of the active unit / of each enemy read the fact (when none does the flag cannot change an estimate, so it is
        // not computed and stays false - non-reader units score exactly as before); which enemies our formation, shifted
        // to an endpoint (quarter-inch buckets, as FireShare), would have as its closest valid target; and whether our
        // charge at an enemy is at the closest valid target (activation-start geometry - a function of the enemy alone
        // within the activation, so _meleeSelfVsEnemy keeps its enemy-only key).
        private bool? _activeReadsClosest;
        private readonly Dictionary<DataReference, bool> _enemyReadsClosest = new();
        private readonly Dictionary<(int Dx, int Dz, bool Moved), HashSet<UnitID>> _closestFromEndpoint = new();
        private readonly Dictionary<DataReference, bool> _chargeClosest = new();
        private readonly Dictionary<(string Profile, UnitID Enemy), float> _profileRange = new();

        // #191 search perf pass 6: board-fixed answers the scorer asked for again per candidate. The
        // objective projection (every candidate's ObjectiveDelta and ObjectiveApproach walked it afresh)
        // and each unit's Advance / Rush / Charge budgets (rule dispatches per query). Both depend only
        // on the board, which is frozen from BeginActivation until the planner's own move; the two
        // early returns that change the board first (cast, disembark) drop them.
        private List<ObjectiveProjection>? _objectiveProjections;
        private readonly Dictionary<DataReference, (float Advance, float Rush, float Charge)> _moveBudgets = new();
        private TerrainGrid? _routeGrid;
        // Strider / Flying, read once per activation (see UnitRoute).
        private bool? _ignoresAllTerrain;
        private bool? _ignoresDifficultTerrain;
        // #425 Cumbersome, read once per activation: may the active unit shoot after moving, and may it
        // declare a Charge at all? (ActionRestrictionQueries - the gates ChooseActionStage applies.)
        private bool? _activeShootsAfterMoving;
        private bool? _activeMayCharge;
        // #359: advance lanes of the friendlies that have not activated yet this round - the
        // endpoints the lane-block penalty charges against. Endpoint-independent, built lazily.
        private List<LaneGeometry.AdvanceLane>? _advanceLanes;

        /// <summary>
        /// #191 plan layer (2026-12-24): unit jobs credited in <see cref="Score"/>, a price on fire from
        /// more than one enemy, and job-directed advance lanes. Null = off, the scorer as it shipped.
        /// </summary>
        public PlanOptions? Plan { get; init; }

        /// <summary>#191 measurement switch (bench --old-bot): this player's own activations build moves as the shipped bot did.</summary>
        public bool Legacy { get; set; }
        private JobPlan? _jobPlan;

        /// <summary>The side's jobs on the board as it stands this activation (null when the plan layer is off).</summary>
        public JobPlan? Jobs => Plan == null || _activeUnit == null ? null
            : _jobPlan ??= JobPlan.Build(_tableState, _evaluator, _activeUnit.GetValue().PlayerID);
        // #363: terrain snapshot for the offense term's sight-line test - the scorer must not
        // credit a volley the shoot stage will refuse (Blocking wall between endpoint and enemy).
        private List<ITerrain>? _terrainSnapshot;
        private float? _routeBaseRadius;
        private List<DataBinding<UnitData>>? _scoreEnemies;
        // #384: the game's see-through-allies setting, and (when OFF - official rules) the lane
        // tests' extra blockers: other friendly units' bases, which the shoot stage will count.
        // Enemy bases stay out of the approximation (#363). Cached like _terrainSnapshot.
        private readonly bool _seeThroughFriendlyUnits;
        private List<ITerrain>? _sightSnapshot;
        // #473: the shoot stage's own sight blockers (terrain + every other unit's bases), per enemy, for the
        // per-model "anything to shoot from here" check (AnyModelCanFireAt). Built lazily, once per activation.
        private LineOfSightUtilities.ModelBlockerSet? _fireBlockerSet;
        private readonly Dictionary<DataReference, List<ITerrain>> _fireBlockers = new();
        private bool? _activeHasFireableTarget;
        // #474: FireShare's two memos. Per (enemy, moved): each living gun-carrying model's position and reach
        // against that enemy. Per (enemy, moved, formation offset in quarter inches): the share itself.
        private readonly record struct ModelReach(Position Position, IBaseShape Shape, Float2 Facing,
            float SightRange, float BlindRange);
        private readonly Dictionary<(DataReference Enemy, bool Moved), List<ModelReach>> _modelReach = new();
        private readonly Dictionary<(DataReference Enemy, bool Moved, int Dx, int Dz), float> _fireShare = new();
        // #365: total enemy melee threat to the active unit. Endpoint-independent (it asks how
        // hard they hit, not from where), so it is an activation-level constant, not per candidate.
        private float? _meleeThreatTotal;


        /// <summary>The unit whose activation is being planned (null between activations).</summary>
        public DataBinding<UnitData>? ActiveUnit => _activeUnit;

        /// <summary>
        /// The winning macro-action's intent label from the most recent <see cref="ChooseAction"/>
        /// call, or null before any plan is picked (#191 C1 encoder's chosen_macro, docs/
        /// tactician-c1-schema.md sec 1). Cleared in <see cref="BeginActivation"/> so a claim never
        /// leaks from a previous unit's activation into this one's row.</summary>
        public string? LastMacroLabel { get; private set; }

        /// <summary>
        /// The FIRST Choose Action decision of the current activation, as a prescription would carry
        /// it (#191 B2; 5c's recorded note 2): the action string and, for a plan-bearing action, the
        /// winning <see cref="MacroAction"/>. Set once per activation (a layered Cast is the decision;
        /// the re-entry after it plays naturally under the same dice), cleared in
        /// <see cref="BeginActivation"/>. With <see cref="ActiveUnit"/> this is what reproduces the
        /// activation through the seam - the fully prescribed line's input.
        /// </summary>
        public string? LastAction { get; private set; }

        public MacroAction? LastMacro { get; private set; }

        /// <summary>
        /// The leaf evaluator the Strategist's search scores positions with, set by the registry
        /// factory when a search is wired over this planner; null for a plain Tactician (no search).
        /// Read by tests to pin which leaf a built profile actually got (#191 C4 dev override).
        /// </summary>
        public Search.IPositionEvaluator? SearchLeaf { get; internal set; }

        /// <summary>
        /// The search behind the activation now being chosen, or null when none ran or it fell back
        /// to the A policy (#191 Phase D). Set by the Strategist's activation resolver and cleared at
        /// the start of every activation; read by the lab exporter, which already holds this planner,
        /// to record what the search weighed (schema v4). Nothing in play reads it.
        /// </summary>
        public Search.SearchResult? LastSearch { get; internal set; }

        /// <summary>The planner's rule evaluator, for board-reading callers beside it (the audit lines).</summary>
        internal RuleEvaluator Evaluator => _evaluator;

        // --- prescription seam (#191 B1 step 5b) ---------------------------------------------------
        // B0's finding 4: a decision injected at the registry/wire boundary BYPASSES the resolver,
        // so BeginActivation never runs and every later request in that activation is answered by a
        // planner that was never told which unit is acting - silent corruption, not a fault. Search
        // therefore prescribes THROUGH the planner: these fields carry the tree edge's decision, the
        // resolvers consume them instead of scoring, and the downstream resolvers (movement, target,
        // wounds, consolidation) play the activation out unchanged.
        //
        // Deliberately NOT cleared by BeginActivation: the unit and the action for one activation are
        // prescribed together, and BeginActivation runs between the two.
        private DataBinding<UnitData>? _prescribedUnit;
        private bool _hasPrescribedAction;
        private string? _prescribedAction;
        private MacroAction? _prescribedMacro;
        // #191 B2 (docs/tactician-b2-design.md sec 4.3): whether the last prescription was CONSUMED
        // or fell through to natural scoring. A fell-through edge silently becomes A's own move, so
        // search must be told - it closes the edge instead of crediting it with an outcome it did
        // not produce. Tracked per level: the unit half is reported by the activation resolver (it
        // owns the match against the engine's offer), the action half by TakePrescribedAction.
        private bool _unitPrescribed;
        private bool _unitHonored;
        private bool _actionPrescribed;
        private bool _actionHonored;

        /// <summary>
        /// Sets the decision the policy must take instead of scoring its own (#191 B1 5b). A null
        /// argument leaves that level unprescribed, so search can steer the activation choice, the
        /// action, or both. <paramref name="macroAction"/> is required for a plan-bearing action
        /// (anything but Cast/Disembark): it is what <see cref="TakePlannedMove"/> hands the movement
        /// resolver and what marks the activation decided for post-move re-entry, so prescribing
        /// such an action without one would leave the planner in a half-state the natural path never
        /// produces. B2's tree edge carries the MacroAction it enumerated, so this costs search
        /// nothing.
        /// </summary>
        public void Prescribe(DataBinding<UnitData>? unit, string? action = null,
            MacroAction? macroAction = null)
        {
            _prescribedUnit = unit;
            _hasPrescribedAction = action != null;
            _prescribedAction = action;
            _prescribedMacro = macroAction;
            _unitPrescribed = unit != null;
            _unitHonored = false;
            _actionPrescribed = action != null;
            _actionHonored = false;
        }

        /// <summary>Drops any pending prescription - the planner scores its own choice again.</summary>
        public void ClearPrescription()
        {
            _prescribedUnit = null;
            _hasPrescribedAction = false;
            _prescribedAction = null;
            _prescribedMacro = null;
            _unitPrescribed = false;
            _actionPrescribed = false;
        }

        /// <summary>
        /// Whether the most recent <see cref="Prescribe"/> was honored in full (#191 B2 sec 4.3): every
        /// prescribed level was consumed by its resolver rather than falling through to natural
        /// scoring. Null when nothing has been prescribed since the last <see cref="ClearPrescription"/>.
        /// Read by the simulation's line driver at the NEXT boundary, when the activation is over.
        /// </summary>
        public bool? LastPrescriptionHonored
        {
            get
            {
                if (!_unitPrescribed && !_actionPrescribed) return null;
                bool honored = (!_unitPrescribed || _unitHonored) && (!_actionPrescribed || _actionHonored);
                if (!honored && global::FDG.Ai.Tactician.Search.SearchTiming.Enabled)
                    global::FDG.Ai.Tactician.Search.SearchTiming.Note(
                        $"not honored: unit {_unitPrescribed}/{_unitHonored} action {_actionPrescribed}/{_actionHonored}"
                        + $" shaken={_activeUnit?.GetValue().Tokens.HasToken(TokenType.Shaken)} onTable={_activeUnit?.GetValue().GetIsOnBattlefield()}");
                return honored;
            }
        }

        /// <summary>
        /// The activation resolver's report on the unit half (#191 B2): it owns the match between the
        /// prescribed unit and the engine's actual offer, so it is the one that knows.
        /// </summary>
        public void ReportPrescribedUnitOutcome(bool honored)
        {
            _unitHonored = honored;
            if (!honored) global::FDG.Ai.Tactician.Search.SearchTiming.Note("unit prescription not honored");
        }

        /// <summary>Whether a prescribed unit or action is still waiting to be consumed.</summary>
        public bool HasPrescription => _prescribedUnit != null || _hasPrescribedAction;

        /// <summary>
        /// The prescribed unit for this activation, consumed (one activation, one prescription), or
        /// null when the activation resolver should score its own pick. The resolver still calls
        /// <see cref="BeginActivation"/> on whatever it returns - that is the whole point of the seam.
        /// </summary>
        public DataBinding<UnitData>? TakePrescribedUnit()
        {
            DataBinding<UnitData>? unit = _prescribedUnit;
            _prescribedUnit = null;
            return unit;
        }

        /// <param name="seeThroughFriendlyUnits">The game's #384 LoS house rule
        /// (<see cref="GameSettings.SeeThroughFriendlyUnits"/>). False (the default game setting)
        /// makes the planner's sight tests count OTHER friendly units' bases as blockers, matching
        /// what the shoot stage will rule from a candidate endpoint.</param>
        public TacticianPlanner(ITableState tableState, RuleEvaluator evaluator,
            Action<string>? decisionLog = null, bool seeThroughFriendlyUnits = false)
        {
            _tableState = tableState;
            _evaluator = evaluator;
            _decisionLog = decisionLog;
            _seeThroughFriendlyUnits = seeThroughFriendlyUnits;
        }

        /// <summary>Called by the activation resolver the moment it picks the unit.</summary>
        public void BeginActivation(DataBinding<UnitData> unit)
        {
            _activeUnit = unit;
            _plan = null;
            _attackChosen = false;
            LastMacroLabel = null;
            LastAction = null;
            LastMacro = null;
            _castAttempts = 0;
            _meleeApproach.Clear();
            _screenLane = null;
            _screenLaneComputed = false;
            _markerContestable.Clear();
            _enemyAltTarget.Clear();
            _enemyProjected.Clear();
            _enemyMaxRange.Clear();
            _ourMaxRange.Clear();
            _posture = null;
            _objectiveRoutes.Clear();
            _enemyRoutes.Clear();
            _enemyFacts.Clear();
            _meleeSelfVsEnemy.Clear();
            _meleeApproachEstimate.Clear();
            _meleeResult.Clear();
            _shotMoralePass.Clear();
            _ownChargedPass.Clear();
            _meleeEnemyVsSelf.Clear();
            _activeReadsClosest = null;
            _enemyReadsClosest.Clear();
            _closestFromEndpoint.Clear();
            _chargeClosest.Clear();
            _profileRange.Clear();
            _chargeOrigins.Clear();
            _chargeModelOrigins.Clear();
            _shotEstimates.Clear();
            _objectiveProjections = null;
            _moveBudgets.Clear();
            _routeGrid = null;
            _ignoresAllTerrain = null;
            _ignoresDifficultTerrain = null;
            _activeShootsAfterMoving = null;
            _activeMayCharge = null;
            _drainAttempted = false;
            _drainTarget = null;
            _advanceLanes = null;
            _jobPlan = null;
            _terrainSnapshot = null;
            _routeBaseRadius = null;
            _scoreEnemies = null;
            _sightSnapshot = null;
            _fireBlockerSet = null;
            _fireBlockers.Clear();
            _activeHasFireableTarget = null;
            _modelReach.Clear();
            _fireShare.Clear();
            _meleeThreatTotal = null;
        }

        /// <summary>
        /// Plans this activation and answers Choose Action. Returns null when the planner has no
        /// claim (no known active unit, or its planned choice is not among the valid options) -
        /// the caller then falls back to solo behavior, never faulting the stage (G3).
        /// </summary>
        public string? ChooseAction(IReadOnlyList<string> validOptions)
        {
            string? action = ChooseActionCore(validOptions);
            // #474 phase 3e: every entry is seen here (the first decision and the re-entries after a move), so
            // this is where the planner learns its unit has gone on to attack - what a post-attack move waits for.
            if (action == ChooseActionStage.SHOOT_CHOICE_NAME || action == ChooseActionStage.CHARGE_CHOICE_NAME)
                _attackChosen = true;
            return action;
        }

        private bool _attackChosen;

        private string? ChooseActionCore(IReadOnlyList<string> validOptions)
        {
            var __probe = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            try
            {
            if (_activeUnit == null) return null;

            // #442 (#429 Spell Drain): a free, layered before-attack ability - taken first, at most once per
            // activation (the attempt latch also guards a target pick that could not complete).
            string? drain = SpellDrainChoice(validOptions);
            if (drain != null) return drain;

            // #191 B1 5b: a prescribed action is the authority for this activation - taken before
            // every scoring branch below, which is what removes the policy-thinking cost from a
            // simulated activation (B0's 165ms). Consumed once: the re-entry calls after a move fall
            // through to the natural post-move branch, exactly as they do in unprescribed play.
            if (_hasPrescribedAction)
            {
                string? prescribed = TakePrescribedAction(validOptions);
                if (prescribed != null) return prescribed;
            }

            // A5-5: an embarked unit's only real choice is Disembark-or-ride. The macro generator
            // has no candidates for an off-table unit, so without this the fallback chain ended in
            // Pass and cargo RODE UNTIL THE TRANSPORT DIED (zero voluntary disembarks in the
            // DE-vs-Orks logs - the whole payload never fought). Get out when the transport has
            // arrived somewhere worth fighting for; keep riding otherwise.
            if (validOptions.Contains(CoreRuleCatalog.DisembarkRuleName) && WantsDisembark())
            {
                RecordDecision(CoreRuleCatalog.DisembarkRuleName, null);
                ForgetBoardMemos();
                return CoreRuleCatalog.DisembarkRuleName;
            }

            // A5: casting is layered - it loops straight back here without ending the activation -
            // so a positive-value cast is taken FIRST whenever the engine offers Cast; the planned
            // action still happens on re-entry. Checked before the post-move branch too, which is
            // what makes an M11 MoveToCast set-up move pay off in the same activation.
            if (validOptions.Contains(ChooseActionStage.CAST_CHOICE_NAME)
                && _castAttempts < MaxCastAttemptsPerActivation
                && BestAffordableCast() != null)
            {
                _castAttempts++;
                RecordDecision(ChooseActionStage.CAST_CHOICE_NAME, null);
                ForgetBoardMemos();
                return ChooseActionStage.CAST_CHOICE_NAME;
            }

            // Post-move re-entry: the plan was played out; shoot if the engine still lets us,
            // otherwise end the activation.
            if (_plan != null)
            {
                // #191 search perf pass 2: a charge plan that was played as its Move (the search
                // prescribes reachable charges that way, see TacticianActionSpace) fights now that the
                // engine offers it. Natural play reaches here with a charge plan only when the unit
                // began adjacent and already fought, and then Charge is no longer offered.
                if (_plan.ActionType == EActionType.Charge
                    && validOptions.Contains(ChooseActionStage.CHARGE_CHOICE_NAME))
                    return ChooseActionStage.CHARGE_CHOICE_NAME;
                if (validOptions.Contains(ChooseActionStage.SHOOT_CHOICE_NAME))
                    return ChooseActionStage.SHOOT_CHOICE_NAME;
                if (validOptions.Contains(ChooseActionStage.PASS_CHOICE_NAME))
                    return ChooseActionStage.PASS_CHOICE_NAME;
                return null;
            }

            // #474: the pruning ranks within a family by this score, so the best candidate always survives.
            var ranked = new Dictionary<MacroAction, float>(ReferenceEqualityComparer.Instance);
            List<MacroAction> candidates = MacroActionGenerator.Enumerate(_evaluator, _tableState, _activeUnit,
                seeThroughFriendlyUnits: _seeThroughFriendlyUnits, rank: c => ranked[c] = Score(c), legacy: Legacy);
            MacroAction? best = null;
            string? bestAction = null;
            float bestScore = float.NegativeInfinity;
            List<(MacroAction Candidate, string Action, float Score)>? scored =
                _decisionLog == null ? null : new();

            foreach (MacroAction candidate in candidates)
            {
                string? action = ActionNameFor(candidate, validOptions);
                if (action == null) continue; // not executable under the currently valid actions

                float score = ranked.TryGetValue(candidate, out float rankedScore) ? rankedScore : Score(candidate);
                scored?.Add((candidate, action, score));
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                    bestAction = action;
                }
            }

            if (scored != null) LogDecision(scored, best, bestAction);
            LogIfStuck(candidates);
            if (best == null || bestAction == null) return null;

            // Hold-and-shoot / pass need no movement; movement plans are cached for the move request.
            if (bestAction == ChooseActionStage.MOVEMENT_CHOICE_NAME
                || bestAction == ChooseActionStage.CHARGE_CHOICE_NAME)
            {
                _plan = best;
            }
            else
            {
                _plan = best; // mark the activation as decided so re-entry shoots/passes
            }

            LastMacroLabel = best.Intent.ToString();
            RecordDecision(bestAction, best);
            return bestAction;
        }
            finally { global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.PlannerChoose, __probe); }
        }

        // The activation's first decision (see LastAction). Later calls in the same activation -
        // the post-move re-entry, a second cast - do not overwrite it.
        private void RecordDecision(string action, MacroAction? macro)
        {
            if (LastAction != null) return;
            LastAction = action;
            LastMacro = macro;
        }

        /// <summary>
        /// Consumes the prescribed action (#191 B1 5b), leaving the planner in exactly the state the
        /// natural <see cref="ChooseAction"/> path would have left it in for that same choice, or
        /// returns null to fall through to natural scoring.
        /// <para>
        /// Two fall-through cases, both G3 discipline (never fault, never half-state): the
        /// prescription has gone STALE (the action is not among the options the engine is currently
        /// offering - a branch the search built against a different situation), or a plan-bearing
        /// action arrived without its MacroAction, which would leave the movement resolver with no
        /// cached move and the re-entry branch undecided.
        /// </para>
        /// </summary>
        private string? TakePrescribedAction(IReadOnlyList<string> validOptions)
        {
            string? action = _prescribedAction;
            MacroAction? macro = _prescribedMacro;
            if (action == null || !validOptions.Contains(action))
            {
                if (global::FDG.Ai.Tactician.Search.SearchTiming.Enabled)
                    global::FDG.Ai.Tactician.Search.SearchTiming.Note(
                        $"fallthrough {action ?? "(none)"}/{macro?.Intent.ToString() ?? "-"}/{macro?.Feasibility.ToString() ?? "-"} vs [{string.Join(",", validOptions)}]");
                return null;
            }

            // Cast is layered - it loops straight back to Choose Action with the activation still
            // undecided - so it carries no plan and leaves LastMacroLabel alone, exactly as the
            // natural cast branch does. The attempt still counts against the livelock guard.
            if (action == ChooseActionStage.CAST_CHOICE_NAME)
            {
                if (_castAttempts >= MaxCastAttemptsPerActivation) return null;
                _hasPrescribedAction = false;
                _prescribedAction = null;
                _prescribedMacro = null;
                _actionHonored = true;
                _castAttempts++;
                RecordDecision(action, null);
                return action;
            }

            // Disembark likewise decides nothing about the activation's plan.
            if (action == CoreRuleCatalog.DisembarkRuleName)
            {
                _hasPrescribedAction = false;
                _prescribedAction = null;
                _prescribedMacro = null;
                _actionHonored = true;
                RecordDecision(action, null);
                return action;
            }

            if (macro == null)
            {
                global::FDG.Ai.Tactician.Search.SearchTiming.Note($"fallthrough {action}: no macro");
                return null;
            }

            _hasPrescribedAction = false;
            _prescribedAction = null;
            _prescribedMacro = null;
            _actionHonored = true;
            _plan = macro;
            LastMacroLabel = macro.Intent.ToString();
            RecordDecision(action, macro);
            return action;
        }

        // #256's stuck detector, filed for #264: when EVERY movement candidate the generator can
        // build nets under an inch, the unit is WEDGED - a walled pocket, a corner funnel, a friendly
        // seal - and the symptom on the table is just a unit that looks passive. Say so, so a game
        // reports this failure class instead of leaving it to be reconstructed from a screenshot.
        private const float StuckMoveInches = 1f;

        private void LogIfStuck(List<MacroAction> candidates)
        {
            if (_decisionLog == null || _activeUnit == null) return;

            UnitData self = _activeUnit.GetValue();
            Position at = Centroid(self);
            bool anyRealMove = candidates.Any(c => c.Intent != EMacroIntent.Hold
                && Distance(at, c.ProjectedCentroid) >= StuckMoveInches);
            if (anyRealMove) return;

            _decisionLog($"stuck {self.Name} at ({at.x:F1},{at.z:F1}): every movement candidate " +
                $"nets < {StuckMoveInches:F0} inch");
        }

        // One block per Choose Action: the winner line, then the full candidate table (score-desc)
        // in the same format the FdgLab analyze command prints, so logs and save dumps read alike.
        private void LogDecision(List<(MacroAction Candidate, string Action, float Score)> scored,
            MacroAction? best, string? bestAction)
        {
            if (_decisionLog == null || _activeUnit == null) return;
            UnitData self = _activeUnit.GetValue();
            Position at = Centroid(self);
            _decisionLog($"plan {self.Name} at ({at.x:F1},{at.z:F1}) -> " +
                (best == null ? "(no claim: solo fallback)" : $"{bestAction} [{best.Intent}]"));
            foreach ((MacroAction k, string action, float score) in scored.OrderByDescending(s => s.Score))
            {
                string target = k.TargetEnemy != null ? $" vs {k.TargetEnemy.Name}"
                    : k.TargetObjective != null
                        ? $" obj({k.TargetObjective.Position.x:F0},{k.TargetObjective.Position.z:F0})"
                        : k.TargetAlly != null ? $" ally {k.TargetAlly.Name}" : "";
                _decisionLog($"  {score,8:F4}  {action,-6} {k.Intent,-18} {k.Feasibility,-13} " +
                    $"end=({k.ProjectedCentroid.x:F1},{k.ProjectedCentroid.z:F1}){target}");
            }
        }

        /// <summary>
        /// The cached move for this unit's DefineMovementPathRequest, or null (fall back to solo).
        /// Cleared on hand-out - each activation moves at most once.
        /// </summary>
        public List<ModelMoveEntry>? TakePlannedMove(DataBinding<UnitData> unit)
        {
            if (_activeUnit == null || _plan == null) return null;
            if (!ReferenceEquals(unit, _activeUnit) && !unit.Reference.Equals(_activeUnit.Reference)) return null;
            if (_plan.Intent == EMacroIntent.Hold) return null;

            List<ModelMoveEntry> move = _plan.Move;
            return move.Count == 0 ? null : move;
        }

        /// <summary>What <see cref="AimActivationStartMove"/> advises for an optional triggered move.</summary>
        public enum ETriggeredMoveAim
        {
            /// <summary>The planner has no say (not this activation's unit, or the activation is already planned):
            /// the caller keeps its own policy.</summary>
            NoClaim,
            /// <summary>The activation's best plan stands where it is (a Hold): decline the move.</summary>
            Stay,
            /// <summary>Move toward <c>Goal</c>, the endpoint the activation's best plan heads for.</summary>
            Toward,
        }

        // The options Choose Action normally offers an unrestricted unit; the pre-plan below scores candidates against
        // these because the real menu does not exist yet at activation start. A charge the engine would not offer is
        // already absent from the candidates (MacroActionGenerator gates on MayDeclare and reach).
        private static readonly string[] PrePlanOptions =
        {
            ChooseActionStage.SHOOT_CHOICE_NAME, ChooseActionStage.MOVEMENT_CHOICE_NAME,
            ChooseActionStage.CHARGE_CHOICE_NAME, ChooseActionStage.PASS_CHOICE_NAME,
        };

        /// <summary>
        /// #442 (#434's activation-time reposition family - Wolfborn, Bounding, Rapid Blink, Nimble, Wave-Step - raised
        /// as an optional triggered move at activation START, before Choose Action): where to spend it. The activation
        /// is planned now, from where the unit stands (the search's prescribed macro when one is pending), and the free
        /// move heads for that plan's endpoint, so the real Choose Action re-plans from a point already that much
        /// further along; a Hold plan stays put. Every activation memo is reset afterwards - the move changes the board
        /// the memos were computed on.
        /// </summary>
        public (ETriggeredMoveAim Kind, Position Goal) AimActivationStartMove(DataBinding<UnitData> unit)
        {
            if (_activeUnit == null || _plan != null) return (ETriggeredMoveAim.NoClaim, default);
            if (!ReferenceEquals(unit, _activeUnit) && !unit.Reference.Equals(_activeUnit.Reference))
                return (ETriggeredMoveAim.NoClaim, default);

            MacroAction? best = _hasPrescribedAction && _prescribedMacro != null ? _prescribedMacro : null;
            if (best == null)
            {
                float bestScore = float.NegativeInfinity;
                var ranked = new Dictionary<MacroAction, float>(ReferenceEqualityComparer.Instance);
                foreach (MacroAction candidate in MacroActionGenerator.Enumerate(_evaluator, _tableState,
                    _activeUnit, seeThroughFriendlyUnits: _seeThroughFriendlyUnits, rank: c => ranked[c] = Score(c), legacy: Legacy))
                {
                    if (ActionNameFor(candidate, PrePlanOptions) == null) continue;
                    float score = ranked.TryGetValue(candidate, out float rankedScore) ? rankedScore : Score(candidate);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = candidate;
                    }
                }
            }

            Position here = Centroid(_activeUnit.GetValue());
            // #442: the engine snapshots charge origins at activation start, BEFORE this move - keep ours from then.
            var origins = new Dictionary<DataReference, float>();
            var modelOrigins = new Dictionary<DataReference, Dictionary<ModelID, float>?>();
            foreach (DataBinding<UnitData> enemy in EnemyBindings(_activeUnit.GetValue().PlayerID))
            {
                origins[enemy.Reference] = ChargeOriginTo(enemy);
                modelOrigins[enemy.Reference] = ChargeModelOriginsTo(enemy);
            }
            BeginActivation(_activeUnit); // the triggered move changes the board every memo above was built on
            foreach (KeyValuePair<DataReference, float> origin in origins) _chargeOrigins[origin.Key] = origin.Value;
            foreach (var origin in modelOrigins) _chargeModelOrigins[origin.Key] = origin.Value;
            if (best == null) return (ETriggeredMoveAim.NoClaim, default);
            if (best.Intent == EMacroIntent.Hold || Distance(here, best.ProjectedCentroid) < 0.5f)
            {
                _decisionLog?.Invoke($"activation-start move {unit.GetValue().Name}: stay ({best.Intent})");
                return (ETriggeredMoveAim.Stay, default);
            }
            _decisionLog?.Invoke($"activation-start move {unit.GetValue().Name}: toward " +
                $"({best.ProjectedCentroid.x:F1},{best.ProjectedCentroid.z:F1}) [{best.Intent}]");
            return (ETriggeredMoveAim.Toward, best.ProjectedCentroid);
        }

        /// <summary>
        /// #480: would a free move cost this unit something - it has not moved this round and a rule it holds (or is
        /// granted) reads <see cref="Rules.Foundation.TokenType.MovedThisRound"/>? The #308 / #479 walk the Moved chip and
        /// the Calculator tick use.
        /// </summary>
        internal bool FreeMoveWouldForfeit(UnitData unit) =>
            !unit.Tokens.HasToken(Rules.Foundation.TokenType.MovedThisRound)
            && TokenReadership.IsReadByAnyRule(unit, Rules.Foundation.TokenType.MovedThisRound, _evaluator.RuleResolver);

        private const int PostAttackDirections = 16;
        private const float PostAttackMinGain = 0.01f;

        /// <summary>
        /// #474 phase 3e: where to spend a free move that comes AFTER the unit's attack (Harassing - up to 3" after
        /// shooting, or after a melee in either role). The attack is over, so every endpoint is scored as a move
        /// that shoots nothing: what is left of <see cref="Score"/> is where the unit STANDS - markers held or
        /// approached, what can shoot or charge it there, cover, next round's firing position. Sixteen directions
        /// at full reach plus the straight line to each marker, against standing still.
        /// <para>#480: also the free move at the END of an activation that attacked nothing (Dash), once the activation
        /// is decided; and with the <see cref="TacticianWeights.PostAttackMove"/> switch off, still for a unit whose free
        /// move would forfeit a "haven't moved" bonus (<see cref="FreeMoveWouldForfeit"/>) - Score prices the forfeit.</para>
        /// <para>Returns null when the planner has no claim (not our unit's finished attack or decided activation - the
        /// caller keeps its fallback), an empty list when nothing beats staying by <see cref="PostAttackMinGain"/>,
        /// otherwise the better endpoints, best first.</para>
        /// </summary>
        public List<Position>? AimPostAttackMove(DataBinding<UnitData> unit, float maxInches)
        {
            if (maxInches <= 0.05f) return null;
            UnitData self = unit.GetValue();
            if (!self.GetIsAlive() || !self.GetIsOnBattlefield()) return null;
            // #480: with the switch off the move goes to the solo fallback - EXCEPT when moving would forfeit something:
            // since OPR 3.6.1 a free move counts as moving (plan D4), so an unmoved unit carrying a rule that reads
            // MovedThisRound (the "haven't moved" defences, Artillery, Entrenched, catalog Shrouding) is aimed here, where
            // Score prices what the move gives up against what it gains, and stays when nothing beats standing still.
            if (TacticianWeights.PostAttackMove <= 0f && !FreeMoveWouldForfeit(self)) return null;
            bool active = _activeUnit != null
                && (ReferenceEquals(unit, _activeUnit) || unit.Reference.Equals(_activeUnit.Reference));
            // Our active unit: only once it has attacked (a free move BEFORE the shot would be aimed blind to the
            // shot). Any other unit of ours is here because a melee it was charged in has just ended.
            // #480: or once its activation is decided (a plan exists) without an attack - the only optional own move
            // left then is the end-of-activation one (Dash), which the solo fallback used to take unconditionally. Since
            // OPR 3.6.1 a free move counts as moving (plan D4), so it now has to beat standing still in Score, which
            // prices what moving forfeits (the "haven't moved" defences, Artillery's / Entrenched's unmoved -1).
            if (active && !_attackChosen && _plan == null) return null;

            // The board has changed since this activation's memos were built (the move, the casualties), and a
            // charged unit was never the active one: score on a fresh activation frame, then put back what the
            // rest of the activation and the exporter read.
            DataBinding<UnitData>? savedActive = _activeUnit;
            var savedPlan = _plan;
            string? savedLabel = LastMacroLabel, savedAction = LastAction;
            MacroAction? savedMacro = LastMacro;
            int savedCasts = _castAttempts;
            bool savedAttack = _attackChosen;
            try
            {
                BeginActivation(unit);
                Position here = Centroid(self);
                MacroAction Standing(Position at) => new(EMacroIntent.SideStep, "post-attack", EActionType.Rush,
                    new List<ModelMoveEntry>(), EFeasibility.Reachable, at);

                float stay = Score(Standing(here));
                var better = new List<(Position Goal, float Score)>();
                void Consider(Position goal)
                {
                    float score = Score(Standing(goal));
                    if (score > stay + PostAttackMinGain) better.Add((goal, score));
                }
                for (int i = 0; i < PostAttackDirections; i++)
                {
                    float angle = MathF.Tau * i / PostAttackDirections;
                    Consider(new Position(here.x + MathF.Cos(angle) * maxInches, here.z + MathF.Sin(angle) * maxInches));
                }
                foreach (ObjectiveProjection projection in Projections())
                {
                    Position marker = projection.Objective.Position;
                    float gap = Distance(here, marker);
                    if (gap < 0.25f) continue;
                    float step = Math.Min(maxInches, gap);
                    Consider(new Position(here.x + (marker.x - here.x) / gap * step,
                        here.z + (marker.z - here.z) / gap * step));
                }

                better.Sort((a, b) => b.Score.CompareTo(a.Score));
                _decisionLog?.Invoke(better.Count == 0
                    ? $"post-attack move {self.Name}: stay ({stay:F3})"
                    : $"post-attack move {self.Name}: ({better[0].Goal.x:F1},{better[0].Goal.z:F1}) " +
                      $"{better[0].Score:F3} over staying {stay:F3}");
                return better.Select(b => b.Goal).ToList();
            }
            finally
            {
                BeginActivation(savedActive ?? unit); // nothing memoised on the pre-move board survives
                _plan = savedPlan;
                LastMacroLabel = savedLabel;
                LastAction = savedAction;
                LastMacro = savedMacro;
                _castAttempts = savedCasts;
                _attackChosen = savedAttack;
            }
        }

        // --- #442 (#429): Spell Drain -----------------------------------------------------------------
        // "Once per activation, before attacking, pick one enemy model within 18" in line of sight, which must take a
        // Morale Test. If failed, it loses 2 spell tokens." Both bots used to skip every before-attack ability; the
        // Tactician now takes a drain-shaped one (MoraleTestThen -> ConsumeToken(SpellTokens)) whenever an enemy it
        // could pick holds tokens it might fail to keep, aimed at the most tokens expected to go.
        private bool _drainAttempted;
        private DataBinding<UnitData>? _drainTarget;

        /// <summary>
        /// The enemy the Tactician picked Spell Drain for this activation, handed to the before-attack target pick
        /// once and then cleared (null: no pending drain - the pick is not ours).
        /// </summary>
        public DataBinding<UnitData>? TakePendingDrainTarget()
        {
            DataBinding<UnitData>? target = _drainTarget;
            _drainTarget = null;
            return target;
        }

        /// <summary>Expected spell tokens a drain of <paramref name="count"/> takes from <paramref name="enemy"/>:
        /// what it holds (capped) times the chance it fails the rule-forced Morale Test.</summary>
        public float ExpectedDrain(DataBinding<UnitData> enemy, int count = 2)
        {
            UnitData unit = enemy.GetValue();
            int held = unit.Tokens.GetTokenCount(TokenType.SpellTokens);
            if (held <= 0) return 0f;
            float pass = TacticalAnalysis.MoralePassChance(_tableState, _evaluator, unit,
                Rules.Foundation.EMoraleTestCause.Other, failureCausesShakenOrRout: false);
            return Math.Min(count, held) * (1f - pass);
        }

        private string? SpellDrainChoice(IReadOnlyList<string> validOptions)
        {
            if (_drainAttempted || _activeUnit == null) return null;
            UnitData self = _activeUnit.GetValue();
            IEnumerable<ResolvedRule> rules = self.RuleDefinitions.Concat(self.Models
                .Where(m => m.GetIsAlive()).SelectMany(m => m.RuleDefinitions));
            foreach (ResolvedRule rule in rules)
            {
                string? option = validOptions.FirstOrDefault(o => o == rule.RequestedName || o == rule.Definition.Name);
                if (option == null) continue;
                foreach (ActivatedAbility ability in rule.Definition.Activated)
                {
                    if (ability.TriggerHook != EHookID.Activation_OnBeforeAttackAction
                        || ability.TargetSelector.TargetAffinity != ETargetAffinity.Foe
                        || ability.Effect is not Effect.MoraleTestThen { OnFailure: Effect.ConsumeToken consume }
                        || consume.TType != TokenType.SpellTokens)
                        continue;

                    DataBinding<UnitData>? best = null;
                    float bestValue = 0.05f; // a free ability, but not one worth a pick that drains nothing
                    foreach (DataBinding<UnitData> enemy in EnemyBindings(self.PlayerID))
                    {
                        if (!SpellValuation.WithinRangeAndSight(_tableState, self, enemy, ability.TargetSelector,
                                _seeThroughFriendlyUnits)) continue;
                        float value = ExpectedDrain(enemy, consume.Count);
                        if (value > bestValue) { bestValue = value; best = enemy; }
                    }
                    if (best == null)
                    {
                        // Asked once per activation: nothing this activation does changes who holds tokens.
                        _drainAttempted = true;
                        _decisionLog?.Invoke($"spell-drain {self.Name}: no enemy in reach holds tokens to lose");
                        continue;
                    }

                    _drainAttempted = true;
                    _drainTarget = best;
                    _decisionLog?.Invoke($"spell-drain {self.Name} -> {best.GetValue().Name} " +
                        $"(expected {bestValue:F2} tokens)");
                    return option;
                }
            }
            return null;
        }

        // --- casting (A5) ---------------------------------------------------------------------------

        /// <summary>
        /// Answers the cast stage's spell picker: the highest-net-value OFFERED spell, never
        /// Cancel - a cancelled pick loops straight back to Choose Action with nothing spent, so
        /// under a deterministic policy it must be unreachable (the forced-Cast livelock class).
        /// Null when the caster or its army is unknown; the solo fallback then picks the first
        /// spell, which also spends tokens and terminates.
        /// </summary>
        public string? ChooseSpell(IReadOnlyList<string> validOptions)
        {
            if (_activeUnit == null) return null;
            ArmyData? army = SpellValuation.ArmyOf(_tableState, _activeUnit.GetValue().PlayerID);
            if (army == null) return null;

            string? bestLabel = null;
            float bestValue = float.NegativeInfinity;
            foreach (string option in validOptions)
            {
                RuntimeSpell? spell = SpellValuation.FindByLabel(army, option);
                if (spell == null) continue; // Cancel, or a label we cannot map back to a spell
                float value = SpellValuation.NetCastValue(_evaluator, _tableState, _activeUnit, spell,
                    _seeThroughFriendlyUnits);
                if (bestLabel == null || value > bestValue)
                {
                    bestValue = value;
                    bestLabel = option;
                }
            }
            return bestLabel;
        }

        /// <summary>
        /// Answers one "Choose target for {spell} ({k} of up to {N})" pick with the highest-value
        /// option. A null <paramref name="choice"/> with a true return is a deliberate cancel -
        /// only ever once the spell's minimum target count is met, because cancelling earlier
        /// aborts the whole cast UNSPENT and Choose Action would re-plan the same cast forever.
        /// False = no claim (unparseable instructions, unknown spell); caller falls back to solo.
        /// </summary>
        public bool TryChooseSpellTarget(string instructions,
            IReadOnlyList<SelectionRequest<UnitData>.ValidOption> options,
            out DataBinding<UnitData>? choice)
        {
            choice = null;
            if (_activeUnit == null || options.Count == 0) return false;

            const string prefix = "Choose target for ";
            if (!instructions.StartsWith(prefix, StringComparison.Ordinal)) return false;
            int suffixStart = instructions.LastIndexOf(" (", StringComparison.Ordinal);
            if (suffixStart <= prefix.Length) return false;
            string spellName = instructions[prefix.Length..suffixStart];
            string suffix = instructions[(suffixStart + 2)..];
            int ofIndex = suffix.IndexOf(" of up to ", StringComparison.Ordinal);
            if (ofIndex < 0 || !int.TryParse(suffix[..ofIndex], out int pickIndex)) return false;

            ArmyData? army = SpellValuation.ArmyOf(_tableState, _activeUnit.GetValue().PlayerID);
            RuntimeSpell? spell = army == null ? null : SpellValuation.FindByName(army, spellName);
            if (spell == null) return false;

            PlayerID us = _activeUnit.GetValue().PlayerID;
            DataBinding<UnitData>? best = null;
            float bestValue = float.NegativeInfinity;
            foreach (SelectionRequest<UnitData>.ValidOption option in options)
            {
                bool friendly = SpellValuation.IsFriendlyTo(
                    _tableState, us, option.Option.GetValue().PlayerID);
                float value = SpellValuation.TargetValue(
                    _evaluator, _activeUnit, spell, option.Option, friendly, _tableState);
                if (best == null || value > bestValue)
                {
                    bestValue = value;
                    best = option.Option;
                }
            }

            // Extra targets only while they ADD value; stopping is only legal past the minimum.
            if (pickIndex > Math.Max(1, spell.Target.MinCount) && bestValue <= 0f) return true;
            choice = best;
            return true;
        }

        /// <summary>
        /// #197 Surprise Attack: which enemy the first-activation hit pool should fall on. Scored the
        /// same way <see cref="SpellValuation.TargetValue"/> scores a damage spell - the FRACTION of the
        /// target's remaining wounds the burst is expected to remove, weighted by what the target is
        /// worth - so a burst that wipes a small elite beats one that scratches a big cheap block.
        ///
        /// <para>Deliberately simple: no positional or objective context, no "save it for later" (the
        /// burst is mandatory and this is the only activation it can happen on). The pool's config is
        /// read off the ACTIVE unit's own rule, since a burst can only be resolving during its bearer's
        /// activation; false (fall back to the solo bot's first option) if it cannot be found.</para>
        /// </summary>
        public bool TryChooseBurstTarget(string instructions,
            IReadOnlyList<SelectionRequest<UnitData>.ValidOption> options,
            out DataBinding<UnitData>? choice)
        {
            choice = null;
            if (_activeUnit == null || options.Count == 0) return false;
            if (!instructions.StartsWith(SurpriseAttackStage.PICK_INSTRUCTION_PREFIX, StringComparison.Ordinal))
                return false;

            string ruleName = instructions[SurpriseAttackStage.PICK_INSTRUCTION_PREFIX.Length..];
            if (!TryFindPool(ruleName, out Effect.DealPooledHits? pool, out int diceCount)) return false;

            DataBinding<UnitData>? best = null;
            float bestValue = float.NegativeInfinity;
            foreach (SelectionRequest<UnitData>.ValidOption option in options)
            {
                UnitData candidate = option.Option.GetValue();
                AttackEstimate estimate = CombatMath.EstimatePooledHits(_evaluator, _activeUnit,
                    option.Option, ruleName, diceCount, pool!.SuccessThreshold, pool.ArmorPenetration);

                float fraction = Math.Min(1f, estimate.ExpectedWounds / Math.Max(1f, candidate.RemainingWounds));
                float value = fraction * TacticalAnalysis.UnitValue(candidate) / 100f;
                if (best == null || value > bestValue)
                {
                    bestValue = value;
                    best = option.Option;
                }
            }

            choice = best;
            return true;
        }

        /// <summary>
        /// The active unit's pooled-hit ability, with its dice count resolved against the bearing rule's
        /// arguments (Surprise Attack(5) -> 5). Matches the rule the prompt names; falls back to the only
        /// pooled-hit rule the unit carries when the name does not match, so a display-name change cannot
        /// silently downgrade the AI to first-option picking. Scans models too - a joined hero keeps its
        /// rules on its own model (#093).
        /// </summary>
        private bool TryFindPool(string ruleName, out Effect.DealPooledHits? pool, out int diceCount)
        {
            pool = null;
            diceCount = 0;
            if (_activeUnit == null) return false;

            IUnit bearer = _activeUnit.GetValue();
            var found = new List<(ResolvedRule Rule, Effect.DealPooledHits Pool)>();

            foreach (ResolvedRule rule in bearer.RuleDefinitions
                         .Concat(bearer.Models.Where(model => model.GetIsAlive())
                             .SelectMany(model => model.RuleDefinitions)))
            {
                foreach (ActivatedAbility ability in rule.Definition.Activated)
                {
                    if (ability.Effect is Effect.DealPooledHits pooled)
                    {
                        found.Add((rule, pooled));
                    }
                }
            }

            if (found.Count == 0) return false;

            (ResolvedRule Rule, Effect.DealPooledHits Pool) match = found
                .FirstOrDefault(entry => string.Equals(entry.Rule.RequestedName, ruleName,
                    StringComparison.OrdinalIgnoreCase));
            if (match.Pool == null)
            {
                if (found.Count > 1) return false;
                match = found[0];
            }

            pool = match.Pool;
            diceCount = match.Pool.DiceCount.Resolve(new RuleInvocation(Hook: null, bearer,
                match.Rule.Arguments, Definition: match.Rule.Definition));
            return diceCount > 0;
        }

        // A5-5 disembark timing: the transport has ARRIVED when a marker we do not own outright,
        // or an enemy the cargo would beat in melee, is within the cargo's reach after the 6"
        // placement. Otherwise keep riding (M12 DeliverCargo is still driving the boat there).
        private bool WantsDisembark()
        {
            UnitData self = _activeUnit!.GetValue();
            DataBinding<UnitData>? transport = null;
            if (Rules.Dispatch.TransportUtilities.GetTransportId(self) is UnitID transportId)
            {
                foreach (DataBinding<UnitData> friendly in FriendlyBindings(self.PlayerID))
                    if (friendly.GetValue().ID == transportId) { transport = friendly; break; }
            }
            if (transport == null) return true; // no live transport to ride: get out
            Position here = Centroid(transport.GetValue());

            // A5-6 (Chris): if the boat could lose half its remaining wounds to a single enemy
            // activation, bail NOW - a transport destroyed with cargo inside spills it out Shaken.
            float incoming = 0f;
            foreach (DataBinding<UnitData> enemyBinding in EnemyBindings(self.PlayerID))
            {
                UnitData enemy = enemyBinding.GetValue();
                float d = Distance(here, Centroid(enemy));
                float theirReach = Math.Max(1f, d - BudgetsOf(enemyBinding).Advance);
                // #365: no sight discount on a THREAT (see MoveCoverHabit) - the shooter moves
                // before it shoots, so a wall between us and where it stands right now is not
                // protection, and a bail-out decision is exactly where optimism gets a boat killed.
                incoming = Math.Max(incoming, CombatMath.EstimateShooting(_evaluator, enemyBinding,
                    transport, new AttackContext(theirReach, AttackerMoved: true)).ExpectedWounds);
                // #355: an impact-only enemy can still charge this transport.
                if (ChargeContactRules.CanFightInMelee(enemy) && TacticalAnalysis.MayCharge(enemy, _evaluator)
                    && MeleeReachOf(enemyBinding, transport.GetValue()) >= d - 1f)
                {
                    incoming = Math.Max(incoming, CombatMath.EstimateMelee(_evaluator, enemyBinding,
                        transport, chargeOriginInches: TacticalAnalysis.ChargeOriginDistance(_tableState, enemy,
                            transport.GetValue())).AttackerAttack.ExpectedWounds);
                }
            }
            if (incoming >= TacticianWeights.TransportEvacuationFraction
                    * transport.GetValue().RemainingWounds)
                return true;

            const float placementInches = 6f;
            float cargoReach = placementInches + BudgetsOf(_activeUnit!).Advance;

            foreach (ObjectiveProjection projection in Projections())
            {
                bool ours = TacticalAnalysis.IsProjectedOwnerAllied(
                    _tableState, projection, self.PlayerID); // #296: team-owned = ours
                if (!ours && Distance(here, projection.Objective.Position)
                        <= cargoReach + TacticalAnalysis.ObjectiveSeizureRadiusInches)
                    return true;
            }

            // #355: cargo that can only ram still has a reason to disembark for a charge.
            if (ChargeContactRules.CanFightInMelee(self))
            {
                foreach (DataBinding<UnitData> enemyBinding in EnemyBindings(self.PlayerID))
                {
                    (float margin, float reach) = MeleeApproachAgainst(enemyBinding);
                    if (margin <= 0f) continue;
                    if (Distance(here, Centroid(enemyBinding.GetValue())) <= placementInches + reach)
                        return true;
                }
            }
            return false;
        }

        // The best strictly-positive-value spell the unit can afford right now, or null. The
        // engine gates the Cast option on ITS eligibility (affordable + legal target), so this
        // only decides whether casting is WORTH it.
        private RuntimeSpell? BestAffordableCast()
        {
            UnitData self = _activeUnit!.GetValue();
            ArmyData? army = SpellValuation.ArmyOf(_tableState, self.PlayerID);
            if (army == null) return null;

            int tokens = SpellPurse.Available(_tableState, _evaluator, self);
            RuntimeSpell? best = null;
            float bestValue = 0f; // strictly positive expected value required to bother
            foreach (RuntimeSpell spell in army.Spells)
            {
                if (spell.Threshold <= 0 || spell.Threshold > tokens) continue;
                float value = SpellValuation.NetCastValue(_evaluator, _tableState, _activeUnit!, spell,
                    _seeThroughFriendlyUnits);
                if (value > bestValue)
                {
                    bestValue = value;
                    best = spell;
                }
            }
            return best;
        }

        // --- scoring --------------------------------------------------------------------------------

        /// <summary>
        /// The A4-2 greedy score (plan sec. 8): value-weighted damage dealt from the candidate's
        /// endpoint, minus expected retaliation onto that endpoint, plus the objective-control delta.
        /// Weights live in TacticianWeights; tuning is benchmark-driven and recorded.
        /// </summary>
        public float Score(MacroAction candidate)
        {
            UnitData self = _activeUnit!.GetValue();
            Position end = candidate.ProjectedCentroid;
            Position now = Centroid(self);
            // #425: a unit that may not declare a Charge (Cumbersome) earns no approach credit for one.
            bool meleeCapable = self.GetMeleeWeapons().Count > 0 && ActiveMayCharge();

            float offense = 0f;
            float retaliation = 0f;
            float approach = 0f;
            float projectedThreat = 0f;
            float firingPosition = 0f;
            float ownAdvance = Math.Max(1f, BudgetsOf(_activeUnit).Advance);
            // #365 Tier 1: two opposing signals, each normalised against its OWN kind of threat.
            // Sharing a denominator was wrong (Chris): under a heavy melee threat that reaches every
            // candidate alike, melee mass in the denominator diluted - and clamping at zero outright
            // destroyed - the shooting-cover signal, so the unit stopped caring which side of the
            // corridor it got shot from over a charge it could not avoid either way. Normalised
            // apart, a melee threat that is equal everywhere is a constant and cancels in the argmax,
            // which is exactly what an unavoidable threat should do.
            float shootingTotal = 0f;
            float shootingBlocked = 0f;
            float meleeReaching = 0f;
            float focus = 0f; // #191 plan layer: every reply that reaches the endpoint, summed
            // #459: does this candidate move the unit at all? MovementStage stamps MovedThisRound only for a path
            // longer than 0" (#333 / #425 D4), so a Hold and a zero-length plan both leave the unit "unmoved".
            bool candidateMoves = candidate.Intent != EMacroIntent.Hold && Distance(now, end) > 0.0001f;
            foreach (DataBinding<UnitData> enemyBinding in ScoreEnemies(self.PlayerID))
            {
                UnitData enemy = enemyBinding.GetValue();
                EnemyFacts facts = FactsOf(enemyBinding);
                Position enemyPos = facts.Centroid;
                float endDistance = Distance(end, enemyPos);
                // One centroid-to-centroid sight test per (candidate x enemy), shared by the two
                // things that need it: the offense term (a fact - can we shoot from here) and the
                // #365 cover share (a habit - is this endpoint shadowed from that gun).
                bool hasLane = LineOfSightUtilities.HasLineOfSight(end, enemyPos, SightSnapshot());

                if (candidate.Intent == EMacroIntent.ChargeToContact
                    && candidate.ActionType == EActionType.Charge
                    && candidate.TargetEnemy != null && ReferenceEquals(candidate.TargetEnemy, enemy)
                    && candidate.Feasibility == EFeasibility.Reachable)
                {
                    MeleeEstimate melee = MeleeSelfVs(enemyBinding);
                    // A5-8 (Chris): a landed charge also degrades the target's next volley (it
                    // still shoots on its own activation - with fewer guns and chargers in the
                    // way), so tying up a shooter earns a tarpit bonus on top of the exchange.
                    // #474 phase 3a: and its RESULT - the loser's Morale Test (Rout at half strength, else Shaken).
                    offense = Math.Max(offense,
                        ValueFraction(melee.AttackerAttack.ExpectedWounds, enemy)
                        - ValueFraction(melee.DefenderReturn.ExpectedWounds, self)
                        + TacticianWeights.ChargeTarpitPerWound * TacticalAnalysis.RangedOutputWounds(enemy)
                        + MeleeResultValue(enemyBinding));
                }
                else if (CanShootAfter(candidate))
                {
                    // #363: centroid-to-centroid sight test against Blocking terrain. The shoot
                    // stage's gate is per-model (and counts enemy bases as blockers), so this is an
                    // approximation - but its errors are the cheap kind: a marginal per-model shot
                    // may be undervalued, while the phantom volley through a wall (the failure that
                    // walked units into wall shadows expecting a shot) can no longer be credited.
                    // Indirect weapons keep their value - the estimate exempts them per weapon.
                    //
                    // #474: the lane is asked per MODEL, not once for the centroid. A whole-unit volley was being
                    // credited to a unit with one or two rifles on the target as long as its centroid had a
                    // lane, which made standing in a corner out-score walking to an objective (2026-11-11
                    // replay, R1 Warriors: 0.316 for a volley 1-2 of 7 rifles could take). The volley is scaled
                    // by the share of gun-carrying models with a target model in range and sight, the formation
                    // carried rigidly to the candidate's endpoint (FireShare). Hold and moves are priced by the
                    // SAME test on purpose: pricing only the Hold per model left a 1.5" shuffle with the full
                    // centroid volley as the top candidate.
                    bool attackerMoved = candidate.Intent != EMacroIntent.Hold;
                    // #480: is this enemy our closest valid target from the endpoint (per weapon, the formation carried
                    // rigidly, as FireShare)? Only for a unit whose rules read it (Brutal, Havocbound, a Versatile pick).
                    AttackEstimate shot = ShotEstimate(_activeUnit, enemyBinding, enemyBinding, incoming: false,
                        new AttackContext(Math.Max(1f, endDistance), AttackerMoved: attackerMoved,
                            IsClosestTarget: OurShotIsClosest(enemyBinding, end.x - now.x, end.z - now.z, attackerMoved)));
                    // #442 (#434 Hazardous): a volley that wounds its own shooters is worth that much less.
                    float volley = ValueFraction(shot.ExpectedWounds, enemy) - ValueFraction(shot.ExpectedSelfWounds, self);
                    // The per-model pass is only paid for when the range gate left something to scale.
                    if (shot.ExpectedWounds > 0f)
                    {
                        float share = FireShare(enemyBinding, end.x - now.x, end.z - now.z, attackerMoved);
                        volley *= share;
                        // #474 phase 3c: and the Morale Test the volley forces at half strength.
                        if (TacticianWeights.ShootingMorale != 0f && share > 0f)
                            volley += TacticianWeights.ShootingMorale * ShootingBreakShare(enemy,
                                    shot.ExpectedWounds * share, ShotMoralePass(enemyBinding, Math.Max(1f, endDistance)))
                                * TacticalAnalysis.UnitValue(enemy) / 100f;
                    }
                    offense = Math.Max(offense, volley);
                }

                // #474 slice 2b (Chris): the firing position the endpoint is, NEXT round. The offense term above
                // pays only for the volley taken this activation, so a move that shoots nothing now was worth
                // nothing as a shooting move however good the ground it reached. This is the mirror of the
                // arriving-pressure forecast below: our best volley from the endpoint against where this enemy
                // is projected to stand (a rush step toward a marker it does not own, or toward us - so ground
                // that covers a contested marker pays through the same projection). Full inside our range,
                // ramping to zero over one of our own advances beyond it. Unlike the threat forecast it IS
                // sight-gated (one centroid line to the projected position): the enemy moves, the wall does
                // not, and without the gate a wall shadow facing a gunline read as a firing position (#363's
                // phantom volley again; TacticianLineOfSightTests caught it). Paid to every candidate, the
                // Hold included, so it compares endpoints.
                float ourRange = OurMaxRangeAgainst(enemyBinding);
                if (ourRange > 0f)
                {
                    Position setupTarget = ProjectedEnemyPosition(enemyBinding);
                    float setupDistance = Distance(end, setupTarget);
                    float setupRamp = ArrivalRamp(setupDistance - ourRange, ownAdvance);
                    if (setupRamp > 0f && LineOfSightUtilities.HasLineOfSight(end, setupTarget, SightSnapshot()))
                    {
                        AttackEstimate setup = ShotEstimate(_activeUnit, enemyBinding, enemyBinding, incoming: false,
                            new AttackContext(Math.Max(1f, Math.Min(setupDistance, ourRange)),
                                AttackerMoved: setupDistance > ourRange));
                        firingPosition = Math.Max(firingPosition, setupRamp
                            * (ValueFraction(setup.ExpectedWounds, enemy) - ValueFraction(setup.ExpectedSelfWounds, self)));
                    }
                }

                // Approach value (#191 A4 gate fix - the mechanism behind the two failed gates:
                // greedy one-step scoring gave melee units outside charge reach no reason to close).
                // Closing toward a PROFITABLE charge is worth part of the exchange margin we'd get
                // on arrival, scaled by how much of the remaining charge gap this move closes.
                // Zero once the enemy is already in reach - the real charge candidate scores there.
                if (meleeCapable)
                {
                    (float margin, float reach) = MeleeApproachAgainst(enemyBinding);
                    // #264 issue 1, the MELEE half (slice 1 fixed the objective half and deferred
                    // this one): WALKING distance, not straight-line. Behind a large impassible
                    // piece the two diverge by the whole detour, and a correct first leg can
                    // LENGTHEN the straight-line gap - so the single term that pays a melee unit
                    // for crossing the table paid zero exactly when the crossing was hardest, and
                    // retreat/hold won the argmax by default.
                    (List<Position> route, List<ITerrain> routeTerrain, float routeRadius) =
                        RouteToEnemy(now, enemyBinding, enemyPos);
                    float routeLength = RouteMetrics.Length(route);
                    // Only a real DETOUR switches the measure. With a clear lane the route IS the
                    // straight segment, and there straight-line distance is the EXACT answer while
                    // RemainingFrom's project-onto-the-route approximation is not - it charges
                    // lateral displacement as distance not closed, so a flanking step reads as a
                    // wasted one. (RemainingFrom exists to avoid an A* per candidate; it is worth
                    // its error only where the detour it approximates actually exists.) Gating here
                    // keeps this slice strictly additive: scoring is untouched wherever no
                    // impassible piece stands between the unit and its target - measured, not
                    // assumed, by the bit-identical no-terrain benchmark in the ledger.
                    bool detours = routeLength > Distance(now, enemyPos) + 0.01f;
                    float gapNow = (detours ? routeLength : Distance(now, enemyPos)) - reach;
                    if (margin > 0f && gapNow > 1f)
                    {
                        float gapEnd = Math.Max(0f, (detours
                            ? RouteMetrics.RemainingFrom(route, end, routeTerrain, routeRadius)
                            : endDistance) - reach);
                        // A5-6 (Chris): charging beats being charged. No credit for walking INSIDE
                        // the enemy's own threat reach (charge budget + the 3" melee cylinder,
                        // +1.5" centroid slack) - the approach stages at their line and takes the
                        // charge on OUR next activation instead of eating theirs.
                        // The stage gap stays a STRAIGHT-line quantity: it models weapon threat,
                        // which does not walk around walls. Clamping a route gap from below with it
                        // is conservative in the right direction - route distance is never shorter
                        // than straight-line, so the floor can only hold the approach back.
                        if (facts.HasMelee)
                        {
                            // #480: a move (an approach always is one) forfeits our "haven't moved" charge debuffs.
                            float stageGap = Math.Max(0f, facts.ThreatReachFor(candidateMoves) + 1.5f - reach);
                            gapEnd = Math.Max(gapEnd, Math.Min(stageGap, gapNow));
                        }
                        approach = Math.Max(approach,
                            margin * Math.Clamp((gapNow - gapEnd) / gapNow, 0f, 1f));
                    }
                }

                // What the enemy could do to us at the endpoint next activation (their advance included).
                // #365: priced THROUGH terrain. This shooter moves before it shoots, so a wall
                // between the endpoint and where it stands right now is not protection - crediting
                // it here is what made wall shadows read as safe (#363 facet 3, replaced).
                float theirReach = Math.Max(1f, endDistance - facts.Advance);
                // #459: a candidate that moves the unit will have stamped MovedThisRound by the time this fire
                // arrives, so the estimate prices us as moved (Artillery's unmoved -1 is forfeit); a Hold - or a
                // plan whose endpoint is where we stand, which the stage does not stamp (#333) - reads the live
                // token. Fixes the #442 D9 undervaluation of moving an artillery piece. #480: the same for every 3.6.1
                // "haven't moved" rule (they read the same token), and the enemy's closest-target arms price when we
                // would be ITS closest valid target there.
                bool? weMoved = candidateMoves ? true : null;
                AttackEstimate incoming = ShotEstimate(enemyBinding, _activeUnit, enemyBinding, incoming: true,
                    new AttackContext(theirReach, AttackerMoved: true, DefenderMoved: weMoved,
                        IsClosestTarget: WeAreItsClosest(enemyBinding, end, EnemyMaxRangeAgainstUs(enemyBinding, weMoved))));
                float incomingValue = ValueFraction(incoming.ExpectedWounds, self);

                // Melee threat: if they can charge the endpoint (charge + 3" melee cylinder),
                // count their melee margin too.
                // #442: priced with the charge launched from where the enemy stands to this endpoint, so the charge
                // arms (our Changebound's -1, its Ferocious) price; the cover habit's share below keeps the
                // endpoint-independent, origin-free estimate its denominator (MeleeThreatTotal) is built from.
                // #480: a moving candidate is charged as moved - its reach against us without our Melee Shrouding /
                // Darkborn -2", its swings without our Guarded / Changebound bonuses, our Morale without Hive Bond's +1 -
                // and with its closest-target arms when we would be its closest valid target there.
                float threatReach = facts.ThreatReachFor(candidateMoves);
                bool canChargeEndpoint = threatReach >= endDistance - 1f && facts.HasMelee;
                bool chargedAtClosest = canChargeEndpoint && WeAreItsClosest(enemyBinding, end, threatReach);
                float meleeThreat = canChargeEndpoint
                    ? 0.5f * (ValueFraction(MeleeEnemyVs(enemyBinding,
                        ApproxEdgeGap(endDistance, enemyBinding), chargedAtClosest, weMoved).AttackerAttack.ExpectedWounds, self)
                        + ChargedResultValue(enemyBinding, ApproxEdgeGap(endDistance, enemyBinding), chargedAtClosest, weMoved))
                    : 0f;
                float meleeHabit = canChargeEndpoint
                    ? 0.5f * ValueFraction(MeleeEnemyVs(enemyBinding, 0f).AttackerAttack.ExpectedWounds, self)
                    : 0f;

                // #365 Tier 1, the wall-hugging reflex. Two coarse signals in one currency, both
                // weighted by threat TO US (so a tank's AP4 Deadly(3) pair dominates when we are the
                // tank, and ten little guys dominate when we are infantry - existence is not threat):
                //
                //   + shooting we are SHADOWED from   - a wall is worth something against bullets
                //   - melee that can REACH us         - and nothing at all against swords
                //
                // The melee half is Chris's corridor: without it the habit would happily pick the
                // covered side of a corridor and walk into a pack of swordsmen, because retaliation
                // takes a MAX over enemies and so barely distinguishes "shot at" from "charged".
                // Deliberately crude - reach, with no attempt to decide whether terrain makes the
                // charge safe (that is #364, and over-fearing is the safe direction).
                //
                // Skipped for the engaged target (exposure to the unit we came to fight is CHOSEN,
                // and retaliation already charges for it) and for an enemy we would happily charge -
                // its melee is an opportunity, not a threat, the same exemption the projected-melee
                // branch below makes for a staged charge.
                if (!ReferenceEquals(candidate.TargetEnemy, enemy))
                {
                    bool wantThatFight = meleeThreat > 0f && MeleeApproachAgainst(enemyBinding).Margin > 0f;
                    if (!wantThatFight) meleeReaching += meleeHabit;
                    shootingTotal += incomingValue;
                    if (!hasLane) shootingBlocked += incomingValue;
                }

                incomingValue = Math.Max(incomingValue, meleeThreat);
                // One-ply reply (#191, replaces the 2026-07-11 per-sharer dilution): this enemy's
                // volley lands on ONE target per activation, and it picks that target
                // adversarially - so what we pay is our share of its best reply, not a headcount
                // discount. ours/(ours + best-alternative) generalizes the old divisor: alone we
                // pay full price, behind a fatter target we pay near the floor, and a juicy unit
                // can no longer hide behind chaff that a count-based dilution priced the same.
                if (incomingValue > 0f)
                {
                    float alt = BestAlternativeTargetValue(enemyBinding);
                    float share = Math.Max(TacticianWeights.RetaliationShareFloor,
                        incomingValue / (incomingValue + alt));
                    retaliation = Math.Max(retaliation, incomingValue * share);
                    // #191 plan layer: the term above charges the single worst reply. An endpoint three
                    // enemies reach is paid for three times; one that has already activated this round
                    // replies only after we could have moved again, so it counts half.
                    if (Plan != null)
                        focus += incomingValue * share
                            * (enemy.Tokens.HasToken(global::FDG.Rules.Foundation.TokenType.ActivatedThisRound) ? 0.5f : 1f);
                }
                // Arriving pressure (#191 idea 2): an enemy too far to answer THIS round prices
                // nothing above, but one projected rush can put the endpoint inside its threat
                // NEXT round. Only enemies the current term ignored are priced (no double count),
                // at the low MoveProjectedThreat weight - a forecast, not a threat in being.
                // Projected melee from an enemy we would happily charge (positive margin) is an
                // opportunity, not a threat - the staged charge must not be penalized for
                // standing its ground.
                else
                {
                    Position projected = ProjectedEnemyPosition(enemyBinding);
                    float projDistance = Distance(end, projected);
                    float enemyAdvance = facts.Advance;
                    float projReach = Math.Max(1f, projDistance - enemyAdvance);
                    // #389 option 2: the band edge is a RAMP, not a cliff. This is a forecast two
                    // moves out - an endpoint 2" beyond the projected reach is arrived at half an
                    // advance later, not never. The hard zero here let a lateral slide whose
                    // endpoint sat just outside the band bank a ~3x "safety" discount over a
                    // clipped forward stub just inside it (the WarriorSistersMovedLaterally
                    // argmax), so the forecast now decays linearly over one more enemy advance.
                    // Inside the band nothing changes (the estimate runs at projReach as before).
                    float maxRange = EnemyMaxRangeAgainstUs(enemyBinding);
                    float shootRamp = ArrivalRamp(projReach - maxRange, enemyAdvance);
                    float projValue = maxRange <= 0f || shootRamp <= 0f ? 0f
                        // #365: no sight gate - this is a forecast two moves out, where a boolean
                        // about today's geometry is worth even less than it is for retaliation.
                        : shootRamp * ValueFraction(ShotEstimate(enemyBinding, _activeUnit, enemyBinding,
                                incoming: true, new AttackContext(Math.Max(1f, Math.Min(projReach, maxRange)),
                                    AttackerMoved: true))
                            .ExpectedWounds, self);
                    // The MELEE forecast keeps its hard edge deliberately: unlike a range band, the
                    // charge arc is a categorical boundary - outside it the enemy cannot charge
                    // next activation at all - and Chris's corridor pin (#365,
                    // TacticianCoverHabitTests) depends on stepping just outside it being worth
                    // something. Ramping it eroded exactly that.
                    if (facts.HasMelee
                        && MeleeApproachAgainst(enemyBinding).Margin <= 0f
                        && facts.ThreatReach >= projDistance - 1f)
                    {
                        projValue = Math.Max(projValue, 0.5f * (ValueFraction(
                            MeleeEnemyVs(enemyBinding, ApproxEdgeGap(projDistance, enemyBinding))
                                .AttackerAttack.ExpectedWounds, self)
                            + ChargedResultValue(enemyBinding, ApproxEdgeGap(projDistance, enemyBinding))));
                    }
                    projectedThreat = Math.Max(projectedThreat, projValue);
                }
            }

            float objectiveDelta = ObjectiveDelta(self, candidate);
            float objectiveApproach = ObjectiveApproach(now, end);
            // A5-4: markers matter most when the round about to score is the last one; early
            // rounds, attrition buys the endgame (a marker held in a horde's path is lost later).
            float urgency = ObjectiveUrgency(_tableState.Progress.RoundCount ?? 1,
                _tableState.Progress.TotalRounds);

            // Risk posture (#191 idea 3): behind on projected markers late, risks get cheaper
            // and flips more valuable - the losing side must buy variance; ahead, retaliation
            // prices UP by the same slope and the lead is protected. The objective boost is
            // behind-only: being ahead is no reason to stop playing the markers.
            float screenValue = ScreenValue(end);
            float posture = Posture();
            float riskScale = 1f - TacticianWeights.PostureRetaliationRelief * posture;
            float objectiveScale = 1f + TacticianWeights.PostureObjectiveBoost * Math.Max(0f, posture);

            // #365 Tier 1: (share of enemy GUNS we are shadowed from) - (share of enemy SWORDS that
            // can reach us). Each in [0, 1], so the habit is in [-1, 1] and its magnitude is capped at
            // MoveCoverHabit - which is what makes "the habit never outranks the goal" a property
            // rather than a hope. Deliberately NOT posture- or risk-scaled: it is a habit, priced the
            // same whether we are ahead or behind.
            float meleeTotal = MeleeThreatTotal();
            float coverShare = (shootingTotal > 0f ? shootingBlocked / shootingTotal : 0f)
                             - (meleeTotal > 0f ? meleeReaching / meleeTotal : 0f);

            // #474: each weighted, signed term is named so `fdglab analyze --terms` can print why a candidate
            // scored what it did (LastScoreTerms). The sum is evaluated in the original order.
            float offenseTerm = TacticianWeights.MoveDamage * offense;
            float retaliationTerm = -(riskScale * TacticianWeights.MoveRetaliation * retaliation);
            float projectedThreatTerm = -(riskScale * TacticianWeights.MoveProjectedThreat * projectedThreat);
            float firingPositionTerm = TacticianWeights.MoveFiringPosition * firingPosition;
            float coverTerm = TacticianWeights.MoveCoverHabit * coverShare;
            float objectiveTerm = objectiveScale * urgency * TacticianWeights.MoveObjective * objectiveDelta;
            // A5-8: the gradient is deadline-scaled per objective INSIDE ObjectiveApproach.
            float objectiveApproachTerm = objectiveScale * TacticianWeights.MoveObjectiveApproach * objectiveApproach;
            float approachTerm = TacticianWeights.MoveApproach * approach;
            float screenTerm = TacticianWeights.MoveScreen * screenValue;
            // #359: ending on the advance lane of a friendly that has not activated yet is
            // the wall the rear ranks halve their moves against; clearing it is what the M13
            // SideStep candidates are for. Endpoint-only, so it compares candidates - the
            // screen credit and marker deltas above outbid it whenever standing is real work.
            float laneBlockTerm = -(TacticianWeights.MoveLaneBlock * LaneBlockValue(end));
            // #442 (#446): ending in Dangerous terrain costs a full-pool test (one die per wound to destroy the
            // unit, each 1 a wound) at the START of the next activation - a certain cost, so it is not
            // posture-scaled, and (#466) priced at its own weight rather than the discounted retaliation
            // one: the enemy may not shoot, the mire always bites. Flying / Aircraft are exempt.
            float dangerousTerm = -(TacticianWeights.MoveDangerousTerrain * DangerousEndCost(candidate));
            // #191 plan layer (off unless Plan is set): the unit's job, and the replies beyond the worst one.
            float jobTerm = 0f, focusTerm = 0f;
            if (Plan != null)
            {
                jobTerm = Plan.PriorWeight * JobProgress(now, end);
                focusTerm = -(riskScale * Plan.FocusWeight * TacticianWeights.MoveRetaliation
                    * Math.Max(0f, focus - retaliation));
            }

            float substantive = offenseTerm + retaliationTerm + projectedThreatTerm + firingPositionTerm
                 + coverTerm + objectiveTerm + objectiveApproachTerm + approachTerm + screenTerm
                 + laneBlockTerm + dangerousTerm + jobTerm + focusTerm;

            // #264 issue 2: the reachable bonus is a TIE-BREAK between candidates that are already
            // worth something ("if two plans are worth the same, take the one that actually gets
            // there"), never a reason to do a worthless thing. Ungated it made every trivially
            // reachable goal - FallBack, Concentrate, SeekCover, Block - collect a flat 0.05 that a
            // real detour's substantive terms could not match, so it decided WHICH bad candidate
            // won and a walled unit rushed backwards to the table edge.
            bool tieBreak = candidate.Feasibility == EFeasibility.Reachable && substantive > 0f;
            float reachableTerm = tieBreak ? TacticianWeights.MoveReachableBonus : 0f;
            LastScoreTerms = new ScoreTerms(offenseTerm, retaliationTerm, projectedThreatTerm, firingPositionTerm,
                coverTerm, objectiveTerm, objectiveApproachTerm, approachTerm, screenTerm, laneBlockTerm,
                dangerousTerm, reachableTerm, jobTerm, focusTerm);
            return substantive + reachableTerm;
        }

        // #191 plan layer: this candidate's progress on the active unit's job, along the walking route
        // (the same route and "on it" measure as the marker gradient below).
        private float JobProgress(Position now, Position end)
        {
            UnitJob job = Jobs!.JobOf(_activeUnit!.GetValue());
            if (job.Kind == EUnitJob.None || job.Objective == null) return 0f;
            (List<Position> route, List<ITerrain> terrain, float baseRadius) =
                RouteToObjective(now, job.Objective.Position);
            float gapNow = Math.Max(0f, RouteMetrics.Length(route) - JobPlan.OnMarkerInches);
            float gapEnd = Distance(now, end) <= 0.0001f ? gapNow
                : Math.Max(0f, RouteMetrics.RemainingFrom(route, end, terrain, baseRadius) - JobPlan.OnMarkerInches);
            return JobPlan.Progress(gapNow, gapEnd, Math.Max(1f, BudgetsOf(_activeUnit!).Rush));
        }

        /// <summary>
        /// #474: the weighted, signed terms of one <see cref="Score"/> call - they sum to the score. A
        /// diagnostic for <c>fdglab analyze --terms</c>; nothing in play reads it.
        /// </summary>
        public readonly record struct ScoreTerms(float Offense, float Retaliation, float ProjectedThreat,
            float FiringPosition, float Cover, float Objective, float ObjectiveApproach, float Approach,
            float Screen, float LaneBlock, float Dangerous, float ReachableBonus, float Job = 0f, float Focus = 0f);

        /// <summary>The terms of the most recent <see cref="Score"/> call on this planner (#474).</summary>
        public ScoreTerms LastScoreTerms { get; private set; }

        /// <summary>
        /// #389 option 2: how much of a forecast threat to charge when its band edge is overshot
        /// by <paramref name="overshoot"/> inches - full inside the band, decaying linearly to
        /// zero over one closing step (the enemy's advance): a forecast already two moves out
        /// must not price "one inch outside" as safe and "one inch inside" as certain. Not a
        /// tunable - the ramp length is the mobility that closes it.
        /// </summary>
        internal static float ArrivalRamp(float overshoot, float closingStep) =>
            overshoot <= 0f ? 1f : Math.Clamp(1f - overshoot / Math.Max(1f, closingStep), 0f, 1f);

        /// <summary>Round scaling for the objective terms (#191 A5-4): ~0.66 in round 1 rising to
        /// 1.3 in the final round, when ownership becomes the score.</summary>
        internal static float ObjectiveUrgency(int round, int totalRounds)
        {
            float t = (float)round / Math.Max(1, totalRounds);
            float floor = TacticianWeights.ObjectiveUrgencyBase;
            return t >= 1f ? 1.3f : floor + (1f - floor) * t;
        }

        // A5-4: credit for interposing on the lane between the biggest melee threat and our most
        // valuable OTHER unit - the M8/M9 candidates always existed, nothing paid them. There is
        // deliberately no who-may-screen gate: the retaliation term already charges each unit
        // personally for absorbing the charge, so tough cheap bodies screen and casters do not.
        private float ScreenValue(Position end)
        {
            (Position threatPos, Position wardPos, float wardThreatValue)? lane = ScreenLane();
            if (lane == null) return 0f;

            // #296: a screen stands BETWEEN the threat and the ward. DistanceToSegment clamps to the
            // endpoints, so a spot BEHIND the ward (or the threat) within 5" still measured as
            // on-lane and collected the credit - which paid a backward "screen" that screens nothing
            // (the crowded-2v2 round-1 FallBack winner). Interior of the segment only.
            float abx = lane.Value.wardPos.x - lane.Value.threatPos.x;
            float abz = lane.Value.wardPos.z - lane.Value.threatPos.z;
            float lengthSq = abx * abx + abz * abz;
            if (lengthSq <= 0.0001f) return 0f;
            float t = ((end.x - lane.Value.threatPos.x) * abx
                     + (end.z - lane.Value.threatPos.z) * abz) / lengthSq;
            if (t <= 0.05f || t >= 0.95f) return 0f;

            float toLane = DistanceToSegment(end, lane.Value.threatPos, lane.Value.wardPos);
            // Squarely on the lane counts fully; credit fades to nothing 5" off it.
            float intercept = Math.Clamp((5f - toLane) / (5f - 1.5f), 0f, 1f);
            return intercept * lane.Value.wardThreatValue;
        }

        private (Position, Position, float)? ScreenLane()
        {
            if (_screenLaneComputed) return _screenLane;
            _screenLaneComputed = true;

            UnitData self = _activeUnit!.GetValue();
            // A5-8 (Chris): pick the ward by THREATENED value, not raw value - of everything in
            // the army, a D2/Tough(18) monolith needs protection the least, and while it topped
            // the raw-value pick its ~zero exchange margin nulled the lane so NOBODY screened
            // ANYONE. Ward = the friendly that stands to LOSE the most value to the melee threat
            // nearest it (A5-4b margin, so a counter-blade powerhouse still needs no screen).
            List<DataBinding<UnitData>> meleeEnemies = EnemyBindings(self.PlayerID)
                .Where(e => e.GetValue().GetMeleeWeapons().Count > 0
                    && TacticalAnalysis.MayCharge(e.GetValue(), _evaluator)).ToList(); // #442 (#425)
            DataBinding<UnitData>? ward = null;
            DataBinding<UnitData>? threat = null;
            float wardThreatValue = 0f;
            foreach (DataBinding<UnitData> friendly in FriendlyBindings(self.PlayerID))
            {
                if (friendly.Reference.Equals(_activeUnit.Reference)) continue;

                Position friendlyPos = Centroid(friendly.GetValue());
                DataBinding<UnitData>? nearest = null;
                float nearestDistance = float.MaxValue;
                foreach (DataBinding<UnitData> enemyBinding in meleeEnemies)
                {
                    float d = Distance(Centroid(enemyBinding.GetValue()), friendlyPos);
                    if (d < nearestDistance) { nearestDistance = d; nearest = enemyBinding; }
                }
                // A screen only matters while the threat could realistically reach the ward soon
                // (their move + charge next activation, with a little slack).
                if (nearest == null || nearestDistance > 26f) continue;

                MeleeEstimate exchange = CombatMath.EstimateMelee(_evaluator, nearest, friendly,
                    chargeOriginInches: TacticalAnalysis.ChargeOriginDistance(_tableState, nearest.GetValue(),
                        friendly.GetValue()));
                float inbound = ValueFraction(exchange.AttackerAttack.ExpectedWounds, friendly.GetValue());
                // A5-6: a loaded transport is worth boat + payload - protect the delivery.
                float plainValue = TacticalAnalysis.UnitValue(friendly.GetValue());
                if (plainValue > 0f)
                    inbound *= TacticalAnalysis.UnitValueWithCargo(friendly.GetValue(), _tableState, _evaluator) / plainValue;
                float margin = inbound
                    - ValueFraction(exchange.DefenderReturn.ExpectedWounds, nearest.GetValue());
                if (margin <= wardThreatValue) continue;
                wardThreatValue = margin;
                ward = friendly;
                threat = nearest;
            }
            if (ward == null || threat == null) return null;
            Position wardPos = Centroid(ward.GetValue());

            // A5-4b: one screen per lane - if another friendly already stands on it, the lane is
            // manned and a second body adds nothing (no dogpiled screens).
            Position threatPos = Centroid(threat.GetValue());
            foreach (DataBinding<UnitData> friendly in FriendlyBindings(self.PlayerID))
            {
                if (friendly.Reference.Equals(_activeUnit!.Reference)
                    || friendly.Reference.Equals(ward.Reference)) continue;
                if (DistanceToSegment(Centroid(friendly.GetValue()), threatPos, wardPos) <= 2.5f)
                    return null;
            }

            _screenLane = (threatPos, wardPos, wardThreatValue);
            return _screenLane;
        }

        private static float DistanceToSegment(Position p, Position a, Position b)
        {
            float abx = b.x - a.x, abz = b.z - a.z;
            float lengthSq = abx * abx + abz * abz;
            if (lengthSq <= 0.0001f) return Distance(p, a);
            float t = Math.Clamp(((p.x - a.x) * abx + (p.z - a.z) * abz) / lengthSq, 0f, 1f);
            return Distance(p, new Position(a.x + t * abx, a.z + t * abz));
        }

        // #359: how much unactivated-friendly advance lane this endpoint sits on (LaneGeometry).
        private float LaneBlockValue(Position end)
        {
            _advanceLanes ??= LaneGeometry.Build(_tableState, _evaluator, _activeUnit!.GetValue(),
                Plan is { JobLanes: true } ? Jobs : null);
            return LaneGeometry.BlockValue(_advanceLanes, end);
        }

        // #296: FRIENDS are the whole team, not just this player's own army - a teammate's units
        // are wards to screen, alternative targets the enemy might prefer, and mass to concentrate on.
        private IEnumerable<DataBinding<UnitData>> FriendlyBindings(PlayerID us)
        {
            foreach (IArmy army in _tableState.Armies.Objects)
            {
                if (!TacticalAnalysis.AreAllied(_tableState, us, army.PlayerID)
                    || army is not ArmyData data) continue;
                foreach (DataBinding<UnitData> unit in data.UnitBindings)
                    if (unit.GetValue().Models.Any(m => m.GetIsAlive())
                        && unit.GetValue().GetIsOnBattlefield())
                        yield return unit;
            }
        }

        // Past this much negative slack the marker cannot be reached even rushing every remaining
        // round - no credit, no futile marches. A little negative is still paid (worth trying).
        private const float HopelessSlackRounds = -1f;
        // How fast the deadline urgency decays back to the round baseline per round of slack.
        private const float DeadlineDecayPerSlackRound = 0.3f;

        // A5-3: the gradient HALF of the objective term - the fraction of the gap to the nearest
        // not-ours objective this move closes. ObjectiveDelta pays only ON the marker; without a
        // gradient a unit two moves out never starts walking (the shooter-freeze mechanism from
        // the a5-2-gate loss reading, the melee-approach bug's twin).
        // A5-8 (Chris): deadline-aware per objective - a Slow army must leave EARLY, a fast one
        // can shoot now and pop on late. Urgency is the full final-round 1.3 when the unit must
        // start now to arrive by game end (slack ~0), decays to the round baseline as slack
        // grows (a shooter with time to spare keeps shooting), and is zero when the marker is
        // unreachable even rushing every remaining round.
        private float ObjectiveApproach(Position now, Position end)
        {
            float onIt = TacticalAnalysis.ObjectiveSeizureRadiusInches + 1.5f;
            UnitData self = _activeUnit!.GetValue();
            float speed = Math.Max(1f, BudgetsOf(_activeUnit!).Rush);
            int round = _tableState.Progress.RoundCount ?? 1;
            int totalRounds = _tableState.Progress.TotalRounds;
            float movesLeft = totalRounds - round + 1;
            float baseline = ObjectiveUrgency(round, totalRounds);

            float best = 0f;
            foreach (ObjectiveProjection projection in Projections())
            {
                // #296: an ALLY-held marker is not a gradient target - it is already the side's
                // marker (#297 team-aware reconcile), exactly like one we hold ourselves.
                if (TacticalAnalysis.IsProjectedOwnerAllied(_tableState, projection, self.PlayerID))
                    continue;

                // #264 issue 1: WALKING distance, not straight-line - behind a large impassible
                // piece the two diverge by the whole detour, and the straight-line version paid a
                // correct first leg ~nothing (or charged it, when rounding the wall transiently
                // grows the Euclidean gap). It also makes the deadline slack honest: a marker 17"
                // away down a 30" route is one move further out than it looks.
                (List<Position> route, List<ITerrain> terrain, float baseRadius) =
                    RouteToObjective(now, projection.Objective.Position);
                float gapNow = RouteMetrics.Length(route) - onIt;
                if (gapNow <= 0f) continue; // already there: ObjectiveDelta pays, not the gradient
                float slack = movesLeft - gapNow / speed;
                if (slack < HopelessSlackRounds) continue;
                float urgency = Math.Clamp(1.3f - DeadlineDecayPerSlackRound * (slack - 0.25f),
                    baseline, 1.3f);

                float gapEnd = Math.Max(0f,
                    RouteMetrics.RemainingFrom(route, end, terrain, baseRadius) - onIt);
                best = Math.Max(best, urgency * Math.Clamp((gapNow - gapEnd) / gapNow, 0f, 1f));
            }
            return best;
        }

        // The route this unit would walk from its activation start to a marker, cached per marker.
        // Falls back to the straight segment when no route exists, which restores the pre-#264
        // Euclidean measure for that objective rather than inventing a number.
        private (List<Position> Route, List<ITerrain> Terrain, float BaseRadius) RouteToObjective(
            Position now, Position marker)
        {
            List<ITerrain> terrain = TerrainSnapshot();
            float baseRadius = RouteBaseRadius();

            (float X, float Z) key = (marker.x, marker.z);
            if (!_objectiveRoutes.TryGetValue(key, out List<Position>? route))
            {
                route = UnitRoute(terrain, now, marker, baseRadius);
                _objectiveRoutes[key] = route;
            }
            return (route, terrain, baseRadius);
        }

        // The route this unit would walk from its activation start to an enemy, cached per enemy -
        // the melee twin of RouteToObjective, sharing its grid. One A* per enemy per activation, and
        // only for enemies whose straight lane is actually blocked or mud-crossed
        // (RouteMetrics.Route short-circuits a clear lane to the segment, so an open table pays
        // nothing).
        private (List<Position> Route, List<ITerrain> Terrain, float BaseRadius) RouteToEnemy(
            Position now, DataBinding<UnitData> enemyBinding, Position enemyPos)
        {
            // #474 perf: asked per candidate x enemy; the terrain list and the radius are the activation's.
            List<ITerrain> terrain = TerrainSnapshot();
            float baseRadius = RouteBaseRadius();

            if (!_enemyRoutes.TryGetValue(enemyBinding.Reference, out List<Position>? route))
            {
                route = UnitRoute(terrain, now, enemyPos, baseRadius);
                _enemyRoutes[enemyBinding.Reference] = route;
            }
            return (route, terrain, baseRadius);
        }

        /// <summary>
        /// The route THIS unit walks, honouring its own terrain-ignoring rules - the gradient must
        /// price the path the unit actually takes, not the one a footslogger would.
        /// <para>
        /// Flying (<see cref="ETerrainIgnoreScope.AllTerrain"/>) crosses impassible terrain, so its
        /// route is the straight segment and no grid is ever built: measuring an aircraft's approach
        /// around a wall it flies over charged it for a detour it never makes, which on the melee side
        /// also tripped the detour gate into the route measure when the straight line was exact.
        /// Strider (<see cref="ETerrainIgnoreScope.DifficultOnly"/>) still routes around walls but must
        /// not pay the router's difficult multiplier for ground it crosses at full speed - otherwise
        /// the score steers it around mud it should walk straight through, and disagrees with the move
        /// planner about where "toward the goal" lies.
        /// </para>
        /// </summary>
        private List<Position> UnitRoute(List<ITerrain> terrain, Position from, Position to,
            float baseRadius)
        {
            if (IgnoresAllTerrain) return new List<Position> { from, to };
            return RouteMetrics.Route(terrain,
                () => _routeGrid ??= TerrainGridCache.Get(terrain, baseRadius, IgnoresDifficultTerrain),
                from, to, baseRadius, IgnoresDifficultTerrain);
        }

        // Terrain-ignoring rules are unit-wide and fixed for the activation, so they are read once
        // (the evaluator walk is not free) and reused by every route and candidate.
        private bool IgnoresAllTerrain => _ignoresAllTerrain ??=
            MovementRuleQueries.IgnoresAllTerrain(_activeUnit!.GetValue(), _evaluator);

        private bool IgnoresDifficultTerrain => _ignoresDifficultTerrain ??=
            MovementRuleQueries.IgnoresDifficultTerrain(_activeUnit!.GetValue(), _evaluator);

        /// <summary>The board is about to change under this activation (a cast or a disembark): drop the memos.</summary>
        private void ForgetBoardMemos()
        {
            _objectiveProjections = null;
            _moveBudgets.Clear();
        }

        private List<ObjectiveProjection> Projections() =>
            _objectiveProjections ??= TacticalAnalysis.ProjectObjectives(_tableState);

        private (float Advance, float Rush, float Charge) BudgetsOf(DataBinding<UnitData> binding)
        {
            if (_moveBudgets.TryGetValue(binding.Reference, out (float Advance, float Rush, float Charge) cached))
                return cached;
            UnitData unit = binding.GetValue();
            (float, float, float) budgets = (
                TacticalAnalysis.AdvanceDistance(unit, _evaluator, TerrainSnapshot()),
                TacticalAnalysis.RushDistance(unit, _evaluator, TerrainSnapshot()),
                TacticalAnalysis.ChargeBudget(unit, _evaluator, TerrainSnapshot()));
            _moveBudgets[binding.Reference] = budgets;
            return budgets;
        }

        /// <summary><see cref="TacticalAnalysis.MeleeThreatReach"/> with the charger's budget from the memo.</summary>
        /// <para>#480: <paramref name="assumed"/> - the #459 overlay on the TARGET (a moving candidate prices the charge
        /// against it as moved: its Melee Shrouding / Darkborn -2" are off).</para>
        private float MeleeReachOf(DataBinding<UnitData> chargerBinding, IUnit target, AssumedTokens? assumed = null) =>
            MovementRuleQueries.EffectiveChargeDistanceAgainst(chargerBinding.GetValue(), target,
                BudgetsOf(chargerBinding).Charge, _evaluator, assumed)
            + GameWideConstants.MELEE_RANGE_INCHES_HORIZONTAL;

        private EnemyFacts FactsOf(DataBinding<UnitData> enemyBinding)
        {
            if (_enemyFacts.TryGetValue(enemyBinding.Reference, out EnemyFacts cached)) return cached;
            UnitData enemy = enemyBinding.GetValue();
            UnitData self = _activeUnit!.GetValue();
            // #442 (#425): HasMelee means "can charge us with melee weapons" everywhere it is read (retaliation,
            // projected threat, approach staging, the cover habit's melee share) - a Cumbersome enemy may not charge.
            var facts = new EnemyFacts(Centroid(enemy),
                enemy.GetMeleeWeapons().Count > 0 && TacticalAnalysis.MayCharge(enemy, _evaluator),
                BudgetsOf(enemyBinding).Advance,
                MeleeReachOf(enemyBinding, self),
                MeleeReachOf(enemyBinding, self, AssumedTokens.Present(self, Rules.Foundation.TokenType.MovedThisRound)));
            _enemyFacts[enemyBinding.Reference] = facts;
            return facts;
        }

        /// <summary>
        /// <see cref="CombatMath.EstimateShooting"/> memoized on (enemy, direction, context) for this
        /// activation. <paramref name="incoming"/> says which way the shot goes; the active unit is the
        /// other end either way, and it is fixed for the activation.
        /// </summary>
        private AttackEstimate ShotEstimate(DataBinding<UnitData> attacker, DataBinding<UnitData> defender,
            DataBinding<UnitData> enemyBinding, bool incoming, AttackContext context)
        {
            // #474 perf: beyond the shooter's longest effective range every weapon batch fails the estimate's own
            // range gate (the same comparison, per weapon), so the answer is Zero without walking the batches.
            // The memo below keys on the exact distance and so almost never hits (7% measured); this does.
            float longest = incoming ? EnemyMaxRangeAgainstUs(enemyBinding, context.DefenderMoved)
                : OurMaxRangeAgainst(enemyBinding);
            if (longest < context.DistanceInches) return AttackEstimate.Zero;

            float distance = context.DistanceInches;
            var key = new ShotKey(enemyBinding.Reference, incoming, context.AttackerMoved, context.DefenderInCover,
                context.IsMelee, context.IsCharging, context.SightFactor, context.ChargeOriginInches,
                context.DefenderMoved, context.IsClosestTarget);
            if (!_shotEstimates.TryGetValue(key, out List<ShotInterval>? intervals))
                _shotEstimates[key] = intervals = new List<ShotInterval>(4);
            foreach (ShotInterval interval in intervals)
            {
                if (distance > interval.Low && distance <= interval.High)
                {
                    Search.SearchTiming.Note("shot memo hit");
                    if (VerifyShotMemo) VerifyShotInterval(attacker, defender, context, interval);
                    return interval.Estimate;
                }
            }
            Search.SearchTiming.Note("shot memo miss");

            // Compute at this distance, recording every threshold it was compared against. The answer holds for
            // (the largest threshold below the distance, the smallest threshold at or above it]: each comparison
            // is "distance > T", and inside that interval every one of them answers as it did here.
            _shotThresholds.Clear();
            List<float>? previous = DistanceThresholdProbe.Begin(_shotThresholds);
            AttackEstimate estimate;
            try { estimate = CombatMath.EstimateShooting(_evaluator, attacker, defender, context); }
            finally { DistanceThresholdProbe.End(previous); }

            float low = float.NegativeInfinity, high = float.PositiveInfinity;
            foreach (float threshold in _shotThresholds)
            {
                if (float.IsNaN(threshold)) continue;
                if (threshold < distance) low = Math.Max(low, threshold);
                else high = Math.Min(high, threshold);
            }
            intervals.Add(new ShotInterval(low, high, estimate));
            return estimate;
        }

        /// <summary>#474: interval-memo answers that differed from a direct estimate, process-wide (verify mode only).</summary>
        internal static int MemoMismatches;

        // Counted and written to stderr as well as thrown: a resolver's caller may catch and fall back, and a
        // verify run must not be able to pass by swallowing the evidence.
        private static InvalidOperationException MemoMismatch(string message)
        {
            Interlocked.Increment(ref MemoMismatches);
            Console.Error.WriteLine("MEMO MISMATCH " + message);
            return new InvalidOperationException(message);
        }

        private void VerifyMeleeInterval(DataBinding<UnitData> enemyBinding, float origin, bool closest,
            bool? defenderMoved, bool? chargerMoved, MeleeInterval interval)
        {
            MeleeEstimate direct = CombatMath.EstimateMelee(_evaluator, enemyBinding, _activeUnit!,
                chargeOriginInches: origin, chargeIsClosestTarget: closest, defenderMoved: defenderMoved,
                chargerMoved: chargerMoved);
            MeleeEstimate memo = interval.Estimate;
            if (direct.AttackerAttack.ExpectedWounds != memo.AttackerAttack.ExpectedWounds
                || direct.DefenderReturn.ExpectedWounds != memo.DefenderReturn.ExpectedWounds
                || direct.AttackerAttack.ExpectedCountedWounds != memo.AttackerAttack.ExpectedCountedWounds
                || direct.DefenderReturn.ExpectedCountedWounds != memo.DefenderReturn.ExpectedCountedWounds
                || direct.DefenderStrikesFirst != memo.DefenderStrikesFirst
                || direct.AttackerFearBonus != memo.AttackerFearBonus
                || direct.DefenderFearBonus != memo.DefenderFearBonus)
            {
                throw MemoMismatch(
                    $"#474 melee memo: {enemyBinding.GetValue().Name} charging from {origin}\" answered " +
                    $"{memo.AttackerAttack.ExpectedWounds} from the interval ({interval.Low}, {interval.High}] but " +
                    $"computes {direct.AttackerAttack.ExpectedWounds} - some reader of the charge-origin distance does " +
                    "not report its threshold to DistanceThresholdProbe.");
            }
        }

        private void VerifyShotInterval(DataBinding<UnitData> attacker, DataBinding<UnitData> defender,
            AttackContext context, ShotInterval interval)
        {
            AttackEstimate direct = CombatMath.EstimateShooting(_evaluator, attacker, defender, context);
            AttackEstimate memo = interval.Estimate;
            if (direct.ExpectedWounds != memo.ExpectedWounds
                || direct.ExpectedWoundsUncapped != memo.ExpectedWoundsUncapped
                || direct.ExpectedKills != memo.ExpectedKills
                || direct.DestroysUnit != memo.DestroysUnit
                || direct.ExpectedCountedWounds != memo.ExpectedCountedWounds
                || direct.ExpectedSelfWounds != memo.ExpectedSelfWounds)
            {
                throw MemoMismatch(
                    $"#474 shot memo: {attacker.GetValue().Name} -> {defender.GetValue().Name} at " +
                    $"{context.DistanceInches}\" answered {memo.ExpectedWounds} from the interval " +
                    $"({interval.Low}, {interval.High}] but computes {direct.ExpectedWounds} - some reader of the " +
                    "attack distance does not report its threshold to DistanceThresholdProbe.");
            }
        }

        // #442: our charge into this enemy is launched from where we stand at activation start. #480: and is at the
        // closest valid target exactly when the engine's charge judgement says so from that same geometry
        // (OurChargeIsClosest) - a function of the enemy alone within the activation, so the enemy-only key holds.
        // #480 review: the charge move stamps our MovedThisRound before the strike-backs, so they are priced at us as
        // moved (our Guarded / Sturdy / Knightborn forfeit) unless the charge is launched from contact (not a move) - also
        // a function of the enemy alone (ChargeOriginTo).
        private MeleeEstimate MeleeSelfVs(DataBinding<UnitData> enemyBinding)
        {
            if (_meleeSelfVsEnemy.TryGetValue(enemyBinding.Reference, out MeleeEstimate cached)) return cached;
            float origin = ChargeOriginTo(enemyBinding);
            MeleeEstimate melee = CombatMath.EstimateMelee(_evaluator, _activeUnit!, enemyBinding,
                chargeOriginInches: origin, chargeIsClosestTarget: OurChargeIsClosest(enemyBinding),
                chargerMoved: CombatMath.ChargerMovedFrom(origin));
            _meleeSelfVsEnemy[enemyBinding.Reference] = melee;
            return melee;
        }

        // #480 review (finding 3): the fight the APPROACH term walks toward - next round's charge, a forecast. #480 D7:
        // next-round forecasts price no closest-target bonus (this activation's verdict says nothing about next round's
        // board - from out of reach every enemy was judged "closest"). The charger's strike-back exposure is priced as
        // moved: a charge launched from beyond reach is certainly a move. Same origin as MeleeSelfVs (the planner's
        // existing approximation of the launch distance).
        private MeleeEstimate MeleeApproachEstimate(DataBinding<UnitData> enemyBinding)
        {
            if (_meleeApproachEstimate.TryGetValue(enemyBinding.Reference, out MeleeEstimate? cached)) return cached;
            MeleeEstimate melee = CombatMath.EstimateMelee(_evaluator, _activeUnit!, enemyBinding,
                chargeOriginInches: ChargeOriginTo(enemyBinding), chargerMoved: true);
            _meleeApproachEstimate[enemyBinding.Reference] = melee;
            return melee;
        }

        // The enemy charging us from <paramref name="chargeOriginInches"/> (0 = launch distance ignored). #480:
        // <paramref name="closest"/> - we would be its closest valid target (EnemyChargeIsClosest); <paramref name="defenderMoved"/>
        // - our hypothetical moved state (a moving candidate: true; a Hold: null, the live token). Both are memo keys.
        private MeleeEstimate MeleeEnemyVs(DataBinding<UnitData> enemyBinding, float chargeOriginInches,
            bool closest = false, bool? defenderMoved = null)
        {
            // The origin stays quantised to half inches, as it always was; the memo then answers per interval.
            float origin = (int)MathF.Round(Math.Max(0f, chargeOriginInches) * 2f) / 2f;
            // #480 review: the enemy's charge move stamps ITS MovedThisRound before our strike-backs (0 = contact or
            // unknown: the live token).
            bool? chargerMoved = CombatMath.ChargerMovedFrom(origin);
            var key = (enemyBinding.Reference, closest, defenderMoved, chargerMoved);
            if (!_meleeEnemyVsSelf.TryGetValue(key, out List<MeleeInterval>? intervals))
                _meleeEnemyVsSelf[key] = intervals = new List<MeleeInterval>(2);
            foreach (MeleeInterval interval in intervals)
            {
                if (origin > interval.Low && origin <= interval.High)
                {
                    if (VerifyShotMemo)
                        VerifyMeleeInterval(enemyBinding, origin, closest, defenderMoved, chargerMoved, interval);
                    return interval.Estimate;
                }
            }

            _shotThresholds.Clear();
            List<float>? previous = DistanceThresholdProbe.Begin(_shotThresholds);
            MeleeEstimate melee;
            try
            {
                melee = CombatMath.EstimateMelee(_evaluator, enemyBinding, _activeUnit!, chargeOriginInches: origin,
                    chargeIsClosestTarget: closest, defenderMoved: defenderMoved, chargerMoved: chargerMoved);
            }
            finally { DistanceThresholdProbe.End(previous); }

            float low = float.NegativeInfinity, high = float.PositiveInfinity;
            foreach (float threshold in _shotThresholds)
            {
                if (float.IsNaN(threshold)) continue;
                if (threshold < origin) low = Math.Max(low, threshold);
                else high = Math.Min(high, threshold);
            }
            intervals.Add(new MeleeInterval(low, high, melee));
            return melee;
        }

        /// <summary>
        /// #442: the charge-origin snapshot for this enemy (see <see cref="_chargeOrigins"/>), measured on first ask.
        /// </summary>
        private float ChargeOriginTo(DataBinding<UnitData> enemyBinding)
        {
            if (_chargeOrigins.TryGetValue(enemyBinding.Reference, out float cached)) return cached;
            float origin = TacticalAnalysis.ChargeOriginDistance(_tableState, _activeUnit!.GetValue(),
                enemyBinding.GetValue());
            _chargeOrigins[enemyBinding.Reference] = origin;
            return origin;
        }

        /// <summary>
        /// #480 review: the per-own-model twin of <see cref="ChargeOriginTo"/> (see <see cref="_chargeModelOrigins"/>),
        /// measured on first ask with the engine's per-model measure; null for an embarked unit.
        /// </summary>
        private Dictionary<ModelID, float>? ChargeModelOriginsTo(DataBinding<UnitData> enemyBinding)
        {
            if (_chargeModelOrigins.TryGetValue(enemyBinding.Reference, out Dictionary<ModelID, float>? cached))
                return cached;
            UnitData self = _activeUnit!.GetValue();
            Dictionary<ModelID, float>? origins = null;
            if (TransportUtilities.GetTransportId(self) == null)
            {
                origins = new Dictionary<ModelID, float>();
                foreach (IModel model in self.Models)
                {
                    if (!model.GetIsAlive()) continue;
                    origins[model.ID] = UnitCompareUtilities.MinDistanceFromModelToUnit(model, enemyBinding.GetValue(),
                        includeVertical: true);
                }
            }
            _chargeModelOrigins[enemyBinding.Reference] = origins;
            return origins;
        }

        // --- #480: the two 3.6.1 conditions at a candidate -------------------------------------------------------

        private static AssumedTokens? MovedAssumptionFor(IUnit unit, bool? moved) => moved switch
        {
            true => AssumedTokens.Present(unit, Rules.Foundation.TokenType.MovedThisRound),
            false => AssumedTokens.Absent(unit, Rules.Foundation.TokenType.MovedThisRound),
            null => null,
        };

        private AssumedTokens? MovedAssumption(bool? moved) => MovedAssumptionFor(_activeUnit!.GetValue(), moved);

        private bool ActiveReadsClosest() =>
            _activeReadsClosest ??= ClosestTargetEstimate.Reads(_activeUnit!.GetValue(), _evaluator);

        private bool EnemyReadsClosest(DataBinding<UnitData> enemyBinding)
        {
            if (_enemyReadsClosest.TryGetValue(enemyBinding.Reference, out bool reads)) return reads;
            reads = ClosestTargetEstimate.Reads(enemyBinding.GetValue(), _evaluator);
            _enemyReadsClosest[enemyBinding.Reference] = reads;
            return reads;
        }

        /// <summary>
        /// #480: would <paramref name="enemyBinding"/> be our closest valid target for a shot taken with the formation
        /// carried rigidly by (<paramref name="dx"/>, <paramref name="dz"/>)? <see cref="ClosestTargetEstimate"/>'s
        /// per-weapon judgement (range after range rules, a sight line per model against the shoot stage's own blockers)
        /// - one answer per endpoint (quarter-inch buckets) for every enemy. False, uncomputed, for a unit without a
        /// reader rule.
        /// </summary>
        internal bool OurShotIsClosest(DataBinding<UnitData> enemyBinding, float dx, float dz, bool attackerMoved)
        {
            if (!ActiveReadsClosest()) return false;
            var key = ((int)MathF.Round(dx * 4f), (int)MathF.Round(dz * 4f), attackerMoved);
            if (!_closestFromEndpoint.TryGetValue(key, out HashSet<UnitID>? closest))
            {
                UnitData self = _activeUnit!.GetValue();
                closest = ClosestTargetEstimate.ClosestShootingTargets(_tableState, _evaluator, self, attackerMoved,
                    key.Item1 / 4f, key.Item2 / 4f,
                    blockersFor: enemy => ScoreEnemies(self.PlayerID)
                        .FirstOrDefault(binding => binding.GetValue().ID.Equals(enemy.ID)) is { } binding
                            ? FireBlockersAgainst(binding) : null,
                    rangeOf: (weapon, enemy) => ProfileRange(weapon, enemy));
                _closestFromEndpoint[key] = closest;
            }
            return closest.Contains(enemyBinding.GetValue().ID);
        }

        private float ProfileRange(Weapon weapon, IUnit enemy)
        {
            var key = (WeaponProfileKey.For(weapon), enemy.ID);
            if (_profileRange.TryGetValue(key, out float range)) return range;
            range = RangeRuleQueries.EffectiveRange(_activeUnit!.GetValue(), weapon, enemy, _evaluator);
            _profileRange[key] = range;
            return range;
        }

        /// <summary>
        /// #480: would we, standing at <paramref name="end"/>, be <paramref name="enemyBinding"/>'s closest valid target -
        /// for a shot (<paramref name="reach"/> its longest range against us) or a charge (its charge reach)? Its other
        /// candidates are our side's other units where they stand now; a forecast that leans pessimistic
        /// (<see cref="ClosestTargetEstimate.IsNearestOfItsSide"/>). False, uncomputed, for an enemy without a reader.
        /// </summary>
        private bool WeAreItsClosest(DataBinding<UnitData> enemyBinding, Position end, float reach)
        {
            if (!EnemyReadsClosest(enemyBinding)) return false;
            return ClosestTargetEstimate.IsNearestOfItsSide(_tableState, enemyBinding.GetValue(), _activeUnit!.GetValue(),
                end, reach);
        }

        /// <summary>
        /// #480: is our charge at <paramref name="enemyBinding"/> at the closest valid target? The engine's charge core
        /// (<see cref="ClosestValidTarget.IsClosestChargeTargetAmong"/> via <see cref="ClosestTargetEstimate"/>) on the
        /// activation-start distances this planner snapshots (<see cref="ChargeOriginTo"/> - kept across an activation-start
        /// free move, as the engine's are) and the charge budget as it stands before the move (nothing is spent yet).
        /// </summary>
        internal bool OurChargeIsClosest(DataBinding<UnitData> enemyBinding)
        {
            if (!ActiveReadsClosest()) return false;
            if (_chargeClosest.TryGetValue(enemyBinding.Reference, out bool closest)) return closest;
            UnitData self = _activeUnit!.GetValue();
            var enemies = ScoreEnemies(self.PlayerID);
            DataBinding<UnitData>? BindingOf(IUnit unit)
            {
                foreach (DataBinding<UnitData> binding in enemies)
                    if (binding.GetValue().ID.Equals(unit.ID)) return binding;
                return null;
            }
            closest = ClosestTargetEstimate.IsClosestChargeTarget(_tableState, _evaluator, self, enemyBinding.GetValue(),
                startDistance: unit => BindingOf(unit) is { } binding ? ChargeOriginTo(binding) : null,
                terrain: TerrainSnapshot(),
                // #480 review: per model, on each model's own budget - the engine's test (D5 corrected).
                modelStartDistance: (unit, model) =>
                    BindingOf(unit) is { } binding && ChargeModelOriginsTo(binding) is { } origins
                        && origins.TryGetValue(model.ID, out float d) ? d : null);
            _chargeClosest[enemyBinding.Reference] = closest;
            return closest;
        }

        /// <summary>
        /// #442: the charge-origin distance to <paramref name="enemy"/> as of this activation's start, if the
        /// planner measured it - what the melee-defender pick needs AFTER the charge move, when re-measuring would
        /// read base contact. 0 when it was never measured (no charge arm prices, the conservative default).
        /// </summary>
        public float MeasuredChargeOrigin(DataBinding<UnitData> enemy) =>
            _chargeOrigins.TryGetValue(enemy.Reference, out float origin) ? origin : 0f;

        // #442: base-edge gap between the active unit standing at a hypothetical centroid and this enemy, from a
        // centroid distance - both units' spreads (centroid to farthest living base edge) taken off.
        private float ApproxEdgeGap(float centroidDistance, DataBinding<UnitData> enemyBinding) =>
            Math.Max(0f, centroidDistance - TacticalAnalysis.Spread(_activeUnit!.GetValue())
                - TacticalAnalysis.Spread(enemyBinding.GetValue()));

        // --- #474 phase 3a: the melee RESULT ------------------------------------------------------------

        /// <summary>Standard normal CDF (Abramowitz-Stegun 7.1.26 for erf, absolute error under 1.5e-7).</summary>
        internal static float NormalCdf(float z)
        {
            float x = MathF.Abs(z) / MathF.Sqrt(2f);
            float t = 1f / (1f + 0.3275911f * x);
            float erf = 1f - ((((1.061405429f * t - 1.453152027f) * t + 1.421413741f) * t - 0.284496736f) * t
                + 0.254829592f) * t * MathF.Exp(-x * x);
            return z >= 0f ? 0.5f * (1f + erf) : 0.5f * (1f - erf);
        }

        /// <summary>
        /// Chance a side WINS the melee comparison, from the expected margin in its favour (the engine's own
        /// comparison, Fear and earlier wounds included) and the two expected wound totals. The totals are
        /// counts, so their spread is taken as Poisson-like (variance = mean) and "wins" needs the margin to
        /// clear half a wound - a tie tests nobody. Two units that barely scratch each other mostly tie; a
        /// Fear(2) unit in the same fight mostly wins.
        /// </summary>
        internal static float MeleeWinChance(float marginInFavour, float woundsDealt, float woundsTaken) =>
            NormalCdf((marginInFavour - 0.5f) / MathF.Sqrt(Math.Max(0.05f, woundsDealt + woundsTaken)));

        /// <summary>Wounds that leave <paramref name="unit"/> at half strength or less by
        /// <see cref="IUnitExtensions.GetIsAtHalfStrength(IUnit)"/>'s rule (models for a multi-model unit, wounds
        /// for a single model); 0 when it already is. Models are taken to fall at the unit's average wounds per
        /// living model.</summary>
        internal static float WoundsToHalfStrength(IUnit unit)
        {
            if (unit.GetIsAtHalfStrength()) return 0f;
            if (unit.Models.Count == 1) return Math.Max(0f, unit.RemainingWounds - unit.MaxWounds / 2f);
            int living = unit.Models.Count(model => model.GetIsAlive());
            if (living == 0) return 0f;
            int toFall = living - unit.Models.Count / 2;
            return toFall * unit.RemainingWounds / living;
        }

        /// <summary>
        /// What losing a melee costs <paramref name="loser"/>, as a share of its CURRENT value, when it takes
        /// <paramref name="woundsTaken"/> in the exchange and passes the test with <paramref name="passChance"/>:
        /// a failed test removes what the wounds left of it (Rout, at half strength or less) or leaves that
        /// remainder Shaken. Nothing when the wounds destroy it outright - the exchange already paid for all of it.
        /// </summary>
        internal static float MeleeLossShare(IUnit loser, float woundsTaken, float passChance)
        {
            float rest = 1f - woundsTaken / Math.Max(1f, loser.RemainingWounds);
            if (rest <= 0f) return 0f;
            float toHalf = WoundsToHalfStrength(loser);
            float halfChance = toHalf <= 0f ? 1f
                : NormalCdf((woundsTaken - toHalf + 0.5f) / MathF.Sqrt(Math.Max(0.05f, woundsTaken)));
            // A unit that is ALREADY Shaken loses nothing more by being Shaken again - only the Rout counts.
            float shaken = loser.Tokens.HasToken(TokenType.Shaken) ? 0f : TacticianWeights.ShakenValue;
            return (1f - passChance) * rest * (halfChance + (1f - halfChance) * shaken);
        }

        /// <summary>
        /// #474 phase 3c: what the shooting Morale Test is worth against <paramref name="target"/>, as a share of
        /// its current value, for a volley expected to deal <paramref name="wounds"/>: the test is due only when
        /// the wounds leave it at half strength or less (and it took some), and a failure Shakes what is left.
        /// Nothing against a unit already Shaken, or one the volley destroys.
        /// </summary>
        internal static float ShootingBreakShare(IUnit target, float wounds, float passChance)
        {
            if (wounds <= 0f || target.Tokens.HasToken(TokenType.Shaken)) return 0f;
            float rest = 1f - wounds / Math.Max(1f, target.RemainingWounds);
            if (rest <= 0f) return 0f;
            float toHalf = WoundsToHalfStrength(target);
            float testChance = toHalf <= 0f
                ? 1f - MathF.Exp(-wounds) // already at half: any wound brings the test
                : NormalCdf((wounds - toHalf + 0.5f) / MathF.Sqrt(Math.Max(0.05f, wounds)));
            return testChance * (1f - passChance) * rest * TacticianWeights.ShakenValue;
        }

        // #474 phase 3b: what losing the melee costs US when this enemy charges from `chargeOriginInches`, in
        // ValueFraction units (the caller applies the "if they do charge" discount). Only our side of the
        // result: an enemy that would lose the fight is priced by its wounds, not credited for charging badly.
        private float ChargedResultValue(DataBinding<UnitData> enemyBinding, float chargeOriginInches,
            bool closest = false, bool? defenderMoved = null)
        {
            if (TacticianWeights.ChargedResult == 0f) return 0f;
            MeleeEstimate melee = MeleeEnemyVs(enemyBinding, chargeOriginInches, closest, defenderMoved);
            float dealtToUs = melee.AttackerAttack.ExpectedWounds;
            float theyWin = MeleeWinChance(melee.ExpectedWoundsMargin, dealtToUs, melee.DefenderReturn.ExpectedWounds);
            if (theyWin <= 0.001f) return 0f;
            UnitData self = _activeUnit!.GetValue();
            return TacticianWeights.ChargedResult * theyWin
                * MeleeLossShare(self, dealtToUs, OwnChargedMoralePass(chargeOriginInches, defenderMoved))
                * TacticalAnalysis.UnitValue(self) / 100f;
        }

        // Our own chance to pass the melee loser's test when charged from `origin` - constant between two
        // "charged from over X" thresholds, so one evaluation per interval per activation. #480: under our
        // hypothetical moved state (a moving candidate stamps MovedThisRound before the charge arrives, so Hive Bond /
        // Hold the Line / Valiant are off) - the #479 overlay reaches MoralePassChance.
        private float OwnChargedMoralePass(float origin, bool? moved = null)
        {
            int movedKey = moved switch { null => 0, true => 1, false => 2 };
            if (!_ownChargedPass.TryGetValue(movedKey, out List<(float Low, float High, float Pass)>? passes))
                _ownChargedPass[movedKey] = passes = new List<(float, float, float)>(2);
            foreach ((float Low, float High, float Pass) interval in passes)
                if (origin > interval.Low && origin <= interval.High) return interval.Pass;

            _shotThresholds.Clear();
            List<float>? previous = DistanceThresholdProbe.Begin(_shotThresholds);
            float pass;
            try
            {
                pass = TacticalAnalysis.MoralePassChance(_tableState, _evaluator, _activeUnit!.GetValue(),
                    Rules.Foundation.EMoraleTestCause.Melee, chargedFromInches: origin, assumed: MovedAssumption(moved));
            }
            finally { DistanceThresholdProbe.End(previous); }

            float low = float.NegativeInfinity, high = float.PositiveInfinity;
            foreach (float threshold in _shotThresholds)
            {
                if (float.IsNaN(threshold)) continue;
                if (threshold < origin) low = Math.Max(low, threshold);
                else high = Math.Min(high, threshold);
            }
            passes.Add((low, high, pass));
            return pass;
        }

        // The enemy's chance to pass a shooting Morale Test when shot from `distance`. A pass chance reads the
        // distance only through "shot from over X" arms, so it is constant between two thresholds - the same
        // interval memo as the shot estimates (DistanceThresholdProbe's contract).
        private float ShotMoralePass(DataBinding<UnitData> enemyBinding, float distance)
        {
            if (!_shotMoralePass.TryGetValue(enemyBinding.Reference, out List<(float Low, float High, float Pass)>? intervals))
                _shotMoralePass[enemyBinding.Reference] = intervals = new List<(float, float, float)>(2);
            foreach ((float Low, float High, float Pass) interval in intervals)
                if (distance > interval.Low && distance <= interval.High) return interval.Pass;

            _shotThresholds.Clear();
            List<float>? previous = DistanceThresholdProbe.Begin(_shotThresholds);
            float pass;
            try
            {
                pass = TacticalAnalysis.MoralePassChance(_tableState, _evaluator, enemyBinding.GetValue(),
                    Rules.Foundation.EMoraleTestCause.Shooting, shotFromInches: distance);
            }
            finally { DistanceThresholdProbe.End(previous); }

            float low = float.NegativeInfinity, high = float.PositiveInfinity;
            foreach (float threshold in _shotThresholds)
            {
                if (float.IsNaN(threshold)) continue;
                if (threshold < distance) low = Math.Max(low, threshold);
                else high = Math.Min(high, threshold);
            }
            intervals.Add((low, high, pass));
            return pass;
        }

        // The result of OUR charge on this enemy, in ValueFraction units: what its failed test is worth to us,
        // less what ours would cost. One evaluation per enemy per activation.
        // #480 review: <paramref name="approach"/> - the approach term's forecast of next round's charge
        // (MeleeApproachEstimate; our morale after it taken as moved) rather than this activation's.
        private float MeleeResultValue(DataBinding<UnitData> enemyBinding, bool approach = false)
        {
            if (TacticianWeights.MeleeResult == 0f) return 0f;
            var memoKey = (enemyBinding.Reference, approach);
            if (_meleeResult.TryGetValue(memoKey, out float cached)) return cached;

            UnitData self = _activeUnit!.GetValue();
            UnitData enemy = enemyBinding.GetValue();
            MeleeEstimate melee = approach ? MeleeApproachEstimate(enemyBinding) : MeleeSelfVs(enemyBinding);
            float dealt = melee.AttackerAttack.ExpectedWounds;
            float taken = melee.DefenderReturn.ExpectedWounds;
            float margin = melee.ExpectedWoundsMargin;

            float value = 0f;
            float win = MeleeWinChance(margin, dealt, taken);
            if (win > 0.001f)
            {
                float pass = TacticalAnalysis.MoralePassChance(_tableState, _evaluator, enemy,
                    Rules.Foundation.EMoraleTestCause.Melee, chargedFromInches: ChargeOriginTo(enemyBinding));
                value += win * MeleeLossShare(enemy, dealt, pass) * TacticalAnalysis.UnitValue(enemy) / 100f;
            }
            float lose = MeleeWinChance(-margin, dealt, taken);
            if (lose > 0.001f)
            {
                // #480: our own charge moves us (unless launched from contact, which does not stamp - #479 D14), so our
                // Morale Test after it is taken as moved: Hive Bond-style +1 is off.
                float pass = TacticalAnalysis.MoralePassChance(_tableState, _evaluator, self,
                    Rules.Foundation.EMoraleTestCause.Melee,
                    assumed: MovedAssumption(approach ? true : CombatMath.ChargerMovedFrom(ChargeOriginTo(enemyBinding))));
                value -= lose * MeleeLossShare(self, taken, pass) * TacticalAnalysis.UnitValue(self) / 100f;
            }

            value *= TacticianWeights.MeleeResult;
            _meleeResult[memoKey] = value;
            return value;
        }

        private (float Margin, float Reach) MeleeApproachAgainst(DataBinding<UnitData> enemyBinding)
        {
            if (_meleeApproach.TryGetValue(enemyBinding.Reference, out (float, float) cached))
                return cached;

            UnitData self = _activeUnit!.GetValue();
            UnitData enemy = enemyBinding.GetValue();
            // #474 phase 3a: the fight a unit walks toward is the fight the charge candidate will price. #480 review: next
            // round's, so with the forecast defaults (MeleeApproachEstimate - no closest-target verdict from this activation).
            MeleeEstimate melee = MeleeApproachEstimate(enemyBinding);
            (float, float) result = (
                ValueFraction(melee.AttackerAttack.ExpectedWounds, enemy)
                    - ValueFraction(melee.DefenderReturn.ExpectedWounds, self)
                    + MeleeResultValue(enemyBinding, approach: true),
                MovementRuleQueries.EffectiveChargeDistanceAgainst(self, enemy,
                    BudgetsOf(_activeUnit!).Charge, _evaluator));
            _meleeApproach[enemyBinding.Reference] = result;
            return result;
        }

        // +1 for each objective the endpoint newly holds/contests for us, -1 for a held objective the
        // move walks away from with nobody left on it. "Ours" is TEAM-owned (#296): victory pools
        // objectives per team (#257), and since #297 the engine's reconcile is team-aware too -
        // allied players guarding one marker HOLD it for their side (no ally-contest penalty or
        // step-off bonus needed any more; joining a teammate's marker is simply worth nothing extra).
        private float ObjectiveDelta(UnitData self, MacroAction candidate)
        {
            Position end = candidate.ProjectedCentroid;
            float delta = 0f;
            foreach (ObjectiveProjection projection in Projections())
            {
                bool projectedOurs = TacticalAnalysis.IsProjectedOwnerAllied(
                    _tableState, projection, self.PlayerID);
                bool projectedMine = projection.ProjectedOwner.HasValue
                    && projection.ProjectedOwner.Value == self.PlayerID;
                float endDist = Distance(end, projection.Objective.Position);
                float nowDist = TacticalAnalysis.MinBaseEdgeDistanceToPoint(self, projection.Objective.Position);
                bool weAreOnItNow = nowDist <= TacticalAnalysis.ObjectiveSeizureRadiusInches;
                bool endOnIt = EndsInSeizeRange(candidate, projection.Objective.Position);

                if (!projectedOurs && endOnIt) delta += 1f;
                // Walking off a marker we hold: only priced when no TEAMMATE stays in range to keep
                // holding it for the side (#297) and an enemy can still reach it before game end.
                if (projectedMine && weAreOnItNow && !endOnIt
                    && !projection.PlayersInRange.Any(p => !p.Equals(self.PlayerID)
                        && TacticalAnalysis.AreAllied(_tableState, self.PlayerID, p))
                    && MarkerContestable(projection.Objective.Position))
                    delta -= 1f;
                // #296 support ball (Chris): close behind a marker is worth a fraction - the unit
                // stacks up to replace the front when it dies instead of drifting to a side goal.
                // Own/ally-held markers only pay while an enemy can still reach them (no late-game
                // loitering around a safe marker - the garrison-release rationale).
                bool endInSupportBand = !endOnIt
                    && endDist <= TacticalAnalysis.ObjectiveSeizureRadiusInches + 6f;
                if (endInSupportBand
                    && (!projectedOurs || MarkerContestable(projection.Objective.Position)))
                    delta += TacticianWeights.MoveObjectiveSupport;
            }
            return delta;
        }

        // #191 step 10 P4: the seize test on a candidate's END positions - what the reconcile rules
        // measure (one base edge within 3"). Until P4 this was "centroid within 4.5"", which both
        // over-credited compact units and could not see a sliver at all (one model on the marker,
        // centroid deliberately far back). Endpoint-only candidates (no move: tests, scoring paths
        // that carry a bare point) keep the centroid stand-in with its half-radius of slack.
        private static bool EndsInSeizeRange(MacroAction candidate, Position marker)
        {
            float lead = TacticalAnalysis.MinEndBaseEdgeDistanceToPoint(candidate.Move, marker);
            if (lead < float.MaxValue)
                return lead <= TacticalAnalysis.ObjectiveSeizureRadiusInches + 0.05f;
            return Distance(candidate.ProjectedCentroid, marker)
                <= TacticalAnalysis.ObjectiveSeizureRadiusInches + 1.5f;
        }

        // Garrison release (#191, Chris's game 3 - "even after the objective was 100% safe, they
        // still stayed"): ownership is sticky, so the walk-away penalty prices RE-CAPTURE risk -
        // which is zero once no living enemy can put a base within seizure range of the marker
        // before the game ends (rounds left x its best move, rush or charge). Anything alive but
        // off the battlefield (reserve, embarked cargo) could still land or spill out anywhere,
        // so its mere existence keeps every marker contestable - conservative, and moot by the
        // late rounds where the lock actually bites.
        private bool MarkerContestable(Position marker)
        {
            (float X, float Z) key = (marker.x, marker.z);
            if (_markerContestable.TryGetValue(key, out bool cached)) return cached;

            UnitData self = _activeUnit!.GetValue();
            int round = _tableState.Progress.RoundCount ?? 1;
            float movesLeft = _tableState.Progress.TotalRounds - round + 1;

            bool contestable = AnyEnemyOffBattlefield(self.PlayerID);
            if (!contestable)
            {
                foreach (DataBinding<UnitData> enemyBinding in EnemyBindings(self.PlayerID))
                {
                    UnitData enemy = enemyBinding.GetValue();
                    if (AircraftRules.IsAircraft(enemy)) continue; // can never seize or contest
                    (_, float enemyRush, float enemyCharge) = BudgetsOf(enemyBinding);
                    float reach = movesLeft * Math.Max(enemyRush, enemyCharge);
                    if (TacticalAnalysis.MinBaseEdgeDistanceToPoint(enemy, marker)
                        <= reach + TacticalAnalysis.ObjectiveSeizureRadiusInches)
                    {
                        contestable = true;
                        break;
                    }
                }
            }
            _markerContestable[key] = contestable;
            return contestable;
        }

        // The most value-weighted damage this enemy could put on any friendly OTHER than the
        // active unit next activation, at the friendlies' current positions - the alternative
        // reply the retaliation share is measured against. Mirrors the incoming computation in
        // Score (shooting at post-advance reach; melee margin at half weight when the friendly is
        // inside charge threat) so the two sides of the share are the same currency. Candidate-
        // independent (friends are where they are), so one pass serves the whole activation.
        private float BestAlternativeTargetValue(DataBinding<UnitData> enemyBinding)
        {
            if (_enemyAltTarget.TryGetValue(enemyBinding.Reference, out float cached)) return cached;

            UnitData enemy = enemyBinding.GetValue();
            EnemyFacts facts = FactsOf(enemyBinding);
            Position enemyPos = facts.Centroid;
            float best = 0f;
            foreach (DataBinding<UnitData> friendlyBinding in FriendlyBindings(_activeUnit!.GetValue().PlayerID))
            {
                if (friendlyBinding.Reference.Equals(_activeUnit.Reference)) continue;
                UnitData friendly = friendlyBinding.GetValue();
                Position friendlyPos = Centroid(friendly);
                float d = Distance(enemyPos, friendlyPos);
                float reach = Math.Max(1f, d - facts.Advance);
                // #365: ungated, exactly like the numerator in Score - both sides of the share
                // must use the same currency or a wall-discounted "us" gets compared against a
                // see-through-walls "them".
                float value = ValueFraction(CombatMath.EstimateShooting(_evaluator, enemyBinding,
                        friendlyBinding, new AttackContext(reach, AttackerMoved: true)).ExpectedWounds,
                    friendly);
                if (facts.HasMelee
                    && MeleeReachOf(enemyBinding, friendly) >= d - 1f)
                {
                    value = Math.Max(value, 0.5f * ValueFraction(CombatMath.EstimateMelee(
                        _evaluator, enemyBinding, friendlyBinding,
                        chargeOriginInches: TacticalAnalysis.ChargeOriginDistance(_tableState, enemy, friendly))
                        .AttackerAttack.ExpectedWounds, friendly));
                }
                best = Math.Max(best, value);
            }
            _enemyAltTarget[enemyBinding.Reference] = best;
            return best;
        }

        // The projected-objective deficit (best-placed opposing SIDE minus ours), half a point of
        // tilt per marker, clamped to [-1, 1] and scaled by round progress: an early deficit is
        // deployment noise, a late one is the game. Positive = we are losing the race.
        // #296: tallied per TEAM - victory pools teammates' markers (#257), so a 2v2 posture that
        // counted the teammate as an opponent read "losing" while the team was ahead.
        private float Posture()
        {
            if (_posture.HasValue) return _posture.Value;

            PlayerID us = _activeUnit!.GetValue().PlayerID;
            int ours = 0;
            var byOpposingPlayer = new Dictionary<PlayerID, int>();
            foreach (ObjectiveProjection projection in Projections())
            {
                if (!projection.ProjectedOwner.HasValue) continue;
                PlayerID owner = projection.ProjectedOwner.Value;
                if (TacticalAnalysis.AreAllied(_tableState, us, owner)) ours++;
                else byOpposingPlayer[owner] = byOpposingPlayer.TryGetValue(owner, out int n) ? n + 1 : 1;
            }
            // Pool each opposing side's markers (players with no team pool alone).
            var byOpposingSide = new Dictionary<PlayerID, int>();
            foreach ((PlayerID owner, int n) in byOpposingPlayer)
            {
                PlayerID key = owner;
                foreach (PlayerID other in byOpposingSide.Keys)
                    if (TacticalAnalysis.AreAllied(_tableState, owner, other)) { key = other; break; }
                byOpposingSide[key] = byOpposingSide.TryGetValue(key, out int n2) ? n2 + n : n;
            }
            int bestOpponent = byOpposingSide.Count == 0 ? 0 : byOpposingSide.Values.Max();

            int round = _tableState.Progress.RoundCount ?? 1;
            float roundFraction = (float)round / Math.Max(1, _tableState.Progress.TotalRounds);
            _posture = Math.Clamp((bestOpponent - ours) * 0.5f, -1f, 1f) * roundFraction;
            return _posture.Value;
        }

        // Where this enemy will plausibly stand after its next activation: one rush-budget step
        // toward its nearest attractive goal - a marker its side does not own, or one of our
        // units. Deliberately a crude, deterministic proxy (it prices ARRIVING pressure, not a
        // prediction of play), and endpoint-independent so one projection serves the activation.
        private Position ProjectedEnemyPosition(DataBinding<UnitData> enemyBinding)
        {
            if (_enemyProjected.TryGetValue(enemyBinding.Reference, out Position cached)) return cached;

            UnitData enemy = enemyBinding.GetValue();
            Position at = Centroid(enemy);
            Position? goal = null;
            float bestDistance = float.MaxValue;
            foreach (IObjective objective in _tableState.Objectives.Objects)
            {
                if (objective.OwnerID.HasValue
                    && TacticalAnalysis.AreAllied(_tableState, enemy.PlayerID, objective.OwnerID.Value))
                    continue; // #296: a marker the enemy's SIDE holds is no goal of theirs
                float d = Distance(at, objective.Position);
                if (d < bestDistance) { bestDistance = d; goal = objective.Position; }
            }
            foreach (DataBinding<UnitData> friendly in FriendlyBindings(_activeUnit!.GetValue().PlayerID))
            {
                Position p = Centroid(friendly.GetValue());
                float d = Distance(at, p);
                if (d < bestDistance) { bestDistance = d; goal = p; }
            }

            Position result = at;
            if (goal != null && bestDistance > 0.01f)
            {
                float step = Math.Min(BudgetsOf(enemyBinding).Rush, bestDistance);
                result = new Position(at.x + (goal.Value.x - at.x) / bestDistance * step,
                    at.z + (goal.Value.z - at.z) / bestDistance * step);
            }
            _enemyProjected[enemyBinding.Reference] = result;
            return result;
        }

        // Longest effective weapon range this enemy has against the active unit - the cheap
        // precheck that keeps the arriving-pressure term from paying a CombatMath estimate for
        // every distant enemy at every candidate endpoint.
        // #479: defenderMoved is the incoming estimate's AttackContext.DefenderMoved (the #459 assumption about us).
        private float EnemyMaxRangeAgainstUs(DataBinding<UnitData> enemyBinding, bool? defenderMoved = null)
        {
            if (_enemyMaxRange.TryGetValue((enemyBinding.Reference, defenderMoved), out float cached)) return cached;
            UnitData self = _activeUnit!.GetValue();
            AssumedTokens? assumed = defenderMoved switch
            {
                true => AssumedTokens.Present(self, Rules.Foundation.TokenType.MovedThisRound),
                false => AssumedTokens.Absent(self, Rules.Foundation.TokenType.MovedThisRound),
                null => null,
            };
            float range = TacticalAnalysis.MaxWeaponRange(enemyBinding.GetValue(), self, _evaluator, assumed);
            _enemyMaxRange[(enemyBinding.Reference, defenderMoved)] = range;
            return range;
        }

        // Longest effective range the active unit has against this enemy (0 = no gun that reaches it at all).
        private float OurMaxRangeAgainst(DataBinding<UnitData> enemyBinding)
        {
            if (_ourMaxRange.TryGetValue(enemyBinding.Reference, out float cached)) return cached;
            float range = TacticalAnalysis.MaxWeaponRange(
                _activeUnit!.GetValue(), enemyBinding.GetValue(), _evaluator);
            _ourMaxRange[enemyBinding.Reference] = range;
            return range;
        }

        private bool AnyEnemyOffBattlefield(PlayerID us)
        {
            foreach (IArmy army in _tableState.Armies.Objects)
            {
                if (TacticalAnalysis.AreAllied(_tableState, us, army.PlayerID)
                    || army is not ArmyData data) continue;
                foreach (DataBinding<UnitData> unit in data.UnitBindings)
                    if (unit.GetValue().Models.Any(m => m.GetIsAlive())
                        && !unit.GetValue().GetIsOnBattlefield())
                        return true;
            }
            return false;
        }

        // Keyed on the ACTION TYPE the executor will declare, not the intent: the engine's shoot
        // gate compares the actual moved distance to the advance-and-shoot cap, so only Hold and
        // Advance plans keep the volley. Keying on intent said Escort/SeekCoverFrom (both planned
        // as Rush) could shoot after - phantom offense that made gunline units "seek cover" or
        // "escort" every round instead of firing (#16 RL-row collapse: Warriors fired 0-1 times
        // per game; the RL row was the only one below the 50% gate line).
        //
        // #425 Cumbersome ("can't shoot when moving"): only Hold keeps the volley - the engine's shoot gate
        // closes after ANY move, so an Advance plan must not be credited a shot it can never take.
        private bool CanShootAfter(MacroAction candidate) =>
            candidate.ActionType == EActionType.Hold
            || (candidate.ActionType == EActionType.Advance && ActiveShootsAfterMoving());

        /// <summary>
        /// #473: can any living model of the active unit hit <paramref name="enemyBinding"/> with a ranged weapon
        /// from where it stands, unmoved? The shoot stage's own per-model test
        /// (<see cref="ShotEligibility.CanHitAny(Position, IBaseShape, Float2, IReadOnlyList{IModel}, IReadOnlyList{ITerrain}, float, bool?[])"/>):
        /// base-to-base range with the range rules folded in, and a sight line per model against terrain plus
        /// every other unit's bases. It is the Choose Action gate's answer bar the target-restriction rules
        /// (resolve-first, closest-target, Quick Shot marks), which need the game context and only remove targets.
        /// </summary>
        private bool AnyModelCanFireAt(DataBinding<UnitData> enemyBinding)
        {
            UnitData self = _activeUnit!.GetValue();
            UnitData enemy = enemyBinding.GetValue();
            List<ITerrain> blockers = FireBlockersAgainst(enemyBinding);
            foreach (DataBinding<ModelData> modelBinding in _activeUnit.ModelBindings())
            {
                ModelData model = modelBinding.GetValue();
                if (model.GetIsAlive() && ModelCanFireAt(model, self, enemy, blockers) == true) return true;
            }
            return false;
        }

        private List<ITerrain> FireBlockersAgainst(DataBinding<UnitData> enemyBinding)
        {
            if (!_fireBlockers.TryGetValue(enemyBinding.Reference, out List<ITerrain>? blockers))
            {
                _fireBlockerSet ??= LineOfSightUtilities.BuildModelBlockerSet(_tableState, _activeUnit!.GetValue(),
                    _seeThroughFriendlyUnits);
                blockers = TerrainSnapshot().Concat(_fireBlockerSet.Excluding(enemyBinding.GetValue())).ToList();
                _fireBlockers[enemyBinding.Reference] = blockers;
            }
            return blockers;
        }

        // Null = the model carries no ranged weapon that could ever reach this enemy; otherwise whether one of
        // them has a target model in range and sight from where the model stands.
        private bool? ModelCanFireAt(ModelData model, UnitData self, UnitData enemy, List<ITerrain> blockers)
        {
            bool armed = false;
            bool?[]? sight = null;
            foreach (Weapon weapon in model.Weapons)
            {
                if (weapon.RangeInches <= 0f) continue;
                float range = RangeRuleQueries.EffectiveRange(self, weapon, enemy, _evaluator);
                if (range <= 0f) continue;
                armed = true;
                bool ignoresSight = SightRuleQueries.IgnoresTerrain(self, weapon, _evaluator, attackerMoved: false);
                sight ??= new bool?[enemy.Models.Count];
                if (ShotEligibility.CanHitAny(model.PositionBinding.GetValue(), model.BaseShape, model.Facing,
                        enemy.Models, ignoresSight ? null : blockers, range, sight))
                    return true;
            }
            return armed ? false : null;
        }

        /// <summary>
        /// #474: of the active unit's living models that carry a gun able to reach <paramref name="enemyBinding"/>
        /// at all, the share that would have a target model in range and sight with the whole formation shifted
        /// by (<paramref name="dx"/>, <paramref name="dz"/>) - 1 when every rifle has a target, 0 when none has.
        /// <para>
        /// A scoring estimate, cheaper than the shoot stage's gate and not a substitute for it: sight is tested
        /// against <see cref="SightSnapshot"/> (terrain, and friendly units unless the house rule sees through
        /// them) but not against other enemy bases, the formation is assumed to move rigidly (the movement
        /// planner may do better), and it counts models rather than firepower.
        /// </para>
        /// </summary>
        private float FireShare(DataBinding<UnitData> enemyBinding, float dx, float dz, bool attackerMoved)
        {
            var key = (enemyBinding.Reference, attackerMoved, (int)MathF.Round(dx * 4f), (int)MathF.Round(dz * 4f));
            if (_fireShare.TryGetValue(key, out float known)) return known;

            UnitData enemy = enemyBinding.GetValue();
            List<ModelReach> shooters = ModelReachAgainst(enemyBinding, attackerMoved);
            List<ITerrain> blockers = SightSnapshot();
            int firing = 0;
            foreach (ModelReach shooter in shooters)
            {
                var from = new Position(shooter.Position.x + dx, shooter.Position.z + dz);
                float longest = Math.Max(shooter.SightRange, shooter.BlindRange);
                foreach (IModel target in enemy.Models)
                {
                    if (!target.GetIsAlive()) continue;
                    if (target.Position.x == 0f && target.Position.z == 0f) continue;
                    float distance = DistanceUtilities.GetBaseToBaseDistanceInches_3D(from, target.Position,
                        shooter.Shape, shooter.Facing, target.BaseShape, target.Facing);
                    if (distance > longest) continue;
                    if (distance > shooter.BlindRange
                        && !LineOfSightUtilities.HasLineOfSight(from, target.Position, blockers)) continue;
                    firing++;
                    break;
                }
            }
            float share = shooters.Count == 0 ? 0f : (float)firing / shooters.Count;
            _fireShare[key] = share;
            return share;
        }

        // Each living model's longest reach against this enemy with a weapon that needs a sight line and with
        // one that does not (Indirect on a Hold). Models with neither are left out.
        private List<ModelReach> ModelReachAgainst(DataBinding<UnitData> enemyBinding, bool attackerMoved)
        {
            if (_modelReach.TryGetValue((enemyBinding.Reference, attackerMoved), out List<ModelReach>? cached))
                return cached;
            UnitData self = _activeUnit!.GetValue();
            UnitData enemy = enemyBinding.GetValue();
            var reaches = new List<ModelReach>();
            foreach (DataBinding<ModelData> modelBinding in _activeUnit.ModelBindings())
            {
                ModelData model = modelBinding.GetValue();
                if (!model.GetIsAlive()) continue;
                float sightRange = 0f, blindRange = 0f;
                foreach (Weapon weapon in model.Weapons)
                {
                    if (weapon.RangeInches <= 0f) continue;
                    float range = RangeRuleQueries.EffectiveRange(self, weapon, enemy, _evaluator);
                    if (range <= 0f) continue;
                    if (SightRuleQueries.IgnoresTerrain(self, weapon, _evaluator, attackerMoved))
                        blindRange = Math.Max(blindRange, range);
                    else
                        sightRange = Math.Max(sightRange, range);
                }
                if (sightRange <= 0f && blindRange <= 0f) continue;
                reaches.Add(new ModelReach(model.PositionBinding.GetValue(), model.BaseShape, model.Facing,
                    sightRange, blindRange));
            }
            _modelReach[(enemyBinding.Reference, attackerMoved)] = reaches;
            return reaches;
        }

        /// <summary>
        /// #473: does the active unit have anything to shoot from where it stands, unmoved? The search's action
        /// space asks before it offers a Hold as Shoot (<see cref="Search.TacticianActionSpace"/>).
        /// </summary>
        internal bool ActiveHasFireableTarget()
        {
            if (_activeHasFireableTarget is bool known) return known;
            bool any = false;
            if (_activeUnit != null && _activeUnit.GetValue().GetRangedWeapons().Count > 0)
            {
                foreach (DataBinding<UnitData> enemyBinding in EnemyBindings(_activeUnit.GetValue().PlayerID))
                {
                    if (!AnyModelCanFireAt(enemyBinding)) continue;
                    any = true;
                    break;
                }
            }
            _activeHasFireableTarget = any;
            return any;
        }

        private bool ActiveShootsAfterMoving() =>
            _activeShootsAfterMoving ??= ActionRestrictionQueries.ShootingAfterMovingForbiddenBy(
                _activeUnit!.GetValue(), _evaluator) == null;

        private bool ActiveMayCharge() =>
            _activeMayCharge ??= ActionRestrictionQueries.MayDeclare(
                _activeUnit!.GetValue(), _evaluator, EActionType.Charge);

        // #363: terrain doesn't change inside an activation - one snapshot serves every
        // (candidate x enemy) sight test of the plan. #376 also feeds it to the mobility queries
        // (Grounded Speed) so the planner's numbers match the move resolver's.
        private List<ITerrain> TerrainSnapshot() =>
            _terrainSnapshot ??= _tableState.Terrain.Objects.ToList();

        // #361: the CIRCUMSCRIBED radius of the active unit's largest living base - the gradient must route with
        // the same clearance the move planner does (see MovementPlanner.TerrainClearanceRadius), or the score
        // steers toward corridors the candidates cannot take. Once per activation (#474 perf).
        private float RouteBaseRadius()
        {
            if (_routeBaseRadius.HasValue) return _routeBaseRadius.Value;
            float radius = 0f;
            bool any = false;
            foreach (IModel model in _activeUnit!.GetValue().Models)
            {
                if (!model.GetIsAlive()) continue;
                any = true;
                radius = Math.Max(radius, model.BaseShape.CircumscribedRadiusInches);
            }
            _routeBaseRadius = any ? radius : 0.5f;
            return _routeBaseRadius.Value;
        }

        // #474 perf: the enemies Score walks, listed once per activation. The walk filters every enemy unit
        // through its token list (on the battlefield?) and Score runs ~30 times per decision on a frozen board.
        private List<DataBinding<UnitData>> ScoreEnemies(PlayerID us) =>
            _scoreEnemies ??= EnemyBindings(us).ToList();

        // #442 (#446): the expected wounds of the "activates in Dangerous terrain" test (WoundsToDestroy / 6) as a
        // value fraction, when the candidate leaves the unit standing in a Dangerous piece; 0 otherwise.
        //
        // #466: graded by how much of the unit is still in the piece. One base in it owes the whole test, so
        // the full cost is the floor; on top, the share of the unit left standing in it scales the cost up
        // to (1 + MoveDangerousDepth) - a unit deep in a (usually also Difficult) piece will not clear it
        // next activation either and owes a second test, while one toe in is out with any move. Flat, the
        // cost cancelled between candidates that all ended somewhere in the piece and "most of the way
        // out" earned nothing - how the Biker Sisters came to shuffle sideways inside their own mire.
        // No cost in the last round: the test is owed at the unit's NEXT activation, and there is none.
        private float DangerousEndCost(MacroAction candidate)
        {
            if (IgnoresAllTerrain) return 0f;
            if (RoundEndProjection.IsLastRound(_tableState)) return 0f;
            UnitData self = _activeUnit!.GetValue();
            int inside = TacticalAnalysis.ModelsEndingInDangerousTerrain(self,
                candidate.Intent == EMacroIntent.Hold ? null : candidate.Move, TerrainSnapshot());
            if (inside == 0) return 0f;
            int living = Math.Max(1, self.Models.Count(m => m.GetIsAlive()));
            float share = Math.Min(1f, inside / (float)living);
            return ValueFraction(self.GetWoundsToDestroy() / 6f, self)
                * (1f + TacticianWeights.MoveDangerousDepth * share);
        }

        // #384: what a SIGHT test must clear from a candidate endpoint - terrain, plus other
        // friendly units' bases when the see-through-allies house rule is off (official rules).
        // Distance/mobility queries keep using TerrainSnapshot(): model bases are not terrain.
        private List<ITerrain> SightSnapshot()
        {
            if (_sightSnapshot != null) return _sightSnapshot;
            _sightSnapshot = _seeThroughFriendlyUnits || _activeUnit == null
                ? TerrainSnapshot()
                : TerrainSnapshot()
                    .Concat(LineOfSightUtilities.BuildFriendlySightBlockers(
                        _tableState, _activeUnit.GetValue()))
                    .ToList();
            return _sightSnapshot;
        }

        // #365: every enemy's melee threat to us, reachable or not - the denominator the habit's
        // melee half is a share OF. Endpoint-independent, so one pass per activation serves every
        // candidate; the per-candidate question ("can it reach HERE") is asked in Score.
        /// <summary>
        /// The denominator for the habit's melee half (#365): total melee threat from enemies that
        /// could RELEVANTLY reach us this activation. Endpoint-independent - it asks how hard they
        /// hit, not from where - so it is cached per activation.
        ///
        /// #365 slice 2a: it originally summed EVERY melee-capable enemy on the table, which
        /// diluted the penalty to nothing against a melee-heavy army - eight melee units on the
        /// board made one pack reaching the covered corridor side worth ~1/8 of the denominator
        /// (~-0.006 against a cover bonus of up to +0.05), which is the same order as the slice-1b
        /// corridor failure this half exists to prevent. The pins missed it because both corridor
        /// scenes have exactly one melee enemy.
        ///
        /// Relevance mirrors the numerator's reach test, but against the whole candidate ENVELOPE
        /// (our longest legal move) instead of one endpoint - so every enemy that any candidate
        /// could walk into counts, and a blob idling across the table counts for nothing.
        /// </summary>
        private float MeleeThreatTotal()
        {
            if (_meleeThreatTotal.HasValue) return _meleeThreatTotal.Value;
            UnitData self = _activeUnit!.GetValue();
            Position now = Centroid(self);
            float envelope = BudgetsOf(_activeUnit!).Rush;
            float total = 0f;
            foreach (DataBinding<UnitData> enemyBinding in EnemyBindings(self.PlayerID))
            {
                EnemyFacts facts = FactsOf(enemyBinding);
                if (!facts.HasMelee) continue;
                // The same slack the per-endpoint test uses, so an enemy that reaches SOME endpoint
                // is always in the denominator it is scored against.
                if (facts.ThreatReach < Distance(now, facts.Centroid) - envelope - 1f) continue;
                total += 0.5f * ValueFraction(MeleeEnemyVs(enemyBinding, 0f).AttackerAttack.ExpectedWounds, self);
            }
            _meleeThreatTotal = total;
            return total;
        }

        private static float ValueFraction(float expectedWounds, UnitData target)
        {
            float remaining = Math.Max(1f, target.RemainingWounds);
            return Math.Min(1f, expectedWounds / remaining) * TacticalAnalysis.UnitValue(target) / 100f;
        }

        // Charge maps to Charge; Hold maps to Shoot (stand and fire) or Pass; everything else moves.
        // Dispatch keys on the candidate's ACTION TYPE for charges: an out-of-reach M5 candidate is
        // a rush-budget approach (EActionType.Rush) and plays as a plain move (#191 A4 gate fix).
        // #191 B2: internal so the search's action space maps its edges with THIS function - the edge
        // vocabulary is provably the planner's (docs/tactician-b2-design.md sec 3.2).
        internal static string? ActionNameFor(MacroAction candidate, IReadOnlyList<string> validOptions)
        {
            if (candidate.ActionType == EActionType.Charge)
                return candidate.Feasibility == EFeasibility.Reachable
                    && validOptions.Contains(ChooseActionStage.CHARGE_CHOICE_NAME)
                    ? ChooseActionStage.CHARGE_CHOICE_NAME : null;

            switch (candidate.Intent)
            {
                case EMacroIntent.Hold:
                    if (validOptions.Contains(ChooseActionStage.SHOOT_CHOICE_NAME))
                        return ChooseActionStage.SHOOT_CHOICE_NAME;
                    return validOptions.Contains(ChooseActionStage.PASS_CHOICE_NAME)
                        ? ChooseActionStage.PASS_CHOICE_NAME : null;
                default:
                    return validOptions.Contains(ChooseActionStage.MOVEMENT_CHOICE_NAME)
                        ? ChooseActionStage.MOVEMENT_CHOICE_NAME : null;
            }
        }

        // #296: ENEMIES are the players not allied with us - in a 2v2 the old PlayerID comparison
        // put the teammate's 3k army in every threat/retaliation/approach term.
        private IEnumerable<DataBinding<UnitData>> EnemyBindings(PlayerID us)
        {
            foreach (IArmy army in _tableState.Armies.Objects)
            {
                if (TacticalAnalysis.AreAllied(_tableState, us, army.PlayerID)
                    || army is not ArmyData data) continue;
                foreach (DataBinding<UnitData> unit in data.UnitBindings)
                    if (unit.GetValue().Models.Any(m => m.GetIsAlive())
                        && unit.GetValue().GetIsOnBattlefield())
                        yield return unit;
            }
        }

        private static Position Centroid(UnitData unit)
        {
            var alive = unit.Models.Where(m => m.GetIsAlive()).ToList();
            if (alive.Count == 0) return new Position(0f, 0f);
            return new Position(alive.Average(m => m.Position.x), alive.Average(m => m.Position.z));
        }

        private static float Distance(Position a, Position b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }
    }
}
