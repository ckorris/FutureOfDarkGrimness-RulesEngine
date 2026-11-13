using System.Collections.Generic;
using FDG.Utilities;

namespace FDG
{
    /// <summary>
    /// #471: the two-band reposition placement (Teleport 3.6: 3" with Advance/Charge, 6" with Rush), in one
    /// place so the stage that reads the band back off a reply and every resolver that previews it agree.
    /// A request with <c>FreeDistanceFromStartInches</c> > 0 lets each model land anywhere within
    /// <c>MaxDistanceFromStartInches</c>; a model past the free distance puts the WHOLE placement in the outer
    /// band, with whatever consequence the stage attached.
    /// </summary>
    public static class PlacementBandRules
    {
        /// <summary>Whether one model's destination is past the free radius around where it started. The
        /// epsilon is the start-radius one (<see cref="PlacementUtilities.StartRadiusEpsilonInches"/>), so a
        /// spot the resolver clamped to exactly the free radius reads as inside it.</summary>
        public static bool IsPastFreeDistance(Position candidate, Position start, float freeInches)
        {
            if (freeInches <= 0f) return false;
            return Position.GetDistance2D(candidate, start) > freeInches + PlacementUtilities.StartRadiusEpsilonInches;
        }

        /// <summary>Whether any (start, destination) pair uses the outer band.</summary>
        public static bool AnyPastFreeDistance(IEnumerable<(Position Start, Position End)> placements, float freeInches)
        {
            if (freeInches <= 0f) return false;
            foreach ((Position start, Position end) in placements)
            {
                if (IsPastFreeDistance(end, start, freeInches)) return true;
            }
            return false;
        }

        /// <summary>
        /// The outer band's standoff rule: a placement that uses the outer band may not leave any of the
        /// unit's models inside the 1" enemy standoff - the unit would owe a charge (#206) that the
        /// outer band's Rush forbids. <paramref name="usesOuterBand"/> is the whole placement's band;
        /// <paramref name="finalPoses"/> is EVERY living model of the unit where it would end up, moved or
        /// not. Measured exactly as the live gate measures (<see cref="ForcedChargeUtilities.FindContacts"/>).
        /// </summary>
        public static bool OuterBandEndsInStandoff(bool usesOuterBand,
            IReadOnlyList<ForcedChargeUtilities.StandoffPose> finalPoses,
            IReadOnlyList<ForcedChargeUtilities.StandoffPose> enemyPoses)
        {
            return usesOuterBand && ForcedChargeUtilities.FindContacts(finalPoses, enemyPoses).Count > 0;
        }
    }
}
