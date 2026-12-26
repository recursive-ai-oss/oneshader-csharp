using System;
using System.Collections.Generic;
using System.Globalization;

namespace OneShader.Glsl;

internal enum GlslTypeKind
{
    /// <summary>The type of something already reported as wrong; no further errors follow from it.</summary>
    Error,
    Void,
    Scalar,
    Vector,
    Matrix,
    Sampler,
    Struct,
    Array,
}

internal enum GlslBasicType
{
    None,
    Float,
    Int,
    UInt,
    Bool,
}

internal enum GlslPrecision
{
    None,
    Low,
    Medium,
    High,
}

internal enum GlslSamplerDimension
{
    Texture2D,
    Texture3D,
    Cube,
    Texture2DArray,
}

/// <summary>A struct declaration. Two structs are the same type only when they are the same declaration.</summary>
internal sealed class GlslStruct(string name, IReadOnlyList<GlslField> fields)
{
    /// <summary>Empty for a struct without a name.</summary>
    public string Name { get; } = name;

    public IReadOnlyList<GlslField> Fields { get; } = fields;
}

internal sealed record GlslField(string Name, GlslType Type, GlslPrecision Precision);

/// <summary>
/// A GLSL type. Matrices are column major: <c>matCxR</c> has <see cref="Columns"/> = C columns of
/// <see cref="Rows"/> = R components.
/// </summary>
internal sealed class GlslType : IEquatable<GlslType>
{
    public static readonly GlslType Error = new(GlslTypeKind.Error, GlslBasicType.None, 0, 0);
    public static readonly GlslType Void = new(GlslTypeKind.Void, GlslBasicType.None, 0, 0);
    public static readonly GlslType Float = new(GlslTypeKind.Scalar, GlslBasicType.Float, 1, 1);
    public static readonly GlslType Int = new(GlslTypeKind.Scalar, GlslBasicType.Int, 1, 1);
    public static readonly GlslType UInt = new(GlslTypeKind.Scalar, GlslBasicType.UInt, 1, 1);
    public static readonly GlslType Bool = new(GlslTypeKind.Scalar, GlslBasicType.Bool, 1, 1);

    private static readonly GlslType[] Vectors = MakeVectors();
    private static readonly GlslType[] Matrices = MakeMatrices();

    private GlslType(GlslTypeKind kind, GlslBasicType basic, int rows, int columns)
    {
        Kind = kind;
        Basic = basic;
        Rows = rows;
        Columns = columns;
    }

    public GlslTypeKind Kind { get; }

    /// <summary>Component type of scalars, vectors and matrices; what a sampler returns.</summary>
    public GlslBasicType Basic { get; }

    /// <summary>Vector size, or the number of rows of a matrix; 1 for a scalar.</summary>
    public int Rows { get; }

    /// <summary>Number of columns of a matrix; 1 for a scalar or vector.</summary>
    public int Columns { get; }

    public GlslSamplerDimension Dimension { get; private init; }

    /// <summary>A depth-comparison sampler.</summary>
    public bool IsShadow { get; private init; }

    /// <summary>Element type of an array. Arrays of arrays do not exist in these versions.</summary>
    public GlslType? Element { get; private init; }

    public int Length { get; private init; }

    public GlslStruct? Struct { get; private init; }

    public bool IsError => Kind == GlslTypeKind.Error;

    public bool IsScalar => Kind == GlslTypeKind.Scalar;

    public bool IsVector => Kind == GlslTypeKind.Vector;

    public bool IsMatrix => Kind == GlslTypeKind.Matrix;

    public bool IsArray => Kind == GlslTypeKind.Array;

    public bool IsStruct => Kind == GlslTypeKind.Struct;

    public bool IsSampler => Kind == GlslTypeKind.Sampler;

    public bool IsNumeric => Basic is GlslBasicType.Float or GlslBasicType.Int or GlslBasicType.UInt &&
        Kind is GlslTypeKind.Scalar or GlslTypeKind.Vector or GlslTypeKind.Matrix;

    /// <summary>Scalar components in the flat order constants use; 0 for samplers and void.</summary>
    public int ComponentCount => Kind switch
    {
        GlslTypeKind.Scalar or GlslTypeKind.Vector or GlslTypeKind.Matrix => Rows * Columns,
        GlslTypeKind.Array => Saturate((long)Length * Element!.ComponentCount),
        GlslTypeKind.Struct => StructComponents(),
        _ => 0,
    };

    public bool ContainsSampler => Kind switch
    {
        GlslTypeKind.Sampler => true,
        GlslTypeKind.Array => Element!.ContainsSampler,
        GlslTypeKind.Struct => AnyField(static t => t.ContainsSampler),
        _ => false,
    };

    public bool ContainsArray => Kind switch
    {
        GlslTypeKind.Array => true,
        GlslTypeKind.Struct => AnyField(static t => t.ContainsArray),
        _ => false,
    };

    public static GlslType Scalar(GlslBasicType basic) => basic switch
    {
        GlslBasicType.Float => Float,
        GlslBasicType.Int => Int,
        GlslBasicType.UInt => UInt,
        GlslBasicType.Bool => Bool,
        _ => Error,
    };

    /// <summary>A vector of the given size; size 1 gives the scalar.</summary>
    public static GlslType Vector(GlslBasicType basic, int size) =>
        size == 1 ? Scalar(basic) : Vectors[(((int)basic - 1) * 3) + size - 2];

    public static GlslType Matrix(int columns, int rows) => Matrices[((columns - 2) * 3) + rows - 2];

    public static GlslType Sampler(GlslSamplerDimension dimension, GlslBasicType basic, bool shadow) =>
        new(GlslTypeKind.Sampler, basic, 0, 0) { Dimension = dimension, IsShadow = shadow };

    public static GlslType ArrayOf(GlslType element, int length) =>
        new(GlslTypeKind.Array, element.Basic, 0, 0) { Element = element, Length = length };

    public static GlslType Of(GlslStruct declaration) =>
        new(GlslTypeKind.Struct, GlslBasicType.None, 0, 0) { Struct = declaration };

    public bool Equals(GlslType? other) =>
        other is not null && (ReferenceEquals(this, other) || (Kind == other.Kind && Basic == other.Basic &&
            Rows == other.Rows && Columns == other.Columns && Dimension == other.Dimension &&
            IsShadow == other.IsShadow && Length == other.Length && ReferenceEquals(Struct, other.Struct) &&
            (Element is null ? other.Element is null : Element.Equals(other.Element))));

    public override bool Equals(object? obj) => Equals(obj as GlslType);

    public override int GetHashCode() => HashCode.Combine(Kind, Basic, Rows, Columns, Length, Dimension);

    /// <summary>The GLSL spelling.</summary>
    public override string ToString() => Kind switch
    {
        GlslTypeKind.Void => "void",
        GlslTypeKind.Scalar => ScalarName(Basic),
        GlslTypeKind.Vector => (Basic switch
        {
            GlslBasicType.Int => "ivec",
            GlslBasicType.UInt => "uvec",
            GlslBasicType.Bool => "bvec",
            _ => "vec",
        }) + Rows.ToString(CultureInfo.InvariantCulture),
        GlslTypeKind.Matrix => Columns == Rows
            ? "mat" + Columns.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"mat{Columns}x{Rows}"),
        GlslTypeKind.Sampler => (Basic switch { GlslBasicType.Int => "i", GlslBasicType.UInt => "u", _ => "" }) +
            "sampler" + Dimension switch
            {
                GlslSamplerDimension.Texture2D => "2D",
                GlslSamplerDimension.Texture3D => "3D",
                GlslSamplerDimension.Cube => "Cube",
                _ => "2DArray",
            } + (IsShadow ? "Shadow" : ""),
        GlslTypeKind.Struct => Struct!.Name.Length == 0 ? "struct" : Struct.Name,
        GlslTypeKind.Array => string.Create(CultureInfo.InvariantCulture, $"{Element}[{Length}]"),
        _ => "<error>",
    };

    private static string ScalarName(GlslBasicType basic) => basic switch
    {
        GlslBasicType.Int => "int",
        GlslBasicType.UInt => "uint",
        GlslBasicType.Bool => "bool",
        _ => "float",
    };

    private static int Saturate(long value) => value > int.MaxValue ? int.MaxValue : (int)value;

    private int StructComponents()
    {
        long sum = 0;
        foreach (GlslField field in Struct!.Fields)
        {
            sum += field.Type.ComponentCount;
        }

        return Saturate(sum);
    }

    private bool AnyField(Func<GlslType, bool> test)
    {
        foreach (GlslField field in Struct!.Fields)
        {
            if (test(field.Type))
            {
                return true;
            }
        }

        return false;
    }

    private static GlslType[] MakeVectors()
    {
        var result = new GlslType[12];
        for (int basic = 0; basic < 4; basic++)
        {
            for (int size = 2; size <= 4; size++)
            {
                result[(basic * 3) + size - 2] = new(GlslTypeKind.Vector, (GlslBasicType)(basic + 1), size, 1);
            }
        }

        return result;
    }

    private static GlslType[] MakeMatrices()
    {
        var result = new GlslType[9];
        for (int columns = 2; columns <= 4; columns++)
        {
            for (int rows = 2; rows <= 4; rows++)
            {
                result[((columns - 2) * 3) + rows - 2] = new(GlslTypeKind.Matrix, GlslBasicType.Float, rows, columns);
            }
        }

        return result;
    }
}
