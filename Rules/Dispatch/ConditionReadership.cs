using System;
using System.Collections.Generic;
using FDG.Rules.Definitions;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;

namespace FDG.Rules.Dispatch;

/// <summary>
/// #478: "which of this unit's rules READ a given kind of condition?" - the names, for player-facing text. The walk is
/// <see cref="TokenReadership"/>'s (#308 / #479) generalised to any condition leaf: the rules attached to the unit, its
/// models and their weapons, plus (with a resolver) the rules it holds BY GRANT - RuleGrant tokens on the unit or a
/// model, an <see cref="Effect.Aura"/>, a self-targeted <see cref="Effect.AddRule"/> pick - each granted name resolved
/// once. Conditions only (passive hooks and activated abilities' availability gates), any polarity: an Enhanced
/// complement's <c>not(...)</c> reads the fact as much as its base does.
/// <para>
/// Used by <c>ChooseRangedAttackStage</c> and <c>CombatActionContext</c> to say, in the log and on the targeting request,
/// which rules care that a target is (or is not) the closest valid one - so the line appears only for units it
/// concerns. <see cref="TokenReadership"/> keeps its own early-exit walk (it runs per frame for the token chips).
/// </para>
/// </summary>
public static class ConditionReadership
{
    /// <summary>The display names (requested name, else the definition's) of the rules that read a
    /// <see cref="Condition.AttackingClosestValidTarget"/>, in walk order, without repeats. Empty when none.</summary>
    public static IReadOnlyList<string> ClosestTargetReaders(IUnit unit, IRuleResolver? resolver) =>
        Readers(unit, condition => condition is Condition.AttackingClosestValidTarget, resolver);

    /// <summary>The rules of <paramref name="unit"/> (see the type summary for "of") whose conditions contain a leaf
    /// matching <paramref name="isLeaf"/>.</summary>
    public static IReadOnlyList<string> Readers(IUnit unit, Func<Condition, bool> isLeaf, IRuleResolver? resolver)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Rules(IReadOnlyList<ResolvedRule> rules)
        {
            foreach (ResolvedRule rule in rules)
            {
                Definition(string.IsNullOrEmpty(rule.RequestedName) ? rule.Definition.Name : rule.RequestedName,
                    rule.Definition);
            }
        }

        void Grants(ITokenContainer tokens)
        {
            if (resolver == null) return;
            foreach (Token grant in tokens.GetAllTokens(TokenType.RuleGrant))
            {
                if (grant.Payload is TokenPayload.RuleGrant payload) Granted(payload.RuleName);
            }
        }

        void Granted(string ruleName)
        {
            if (resolver == null || !visited.Add(ruleName)) return;
            if (resolver.TryResolve(ruleName, out ResolvedRule resolved)) Definition(ruleName, resolved.Definition);
        }

        void Definition(string name, SpecialRuleDefinition definition)
        {
            bool reads = false;
            foreach (HookEntry hook in definition.Passive) reads |= Contains(hook.Condition, isLeaf);
            foreach (ActivatedAbility ability in definition.Activated) reads |= Contains(ability.AvailableWhen, isLeaf);
            if (reads && seen.Add(name)) names.Add(name);

            if (resolver == null) return;
            foreach (HookEntry hook in definition.Passive)
            {
                if (hook.Effect is Effect.Aura aura) Granted(aura.RuleName);
            }
            foreach (ActivatedAbility ability in definition.Activated)
            {
                if (ability.Effect is Effect.AddRule add && ability.TargetSelector.TargetAffinity == ETargetAffinity.Self)
                {
                    Granted(add.RuleName);
                }
            }
        }

        Rules(unit.RuleDefinitions);
        Grants(unit.Tokens);
        foreach (IModel model in unit.Models)
        {
            Rules(model.RuleDefinitions);
            Grants(model.Tokens);
            foreach (Weapon weapon in model.Weapons) Rules(weapon.RuleDefinitions);
        }

        return names;
    }

    private static bool Contains(Condition condition, Func<Condition, bool> isLeaf) => condition switch
    {
        Condition.Not not => Contains(not.Inner, isLeaf),
        Condition.And and => Contains(and.Left, isLeaf) || Contains(and.Right, isLeaf),
        Condition.Or or => Contains(or.Left, isLeaf) || Contains(or.Right, isLeaf),
        _ => isLeaf(condition),
    };
}
