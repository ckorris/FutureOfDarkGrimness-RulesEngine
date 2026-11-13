using FDG.Data;
using Newtonsoft.Json;

namespace FDG.StageResolution.Requests
{
    public class PlaceObjectsRequest<T> : IStageTaskRequest<CancellableResult<List<PlacedObjectEntry<T>>>>
    {
        public PlayerID TargetPlayerID { get; }

        public TaskID TaskID { get; }

        public string TaskName { get; }

        public string DisplayName { get; }

        /// <summary>
        /// The region models must be placed within — any <see cref="IBoundedZone"/> (a rectangular
        /// deployment zone, or a circular disembark zone, …). Carried by value (serialized polymorphically
        /// via the message layer's <c>TypeNameHandling.Auto</c>) rather than as a store reference, so the
        /// request fully describes its own placement shape. Resolvers scan <see cref="IBoundedZone.Bounds"/>
        /// and reject points outside the true shape via <see cref="IZone.IsPointWithinZone"/>.
        /// </summary>
        public IBoundedZone DeploymentZone { get; }

        public IReadOnlyList<DataBinding<T>> ModelsToPlace { get; }

        /// <summary>
        /// When &gt; 0, placed objects must end at least this far (base-edge ignored; center distance)
        /// from every live enemy model. Used by Ambush reserve arrival and Reinforcement ("over 9" from
        /// enemies"); 0 for normal deployment. Scout and Vanguard-style repositions exempt SOME enemies
        /// ("non-Scout", "non-Vanguard"), so they carry their clause as <see cref="EnemyKeepOutDiscs"/>
        /// instead (#426).
        /// </summary>
        public float MinDistanceFromEnemiesInches { get; }

        /// <summary>
        /// #029: when set, the unit must come onto the table touching a table edge — at least one placed
        /// model's base must touch an edge of <see cref="DeploymentZone"/>'s bounds (the whole table, for the
        /// Aircraft off-table redeploy that uses this). See <see cref="PlacementUtilities.TouchesZoneEdge"/>.
        /// </summary>
        public bool MustTouchTableEdge { get; }

        /// <summary>
        /// When &gt; 0, each placed model must end within this many inches of the position it currently
        /// occupies — a per-model radius, not a shared zone. Used by the reposition-at-activation rules
        /// (#197: Wolfborn / Bounding / Rapid Blink, "you may place all models with this rule anywhere fully
        /// within D3\" of their position"). Unlike a move, nothing is required of the path: a placement may
        /// cross terrain and enemies, so long as the destination itself is legal. 0 = unconstrained, which is
        /// every deployment / reserve-arrival placement.
        /// <para>The start position is read from each model's live <c>Position</c>, so a resolver must
        /// validate before mutating any of them — which is already how <c>PlacedObjectEntry</c> works.</para>
        /// </summary>
        public float MaxDistanceFromStartInches { get; }

        /// <summary>
        /// #471: when &gt; 0 (and below <see cref="MaxDistanceFromStartInches"/>), the radius a model may be
        /// placed within at no cost. A placement that puts ANY model past it - still inside the max radius -
        /// is legal but carries the consequence <see cref="BeyondFreeDistanceNote"/> describes. Teleport 3.6:
        /// 3" free (Advance/Charge), up to 6" as a Rush. The stage reads the band back off the reply
        /// (<see cref="PlacementBandRules"/>), so a resolver only has to show it. 0 = one band, no consequence.
        /// </summary>
        public float FreeDistanceFromStartInches { get; }

        /// <summary>
        /// #471: one line, worded by the stage, saying what placing a model past
        /// <see cref="FreeDistanceFromStartInches"/> costs ("Beyond 3\": a Rush - no shooting or charging this
        /// activation."). Resolvers show it while any model sits in the outer band. Empty with no free band.
        /// </summary>
        public string BeyondFreeDistanceNote { get; }

        /// <summary>
        /// #471: when non-empty, a placement that uses the outer band may not leave any model inside the
        /// 1" enemy standoff (<see cref="FDG.Utilities.ForcedChargeUtilities"/>) - the unit would owe a charge
        /// its Rush forbids. This is the reason a resolver shows for such a spot; the stage rejects it too.
        /// </summary>
        public string BeyondFreeDistanceStandoffNote { get; }

        /// <summary>
        /// Whether the resolver should offer a Back button that abandons the placement. True only for
        /// Disembark, an action the player chose from the action menu and can decline before any model is
        /// repositioned. False for placements the player cannot refuse - deployment, Scout, Ambush arrival,
        /// transport spillout - where a Cancelled reply has nowhere to return to.
        /// </summary>
        public bool AllowCancel { get; }

        /// <summary>
        /// #197 P22: additional per-source enemy keep-out regions a placed model must land strictly
        /// outside of, on top of <see cref="MinDistanceFromEnemiesInches"/> (Repel Ambushers: 12" around
        /// each living model of a repelling enemy unit). Built by <c>AmbushArrivalRules</c> at request
        /// build. #426: also how a clause that exempts some enemies travels - Scout's "over 9" away from
        /// non-Scout enemy units" and Vanguard's "non-Vanguard" (<c>EnemyKeepOutRules</c>). Judge legality
        /// through <see cref="PlacementDistanceRules"/>, never by reading this list alone — the waiver
        /// discs below can override it.
        /// </summary>
        public IReadOnlyList<PlacementDisc> EnemyKeepOutDiscs { get; }

        /// <summary>
        /// #426: one line, worded by the stage, saying what <see cref="EnemyKeepOutDiscs"/> are - the reason
        /// a resolver shows when a spot lands inside one ("Too close to a non-Scout enemy unit - ..."). Built
        /// from the same numbers as the discs, so no front end restates a distance. Empty = the discs are
        /// Ambush's Repel Ambushers keep-aways, which the resolvers word themselves.
        /// </summary>
        public string EnemyKeepOutNote { get; }

        /// <summary>
        /// #197 P22: regions inside which a placed model ignores EVERY enemy-distance restriction — both
        /// <see cref="MinDistanceFromEnemiesInches"/> and <see cref="EnemyKeepOutDiscs"/> (Ambush Beacon:
        /// 6" around each living model of a friendly beacon unit; owner-ruled per-model and
        /// overrides-both, 2026-07-28). Zone containment, overlap, cohesion and terrain still apply.
        /// </summary>
        public IReadOnlyList<PlacementDisc> EnemyDistanceWaiverDiscs { get; }

        /// <summary>
        /// One line telling the player what backing out of THIS placement does, for the Back button's
        /// tooltip. Meaningful only when <see cref="AllowCancel"/> is set. Worded by the stage, because
        /// only the stage knows where a cancel returns to — the resolver used to hard-code Disembark's
        /// "the unit stays aboard its transport", which became a lie the moment a second placement
        /// allowed cancelling (#308 deployment).
        /// </summary>
        public string CancelHint { get; }

        // displayName: what the #322 "Waiting on" HUD shows the other players. taskName stays the
        // machine-matched discriminator (the Tactician placement resolver switches on it), so game
        // wording - including per-unit text like "Deploying Warriors" - belongs here, never there.
        [JsonConstructor]
        public PlaceObjectsRequest(PlayerID targetPlayerID, TaskID taskID, string taskName,
            IBoundedZone deploymentZone, IReadOnlyList<DataBinding<T>> modelsToPlace,
            float minDistanceFromEnemiesInches = 0f, bool mustTouchTableEdge = false, bool allowCancel = false,
            float maxDistanceFromStartInches = 0f,
            IReadOnlyList<PlacementDisc>? enemyKeepOutDiscs = null,
            IReadOnlyList<PlacementDisc>? enemyDistanceWaiverDiscs = null,
            string cancelHint = "", string? displayName = null, string enemyKeepOutNote = "",
            float freeDistanceFromStartInches = 0f, string beyondFreeDistanceNote = "",
            string beyondFreeDistanceStandoffNote = "")
        {
            FreeDistanceFromStartInches = freeDistanceFromStartInches;
            BeyondFreeDistanceNote = beyondFreeDistanceNote ?? "";
            BeyondFreeDistanceStandoffNote = beyondFreeDistanceStandoffNote ?? "";
            MaxDistanceFromStartInches = maxDistanceFromStartInches;
            TargetPlayerID = targetPlayerID;
            TaskID = taskID;
            TaskName = taskName;
            DisplayName = displayName ?? taskName;
            DeploymentZone = deploymentZone;
            ModelsToPlace = modelsToPlace;
            MinDistanceFromEnemiesInches = minDistanceFromEnemiesInches;
            MustTouchTableEdge = mustTouchTableEdge;
            AllowCancel = allowCancel;
            EnemyKeepOutDiscs = enemyKeepOutDiscs ?? Array.Empty<PlacementDisc>();
            EnemyDistanceWaiverDiscs = enemyDistanceWaiverDiscs ?? Array.Empty<PlacementDisc>();
            CancelHint = cancelHint;
            EnemyKeepOutNote = enemyKeepOutNote ?? "";
        }

        public PlaceObjectsRequest(PlayerID targetPlayerID, string taskName,
            IBoundedZone deploymentZone, IReadOnlyList<DataBinding<T>> modelsToPlace,
            float minDistanceFromEnemiesInches = 0f, bool mustTouchTableEdge = false, bool allowCancel = false,
            float maxDistanceFromStartInches = 0f,
            IReadOnlyList<PlacementDisc>? enemyKeepOutDiscs = null,
            IReadOnlyList<PlacementDisc>? enemyDistanceWaiverDiscs = null,
            string cancelHint = "", string? displayName = null, string enemyKeepOutNote = "",
            float freeDistanceFromStartInches = 0f, string beyondFreeDistanceNote = "",
            string beyondFreeDistanceStandoffNote = "")
            : this(targetPlayerID, new TaskID(Guid.NewGuid()), taskName, deploymentZone, modelsToPlace,
                minDistanceFromEnemiesInches, mustTouchTableEdge, allowCancel, maxDistanceFromStartInches,
                enemyKeepOutDiscs, enemyDistanceWaiverDiscs, cancelHint, displayName, enemyKeepOutNote,
                freeDistanceFromStartInches, beyondFreeDistanceNote, beyondFreeDistanceStandoffNote)
        {
        }

        public Task<CancellableResult<List<PlacedObjectEntry<T>>>> Resolve(CancellableResult<List<PlacedObjectEntry<T>>> resolution)
        {
            return Task.FromResult(resolution);
        }
    }

    // Facing (#150), when present, is the yaw facing (a unit normal) to give the placed model — set by the GUI
    // deploy resolver's rotation. Null → facing is left unchanged (its default / prior value).
    public record PlacedObjectEntry<T>(DataBinding<T> Binding, Position Position, Float2? Facing = null);
}
