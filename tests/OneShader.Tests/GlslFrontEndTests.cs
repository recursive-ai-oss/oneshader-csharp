using System;
using System.Collections.Generic;
using System.Text;
using OneShader.Glsl;
using Xunit;

namespace OneShader.Tests;

public sealed class GlslFrontEndTests
{
    private const string Vertex100 = """
        attribute vec4 position;
        attribute vec2 uv;
        uniform mat4 matrix;
        varying vec2 v_uv;
        void main() {
          v_uv = uv;
          gl_Position = matrix * position;
          gl_PointSize = 2.0;
        }
        """;

    private const string Fragment100 = """
        precision mediump float;
        uniform sampler2D image;
        uniform vec4 tint[2];
        varying vec2 v_uv;
        #define SAMPLE(t) texture2D(t, v_uv)
        void main() {
          vec4 color = SAMPLE(image);
          for (int i = 0; i < 2; i++) color *= tint[i];
          gl_FragColor = color.bgra;
        }
        """;

    private const string Vertex300 = """
        #version 300 es
        layout(location = 0) in vec2 position;
        layout(std140) uniform Camera { mat4 projection; vec4 offsets[4]; } camera;
        uniform Object { mat3x4 model; };
        flat out int id;
        out vec2 uv;
        const vec2 corners[3] = vec2[](vec2(0), vec2(1, 0), vec2(0, 1));
        void main() {
          id = gl_VertexID % 3;
          uv = corners[id] + camera.offsets[gl_InstanceID & 3].xy;
          gl_Position = camera.projection * vec4((model * position.xyy).xy, 0.0, 1.0);
        }
        """;

    private const string Fragment300 = """
        #version 300 es
        precision highp float;
        precision highp sampler2DArray;
        struct Light { vec3 direction; float power; };
        uniform Light lights[3];
        uniform sampler2DArray images;
        flat in int id;
        in vec2 uv;
        layout(location = 0) out vec4 color;
        float lit(const Light light, out float raw) {
          raw = dot(light.direction, vec3(0, 0, 1));
          return max(raw, 0.0) * light.power;
        }
        void main() {
          float sum = 0.0, raw;
          for (int i = 0; i < lights.length(); ++i) sum += lit(lights[i], raw);
          switch (id) {
            case 0: color = texture(images, vec3(uv, 0.0)); break;
            case 1:
            case 2: color = textureLod(images, vec3(uv, 1.0), 2.0); break;
            default: discard;
          }
          color.rgb *= sum;
          color += texelFetch(images, ivec3(0), 0) + vec4(fwidth(uv), dFdx(uv.x), 0);
          while (color.a > 1.0) { color.a *= 0.5; }
        }
        """;

    private static GlslFrontResult Check(string source, ShaderStage stage, int webgl = 2, params string[] extensions) =>
        GlslFrontEnd.Analyze(source, stage, new GlslFrontOptions { WebGl2 = webgl == 2, Extensions = extensions });

    [Theory]
    [InlineData(Vertex100, ShaderStage.Vertex, 1)]
    [InlineData(Fragment100, ShaderStage.Pixel, 1)]
    [InlineData(Vertex300, ShaderStage.Vertex, 2)]
    [InlineData(Fragment300, ShaderStage.Pixel, 2)]
    public void OrdinaryShadersAreAccepted(string source, ShaderStage stage, int webgl)
    {
        GlslFrontResult result = Check(source, stage, webgl);

        Assert.Equal("", result.InfoLog);
        Assert.NotNull(result.Unit);
    }

    [Theory]
    [InlineData("void main() { float x = 1; }", "ERROR: 0:2: '=' : cannot convert from 'int' to 'float'")]
    [InlineData("void main() { gl_FragColor = vec4(missing); }", "ERROR: 0:2: 'missing' : undeclared identifier")]
    [InlineData("void f() { f(); } void main() { f(); }", "ERROR: 0:2: 'f' : recursion is not allowed")]
    [InlineData("uniform int n; void main() { for (int i = 0; i < n; i++) {} }",
        "ERROR: 0:2: 'for' : the loop condition must compare the index with a constant")]
    [InlineData("void main() { int i = 0; while (i < 2) { i++; } }", "ERROR: 0:2: 'while' : WebGL 1 does not support while loops")]
    [InlineData("uniform vec4 v[4]; uniform int n; void main() { gl_FragColor = v[n]; }",
        "ERROR: 0:2: '[]' : WebGL 1 only allows indices made of constants and loop indices here")]
    [InlineData("void main() { vec4 webgl_x; }", "ERROR: 0:2: 'webgl_x' : identifiers starting with 'webgl_'")]
    [InlineData("#extension GL_OES_standard_derivatives : require\nvoid main() {}",
        "ERROR: 0:2: 'GL_OES_standard_derivatives' : extension is not supported")]
    [InlineData("#if UNKNOWN\n#endif\nvoid main() {}", "ERROR: 0:2: 'UNKNOWN' : undefined macro")]
    [InlineData("void main() { gl_FragColor = vec4(1.0) }", "ERROR: 0:2: '}' : syntax error")]
    public void ErrorsNameTheLineAndToken(string body, string expected)
    {
        GlslFrontResult result = Check("precision mediump float;\n" + body, ShaderStage.Pixel, webgl: 1);

        Assert.Null(result.Unit);
        Assert.Contains(expected, result.InfoLog, StringComparison.Ordinal);
        Assert.Equal(1, result.InfoLog.Split("ERROR:").Length - 1);
    }

    // The expansion examples of the C standard (C99 6.10.3.5), adapted to tokens GLSL has.
    [Theory]
    [InlineData("#define x 3\n#define f(a) f(x * (a))\n#undef x\n#define x 2\n#define g f\n#define z z[0]\n" +
        "f(y+1) + f(f(z)) % t(t(g)(0) + t)(1);", "f(2*(y+1))+f(2*(f(2*(z[0]))))%t(t(f)(0)+t)(1);")]
    [InlineData("#define h g(~\n#define g f\n#define m(a) a(w)\ng(x+(3,4)-w) | h 5) & m\n(f)^m(m);",
        "f(x+(3,4)-w)|f(~5)&f(w)^m(w);")]
    [InlineData("#define t(x,y,z) x ## y ## z\nt(1,2,3), t(,4,5), t(6,,7), t(,,)", "123,45,67,")]
    [InlineData("#if defined(A) && A > 0\nbad\n#elif !defined A\n#define B __LINE__\nB\n#else\nbad\n#endif\n#line 10\n__LINE__", "510")]
    [InlineData("a /* one\ntwo */ __LINE__\n#define C /*\n*/ 7\nC __LINE__", "a2 7 5")]
    public void MacrosExpandAsInC(string source, string expected)
    {
        var log = new GlslLog();
        GlslPreprocessed result = GlslPreprocessor.Run(source, new GlslFrontOptions(), log, TestContext.Current.CancellationToken);

        Assert.Equal("", log.ToString());
        Assert.Equal(expected.Replace(" ", "", StringComparison.Ordinal), string.Concat(result.Tokens.ConvertAll(t => t.Text)));
    }

    [Fact]
    public void FragmentShadersHaveNoDefaultFloatPrecision()
    {
        GlslFrontResult result = Check("void main() { float x; }", ShaderStage.Pixel);

        Assert.StartsWith("ERROR: 0:1: 'float' : no precision specified", result.InfoLog, StringComparison.Ordinal);
    }

    [Fact]
    public void ConstantExpressionsAreFolded()
    {
        GlslFrontResult result = Check(
            """
            #version 300 es
            #define N (1 << 2)
            const mat2 m = mat2(2.0) * mat2(1.0, 2.0, 3.0, 4.0);
            const int n = int(m[1].y) + N;
            float a[n - 8];
            void main() { gl_Position = vec4(a[a.length() - 1]); }
            """,
            ShaderStage.Vertex);

        Assert.Equal("", result.InfoLog);
        Assert.Equal(4, result.Unit!.Globals[2].Variable.Type.Length);
    }

    [Theory]
    [InlineData("#define a a b\n#define b b a\nint x = a;")]
    [InlineData("#define f(x) x x x x x x x x\nf(f(f(f(f(f(f(f(f(f(1))))))))))")]
    [InlineData("void main() { int x = ((((((((((((((((((((((((((((((((((((((((((((((((((((((((((((((")]
    [InlineData("struct S { S s; }; void main() {}")]
    [InlineData("float a[100000000]; void main() {}")]
    [InlineData("#include \"x\"")]
    public void HostileInputIsDiagnosed(string source)
    {
        GlslFrontResult result = Check(source, ShaderStage.Vertex);

        Assert.Null(result.Unit);
        Assert.StartsWith("ERROR: ", result.InfoLog, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("(", ")")]
    [InlineData("-", "")]
    [InlineData("1+", "")]
    [InlineData("a.x[", "]")]
    public void DeepExpressionsAreDiagnosed(string open, string close)
    {
        var source = new StringBuilder("void main() { float x = ");
        source.Insert(source.Length, open, 100_000).Append('1').Insert(source.Length, close, 100_000).Append("; }");

        GlslFrontResult result = Check(source.ToString(), ShaderStage.Vertex);

        Assert.Null(result.Unit);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("if (true) ")]
    [InlineData("for (;;) ")]
    public void DeepStatementsAreDiagnosed(string open)
    {
        var source = new StringBuilder("void main() { ").Insert(14, open, 100_000).Append(';');

        Assert.Null(Check(source.ToString(), ShaderStage.Vertex).Unit);
    }

    [Fact]
    public void RandomAndCutInputNeverThrows()
    {
        string[] seeds = [Vertex100, Fragment100, Vertex300, Fragment300];
        string[] pieces =
        [
            "(", ")", "{", "}", "[", "]", ";", ",", ".", "=", "+", "*", "?", ":", "#", "\n", "#define ", "#if ", "#endif",
            "struct", "float", "vec3", "sampler2D", "uniform", "layout", "for", "switch", "case", "return", "out", "const",
            "length", "a", "0", "1u", "1e99", "/*", "//", "\\", "\"", "\u00e9", "##",
        ];
        var random = new Random(1);
        var shaders = new List<string>();
        foreach (string seed in seeds)
        {
            for (int cut = 0; cut < seed.Length; cut += 3)
            {
                shaders.Add(seed[..cut]);
            }

            for (int i = 0; i < 1500; i++)
            {
                var text = new StringBuilder(seed);
                for (int edits = random.Next(1, 6); edits > 0; edits--)
                {
                    int at = random.Next(text.Length);
                    text.Remove(at, Math.Min(random.Next(0, 8), text.Length - at));
                    text.Insert(at, pieces[random.Next(pieces.Length)]);
                }

                shaders.Add(text.ToString());
            }
        }

        foreach (string source in shaders)
        {
            foreach (ShaderStage stage in new[] { ShaderStage.Vertex, ShaderStage.Pixel })
            {
                try
                {
                    GlslFrontResult result = Check(source, stage);
                    Assert.True(result.Unit is not null || result.InfoLog.StartsWith("ERROR: ", StringComparison.Ordinal)
                        || result.InfoLog.Contains("\nERROR: ", StringComparison.Ordinal), source);
                }
                catch (Exception e) when (e is not Xunit.Sdk.XunitException)
                {
                    Assert.Fail(e + "\n" + source);
                }
            }
        }
    }
}
