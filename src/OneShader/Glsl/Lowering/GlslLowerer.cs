using System;
using System.Collections.Generic;
using System.Globalization;
using OneShader.IR;
using OneShader.Reflection;
using OneShader.Types;

namespace OneShader.Glsl;

/// <summary>What the linker decided and both stages have to agree on: where everything is bound.</summary>
internal sealed class GlslLinkPlan
{
    /// <summary>The members of the default uniform block, in layout order: every active uniform that holds data.</summary>
    public List<(string Name, GlslType Type)> Members { get; } = [];

    /// <summary>The index of each name in <see cref="Members"/>.</summary>
    public Dictionary<string, int> MemberIndex { get; } = new(StringComparer.Ordinal);

    /// <summary>The member holding <c>gl_DepthRange</c>, or -1.</summary>
    public int DepthRangeMember { get; set; } = -1;

    /// <summary>For each active uniform with samplers, the texture binding of its first element; element k is at +2k, its sampler at +2k+1.</summary>
    public Dictionary<string, int> SamplerBindings { get; } = new(StringComparer.Ordinal);

    /// <summary>For each active uniform block, the binding of its first element.</summary>
    public Dictionary<string, int> BlockBindings { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> Attributes { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// For each varying that passes between the stages, where each scalar or vector of it starts: four times the location,
    /// plus the component.
    /// </summary>
    public Dictionary<string, int[]> Varyings { get; } = new(StringComparer.Ordinal);

    /// <summary>The locations the varyings are packed into, the same for both stages.</summary>
    public List<GlslVaryingLocation> VaryingLocations { get; } = [];

    public Dictionary<string, int> Outputs { get; } = new(StringComparer.Ordinal);

    public int DrawBuffers { get; set; } = 1;
}

/// <summary>One interpolated vector between the stages, shared by the varyings packed into it.</summary>
internal readonly record struct GlslVaryingLocation(int Location, int Components, bool Flat, bool Centroid);

/// <summary>Turns one checked shader into an IR module with the entry point <c>main</c>.</summary>
internal sealed partial class GlslLowerer
{
    private const int MaxSpecializations = 256;
    private const int MaxInstructions = 200_000;
    private const long MaxLocalComponents = 1 << 18;

    private readonly GlslUnit _unit;
    private readonly GlslLinkPlan _plan;
    private readonly GlslTypeMap _types = new();
    private readonly IrModule _module = new();
    private readonly Dictionary<GlslVariable, GlobalVariable> _globals = [];
    private readonly InstructionBudget _budget = new(MaxInstructions);
    private GlobalVariable? _defaultBlock;
    private long _variableComponents;

    private IrFunction _function = null!;
    private IrBuilder _b = null!;

    public GlslLowerer(GlslUnit unit, GlslLinkPlan plan)
    {
        _unit = unit;
        _plan = plan;
        _module.Name = unit.Stage == ShaderStage.Vertex ? "vertex.glsl" : "fragment.glsl";
    }

    public IrModule Run()
    {
        DeclareDefaultBlock();

        var main = new IrFunction("main", HlslType.Void);
        var entry = new EntryPoint(main, _unit.Stage);
        var body = Specialize(_unit.Main, []);

        Begin(main);
        var epilogue = DeclareInterface(entry);
        foreach (var global in _unit.Globals)
        {
            if (global.Variable.Storage == GlslStorage.Global && global.Initializer is { } initializer && global.Variable.IsUsed)
            {
                _b.Store(PrivateOf(global.Variable), Value(initializer));
            }
        }

        _b.Call(body);
        foreach (var write in epilogue)
        {
            write();
        }

        _b.Return();
        LowerPending();

        _module.Functions.Add(main);
        _module.EntryPoints.Add(entry);
        return _module;
    }

    private void Begin(IrFunction function)
    {
        _function = function;
        _b = new IrBuilder(function) { Budget = _budget };
        _b.Block = function.AddBlock("entry");
    }

    // ---- uniforms -----------------------------------------------------------------------------

    private void DeclareDefaultBlock()
    {
        if (_plan.Members.Count == 0 && _plan.DepthRangeMember < 0)
        {
            return;
        }

        var own = new Dictionary<string, GlslType>(StringComparer.Ordinal);
        foreach (var global in _unit.Globals)
        {
            if (global.Variable.Storage == GlslStorage.Uniform)
            {
                own[global.Variable.Name] = global.Variable.Type;
            }
        }

        var fields = new List<StructField>();
        var members = new List<(StructField, GlslType, bool)>();
        foreach (var (name, linked) in _plan.Members)
        {
            var type = own.TryGetValue(name, out var mine) ? mine : linked;
            var field = new StructField(name, _types.Of(type));
            fields.Add(field);
            members.Add((field, type, false));
        }

        if (_plan.DepthRangeMember >= 0)
        {
            var field = new StructField("gl_DepthRange", HlslType.Vector(ScalarType.Float, 3));
            fields.Add(field);
            members.Add((field, GlslType.Vector(GlslBasicType.Float, 3), false));
        }

        var block = new StructType("Uniforms", fields);
        _defaultBlock = Resource("uniforms", AddressSpace.Uniform, new ResourceType(ResourceTypeKind.ConstantBuffer, block), 0);
        _defaultBlock.Layout = _types.Block(block, members);
    }

    private GlobalVariable Resource(string name, AddressSpace space, HlslType type, int binding)
    {
        var global = new GlobalVariable(name, GlobalKind.Resource, space, type) { Set = 0, Binding = binding };
        _module.Globals.Add(global);
        return global;
    }

    // ---- storage ------------------------------------------------------------------------------

    private void Count(GlslType type)
    {
        _variableComponents += type.ComponentCount;
        if (_variableComponents > MaxLocalComponents)
        {
            throw new GlslUnsupportedException("The variables of the shader are too large.");
        }
    }

    private GlobalVariable Private(string name, HlslType type, Constant? initializer = null)
    {
        var global = new GlobalVariable(name, GlobalKind.Private, AddressSpace.Private, type) { Initializer = initializer };
        _module.Globals.Add(global);
        return global;
    }

    /// <summary>The module variable that holds a global, constant or stage variable.</summary>
    private GlobalVariable PrivateOf(GlslVariable variable)
    {
        if (!_globals.TryGetValue(variable, out var global))
        {
            Count(variable.Type);
            var type = _types.OfVariable(variable.Type);
            global = Private(variable.Name, type, variable.ConstantValue is { } bits ? ConstantOf(variable.Type, bits) : null);
            _globals.Add(variable, global);
        }

        return global;
    }

    // ---- the stage interface --------------------------------------------------------------------

    private GlobalVariable Interface(EntryPoint entry, string name, bool input, HlslType type)
    {
        var global = new GlobalVariable(name, input ? GlobalKind.Input : GlobalKind.Output, input ? AddressSpace.Input : AddressSpace.Output, type);
        _module.Globals.Add(global);
        (input ? entry.Inputs : entry.Outputs).Add(global);
        return global;
    }

    private GlobalVariable BuiltInVariable(EntryPoint entry, BuiltIn builtIn, bool input, HlslType type)
    {
        var global = Interface(entry, "gl_" + builtIn, input, type);
        global.BuiltIn = builtIn;
        return global;
    }

    /// <summary>The scalars and vectors a stage variable is made of, each with the indices that reach it.</summary>
    private void Leaves(GlslType type, List<IrValue> path, List<(IrValue[] Path, HlslType Type)> leaves)
    {
        switch (type.Kind)
        {
            case GlslTypeKind.Array or GlslTypeKind.Matrix:
            {
                bool matrix = type.IsMatrix;
                int length = matrix ? type.Columns : type.Length;
                var element = matrix ? GlslType.Vector(GlslBasicType.Float, type.Rows) : type.Element!;
                for (int i = 0; i < length; i++)
                {
                    path.Add(Constant.Int(i));
                    Leaves(element, path, leaves);
                    path.RemoveAt(path.Count - 1);
                }

                break;
            }

            case GlslTypeKind.Struct:
                for (int i = 0; i < type.Struct!.Fields.Count; i++)
                {
                    path.Add(Constant.Int(i));
                    Leaves(type.Struct.Fields[i].Type, path, leaves);
                    path.RemoveAt(path.Count - 1);
                }

                break;
            default:
                if (leaves.Count >= GlslTypeMap.MaxElements)
                {
                    throw new GlslUnsupportedException("A stage variable has too many parts.");
                }

                leaves.Add(([.. path], _types.Of(type)));
                break;
        }
    }

    private IrValue Element(IrValue pointer, IrValue[] path, HlslType type) => path.Length == 0 ? pointer : _b.AccessChain(pointer, type, path);

    /// <summary>Declares inputs and outputs, emits the code that reads the inputs, and returns the code that writes the outputs.</summary>
    private List<Action> DeclareInterface(EntryPoint entry)
    {
        var epilogue = new List<Action>();
        PackedVaryings(entry, epilogue);
        foreach (var global in _unit.Globals)
        {
            var variable = global.Variable;
            switch (variable.Storage)
            {
                case GlslStorage.Attribute when _plan.Attributes.TryGetValue(variable.Name, out int location):
                    Stage(entry, variable, location, true, epilogue);
                    break;
                case GlslStorage.FragmentOutput when _plan.Outputs.TryGetValue(variable.Name, out int location):
                    Stage(entry, variable, location, false, epilogue);
                    break;
                default:
                    break;
            }
        }

        var float4 = HlslType.Vector(ScalarType.Float, 4);
        bool position = false;
        foreach (var variable in _unit.BuiltIns)
        {
            switch (variable.BuiltIn)
            {
                case GlslBuiltInVariable.Position:
                    position = true;
                    Position(entry, PrivateOf(variable), epilogue);
                    break;
                case GlslBuiltInVariable.PointSize:
                    PrivateOf(variable);
                    break;
                case GlslBuiltInVariable.VertexId:
                    _b.Store(PrivateOf(variable), _b.Load(BuiltInVariable(entry, BuiltIn.VertexIndex, true, ScalarType.Int)));
                    break;
                case GlslBuiltInVariable.InstanceId:
                    _b.Store(PrivateOf(variable), _b.Load(BuiltInVariable(entry, BuiltIn.InstanceIndex, true, ScalarType.Int)));
                    break;
                case GlslBuiltInVariable.FragCoord:
                    _b.Store(PrivateOf(variable), _b.Load(FragCoord(entry)));
                    break;
                case GlslBuiltInVariable.FrontFacing:
                    _b.Store(PrivateOf(variable), _b.Load(BuiltInVariable(entry, BuiltIn.FrontFacing, true, ScalarType.Bool)));
                    break;
                case GlslBuiltInVariable.PointCoord:
                {
                    var float2 = HlslType.Vector(ScalarType.Float, 2);
                    var raw = _b.Load(BuiltInVariable(entry, BuiltIn.PointCoord, true, float2));
                    var turned = _b.Binary(Opcode.Sub, Constant.Float(1), _b.Extract(raw, ScalarType.Float, 1));
                    _b.Store(PrivateOf(variable), _b.Construct(float2, _b.Extract(raw, ScalarType.Float, 0), turned));
                    break;
                }

                case GlslBuiltInVariable.FragColor when variable.IsUsed:
                {
                    var color = PrivateOf(variable);
                    var outputs = new GlobalVariable[_plan.DrawBuffers];
                    for (int i = 0; i < outputs.Length; i++)
                    {
                        outputs[i] = Interface(entry, "gl_FragColor", false, float4);
                        outputs[i].Location = i;
                    }

                    epilogue.Add(() =>
                    {
                        var value = _b.Load(color);
                        foreach (var output in outputs)
                        {
                            _b.Store(output, value);
                        }
                    });
                    break;
                }

                case GlslBuiltInVariable.FragData when variable.IsUsed:
                {
                    var data = PrivateOf(variable);
                    int length = variable.Type.Length;
                    var outputs = new GlobalVariable[length];
                    for (int i = 0; i < length; i++)
                    {
                        outputs[i] = Interface(entry, "gl_FragData", false, float4);
                        outputs[i].Location = i;
                    }

                    epilogue.Add(() =>
                    {
                        for (int i = 0; i < length; i++)
                        {
                            _b.Store(outputs[i], _b.Load(_b.AccessChain(data, float4, Constant.Int(i))));
                        }
                    });
                    break;
                }

                case GlslBuiltInVariable.FragDepth when variable.IsWritten:
                {
                    // A path that does not write the depth keeps the interpolated one.
                    var depth = PrivateOf(variable);
                    _b.Store(depth, _b.Extract(_b.Load(FragCoord(entry)), ScalarType.Float, 2));
                    var output = BuiltInVariable(entry, BuiltIn.FragDepth, false, ScalarType.Float);
                    entry.WritesDepth = true;
                    epilogue.Add(() => _b.Store(output, _b.Load(depth)));
                    break;
                }

                case GlslBuiltInVariable.DepthRange:
                {
                    var range = PrivateOf(variable);
                    var float3 = HlslType.Vector(ScalarType.Float, 3);
                    var held = _b.Load(_b.AccessChain(_defaultBlock!, float3, Constant.Int(_plan.DepthRangeMember)));
                    _b.Store(range, _b.Construct(range.ValueType,
                        _b.Extract(held, ScalarType.Float, 0), _b.Extract(held, ScalarType.Float, 1), _b.Extract(held, ScalarType.Float, 2)));
                    break;
                }

                default:
                    break;
            }
        }

        if (_unit.Stage == ShaderStage.Vertex)
        {
            if (!position)
            {
                Position(entry, Private("gl_Position", float4), epilogue);
            }

            // Vulkan leaves the size of a point undefined unless the shader writes it; GL's default is 1.
            GlobalVariable? size = null;
            foreach (var variable in _unit.BuiltIns)
            {
                if (variable.BuiltIn == GlslBuiltInVariable.PointSize)
                {
                    size = PrivateOf(variable);
                    size.Initializer = Constant.Float(1);
                }
            }

            var output = BuiltInVariable(entry, BuiltIn.PointSize, false, ScalarType.Float);
            epilogue.Add(() => _b.Store(output, size is null ? Constant.Float(1) : _b.Load(size)));
        }

        return epilogue;
    }

    private GlobalVariable? _fragCoord;

    private GlobalVariable FragCoord(EntryPoint entry) =>
        _fragCoord ??= BuiltInVariable(entry, BuiltIn.FragCoord, true, HlslType.Vector(ScalarType.Float, 4));

    private void Position(EntryPoint entry, GlobalVariable position, List<Action> epilogue)
    {
        var float4 = HlslType.Vector(ScalarType.Float, 4);
        var output = BuiltInVariable(entry, BuiltIn.Position, false, float4);
        epilogue.Add(() =>
        {
            // GL clips z to [-w, w], Vulkan to [0, w]. And y is negated, because the host draws with clip-space y up: the two
            // together leave GL's bottom row first in memory, where GL textures expect it.
            var p = _b.Load(position);
            var z = _b.Extract(p, ScalarType.Float, 2);
            var w = _b.Extract(p, ScalarType.Float, 3);
            var y = _b.Unary(Opcode.Neg, _b.Extract(p, ScalarType.Float, 1));
            var mapped = _b.Binary(Opcode.Mul, _b.Binary(Opcode.Add, z, w), Constant.Float(0.5f));
            _b.Store(output, _b.Construct(float4, _b.Extract(p, ScalarType.Float, 0), y, mapped, w));
        });
    }

    private void Stage(EntryPoint entry, GlslVariable variable, int location, bool input, List<Action> epilogue)
    {
        var storage = PrivateOf(variable);
        var leaves = new List<(IrValue[] Path, HlslType Type)>();
        Leaves(variable.Type, [], leaves);
        for (int i = 0; i < leaves.Count; i++)
        {
            var (path, type) = leaves[i];
            var global = Interface(entry, variable.Name, input, type);
            global.Location = location + i;
            if (input)
            {
                _b.Store(Element(storage, path, type), _b.Load(global));
            }
            else
            {
                epilogue.Add(() => _b.Store(global, _b.Load(Element(storage, path, type))));
            }
        }
    }

    // ---- varyings -------------------------------------------------------------------------------

    /// <summary>
    /// The varyings travel packed, one vector for each location. Smooth values are floats; flat ones travel as their bits in
    /// unsigned integers, so that floats and integers can share a location.
    /// </summary>
    private void PackedVaryings(EntryPoint entry, List<Action> epilogue)
    {
        bool input = _unit.Stage == ShaderStage.Pixel;
        var leaves = new Dictionary<int, List<(IrValue Pointer, HlslType Type, int Component)>>();
        foreach (var global in _unit.Globals)
        {
            var variable = global.Variable;
            if (variable.Storage != GlslStorage.Varying || !_plan.Varyings.TryGetValue(variable.Name, out var slots))
            {
                continue;
            }

            var storage = PrivateOf(variable);
            var parts = new List<(IrValue[] Path, HlslType Type)>();
            Leaves(variable.Type, [], parts);
            for (int i = 0; i < parts.Count; i++)
            {
                var (path, type) = parts[i];
                if (!leaves.TryGetValue(slots[i] / 4, out var held))
                {
                    leaves.Add(slots[i] / 4, held = []);
                }

                held.Add((Element(storage, path, type), type, slots[i] % 4));
            }
        }

        foreach (var location in _plan.VaryingLocations)
        {
            var scalar = location.Flat ? ScalarType.UInt : ScalarType.Float;
            HlslType type = location.Components == 1 ? scalar : HlslType.Vector(scalar, location.Components);
            var shared = Interface(entry, "varying" + location.Location.ToString(CultureInfo.InvariantCulture), input, type);
            shared.Location = location.Location;
            shared.Interpolation = location.Flat ? Interpolation.Flat : location.Centroid ? Interpolation.Centroid : Interpolation.Default;

            var held = leaves.GetValueOrDefault(location.Location) ?? [];
            if (input)
            {
                Unpack(shared, location, held);
            }
            else
            {
                epilogue.Add(() => Pack(shared, type, location, held));
            }
        }
    }

    private void Unpack(GlobalVariable shared, GlslVaryingLocation location, List<(IrValue Pointer, HlslType Type, int Component)> leaves)
    {
        var whole = _b.Load(shared);
        var scalar = location.Flat ? ScalarType.UInt : ScalarType.Float;
        foreach (var (pointer, type, component) in leaves)
        {
            var element = type.ScalarElement!;
            var values = new IrValue[type is VectorType vector ? vector.Count : 1];
            for (int i = 0; i < values.Length; i++)
            {
                IrValue value = location.Components == 1 ? whole : _b.Extract(whole, scalar, component + i);
                values[i] = element == scalar ? value : _b.Bitcast(value, element);
            }

            _b.Store(pointer, values.Length == 1 ? values[0] : _b.Construct(type, values));
        }
    }

    private void Pack(GlobalVariable shared, HlslType type, GlslVaryingLocation location,
        List<(IrValue Pointer, HlslType Type, int Component)> leaves)
    {
        var scalar = location.Flat ? ScalarType.UInt : ScalarType.Float;
        var values = new IrValue[location.Components];
        Array.Fill(values, location.Flat ? Constant.UInt(0) : Constant.Float(0));
        foreach (var (pointer, leaf, component) in leaves)
        {
            var element = leaf.ScalarElement!;
            var loaded = _b.Load(pointer);
            int size = leaf is VectorType vector ? vector.Count : 1;
            for (int i = 0; i < size; i++)
            {
                IrValue value = size == 1 ? loaded : _b.Extract(loaded, element, i);
                values[component + i] = element == scalar ? value : _b.Bitcast(value, scalar);
            }
        }

        _b.Store(shared, values.Length == 1 ? values[0] : _b.Construct(type, values));
    }
}
