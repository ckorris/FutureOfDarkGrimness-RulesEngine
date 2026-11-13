using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.Stages;
using FDG.Utilities;
using NUnit.Framework;

namespace FDG.Tests
{
    // #191 A4-2 — the (action x macro-action) planner on authored states: objective-seeking beats
    // standing around, favorable charges get taken, the post-move re-entry shoots or passes, and
    // the movement handoff only fires for the planned unit.
    [TestFixture]
    public class TacticianPlannerTests
    {
        private static readonly string[] AllActions =
        {
            ChooseActionStage.MOVEMENT_CHOICE_NAME, ChooseActionStage.CHARGE_CHOICE_NAME,
            ChooseActionStage.SHOOT_CHOICE_NAME, ChooseActionStage.PASS_CHOICE_NAME,
        };

        private GameDataStore _store = null!;
        private TableState _tableState = null!;
        private TacticianPlanner _planner = null!;
        private PlayerID _us;
        private PlayerID _them;

        [SetUp]
        public void SetUp()
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            _tableState = new TableState(_store);
            _planner = new TacticianPlanner(_tableState, new RuleEvaluator(new ProbabilisticDiceRoller()));
            _us = new PlayerID(Guid.NewGuid());
            _them = new PlayerID(Guid.NewGuid());
        }

        [Test]
        public void ObjectiveInReach_PlansAMoveThatSeizesIt()
        {
            _store.Create(new ObjectiveData(new Position(30f, 24f), _store));
            var unit = MakeUnit(_us, 3, Rifle(), atX: 20f, atZ: 24f); // 10" away, rush 12
            _planner.BeginActivation(unit);

            string? action = _planner.ChooseAction(AllActions);
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(unit);

            Assert.That(action, Is.EqualTo(ChooseActionStage.MOVEMENT_CHOICE_NAME));
            Assert.That(move, Is.Not.Null);
            var ends = move!.Select(e => e.Positions[^1]).ToList();
            float centroidDist = Distance(
                new Position(ends.Average(p => p.x), ends.Average(p => p.z)), new Position(30f, 24f));
            Assert.That(centroidDist, Is.LessThanOrEqualTo(TacticalAnalysis.ObjectiveSeizureRadiusInches + 1.5f),
                "the planned move must land on the objective");
        }

        [Test]
        public void FavorableCharge_GetsTaken()
        {
            // A strong melee unit adjacent to a fragile shooting unit, no objectives: charging is
            // clearly the best value trade on the table.
            var brawlers = MakeUnit(_us, 5, Blade(attacks: 3), atX: 20f, atZ: 24f);
            MakeUnit(_them, 3, Rifle(), atX: 26f, atZ: 24f);
            _planner.BeginActivation(brawlers);

            string? action = _planner.ChooseAction(AllActions);
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(brawlers);

            Assert.That(action, Is.EqualTo(ChooseActionStage.CHARGE_CHOICE_NAME));
            Assert.That(move, Is.Not.Null);
            float gap = MovementPlanner.MinEnemyGap(move!,
                MovementPlanner.LiveEnemyFootprints(_tableState, _us));
            Assert.That(gap, Is.LessThanOrEqualTo(0.25f), "a taken charge ends in contact");
        }

        [Test]
        public void MeleeUnitOutOfChargeReach_ApproachesInsteadOfStanding()
        {
            // The A4 gate failure mechanism (#191, twice): a one-step greedy score gave melee units
            // outside charge reach no reason to close. The approach term fixes it: brawlers 24" from
            // lunch, no objectives - the best plan is a move that closes the charge gap.
            var brawlers = MakeUnit(_us, 5, Blade(attacks: 3), atX: 20f, atZ: 24f);
            var lunch = MakeUnit(_them, 3, Rifle(), atX: 44f, atZ: 24f);
            _planner.BeginActivation(brawlers);

            string? action = _planner.ChooseAction(AllActions);
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(brawlers);

            Assert.That(action, Is.EqualTo(ChooseActionStage.MOVEMENT_CHOICE_NAME));
            Assert.That(move, Is.Not.Null);
            var ends = move!.Select(e => e.Positions[^1]).ToList();
            var endCentroid = new Position(ends.Average(p => p.x), ends.Average(p => p.z));
            float closed = Distance(new Position(20f, 24f), new Position(44f, 24f))
                - Distance(endCentroid, new Position(44f, 24f));
            Assert.That(closed, Is.GreaterThanOrEqualTo(6f),
                "the approach must spend most of a rush closing toward the charge target");
        }

        [Test]
        public void ShooterFarFromObjective_ClosesOnIt_InsteadOfFreezing()
        {
            // The a5-2-gate loss mechanism (#191 A5-3): an uncontested objective two moves away
            // and a scary horde out of rifle reach - the on-marker-only objective term scored Hold
            // best (offense 0, retaliation punishes closing) and the army froze while the horde
            // took the marker race. The objective gradient must make the unit start walking.
            _store.Create(new ObjectiveData(new Position(44f, 24f), _store));
            var shooters = MakeUnit(_us, 3, Rifle(), atX: 20f, atZ: 24f); // 24" out
            MakeUnit(_them, 6, Blade(attacks: 3), atX: 44f, atZ: 4f);     // looming, out of range
            _planner.BeginActivation(shooters);

            string? action = _planner.ChooseAction(new[]
            {
                ChooseActionStage.MOVEMENT_CHOICE_NAME, ChooseActionStage.CHARGE_CHOICE_NAME,
                ChooseActionStage.PASS_CHOICE_NAME, // no Shoot: nothing is in range, engine gates it
            });
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(shooters);

            Assert.That(action, Is.EqualTo(ChooseActionStage.MOVEMENT_CHOICE_NAME),
                "standing still concedes the marker race");
            Assert.That(move, Is.Not.Null);
            var ends = move!.Select(e => e.Positions[^1]).ToList();
            var endCentroid = new Position(ends.Average(p => p.x), ends.Average(p => p.z));
            float closed = Distance(new Position(20f, 24f), new Position(44f, 24f))
                - Distance(endCentroid, new Position(44f, 24f));
            Assert.That(closed, Is.GreaterThanOrEqualTo(4f),
                "the move must make real progress toward the objective");
        }

        [Test]
        public void CheapUnit_ScreensTheValuableShooters_FromTheHorde()
        {
            // A5-4: the M8/M9 interposition candidates always existed - nothing paid them. A cheap
            // unarmed body between a melee horde and our expensive gunline must move ONTO the
            // charge lane (its own retaliation price is what keeps casters from doing the same).
            var screen = MakeUnit(_us, 3, Unarmed(), atX: 34f, atZ: 32f);
            MakeUnit(_us, 5, Rifle(), atX: 40f, atZ: 24f);              // the ward
            MakeUnit(_them, 6, Blade(attacks: 3), atX: 20f, atZ: 24f);  // the horde, 20" out
            _planner.BeginActivation(screen);

            string? action = _planner.ChooseAction(AllActions);
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(screen);

            Assert.That(action, Is.EqualTo(ChooseActionStage.MOVEMENT_CHOICE_NAME));
            Assert.That(move, Is.Not.Null);
            var ends = move!.Select(e => e.Positions[^1]).ToList();
            var endCentroid = new Position(ends.Average(p => p.x), ends.Average(p => p.z));
            float toLane = DistanceToSegment(endCentroid,
                new Position(20f, 24f), new Position(40f, 24f));
            Assert.That(toLane, Is.LessThanOrEqualTo(3.5f),
                "the screen must end on the horde->gunline charge lane");
        }

        [Test]
        public void ObjectiveUrgency_RisesThroughTheGame()
        {
            Assert.That(TacticianPlanner.ObjectiveUrgency(1, 4),
                Is.LessThan(TacticianPlanner.ObjectiveUrgency(3, 4)));
            Assert.That(TacticianPlanner.ObjectiveUrgency(4, 4), Is.EqualTo(1.3f).Within(0.001f),
                "the final round is when ownership becomes the score");
            Assert.That(TacticianPlanner.ObjectiveUrgency(1, 4), Is.GreaterThanOrEqualTo(0.5f),
                "early markers still matter - ownership persists");
        }

        [Test]
        public void ObjectiveUrgency_BaseWeight_SetsTheEarlyRounds_NotTheFinalOne()
        {
            // #474: the intercept is a weight now. Shipped 0.55 -> 0.6625 in round 1 of 4 (unchanged).
            float shipped = TacticianWeights.ObjectiveUrgencyBase;
            try
            {
                Assert.That(shipped, Is.EqualTo(0.55f));
                Assert.That(TacticianPlanner.ObjectiveUrgency(1, 4), Is.EqualTo(0.6625f).Within(0.0001f));

                TacticianWeights.ObjectiveUrgencyBase = 1f;
                Assert.That(TacticianPlanner.ObjectiveUrgency(1, 4), Is.EqualTo(1f).Within(0.0001f));
                Assert.That(TacticianPlanner.ObjectiveUrgency(3, 4), Is.EqualTo(1f).Within(0.0001f));
                Assert.That(TacticianPlanner.ObjectiveUrgency(4, 4), Is.EqualTo(1.3f).Within(0.0001f),
                    "the final round's value is not the weight's to move");
            }
            finally
            {
                TacticianWeights.ObjectiveUrgencyBase = shipped;
            }
        }

        [Test]
        public void NoScreenIsThrown_ForAWardThatWinsTheExchange()
        {
            // A5-4b: the ward's threat is the exchange MARGIN - a counter-wall of blades that eats
            // chargers needs no bodyguard, so the cheap unit must not be pulled onto the lane.
            var screen = MakeUnit(_us, 3, Unarmed(), atX: 34f, atZ: 32f);
            MakeUnit(_us, 5, Blade(attacks: 4), atX: 40f, atZ: 24f);    // powerhouse "ward"
            MakeUnit(_them, 4, Blade(attacks: 1), atX: 20f, atZ: 24f);  // weak chaff "threat"
            _planner.BeginActivation(screen);

            _planner.ChooseAction(AllActions);
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(screen);

            if (move != null)
            {
                var ends = move.Select(e => e.Positions[^1]).ToList();
                var endCentroid = new Position(ends.Average(p => p.x), ends.Average(p => p.z));
                float toLane = DistanceToSegment(endCentroid,
                    new Position(20f, 24f), new Position(40f, 24f));
                Assert.That(toLane, Is.GreaterThan(3f),
                    "no screen credit should pull the unit onto a lane the ward dominates");
            }
        }

        [Test]
        public void EmbarkedCargo_Disembarks_WhenTheTransportArrives_AndRidesOtherwise()
        {
            // A5-5: cargo rode until the transport died (zero voluntary disembarks in the
            // DE-vs-Orks logs). Near a marker we do not own: get out. In the middle of nowhere:
            // keep riding (never Disembark).
            var transport = MakeUnit(_us, 1, Rifle(), atX: 30f, atZ: 24f);
            var cargo = MakeUnit(_us, 4, Blade(), atX: 30f, atZ: 24f);
            TransportUtilities.Embark(cargo.GetValue(), transport.GetValue());
            string[] options = { CoreRuleCatalog.DisembarkRuleName, ChooseActionStage.PASS_CHOICE_NAME };

            _planner.BeginActivation(cargo);
            Assert.That(_planner.ChooseAction(options),
                Is.Not.EqualTo(CoreRuleCatalog.DisembarkRuleName),
                "nothing worth fighting for in reach: keep riding");

            _store.Create(new ObjectiveData(new Position(35f, 24f), _store));
            _planner.BeginActivation(cargo);
            Assert.That(_planner.ChooseAction(options), Is.EqualTo(CoreRuleCatalog.DisembarkRuleName),
                "a marker in the cargo's post-drop reach: get out and take it");
        }

        [Test]
        public void Approach_StagesOutsideTheEnemyThreatLine_InsteadOfWalkingIntoIt()
        {
            // A5-6 (Chris): charging beats being charged. Approaching brawlers must stop OUTSIDE
            // the enemy's charge budget + 3" melee cylinder, staged to charge next activation.
            var brawlers = MakeUnit(_us, 5, Blade(attacks: 3), atX: 14f, atZ: 24f);
            var chaff = MakeUnit(_them, 4, Blade(attacks: 1), atX: 44f, atZ: 24f); // 30" out
            _planner.BeginActivation(brawlers);

            string? action = _planner.ChooseAction(AllActions);
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(brawlers);

            Assert.That(action, Is.EqualTo(ChooseActionStage.MOVEMENT_CHOICE_NAME));
            Assert.That(move, Is.Not.Null);
            var ends = move!.Select(e => e.Positions[^1]).ToList();
            var endCentroid = new Position(ends.Average(p => p.x), ends.Average(p => p.z));
            float endDistance = Distance(endCentroid, new Position(44f, 24f));
            Assert.That(endDistance, Is.GreaterThan(14f),
                "must stage outside charge (12) + melee cylinder (2)");
            Assert.That(endDistance, Is.LessThan(22f),
                "but still close enough that OUR charge lands next activation");
        }

        [Test]
        public void EmbarkedCargo_Bails_WhenTheTransportIsAboutToDie()
        {
            // A5-6 (Chris): a transport destroyed with cargo inside spills it out Shaken - if the
            // boat can lose half its wounds to one enemy activation, get out NOW even with no
            // marker in reach.
            var transport = MakeUnit(_us, 1, Rifle(), atX: 30f, atZ: 24f); // 1 wound: fragile
            var cargo = MakeUnit(_us, 4, Blade(), atX: 30f, atZ: 24f);
            TransportUtilities.Embark(cargo.GetValue(), transport.GetValue());
            MakeUnit(_them, 5, Rifle(), atX: 40f, atZ: 24f); // a volley away, no markers anywhere
            string[] options = { CoreRuleCatalog.DisembarkRuleName, ChooseActionStage.PASS_CHOICE_NAME };

            _planner.BeginActivation(cargo);
            Assert.That(_planner.ChooseAction(options), Is.EqualTo(CoreRuleCatalog.DisembarkRuleName),
                "the boat can be shot dead next activation - do not die inside it");
        }

        [Test]
        public void ShooterWithATargetInRange_NeverPicksAMoveThatForfeitsItsShot()
        {
            // #16/RL-row: CanShootAfter said Escort/SeekCoverFrom keep the shot, but the generator
            // plans both as RUSH - the engine then blocks the shot after the move. Robot Legions'
            // Warriors picked SeekCoverFrom three rounds running and fired 0-1 times per GAME.
            // Recreated here: horde in rifle range AND in charge-threat range (so holding pays a
            // retaliation price), cover in rush reach behind the gunline (so SeekCoverFrom exists
            // and dodges the charge). Contract: with a target in range, any chosen move must stay
            // within the advance-and-shoot cap; otherwise stand and shoot.
            var gunline = MakeUnit(_us, 5, Rifle(), atX: 30f, atZ: 24f);
            MakeUnit(_them, 8, Blade(attacks: 3), atX: 16f, atZ: 24f);     // 14": in range AND charge-threat
            _store.Create(new TerrainData(ETerrainType.Cover, new RectangularZone(32f, 36f, 26f, 30f)));
            _planner.BeginActivation(gunline);

            string? action = _planner.ChooseAction(AllActions);

            if (action == ChooseActionStage.MOVEMENT_CHOICE_NAME)
            {
                List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(gunline);
                Assert.That(move, Is.Not.Null);
                float maxPath = move!.Max(e =>
                {
                    // Positions excludes the start point - walk from where the model stands now.
                    float length = Distance(e.Model.GetValue().Position, e.Positions[0]);
                    for (int i = 1; i < e.Positions.Count; i++)
                        length += Distance(e.Positions[i - 1], e.Positions[i]);
                    return length;
                });
                Assert.That(maxPath, Is.LessThanOrEqualTo(
                    Rules.Dispatch.MovementRuleQueries.EffectiveMoveShootDistance(
                        gunline.GetValue(), new RuleEvaluator(new ProbabilisticDiceRoller())) + 0.01f),
                    "a move past the advance-and-shoot cap forfeits the volley the score was paid for");
            }
            else
            {
                Assert.That(action, Is.EqualTo(ChooseActionStage.SHOOT_CHOICE_NAME),
                    "with the horde in rifle range the shot must happen this activation");
            }
        }

        [Test]
        public void CheapChaff_ChargesTheGunline_ToTarpitIt()
        {
            // A5-8 (Chris): Bot Swarms were designed as tie-up chaff, but a charge priced only by
            // its wound exchange never happens into anything competent. The tarpit bonus prices
            // what the charge DEGRADES (the target's next volley). Short-gun gunline so that
            // without the bonus the best move is fleeing out of its range - with it, charge.
            var chaff = MakeUnit(_us, 3, Blade(attacks: 1), atX: 30f, atZ: 24f);
            MakeUnit(_them, 6, new Weapon("Scatter Gun", 12f, 3, 0), atX: 40f, atZ: 24f, quality: 3);
            _planner.BeginActivation(chaff);

            string? action = _planner.ChooseAction(AllActions);

            Assert.That(action, Is.EqualTo(ChooseActionStage.CHARGE_CHOICE_NAME),
                "tying up six scatter guns outvalues running from them");
        }

        [Test]
        public void HopelesslyFarObjective_IsNotChased()
        {
            // A5-8: the approach gradient fades to zero for a marker the unit cannot reach even
            // rushing every remaining round - no futile marches.
            _store.Create(new ObjectiveData(new Position(5f, 76f), _store));
            var unit = MakeUnit(_us, 3, Rifle(), atX: 5f, atZ: 5f); // 71" out, 12"/round, 4 rounds
            _planner.BeginActivation(unit);

            string? action = _planner.ChooseAction(new[]
            {
                ChooseActionStage.MOVEMENT_CHOICE_NAME, ChooseActionStage.PASS_CHOICE_NAME,
            });

            Assert.That(action, Is.EqualTo(ChooseActionStage.PASS_CHOICE_NAME),
                "a marker that cannot be reached by game end is worth nothing");
        }

        [Test]
        public void BarelyReachableObjective_IsChasedFromRoundOne()
        {
            // A5-8: deadline urgency - a unit that must start walking NOW to arrive by game end
            // gets the full final-round objective urgency in round 1.
            _store.Create(new ObjectiveData(new Position(5f, 50f), _store));
            var unit = MakeUnit(_us, 3, Rifle(), atX: 5f, atZ: 5f); // 45" out: ~3.4 of 4 moves
            _planner.BeginActivation(unit);

            string? action = _planner.ChooseAction(new[]
            {
                ChooseActionStage.MOVEMENT_CHOICE_NAME, ChooseActionStage.PASS_CHOICE_NAME,
            });
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(unit);

            Assert.That(action, Is.EqualTo(ChooseActionStage.MOVEMENT_CHOICE_NAME));
            Assert.That(move, Is.Not.Null);
            var ends = move!.Select(e => e.Positions[^1]).ToList();
            float endGap = Distance(new Position(ends.Average(p => p.x), ends.Average(p => p.z)),
                new Position(5f, 50f));
            Assert.That(endGap, Is.LessThanOrEqualTo(41f), "the walk starts in round 1");
        }

        private static Weapon Unarmed() => new Weapon("Fists", 0f, 1, 0);

        private static float DistanceToSegment(Position p, Position a, Position b)
        {
            float abx = b.x - a.x, abz = b.z - a.z;
            float lengthSq = abx * abx + abz * abz;
            float t = Math.Clamp(((p.x - a.x) * abx + (p.z - a.z) * abz) / lengthSq, 0f, 1f);
            var q = new Position(a.x + t * abx, a.z + t * abz);
            return Distance(p, q);
        }

        [Test]
        public void SecondChooseAction_AfterTheMove_ShootsThenPasses()
        {
            _store.Create(new ObjectiveData(new Position(30f, 24f), _store));
            var unit = MakeUnit(_us, 3, Rifle(), atX: 20f, atZ: 24f);
            _planner.BeginActivation(unit);
            _planner.ChooseAction(AllActions);

            Assert.That(_planner.ChooseAction(new[]
            {
                ChooseActionStage.SHOOT_CHOICE_NAME, ChooseActionStage.PASS_CHOICE_NAME,
            }), Is.EqualTo(ChooseActionStage.SHOOT_CHOICE_NAME));
            Assert.That(_planner.ChooseAction(new[] { ChooseActionStage.PASS_CHOICE_NAME }),
                Is.EqualTo(ChooseActionStage.PASS_CHOICE_NAME));
        }

        [Test]
        public void PlannedMove_IsHandedToThePlannedUnitOnly_AndOnlyOnce()
        {
            _store.Create(new ObjectiveData(new Position(30f, 24f), _store));
            var unit = MakeUnit(_us, 3, Rifle(), atX: 20f, atZ: 24f);
            var other = MakeUnit(_us, 3, Rifle(), atX: 5f, atZ: 5f);
            _planner.BeginActivation(unit);
            _planner.ChooseAction(AllActions);

            Assert.That(_planner.TakePlannedMove(other), Is.Null, "another unit's request falls back to solo");
            Assert.That(_planner.TakePlannedMove(unit), Is.Not.Null);
        }

        [Test]
        public void NoActiveUnit_DeclinesSoTheCallerFallsBack()
        {
            Assert.That(_planner.ChooseAction(AllActions), Is.Null);
        }

        [Test]
        public void SafeGarrison_ReleasesTowardTheNextObjective()
        {
            // Chris's game 3 ("even after the objective was 100% safe, they still stayed"): the
            // walk-away penalty prices re-capture risk, which is zero when no enemy can reach the
            // marker before game end. Round 3 of 4: the only enemy is ~54" from our marker (> 2
            // rounds of rushing), a neutral marker sits two moves out - the garrison must march.
            SetRound(3);
            var ours = new ObjectiveData(new Position(20f, 24f), _store);
            ours.SetOwner(_us);
            _store.Create(ours);
            _store.Create(new ObjectiveData(new Position(40f, 24f), _store));
            var garrison = MakeUnit(_us, 3, Rifle(), atX: 20f, atZ: 24f);
            MakeUnit(_them, 3, Unarmed(), atX: 70f, atZ: 44f);
            _planner.BeginActivation(garrison);

            string? action = _planner.ChooseAction(AllActions);
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(garrison);

            Assert.That(action, Is.EqualTo(ChooseActionStage.MOVEMENT_CHOICE_NAME),
                "a garrison on an uncontestable marker has no reason to keep standing on it");
            Assert.That(move, Is.Not.Null);
            var ends = move!.Select(e => e.Positions[^1]).ToList();
            var endCentroid = new Position(ends.Average(p => p.x), ends.Average(p => p.z));
            float closed = Distance(new Position(20f, 24f), new Position(40f, 24f))
                - Distance(endCentroid, new Position(40f, 24f));
            Assert.That(closed, Is.GreaterThanOrEqualTo(6f),
                "the released garrison must make real progress toward the next marker");
        }

        [Test]
        public void GuardedGarrison_HoldsItsMarker()
        {
            // The counter-case: same board, but the enemy CAN still reach our marker before game
            // end - the walk-away penalty stands and the garrison stays home.
            SetRound(3);
            var ours = new ObjectiveData(new Position(20f, 24f), _store);
            ours.SetOwner(_us);
            _store.Create(ours);
            _store.Create(new ObjectiveData(new Position(40f, 24f), _store));
            var garrison = MakeUnit(_us, 3, Rifle(), atX: 20f, atZ: 24f);
            MakeUnit(_them, 3, Unarmed(), atX: 40f, atZ: 36f); // ~23" from our marker, 2 rushes reach it
            _planner.BeginActivation(garrison);

            _planner.ChooseAction(AllActions);
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(garrison);

            if (move != null)
            {
                var ends = move.Select(e => e.Positions[^1]).ToList();
                var endCentroid = new Position(ends.Average(p => p.x), ends.Average(p => p.z));
                Assert.That(Distance(endCentroid, new Position(20f, 24f)),
                    Is.LessThanOrEqualTo(TacticalAnalysis.ObjectiveSeizureRadiusInches + 1.5f),
                    "with the marker still contestable, any move must keep holding it");
            }
        }

        [Test]
        public void EnemyInReserve_KeepsEveryMarkerGuarded()
        {
            // Anything alive but off the battlefield (Ambush reserve, embarked cargo) can land
            // nearly anywhere, so its existence keeps every marker contestable - the release
            // must stay conservative.
            SetRound(3);
            var ours = new ObjectiveData(new Position(20f, 24f), _store);
            ours.SetOwner(_us);
            _store.Create(ours);
            _store.Create(new ObjectiveData(new Position(40f, 24f), _store));
            var garrison = MakeUnit(_us, 3, Rifle(), atX: 20f, atZ: 24f);
            MakeUnit(_them, 3, Unarmed(), atX: 70f, atZ: 44f);
            var lurker = MakeUnit(_them, 3, Blade(attacks: 3), atX: 0f, atZ: 0f);
            ReserveRules.PlaceInReserve(lurker.GetValue());
            _planner.BeginActivation(garrison);

            _planner.ChooseAction(AllActions);
            List<StageResolution.Requests.ModelMoveEntry>? move = _planner.TakePlannedMove(garrison);

            if (move != null)
            {
                var ends = move.Select(e => e.Positions[^1]).ToList();
                var endCentroid = new Position(ends.Average(p => p.x), ends.Average(p => p.z));
                Assert.That(Distance(endCentroid, new Position(20f, 24f)),
                    Is.LessThanOrEqualTo(TacticalAnalysis.ObjectiveSeizureRadiusInches + 1.5f),
                    "with an enemy still in reserve, the garrison must keep holding its marker");
            }
        }

        [Test]
        public void Retaliation_Dilutes_WithFriendsInTheSameThreatEnvelope()
        {
            // The recurring freeze mechanism from Chris's hand games 1-3: every unit priced the
            // enemy's FULL volley onto itself, so flooding a gunline was unpriceable. The same
            // forward candidate must score strictly better once friends share the envelope.
            var brawlers = MakeUnit(_us, 5, Blade(attacks: 3), atX: 20f, atZ: 24f);
            var gunline = MakeUnit(_them, 5, Rifle(), atX: 44f, atZ: 24f);
            _planner.BeginActivation(brawlers);
            List<MacroAction> candidates = MacroActionGenerator.Enumerate(
                new RuleEvaluator(new ProbabilisticDiceRoller()), _tableState, brawlers);
            MacroAction forward = candidates
                .OrderBy(c => Distance(c.ProjectedCentroid, new Position(44f, 24f))).First();
            float alone = _planner.Score(forward);

            MakeUnit(_us, 5, Blade(attacks: 3), atX: 24f, atZ: 30f); // both well inside the
            MakeUnit(_us, 5, Blade(attacks: 3), atX: 16f, atZ: 18f); // rifles' 30" envelope
            _planner.BeginActivation(brawlers); // clears the per-activation sharer cache

            float withCompany = _planner.Score(forward);

            Assert.That(withCompany, Is.GreaterThan(alone + 0.01f),
                "friends inside the enemy's threat envelope must dilute the priced retaliation");
        }

        [Test]
        public void Retaliation_PricesTheEnemysBestReply_NotAHeadcountDiscount()
        {
            // One-ply reply (#191): the old dilution divided the priced volley by how MANY
            // friendlies shared the envelope; the enemy actually picks its single best target.
            // Same geometry, same sharer COUNT - a fat fragile alternative target must discount
            // our retaliation strictly more than a worthless armored one.
            float ScoreForwardWith(Action addAlternativeTarget)
            {
                SetUp(); // fresh board per case: only the alternative target differs
                var brawlers = MakeUnit(_us, 5, Blade(attacks: 3), atX: 20f, atZ: 24f);
                MakeUnit(_them, 10, Rifle(), atX: 44f, atZ: 24f);
                addAlternativeTarget();
                _planner.BeginActivation(brawlers);
                List<MacroAction> candidates = MacroActionGenerator.Enumerate(
                    new RuleEvaluator(new ProbabilisticDiceRoller()), _tableState, brawlers);
                MacroAction forward = candidates
                    .OrderBy(c => Distance(c.ProjectedCentroid, new Position(44f, 24f))).First();
                return _planner.Score(forward);
            }

            float withArmoredChaff = ScoreForwardWith(() =>
                MakeUnit(_us, 3, Unarmed(), atX: 24f, atZ: 30f, quality: 6, defense: 2));
            float withFatTarget = ScoreForwardWith(() =>
                MakeUnit(_us, 10, Rifle(), atX: 24f, atZ: 30f, quality: 3, defense: 6));

            Assert.That(withFatTarget, Is.GreaterThan(withArmoredChaff + 0.01f),
                "the enemy's reply goes to its best target - a fat alternative must absorb more "
                + "of the priced volley than a worthless one of the same headcount");
        }

        [Test]
        public void ArrivingPressure_PricesAnEnemyTwoMovesOut()
        {
            // #191 idea 2: an enemy outside every current threat envelope priced NOTHING, so a
            // camping spot that will be inside a horde's charge reach next round scored the same
            // as one that stays clear. The projection term must discriminate: same shooters, same
            // Hold, the nearer (but still currently-unthreatening) horde must cost strictly more.
            float HoldScoreWithHordeAt(float x)
            {
                SetUp();
                var campers = MakeUnit(_us, 5, Rifle(), atX: 20f, atZ: 24f);
                MakeUnit(_them, 8, Blade(attacks: 3), atX: x, atZ: 24f);
                _planner.BeginActivation(campers);
                List<MacroAction> candidates = MacroActionGenerator.Enumerate(
                    new RuleEvaluator(new ProbabilisticDiceRoller()), _tableState, campers);
                return _planner.Score(candidates.First(c => c.Intent == EMacroIntent.Hold));
            }

            // 26" out: beyond rifle range (24) and melee threat (14), but one 12" rush away from
            // covering the camp. 66" out: the projected step still leaves it harmless.
            float hordeArriving = HoldScoreWithHordeAt(46f);
            float hordeDistant = HoldScoreWithHordeAt(86f);

            Assert.That(hordeArriving, Is.LessThan(hordeDistant - 0.005f),
                "a spot inside next round's projected charge reach must price arriving pressure");
        }

        [Test]
        public void ArrivingMeleePressure_IsAnOpportunityForAWillingBrawler()
        {
            // The staging exemption: a melee unit with a positive exchange margin against the
            // arriver WANTS that fight - pricing the arrival as a threat would penalize standing
            // its ground exactly where charging-beats-being-charged staging puts it.
            // The arriver hits hard enough that pricing it would move the score, but still LOSES
            // the exchange to us (fragile save): our margin is positive, so we want it to come.
            float HoldScoreWithRaidersAt(float x)
            {
                SetUp();
                var brawlers = MakeUnit(_us, 8, Blade(attacks: 4), atX: 20f, atZ: 24f,
                    quality: 3, defense: 2);
                MakeUnit(_them, 6, Blade(attacks: 3), atX: x, atZ: 24f, quality: 4, defense: 5);
                _planner.BeginActivation(brawlers);
                List<MacroAction> candidates = MacroActionGenerator.Enumerate(
                    new RuleEvaluator(new ProbabilisticDiceRoller()), _tableState, brawlers);
                return _planner.Score(candidates.First(c => c.Intent == EMacroIntent.Hold));
            }

            float raidersArriving = HoldScoreWithRaidersAt(46f);
            float raidersDistant = HoldScoreWithRaidersAt(86f);

            Assert.That(raidersArriving, Is.EqualTo(raidersDistant).Within(0.005f),
                "melee arrivers a winning brawler would happily charge are not a threat to price");
        }

        [Test]
        public void BehindOnObjectivesLate_ARiskyGrabPricesBetterThanWhenLevel()
        {
            // #191 idea 3: 1-vs-3 late scored identically to 3-vs-1, so a losing bot played the
            // same safe game as a winning one. Same guarded neutral marker, same rush onto it -
            // the board where we are two markers down (round 4) must price the grab strictly
            // higher than the board where the race is level.
            float GrabScore(bool level)
            {
                SetUp();
                SetRound(4);
                foreach (float z in new[] { 40f, 10f })
                {
                    var theirsMarker = new ObjectiveData(new Position(70f, z), _store);
                    theirsMarker.SetOwner(_them);
                    _store.Create(theirsMarker);
                    if (level)
                    {
                        var oursMarker = new ObjectiveData(new Position(5f, z), _store);
                        oursMarker.SetOwner(_us);
                        _store.Create(oursMarker);
                    }
                }
                _store.Create(new ObjectiveData(new Position(30f, 24f), _store)); // the prize
                var grabbers = MakeUnit(_us, 3, Rifle(), atX: 20f, atZ: 24f);
                MakeUnit(_them, 5, Rifle(), atX: 40f, atZ: 24f); // guns covering the prize
                _planner.BeginActivation(grabbers);
                List<MacroAction> candidates = MacroActionGenerator.Enumerate(
                    new RuleEvaluator(new ProbabilisticDiceRoller()), _tableState, grabbers);
                MacroAction grab = candidates
                    .Where(c => c.Intent is EMacroIntent.RushObjective or EMacroIntent.AdvanceOnObjective)
                    .OrderBy(c => Distance(c.ProjectedCentroid, new Position(30f, 24f))).First();
                return _planner.Score(grab);
            }

            float behind = GrabScore(level: false);
            float levelRace = GrabScore(level: true);

            Assert.That(behind, Is.GreaterThan(levelRace + 0.005f),
                "two markers down in the final round, the same guarded grab must be worth the risk");
        }

        private void SetRound(int round)
        {
            var progress = new GameProgressData(EResumeStage.MainPhase, round,
                new List<int>(), new List<int>(), 0, new Dictionary<int, int>(),
                new List<DataBinding<UnitData>>(), GameSettings.GetDefault());
            _store.Create(progress);
        }

        [Test]
        public void Score_CreditsASliver_WhoseCentroidIsFarFromTheMarker()
        {
            // #191 step 10 P4: the objective delta is measured on the candidate's END positions (one
            // base edge inside 3" - the reconcile rule), not on the centroid. A Contest candidate has
            // its centroid deliberately far back; it must still outscore Hold on a neutral marker.
            _store.Create(new ObjectiveData(new Position(30f, 20f), _store));
            var unit = MakeUnit(_us, 5, Rifle(), atX: 20f, atZ: 20f);
            _planner.BeginActivation(unit);
            List<MacroAction> candidates = MacroActionGenerator.Enumerate(
                new RuleEvaluator(new ProbabilisticDiceRoller()), _tableState, unit);
            MacroAction contest = candidates.First(c => c.Intent == EMacroIntent.Contest
                && c.Feasibility == EFeasibility.Reachable);
            MacroAction hold = candidates.First(c => c.Intent == EMacroIntent.Hold);

            float contestScore = _planner.Score(contest);
            float holdScore = _planner.Score(hold);

            Assert.That(Distance(contest.ProjectedCentroid, new Position(30f, 20f)),
                Is.GreaterThan(TacticalAnalysis.ObjectiveSeizureRadiusInches + 1.5f),
                "precondition: the sliver's centroid is outside the old centroid stand-in's slack");
            Assert.That(contestScore, Is.GreaterThan(holdScore + 0.3f),
                $"the sliver must collect the marker credit: contest={contestScore:F3} hold={holdScore:F3}");
        }

        // --- fixtures ---------------------------------------------------------------------------

        private static Weapon Rifle() => new Weapon("Rifle", rangeInches: 24f, attacks: 1, armorPenetration: 0);
        private static Weapon Blade(int attacks = 2) => new Weapon("Blade", 0f, attacks, 0);

        // #442 (#432's charge arms): the planner prices its charge with the engine's launch distance - the
        // activation-start gap - so a Ferocious unit's extra hit is worth something charging from 7" and nothing from 5".
        [TestCase(7f, true)]
        [TestCase(5f, false)]
        public void ChargeCandidate_PricesTheChargeArm_FromTheActivationStartGap(float gap, bool arms)
        {
            float ferocious = ChargeCandidateScore(gap, ferocious: true);
            float plain = ChargeCandidateScore(gap, ferocious: false);

            if (arms) Assert.That(ferocious, Is.GreaterThan(plain + 0.001f), "a charge from over 6\" earns the extra hit");
            else Assert.That(ferocious, Is.EqualTo(plain).Within(0.0001f), "inside 6\" the arm adds nothing");
        }

        // #442 (#425): an ENEMY that may not charge (Cumbersome: "may only use Hold or Advance actions") is no melee
        // threat to a candidate endpoint inside its charge reach - its swords cost the Hold candidate nothing.
        [Test]
        public void CumbersomeEnemy_IsNoChargeThreat()
        {
            float cumbersome = HoldScoreNextToBrutes(cumbersome: true);
            float plain = HoldScoreNextToBrutes(cumbersome: false);

            Assert.That(cumbersome, Is.GreaterThan(plain + 0.001f),
                $"the Cumbersome brutes cannot charge, so standing 8\" from them is cheaper (cumbersome={cumbersome:F4}, plain={plain:F4})");
        }

        // #442 (#446): standing in Dangerous terrain owes the "activates in it" test (one die per wound to destroy the
        // unit, each 1 a wound) next activation - a Hold in lava scores lower than the same Hold on open ground, and a
        // Flying unit, which ignores the test, pays nothing.
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void HoldInDangerousTerrain_PaysTheNextActivationsTest(bool flying, bool expectPenalty)
        {
            float lava = HoldScoreOn(ETerrainType.Dangerous, flying);
            float open = HoldScoreOn(ETerrainType.None, flying);

            if (expectPenalty)
                Assert.That(lava, Is.LessThan(open - 0.001f), $"lava={lava:F4} open={open:F4}");
            else
                Assert.That(lava, Is.EqualTo(open).Within(0.0001f), "Flying ignores Dangerous terrain");
        }

        private static float HoldScoreOn(ETerrainType type, bool flying)
        {
            var store = GameDataStore.GameDataStoreBuilder.GetDefault();
            var tableState = new TableState(store);
            var us = new PlayerID(Guid.NewGuid());
            var them = new PlayerID(Guid.NewGuid());
            var models = new List<DataBinding<ModelData>>();
            for (int i = 0; i < 4; i++)
                models.Add(store.GetDataBinding<ModelData>(store.Create(new ModelData(0.5f,
                    new List<Weapon> { Rifle() }, new Position(20f, 24f + i * 1.1f), store))));
            var unit = store.GetDataBinding<UnitData>(store.Create(new UnitData(us, "Squad", 4, 4, modelBindings: models)));
            store.Create(new ArmyData(us, new List<DataBinding<UnitData>> { unit }));
            if (flying)
                unit.GetValue().AttachRuleDefinition(new Rules.Dispatch.ResolvedRule("Flying",
                    Rules.Dispatch.CoreRuleCatalog.Flying));
            var foes = new List<DataBinding<ModelData>> { store.GetDataBinding<ModelData>(store.Create(
                new ModelData(0.5f, new List<Weapon> { Rifle() }, new Position(40f, 25f), store))) };
            var foe = store.GetDataBinding<UnitData>(store.Create(new UnitData(them, "Foe", 4, 4, modelBindings: foes)));
            store.Create(new ArmyData(them, new List<DataBinding<UnitData>> { foe }));
            store.Create(new TerrainData(type, new RectangularZone(18f, 22f, 22f, 30f)));

            var planner = new TacticianPlanner(tableState, new RuleEvaluator(new ProbabilisticDiceRoller()));
            planner.BeginActivation(unit);
            MacroAction hold = MacroActionGenerator.Enumerate(new RuleEvaluator(new ProbabilisticDiceRoller()),
                    tableState, unit)
                .First(c => c.Intent == EMacroIntent.Hold);
            return planner.Score(hold);
        }

        private static float HoldScoreNextToBrutes(bool cumbersome)
        {
            var store = GameDataStore.GameDataStoreBuilder.GetDefault();
            var tableState = new TableState(store);
            var us = new PlayerID(Guid.NewGuid());
            var them = new PlayerID(Guid.NewGuid());
            DataBinding<UnitData> Unit(PlayerID owner, Weapon weapon, float x)
            {
                var models = new List<DataBinding<ModelData>>();
                for (int i = 0; i < 3; i++)
                    models.Add(store.GetDataBinding<ModelData>(store.Create(new ModelData(0.5f,
                        new List<Weapon> { weapon }, new Position(x, 24f + i * 1.1f), store))));
                var binding = store.GetDataBinding<UnitData>(store.Create(new UnitData(owner, $"U{x}", 4, 4,
                    modelBindings: models)));
                store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
                return binding;
            }

            var gunners = Unit(us, Rifle(), 20f);
            var brutes = Unit(them, Blade(attacks: 4), 29f);
            if (cumbersome)
                brutes.GetValue().AttachRuleDefinition(new Rules.Dispatch.ResolvedRule("Cumbersome",
                    Rules.Dispatch.CoreRuleCatalog.Cumbersome));
            var planner = new TacticianPlanner(tableState, new RuleEvaluator(new ProbabilisticDiceRoller()));
            planner.BeginActivation(gunners);

            MacroAction hold = MacroActionGenerator.Enumerate(new RuleEvaluator(new ProbabilisticDiceRoller()),
                    tableState, gunners)
                .First(c => c.Intent == EMacroIntent.Hold);
            return planner.Score(hold);
        }

        private static float ChargeCandidateScore(float gap, bool ferocious)
        {
            var store = GameDataStore.GameDataStoreBuilder.GetDefault();
            var tableState = new TableState(store);
            var us = new PlayerID(Guid.NewGuid());
            var them = new PlayerID(Guid.NewGuid());
            DataBinding<UnitData> Unit(PlayerID owner, Weapon weapon, float x)
            {
                var models = new List<DataBinding<ModelData>>();
                for (int i = 0; i < 3; i++)
                    models.Add(store.GetDataBinding<ModelData>(store.Create(new ModelData(0.5f,
                        new List<Weapon> { weapon }, new Position(x, 24f + i * 1.1f), store))));
                var binding = store.GetDataBinding<UnitData>(store.Create(new UnitData(owner, $"U{x}", 4, 4,
                    modelBindings: models)));
                store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
                return binding;
            }

            var brawlers = Unit(us, Blade(attacks: 3), 20f);
            if (ferocious)
                brawlers.GetValue().AttachRuleDefinition(new Rules.Dispatch.ResolvedRule("Ferocious",
                    RangeConditional36Definitions.ExtraHit("Ferocious")));
            Unit(them, Rifle(), 21f + gap);
            var planner = new TacticianPlanner(tableState, new RuleEvaluator(new ProbabilisticDiceRoller()));
            planner.BeginActivation(brawlers);

            MacroAction charge = MacroActionGenerator.Enumerate(new RuleEvaluator(new ProbabilisticDiceRoller()),
                    tableState, brawlers)
                .First(c => c.Intent == EMacroIntent.ChargeToContact && c.Feasibility == EFeasibility.Reachable);
            return planner.Score(charge);
        }

        private DataBinding<UnitData> MakeUnit(PlayerID owner, int modelCount, Weapon weapon,
            float atX, float atZ, int quality = 4, int defense = 4)
        {
            var modelBindings = new List<DataBinding<ModelData>>(modelCount);
            for (int i = 0; i < modelCount; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon> { weapon },
                    new Position(atX + (i % 2) * 1.1f, atZ + (i / 2) * 1.1f), _store);
                modelBindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(owner, $"U{atX}", quality, defense, modelBindings: modelBindings);
            var binding = _store.GetDataBinding<UnitData>(_store.Create(unit));
            _store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
            return binding;
        }

        private static float Distance(Position a, Position b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }
    }
}
