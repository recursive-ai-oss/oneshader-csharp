using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OneShader.Diagnostics;
using OneShader.Types;
using Xunit;

namespace OneShader.Tests;

/// <summary>
/// Matrices with one row or one column are scalars and vectors in memory, whichever way they are packed, as DXC lays them
/// out; integer and bool matrices are arrays of row vectors in SPIR-V, MSL and WGSL; sizeof follows natural alignment.
/// </summary>
public class DegenerateMatrixTests
{
    private static readonly CompileTarget[] All = [CompileTarget.SpirV, CompileTarget.Msl, CompileTarget.Wgsl];

    /// <summary>The layout fixture: a scalar, then three one-row or one-column matrices each followed by a scalar that shows where it ended.</summary>
    private static string Shader(string shape, string packing)
    {
        string[] types = shape switch
        {
            "1x1" => ["float1x1"],
            "1xn" => ["float1x2", "float1x3", "float1x4"],
            _ => ["float2x1", "float3x1", "float4x1"],
        };
        var members = new System.Text.StringBuilder("float a;\n");
        var uses = new System.Text.StringBuilder();
        for (int i = 0; i < types.Length; i++)
        {
            members.Append(packing).Append(' ').Append(types[i]).Append(" m").Append(i).Append(";\n").Append("float s").Append(i).Append(";\n");
            uses.Append("r += Cb.m").Append(i).Append("[0][0] + Sb[0].m").Append(i).Append("[0][0] + Cb.s").Append(i).Append(" + Sb[0].s").Append(i).Append(";\n");
        }

        return "struct Deg {\n" + members + "};\n"
            + "ConstantBuffer<Deg> Cb : register(b0);\nStructuredBuffer<Deg> Sb : register(t1);\nRWStructuredBuffer<float> Result : register(u2);\n"
            + "[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() {\nfloat r = Cb.a + Sb[0].a;\n" + uses + "Result[0] = r;\n}\n";
    }

    // DXC's SPIR-V offsets for these fixtures (member 0 is the leading scalar).
    private static uint[] ExpectedOffsets(string shape) => shape == "1x1" ? [0, 4, 8] : [0, 4, 12, 16, 28, 32, 48];

    private static CompileResult Compile(string source, CompileTarget[] targets, MatrixPacking packing = MatrixPacking.ColumnMajor, bool sixteen = false) =>
        ShaderCompiler.Compile(source, "t.hlsl", new CompileOptions { Targets = targets, DefaultMatrixPacking = packing, Enable16BitTypes = sixteen }, TestContext.Current.CancellationToken);

    private static string Describe(CompileResult r) => string.Join("\n", r.Diagnostics.Select(d => d.ToString()));

    /// <summary>Runs spirv-val on SPIR-V blobs and naga on WGSL blobs, when installed.</summary>
    private static void Validate(CompileResult r)
    {
        string? val = Oracles.Find("spirv-val");
        string? naga = Oracles.Find("naga");
        string work = Path.Combine(Path.GetTempPath(), "osh-degmat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            foreach (var blob in r.Blobs)
            {
                if (blob.Target == CompileTarget.SpirV && val is not null)
                {
                    string f = Path.Combine(work, "o.spv");
                    File.WriteAllBytes(f, blob.ToArray());
                    var (code, output) = Oracles.Run(val, ["--target-env", "vulkan1.2", f], work);
                    Assert.True(code == 0, "spirv-val: " + output);
                }
                else if (blob.Target == CompileTarget.Wgsl && naga is not null)
                {
                    string f = Path.Combine(work, "o.wgsl");
                    File.WriteAllBytes(f, blob.ToArray());
                    var (code, output) = Oracles.Run(naga, [f], work);
                    Assert.True(code == 0, "naga: " + output);
                }
            }
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Theory]
    [InlineData("1x1", "column_major")]
    [InlineData("1x1", "row_major")]
    [InlineData("1xn", "column_major")]
    [InlineData("1xn", "row_major")]
    [InlineData("nx1", "column_major")]
    [InlineData("nx1", "row_major")]
    public void OneRowAndOneColumnMatricesAreLaidOutAsVectorsInEveryBufferKind(string shape, string packing)
    {
        var r = Compile(Shader(shape, packing), All);
        Assert.True(r.Success, Describe(r));
        Assert.Empty(r.Diagnostics);
        foreach (string resource in new[] { "Cb", "Sb" })
        {
            var layout = r.Reflection!.Resources.Single(x => x.Name == resource).Layout!;
            Assert.Equal(ExpectedOffsets(shape), layout.Members!.Select(m => m.Offset).ToArray());
            Assert.Equal(shape == "1x1" ? (resource == "Cb" ? 16u : 12u) : 64u, layout.Size);
        }

        Validate(r);
    }

    [Fact]
    public void ColumnMajorOneRowAndRowMajorOneColumnMembersCompileAndKeepElementSemantics()
    {
        const string src = """
            cbuffer Cb : register(b0) { column_major float1x4 Rowv; row_major float4x1 Colv; };
            RWStructuredBuffer<float4> O : register(u1);
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain(uint3 id : SV_DispatchThreadID) {
              O[0] = Rowv[0] + float4(Colv._11, Colv._21, Colv._31, Colv._41);
            }
            """;
        var r = Compile(src, All);
        Assert.True(r.Success, Describe(r));
        var members = r.Reflection!.Resources.Single(x => x.Name == "Cb").Layout!.Members!;
        Assert.Equal<uint>([0, 16], members.Select(m => m.Offset).ToArray());

        // Reflection keeps the HLSL type: these are matrices (rows, columns and packing stay available for the generated
        // C# matrix property) even though they are stored as a 4-component vector.
        Assert.All(members, m => Assert.Equal(OneShader.Reflection.ReflectedTypeKind.Matrix, m.Type.Kind));
        Assert.Equal<uint>([1, 4], [members[0].Type.Rows, members[0].Type.Columns]);
        Assert.Equal<uint>([4, 1], [members[1].Type.Rows, members[1].Type.Columns]);
        Assert.Equal<uint>(16, members[0].Type.Size);
        Validate(r);

        // Rowv[0] is the whole row, so the SPIR-V reads one float4 member and adds the four elements of the column.
        string wgsl = System.Text.Encoding.UTF8.GetString(r.Blobs.Single(b => b.Target == CompileTarget.Wgsl).ToArray());
        Assert.Contains("vec4<f32>", wgsl, StringComparison.Ordinal);
    }

    [Fact]
    public void PushConstantsHoldOneRowMatricesAsVectors()
    {
        const string src = """
            struct P { float a; float1x3 m; float2x1 n; };
            [[vk::push_constant]] ConstantBuffer<P> Pc;
            RWStructuredBuffer<float> O : register(u0);
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain() { O[0] = Pc.a + Pc.m[0][2] + Pc.n[1][0]; }
            """;
        var r = Compile(src, [CompileTarget.SpirV]);
        Assert.True(r.Success, Describe(r));
        var members = r.Reflection!.PushConstants.Single().Layout.Members!;
        Assert.Equal<uint>([0, 4, 16], members.Select(m => m.Offset).ToArray());
        Validate(r);
    }

    [Fact]
    public void ColumnMajorAndRowMajorShareBytesForTheSameShape()
    {
        var c = Compile(Shader("1xn", "column_major"), [CompileTarget.SpirV]);
        var w = Compile(Shader("1xn", "row_major"), [CompileTarget.SpirV]);
        Assert.True(c.Success && w.Success);
        Assert.Equal(
            c.Reflection!.Resources.Single(x => x.Name == "Cb").Layout!.Members!.Select(m => m.Offset),
            w.Reflection!.Resources.Single(x => x.Name == "Cb").Layout!.Members!.Select(m => m.Offset));
    }

    private const string IntMatrices = """
        RWStructuredBuffer<uint> Out : register(u0);
        StructuredBuffer<uint> In : register(t1);
        [shader("compute")] [numthreads(1, 1, 1)] void CSMain() {
          float2x2 m2 = float2x2(asfloat(In[0]), asfloat(In[1]), asfloat(In[2]), asfloat(In[3]));
          int2x2 im = (int2x2)m2; int2x2 neg = (int2x2)(-m2);
          int2x2 t = transpose(im * 3 + neg);
          int2x2 p = mul(im, t);
          int2 v = mul(int2(In[4], 2), p) + mul(p, int2(1, In[5]));
          bool2x2 bm = bool2x2(In[6] > 0, true, false, In[7] > 0);
          uint r = In[4] & 1;
          Out[0] = asuint(im[r][1]); Out[1] = asuint(neg[1][0]); Out[2] = asuint(t[0][1]); Out[3] = asuint(p[1][1]);
          Out[4] = asuint(v.x); Out[5] = asuint(v.y); Out[6] = bm[r][1] ? 1u : 0u; Out[7] = asuint(neg._m10);
        }
        """;

    [Fact]
    public void IntegerAndBoolMatricesAreAcceptedOnEveryTarget()
    {
        foreach (bool optimize in new[] { true, false })
        {
            var r = ShaderCompiler.Compile(IntMatrices, "t.hlsl", new CompileOptions { Targets = All, Optimize = optimize }, TestContext.Current.CancellationToken);
            Assert.True(r.Success, Describe(r));
            Assert.Equal(3, r.Blobs.Count);
            Validate(r);
            string msl = System.Text.Encoding.UTF8.GetString(r.Blobs.Single(b => b.Target == CompileTarget.Msl).ToArray());
            Assert.DoesNotContain("int2x2", msl, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void IntegerMatricesInBuffersNeedRowMajorAndAreRefusedOnTheDeclarationLine()
    {
        const string src = "RWStructuredBuffer<int2x2> O : register(u0);\n[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() { O[0] = int2x2(1, 2, 3, 4); }\n";
        var r = Compile(src, [CompileTarget.SpirV]);
        Assert.False(r.Success);
        var d = r.Diagnostics.First(x => x.Severity == DiagnosticSeverity.Error);
        Assert.Equal("OSH0332", d.Code);
        Assert.Equal(1, d.Span.Line);
        Assert.Contains("row_major", d.Message, StringComparison.Ordinal);

        var ok = Compile(src, All, MatrixPacking.RowMajor);
        Assert.True(ok.Success, Describe(ok));
        Validate(ok);
    }

    [Fact]
    public void RowMajorIntegerMatrixMembersOfABufferRoundTrip()
    {
        const string src = """
            cbuffer C : register(b0) { row_major int2x3 A; row_major int3x2 B; int k; };
            RWStructuredBuffer<int2x2> O : register(u1);
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain() {
              int2x2 t = O[1];
              O[0] = int2x2(A[0][1], A[1][2], B[2][1], k) + mul(t, t);
              O[2] = (int2x2)mul(A, B);
            }
            """;
        var r = Compile(src, All, MatrixPacking.RowMajor);
        Assert.True(r.Success, Describe(r));
        var cb = r.Reflection!.Resources.Single(x => x.Name == "C").Layout!;
        Assert.Equal<uint>([0, 32, 80], cb.Members!.Select(m => m.Offset).ToArray());
        Validate(r);
    }

    [Fact]
    public void BoolMatricesInBuffersAreRefusedWithALocation()
    {
        const string src = "cbuffer C : register(b0) { bool2x2 B; };\nRWStructuredBuffer<uint> O : register(u0);\n[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() { O[0] = B[0][0] ? 1u : 0u; }\n";
        foreach (var t in All)
        {
            var r = Compile(src, [t]);
            Assert.False(r.Success);
            var d = r.Diagnostics.First(x => x.Severity == DiagnosticSeverity.Error);
            Assert.Equal(1, d.Span.Line);
        }
    }

    [Theory]
    [InlineData("struct S { float a; float3 b; }; struct T { int a; S s; double d; };", "T", 32)]
    [InlineData("struct T { double d; int a; };", "T", 16)]
    [InlineData("struct T { int a; double d; int b; };", "T", 24)]
    [InlineData("struct A { double d; int a; }; struct T { int a; A x; };", "T", 24)]
    [InlineData("struct A { double d; int a; }; struct T { A x[2]; };", "T", 32)]
    [InlineData("struct T { float a; double2 d; };", "T", 24)]
    [InlineData("struct T { int a; int64_t l; };", "T", 16)]
    [InlineData("struct T { float a; float3 b; };", "T", 16)]
    [InlineData("struct T { int a; int b; int c; };", "T", 12)]
    [InlineData("struct T { bool a; };", "T", 4)]
    public void SizeofFollowsNaturalAlignmentAsDxcReportsIt(string decls, string type, int bytes)
    {
        string src = decls + "\nRWStructuredBuffer<uint> Out : register(u0);\n[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() { Out[0] = sizeof(" + type + "); }\n";
        Assert.Equal(bytes, StoredConstant(src));
    }

    [Theory]
    [InlineData("float[5]", 20)]
    [InlineData("int2[3]", 24)]
    [InlineData("float[2][3]", 24)]
    [InlineData("double[3]", 24)]
    public void SizeofAcceptsArrayTypes(string type, int bytes)
    {
        string src = "RWStructuredBuffer<uint> Out : register(u0);\n[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() { Out[0] = sizeof(" + type + "); }\n";
        Assert.Equal(bytes, StoredConstant(src));
    }

    [Fact]
    public void SizeofOfAnArrayWithoutALengthIsAnError()
    {
        const string src = "RWStructuredBuffer<uint> Out : register(u0);\n[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() { Out[0] = sizeof(float[]); }\n";
        var r = Compile(src, [CompileTarget.SpirV]);
        Assert.False(r.Success);
        Assert.Equal(2, r.Diagnostics.First(x => x.Severity == DiagnosticSeverity.Error).Span.Line);
    }

    /// <summary>The constant the shader stores to Out[0]: sizeof folds to a constant, so it appears in WGSL as a literal.</summary>
    private static int StoredConstant(string src)
    {
        var r = Compile(src, [CompileTarget.Wgsl]);
        Assert.True(r.Success, Describe(r));
        string wgsl = System.Text.Encoding.UTF8.GetString(r.Blobs.Single().ToArray());
        var m = System.Text.RegularExpressions.Regex.Match(wgsl, @"Out\[0u\] = (\d+)u;");
        Assert.True(m.Success, wgsl);
        return int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }
}
