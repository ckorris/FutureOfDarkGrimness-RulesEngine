
namespace FDG.Data
{
    // IEquatable: this struct keys dictionaries all over the engine and the AI's per-activation caches. Without
    // it every lookup compared through ValueType.Equals(object) - a box per probe (#474 perf profile).
    public struct DataReference : IEquatable<DataReference>
    {
        public TypeID TypeID;
        public int Index;
        public int Generation;

        public bool Equals(DataReference other) =>
            Index == other.Index && Generation == other.Generation && TypeID.Equals(other.TypeID);

        public override bool Equals(object? obj) => obj is DataReference other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(TypeID.ID, Index, Generation);
    }
}
