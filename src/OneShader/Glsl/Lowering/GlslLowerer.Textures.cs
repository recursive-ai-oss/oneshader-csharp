using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using OneShader.IR;
using OneShader.Types;

namespace OneShader.Glsl;

/// <summary>
/// The samplers an expression of sampler type may name: elements of one uniform, numbered depth first over its structs and
/// arrays. With several candidates <see cref="Index"/> picks one at run time (and is always in range).
/// </summary>
internal sealed record SamplerRef(string Uniform, GlslType Type, int[] Candidates, IrValue? Index)
{
    public void AppendKey(StringBuilder key)
    {
        key.Append('|').Append(Uniform).Append(Index is null ? '=' : '?').Append(Type);
        foreach (int candidate in Candidates)
        {
            key.Append(',').Append(candidate.ToString(CultureInfo.InvariantCulture));
        }
    }
}

internal sealed partial class GlslLowerer
{
    private const int MaxCandidates = 64;

    private readonly Dictionary<(string, int), (GlobalVariable Texture, GlobalVariable Sampler)> _textures = [];

    /// <summary>The number of sampler elements a value of the type holds, limited by the caller's declarations.</summary>
    internal static int SamplerCount(GlslType type, int depth = 0)
    {
        if (depth > 64)
        {
            throw new GlslUnsupportedException("A type is nested too deeply.");
        }

        long count = 0;
        switch (type.Kind)
        {
            case GlslTypeKind.Sampler:
                return 1;
            case GlslTypeKind.Array:
                count = (long)type.Length * SamplerCount(type.Element!, depth + 1);
                break;
            case GlslTypeKind.Struct:
                foreach (var field in type.Struct!.Fields)
                {
                    count += SamplerCount(field.Type, depth + 1);
                }

                break;
            default:
                return 0;
        }

        return count <= 1024 ? (int)count : throw new GlslUnsupportedException("A uniform holds too many samplers.");
    }

    private SamplerRef Sampler(GlslExpr expression)
    {
        switch (expression)
        {
            case GlslVariableExpr named:
                if (_samplerParameters.TryGetValue(named.Variable, out var given))
                {
                    return given;
                }

                if (named.Variable.Storage != GlslStorage.Uniform)
                {
                    throw new GlslUnsupportedException("A sampler can only be a uniform or a parameter.");
                }

                return new SamplerRef(named.Variable.Name, named.Type, [0], null);
            case GlslFieldExpr field:
            {
                var target = Sampler(field.Target);
                int before = 0;
                for (int i = 0; i < field.Field; i++)
                {
                    before += SamplerCount(field.Target.Type.Struct!.Fields[i].Type);
                }

                var candidates = new int[target.Candidates.Length];
                for (int i = 0; i < candidates.Length; i++)
                {
                    candidates[i] = target.Candidates[i] + before;
                }

                return target with { Type = field.Type, Candidates = candidates };
            }

            case GlslIndexExpr element:
            {
                var target = Sampler(element.Target);
                int stride = SamplerCount(element.Type);
                int length = element.Target.Type.Length;
                var at = Index(element.Index, length);
                if (at is Constant constant)
                {
                    var moved = new int[target.Candidates.Length];
                    for (int i = 0; i < moved.Length; i++)
                    {
                        moved[i] = target.Candidates[i] + ((int)constant.Bits * stride);
                    }

                    return target with { Type = element.Type, Candidates = moved };
                }

                if ((long)target.Candidates.Length * length > MaxCandidates)
                {
                    throw new GlslUnsupportedException("A sampler array indexed by a variable may have at most " + MaxCandidates + " elements.");
                }

                var all = new int[target.Candidates.Length * length];
                for (int i = 0; i < all.Length; i++)
                {
                    all[i] = target.Candidates[i / length] + (i % length * stride);
                }

                var index = target.Index is { } outer
                    ? _b.Binary(Opcode.Add, _b.Binary(Opcode.Mul, outer, Constant.UInt((uint)length)), at)
                    : at;
                return target with { Type = element.Type, Candidates = all, Index = index };
            }

            default:
                throw new GlslUnsupportedException("This sampler expression is not supported.");
        }
    }

    private static ResourceType TextureType(GlslType sampler)
    {
        var kind = sampler.Dimension switch
        {
            GlslSamplerDimension.Texture3D => ResourceTypeKind.Texture3D,
            GlslSamplerDimension.Cube => ResourceTypeKind.TextureCube,
            GlslSamplerDimension.Texture2DArray => ResourceTypeKind.Texture2DArray,
            _ => ResourceTypeKind.Texture2D,
        };
        return new ResourceType(kind, HlslType.Vector(GlslTypeMap.Scalar(sampler.Basic), 4));
    }

    private (GlobalVariable Texture, GlobalVariable Sampler) Bound(SamplerRef reference, int element)
    {
        if (!_textures.TryGetValue((reference.Uniform, element), out var bound))
        {
            int binding = _plan.SamplerBindings[reference.Uniform] + (2 * element);
            string name = reference.Uniform + "_" + element.ToString(CultureInfo.InvariantCulture);
            bound = (
                Resource(name, AddressSpace.UniformConstant, TextureType(reference.Type), binding),
                Resource(name + "_sampler", AddressSpace.UniformConstant, reference.Type.IsShadow ? SamplerType.Comparison : SamplerType.State, binding + 1));
            _textures.Add((reference.Uniform, element), bound);
        }

        return bound;
    }

    /// <summary>Emits an operation on whichever texture the reference names at run time.</summary>
    private IrValue Choose(SamplerRef reference, HlslType type, Func<GlobalVariable, GlobalVariable, IrValue> operation)
    {
        if (reference.Index is null)
        {
            var (texture, sampler) = Bound(reference, reference.Candidates[0]);
            return operation(texture, sampler);
        }

        var result = _b.Alloca(type);
        var header = _b.Block!;
        var blocks = new BasicBlock[reference.Candidates.Length];
        for (int i = 0; i < blocks.Length; i++)
        {
            blocks[i] = NewBlock("sampler.case");
        }

        var merge = NewBlock("sampler.end");
        var cases = new List<KeyValuePair<int, BasicBlock>>();
        for (int i = 1; i < blocks.Length; i++)
        {
            cases.Add(new(i, blocks[i]));
        }

        _b.Switch(reference.Index, blocks[0], cases);
        IrBuilder.MarkSelection(header, merge);
        for (int i = 0; i < blocks.Length; i++)
        {
            _b.Block = blocks[i];
            var (texture, sampler) = Bound(reference, reference.Candidates[i]);
            _b.Store(result, operation(texture, sampler));
            _b.Branch(merge);
        }

        _b.Block = merge;
        return _b.Load(result);
    }

    private IrValue Leading(IrValue vector, ScalarType scalar, int count)
    {
        var components = new int[count];
        for (int i = 0; i < count; i++)
        {
            components[i] = i;
        }

        return _b.Shuffle(vector, vector, HlslType.Vector(scalar, count), components);
    }

    private IrValue Texture(GlslTextureExpr texture)
    {
        var reference = Sampler(texture.Sampler);
        var sampler = reference.Type;
        int dimensions = sampler.Dimension == GlslSamplerDimension.Texture2D ? 2 : 3;
        var type = _types.Of(texture.Type);
        if (texture.Op == GlslTextureOp.Size)
        {
            var level = Value(texture.Lod!);
            return Choose(reference, type, (t, _) => _b.Emit(Opcode.TextureQuerySize, type, t, LevelInRange(t, level)));
        }

        if (texture.Op == GlslTextureOp.Fetch)
        {
            return Fetch(texture, reference, type, dimensions);
        }

        var written = Value(texture.Coordinate!);
        int size = texture.Coordinate!.Type.Rows;
        IrValue Part(int i) => _b.Extract(written, ScalarType.Float, i);

        // A shadow lookup carries the value to compare with after the coordinates.
        IrValue? compare = sampler.IsShadow ? Part(sampler.Dimension == GlslSamplerDimension.Texture2D ? 2 : 3) : null;
        IrValue coordinate = size == dimensions ? written : Leading(written, ScalarType.Float, dimensions);
        if (texture.IsProjective)
        {
            var divisor = Part(size - 1);
            var shape = HlslType.Vector(ScalarType.Float, dimensions);
            coordinate = _b.Binary(Opcode.Div, coordinate, Splat(divisor, shape));
            if (compare is not null)
            {
                compare = _b.Binary(Opcode.Div, compare, divisor);
            }
        }

        var bias = texture.Bias is null ? null : Value(texture.Bias);
        var lod = texture.Lod is null ? null : Value(texture.Lod);
        var dx = texture.DerivativeX is null ? null : Value(texture.DerivativeX);
        var dy = texture.DerivativeY is null ? null : Value(texture.DerivativeY);
        uint[]? offset = texture.Offset is null ? null
            : texture.Offset is GlslConstantExpr constant ? constant.Bits
            : throw new GlslUnsupportedException("A texel offset has to be constant.");

        // Outside a fragment shader there are no derivatives: the base level is read.
        bool implicitLod = texture.Op == GlslTextureOp.Sample && _unit.Stage == ShaderStage.Pixel;
        return Choose(reference, type, (t, s) =>
        {
            Instruction sample;
            if (compare is not null)
            {
                sample = _b.Emit(implicitLod ? Opcode.TextureSampleCompare : Opcode.TextureSampleCompareLevelZero, type, t, s, coordinate, compare);
            }
            else if (implicitLod)
            {
                sample = bias is null
                    ? _b.Emit(Opcode.TextureSample, type, t, s, coordinate)
                    : _b.Emit(Opcode.TextureSampleBias, type, t, s, coordinate, bias);
            }
            else if (texture.Op == GlslTextureOp.SampleGrad)
            {
                sample = _b.Emit(Opcode.TextureSampleGrad, type, t, s, coordinate, dx!, dy!);
            }
            else
            {
                sample = _b.Emit(Opcode.TextureSampleLevel, type, t, s, coordinate, lod ?? Constant.Float(0));
            }

            if (offset is not null)
            {
                foreach (uint part in offset)
                {
                    sample.Immediates.Add((int)part);
                }
            }

            return sample;
        });
    }

    private IrValue LevelInRange(GlobalVariable texture, IrValue level)
    {
        var levels = _b.Emit(Opcode.TextureQueryLevels, ScalarType.UInt, texture);
        var last = _b.Binary(Opcode.Sub, levels, Constant.UInt(1));
        return Apply(Intrinsic.Min, ScalarType.UInt, _b.Bitcast(level, ScalarType.UInt), last);
    }

    /// <summary><c>texelFetch</c>, with the level and the coordinates kept inside the texture: Vulkan leaves anything else undefined.</summary>
    private IrValue Fetch(GlslTextureExpr texture, SamplerRef reference, HlslType type, int dimensions)
    {
        var coordinate = Value(texture.Coordinate!);
        var level = Value(texture.Lod!);
        var ints = HlslType.Vector(ScalarType.Int, dimensions);
        var uints = HlslType.Vector(ScalarType.UInt, dimensions);
        if (texture.Offset is not null)
        {
            var offset = Value(texture.Offset);
            if (texture.Offset.Type.Rows < dimensions)
            {
                offset = _b.Construct(ints, _b.Extract(offset, ScalarType.Int, 0), _b.Extract(offset, ScalarType.Int, 1), Constant.Int(0));
            }

            coordinate = _b.Binary(Opcode.Add, coordinate, offset);
        }

        return Choose(reference, type, (t, _) =>
        {
            var inRange = LevelInRange(t, level);
            var size = _b.Emit(Opcode.TextureQuerySize, uints, t, inRange);
            var last = _b.Binary(Opcode.Sub, size, Splat(Constant.UInt(1), uints));
            var clamped = Apply(Intrinsic.Min, uints, _b.Bitcast(coordinate, uints), last);
            return _b.Emit(Opcode.TextureLoad, type, t, _b.Bitcast(clamped, ints), _b.Bitcast(inRange, ScalarType.Int));
        });
    }
}
