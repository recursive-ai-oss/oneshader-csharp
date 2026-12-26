using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OneShader.Glsl;
using Xunit;

namespace OneShader.Tests;

/// <summary>Linking WebGL shaders: what the reflection says, why programs are refused, and that the SPIR-V is valid.</summary>
public class GlslLinkTests
{
    private const string Vertex = """
        attribute vec3 position;
        attribute mat2 turn;
        attribute float unused;
        uniform mat4 model;
        varying vec2 uv;
        void main() { uv = turn * position.xy; gl_Position = model * vec4(position, 1.0); }
        """;

    private const string Fragment = """
        precision mediump float;
        struct Material { vec3 color; float shine; };
        uniform Material materials[2];
        uniform float weights[3];
        uniform sampler2D maps[2];
        uniform vec4 never;
        varying vec2 uv;
        void main()
        {
            gl_FragColor = vec4(materials[1].color * weights[2], materials[0].shine) * texture2D(maps[1], uv);
        }
        """;

    private static GlslShader Compile(string source, ShaderStage stage, GlslOptions? options = null)
    {
        var shader = GlslCompiler.Compile(source, stage, options ?? new GlslOptions { WebGlVersion = 2 }, TestContext.Current.CancellationToken);
        Assert.True(shader.Success, shader.InfoLog);
        return shader;
    }

    private static GlslProgram Link(string vertex, string fragment, GlslLinkOptions? options = null) =>
        GlslProgram.Link(Compile(vertex, ShaderStage.Vertex), Compile(fragment, ShaderStage.Pixel), options, TestContext.Current.CancellationToken);

    private static void Validate(GlslProgram program)
    {
        string? val = Oracles.Find("spirv-val");
        Assert.SkipUnless(val is not null, "spirv-val is not installed");
        var dir = Directory.CreateTempSubdirectory("osh-glsl-");
        try
        {
            foreach (var (name, bytes) in new[] { ("vertex", program.VertexSpirv), ("fragment", program.FragmentSpirv) })
            {
                string file = Path.Combine(dir.FullName, name + ".spv");
                File.WriteAllBytes(file, bytes.ToArray());
                var (code, output) = Oracles.Run(val!, ["--target-env", "vulkan1.2", file], dir.FullName);
                Assert.True(code == 0, name + ": " + output);
            }
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void TheReflectionNamesWhatIsActive()
    {
        var program = Link(Vertex, Fragment, new GlslLinkOptions { AttributeLocations = new Dictionary<string, int> { ["turn"] = 0 } });
        Assert.True(program.Success, program.InfoLog);
        Validate(program);
        Assert.Equal([("position", GlslDataType.FloatVec3, 2), ("turn", GlslDataType.FloatMat2, 0)],
            program.Attributes.Select(a => (a.Name, a.Type, a.Location)));
        Assert.Equal(
            ["model", "materials[0].color", "materials[0].shine", "materials[1].color", "materials[1].shine", "weights[0]", "maps[0]"],
            program.Uniforms.Select(u => u.Name));
        var weights = program.Uniforms.Single(u => u.Name == "weights[0]");
        Assert.Equal((3, 16), (weights.ArraySize, weights.ArrayStride));
        Assert.Equal((64, 76, 80), (Offset(program, "materials[0].color"), Offset(program, "materials[0].shine"), Offset(program, "materials[1].color")));
        var maps = Assert.Single(program.Samplers);
        Assert.Equal(2, maps.Slots.Count);
        Assert.Equal("gl_FragColor", Assert.Single(program.FragmentOutputs).Name);

        var again = Link(Vertex, Fragment, new GlslLinkOptions { AttributeLocations = new Dictionary<string, int> { ["turn"] = 0 } });
        Assert.Equal(program.VertexSpirv.ToArray(), again.VertexSpirv.ToArray());
        Assert.Equal(program.FragmentSpirv.ToArray(), again.FragmentSpirv.ToArray());
    }

    private static int Offset(GlslProgram program, string name) => program.Uniforms.Single(u => u.Name == name).Offset;

    [Theory]
    [InlineData("varying vec3 uv; void main() { uv = vec3(0.0); gl_Position = vec4(0.0); }", "different types")]
    [InlineData("void main() { gl_Position = vec4(0.0); }", "does not declare")]
    [InlineData("uniform float weights[2]; varying vec2 uv; void main() { uv = vec2(0.0); gl_Position = vec4(weights[0]); }", "weights")]
    public void ProgramsThatDoNotFitTogetherSayWhy(string vertex, string expected)
    {
        var program = Link(vertex, Fragment);
        Assert.False(program.Success);
        Assert.Contains(expected, program.InfoLog, StringComparison.Ordinal);
        Assert.True(program.VertexSpirv.IsEmpty);
    }

    [Fact]
    public void EveryStageInputBuiltInAndDynamicIndexGivesValidSpirv()
    {
        var program = Link(
            """
            #version 300 es
            in vec4 position;
            out vec3 colors[2];
            flat out ivec2 ids;
            struct Varying { vec2 a; mat2 b; };
            out Varying data;
            uniform Block { mat4 items[4]; } blocks[2];
            void main()
            {
                gl_Position = blocks[1].items[gl_VertexID] * position;
                gl_PointSize = 3.0;
                ids = ivec2(gl_VertexID, gl_InstanceID);
                colors[0] = position.xyz;
                colors[1][ids.y] = gl_DepthRange.diff;
                data = Varying(position.xy, mat2(position));
            }
            """,
            """
            #version 300 es
            precision highp float;
            precision highp int;
            in vec3 colors[2];
            flat in ivec2 ids;
            struct Varying { vec2 a; mat2 b; };
            in Varying data;
            uniform highp sampler2DShadow depth;
            uniform highp usampler3D volume;
            uniform samplerCube sky;
            uniform highp sampler2DArray layers;
            layout(location = 1) out vec4 second;
            layout(location = 0) out vec4 first;
            void main()
            {
                float lit = texture(depth, colors[1]) + textureProj(depth, vec4(colors[0], 1.0));
                uvec4 v = texture(volume, colors[0]);
                first = textureGrad(sky, colors[0], dFdx(colors[0]), dFdy(colors[0])) + textureLod(layers, colors[1], 1.0) + vec4(v) * lit;
                second = vec4(gl_FrontFacing, gl_PointCoord, gl_FragCoord.w) + data.b[ids.x].xyxy + texture(layers, colors[0], 1.0);
                if (first.a < 0.0) discard;
                gl_FragDepth = second.x;
            }
            """);
        Assert.True(program.Success, program.InfoLog);
        Validate(program);
        Assert.Equal(["Block[0]", "Block[1]"], program.UniformBlocks.Select(b => b.Name));
        Assert.Equal(4, program.Samplers.Count);
        Assert.Equal(GlslInternalValue.DepthRange, Assert.Single(program.Internals).Value);
    }

    [Fact]
    public void ACallTreeThatDoublesAtEveryLevelStaysSmall()
    {
        var source = new System.Text.StringBuilder("precision mediump float; uniform float x; float f0(float a) { return a + x; }\n");
        for (int i = 1; i <= 40; i++)
        {
            source.Append(System.Globalization.CultureInfo.InvariantCulture, $"float f{i}(float a) {{ return f{i - 1}(a) + f{i - 1}(a * x); }}\n");
        }

        source.Append("void main() { gl_FragColor = vec4(f40(x)); }");
        var program = Link("void main() { gl_Position = vec4(0.0); }", source.ToString());
        Assert.True(program.Success, program.InfoLog);
        Assert.True(program.FragmentSpirv.Length < 4_000_000, program.FragmentSpirv.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Validate(program);
    }

    [Fact]
    public void BadInputGivesLogsAndNeverAnException()
    {
        var random = new Random(1);
        string source = Vertex + Fragment;
        for (int i = 0; i < 400; i++)
        {
            var text = source.ToCharArray();
            for (int n = random.Next(1, 8); n > 0; n--)
            {
                const string Odd = "{}()[];=.,*+-#0x\n\\\"é ";
                text[random.Next(text.Length)] = Odd[random.Next(Odd.Length)];
            }

            string broken = new(text, 0, random.Next(text.Length));
            foreach (var stage in (ShaderStage[])[ShaderStage.Vertex, ShaderStage.Pixel])
            {
                var shader = GlslCompiler.Compile(broken, stage, null, TestContext.Current.CancellationToken);
                Assert.True(shader.Success || shader.InfoLog.Length > 0);
                Assert.DoesNotContain("internal compiler error", shader.InfoLog, StringComparison.Ordinal);
            }
        }
    }

    // ---- modules stay valid ------------------------------------------------------------------------

    /// <summary>Shapes of control flow and declarations that once gave modules SPIR-V does not allow.</summary>
    [Theory]
    [InlineData("invariant gl_FragColor; invariant gl_FragData; void main() { gl_FragColor = vec4(1.0); }")]
    [InlineData("invariant gl_FragColor; invariant gl_FragData; void main() { gl_FragData[0] = vec4(1.0); }")]
    [InlineData("invariant gl_FragColor; invariant gl_FragData; void main() {}")]
    public void OnlyTheColorOutputInUseIsDeclared(string fragment)
    {
        var program = Link("void main() { gl_Position = vec4(0.0); }", "precision mediump float;\n" + fragment);
        Assert.True(program.Success, program.InfoLog);
        Validate(program);
    }

    [Theory]
    [InlineData("do { } while (false);")]
    [InlineData("do { if (n > 0) continue; x += 1.0; } while (false);")]
    [InlineData("do { do { if (n > 0) break; do { continue; } while (false); } while (false); } while (false);")]
    [InlineData("for (int i = 0; i < 3; f()) { i++; }")]
    [InlineData("int i = 0; do { i++; } while (g() && i < 3);")]
    [InlineData("for (int k = 0; k < 2; k++) { int i = 0; do { if (i > n) continue; if (n > 5) break; } while (++i < 3 && g()); }")]
    [InlineData("for (int i = 0; i < 3; f(), i++) { switch (n) { case 0: continue; default: break; } }")]
    [InlineData("for (int i = 0; i < 3; spin()) { i++; }")]
    [InlineData("for (int i = 0; i < 3; pick()) { i++; } int j = 0; do { j++; } while (pick() > 0.0 && j < 2);")]
    public void LoopsGiveValidSpirv(string loop)
    {
        var program = Link(
            "#version 300 es\nvoid main() { gl_Position = vec4(0.0); }",
            "#version 300 es\nprecision mediump float;\nuniform float u; uniform int n; out vec4 color; float x;\n"
            + "float f() { if (u > 0.0) discard; return 1.0; }\nbool g() { return f() > 0.0 && u < 0.0; }\n"
            + "float spin() { if (u > 0.0) { for (;;) { } } return 1.0; }\n"
            + "float pick() { switch (n) { case 0: return 1.0; default: if (u > 0.0) return 2.0; else return 3.0; } }\n"
            + "void main() { " + loop + " color = vec4(x); }");
        Assert.True(program.Success, program.InfoLog);
        Validate(program);
    }

    // ---- varying packing -----------------------------------------------------------------------

    /// <summary>A program whose fragment shader reads every one of the varyings.</summary>
    private static GlslProgram LinkVaryings(int version, IReadOnlyList<(string Type, int Count)> declarations, string? builtIn = null)
    {
        var declared = new List<(string Qualifier, string Name)>();
        var reads = new System.Text.StringBuilder();
        var writes = new System.Text.StringBuilder();
        foreach (var (type, count) in declarations)
        {
            // "vec2[3]" is an array, "flat ivec2" has a qualifier.
            int space = type.IndexOf(' ', StringComparison.Ordinal) + 1;
            int open = type.IndexOf('[', StringComparison.Ordinal);
            string basic = open < 0 ? type[space..] : type[space..open];
            string suffix = open < 0 ? "" : type[open..];
            for (int i = 0; i < count; i++)
            {
                string name = "v" + declared.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                declared.Add((type[..space], basic + " " + name + suffix + ";\n"));
                string element = suffix.Length == 0 ? name : name + "[0]";
                string first = basic.StartsWith("mat", StringComparison.Ordinal) ? "[0].x" : basic.Contains("vec", StringComparison.Ordinal) ? ".x" : "";
                reads.Append("sum += float(").Append(element).Append(first).Append(");\n");
                writes.Append(element).Append(" = ").Append(basic).Append("(1);\n");
            }
        }

        string Declare(string direction) => string.Concat(declared.Select(d => d.Qualifier + direction + " " + d.Name));
        string use = builtIn is null ? "" : "sum += " + builtIn + ";\n";
        return version == 100
            ? Link("attribute vec4 p;\n" + Declare("varying") + "void main() {\n" + writes + "gl_Position = p; }",
                "precision mediump float;\n" + Declare("varying") + "void main() { float sum = 0.0;\n" + reads + use + "gl_FragColor = vec4(sum); }")
            : Link("#version 300 es\nin vec4 p;\n" + Declare("out") + "void main() {\n" + writes + "gl_Position = p; }",
                "#version 300 es\nprecision mediump float;\nprecision mediump int;\n" + Declare("in")
                + "out vec4 color;\nvoid main() { float sum = 0.0;\n" + reads + use + "color = vec4(sum); }");
    }

    /// <summary>The highest location either module decorates a variable with, attributes and outputs aside.</summary>
    private static int HighestLocation(ReadOnlyMemory<byte> spirv)
    {
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(spirv.Span);
        int highest = -1;
        for (int i = 5; i < words.Length; i += (int)(words[i] >> 16))
        {
            if ((words[i] & 0xFFFF) == 71 && words[i + 2] == 30)
            {
                highest = Math.Max(highest, (int)words[i + 3]);
            }
        }

        return highest;
    }

    [Theory]
    [InlineData("float", 120)]
    [InlineData("vec2", 60)]
    [InlineData("vec3", 30)]
    [InlineData("vec4", 30)]
    [InlineData("mat2", 15)]
    [InlineData("mat3", 10)]
    [InlineData("mat4", 7)]
    [InlineData("float[30]", 4)]
    [InlineData("vec2[30]", 2)]
    public void AsManyVaryingsAsPackLinkAndOneMoreDoesNot(string type, int most)
    {
        var fits = LinkVaryings(100, [(type, most)]);
        Assert.True(fits.Success, fits.InfoLog);
        Validate(fits);
        Assert.InRange(HighestLocation(fits.FragmentSpirv), 0, 29);

        var over = LinkVaryings(100, [(type, most + 1)]);
        Assert.False(over.Success);
        Assert.Contains("more than 30 vectors", over.InfoLog, StringComparison.Ordinal);
        Assert.True(over.VertexSpirv.IsEmpty);
    }

    [Theory]
    [InlineData("float[31]")]
    [InlineData("vec4[31]")]
    [InlineData("mat4[8]")]
    [InlineData("float[4000]")]
    public void AVaryingLargerThanTheGridDoesNotLink(string type)
    {
        var program = LinkVaryings(100, [(type, 1)]);
        Assert.False(program.Success);
        Assert.NotEmpty(program.InfoLog);
    }

    [Fact]
    public void FlatAndSmoothValuesDoNotShareALocation()
    {
        // 29 rows of vec3 leave their fourth column and one row: 33 floats, of one kind each row.
        var fits = LinkVaryings(300, [("vec3", 29), ("float", 29), ("flat int", 4)]);
        Assert.True(fits.Success, fits.InfoLog);
        Validate(fits);
        Assert.Equal(29, HighestLocation(fits.VertexSpirv));

        var mixed = LinkVaryings(300, [("vec4", 29), ("float", 3), ("flat int", 1)]);
        Assert.False(mixed.Success);
        var together = LinkVaryings(300, [("vec4", 29), ("float", 2), ("centroid float", 2)]);
        Assert.True(together.Success, together.InfoLog);
        Validate(together);
    }

    [Fact]
    public void OnlyWhatTheFragmentShaderReadsTakesRoom()
    {
        const string Declarations = "varying float big[1000]; varying vec4 rows[30]; varying vec4 silent;\n";
        var program = Link(
            "attribute vec4 p;\n" + Declarations + "void main() { big[0] = 1.0; rows[0] = p; gl_Position = p; }",
            "precision mediump float;\n" + Declarations + "void main() { gl_FragColor = rows[29] + silent; }");
        Assert.True(program.Success, program.InfoLog);
        Validate(program);
    }

    [Fact]
    public void TheBuiltInInputsThatAreReadCount()
    {
        Assert.True(LinkVaryings(100, [("vec4", 29)], "gl_FragCoord.x").Success);
        Assert.False(LinkVaryings(100, [("vec4", 30)], "gl_FragCoord.x").Success);
        Assert.True(LinkVaryings(100, [("vec4", 29), ("float", 3)], "float(gl_FrontFacing)").Success);
        Assert.False(LinkVaryings(100, [("vec4", 29), ("float", 4)], "float(gl_FrontFacing)").Success);
    }

    /// <summary>The example of GLSL ES 3.00 section 11, in a grid of 16 rows.</summary>
    [Fact]
    public void TheSpecificationsExamplePacksAsShown()
    {
        var items = new List<GlslVaryingPacker.Item>();
        long capacity = 64;
        var vec2 = GlslType.Vector(GlslBasicType.Float, 2);
        foreach (var (name, type) in new (string, GlslType)[]
        {
            ("a", GlslType.Vector(GlslBasicType.Float, 4)), ("b", GlslType.Matrix(3, 3)), ("c", GlslType.Matrix(2, 3)),
            ("d", GlslType.ArrayOf(vec2, 6)), ("e", GlslType.ArrayOf(vec2, 4)), ("f", vec2),
            ("g", GlslType.ArrayOf(GlslType.Float, 3)), ("h", GlslType.ArrayOf(GlslType.Float, 2)), ("i", GlslType.Float),
        })
        {
            Assert.True(GlslVaryingPacker.Flatten(type, name, false, false, items, ref capacity));
        }

        Assert.Null(GlslVaryingPacker.Pack(items, 16));
        Assert.Equal(
            [("a", 0, 0), ("b", 1, 0), ("c", 4, 0), ("d", 7, 0), ("e", 12, 2), ("f", 13, 0), ("g", 7, 2), ("h", 14, 0), ("i", 14, 1)],
            items.Select(v => (v.Name, v.Row, v.Column)));
    }
}

