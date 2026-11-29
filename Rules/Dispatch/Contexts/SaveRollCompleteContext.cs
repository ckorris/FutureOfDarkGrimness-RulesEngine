using System;
using System.Collections.Generic;
using FDG.Rules.Definitions;
using FDG.Rules.Foundation;

namespace FDG.Rules.Dispatch.Contexts
{
    /// <summary>
    /// Fires at <see cref="EHookID.Shooting_OnSaveRollComplete"/>: after defense
    /// rolls, before applying wounds. Carries the unmodified save rolls as an
    /// <see cref="IDiceResults"/> histogram (so rules reacting to natural results,
    /// e.g. Bane re-rolling unmodified Defense 6s, read <c>UnmodifiedSaveRolls.At(6)</c>
    /// and stay correct under the probabilistic roller). Attacker is the source of
    /// the attack; Defender holds the saves.
    ///
    /// <see cref="IsMelee"/> distinguishes the shooting and melee uses of this hook
    /// (the save flow is shared) so combat-kind-gated save-side rules (e.g. a
    /// "when shooting" Shred/Bane/Unstoppable variant) can read <c>Not(IsMelee)</c>
    /// — the same threading <see cref="HitRollCompleteContext"/> has on the hit side.
    /// <see cref="IsSpell"/> marks wounds resolved through the spell-damage pipeline
    /// (spell-facet rules like Resistance's ignore-on-2+ read <c>IsSpell</c>), the
    /// same flag <see cref="HitRollCompleteContext"/> carries on the hit side.
    /// </summary>
    /// <param name="DistanceInches">Attacker-to-defender distance, carried so save-side rules can be
    /// range-gated the way hit-side ones already are (#197). The wound-side Boost rules read it through
    /// <see cref="IHasAttackOriginDistance"/> rather than directly.</param>
    /// <param name="ChargeOriginDistanceInches">How far the defender was when the charging unit's
    /// activation began. 0 for shooting and for a non-charge melee swing.</param>
    /// <param name="TerrainPieces">Table terrain for terrain-proximity conditions (#376 Grounded
    /// Protection). Null/empty on paths that cannot supply it (AI volley valuation); see
    /// <see cref="IHasTerrain"/>.</param>
    /// <param name="IsCharging">#479 follow-up: the CHARGER's melee swing (<c>ICombatMetadata.IsCharging</c>), as on the
    /// hit contexts. Read only through <see cref="IsShootingOrCharging"/>: <see cref="ChargeDistanceInches"/> keeps its
    /// 3.6.0 reading (a recorded origin is the charge) so the legacy <c>attackedFromOver {9, 6}</c> copies evaluate as
    /// they always did.</param>
    /// <param name="ClosestValidTarget">#478: whether the engine judged this attack's target the closest valid one
    /// (<see cref="IHasShootChargeTarget.IsClosestValidTarget"/>). False by default.</param>
    public sealed record SaveRollCompleteContext(
        IUnit Attacker, IUnit Defender, IDiceResults UnmodifiedSaveRolls, bool IsMelee = false,
        bool IsSpell = false, float DistanceInches = 0f, float ChargeOriginDistanceInches = 0f,
        IReadOnlyList<ITerrain>? TerrainPieces = null, bool IsCharging = false, bool ClosestValidTarget = false)
        : IHookContext, IHasTarget, IHasUnmodifiedSaveRolls, IHasCombatKind, IHasIsSpell, IHasDistance,
            IHasAttackOriginDistance, IHasTerrain, IHasShootChargeDistance, IHasShootChargeTarget
    {
        public EHookID Hook => EHookID.Shooting_OnSaveRollComplete;

        // The defender IS the target for target-keyed conditions (TargetMajorityHasTough etc.).
        IUnit IHasTarget.Target => Defender;

        // Mirrors HitRollCompleteContext: in melee the launch distance is the charge's declared distance,
        // never the base-contact distance the save is being rolled at.
        public float AttackOriginDistanceInches => IsMelee ? ChargeOriginDistanceInches : DistanceInches;

        // #432: the save stage has no IsCharging of its own, but ChargeOriginDistanceInches is only ever non-zero
        // for the charger's swings (CombatActionContext reports 0 for a strike-back), so melee + a recorded origin
        // is the charge. A spell's wounds are not a shooting attack.
        public float? ShootingDistanceInches => IsMelee || IsSpell ? null : DistanceInches;

        public float? ChargeDistanceInches
        {
            get
            {
                // #474: a branch on the launch distance - reported like every other (DistanceThresholdProbe's contract).
                if (IsMelee) DistanceThresholdProbe.Note(0f);
                return IsMelee && ChargeOriginDistanceInches > 0f ? ChargeOriginDistanceInches : null;
            }
        }

        // #479 follow-up: a shot (not spell damage), or the charger's swing - a charge from base contact included, which
        // the "origin > 0" reading above cannot see.
        public bool IsShootingOrCharging => IsMelee ? IsCharging : !IsSpell;

        // #478: the engine's "closest valid target" decision for this attack, never true for a strike-back or a spell.
        public bool IsClosestValidTarget => ClosestValidTarget && IsShootingOrCharging;

        public IReadOnlyList<ITerrain> Terrain => TerrainPieces ?? Array.Empty<ITerrain>();
    }
}
