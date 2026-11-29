using System.Linq;
using FDG.Ai.Tactician;
using FDG.Data;
using FDG.Players;
using FDG.Stages;
using FDG.StageResolution;
using FDG.StageResolution.Requests;
using NUnit.Framework;

using static FDG.StageResolution.Requests.ChooseRangedAttackRequest;

namespace FDG.Tests
{
    // #480: ClosestTargetEstimate (the estimators' "is this the closest valid target?") measured against the engine's
    // own marks. For seeded random boards - a shooter with one to three weapon profiles of different ranges, three to
    // five enemy units, a few walls - the real ChooseRangedAttackStage marks its rows (ClosestValidTarget.MarkShootingRows)
    // and the estimate answers from positions. The estimate prices a whole volley with one flag, so the engine's truth is
    // put the same way: a target counts when every weapon the chooser offers against it marks it closest. Compared both
    // where the shooter stands and with the shooter's models shifted (the planner's rigid endpoint) - the engine then
    // runs on the board with the models really moved there. The rate is printed (the #480 item file records it) and held
    // under a bound: the estimate re-uses the chooser's measure, tolerance and per-model test, so on boards without the
    // chooser's action gates (split fire, Limited, resolve-first, Quick Shot, Instinctive - which the estimate does not
    // model) it should agree almost everywhere.
    [TestFixture]
    public class ClosestTargetEstimateParityTests
    {
        private const int Boards = 200;
        private static int Positives;

        [Test]
        public async Task TheEstimate_AgreesWithTheChoosersMarks_OnRandomBoards()
        {
            var random = new System.Random(480);
            int judged = 0, disagree = 0, judgedShifted = 0, disagreeShifted = 0;
            Positives = 0;
            for (int board = 0; board < Boards; board++)
            {
                var world = new World(random);
                (int j, int d) = await Compare(world, dx: 0f, dz: 0f);
                judged += j;
                disagree += d;

                float dx = (float)(random.NextDouble() * 8 - 4), dz = (float)(random.NextDouble() * 8 - 4);
                HashSet<UnitID> shiftedEstimate = ClosestTargetEstimate.ClosestShootingTargets(world.Table,
                    world.Context.RuleEvaluator, world.Shooter.GetValue(), attackerMoved: false, dx, dz);
                world.ShiftShooter(dx, dz);
                (int j2, int d2) = await Compare(world, 0f, 0f, shiftedEstimate);
                judgedShifted += j2;
                disagreeShifted += d2;
            }

            float rate = judged == 0 ? 0f : (float)disagree / judged;
            float shiftedRate = judgedShifted == 0 ? 0f : (float)disagreeShifted / judgedShifted;
            TestContext.Out.WriteLine($"#480 parity: {Positives} engine-closest targets; {disagree}/{judged} targets disagree where the shooter stands " +
                $"({rate:P1}); {disagreeShifted}/{judgedShifted} with the formation shifted ({shiftedRate:P1}).");
            Assert.That(judged, Is.GreaterThan(Boards), "precondition: the boards produced targets to judge");
            Assert.That(Positives, Is.GreaterThan(Boards / 2).And.LessThan(judged + judgedShifted - Boards),
                "precondition: both answers occur (closest and not), or agreement proves nothing");
            Assert.That(rate, Is.LessThanOrEqualTo(0.02f));
            Assert.That(shiftedRate, Is.LessThanOrEqualTo(0.02f));
        }

        // (targets judged, targets where the estimate and the engine disagree) on one board.
        private static async Task<(int Judged, int Disagree)> Compare(World world, float dx, float dz,
            HashSet<UnitID>? estimate = null)
        {
            estimate ??= ClosestTargetEstimate.ClosestShootingTargets(world.Table, world.Context.RuleEvaluator,
                world.Shooter.GetValue(), attackerMoved: false, dx, dz);

            CapturingRequester requester = world.Requester;
            requester.Captured = null;
            var stage = new ChooseRangedAttackStage(world.Context, new NoOpLayer<ICombatActionContext>());
            stage.OnChoseWeapon.Bind("fire");
            stage.BackToChooseAction.Bind("back");
            stage.OnNoValidShots.Bind("none");
            await stage.Enter(new CombatActionContext(world.Context, world.Shooter, isMelee: false));
            if (requester.Captured == null) return (0, 0); // nothing fireable: no request, nothing to judge

            var offered = new Dictionary<UnitID, int>();
            var closest = new Dictionary<UnitID, int>();
            foreach (WeaponOption option in requester.Captured.WeaponOptions)
            foreach (WeaponTargetStats row in option.WeaponTargetStats)
            {
                if (!ClosestValidTarget.IsOffered(row)) continue;
                UnitID id = row.TargetUnit.GetValue().ID;
                offered[id] = offered.GetValueOrDefault(id) + 1;
                if (row.IsClosestValidTarget) closest[id] = closest.GetValueOrDefault(id) + 1;
            }

            int judged = 0, disagree = 0;
            foreach (DataBinding<UnitData> enemy in world.Enemies)
            {
                UnitID id = enemy.GetValue().ID;
                bool engine = offered.TryGetValue(id, out int n) && closest.GetValueOrDefault(id) == n;
                bool estimated = estimate.Contains(id);
                if (engine) Positives++;
                judged++;
                if (engine != estimated) disagree++;
            }
            return (judged, disagree);
        }

        // Captures the shoot menu and backs out, so the stage exits without a fire pipeline.
        private sealed class CapturingRequester : IPlayerRequestByID
        {
            public ChooseRangedAttackRequest? Captured;

            public Task<TReply> RequestDecision<TRequest, TReply>(TRequest request)
                where TRequest : IStageTaskRequest<TReply>
            {
                if (request is not ChooseRangedAttackRequest ranged)
                    throw new System.InvalidOperationException("Unexpected request: " + request.GetType());
                Captured = ranged;
                return Task.FromResult((TReply)(object)new Cancelled<RangedAttackChoice>());
            }
        }

        private sealed class World
        {
            public readonly GameDataStore Store = GameDataStore.GameDataStoreBuilder.GetDefault();
            public readonly TableState Table;
            public readonly ChooseRangedAttackStageTests.TestGameContextWithRequester Context;
            public readonly CapturingRequester Requester = new();
            public readonly DataBinding<UnitData> Shooter;
            public readonly List<DataBinding<UnitData>> Enemies = new();

            public World(System.Random random)
            {
                Context = new ChooseRangedAttackStageTests.TestGameContextWithRequester(Store, Requester);
                Table = Context.TableState;
                var us = new PlayerID(System.Guid.NewGuid());
                var them = new PlayerID(System.Guid.NewGuid());
                Store.Create(new TeamData(0, new List<PlayerID> { us }));
                Store.Create(new TeamData(1, new List<PlayerID> { them }));

                float[] ranges = { 12f, 18f, 24f, 30f, 36f };
                int profiles = random.Next(1, 4);
                var weapons = Enumerable.Range(0, profiles)
                    .Select(i => new Weapon($"Gun{i}", ranges[random.Next(ranges.Length)], 1, 0)).ToList();
                Shooter = Unit(us, "Shooter", 36f, 24f, random.Next(3, 6), random, weapons);
                for (int i = 0, n = random.Next(3, 6); i < n; i++)
                {
                    float x = 6f + (float)random.NextDouble() * 60f, z = 4f + (float)random.NextDouble() * 40f;
                    if (System.MathF.Abs(x - 36f) < 4f && System.MathF.Abs(z - 24f) < 4f) x += 10f;
                    Enemies.Add(Unit(them, $"Enemy{i}", x, z, random.Next(1, 5), random, new List<Weapon>()));
                }
                for (int i = 0, n = random.Next(0, 4); i < n; i++)
                {
                    float x = 6f + (float)random.NextDouble() * 60f, z = 4f + (float)random.NextDouble() * 40f;
                    Store.Create(new TerrainData(ETerrainType.Blocking, new RectangularZone(x, x + 1f, z - 3f, z + 3f)));
                }
            }

            public void ShiftShooter(float dx, float dz)
            {
                foreach (DataBinding<ModelData> model in Shooter.GetValue().ModelBindings)
                {
                    Position p = model.GetValue().Position;
                    model.GetValue().SetPosition(new Position(p.x + dx, p.y, p.z + dz));
                }
            }

            // `count` models in a loose row from (x, z); each shooter model carries every weapon given.
            private DataBinding<UnitData> Unit(PlayerID owner, string name, float x, float z, int count,
                System.Random random, List<Weapon> weapons)
            {
                var models = new List<DataBinding<ModelData>>();
                for (int i = 0; i < count; i++)
                {
                    var own = weapons.Select(w => new Weapon(w.Name, w.RangeInches, w.Attacks, w.ArmorPenetration)).ToList();
                    models.Add(Store.GetDataBinding<ModelData>(Store.Create(new ModelData(0.5f, own,
                        new Position(x + i * 1.2f, z + (float)random.NextDouble() * 0.5f), Store))));
                }
                var unit = new UnitData(owner, name, quality: 4, defense: 4, modelBindings: models);
                DataBinding<UnitData> binding = Store.GetDataBinding<UnitData>(Store.Create(unit));
                Store.Create(new ArmyData(owner, new List<DataBinding<UnitData>> { binding }));
                return binding;
            }
        }
    }
}
