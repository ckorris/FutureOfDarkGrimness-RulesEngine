using FDG.Rules.Definitions;
using FDG.Rules.Foundation;

namespace FDG.Rules.Dispatch;

/// <summary>
/// A rule-authoring defect found by <see cref="RuleValidator"/>. A capability violation sets
/// <see cref="MissingCapability"/> (a Condition/Effect reads something its hook can't provide); a
/// semantic violation leaves it null and carries a human-readable <see cref="Detail"/> instead
/// (e.g. the #183 rule-ownership gate check). Consumers render <see cref="Describe"/>.
/// </summary>
public sealed record RuleViolation(string RuleName, EHookID Hook, string Member, Type? MissingCapability,
    string? Detail = null)
{
    /// <summary> The member-level description, without the rule-name / hook prefix each consumer adds. </summary>
    public string Describe() => Detail
        ?? $"{Member} requires {MissingCapability?.Name}, which that hook's context does not provide";
}

public sealed class RuleValidator
{
    private const string CONDITION_MEMBER_NAME = "Condition";
    private const string EFFECT_MEMBER_NAME = "Effect";
    private const string AVAILABLE_WHEN_MEMBER_NAME = "AvailableWhen";

    // #183 — Subject-seat hooks where a unit-targeted defensive rule must gate on rule ownership
    // (Condition.MostModelsHaveThisRule since #428; Condition.EveryModelHasThisRule also satisfies it). These
    // are the attack-interaction hooks whose Subject participant is the unit being attacked/charged; OPR 3.6
    // applies rules like Evasive/Resistance/Fortified only "to units where most models have this rule", and
    // slice-2 model visibility means an ungated copy carried by a lone joined hero would otherwise fire for
    // the whole unit. The gate is the single mechanism enforcing the RAW reading in both directions (a
    // joined hero is one model of the unit, so it neither breaks a majority nor makes one on its own).
    private static readonly IReadOnlySet<EHookID> OwnershipGatedSubjectHooks = new HashSet<EHookID>
    {
        EHookID.Shooting_OnRangeCheck,
        EHookID.Shooting_OnHitRollModifier,
        EHookID.Shooting_OnHitRollComplete,
        EHookID.Shooting_OnSaveRollComplete,
        EHookID.Movement_OnChargeDeclared,
        EHookID.Melee_OnCounterTrigger,
        EHookID.Melee_OnChargeContact,
    };

    private readonly HookContextCatalog _catalog;

    public RuleValidator(HookContextCatalog? catalog = null)
    {
        _catalog = catalog ?? HookContextCatalog.Default;
    }

    public IReadOnlyList<RuleViolation> Validate(SpecialRuleDefinition rule)
    {
        var violations = new List<RuleViolation>();

        foreach (HookEntry entry in rule.Passive)
        {
            CheckOwnershipGate(rule, entry, violations);

            if (!_catalog.TryGetContextType(entry.HookID, out _))
            {
                // Unknown hook: nothing to validate against — but that means NO stage constructs a
                // context for it, so the entry can never fire. Registering it is legal (the hook may be
                // reserved for future wiring), but silently is how inert rules ship, so warn loudly.
                RuleDiagnostics.WarnOnce($"dead-hook:{rule.Name}:{entry.HookID}",
                    $"Rule '{rule.Name}' has a passive entry on hook '{entry.HookID}', which no engine " +
                    "stage currently fires - that entry will never trigger in a game.");
                continue;
            }

            IReadOnlyCollection<Type> provided = _catalog.CapabilitiesOf(entry.HookID);
            Check(rule.Name, entry.HookID, CONDITION_MEMBER_NAME, entry.Condition.RequiredCapabilities, provided, violations);
            Check(rule.Name, entry.HookID, EFFECT_MEMBER_NAME, entry.Effect.RequiredCapabilities, provided, violations);
        }

        return violations;
    }

    /// <summary>
    /// #267 — the AUTHORING check: everything <see cref="Validate"/> covers, plus the whole-unit-ability
    /// ownership gate (<see cref="CheckUnitWideSelfEffectGate"/>) and, since #428, a refusal of the legacy
    /// <c>allModelsHaveThisRule</c> kind (<see cref="CheckNoLegacyAllModelsKind"/>), and since #422 of the
    /// legacy <c>reduceImpactDicePerModel</c> effect (<see cref="CheckNoLegacyImpactReduction"/>).
    ///
    /// <para>Deliberately separate from <see cref="Validate"/>, which is the army-LOAD gate and hard-fails
    /// the whole load. Supplement definitions travel inside saved <c>.fdgarmy</c> files, so folding the new
    /// check into the load gate would make every army file exported before this change fail to open. New
    /// data cannot get past this one: it runs at supplement validation, at book-embed time, and over the
    /// core catalog + shipped supplement in the test suite.</para>
    /// </summary>
    public IReadOnlyList<RuleViolation> ValidateAuthoring(SpecialRuleDefinition rule)
    {
        var violations = new List<RuleViolation>(Validate(rule));

        foreach (HookEntry entry in rule.Passive)
        {
            // A passive entry's effect applies to the bearer, so it is always "self-targeted".
            CheckUnitWideSelfEffectGate(rule, entry.HookID, entry.Effect, entry.Condition,
                targetsSelf: true, CONDITION_MEMBER_NAME, violations);
            CheckNoLegacyAllModelsKind(rule, entry.HookID, entry.Condition, CONDITION_MEMBER_NAME, violations);
            CheckNoLegacyImpactReduction(rule, entry.HookID, entry.Effect, EFFECT_MEMBER_NAME, violations);
        }

        CheckCannotBeMovedAlsoHoldsTheUnit(rule, violations);

        foreach (ActivatedAbility ability in rule.Activated)
        {
            CheckUnitWideSelfEffectGate(rule, ability.TriggerHook, ability.Effect, ability.AvailableWhen,
                ability.TargetSelector.TargetAffinity == ETargetAffinity.Self,
                AVAILABLE_WHEN_MEMBER_NAME, violations);
            CheckNoLegacyAllModelsKind(rule, ability.TriggerHook, ability.AvailableWhen,
                AVAILABLE_WHEN_MEMBER_NAME, violations);
            CheckNoLegacyImpactReduction(rule, ability.TriggerHook, ability.Effect, EFFECT_MEMBER_NAME,
                violations);
        }

        return violations;
    }

    private static void Check(string ruleName, EHookID hook, string member,
        IReadOnlyCollection<Type> required, IReadOnlyCollection<Type> provided, List<RuleViolation> violations)
    {
        foreach (Type capability in required)
        {
            if (provided.Contains(capability) == false)
            {
                violations.Add(new RuleViolation(ruleName, hook, member, capability));
            }
        }
    }

    // #183 — a unit-scoped rule with a Subject-seat entry at a defensive attack-interaction hook must gate
    // its condition on rule ownership (weapon-scoped rules ride their weapon and are exempt; the gate is
    // meaningless per-weapon). Enforced here so both the catalog (via RuleFireLint) and any
    // embedded/imported supplement rule (via army-load + BookRuleSupplement) reject an ungated one. This is
    // the army-LOAD gate, so it accepts the legacy allModelsHaveThisRule kind (a MostModelsHaveThisRule).
    private static void CheckOwnershipGate(SpecialRuleDefinition rule, HookEntry entry,
        List<RuleViolation> violations)
    {
        if (rule.Scope != ERuleScope.Unit
            || entry.Seat != ERuleSeat.Subject
            || !OwnershipGatedSubjectHooks.Contains(entry.HookID)
            || GatesOnRuleOwnership(entry.Condition))
        {
            return;
        }

        violations.Add(new RuleViolation(rule.Name, entry.HookID, CONDITION_MEMBER_NAME, MissingCapability: null,
            "a unit-scoped defensive rule firing at the Subject seat must gate its condition on " +
            "MostModelsHaveThisRule - RAW, the unit benefits only if most of its models have the rule, and " +
            "per-model dispatch would otherwise let a lone joined hero's copy fire for the whole unit"));
    }

    // #267 — a Unit-scoped rule that repositions or re-activates the WHOLE bearer unit must gate on rule
    // ownership (MostModelsHaveThisRule since #428; EveryModelHasThisRule where the 3.6 text keeps "all
    // models"). The rulebook convention is that a unit-wide ability works only if most of the unit has it,
    // and per-model dispatch means a single joined hero carrying Teleport would otherwise let the entire
    // unit teleport. This is the activated-ability sibling of the #183 defensive-rule gate above, which only
    // covers passive Subject-seat entries and so never saw Teleport / Fanatic / Wolfborn.
    private static void CheckUnitWideSelfEffectGate(SpecialRuleDefinition rule, EHookID hook, Effect effect,
        Condition condition, bool targetsSelf, string member, List<RuleViolation> violations)
    {
        if (rule.Scope != ERuleScope.Unit
            || !targetsSelf
            || !IsWholeUnitSelfEffect(effect, hook)
            || GatesOnRuleOwnership(condition))
        {
            return;
        }

        violations.Add(new RuleViolation(rule.Name, hook, member, MissingCapability: null,
            "a rule that repositions or re-activates the WHOLE bearer unit must gate on " +
            "MostModelsHaveThisRule - RAW the unit gets the ability only if most of its models have it, and " +
            "per-model dispatch would otherwise let one joined hero's copy move or reactivate the entire unit"));
    }

    // #477 — Effect.CannotBeMoved answers only "may anything move this unit" (forced moves, pile-in, consolidation,
    // repositions); the unit's OWN Advance / Rush / Charge / Teleport / Embark are closed by RestrictActions, which
    // ChooseActionStage reads. A rule authoring the first without the second would refuse every forced move yet still
    // let the unit walk - "may not move" half-done. So new data must pair it with a RestrictActions that allows no
    // moving action (Immobile: [Hold]). Authoring-only, like the checks around it.
    private static void CheckCannotBeMovedAlsoHoldsTheUnit(SpecialRuleDefinition rule, List<RuleViolation> violations)
    {
        HookEntry? cannotBeMoved = rule.Passive.FirstOrDefault(entry => entry.Effect is Effect.CannotBeMoved);
        if (cannotBeMoved == null) return;

        bool holdsTheUnit = rule.Passive.Any(entry => entry.HookID == EHookID.Activation_OnActionChoice
            && entry.Effect is Effect.RestrictActions restrict
            && !restrict.Allowed.Any(action => action is EActionType.Advance or EActionType.Rush or EActionType.Charge));
        if (holdsTheUnit) return;

        violations.Add(new RuleViolation(rule.Name, cannotBeMoved.HookID, EFFECT_MEMBER_NAME, MissingCapability: null,
            "'cannotBeMoved' stops forced moves only - pair it with a 'restrictActions' entry at " +
            "Activation_OnActionChoice that allows no Advance, Rush or Charge (Immobile: [Hold]), or the unit can " +
            "still move itself"));
    }

    // #428 — the legacy "allModelsHaveThisRule" kind loads (old army files embed it, and it means
    // MostModelsHaveThisRule), but new data must say what it means: mostModelsHaveThisRule, or
    // everyModelHasThisRule for a rule whose 3.6 text keeps "all models". Authoring-only, like the #267 check,
    // so the old files that still carry the kind keep opening.
    private static void CheckNoLegacyAllModelsKind(SpecialRuleDefinition rule, EHookID hook, Condition condition,
        string member, List<RuleViolation> violations)
    {
        if (!ContainsLegacyAllModelsKind(condition))
        {
            return;
        }

        violations.Add(new RuleViolation(rule.Name, hook, member, MissingCapability: null,
            "uses the legacy 'allModelsHaveThisRule' condition kind, which OPR 3.6 data reads as " +
            "'mostModelsHaveThisRule' - write 'mostModelsHaveThisRule', or 'everyModelHasThisRule' if the 3.6 " +
            "rule text still says 'all models'"));
    }

    // #422 — 3.5 Counter's impact facet ("reduceImpactDicePerModel") loads, as a no-op, because old army files
    // and the not-yet-rebaked books embed it in "Counter in Melee". 3.6 moved that facet to Brace(X), so new
    // data must say cancelImpactDice under a Brace rule instead. Authoring-only, like the check above.
    private static void CheckNoLegacyImpactReduction(SpecialRuleDefinition rule, EHookID hook, Effect effect,
        string member, List<RuleViolation> violations)
    {
        if (effect is not Effect.LegacyReduceImpactDicePerModel)
        {
            return;
        }

        violations.Add(new RuleViolation(rule.Name, hook, member, MissingCapability: null,
            "uses the legacy 'reduceImpactDicePerModel' effect, 3.5 Counter's impact facet, which does nothing " +
            "since OPR 3.6 - Counter only strikes first now; author the reduction as Brace(X) " +
            "('cancelImpactDice')"));
    }

    private static bool ContainsLegacyAllModelsKind(Condition condition) => condition switch
    {
        Condition.LegacyAllModelsHaveThisRule => true,
        Condition.And and => ContainsLegacyAllModelsKind(and.Left) || ContainsLegacyAllModelsKind(and.Right),
        Condition.Or or => ContainsLegacyAllModelsKind(or.Left) || ContainsLegacyAllModelsKind(or.Right),
        Condition.Not not => ContainsLegacyAllModelsKind(not.Inner),
        _ => false,
    };

    // The effects that move or re-activate every model of the bearer unit at once.
    private static bool IsWholeUnitSelfEffect(Effect effect, EHookID hook) => effect switch
    {
        Effect.Teleport => true,
        Effect.RepositionAtActivation => true,
        Effect.RepositionOnDeploy => true,
        Effect.Reactivate => true,
        // TriggeredMove is shared with the Harassing family (a 3-6" nudge after shooting or being attacked),
        // which is a different class of rule and out of scope here. Only the pre-game Scout/Vanguard
        // reposition - a self-targeted triggered move at the deploy hook - is covered.
        Effect.TriggeredMove => hook == EHookID.Deployment_OnUnitDeployed,
        _ => false,
    };

    // True if a rule-ownership gate appears in a CONJUNCTIVE position (top-level or inside an And chain), so
    // it actually gates. Under an Or/Not it wouldn't, so those don't count. MostModelsHaveThisRule matches its
    // legacy-kind subtype too; EveryModelHasThisRule is the stricter gate and satisfies the requirement.
    private static bool GatesOnRuleOwnership(Condition condition) => condition switch
    {
        Condition.MostModelsHaveThisRule => true,
        Condition.EveryModelHasThisRule => true,
        Condition.And and => GatesOnRuleOwnership(and.Left) || GatesOnRuleOwnership(and.Right),
        _ => false,
    };
}