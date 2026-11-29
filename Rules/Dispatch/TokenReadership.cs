using System.Collections.Generic;
using FDG.Rules.Definitions;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;

namespace FDG.Rules.Dispatch;

/// <summary>
/// "Does anything this unit carries actually READ this token type?" — a static walk over the bearer's
/// attached rules (unit-level, per-model, and per-weapon), looking for a <see cref="Condition.TokenPresent"/>
/// naming the type anywhere in a hook's condition or an activated ability's availability gate.
///
/// <para>Exists for <see cref="Tokens.TokenDefinition.VisibleOnlyWhenRead"/> (#308): a bookkeeping token
/// that every unit gets stamped with is noise on the unit that has no rule caring about it, and genuine
/// information on the one that does. Rather than hard-coding "hide Moved", the catalog marks the type and
/// this decides per bearer — so a future book rule reading MovedThisRound lights the chip up for its unit
/// with no code change.</para>
///
/// <para>Deliberately CONDITIONS only, not effects. A rule that STAMPS or CLEARS a token is not a reader:
/// the movement stage stamps "Moved" on everything, and if that counted, nothing would ever be hidden.
/// What makes a token worth showing is that some rule's behaviour turns on it.</para>
/// </summary>
public static class TokenReadership
{
    /// <summary>
    /// Whether any rule attached to <paramref name="bearer"/>, its living-or-dead models, or their weapons
    /// tests <paramref name="type"/> in a condition. False for a null bearer — the caller cannot prove the
    /// token is unread, so callers treat that as "leave it visible".
    /// <para>#479: with a <paramref name="resolver"/> the walk also follows the rules the unit HOLDS BY GRANT - the
    /// <see cref="TokenType.RuleGrant"/> tokens on the unit and its models (an Aura's grant, a Buff's, a Versatile
    /// Defense pick) - and the rules its own rules grant it (an <see cref="Effect.Aura"/>, a self-targeted
    /// <see cref="Effect.AddRule"/>), so a unit that carries only "Melee Shrouding Aura" or "Versatile Defense" is
    /// seen to read MovedThisRound through the rule it is (or will be) granted. Without one (a bare evaluator) only
    /// the attached rules are walked, as before.</para>
    /// </summary>
    public static bool IsReadByAnyRule(IUnit? bearer, TokenType type, IRuleResolver? resolver = null)
    {
        if (bearer == null) return false;

        var visited = new HashSet<string>();
        if (AnyRuleReads(bearer.RuleDefinitions, type, resolver, visited)) return true;
        if (GrantsRead(bearer.Tokens, type, resolver, visited)) return true;

        foreach (IModel model in bearer.Models)
        {
            if (AnyRuleReads(model.RuleDefinitions, type, resolver, visited)) return true;
            if (GrantsRead(model.Tokens, type, resolver, visited)) return true;

            foreach (Weapon weapon in model.Weapons)
            {
                if (AnyRuleReads(weapon.RuleDefinitions, type, resolver, visited)) return true;
            }
        }

        return false;
    }

    private static bool AnyRuleReads(IReadOnlyList<ResolvedRule> rules, TokenType type, IRuleResolver? resolver,
        HashSet<string> visited)
    {
        foreach (ResolvedRule rule in rules)
        {
            if (DefinitionReads(rule.Definition, type, resolver, visited)) return true;
        }

        return false;
    }

    private static bool DefinitionReads(SpecialRuleDefinition definition, TokenType type, IRuleResolver? resolver,
        HashSet<string> visited)
    {
        foreach (HookEntry hook in definition.Passive)
        {
            if (Reads(hook.Condition, type)) return true;
        }

        foreach (ActivatedAbility ability in definition.Activated)
        {
            if (Reads(ability.AvailableWhen, type)) return true;
        }

        if (resolver == null) return false;

        // #479: the rules this one hands its own unit - an aura, a self-targeted grant (a "pick one effect" helper).
        foreach (HookEntry hook in definition.Passive)
        {
            if (hook.Effect is Effect.Aura aura && GrantedRuleReads(aura.RuleName, type, resolver, visited)) return true;
        }

        foreach (ActivatedAbility ability in definition.Activated)
        {
            if (ability.Effect is Effect.AddRule add
                && ability.TargetSelector.TargetAffinity == ETargetAffinity.Self
                && GrantedRuleReads(add.RuleName, type, resolver, visited)) return true;
        }

        return false;
    }

    private static bool GrantsRead(ITokenContainer tokens, TokenType type, IRuleResolver? resolver,
        HashSet<string> visited)
    {
        if (resolver == null) return false;

        foreach (Token grant in tokens.GetAllTokens(TokenType.RuleGrant))
        {
            if (grant.Payload is TokenPayload.RuleGrant payload
                && GrantedRuleReads(payload.RuleName, type, resolver, visited)) return true;
        }

        return false;
    }

    // Each granted name is resolved once per walk (an aura granting itself, or two models granting the same rule).
    private static bool GrantedRuleReads(string ruleName, TokenType type, IRuleResolver resolver,
        HashSet<string> visited) =>
        visited.Add(ruleName)
        && resolver.TryResolve(ruleName, out ResolvedRule resolved)
        && DefinitionReads(resolved.Definition, type, resolver, visited);

    // Recursive because the corpus wraps token tests in the boolean combinators - Mobile Artillery's
    // defensive arm is And(AttackedFromOverInches(9), Not(TokenPresent(MovedThisRound))), so a
    // top-level type check would miss every real use.
    private static bool Reads(Condition condition, TokenType type) => condition switch
    {
        Condition.TokenPresent present => present.TType == type,
        Condition.Not not              => Reads(not.Inner, type),
        Condition.And and              => Reads(and.Left, type) || Reads(and.Right, type),
        Condition.Or or                => Reads(or.Left, type) || Reads(or.Right, type),
        _                              => false,
    };
}
