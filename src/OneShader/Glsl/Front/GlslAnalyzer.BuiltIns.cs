using System;
using System.Collections.Generic;

namespace OneShader.Glsl;

internal sealed partial class GlslAnalyzer
{
    private static readonly Dictionary<string, GlslBuiltInFunction> FunctionNames = MakeFunctionNames();

    private static readonly HashSet<string> TextureNames = new(StringComparer.Ordinal)
    {
        "texture2D", "texture2DProj", "texture2DLod", "texture2DProjLod", "textureCube", "textureCubeLod",
        "texture2DLodEXT", "texture2DProjLodEXT", "textureCubeLodEXT", "texture2DGradEXT", "texture2DProjGradEXT",
        "textureCubeGradEXT",
        "texture", "textureProj", "textureLod", "textureOffset", "texelFetch", "texelFetchOffset", "textureProjOffset",
        "textureLodOffset", "textureProjLod", "textureProjLodOffset", "textureGrad", "textureGradOffset",
        "textureProjGrad", "textureProjGradOffset", "textureSize",
    };

    private readonly Dictionary<string, object> _builtInVariables = new(StringComparer.Ordinal);

    private static Dictionary<string, GlslBuiltInFunction> MakeFunctionNames()
    {
        var names = new Dictionary<string, GlslBuiltInFunction>(StringComparer.Ordinal);
        foreach (GlslBuiltInFunction function in Enum.GetValues<GlslBuiltInFunction>())
        {
            string name = function.ToString();
            name = function switch
            {
                GlslBuiltInFunction.InverseSqrt => "inversesqrt",
                GlslBuiltInFunction.FaceForward => "faceforward",
                GlslBuiltInFunction.SmoothStep => "smoothstep",
                GlslBuiltInFunction.IsNan => "isnan",
                GlslBuiltInFunction.IsInf => "isinf",
                GlslBuiltInFunction.Dfdx => "dFdx",
                GlslBuiltInFunction.Dfdy => "dFdy",
                _ => char.ToLowerInvariant(name[0]) + name[1..],
            };
            names.Add(name, function);
        }

        return names;
    }

    private static bool IsBuiltInFunctionName(string name) => FunctionNames.ContainsKey(name) || TextureNames.Contains(name);

    /// <summary>The <c>gl_</c> variable or constant of this name in this stage and version, or null.</summary>
    private object? BuiltInVariable(string name, int line)
    {
        if (!name.StartsWith("gl_", StringComparison.Ordinal))
        {
            return null;
        }

        if (_builtInVariables.TryGetValue(name, out object? known))
        {
            return known;
        }

        GlslLimits limits = _options.Limits;
        bool drawBuffers = _input.Extensions.ContainsKey("GL_EXT_draw_buffers");
        int? constant = name switch
        {
            "gl_MaxVertexAttribs" => limits.MaxVertexAttribs,
            "gl_MaxVertexUniformVectors" => limits.MaxVertexUniformVectors,
            "gl_MaxVaryingVectors" => limits.MaxVaryingVectors,
            "gl_MaxVertexTextureImageUnits" => limits.MaxVertexTextureImageUnits,
            "gl_MaxCombinedTextureImageUnits" => limits.MaxCombinedTextureImageUnits,
            "gl_MaxTextureImageUnits" => limits.MaxTextureImageUnits,
            "gl_MaxFragmentUniformVectors" => limits.MaxFragmentUniformVectors,
            "gl_MaxDrawBuffers" => _version == 300 || drawBuffers ? limits.MaxDrawBuffers : 1,
            "gl_MaxVertexOutputVectors" when _version == 300 => limits.MaxVertexOutputVectors,
            "gl_MaxFragmentInputVectors" when _version == 300 => limits.MaxFragmentInputVectors,
            "gl_MinProgramTexelOffset" when _version == 300 => limits.MinProgramTexelOffset,
            "gl_MaxProgramTexelOffset" when _version == 300 => limits.MaxProgramTexelOffset,
            _ => null,
        };
        if (constant is { } value)
        {
            return new GlslConstantExpr(GlslType.Int, [unchecked((uint)value)], line);
        }

        GlslType vec4 = GlslType.Vector(GlslBasicType.Float, 4);
        (GlslBuiltInVariable kind, GlslType type, GlslPrecision precision) = (name, IsVertex) switch
        {
            ("gl_Position", true) => (GlslBuiltInVariable.Position, vec4, GlslPrecision.High),
            ("gl_PointSize", true) => (GlslBuiltInVariable.PointSize, GlslType.Float, GlslPrecision.Medium),
            ("gl_VertexID", true) when _version == 300 => (GlslBuiltInVariable.VertexId, GlslType.Int, GlslPrecision.High),
            ("gl_InstanceID", true) when _version == 300 => (GlslBuiltInVariable.InstanceId, GlslType.Int, GlslPrecision.High),
            ("gl_FragCoord", false) => (GlslBuiltInVariable.FragCoord, vec4, GlslPrecision.Medium),
            ("gl_FrontFacing", false) => (GlslBuiltInVariable.FrontFacing, GlslType.Bool, GlslPrecision.None),
            ("gl_PointCoord", false) => (GlslBuiltInVariable.PointCoord, GlslType.Vector(GlslBasicType.Float, 2), GlslPrecision.Medium),
            ("gl_FragColor", false) when _version == 100 => (GlslBuiltInVariable.FragColor, vec4, GlslPrecision.Medium),
            ("gl_FragData", false) when _version == 100 => (GlslBuiltInVariable.FragData,
                GlslType.ArrayOf(vec4, drawBuffers ? limits.MaxDrawBuffers : 1), GlslPrecision.Medium),
            ("gl_FragDepthEXT", false) when _input.Extensions.ContainsKey("GL_EXT_frag_depth") =>
                (GlslBuiltInVariable.FragDepth, GlslType.Float, GlslPrecision.High),
            ("gl_FragDepth", false) when _version == 300 => (GlslBuiltInVariable.FragDepth, GlslType.Float, GlslPrecision.High),
            ("gl_DepthRange", _) => (GlslBuiltInVariable.DepthRange, DepthRangeType(), GlslPrecision.None),
            _ => (GlslBuiltInVariable.None, GlslType.Error, GlslPrecision.None),
        };
        if (kind == GlslBuiltInVariable.None)
        {
            return null;
        }

        var variable = new GlslVariable(name, type, GlslStorage.BuiltIn, line) { BuiltIn = kind, Precision = precision };
        _builtInVariables.Add(name, variable);
        _builtIns.Add(variable);
        return variable;
    }

    private static GlslType DepthRangeType() => GlslType.Of(new GlslStruct(
        "gl_DepthRangeParameters",
        [
            new GlslField("near", GlslType.Float, GlslPrecision.High),
            new GlslField("far", GlslType.Float, GlslPrecision.High),
            new GlslField("diff", GlslType.Float, GlslPrecision.High),
        ]));

    /// <summary>A call of a built-in function, or null when no built-in takes these arguments.</summary>
    private GlslExpr? BuiltInCall(string name, List<GlslExpr> arguments, int line)
    {
        if (TextureNames.Contains(name))
        {
            return TextureCall(name, arguments, line);
        }

        if (!FunctionNames.TryGetValue(name, out GlslBuiltInFunction function) || arguments.Count is < 1 or > 3)
        {
            return null;
        }

        GlslType? result = ResultType(function, arguments);
        if (result is null)
        {
            return null;
        }

        if (function == GlslBuiltInFunction.Modf)
        {
            CheckWritable(arguments[1], name, line);
        }
        else
        {
            var constants = new List<GlslConstantExpr>(arguments.Count);
            foreach (GlslExpr argument in arguments)
            {
                if (argument is GlslConstantExpr constant)
                {
                    constants.Add(constant);
                }
            }

            if (constants.Count == arguments.Count && GlslFolder.BuiltIn(function, constants, result) is { } bits)
            {
                return new GlslConstantExpr(result, bits, line);
            }
        }

        return Node(new GlslBuiltInCallExpr(result, function, arguments, line), arguments);
    }

    /// <summary>The result type of a built-in function for these argument types, or null.</summary>
    private GlslType? ResultType(GlslBuiltInFunction function, List<GlslExpr> arguments)
    {
        bool v3 = _version == 300;
        int n = arguments.Count;
        GlslType a = arguments[0].Type;
        GlslType? b = n > 1 ? arguments[1].Type : null;
        GlslType? c = n > 2 ? arguments[2].Type : null;
        static bool Gen(GlslType t, GlslBasicType basic) => (t.IsScalar || t.IsVector) && t.Basic == basic;
        bool floats = Gen(a, GlslBasicType.Float);
        bool signed = v3 && Gen(a, GlslBasicType.Int);
        bool unsigned = v3 && Gen(a, GlslBasicType.UInt);
        bool derivatives = !IsVertex && (v3 || _input.Extensions.ContainsKey("GL_OES_standard_derivatives"));

        switch (function)
        {
            case GlslBuiltInFunction.Sinh or GlslBuiltInFunction.Cosh or GlslBuiltInFunction.Tanh or
                GlslBuiltInFunction.Asinh or GlslBuiltInFunction.Acosh or GlslBuiltInFunction.Atanh or
                GlslBuiltInFunction.Trunc or GlslBuiltInFunction.Round or GlslBuiltInFunction.RoundEven when !v3:
                return null;
            case GlslBuiltInFunction.Radians or GlslBuiltInFunction.Degrees or GlslBuiltInFunction.Sin or
                GlslBuiltInFunction.Cos or GlslBuiltInFunction.Tan or GlslBuiltInFunction.Asin or
                GlslBuiltInFunction.Acos or GlslBuiltInFunction.Sinh or GlslBuiltInFunction.Cosh or
                GlslBuiltInFunction.Tanh or GlslBuiltInFunction.Asinh or GlslBuiltInFunction.Acosh or
                GlslBuiltInFunction.Atanh or GlslBuiltInFunction.Exp or GlslBuiltInFunction.Log or
                GlslBuiltInFunction.Exp2 or GlslBuiltInFunction.Log2 or GlslBuiltInFunction.Sqrt or
                GlslBuiltInFunction.InverseSqrt or GlslBuiltInFunction.Floor or GlslBuiltInFunction.Trunc or
                GlslBuiltInFunction.Round or GlslBuiltInFunction.RoundEven or GlslBuiltInFunction.Ceil or
                GlslBuiltInFunction.Fract or GlslBuiltInFunction.Normalize:
                return n == 1 && floats ? a : null;
            case GlslBuiltInFunction.Dfdx or GlslBuiltInFunction.Dfdy or GlslBuiltInFunction.Fwidth:
                return n == 1 && floats && derivatives ? a : null;
            case GlslBuiltInFunction.Modf:
                return v3 && n == 2 && floats && a.Equals(b) ? a : null;
            case GlslBuiltInFunction.Atan:
                return floats && (n == 1 || (n == 2 && a.Equals(b))) ? a : null;
            case GlslBuiltInFunction.Pow or GlslBuiltInFunction.Reflect:
                return n == 2 && floats && a.Equals(b) ? a : null;
            case GlslBuiltInFunction.Abs or GlslBuiltInFunction.Sign:
                return n == 1 && (floats || signed) ? a : null;
            case GlslBuiltInFunction.Mod:
                return n == 2 && floats && (b!.Equals(a) || b.Equals(GlslType.Float)) ? a : null;
            case GlslBuiltInFunction.Min or GlslBuiltInFunction.Max:
                return n == 2 && (floats || signed || unsigned) && (b!.Equals(a) || b.Equals(GlslType.Scalar(a.Basic))) ? a : null;
            case GlslBuiltInFunction.Clamp:
                return n == 3 && (floats || signed || unsigned) && b!.Equals(c) &&
                    (b.Equals(a) || b.Equals(GlslType.Scalar(a.Basic))) ? a : null;
            case GlslBuiltInFunction.Mix:
                if (n != 3 || !floats || !a.Equals(b))
                {
                    return null;
                }

                return c!.Equals(a) || c.Equals(GlslType.Float) || (v3 && c.Equals(GlslType.Vector(GlslBasicType.Bool, a.Rows)))
                    ? a
                    : null;
            case GlslBuiltInFunction.Step:
                return n == 2 && Gen(b!, GlslBasicType.Float) && (a.Equals(b) || a.Equals(GlslType.Float)) ? b : null;
            case GlslBuiltInFunction.SmoothStep:
                return n == 3 && a.Equals(b) && Gen(c!, GlslBasicType.Float) && (a.Equals(c) || a.Equals(GlslType.Float))
                    ? c
                    : null;
            case GlslBuiltInFunction.IsNan or GlslBuiltInFunction.IsInf:
                return v3 && n == 1 && floats ? GlslType.Vector(GlslBasicType.Bool, a.Rows) : null;
            case GlslBuiltInFunction.FloatBitsToInt:
                return v3 && n == 1 && floats ? GlslType.Vector(GlslBasicType.Int, a.Rows) : null;
            case GlslBuiltInFunction.FloatBitsToUint:
                return v3 && n == 1 && floats ? GlslType.Vector(GlslBasicType.UInt, a.Rows) : null;
            case GlslBuiltInFunction.IntBitsToFloat:
                return n == 1 && signed ? GlslType.Vector(GlslBasicType.Float, a.Rows) : null;
            case GlslBuiltInFunction.UintBitsToFloat:
                return n == 1 && unsigned ? GlslType.Vector(GlslBasicType.Float, a.Rows) : null;
            case GlslBuiltInFunction.PackSnorm2x16 or GlslBuiltInFunction.PackUnorm2x16 or GlslBuiltInFunction.PackHalf2x16:
                return v3 && n == 1 && a.Equals(GlslType.Vector(GlslBasicType.Float, 2)) ? GlslType.UInt : null;
            case GlslBuiltInFunction.UnpackSnorm2x16 or GlslBuiltInFunction.UnpackUnorm2x16 or GlslBuiltInFunction.UnpackHalf2x16:
                return v3 && n == 1 && a.Equals(GlslType.UInt) ? GlslType.Vector(GlslBasicType.Float, 2) : null;
            case GlslBuiltInFunction.Length:
                return n == 1 && floats ? GlslType.Float : null;
            case GlslBuiltInFunction.Distance or GlslBuiltInFunction.Dot:
                return n == 2 && floats && a.Equals(b) ? GlslType.Float : null;
            case GlslBuiltInFunction.Cross:
                return n == 2 && a.Equals(GlslType.Vector(GlslBasicType.Float, 3)) && a.Equals(b) ? a : null;
            case GlslBuiltInFunction.FaceForward:
                return n == 3 && floats && a.Equals(b) && a.Equals(c) ? a : null;
            case GlslBuiltInFunction.Refract:
                return n == 3 && floats && a.Equals(b) && c!.Equals(GlslType.Float) ? a : null;
            case GlslBuiltInFunction.MatrixCompMult:
                return n == 2 && a.IsMatrix && a.Equals(b) ? a : null;
            case GlslBuiltInFunction.OuterProduct:
                return v3 && n == 2 && a.IsVector && b!.IsVector && a.Basic == GlslBasicType.Float &&
                    b.Basic == GlslBasicType.Float ? GlslType.Matrix(b.Rows, a.Rows) : null;
            case GlslBuiltInFunction.Transpose:
                return v3 && n == 1 && a.IsMatrix ? GlslType.Matrix(a.Rows, a.Columns) : null;
            case GlslBuiltInFunction.Determinant:
                return v3 && n == 1 && a.IsMatrix && a.Rows == a.Columns ? GlslType.Float : null;
            case GlslBuiltInFunction.Inverse:
                return v3 && n == 1 && a.IsMatrix && a.Rows == a.Columns ? a : null;
            case GlslBuiltInFunction.LessThan or GlslBuiltInFunction.LessThanEqual or
                GlslBuiltInFunction.GreaterThan or GlslBuiltInFunction.GreaterThanEqual:
                return n == 2 && a.IsVector && a.Equals(b) && (floats || a.Basic == GlslBasicType.Int || unsigned)
                    ? GlslType.Vector(GlslBasicType.Bool, a.Rows)
                    : null;
            case GlslBuiltInFunction.Equal or GlslBuiltInFunction.NotEqual:
                return n == 2 && a.IsVector && a.Equals(b) ? GlslType.Vector(GlslBasicType.Bool, a.Rows) : null;
            case GlslBuiltInFunction.Any or GlslBuiltInFunction.All:
                return n == 1 && a.IsVector && a.Basic == GlslBasicType.Bool ? GlslType.Bool : null;
            case GlslBuiltInFunction.Not:
                return n == 1 && a.IsVector && a.Basic == GlslBasicType.Bool ? a : null;
            default:
                return null;
        }
    }

    private GlslExpr? TextureCall(string name, List<GlslExpr> arguments, int line)
    {
        if (arguments.Count < 2 || !arguments[0].Type.IsSampler)
        {
            return null;
        }

        GlslType sampler = arguments[0].Type;
        GlslSamplerDimension dimension = sampler.Dimension;
        bool shadow = sampler.IsShadow;
        bool proj = name.Contains("Proj", StringComparison.Ordinal);
        bool lod = name.Contains("Lod", StringComparison.Ordinal);
        bool grad = name.Contains("Grad", StringComparison.Ordinal);
        bool offset = name.Contains("Offset", StringComparison.Ordinal);
        bool fetch = name.StartsWith("texelFetch", StringComparison.Ordinal);
        bool size = name == "textureSize";
        bool legacy = name.StartsWith("texture2D", StringComparison.Ordinal) || name.StartsWith("textureCube", StringComparison.Ordinal);

        if (legacy != (_version == 100))
        {
            return null;
        }

        if (legacy)
        {
            bool cube = name.StartsWith("textureCube", StringComparison.Ordinal);
            if (dimension != (cube ? GlslSamplerDimension.Cube : GlslSamplerDimension.Texture2D))
            {
                return null;
            }

            if (name.EndsWith("EXT", StringComparison.Ordinal))
            {
                if (IsVertex || !_input.Extensions.ContainsKey("GL_EXT_shader_texture_lod"))
                {
                    return null;
                }
            }
            else if (lod && !IsVertex)
            {
                return null;
            }
        }

        // Which samplers each 3.00 function takes (GLSL ES 3.00, 8.8).
        bool array = dimension == GlslSamplerDimension.Texture2DArray;
        bool isCube = dimension == GlslSamplerDimension.Cube;
        bool volume = dimension == GlslSamplerDimension.Texture3D;
        if ((proj && (isCube || array)) || (fetch && (isCube || shadow)) || (offset && isCube) ||
            (lod && shadow && (isCube || array)))
        {
            return null;
        }

        int plane = dimension == GlslSamplerDimension.Texture2D ? 2 : 3;
        GlslType result = shadow ? GlslType.Float : GlslType.Vector(sampler.Basic, 4);
        int count = arguments.Count;
        int next = 2;
        bool Vector(int at, int components) =>
            at < count && arguments[at].Type.Equals(GlslType.Vector(GlslBasicType.Float, components));
        bool Integers(int at, int components) =>
            at < count && arguments[at].Type.Equals(GlslType.Vector(GlslBasicType.Int, components));

        if (size)
        {
            if (count != 2 || !arguments[1].Type.Equals(GlslType.Int))
            {
                return null;
            }

            GlslType sizeType = GlslType.Vector(GlslBasicType.Int, volume || array ? 3 : 2);
            return Node(new GlslTextureExpr(sizeType, GlslTextureOp.Size, arguments[0], line) { Lod = arguments[1] }, arguments);
        }

        if (fetch)
        {
            if (!Integers(1, plane) || count != (offset ? 4 : 3) || !arguments[2].Type.Equals(GlslType.Int))
            {
                return null;
            }

            if (offset && (!Integers(3, volume ? 3 : 2) || !CheckOffset(arguments[3], line)))
            {
                return null;
            }

            return Node(new GlslTextureExpr(result, GlslTextureOp.Fetch, arguments[0], line)
            {
                Coordinate = arguments[1],
                Lod = arguments[2],
                Offset = offset ? arguments[3] : null,
            }, arguments);
        }

        // The coordinate.
        bool coordinate;
        if (proj)
        {
            coordinate = shadow ? Vector(1, 4) : volume ? Vector(1, 4) : Vector(1, 3) || Vector(1, 4);
        }
        else if (shadow)
        {
            coordinate = Vector(1, dimension == GlslSamplerDimension.Texture2D ? 3 : 4);
        }
        else
        {
            coordinate = Vector(1, plane);
        }

        if (!coordinate)
        {
            return null;
        }

        GlslExpr? level = null;
        GlslExpr? dx = null;
        GlslExpr? dy = null;
        GlslExpr? delta = null;
        GlslExpr? bias = null;
        if (lod)
        {
            if (next >= count || !arguments[next].Type.Equals(GlslType.Float))
            {
                return null;
            }

            level = arguments[next++];
        }

        if (grad)
        {
            // Derivatives follow the coordinate's space, without the array layer.
            int components = volume || isCube ? 3 : 2;
            if (!Vector(next, components) || !Vector(next + 1, components))
            {
                return null;
            }

            dx = arguments[next++];
            dy = arguments[next++];
        }

        if (offset)
        {
            if (!Integers(next, volume ? 3 : 2) || !CheckOffset(arguments[next], line))
            {
                return null;
            }

            delta = arguments[next++];
        }

        if (!lod && !grad && next < count && !IsVertex && !(shadow && array) && arguments[next].Type.Equals(GlslType.Float))
        {
            bias = arguments[next++];
        }

        if (next != count)
        {
            return null;
        }

        GlslTextureOp op = lod ? GlslTextureOp.SampleLod : grad ? GlslTextureOp.SampleGrad : GlslTextureOp.Sample;
        return Node(new GlslTextureExpr(result, op, arguments[0], line)
        {
            Coordinate = arguments[1],
            IsProjective = proj,
            Lod = level,
            DerivativeX = dx,
            DerivativeY = dy,
            Offset = delta,
            Bias = bias,
        }, arguments);
    }

    private bool CheckOffset(GlslExpr offset, int line)
    {
        if (offset is not GlslConstantExpr constant)
        {
            Error(line, "offset", "a texel offset must be a constant expression");
            return false;
        }

        foreach (uint bits in constant.Bits)
        {
            int value = unchecked((int)bits);
            if (value < _options.Limits.MinProgramTexelOffset || value > _options.Limits.MaxProgramTexelOffset)
            {
                Error(line, Invariant(value), "texel offset is out of range");
                return false;
            }
        }

        return true;
    }
}
