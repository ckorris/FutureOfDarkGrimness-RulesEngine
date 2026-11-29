
using System.Collections.Generic;

namespace FDG.Stages
{
    public class MeleeStage : ParentStage<IUnitActionContext, ICombatActionContext>
    {
        public StageBinding OnFinishedMelee;

        /// <summary>
        /// Left the charge without fighting - no defender was reachable, or the player backed out of the
        /// defender pick. Distinct from <see cref="OnFinishedMelee"/> precisely because that binding's
        /// OnWillActivate spends the unit's attack; routing a back-out through it would leave the unit
        /// unable to Move, Charge or Shoot for the rest of its activation. Mirrors
        /// <see cref="ShootStage.BackToChooseAction"/>.
        /// </summary>
        public StageBinding BackToChooseAction;

        public MeleeStage(IGameContext gameContext, IStateMachineLayer<IUnitActionContext> parent) : base(gameContext, parent)
        {

        }


        public override async Task Enter(IUnitActionContext context)
        {
            GameContext.LogDebug($"Melee stage entered.");

            await base.Enter(context);
        }

        protected override ICombatActionContext GetNewChildContext(IUnitActionContext contextSelf)
        {
            // Melee is only ever entered via a Charge action, so the activating unit's melee swing
            // is a charge — isCharging:true drives charge-only rules (Thrust). The defender's
            // strike-back (StrikeBackStage) builds its context with isCharging:false.
            //
            // #197: the activation context carries the pre-move distance to each enemy, which is the distance
            // this charge was declared from. Handed down so the "shoots or charges enemies over 9\" away"
            // rules can gate their melee arm once the defender is picked.
            return new CombatActionContext(contextSelf.GameContext, contextSelf.ActivatingUnit,
                isMelee: true, attackerMoved: contextSelf.IsNotHolding, isCharging: true,
                activationContext: contextSelf);
        }

        protected override Dictionary<string, Transition> PopulateTransitions(out StageBase<ICombatActionContext> startingChild)
        {
            OnFinishedMelee = new StageBinding(this);
            OnFinishedMelee.OnWillActivate += OnMeleeFinished;
            BackToChooseAction = new StageBinding(this);

            Dictionary<string, Transition> dictionary = new TransitionSetBuilder(this)
                .AddChild(new ChooseMeleeDefenderStage(GameContext, this), out var chooseMeleeDefender)
                .AddChild(new ResolveImpactHitsStage(GameContext, this), out var resolveImpact)
                .AddChild(new ResolveRavageWoundsStage(GameContext, this), out var resolveRavage)
                .AddChild(new DetermineStrikeOrderStage(GameContext, this), out var determineStrikeOrder)
                .AddChild(new PileInStage(GameContext, this), out var pileIn)
                .AddChild(new DetermineInRangeAttackersStage(GameContext, this), out var determineInRangeAttackers)
                .AddChild(new DetermineInRangeDefendersStage(GameContext, this), out var determineInRangeDefenders)
                .AddChild(new ResolveMeleeExtraAttackStage(GameContext, this), out var resolveExtraAttack)
                .AddChild(new ChooseMeleeWeaponStage(GameContext, this), out var chooseMeleeWeapon)
                .AddChild(new SwingMeleeWeaponStage(GameContext, this), out var swingMeleeWeaponStage)
                .AddChild(new DetermineCanKeepSwingingStage(GameContext, this), out var determineCanKeepSwinging)
                .AddChild(new OfferStrikeBackStage(GameContext, this), out var offerStrikeBack)
                .AddChild(new StrikeBackStage(GameContext, this), out var strikeBack)
                .AddChild(new DetermineMeleeWinnerStage(GameContext, this), out var determineMeleeWinner)
                .AddChild(new DetermineMoraleSaveNeededStage(GameContext, this), out var determineMoraleSaveNeeded)
                .AddChild(new RollForMoraleStage(GameContext, this), out var rollForMorale)
                .AddChild(new AssignMeleeMoralePenaltyStage(GameContext, this), out var assignMeleeMoralePenalty)
                .AddChild(new ApplyFatigueStage(GameContext, this), out var applyFatigueStage)
                .AddChild(new ConsolidateStage(GameContext, this), out var consolidate)
                .AddChild(new ResolveMeleeReflectStage(GameContext, this), out var resolveReflect)
                .AddChild(new PostMeleeStage(GameContext, this), out var postMelee)
                .AddChild(new RetreatingStrikePostCombatStage(GameContext, this), out var retreatingStrike)
                .AddSibling(nameof(OnFinishedMelee), OnFinishedMelee, out string meleeFinishedEvent)
                .AddSibling(nameof(BackToChooseAction), BackToChooseAction, out string backToChooseEvent)
                .Build();

            startingChild = chooseMeleeDefender;

            chooseMeleeDefender.OnDefenderChosen.Bind(resolveImpact);
            // Nothing has been rolled or moved yet, so this exit must not spend the unit's attack.
            chooseMeleeDefender.BackToChooseAction.Bind(backToChooseEvent);
            resolveImpact.OnImpactResolved.Bind(determineStrikeOrder); // #042 Impact: charge-contact auto-hits before swings.
            determineStrikeOrder.OnStrikeOrderDetermined.Bind(resolveRavage); // #042 Counter: charged unit may strike first.
            // #197 P10 Ravage is "when attacking in melee", not "when charging", so it resolves immediately
            // before the swings of whoever is about to swing - which is why it sits AFTER the strike-order
            // swap (a Counter/Unwieldy melee puts the charged unit here) and has a twin inside
            // StrikeBackStage for the second combatant. Each unit therefore rolls its dice exactly once.
            resolveRavage.OnRavageResolved.Bind(pileIn);
            pileIn.OnPiledIn.Bind(determineInRangeAttackers);
            determineInRangeAttackers.ToDetermineDefenders.Bind(determineInRangeDefenders);
            // #017: no in-range attacker (e.g. the defender was wiped by Impact hits before the swing) →
            // skip the swing but follow the same applyFatigue → consolidate → finish path as a defender
            // killed mid-swing, so the charger still consolidates.
            determineInRangeAttackers.OnNoAttackersInRange.Bind(applyFatigueStage);
            // #355: in contact but carrying nothing to swing (an impact-only charger — every APC, tank and
            // speeder — or a unit that lost its melee-armed models). Two units ARE locked together, so the
            // melee resolves in full rather than ending: on through the defender-range stage, which records
            // who may strike back and then routes past the weapon offer to offerStrikeBack.
            determineInRangeAttackers.OnAttackersInRangeUnarmed.Bind(determineInRangeDefenders);
            determineInRangeDefenders.ToStrikeBackUnopposed.Bind(offerStrikeBack);
            // #197 P16: the extra-attack window opens once contact is settled and before the first swing, so
            // a Takedown Strike is offered exactly once per melee for whoever swings first - not once per
            // weapon, which is why the swing loop below returns to chooseMeleeWeapon and not to here.
            determineInRangeDefenders.ToChooseMeleeWeapons.Bind(resolveExtraAttack);
            resolveExtraAttack.OnExtraAttackResolved.Bind(chooseMeleeWeapon);
            chooseMeleeWeapon.OnChosen.Bind(swingMeleeWeaponStage);
            // #320: the player held back every weapon that was left (or every one was a spent Limited
            // weapon), so there is nothing to swing - join the path a last swing takes, which is where
            // DetermineCanKeepSwinging sends an out-of-weapons attacker. The melee still resolves: the
            // defender gets its strike-back, the winner is determined, morale and consolidation follow.
            chooseMeleeWeapon.OnNoWeaponsLeftToSwing.Bind(offerStrikeBack);
            swingMeleeWeaponStage.FinishedSwinging.Bind(determineCanKeepSwinging);
            determineCanKeepSwinging.ReturnToChooseWeapon.Bind(chooseMeleeWeapon);
            determineCanKeepSwinging.OnOutOfWeapons.Bind(offerStrikeBack);
            determineCanKeepSwinging.OnDefenderKilled.Bind(applyFatigueStage);
            offerStrikeBack.OnOfferAccepted.Bind(strikeBack);
            offerStrikeBack.OnOfferRejected.Bind(determineMeleeWinner);
            strikeBack.FinishedStrikingBack.Bind(determineMeleeWinner);
            strikeBack.OnAttackerKilled.Bind(applyFatigueStage);
            determineMeleeWinner.OnNeedsRollToDecide.Bind(determineMoraleSaveNeeded);
            determineMeleeWinner.OnDoesntNeedRollToDecide.Bind(applyFatigueStage);
            determineMoraleSaveNeeded.ToRollForMorale.Bind(rollForMorale);
            rollForMorale.OnMoralePassed.Bind(applyFatigueStage);
            rollForMorale.OnMoraleFailed.Bind(assignMeleeMoralePenalty);
            assignMeleeMoralePenalty.OnAssignedPenalty.Bind(applyFatigueStage);
            applyFatigueStage.OnFatigueApplied.Bind(consolidate);
            // After the melee fully resolves, reflect damage (#197 P11 Retaliate / Deathstrike) is dealt back
            // at the enemy - one looping batch per bearer - then the charged unit may make its post-melee move
            // (Harassing); PostMeleeStage fires the Melee_OnPostMelee hook then finishes. The BackToChooseAction
            // exit (no melee occurred) leaves via backToChooseEvent, bypassing reflect, the move and the spend.
            consolidate.OnConsolidated.Bind(resolveReflect);
            resolveReflect.OnBatchDone.Bind(resolveReflect);
            resolveReflect.OnReflectResolved.Bind(postMelee);
            // #381: if the post-melee move actually repositioned the charged unit, the move-end strike
            // (AoF Retreating Strike) fires on the final positions - "Harassing fires first". A melee
            // with no post-combat move passes straight through (the charger's forced 1" move-back is
            // deliberately not a trigger; see MoveResolvedContext).
            postMelee.ToFinished.Bind(retreatingStrike);
            // #391: one strike per pass - both combatants can have Harassed, so the wound pipeline loops
            // (the resolveReflect pattern above) until the recorded movers drain.
            retreatingStrike.OnBatchDone.Bind(retreatingStrike);
            retreatingStrike.OnStrikeResolved.Bind(meleeFinishedEvent);

            return dictionary;
        }

        private void OnMeleeFinished(IUnitActionContext context)
        {
            context.RegisterAttackedFinished();
        }
    }
}