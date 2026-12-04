using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace OneShader.Tests;

/// <summary>
/// MatrixStride, RowMajor and ColMajor member decorations belong on matrix types (or arrays of them) only (SPIR-V 2.16.2).
/// Integer and bool matrices are arrays of row vectors and one-row or one-column matrices are vectors, so they get none;
/// Mesa's lavapipe asserts on a decorated non-matrix.
/// </summary>
public class MatrixDecorationTests
{
    private const string IntShader = """
        struct B { row_major int2x3 m; int k; row_major uint3x2 u[2]; float1x3 one; };
        StructuredBuffer<B> In : register(t0);
        cbuffer C : register(b1) { row_major int2x2 cm; };
        RWStructuredBuffer<B> Out : register(u2);
        [shader("compute")] [numthreads(4, 1, 1)]
        void CSMain(uint t : SV_GroupIndex)
        {
            int2x3 a = In[0].m;
            int2x2 c = mul(a, int3x2(In[0].k, 2, 3, 4, 5, (int)t)) + cm;
            Out[0].m = int2x3(c[0][0], c[0][1], 0, 0, 1, 2);
            Out[0].u[1] = In[0].u[1];
            Out[0].one = In[0].one;
        }
        """;

    private const string FloatShader = """
        struct B { row_major float2x3 m; float k; column_major float3x2 u[2]; };
        StructuredBuffer<B> In : register(t0);
        cbuffer C : register(b1) { row_major float2x2 cm; };
        RWStructuredBuffer<B> Out : register(u2);
        [shader("compute")] [numthreads(4, 1, 1)]
        void CSMain(uint t : SV_GroupIndex) { Out[0] = In[0]; Out[0].m[0][0] += cm[0][0]; }
        """;

    private sealed record Info(Dictionary<uint, uint[]> Words, Dictionary<uint, (uint Op, uint Elem)> Types, List<(uint Struct, uint Member, uint Dec)> MemberDecs, Dictionary<uint, List<uint>> Members);

    private static Info Parse(byte[] blob)
    {
        var w = new uint[blob.Length / 4];
        Buffer.BlockCopy(blob, 0, w, 0, blob.Length);
        var info = new Info([], [], [], []);
        for (int i = 5; i < w.Length;)
        {
            uint op = w[i] & 0xFFFF;
            int n = (int)(w[i] >> 16);
            switch (op)
            {
                case 23 or 24 or 28 or 29: // OpTypeVector, OpTypeMatrix, OpTypeArray, OpTypeRuntimeArray
                    info.Types[w[i + 1]] = (op, w[i + 2]);
                    break;
                case 30: // OpTypeStruct
                    info.Members[w[i + 1]] = w.Skip(i + 2).Take(n - 2).ToList();
                    break;
                case 72: // OpMemberDecorate
                    info.MemberDecs.Add((w[i + 1], w[i + 2], w[i + 3]));
                    break;
            }

            i += n;
        }

        return info;
    }

    private static bool IsMatrixOrArrayOfMatrix(Info info, uint type)
    {
        while (info.Types.TryGetValue(type, out var t) && t.Op is 28 or 29)
        {
            type = t.Elem;
        }

        return info.Types.TryGetValue(type, out var m) && m.Op == 24;
    }

    private static Info Compile(string source)
    {
        var r = ShaderCompiler.Compile(source, "t.hlsl", new CompileOptions { Targets = [CompileTarget.SpirV] }, TestContext.Current.CancellationToken);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics.Select(d => d.ToString())));
        byte[] bytes = r.Blobs.Single().ToArray();
        string? val = Oracles.Find("spirv-val");
        if (val is not null)
        {
            string work = Path.Combine(Path.GetTempPath(), "osh-matdec-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                string f = Path.Combine(work, "o.spv");
                File.WriteAllBytes(f, bytes);
                var (code, output) = Oracles.Run(val, ["--target-env", "vulkan1.2", f], work);
                Assert.True(code == 0, "spirv-val: " + output);
            }
            finally
            {
                Directory.Delete(work, true);
            }
        }

        return Parse(bytes);
    }

    private static List<(uint Struct, uint Member, uint Dec)> MatrixDecorations(Info info) =>
        info.MemberDecs.Where(d => d.Dec is 4 or 5 or 7).ToList();

    [Fact]
    public void IntegerAndBoolMatricesAndOneRowMatricesGetNoMatrixDecorations()
    {
        var info = Compile(IntShader);
        Assert.Empty(MatrixDecorations(info));
    }

    [Fact]
    public void FloatMatricesKeepStrideAndMajornessAndOnlyMatricesAreDecorated()
    {
        var info = Compile(FloatShader);
        var decs = MatrixDecorations(info);
        Assert.NotEmpty(decs);
        foreach (var (s, m, _) in decs)
        {
            Assert.True(IsMatrixOrArrayOfMatrix(info, info.Members[s][(int)m]), $"struct %{s} member {m} is decorated but is not a matrix");
        }

        // Members m and u of the element struct (shared by In and Out) and cm of the constant buffer, each with a stride and a majorness.
        Assert.Equal(3, decs.Count(d => d.Dec == 7));
        Assert.Equal(3, decs.Count(d => d.Dec is 4 or 5));
    }
}
