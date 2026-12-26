using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OneShader.Glsl;
using Xunit;

namespace OneShader.ParityTests;

/// <summary>
/// WebGL shaders compiled, linked and drawn on a Vulkan device with the validation layer: one triangle over the whole target.
/// Most shaders check their own results and draw green, or the number of the first failed check in red.
/// </summary>
public class GlslDrawTests
{
    private const int Size = 8;

    private const string Vertex100 = """
        attribute vec2 position;
        varying vec2 uv;
        void main() { uv = position * 0.5 + 0.5; gl_Position = vec4(position, 0.0, 1.0); }
        """;

    private const string Vertex300 = """
        #version 300 es
        in vec2 position;
        out vec2 uv;
        void main() { uv = position * 0.5 + 0.5; gl_Position = vec4(position, 0.0, 1.0); }
        """;

    private sealed record Texture(int Width, int Height, string Generator);

    private static GlslProgram Build(string vertex, string fragment, GlslOptions? options = null)
    {
        var token = TestContext.Current.CancellationToken;
        options ??= new GlslOptions { WebGlVersion = 2 };
        var v = GlslCompiler.Compile(vertex, global::OneShader.ShaderStage.Vertex, options, token);
        Assert.True(v.Success, v.InfoLog);
        var f = GlslCompiler.Compile(fragment, global::OneShader.ShaderStage.Pixel, options, token);
        Assert.True(f.Success, f.InfoLog);
        var program = GlslProgram.Link(v, f, null, token);
        Assert.True(program.Success, program.InfoLog);
        return program;
    }

    /// <summary>Writes the values of a uniform (32-bit words, matrices column by column) where the reflection puts it.</summary>
    private static void Write(byte[] block, GlslUniform uniform, uint[] words)
    {
        (int columns, int rows) = uniform.Type switch
        {
            GlslDataType.Float or GlslDataType.Int or GlslDataType.UInt or GlslDataType.Bool => (1, 1),
            GlslDataType.FloatVec2 or GlslDataType.IntVec2 or GlslDataType.UIntVec2 => (1, 2),
            GlslDataType.FloatVec3 or GlslDataType.IntVec3 => (1, 3),
            GlslDataType.FloatVec4 or GlslDataType.IntVec4 or GlslDataType.UIntVec4 => (1, 4),
            GlslDataType.FloatMat2 => (2, 2),
            GlslDataType.FloatMat3 => (3, 3),
            GlslDataType.FloatMat4 => (4, 4),
            GlslDataType.FloatMat3x2 => (3, 2),
            _ => throw new NotSupportedException(uniform.Type.ToString()),
        };
        int at = 0;
        for (int element = 0; element < uniform.ArraySize && at < words.Length; element++)
        {
            for (int column = 0; column < columns; column++)
            {
                for (int row = 0; row < rows; row++)
                {
                    int offset = uniform.Offset + (element * uniform.ArrayStride)
                        + (uniform.RowMajor ? (row * uniform.MatrixStride) + (column * 4) : (column * uniform.MatrixStride) + (row * 4));
                    BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(offset), words[at++]);
                }
            }
        }
    }

    private static uint[] F(params float[] values) => values.Select(BitConverter.SingleToUInt32Bits).ToArray();

    private static uint[] I(params int[] values) => values.Select(v => (uint)v).ToArray();

    private static ResourceDecl Buffer(int binding, byte[] bytes) => new()
    {
        Kind = ResourceKind.Uniform,
        Binding = binding,
        SizeBytes = bytes.Length,
        Data = string.Join(' ', Enumerable.Range(0, bytes.Length / 4)
            .Select(i => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4)).ToString(CultureInfo.InvariantCulture) + "u")),
    };

    private static byte[] Draw(GlslProgram program, Dictionary<string, uint[]>? uniforms = null, Texture[]? textures = null)
    {
        var ctx = Gpu.RequireOrSkip();
        var model = new CaseModel
        {
            Name = "glsl",
            Graphics = new GraphicsDecl { VertexEntry = "main", PixelEntry = "main", Width = Size, Height = Size, Count = 3 },
        };
        var position = Assert.Single(program.Attributes);
        model.Graphics.VertexBuffers.Add(new VertexBufferDecl(0, 8, "-1.0 -1.0 3.0 -1.0 -1.0 3.0"));
        model.Graphics.Attributes.Add(new VertexInputAttr(position.Location, VertexFormat.Float2, 0, 0));

        if (program.DefaultBlock.Size > 0)
        {
            var bytes = new byte[(program.DefaultBlock.Size + 15) & ~15];
            foreach (var uniform in program.Uniforms.Where(u => u.Offset >= 0))
            {
                if (uniforms is not null && uniforms.TryGetValue(uniform.Name, out var words))
                {
                    Write(bytes, uniform, words);
                }
            }

            foreach (var value in program.Internals)
            {
                F(0.25f, 0.75f, 0.5f).Select((w, i) => (w, i)).ToList()
                    .ForEach(p => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(value.Offset + (p.i * 4)), p.w));
            }

            model.Resources.Add(Buffer(program.DefaultBlock.Binding, bytes));
        }

        foreach (var block in program.UniformBlocks)
        {
            var bytes = new byte[(block.DataSize + 15) & ~15];
            foreach (var member in block.Members)
            {
                if (uniforms is not null && uniforms.TryGetValue(member.Name, out var words))
                {
                    Write(bytes, member, words);
                }
            }

            model.Resources.Add(Buffer(block.Binding, bytes));
        }

        int unit = 0;
        foreach (var sampler in program.Samplers)
        {
            foreach (var slot in sampler.Slots)
            {
                var texture = textures![unit++];
                model.Resources.Add(new ResourceDecl
                {
                    Kind = ResourceKind.Texture,
                    Binding = slot.TextureBinding,
                    Width = texture.Width,
                    Height = texture.Height,
                    Format = PixelFormat.Rgba8,
                    Generator = texture.Generator,
                });
                model.Resources.Add(new ResourceDecl { Kind = ResourceKind.Sampler, Binding = slot.SamplerBinding });
            }
        }

        var result = VkRunner.Run(ctx, model, CaseData.Build(model),
            (_, stage) => (stage == ShaderStage.Vertex ? program.VertexSpirv : program.FragmentSpirv).ToArray(), yUp: true);
        Assert.Empty(result.ValidationMessages);
        return result.Get("target").Bytes;
    }

    private static void AssertEveryPixel(byte[] pixels, params byte[] expected)
    {
        for (int i = 0; i < Size * Size; i++)
        {
            var actual = pixels.AsSpan(i * 4, 4).ToArray();
            Assert.True(actual.SequenceEqual(expected), "pixel " + i + " is " + string.Join(',', actual) + ", expected " + string.Join(',', expected));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATexturedTriangleIsDrawn(bool es3)
    {
        string fragment = es3
            ? """
              #version 300 es
              precision mediump float;
              in vec2 uv;
              uniform sampler2D image;
              layout(std140) uniform Tint { vec4 tint; };
              out vec4 color;
              void main() { color = texture(image, uv) * tint; }
              """
            : """
              precision mediump float;
              varying vec2 uv;
              uniform sampler2D image;
              uniform vec4 tint;
              void main() { gl_FragColor = texture2D(image, uv) * tint; }
              """;
        var program = Build(es3 ? Vertex300 : Vertex100, fragment);
        var pixels = Draw(program, new() { ["tint"] = F(1, 0, 1, 1) }, [new Texture(4, 4, "solid(1,1,0.2,1)")]);
        AssertEveryPixel(pixels, 255, 0, 51, 255);
    }

    [Fact]
    public void GlClipSpaceBottomIsTheFirstRow()
    {
        var program = Build(
            "attribute vec2 position; void main() { gl_Position = vec4(position.x, position.y * 0.25 - 0.75, 0.0, 1.0); }",
            "void main() { gl_FragColor = vec4(1.0); }");
        var pixels = Draw(program);

        // The triangle covers clip y from -1 to 0 of GL: the low rows of the target.
        Assert.Equal(255, pixels[0]);
        Assert.Equal(0, pixels[(Size - 1) * Size * 4]);
    }

    private const string Check = """
        int failed = 0;
        void check(bool good, int number) { if (!good && failed == 0) failed = number; }
        bool near(float a, float b) { return abs(a - b) < 0.001; }
        """;

    private static string Fragment300(string declarations, string body) =>
        "#version 300 es\nprecision highp float;\nprecision highp int;\nin vec2 uv;\nout vec4 color;\n" + Check + "\n" + declarations
        + "\nvoid main() {\n" + body + "\ncolor = failed == 0 ? vec4(0.0, 1.0, 0.0, 1.0) : vec4(float(failed) / 255.0, 0.0, 0.0, 1.0);\n}\n";

    private static void AssertPasses(string fragment, Dictionary<string, uint[]>? uniforms = null, Texture[]? textures = null) =>
        AssertEveryPixel(Draw(Build(Vertex300, fragment), uniforms, textures), 0, 255, 0, 255);

    [Fact]
    public void UniformsArriveWhereTheReflectionPutsThem()
    {
        var fragment = Fragment300(
            """
            struct Light { float power; vec2 ends[2]; mat2 turn; bool on; };
            uniform Light light[2];
            uniform float steps[3];
            uniform mat3x2 wide;
            uniform mat3 basis;
            uniform ivec3 counts;
            uniform int far;
            layout(std140) uniform Frame { vec3 eye; float zoom; mat4 view; vec2 list[2]; layout(row_major) mat3x2 rows; } frame;
            """,
            """
            check(light[1].power == 7.0 && light[1].ends[1] == vec2(3.0, 4.0), 1);
            check(light[1].turn[1] == vec2(5.0, 6.0) && light[1].on && !light[0].on, 2);
            check(steps[0] == 1.0 && steps[2] == 3.0, 3);
            check(wide[2] == vec2(5.0, 6.0) && wide[0][1] == 2.0, 4);
            check(basis[1] == vec3(4.0, 5.0, 6.0) && counts == ivec3(1, -2, 3), 5);
            check(frame.eye == vec3(1.0, 2.0, 3.0) && frame.zoom == 4.0, 6);
            check(frame.view[3] == vec4(13.0, 14.0, 15.0, 16.0) && frame.list[1] == vec2(8.0, 9.0), 7);
            check(frame.rows[2] == vec2(5.0, 6.0) && frame.rows[1][0] == 3.0, 8);
            check(steps[far] == 3.0 && steps[-far] == 3.0 && basis[far].z == 9.0 && counts[far] == 3, 9);
            Light copy = light[1];
            check(copy == light[1] && copy != light[0], 10);
            check(gl_DepthRange.near == 0.25 && gl_DepthRange.far == 0.75 && gl_DepthRange.diff == 0.5, 11);
            """);
        var values = new Dictionary<string, uint[]>
        {
            ["light[1].power"] = F(7),
            ["light[1].ends[0]"] = F(1, 2, 3, 4),
            ["light[1].turn"] = F(3, 4, 5, 6),
            ["light[1].on"] = I(1),
            ["steps[0]"] = F(1, 2, 3),
            ["wide"] = F(1, 2, 3, 4, 5, 6),
            ["basis"] = F(1, 2, 3, 4, 5, 6, 7, 8, 9),
            ["counts"] = I(1, -2, 3),
            ["far"] = I(100),
            ["Frame.eye"] = F(1, 2, 3),
            ["Frame.zoom"] = F(4),
            ["Frame.view"] = F(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16),
            ["Frame.list[0]"] = F(6, 7, 8, 9),
            ["Frame.rows"] = F(1, 2, 3, 4, 5, 6),
        };
        AssertPasses(fragment, values);
    }

    [Fact]
    public void StatementsAndFunctionsDoWhatTheyShould()
    {
        AssertPasses(Fragment300(
            """
            uniform int zero;
            uniform int one;
            struct Pair { int a; float b; };
            Pair make(int a) { return Pair(a, float(a) * 2.0); }
            void split(float x, out float low, inout float total) { low = floor(x); total += x - low; }
            int find(int limit) { for (int i = 0; i < 100; i++) { if (i == limit) return i * 2; } return -1; }
            int pick(int v)
            {
                int r = 0;
                switch (v)
                {
                    case 0: r += 1;
                    case 1: r += 10; break;
                    default: r += 100;
                    case 3: r += 1000; break;
                    case 4: return 7;
                }
                return r;
            }
            """,
            """
            int sum = 0;
            for (int i = 0; i < 10; i++) { if (i == 2) continue; if (i == 6) break; sum += i; }
            check(sum == 13, 1);
            int n = zero; while (n < 5) n += one;
            check(n == 5, 2);
            int m = zero; do { m++; } while (m < zero);
            check(m == 1, 3);
            check(pick(zero) == 11 && pick(one) == 10, 4);
            check(pick(2) == 1100 && pick(3) == 1000 && pick(one * 4) == 7, 5);
            int skipped = 0;
            for (int i = 0; i < 4; i++) { switch (i) { case 1: continue; case 2: break; default: skipped += 100; } skipped++; }
            check(skipped == 203, 6);
            Pair p = make(3);
            check(p.a == 3 && p.b == 6.0 && p == Pair(3, 6.0), 7);
            float low; float total = 1.0; split(2.5 * float(one), low, total);
            check(low == 2.0 && total == 1.5, 8);
            check(find(4) == 8, 9);
            int list[4] = int[4](1, 2, 3, 4);
            list[one + 1] = 9;
            check(list == int[4](1, 2, 9, 4) && list[zero + 7] == 4, 10);
            const vec3 table[3] = vec3[3](vec3(1.0), vec3(2.0), vec3(3.0));
            check(table[one].y == 2.0, 11);
            int side = 0;
            bool both = zero == 1 && side++ == 0;
            bool either = one == 1 || side++ == 0;
            check(!both && either && side == 0, 12);
            int k = one > 0 ? side++ : side--;
            check(k == 0 && side == 1, 13);
            int fresh; vec4 empty;
            check(fresh == 0 && empty == vec4(0.0), 14);
            switch (one) { case 0: int kept = 5; check(kept == 5, 15); break; case 1: check(kept == 0, 16); kept = 2; break; }
            """), new() { ["one"] = I(1) });
    }

    [Fact]
    public void OperatorsAndBuiltInFunctionsGiveGlslResults()
    {
        AssertPasses(Fragment300(
            """
            uniform int zero;
            uniform int one;
            uniform float unit;
            """,
            """
            int i = 17 * one;
            check(i / 5 == 3 && i % 5 == 2 && (-i) / 5 == -3, 1);
            int q = i / zero; int r = i % zero; int big = (-2147483647 - one) / (zero - one);
            check(q == 17 && r == 0 && big == -2147483647 - 1, 2);
            uint u = uint(one) * 0xF0000000u;
            check((u >> 28) == 15u && (u << 4) == 0u && (i << one) == 34 && (-i >> one) == -9, 3);
            check(near(mod(-5.5 * unit, 2.0), 0.5) && near(fract(-1.25 * unit), 0.75), 4);
            mat2 m = mat2(1.0, 2.0, 3.0, 4.0) * unit;
            vec2 v = vec2(5.0, 6.0);
            check(m * v == vec2(23.0, 34.0) && v * m == vec2(17.0, 39.0), 5);
            check((m * m)[0] == vec2(7.0, 10.0) && (m * m)[1] == vec2(15.0, 22.0), 6);
            mat3x2 a = mat3x2(1.0, 2.0, 3.0, 4.0, 5.0, 6.0) * unit;
            mat2x3 t = transpose(a);
            check(t[0] == vec3(1.0, 3.0, 5.0) && t[1] == vec3(2.0, 4.0, 6.0), 7);
            check(a * vec3(1.0, 1.0, 1.0) == vec2(9.0, 12.0) && (a * t)[0] == vec2(35.0, 44.0), 8);
            mat2 back = inverse(m) * m;
            check(near(back[0].x, 1.0) && near(back[0].y, 0.0) && near(back[1].y, 1.0) && near(determinant(m), -2.0), 9);
            mat3x2 o = outerProduct(vec2(1.0, 2.0) * unit, vec3(3.0, 4.0, 5.0));
            check(o[0] == vec2(3.0, 6.0) && o[2] == vec2(5.0, 10.0), 10);
            mat3 id = mat3(2.0 * unit);
            mat2 cut = mat2(id);
            mat4 grown = mat4(m);
            check(id[1] == vec3(0.0, 2.0, 0.0) && cut[1] == vec2(0.0, 2.0) && grown[1] == vec4(3.0, 4.0, 0.0, 0.0) && grown[3][3] == 1.0, 11);
            m[1] = vec2(9.0, 8.0); m[0][one] = 7.0;
            check(m == mat2(1.0, 7.0, 9.0, 8.0), 12);
            vec4 w = vec4(1.0, 2.0, 3.0, 4.0) * unit;
            w.zx = vec2(30.0, 10.0); w[one] += 5.0; w.wzy.y += 1.0; w.yx[one]++;
            check(w == vec4(11.0, 7.0, 31.0, 4.0), 13);
            check(clamp(w, 0.0, 10.0) == vec4(10.0, 7.0, 10.0, 4.0) && max(w, 10.0).y == 10.0, 14);
            check(mix(0.0, 4.0, 0.25 * unit) == 1.0 && mix(vec2(1.0), vec2(2.0), bvec2(true, false)) == vec2(2.0, 1.0), 15);
            check(all(lessThan(vec2(1.0), v)) && any(equal(ivec2(i, 0), ivec2(0))), 16);
            check(near(unpackUnorm2x16(packUnorm2x16(vec2(0.5, 1.0) * unit)).x, 0.5) && near(unpackSnorm2x16(packSnorm2x16(vec2(-1.0, 0.5) * unit)).x, -1.0), 17);
            check(unpackHalf2x16(packHalf2x16(vec2(1.5, -2.0) * unit)) == vec2(1.5, -2.0), 18);
            check(floatBitsToUint(unit) == 0x3F800000u && intBitsToFloat(floatBitsToInt(unit * 3.0)) == 3.0, 19);
            float whole; float part = modf(2.75 * unit, whole);
            check(part == 0.75 && whole == 2.0, 20);
            check(int(-2.7 * unit) == -2 && float(true) == 1.0 && bool(one) && uvec2(ivec2(one)) == uvec2(1u), 21);
            check(near(asinh(sinh(unit)), 1.0) && near(atanh(0.5 * unit), 0.549306) && near(atan(unit, -unit), 2.356194), 22);
            check(gl_FragCoord.x > 0.0 && near(gl_FragCoord.z, 0.5) && near(uv.x, gl_FragCoord.x / 8.0), 23);
            """), new() { ["one"] = I(1), ["unit"] = F(1) });
    }

    [Fact]
    public void TexturesAreFetchedSampledAndMeasured()
    {
        AssertPasses(Fragment300(
            """
            uniform sampler2D image;
            uniform sampler2D two[2];
            uniform int far;
            // Texels have 8 bits.
            bool close(float a, float b) { return abs(a - b) < 0.005; }
            vec4 look(sampler2D s, vec2 at) { return texture(s, at); }
            """,
            """
            check(textureSize(image, 0) == ivec2(4, 2) && textureSize(image, far) == ivec2(4, 2), 1);
            check(close(texelFetch(image, ivec2(1, 0), 0).r, 0.375) && close(texelFetch(image, ivec2(far, far), far).g, 0.75), 2);
            check(close(look(two[1], uv).b, 1.0) && close(look(two[0], uv).r, 1.0), 3);
            check(close(textureLod(image, vec2(0.875, 0.25), 0.0).r, 0.875), 4);
            check(close(textureProj(image, vec3(1.75, 0.5, 2.0)).r, 0.875), 5);
            check(close(textureOffset(image, vec2(0.125, 0.25), ivec2(1, 1)).g, 0.75), 6);
            """), new() { ["far"] = I(100) }, [new Texture(4, 2, "gradient"), new Texture(1, 1, "solid(1,0,0,1)"), new Texture(1, 1, "solid(0,0,1,1)")]);
    }

    [Fact]
    public void SamplerArraysFollowALoopIndex()
    {
        var program = Build(Vertex100, """
            precision mediump float;
            uniform sampler2D parts[3];
            varying vec2 uv;
            vec4 take(sampler2D s) { return texture2D(s, uv); }
            void main()
            {
                vec4 sum = vec4(0.0, 0.0, 0.0, 1.0);
                for (int i = 0; i < 3; i++) { sum.rgb += take(parts[i]).rgb; }
                gl_FragColor = sum;
            }
            """);
        var pixels = Draw(program, null, [new Texture(1, 1, "solid(1,0,0,1)"), new Texture(1, 1, "solid(0,0.2,0,1)"), new Texture(1, 1, "solid(0,0,1,1)")]);
        AssertEveryPixel(pixels, 255, 51, 255, 255);
    }

    [Fact]
    public void AsManyFloatsAsFitArriveEachWithItsValue()
    {
        // 30 rows of four: separate floats, then pairs and a matrix, all of them in shared locations.
        var floats = Enumerable.Range(0, 120).ToList();
        string Declare(IEnumerable<int> names) => string.Concat(names.Select(i => $"varying float f{i};\n"));
        string vertex = "attribute vec2 position;\n" + Declare(floats)
            + "void main() {\n" + string.Concat(floats.Select(i => $"f{i} = {i}.0;\n")) + "gl_Position = vec4(position, 0.0, 1.0); }";
        string fragment = "precision highp float;\n" + Declare(floats) + Check
            + "\nvoid main() {\n" + string.Concat(floats.Select(i => $"check(near(f{i}, {i}.0), {i + 1});\n"))
            + "gl_FragColor = failed == 0 ? vec4(0.0, 1.0, 0.0, 1.0) : vec4(float(failed) / 255.0, 0.0, 0.0, 1.0);\n}\n";
        AssertEveryPixel(Draw(Build(vertex, fragment)), 0, 255, 0, 255);
    }

    [Fact]
    public void PackedVaryingsOfWebGl1KeepTheirValuesAndInterpolation()
    {
        const string Varyings = """
            varying vec2 uv;
            varying float ramp;
            varying vec2 pairs[3];
            varying vec3 triple;
            varying mat3 basis;
            varying mat2 turn;
            varying float steps[4];
            varying float unread;

            """;
        string vertex = "attribute vec2 position;\n" + Varyings + """
            void main()
            {
                uv = position * 0.5 + 0.5;
                ramp = position.x * 0.5 + 0.5;
                for (int i = 0; i < 3; i++) { pairs[i] = vec2(float(i), position.y * 0.5 + 0.5 + float(i)); }
                triple = vec3(5.0, 6.0, 7.0);
                basis = mat3(1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0, 9.0);
                turn = mat2(10.0, 11.0, 12.0, 13.0);
                for (int i = 0; i < 4; i++) { steps[i] = 20.0 + float(i); }
                unread = 99.0;
                gl_Position = vec4(position, 0.0, 1.0);
            }
            """;
        string fragment = "precision highp float;\nuniform int one;\n" + Varyings + Check + """

            void main()
            {
                vec2 at = gl_FragCoord.xy / 8.0;
                check(near(uv.x, at.x) && near(uv.y, at.y), 1);
                check(near(ramp, at.x), 2);
                for (int i = 0; i < 3; i++) { check(near(pairs[i].x, float(i)) && near(pairs[i].y, at.y + float(i)), 3 + i); }
                check(triple == vec3(5.0, 6.0, 7.0) || (near(triple.x, 5.0) && near(triple.y, 6.0) && near(triple.z, 7.0)), 6);
                for (int i = 0; i < 3; i++) { for (int j = 0; j < 3; j++) { check(near(basis[i][j], float(i * 3 + j + 1)), 7 + i); } }
                check(near(turn[0].x, 10.0) && near(turn[0].y, 11.0) && near(turn[1].x, 12.0) && near(turn[1].y, 13.0), 10);
                for (int i = 0; i < 4; i++) { check(near(steps[i], 20.0 + float(i)), 11 + i); }
                gl_FragColor = failed == 0 ? vec4(0.0, 1.0, 0.0, 1.0) : vec4(float(failed) / 255.0, 0.0, 0.0, 1.0);
            }
            """;
        AssertEveryPixel(Draw(Build(vertex, fragment), new() { ["one"] = I(1) }), 0, 255, 0, 255);
    }

    [Fact]
    public void FlatCentroidIntegerAndStructVaryingsArrive()
    {
        const string Data = "struct Data { float a; vec2 b; mat2x3 c; int d; };\n";
        string Interface(string direction) =>
            $"flat {direction} int whole;\nflat {direction} uvec2 bits;\nflat {direction} float exact;\n{direction} float loose;\n"
            + $"centroid {direction} float middle;\nflat {direction} ivec3 signs;\nflat {direction} uint last;\n"
            + $"{direction} mat3x2 wide;\n{direction} mat4x3 tall[2];\n{direction} vec2 few[2];\n{direction} Data data;\n";
        string vertex = "#version 300 es\nin vec2 position;\nout vec2 uv;\n" + Data.Replace("int d", "float d", StringComparison.Ordinal) + Interface("out") + """
            void main()
            {
                uv = position * 0.5 + 0.5;
                whole = -7;
                bits = uvec2(0xFFFFFFFFu, 0x7FC00001u);
                exact = 1.25;
                loose = uv.x;
                middle = 3.5;
                signs = ivec3(-1, 2, -2147483647);
                last = 4000000000u;
                wide = mat3x2(1.0, 2.0, 3.0, 4.0, 5.0, 6.0);
                for (int i = 0; i < 2; i++) {
                    for (int c = 0; c < 4; c++) { tall[i][c] = vec3(float(i), float(c), uv.y); }
                    few[i] = vec2(float(i) + 0.5, uv.x);
                }
                data = Data(8.0, vec2(9.0, 10.0), mat2x3(11.0, 12.0, 13.0, 14.0, 15.0, 16.0), 17.0);
                gl_Position = vec4(position, 0.0, 1.0);
            }
            """;
        string fragment = Fragment300(Data.Replace("int d", "float d", StringComparison.Ordinal) + Interface("in") + "uniform int one;", """
            vec2 at = gl_FragCoord.xy / 8.0;
            check(whole == -7, 1);
            check(bits == uvec2(0xFFFFFFFFu, 0x7FC00001u), 2);
            check(exact == 1.25 && near(loose, at.x) && near(middle, 3.5), 3);
            check(signs == ivec3(-1, 2, -2147483647) && last == 4000000000u, 4);
            check(near(wide[0].x, 1.0) && near(wide[1].y, 4.0) && near(wide[one + one][one], 6.0), 5);
            for (int i = 0; i < 2; i++) {
                for (int c = 0; c < 4; c++) { check(near(tall[i][c].x, float(i)) && near(tall[i][c].y, float(c)) && near(tall[i][c].z, at.y), 6 + i); }
                check(near(few[i].x, float(i) + 0.5) && near(few[i].y, at.x), 8 + i);
            }
            check(near(data.a, 8.0) && near(data.b.y, 10.0) && near(data.c[1].z, 16.0) && near(data.c[0].x, 11.0) && near(data.d, 17.0), 10);
            """);
        AssertEveryPixel(Draw(Build(vertex, fragment), new() { ["one"] = I(1) }), 0, 255, 0, 255);
    }

    [Fact]
    public void LoopsThatCanDiscardWhileGoingRoundStillCount()
    {
        AssertPasses(Fragment300(
            """
            uniform int limit;
            int calls = 0;
            bool more() { calls++; if (limit < 0) discard; return calls < limit; }
            void next(inout int i) { if (limit < 0) discard; i++; }
            """,
            """
            int rounds = 0;
            do { rounds++; if (rounds == 2) continue; } while (more());
            check(rounds == 4 && calls == 4, 1);
            int sum = 0;
            for (int i = 0; i < limit; next(i)) { if (i == 1) continue; sum += i; }
            check(sum == 5, 2);
            for (int k = 0; k < 2; k++) { calls = 0; int once = 0; do { once++; } while (more()); check(once == 4, 3); }
            int zero = 0;
            do { zero++; } while (false);
            check(zero == 1, 4);
            """), new() { ["limit"] = I(4) });
    }
}

