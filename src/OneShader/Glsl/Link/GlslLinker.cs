using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using OneShader.Diagnostics;
using OneShader.IR;
using OneShader.Types;

namespace OneShader.Glsl;

/// <summary>Checks that two stages fit together, decides where everything is bound, and builds both modules and the reflection.</summary>
internal sealed class GlslLinker
{
    private const int MaxActiveUniforms = 4096;
    private const int MaxSamplers = 64;

    private sealed class LinkError(string message) : Exception(message);

    private sealed class Uniform(GlslVariable first)
    {
        public GlslVariable First { get; } = first;

        public ShaderStages Declared { get; set; }

        public ShaderStages Used { get; set; }
    }

    private sealed class Block(GlslBlock first)
    {
        public GlslBlock First { get; } = first;

        public ShaderStages Used { get; set; }
    }

    private readonly GlslUnit _vertex;
    private readonly GlslUnit _fragment;
    private readonly GlslLimits _limits;
    private readonly GlslLinkOptions _options;
    private readonly GlslTypeMap _types = new();
    private readonly GlslLinkPlan _plan = new();
    private readonly List<Uniform> _uniforms = [];
    private readonly List<Block> _blocks = [];
    private readonly List<GlslAttribute> _attributes = [];
    private readonly List<GlslFragmentOutput> _outputs = [];
    private readonly List<GlslUniform> _active = [];
    private readonly List<GlslSampler> _samplers = [];

    private GlslLinker(GlslUnit vertex, GlslUnit fragment, GlslLimits limits, GlslLinkOptions options)
    {
        _vertex = vertex;
        _fragment = fragment;
        _limits = limits;
        _options = options;
    }

    public static GlslProgram Link(GlslShader vertex, GlslShader fragment, GlslLinkOptions options, CancellationToken cancellationToken)
    {
        if (vertex.Stage != ShaderStage.Vertex || fragment.Stage != ShaderStage.Pixel)
        {
            return Failed("A program needs one vertex shader and one fragment shader.");
        }

        if (vertex.Tree is not GlslUnit v || fragment.Tree is not GlslUnit f)
        {
            return Failed("A shader of the program did not compile.");
        }

        if (v.Version != f.Version)
        {
            return Failed("The two shaders have different GLSL ES versions.");
        }

        try
        {
            return new GlslLinker(v, f, vertex.Options.Limits, options).Run(cancellationToken);
        }
        catch (LinkError e)
        {
            return Failed(e.Message);
        }
        catch (GlslUnsupportedException e)
        {
            return Failed(e.Message);
        }
        catch (CompileLimitException)
        {
            return Failed("The program is too large to compile.");
        }
        catch (InsufficientExecutionStackException)
        {
            return Failed("The shader is nested too deeply to compile.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Page content must never take the caller down, whatever went wrong inside.
            return Failed("Internal compiler error (" + e.GetType().Name + ").");
        }
    }

    private static GlslProgram Failed(string message) => new() { InfoLog = message + "\n" };

    private GlslProgram Run(CancellationToken cancellationToken)
    {
        LinkUniforms();
        LinkBlocks();
        LinkAttributes();
        LinkVaryings();
        LinkInvariantBuiltIns();
        LinkOutputs();
        var feedback = TransformFeedback();
        Bind();
        CheckLimits();

        var vertex = Emit(_vertex, cancellationToken);
        var fragment = Emit(_fragment, cancellationToken);
        var (defaultBlock, internals) = DescribeDefaultBlock();
        var blocks = DescribeBlocks();
        return new GlslProgram
        {
            Success = true,
            VertexSpirv = vertex,
            FragmentSpirv = fragment,
            Attributes = _attributes,
            FragmentOutputs = _outputs,
            Uniforms = _active,
            DefaultBlock = defaultBlock,
            UniformBlocks = blocks,
            Samplers = _samplers,
            Internals = internals,
            TransformFeedbackVaryings = feedback,
        };
    }

    private byte[] Emit(GlslUnit unit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var module = new GlslLowerer(unit, _plan).Run();
        if (Optimization.Optimizer.Run(module, cancellationToken) is not null)
        {
            // The optimizer never changes what a shader computes, so the unoptimized module is just as good.
            module = new GlslLowerer(unit, _plan).Run();
        }

        var diagnostics = new DiagnosticBag();
        var bytes = SpirV.SpirvBackend.Emit(module, "main", new SpirV.SpirvOptions { KeepNames = false, Optimized = true }, diagnostics);
        return bytes ?? throw new LinkError("The shader uses something that cannot be compiled: "
            + string.Join("; ", diagnostics.Items.Select(d => d.Message)));
    }

    // ---- matching -----------------------------------------------------------------------------

    private static bool SameType(GlslType a, GlslType b, int depth = 0)
    {
        if (depth > 64 || a.Kind != b.Kind)
        {
            return false;
        }

        switch (a.Kind)
        {
            case GlslTypeKind.Array:
                return a.Length == b.Length && SameType(a.Element!, b.Element!, depth + 1);
            case GlslTypeKind.Struct:
                var x = a.Struct!;
                var y = b.Struct!;
                if (x.Name != y.Name || x.Fields.Count != y.Fields.Count)
                {
                    return false;
                }

                for (int i = 0; i < x.Fields.Count; i++)
                {
                    if (x.Fields[i].Name != y.Fields[i].Name || x.Fields[i].Precision != y.Fields[i].Precision
                        || !SameType(x.Fields[i].Type, y.Fields[i].Type, depth + 1))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return a.Equals(b);
        }
    }

    private static IEnumerable<GlslVariable> Variables(GlslUnit unit, GlslStorage storage) =>
        unit.Globals.Select(g => g.Variable).Where(v => v.Storage == storage);

    private IEnumerable<(GlslUnit Unit, ShaderStages Stage)> Stages() =>
        [(_vertex, ShaderStages.Vertex), (_fragment, ShaderStages.Pixel)];

    private void LinkUniforms()
    {
        var byName = new Dictionary<string, Uniform>(StringComparer.Ordinal);
        foreach (var (unit, stage) in Stages())
        {
            foreach (var variable in Variables(unit, GlslStorage.Uniform))
            {
                if (!byName.TryGetValue(variable.Name, out var uniform))
                {
                    uniform = new Uniform(variable);
                    byName.Add(variable.Name, uniform);
                    _uniforms.Add(uniform);
                }
                else if (!SameType(uniform.First.Type, variable.Type) || uniform.First.Precision != variable.Precision)
                {
                    throw new LinkError("Uniform '" + variable.Name + "' is declared with different types or precisions in the two shaders.");
                }

                uniform.Declared |= stage;
                if (variable.IsUsed)
                {
                    uniform.Used |= stage;
                }
            }
        }

        // A vertex attribute and a fragment uniform may share a name; in one shader the front end refuses it.
    }

    private void LinkBlocks()
    {
        var byName = new Dictionary<string, Block>(StringComparer.Ordinal);
        foreach (var (unit, stage) in Stages())
        {
            foreach (var declared in unit.Blocks)
            {
                if (!byName.TryGetValue(declared.Name, out var block))
                {
                    block = new Block(declared);
                    byName.Add(declared.Name, block);
                    _blocks.Add(block);
                }
                else
                {
                    var first = block.First;
                    bool same = first.ArraySize == declared.ArraySize && first.Members.Count == declared.Members.Count;
                    for (int i = 0; same && i < first.Members.Count; i++)
                    {
                        var (a, b) = (first.Members[i], declared.Members[i]);
                        same = a.Name == b.Name && a.Precision == b.Precision && a.RowMajor == b.RowMajor && SameType(a.Type, b.Type);
                    }

                    if (!same)
                    {
                        throw new LinkError("Uniform block '" + declared.Name + "' differs between the two shaders.");
                    }
                }

                // Every block of the std140 layout is active in the stages that declare it.
                block.Used |= stage;
            }
        }
    }

    private static int Columns(GlslType type) => type.IsMatrix ? type.Columns : 1;

    private void LinkAttributes()
    {
        var attributes = Variables(_vertex, GlslStorage.Attribute).Where(a => a.IsUsed).ToList();
        var taken = new string?[_limits.MaxVertexAttribs];
        var locations = new int[attributes.Count];
        void Take(GlslVariable attribute, int location)
        {
            for (int i = location; i < location + Columns(attribute.Type); i++)
            {
                if (i < 0 || i >= taken.Length)
                {
                    throw new LinkError("Attribute '" + attribute.Name + "' does not fit into the " + taken.Length + " attribute locations.");
                }

                if (taken[i] is { } other)
                {
                    throw new LinkError("Attributes '" + other + "' and '" + attribute.Name + "' use the same location.");
                }

                taken[i] = attribute.Name;
            }
        }

        for (int i = 0; i < attributes.Count; i++)
        {
            var attribute = attributes[i];
            locations[i] = attribute.Location >= 0 ? attribute.Location
                : _options.AttributeLocations.TryGetValue(attribute.Name, out int bound) ? bound : -1;
            if (locations[i] >= 0)
            {
                Take(attribute, locations[i]);
            }
        }

        for (int i = 0; i < attributes.Count; i++)
        {
            var attribute = attributes[i];
            int columns = Columns(attribute.Type);
            if (locations[i] < 0)
            {
                for (int at = 0; at + columns <= taken.Length && locations[i] < 0; at++)
                {
                    if (taken.AsSpan(at, columns).IndexOfAnyExcept((string?)null) < 0)
                    {
                        locations[i] = at;
                    }
                }

                if (locations[i] < 0)
                {
                    throw new LinkError("There are too many attributes.");
                }

                Take(attribute, locations[i]);
            }

            _plan.Attributes.Add(attribute.Name, locations[i]);
            _attributes.Add(new GlslAttribute(attribute.Name, DataType(attribute.Type), locations[i], columns));
        }
    }

    private void LinkVaryings()
    {
        var outputs = new Dictionary<string, GlslVariable>(StringComparer.Ordinal);
        foreach (var output in Variables(_vertex, GlslStorage.Varying))
        {
            outputs.TryAdd(output.Name, output);
        }

        int rows = Math.Clamp(_vertex.Version == 100
            ? _limits.MaxVaryingVectors
            : Math.Min(_limits.MaxVaryingVectors, Math.Min(_limits.MaxVertexOutputVectors, _limits.MaxFragmentInputVectors)),
            0, GlslVaryingPacker.MaxRows);
        long capacity = rows * 4L;
        var items = new List<GlslVaryingPacker.Item>();
        var packed = new List<(GlslVariable Input, int First, int End)>();
        LinkError TooMany(string name) =>
            new("'" + name + "' does not fit: the varyings need more than " + rows.ToString(CultureInfo.InvariantCulture) + " vectors.");

        foreach (var input in Variables(_fragment, GlslStorage.Varying))
        {
            if (!outputs.TryGetValue(input.Name, out var output))
            {
                if (input.IsUsed)
                {
                    throw new LinkError("The fragment shader reads '" + input.Name + "', which the vertex shader does not declare.");
                }

                continue;
            }

            if (!SameType(output.Type, input.Type))
            {
                throw new LinkError("Varying '" + input.Name + "' has different types in the two shaders.");
            }

            if (output.Interpolation != input.Interpolation)
            {
                throw new LinkError("Varying '" + input.Name + "' has different interpolation in the two shaders.");
            }

            // ESSL 1.00 4.6.4. The fragment shader has no outputs a pragma could make invariant.
            if (_vertex.Version == 100 && (output.IsInvariant || _vertex.InvariantAll) != input.IsInvariant)
            {
                throw new LinkError("Varying '" + input.Name + "' is invariant in one shader only.");
            }

            // Only what the fragment shader statically uses takes room, and in GLSL ES 1.00 only if the vertex shader
            // statically uses it too; otherwise it has no value to pass and reads as zero.
            if (input.IsUsed && (output.IsUsed || _vertex.Version != 100))
            {
                int first = items.Count;
                if (!GlslVaryingPacker.Flatten(input.Type, input.Name, input.Interpolation == GlslInterpolation.Flat, input.IsCentroid, items, ref capacity))
                {
                    throw TooMany(input.Name);
                }

                packed.Add((input, first, items.Count));
            }
        }

        // The built-in inputs the fragment shader reads count as well, though they need no location.
        foreach (var builtIn in _fragment.BuiltIns)
        {
            if (builtIn.IsUsed && builtIn.BuiltIn is GlslBuiltInVariable.FragCoord or GlslBuiltInVariable.FrontFacing or GlslBuiltInVariable.PointCoord
                && !GlslVaryingPacker.Flatten(builtIn.Type, builtIn.Name, false, false, items, ref capacity))
            {
                throw TooMany(builtIn.Name);
            }
        }

        if (GlslVaryingPacker.Pack(items, rows) is { } left)
        {
            throw TooMany(left.Name);
        }

        PlaceVaryings(items, packed);
    }

    /// <summary>Turns the places in the grid into the components of each location, one location for each row in use.</summary>
    private void PlaceVaryings(List<GlslVaryingPacker.Item> items, List<(GlslVariable Input, int First, int End)> packed)
    {
        var locations = new SortedDictionary<int, GlslVaryingLocation>();
        foreach (var (input, first, end) in packed)
        {
            var slots = new List<int>();
            for (int i = first; i < end; i++)
            {
                var item = items[i];
                for (int element = 0; element < item.Count; element++)
                {
                    for (int vector = 0; vector < item.Vectors; vector++)
                    {
                        int row = item.Row + (element * item.RowsEach) + vector;
                        slots.Add((row * 4) + item.Column);

                        var held = locations.GetValueOrDefault(row);
                        locations[row] = new GlslVaryingLocation(row, Math.Max(held.Components, item.Column + item.Components),
                            item.Flat, held.Centroid || item.Centroid);
                    }
                }
            }

            _plan.Varyings.Add(input.Name, [.. slots]);
        }

        _plan.VaryingLocations.AddRange(locations.Values);
    }

    /// <summary>ESSL 1.00 4.6.4: an invariant fragment built-in needs the vertex output it comes from to be invariant.</summary>
    private void LinkInvariantBuiltIns()
    {
        foreach (var input in _fragment.BuiltIns)
        {
            GlslBuiltInVariable? source = input.BuiltIn switch
            {
                GlslBuiltInVariable.FragCoord or GlslBuiltInVariable.FrontFacing => GlslBuiltInVariable.Position,
                GlslBuiltInVariable.PointCoord => GlslBuiltInVariable.PointSize,
                _ => null,
            };
            if (input.IsInvariant && source is not null && !_vertex.InvariantAll && !_vertex.BuiltIns.Any(o => o.BuiltIn == source && o.IsInvariant))
            {
                throw new LinkError("'" + input.Name + "' is invariant, but what it comes from in the vertex shader is not.");
            }
        }
    }

    private void LinkOutputs()
    {
        var builtIns = _fragment.BuiltIns;
        bool drawBuffers = _fragment.Extensions.Any(e => e.EndsWith("draw_buffers", StringComparison.Ordinal));
        _plan.DrawBuffers = drawBuffers ? Math.Max(1, _limits.MaxDrawBuffers) : 1;
        foreach (var variable in builtIns)
        {
            // Both may be declared invariant; only one of them can be used, and only that one is an output.
            if (!variable.IsUsed)
            {
                continue;
            }

            if (variable.BuiltIn == GlslBuiltInVariable.FragColor)
            {
                _outputs.Add(new GlslFragmentOutput("gl_FragColor", GlslDataType.FloatVec4, 0, 1));
            }
            else if (variable.BuiltIn == GlslBuiltInVariable.FragData)
            {
                _outputs.Add(new GlslFragmentOutput("gl_FragData", GlslDataType.FloatVec4, 0, variable.Type.Length));
            }
        }

        var declared = Variables(_fragment, GlslStorage.FragmentOutput).ToList();
        var taken = new HashSet<int>();
        foreach (var output in declared)
        {
            if (output.Location < 0 && declared.Count > 1)
            {
                throw new LinkError("With more than one fragment output, each needs a location.");
            }

            int location = Math.Max(0, output.Location);
            int length = output.Type.IsArray ? output.Type.Length : 1;
            for (int i = 0; i < length; i++)
            {
                if (location + i >= _limits.MaxDrawBuffers || !taken.Add(location + i))
                {
                    throw new LinkError("Fragment output '" + output.Name + "' has a location that is out of range or already used.");
                }
            }

            _plan.Outputs.Add(output.Name, location);
            _outputs.Add(new GlslFragmentOutput(output.Name, DataType(output.Type), location, length));
        }
    }

    private List<GlslVarying> TransformFeedback()
    {
        var result = new List<GlslVarying>();
        var names = _options.TransformFeedbackVaryings;
        if (names.Count == 0)
        {
            return result;
        }

        bool separate = _options.SeparateTransformFeedback;
        if (separate && names.Count > 4)
        {
            throw new LinkError("Too many transform feedback varyings for separate attributes.");
        }

        var outputs = new Dictionary<string, GlslType>(StringComparer.Ordinal)
        {
            ["gl_Position"] = GlslType.Vector(GlslBasicType.Float, 4),
            ["gl_PointSize"] = GlslType.Float,
        };
        foreach (var output in Variables(_vertex, GlslStorage.Varying))
        {
            outputs.TryAdd(output.Name, output.Type);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (string name in names)
        {
            GlslType? type = null;
            if (!outputs.TryGetValue(name, out type) && name.EndsWith(']'))
            {
                int open = name.LastIndexOf('[');
                if (open > 0 && outputs.TryGetValue(name[..open], out var array) && array.IsArray
                    && int.TryParse(name.AsSpan(open + 1, name.Length - open - 2), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                    && index < array.Length)
                {
                    type = array.Element;
                }
            }

            if (type is null || !seen.Add(name))
            {
                throw new LinkError("'" + name + "' cannot be captured: it is not a vertex shader output, or it is named twice.");
            }

            var element = type.IsArray ? type.Element! : type;
            if (element.IsStruct)
            {
                throw new LinkError("'" + name + "' is a struct and cannot be captured.");
            }

            total += type.ComponentCount;
            if (separate ? type.ComponentCount > 4 : total > 64)
            {
                throw new LinkError("Transform feedback captures too many components.");
            }

            result.Add(new GlslVarying(name, DataType(element), type.IsArray ? type.Length : 1));
        }

        return result;
    }

    // ---- bindings -----------------------------------------------------------------------------

    private void Bind()
    {
        // Binding 0 is the default block; then one per block element, then a pair per sampler element.
        int binding = 1;
        foreach (var block in _blocks)
        {
            _plan.BlockBindings.Add(block.First.Name, binding);
            binding += Math.Max(1, block.First.ArraySize);
            if (binding > 128)
            {
                throw new LinkError("The program has too many uniform blocks.");
            }
        }

        foreach (var uniform in _uniforms)
        {
            if (uniform.Used == ShaderStages.None)
            {
                continue;
            }

            var variable = uniform.First;
            if (_types.Find(variable.Type) is not null)
            {
                _plan.MemberIndex.Add(variable.Name, _plan.Members.Count);
                _plan.Members.Add((variable.Name, variable.Type));
            }

            int samplers = GlslLowerer.SamplerCount(variable.Type);
            if (samplers > 0)
            {
                _plan.SamplerBindings.Add(variable.Name, binding);
                binding += 2 * samplers;
                if (binding > 128 + (2 * MaxSamplers))
                {
                    throw new LinkError("The program has too many samplers.");
                }
            }
        }

        if (_vertex.BuiltIns.Concat(_fragment.BuiltIns).Any(v => v.BuiltIn == GlslBuiltInVariable.DepthRange))
        {
            _plan.DepthRangeMember = _plan.Members.Count;
        }
    }

    private void CheckLimits()
    {
        int combined = 0;
        foreach (var (unit, stage) in Stages())
        {
            bool vertex = stage == ShaderStages.Vertex;
            long vectors = 0;
            long samplers = 0;
            foreach (var uniform in _uniforms)
            {
                if ((uniform.Used & stage) == 0)
                {
                    continue;
                }

                samplers += GlslLowerer.SamplerCount(uniform.First.Type);
                if (_types.Find(uniform.First.Type) is not null)
                {
                    vectors += (_types.Layout(uniform.First.Type, false).Size + 15) / 16;
                }
            }

            if (vectors > (vertex ? _limits.MaxVertexUniformVectors : _limits.MaxFragmentUniformVectors))
            {
                throw new LinkError("The " + (vertex ? "vertex" : "fragment") + " shader uses too many uniform vectors.");
            }

            if (samplers > (vertex ? _limits.MaxVertexTextureImageUnits : _limits.MaxTextureImageUnits))
            {
                throw new LinkError("The " + (vertex ? "vertex" : "fragment") + " shader uses too many samplers.");
            }

            combined += (int)samplers;
            int blocks = _blocks.Where(b => (b.Used & stage) != 0).Sum(b => Math.Max(1, b.First.ArraySize));
            if (blocks > (vertex ? _limits.MaxVertexUniformBlocks : _limits.MaxFragmentUniformBlocks))
            {
                throw new LinkError("The " + (vertex ? "vertex" : "fragment") + " shader uses too many uniform blocks.");
            }
        }

        if (combined > _limits.MaxCombinedTextureImageUnits)
        {
            throw new LinkError("The program uses too many samplers.");
        }
    }

    // ---- reflection ---------------------------------------------------------------------------

    private static GlslDataType DataType(GlslType type)
    {
        switch (type.Kind)
        {
            case GlslTypeKind.Array:
                return DataType(type.Element!);
            case GlslTypeKind.Scalar:
                return type.Basic switch
                {
                    GlslBasicType.Int => GlslDataType.Int,
                    GlslBasicType.UInt => GlslDataType.UInt,
                    GlslBasicType.Bool => GlslDataType.Bool,
                    _ => GlslDataType.Float,
                };
            case GlslTypeKind.Vector:
            {
                var two = type.Basic switch
                {
                    GlslBasicType.Int => GlslDataType.IntVec2,
                    GlslBasicType.UInt => GlslDataType.UIntVec2,
                    GlslBasicType.Bool => GlslDataType.BoolVec2,
                    _ => GlslDataType.FloatVec2,
                };
                return two + (type.Rows - 2);
            }

            case GlslTypeKind.Matrix:
                return (type.Columns, type.Rows) switch
                {
                    (2, 2) => GlslDataType.FloatMat2,
                    (3, 3) => GlslDataType.FloatMat3,
                    (4, 4) => GlslDataType.FloatMat4,
                    (2, 3) => GlslDataType.FloatMat2x3,
                    (2, 4) => GlslDataType.FloatMat2x4,
                    (3, 2) => GlslDataType.FloatMat3x2,
                    (3, 4) => GlslDataType.FloatMat3x4,
                    (4, 2) => GlslDataType.FloatMat4x2,
                    _ => GlslDataType.FloatMat4x3,
                };
            case GlslTypeKind.Sampler:
                return (type.Basic, type.Dimension, type.IsShadow) switch
                {
                    (GlslBasicType.Int, GlslSamplerDimension.Texture2D, _) => GlslDataType.IntSampler2D,
                    (GlslBasicType.Int, GlslSamplerDimension.Texture3D, _) => GlslDataType.IntSampler3D,
                    (GlslBasicType.Int, GlslSamplerDimension.Cube, _) => GlslDataType.IntSamplerCube,
                    (GlslBasicType.Int, _, _) => GlslDataType.IntSampler2DArray,
                    (GlslBasicType.UInt, GlslSamplerDimension.Texture2D, _) => GlslDataType.UIntSampler2D,
                    (GlslBasicType.UInt, GlslSamplerDimension.Texture3D, _) => GlslDataType.UIntSampler3D,
                    (GlslBasicType.UInt, GlslSamplerDimension.Cube, _) => GlslDataType.UIntSamplerCube,
                    (GlslBasicType.UInt, _, _) => GlslDataType.UIntSampler2DArray,
                    (_, GlslSamplerDimension.Texture2D, false) => GlslDataType.Sampler2D,
                    (_, GlslSamplerDimension.Texture2D, true) => GlslDataType.Sampler2DShadow,
                    (_, GlslSamplerDimension.Texture3D, _) => GlslDataType.Sampler3D,
                    (_, GlslSamplerDimension.Cube, false) => GlslDataType.SamplerCube,
                    (_, GlslSamplerDimension.Cube, true) => GlslDataType.SamplerCubeShadow,
                    (_, _, false) => GlslDataType.Sampler2DArray,
                    _ => GlslDataType.Sampler2DArrayShadow,
                };
            default:
                return GlslDataType.None;
        }
    }

    /// <summary>Lists what GL calls the active uniforms inside one variable: down to arrays of basic types.</summary>
    private void Describe(List<GlslUniform> into, string name, GlslType type, TypeLayout? layout, int offset, bool rowMajor,
        ShaderStages stages, string uniform, ref int sampler, int depth)
    {
        if (depth > 64 || into.Count >= MaxActiveUniforms)
        {
            throw new LinkError("The program has too many active uniforms.");
        }

        var element = type.IsArray ? type.Element! : type;
        if (element.IsStruct)
        {
            int length = type.IsArray ? type.Length : 1;
            for (int i = 0; i < length; i++)
            {
                string prefix = type.IsArray ? name + "[" + i.ToString(CultureInfo.InvariantCulture) + "]" : name;
                var held = type.IsArray ? layout?.Element : layout;
                int start = offset + (i * (layout?.ArrayStride ?? 0));
                var declaration = element.Struct!;
                for (int f = 0; f < declaration.Fields.Count; f++)
                {
                    var field = declaration.Fields[f];
                    int at = _types.ValueField(declaration, f);
                    var member = at >= 0 ? held!.Members[at] : null;
                    Describe(into, prefix + "." + field.Name, field.Type, member?.Layout, start + (member?.Offset ?? 0), rowMajor,
                        stages, uniform, ref sampler, depth + 1);
                }
            }

            return;
        }

        string reported = type.IsArray ? name + "[0]" : name;
        var described = new GlslUniform
        {
            Name = reported,
            Type = DataType(element),
            ArraySize = type.IsArray ? type.Length : 1,
            IsArray = type.IsArray,
            Stages = stages,
        };
        if (element.IsSampler)
        {
            var slots = new GlslSamplerSlot[described.ArraySize];
            int first = _plan.SamplerBindings[uniform];
            for (int i = 0; i < slots.Length; i++, sampler++)
            {
                slots[i] = new GlslSamplerSlot(first + (2 * sampler), first + (2 * sampler) + 1);
            }

            into.Add(described with { SamplerIndex = _samplers.Count });
            _samplers.Add(new GlslSampler(reported, described.Type, slots, stages));
            return;
        }

        var item = type.IsArray ? layout!.Element! : layout!;
        into.Add(described with
        {
            Offset = offset,
            ArrayStride = type.IsArray ? layout!.ArrayStride : 0,
            MatrixStride = item.MatrixStride,
            RowMajor = element.IsMatrix && rowMajor,
        });
    }

    private (GlslDefaultBlock Block, List<GlslInternal> Internals) DescribeDefaultBlock()
    {
        // The same offsets the lowering gives the block: the members in order, then the internal values.
        var fields = new List<(StructField, GlslType, bool)>();
        foreach (var (name, type) in _plan.Members)
        {
            fields.Add((new StructField(name, _types.Of(type)), type, false));
        }

        if (_plan.DepthRangeMember >= 0)
        {
            var float3 = GlslType.Vector(GlslBasicType.Float, 3);
            fields.Add((new StructField("gl_DepthRange", _types.Of(float3)), float3, false));
        }

        var layout = fields.Count == 0 ? null : _types.Block(new StructType("Uniforms"), fields);
        var stages = ShaderStages.None;
        foreach (var uniform in _uniforms)
        {
            if (uniform.Used == ShaderStages.None)
            {
                continue;
            }

            var variable = uniform.First;
            var member = _plan.MemberIndex.TryGetValue(variable.Name, out int at) ? layout!.Members[at] : null;
            if (member is not null)
            {
                stages |= uniform.Used;
            }

            int sampler = 0;
            Describe(_active, variable.Name, variable.Type, member?.Layout, member?.Offset ?? 0, false, uniform.Used, variable.Name, ref sampler, 0);
        }

        var internals = new List<GlslInternal>();
        if (_plan.DepthRangeMember >= 0)
        {
            internals.Add(new GlslInternal(GlslInternalValue.DepthRange, layout!.Members[_plan.DepthRangeMember].Offset));
            stages = ShaderStages.Vertex | ShaderStages.Pixel;
        }

        return (new GlslDefaultBlock(0, layout?.Size ?? 0, layout is null ? ShaderStages.None : stages), internals);
    }

    private List<GlslUniformBlock> DescribeBlocks()
    {
        var result = new List<GlslUniformBlock>();
        foreach (var block in _blocks)
        {
            var declared = block.First;
            var (_, layout) = _types.UniformBlock(declared);
            if (layout.Size > _limits.MaxUniformBlockSize)
            {
                throw new LinkError("Uniform block '" + declared.Name + "' is larger than " + _limits.MaxUniformBlockSize + " bytes.");
            }

            var members = new List<GlslUniform>();
            string prefix = declared.InstanceName.Length == 0 ? "" : declared.Name + ".";
            for (int i = 0; i < declared.Members.Count; i++)
            {
                var member = declared.Members[i];
                int sampler = 0;
                Describe(members, prefix + member.Name, member.Type, layout.Members[i].Layout, layout.Members[i].Offset,
                    member.RowMajor, block.Used, "", ref sampler, 0);
            }

            int binding = _plan.BlockBindings[declared.Name];
            if (declared.ArraySize == 0)
            {
                result.Add(new GlslUniformBlock(declared.Name, binding, layout.Size, members, block.Used));
                continue;
            }

            for (int i = 0; i < declared.ArraySize; i++)
            {
                string name = new StringBuilder(declared.Name).Append('[').Append(i.ToString(CultureInfo.InvariantCulture)).Append(']').ToString();
                result.Add(new GlslUniformBlock(name, binding + i, layout.Size, members, block.Used));
            }
        }

        return result;
    }
}
