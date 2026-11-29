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
}
