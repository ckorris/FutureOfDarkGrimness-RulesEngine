using System.Diagnostics;
using FDG.Rules.Foundation;
using Newtonsoft.Json;

namespace FDG.Rules.Tokens;

public class TokenContainer : ITokenContainer
{
    [JsonProperty] private List<Token> _tokens = new();

    /// <summary>
    /// #328. Tokens are written on the engine thread and READ on the render thread (the token chips over
    /// every unit, and their hover tooltips, are redrawn every frame). Handing a caller the live list —
    /// or a lazy <c>Where</c> view over it — let the renderer enumerate while a rule mutated, which threw
    /// "Collection was modified" out of the draw loop and killed the window. Every read below therefore
    /// takes this lock and hands back a SNAPSHOT: copying at the call site cannot fix it, because the copy
    /// itself enumerates. Uncontended in the common case; the lists are a handful of entries.
    ///
    /// <para>Events fire OUTSIDE the lock — a handler that called back into the container would otherwise
    /// deadlock or observe a half-applied mutation.</para>
    /// </summary>
    [JsonIgnore] private readonly object _lock = new();

    public event Action<Token>? OnTokenAdded;
    public event Action<Token>? OnTokenRemoved;
    public event Action<Token>? OnTokenCountChanged;

    /// <summary>
    /// #396: a container holding the same tokens (immutable records, shared) and no subscribers -
    /// what deserializing this container's saved form produces. Read under the lock like every other read.
    /// </summary>
    internal TokenContainer Clone()
    {
        TokenContainer clone = new TokenContainer();
        lock (_lock)
        {
            clone._tokens = new List<Token>(_tokens);
        }
        return clone;
    }

    public void AddToken(Token token)
    {
        if (token.Count <= 0)
        {
            Debug.WriteLine($"Tried to add a token of type {token.Type} with a count of 0.");
            return;
        }

        // Decided under the lock, announced after it (see _lock).
        Token? added = null;
        Token? changed = null;
        lock (_lock)
        {

        //If we already have tokens of the same type, owner, payload, AND clear trigger, just add to that
        //pile. The payload must match too: distinct RuleGrant payloads (different granted rules) on the
        //same owner are semantically different tokens and must stay separate entries — without this they
        //would collapse into one count, silently dropping every granted rule but the first. The clear
        //trigger must match for the same reason: two same-delta StatModifier grants with different
        //durations ("next roll" vs "this round") are different buffs — merging them would keep only the
        //first arrival's trigger, giving one of them the wrong lifetime. Payload-less same-trigger tokens
        //merge by type+owner exactly as before (Equals(null, null) is true).
        //#197 P12: magnitude tokens are the one exception to payload-equality stacking. Their payload IS
        //their value, so two 0.33 markers must become one 0.67 marker - matching on payload equality
        //would instead leave a separate entry per ignore event, and the merge below would never fire.
        //Type, owner and clear trigger still have to match, for the same reasons as the general case.
        if (token.Payload is TokenPayload.Magnitude incoming)
        {
            int magnitudeIndex = _tokens.FindIndex(t => t.Type == token.Type
                && t.OwnerUnitID == token.OwnerUnitID
                && t.Payload is TokenPayload.Magnitude
                && Equals(t.ClearTrigger, token.ClearTrigger));

            if (magnitudeIndex < 0)
            {
                _tokens.Add(token);
                added = token;
            }
            else
            {
                Token existingMagnitude = _tokens[magnitudeIndex];
                float summed = ((TokenPayload.Magnitude)existingMagnitude.Payload!).Value + incoming.Value;
                Token merged = existingMagnitude with { Payload = new TokenPayload.Magnitude(summed) };
                _tokens[magnitudeIndex] = merged;
                changed = merged;
            }
        }
        else
        {
            int existingIndex = _tokens.FindIndex(t => t.Type == token.Type && t.OwnerUnitID == token.OwnerUnitID
                && Equals(t.Payload, token.Payload) && Equals(t.ClearTrigger, token.ClearTrigger));
            if (existingIndex < 0)
            {
                _tokens.Add(token);
                added = token;
            }
            else
            {
                Token existing = _tokens[existingIndex];
                Token updated = existing with { Count = existing.Count + token.Count };
                _tokens[existingIndex] = updated;
                changed = updated;
            }
        }
        } // lock

        if (added is { } a) OnTokenAdded?.Invoke(a);
        if (changed is { } c) OnTokenCountChanged?.Invoke(c);
    }

    public void RestoreTokens(IReadOnlyList<Token> snapshot)
    {
        List<Token> removed = new List<Token>();
        List<Token> added = new List<Token>();
        lock (_lock)
        {
            // Tokens are immutable records, so value equality says exactly which entries survived untouched.
            // A pile whose count changed is reported as removed + re-added - simpler than pairing entries
            // up, and every subscriber (network sync, renderer) only reacts to "something changed".
            List<Token> remaining = new List<Token>(snapshot);
            foreach (Token current in _tokens)
            {
                if (!remaining.Remove(current)) removed.Add(current);
            }
            added.AddRange(remaining);
            _tokens = new List<Token>(snapshot);
        }

        foreach (Token token in removed) OnTokenRemoved?.Invoke(token);
        foreach (Token token in added) OnTokenAdded?.Invoke(token);
    }

    public int RemoveTokens(TokenType tokenType, int count = 1)
        => RemoveMatching(entry => entry.Type == tokenType, count);

    public int RemoveTokensWithOwner(TokenType tokenType, UnitID owner, int count = 1)
        => RemoveMatching(entry => entry.Type == tokenType && entry.OwnerUnitID == owner, count);

    public int RemoveTokensWithPayload(TokenType tokenType, UnitID? owner, TokenPayload? payload, int count = 1)
        => RemoveMatching(entry => entry.Type == tokenType && entry.OwnerUnitID == owner
            && Equals(entry.Payload, payload), count);

    public int RemoveFirstTriggerTokens(TokenType tokenType, int count = 1)
        => RemoveMatching(entry => entry.Type == tokenType
            && entry.ClearTrigger is TokenClearTrigger.FirstTrigger, count);

    /// <summary>
    /// Drains up to <paramref name="count"/> tokens from entries satisfying
    /// <paramref name="match"/>, in insertion order, firing OnTokenRemoved when an entry
    /// hits zero and OnTokenCountChanged on a partial draw. Shared by the owner-agnostic
    /// and owner-scoped public removers — they differ only in the predicate.
    /// </summary>
    private int RemoveMatching(Func<Token, bool> match, int count)
    {
        if (count <= 0)
        {
            return 0; //lolwut
        }

        int totalRemoved = 0;
        // Announced after the lock is released (see _lock); order preserved.
        List<(Token Token, bool Removed)> announce = new List<(Token, bool)>();

        lock (_lock)
        {
            for (int i = 0; i < _tokens.Count && totalRemoved < count;)
            {
                Token entry =  _tokens[i];
                if (!match(entry))
                {
                    i++;
                    continue;
                }

                int remaining = count - totalRemoved;
                int takeFromEntry = Math.Min(remaining, entry.Count);
                int newCount = entry.Count - takeFromEntry;
                totalRemoved += takeFromEntry;

                if (newCount == 0) //Drained all tokens from this.
                {
                    _tokens.RemoveAt(i);
                    announce.Add((entry, true));
                }
                else
                {
                    Token updated = entry with { Count = newCount };
                    _tokens[i] = updated;
                    announce.Add((updated, false));
                    i++;
                }
            }
        }

        foreach ((Token token, bool removed) in announce)
        {
            if (removed) OnTokenRemoved?.Invoke(token);
            else OnTokenCountChanged?.Invoke(token);
        }

        return totalRemoved;
    }

    // #191 search perf pass (2026-09-08): the profile put this container at ~19% of the search's CPU,
    // almost all of it reads on units that carry NO tokens (the common case, asked millions of times
    // per search through rule dispatch and the planner). Each read below first checks the count
    // outside the lock: List<T>.Count is a plain field read, and if an add or remove is in flight on
    // another thread, "empty" is a legitimate answer from just before it - the same answer the locked
    // read would give a moment earlier. Everything that returns tokens still snapshots under the lock.
    private bool IsEmptyUnlocked => _tokens.Count == 0;

    public bool HasToken(TokenType tokenType)
    {
        if (IsEmptyUnlocked) return false;
        // A plain loop, not LINQ: this is the Tactician's hottest token read (CanSeizeObjectives /
        // IsInReserve per unit per evaluation) and the lambda allocated a closure every call.
        lock (_lock)
        {
            for (int i = 0; i < _tokens.Count; i++)
            {
                if (_tokens[i].Type == tokenType) return true;
            }
            return false;
        }
    }

    public int GetTokenCount(TokenType tokenType)
    {
        if (IsEmptyUnlocked) return 0;
        int total = 0;
        lock (_lock)
        {
            foreach (Token token in _tokens)
            {
                if (token.Type == tokenType) total += token.Count;
            }
        }

        return total;
    }

    public float GetTokenMagnitude(TokenType tokenType)
    {
        if (IsEmptyUnlocked) return 0f;
        float total = 0f;
        lock (_lock)
        {
            foreach (Token token in _tokens)
            {
                if (token.Type == tokenType && token.Payload is TokenPayload.Magnitude magnitude)
                {
                    total += magnitude.Value * token.Count;
                }
            }
        }

        return total;
    }

    /// <summary>
    /// A SNAPSHOT of the matching tokens (#328) — never the live list and never a lazy view over it, so
    /// the caller may enumerate at leisure (including on the render thread) while the engine keeps
    /// mutating. Callers that used to defend themselves with <c>.ToList()</c> no longer need to; that
    /// copy never actually helped, since it enumerated the live list to make the copy.
    /// </summary>
    public IEnumerable<Token> GetAllTokens(TokenType? tokenType = null)
    {
        if (IsEmptyUnlocked) return Array.Empty<Token>();
        lock (_lock)
        {
            if (_tokens.Count == 0) return Array.Empty<Token>();
            if (tokenType == null) return new List<Token>(_tokens);
            // #474 perf: most asks find nothing of the type (a roll-modifier peek on a unit carrying only
            // its activation token) - no snapshot list for those.
            List<Token>? matching = null;
            for (int i = 0; i < _tokens.Count; i++)
            {
                if (_tokens[i].Type == tokenType) (matching ??= new List<Token>()).Add(_tokens[i]);
            }
            return matching ?? (IEnumerable<Token>)Array.Empty<Token>();
        }
    }

    /// <summary>A snapshot, for the same reason as <see cref="GetAllTokens"/> (#328).</summary>
    public IEnumerable<Token> TokensWithOwner(UnitID owningUnitID)
    {
        if (IsEmptyUnlocked) return Array.Empty<Token>();
        lock (_lock)
        {
            if (_tokens.Count == 0) return Array.Empty<Token>();
            return _tokens.Where(token => token.OwnerUnitID == owningUnitID).ToList();
        }
    }


}