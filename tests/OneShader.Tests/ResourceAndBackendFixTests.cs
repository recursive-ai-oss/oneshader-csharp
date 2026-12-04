using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Xunit;

namespace OneShader.Tests;

/// <summary>Typed-buffer writes and atomics, 64-bit byte-address access, 1D texture levels, texel-offset loads, frac, conservative depth, per-entry spec constants and entry order.</summary>
public class ResourceAndBackendFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CompileResult Build(string source, CompileTarget target)
    {
        var options = new CompileOptions { Targets = [target] };
        return ShaderCompiler.Compile(source, "t.hlsl", options, Ct);
    }

    private static string Text(string source, CompileTarget target)
    {
        var r = Build(source, target);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        return r.Blobs[0].AsText();
    }

    private static void Validate(CompileResult r, string what)
    {
        string? val = Oracles.Find("spirv-val");
        if (val is null)
        {
            return;
        }

        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "osh-fix-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            foreach (var b in r.Blobs)
            {
                string f = System.IO.Path.Combine(dir, b.EntryPoint + ".spv");
                System.IO.File.WriteAllBytes(f, b.Data.ToArray());
                var (code, output) = Oracles.Run(val, ["--target-env", "vulkan1.2", f], dir);
                Assert.True(code == 0, what + ": " + output);
            }
        }
        finally
        {
            System.IO.Directory.Delete(dir, recursive: true);
        }
    }

    private static string Codes(CompileResult r) => string.Join(",", r.Diagnostics.Select(d => d.Code).Distinct());

    // ---- typed buffers

    private const string TypedWrites = """
        RWBuffer<float4> RV : register(u0);
        RWBuffer<uint> RU : register(u1);
        RWTexture2D<float4> T : register(u2);
        [shader("compute")] [numthreads(1, 1, 1)]
        void CSMain(uint3 id : SV_DispatchThreadID)
        {
            RV[id.x] = float4(1, 2, 3, 4);
            RV[1].x = 5;
            RV[2].yz = float2(6, 7);
            RV[3] += 1;
            RU[id.x] += 7u;
            RU[3]++;
            T[id.xy].x = 3;
        }
        """;

    [Fact]
    public void RwBufferElementsCanBeWrittenInSpirvAndMsl()
    {
        var spirv = Build(TypedWrites, CompileTarget.SpirV);
        Assert.True(spirv.Success, string.Join("\n", spirv.Diagnostics));
        Validate(spirv, "typed buffer writes");
        string msl = Text(TypedWrites, CompileTarget.Msl);
        Assert.Contains("RV.write(", msl);
        Assert.Contains("RU.write(", msl);
    }

    [Fact]
    public void ReadWriteTextureStoresAreFencedBeforeLaterReads()
    {
        const string src = """
            RWBuffer<uint> RU : register(u0);
            RWTexture2D<float4> T : register(u1);
            RWBuffer<uint> W : register(u2);
            [shader("compute")] [numthreads(8, 1, 1)]
            void CSMain(uint3 id : SV_DispatchThreadID)
            {
                RU[id.x] = 5u;
                RU[id.x] += 7u;
                T[id.xy] = 1.0f;
                T[id.xy] += 2.0f;
                W[id.x] = 1u;
            }
            """;
        string msl = Text(src, CompileTarget.Msl);
        Assert.Contains("RU.fence();", msl);
        Assert.Contains("T.fence();", msl);
        Assert.DoesNotContain("W.fence();", msl); // write-only: access::write has no fence()
    }

    [Fact]
    public void RwBufferWritesInWgslGiveTheTypedBufferDiagnosticOnly()
    {
        var r = Build(TypedWrites, CompileTarget.Wgsl);
        Assert.False(r.Success);
        Assert.Contains("OSH5202", Codes(r));
        Assert.DoesNotContain("OSH0399", Codes(r));
    }

    [Fact]
    public void AtomicsOnTypedBufferElementsAreTexelAtomics()
    {
        const string source = """
            [[vk::image_format("r32ui")]] RWBuffer<uint> Buf : register(u0);
            RWBuffer<int> Plain : register(u1);
            [shader("compute")] [numthreads(1, 1, 1)]
            void CSMain()
            {
                uint o;
                InterlockedAdd(Buf[3], 1, o);
                InterlockedMax(Buf[4], 7);
                InterlockedCompareExchange(Buf[5], 1, 2, o);
                InterlockedXor(Plain[2], 3);
            }
            """;
        var r = Build(source, CompileTarget.SpirV);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        Validate(r, "typed buffer atomics");
        var msl = Build(source, CompileTarget.Msl);
        Assert.Contains("OSH5102", Codes(msl)); // texel atomics need Metal 3.1, as for RWTexture2D
    }

    [Fact]
    public void TypedBufferWritesAndBitFieldWritesWorkInOneFunction()
    {
        const string source = """
            struct Flags { uint a : 3; uint b : 5; };
            RWBuffer<uint> RU : register(u0);
            RWBuffer<float4> RV : register(u1);
            [shader("compute")] [numthreads(1, 1, 1)]
            void CSMain(uint3 id : SV_DispatchThreadID)
            {
                Flags f = (Flags)0;
                f.a = 5;
                f.b += 3;
                f.a++;
                RU[id.x] = f.a;
                RU[id.x + 1] += f.b;
                RU[2]++;
                RV[0].xy = float2(f.a, f.b);
                RV[1] += float4(1, 2, 3, 4);
            }
            """;
        var spirv = Build(source, CompileTarget.SpirV);
        Assert.True(spirv.Success, string.Join("\n", spirv.Diagnostics));
        Validate(spirv, "typed buffer and bit-field writes");
        string msl = Text(source, CompileTarget.Msl);
        Assert.Contains("RU.write(", msl);
        Assert.Contains("RV.write(", msl);
    }

    // ---- byte-address buffers

    [Fact]
    public void ByteAddressBuffersLoadAndStoreSixtyFourBitIntegers()
    {
        const string source = """
            ByteAddressBuffer Raw : register(t0);
            RWByteAddressBuffer Out : register(u1);
            struct S { uint a; uint64_t b; };
            [shader("compute")] [numthreads(1, 1, 1)]
            void CSMain()
            {
                uint64_t v = Raw.Load<uint64_t>(8);
                uint64_t2 v2 = Raw.Load<uint64_t2>(32);
                S s = Raw.Load<S>(64);
                Out.Store<uint64_t>(0, v + 1ull);
                Out.Store<uint64_t2>(32, v2);
                Out.Store<int64_t>(8, (int64_t)s.b);
            }
            """;
        var r = Build(source, CompileTarget.SpirV);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        Validate(r, "64-bit byte-address access");
        Assert.Contains("as_type<ulong>", Text(source, CompileTarget.Msl));
        const string withDouble = "ByteAddressBuffer R : register(t0); RWStructuredBuffer<float> O : register(u1);\n"
            + "[shader(\"compute\")] [numthreads(1,1,1)] void CSMain() { O[0] = (float)R.Load<double>(0); }\n";
        var d = Build(withDouble, CompileTarget.SpirV);
        Assert.True(d.Success, string.Join("\n", d.Diagnostics));
        Validate(d, "double byte-address load");
    }

    // ---- MSL textures

    [Fact]
    public void MslOneDimensionalTexturesAreSampledWithoutALevelArgument()
    {
        const string source = """
            Texture1D<float4> T1 : register(t0);
            Texture1DArray<float4> T1A : register(t1);
            SamplerState S : register(s2);
            RWStructuredBuffer<float4> O : register(u3);
            [shader("compute")] [numthreads(1, 1, 1)]
            void CSMain()
            {
                O[0] = T1.SampleLevel(S, 0.25f, 0);
                O[1] = T1A.SampleLevel(S, float2(0.25f, 1), 1.0f);
            }
            """;
        string msl = Text(source, CompileTarget.Msl);
        Assert.DoesNotContain("level(", msl);
        Assert.Contains("T1.sample(", msl);
        Assert.Contains("T1A.sample(", msl);
    }

    [Fact]
    public void MslOneDimensionalSampleBiasLeavesTheBiasOut()
    {
        const string source = """
            Texture1D<float4> T1 : register(t0);
            Texture2D<float4> T2 : register(t1);
            SamplerState S : register(s2);
            RWStructuredBuffer<float4> O : register(u3);
            [shader("compute")] [numthreads(1, 1, 1)]
            void CSMain()
            {
                O[0] = T1.SampleBias(S, 0.25f, 1.0f) + T2.SampleBias(S, float2(0.25f, 0.5f), 1.0f);
            }
            """;
        string msl = Text(source, CompileTarget.Msl);
        Assert.Contains("T1.sample(S, ", msl);
        Assert.Equal(1, msl.Split("bias(").Length - 1); // only the 2D texture
    }

    [Fact]
    public void AtomicsOnIntegerTexturesWithoutAFormatInferR32()
    {
        const string source = """
            RWTexture1D<uint> A : register(u0);
            RWTexture2D<uint> B : register(u1);
            RWTexture3D<int> C : register(u2);
            RWTexture2DArray<uint> D : register(u3);
            [shader("compute")] [numthreads(1, 1, 1)]
            void CSMain()
            {
                uint o;
                InterlockedAdd(A[1], 1, o);
                InterlockedCompareExchange(B[uint2(1, 2)], 1, 2, o);
                InterlockedMax(C[uint3(1, 2, 3)], 5);
                InterlockedOr(D[uint3(1, 2, 0)], 5);
            }
            """;
        var r = Build(source, CompileTarget.SpirV);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        Validate(r, "texture atomics without a format");
        if (Spv(r) is { } spv)
        {
            Assert.Contains("R32ui", spv, StringComparison.Ordinal);
            Assert.Contains("R32i", spv, StringComparison.Ordinal);
        }
    }

    private const string ScopeSource = """
        RWByteAddressBuffer R : register(u0);
        RWStructuredBuffer<uint> S : register(u1);
        RWStructuredBuffer<float> Z : register(u2);
        RWTexture2D<uint> T : register(u3);
        groupshared uint G[32];
        [shader("compute")] [numthreads(32, 1, 1)] void CSMain(uint t : SV_GroupIndex)
        {
            uint o;
            R.InterlockedAnd(0, t, o);
            InterlockedAdd(S[0], 1, o);
            InterlockedMax(G[t], 3, o);
            InterlockedAdd(T[uint2(t, 0)], 1, o);
            DeviceMemoryBarrier();
            AllMemoryBarrierWithGroupSync();
        //COOP
        }
        """;

    [Fact]
    public void VulkanMemoryModelUsesQueueFamilyScopeAndGlsl450KeepsDevice()
    {
        const string coop = "CooperativeMatrix<float, 16, 16, MatrixUse::Accumulator> acc = CooperativeMatrix<float, 16, 16, MatrixUse::Accumulator>::Zero(); acc.Store(Z, 0, 16, MatrixLayout::RowMajor);";
        foreach (bool optimize in new[] { true, false })
        {
            var opts = new CompileOptions { Targets = [CompileTarget.SpirV], Optimize = optimize };
            var withModel = ShaderCompiler.Compile(ScopeSource.Replace("//COOP", coop), "t.hlsl", opts, Ct);
            Assert.True(withModel.Success, string.Join("\n", withModel.Diagnostics));
            Validate(withModel, "vulkan memory model scopes");
            string? a = Spv(withModel);
            if (a is null)
            {
                return;
            }

            Assert.Contains("OpMemoryModel Logical Vulkan", a, StringComparison.Ordinal);
            Assert.DoesNotContain("VulkanMemoryModelDeviceScope", a, StringComparison.Ordinal);
            // Device scope is the constant %uint_1 as the scope operand of atomics and barriers.
            Assert.DoesNotMatch(@"OpAtomic(?!Store)\w+ %\w+ %\w+ %uint_1 ", a);
            Assert.DoesNotContain("OpMemoryBarrier %uint_1 ", a, StringComparison.Ordinal);
            Assert.DoesNotContain("OpControlBarrier %uint_2 %uint_1 ", a, StringComparison.Ordinal);
            Assert.Contains("OpMemoryBarrier %uint_5 ", a, StringComparison.Ordinal);

            var plain = ShaderCompiler.Compile(ScopeSource.Replace("//COOP", ""), "t.hlsl", opts, Ct);
            Assert.True(plain.Success, string.Join("\n", plain.Diagnostics));
            Validate(plain, "glsl450 scopes");
            string b = Spv(plain)!;
            Assert.Contains("OpMemoryModel Logical GLSL450", b, StringComparison.Ordinal);
            Assert.Contains("OpMemoryBarrier %uint_1 ", b, StringComparison.Ordinal);
            Assert.Matches(@"OpAtomicAnd %\w+ %\w+ %uint_1 ", b);
        }
    }

    /// <summary>The disassembly of the first blob, or null when spirv-dis is not installed (the oracle-based checks are then skipped, as elsewhere).</summary>
    private static string? Spv(CompileResult r)
    {
        string? dis = Oracles.Find("spirv-dis");
        if (dis is null)
        {
            return null;
        }

        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "osh-dis-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            string f = System.IO.Path.Combine(dir, "m.spv");
            System.IO.File.WriteAllBytes(f, r.Blobs[0].Data.ToArray());
            var (code, output) = Oracles.Run(dis, [f], dir);
            Assert.Equal(0, code);
            return output;
        }
        finally
        {
            System.IO.Directory.Delete(dir, recursive: true);
        }
    }

    private const string LoadOffsets = """
        Texture2D<float4> T : register(t0);
        Texture2DArray<float4> TA : register(t1);
        Texture1D<float4> T1 : register(t2);
        Texture3D<float4> T3 : register(t3);
        RWStructuredBuffer<float4> O : register(u4);
        [shader("compute")] [numthreads(1, 1, 1)]
        void CSMain(uint t : SV_GroupIndex)
        {
            O[0] = T.Load(int3(t, 2, 1), int2(1, -1));
            O[1] = TA.Load(int4(t, 2, 1, 0), int2(2, 3));
            O[2] = T1.Load(int2(t, 0), 4);
            O[3] = T3.Load(int4(t, 1, 2, 0), int3(1, 2, 3));
        }
        """;

    [Fact]
    public void MslTextureLoadsApplyTheirTexelOffset()
    {
        string msl = Text(LoadOffsets, CompileTarget.Msl);
        Assert.Contains("+ int2(1, -1)", msl);
        Assert.Contains("+ int3(2, 3, 0)", msl); // the layer is not offset
        Assert.Contains("+ 4", msl);
        Assert.Contains("+ int3(1, 2, 3)", msl);
    }

    [Fact]
    public void WgslTextureLoadsApplyTheirTexelOffset()
    {
        var r = Build(LoadOffsets, CompileTarget.Wgsl);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        string wgsl = r.Blobs[0].AsText();
        Assert.Contains("vec2<i32>(1i, -1i)", wgsl);
        Assert.Contains("vec2<i32>(2i, 3i)", wgsl);
        Assert.Contains("vec3<i32>(1i, 2i, 3i)", wgsl);
    }

    [Fact]
    public void MslFracIsXMinusFloorSoInfinityGivesNaN()
    {
        const string source = """
            RWStructuredBuffer<float4> O : register(u0);
            [shader("compute")] [numthreads(1, 1, 1)]
            void CSMain(uint t : SV_GroupIndex)
            {
                float x = O[t].x;
                O[0] = float4(frac(x), frac(O[1].xy), frac(O[2].z));
            }
            """;
        string msl = Text(source, CompileTarget.Msl);
        Assert.DoesNotContain("fract(", msl);
        Assert.Contains("floor(", msl);
    }

    // ---- conservative depth

    private static List<(uint Mode, uint Operand)> ExecutionModes(byte[] spirv)
    {
        var modes = new List<(uint, uint)>();
        for (int w = 5; w * 4 < spirv.Length;)
        {
            uint head = BitConverter.ToUInt32(spirv, w * 4);
            if ((head & 0xFFFF) == 16)
            {
                modes.Add((BitConverter.ToUInt32(spirv, (w + 2) * 4), 0));
            }

            w += (int)(head >> 16);
        }

        return modes;
    }

    [Theory]
    [InlineData("SV_DepthGreaterEqual", 14u, "[[depth(greater)]]")]
    [InlineData("SV_DepthLessEqual", 15u, "[[depth(less)]]")]
    [InlineData("SV_Depth", 0u, "[[depth(any)]]")]
    public void ConservativeDepthSemanticsSetTheExecutionModeAndTheMslQualifier(string semantic, uint mode, string qualifier)
    {
        string source = "struct Out { float4 c : SV_Target; float d : " + semantic + "; };\n"
            + "[shader(\"pixel\")] Out PSMain(float4 p : SV_Position) { Out o; o.c = 1; o.d = p.z; return o; }\n";
        var r = Build(source, CompileTarget.SpirV);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        Validate(r, semantic);
        var modes = ExecutionModes(r.Blobs[0].Data.ToArray()).Select(m => m.Mode).ToList();
        Assert.Contains(12u, modes); // DepthReplacing
        Assert.Equal(mode != 0, modes.Contains(mode));
        Assert.DoesNotContain(mode == 14u ? 15u : 14u, modes);
        Assert.Contains(qualifier, Text(source, CompileTarget.Msl));
    }

    // ---- per-entry spec constants and entry order

    private const string SpecEntries = """
        [[vk::constant_id(1)]] const int A = 1;
        [[vk::constant_id(2)]] const int B = 2;
        [[vk::constant_id(3)]] const int C = 3;
        static const int Derived = A * 2 + 1;
        static int Counter = B + 1;
        RWStructuredBuffer<int> O : register(u0);
        [shader("compute")] [numthreads(1, 1, 1)] void UsesA() { O[0] = A + Derived; }
        [shader("compute")] [numthreads(1, 1, 1)] void UsesBC() { O[1] = B + C; }
        [shader("compute")] [numthreads(1, 1, 1)] void UsesCounter() { O[2] = Counter; }
        [shader("compute")] [numthreads(1, 1, 1)] void UsesNone() { O[3] = 5; }
        """;

    [Fact]
    public void AnEntryPointReportsOnlyTheSpecConstantsItReachesThroughStaticInitializers()
    {
        var r = ShaderCompiler.Compile(SpecEntries, "spec.hlsl", null, Ct);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        string Used(string name) => string.Join(",", r.Reflection!.EntryPoints.Single(e => e.Name == name).UsedSpecConstants);
        Assert.Equal("A", Used("UsesA"));
        Assert.Equal("B,C", Used("UsesBC"));
        Assert.Equal("B", Used("UsesCounter"));
        Assert.Equal("", Used("UsesNone"));
        string[] ids = r.Blobs.Select(b => b.EntryPoint + ":" + string.Join("", SpecIds(b.Data.ToArray()))).ToArray();
        Assert.Equal(["UsesA:1", "UsesBC:23", "UsesCounter:2", "UsesNone:"], ids);
    }

    private static List<uint> SpecIds(byte[] spirv)
    {
        var ids = new List<uint>();
        for (int w = 5; w * 4 < spirv.Length;)
        {
            uint head = BitConverter.ToUInt32(spirv, w * 4);
            // OpDecorate <target> SpecId <id>
            if ((head & 0xFFFF) == 71 && BitConverter.ToUInt32(spirv, (w + 2) * 4) == 1)
            {
                ids.Add(BitConverter.ToUInt32(spirv, (w + 3) * 4));
            }

            w += (int)(head >> 16);
        }

        ids.Sort();
        return ids;
    }

    [Fact]
    public void BlobsFollowSourceOrderWhateverOrderTheEntryPointsWereRequestedIn()
    {
        const string source = """
            RWStructuredBuffer<int> O : register(u0);
            [numthreads(1, 1, 1)] void First() { O[0] = 1; }
            [numthreads(1, 1, 1)] void Second() { O[1] = 2; }
            [numthreads(1, 1, 1)] void Third() { O[2] = 3; }
            """;
        var options = new CompileOptions
        {
            EntryPoints =
            [
                new EntryPointRequest("Third", ShaderStage.Compute),
                new EntryPointRequest("First", ShaderStage.Compute),
                new EntryPointRequest("Second", ShaderStage.Compute),
            ],
        };
        var r = ShaderCompiler.Compile(source, "order.hlsl", options, Ct);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        Assert.Equal(["First", "Second", "Third"], r.Blobs.Select(b => b.EntryPoint).ToArray());
    }

    // ---- file errors

    [Fact]
    public void MissingFilesAreDescribedInOurOwnWords()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "osh-missing-" + Guid.NewGuid().ToString("N"), "a.hlsl");
        var r = ShaderCompiler.CompileFile(path, null, Ct);
        var d = Assert.Single(r.Diagnostics);
        Assert.Equal("OSH0003", d.Code);
        Assert.Contains("a folder in the path does not exist", d.Message);
        Assert.Contains(path, d.Message);
        Assert.DoesNotContain("IO_", d.Message);

        var dir = ShaderCompiler.CompileFile(System.IO.Path.GetTempPath(), null, Ct);
        Assert.Equal("OSH0003", Assert.Single(dir.Diagnostics).Code);
        Assert.DoesNotContain("IO_", dir.Diagnostics[0].Message);

        var plain = ShaderCompiler.CompileFile(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "osh-missing-" + Guid.NewGuid().ToString("N") + ".hlsl"), null, Ct);
        Assert.Contains("the file does not exist", Assert.Single(plain.Diagnostics).Message);
        Assert.Contains("osh-missing-", plain.Diagnostics[0].Message);
    }
}
