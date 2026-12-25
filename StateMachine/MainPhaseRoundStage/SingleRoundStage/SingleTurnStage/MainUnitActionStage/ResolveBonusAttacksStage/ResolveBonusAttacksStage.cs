using System.Collections.Generic;
using FDG.Utilities;

namespace FDG.Stages
{
    /// <summary>
    /// After an attack batch's wounds are applied, roll the follow-up attacks it earned as a REAL child batch with
    /// the same weapon - the full hit -> save -> wound chain, so the weapon's AP and its other rules apply to the
    /// bonus attacks exactly as they did to the base batch (the ResolveExtraAttackStage shape). Owner ruling
    /// 2026-08-22 (#376). Two sources, summed into one batch:
    /// <list type="bullet">
    ///   <item>#376 Bloodthirsty Fighter - the defender's block-roll 1s, posted as <see cref="BonusAttackResults"/>
    ///         by AssignWoundsStage;</item>
    ///   <item>#499 Primal / Royal Warrior / Predator ... - the attacker's own unmodified 6s to hit, carried on
    ///         <see cref="RollToHitResults.BonusAttacks"/> by RollToHitStage.</item>
    /// </list>
    ///
    /// <para>No chaining: the child metadata is flagged <c>IsBonusAttack</c>, and neither stage posts for such a
    /// batch - "this rule doesn't apply to newly generated attacks". The batch is skipped outright when nothing was
    /// earned or the defender already died to the base batch. Runs inside SwingMeleeWeaponStage's chain (so a
    /// strike-back's swings get it too), FireStage's and StrafingStage's. The count stays fractional under the
    /// probabilistic roller and rides <c>AttackCountOverride</c>.</para>
    ///
    /// <para>A ranged follow-up is the same shot at the same target from the same place, so it reuses the base
    /// batch's cover result instead of re-running the range / occlusion / cover checks.</para>
    /// </summary>
    public class ResolveBonusAttacksStage : ParentStage<ICombatMetadata, ICombatMetadata>
    {
        public StageBinding OnBonusAttacksResolved;

        private float _attackCount;

        public ResolveBonusAttacksStage(IGameContext gameContext,
            IStateMachineLayer<ICombatMetadata> parent) : base(gameContext, parent)
        {
        }

        /// <summary>The follow-up attacks <paramref name="context"/>'s batch earned, from both sources.</summary>
        public static float EarnedAttacks(ICombatMetadata context)
        {
            // A bonus batch never earns more (AssignWoundsStage and RollToHitStage post nothing for one, so this
            // is belt and braces).
            if (context.IsBonusAttack) return 0f;

            float earned = 0f;
            if (context.QueryForResult(out BonusAttackResults fromBlocks)) earned += fromBlocks.AttackCount;
            if (context.QueryForResult(out RollToHitResults toHit)) earned += toHit.BonusAttacks;
            return earned;
        }

        public override async Task Enter(ICombatMetadata context)
        {
            _attackCount = EarnedAttacks(context);

            // Nothing earned: pass straight through.
            if (_attackCount <= 0f)
            {
                await OnBonusAttacksResolved.Activate(context);
                return;
            }

            // The base batch already killed the defender - there is nothing left to follow up on.
            if (context.DefendingUnit.RemainingWounds() <= 0)
            {
                GameContext.Log("The follow-up attacks lapse: the target was already destroyed.");
                await OnBonusAttacksResolved.Activate(context);
                return;
            }

            GameContext.Log($"{context.AttackingUnit.GetValue().Name} follows up with " +
                $"{_attackCount:0.##} bonus attack(s) using {context.WeaponType.Name}.");
            await base.Enter(context);
        }

        protected override ICombatMetadata GetNewChildContext(ICombatMetadata contextSelf)
        {
            // Same units, same REAL weapon and combat flags as the batch that earned the attacks; only
            // the dice pool differs (AttackCountOverride) and the batch is marked as a bonus.
            CombatMetadata metadata = new CombatMetadata(GameContext, contextSelf.AttackingUnit,
                contextSelf.DefendingUnit, contextSelf.WeaponType, contextSelf.WeaponCount,
                attackerMoved: contextSelf.AttackerMoved, isMelee: contextSelf.IsMelee,
                isCharging: contextSelf.IsCharging,
                chargeOriginDistanceInches: contextSelf.ChargeOriginDistanceInches,
                unpredictableBranch: contextSelf.UnpredictableBranch,
                burstShotIndex: contextSelf.BurstShotIndex,
                isBonusAttack: true, attackCountOverride: _attackCount,
                // #423 B1: the follow-up is the same attack, so it draws on the same Parry pool.
                parryBudget: contextSelf.ParryBudget,
                // #470: and it has already made its spendable-marker decisions.
                markerSpends: contextSelf.MarkerSpends,
                // #478: and it is aimed at the same target, so it keeps the closest-valid-target decision.
                isClosestValidTarget: contextSelf.IsClosestValidTarget);

            // The shared DetermineSaveRollsNeededStage reads CoverCheckResults. Melee has no cover (the swing
            // seeds a zero, carried over here); a shot keeps the cover its base batch was judged to have.
            metadata.AddResult(contextSelf.QueryForResult(out CoverCheckResults cover)
                ? cover
                : new CoverCheckResults(0));
            return metadata;
        }

        protected override Dictionary<string, Transition> PopulateTransitions(out StageBase<ICombatMetadata> startingChild)
        {
            OnBonusAttacksResolved = new StageBinding(this);

            Dictionary<string, Transition> dictionary = new TransitionSetBuilder(this)
                .AddChild(new BuildTargetListStage<ICombatMetadata>(GameContext, this), out var buildTargetList)
                .AddChild(new DetermineHitRollStage<ICombatMetadata>(GameContext, this), out var determineHitRollNeeded)
                .AddChild(new RollToHitStage<ICombatMetadata>(GameContext, this), out var rollToHit)
                // #423 D8: the follow-up hits are parried from what is left of the attack's pool, as in
                // SwingMeleeWeaponStage (a no-op for shooting, a defender without the rule, or a spent pool).
                .AddChild(new ParryHitsStage<ICombatMetadata>(GameContext, this), out var parryHits)
                .AddChild(new DetermineSaveRollsNeededStage<ICombatMetadata>(GameContext, this), out var determineSaveRollsNeeded)
                .AddChild(new RollToSaveStage<ICombatMetadata>(GameContext, this), out var rollToSave)
                .AddChild(new AssignWoundsStage<ICombatMetadata>(GameContext, this), out var assignWounds)
                .AddChild(new ApplyWoundsStage<ICombatMetadata>(GameContext, this), out var applyWounds)
                .AddSibling(nameof(OnBonusAttacksResolved), OnBonusAttacksResolved, out string resolvedEvent)
                .Build();

            startingChild = buildTargetList;

            buildTargetList.BindNextStage(determineHitRollNeeded)
                .BindNextStage(rollToHit)
                .BindNextStage(parryHits)
                .BindNextStage(determineSaveRollsNeeded)
                .BindNextStage(rollToSave)
                .BindNextStage(assignWounds)
                .BindNextStage(applyWounds)
                .BindToEvent(resolvedEvent);

            return dictionary;
        }
    }
}
