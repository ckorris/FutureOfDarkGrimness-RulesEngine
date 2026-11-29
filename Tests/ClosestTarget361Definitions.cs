using FDG.Rules.Definitions;
using FDG.Rules.Foundation;

namespace FDG.Tests
{
    // #478 - the OPR 3.6.1 "closest valid target" family as authored in FdgRaylib/Assets/Books/GdfRuleSupplement.json and
    // AofRuleSupplement.json: the offensive half of #432's family, their #433 Enhanced complements, the Versatile picks'
    // helpers, and the reworked Targeting Visor / Buccaneer with the new Brutal Gunner pair. 3.6.1 replaced "shoots/charges
    // enemies over 9"/6" away" with "shoots/charges the closest valid target", read as attackingClosestValidTarget - an
    // engine decision carried on the attack (IHasShootChargeTarget; plan D3). Hand-built because the engine suite cannot
    // read the app's supplements (the RangeConditional36Definitions convention); the app-side
    // RangeConditional36ShippedDataTests / Enhanced36ShippedDataTests / GdfSweep36ShippedDataTests / AofSweep36ShippedDataTests
    // assert the authored JSON is exactly these entries with the 3.6.1 text. One shape per family; the siblings named in
    // each comment share it entry for entry.
    //
    // The 3.6.0 shapes (attackingFromOver {9, 6}; Targeting Visor's "+1 to hit over 9"") stay in RangeConditional36Definitions
    // / Enhanced36Definitions as the LEGACY copies: every shipped .fdgbook embeds them until the #481 re-bake, and 3.6.0
    // .fdgarmy files keep them for good.
    internal static class ClosestTarget361Definitions
    {
        public static Condition Closest => new Condition.AttackingClosestValidTarget();
        public static Condition NotClosest => new Condition.Not(Closest);
        private static Condition NotSpell => new Condition.IsNotSpell();
        private static Condition Shooting => new Condition.Not(new Condition.IsMelee());
        private static Condition Six => new Condition.UnmodifiedRollEquals(6);
        private static Condition Has(string x) => new Condition.UnitHasRule(x);
        private static Condition And(Condition l, Condition r) => new Condition.And(l, r);

        // The 3.6.1 book texts (ASCII).
        public const string ExtraHitText =
            "When this model shoots/charges the closest valid target, unmodified result of 6 to hit deal 1 extra hit " +
            "(only the original hit counts as a 6 for special rules).";
        public const string ApText = "When this model shoots/charges the closest valid target, its weapons get AP(+1).";
        public const string ExtraWoundText =
            "When this model shoots/charges the closest valid target, unmodified results of 1 to block hits from weapons " +
            "deal 1 extra wound.";
        public const string PickText =
            "When this unit is activated, pick one effect: until the end of the activation, when shooting/charging the " +
            "closest valid target, all models with this rule in it either get AP(+1) on their weapons or get +1 to hit " +
            "rolls.";
        /// <summary>Brutal Gunner; 3.6.1's Targeting Visor and Buccaneer print the same text (their effect changed).</summary>
        public const string GunnerText =
            "When this model shoots the closest valid target, unmodified result of 6 to hit deal 1 extra hit (only the " +
            "original hit counts as a 6 for special rules).";
        // Engine-authored helper texts for the Versatile picks (the books print none).
        public const string PiercingHelperText = "AP(+1) when shooting/charging the closest valid target, for this activation.";
        public const string PrecisionHelperText =
            "+1 to hit rolls when shooting/charging the closest valid target, for this activation.";

        public static string EnhancedExtraHitText(string x) =>
            $"If this model has {x}, the target always takes hits on unmodified hit results of 6 from {x} (instead of only " +
            "when shooting/charging the closest valid target).";
        public static string EnhancedExtraWoundText(string x) =>
            $"If this model has {x}, enemies always take wounds on unmodified results of 1 to block from {x} (instead of " +
            "only when shooting/charging the closest valid target).";
        public static string EnhancedApText(string x) =>
            $"If this model has {x}, it always gets AP(+1) from {x} (instead of only when shooting/charging the closest " +
            "valid target).";
        public static string EnhancedPickText(string x) =>
            $"If this model has {x}, it always gets either AP(+1) or +1 to hit rolls from {x} (instead of only when " +
            "shooting/charging the closest valid target).";
        public static string EnhancedGunnerText(string x) =>
            $"If this model has {x}, the target always takes hits on unmodified hit results of 6 from {x} (instead of only " +
            "when shooting the closest valid target).";

        private static SpecialRuleDefinition Unit(string name, string description, params HookEntry[] passive) =>
            new(name, passive, System.Array.Empty<ActivatedAbility>(), ERuleScope.Unit,
                Valence: EValence.Positive, Description: description);

        // --- the base rules (Actor seat) ------------------------------------------------------------------------

        /// <summary>Brutal; also Devout, Ferocious, Lucky.</summary>
        public static SpecialRuleDefinition ExtraHit(string name = "Brutal") => Unit(name, ExtraHitText,
            new HookEntry(EHookID.Shooting_OnHitRollComplete, And(Closest, Six),
                new Effect.AddExtraHit(OnRollValue: 6, Count: 1), ELifetime.ThisAttack));

        /// <summary>Havocbound; also Piercing Warrior.</summary>
        public static SpecialRuleDefinition ApPlusOne(string name = "Havocbound", string description = ApText) =>
            Unit(name, description,
                new HookEntry(EHookID.Shooting_OnHitRollComplete, Closest,
                    new Effect.RollModifier(ERollKind.Save, -1), ELifetime.ThisAttack));

        /// <summary>Infected; also Violent, Warbound, Destroyer. Weapon scope ("hits from weapons", #432 D10).</summary>
        public static SpecialRuleDefinition ExtraWound(string name = "Infected") => new(name,
            new[]
            {
                new HookEntry(EHookID.Shooting_OnSaveRollComplete, Closest,
                    new Effect.AddExtraWound(OnRollValue: 1, Count: 1), ELifetime.ThisAttack),
            },
            System.Array.Empty<ActivatedAbility>(), ERuleScope.Weapon, Valence: EValence.Positive,
            Description: ExtraWoundText);

        /// <summary>Versatile Warrior; also Watchborn, Vinci Tech (same text, same two helpers).</summary>
        public static SpecialRuleDefinition Pick(string name = "Versatile Warrior") => new(name,
            System.Array.Empty<HookEntry>(),
            new[]
            {
                SelfPick($"{name} (Piercing)", "AP(+1)"),
                SelfPick($"{name} (Precision)", "+1 to hit"),
            },
            ERuleScope.Unit, Valence: EValence.Positive, Description: PickText);

        public static SpecialRuleDefinition PickPiercing(string name = "Versatile Warrior") =>
            ApPlusOne($"{name} (Piercing)", PiercingHelperText);

        public static SpecialRuleDefinition PickPrecision(string name = "Versatile Warrior") =>
            Unit($"{name} (Precision)", PrecisionHelperText,
                new HookEntry(EHookID.Shooting_OnHitRollModifier, Closest,
                    new Effect.RollModifier(ERollKind.Hit, +1), ELifetime.ThisAttack));

        /// <summary>Brutal Gunner; also Targeting Visor (GDF DAO Union), Buccaneer (AoF Sky-City Dwarves). Shooting only.</summary>
        public static SpecialRuleDefinition Gunner(string name = "Brutal Gunner") => Unit(name, GunnerText,
            new HookEntry(EHookID.Shooting_OnHitRollComplete, And(Shooting, And(Closest, Six)),
                new Effect.AddExtraHit(OnRollValue: 6, Count: 1), ELifetime.ThisAttack));

        private static ActivatedAbility SelfPick(string granted, string label) =>
            new(EHookID.Activation_OnActivationStart, new Cost.OncePerActivation(),
                new TargetSelector(RangeInches: 0f, MinCount: 1, MaxCount: 1, ETargetAffinity.Self,
                    RequireLineOfSight: false),
                new Effect.AddRule(granted, ELifetime.ThisActivation),
                new Condition.Always(),
                Label: label);

        // --- the Enhanced complements: the base's effect under the COMPLEMENT of its gate ------------------------
        // (#433 Option B: the base is never edited; not(closest) and closest are disjoint, so base + Enhanced never stack.
        // "Always" covers every non-spell attack the base misses - a farther shot or charge, a strike-back, an ability's
        // hits - exactly as the 3.6.0 not(attackingFromOver) arms did (#478 D7).)

        /// <summary>Enhanced Brutal; also Devout, Ferocious, Lucky.</summary>
        public static SpecialRuleDefinition EnhancedExtraHit(string x = "Brutal") => Unit($"Enhanced {x}",
            EnhancedExtraHitText(x),
            new HookEntry(EHookID.Shooting_OnHitRollComplete, And(Has(x), And(And(NotClosest, NotSpell), Six)),
                new Effect.AddExtraHit(OnRollValue: 6, Count: 1), ELifetime.ThisAttack));

        /// <summary>Enhanced Havocbound; also Piercing Warrior.</summary>
        public static SpecialRuleDefinition EnhancedApPlusOne(string x = "Havocbound") => Unit($"Enhanced {x}",
            EnhancedApText(x),
            new HookEntry(EHookID.Shooting_OnHitRollComplete, And(Has(x), And(NotClosest, NotSpell)),
                new Effect.RollModifier(ERollKind.Save, -1), ELifetime.ThisAttack));

        /// <summary>Enhanced Infected; also Violent, Warbound, Destroyer. Unit scope (#433 D10).</summary>
        public static SpecialRuleDefinition EnhancedExtraWound(string x = "Infected") => Unit($"Enhanced {x}",
            EnhancedExtraWoundText(x),
            new HookEntry(EHookID.Shooting_OnSaveRollComplete, And(Has(x), And(NotClosest, NotSpell)),
                new Effect.AddExtraWound(OnRollValue: 1, Count: 1), ELifetime.ThisAttack));

        /// <summary>Enhanced Versatile Warrior; also Watchborn, Vinci Tech: one entry per pick helper.</summary>
        public static SpecialRuleDefinition EnhancedPick(string x = "Versatile Warrior") => Unit($"Enhanced {x}",
            EnhancedPickText(x),
            new HookEntry(EHookID.Shooting_OnHitRollComplete,
                And(Has($"{x} (Piercing)"), And(NotClosest, NotSpell)),
                new Effect.RollModifier(ERollKind.Save, -1), ELifetime.ThisAttack),
            new HookEntry(EHookID.Shooting_OnHitRollModifier, And(Has($"{x} (Precision)"), NotClosest),
                new Effect.RollModifier(ERollKind.Hit, +1), ELifetime.ThisAttack));

        /// <summary>Enhanced Brutal Gunner; also Targeting Visor, Buccaneer. "Always" removes the base's whole condition
        /// (#433 D5's reading kept): melee hits and farther shots alike; never a spell's.</summary>
        public static SpecialRuleDefinition EnhancedGunner(string x = "Brutal Gunner") => Unit($"Enhanced {x}",
            EnhancedGunnerText(x),
            new HookEntry(EHookID.Shooting_OnHitRollComplete,
                And(Has(x), And(And(new Condition.Not(And(Shooting, Closest)), NotSpell), Six)),
                new Effect.AddExtraHit(OnRollValue: 6, Count: 1), ELifetime.ThisAttack));
    }
}
