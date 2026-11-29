using System.Collections.Concurrent;
using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Utilities;

namespace FDG.Stages
{
    /// <summary>
    /// A defender engaged during the current action, with its remaining wounds captured the first time it
    /// was targeted. <see cref="ICombatActionContext.AttackedDefenders"/>.
    /// </summary>
    public readonly struct AttackedDefender
    {
        public DataBinding<UnitData> Defender { get; }
        public float RemainingWoundsAtStart { get; }

        /// <summary>
        /// #432: how far away the shooter was when it first targeted this defender (closest living models, base
        /// to base) - the "shot from over 9\" away" the 3.6 morale rules (Hive Bond, Hold the Line, Valiant) read
        /// when the shooting triggers a morale test. Null for a defender registered by a non-shooting action.
        /// </summary>
        public float? ShotFromInches { get; }

        public AttackedDefender(DataBinding<UnitData> defender, float remainingWoundsAtStart,
            float? shotFromInches = null)
        {
            Defender = defender;
            RemainingWoundsAtStart = remainingWoundsAtStart;
            ShotFromInches = shotFromInches;
        }
    }

    /// <summary>
    /// #371 Declare First: one shot aimed but not yet rolled. The shoot action's declarations sit in
    /// <see cref="ICombatActionContext.PendingDeclarations"/> in firing order, and ride the weapon
    /// request out to the resolvers so a player still choosing weapons can see what is already committed.
    /// </summary>
    /// <param name="Weapon">The declared weapon.</param>
    /// <param name="TargetUnit">The unit it was aimed at. May since have been destroyed - the shots are
    /// then lost, which is the risk the mode exists to create.</param>
    /// <param name="Copies">How many copies of the weapon will fire, after #276 line-of-sight trimming
    /// and #340 one-at-a-time splitting.</param>
    public readonly record struct PendingDeclaration(
        Weapon Weapon, DataBinding<UnitData> TargetUnit, int Copies);

    //TODO: There's lots of info that's specific to parts of the melee process.
    //Having a query handler like the combat metadata could be an improvement.
    public interface ICombatActionContext : IGameContextAccessor
    {
        public DataBinding<UnitData> AttackingUnit { get; }

        public DataBinding<UnitData> DefendingUnit { get; }

        /// <summary>
        /// The unit that charged into this melee, captured at context creation and never reassigned by
        /// <see cref="SwapCombatRoles"/>. Null for non-charging contexts (shooting, strike-back). #020:
        /// the charger is Fatigued for charging even when a Counter unit denies it a swing.
        /// </summary>
        public DataBinding<UnitData>? ChargingUnit { get; }

        /// <summary>
        /// True once the defender has actually struck back in this melee. #020: a unit that strikes back
        /// becomes Fatigued, so <c>ApplyFatigueStage</c> reads this to decide whether to fatigue it.
        /// </summary>
        public bool DefenderStruckBack { get; }

        /// <summary>Record that the defender struck back this melee. Idempotent.</summary>
        public void RegisterDefenderStruckBack();

        /// <summary>
        /// #423 B1: the defender's Parry dice pool for THIS attack - sized by ParryHitsStage when the attack's first
        /// hits land and spent across every weapon profile the attacker swings. A strike-back is a new context (a
        /// new attack, a fresh pool); a Counter role swap resets it because the parrying side changes. Handed to each
        /// melee swing's <see cref="ICombatMetadata.ParryBudget"/> by <see cref="ConsumeAttackIntoContext"/>.
        /// </summary>
        public ParryBudget ParryBudget { get; }

        /// <summary>
        /// #470: the spendable-marker decisions (Spotters, Tags) of THIS attack, so every weapon group against a
        /// target folds the bonus the first group's prompt bought. Same lifetime as <see cref="ParryBudget"/>: a
        /// strike-back is a new context, a Counter role swap resets it. Handed to every weapon attack's
        /// <see cref="ICombatMetadata.MarkerSpends"/> by <see cref="ConsumeAttackIntoContext"/>.
        /// </summary>
        public MarkerSpendLedger MarkerSpends { get; }

        /// <summary>
        /// #381/#391: the units the <c>PostCombatMoveGate</c> just repositioned (Harassing family) this
        /// action, in the order they moved - empty when no post-combat move actually happened. Appended
        /// by <c>PostMeleeStage</c> (either combatant, #391) / <c>PostShootStage</c>, drained one entry
        /// per pass by <c>RetreatingStrikePostCombatStage</c> - the narrow hand-off that lets the
        /// move-end strike fire on the REAL final positions without adding a hook inside the gate's
        /// move execution. A list, not a single slot: in a mirror match BOTH melee combatants can
        /// Harass, and each carrier gets its own strike window.
        /// </summary>
        public List<DataBinding<UnitData>> PostCombatMovers { get; }

        /// <summary>
        /// #197 P20: this shoot action is only legal because an enemy carries a Quick Shot mark ("friendly
        /// units get Quick Shot AGAINST it once"), so only marked units may be shot. Decided once by
        /// <c>ChooseActionStage</c>'s shoot gate - which is the only place that knows how far the unit
        /// moved - and carried here so <c>ChooseRangedAttackStage</c> narrows its target list the same way.
        /// Always false in melee and for any shot taken without rushing.
        /// </summary>
        public bool MarkedTargetsOnly { get; }

        /// <summary>
        /// Whether the attacking unit moved earlier this activation (sourced from the parent
        /// <c>IUnitActionContext.HasMoved</c> at creation, same value every CombatMetadata carries).
        /// #325: exposed so ChooseRangedAttackStage's pre-roll forecast evaluates movement-gated hit
        /// rules (Indirect's -1 after moving) exactly as the roll will.
        /// </summary>
        public bool AttackerMoved { get; }

        public IReadOnlyDictionary<Weapon, int> AvailableWeapons { get; }
        public IReadOnlyDictionary<Weapon, int> AlreadyUsedWeapons { get; }

        /// <summary>
        /// #319: weapons the player chose to HOLD FIRE with this action - out of
        /// <see cref="AvailableWeapons"/>, but deliberately NOT in <see cref="AlreadyUsedWeapons"/>, which
        /// means "has fired" and is what decides whether the action can still be backed out of and whether
        /// morale is owed. Declining is not firing.
        /// </summary>
        public IReadOnlyDictionary<Weapon, int> DeclinedWeapons { get; }

        /// <summary>
        /// #319: drop <paramref name="weaponToDecline"/> from this action's available pool without firing it
        /// (see <see cref="DeclinedWeapons"/>). Nothing is spent: a Limited weapon keeps its once-per-game
        /// shot, and a declined resolve-first weapon (Deadly/Takedown) stops gating the unit's other weapons.
        /// Throws if the weapon is not available, mirroring <see cref="SetAttackWeapon"/>.
        /// </summary>
        public void DeclineWeapon(Weapon weaponToDecline);

        public IReadOnlyList<DataBinding<ModelData>> InRangeAttackingModels { get; }

        public IReadOnlyList<DataBinding<ModelData>> InRangeDefendingModels { get; }

        /// <summary>
        /// Restricts the attacking models that may strike to <paramref name="models"/> and rebuilds the
        /// available melee-weapon pool from only their weapons (#017). Called by
        /// <see cref="DetermineInRangeAttackersStage"/> after pile-in settles positions.
        /// </summary>
        public void SetInRangeAttackers(IReadOnlyList<DataBinding<ModelData>> models);

        /// <summary>
        /// Records the defending models that may strike back (#017). Called by
        /// <see cref="DetermineInRangeDefendersStage"/>; consumed when the roles swap on strike-back.
        /// </summary>
        public void SetInRangeDefenders(IReadOnlyList<DataBinding<ModelData>> models);

        /// <summary>True while a queued attack awaits firing - one per <see cref="SetAttackWeapon"/>,
        /// consumed by <see cref="ConsumeAttackIntoContext"/>.</summary>
        public bool HasPendingAttack { get; }

        /// <summary>
        /// #340: commit exactly ONE copy of the just-queued attack and hand the rest back to
        /// <see cref="AvailableWeapons"/>, so the weapon is offered again and every copy picks its own
        /// target UNIT as well as its own victim model (Takedown / Sniper - each rifle aims separately).
        /// <paramref name="copiesHeldBack"/> reports how many went back into the pool.
        /// <para>Supersedes #157's split-the-volley-into-single-shots, which gave each shot its own model
        /// pick but locked the whole burst onto the unit chosen for the first one.</para>
        /// Edits the attack queued LAST, which is the one just committed - both callers run immediately
        /// after <see cref="SetAttackWeapon"/>. No-op when nothing is queued.
        /// <para>#371: "last", not "only". Under Declare First earlier declarations are still waiting in
        /// the queue when a new weapon is aimed; the original single-entry guard silently skipped the
        /// split for every weapon after the first, firing a Takedown volley as one burst.</para>
        /// </summary>
        public void AimPendingAttackOneCopyAtATime(out int copiesHeldBack);

        /// <summary>#276: cap the just-queued attack's weapon count at <paramref name="maxCount"/> - the
        /// copies carried by models that can actually shoot the chosen target (range + line of sight).
        /// Edits the LAST queued attack (see <see cref="AimPendingAttackOneCopyAtATime"/> for why last
        /// rather than only); no-op when nothing is queued or the cap wouldn't lower the count.</summary>
        public void TrimPendingAttack(int maxCount);

        /// <summary>Drop any queued attacks — the burst's target died mid-way, the leftover shots fizzle (#157).</summary>
        public void ClearPendingAttacks();

        /// <summary>
        /// #371 Declare First: the weapon and declared target at the head of the pending queue, without
        /// consuming it. False when nothing is queued. <paramref name="target"/> is null for an attack
        /// queued by the melee path, which aims at <see cref="DefendingUnit"/> rather than declaring.
        /// </summary>
        public bool TryPeekPendingAttack(out Weapon weapon, out DataBinding<UnitData>? target);

        /// <summary>
        /// #371 Declare First: discard the head of the pending queue unfired - its declared target was
        /// destroyed before the shot came round. The weapon stays in <see cref="AlreadyUsedWeapons"/>:
        /// it was committed at declaration and a once-per-game one is already spent.
        /// </summary>
        public void DropNextPendingAttack();

        /// <summary>
        /// #371 Declare First: every attack aimed but not yet rolled this action, in the order they will
        /// fire. Empty in One At A Time, where an attack is consumed before the next weapon is offered.
        /// Read by <c>ChooseRangedAttackStage</c> to tell the resolvers what the unit has already
        /// committed to, so a player picking the third weapon can still see where the first two are aimed.
        /// </summary>
        public IReadOnlyList<PendingDeclaration> PendingDeclarations { get; }

        public float AttackerRemainingWoundsAtStart { get; }

        public float DefenderRemainingWoundsAtStart { get; }

        /// <summary>
        /// #419: the wounds the attacker had already taken THIS ACTIVATION when this melee context snapshotted
        /// it (with <see cref="AttackerRemainingWoundsAtStart"/>) - read off the activation's wound ledger
        /// (<see cref="Rules.Dispatch.WoundsTakenThisActivation"/>). Core Rules v3.6.0's melee result compares
        /// "the number of wounds each unit took during this activation", so a charger that lost a model to a
        /// Dangerous Terrain test on its charge move carries it into the comparison. 0 for a ranged action.
        /// Swaps with the roles (<see cref="SwapCombatRoles"/>), like the remaining-wounds snapshots.
        /// </summary>
        public float AttackerWoundsTakenBeforeMelee { get; }

        /// <summary>
        /// #419: as <see cref="AttackerWoundsTakenBeforeMelee"/>, for the defender, snapshotted when it is set
        /// (<see cref="SetDefender"/>, before any Impact hit) - a Breath Attack or spell that struck it earlier in
        /// the activation counts toward the wounds it took.
        /// </summary>
        public float DefenderWoundsTakenBeforeMelee { get; }

        /// <summary>
        /// Per-model remaining wounds captured at the start of the melee (both units), keyed by model
        /// reference. Empty for a ranged action. Lets a post-melee reflect rule (#197 P11 Retaliate /
        /// Deathstrike) measure exactly how many wounds each rule-bearing MODEL took, and which were killed,
        /// by comparing against the current state - the per-model attribution the owner ruled for.
        /// </summary>
        public IReadOnlyDictionary<DataReference, float> ModelRemainingWoundsAtStart { get; }

        public void AddResult<TResult>(TResult result);

        public bool QueryForResult<TResult>(out TResult result);

        public void SetDefender(DataBinding<UnitData> defendingUnit);

        /// <summary>
        /// Distinct defender unit references this attacker has already engaged during the current action.
        /// Used by ranged shooting to enforce the 2-targets-per-shoot-action rule.
        /// </summary>
        public IReadOnlyCollection<DataReference> AttackedDefenderRefs { get; }

        /// <summary>
        /// Every distinct defender engaged this action, in the order they were first targeted, each paired
        /// with its remaining wounds at the moment it was first targeted - i.e. before this attacker had
        /// dealt it any damage. Shooting resolves morale once per entry after the whole activation, so
        /// whether the action wounded the defender is measured against the wounds it started with, not
        /// against a mid-volley snapshot. See <c>ResolveRangedMoraleStage</c>.
        /// </summary>
        public IReadOnlyList<AttackedDefender> AttackedDefenders { get; }

        /// <summary>
        /// Add a defender to <see cref="AttackedDefenderRefs"/> and <see cref="AttackedDefenders"/>. Safe to
        /// call multiple times with the same defender; only the first call snapshots its wounds (and, for a
        /// shooting action, the distance it was shot from - #432).
        /// </summary>
        public void RegisterAttackedDefender(DataBinding<UnitData> defender);

        /// <summary>
        /// #432: the charge distance <paramref name="unit"/> was charged from in this melee - the pre-charge gap
        /// (closest models, base to base) snapshotted at the charger's activation start - or null when
        /// <paramref name="unit"/> was not the charged unit (it IS the charger, the action is not a charge, or the
        /// snapshot has no entry for it). Read by <c>RollForMoraleStage</c> so the melee loser's morale rules can
        /// tell "charged from over 6\" away" (Hive Bond, Hold the Line, Valiant).
        /// </summary>
        public float? ChargedFromInchesFor(IUnit unit);

        /// <summary>
        /// #478 correction (0d): decides whether the charge at the chosen <see cref="DefendingUnit"/> is "the closest valid
        /// target" (<see cref="ClosestValidTarget.IsClosestChargeTarget"/>) and, for a charger with a rule that reads it,
        /// logs which way it went. Called by <c>ChooseMeleeDefenderStage</c> as the defender is chosen, so the line reads
        /// before the Impact hits; cached per defender, so every swing of the charge reads this same answer (a swing
        /// consumed without the call - a bare harness - decides it then). False when the action is not a charge.
        /// </summary>
        public bool DecideChargeAtClosestValidTarget();

        /// <summary>
        /// #480: the same judgement for a CANDIDATE defender, without choosing it, logging or caching - what the defender
        /// chooser marks on its options, so the mark and the swings read one definition. False when not a charge.
        /// </summary>
        public bool WouldChargeAtClosestValidTarget(IUnit candidate);

        /// <summary>
        /// #478 correction (0b): the closest-valid-target mark of the queued SHOT aimed at <paramref name="target"/> - the
        /// next one to fire when it is aimed there, else the latest one queued at it; false when none is. Read by the
        /// shooting extra-attack window (Takedown Shot: "when this model shoots ... against the target"), which runs
        /// between the weapon / target choice and the volley, so its extra shot carries the chosen row's mark.
        /// </summary>
        public bool IsQueuedShotAtClosestValidTarget(DataBinding<UnitData> target);

        /// <summary>
        /// Swaps the attacker and defender roles for the rest of this melee (Counter: the charged unit
        /// strikes first, the charger strikes back). Rebuilds the available-weapon pool from the new
        /// attacker and clears the charging flag — the new (formerly defending) attacker is not charging.
        /// </summary>
        public void SwapCombatRoles();

        public void SetAttackWeapon(Weapon weaponToConsume, out int weaponCount);

        /// <summary>
        /// #371 Declare First: as <see cref="SetAttackWeapon"/>, but the queued attack remembers the unit
        /// it was aimed at, so several may sit in the queue aimed at different targets and each still
        /// fires at its own. <see cref="ConsumeAttackIntoContext"/> makes the remembered target the
        /// defender as it dequeues. One-at-a-time shooting takes the same path with a single entry in
        /// flight, so there is one code path, not a mode branch.
        /// </summary>
        /// <param name="isClosestValidTarget">#478: the chooser's decision that <paramref name="target"/> is this
        /// weapon's closest valid target (<c>WeaponTargetStats.IsClosestValidTarget</c> of the chosen row). It rides
        /// the queued attack, so a Declare First volley keeps the judgement made when it was aimed.</param>
        public void SetAttackWeaponAtTarget(Weapon weaponToConsume, DataBinding<UnitData> target,
            out int weaponCount, bool isClosestValidTarget = false);

        public ICombatMetadata ConsumeAttackIntoContext(IGameContext gameContext);
    }

    public class CombatActionContext : ICombatActionContext
    {
        public DataBinding<UnitData> AttackingUnit { get; private set; }

        public DataBinding<UnitData> DefendingUnit { get; private set; }

        // Immutable capture of the charging unit (#020). Set once at construction from the initial
        // attacker when isCharging; SwapCombatRoles (Counter) deliberately leaves it alone so the
        // charger is recoverable even after the roles flip.
        public DataBinding<UnitData>? ChargingUnit { get; }

        public bool DefenderStruckBack { get; private set; }

        public void RegisterDefenderStruckBack() => DefenderStruckBack = true;

        public ParryBudget ParryBudget { get; } = new ParryBudget();

        public MarkerSpendLedger MarkerSpends { get; } = new MarkerSpendLedger();

        // #381/#391: see the interface doc. Plain mutable hand-off between the Post*Stages and
        // RetreatingStrikePostCombatStage; never survives past the action.
        public List<DataBinding<UnitData>> PostCombatMovers { get; } = new();

        public bool MarkedTargetsOnly { get; }

        public IReadOnlyList<DataBinding<ModelData>> InRangeAttackingModels { get; private set; }
            = new List<DataBinding<ModelData>>();

        public IReadOnlyList<DataBinding<ModelData>> InRangeDefendingModels { get; private set; }
            = new List<DataBinding<ModelData>>();

        public IReadOnlyDictionary<Weapon, int> AvailableWeapons => _availableWeapons;

        public IReadOnlyDictionary<Weapon, int> AlreadyUsedWeapons => _alreadyUsedWeapons;

        public IReadOnlyDictionary<Weapon, int> DeclinedWeapons => _declinedWeapons;

        public float AttackerRemainingWoundsAtStart { get; private set; }

        public float DefenderRemainingWoundsAtStart { get; private set; }

        public float AttackerWoundsTakenBeforeMelee { get; private set; }

        public float DefenderWoundsTakenBeforeMelee { get; private set; }

        public IReadOnlyDictionary<DataReference, float> ModelRemainingWoundsAtStart => _modelRemainingWoundsAtStart;
        private readonly Dictionary<DataReference, float> _modelRemainingWoundsAtStart = new();

        // Snapshots every model's remaining wounds (only in melee - reflect is a melee-only mechanic), keyed
        // by model reference so a Counter role-swap needs no re-keying. Called once per unit before any swing:
        // the attacker at construction, the defender when it is set.
        private void SnapshotModelWounds(DataBinding<UnitData> unit)
        {
            if (!_isMelee) return;
            foreach (DataBinding<ModelData> model in unit.GetValue().ModelBindings)
            {
                ModelData m = model.GetValue();
                _modelRemainingWoundsAtStart[model.Reference] = m.TotalWounds - m.WoundsDealt;
            }
        }

        public IGameContext GameContext { get; }

        // The attack set up by SetAttackWeapon and consumed by the next FireStage/SwingMeleeWeaponStage
        // entry. BurstIndex is how many copies of that weapon this action has already fired (0 for a
        // whole-volley attack) — carried into CombatMetadata so the attack beat animates each of a
        // Takedown weapon's one-at-a-time shots from a different carrier (#276/#340).
        //
        // #371: Target is the unit the attack was DECLARED against, or null for the melee path (which
        // aims at DefendingUnit and never declares). Under Declare First several entries sit here at
        // once, each aimed somewhere different, which is the whole reason the target rides the entry
        // rather than living in the single DefendingUnit field.
        //
        // A List used as a FIFO rather than a Queue: attacks are consumed from the front, but the two
        // #276/#340 adjusters edit the one just added at the BACK, which a Queue cannot express. Never
        // more than a unit's weapon count long, so removing from index 0 is free.
        //
        // #478: Closest is the chooser's "this is the weapon's closest valid target" for a shot (false for the melee
        // path, which decides the charge's own fact at consumption).
        private readonly List<(Weapon Weapon, int Count, int BurstIndex, DataBinding<UnitData>? Target, bool Closest)>
            _pendingAttacks = new List<(Weapon, int, int, DataBinding<UnitData>?, bool)>();

        // #340: copies of each weapon already fired this action, for the burst index above. Keyed by the
        // pool's own representative instance (the same one SetAttackWeapon consumes and
        // AimPendingAttackOneCopyAtATime puts back), so a one-at-a-time weapon keeps its count across the
        // passes through ChooseRangedAttackStage.
        private readonly Dictionary<Weapon, int> _copiesFiredThisAction = new Dictionary<Weapon, int>();

        public bool HasPendingAttack => _pendingAttacks.Count > 0;

        public IReadOnlyList<PendingDeclaration> PendingDeclarations =>
            _pendingAttacks
                .Where(pending => pending.Target != null)
                .Select(pending => new PendingDeclaration(pending.Weapon, pending.Target!, pending.Count))
                .ToList();

        private ConcurrentDictionary<Weapon, int> _availableWeapons;

        private ConcurrentDictionary<Weapon, int> _alreadyUsedWeapons = new ConcurrentDictionary<Weapon, int>();

        // #319: held-fire weapons. Kept apart from _alreadyUsedWeapons on purpose - see DeclinedWeapons.
        private ConcurrentDictionary<Weapon, int> _declinedWeapons = new ConcurrentDictionary<Weapon, int>();

        private HashSet<DataReference> _attackedDefenderRefs = new HashSet<DataReference>();

        private readonly List<AttackedDefender> _attackedDefenders = new List<AttackedDefender>();

        public IReadOnlyCollection<DataReference> AttackedDefenderRefs => _attackedDefenderRefs;

        public IReadOnlyList<AttackedDefender> AttackedDefenders => _attackedDefenders;

        public void RegisterAttackedDefender(DataBinding<UnitData> defender)
        {
            // Snapshot on first sight only. A later weapon aimed at the same unit must not re-baseline its
            // wounds, or the wounds-taken check would be measured against damage we already dealt.
            if (_attackedDefenderRefs.Add(defender.Reference))
            {
                // #432: the shooting distance the ranged morale test's "shot from over 9\"" rules read, taken
                // before any of this action's shots land (the same closest-models, base-to-base measurement the
                // hit stages use for the attack itself).
                float? shotFrom = _isMelee
                    ? null
                    : UnitCompareUtilities.MinDistanceBetweenUnits(AttackingUnit.GetValue(), defender.GetValue(),
                        out _, out _, includeVertical: true);
                _attackedDefenders.Add(new AttackedDefender(defender, defender.GetValue().RemainingWounds,
                    shotFrom));
            }
        }

        public float? ChargedFromInchesFor(IUnit unit)
        {
            if (ChargingUnit == null || _activationContext == null || unit == null) return null;
            if (unit.ID == ChargingUnit.GetValue().ID) return null;

            return _activationContext.TryGetActivationStartDistanceTo(unit.ID, out float distance) ? distance : null;
        }

        private QueryableResults _queryableResults = new QueryableResults();

        // Whether the attacking unit moved earlier this activation. Carried into each
        // CombatMetadata so hit-roll rules (Indirect) can read it; sourced from the
        // parent IUnitActionContext.HasMoved at child-context creation.
        private readonly bool _attackerMoved;

        public bool AttackerMoved => _attackerMoved;

        // Whether this is the melee branch (vs. shooting). Carried into each CombatMetadata
        // so melee-only hit-roll rules (Furious) can gate on it; the hit-roll stages are shared.
        private readonly bool _isMelee;

        // Whether the attacking unit is charging (the charger's swing, not a strike-back).
        // Melee is only ever entered via Charge, so the charger's swing is charging; StrikeBackStage
        // builds its role-swapped context with isCharging:false. Carried into each CombatMetadata
        // so charge-only rules (Thrust) can gate on it. Cleared by SwapCombatRoles (a Counter swap makes
        // the formerly-defending unit the attacker, and it is not charging).
        private bool _isCharging;

        // #197: the activation context of the charging unit, consulted once the defender is known to recover
        // how far away that defender was before the charger moved. Null for shooting and for the strike-back
        // context (neither is a charge), and null on the resolver-less simulator paths.
        private readonly IUnitActionContext? _activationContext;

        // #197 (P15): the Unpredictable die, rolled once per attack ACTION and cached so every weapon of the
        // action shares one branch. Null until the first ConsumeAttackIntoContext resolves it; reset by
        // SwapCombatRoles so the new attacker (Counter) rolls its own branch. A die is consumed only when the
        // attacker actually carries an applicable Unpredictable rule (UnpredictableBranchResolver).
        private EUnpredictableBranch? _unpredictableBranch;


        public CombatActionContext(IGameContext gameContext, DataBinding<UnitData> attackingUnit, bool isMelee,
            bool attackerMoved = false, bool isCharging = false, IUnitActionContext? activationContext = null,
            bool markedTargetsOnly = false)
        {
            GameContext = gameContext;
            AttackingUnit = attackingUnit;
            ChargingUnit = isCharging ? attackingUnit : null;
            MarkedTargetsOnly = markedTargetsOnly;
            _attackerMoved = attackerMoved;
            _isMelee = isMelee;
            _isCharging = isCharging;
            _activationContext = activationContext;
            if(isMelee)
            {
                _availableWeapons = WeaponPool.GroupByProfile(attackingUnit.GetValue().GetMeleeWeapons());

            }
            else
            {
                _availableWeapons = WeaponPool.GroupByProfile(attackingUnit.GetValue().GetRangedWeapons());

            }

            AttackerRemainingWoundsAtStart = attackingUnit.GetValue().RemainingWounds;
            AttackerWoundsTakenBeforeMelee = WoundsTakenBeforeMelee(attackingUnit);
            SnapshotModelWounds(attackingUnit);
        }

        // #419: the activation's wound ledger at the moment the melee snapshots this unit. Melee only - the melee
        // result is its one reader.
        private float WoundsTakenBeforeMelee(DataBinding<UnitData> unit) =>
            _isMelee ? WoundsTakenThisActivation.Peek(unit.GetValue()) : 0f;

        public void AddResult<TResult>(TResult result)
        {
            _queryableResults.AddResult(result);
        }

        public bool QueryForResult<TResult>(out TResult result)
        {
            return _queryableResults.QueryForResult(out result);
        }

       
        public void SetAttackWeapon(Weapon weaponToConsume, out int weaponCount) =>
            QueueAttack(weaponToConsume, target: null, closest: false, out weaponCount);

        public void SetAttackWeaponAtTarget(Weapon weaponToConsume, DataBinding<UnitData> target,
            out int weaponCount, bool isClosestValidTarget = false) =>
            QueueAttack(weaponToConsume, target, isClosestValidTarget, out weaponCount);

        private void QueueAttack(Weapon weaponToConsume, DataBinding<UnitData>? target, bool closest,
            out int weaponCount)
        {
            if (_availableWeapons.ContainsKey(weaponToConsume) == false)
            {
                throw new ArgumentException($"{nameof(CombatActionContext)}.{nameof(SetAttackWeapon)} called on weapon " +
                    $"that was not found in available list: {weaponToConsume.Name}");
            }

            _availableWeapons.TryRemove(weaponToConsume, out weaponCount);

            _alreadyUsedWeapons.TryAdd(weaponToConsume, weaponCount);

            _pendingAttacks.Add((weaponToConsume, weaponCount, 0, target, closest));
        }

        public void DeclineWeapon(Weapon weaponToDecline)
        {
            if (_availableWeapons.ContainsKey(weaponToDecline) == false)
            {
                throw new ArgumentException($"{nameof(CombatActionContext)}.{nameof(DeclineWeapon)} called on weapon " +
                    $"that was not found in available list: {weaponToDecline.Name}");
            }

            _availableWeapons.TryRemove(weaponToDecline, out int weaponCount);

            _declinedWeapons.TryAdd(weaponToDecline, weaponCount);
        }

        public void AimPendingAttackOneCopyAtATime(out int copiesHeldBack)
        {
            copiesHeldBack = 0;

            // Always called right after SetAttackWeapon, so the batch to split is the LAST one queued.
            // #371: under Declare First it is not the only one - earlier declarations are still waiting
            // behind it - so this reads the back of the queue rather than requiring a queue of one.
            if (_pendingAttacks.Count == 0) return;

            int last = _pendingAttacks.Count - 1;
            (Weapon weapon, int count, _, DataBinding<UnitData>? target, bool closest) = _pendingAttacks[last];

            _copiesFiredThisAction.TryGetValue(weapon, out int alreadyFired);
            _pendingAttacks[last] = (weapon, 1, alreadyFired, target, closest);
            _copiesFiredThisAction[weapon] = alreadyFired + 1;
            // SetAttackWeapon recorded the whole stack as used; only one copy of it is firing.
            _alreadyUsedWeapons[weapon] = alreadyFired + 1;

            copiesHeldBack = count - 1;
            if (copiesHeldBack > 0)
            {
                // Back into the pool under the SAME key instance, so the next pass through
                // ChooseRangedAttackStage offers this weapon again and SetAttackWeapon finds it.
                _availableWeapons[weapon] = copiesHeldBack;
            }
        }

        public void TrimPendingAttack(int maxCount)
        {
            // Same window as the one-at-a-time commit above: called right after SetAttackWeapon, so the
            // attack to cap is the last one queued (#371 - not necessarily the only one).
            if (_pendingAttacks.Count == 0 || maxCount <= 0) return;

            int last = _pendingAttacks.Count - 1;
            (Weapon weapon, int count, int burstIndex, DataBinding<UnitData>? target, bool closest) =
                _pendingAttacks[last];
            _pendingAttacks[last] = (weapon, Math.Min(count, maxCount), burstIndex, target, closest);
        }

        public void ClearPendingAttacks() => _pendingAttacks.Clear();

        public bool IsQueuedShotAtClosestValidTarget(DataBinding<UnitData> target)
        {
            if (_isMelee || target == default) return false;
            UnitID id = target.GetValue().ID;
            bool Aimed((Weapon, int, int, DataBinding<UnitData>? Target, bool) pending) =>
                pending.Target != null && pending.Target.GetValue().ID.Equals(id);

            if (_pendingAttacks.Count > 0 && Aimed(_pendingAttacks[0])) return _pendingAttacks[0].Closest;
            for (int i = _pendingAttacks.Count - 1; i >= 0; i--)
            {
                if (Aimed(_pendingAttacks[i])) return _pendingAttacks[i].Closest;
            }
            return false;
        }

        public bool TryPeekPendingAttack(out Weapon weapon, out DataBinding<UnitData>? target)
        {
            if (_pendingAttacks.Count == 0)
            {
                weapon = default!;
                target = null;
                return false;
            }

            (weapon, _, _, target, _) = _pendingAttacks[0];
            return true;
        }

        public void DropNextPendingAttack()
        {
            if (_pendingAttacks.Count > 0) _pendingAttacks.RemoveAt(0);
        }

        public void SetDefender(DataBinding<UnitData> defendingUnit)
        {
            DefendingUnit = defendingUnit;
            DefenderRemainingWoundsAtStart = DefendingUnit.GetValue().RemainingWounds;
            DefenderWoundsTakenBeforeMelee = WoundsTakenBeforeMelee(defendingUnit);
            SnapshotModelWounds(defendingUnit);
        }

        public void SetInRangeAttackers(IReadOnlyList<DataBinding<ModelData>> models)
        {
            InRangeAttackingModels = models;
            // Only models in melee range contribute weapons to the swing pool.
            _availableWeapons = WeaponPool.GroupByProfile(MeleeRangeUtilities.GetMeleeWeaponsFromModels(models));
        }

        public void SetInRangeDefenders(IReadOnlyList<DataBinding<ModelData>> models)
        {
            InRangeDefendingModels = models;
        }

        public void SwapCombatRoles()
        {
            (AttackingUnit, DefendingUnit) = (DefendingUnit, AttackingUnit);
            (AttackerRemainingWoundsAtStart, DefenderRemainingWoundsAtStart) =
                (DefenderRemainingWoundsAtStart, AttackerRemainingWoundsAtStart);
            (AttackerWoundsTakenBeforeMelee, DefenderWoundsTakenBeforeMelee) =
                (DefenderWoundsTakenBeforeMelee, AttackerWoundsTakenBeforeMelee);

            // The new attacker (the Counter unit) is striking back into the charge, not charging.
            _isCharging = false;

            // The former defender is now the attacker; its own Unpredictable rule (if any) must roll fresh.
            _unpredictableBranch = null;

            // #423 B1: the roles flipped, so the unit taking hits - and its Parry pool - is a different one.
            ParryBudget.Reset();

            // #470: a different unit is attacking now; its marker claims are its own decision.
            MarkerSpends.Reset();

            // The in-range sets swap with the roles: the former defenders are now the attackers (#017).
            (InRangeAttackingModels, InRangeDefendingModels) = (InRangeDefendingModels, InRangeAttackingModels);

            // Rebuild the melee-weapon pool from the new attacker's in-range models; nothing used yet this swing.
            _availableWeapons = WeaponPool.GroupByProfile(MeleeRangeUtilities.GetMeleeWeaponsFromModels(InRangeAttackingModels));
            _alreadyUsedWeapons.Clear();
            _declinedWeapons.Clear();
            _pendingAttacks.Clear();
            _copiesFiredThisAction.Clear();
        }

        public ICombatMetadata ConsumeAttackIntoContext(IGameContext gameContext)
        {
            if (DefendingUnit == default || _pendingAttacks.Count == 0)
            {
                throw new InvalidOperationException($"Called {nameof(ConsumeAttackIntoContext)} when attack was not set up. " +
                    "Must have all values set before consuming.");
            }

            // Don't clear DefendingUnit — OfferStrikeBackStage needs it after this call.
            (Weapon weapon, int count, int burstIndex, DataBinding<UnitData>? target, bool closestShot) =
                _pendingAttacks[0];
            _pendingAttacks.RemoveAt(0);

            // #371: an attack queued with a declared target aims at THAT unit, not at whatever the last
            // one left in DefendingUnit. Re-pointing here (rather than at declaration time) is what keeps
            // DefenderRemainingWoundsAtStart a per-attack snapshot in both shooting modes. The melee path
            // queues no target and leaves the defender exactly as it set it.
            if (target != null && !ReferenceEquals(target, DefendingUnit)) SetDefender(target);

            return new CombatMetadata(gameContext, AttackingUnit,
                DefendingUnit, weapon, count, _attackerMoved, _isMelee, _isCharging,
                chargeOriginDistanceInches: ChargeOriginDistanceAgainstDefender(),
                unpredictableBranch: ResolveUnpredictableBranch(),
                burstShotIndex: burstIndex,
                // #423 B1: every melee swing of this attack draws on the one Parry pool; shooting never reads it.
                parryBudget: _isMelee ? ParryBudget : null,
                // #470: every weapon group of this attack shares one spendable-marker decision per target.
                markerSpends: MarkerSpends,
                // #478: a shot carries the chooser's decision; the charger's swing the charge's own (judged once per
                // defender from the activation-start snapshot); a strike-back or a Countered charge has none.
                isClosestValidTarget: _isMelee ? DecideChargeAtClosestValidTarget() : closestShot);
        }

        // #478: the charge half of "the closest valid target", decided once per defender (every weapon of the charge reads
        // the same answer) and announced in the log when the charger has a rule that reads it.
        private (UnitID Defender, bool Closest)? _chargeClosest;

        public bool WouldChargeAtClosestValidTarget(IUnit candidate) =>
            _isCharging && _activationContext != null
            && ClosestValidTarget.IsClosestChargeTarget(GameContext, AttackingUnit, candidate, _activationContext, out _);

        public bool DecideChargeAtClosestValidTarget()
        {
            if (!_isCharging || _activationContext == null || DefendingUnit == default) return false;

            IUnit defender = DefendingUnit.GetValue();
            if (_chargeClosest is { } cached && cached.Defender.Equals(defender.ID)) return cached.Closest;

            bool closest = ClosestValidTarget.IsClosestChargeTarget(GameContext, AttackingUnit, defender,
                _activationContext, out string? closerEnemy);
            _chargeClosest = (defender.ID, closest);

            IReadOnlyList<string> readers = ConditionReadership.ClosestTargetReaders(AttackingUnit.GetValue(),
                GameContext.RuleEvaluator.RuleResolver, melee: true);
            if (readers.Count > 0)
            {
                string who = string.Join(", ", readers);
                string charger = AttackingUnit.GetValue().Name;
                GameContext.Log(closest
                    ? $"{charger} charges the closest valid target, {defender.Name} (read by {who})."
                    : closerEnemy != null
                        ? $"{charger} charges {defender.Name}, not the closest valid target - {closerEnemy} was nearer " +
                          $"when the activation began (read by {who})."
                        : $"{charger} charges {defender.Name}, which was not on the table when the activation began - " +
                          $"not the closest valid target (read by {who}).");
            }
            return closest;
        }

        // #197 (P15): roll the Unpredictable die once per attack action, then reuse it for every weapon of
        // the action (cached). UnpredictableBranchResolver rolls only when the attacker carries an applicable
        // rule - or the DEFENDER carries an Unpredictable-granting mark, which the hit stage will claim onto
        // the attacker after this point - so a die is not consumed, and the seeded stream is not shifted,
        // for ordinary attacks.
        private EUnpredictableBranch ResolveUnpredictableBranch()
        {
            _unpredictableBranch ??= UnpredictableBranchResolver.Resolve(
                AttackingUnit.GetValue(), DefendingUnit.GetValue(), _isMelee, GameContext.DiceRoller);
            return _unpredictableBranch.Value;
        }

        // #197: only a charge has a launch distance, and only once the defender is pinned. A unit that was
        // absent from the activation-start snapshot (spawned mid-activation, or a simulator path with no
        // activation context) reports 0, which reads as "not launched from over N inches" for every gate.
        private float ChargeOriginDistanceAgainstDefender()
        {
            if (!_isCharging || _activationContext == null || DefendingUnit == default) return 0f;

            return _activationContext.TryGetActivationStartDistanceTo(
                DefendingUnit.GetValue().ID, out float distance) ? distance : 0f;
        }

        /*
        private class PendingAttack 
        {
            public bool IsReady => DefendingUnit != default && WeaponType != default && WeaponCount != default;

            public DataBinding<UnitData> DefendingUnit = default;

            public Weapon WeaponType = default;

            public int WeaponCount = default;
        }
        */
    }


}