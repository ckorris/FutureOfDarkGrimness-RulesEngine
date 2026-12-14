using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FDG.Ai.Tactician.Learning;
using NUnit.Framework;

namespace FDG.Tests
{
    /// <summary>
    /// #191 Phase D step D5: the plain C# forward pass of the policy + value net against what torch
    /// computed (fixture written by <c>FdgLab/python/d_export.py</c> from a deliberately tiny net - the
    /// parity is of the arithmetic, not of any shipped weights), and its cost at the real size.
    /// </summary>
    [TestFixture]
    public class TokenNetTests
    {
        private static string FixturePath => Path.GetFullPath(Path.Combine(
            TestContext.CurrentContext.TestDirectory, "..", "..", "..", "Tests", "Fixtures", "token-net-parity.json"));

        private static float[] Floats(JsonElement array) => array.EnumerateArray().Select(e => e.GetSingle()).ToArray();

        private static List<float[]> Rows(JsonElement array) => array.EnumerateArray().Select(Floats).ToList();

        [Test]
        public void TheForwardPass_ComputesWhatTorchComputed()
        {
            string json = File.ReadAllText(FixturePath);
            TokenNet net = TokenNet.FromJson(json);
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement cases = document.RootElement.GetProperty("cases");
            Assert.That(cases.GetArrayLength(), Is.GreaterThanOrEqualTo(8), "too few cases to mean anything");

            int units = 0, moves = 0, targeted = 0;
            float worst = 0f;
            foreach (JsonElement c in cases.EnumerateArray())
            {
                TokenNet.Hidden hidden = net.Trunk(Floats(c.GetProperty("glob")), Rows(c.GetProperty("units")),
                    Rows(c.GetProperty("objs")), Rows(c.GetProperty("terrain")));

                float[] value = net.ValueRaw(hidden);
                float[] expectedValue = Floats(c.GetProperty("value"));
                for (int i = 0; i < 3; i++)
                {
                    worst = MathF.Max(worst, MathF.Abs(value[i] - expectedValue[i]));
                    Assert.That(value[i], Is.EqualTo(expectedValue[i]).Within(1e-4f), $"value output {i}");
                }

                foreach (JsonElement branch in c.GetProperty("branches").EnumerateArray())
                {
                    int token = branch.GetProperty("token").GetInt32();
                    float unitLogit = net.UnitLogit(hidden, token, branch.GetProperty("prior").GetSingle());
                    float expectedUnit = branch.GetProperty("logit").GetSingle();
                    worst = MathF.Max(worst, MathF.Abs(unitLogit - expectedUnit));
                    Assert.That(unitLogit, Is.EqualTo(expectedUnit).Within(1e-4f), "unit logit");
                    units++;

                    foreach (JsonElement edge in branch.GetProperty("edges").EnumerateArray())
                    {
                        int te = edge.GetProperty("te").GetInt32(), to = edge.GetProperty("to").GetInt32(),
                            ta = edge.GetProperty("ta").GetInt32();
                        float moveLogit = net.MoveLogit(hidden, token, Floats(edge.GetProperty("f")), te, to, ta,
                            edge.GetProperty("prior").GetSingle());
                        float expectedMove = edge.GetProperty("logit").GetSingle();
                        worst = MathF.Max(worst, MathF.Abs(moveLogit - expectedMove));
                        Assert.That(moveLogit, Is.EqualTo(expectedMove).Within(1e-4f), "move logit");
                        moves++;
                        if (te >= 0 || to >= 0 || ta >= 0) targeted++;
                    }
                }
            }
            Assert.That(units, Is.GreaterThan(8), "unit head barely exercised");
            Assert.That(moves, Is.GreaterThan(100), "move head barely exercised");
            Assert.That(targeted, Is.GreaterThan(10), "no candidate with a target token: that path is untested");
            TestContext.Out.WriteLine($"{units} unit logits, {moves} move logits ({targeted} with a target), worst abs error {worst:E2}");
        }

        [Test]
        public void TheFixture_MatchesThisBuildsTokenSchema_AndAWrongShapeIsRefused()
        {
            string json = File.ReadAllText(FixturePath);
            Assert.That(() => TokenNet.FromJson(json), Throws.Nothing);
            // A weights file for another unit width must fail at load, not compute garbage in a game.
            string broken = json.Replace($"\"shape\":[16,{TokenEncoder.UnitWidth}]", "\"shape\":[16,300]");
            Assert.That(broken, Is.Not.EqualTo(json), "the fixture's unit embedding was not found");
            Assert.That(() => TokenNet.FromJson(broken), Throws.InstanceOf<InvalidDataException>());
        }

        /// <summary>
        /// Plan sec 11.4: a trunk pass must stay around 2 ms at the proposed size (width 64, 3 layers)
        /// on a 2k board, against 20-30 ms per search iteration. Random weights - cost does not depend
        /// on them. The bound is loose (best of many, 10 ms) so a loaded box does not fail the suite;
        /// the measured number is printed and recorded in the #191 ledger.
        /// </summary>
        [Test]
        public void ATrunkPass_AtTheRealSize_FitsTheSearchBudget()
        {
            TokenNet net = TokenNet.FromJson(RandomWeights(width: 64, layers: 3, heads: 4, ff: 128, head: 128));
            var random = new Random(191);
            float[] Row(int width) => Enumerable.Range(0, width).Select(_ => (float)random.NextDouble()).ToArray();
            List<float[]> units = Enumerable.Range(0, 20).Select(_ => Row(TokenEncoder.UnitWidth)).ToList();
            List<float[]> objectives = Enumerable.Range(0, 4).Select(_ => Row(TokenEncoder.ObjectiveWidth)).ToList();
            List<float[]> terrain = Enumerable.Range(0, 9).Select(_ => Row(TokenEncoder.TerrainWidth)).ToList();
            float[] global = Row(PositionEncoder.VectorWidth);
            float[] candidate = Row(TokenEncoder.CandidateWidth);

            double bestTrunk = double.MaxValue, bestHeads = double.MaxValue;
            for (int i = 0; i < 60; i++)
            {
                long start = Stopwatch.GetTimestamp();
                TokenNet.Hidden hidden = net.Trunk(global, units, objectives, terrain);
                long mid = Stopwatch.GetTimestamp();
                net.Value(hidden);
                for (int u = 0; u < 8; u++) net.UnitLogit(hidden, u, 0.1f);
                for (int e = 0; e < 16; e++) net.MoveLogit(hidden, 0, candidate, 12, 1, -1, 0.1f);
                long end = Stopwatch.GetTimestamp();
                bestTrunk = Math.Min(bestTrunk, Stopwatch.GetElapsedTime(start, mid).TotalMilliseconds);
                bestHeads = Math.Min(bestHeads, Stopwatch.GetElapsedTime(mid, end).TotalMilliseconds);
            }
            TestContext.Out.WriteLine($"{net.WeightCount} weights, 34 tokens: trunk {bestTrunk:F3} ms, "
                + $"value + 8 unit logits + 16 move logits {bestHeads:F3} ms (best of 60)");
            Assert.That(bestTrunk, Is.LessThan(10.0), "trunk pass far outside the plan's 2 ms budget");
        }

        private static string RandomWeights(int width, int layers, int heads, int ff, int head)
        {
            var random = new Random(7);
            var json = new StringBuilder();
            json.Append($"{{\"schema\":{TokenEncoder.SchemaVersion},\"config\":{{\"width\":{width},\"layers\":{layers},"
                + $"\"heads\":{heads},\"terrain\":true,\"prior_input\":true}},\"tensors\":{{");
            bool first = true;
            void Tensor(string name, params int[] shape)
            {
                if (!first) json.Append(',');
                first = false;
                int count = shape.Aggregate(1, (a, b) => a * b);
                json.Append($"\"{name}\":{{\"shape\":[{string.Join(",", shape)}],\"data\":[");
                for (int i = 0; i < count; i++)
                {
                    if (i > 0) json.Append(',');
                    json.Append(((random.NextDouble() - 0.5) * 0.2).ToString("F5", System.Globalization.CultureInfo.InvariantCulture));
                }
                json.Append("]}");
            }
            void Linear(string name, int inputs, int outputs)
            {
                Tensor(name + ".weight", outputs, inputs);
                Tensor(name + ".bias", outputs);
            }
            void Norm(string name)
            {
                Tensor(name + ".weight", width);
                Tensor(name + ".bias", width);
            }
            Linear("embed_global", PositionEncoder.VectorWidth, width);
            Linear("embed_unit", TokenEncoder.UnitWidth, width);
            Linear("embed_obj", TokenEncoder.ObjectiveWidth, width);
            Linear("embed_terrain", TokenEncoder.TerrainWidth, width);
            for (int i = 0; i < layers; i++)
            {
                Norm($"blocks.{i}.norm1");
                Linear($"blocks.{i}.qkv", width, 3 * width);
                Linear($"blocks.{i}.proj", width, width);
                Norm($"blocks.{i}.norm2");
                Linear($"blocks.{i}.ff1", width, ff);
                Linear($"blocks.{i}.ff2", ff, width);
            }
            Norm("norm");
            Linear("value.0", width, head);
            Linear("value.2", head, 3);
            Linear("unit.0", 2 * width + 1, head);
            Linear("unit.2", head, 1);
            Linear("move.0", 5 * width + TokenEncoder.CandidateWidth + 3 + 1, head);
            Linear("move.2", head, head);
            Linear("move.4", head, 1);
            json.Append("}}");
            return json.ToString();
        }
    }
}
