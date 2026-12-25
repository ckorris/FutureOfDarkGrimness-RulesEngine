using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using FDG.Utilities;
using Microsoft.ApplicationInsights.Extensibility;

namespace FDG.Rules.Definitions;

/// <summary>
/// The output queue of effect evaluation — what the engine should concretely
/// do, after <see cref="Effect"/>s have been resolved against the live hook
/// context. Where an Effect declares "what the rule wants" (context-free,
/// potentially with random or expandable parameters), a RuleOperation describes
/// "what the engine should actually do" (deterministic, bound to specific
/// entities, randomness already rolled, auras already expanded).
///
/// Most Effects map 1:1 to a single RuleOperation; the split exists for the
/// cases that need resolution:
/// <list type="bullet">
///   <item><see cref="Effect.Heal"/> rolls its <see cref="DiceExpression"/> at
///         dispatch time; the resulting <see cref="InvokeHeal"/> carries the
///         concrete int.</item>
///   <item><see cref="Effect.AddExtraHit"/> expands to zero or more
///         <see cref="InsertExtraHits"/> based on how many natural rolls
///         actually matched.</item>
///   <item><see cref="Effect.Aura"/> expands into one
///         <see cref="GrantTokenToUnit"/> per model in the bearer's unit.</item>
///   <item>Engine-primitive invocations (<see cref="InvokeTriggeredMove"/>,
///         <see cref="InvokeReactivate"/>, <see cref="InvokeDealHits"/>) bind
///         to live entity references that aren't present in the Effect's
///         context-free declaration.</item>
///   <item><see cref="SuppressRule"/> operates on the resolved queue (removing
///         pending Operations originating from the named rule) — its
///         counterpart <see cref="Effect.IgnoreRule"/> couldn't do the same
///         job at the declaration level.</item>
/// </list>
///
/// The queue is pure data once produced — deterministic, serializable, and
/// inspectable. This is what lets rule tests assert on the returned queue
/// rather than mocking game state and observing side effects, and what makes
/// the queue a candidate snapshot/replay artifact in the future.
///
/// Implementation note: each Operation should carry an origin-rule tag at
/// dispatch time (sidecar metadata, not a field on the records) so
/// <see cref="SuppressRule"/> can identify which entries to remove. That's a
/// Phase 7 dispatcher detail, not a shape concern at this layer.
/// </summary>
public abstract record RuleOperation
{
    /// <summary>
    /// Human-readable description of what this operation does, for game-log output. The
    /// evaluator pairs it with the bearer + rule ("Goblins' Stealth added -1 to Hit rolls").
    ///
    /// <para>ABSTRACT on purpose. This used to be a virtual returning the placeholder "applied an
    /// effect", which two thirds of the operations never overrode - so most of what the rule engine
    /// narrated was a line that named the rule but not what it did. A new operation now cannot compile
    /// without saying what it does. <see cref="CapabilityOperation"/> answers it once for the whole
    /// capability family, which is never logged (see that type).</para>
    ///
    /// <para>Phrasing contract: a past-tense verb phrase with no leading capital and no trailing
    /// period - the evaluator supplies "{bearer}'s {rule} " before it and "." after. ASCII only, per
    /// the font-atlas constraint: use <c>-</c>, <c>-&gt;</c>, <c>...</c> and <c>x</c>, never dashes or
    /// arrows beyond U+00FF.</para>
    /// </summary>
    public abstract string Describe();

    /// <summary>
    /// How much of <paramref name="token"/> a grant/consume line should report. #197 P12: a magnitude
    /// token's VALUE is its payload, not its count - a 0.15 marker is granted as Count 1, so the plain
    /// count reads "1x" and contradicts the line the stage logs beside it. Read the payload when there
    /// is one. Shared by the unit- and model-scoped grant descriptions so they cannot drift.
    /// </summary>
    /// <summary>
    /// "1 die" / "3 dice". Its own helper because <see cref="RollTags.Count"/> pluralizes by appending
    /// "s", which cannot spell an irregular plural - it would produce "1 dice" or "3 dies".
    /// </summary>
    private protected static string DiceTally(int count, string? adjective = null)
    {
        string qualified = adjective == null ? string.Empty : adjective + " ";
        return count == 1 ? $"1 {qualified}die" : $"{count} {qualified}dice";
    }

    /// <summary>" at AP(2)", or nothing at AP 0 - the near-universal case, where naming it is just noise.</summary>
    private protected static string ApSuffix(int armorPenetration) =>
        armorPenetration > 0 ? $" at AP({armorPenetration})" : string.Empty;

    /// <summary>
    /// " with Rending, Poison", or nothing when the attack carries no rules. The names are the rules as
    /// AUTHORED (unresolved strings on the operation), which is what a player reads them as anyway.
    /// </summary>
    private protected static string RulesSuffix(IReadOnlyList<string> withRules) =>
        withRules is { Count: > 0 } ? $" with {string.Join(", ", withRules)}" : string.Empty;

    private protected static string TokenQuantity(Token token) =>
        token.Payload is Tokens.TokenPayload.Magnitude magnitude
            ? $"{magnitude.Value * token.Count:0.##}"
            : token.Count.ToString();
    
    /// <summary>
    /// Adjust the modifier stack of the in-flight roll of <see cref="Roll"/>
    /// kind by <see cref="Delta"/>. Resolution of <see cref="Effect.RollModifier"/>.
    /// </summary>
    public sealed record ApplyRollModifier(ERollKind Roll, int Delta) : SinkOperation<IRollModifierSink>
    {
        public override void ApplyTo(IRollModifierSink sink)
        {
            sink.Add(Roll, Delta);
        }

        public override string Describe()
        {
            return $"added {(Delta >= 0 ? "+" : "")}{Delta} to {Roll} rolls";
        }
    }

    /// <summary>
    /// A failed morale test counts as PASSED, at the price of a self-inflicted wound pool: as many dice as
    /// the wounds it would take to destroy the unit, each result at or below
    /// <see cref="SelfWoundOnRollAtMost"/> dealing one wound that cannot be ignored. Resolution of
    /// <see cref="Effect.PassFailedMoraleTest"/> (#197 P7 No Retreat).
    /// <para>
    /// Read by <c>MoraleUtilities.TakeMoraleTest</c> rather than folded by a sink, because BOTH halves have
    /// to happen at one point in the sequence: the conversion is only correct after every other rescue has
    /// been exhausted (a Fearless re-roll is free, so it goes first), and the wounds must not be dealt at
    /// all if one of those rescues succeeded. The op carries its own price so the two can never drift apart.
    /// </para>
    /// </summary>
    public sealed record PassMoraleTest(int SelfWoundOnRollAtMost) : RuleOperation
    {
        public override string Describe() =>
            $"passed a failed morale test, self-wounding on rolls of {SelfWoundOnRollAtMost} or less";
    }

    /// <summary>
    /// Re-roll dice in the current <see cref="Roll"/> matching
    /// <see cref="Condition"/>. Resolution of <see cref="Effect.Reroll"/>.
    /// </summary>
    public sealed record ApplyReroll(ERollKind Roll, RerollCondition Condition) : SinkOperation<IRerollSink>
    {
        public override void ApplyTo(IRerollSink sink)
        {
            sink.RequestReroll(Roll, Condition);
        }

        public override string Describe()
        {
            return $"triggered a {Roll} re-roll";
        }
    }

    /// <summary>
    /// Add <see cref="Count"/> extra hits to the current attack's hit pool.
    /// Resolution of <see cref="Effect.AddExtraHit"/> after the dispatcher has
    /// counted matching natural-roll dice (<c>results.At(value)</c>). Count is a
    /// float because that match count is fractional under the probabilistic
    /// roller (e.g. n dice yield n/6 natural 6s).
    /// </summary>
    public sealed record InsertExtraHits(float Count) : SinkOperation<IHitInjectionSink>
    {
        public override void ApplyTo(IHitInjectionSink sink)
        {
            sink.AddHits(Count);
        }

        public override string Describe()
        {
            // RollTags.Count agrees with the DISPLAYED value, which matters here: Count is fractional
            // under the probabilistic roller, so a raw "{Count} extra hits" reads "1 extra hits".
            return $"added {RollTags.Count(Count, "extra hit")}";
        }
    }

    /// <summary>
    /// Add <see cref="Count"/> extra wounds to the current attack's wound total. Resolution of
    /// <see cref="Effect.AddExtraWound"/> (Shred), folded by <see cref="IWoundInjectionSink"/> in
    /// AssignWoundsStage — the wound-side mirror of <see cref="RuleOperation.InsertExtraHits"/>. Count is
    /// a float for the same reason: the matching-die count is fractional under the probabilistic roller.
    /// </summary>
    public sealed record InsertExtraWounds(float Count) : SinkOperation<IWoundInjectionSink>
    {
        public override void ApplyTo(IWoundInjectionSink sink)
        {
            sink.AddWounds(Count);
        }

        public override string Describe()
        {
            return $"added {RollTags.Count(Count, "extra wound")}";
        }
    }

    /// <summary>
    /// Adjust the in-flight movement budget by <see cref="DistanceInches"/>
    /// when the declared action is <see cref="ActionType"/>. <see cref="MinResultInches"/>
    /// floors the reduced distance (0 = no floor) — used by the charge-penalty query, not the
    /// Actor-seat sink (which only sums the delta). Resolution of <see cref="Effect.MovementBonus"/>.
    /// </summary>
    public sealed record ApplyMovementBonus(EActionType ActionType, float DistanceInches, float MinResultInches = 0f)
        : SinkOperation<IMovementModifierSink>
    {
        public override void ApplyTo(IMovementModifierSink sink)
        {
            sink.Add(ActionType, DistanceInches);
        }

        public override string Describe()
        {
            return $"added {(DistanceInches >= 0 ? "+" : "")}{DistanceInches}\" to {ActionType} movement";

        }
    }

    /// <summary>
    /// Walk the rest of the pending operation queue and remove any operations
    /// whose origin tag matches <see cref="RuleName"/>. Resolution of
    /// <see cref="Effect.IgnoreRule"/>. The mechanism that lets Bane / Smash /
    /// Unstoppable cancel Regeneration without engine code.
    /// </summary>
    public sealed record SuppressRule(string RuleName) : RuleOperation
    {
        public override string Describe()
        {
            return $"ignored {RuleName}";
        }
    }

    /// <summary>
    /// Add <see cref="TokenToGrant"/> to <see cref="Unit"/>'s token container.
    /// Resolution of <see cref="Effect.GrantToken"/> targeting a unit, and the
    /// per-unit-mate expansion of <see cref="Effect.Aura"/>.
    /// </summary>
    public sealed record GrantTokenToUnit(IUnit Unit, Token TokenToGrant) : RuleOperation
    {
        // Names the RECIPIENT. A self-grant reads slightly redundantly ("Warriors' Caster Group placed
        // 3x Spell tokens on Warriors"), which is the price of the cross-unit cases being legible at all:
        // #197 Vengeance marks the unit that killed the bearer, and "applied an effect" hid which unit
        // the marker landed on - the one thing a player needs from that line.
        // #197 P12: a magnitude token's VALUE is its payload, not its count - a 0.15 marker is granted as
        // Count 1, so the plain count reads "1x" and contradicts the line the stage logs beside it. Read
        // the payload when there is one.
        public override string Describe() =>
            $"placed {TokenQuantity(TokenToGrant)}x " +
            $"{TokenDefinitionCatalog.Lookup(TokenToGrant.Type).Name} on {Unit.Name}";
    }

    /// <summary>
    /// Add <see cref="TokenToGrant"/> to <see cref="Model"/>'s token container.
    /// Resolution of <see cref="Effect.GrantToken"/> targeting a model
    /// (e.g. model-scoped Regenerative Strength markers).
    /// </summary>
    public sealed record GrantTokenToModel(IModel Model, Token TokenToGrant) : RuleOperation
    {
        // "a model", not a name: IModel carries only a ModelID, and no log line anywhere names an
        // individual model. The carrier prefix already names the bearer unit, which is the useful half.
        public override string Describe() =>
            $"placed {TokenQuantity(TokenToGrant)}x " +
            $"{TokenDefinitionCatalog.Lookup(TokenToGrant.Type).Name} on a model";
    }

    /// <summary>
    /// Remove up to <see cref="Count"/> tokens of <see cref="TType"/> from
    /// <see cref="Unit"/>'s container. Resolution of
    /// <see cref="Effect.ConsumeToken"/> targeting a unit, and of
    /// <see cref="Cost.ConsumesToken"/> at activated-ability cost-resolution.
    /// </summary>
    public sealed record ConsumeTokensFromUnit(IUnit Unit, TokenType TType, int Count) : RuleOperation
    {
        public override string Describe() =>
            $"spent {Count}x {TokenDefinitionCatalog.Lookup(TType).Name} from {Unit.Name}";
    }

    /// <summary>
    /// Remove up to <see cref="Count"/> tokens of <see cref="TType"/> from
    /// <see cref="Model"/>'s container. Resolution of
    /// <see cref="Effect.ConsumeToken"/> targeting a model.
    /// </summary>
    public sealed record ConsumeTokensFromModel(IModel Model, TokenType TType, int Count) : RuleOperation
    {
        public override string Describe() =>
            $"spent {Count}x {TokenDefinitionCatalog.Lookup(TType).Name} from a model";
    }

    /// <summary>
    /// Invoke the engine's movement subsystem for <see cref="Unit"/> with a
    /// budget of <see cref="MaxInches"/>, optionally declinable by the player
    /// if <see cref="IsOptional"/>. <see cref="Controller"/> is the player who
    /// directs the move — null for a self-move (the unit's owner decides), the
    /// rule's bearer for a cross-unit forced move (a "reposition an enemy unit"
    /// spell, so the caster directs the displacement, not the victim). Resolution
    /// of <see cref="Effect.TriggeredMove"/>. Depends on the engine refactor that
    /// exposes movement as a callable subsystem (item #042 engine work).
    /// </summary>
    /// <para>#434: <see cref="OncePerRoundKey"/> - OPR 3.6 Mind Control's "Units may only be moved once per round in
    /// this way": a unit already moved this round under the same key is not moved again, and a unit that actually
    /// moved (a declined or zero-length move does not count) is stamped for the rest of the round
    /// (<see cref="OncePerRoundMoveToken"/>, RoundEnd clear). Null for every other triggered move.</para>
    /// <para>#479: <see cref="OwnMove"/> - the moving unit is the rule's own bearer (Harassing, a self-targeted move
    /// ability, the activation-time move family), so a real move stamps MovedThisRound; false for a move an enemy
    /// forces (the bearer is the caster). Set structurally by <see cref="Effect.TriggeredMove"/>, never by rule name.</para>
    public sealed record InvokeTriggeredMove(IUnit Unit, float MaxInches, bool IsOptional,
        PlayerID? Controller = null, string? OncePerRoundKey = null, bool OwnMove = false) : ExecutableOperation
    {
        public override async Task Execute(IOperationServices services)
        {
            if (OncePerRoundKey == null)
            {
                await services.MoveUnit(Unit, MaxInches, IsOptional, Controller, OwnMove);
                return;
            }

            TokenType stamp = OncePerRoundMoveToken(OncePerRoundKey);
            if (Unit.Tokens.HasToken(stamp))
            {
                services.Log($"{Unit.Name} was already moved by {OncePerRoundKey} this round - it may only be " +
                    "moved once per round in this way.");
                return;
            }

            List<Position> before = Unit.Models.Select(model => model.Position).ToList();
            await services.MoveUnit(Unit, MaxInches, IsOptional, Controller, OwnMove);
            bool moved = Unit.Models.Select(model => model.Position).Where((now, i) => i < before.Count
                && (System.Math.Abs(now.x - before[i].x) > 0.001f || System.Math.Abs(now.z - before[i].z) > 0.001f))
                .Any();
            if (moved)
            {
                Unit.Tokens.AddToken(new Token(stamp, 1, new TokenClearTrigger.RoundEnd()));
            }
        }

        /// <summary>The per-key "moved this round in this way" marker #434's Mind Control gate stamps.</summary>
        public static TokenType OncePerRoundMoveToken(string key) => new($"MovedOncePerRound:{key}");

        public override string Describe()
        {
            return $"moved up to {MaxInches}\"" + (IsOptional ? " (optional)" : "");
        }
    }

    /// <summary>
    /// Re-enter the activation flow for <see cref="Unit"/> this round, clearing its Fatigued token first
    /// when <see cref="ClearsFatigue"/> (#197 Inquisitorial Agent's "stops being fatigued when activated
    /// for the second time"; Martial Prowess grants the activation alone).
    /// Resolution of <see cref="Effect.Reactivate"/>. Depends on the engine
    /// exposing re-activation as a callable primitive.
    /// </summary>
    public sealed record InvokeReactivate(IUnit Unit, bool ClearsFatigue = false) : RuleOperation
    {
        public override string Describe() =>
            $"gave {Unit.Name} another activation" + (ClearsFatigue ? ", clearing its fatigue" : "");
    }

    /// <summary>
    /// #197 P19 — <see cref="Target"/> takes the next activation, ahead of the normal team alternation.
    /// Resolution of <see cref="Effect.ActivateUnitNext"/>. Distinct from <see cref="InvokeReactivate"/>,
    /// which re-adds an already-activated unit to the pool as a later choice; this one reorders an
    /// activation that was already owed. A plain <see cref="RuleOperation"/> rather than an
    /// <see cref="ExecutableOperation"/>: the round's activation state is not reachable through the
    /// <c>IOperationServices</c> seam, so the enacting stage applies it (as reactivation and
    /// DeferDeployment are).
    /// </summary>
    public sealed record InvokeActivateUnitNext(IUnit Target) : RuleOperation
    {
        public override string Describe() => $"moved {Target.Name} to the front of the activation order";
    }

    /// <summary>
    /// Reduce the incoming attack's weapon armor penetration by <see cref="Amount"/> (floored at 0 by
    /// the save stage). Resolution of <see cref="Effect.ReduceArmorPenetration"/>; <c>RollToHitStage</c>
    /// sums these and carries the total to <c>DetermineSaveRollsNeededStage</c>, which clamps the weapon AP.
    /// </summary>
    public sealed record ReduceArmorPenetration(int Amount) : RuleOperation
    {
        public override string Describe() => $"reduced the attack's AP by {Amount}";
    }

    /// <summary>
    /// The ATTACKING unit takes <see cref="Wounds"/> wounds from its own attack (#197 Hazardous's
    /// overheat). Resolution of <see cref="Effect.SelfWoundOnUnmodifiedRoll"/>; <c>RollToHitStage</c> sums
    /// these and applies the total AFTER the attack has fully resolved, so the shot the models paid for
    /// completes before the weapon bites back. <see cref="Wounds"/> is a float for the same reason
    /// <see cref="InsertExtraHits"/>'s count is: it comes off the hit histogram's face count.
    /// <para>
    /// Deliberately NOT an <see cref="ExecutableOperation"/>: the stage that fires this hook already holds
    /// the attacker and is async, so it applies the wounds directly — exactly how it consumes
    /// <see cref="ReduceArmorPenetration"/>. The moment a second hook needs to self-wound, this earns an
    /// <c>IOperationServices</c> member and becomes executable.
    /// </para>
    /// </summary>
    /// <para>#434: <see cref="WoundsPerDie"/> is what each natural 1 was worth (3.6 Hazardous: 1, or the weapon's
    /// Blast(X) / Deadly(X)), so the wounds can land die by die on the models that fired.</para>
    public sealed record InflictSelfWounds(float Wounds, float WoundsPerDie = 1f) : RuleOperation
    {
        public override string Describe() =>
            $"took {RollTags.Count(Wounds, "wound")} from its own attack";
    }

    /// <summary>
    /// Apply <see cref="Delta"/> to the defender's save roll, but only for the hits that came up an
    /// unmodified <see cref="OnRollValue"/> (Rending / Crack AP-on-6). Resolution of
    /// <see cref="Effect.PerHitSaveModifier"/>; <c>RollToHitStage</c> / <c>ResolveSpellDamageStage</c>
    /// peel the matching-face hits into their own <see cref="SuccessfulHitInfo"/> carrying this modifier,
    /// so only those hits save at the raised threshold. A negative <see cref="Delta"/> raises it.
    /// </summary>
    public sealed record ApplyPerHitSaveModifier(int OnRollValue, int Delta) : RuleOperation
    {
        public override string Describe()
        {
            return $"gave hits of {OnRollValue} {(Delta >= 0 ? "+" : "")}{Delta} to the defender's save";
        }
    }

    /// <summary>
    /// Fatigue <see cref="Unit"/> for the rest of the round (the #020 melee penalty: hits only on
    /// unmodified 6s). Resolution of <see cref="Effect.ApplyFatigue"/>; runs through the engine's fatigue
    /// authority (<c>FatigueUtilities.ApplyFatigued</c>) via the <see cref="IOperationServices"/> seam.
    /// </summary>
    /// <summary>
    /// The activating unit's models may each be placed within <see cref="MaxInches"/> of where they stand.
    /// Resolution of <see cref="Effect.RepositionAtActivation"/>.
    ///
    /// <para>Deliberately NOT an <see cref="ExecutableOperation"/>: several of these can fire at once (a Rapid
    /// Blink unit that also has Enhanced Rapid Blink emits two), and executing each would prompt the player twice.
    /// <c>ActivationStartStage</c> sums them into a single placement instead — the same "the stage folds it"
    /// shape <c>BeforeAttackActionStage</c> uses for DealHits.</para>
    /// <para>#426: <see cref="EnemyClearanceInches"/> / <see cref="ExemptEnemyRule"/> carry Vanguard 3.6's
    /// "over 9" away from non-Vanguard enemy units" (see <see cref="Effect.RepositionOnDeploy"/>); 0 / null for
    /// every activation-time reposition.</para>
    /// </summary>
    /// <para>#434: <see cref="AsMove"/> - the 3.6 activation-time family MOVES its models (a path, terrain, coherency)
    /// rather than placing them; the folding stage offers one optional triggered move for the summed distance.</para>
    public sealed record RepositionModels(float MaxInches, float EnemyClearanceInches = 0f,
        string? ExemptEnemyRule = null, bool AsMove = false) : RuleOperation
    {
        public override string Describe() => AsMove
            ? $"may move its models up to {MaxInches:0.##}\""
            : $"repositioned its models up to {MaxInches:0.##}\"" +
            (EnemyClearanceInches > 0f
                ? $", over {EnemyClearanceInches:0.##}\" from " +
                  (ExemptEnemyRule != null ? $"non-{ExemptEnemyRule} enemy units" : "enemy units")
                : "");
    }

    /// <summary>
    /// Remove <see cref="Unit"/> from the table at the end of its activation for a mandatory Ambush
    /// return next round (#197 P22 Ambush Re-Deployment). Resolution of
    /// <see cref="Effect.AmbushRedeploy"/>; the whole removal (objective drop, reserve state, pending
    /// token, announcement) lives behind <see cref="IOperationServices.RedeployAsAmbush"/>.
    /// </summary>
    public sealed record InvokeAmbushRedeploy(IUnit Unit) : ExecutableOperation
    {
        public override Task Execute(IOperationServices services)
        {
            return services.RedeployAsAmbush(Unit);
        }

        public override string Describe() =>
            $"removed {Unit.Name} from the table to return by Ambush next round";
    }

    /// <summary>
    /// Place a new unit built from the placer's army's auxiliary spec named <see cref="SpecName"/>,
    /// fully within <see cref="RadiusInches"/> of <see cref="Placer"/> (#197 P17 Spawn/Split).
    /// Resolution of <see cref="Effect.SpawnUnit"/>.
    /// </summary>
    public sealed record InvokeSpawnUnit(IUnit Placer, string SpecName, float RadiusInches)
        : ExecutableOperation
    {
        public override Task Execute(IOperationServices services)
        {
            return services.SpawnUnit(Placer, SpecName, RadiusInches);
        }

        public override string Describe() =>
            $"spawned {SpecName} within {RadiusInches:0.##}\" of {Placer.Name}";
    }

    /// <summary>
    /// Remove <see cref="Unit"/> as destroyed (if it isn't already) and queue a fresh copy — built
    /// without the rule named <see cref="SourceRuleName"/> — for a mandatory arrival within 12" of any
    /// table edge at the next round start, after Ambushers (#197 P17c Reinforcement). Resolution of
    /// <see cref="Effect.ReinforceUnit"/>.
    /// </summary>
    public sealed record InvokeReinforce(IUnit Unit, string? SourceRuleName) : ExecutableOperation
    {
        public override Task Execute(IOperationServices services)
        {
            return services.ReinforceUnit(Unit, SourceRuleName);
        }

        public override string Describe() =>
            $"queued {Unit.Name} to arrive as reinforcements at the next round start";
    }

    /// <summary>
    /// Roll one die per wound <see cref="Unit"/> is missing; each <see cref="MinRoll"/>+ restores one
    /// (#197 P17d Reanimation - wounds-first, revives auto-placed in coherency). Resolution of
    /// <see cref="Effect.RestoreWounds"/>.
    /// </summary>
    public sealed record InvokeRestoreWounds(IUnit Unit, int MinRoll) : ExecutableOperation
    {
        public override Task Execute(IOperationServices services)
        {
            return services.RestoreWounds(Unit, MinRoll);
        }

        public override string Describe() =>
            $"rolled to restore {Unit.Name}'s missing wounds on a {MinRoll}+";
    }

    /// <summary>
    /// Clear every <see cref="TType"/> token on a single roll of <see cref="MinRoll"/>+. Resolution of
    /// <see cref="Effect.ClearTokenOnRoll"/> — the round-start Shaken recovery. A sink fold rather than
    /// an executable (#376 Vale Oath Boost, now Enhanced Vale Oath): thresholds from multiple entries compose by MINIMUM per
    /// token type in <c>TokenClearRollSink</c>, and the stage then makes ONE decisive roll per type —
    /// an executable-per-entry would roll once per rule and turn an Enhanced rule into a second chance.
    /// </summary>
    public sealed record ClearTokenOnRoll(TokenType TType, int MinRoll) : SinkOperation<ITokenClearRollSink>
    {
        public override void ApplyTo(ITokenClearRollSink sink)
        {
            sink.ClearOn(TType, MinRoll);
        }

        public override string Describe()
        {
            return $"clears {TokenDefinitionCatalog.Lookup(TType).Name} on a {MinRoll}+";
        }
    }

    /// <summary>
    /// Roll one die against <see cref="MinRoll"/> and, on a pass, add <see cref="GrantedToken"/> to
    /// <see cref="Unit"/>'s container. Resolution of <see cref="Effect.GrantTokenOnRoll"/> — the Spotter
    /// family's "on a 4+ place a marker" (#100 #14b). Executable — the roll reads live dice and the
    /// grant is imperative — unlike <see cref="ClearTokenOnRoll"/>, whose thresholds must fold (#376);
    /// a grant-on-roll has no composing threshold, so per-entry rolls are the intended semantics.
    /// </summary>
    public sealed record InvokeGrantTokenOnRoll(IUnit Unit, Token GrantedToken, int MinRoll,
        Effect? OnFailure = null) : ExecutableOperation
    {
        public override Task Execute(IOperationServices services)
        {
            return services.GrantTokenOnRoll(Unit, GrantedToken, MinRoll, OnFailure);
        }

        public override string Describe()
        {
            return $"rolled to place {TokenDefinitionCatalog.Lookup(GrantedToken.Type).Name} on a {MinRoll}+"
                + (OnFailure == null ? "" : " (with a failure arm)");
        }
    }

    /// <summary>
    /// <see cref="Unit"/> takes a morale test; on a FAIL, <see cref="OnFailure"/> is applied to it.
    /// Resolution of <see cref="Effect.MoraleTestThen"/> outside spell casting (#197).
    ///
    /// <para>The test is live async state (it can prompt, and it reads rule-aware morale quality), which is
    /// why this is an <see cref="ExecutableOperation"/> rather than something a stage folds. Being an
    /// executable is the whole point: every ability-offering stage already runs
    /// <c>OperationExecutor</c>, so the rule works at all of them instead of only where a stage was taught
    /// about it - the gap that made <c>Effect.MoraleTestThen</c> a silent no-op for unit rules.</para>
    ///
    /// <para><c>CastSpellStage</c> deliberately does NOT go through here: it resolves the same effect over
    /// SEVERAL targets and reports one aggregated banner (#293), which per-target executables would
    /// fragment. It special-cases the effect before <c>Apply</c> is ever called, so nothing double-runs.</para>
    /// </summary>
    public sealed record InvokeMoraleTestThen(IUnit Bearer, IUnit Unit, Effect OnFailure)
        : ExecutableOperation
    {
        public override Task Execute(IOperationServices services)
        {
            return services.MoraleTestThen(Bearer, Unit, OnFailure);
        }

        public override string Describe()
        {
            return "took a morale test";
        }
    }

    public sealed record InvokeApplyFatigue(IUnit Unit) : ExecutableOperation
    {
        public override Task Execute(IOperationServices services)
        {
            return services.ApplyFatigue(Unit);
        }

        public override string Describe()
        {
            return "became fatigued";
        }
    }

    /// <summary>
    /// Invoke the wound-application flow on <see cref="Target"/> as if from a
    /// weapon with <see cref="Count"/> hits at <see cref="ArmorPenetration"/>, carrying the
    /// rules named in <see cref="WithRules"/>. Resolution of <see cref="Effect.DealHits"/>;
    /// the universal offensive-spell delivery mechanism.
    /// </summary>
    public sealed record InvokeDealHits(IUnit Target, int Count, IReadOnlyList<string> WithRules,
        int ArmorPenetration = 0) : RuleOperation
    {
        public override string Describe() =>
            $"dealt {RollTags.Count(Count, "hit")} to {Target.Name}" +
            $"{ApSuffix(ArmorPenetration)}{RulesSuffix(WithRules)}";
    }

    /// <summary>
    /// #197 Strafing — attack <see cref="Target"/> with <see cref="Weapon"/> as if shooting it. Resolution
    /// of <see cref="Effect.AttackWithThisWeapon"/>. Carries no hit count, AP or rule list: the weapon IS
    /// the payload, so StrafingStage runs the real shooting chain (hit roll at the bearer's Quality, then
    /// cover, save and wounds) instead of seeding synthetic hits the way <see cref="InvokeDealHits"/> does.
    /// A plain <see cref="RuleOperation"/>, not an <see cref="ExecutableOperation"/>, for the same reason:
    /// that chain is a child-stage pipeline. <see cref="Weapon"/> is null when the bearing rule was not
    /// weapon-scoped, which the stage reports rather than guessing a weapon.
    /// </summary>
    public sealed record InvokeWeaponAttack(IUnit Target, IWeapon? Weapon) : RuleOperation
    {
        // Weapon is null when the bearing rule was not weapon-scoped. Say so rather than inventing a
        // weapon name - the stage reports the same gap instead of guessing.
        public override string Describe() => Weapon == null
            ? $"had no weapon to attack {Target.Name} with"
            : $"attacked {Target.Name} with its {Weapon.Name}";
    }

    /// <summary>
    /// #197 P16 — make one extra attack against <see cref="Target"/> with a weapon the rule authored rather
    /// than one the bearer carries: <see cref="Attacks"/> dice at <see cref="ArmorPenetration"/> carrying
    /// <see cref="WithRules"/>. Resolution of <see cref="Effect.ExtraAttack"/> (Takedown Strike / Shot).
    /// The rule names are still unresolved here, exactly as on <see cref="InvokeDealHits"/>: an ability can
    /// be conferred at runtime, so it has no army-load site, and the resolving stage builds the synthetic
    /// weapon through the evaluator's shared resolver. A plain <see cref="RuleOperation"/>, not an
    /// <see cref="ExecutableOperation"/>, for the same reason <see cref="InvokeWeaponAttack"/> is: the
    /// hit-to-wound resolution is a child-stage pipeline.
    /// </summary>
    public sealed record InvokeExtraAttack(IUnit Target, string WeaponName, int Attacks,
        int ArmorPenetration, IReadOnlyList<string> WithRules) : RuleOperation
    {
        public override string Describe() =>
            $"made {RollTags.Count(Attacks, "extra attack")} on {Target.Name} with {WeaponName}" +
            $"{ApSuffix(ArmorPenetration)}{RulesSuffix(WithRules)}";
    }

    /// <summary>
    /// #197 P10 — roll <see cref="DiceCount"/> dice against <see cref="Target"/>; each result at or above
    /// <see cref="SuccessThreshold"/> deals one DIRECT wound. Resolution of <see cref="Effect.DealAutoWounds"/>
    /// (Ravage, Crossing Attack). Unlike <see cref="InvokeDealHits"/> the wounds take no armor save — the
    /// resolving stage feeds them straight into wound assignment — but Regeneration and Tough still apply.
    /// A plain <see cref="RuleOperation"/>, not an <see cref="ExecutableOperation"/>: enacted stage-side
    /// because the wound-assignment flow is a child-stage chain, exactly like <see cref="InvokeDealHits"/>.
    /// </summary>
    public sealed record InvokeDealAutoWounds(IUnit Target, int DiceCount, int SuccessThreshold) : RuleOperation
    {
        public override string Describe() =>
            $"rolled {DiceTally(DiceCount)} at {Target.Name}, each {SuccessThreshold}+ a direct wound";
    }

    /// <summary>
    /// #197 Surprise Attack — roll <see cref="DiceCount"/> dice at <see cref="Target"/>; each result >=
    /// <see cref="SuccessThreshold"/> is one HIT at <see cref="ArmorPenetration"/>. Resolution of
    /// <see cref="Effect.DealPooledHits"/>. A plain <see cref="RuleOperation"/>, enacted by
    /// SurpriseAttackStage, which rolls the pool and feeds the successes into the shared save -> wound
    /// pipeline. The success count is never int-locked: it is the hit total, which stays fractional under
    /// the probabilistic roller.
    /// </summary>
    public sealed record InvokeDealPooledHits(IUnit Target, int DiceCount, int SuccessThreshold,
        int ArmorPenetration) : RuleOperation
    {
        public override string Describe() =>
            $"rolled {DiceTally(DiceCount)} at {Target.Name}, each {SuccessThreshold}+ a hit" +
            ApSuffix(ArmorPenetration);
    }

    /// <summary>
    /// Restore <see cref="Amount"/> wounds on <see cref="Target"/>. Resolution
    /// of <see cref="Effect.Heal"/>; the <see cref="DiceExpression"/> has already
    /// been rolled by the dispatcher, so <see cref="Amount"/> is concrete — a
    /// float, since a rolled heal is fractional under the probabilistic roller
    /// (a D6 heal averages 3.5).
    /// </summary>
    public sealed record InvokeHeal(IModel Target, float Amount) : RuleOperation
    {
        public override string Describe() => $"restored {RollTags.Count(Amount, "wound")} to a model";
    }

    /// <summary>
    /// Multiply the in-flight attack's wound count by <see cref="Multiplier"/>.
    /// Resolution of <see cref="Effect.MultiplyWounds"/>; the rule's argument has
    /// already been read, so <see cref="Multiplier"/> is a concrete int. Folded by
    /// <c>WoundModifierSink</c> at wound-assignment time.
    /// </summary>
    public sealed record MultiplyWounds(int Multiplier) : SinkOperation<IWoundModifierSink>
    {
        public override void ApplyTo(IWoundModifierSink sink)
        {
            sink.Multiply(Multiplier);
        }

        public override string Describe()
        {
            return $"multiplied wounds by {Multiplier}";
        }
    }

    /// <summary>
    /// Floor the in-flight hit roll's base quality to <see cref="Quality"/>+ (before per-roll
    /// modifiers). Resolution of <see cref="Effect.QualityFloor"/> (Reliable). Folded by
    /// <c>QualityFloorSink</c> at the hit stage.
    /// </summary>
    public sealed record QualityFloor(int Quality) : SinkOperation<IQualityFloorSink>
    {
        public override void ApplyTo(IQualityFloorSink sink)
        {
            sink.FloorTo(Quality);
        }

        public override string Describe()
        {
            return $"set base Quality to {Quality}+";
        }
    }

    /// <summary>
    /// Ignore each wound on an unmodified roll of <see cref="MinRoll"/>+. Resolution
    /// of <see cref="Effect.IgnoreWoundOnRoll"/> (Regeneration). Folded by
    /// <c>WoundIgnoreSink</c> at wound-assignment time. Suppressible by
    /// <see cref="RuleOperation.SuppressRule"/> from Bane / Rending / Unstoppable (the suppression
    /// first-pass drops this op before the sink ever sees it).
    /// </summary>
    /// <summary>
    /// Grant the attacker <see cref="Count"/> follow-up attacks with the weapon whose hits were just
    /// blocked (#376 Bloodthirsty Fighter, <see cref="Effect.AddBonusAttack"/>, folded at wound-assignment
    /// time) or whose own hit dice earned them (#499 Primal / Royal Warrior, <see cref="Effect.AddBonusAttackOnHit"/>,
    /// folded by RollToHitStage). Both fold through <c>BonusAttackSink</c> and are enacted as one real child
    /// attack chain by <c>ResolveBonusAttacksStage</c> - the melee swing, shooting and Strafing chains, mirroring
    /// <see cref="Effect.DealAutoWounds"/>' supported-paths doctrine (any other pipeline drops it).
    /// </summary>
    public sealed record AddBonusAttacks(float Count) : SinkOperation<IBonusAttackSink>
    {
        public override void ApplyTo(IBonusAttackSink sink)
        {
            sink.AddBonusAttacks(Count);
        }

        public override string Describe()
        {
            return $"grants {Count:0.##} follow-up attack(s) with this weapon";
        }
    }

    public sealed record IgnoreWound(int MinRoll) : SinkOperation<IWoundIgnoreSink>
    {
        public override void ApplyTo(IWoundIgnoreSink sink)
        {
            sink.IgnoreOn(MinRoll);
        }

        public override string Describe()
        {
            return $"ignored wounds on a {MinRoll}+";
        }
    }

    /// <summary>
    /// Set a model's maximum wounds to <see cref="MaxWounds"/>. Resolution of
    /// <see cref="Effect.SetMaxWounds"/> (Tough). Folded by <c>MaxWoundsSink</c> at unit creation
    /// and applied to every model in the bearer unit (carries no model reference — it's a
    /// whole-unit creation-time stat).
    /// </summary>
    public sealed record SetMaxWounds(int MaxWounds) : SinkOperation<IMaxWoundsSink>
    {
        public override void ApplyTo(IMaxWoundsSink sink)
        {
            sink.SetMax(MaxWounds);
        }

        public override string Describe()
        {
            return $"set max wounds to {MaxWounds}";
        }
    }

    /// <summary>
    /// Set the bearer unit's Defense stat to <see cref="Defense"/>+. Resolution of
    /// <see cref="Effect.SetDefense"/> (Armor). Folded by <c>DefenseSetSink</c> at unit creation
    /// and written onto the unit's Defense — a whole-unit creation-time stat, like
    /// <see cref="SetMaxWounds"/>.
    /// </summary>
    public sealed record SetDefense(int Defense) : SinkOperation<IDefenseSetSink>
    {
        public override void ApplyTo(IDefenseSetSink sink)
        {
            sink.SetTo(Defense);
        }

        public override string Describe()
        {
            return $"set Defense to {Defense}+";
        }
    }

    /// <summary>
    /// Multiply the in-flight hit count by <see cref="Multiplier"/> (the hit-roll stage
    /// caps the result at the target's model count, and applies it after hit-injection
    /// rules — "after other rules"). Resolution of <see cref="Effect.MultiplyHits"/> (Blast).
    /// </summary>
    public sealed record MultiplyHits(int Multiplier) : SinkOperation<IHitMultiplierSink>
    {
        public override void ApplyTo(IHitMultiplierSink sink)
        {
            sink.Multiply(Multiplier);
        }

        public override string Describe()
        {
            return $"multiplied hits by {Multiplier}";
        }
    }

    /// <summary>
    /// #423 Parry(X): the bearer may roll <see cref="DicePerModel"/> Parry dice for each of <see cref="Carriers"/> - its
    /// living models carrying this copy of the rule - when it takes hits in melee. Resolution of
    /// <see cref="Effect.ParryHits"/>; <c>ParryHitsStage</c> folds every firing through <see cref="IParrySink"/>, which
    /// keeps the highest X per model, caps the dice at the hits taken and at the attack's remaining budget, and removes
    /// one hit per 6+ from the worst hit group first.
    /// </summary>
    public sealed record ParryDice(int DicePerModel, IReadOnlyList<ModelID> Carriers) : SinkOperation<IParrySink>
    {
        public override void ApplyTo(IParrySink sink)
        {
            sink.AddDice(DicePerModel, Carriers);
        }

        public override string Describe()
        {
            int models = Carriers.Count;
            return $"may roll {DiceTally(DicePerModel, "Parry")} per model when hit in melee " +
                $"({models} model{(models == 1 ? "" : "s")})";
        }
    }

    /// <summary>
    /// Roll <see cref="DiceCount"/> impact dice (each 2+ a hit) on the charge.
    /// Resolution of <see cref="Effect.ChargeImpactHits"/> (Impact) and, negative, of
    /// <see cref="Effect.CancelImpactDice"/> (Brace). <see cref="Models"/> (#447) is how many models the count
    /// sums over - X per model, so <c>DiceCount / Models</c> is the X - or 0 when the source is not per model.
    /// #447 D1: <see cref="Carriers"/> is how many living models carry the rule wherever they stand (0 = the same
    /// as <see cref="Models"/>); when more than <see cref="Models"/>, the rest stood out of melee reach and rolled
    /// nothing. <see cref="PerModel"/> is the X itself, kept so a zero-dice op (every carrier out of reach) still
    /// names it; 0 means "derive it from the count".
    /// </summary>
    public sealed record ChargeImpactHits(int DiceCount, int ArmorPenetration = 0, int Models = 0, int Carriers = 0,
        int PerModel = 0) : SinkOperation<IImpactSink>
    {
        /// <summary>The X per model: <see cref="PerModel"/> when given, else the count divided by the models.</summary>
        public int DicePerModel => PerModel > 0 ? PerModel : Models > 0 ? Math.Abs(DiceCount) / Models : Math.Abs(DiceCount);

        /// <summary>The living carriers wherever they stand: <see cref="Carriers"/>, or <see cref="Models"/> when unset.</summary>
        public int LivingCarriers => Math.Max(Carriers, Models);

        public override void ApplyTo(IImpactSink sink)
        {
            sink.AddDice(DiceCount);
            sink.AddArmorPenetration(ArmorPenetration);
        }

        public override string Describe()
        {
            // Brace (3.5: Counter) emits a NEGATIVE count to cancel a charger's Impact dice - both fold into
            // the one sink, so ResolveImpactHitsStage rolls the net. The old wording only fit the adding half
            // and narrated the canceller as "rolled -1 impact dice on the charge".
            //
            // Not RollTags.Count: it pluralizes by appending "s", and "dice" has no regular plural.
            string dice = DiceTally(Math.Abs(DiceCount), "impact");
            return DiceCount < 0
                ? $"cancelled {dice} from the charge{PerModelSuffix()}"
                : $"rolled {dice} on the charge{ApSuffix(ArmorPenetration)}{PerModelSuffix()}";
        }

        // " (5 models x 1)": the per-model sum behind the count (#447), or nothing for a source that is not;
        // " (2 of 5 models in melee range x 1)" when carriers stood out of reach (#447 D1).
        private string PerModelSuffix()
        {
            int carriers = LivingCarriers;
            if (carriers <= 0) return string.Empty;
            return Models == carriers
                ? $" ({Models} model{(Models == 1 ? "" : "s")} x {DicePerModel})"
                : $" ({Models} of {carriers} models in melee range x {DicePerModel})";
        }
    }

    /// <summary>
    /// Add <see cref="Amount"/> to the bearer's ENEMY's taken-wounds total for the melee result (#419: 3.6
    /// Fear(X), "enemies count as having taken +X wounds when checking who won"). Resolution of
    /// <see cref="Effect.ExtraMeleeWoundCount"/> (Fear); folded by <c>DetermineMeleeWinnerStage</c>.
    /// </summary>
    public sealed record ExtraMeleeWoundCount(int Amount) : RuleOperation
    {
        public override string Describe() =>
            $"made enemies count as having taken +{Amount} wound{(Amount == 1 ? "" : "s")} in the melee result";
    }

    /// <summary>
    /// #431: the defender counts as having taken <see cref="Count"/> more wounds - for the melee result and the
    /// wound-driven morale trigger only; nothing is dealt. Resolution of <see cref="Effect.CountsAsWoundsTaken"/>
    /// (Scourge), folded by <c>AssignWoundsStage</c> into the defender's
    /// <see cref="Foundation.TokenType.CountedWoundsTaken"/> magnitude (<see cref="Dispatch.CountedWounds"/>).
    /// Float for the usual reason: the matching-die count is fractional under the probabilistic roller.
    /// </summary>
    public sealed record AddCountedWoundsTaken(float Count) : RuleOperation
    {
        public override string Describe() =>
            $"made the target count as having taken {RollTags.Count(Count, "extra wound")}";
    }

    /// <summary>
    /// #431: the attack ignores every positive modifier to the target's Defense rolls. Resolution of
    /// <see cref="Effect.IgnorePositiveDefenseModifiers"/> (Pierce); a marker read by <c>RollToHitStage</c>,
    /// which drops the positive Save deltas and flags <c>RollToHitResults</c> for the save stage.
    /// </summary>
    public sealed record IgnorePositiveDefenseModifiers : RuleOperation
    {
        public override string Describe() => "ignored the target's positive Defense modifiers";
    }

    /// <summary>
    /// #427: the attack ignores every NEGATIVE modifier to this weapon that does not come from the attacking
    /// model's own special rules (Core Rules v3.6.0 Unstoppable: "ignores all negative modifiers to this weapon
    /// which are not from this model's special rules"). Resolution of <see cref="Effect.IgnoreNegativeWeaponModifiers"/>.
    /// <para>
    /// A marker the <see cref="Rules.Dispatch.RuleEvaluator"/> itself consumes in its first pass, beside
    /// <see cref="SuppressRule"/>: it alone knows which rule (and which unit, and whether a cross-unit grant)
    /// produced each operation, so it drops the ignorable ones - a to-hit penalty (<see cref="ApplyRollModifier"/>
    /// of <see cref="ERollKind.Hit"/> below zero) or an AP reduction (<see cref="ReduceArmorPenetration"/>) -
    /// before any caller folds them. The marker is kept in the returned queue so a caller that folds a modifier
    /// the evaluator never sees (a granted "-1 to hit" token) can tell the attack ignores it.
    /// </para>
    /// </summary>
    public sealed record IgnoreNegativeWeaponModifiers : RuleOperation
    {
        public override string Describe() => "ignored negative modifiers to its weapon";
    }

    /// <summary>
    /// Insert the bearer's strikes ahead of the charging unit's. Resolution of
    /// <see cref="Effect.StrikeFirst"/> (Counter).
    /// </summary>
    public sealed record StrikeFirst : RuleOperation
    {
        public override string Describe() => "struck first";
    }

    /// <summary>
    /// The bearer's strikes come AFTER the unit it charged - the mirror of <see cref="StrikeFirst"/>, seen
    /// from the charger's side. Resolution of <see cref="Effect.StrikeLast"/> (#197 P20 Unwieldy, "strikes
    /// last when charging"). Read by <c>DetermineStrikeOrderStage</c>, which performs the SAME role swap
    /// either op asks for: a charger that strikes last and a defender that strikes first describe one
    /// outcome, so the two compose rather than cancelling.
    /// </summary>
    public sealed record StrikeLast : RuleOperation
    {
        public override string Describe() => "struck last";
    }

    /// <summary>
    /// The bearer may shoot even after a move too long to normally allow it - "may shoot after using Rush
    /// actions" (#197 P20 Quick Shot). Read by <c>ChooseActionStage.GetCanShoot</c>, which waives the
    /// advance-and-shoot distance cap when it is present. Resolution of <see cref="Effect.ShootAfterRush"/>.
    /// <para>
    /// A permission, not a distance: it deliberately does NOT raise the unit's Advance allowance, which is
    /// what an <see cref="ApplyMovementBonus"/> would do. Those differ - a bigger Advance also changes what
    /// counts as an Advance for every other rule that asks.
    /// </para>
    /// </summary>
    public sealed record AllowShootAfterRush : RuleOperation
    {
        public override string Describe() => "could still shoot after Rushing";
    }

    /// <summary>
    /// #425: the bearer may not shoot once it has moved this activation - Cumbersome's "can't shoot when
    /// moving". Read by <c>ChooseActionStage.GetCanShoot</c> (and the Tactician's shoot-after-move planning)
    /// through <see cref="Rules.Dispatch.ActionRestrictionQueries.ShootingAfterMovingForbiddenBy"/>. Resolution
    /// of <see cref="Effect.NoShootingAfterMoving"/>; the opposite of <see cref="AllowShootAfterRush"/>.
    /// </summary>
    public sealed record ForbidShootingAfterMoving : RuleOperation
    {
        public override string Describe() => "could not shoot after moving";
    }

    // --- Capabilities ------------------------------------------------------------------------------
    //
    // Answers to questions asked at Lifecycle_OnCapabilityQuery, never APPLIED by anything: presence in
    // the queue IS the capability. Read through CapabilityRuleQueries. See EHookID.Lifecycle_OnCapabilityQuery
    // for why capabilities are asked for rather than detected by testing for a named rule.
    //
    // All derive from CapabilityOperation, which is what keeps them out of the game log. The section ENDS
    // at ForbidBeingMoved - TargetIndividualModel and everything after it are applied effects that happen to
    // sit below this comment.

    /// <summary>
    /// The bearer can cast spells. Resolution of <see cref="Effect.EnableCasting"/> (Caster, Caster Group).
    /// </summary>
    public sealed record EnableCasting : CapabilityOperation;

    /// <summary>
    /// The bearer can carry friendly units, with room for <see cref="Capacity"/> spaces. Resolution of
    /// <see cref="Effect.EnableTransport"/> (Transport(X)). Capacity rides the operation because "is a
    /// transport" and "how big is it" are the same question asked once.
    /// </summary>
    public sealed record EnableTransport(int Capacity) : CapabilityOperation;

    /// <summary>
    /// The bearer may be re-deployed in the post-deployment pass. Resolution of
    /// <see cref="Effect.EnableReDeployment"/> (Re-Deployment).
    /// </summary>
    public sealed record EnableReDeployment : CapabilityOperation;

    /// <summary>
    /// #424: the carrying WEAPON may be used as a melee weapon whatever its printed range. Resolution of
    /// <see cref="Effect.EnableMeleeUse"/> (Core Rules v3.6.0 Assault: "Counts as both a ranged weapon and a melee
    /// weapon."). A weapon ROLE rather than a unit capability: it is read off the weapon's own rules by
    /// <c>WeaponRoleQueries</c>, resolved once when the weapon is built and cached on it, and widens the seam
    /// <c>IWeaponExtensions.IsMelee</c> ("range 0 OR grants melee use"). Roles are grants only - no operation
    /// ever takes a role away - so two role rules can only widen the set.
    /// </summary>
    public sealed record EnableMeleeUse : CapabilityOperation;

    /// <summary>
    /// #424: the carrying WEAPON may be used as a ranged weapon whatever its printed range - the twin of
    /// <see cref="EnableMeleeUse"/>, widening <c>IWeaponExtensions.IsRanged</c> ("range &gt; 0 OR grants ranged
    /// use"). Every 3.6.0 Assault weapon has a printed range, so this arm is redundant for the corpus; it exists
    /// so the seam is symmetric and a future "may also be fired" rule has an answer ready.
    /// </summary>
    public sealed record EnableRangedUse : CapabilityOperation;

    /// <summary>
    /// The bearer lends its <see cref="Pool"/> tokens to OTHER friendly casters within
    /// <see cref="RangeInches"/>, who spend them as if they were their own spell tokens. Resolution of
    /// <see cref="Effect.EnableSpellLending"/> (Spell Accumulator). Read by <c>SpellPurse</c>.
    ///
    /// <para>The pool rides the operation rather than being assumed by the engine so the two halves of the
    /// rule - the round-start <see cref="Effect.GrantToken"/> that fills the pool and this entry that opens
    /// it to borrowers - name the same token type explicitly instead of agreeing by convention.</para>
    /// </summary>
    public sealed record EnableSpellLending(TokenType Pool, float RangeInches) : CapabilityOperation;

    /// <summary>
    /// The bearer relays casts for OTHER friendly casters within <see cref="RangeInches"/>: they may
    /// measure a spell's range and line of sight from the bearer's position instead of their own, and get
    /// <see cref="CastRollBonus"/> to the cast roll when they do. Resolution of
    /// <see cref="Effect.EnableSpellRelay"/> (Spell Conduit). Read by <c>SpellRelay</c>.
    ///
    /// <para>The bonus rides the operation rather than being a separate entry because "cast from here" and
    /// "+1 when you do" are one offer - the bonus applies only to a cast that actually used the relay, so
    /// splitting them would let the bonus apply to a cast made from the caster's own position.</para>
    /// </summary>
    public sealed record EnableSpellRelay(float RangeInches, int CastRollBonus) : CapabilityOperation;

    /// <summary>
    /// The bearer relays non-spell friendly picks for OTHER friendly units within <see cref="RangeInches"/>:
    /// their friendly-targeting activated abilities may measure from the bearer's position instead of their
    /// own. Resolution of <see cref="Effect.EnableBuffRelay"/> (#197 Extended Buff Range). Read by
    /// <c>AbilityTargeting</c>.
    /// </summary>
    public sealed record EnableBuffRelay(float RangeInches) : CapabilityOperation;

    /// <summary>
    /// The bearer must attack when able, and its attack must go to the closest valid target. Resolution of
    /// <see cref="Effect.CompelClosestTarget"/> (#197 Instinctive). A capability answer - never applied;
    /// read by <c>CapabilityRuleQueries.MustAttackClosestSource</c> for the action menu and both target
    /// choosers.
    /// </summary>
    public sealed record CompelClosestTarget : CapabilityOperation;

    /// <summary>
    /// Enemy Ambush arrivals must set up over <see cref="DistanceInches"/> from the bearer's unit.
    /// Resolution of <see cref="Effect.RepelAmbushers"/> (Repel Ambushers). Read by
    /// <c>AmbushArrivalRules</c>, which turns it into keep-out discs on the arrival placement request.
    /// </summary>
    public sealed record RepelAmbushers(float DistanceInches) : CapabilityOperation;

    /// <summary>
    /// Friendly Ambush arrivals within <see cref="RangeInches"/> of the bearer ignore enemy-distance
    /// restrictions. Resolution of <see cref="Effect.AmbushBeacon"/> (Ambush Beacon). Read by
    /// <c>AmbushArrivalRules</c>, which turns it into waiver discs on the arrival placement request.
    /// </summary>
    public sealed record AmbushBeacon(float RangeInches) : CapabilityOperation;

    /// <summary>
    /// #477: the bearer's unit may not move or be moved (OPR 3.6.1 Immobile). Resolution of
    /// <see cref="Effect.CannotBeMoved"/>. Read by <c>CapabilityRuleQueries.MovementForbiddenBy</c> - forced and
    /// triggered moves, pile-in, consolidation and activation-time repositions refuse the unit; placement does not ask.
    /// </summary>
    public sealed record ForbidBeingMoved : CapabilityOperation;

    /// <summary>
    /// Re-scope the in-flight attack to a single chosen model in the target unit.
    /// Resolution of <see cref="Effect.TargetIndividualModel"/> (Takedown).
    /// </summary>
    public sealed record TargetIndividualModel : RuleOperation
    {
        public override string Describe()
        {
            return "re-scoped the attack to a single target model";
        }
    }

    /// <summary>
    /// The attack ignores the target's cover (drop the cover save bonus). A marker read by the cover
    /// stage and by the targeting/movement option builders (per-weapon), not folded into a numeric sink.
    /// Resolution of <see cref="Effect.IgnoreCover"/> (Blast).
    /// </summary>
    public sealed record IgnoreCover : RuleOperation
    {
        public override string Describe()
        {
            return "ignored the target's cover";
        }
    }

    /// <summary>
    /// The attack ignores intervening terrain for line of sight — the target may be fired at as if in
    /// line of sight. A marker read by the ranged-target enumeration and the occlusion stage (so a
    /// terrain-blocked target stays shootable) and surfaced per-weapon to the movement + targeting
    /// resolver requests. Resolution of <see cref="Effect.IgnoreLineOfSight"/> (Indirect).
    /// </summary>
    public sealed record IgnoreLineOfSight : RuleOperation
    {
        public override string Describe()
        {
            return "ignored intervening line of sight";
        }
    }

    /// <summary>
    /// #425: the attack ignores cover from Sight Blockers (not Cover terrain). A marker read by
    /// <c>SightRuleQueries.SightBlockerCoverFor</c> into the cover verdict. Resolution of
    /// <see cref="Effect.IgnoreSightBlockerCover"/> (Indirect on a Hold).
    /// </summary>
    public sealed record IgnoreSightBlockerCover : RuleOperation
    {
        public override string Describe() => "ignored cover from sight blockers";
    }

    /// <summary>
    /// Limit the bearer's declarable actions to <see cref="Allowed"/>. Resolution of
    /// <see cref="Effect.RestrictActions"/> (Immobile, Cumbersome).
    /// </summary>
    public sealed record RestrictActions(IReadOnlyList<EActionType> Allowed) : RuleOperation
    {
        public override string Describe() => Allowed is { Count: > 0 }
            ? $"limited its actions to {string.Join(", ", Allowed)}"
            : "left it unable to act";
    }

    /// <summary>
    /// Adjust a weapon's effective shooting range by <see cref="Delta"/> inches — the attacker's own range
    /// (Increased Shooting Range, Actor seat) or the range of enemies shooting the bearer (Ranged Shrouding /
    /// Aircraft, Subject seat). <see cref="MinResultInches"/> floors the reduced range (0 = no floor). Folded
    /// by <see cref="Rules.Dispatch.RangeRuleQueries.EffectiveRange"/> and read by
    /// <c>ChooseRangedAttackStage</c>'s target-eligibility check (#102). Resolution of
    /// <see cref="Effect.RangeModifier"/>.
    /// <para>
    /// #432: <see cref="ChargeDelta"/> is the same rule's CHARGE range change (OPR 3.6 "-4"/-2" range to a min. of
    /// 6"", "+4"/+2" range when shooting/charging"), folded into the charge budget - the charger's own at the Actor
    /// seat (<see cref="Rules.Dispatch.RangeRuleQueries.OwnChargeRangeDelta"/>), the charge against the bearer at
    /// the Subject seat (<see cref="Rules.Dispatch.MovementRuleQueries.EffectiveChargeDistanceAgainst"/>).
    /// <see cref="MinResultInches"/> floors whichever half the op changes.
    /// </para>
    /// </summary>
    public sealed record ApplyRangeModifier(int Delta, int MinResultInches = 0, int ChargeDelta = 0) : RuleOperation
    {
        // Deliberately does not say WHOSE range: the same op serves the Actor seat (the bearer's own
        // shooting range) and the Subject seat (the range of enemies shooting the bearer), and the
        // operation cannot see which seat produced it. "shooting range" is true of both.
        public override string Describe()
        {
            string Signed(int value) => $"{(value >= 0 ? "+" : "")}{value}\"";
            string change = ChargeDelta == 0
                ? $"changed shooting range by {Signed(Delta)}"
                : Delta == 0
                    ? $"changed charge range by {Signed(ChargeDelta)}"
                    : $"changed shooting range by {Signed(Delta)} and charge range by {Signed(ChargeDelta)}";
            return change + (MinResultInches > 0 ? $" (no lower than {MinResultInches}\")" : "");
        }
    }

    /// <summary>
    /// Suppress terrain effects for the bearer's current move; <see cref="Scope"/> selects how much (Strider
    /// = difficult cap only; Flying = all terrain). Resolution of <see cref="Effect.IgnoreTerrainEffects"/>.
    /// Read by <see cref="Rules.Dispatch.MovementRuleQueries.IgnoresDifficultTerrain"/> (any scope) and
    /// <see cref="Rules.Dispatch.MovementRuleQueries.IgnoresAllTerrain"/> (AllTerrain only).
    /// </summary>
    public sealed record IgnoreTerrainEffects(ETerrainIgnoreScope Scope = ETerrainIgnoreScope.DifficultOnly)
        : RuleOperation
    {
        public override string Describe() => Scope == ETerrainIgnoreScope.AllTerrain
            ? "ignored all terrain effects"
            : "ignored difficult terrain";
    }

    /// <summary>
    /// The bearer may move through enemy units — its path is not blocked by enemy bases — though it still
    /// may not END a move stacked on an enemy. The "Flying-only facet (moving through units as well)"
    /// anticipated by <see cref="Effect.IgnoreTerrainEffects"/>'s doc. Read by movement validation
    /// (<see cref="Rules.Dispatch.MovementRuleQueries.CanMoveThroughEnemies"/>). Resolution of
    /// <see cref="Effect.IgnoreEnemyMovementBlock"/> (Strafing; a future Flying rule can emit the same op).
    /// </summary>
    public sealed record IgnoreEnemyMovementBlock : RuleOperation
    {
        public override string Describe() => "moved through enemy units";
    }

    /// <summary>
    /// The bearer's move suffers the given terrain effect regardless of the table's actual terrain —
    /// the difficult-terrain move cap or the dangerous-terrain per-model wound roll. Read by
    /// <see cref="Rules.Dispatch.MovementRuleQueries.CountsAsInTerrain"/> (movement-budget capping in
    /// <c>MovementActionContext</c>, forced rolls in <c>ApplyNonMovementTerrainEffectsStage</c>).
    /// Resolution of <see cref="Effect.CountAsInTerrain"/>.
    /// </summary>
    public sealed record CountAsInTerrain(ECountAsTerrain Terrain) : RuleOperation
    {
        public override string Describe() => $"counted as moving through {Terrain} terrain";
    }

    /// <summary>
    /// <see cref="Unit"/> takes a dangerous-terrain test right now, standing still: one d6 per wound it
    /// would take to destroy it (3.6, #420), a wound to the unit on each 1. Resolution of <see cref="Effect.DangerousTerrainTest"/> (#197 P8, the
    /// immediate arm of Dangerous Terrain Debuff).
    /// <para>
    /// An <see cref="ExecutableOperation"/> rather than a stage-folded op because it deals wounds and
    /// can destroy the unit — it needs the async presentation + destruction seam that
    /// <c>MovementExecutor.ResolveDangerousTerrain</c> already owns, which is exactly what the executor
    /// pass gives it. Unlike <see cref="CountAsInTerrain"/> (which arms the target's NEXT move), this
    /// lands whether or not the target ever moves.
    /// </para>
    /// </summary>
    public sealed record InvokeDangerousTerrainTest(IUnit Unit) : ExecutableOperation
    {
        public override Task Execute(IOperationServices services)
        {
            return services.ForceDangerousTerrainTest(Unit);
        }

        public override string Describe() =>
            $"forced {Unit.Name} to take a dangerous terrain test";
    }

    /// <summary>
    /// Remove the bearer from the normal deployment pool for later placement, governed by
    /// <see cref="Timing"/>. <see cref="PlacementRangeInches"/> is interpreted per timing:
    /// for <see cref="EDeferTiming.AfterNormalDeployment"/> (Scout) it's how far the deployment
    /// zone extends forward; for <see cref="EDeferTiming.LaterRound"/> (Ambush) it's the minimum
    /// distance from enemy units the unit must arrive. <see cref="MinArrivalRound"/> (#197 P22,
    /// <see cref="EDeferTiming.LaterRound"/> only) is the earliest round the reserve may be brought
    /// on: 2 for core Ambush, 1 for Rapid Ambush ("may be deployed at the start of any round,
    /// including the first"). <see cref="MandatoryArrival"/> makes the arrival pass PLACE the unit
    /// rather than offer it (Ambush Re-Deployment's return leg - owner-ruled mandatory next round,
    /// 2026-07-28). <see cref="EnemyClearanceInches"/> (#426, <see cref="EDeferTiming.AfterNormalDeployment"/>
    /// only) is Scout 3.6's "over 9\" away from non-Scout enemy units" - <c>PlaceDeferredUnitsStage</c> turns it
    /// into keep-out discs around every enemy unit that was not set aside by the same pass. Resolution of
    /// <see cref="Effect.DeferDeployment"/>.
    ///
    /// Stays a plain <see cref="RuleOperation"/> — NOT an <see cref="ExecutableOperation"/>: it is a
    /// marker the deployment subsystem <em>reads</em> (a query, like <see cref="RuleOperation.SuppressRule"/>) to decide
    /// set-aside, and it mutates deployment-turn-scoped reserve state that isn't reachable from the
    /// <c>IOperationServices</c> seam (which only sees <c>IGameContext</c>).
    /// </summary>
    public sealed record DeferDeployment(
        EDeferTiming Timing = EDeferTiming.AfterNormalDeployment,
        float PlacementRangeInches = 0f,
        int MinArrivalRound = 2,
        bool MandatoryArrival = false,
        float EnemyClearanceInches = 0f) : RuleOperation
    {
        // PlacementRangeInches means different things per timing (Scout: how far forward the zone
        // extends; Ambush: how far from enemies it must arrive), so each branch names its own.
        public override string Describe() => Timing == EDeferTiming.LaterRound
            ? $"was held in reserve, {(MandatoryArrival ? "arriving" : "able to arrive")} from round " +
              $"{MinArrivalRound} over {PlacementRangeInches:0.##}\" from enemies"
            : $"deployed after everything else, within {PlacementRangeInches:0.##}\" of its zone" +
              (EnemyClearanceInches > 0f
                  ? $" and over {EnemyClearanceInches:0.##}\" from enemies that deployed normally"
                  : "");
    }
}

/// <summary>
/// A <see cref="RuleOperation"/> that applies itself to a sink of type <typeparamref name="TSink"/>.
/// The generic parameter declares which sink the operation targets — the operation-side mirror of
/// <c>CapabilityEffect&lt;TCap&gt;</c>. A stage folds a whole category of operations by pulling them with
/// <c>OfType&lt;SinkOperation&lt;TSink&gt;&gt;()</c> and calling <see cref="ApplyTo"/>; new operations of the
/// same sink category are caught automatically, with no concrete-type switch. Operations that target no sink
/// (e.g. <see cref="RuleOperation.SuppressRule"/>) stay plain <see cref="RuleOperation"/>.
/// </summary>

public abstract record SinkOperation<TSink> : RuleOperation
{
    public abstract void ApplyTo(TSink sink);
}

/// <summary>
/// A <see cref="RuleOperation"/> that is an ANSWER rather than an event: presence in the queue IS the
/// capability, and nothing ever applies it. Produced at
/// <see cref="Rules.Foundation.EHookID.Lifecycle_OnCapabilityQuery"/> and read back through
/// <c>CapabilityRuleQueries</c>.
///
/// <para>Exists so the game log can exclude the whole family by TYPE. <c>RuleEvaluator</c> already
/// skipped logging when the CONTEXT was a <c>CapabilityQueryContext</c> (#197 Instinctive: the
/// compelled-attack question is asked at every action menu and both target choosers, which turned the
/// log into a spam stream). That guard depends on every capability answer arriving through that one
/// context - true today, but a property of the call sites rather than of the operations. Marking the
/// operations themselves means a future path cannot reintroduce the noise: a question is not an event
/// no matter which context asks it.</para>
/// </summary>
public abstract record CapabilityOperation : RuleOperation
{
    /// <summary>
    /// Never reaches the game log (<c>RuleEvaluator.Log</c> drops this whole family). Answered once here
    /// rather than per capability so the family stays a family; present for diagnostics and tracing,
    /// which print operations without knowing whether they are loggable.
    /// </summary>
    public override string Describe() => "answered a capability query";
}
