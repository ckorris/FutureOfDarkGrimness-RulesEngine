namespace FDG.Ai
{
    /// <summary>
    /// Which AI drives a player slot (#191, docs/ai-agent-plan.md). Every rung of the Tactician
    /// ladder stays selectable forever so any rung can be benchmarked against any other (plan G4);
    /// the solo-rules bot is the permanent baseline and is never modified (plan D1).
    /// </summary>
    public enum EAiProfile
    {
        SoloRules,
        Tactician,
        /// <summary>
        /// Scripted human stand-in (#191 tooling): holds a defensive line and shoots, moving only
        /// to claim enemy-free objectives. Measurement apparatus for behaviors the advancing solo
        /// bot never elicits (melee armies crossing a held firing line), not a ladder rung.
        /// </summary>
        Gunline,
        /// <summary>
        /// B rung (#191 campaign step 9): the Tactician's policy with a UCT search over macro-actions
        /// deciding each activation. Everything below the activation - movement geometry, targets,
        /// wound assignment - is still the A policy playing out the search's prescription, and any
        /// search failure degrades to plain Tactician (plan G3). Lobby name: "Strategist Bot".
        /// </summary>
        Strategist,
        /// <summary>
        /// Lab-only (#474): the Strategist as it stood before the OPR 3.6 retune - a generated copy
        /// of the policy, scorer, weights and search under <c>Ai/Frozen/V1</c>, searching with the
        /// 3.5-trained <c>StrategistLeafV1</c> net. Exists so the retuned Strategist can be benched
        /// head to head against it in one game. Never offered in the lobby; temporary.
        /// </summary>
        StrategistV1,
        /// <summary>
        /// Lab-only (#474): the Tactician of the same frozen copy - the pre-retune scorer and
        /// generator with no search on top. Live Tactician vs this is the scorer measured on its own
        /// (seconds per game, so thousands of games), free of the search-speed side of a scorer
        /// change. Never offered in the lobby; temporary, like <see cref="StrategistV1"/>.
        /// </summary>
        TacticianV1,
    }
}
