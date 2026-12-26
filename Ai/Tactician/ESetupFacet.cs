namespace FDG.Ai.Tactician
{
    /// <summary>
    /// The Tactician's game-setup behaviours (#501), individually switchable so a bench can measure each
    /// against the bot without it (<see cref="Search.UctOptions.SetupOff"/>).
    /// </summary>
    [Flags]
    public enum ESetupFacet
    {
        None = 0,
        /// <summary>Scores the deployment zones instead of taking the first (facet 1).</summary>
        SideChoice = 1 << 0,
        /// <summary>Deploying units step into cover near their lane (facet 2). Off in play: <see cref="SetupFacets.OffInPlay"/>.</summary>
        Cover = 1 << 1,
        /// <summary>Shooters deploy out of sight of enemy guns (facet 3). Off in play: <see cref="SetupFacets.OffInPlay"/>.</summary>
        Hide = 1 << 2,
        /// <summary>Objective markers stay out of Dangerous terrain (facet 6).</summary>
        ObjectiveTerrain = 1 << 3,
        /// <summary>Deployment lanes are judged by the walk they leave and by the unit's own speed (facet 7).</summary>
        LaneSpeed = 1 << 4,
        /// <summary>Matchup-weighted lane choice at deployment (#191 A5-9). Predates #501 and plays; the flag exists
        /// so a bench can measure what it is worth (facet 4).</summary>
        MatchupLane = 1 << 5,
    }

    /// <summary>Which setup facets play, as opposed to existing only for a bench.</summary>
    public static class SetupFacets
    {
        /// <summary>
        /// Facets switched off in play; the code stays so each can be benched again.
        /// Hiding shooters (facet 3) lost games in the 2026-12-26 bench (about 2.4 points over 1,024 games): the
        /// bot gives up its round-1 shooting and does not step out well afterwards.
        /// Cover at deployment (facet 2) rarely acted and leaned negative in two benches (-0.15 points +- 0.09
        /// over 10,472 games on 2026-12-26, all of it in one list); Chris switched it off the same day.
        /// </summary>
        public const ESetupFacet OffInPlay = ESetupFacet.Hide | ESetupFacet.Cover;
    }
}
