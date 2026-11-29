using FDG.Rules.Definitions;
using FDG.Rules.Foundation;

namespace FDG.Tests
{
    // #479 - the OPR 3.6.1 "haven't activated and moved" family as authored in FdgRaylib/Assets/Books/GdfRuleSupplement.json
    // and AofRuleSupplement.json (the defensive, morale and range-debuff halves of #432's family, their #433 Enhanced
    // complements, and Versatile Defense's helpers). 3.6.1 replaced "from over 9"/6" away" with "as long as they haven't
    // activated and moved during their activation this round", read as Not(TokenPresent(MovedThisRound)) on the bearer
    // (plan D4 - the Artillery / Entrenched shape). Hand-built because the engine suite cannot read the app's supplements
    // (the RangeConditional36Definitions convention); the app-side RangeConditional36ShippedDataTests /
    // Enhanced36ShippedDataTests / GdfSweep36ShippedDataTests assert the authored JSON is exactly these entries with the
    // 3.6.1 text. One shape per family; the siblings named in each comment share it entry for entry.
    //
    // The 3.6.0 shapes (attackedFromOver {9, 6}) stay in RangeConditional36Definitions / Enhanced36Definitions as the
    // LEGACY copies: every shipped .fdgbook embeds them until the #481 re-bake, and 3.6.0 .fdgarmy files keep them for good.
    internal static class NotMoved361Definitions
    {
        public static Condition Moved => new Condition.TokenPresent(TokenType.MovedThisRound);
        public static Condition NotMoved => new Condition.Not(Moved);
        /// <summary>"Shooting/charging" (#433's reading kept): the attack is a shot or the charger's swing - false for a
        /// strike-back and for spell damage. #479 follow-up: a fact of the attack (<c>isShootingOrCharging</c>), no longer
        /// <c>attackedFromOver {0, 0}</c>, which missed a charge from base contact (a 0" activation-start gap).</summary>
        public static Condition ShotOrCharged => new Condition.IsShootingOrCharging();
        private static Condition MostModels => new Condition.MostModelsHaveThisRule();
        private static Condition Has(string x) => new Condition.UnitHasRule(x);
        private static Condition And(Condition l, Condition r) => new Condition.And(l, r);

        // The 3.6.1 book texts (ASCII; #436 D-whitespace normalises OPR's "rolls ." and the -1 family keeps OPR's own
        // "during their activation round", which its siblings print as "activation this round" - same meaning).
        public const string MinusHitText =
            "If most models in this unit have this rule, as long as they haven't activated and moved during their " +
            "activation round, enemy units shooting/charging them get -1 to hit rolls.";
        public const string PlusDefenseText =
            "If most models in this unit have this rule, as long as they haven't activated and moved during their " +
            "activation this round, they get +1 to Defense rolls.";
        public const string MoraleText =
            "If most models in this unit have this rule, as long as they haven't activated and moved during their " +
            "activation this round, they get +1 to Morale Test rolls.";
        public const string WardText =
            "When a unit where most models have this rule takes wounds, roll one die for each. If the wound was from a " +
            "spell, then it is ignored on a 2+. If the wound was not from a spell, and the models haven't activated and " +
            "moved during their activation this round, then it is ignored on a 6+ instead.";
        public const string ShroudText =
            "If most models in this unit have this rule, as long as they haven't activated and moved during their " +
            "activation this round, when they are targeted by an enemy unit for shooting/charging, the enemy unit gets " +
            "-4\"/-2\" range to a min. of 6\".";
        public const string VersatileDefenseText =
            "When a unit where most models have this rule is attacked, as long as they haven't activated and moved during " +
            "their activation this round, pick one effect: the unit either gets +1 to Defense rolls, or enemy units get " +
            "-1 to hit rolls against it. Note that you may pick a different effect each time the unit is attacked.";

        public static string EnhancedMinusHitText(string x) =>
            $"If most models in this unit have {x}, enemies attacking them always get -1 to hit rolls from {x} (instead " +
            "of only as long as they haven't activated and moved during their activation).";
        public static string EnhancedPlusDefenseText(string x) =>
            $"If most models in this unit have {x}, they always get +1 to Defense rolls from {x} (instead of only as long " +
            "as they haven't activated and moved during their activation).";
        public static string EnhancedMoraleText(string x) =>
            $"If most models in this unit have {x}, they always get +1 to Morale Test rolls from {x} (instead of only as " +
            "long as they haven't activated and moved during their activation).";
        public static string EnhancedWardText(string x) =>
            $"If most models in this unit have {x}, they always ignore shooting/charging wounds on rolls of 6+ from {x} " +
            "(instead of only as long as they haven't activated and moved during their activation).";
        public static string EnhancedShroudText(string x) =>
            $"If most models in this unit have {x}, enemy units shooting/charging it always get -4\"/-2\" range when " +
            $"targeting it from {x} (instead of only as long as they haven't activated and moved during their activation).";

        private static SpecialRuleDefinition Unit(string name, string description, params HookEntry[] passive) =>
            new(name, passive, System.Array.Empty<ActivatedAbility>(), ERuleScope.Unit,
                Valence: EValence.Positive, Description: description);

        // --- the base rules -------------------------------------------------------------------------------------

        /// <summary>Changebound; also Machine-Fog, Screened, Empyrean Spirit. "enemy units shooting/charging them get -1
        /// to hit rolls" - still only shooting and charging attacks (D2), now on the unmoved gate.</summary>
        public static SpecialRuleDefinition MinusHit(string name = "Changebound") => Unit(name, MinusHitText,
            new HookEntry(EHookID.Shooting_OnHitRollModifier, And(ShotOrCharged, And(NotMoved, MostModels)),
                new Effect.RollModifier(ERollKind.Hit, -1), ELifetime.ThisAttack, ERuleSeat.Subject));

        /// <summary>Guarded; also Sturdy. "they get +1 to Defense rolls" - every Defense roll, no shot/charged qualifier
        /// any more (D3).</summary>
        public static SpecialRuleDefinition PlusDefense(string name = "Guarded") => Unit(name, PlusDefenseText,
            new HookEntry(EHookID.Shooting_OnHitRollComplete, And(NotMoved, MostModels),
                new Effect.RollModifier(ERollKind.Save, +1), ELifetime.ThisAttack, ERuleSeat.Subject));

        /// <summary>Knightborn; also Warding, Angelic Blessing. Spell wounds on 2+ (unchanged); every other wound on 6+
        /// while unmoved - the arm now needs isNotSpell, which the 3.6.0 range gate gave it for free.</summary>
        public static SpecialRuleDefinition Ward(string name = "Knightborn") => Unit(name, WardText,
            new HookEntry(EHookID.Shooting_OnSaveRollComplete, And(new Condition.IsSpell(), MostModels),
                new Effect.IgnoreWoundOnRoll(MinRoll: 2), ELifetime.ThisAttack, ERuleSeat.Subject),
            new HookEntry(EHookID.Shooting_OnSaveRollComplete, And(new Condition.IsNotSpell(), And(NotMoved, MostModels)),
                new Effect.IgnoreWoundOnRoll(MinRoll: 6), ELifetime.ThisAttack, ERuleSeat.Subject));

        /// <summary>Hive Bond; also Hold the Line, Valiant. "+1 to Morale Test rolls" - every Morale Test the unit takes
        /// while unmoved (D4).</summary>
        public static SpecialRuleDefinition Morale(string name = "Hive Bond") => new(name,
            new[]
            {
                new HookEntry(EHookID.Morale_OnPreMoraleTest, And(NotMoved, MostModels),
                    new Effect.RollModifier(ERollKind.Morale, +1), ELifetime.ThisActivation),
            },
            System.Array.Empty<ActivatedAbility>(), ERuleScope.Unit, Valence: EValence.Positive,
            Description: MoraleText);

        /// <summary>Darkborn; also Shadowborn, Shrouded, Wild Veil. The range debuff gains the gate.</summary>
        public static SpecialRuleDefinition Shroud(string name = "Darkborn") => new(name,
            new[]
            {
                new HookEntry(EHookID.Shooting_OnRangeCheck, And(NotMoved, MostModels),
                    new Effect.RangeModifier(Delta: -4, MinResultInches: 6, ChargeDelta: -2),
                    ELifetime.ThisActivation, ERuleSeat.Subject),
            },
            System.Array.Empty<ActivatedAbility>(), ERuleScope.Unit, Valence: EValence.Positive,
            Description: ShroudText);

        /// <summary>Versatile Defense (Guard): the +1 to Defense pick, on the unmoved gate ("is attacked": no qualifier).</summary>
        public static SpecialRuleDefinition VersatileGuard() => Unit("Versatile Defense (Guard)",
            "+1 to Defense rolls, as long as they haven't activated and moved during their activation this round.",
            new HookEntry(EHookID.Shooting_OnHitRollComplete, And(NotMoved, MostModels),
                new Effect.RollModifier(ERollKind.Save, +1), ELifetime.ThisAttack, ERuleSeat.Subject));

        /// <summary>Versatile Defense (Evasion): the -1 to hit pick, on the unmoved gate.</summary>
        public static SpecialRuleDefinition VersatileEvasion() => Unit("Versatile Defense (Evasion)",
            "Enemy units attacking it get -1 to hit rolls, as long as they haven't activated and moved during their " +
            "activation this round.",
            new HookEntry(EHookID.Shooting_OnHitRollModifier, And(NotMoved, MostModels),
                new Effect.RollModifier(ERollKind.Hit, -1), ELifetime.ThisAttack, ERuleSeat.Subject));

        // --- the Enhanced complements: the base's effect under the COMPLEMENT of the base's gate --------------------
        // (#433 Option B: the base is never edited; the two gates are disjoint, so base + Enhanced never stack.)

        /// <summary>Enhanced Changebound; also Machine-Fog, Screened, Empyrean Spirit. "enemies attacking them always get
        /// -1" - every attack the base misses: one that is not a shot or a charge (a strike-back), or any attack once the
        /// unit has moved (D6).</summary>
        public static SpecialRuleDefinition EnhancedMinusHit(string x = "Changebound") => Unit($"Enhanced {x}",
            EnhancedMinusHitText(x),
            new HookEntry(EHookID.Shooting_OnHitRollModifier,
                And(Has(x), And(new Condition.Or(new Condition.Not(ShotOrCharged), Moved), MostModels)),
                new Effect.RollModifier(ERollKind.Hit, -1), ELifetime.ThisAttack, ERuleSeat.Subject));

        /// <summary>Enhanced Guarded; also Sturdy: the moved arm.</summary>
        public static SpecialRuleDefinition EnhancedPlusDefense(string x = "Guarded") => Unit($"Enhanced {x}",
            EnhancedPlusDefenseText(x),
            new HookEntry(EHookID.Shooting_OnHitRollComplete, And(Has(x), And(Moved, MostModels)),
                new Effect.RollModifier(ERollKind.Save, +1), ELifetime.ThisAttack, ERuleSeat.Subject));

        /// <summary>Enhanced Knightborn; also Warding, Angelic Blessing: "always ignore shooting/charging wounds on 6+" -
        /// the shooting/charging wounds the base misses once the unit has moved (#433's {0, 0} reading kept).</summary>
        public static SpecialRuleDefinition EnhancedWard(string x = "Knightborn") => Unit($"Enhanced {x}",
            EnhancedWardText(x),
            new HookEntry(EHookID.Shooting_OnSaveRollComplete, And(Has(x), And(And(ShotOrCharged, Moved), MostModels)),
                new Effect.IgnoreWoundOnRoll(MinRoll: 6), ELifetime.ThisAttack, ERuleSeat.Subject));

        /// <summary>Enhanced Hive Bond; also Hold the Line, Valiant: the moved arm.</summary>
        public static SpecialRuleDefinition EnhancedMorale(string x = "Hive Bond") => new($"Enhanced {x}",
            new[]
            {
                new HookEntry(EHookID.Morale_OnPreMoraleTest, And(Has(x), And(Moved, MostModels)),
                    new Effect.RollModifier(ERollKind.Morale, +1), ELifetime.ThisActivation),
            },
            System.Array.Empty<ActivatedAbility>(), ERuleScope.Unit, Valence: EValence.Positive,
            Description: EnhancedMoraleText(x));

        /// <summary>Enhanced Darkborn; also Shadowborn, Shrouded, Wild Veil. 3.6.1 changed the EFFECT: "always -4"/-2"
        /// (instead of only as long as they haven't moved)" - the moved arm of the same {-4, 6, -2}, no longer a second
        /// stacked delta, so -8"/-4" cannot occur (D7).</summary>
        public static SpecialRuleDefinition EnhancedShroud(string x = "Darkborn") => new($"Enhanced {x}",
            new[]
            {
                new HookEntry(EHookID.Shooting_OnRangeCheck, And(Has(x), And(Moved, MostModels)),
                    new Effect.RangeModifier(Delta: -4, MinResultInches: 6, ChargeDelta: -2),
                    ELifetime.ThisActivation, ERuleSeat.Subject),
            },
            System.Array.Empty<ActivatedAbility>(), ERuleScope.Unit, Valence: EValence.Positive,
            Description: EnhancedShroudText(x));
    }
}
