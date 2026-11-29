
using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using FDG.Utilities;
using System.Collections.Generic;
using System.Linq;

namespace FDG.Stages
{

    public interface IUnitActionContext : IGameContextAccessor
    {
        public DataBinding<UnitData> ActivatingUnit { get; }

        public bool HasMoved { get; }

        public float MoveDistance { get;}

        /// <summary>
        /// #290 — the Advance allowance that was IN FORCE for this activation's move, captured when the
        /// move resolved. The shoot gate has to compare against this rather than re-deriving the
        /// allowance from the unit's live rules, because a one-shot (NextTrigger) granted movement rule -
        /// Robot Legions' "Inspiring Bots" granting Rapid Advance, say - is spent by
        /// <c>ExecuteMoveStage</c> the moment the move resolves. Re-deriving afterwards asks "what could
        /// this unit advance NOW", gets the smaller un-granted number, and calls the legal advance a rush.
        ///
        /// <para>0 until the unit moves; only meaningful when <see cref="HasMoved"/>.</para>
        /// </summary>
        public float MoveShootAllowance { get; }

        public bool HasAttacked { get; }

        /// <summary>
        /// #471: a Teleport actually repositioned the unit this activation. 3.6 gives Teleport only "when
        /// using Advance/Charge ... or Rush actions", so a unit that teleported is not Holding even if it never
        /// takes its Move: its attacks read as made after moving (<see cref="IsNotHolding"/>). The Move action
        /// itself is NOT spent - <see cref="HasMoved"/> stays false until the unit moves.
        /// </summary>
        public bool HasTeleported { get; }

        /// <summary>
        /// #471: the Teleport went past the 3" Advance/Charge band, so this activation is a Rush whatever the
        /// Move's own distance was or will be: no shooting (bar Quick Shot's shoot-after-Rush) and no charging.
        /// </summary>
        public bool RushCommitted { get; }

        /// <summary>#471: the unit used (or is committed to) a moving action this activation - it took its
        /// Move, or it teleported. What "after moving" / "uses Hold actions" conditions read.</summary>
        public bool IsNotHolding { get; }

        /// <summary>#471: records an accepted Teleport that moved at least one model.
        /// <paramref name="pastAdvanceBand"/>: some model went past the 3" band - the Rush commitment.</summary>
        public void RegisterTeleported(bool pastAdvanceBand);

        /// <summary>
        /// The custom action (#010) the player chose in <see cref="ChooseActionStage"/>, handed to
        /// <see cref="CustomActionStage"/> to resolve. Null when no custom action is pending. Set by the
        /// chooser, cleared once the custom-action stage has resolved it (and at activation start).
        /// </summary>
        public AbilityOffer? PendingCustomAction { get; }

        public void SetPendingCustomAction(AbilityOffer offer);

        public void ClearPendingCustomAction();

        /// <summary>
        /// Whether the unit was Shaken at the instant this activation began (snapshotted in
        /// <see cref="Reset"/>). This is the signal that decides Shaken recovery: a unit Shaken
        /// at activation start must idle this activation and recover, whereas a unit that becomes
        /// Shaken *during* its activation keeps the token for its next one. Captured explicitly so
        /// the recovery rule doesn't have to infer "activation start" from the action flags.
        /// </summary>
        public bool StartedActivationShaken { get; }

        /// <summary>
        /// How far <paramref name="enemyUnit"/> was from the activating unit at the instant this activation
        /// began — before the unit moved. This is the distance a charge is *declared* from: the engine models
        /// Charge as the melee attack and the approach as a separate Move action, so "charges an enemy over 9"
        /// away" means the enemy was over 9" away when the unit started its activation and set off. Snapshotted
        /// in <see cref="Reset"/> against every enemy unit, because a charge's defender isn't picked until the
        /// move has already happened and the pre-move geometry is gone.
        ///
        /// False (and 0) for a unit that was dead, unreachable, or absent at activation start. Read by
        /// <c>CombatActionContext</c> to fill <see cref="ICombatMetadata.ChargeOriginDistanceInches"/>.
        /// </summary>
        public bool TryGetActivationStartDistanceTo(UnitID enemyUnit, out float distanceInches);

        /// <summary>
        /// #478 correction (0a): how far ONE model of the activating unit stood from <paramref name="enemyUnit"/> when the
        /// activation began (closest living model of the enemy, 3D base edge - the measure of
        /// <see cref="TryGetActivationStartDistanceTo"/>, which is the minimum of these). Lets "could this unit legally
        /// have charged that enemy" use each model's own charge budget (a joined Fast hero). False for an embarked unit
        /// (its models have no table position; the unit distance, measured from the transport, stands for every model),
        /// for a model that was dead, and for an enemy missing from the snapshot.
        /// </summary>
        public bool TryGetActivationStartModelDistanceTo(UnitID enemyUnit, ModelID model, out float distanceInches);

        /// <summary>
        /// #478 correction (0a): the charge budget that was in force when the unit's move this activation was DECLARED
        /// (unit scalar and per model), recorded by <c>MovementStage</c> from the move's own context - the #290 pattern.
        /// <c>ExecuteMoveStage</c> spends one-shot (NextTrigger) movement grants when the move resolves (Fast, Quick,
        /// Shock Speed Effect ...), so a budget recomputed after the move would be too short. Null when the unit has not
        /// moved this activation (a charge from within reach), in which case nothing has been spent and the live budget
        /// is the true one.
        /// </summary>
        public ChargeBudget? ChargeBudgetAtMove { get; }

        /// <summary>Records <see cref="ChargeBudgetAtMove"/>. Called by <c>MovementStage</c> for every move that was not
        /// cancelled; the last move wins.</summary>
        public void RegisterChargeBudget(ChargeBudget budget);

        /// <param name="advanceAllowanceInches">The Advance budget that was in force for this move -
        /// see <see cref="MoveShootAllowance"/>. Callers must pass the value they computed BEFORE the move
        /// resolved, never a fresh query afterwards.</param>
        public void RegisterMoveFinished(float distance, float advanceAllowanceInches);

        public void RegisterAttackedFinished();

        /// <summary>
        /// #249: whether <paramref name="spellName"/> has already been tried this activation. Caster(X) is
        /// "spend as many tokens as the spell's value to try casting one or more spells (only one try per
        /// spell)" — so casting several *different* spells in one activation is legal, but a failed cast
        /// cannot be re-attempted with the same spell until the caster's next activation. Keyed by name,
        /// which is what identifies a spell in the army-wide list.
        /// </summary>
        public bool HasAttemptedSpell(string spellName);

        /// <summary>Records a cast attempt (see <see cref="HasAttemptedSpell"/>). Called at the moment the
        /// cost is committed, so a failed roll counts as the one try just as a successful one does.</summary>
        public void RegisterSpellAttempt(string spellName);

        /// <summary>
        /// #248: true once ANYTHING irreversible has happened this activation beyond HasMoved/HasAttacked —
        /// an activation-start rule applied (token ops, reposition; a plain rule grant no longer counts, #408 -
        /// see <see cref="ActivationStartTokens"/>), spell tokens were
        /// spent, a custom action resolved, a teleport landed. Gates the "back out to unit selection" offer:
        /// while false (and not moved/attacked), un-picking the unit is safe because re-activating it re-runs
        /// ActivationStartStage against unchanged state.
        /// </summary>
        public bool IrreversibleActionTaken { get; }

        /// <summary>Marks the activation dirty (see <see cref="IrreversibleActionTaken"/>). Called by every
        /// stage at the exact point it commits something that cannot be undone.</summary>
        public void MarkIrreversibleAction();

        /// <summary>
        /// #408: the unit's tokens as they stood when the activation began, captured by
        /// <c>ActivationStartStage</c> before it sweeps or grants anything. A back-out restores them, which
        /// undoes the token-only activation-start abilities (Versatile Attack and friends) without counting
        /// them as irreversible - and brings back a Versatile Defense grant the start-of-activation sweep
        /// retired. Null until that stage runs.
        /// </summary>
        public TokenSnapshot? ActivationStartTokens { get; set; }

        public void Reset(DataBinding<UnitData> activatingUnit);
    }

    public class UnitActionContext : IUnitActionContext
    {
        public IGameContext GameContext { get; private set; }

        public DataBinding<UnitData> ActivatingUnit { get; private set; }

        public bool HasMoved { get; private set; }

        public float MoveDistance { get; private set; } = 0f;

        public float MoveShootAllowance { get; private set; } = 0f;

        public bool HasAttacked { get; private set; }

        public bool HasTeleported { get; private set; }

        public bool RushCommitted { get; private set; }

        public bool IsNotHolding => HasMoved || HasTeleported;

        public void RegisterTeleported(bool pastAdvanceBand)
        {
            HasTeleported = true;
            if (pastAdvanceBand) RushCommitted = true;
        }

        public bool StartedActivationShaken { get; private set; }

        public AbilityOffer? PendingCustomAction { get; private set; }

        // Enemy UnitID -> distance at activation start. Rebuilt each Reset; empty until then.
        private readonly Dictionary<UnitID, float> _distanceAtActivationStart = new Dictionary<UnitID, float>();


        public UnitActionContext(IGameContext gameContext, DataBinding<UnitData> activatingUnit)
        {
            GameContext = gameContext;
            ActivatingUnit = activatingUnit;
        }

        public bool TryGetActivationStartDistanceTo(UnitID enemyUnit, out float distanceInches)
        {
            return _distanceAtActivationStart.TryGetValue(enemyUnit, out distanceInches);
        }

        // #478 0a: (enemy, own model) -> distance at activation start. Empty for an embarked unit.
        private readonly Dictionary<(UnitID Enemy, ModelID Model), float> _modelDistanceAtActivationStart =
            new Dictionary<(UnitID, ModelID), float>();

        public bool TryGetActivationStartModelDistanceTo(UnitID enemyUnit, ModelID model, out float distanceInches)
        {
            return _modelDistanceAtActivationStart.TryGetValue((enemyUnit, model), out distanceInches);
        }

        public ChargeBudget? ChargeBudgetAtMove { get; private set; }

        public void RegisterChargeBudget(ChargeBudget budget) => ChargeBudgetAtMove = budget;

        public void SetPendingCustomAction(AbilityOffer offer)
        {
            PendingCustomAction = offer;
        }

        public void ClearPendingCustomAction()
        {
            PendingCustomAction = null;
        }

        public void RegisterMoveFinished(float distance, float advanceAllowanceInches)
        {
            HasMoved = true;
            MoveDistance = distance;
            MoveShootAllowance = advanceAllowanceInches;
        }

        public void RegisterAttackedFinished()
        {
            HasAttacked = true;
        }

        // #249 — spells tried this activation, by name. Cleared each Reset, like every other per-activation flag.
        private readonly HashSet<string> _attemptedSpells = new HashSet<string>(System.StringComparer.Ordinal);

        public bool HasAttemptedSpell(string spellName) => _attemptedSpells.Contains(spellName);

        public void RegisterSpellAttempt(string spellName) => _attemptedSpells.Add(spellName);

        public bool IrreversibleActionTaken { get; private set; }

        public void MarkIrreversibleAction()
        {
            IrreversibleActionTaken = true;
        }

        public TokenSnapshot? ActivationStartTokens { get; set; }

        //TODO: This pattern sucks, make a new instance of the context each time.
        public void Reset(DataBinding<UnitData> activatingUnit)
        {
            ActivatingUnit = activatingUnit;
            HasMoved = false;
            MoveDistance = 0f;
            MoveShootAllowance = 0f;
            HasAttacked = false;
            HasTeleported = false;
            RushCommitted = false;
            IrreversibleActionTaken = false;
            ActivationStartTokens = null;
            PendingCustomAction = null;
            _attemptedSpells.Clear();
            ChargeBudgetAtMove = null;
            StartedActivationShaken = activatingUnit.GetValue().Tokens.HasToken(TokenType.Shaken);
            SnapshotDistancesToEnemies(activatingUnit);
        }

        // #197: the pre-move geometry a charge is declared from. Captured here, once, because by the time a
        // charge's defender is known the unit has already moved into base contact and the distance it charged
        // from is unrecoverable. Cheap: one min-distance pass per enemy unit, once per activation.
        private void SnapshotDistancesToEnemies(DataBinding<UnitData> activatingUnit)
        {
            _distanceAtActivationStart.Clear();
            _modelDistanceAtActivationStart.Clear();

            IUnit self = activatingUnit.GetValue();
            PlayerID owner = self.PlayerID;

            // #097: an embarked unit's models sit at the origin, so measuring from them records the distance
            // from the table corner — which for a unit that disembarks and charges made every "charges an
            // enemy over 9in away" rule (#197) read garbage. At activation start the unit is physically
            // inside its transport, so the transport's geometry is what the charge is declared from.
            IUnit measureFrom = self;
            if (TransportUtilities.GetTransportId(self) is UnitID transportId)
            {
                UnitData? transport = GameContext.GameDataStore().GetAllValues<UnitData>()
                    .FirstOrDefault(unit => unit.ID == transportId);
                if (transport != null) measureFrom = transport;
            }

            TeamData? ownerTeam = GameContext.GameDataStore().GetAllValues<TeamData>()
                .FirstOrDefault(t => t.IsPlayerOnTeam(owner));
            IReadOnlyList<PlayerID> alliedPlayers = ownerTeam != null
                ? ownerTeam.Players
                : new List<PlayerID> { owner };

            foreach (ArmyData enemyArmy in GameContext.GameDataStore().GetAllValues<ArmyData>()
                         .Where(a => !alliedPlayers.Contains(a.PlayerID)))
            {
                foreach (DataBinding<UnitData> enemyBinding in enemyArmy.UnitBindings)
                {
                    IUnit enemy = enemyBinding.GetValue();
                    if (enemy.GetIsDead()) continue;

                    // Same measurement the charge/melee gates use: living model to living model, closest pair,
                    // including the vertical component.
                    _distanceAtActivationStart[enemy.ID] = UnitCompareUtilities.MinDistanceBetweenUnits(
                        measureFrom, enemy, out _, out _, includeVertical: true);

                    // #478 0a: per own model too (same measure), for per-model charge budgets. Not for an embarked
                    // unit: its models sit at the origin and the transport's distance stands for all of them.
                    if (!ReferenceEquals(measureFrom, self)) continue;
                    foreach (IModel model in self.Models)
                    {
                        if (!model.GetIsAlive()) continue;
                        _modelDistanceAtActivationStart[(enemy.ID, model.ID)] =
                            UnitCompareUtilities.MinDistanceFromModelToUnit(model, enemy, includeVertical: true);
                    }
                }
            }
        }
    }

    public static class IUnitActionContextExtensions
    {
        public static PlayerID ActivatingPlayer(this IUnitActionContext context)
        {
            return context.ActivatingUnit.GetValue().PlayerID;
        }
    }
}