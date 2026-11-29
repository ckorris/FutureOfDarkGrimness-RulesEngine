namespace FDG.Rules.Definitions;

/// <summary>
/// The engine-services face an <see cref="ExecutableOperation"/> calls to enact an imperative
/// rule effect against live game state — the imperative-op analog of a sink's write interface.
/// It lets <see cref="RuleOperation"/> records in the Definitions layer drive engine subsystems
/// (movement, and later reactivation / deal-hits) without the Definitions layer depending on the
/// engine assembly; the concrete implementation lives engine-side.
/// <para>
/// Members are added one at a time as imperative operations are wired. <see cref="MoveUnit"/>
/// (<see cref="RuleOperation.InvokeTriggeredMove"/>) and <see cref="ApplyFatigue"/>
/// (<see cref="RuleOperation.InvokeApplyFatigue"/>) exist so far; reactivation and deal-hits add
/// their members when those slices land.
/// </para>
/// </summary>
public interface IOperationServices
{
    /// <summary>
    /// Move <paramref name="unit"/> up to <paramref name="maxInches"/>, acquiring the destination
    /// from <paramref name="controller"/> (the player who directs the move) — defaulting to the
    /// unit's own owner when null, which is every self-move (Harassing, Drakesworn pre-#426). A cross-unit
    /// forced move (e.g. a "reposition an enemy unit" spell) passes the rule's bearer instead, so
    /// the caster directs the displacement rather than the victim. When <paramref name="isOptional"/>
    /// the player may decline by submitting a no-op move. Resolution of
    /// <see cref="RuleOperation.InvokeTriggeredMove"/>.
    /// <para>#479: <paramref name="ownMove"/> - the unit is moving under its OWN rule (it is the rule's bearer: Harassing,
    /// Hit &amp; Run, Guerrilla, the activation-time move family), so a move that actually changes its position stamps
    /// <c>MovedThisRound</c> (OPR 3.6.1 "haven't activated and moved", owner amendment: free moves count). False for a
    /// forced move an enemy directs (Mind Control and kin), which never stamps. Deploy-time moves never stamp either.</para>
    /// </summary>
    Task MoveUnit(IUnit unit, float maxInches, bool isOptional, PlayerID? controller = null, bool ownMove = false);

    /// <summary>#434: a game-log line from an executable operation that decided to do nothing (Mind Control's
    /// once-per-round refusal). A no-op by default, so test doubles need not implement it.</summary>
    void Log(string message) { }

    /// <summary>
    /// Fatigue <paramref name="unit"/> for the rest of the round (the #020 melee penalty). Resolution of
    /// <see cref="RuleOperation.InvokeApplyFatigue"/>; delegates to the engine's fatigue authority so the
    /// round-end clear and idempotency live in one place.
    /// </summary>
    Task ApplyFatigue(IUnit unit);

    /// <summary>
    /// <paramref name="unit"/> takes a morale test; on a FAIL, <paramref name="onFailure"/> is applied to
    /// it. Backs <see cref="RuleOperation.InvokeMoraleTestThen"/> (#197 Mind Control / Fatigue Debuff).
    /// <paramref name="onFailure"/> is a flat token-or-executable effect - a damage consequence would need
    /// the child pipeline, which no corpus rule asks for.
    /// </summary>
    Task MoraleTestThen(IUnit bearer, IUnit unit, Effect onFailure);

    /// <summary>
    /// Roll one die for <paramref name="unit"/>; on <paramref name="minRoll"/>+ remove every
    /// <paramref name="tokenType"/> token it holds. Called once per FOLDED token type by
    /// <c>TokenClearRolls</c> (round-start Shaken recovery; #376: entries fold to the best threshold
    /// first, so this is never invoked twice for one token type). The implementation
    /// must roll DECISIVELY — the outcome is binary, so a probabilistic roller has to yield a concrete face
    /// rather than a fractional one.
    /// </summary>
    Task ClearTokenOnRoll(IUnit unit, Rules.Foundation.TokenType tokenType, int minRoll);

    /// <summary>
    /// Roll one die; on <paramref name="minRoll"/>+ add <paramref name="token"/> to
    /// <paramref name="unit"/>'s container. Resolution of
    /// <see cref="RuleOperation.InvokeGrantTokenOnRoll"/> (the Spotter family's "on a 4+ place a
    /// marker", #100 #14b). Same decisive-roll requirement as <see cref="ClearTokenOnRoll"/>.
    /// On a MISS, <paramref name="onFailure"/> (if any) is applied to the same unit — the gamble's
    /// backfire arm on the same die (#376 Reckless Piercing).
    /// </summary>
    Task GrantTokenOnRoll(IUnit unit, Rules.Tokens.Token token, int minRoll, Effect? onFailure = null);

    /// <summary>
    /// Remove <paramref name="unit"/> from the table for a mandatory Ambush return next round
    /// (#197 P22 Ambush Re-Deployment): drop any objective its side holds within 1" of its living
    /// models, park the models off-table in reserve, and stamp
    /// <see cref="Rules.Foundation.TokenType.PendingAmbushArrival"/> so the rule's token-gated defer
    /// entry carries the return leg. Resolution of <see cref="RuleOperation.InvokeAmbushRedeploy"/>.
    /// </summary>
    Task RedeployAsAmbush(IUnit unit);

    /// <summary>
    /// Build a new unit from <paramref name="placer"/>'s army's auxiliary spec named
    /// <paramref name="specName"/> (#197 P17 Spawn/Split), register it with the army, let the owner
    /// place it fully within <paramref name="radiusInches"/> of <paramref name="placer"/>, and mark
    /// it to join the round in progress (owner-ruled 2026-07-28: a mid-round creation may activate
    /// this round). A name matching no spec warns and does nothing — the rule fired, but the army
    /// carries nothing to place.
    /// </summary>
    Task SpawnUnit(IUnit placer, string specName, float radiusInches);

    /// <summary>
    /// #197 P17c Reinforcement: stamp <paramref name="unit"/>'s spent gate, build a fresh full-strength
    /// copy of it WITHOUT the rule named <paramref name="sourceRuleName"/> ("this rule doesn't apply to
    /// the new copy"), hold the copy in reserve for a mandatory arrival within 12" of any table edge at
    /// the next round start (after Ambushers), and — when the trigger was the Shaken arm, i.e. the unit
    /// is still alive — remove the original from the table as destroyed.
    /// Resolution of <see cref="RuleOperation.InvokeReinforce"/>.
    /// </summary>
    Task ReinforceUnit(IUnit unit, string? sourceRuleName);

    /// <summary>
    /// #197 P17d Reanimation: roll one die per wound <paramref name="unit"/> is missing (dead models
    /// included; the fractional-wound tail under the probabilistic roller is floored), each
    /// <paramref name="minRoll"/>+ restoring one wound — wounded living models topped up first, then
    /// dead models revived at one wound each and auto-placed in coherency beside a living model.
    /// Decisive dice, one presentation beat for the whole pool.
    /// Resolution of <see cref="RuleOperation.InvokeRestoreWounds"/>.
    /// </summary>
    Task RestoreWounds(IUnit unit, int minRoll);

    /// <summary>
    /// #197 P8: <paramref name="unit"/> takes a dangerous-terrain test on the spot, without moving —
    /// one batched d6 per wound it would take to destroy it (3.6, #420), a wound to the unit on each 1,
    /// landed through the same dice beat, casualty
    /// animation and destruction seam a real terrain crossing uses. A target that ignores all terrain
    /// (Flying) takes no test at all, matching what it would suffer walking through the real thing.
    /// Resolution of <see cref="RuleOperation.InvokeDangerousTerrainTest"/>.
    /// </summary>
    Task ForceDangerousTerrainTest(IUnit unit);
}
