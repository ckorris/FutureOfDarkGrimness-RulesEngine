using FDG.Rules.Definitions;

namespace FDG.Ai.Tactician.Learning
{
    /// <summary>
    /// The frozen slot order of rule <see cref="Effect"/> types for the Phase D unit row (#191,
    /// schema v4 sec 8.2): slot i means "one of this unit's rules has an effect of type Names[i]".
    /// <para>
    /// <b>Append only.</b> Trained weights are tied to these positions, so a name never moves and is
    /// never removed (a deleted effect type just leaves a dead slot). A NEW effect type goes on the
    /// end; until someone adds it, it lands in the last slot (<see cref="UnlistedSlot"/>) and
    /// <c>RuleEffectVocabularyTests</c> fails naming it. <see cref="Slots"/> has headroom so
    /// appending does not change the row width.
    /// </para>
    /// </summary>
    public static class RuleEffectVocabulary
    {
        public const int Slots = 96;
        public const int UnlistedSlot = Slots - 1;

        public static readonly IReadOnlyList<string> Names = new[]
        {
            "StatModifier", "RollModifier", "PerHitSaveModifier", "PassFailedMoraleTest", "Reroll",
            "AddExtraHit", "SelfWoundOnUnmodifiedRoll", "AddExtraWound", "CountsAsWoundsTaken", "AddBonusAttack",
            "MovementBonus", "IgnoreRule", "AddRule", "Aura", "DealHits",
            "AttackWithThisWeapon", "ExtraAttack", "DealAutoWounds", "DealPooledHits", "Heal",
            "GrantToken", "GrantTokenToKiller", "GrantIgnoredWoundMarker", "ConsumeToken", "TriggeredMove",
            "ActivateUnitNext", "Reactivate", "MultiplyWounds", "ReduceArmorPenetration", "TokenScaledRollModifier",
            "TokenScaledReduceArmorPenetration", "QualityFloor", "IgnoreWoundOnRoll", "SetMaxWounds", "SetDefense",
            "MultiplyHits", "ChargeImpactHits", "CancelImpactDice", "ParryHits", "LegacyReduceImpactDicePerModel",
            "ExtraMeleeWoundCount", "StrikeFirst", "StrikeLast", "ShootAfterRush", "NoShootingAfterMoving",
            "EnableCasting", "EnableTransport", "EnableReDeployment", "EnableMeleeUse", "EnableRangedUse",
            "EnableSpellLending", "EnableSpellRelay", "EnableBuffRelay", "CompelClosestTarget", "CannotBeMoved",
            "RepelAmbushers", "AmbushBeacon", "AmbushRedeploy", "SpawnUnit", "ReinforceUnit",
            "RestoreWounds", "TargetIndividualModel", "RestrictActions", "RangeModifier", "IgnoreTerrainEffects",
            "IgnoreEnemyMovementBlock", "IgnoreCover", "IgnorePositiveDefenseModifiers", "IgnoreNegativeWeaponModifiers",
            "IgnoreLineOfSight", "IgnoreSightBlockerCover", "DeferDeployment", "Disembark", "Embark",
            "Teleport", "MoraleTestThen", "RepositionAtActivation", "RepositionOnDeploy", "ClearTokenOnRoll",
            "GrantTokenOnRoll", "ApplyFatigue", "CountAsInTerrain", "DangerousTerrainTest", "MarkTarget",
            "AddBonusAttackOnHit",
        };

        private static readonly Dictionary<string, int> SlotByName = BuildIndex();

        private static Dictionary<string, int> BuildIndex()
        {
            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < Names.Count; i++) index[Names[i]] = i;
            return index;
        }

        /// <summary>The slot of an effect's concrete type; <see cref="UnlistedSlot"/> for a type not yet in <see cref="Names"/>.</summary>
        public static int SlotOf(Effect effect) =>
            SlotByName.TryGetValue(effect.GetType().Name, out int slot) ? slot : UnlistedSlot;

        /// <summary>
        /// Sets the slot of every effect a rule carries - passive hooks and activated abilities, and
        /// the effect nested in a morale-test rider - at <paramref name="offset"/> in <paramref name="row"/>.
        /// </summary>
        public static void Mark(SpecialRuleDefinition definition, float[] row, int offset)
        {
            foreach (HookEntry hook in definition.Passive) Mark(hook.Effect, row, offset);
            foreach (ActivatedAbility ability in definition.Activated) Mark(ability.Effect, row, offset);
        }

        private static void Mark(Effect? effect, float[] row, int offset)
        {
            if (effect == null) return;
            row[offset + SlotOf(effect)] = 1f;
            if (effect is Effect.MoraleTestThen rider) Mark(rider.OnFailure, row, offset);
        }
    }
}
