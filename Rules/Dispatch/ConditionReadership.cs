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
    /// <see cref="Condition.AttackingClosestValidTarget"/>, in walk order, without repeats. Empty when none.
    /// <paramref name="includeUnpickedOptions"/>: see <see cref="Readers"/>.</summary>
    public static IReadOnlyList<string> ClosestTargetReaders(IUnit unit, IRuleResolver? resolver,
        bool includeUnpickedOptions = false) =>
        Readers(unit, condition => condition is Condition.AttackingClosestValidTarget, resolver, includeUnpickedOptions);

    /// <summary>
    /// The rules of <paramref name="unit"/> (see the type summary for "of") whose conditions contain a leaf matching
    /// <paramref name="isLeaf"/> - and that can actually apply to it now (#478 correction 0d, so "read by ..." is
    /// truthful):
    /// <list type="bullet">
    /// <item>an Enhanced rule whose base the unit does not hold is inert and is not named (its
    /// <see cref="EnhancedRuleGate.GateRuleNames"/> - "Enhanced Brutal" on a unit without Brutal);</item>
    /// <item>a rule reached only as an UNPICKED option of a self-targeted pick (<see cref="Effect.AddRule"/> on an
    /// activated ability: the Versatile Warrior / Watchborn helpers) is named only when
    /// <paramref name="includeUnpickedOptions"/> - a pick that was made is a RuleGrant token and is named either way.
    /// The log and the targeting request ask for what applies now (false); the Combat Calculator, which offers an input a
    /// pick could make relevant, asks for what could (true).</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<string> Readers(IUnit unit, Func<Condition, bool> isLeaf, IRuleResolver? resolver,
        bool includeUnpickedOptions = false)
    {
        var candidates = new List<(string Name, SpecialRuleDefinition Definition)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Granted names already walked, per kind: a name first met as an unpicked option is walked again once a grant
        // token shows it was picked.
        var visitedHeld = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visitedOption = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Every rule the unit holds (attached, granted, an aura's) - what an Enhanced gate is checked against.
        var heldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var heldDefinitions = new List<SpecialRuleDefinition>();

        void Rules(IReadOnlyList<ResolvedRule> rules)
        {
            foreach (ResolvedRule rule in rules)
            {
                Definition(string.IsNullOrEmpty(rule.RequestedName) ? rule.Definition.Name : rule.RequestedName,
                    rule.Definition, held: true);
            }
        }

        void Grants(ITokenContainer tokens)
        {
            if (resolver == null) return;
            foreach (Token grant in tokens.GetAllTokens(TokenType.RuleGrant))
            {
                if (grant.Payload is TokenPayload.RuleGrant payload) Granted(payload.RuleName, held: true);
            }
        }

        void Granted(string ruleName, bool held)
        {
            if (resolver == null || !(held ? visitedHeld : visitedOption).Add(ruleName)) return;
            if (resolver.TryResolve(ruleName, out ResolvedRule resolved)) Definition(ruleName, resolved.Definition, held);
        }

        void Definition(string name, SpecialRuleDefinition definition, bool held)
        {
            if (held)
            {
                heldNames.Add(name);
                heldNames.Add(definition.Name);
                heldDefinitions.Add(definition);
            }
            bool reads = false;
            foreach (HookEntry hook in definition.Passive) reads |= Contains(hook.Condition, isLeaf);
            foreach (ActivatedAbility ability in definition.Activated) reads |= Contains(ability.AvailableWhen, isLeaf);
            if (reads && (held || includeUnpickedOptions) && seen.Add(name)) candidates.Add((name, definition));

            if (resolver == null) return;
            foreach (HookEntry hook in definition.Passive)
            {
                if (hook.Effect is Effect.Aura aura) Granted(aura.RuleName, held);
            }
            foreach (ActivatedAbility ability in definition.Activated)
            {
                if (ability.Effect is Effect.AddRule add && ability.TargetSelector.TargetAffinity == ETargetAffinity.Self)
                {
                    Granted(add.RuleName, held: false); // an option until picked; a pick is a RuleGrant token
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

        var names = new List<string>(candidates.Count);
        foreach ((string name, SpecialRuleDefinition definition) in candidates)
        {
            IReadOnlyList<string> gates = EnhancedRuleGate.GateRuleNames(definition);
            if (gates.Count > 0 && !AnyHeld(gates)) continue; // inert: its base is not on the unit
            names.Add(name);
        }
        return names;

        bool AnyHeld(IReadOnlyList<string> gates)
        {
            foreach (string gate in gates)
            {
                if (heldNames.Contains(gate)) return true;
                // A one-activation helper gate (Enhanced Watchborn on "Watchborn (Precision)"): an unpicked option of a
                // held rule counts only when options are asked for.
                if (includeUnpickedOptions && EnhancedRuleGate.GrantingRule(gate, heldDefinitions) != null) return true;
            }
            return false;
        }
    }

    private static bool Contains(Condition condition, Func<Condition, bool> isLeaf) => condition switch
    {
        Condition.Not not => Contains(not.Inner, isLeaf),
        Condition.And and => Contains(and.Left, isLeaf) || Contains(and.Right, isLeaf),
        Condition.Or or => Contains(or.Left, isLeaf) || Contains(or.Right, isLeaf),
        _ => isLeaf(condition),
    };
}
