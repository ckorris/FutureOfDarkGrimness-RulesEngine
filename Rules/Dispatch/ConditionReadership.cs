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
/// Used by <c>ChooseRangedAttackStage</c>, <c>ChooseMeleeDefenderStage</c>, <c>MovementStage</c> (the charge preview),
/// <c>CombatActionContext</c> (the charge line) and the Combat Calculator to say, in the log and on the requests, which
/// rules care that a target is (or is not) the closest valid one - so the line appears only for units it concerns, and
/// (#480 review) only for the attack kind the rule can apply to. <see cref="TokenReadership"/> keeps its own early-exit walk (it runs per frame for the token chips).
/// </para>
/// </summary>
public static class ConditionReadership
{
    /// <summary>The display names (requested name, else the definition's) of the rules that read a
    /// <see cref="Condition.AttackingClosestValidTarget"/>, in walk order, without repeats. Empty when none.
    /// <paramref name="melee"/>: the attack kind the question is about - true for a charge, false for a shot, null for
    /// either (see <see cref="Readers"/>): a shooting-only rule (Brutal Gunner, Targeting Visor, Buccaneer:
    /// <c>and(not(isMelee), attackingClosestValidTarget, ...)</c>) is not a reader of a charge, and the Enhanced Gunner
    /// complements (<c>not(and(not(isMelee), closest))</c>, always true in melee) are not either.
    /// <paramref name="includeUnpickedOptions"/>: see <see cref="Readers"/>.</summary>
    public static IReadOnlyList<string> ClosestTargetReaders(IUnit unit, IRuleResolver? resolver, bool? melee,
        bool includeUnpickedOptions = false) =>
        Readers(unit, condition => condition is Condition.AttackingClosestValidTarget, resolver, includeUnpickedOptions,
            melee);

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
    /// Every production caller asks for what applies now (false): the log, the targeting / defender / move requests and
    /// the Combat Calculator, which makes no activation pick and so offers its tick only for what a held rule or a made
    /// pick reads (#480 D13). True asks what a pick COULD make relevant - kept for a future pick input, pinned by
    /// <c>ShootChargeTarget361ConditionTests</c>, unused today.</item>
    /// <item>with a known attack kind (<paramref name="melee"/> true for a charge / melee swing, false for a shot), a rule
    /// is named only when its condition still depends on the leaf once that kind is known: every
    /// <see cref="Condition.IsMelee"/> leaf (and, for a shot, every <see cref="Condition.IsCharging"/> leaf - a shot is
    /// never a charge) is replaced by its value and the tree simplified (<see cref="UnderKind"/>); a rule whose matching
    /// leaves all fold away cannot be affected by the fact on that kind of attack. Null asks about either kind (the
    /// leaf anywhere).</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<string> Readers(IUnit unit, Func<Condition, bool> isLeaf, IRuleResolver? resolver,
        bool includeUnpickedOptions = false, bool? melee = null)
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
            foreach (HookEntry hook in definition.Passive) reads |= Reads(hook.Condition, isLeaf, melee);
            foreach (ActivatedAbility ability in definition.Activated) reads |= Reads(ability.AvailableWhen, isLeaf, melee);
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

    private static bool Reads(Condition condition, Func<Condition, bool> isLeaf, bool? melee)
    {
        if (!Contains(condition, isLeaf)) return false;
        if (melee is not bool known) return true;
        (bool? constant, Condition? residual) = UnderKind(condition, known);
        return constant == null && Contains(residual!, isLeaf);
    }

    /// <summary>
    /// <paramref name="condition"/> with the attack kind known: <see cref="Condition.IsMelee"/> replaced by
    /// <paramref name="melee"/> (and <see cref="Condition.IsCharging"/> by false when the attack is a shot), then
    /// simplified by constant propagation through <c>and</c> / <c>or</c> / <c>not</c>. Either a constant (the condition
    /// is decided by the kind alone) or the residual tree of what is still unknown. Every other leaf is opaque.
    /// </summary>
    internal static (bool? Constant, Condition? Residual) UnderKind(Condition condition, bool melee)
    {
        switch (condition)
        {
            case Condition.IsMelee:
                return (melee, null);
            case Condition.IsCharging when !melee:
                return (false, null);
            case Condition.Not not:
            {
                (bool? c, Condition? r) = UnderKind(not.Inner, melee);
                return c is bool value ? (!value, null) : (null, r is Condition.Not inner ? inner.Inner : new Condition.Not(r!));
            }
            case Condition.And and:
            {
                (bool? lc, Condition? lr) = UnderKind(and.Left, melee);
                if (lc == false) return (false, null);
                (bool? rc, Condition? rr) = UnderKind(and.Right, melee);
                if (rc == false) return (false, null);
                if (lc == true) return rc == true ? (true, null) : (null, rr);
                return rc == true ? (null, lr) : (null, new Condition.And(lr!, rr!));
            }
            case Condition.Or or:
            {
                (bool? lc, Condition? lr) = UnderKind(or.Left, melee);
                if (lc == true) return (true, null);
                (bool? rc, Condition? rr) = UnderKind(or.Right, melee);
                if (rc == true) return (true, null);
                if (lc == false) return rc == false ? (false, null) : (null, rr);
                return rc == false ? (null, lr) : (null, new Condition.Or(lr!, rr!));
            }
            default:
                return (null, condition);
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
