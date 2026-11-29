
using FDG.Data;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using FDG.Utilities;

namespace FDG.Stages
{
    public class ChooseMeleeDefenderStage : StageBase<ICombatActionContext>
    {
        public StageBinding OnDefenderChosen;
        public StageBinding BackToChooseAction;

        public ChooseMeleeDefenderStage(IGameContext gameContext, IStateMachineLayer<ICombatActionContext> parent)
            : base(gameContext, parent)
        {
            OnDefenderChosen = new StageBinding(this);
            BackToChooseAction = new StageBinding(this);
        }

        public override async Task Enter(ICombatActionContext context)
        {
            GameContext.LogDebug("Entered Choose Melee Defender.");

            List<ActionChoice> choices = new List<ActionChoice>();

            PlayerID attackingPlayer = context.AttackingUnit.PlayerID();
            
            List<CancellableSelectionRequest<UnitData>.ValidOption> validDefenders = new List<CancellableSelectionRequest<UnitData>.ValidOption>();
            List<CancellableSelectionRequest<UnitData>.InvalidOption> invalidDefenders = new List<CancellableSelectionRequest<UnitData>.InvalidOption>();

            //There has GOT to be a better way to look up what team a player is on.
            TeamData? playerTeam = GameContext.GameDataStore.GetAllValues<TeamData>()
                .FirstOrDefault(teamData => teamData.IsPlayerOnTeam(attackingPlayer));

            IReadOnlyList<PlayerID> alliedPlayers;

            if (playerTeam == null)
            {
                alliedPlayers = new List<PlayerID>() { attackingPlayer }; 
            }
            else
            {
                alliedPlayers = playerTeam.Players;
            }


            foreach(ArmyData army in GameContext.GameDataStore.GetAllValues<ArmyData>()
                .Where(a => alliedPlayers.Contains(a.PlayerID) == false))
            {
                foreach(DataBinding<UnitData> potentialDefender in army.UnitBindings)
                {
                    // #029: an Aircraft can't be charged / moved into base contact with, so it's never a valid
                    // melee defender even if a model strayed within the melee cylinder.
                    if (Rules.Dispatch.AircraftRules.IsAircraft(potentialDefender.GetValue()))
                    {
                        invalidDefenders.Add(new CancellableSelectionRequest<UnitData>.InvalidOption(potentialDefender,
                            potentialDefender.GetValue().Name, "Aircraft can't be charged."));
                        continue;
                    }

                    // #022: a unit is engageable only if some model pair is within the melee cylinder
                    // (3" horizontal AND 4" vertical) — the same gate the post-pile-in strike check uses,
                    // so we never offer a defender no model could actually strike.
                    if(MeleeRangeUtilities.AreUnitsInMeleeRange(context.AttackingUnit.GetValue(), potentialDefender.GetValue()))
                    {
                        validDefenders.Add(new CancellableSelectionRequest<UnitData>.ValidOption(potentialDefender, potentialDefender.GetValue().Name));
                    }
                    else
                    {
                        invalidDefenders.Add(new CancellableSelectionRequest<UnitData>.InvalidOption(potentialDefender, potentialDefender.GetValue().Name,
                            "This unit is too far away."));
                    }
                }
            }

            // #197 Instinctive: a compelled unit's charge must land on the closest valid defender. The
            // narrowing happens here - before the request is issued - so every resolver, human or AI,
            // simply has no non-compliant option (the same shape as the ranged chooser's gating). Ties
            // within the float tolerance all stay valid; the choice among equals is the player's.
            string? compelSource = Rules.Dispatch.CapabilityRuleQueries.IsCompelledToAttackClosest(
                context.AttackingUnit.GetValue(), GameContext.RuleEvaluator);
            if (compelSource != null && validDefenders.Count > 1)
            {
                float closest = float.MaxValue;
                Dictionary<DataBinding<UnitData>, float> distances = new Dictionary<DataBinding<UnitData>, float>();
                foreach (CancellableSelectionRequest<UnitData>.ValidOption option in validDefenders)
                {
                    float distance = UnitCompareUtilities.MinDistanceBetweenUnits(
                        context.AttackingUnit.GetValue(), option.Option.GetValue(), out _, out _,
                        includeVertical: false);
                    distances[option.Option] = distance;
                    if (distance < closest) closest = distance;
                }

                for (int i = validDefenders.Count - 1; i >= 0; i--)
                {
                    // #478: the shared tie tolerance (the same 0.001"); Instinctive keeps its live 2D measure (#478 D4).
                    if (distances[validDefenders[i].Option] > closest + ClosestValidTarget.TieToleranceInches)
                    {
                        invalidDefenders.Add(new CancellableSelectionRequest<UnitData>.InvalidOption(
                            validDefenders[i].Option, validDefenders[i].Name,
                            $"{compelSource} - must attack the closest target."));
                        validDefenders.RemoveAt(i);
                    }
                }
            }

            async Task ChooseDefender(DataBinding<UnitData> defender)
            {
                //Set the defender on the context.
                GameContext.Log($"Chose {defender.GetValue().Name} as defender.");
                context.SetDefender(defender);
                // #478 correction (0d): the charge's closest-valid-target judgement is made (and logged, for a reader)
                // here, as the charge's target is fixed - before the Impact hits, so the log reads in order.
                context.DecideChargeAtClosestValidTarget();
                await OnDefenderChosen.Activate(context);
            }

            if (validDefenders.Count == 0)
            {
                GameContext.Log("No potential melee units found.");
                await BackToChooseAction.Activate(context);
                return;
            }

            // Ask even when there is exactly one valid defender. This prompt carries the charge's only Back
            // button, and nothing has been mutated yet (impact hits and the pile-in move both come later),
            // so auto-selecting the sole defender used to commit the player to a charge they may have
            // clicked by mistake - with no way back.
            // #191 A4-3: its own request TYPE so AI resolvers replace exactly this decision.
            // #480 (OPR 3.6.1 "charges the closest valid target"): when a charge contacts two units the pick decides
            // whether the charger's closest-target rules apply - so the request marks the options a charge at would be at
            // the closest valid target (the engine's own judgement, the value the swings will carry) and names the rules
            // that read it. Only for a charger with such a rule; otherwise both stay null and resolvers say nothing.
            IReadOnlyList<string> closestReaders = Rules.Dispatch.ConditionReadership.ClosestTargetReaders(
                context.AttackingUnit.GetValue(), GameContext.RuleEvaluator.RuleResolver, melee: true);
            List<UnitID>? closestTargets = closestReaders.Count == 0 ? null
                : validDefenders.Where(option => context.WouldChargeAtClosestValidTarget(option.Option.GetValue()))
                    .Select(option => option.Option.GetValue().ID).ToList();
            ChooseMeleeDefenderRequest request = new ChooseMeleeDefenderRequest(attackingPlayer, "Choose defending unit",
                validDefenders, invalidDefenders, closestTargets,
                closestReaders.Count == 0 ? null : string.Join(", ", closestReaders));

            CancellableResult<DataBinding<UnitData>> defenderResult
                = await GameContext.PlayerRequester
                .RequestDecision<ChooseMeleeDefenderRequest, CancellableResult<DataBinding<UnitData>>>(request);

            if (defenderResult is Cancelled<DataBinding<UnitData>>)
            {
                await BackToChooseAction.Activate(context);
                return;
            }

            await ChooseDefender(((Selected<DataBinding<UnitData>>)defenderResult).Value);
        }
    }
}
