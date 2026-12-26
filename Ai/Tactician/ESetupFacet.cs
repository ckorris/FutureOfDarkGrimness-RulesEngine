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
        /// <summary>Deploying units step into cover near their lane (facet 2).</summary>
        Cover = 1 << 1,
        /// <summary>Shooters deploy out of sight of enemy guns (facet 3).</summary>
        Hide = 1 << 2,
        /// <summary>Objective markers stay out of Dangerous terrain (facet 6).</summary>
        ObjectiveTerrain = 1 << 3,
    }
}
