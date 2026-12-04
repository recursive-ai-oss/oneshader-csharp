namespace OneShader.Types;

/// <summary>
/// One bit-field of a struct: <c>uint b : 5;</c>. Consecutive bit-fields of one integer type share a storage unit,
/// which is an ordinary member of the struct (named after the first bit-field in it) and is what buffer layouts see.
/// </summary>
internal sealed class BitFieldMember(string name, int unitIndex, int shift, int width, ScalarType type)
{
    /// <summary>The name used in the source.</summary>
    public string Name { get; } = name;

    /// <summary>Index of the storage unit among the struct's fields.</summary>
    public int UnitIndex { get; } = unitIndex;

    /// <summary>Bit position of the lowest bit within the unit (the first bit-field of a unit is at 0).</summary>
    public int Shift { get; } = shift;

    /// <summary>Number of bits.</summary>
    public int Width { get; } = width;

    /// <summary>The declared integer type, which is also the type of the storage unit.</summary>
    public ScalarType Type { get; } = type;
}
