using System;
using System.Collections.Generic;
using FDG.Rules.Definitions;
using FDG.Rules.Foundation;

namespace FDG.Rules.Dispatch.Contexts
{
    /// <summary>
    /// Fires at <see cref="EHookID.Shooting_OnHitRollModifier"/>: adjusting Quality
    /// or per-roll modifiers before rolling to hit. Carries the attacker-to-target
    /// distance (Stealth &gt; 9"), whether the attacker moved this activation
    /// (Indirect's -1 after moving), whether the attack is melee (the hit-roll stages
    /// are shared with shooting), and whether the attacker is charging (Thrust's +1 to hit).
    /// </summary>
    /// <param name="ChargeOriginDistanceInches">How far the defender was when the charging unit's activation
    /// began. 0 for shooting and for a non-charge melee swing. See <see cref="IHasAttackOriginDistance"/>:
    /// the "shot or charged from over 9\" away" defensive rules (Changebound, Guarded, ...) gate here, and a
    /// live-distance check can never see a charge because melee resolves in base contact.</param>
    /// <param name="TerrainPieces">The table's terrain pieces, for terrain-proximity conditions (the
    /// Grounded family). Null/empty on paths that cannot supply it (AI valuation, synthetic hits); see
    /// <see cref="IHasTerrain"/>.</param>
    /// <param name="ClosestValidTarget">#478: whether the engine judged this attack's target the closest valid one when
    /// it was declared (<see cref="IHasShootChargeTarget.IsClosestValidTarget"/>). False by default - estimators that
    /// cannot know never assume it.</param>
    public sealed record HitRollModifierContext(
        IUnit Attacker, IUnit Target, float DistanceInches, bool AttackerMoved = false,
        bool IsMelee = false, bool IsCharging = false, float ChargeOriginDistanceInches = 0f,
        EUnpredictableBranch UnpredictableBranch = EUnpredictableBranch.None,
        IReadOnlyList<ITerrain>? TerrainPieces = null, bool ClosestValidTarget = false)
        : IHookContext, IHasDistance, IHasAttackerMoved, IHasCombatKind, IHasCharging, IHasTarget,
            IHasAttackOriginDistance, IHasUnpredictableBranch, IHasTerrain, IHasShootChargeDistance,
            IHasShootChargeTarget
    {
        public EHookID Hook => EHookID.Shooting_OnHitRollModifier;

        public float AttackOriginDistanceInches => IsMelee ? ChargeOriginDistanceInches : DistanceInches;

        // #432: spell damage never fires this hook (synthetic hits skip the to-hit roll), so no spell exclusion here.
        public float? ShootingDistanceInches => IsMelee ? null : DistanceInches;

        public float? ChargeDistanceInches => IsMelee && IsCharging ? ChargeOriginDistanceInches : null;

        // #479 follow-up: a shot, or the charger's swing (spells never fire this hook).
        public bool IsShootingOrCharging => !IsMelee || IsCharging;

        // #478: the engine's "closest valid target" decision for this attack (ICombatMetadata.IsClosestValidTarget),
        // never true for an attack that is not a shot or a charge.
        public bool IsClosestValidTarget => ClosestValidTarget && IsShootingOrCharging;

        public IReadOnlyList<ITerrain> Terrain => TerrainPieces ?? Array.Empty<ITerrain>();
    }
}
