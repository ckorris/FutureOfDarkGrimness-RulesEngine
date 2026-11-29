using FDG.Data;
using Newtonsoft.Json;

namespace FDG.StageResolution.Requests
{
    /// <summary>
    /// The melee "which unit do I fight" decision - its own request type (the A4-1 pattern:
    /// resolvers dispatch on TYPE, not prompt text), split from the generic
    /// <see cref="CancellableSelectionRequest{T}"/> which also serves pre-attack targeting (#100).
    /// The Tactician replaces exactly this decision (#191 A4-3).
    /// </summary>
    public class ChooseMeleeDefenderRequest : CancellableSelectionRequest<UnitData>
    {
        /// <summary>The #322 "Waiting on" wording for this decision.</summary>
        public const string DISPLAY_NAME = "Choosing a Melee Target";

        public ChooseMeleeDefenderRequest(PlayerID targetPlayerID, string instructions,
            IReadOnlyList<ValidOption> validOptions, IReadOnlyList<InvalidOption> invalidOptions,
            IReadOnlyList<UnitID>? closestValidTargets = null, string? closestTargetReaders = null)
            : base(targetPlayerID, instructions, validOptions, invalidOptions,
                displayName: DISPLAY_NAME)
        {
            ClosestValidTargets = closestValidTargets;
            ClosestTargetReaders = closestTargetReaders;
        }

        // #480 review: the display name is carried too (it was dropped, so a round-tripped or relabelled copy read the
        // generic "Select UnitData"); older JSON without it gets this request's own wording.
        [JsonConstructor]
        public ChooseMeleeDefenderRequest(PlayerID targetPlayerID, TaskID taskID, string instructions,
            IReadOnlyList<ValidOption> validOptions, IReadOnlyList<InvalidOption> invalidOptions,
            IReadOnlyList<UnitID>? closestValidTargets = null, string? closestTargetReaders = null,
            string? displayName = null)
            : base(targetPlayerID, taskID, instructions, validOptions, invalidOptions, displayName ?? DISPLAY_NAME)
        {
            ClosestValidTargets = closestValidTargets;
            ClosestTargetReaders = closestTargetReaders;
        }

        /// <summary>
        /// #480 (OPR 3.6.1 "charges the closest valid target"): the valid options a charge at would be at the closest valid
        /// target - the engine's own judgement (<c>ClosestValidTarget.IsClosestChargeTarget</c>, the activation-start
        /// snapshot and the charge budget declared before the move), the same value the charger's swings then carry. When a
        /// charge contacts two units this is what decides whether Brutal / Havocbound / a Versatile pick apply. Null on old
        /// wire / replay data and when the charger has no rule that reads it (see <see cref="ClosestTargetReaders"/>).
        /// </summary>
        public IReadOnlyList<UnitID>? ClosestValidTargets { get; }

        /// <summary>
        /// #480: the charger's rules that read the closest-valid-target fact, comma-joined for display (the ranged request's
        /// <c>ClosestTargetReaders</c> twin), or null when none does - resolvers then say nothing about closeness.
        /// </summary>
        public string? ClosestTargetReaders { get; }

        /// <summary>Whether a charge at <paramref name="option"/> would be at the closest valid target (false when unknown).</summary>
        public bool IsClosestValidTarget(DataBinding<UnitData> option) =>
            ClosestValidTargets != null && ClosestValidTargets.Contains(option.GetValue().ID);
    }
}
