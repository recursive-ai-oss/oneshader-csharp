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
}
