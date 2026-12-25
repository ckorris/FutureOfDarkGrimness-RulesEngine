
using System.Collections.Generic;

namespace FDG.Stages
{
    public class SwingMeleeWeaponStage : ParentStage<ICombatActionContext, ICombatMetadata>
    {
        private const string SWING_TO_CHILD_ENTRANCE_TRANSITION = "SwingToChildEntrance";

        public StageBinding FinishedSwinging;

        public SwingMeleeWeaponStage(IGameContext gameContext, IStateMachineLayer<ICombatActionContext> parent) : base(gameContext, parent)
        {
            
        }

        public override async Task Enter(ICombatActionContext context)
        {
            GameContext.Log("Swinging.");

            await base.Enter(context);
        }

        protected override ICombatMetadata GetNewChildContext(ICombatActionContext contextSelf)
        {
            ICombatMetadata metadata = contextSelf.ConsumeAttackIntoContext(GameContext);
            // Melee never runs CoverCheckStage (cover is a ranged-only mechanic), but the shared
            // DetermineSaveRollsNeededStage still queries CoverCheckResults from metadata. Seed
            // a zero-bonus result so the shared stage doesn't throw.
            metadata.AddResult(new CoverCheckResults(0));
            return metadata;
        }

        protected override Dictionary<string, Transition> PopulateTransitions(out StageBase<ICombatMetadata> startingChild)
        {
            FinishedSwinging = new StageBinding(this);

            Dictionary<string, Transition> dictionary = new TransitionSetBuilder(this)
                .AddChild(new BuildTargetListStage<ICombatMetadata>(GameContext, this), out var buildTargetList)
                .AddChild(new DetermineHitRollStage<ICombatMetadata>(GameContext, this), out var determineHitRollNeeded)
                .AddChild(new RollToHitStage<ICombatMetadata>(GameContext, this), out var rollToHit)
                // #423 Parry: the defender's hit-ignore roll, between the hits landing and the saves. A no-op for a
                // defender without the rule, a whiff, or an attack whose Parry pool is already spent.
                .AddChild(new ParryHitsStage<ICombatMetadata>(GameContext, this), out var parryHits)
                .AddChild(new DetermineSaveRollsNeededStage<ICombatMetadata>(GameContext, this), out var determineSaveRollsNeeded)
                .AddChild(new RollToSaveStage<ICombatMetadata>(GameContext, this), out var rollToSave)
                .AddChild(new AssignWoundsStage<ICombatMetadata>(GameContext, this), out var assignWounds)
                // Transport spillout (#035 slice E) is no longer a stage here — ApplyWoundsStage's
                // UnitDestructionNotifier call runs it for every destruction path (#169).
                .AddChild(new ApplyWoundsStage<ICombatMetadata>(GameContext, this), out var applyWounds)
                // #376 Bloodthirsty Fighter / #499 Primal, Royal Warrior: after the wounds land, roll the
                // follow-up attacks the block-roll 1s or the swing's own 6s to hit earned (a real child
                // batch, no chaining). A no-op for every swing that earned none.
                .AddChild(new ResolveBonusAttacksStage(GameContext, this), out var bonusAttacks)
                .AddSibling(nameof(FinishedSwinging), FinishedSwinging, out string finishedSwingingEvent)
                .Build();

            startingChild = buildTargetList;

            buildTargetList.BindNextStage(determineHitRollNeeded)
                .BindNextStage(rollToHit)
                .BindNextStage(parryHits)
                .BindNextStage(determineSaveRollsNeeded)
                .BindNextStage(rollToSave)
                .BindNextStage(assignWounds)
                .BindNextStage(applyWounds);
            applyWounds.NextStage.Bind(bonusAttacks);
            bonusAttacks.OnBonusAttacksResolved.Bind(finishedSwingingEvent);

            return dictionary;
        }

    }
}
