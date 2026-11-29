using FDG.Data;
using FDG.Data.Containers;
using FDG.Replay;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using Newtonsoft.Json;

namespace FDG.SaveLoad
{
    /// <summary>
    /// Serializes a whole <see cref="GameDataStore"/> to a save string and rebuilds it on load.
    /// <para>
    /// Save = type-map fingerprint (with capacities) + every store entry as reference/JSON. Load =
    /// resolve the fingerprint back to a store via <see cref="GameDataStore.CreateFromTypeMap(List{GameDataStore.TypeAndCapacity})"/>,
    /// replay the entries (with retry, since a <see cref="DataBinding{T}"/> field may reference an
    /// entry that hasn't been recreated yet — e.g. an objective's owner <see cref="PlayerID"/>),
    /// then re-wire post-load event subscriptions the JSON constructors intentionally skip.
    /// </para>
    /// </summary>
    public static class GameSaveSerializer
    {
        // v2 (#070): the type map records stable IDs (SaveTypeRegistry) rather than raw Type.FullName, and
        // polymorphic $type payloads inside entries do too (via AllowlistSerializationBinder). Bumped from
        // v1; nothing is distributed, so there are no v1 saves in the wild to migrate — the FullName
        // fallback in ResolveType/the binder is cheap insurance rather than a live compatibility path.
        public const int CurrentVersion = 2;

        /// <param name="replay">#453: the game's recording, embedded so that resuming this save continues it
        /// (<see cref="LoadWithReplay"/>, <c>ReplayRecorder.Continue</c>). Only a real game's save passes one - the
        /// player's save and the #187 recovery save, through <c>FDGServer.SaveGame</c>. Snapshots (replay snapshots,
        /// <c>StoreSnapshot</c>, simulations) and compiled scenarios leave it null, and their output is unchanged. A
        /// recording that never started embeds nothing.</param>
        public static string Save(GameDataStore store, IReplaySource? replay = null) =>
            SaveWithStamp(store, OprRulesVersion.CurrentStamp, replay);

        /// <summary>#484: <see cref="Save(GameDataStore, IReplaySource?)"/> under a given rules stamp instead of this
        /// build's. Only the replay verifier uses it: a snapshot it rebuilds must carry the stamp the recording's build
        /// wrote (<see cref="RulesVersionIn"/>), or every snapshot of a replay recorded before a stamp bump would differ
        /// from its rebuild by that one field.</summary>
        internal static string SaveWithStamp(GameDataStore store, string? rulesVersion, IReplaySource? replay = null)
        {
            GameSaveFile file = new GameSaveFile
            {
                Version = CurrentVersion,
                RulesVersion = rulesVersion,
                TypeMap = store.GetTypeMapWithCapacities()
                    .Select(tc => new SavedTypeEntry(SaveTypeRegistry.GetIdOrFullName(tc.Type), tc.Capacity))
                    .ToList(),
                Entries = store.GetAllDataReferencesAsJson(),
            };

            if (replay?.Header != null)
            {
                // Summary first: anything recorded between the two reads makes the summary undercount, never
                // describe events the bytes do not hold.
                file.ReplaySummary = replay.Summary;
                file.Replay = Convert.ToBase64String(replay.ExportGzip());
            }

            return JsonConvert.SerializeObject(file, Formatting.Indented);
        }

        public static GameDataStore Load(string json) => Load(json, out _);

        /// <summary>
        /// <see cref="Load(string)"/>, also reporting the save's <see cref="GameSaveFile.RulesVersion"/> stamp
        /// (#444 D2): the ruleset it was written under, or null for a save from before the 3.6 upgrade. The stamp
        /// is advisory - a mismatch never refuses the load - and the caller turns it into the amber
        /// <see cref="LegacySaveNotice"/> line.
        /// </summary>
        public static GameDataStore Load(string json, out string? rulesVersion)
        {
            GameSaveFile file = Parse(json);
            rulesVersion = RulesVersionOf(file);
            return Build(file, stampLegacyReserves: true);
        }

        /// <summary>
        /// #453: <see cref="Load(string)"/>, plus the replay the save carries - the gzip bytes of its
        /// <c>.fdgreplay</c>, for <c>ReplayRecorder.Continue</c> - or null when it carries none (a scenario, a save
        /// from before #453 or of an unrecorded game). An unreadable block comes back as an empty array rather than
        /// failing the load: the resume must never depend on the replay, and Continue reports the bad bytes and
        /// starts the recording afresh at the resume.
        /// </summary>
        public static (GameDataStore Store, byte[]? ReplayGzip) LoadWithReplay(string json) => LoadWithReplay(json, out _);

        /// <summary><see cref="LoadWithReplay(string)"/>, also reporting the rules-version stamp as
        /// <see cref="Load(string, out string?)"/> does (#444 D2) - the resume path wants both.</summary>
        public static (GameDataStore Store, byte[]? ReplayGzip) LoadWithReplay(string json, out string? rulesVersion)
        {
            GameSaveFile file = Parse(json);
            rulesVersion = RulesVersionOf(file);
            byte[]? replay = null;
            if (file.Replay != null)
            {
                try
                {
                    replay = Convert.FromBase64String(file.Replay);
                }
                catch (FormatException)
                {
                    replay = Array.Empty<byte>();
                }
            }

            return (Build(file, stampLegacyReserves: true), replay);
        }

        /// <summary>
        /// <paramref name="stampLegacyReserves"/> false is replay playback's load (#454): a replay snapshot is an
        /// exact store from this format, never a legacy save, and must come back exactly as recorded. The legacy
        /// stamp would put an InReserve token on every not-yet-deployed unit of snapshot 0 (taken before
        /// deployment, every model at the origin), where it would linger until that unit's next recorded update.
        /// </summary>
        internal static GameDataStore Load(string json, bool stampLegacyReserves) =>
            Build(Parse(json), stampLegacyReserves);

        /// <summary>#484: the <see cref="GameSaveFile.RulesVersion"/> a save text carries, exactly as written (null when
        /// it has none), read from the top-level properties without materialising the entries. The stamp is written
        /// ahead of the type map and the entries, so the scan stops there.</summary>
        internal static string? RulesVersionIn(string json)
        {
            using var reader = new JsonTextReader(new StringReader(json));
            while (reader.Read())
            {
                if (reader.TokenType != JsonToken.PropertyName || reader.Depth != 1)
                {
                    continue;
                }

                string name = (string)reader.Value!;
                if (name == nameof(GameSaveFile.RulesVersion))
                {
                    return reader.ReadAsString();
                }

                if (name == nameof(GameSaveFile.TypeMap) || name == nameof(GameSaveFile.Entries))
                {
                    return null;
                }

                reader.Skip();
            }

            return null;
        }

        private static string? RulesVersionOf(GameSaveFile file) =>
            string.IsNullOrWhiteSpace(file.RulesVersion) ? null : file.RulesVersion.Trim();

        private static GameSaveFile Parse(string json)
        {
            GameSaveFile? file = JsonConvert.DeserializeObject<GameSaveFile>(json);
            if (file == null)
            {
                throw new InvalidOperationException("Save data could not be parsed.");
            }

            if (file.Version != CurrentVersion)
            {
                throw new InvalidOperationException(
                    $"Unsupported save version {file.Version} (this build expects {CurrentVersion}).");
            }

            return file;
        }

        private static GameDataStore Build(GameSaveFile file, bool stampLegacyReserves)
        {

            List<GameDataStore.TypeAndCapacity> typeMap = file.TypeMap
                .Select(entry => new GameDataStore.TypeAndCapacity(ResolveType(entry.TypeId), entry.Capacity))
                .ToList();

            GameDataStore store = GameDataStore.CreateFromTypeMap(typeMap);

            // Replay entries (with forward-reference retry), rehydrate [JsonIgnore] rule blobs, and rewire
            // the wound subscriptions the JSON constructors skip. Shared with the full-state network sync
            // (GameDataUpdateReceiver) so both rebuild paths behave identically. See StoreReplay.
            StoreReplay.Rebuild(store, file.Entries);

            if (stampLegacyReserves)
            {
                StampLegacyReserves(store);
            }

            return store;
        }

        /// <summary>
        /// Reserve used to be inferred from "every model of this unit sits at the world origin"; it is now
        /// unit state (<see cref="TokenType.InReserve"/>). A save written before that change carries no such
        /// token, so its held-back Ambush units would never be offered to arrive. Re-derive the token once,
        /// on load, from the old positional rule.
        ///
        /// Save-path only, deliberately: the network full-state sync shares StoreReplay but must stay a
        /// faithful mirror of the host's store, and the host already sends the token.
        ///
        /// A unit still awaiting its first deployment also has every model at the origin and gets stamped
        /// here. That is harmless - deployment clears the token the moment it places the unit - and it is
        /// what keeps this from needing a save-version bump (see #178).
        /// </summary>
        internal static void StampLegacyReserves(IReadWriteableGameDataStore store)
        {
            if (!store.IsTypeAssigned<UnitData>()) return;

            foreach (UnitData unit in store.GetAllValues<UnitData>())
            {
                if (!unit.GetIsAlive()) continue;
                if (ReserveRules.IsInReserve(unit)) continue;                              // saved post-change
                if (unit.Tokens.HasToken(TokenType.EmbarkedIn)) continue;                  // aboard a transport
                if (unit.Tokens.HasToken(TokenType.OffTableFromForcedMove)) continue;      // aircraft, flew off

                bool everyLivingModelAtOrigin = true;
                foreach (IModel model in unit.Models)
                {
                    if (!model.GetIsAlive()) continue;
                    if (model.Position.x != 0f || model.Position.z != 0f)
                    {
                        everyLivingModelAtOrigin = false;
                        break;
                    }
                }

                if (everyLivingModelAtOrigin) ReserveRules.PlaceInReserve(unit);
            }
        }

        // Resolve a saved type-map entry's identity: a stable ID first (#070), then a Type.FullName fallback
        // for anything unregistered (an unmapped type, or a hypothetical pre-#070 save that stored FullNames).
        private static Type ResolveType(string typeId)
        {
            if (SaveTypeRegistry.TryGetType(typeId, out Type mapped))
            {
                return mapped;
            }

            // Fallback: a legacy FullName for an unregistered type (SaveTypeRegistry writes plain,
            // never assembly-qualified, FullNames). This is the save's top-level type map, which is
            // attacker-controlled on an untrusted save, so:
            //  - resolve within the engine assembly, or as an UNQUALIFIED core name (primitives like
            //    System.Int32) - the no-comma guard means we never load an arbitrary assembly the way
            //    a qualified Type.GetType would, and
            //  - gate the result through the same allowlist the entry binder uses (#265), so even a
            //    resolvable core type that isn't an allowed leaf/engine type is refused.
            Type? type = typeof(GameDataStore).Assembly.GetType(typeId);
            if (type == null && !typeId.Contains(','))
            {
                type = Type.GetType(typeId);
            }

            if (type == null || !AllowlistSerializationBinder.IsAllowed(type))
            {
                throw new InvalidOperationException(
                    $"Save references type '{typeId}', which is unregistered or outside the load allowlist (#265).");
            }

            return type;
        }
    }
}
