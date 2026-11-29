using System;
using System.Collections.Generic;
using FDG.Rules.Foundation;

namespace FDG.Rules.Tokens;

/// <summary>
/// Single source of truth for engine-known token TYPES (#151, Option B). Maps a <see cref="TokenType"/>
/// to its <see cref="TokenDefinition"/> (gameplay defaults + display), and provides <see cref="Create"/>
/// so a fixed-lifetime token is constructed from one place rather than re-typing its clear trigger at
/// every call site (the bug Option B retires — Shaken's ManualOnly was previously typed out in two files).
///
/// Unknown types — including data-driven custom types (#087) until they register here — fall through to a
/// safe default (Neutral / Normal / visible).
/// </summary>
public static class TokenDefinitionCatalog
{
    /// <summary>
    /// Prefix of the once-per-X cost markers minted by <c>RuleEvaluator.UsedMarker</c>
    /// ("AbilityUsed:&lt;rule&gt;"). All such markers share one Invisible definition — their lifetime is
    /// set by the ability's cost, not the type, so they carry no default trigger.
    /// </summary>
    public const string AbilityUsedPrefix = "AbilityUsed:";

    private static readonly TokenDefinition AbilityUsedDefinition = new(
        Id: AbilityUsedPrefix, Name: "Ability used", Valence: EValence.Neutral,
        Prominence: ETokenProminence.Invisible,
        Description: "Bookkeeping: this unit has used a once-per-activation / round / game ability.");

    private static readonly Dictionary<string, TokenDefinition> _byId = Build();

    /// <summary>The definition for <paramref name="type"/>, or a safe default for unknown/data-driven types.</summary>
    public static TokenDefinition Lookup(TokenType type) => Lookup(type.Id);

    /// <inheritdoc cref="Lookup(TokenType)"/>
    public static TokenDefinition Lookup(string id)
    {
        if (_byId.TryGetValue(id, out TokenDefinition? def))
        {
            return def;
        }

        if (id.StartsWith(AbilityUsedPrefix, StringComparison.Ordinal))
        {
            return AbilityUsedDefinition;
        }

        // Unknown / not-yet-registered data-driven type: visible, no strong valence, no fixed lifetime.
        return new TokenDefinition(id, id, EValence.Neutral, ETokenProminence.Normal);
    }

    /// <summary>
    /// Builds a token of <paramref name="type"/> using the catalog's default clear trigger — the single
    /// place a fixed-lifetime token's lifecycle lives. Instance data (count, payload, owner) is supplied by
    /// the caller; pass <paramref name="clearOverride"/> only for a deliberate exception. Throws if the type
    /// has no default trigger and none is supplied (a carrier type must pass its own, by design).
    /// </summary>
    public static Token Create(TokenType type, int count = 1, TokenPayload? payload = null,
        UnitID? owner = null, TokenClearTrigger? clearOverride = null)
    {
        TokenDefinition def = Lookup(type);
        TokenClearTrigger trigger = clearOverride ?? def.DefaultClearTrigger
            ?? throw new InvalidOperationException(
                $"Token type '{type.Id}' has no default clear trigger in {nameof(TokenDefinitionCatalog)}; " +
                "pass clearOverride explicitly (carrier types decide their lifetime at the grant site).");
        return new Token(type, count, trigger, payload, owner);
    }

    private static Dictionary<string, TokenDefinition> Build()
    {
        TokenDefinition[] entries =
        {
            new(TokenType.SHAKEN_ID, "Shaken", EValence.Negative, ETokenProminence.FirstClass,
                DefaultClearTrigger: new TokenClearTrigger.ManualOnly(),
                Description: "Shaken - spends its activation idle, cannot seize or contest objectives, and " +
                             "always fails morale tests until it recovers."),

            new(TokenType.FATIGUED_ID, "Fatigued", EValence.Negative, ETokenProminence.FirstClass,
                DefaultClearTrigger: new TokenClearTrigger.RoundEnd(),
                Description: "Fatigued - hits only on unmodified 6s in melee for the rest of the round, " +
                             "and those don't count as 6s for special rules."),

            // #197 Inquisitorial Agent's per-round army quota counter. Normal prominence: it explains why
            // a sibling unit is no longer being offered its second activation, which is otherwise invisible.
            new(TokenType.REACTIVATED_THIS_ROUND_ID, "Reactivated", EValence.Positive,
                ETokenProminence.Normal,
                DefaultClearTrigger: new TokenClearTrigger.RoundEnd(),
                Description: "Activated a second time this round - counts against its army's per-round " +
                             "limit on second activations."),

            // #197 P19 turn-order primitive. "Activates next" is shown (Normal): it is the only visible
            // explanation for why the alternation is about to skip a player, and the player it favours may
            // not be the one who granted it. ManualOnly - it is consumed by the activation it causes, and a
            // RoundEnd sweep would be the wrong owner of that lifetime; the round-end clear below is only
            // the safety net for a flag that somehow never got spent.
            new(TokenType.ACTIVATES_NEXT_ID, "Activates next", EValence.Positive, ETokenProminence.Normal,
                DefaultClearTrigger: new TokenClearTrigger.RoundEnd(),
                Description: "Takes the next activation, ahead of the normal turn order."),

            // Invisible: it explains nothing the player can act on, and exists for the anti-chain condition.
            new(TokenType.ACTIVATED_OUT_OF_ORDER_ID, "Activated out of order", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.RoundEnd(),
                Description: "This activation was granted by another unit rather than taken in turn."),

            // Invisible: "has activated" is already conveyed by the activation UI itself; this token is the
            // machine-readable half, kept in lockstep with the round's unactivated pool.
            new(TokenType.ACTIVATED_THIS_ROUND_ID, "Activated", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.RoundEnd(),
                Description: "Has already activated this round."),

            // #197 MovedThisRound (3.6 Artillery / Entrenched; since #479 the 3.6.1 "haven't activated and moved"
            // family and their Enhanced complements; who stamps it: the note on TokenType.MOVED_THIS_ROUND_ID).
            // VisibleOnlyWhenRead (#308): every unit that moves is stamped, so shown unconditionally it was a chip on
            // most of the table that meant nothing on any of them. It is still the only visible explanation for why a
            // unit's defensive bonus switched off this round - so it stays Normal for a bearer that carries a rule
            // testing it (directly or through a rule grant - an Aura, a Buff, a Versatile Defense pick; #479), and
            // disappears for everyone else. RoundEnd - the rule's window is the round.
            new(TokenType.MOVED_THIS_ROUND_ID, "Moved", EValence.Neutral, ETokenProminence.Normal,
                DefaultClearTrigger: new TokenClearTrigger.RoundEnd(),
                Description: "Has moved this round - rules that reward holding position are switched off " +
                             "until the round ends.",
                VisibleOnlyWhenRead: true),

            new(TokenType.SPELL_TOKENS_ID, "Spell Tokens", EValence.Positive, ETokenProminence.FirstClass,
                ColorOverride: ETokenColor.Blue,
                Description: "Spell tokens available to spend on casting this round."),

            // Spell Accumulator's lending pool. No default clear trigger: it carries over between rounds
            // (the rule caps the total instead of expiring it), so the grant site passes ManualOnly.
            new(TokenType.ACCUMULATOR_TOKENS_ID, "Accumulator Tokens", EValence.Positive,
                ETokenProminence.FirstClass, ColorOverride: ETokenColor.Blue,
                Description: "Accumulator tokens other friendly casters nearby may spend as spell tokens."),

            new(TokenType.HIT_ROLL_MODIFIER_ID, "Hit modifier", EValence.Neutral, ETokenProminence.Normal,
                ValenceSource: EValenceSource.PayloadSign),

            new(TokenType.SAVE_ROLL_MODIFIER_ID, "Defense modifier", EValence.Neutral, ETokenProminence.Normal,
                ValenceSource: EValenceSource.PayloadSign),

            new(TokenType.MORALE_ROLL_MODIFIER_ID, "Morale modifier", EValence.Neutral, ETokenProminence.Normal,
                ValenceSource: EValenceSource.PayloadSign),

            new(TokenType.CAST_ROLL_MODIFIER_ID, "Casting modifier", EValence.Neutral, ETokenProminence.Normal,
                ValenceSource: EValenceSource.PayloadSign),

            new(TokenType.RULE_GRANT_ID, "Granted rule", EValence.Neutral, ETokenProminence.Normal,
                ValenceSource: EValenceSource.GrantedRule),

            new(TokenType.MARK_ID, "Mark", EValence.Negative, ETokenProminence.Normal,
                DefaultClearTrigger: new TokenClearTrigger.ManualOnly(),
                Description: "Marked - a friendly attacker gains a rule against this unit until the first attack into it."),

            // #100 #14b attacker-bonus markers (Tag/Target/Spotter): Negative valence — they sit on the
            // marked enemy and help its attackers. ManualOnly: spendables are removed by the claim,
            // persistents last the game.
            new(TokenType.SPENDABLE_HIT_BONUS_ID, "Hit marker", EValence.Negative, ETokenProminence.Normal,
                DefaultClearTrigger: new TokenClearTrigger.ManualOnly(),
                Description: "Attackers may spend these markers before rolling to hit: +1 to hit rolls per marker removed."),

            new(TokenType.SPENDABLE_AP_BONUS_ID, "AP marker", EValence.Negative, ETokenProminence.Normal,
                DefaultClearTrigger: new TokenClearTrigger.ManualOnly(),
                Description: "Attackers may spend these markers before this unit rolls to block: AP(+1) per marker removed."),

            // #434: 3.6 Tag tokens - one removed per attack.
            new(TokenType.SINGLE_SPEND_HIT_BONUS_ID, "Hit tag", EValence.Negative, ETokenProminence.Normal,
                DefaultClearTrigger: new TokenClearTrigger.ManualOnly(),
                Description: "An attacker may remove one of these before rolling to hit: +1 to hit rolls."),

            new(TokenType.SINGLE_SPEND_AP_BONUS_ID, "AP tag", EValence.Negative, ETokenProminence.Normal,
                DefaultClearTrigger: new TokenClearTrigger.ManualOnly(),
                Description: "An attacker may remove one of these before this unit rolls to block: AP(+1)."),

            new(TokenType.PERSISTENT_HIT_BONUS_ID, "Targeted (hit)", EValence.Negative, ETokenProminence.Normal,
                DefaultClearTrigger: new TokenClearTrigger.ManualOnly(),
                Description: "Attackers get +1 to hit rolls per marker while these sit on this unit."),

            new(TokenType.PERSISTENT_AP_BONUS_ID, "Targeted (AP)", EValence.Negative, ETokenProminence.Normal,
                DefaultClearTrigger: new TokenClearTrigger.ManualOnly(),
                Description: "Attackers get AP(+1) per marker while these sit on this unit."),

            new(TokenType.ARRIVED_FROM_RESERVE_ID, "Arrived from reserve", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.RoundEnd()),

            // ManualOnly: reserve must survive the round-end sweep until the unit actually arrives.
            new(TokenType.IN_RESERVE_ID, "In reserve", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.ManualOnly()),

            new(TokenType.EMBARKED_IN_ID, "Embarked", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.ManualOnly()),

            new(TokenType.POST_COMBAT_MOVE_USED_ID, "Post-combat move used", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.RoundEnd()),

            // #434: Ravage / Regenerative Strength's "once per round" pre-strike dice. Stamped by
            // ResolveRavageWoundsStage, swept by the round-end pass.
            new(TokenType.STRIKE_DICE_USED_ID, "Strike dice used", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.RoundEnd()),

            // #381: "fought in melee this round", either role - the data-readable gate for
            // "after being in melee" rules (AoF Retreating Strike). Stamped by ApplyFatigueStage.
            new(TokenType.WAS_IN_MELEE_THIS_ROUND_ID, "Was in melee", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.RoundEnd()),

            new(TokenType.DELAYED_ACTION_USED_ID, "Delayed Action used", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.RoundEnd()),

            // #431 Scourge: bookkeeping between the save roll and the melee result / morale check of the same
            // activation - consumed there, swept table-wide at activation end; RoundEnd is only the backstop.
            new(TokenType.COUNTED_WOUNDS_TAKEN_ID, "Counted wounds taken", EValence.Negative,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.RoundEnd(),
                Description: "Counts as having taken extra wounds this activation (melee result and morale only)."),

            // #419: the activation's wound ledger - real wounds landed on this unit this activation, read by the
            // melee result. Swept table-wide at the start and end of every activation; RoundEnd is the backstop.
            new(TokenType.WOUNDS_TAKEN_THIS_ACTIVATION_ID, "Wounds taken this activation", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.RoundEnd(),
                Description: "Wounds this unit has taken during the current activation (used by the melee result)."),

            // #446: one Dangerous Terrain Test per activation, on either trigger (activating in it / moving across
            // it). Swept table-wide at the start and end of every activation; RoundEnd is the backstop.
            new(TokenType.DANGEROUS_TERRAIN_TESTED_THIS_ACTIVATION_ID, "Tested Dangerous terrain", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.RoundEnd(),
                Description: "Has taken its Dangerous Terrain Test this activation - it does not test again until its next one."),

            // #435: a teleport actually moved this unit's models this activation (Ethereal's "if you do"). Stamped by
            // TeleportStage; the activated unit's flag, so the end-of-activation sweep clears it.
            new(TokenType.TELEPORTED_THIS_ACTIVATION_ID, "Teleported", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.ActivationEnd(),
                Description: "This unit teleported this activation."),

            new(TokenType.OFF_TABLE_FROM_FORCED_MOVE_ID, "Off table (forced move)", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.ManualOnly()),

            // ManualOnly: the pending return must survive the round-end sweep until the unit arrives.
            new(TokenType.PENDING_AMBUSH_ARRIVAL_ID, "Redeploying (Ambush)", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.ManualOnly(),
                Description: "This unit removed itself (Ambush Re-Deployment) and returns from Ambush at the start of the next round."),

            // ManualOnly: pool adoption owns removal (#197 P17 mid-round creations).
            new(TokenType.JOINS_ROUND_IN_PROGRESS_ID, "Joins round in progress", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.ManualOnly()),

            // #197 P17c Reinforcement: the spent gate on the original, the pending marker on its copy.
            new(TokenType.REINFORCEMENT_SPENT_ID, "Reinforcement spent", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.ManualOnly()),
            new(TokenType.PENDING_REINFORCEMENT_ARRIVAL_ID, "Reinforcements inbound", EValence.Neutral,
                ETokenProminence.Invisible, DefaultClearTrigger: new TokenClearTrigger.ManualOnly(),
                Description: "A fresh copy of this unit deploys within 9\" of any table edge, over 9\" away from enemy units, at the start of the next round."),
        };

        var dict = new Dictionary<string, TokenDefinition>(StringComparer.Ordinal);
        foreach (TokenDefinition d in entries)
        {
            dict.Add(d.Id, d);
        }

        return dict;
    }
}
