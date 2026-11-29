using System.Collections.Generic;
using System.Linq;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.StageResolution;
using FDG.StageResolution.Requests;

namespace FDG.Stages
{
    /// <summary>
    /// The shared "you MAY place all models anywhere fully within Nin of their position" placement, folded
    /// from <see cref="RuleOperation.RepositionModels"/> operations. A placement, not a move: each model is
    /// constrained to its own radius and the usual destination legality (zone, overlap, cohesion, impassible
    /// terrain), but nothing is asked of the path. Declining is legal (<c>allowCancel</c>), which is what the
    /// CLI/AI resolvers do by default.
    ///
    /// Two stages fold repositions through here: <c>ActivationStartStage</c> (Wolfborn / Bounding / Rapid
    /// Blink, at activation start) and <c>DeployUnitStage</c> (Vanguard, Fanatic and Drakesworn at deployment,
    /// which since #426 also carry an enemy keep-out). Both sum their
    /// <see cref="RuleOperation.RepositionModels"/> ops into a single call so a unit that stacks two
    /// reposition rules gets one prompt for the combined radius, not two.
    /// </summary>
    public static class RepositionPlacement
    {
        /// <summary>
        /// #426: the TaskName of the DEPLOY-time reposition (Vanguard / Fanatic / Drakesworn), the AI's
        /// discriminator - it advances such a unit, while it declines an activation-time reposition it has no
        /// way to value. Game wording stays in the display name.
        /// </summary>
        public const string DeployRepositionTaskName = "Reposition After Deploying";

        /// <summary>
        /// Offers the placement for the living models of <paramref name="unit"/> up to
        /// <paramref name="maxInches"/>. A no-op when the radius is not positive or no models are alive.
        /// <para>#426: <paramref name="enemyClearanceInches"/> &gt; 0 adds Vanguard 3.6's enemy clause as keep-out
        /// discs (<see cref="Rules.Dispatch.EnemyKeepOutRules"/>) around every enemy unit that does not carry
        /// <paramref name="exemptEnemyRule"/>, with the reason worded from the same numbers.</para>
        /// </summary>
        public static async Task Offer(IGameContext gameContext, UnitData unit, float maxInches,
            float enemyClearanceInches = 0f, string? exemptEnemyRule = null, string? taskName = null)
        {
            if (maxInches <= 0f) return;

            List<DataBinding<ModelData>> livingModels = unit.ModelBindings
                .Where(binding => binding.GetValue().GetIsAlive()).ToList();

            if (livingModels.Count == 0) return;

            gameContext.Log($"{unit.Name} may reposition each model up to {maxInches:0.##}\".");

            var wholeTable = new RectangularZone(0f, GameWideConstants.DEFAULT_TABLE_WIDTH_INCHES,
                0f, GameWideConstants.DEFAULT_TABLE_HEIGHT_INCHES);

            IReadOnlyList<PlacementDisc> keepOut = Rules.Dispatch.EnemyKeepOutRules.Discs(unit,
                gameContext.TableState, enemyClearanceInches,
                enemy => exemptEnemyRule != null && Rules.Dispatch.EnemyKeepOutRules.CarriesRuleNamed(enemy, exemptEnemyRule));
            string keepOutNote = enemyClearanceInches <= 0f
                ? ""
                : exemptEnemyRule != null
                    ? $"Too close to a non-{exemptEnemyRule} enemy unit - must be placed over " +
                      $"{enemyClearanceInches:0.##}\" away from them."
                    : $"Too close to an enemy unit - must be placed over {enemyClearanceInches:0.##}\" away.";

            var request = new PlaceObjectsRequest<ModelData>(unit.PlayerID,
                taskName ?? $"Repositioning {unit.Name}",
                wholeTable, livingModels, allowCancel: true, maxDistanceFromStartInches: maxInches,
                enemyKeepOutDiscs: keepOut,
                cancelHint: "Cancel the reposition. Every model stays where it is.",
                displayName: $"Repositioning {unit.Name}",
                enemyKeepOutNote: keepOutNote);

            CancellableResult<List<PlacedObjectEntry<ModelData>>> result = await gameContext.PlayerRequester
                .RequestDecision<PlaceObjectsRequest<ModelData>, CancellableResult<List<PlacedObjectEntry<ModelData>>>>(request);

            if (result is not Selected<List<PlacedObjectEntry<ModelData>>> selected)
            {
                gameContext.Log($"{unit.Name} stayed where it was.");
                return;
            }

            // Standing still is a legal answer, and the CLI/AI resolvers give it by default - so report what
            // actually happened rather than claiming a move that never occurred.
            bool anyMoved = false;
            foreach (PlacedObjectEntry<ModelData> placement in selected.Value)
            {
                ModelData model = placement.Binding.GetValue();
                if (MovedThisRoundStamp.ModelMoved(model.Position, placement.Position)) anyMoved = true; // #479: the shared test

                model.SetPosition(placement.Position);
                if (placement.Facing.HasValue) model.SetFacing(placement.Facing.Value);
            }

            gameContext.Log(anyMoved
                ? $"{unit.Name} repositioned."
                : $"{unit.Name} held its position.");
        }

        /// <summary>
        /// Sums the <see cref="RuleOperation.RepositionModels"/> ops in <paramref name="operations"/> and,
        /// if the total radius is positive, offers the placement for <paramref name="unit"/>. #426: the
        /// strictest enemy clause among them (largest clearance, with its exemption) rides along.
        /// <para>#477: OPR 3.6.1 Immobile "May not move or be moved" - an activation-time reposition (activation start,
        /// end of activation; placement-shaped or a real move) is refused for a unit
        /// <see cref="Rules.Dispatch.CapabilityRuleQueries.MovementForbiddenBy"/> names, with a log line.
        /// <paramref name="atDeployment"/> marks the deploy-time reposition (Vanguard / Fanatic / Drakesworn), which is
        /// part of placing the unit, not moving it, and so is offered as before.</para>
        /// </summary>
        /// <para>#479: away from deployment the fold is the unit's own free move (OPR 3.6.1, plan D4 amended: "free extra
        /// moves also count as moving"), so a fold that actually changed the unit's position - either shape - stamps
        /// <see cref="Rules.Foundation.TokenType.MovedThisRound"/> (<see cref="MovedThisRoundStamp"/>). The deploy-time
        /// reposition never does: it is part of placing the unit, before round 1 begins.</para>
        public static async Task OfferFromOperations(IGameContext gameContext, UnitData unit,
            IReadOnlyList<RuleOperation> operations, string? taskName = null, bool atDeployment = false)
        {
            List<FDG.Position> before = MovedThisRoundStamp.Snapshot(unit);
            await OfferFold(gameContext, unit, operations, taskName, atDeployment);
            if (!atDeployment)
            {
                MovedThisRoundStamp.StampIfMoved(unit, before);
            }
        }

        private static Task OfferFold(IGameContext gameContext, UnitData unit,
            IReadOnlyList<RuleOperation> operations, string? taskName, bool atDeployment)
        {
            List<RuleOperation.RepositionModels> repositions =
                operations.OfType<RuleOperation.RepositionModels>().ToList();
            float inches = repositions.Sum(op => op.MaxInches);

            if (!atDeployment && inches > 0f)
            {
                string? forbiddenBy = Rules.Dispatch.CapabilityRuleQueries.MovementForbiddenBy(unit,
                    gameContext.RuleEvaluator);
                if (forbiddenBy != null)
                {
                    gameContext.Log(Rules.Dispatch.CapabilityRuleQueries.DescribeRefusedMove(unit, forbiddenBy,
                        "it does not reposition"));
                    return Task.CompletedTask;
                }
            }

            // #434: the 3.6 family ("you may move all models with this rule in it by up to D3+1"") is a real move.
            // One move entry makes the whole fold a move - an old placement-shaped copy summing with it (a saved
            // list's Boost) widens the same move rather than raising a second prompt.
            if (repositions.Any(op => op.AsMove))
            {
                return OfferMove(gameContext, unit, inches, atDeployment);
            }

            RuleOperation.RepositionModels? clause = repositions
                .Where(op => op.EnemyClearanceInches > 0f)
                .OrderByDescending(op => op.EnemyClearanceInches)
                .FirstOrDefault();
            return Offer(gameContext, unit, inches, clause?.EnemyClearanceInches ?? 0f, clause?.ExemptEnemyRule,
                taskName);
        }

        /// <summary>
        /// #434 - the MOVE half of the activation-time family: one optional triggered move of up to
        /// <paramref name="maxInches"/>, through <see cref="GameOperationServices.MoveUnit"/> - the movement request
        /// the post-combat family (Harassing / Hit &amp; Run) already raises, so terrain, other units, coherency and
        /// the Dangerous terrain test all apply, and declining (Cancel, or a zero move) leaves the unit where it is.
        /// A no-op when the distance is not positive or nothing is alive.
        /// </summary>
        public static async Task OfferMove(IGameContext gameContext, UnitData unit, float maxInches,
            bool atDeployment = false)
        {
            if (maxInches <= 0f || !unit.ModelBindings.Any(binding => binding.GetValue().GetIsAlive())) return;

            gameContext.Log($"{unit.Name} may move up to {maxInches:0.##}\".");
            await new GameOperationServices(gameContext, atDeployment).MoveUnit(unit, maxInches, isOptional: true);
        }

        /// <summary>
        /// #477: whether <paramref name="ability"/>'s only consequence is moving or re-placing its own bearer - the
        /// activation-time reposition family (<see cref="Effect.RepositionAtActivation"/>), the deploy-time one
        /// (<see cref="Effect.RepositionOnDeploy"/>) and a self-targeted <see cref="Effect.TriggeredMove"/>. The
        /// offering stages ask <see cref="Rules.Dispatch.CapabilityRuleQueries.MovementForbiddenBy"/> first and do
        /// not offer (or charge for) such an ability to a unit that may not be moved.
        /// </summary>
        public static bool OnlyMovesTheBearer(ActivatedAbility ability) => IsBearerMove(ability);

        /// <summary>
        /// #477: <paramref name="offers"/> without the ones <see cref="OnlyMovesTheBearer"/> names, when
        /// <paramref name="unit"/> may not be moved (OPR 3.6.1 Immobile) - so the stage neither asks "Use X?" nor
        /// spends X's cost for a move the engine would then refuse. Each dropped rule gets one Debug line (an ability
        /// the unit can never use is not news in the player log). The capability is only asked when some offer is a
        /// bearer move, so the common activation pays nothing.
        /// </summary>
        public static List<Rules.Dispatch.AbilityOffer> WithoutRefusedMoves(IGameContext gameContext, IUnit unit,
            IEnumerable<Rules.Dispatch.AbilityOffer> offers)
        {
            List<Rules.Dispatch.AbilityOffer> all = offers.ToList();
            if (!all.Any(offer => OnlyMovesTheBearer(offer.Ability))) return all;

            string? forbiddenBy = Rules.Dispatch.CapabilityRuleQueries.MovementForbiddenBy(unit, gameContext.RuleEvaluator);
            if (forbiddenBy == null) return all;

            foreach (string ruleName in all.Where(offer => OnlyMovesTheBearer(offer.Ability))
                         .Select(offer => offer.RuleName).Distinct())
            {
                gameContext.LogDebug($"{unit.Name} is {forbiddenBy} (may not move or be moved) - {ruleName} is not offered.");
            }
            return all.Where(offer => !OnlyMovesTheBearer(offer.Ability)).ToList();
        }

        private static bool IsBearerMove(ActivatedAbility ability) => ability.Effect switch
        {
            Effect.RepositionAtActivation => true,
            Effect.RepositionOnDeploy => true,
            Effect.TriggeredMove => ability.TargetSelector.TargetAffinity == Rules.Foundation.ETargetAffinity.Self,
            _ => false,
        };

        /// <summary>
        /// Whether <paramref name="effect"/> resolves into a placement offered through <see cref="Offer"/>,
        /// i.e. one that ASKS ITS OWN cancellable question. An offering stage uses this to decide whether an
        /// optional ("you MAY") ability still needs a Yes/No gate in front of it: the Yes/No exists to make an
        /// irreversible ability optional, and an ability that already lets the player decline at the placement
        /// does not need to be asked twice (#197 Dash, owner-signed-off 2026-07-28).
        ///
        /// <para>Only <c>ReconcileEndOfActivationStage</c> consults this today. <c>DeployUnitStage</c> keeps
        /// its unconditional Yes/No for Vanguard and Fanatic: that prompting is shipped behaviour its tests
        /// pin, and changing it was out of scope for the Dash slice. Recorded rather than silently unified.</para>
        /// </summary>
        /// <para>#434: the move form of <see cref="Effect.RepositionAtActivation"/> qualifies too - its triggered move is
        /// optional (Cancel / a zero move declines), so it is its own "you may".</para>
        public static bool IsCancellablePlacement(Effect effect) =>
            effect is Effect.RepositionAtActivation or Effect.RepositionOnDeploy;
    }
}
