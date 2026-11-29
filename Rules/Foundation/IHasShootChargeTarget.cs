namespace FDG.Rules.Foundation;

/// <summary>
/// The per-attack TARGETING facts OPR 3.6.1's army-wide rules read, beside the distances of
/// <see cref="IHasShootChargeDistance"/>: what kind of attack this is ("shoots/charges", "shooting/charging") and,
/// for #478, whether its target was the closest valid one. Booleans, not distances - no rule context carries table
/// state or other units, so the facts are decided where the target is declared (the shooting chooser, the charge's
/// defender) and carried here, the way #432 carries the distances.
/// <para>
/// Implemented by the attack contexts (hit-roll modifier, hit-roll complete, save-roll complete). Not by
/// <see cref="Dispatch.Contexts.PreMoraleTestContext"/>: no morale rule reads either fact.
/// </para>
/// </summary>
public interface IHasShootChargeTarget : ICapability
{
    /// <summary>
    /// #479 follow-up: true when the attack in flight is a SHOT (a non-melee attack that is not spell damage) or the
    /// CHARGER's melee swing; false for a strike-back (or any non-charge melee swing) and for spell damage. Read by
    /// <see cref="Definitions.Condition.IsShootingOrCharging"/>. It replaced <c>attackedFromOver {0, 0}</c>, which meant
    /// "launched from more than 0 inches" and so missed a charge from base contact (a 0" activation-start gap, or a
    /// defender missing from the snapshot).
    /// </summary>
    bool IsShootingOrCharging { get; }

    /// <summary>
    /// #478 (OPR 3.6.1 "when this model shoots/charges the closest valid target"): true when the attack in flight is a
    /// shot or a charge (<see cref="IsShootingOrCharging"/>) AND its target was judged the closest valid one when it was
    /// declared - never true for a strike-back, a non-charge melee swing or spell damage. Decided by the engine where the
    /// target is chosen (<c>FDG.Stages.ClosestValidTarget</c>) and carried here through <c>ICombatMetadata</c>:
    /// <list type="bullet">
    /// <item>Shooting: the target is the closest enemy unit (3D base-edge, unit to unit, ties within
    /// <c>ClosestValidTarget.TieToleranceInches</c> count) among the rows THIS WEAPON is offered as fireable by
    /// <c>ChooseRangedAttackStage</c> - in range after range rules, in line of sight, and not unselectable for any
    /// reason. Judged per weapon profile at the moment the weapon is aimed.</item>
    /// <item>Charging: the defender is the closest, by the activation-start snapshot (before the charge move), among the
    /// enemies the unit could legally charge (on the table, not Aircraft, within its charge reach against that enemy plus
    /// melee range).</item>
    /// </list>
    /// Read by <see cref="Definitions.Condition.AttackingClosestValidTarget"/>. Every estimator that cannot know (the
    /// AI's <c>CombatMath</c> by default, the Combat Calculator until #480) passes false: the bonus is never assumed.
    /// </summary>
    bool IsClosestValidTarget { get; }
}
