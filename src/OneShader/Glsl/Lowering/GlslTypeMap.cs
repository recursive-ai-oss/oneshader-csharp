using System;
using System.Collections.Generic;
using OneShader.Reflection;
using OneShader.Types;

namespace OneShader.Glsl;

/// <summary>A shader needs something this implementation does not do; the message becomes the link log.</summary>
internal sealed class GlslUnsupportedException : Exception
{
    public GlslUnsupportedException()
    {
    }

    public GlslUnsupportedException(string message)
        : base(message)
    {
    }

    public GlslUnsupportedException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// The IR types of GLSL types, and their std140 layout. A <c>matCxR</c> becomes a matrix with C rows of R columns, one row
/// per GLSL column: that is the SPIR-V matrix with C columns that GLSL means, and <c>m[i]</c> is column i. Matrix products
/// therefore swap their operands. Samplers have no value type and are left out of structs.
/// </summary>
internal sealed class GlslTypeMap
{
    /// <summary>Elements the arrays of one variable may hold outside uniform storage; above this a zero value cannot be written.</summary>
    public const int MaxElements = 4096;

    /// <summary>Bytes one uniform block may take.</summary>
    public const int MaxBlockBytes = 1 << 20;

    private const int MaxDepth = 64;

    private readonly Dictionary<GlslType, HlslType?> _types = [];
    private readonly Dictionary<GlslStruct, HlslType?> _structs = [];
    private int _depth;

    public static ScalarType Scalar(GlslBasicType basic) => basic switch
    {
        GlslBasicType.Int => ScalarType.Int,
        GlslBasicType.UInt => ScalarType.UInt,
        GlslBasicType.Bool => ScalarType.Bool,
        _ => ScalarType.Float,
    };

    /// <summary>The value type, without sampler members; null when nothing but samplers is in it.</summary>
    public HlslType? Find(GlslType type)
    {
        if (_types.TryGetValue(type, out var made))
        {
            return made;
        }

        if (++_depth > MaxDepth)
        {
            throw new GlslUnsupportedException("A type is nested too deeply.");
        }

        HlslType? result = type.Kind switch
        {
            GlslTypeKind.Scalar => Scalar(type.Basic),
            GlslTypeKind.Vector => HlslType.Vector(Scalar(type.Basic), type.Rows),
            GlslTypeKind.Matrix => HlslType.Matrix(ScalarType.Float, type.Columns, type.Rows),
            GlslTypeKind.Array => Find(type.Element!) is { } element ? HlslType.Array(element, type.Length) : null,
            GlslTypeKind.Struct => Struct(type.Struct!),
            GlslTypeKind.Sampler => null,
            _ => HlslType.Void,
        };
        _depth--;
        _types[type] = result;
        return result;
    }

    /// <summary>The value type of a type that has one.</summary>
    public HlslType Of(GlslType type) => Find(type) ?? throw new GlslUnsupportedException("A sampler cannot be used as a value here.");

    /// <summary>The value type of a variable outside uniform storage, limited in size so that it can be zeroed.</summary>
    public HlslType OfVariable(GlslType type)
    {
        if (type.ComponentCount > MaxElements * 4)
        {
            throw new GlslUnsupportedException("A variable of type " + type + " is too large.");
        }

        var result = Of(type);
        CheckArrays(result, 1);
        return result;
    }

    private static void CheckArrays(HlslType type, long outer)
    {
        if (type is ArrayType a)
        {
            if (outer * a.Length > MaxElements)
            {
                throw new GlslUnsupportedException("An array has more than " + MaxElements + " elements.");
            }

            CheckArrays(a.Element, outer * a.Length);
        }
        else if (type is StructType s)
        {
            foreach (var field in s.Fields)
            {
                CheckArrays(field.Type, outer);
            }
        }
    }

    private HlslType? Struct(GlslStruct declaration)
    {
        if (_structs.TryGetValue(declaration, out var made))
        {
            return made;
        }

        var fields = new List<StructField>(declaration.Fields.Count);
        foreach (var field in declaration.Fields)
        {
            if (Find(field.Type) is { } t)
            {
                fields.Add(new StructField(field.Name, t));
            }
        }

        HlslType? result = fields.Count == 0 ? null : new StructType(declaration.Name, fields);
        _structs[declaration] = result;
        return result;
    }

    /// <summary>The position of a GLSL struct field among the value fields, or -1 for a field that holds only samplers.</summary>
    public int ValueField(GlslStruct declaration, int field)
    {
        int at = 0;
        for (int i = 0; i <= field; i++)
        {
            bool value = Find(declaration.Fields[i].Type) is not null;
            if (i == field)
            {
                return value ? at : -1;
            }

            at += value ? 1 : 0;
        }

        return -1;
    }

    // ---- std140 (OpenGL ES 3.0, 2.12.6.4) ---------------------------------------------------------

    private static int Align(long value, int alignment)
    {
        long result = (value + alignment - 1) / alignment * alignment;
        return result <= MaxBlockBytes ? (int)result : throw new GlslUnsupportedException("The uniforms of one block take more than " + MaxBlockBytes + " bytes.");
    }

    public TypeLayout Layout(GlslType type, bool rowMajor)
    {
        if (++_depth > MaxDepth)
        {
            throw new GlslUnsupportedException("A type is nested too deeply.");
        }

        var ir = Of(type);
        TypeLayout result;
        switch (type.Kind)
        {
            case GlslTypeKind.Scalar:
                result = new TypeLayout(ir, 4, 4);
                break;
            case GlslTypeKind.Vector:
                result = new TypeLayout(ir, 4 * type.Rows, type.Rows == 2 ? 8 : 16);
                break;
            case GlslTypeKind.Matrix:
                // Column major keeps each GLSL column, an IR row, in one piece: the IR's "row major".
                result = new TypeLayout(ir, 16 * (rowMajor ? type.Rows : type.Columns), 16)
                {
                    MatrixStride = 16,
                    MatrixPacking = rowMajor ? MatrixPacking.ColumnMajor : MatrixPacking.RowMajor,
                    ElementBytes = 4,
                };
                break;
            case GlslTypeKind.Array:
            {
                var element = Layout(type.Element!, rowMajor);
                int alignment = Align(element.Alignment, 16);
                int stride = Align(element.Size, alignment);
                result = new TypeLayout(ir, Align((long)stride * type.Length, 1), alignment)
                {
                    ArrayStride = stride,
                    ArrayLength = type.Length,
                    Element = element,
                };
                break;
            }

            default:
            {
                var members = new List<(StructField, GlslType, bool)>();
                var declaration = type.Struct!;
                int at = 0;
                foreach (var field in declaration.Fields)
                {
                    if (Find(field.Type) is not null)
                    {
                        members.Add((((StructType)ir).Fields[at++], field.Type, rowMajor));
                    }
                }

                result = Block((StructType)ir, members);
                break;
            }
        }

        _depth--;
        return result;
    }

    /// <summary>The IR struct of a uniform block and its layout.</summary>
    public (StructType Type, TypeLayout Layout) UniformBlock(GlslBlock block)
    {
        var fields = new List<StructField>(block.Members.Count);
        var members = new List<(StructField, GlslType, bool)>(block.Members.Count);
        foreach (var member in block.Members)
        {
            var field = new StructField(member.Name, Of(member.Type));
            fields.Add(field);
            members.Add((field, member.Type, member.RowMajor));
        }

        var type = new StructType(block.Name, fields);
        return (type, Block(type, members));
    }

    /// <summary>The layout of a block or struct: members in order, each at its own alignment.</summary>
    public TypeLayout Block(StructType type, IReadOnlyList<(StructField Field, GlslType Type, bool RowMajor)> members)
    {
        var placed = new List<MemberLayout>(members.Count);
        long cursor = 0;
        int alignment = 16;
        foreach (var (field, glsl, rowMajor) in members)
        {
            var layout = Layout(glsl, rowMajor);
            int offset = Align(cursor, layout.Alignment);
            placed.Add(new MemberLayout(field, offset, layout));
            cursor = offset + (long)layout.Size;
            alignment = Math.Max(alignment, layout.Alignment);
        }

        return new TypeLayout(type, Align(cursor, alignment), alignment) { Members = placed };
    }
}
