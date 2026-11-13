namespace FDG.Rules.Foundation;

/// <summary>
/// #474 perf: records every threshold an attack's distance is compared against while one estimate is
/// computed, so the caller can reuse the answer for the whole interval between two thresholds.
/// <para>
/// An attack estimate reads its distance in exactly one way: strict comparisons <c>distance &gt; T</c> - a
/// weapon's reach, half its range, a rule's "over 9 inches". Between two neighbouring thresholds every such
/// comparison gives the same answer, so the computation takes the same path and returns the same result.
/// The Tactician's scorer asks for the same volley at ~30 endpoints per decision; keyed on the exact
/// distance its memo hit 7% of the time, keyed on the interval it hits nearly always.
/// </para>
/// <para>
/// THE CONTRACT: any code that branches on an attack's distance must call <see cref="Note"/> with the
/// threshold it compares against. Today that is the estimate's own reach gate and four conditions
/// (DistanceGreaterThan, AttackedFromOverInches, the shot/charge "from over" pair, TargetOverHalfWeaponRange).
/// A reader that does not note its threshold makes the interval memo wrong; <c>TacticianPlanner.VerifyShotMemo</c>
/// recomputes every hit and throws on a difference, and a test plays games with it on.
/// </para>
/// Thread-static: an estimate is computed synchronously on one thread. No recorder, no cost beyond a null check.
/// </summary>
public static class DistanceThresholdProbe
{
    [ThreadStatic] private static List<float>? _sink;

    /// <summary>Starts recording into <paramref name="sink"/> on this thread; returns the previous sink to restore.</summary>
    public static List<float>? Begin(List<float> sink)
    {
        List<float>? previous = _sink;
        _sink = sink;
        return previous;
    }

    public static void End(List<float>? previous) => _sink = previous;

    /// <summary>The distance was compared against <paramref name="threshold"/> (as <c>distance &gt; threshold</c>).</summary>
    public static void Note(float threshold) => _sink?.Add(threshold);
}
