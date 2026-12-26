using System;
using System.Collections.Generic;

namespace OneShader.Glsl;

internal sealed partial class GlslAnalyzer
{
    private readonly List<GlslFunction> _allFunctions = [];
    private readonly HashSet<string> _blockNames = new(StringComparer.Ordinal);
    private bool _defaultRowMajor;

    private static readonly HashSet<string> Reserved100 = new(StringComparer.Ordinal)
    {
        "asm", "class", "union", "enum", "typedef", "template", "this", "packed", "goto", "switch", "default", "inline",
        "noinline", "volatile", "public", "static", "extern", "external", "interface", "flat", "long", "short", "double",
        "half", "fixed", "unsigned", "superp", "input", "output", "hvec2", "hvec3", "hvec4", "dvec2", "dvec3", "dvec4",
        "fvec2", "fvec3", "fvec4", "sampler1D", "sampler3D", "sampler1DShadow", "sampler2DShadow", "sampler2DRect",
        "sampler3DRect", "sampler2DRectShadow", "sizeof", "cast", "namespace", "using",
    };

    private static readonly HashSet<string> Reserved300 = new(StringComparer.Ordinal)
    {
        "attribute", "varying", "coherent", "volatile", "restrict", "readonly", "writeonly", "resource", "atomic_uint",
        "noperspective", "patch", "sample", "subroutine", "common", "partition", "active", "asm", "class", "union",
        "enum", "typedef", "template", "this", "goto", "inline", "noinline", "public", "static", "extern", "external",
        "interface", "long", "short", "double", "half", "fixed", "unsigned", "superp", "input", "output", "hvec2",
        "hvec3", "hvec4", "dvec2", "dvec3", "dvec4", "fvec2", "fvec3", "fvec4", "sampler3DRect", "filter", "image1D",
        "image2D", "image3D", "imageCube", "iimage1D", "iimage2D", "iimage3D", "iimageCube", "uimage1D", "uimage2D",
        "uimage3D", "uimageCube", "image1DArray", "image2DArray", "iimage1DArray", "iimage2DArray", "uimage1DArray",
        "uimage2DArray", "imageBuffer", "iimageBuffer", "uimageBuffer", "sizeof", "cast", "namespace", "using",
        "sampler1D", "sampler1DShadow", "sampler1DArray", "sampler1DArrayShadow", "isampler1D", "isampler1DArray",
        "usampler1D", "usampler1DArray", "sampler2DRect", "sampler2DRectShadow", "isampler2DRect", "usampler2DRect",
        "samplerBuffer", "isamplerBuffer", "usamplerBuffer", "sampler2DMS", "isampler2DMS", "usampler2DMS",
        "sampler2DMSArray", "isampler2DMSArray", "usampler2DMSArray",
    };

    private static readonly HashSet<string> Keywords100 = new(StringComparer.Ordinal)
    {
        "attribute", "const", "uniform", "varying", "break", "continue", "do", "for", "while", "if", "else", "in", "out",
        "inout", "true", "false", "lowp", "mediump", "highp", "precision", "invariant", "discard", "return", "struct",
    };

    private static readonly HashSet<string> Keywords300 = new(StringComparer.Ordinal)
    {
        "const", "uniform", "layout", "centroid", "flat", "smooth", "break", "continue", "do", "for", "while", "switch",
        "case", "default", "if", "else", "in", "out", "inout", "true", "false", "invariant", "discard", "return",
        "lowp", "mediump", "highp", "precision", "struct",
    };

    private sealed class Qualifiers
    {
        public int Line;
        public bool Any;
        public bool Invariant;
        public bool Centroid;
        public GlslInterpolation? Interpolation;

        /// <summary>const, attribute, varying, uniform, in, out or inout.</summary>
        public string? Storage;

        public GlslPrecision Precision;
        public bool HasLayout;
        public int Location = -1;
        public bool? RowMajor;
        public bool Packing;
    }

    private bool IsReservedOrKeyword(string name) =>
        (_version == 100 ? Keywords100 : Keywords300).Contains(name) ||
        (_version == 100 ? Reserved100 : Reserved300).Contains(name) ||
        TypeByName(name) is not null;

    private string Identifier()
    {
        GlslToken token = Current;
        if (token.Kind != GlslTokenKind.Identifier)
        {
            throw SyntaxError("expected a name");
        }

        if (IsReservedOrKeyword(token.Text))
        {
            throw SyntaxError("a keyword or reserved word cannot be a name");
        }

        Next();
        return token.Text;
    }

    private GlslType? TypeByName(string name)
    {
        switch (name)
        {
            case "void": return GlslType.Void;
            case "float": return GlslType.Float;
            case "int": return GlslType.Int;
            case "bool": return GlslType.Bool;
            case "vec2": return GlslType.Vector(GlslBasicType.Float, 2);
            case "vec3": return GlslType.Vector(GlslBasicType.Float, 3);
            case "vec4": return GlslType.Vector(GlslBasicType.Float, 4);
            case "ivec2": return GlslType.Vector(GlslBasicType.Int, 2);
            case "ivec3": return GlslType.Vector(GlslBasicType.Int, 3);
            case "ivec4": return GlslType.Vector(GlslBasicType.Int, 4);
            case "bvec2": return GlslType.Vector(GlslBasicType.Bool, 2);
            case "bvec3": return GlslType.Vector(GlslBasicType.Bool, 3);
            case "bvec4": return GlslType.Vector(GlslBasicType.Bool, 4);
            case "mat2": return GlslType.Matrix(2, 2);
            case "mat3": return GlslType.Matrix(3, 3);
            case "mat4": return GlslType.Matrix(4, 4);
            case "sampler2D": return Sampler(GlslSamplerDimension.Texture2D, GlslBasicType.Float);
            case "samplerCube": return Sampler(GlslSamplerDimension.Cube, GlslBasicType.Float);
        }

        if (_version != 300)
        {
            return null;
        }

        return name switch
        {
            "uint" => GlslType.UInt,
            "uvec2" => GlslType.Vector(GlslBasicType.UInt, 2),
            "uvec3" => GlslType.Vector(GlslBasicType.UInt, 3),
            "uvec4" => GlslType.Vector(GlslBasicType.UInt, 4),
            "mat2x2" => GlslType.Matrix(2, 2),
            "mat2x3" => GlslType.Matrix(2, 3),
            "mat2x4" => GlslType.Matrix(2, 4),
            "mat3x2" => GlslType.Matrix(3, 2),
            "mat3x3" => GlslType.Matrix(3, 3),
            "mat3x4" => GlslType.Matrix(3, 4),
            "mat4x2" => GlslType.Matrix(4, 2),
            "mat4x3" => GlslType.Matrix(4, 3),
            "mat4x4" => GlslType.Matrix(4, 4),
            "sampler3D" => Sampler(GlslSamplerDimension.Texture3D, GlslBasicType.Float),
            "samplerCubeShadow" => Sampler(GlslSamplerDimension.Cube, GlslBasicType.Float, true),
            "sampler2DShadow" => Sampler(GlslSamplerDimension.Texture2D, GlslBasicType.Float, true),
            "sampler2DArray" => Sampler(GlslSamplerDimension.Texture2DArray, GlslBasicType.Float),
            "sampler2DArrayShadow" => Sampler(GlslSamplerDimension.Texture2DArray, GlslBasicType.Float, true),
            "isampler2D" => Sampler(GlslSamplerDimension.Texture2D, GlslBasicType.Int),
            "isampler3D" => Sampler(GlslSamplerDimension.Texture3D, GlslBasicType.Int),
            "isamplerCube" => Sampler(GlslSamplerDimension.Cube, GlslBasicType.Int),
            "isampler2DArray" => Sampler(GlslSamplerDimension.Texture2DArray, GlslBasicType.Int),
            "usampler2D" => Sampler(GlslSamplerDimension.Texture2D, GlslBasicType.UInt),
            "usampler3D" => Sampler(GlslSamplerDimension.Texture3D, GlslBasicType.UInt),
            "usamplerCube" => Sampler(GlslSamplerDimension.Cube, GlslBasicType.UInt),
            "usampler2DArray" => Sampler(GlslSamplerDimension.Texture2DArray, GlslBasicType.UInt),
            _ => null,
        };
    }

    private static GlslType Sampler(GlslSamplerDimension dimension, GlslBasicType basic, bool shadow = false) =>
        GlslType.Sampler(dimension, basic, shadow);

    private static GlslTypeKey? PrecisionKey(GlslType type)
    {
        GlslType t = type.IsArray ? type.Element! : type;
        if (t.IsSampler)
        {
            return (t.Basic, t.Dimension, t.IsShadow) switch
            {
                (GlslBasicType.Float, GlslSamplerDimension.Texture2D, false) => GlslTypeKey.Sampler2D,
                (GlslBasicType.Float, GlslSamplerDimension.Texture2D, true) => GlslTypeKey.Sampler2DShadow,
                (GlslBasicType.Float, GlslSamplerDimension.Texture3D, _) => GlslTypeKey.Sampler3D,
                (GlslBasicType.Float, GlslSamplerDimension.Cube, false) => GlslTypeKey.SamplerCube,
                (GlslBasicType.Float, GlslSamplerDimension.Cube, true) => GlslTypeKey.SamplerCubeShadow,
                (GlslBasicType.Float, GlslSamplerDimension.Texture2DArray, false) => GlslTypeKey.Sampler2DArray,
                (GlslBasicType.Float, GlslSamplerDimension.Texture2DArray, true) => GlslTypeKey.Sampler2DArrayShadow,
                (GlslBasicType.Int, GlslSamplerDimension.Texture2D, _) => GlslTypeKey.ISampler2D,
                (GlslBasicType.Int, GlslSamplerDimension.Texture3D, _) => GlslTypeKey.ISampler3D,
                (GlslBasicType.Int, GlslSamplerDimension.Cube, _) => GlslTypeKey.ISamplerCube,
                (GlslBasicType.Int, GlslSamplerDimension.Texture2DArray, _) => GlslTypeKey.ISampler2DArray,
                (_, GlslSamplerDimension.Texture2D, _) => GlslTypeKey.USampler2D,
                (_, GlslSamplerDimension.Texture3D, _) => GlslTypeKey.USampler3D,
                (_, GlslSamplerDimension.Cube, _) => GlslTypeKey.USamplerCube,
                _ => GlslTypeKey.USampler2DArray,
            };
        }

        if (t.IsStruct)
        {
            return null;
        }

        return t.Basic switch
        {
            GlslBasicType.Float => GlslTypeKey.Float,
            GlslBasicType.Int or GlslBasicType.UInt => GlslTypeKey.Int,
            _ => null,
        };
    }

    /// <summary>The precision of a declaration, reporting a type that has none.</summary>
    private GlslPrecision PrecisionOf(GlslType type, GlslPrecision declared, int line)
    {
        GlslTypeKey? key = PrecisionKey(type);
        if (key is null)
        {
            if (declared != GlslPrecision.None)
            {
                Error(line, type.ToString(), "precision cannot be declared for this type");
            }

            return GlslPrecision.None;
        }

        if (declared != GlslPrecision.None)
        {
            return declared;
        }

        for (int i = _precisions.Count - 1; i >= 0; i--)
        {
            if (_precisions[i].TryGetValue(key.Value, out GlslPrecision found))
            {
                return found;
            }
        }

        Error(line, type.ToString(), "no precision specified and there is no default precision for this type");
        return GlslPrecision.Medium;
    }

    private static GlslPrecision PrecisionWord(string text) => text switch
    {
        "lowp" => GlslPrecision.Low,
        "mediump" => GlslPrecision.Medium,
        "highp" => GlslPrecision.High,
        _ => GlslPrecision.None,
    };

    private void PrecisionStatement()
    {
        int line = Line;
        Expect("precision");
        GlslPrecision precision = PrecisionWord(Current.Text);
        if (precision == GlslPrecision.None)
        {
            throw SyntaxError("expected a precision qualifier");
        }

        Next();
        string name = Next().Text;
        GlslType? type = TypeByName(name);
        if (type is null || !(type.Equals(GlslType.Float) || type.Equals(GlslType.Int) || type.IsSampler))
        {
            Error(line, name, "a default precision can only be set for float, int and sampler types");
        }
        else
        {
            _precisions[^1][PrecisionKey(type)!.Value] = precision;
        }

        Expect(";");
    }

    private Qualifiers ParseQualifiers()
    {
        var q = new Qualifiers { Line = Line };
        int rank = 0;
        while (Current.Kind == GlslTokenKind.Identifier)
        {
            string text = Current.Text;
            int next;
            bool v3 = _version == 300;
            if (text == "invariant")
            {
                next = 1;
                q.Invariant = true;
            }
            else if (v3 && text is "flat" or "smooth")
            {
                next = 2;
                q.Interpolation = text == "flat" ? GlslInterpolation.Flat : GlslInterpolation.Smooth;
            }
            else if (v3 && text == "layout")
            {
                next = 3;
                if (rank >= next || rank > 0)
                {
                    Error(Line, text, "qualifiers are in the wrong order");
                }

                ParseLayout(q);
                q.Any = true;
                rank = next;
                continue;
            }
            else if (v3 && text == "centroid")
            {
                next = 4;
                q.Centroid = true;
                if (Peek(1).Text is not ("in" or "out"))
                {
                    Error(Line, text, "'centroid' must be followed by 'in' or 'out'");
                }
            }
            else if (text is "const" or "uniform" || (!v3 && text is "attribute" or "varying") || (v3 && text is "in" or "out"))
            {
                next = 5;
                q.Storage = text;
            }
            else if (PrecisionWord(text) != GlslPrecision.None)
            {
                next = 6;
                q.Precision = PrecisionWord(text);
            }
            else
            {
                break;
            }

            if (next <= rank)
            {
                Error(Line, text, "qualifiers are repeated or in the wrong order");
            }

            rank = next;
            q.Any = true;
            Next();
        }

        return q;
    }

    private void ParseLayout(Qualifiers q)
    {
        q.HasLayout = true;
        Expect("layout");
        Expect("(");
        do
        {
            int line = Line;
            GlslToken token = Next();
            switch (token.Text)
            {
                case "location":
                    {
                        Expect("=");
                        if (Current.Kind != GlslTokenKind.Number ||
                            !GlslPreprocessor.TryParseInteger(Current.Text.TrimEnd('u', 'U'), out long value) || value > 1024)
                        {
                            throw SyntaxError("expected a location number");
                        }

                        Next();
                        if (q.Location >= 0)
                        {
                            Error(line, "location", "location is given twice");
                        }

                        q.Location = (int)value;
                        break;
                    }

                case "std140":
                    q.Packing = true;
                    break;
                case "shared" or "packed":
                    Error(line, token.Text, "WebGL only has the std140 layout");
                    q.Packing = true;
                    break;
                case "row_major":
                    q.RowMajor = true;
                    break;
                case "column_major":
                    q.RowMajor = false;
                    break;
                default:
                    Error(line, token.Text, "unknown layout qualifier");
                    break;
            }
        }
        while (Accept(","));

        Expect(")");
    }

    private void ExternalDeclaration()
    {
        if (Accept(";"))
        {
            if (_version == 100)
            {
                Error(Line, ";", "an empty declaration is not allowed here");
            }

            return;
        }

        if (Current.Text == "precision")
        {
            PrecisionStatement();
            return;
        }

        if (Current.Text == "invariant" && Peek(1).Kind == GlslTokenKind.Identifier && (Peek(2).Is(";") || Peek(2).Is(",")))
        {
            InvariantStatement();
            return;
        }

        Qualifiers q = ParseQualifiers();
        if (q.HasLayout && q.Storage == "uniform" && Accept(";"))
        {
            if (q.Location >= 0)
            {
                Error(q.Line, "location", "a uniform block layout has no location");
            }

            _defaultRowMajor = q.RowMajor ?? _defaultRowMajor;
            return;
        }

        if (q.Storage == "uniform" && Current.Kind == GlslTokenKind.Identifier && Current.Text != "struct" && Peek(1).Is("{"))
        {
            UniformBlock(q);
            return;
        }

        int typeLine = Line;
        GlslType type = ParseTypeSpecifier(out bool declaredStruct, out bool unsizedType);
        if (Accept(";"))
        {
            if (!declaredStruct && q.Storage is not null)
            {
                Error(typeLine, type.ToString(), "nothing is declared");
            }

            return;
        }

        if (Current.Kind == GlslTokenKind.Identifier && Peek(1).Is("("))
        {
            if (unsizedType)
            {
                Error(typeLine, "[]", "a return type needs an array size");
            }

            Function(q, type);
            return;
        }

        // The grammar lets the first declarator be empty: "float, a;".
        Accept(",");
        do
        {
            GlobalDeclarator(q, type, unsizedType);
        }
        while (Accept(","));

        Expect(";");
    }

    private void InvariantStatement()
    {
        Expect("invariant");
        do
        {
            int line = Line;
            string name = Current.Text;
            Next();
            object? symbol = Lookup(name) ?? BuiltInVariable(name, line);
            if (symbol is not GlslVariable variable)
            {
                Error(line, name, "undeclared identifier");
                continue;
            }

            MakeInvariant(variable, line);
        }
        while (Accept(","));

        Expect(";");
    }

    private void MakeInvariant(GlslVariable variable, int line)
    {
        bool output = IsVertex
            ? variable.Storage == GlslStorage.Varying || variable.BuiltIn is GlslBuiltInVariable.Position or GlslBuiltInVariable.PointSize
            : variable.Storage == GlslStorage.FragmentOutput ||
              variable.BuiltIn is GlslBuiltInVariable.FragColor or GlslBuiltInVariable.FragData ||
              (_version == 100 && (variable.Storage == GlslStorage.Varying ||
                variable.BuiltIn is GlslBuiltInVariable.FragCoord or GlslBuiltInVariable.PointCoord));
        if (!output)
        {
            Error(line, variable.Name, "cannot be declared invariant");
        }

        variable.IsInvariant = true;
    }

    /// <summary>A type name or a struct declaration, with the array size 3.00 allows after it.</summary>
    private GlslType ParseTypeSpecifier(out bool declaredStruct) => ParseTypeSpecifier(out declaredStruct, out _);

    /// <param name="declaredStruct">The specifier declares a struct.</param>
    /// <param name="unsized">It ends in <c>[]</c>, so that the initializer gives the length.</param>
    private GlslType ParseTypeSpecifier(out bool declaredStruct, out bool unsized)
    {
        unsized = false;
        declaredStruct = false;
        GlslPrecision ignored = PrecisionWord(Current.Text);
        if (ignored != GlslPrecision.None)
        {
            throw SyntaxError("expected a type");
        }

        GlslType type;
        if (Current.Text == "struct")
        {
            type = ParseStruct();
            declaredStruct = true;
        }
        else if (Current.Kind == GlslTokenKind.Identifier && TypeByName(Current.Text) is { } builtIn)
        {
            Next();
            type = builtIn;
        }
        else if (Current.Kind == GlslTokenKind.Identifier && Lookup(Current.Text) is GlslStruct declared)
        {
            Next();
            type = GlslType.Of(declared);
        }
        else
        {
            throw SyntaxError("expected a type");
        }

        if (At("["))
        {
            int line = Line;
            Next();
            if (_version != 300)
            {
                Error(line, "[]", "an array size after the type needs GLSL ES 3.00");
            }

            if (Accept("]"))
            {
                unsized = true;
            }
            else
            {
                type = ArrayOfSize(type, line);
            }
        }

        return type;
    }

    private GlslType ParseStruct()
    {
        Enter();
        int line = Line;
        Expect("struct");
        string name = At("{") ? "" : Identifier();
        Expect("{");
        var fields = new List<GlslField>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        long components = 0;
        int depth = 1;
        while (!Accept("}"))
        {
            int fieldLine = Line;
            GlslPrecision precision = PrecisionWord(Current.Text);
            if (precision != GlslPrecision.None)
            {
                Next();
            }

            if (Current.Text == "struct")
            {
                Error(Line, "struct", "a struct cannot be declared inside a struct");
            }

            GlslType type = ParseTypeSpecifier(out _);
            if (type.Kind == GlslTypeKind.Void)
            {
                Error(fieldLine, "void", "a field cannot be void");
                type = GlslType.Float;
            }

            GlslType? attached = Accept("[") ? ArrayOfSize(type, fieldLine) : null;
            do
            {
                string field = Identifier();
                CheckName(field, fieldLine);
                GlslType fieldType = attached ?? type;
                if (Accept("["))
                {
                    fieldType = ArrayOfSize(fieldType, fieldLine);
                }

                if (!names.Add(field))
                {
                    Error(fieldLine, field, "duplicate field name");
                }

                depth = Math.Max(depth, 1 + StructDepth(fieldType));
                components += fieldType.ComponentCount;
                if (components > MaxTypeComponents || fields.Count >= 1024)
                {
                    throw _log.Fatal(fieldLine, field, "struct is too large");
                }

                fields.Add(new GlslField(field, fieldType, PrecisionOf(fieldType, precision, fieldLine)));
            }
            while (Accept(","));

            Expect(";");
        }

        if (fields.Count == 0)
        {
            Error(line, name, "a struct needs at least one field");
            fields.Add(new GlslField("", GlslType.Float, GlslPrecision.High));
        }

        if (depth > MaxStructNesting)
        {
            throw _log.Fatal(line, name, "structs are nested more than four levels deep");
        }

        var declaration = new GlslStruct(name, fields);
        if (name.Length > 0)
        {
            Declare(name, declaration, line);
        }

        Leave();
        return GlslType.Of(declaration);
    }

    private static int StructDepth(GlslType type)
    {
        GlslType t = type.IsArray ? type.Element! : type;
        if (!t.IsStruct)
        {
            return 0;
        }

        int depth = 0;
        foreach (GlslField field in t.Struct!.Fields)
        {
            depth = Math.Max(depth, StructDepth(field.Type));
        }

        return depth + 1;
    }

    /// <summary>Reads <c>size]</c> after the opening bracket.</summary>
    private GlslType ArrayOfSize(GlslType element, int line)
    {
        if (At("]"))
        {
            throw SyntaxError("expected an array size");
        }

        int size = ArraySize();
        Expect("]");
        return MakeArray(element, size, line);
    }

    private GlslType MakeArray(GlslType element, int size, int line)
    {
        if (element.IsArray)
        {
            Error(line, "[]", "arrays of arrays are not supported");
            return element;
        }

        if (element.Kind == GlslTypeKind.Void)
        {
            Error(line, "void", "an array cannot be void");
            element = GlslType.Float;
        }

        if ((long)size * Math.Max(element.ComponentCount, 1) > MaxTypeComponents)
        {
            throw _log.Fatal(line, "[]", "array is too large");
        }

        return GlslType.ArrayOf(element, size);
    }

    private int ArraySize()
    {
        int line = Line;
        GlslExpr size = Conditional();
        if (size.Type.IsError)
        {
            return 1;
        }

        if (size is not GlslConstantExpr constant || !(size.Type.Equals(GlslType.Int) || size.Type.Equals(GlslType.UInt)))
        {
            Error(line, "[]", "array size must be a constant integer expression");
            return 1;
        }

        uint value = constant.Bits[0];
        if (value == 0 || value > int.MaxValue)
        {
            Error(line, "[]", "array size must be greater than zero");
            return 1;
        }

        return (int)value;
    }

    private void GlobalDeclarator(Qualifiers q, GlslType type, bool unsized)
    {
        int line = Line;
        string name = Identifier();
        GlslStorage storage = q.Storage switch
        {
            "const" => GlslStorage.Const,
            "uniform" => GlslStorage.Uniform,
            "attribute" => GlslStorage.Attribute,
            "varying" => GlslStorage.Varying,
            "in" => IsVertex ? GlslStorage.Attribute : GlslStorage.Varying,
            "out" => IsVertex ? GlslStorage.Varying : GlslStorage.FragmentOutput,
            _ => GlslStorage.Global,
        };

        if (Accept("["))
        {
            if (_version == 300 && Accept("]"))
            {
                unsized = true;
            }
            else
            {
                type = ArrayOfSize(type, line);
            }
        }

        GlslExpr? initializer = null;
        if (Accept("="))
        {
            initializer = Assignment();
            if (unsized && initializer.Type.IsArray)
            {
                type = initializer.Type;
                unsized = false;
            }
        }

        if (unsized)
        {
            Error(line, name, "an array without a size needs an array initializer");
            type = MakeArray(type, 1, line);
        }

        if (type.Kind == GlslTypeKind.Void)
        {
            Error(line, name, "a variable cannot be void");
            type = GlslType.Float;
        }

        CheckStorageSize(type, line, name);
        var variable = new GlslVariable(name, type, storage, line)
        {
            Precision = PrecisionOf(type, q.Precision, line),
            Interpolation = q.Interpolation ?? GlslInterpolation.Smooth,
            IsCentroid = q.Centroid,
            Location = q.Location,
            IsReadOnly = storage == GlslStorage.Const,
        };
        CheckGlobalType(q, variable, line);
        if (initializer is not null)
        {
            CheckInitializer(variable, ref initializer, line);
            if (storage is not (GlslStorage.Global or GlslStorage.Const))
            {
                Error(line, name, "this variable cannot have an initializer");
            }
            else if (storage == GlslStorage.Global && initializer is not GlslConstantExpr)
            {
                if (_version == 300 || !IsUniformExpression(initializer))
                {
                    Error(line, name, "a global initializer must be a constant expression");
                }
                else
                {
                    _log.Warning(line, name, "a global initializer should be a constant expression");
                }
            }
        }
        else if (storage == GlslStorage.Const)
        {
            Error(line, name, "a const variable needs an initializer");
            variable.ConstantValue = Zeros(type);
        }

        Declare(name, variable, line);
        if (q.Invariant)
        {
            MakeInvariant(variable, line);
        }

        _globals.Add(new GlslGlobal(variable, initializer));
    }

    private void CheckInitializer(GlslVariable variable, ref GlslExpr initializer, int line)
    {
        GlslType type = variable.Type;
        if (_version == 100 && type.ContainsArray)
        {
            Error(line, variable.Name, "arrays cannot be initialized in GLSL ES 1.00");
        }

        if (!initializer.Type.IsError && !initializer.Type.Equals(type))
        {
            Error(line, "=", "cannot convert from '" + initializer.Type + "' to '" + type + "'");
            initializer = ErrorExpr(line);
        }

        if (variable.Storage == GlslStorage.Const)
        {
            if (initializer is GlslConstantExpr constant && constant.Type.Equals(type))
            {
                variable.ConstantValue = constant.Bits;
            }
            else
            {
                if (!initializer.Type.IsError)
                {
                    Error(line, variable.Name, "a const initializer must be a constant expression");
                }

                variable.ConstantValue = Zeros(type);
            }
        }
    }

    private static uint[] Zeros(GlslType type) => new uint[Math.Min(type.ComponentCount, MaxTypeComponents)];

    private void CheckGlobalType(Qualifiers q, GlslVariable variable, int line)
    {
        GlslType type = variable.Type;
        GlslType element = type.IsArray ? type.Element! : type;
        string name = variable.Name;
        if (q.HasLayout)
        {
            bool allowed = q.Location >= 0 && !q.Packing && q.RowMajor is null &&
                (IsVertex ? q.Storage == "in" : q.Storage == "out");
            if (!allowed)
            {
                Error(line, "layout", "only vertex inputs and fragment outputs take a location, and no other layout qualifier");
            }
        }

        if (q.Interpolation is not null && variable.Storage != GlslStorage.Varying)
        {
            Error(line, name, "interpolation qualifiers only apply to values passed between the stages");
        }

        if (element.ContainsSampler && variable.Storage != GlslStorage.Uniform)
        {
            Error(line, name, "samplers must be uniforms or function parameters");
        }

        switch (variable.Storage)
        {
            case GlslStorage.Attribute:
                if (!IsVertex)
                {
                    Error(line, name, "only a vertex shader has attributes");
                }

                if (type.IsArray || element.IsStruct || element.Basic == GlslBasicType.Bool ||
                    (_version == 100 && element.Basic != GlslBasicType.Float))
                {
                    Error(line, name, "a vertex input cannot be of this type");
                }
                else if (type.IsNumeric && variable.Location >= 0 &&
                    variable.Location + type.Columns > _options.Limits.MaxVertexAttribs)
                {
                    Error(line, name, "attribute location is out of range");
                }

                break;
            case GlslStorage.Varying:
                if (element.Basic == GlslBasicType.Bool)
                {
                    Error(line, name, "a bool cannot pass between the stages");
                }
                else if (element.IsStruct)
                {
                    bool bad = _version == 100;
                    foreach (GlslField field in element.Struct!.Fields)
                    {
                        bad |= field.Type.IsArray || field.Type.IsStruct || field.Type.Basic == GlslBasicType.Bool;
                        if (field.Type.Basic is GlslBasicType.Int or GlslBasicType.UInt &&
                            variable.Interpolation != GlslInterpolation.Flat)
                        {
                            Error(line, name, "integers passed between the stages must be 'flat'");
                        }
                    }

                    if (bad)
                    {
                        Error(line, name, "this struct cannot pass between the stages");
                    }
                }
                else if (element.Basic is GlslBasicType.Int or GlslBasicType.UInt)
                {
                    if (_version == 100)
                    {
                        Error(line, name, "a varying must be a float, vector or matrix");
                    }
                    else if (variable.Interpolation != GlslInterpolation.Flat)
                    {
                        Error(line, name, "integers passed between the stages must be 'flat'");
                    }
                }

                break;
            case GlslStorage.FragmentOutput:
                if (element.IsMatrix || element.IsStruct || element.Basic == GlslBasicType.Bool)
                {
                    Error(line, name, "a fragment output cannot be a matrix, struct or bool");
                }

                break;
        }
    }

    private void UniformBlock(Qualifiers q)
    {
        int line = Line;
        if (_version != 300)
        {
            throw SyntaxError("uniform blocks need GLSL ES 3.00");
        }

        if (q.Location >= 0)
        {
            Error(line, "location", "a uniform block has no location");
        }

        if (q.Invariant || q.Interpolation is not null || q.Centroid)
        {
            Error(line, "uniform", "this qualifier cannot apply to a uniform block");
        }

        string blockName = Identifier();
        CheckName(blockName, line);
        if (!_blockNames.Add(blockName) || Lookup(blockName) is not null)
        {
            Error(line, blockName, "redefinition");
        }

        Expect("{");
        bool rowMajor = q.RowMajor ?? _defaultRowMajor;
        var members = new List<GlslBlockMember>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        long components = 0;
        while (!Accept("}"))
        {
            int memberLine = Line;
            Qualifiers m = ParseQualifiers();
            if (m.Invariant || m.Interpolation is not null || m.Centroid || m.Location >= 0 || m.Packing ||
                m.Storage is not (null or "uniform"))
            {
                Error(memberLine, "uniform", "this qualifier cannot apply to a block member");
            }

            if (Current.Text == "struct")
            {
                Error(Line, "struct", "a struct cannot be declared inside a uniform block");
            }

            GlslType type = ParseTypeSpecifier(out _);
            if (type.Kind == GlslTypeKind.Void || type.ContainsSampler)
            {
                Error(memberLine, type.ToString(), "not allowed in a uniform block");
                type = GlslType.Float;
            }

            GlslType? attached = Accept("[") ? ArrayOfSize(type, memberLine) : null;
            do
            {
                string name = Identifier();
                CheckName(name, memberLine);
                GlslType memberType = attached ?? type;
                if (Accept("["))
                {
                    memberType = ArrayOfSize(memberType, memberLine);
                }

                if (!names.Add(name))
                {
                    Error(memberLine, name, "duplicate member name");
                }

                components += memberType.ComponentCount;
                if (components > MaxTypeComponents || members.Count >= 4096)
                {
                    throw _log.Fatal(memberLine, name, "uniform block is too large");
                }

                members.Add(new GlslBlockMember(name, memberType, PrecisionOf(memberType, m.Precision, memberLine), m.RowMajor ?? rowMajor));
            }
            while (Accept(","));

            Expect(";");
        }

        if (members.Count == 0)
        {
            Error(line, blockName, "a uniform block needs at least one member");
            members.Add(new GlslBlockMember("", GlslType.Float, GlslPrecision.High, false));
        }

        string instance = "";
        int arraySize = 0;
        if (Current.Kind == GlslTokenKind.Identifier)
        {
            instance = Identifier();
            if (Accept("["))
            {
                arraySize = ArraySize();
                Expect("]");
                if (arraySize > 64)
                {
                    throw _log.Fatal(line, instance, "too many uniform blocks");
                }
            }
        }

        Expect(";");
        var block = new GlslBlock(blockName, instance, members, arraySize, line);
        CheckStorageSize(GlslType.ArrayOf(GlslType.Float, (int)components), line, blockName);
        if (_blocks.Count >= 128)
        {
            throw _log.Fatal(line, blockName, "too many uniform blocks");
        }

        _blocks.Add(block);
        if (instance.Length > 0)
        {
            Declare(instance, new BlockSymbol(block), line);
        }
        else
        {
            for (int i = 0; i < members.Count; i++)
            {
                if (members[i].Name.Length > 0)
                {
                    Declare(members[i].Name, new BlockMemberSymbol(block, i), line);
                }
            }
        }
    }

    private void Function(Qualifiers q, GlslType returnType)
    {
        int line = Line;
        if (q.Storage is not null || q.Interpolation is not null || q.HasLayout || q.Centroid)
        {
            Error(line, q.Storage ?? "layout", "a function result cannot have this qualifier");
        }

        string name = Identifier();
        CheckName(name, line);
        if (returnType.ContainsSampler || (_version == 100 && returnType.ContainsArray))
        {
            Error(line, name, "this type cannot be returned from a function");
        }

        Expect("(");
        PushScope();
        var parameters = new List<GlslVariable>();
        var unnamed = new HashSet<GlslVariable>();
        if (Current.Text == "void" && Peek(1).Is(")"))
        {
            Next();
        }

        while (!Accept(")"))
        {
            if (parameters.Count > 0)
            {
                Expect(",");
            }

            if (parameters.Count >= 64)
            {
                throw SyntaxError("too many parameters");
            }

            int parameterLine = Line;
            bool isConst = Accept("const");
            GlslStorage storage = Accept("in") ? GlslStorage.ParameterIn
                : Accept("out") ? GlslStorage.ParameterOut
                : Accept("inout") ? GlslStorage.ParameterInOut
                : GlslStorage.ParameterIn;
            GlslPrecision precision = PrecisionWord(Current.Text);
            if (precision != GlslPrecision.None)
            {
                Next();
            }

            GlslType type = ParseTypeSpecifier(out bool declaredStruct);
            if (declaredStruct)
            {
                Error(parameterLine, "struct", "a struct cannot be declared in a parameter list");
            }

            if (Accept("["))
            {
                type = ArrayOfSize(type, parameterLine);
            }

            string parameterName = Current.Kind == GlslTokenKind.Identifier ? Identifier() : "";
            if (Accept("["))
            {
                type = ArrayOfSize(type, parameterLine);
            }

            if (type.Kind == GlslTypeKind.Void)
            {
                Error(parameterLine, "void", "a parameter cannot be void");
                type = GlslType.Float;
            }

            if (storage != GlslStorage.ParameterIn && (isConst || type.ContainsSampler))
            {
                Error(parameterLine, parameterName, "this parameter can only be 'in'");
            }

            CheckStorageSize(type, parameterLine, parameterName);
            var parameter = new GlslVariable(parameterName, type, storage, parameterLine)
            {
                Precision = PrecisionOf(type, precision, parameterLine),
                IsReadOnly = isConst,
            };
            parameters.Add(parameter);
            if (parameterName.Length > 0)
            {
                Declare(parameterName, parameter, parameterLine);
            }
        }

        var function = DeclareFunction(name, returnType, parameters, line);
        function.ReturnPrecision = PrecisionOf(returnType, q.Precision, line);
        if (Accept(";"))
        {
            PopScope();
            return;
        }

        if (!At("{"))
        {
            throw SyntaxError("expected a function body or ';'");
        }

        if (function.Body is not null)
        {
            Error(line, name, "function already has a body");
        }

        function.Parameters = parameters;
        function.Line = line;
        function.Body = FunctionBody(function);
        PopScope();
    }

    private GlslFunction DeclareFunction(string name, GlslType returnType, List<GlslVariable> parameters, int line)
    {
        // The parameters have a scope of their own; the function goes into the one around it.
        Dictionary<string, object> globals = _scopes[0];
        if (name == "main" && (parameters.Count != 0 || returnType.Kind != GlslTypeKind.Void))
        {
            Error(line, name, "main must be 'void main()'");
        }

        if (_version == 300 && IsBuiltInFunctionName(name))
        {
            Error(line, name, "a built-in function cannot be redeclared or overloaded");
        }

        if (globals.TryGetValue(name, out object? existing) && !ReferenceEquals(existing, _functions.GetValueOrDefault(name)))
        {
            Error(line, name, "redefinition");
        }

        if (!_functions.TryGetValue(name, out List<GlslFunction>? overloads))
        {
            overloads = [];
            _functions.Add(name, overloads);
            globals.TryAdd(name, overloads);
        }

        foreach (GlslFunction other in overloads)
        {
            if (other.Parameters.Count != parameters.Count)
            {
                continue;
            }

            bool same = true;
            bool qualifiers = true;
            for (int i = 0; i < parameters.Count && same; i++)
            {
                same = other.Parameters[i].Type.Equals(parameters[i].Type);
                qualifiers &= other.Parameters[i].Storage == parameters[i].Storage &&
                    other.Parameters[i].IsReadOnly == parameters[i].IsReadOnly;
            }

            if (same)
            {
                if (!other.ReturnType.Equals(returnType) || !qualifiers)
                {
                    Error(line, name, "function is declared again with another return type or parameter qualifiers");
                }

                return other;
            }
        }

        if (overloads.Count >= 256 || _allFunctions.Count >= 4096)
        {
            throw _log.Fatal(line, name, "too many functions");
        }

        var function = new GlslFunction(name, returnType, parameters, line);
        overloads.Add(function);
        _allFunctions.Add(function);
        return function;
    }
}
