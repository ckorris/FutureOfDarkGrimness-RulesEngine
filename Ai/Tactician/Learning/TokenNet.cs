using System.Numerics;
using System.Text.Json;

namespace FDG.Ai.Tactician.Learning
{
    /// <summary>
    /// The Phase D net's forward pass in plain C# (#191, docs/ai-agent-plan.md sec 11.2 / 11.4, fork F1):
    /// a small set transformer over <see cref="TokenEncoder"/>'s rows with a value head and a two-level
    /// policy head. The reference is <c>FdgLab/python/d_model.py</c>; <c>d_export.py</c> writes the
    /// weights JSON this loads, and <c>TokenNetTests</c> holds it to what torch computed.
    /// <para>
    /// Token order: global, units, objectives, terrain. One board is one <see cref="Trunk"/> call; the
    /// heads then read rows of its result, so a node pays for the trunk once however many candidates
    /// it ranks. No native dependency - the four platform archives stay as they are.
    /// </para>
    /// <para>
    /// Both policy heads also read the HAND prior's log-probability for their own candidate (fork F6):
    /// the net learns a correction to the hand policy rather than a replacement.
    /// </para>
    /// </summary>
    public sealed class TokenNet
    {
        private const float NormEpsilon = 1e-5f;
        private const float PriorFloor = 1e-6f;

        private sealed record Linear(float[] Weight, float[] Bias, int In, int Out);
        private sealed record Norm(float[] Gain, float[] Bias);
        private sealed record Block(Norm Norm1, Linear Qkv, Linear Proj, Norm Norm2, Linear Ff1, Linear Ff2);

        private readonly Linear _embedGlobal, _embedUnit, _embedObjective, _embedTerrain;
        private readonly Block[] _blocks;
        private readonly Norm _norm;
        private readonly Linear[] _value, _unit, _move;
        private readonly bool _useTerrain, _priorInput;

        public int Width { get; }
        public int Heads { get; }
        public int WeightCount { get; }

        /// <summary>
        /// Whether the weights were trained with the two activation-boundary globals zeroed
        /// (<c>zero_globals</c> in the export) - what a search must serve, since a tree node has no
        /// boundary to read them from (<see cref="Search.TokenNetBoard"/>).
        /// </summary>
        public bool TrainedWithoutBoundary { get; }

        /// <summary>The trunk's output: one row of <see cref="TokenNet.Width"/> floats per token.</summary>
        public sealed class Hidden
        {
            private readonly float[] _rows;
            private readonly int _width, _units, _objectives;

            internal Hidden(float[] rows, int width, int units, int objectives)
            {
                _rows = rows;
                _width = width;
                _units = units;
                _objectives = objectives;
            }

            public ReadOnlySpan<float> Global => _rows.AsSpan(0, _width);
            public ReadOnlySpan<float> Unit(int row) => _rows.AsSpan((1 + row) * _width, _width);
            public ReadOnlySpan<float> Objective(int row) => _rows.AsSpan((1 + _units + row) * _width, _width);
        }

        private TokenNet(JsonElement root)
        {
            JsonElement config = root.GetProperty("config");
            Width = config.GetProperty("width").GetInt32();
            Heads = config.GetProperty("heads").GetInt32();
            _useTerrain = config.GetProperty("terrain").GetBoolean();
            _priorInput = config.TryGetProperty("prior_input", out JsonElement prior) && prior.GetBoolean();
            var zeroed = new HashSet<int>();
            if (root.TryGetProperty("zero_globals", out JsonElement zeroGlobals))
                foreach (JsonElement index in zeroGlobals.EnumerateArray()) zeroed.Add(index.GetInt32());
            TrainedWithoutBoundary = zeroed.Contains(Search.TokenNetBoard.ActivationFracIndex)
                && zeroed.Contains(Search.TokenNetBoard.ActingSideIsFirstIndex);
            if (Width % Heads != 0) throw new InvalidDataException($"width {Width} is not a multiple of heads {Heads}");

            JsonElement tensors = root.GetProperty("tensors");
            int count = 0;
            float[] Tensor(string name, params int[] shape)
            {
                if (!tensors.TryGetProperty(name, out JsonElement tensor))
                    throw new InvalidDataException($"token net weights: tensor '{name}' is missing");
                int[] actual = tensor.GetProperty("shape").EnumerateArray().Select(e => e.GetInt32()).ToArray();
                if (!actual.SequenceEqual(shape))
                    throw new InvalidDataException(
                        $"token net weights: '{name}' is [{string.Join(",", actual)}], expected [{string.Join(",", shape)}]");
                JsonElement data = tensor.GetProperty("data");
                var values = new float[data.GetArrayLength()];
                int i = 0;
                foreach (JsonElement value in data.EnumerateArray()) values[i++] = value.GetSingle();
                count += values.Length;
                return values;
            }
            int OutOf(string name) =>
                tensors.GetProperty(name + ".bias").GetProperty("shape")[0].GetInt32();
            Linear Lin(string name, int inputs)
            {
                int outputs = OutOf(name);
                return new Linear(Tensor(name + ".weight", outputs, inputs), Tensor(name + ".bias", outputs), inputs, outputs);
            }
            Norm Nrm(string name) => new(Tensor(name + ".weight", Width), Tensor(name + ".bias", Width));

            _embedGlobal = Lin("embed_global", PositionEncoder.VectorWidth);
            _embedUnit = Lin("embed_unit", TokenEncoder.UnitWidth);
            _embedObjective = Lin("embed_obj", TokenEncoder.ObjectiveWidth);
            _embedTerrain = Lin("embed_terrain", TokenEncoder.TerrainWidth);

            int layers = config.GetProperty("layers").GetInt32();
            _blocks = new Block[layers];
            for (int i = 0; i < layers; i++)
            {
                string p = $"blocks.{i}.";
                Linear ff1 = Lin(p + "ff1", Width);
                _blocks[i] = new Block(Nrm(p + "norm1"), Lin(p + "qkv", Width), Lin(p + "proj", Width),
                    Nrm(p + "norm2"), ff1, Lin(p + "ff2", ff1.Out));
                if (_blocks[i].Qkv.Out != 3 * Width)
                    throw new InvalidDataException($"token net weights: {p}qkv has {_blocks[i].Qkv.Out} outputs");
            }
            _norm = Nrm("norm");

            int extra = _priorInput ? 1 : 0;
            Linear[] Mlp(string name, int inputs, params int[] indices)
            {
                var chain = new Linear[indices.Length];
                for (int i = 0; i < indices.Length; i++)
                {
                    chain[i] = Lin($"{name}.{indices[i]}", inputs);
                    inputs = chain[i].Out;
                }
                return chain;
            }
            _value = Mlp("value", Width, 0, 2);
            _unit = Mlp("unit", 2 * Width + extra, 0, 2);
            _move = Mlp("move", 5 * Width + TokenEncoder.CandidateWidth + 3 + extra, 0, 2, 4);
            WeightCount = count;
        }

        public static TokenNet FromJson(string json)
        {
            using JsonDocument document = JsonDocument.Parse(json);
            int schema = document.RootElement.GetProperty("schema").GetInt32();
            if (schema != TokenEncoder.SchemaVersion)
                throw new InvalidDataException($"token net weights are schema {schema}, this build encodes {TokenEncoder.SchemaVersion}");
            return new TokenNet(document.RootElement);
        }

        public static TokenNet FromFile(string path) => FromJson(File.ReadAllText(path));

        /// <summary>One pass over a board's tokens. <paramref name="terrain"/> may be empty.</summary>
        public Hidden Trunk(ReadOnlySpan<float> global, IReadOnlyList<float[]> units,
            IReadOnlyList<float[]> objectives, IReadOnlyList<float[]> terrain)
        {
            int w = Width;
            int terrainCount = _useTerrain ? terrain.Count : 0;
            int length = 1 + units.Count + objectives.Count + terrainCount;
            var x = new float[length * w];
            Apply(_embedGlobal, global, x.AsSpan(0, w));
            int row = 1;
            foreach (float[] unit in units) Apply(_embedUnit, unit, x.AsSpan(row++ * w, w));
            foreach (float[] objective in objectives) Apply(_embedObjective, objective, x.AsSpan(row++ * w, w));
            for (int i = 0; i < terrainCount; i++) Apply(_embedTerrain, terrain[i], x.AsSpan(row++ * w, w));

            int headWidth = w / Heads;
            float scale = 1f / MathF.Sqrt(headWidth);
            var normed = new float[w];
            var qkv = new float[length * 3 * w];
            var mixed = new float[length * w];
            var scores = new float[length];
            var projected = new float[w];
            var hidden = new float[_blocks.Length == 0 ? 0 : _blocks[0].Ff1.Out];

            foreach (Block block in _blocks)
            {
                for (int t = 0; t < length; t++)
                {
                    LayerNorm(block.Norm1, x.AsSpan(t * w, w), normed);
                    Apply(block.Qkv, normed, qkv.AsSpan(t * 3 * w, 3 * w));
                }
                Array.Clear(mixed);
                for (int head = 0; head < Heads; head++)
                {
                    int offset = head * headWidth;
                    for (int t = 0; t < length; t++)
                    {
                        ReadOnlySpan<float> q = qkv.AsSpan(t * 3 * w + offset, headWidth);
                        float top = float.NegativeInfinity;
                        for (int s = 0; s < length; s++)
                        {
                            scores[s] = Dot(q, qkv.AsSpan(s * 3 * w + w + offset, headWidth)) * scale;
                            if (scores[s] > top) top = scores[s];
                        }
                        float total = 0f;
                        for (int s = 0; s < length; s++)
                        {
                            scores[s] = MathF.Exp(scores[s] - top);
                            total += scores[s];
                        }
                        Span<float> target = mixed.AsSpan(t * w + offset, headWidth);
                        for (int s = 0; s < length; s++)
                            AddScaled(target, qkv.AsSpan(s * 3 * w + 2 * w + offset, headWidth), scores[s] / total);
                    }
                }
                for (int t = 0; t < length; t++)
                {
                    Span<float> token = x.AsSpan(t * w, w);
                    Apply(block.Proj, mixed.AsSpan(t * w, w), projected);
                    AddScaled(token, projected, 1f);
                    LayerNorm(block.Norm2, token, normed);
                    Apply(block.Ff1, normed, hidden);
                    Relu(hidden);
                    Apply(block.Ff2, hidden, projected);
                    AddScaled(token, projected, 1f);
                }
            }
            for (int t = 0; t < length; t++)
            {
                Span<float> token = x.AsSpan(t * w, w);
                LayerNorm(_norm, token, normed);
                normed.CopyTo(token);
            }
            return new Hidden(x, w, units.Count, objectives.Count);
        }

        /// <summary>
        /// The value head for the side the tokens were encoded for: the chance it wins (1 win / 0.5 tie
        /// / 0 loss), its predicted normalized objective difference, and the search root value it expects.
        /// </summary>
        public (float Result, float ObjectiveDiff, float RootValue) Value(Hidden hidden)
        {
            float[] output = Run(_value, hidden.Global.ToArray());
            return (Sigmoid(output[0]), output[1], Sigmoid(output[2]));
        }

        /// <summary>The raw value outputs (result logit, objective difference, root value logit).</summary>
        public float[] ValueRaw(Hidden hidden) => Run(_value, hidden.Global.ToArray());

        /// <summary>The unit head's logit for activating the unit in <paramref name="unitRow"/>.</summary>
        public float UnitLogit(Hidden hidden, int unitRow, float handPrior)
        {
            int w = Width;
            var input = new float[_unit[0].In];
            hidden.Unit(unitRow).CopyTo(input);
            hidden.Global.CopyTo(input.AsSpan(w));
            if (_priorInput) input[2 * w] = MathF.Log(MathF.Max(handPrior, PriorFloor));
            return Run(_unit, input)[0];
        }

        /// <summary>
        /// The move head's logit for one candidate of the unit in <paramref name="unitRow"/>. The target
        /// rows are -1 when the candidate has none (<see cref="TokenEncoder.CandidateTokens"/>).
        /// </summary>
        public float MoveLogit(Hidden hidden, int unitRow, ReadOnlySpan<float> candidate,
            int targetEnemy, int targetObjective, int targetAlly, float handPrior)
        {
            int w = Width;
            var input = new float[_move[0].In];
            hidden.Unit(unitRow).CopyTo(input);
            hidden.Global.CopyTo(input.AsSpan(w));
            candidate.CopyTo(input.AsSpan(2 * w));
            int at = 2 * w + TokenEncoder.CandidateWidth;
            if (targetEnemy >= 0) hidden.Unit(targetEnemy).CopyTo(input.AsSpan(at));
            if (targetObjective >= 0) hidden.Objective(targetObjective).CopyTo(input.AsSpan(at + w));
            if (targetAlly >= 0) hidden.Unit(targetAlly).CopyTo(input.AsSpan(at + 2 * w));
            at += 3 * w;
            input[at] = targetEnemy >= 0 ? 1f : 0f;
            input[at + 1] = targetObjective >= 0 ? 1f : 0f;
            input[at + 2] = targetAlly >= 0 ? 1f : 0f;
            if (_priorInput) input[at + 3] = MathF.Log(MathF.Max(handPrior, PriorFloor));
            return Run(_move, input)[0];
        }

        private static float[] Run(Linear[] chain, float[] input)
        {
            float[] current = input;
            for (int i = 0; i < chain.Length; i++)
            {
                var next = new float[chain[i].Out];
                Apply(chain[i], current, next);
                if (i < chain.Length - 1) Relu(next);
                current = next;
            }
            return current;
        }

        private static void Apply(Linear layer, ReadOnlySpan<float> input, Span<float> output)
        {
            if (input.Length != layer.In)
                throw new ArgumentException($"expected {layer.In} inputs, got {input.Length}");
            for (int o = 0; o < layer.Out; o++)
                output[o] = layer.Bias[o] + Dot(layer.Weight.AsSpan(o * layer.In, layer.In), input);
        }

        private static void LayerNorm(Norm norm, ReadOnlySpan<float> input, Span<float> output)
        {
            float mean = 0f;
            foreach (float value in input) mean += value;
            mean /= input.Length;
            float variance = 0f;
            foreach (float value in input) variance += (value - mean) * (value - mean);
            float inverse = 1f / MathF.Sqrt(variance / input.Length + NormEpsilon);
            for (int i = 0; i < input.Length; i++)
                output[i] = (input[i] - mean) * inverse * norm.Gain[i] + norm.Bias[i];
        }

        private static void Relu(Span<float> values)
        {
            for (int i = 0; i < values.Length; i++)
                if (values[i] < 0f) values[i] = 0f;
        }

        private static float Sigmoid(float x) => 1f / (1f + MathF.Exp(-x));

        private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
        {
            int i = 0;
            float sum = 0f;
            if (Vector.IsHardwareAccelerated && a.Length >= Vector<float>.Count)
            {
                Vector<float> acc = Vector<float>.Zero;
                int last = a.Length - Vector<float>.Count;
                for (; i <= last; i += Vector<float>.Count)
                    acc += new Vector<float>(a.Slice(i)) * new Vector<float>(b.Slice(i));
                sum = Vector.Sum(acc);
            }
            for (; i < a.Length; i++) sum += a[i] * b[i];
            return sum;
        }

        private static void AddScaled(Span<float> target, ReadOnlySpan<float> source, float scale)
        {
            for (int i = 0; i < target.Length; i++) target[i] += source[i] * scale;
        }
    }
}
