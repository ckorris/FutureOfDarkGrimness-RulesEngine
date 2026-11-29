using System.Collections.Generic;
using System.Linq;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;

namespace FDG.Stages
{
    /// <summary>
    /// The one writer of <see cref="TokenType.MovedThisRound"/> (see the design note on the token id). Every seam that
    /// moves a unit under its OWN power stamps through here; a seam that moves or places a unit for any other reason
    /// (an enemy's forced move, pile-in, consolidation, disembarking, deployment, Ambush, reinforcements, spawn,
    /// spillout) never calls it.
    /// <para>#479 (OPR 3.6.1, plan D4 as amended by Chris: "I'd make free extra moves also count as moving"): besides the
    /// declared Advance / Rush / Charge move (<c>MovementStage</c>) and a Teleport (<c>TeleportStage</c>), the unit's own
    /// free moves stamp it too - the activation-start family and end-of-activation repositions
    /// (<see cref="RepositionPlacement.OfferFromOperations"/>, both the move and the placement shape, never at
    /// deployment) and the unit's own triggered moves (<see cref="GameOperationServices.MoveUnit"/> with
    /// <c>ownMove</c>, which <see cref="Rules.Definitions.Effect.TriggeredMove"/> sets when the moving unit IS the rule's
    /// bearer - Harassing / Hit &amp; Run / Guerrilla, a granted Bounding - and leaves false for Mind Control, Deep
    /// Hypnosis and Seductive Invocation, whose bearer is the enemy caster).</para>
    /// </summary>
    public static class MovedThisRoundStamp
    {
        /// <summary>
        /// #333: how far a model must actually travel before the unit counts as having moved. A float epsilon, not a
        /// game rule - a path of waypoints placed on the models' own positions can land a hair off zero, and any
        /// deliberate move clears it by orders of magnitude.
        /// </summary>
        public const float MinDistanceInches = 0.0001f;

        /// <summary>Where each of <paramref name="unit"/>'s models stands now, in model order.</summary>
        public static List<Position> Snapshot(IUnit unit) => unit.Models.Select(model => model.Position).ToList();

        /// <summary>
        /// Stamps <paramref name="unit"/> when any model now stands more than <see cref="MinDistanceInches"/> (on the
        /// table plane) from where <paramref name="before"/> recorded it. Returns whether it moved. A declined or
        /// zero-length move stamps nothing.
        /// </summary>
        public static bool StampIfMoved(IUnit unit, IReadOnlyList<Position> before)
        {
            List<IModel> models = unit.Models;
            for (int i = 0; i < models.Count && i < before.Count; i++)
            {
                if (Position.GetDistance2D(models[i].Position, before[i]) > MinDistanceInches)
                {
                    Stamp(unit);
                    return true;
                }
            }
            return false;
        }

        /// <summary>Stamps <paramref name="unit"/> (idempotent - a second move this round finds the token there).</summary>
        public static void Stamp(IUnit unit)
        {
            if (!unit.Tokens.HasToken(TokenType.MovedThisRound))
            {
                unit.Tokens.AddToken(TokenDefinitionCatalog.Create(TokenType.MovedThisRound));
            }
        }
    }
}
