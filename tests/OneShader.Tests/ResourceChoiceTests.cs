using System;
using System.IO;
using System.Linq;
using Xunit;

namespace OneShader.Tests;

/// <summary>Resource variables chosen at run time: a conditional initializer, assignment under an if, and a call that receives the choice.</summary>
public class ResourceChoiceTests
{
    private static readonly CompileTarget[] All = [CompileTarget.SpirV, CompileTarget.Msl, CompileTarget.Wgsl];

    private const string Pixel = """
        [[vk::binding(0, 0)]] Texture2D<float4> A;
        [[vk::binding(1, 0)]] Texture2D<float4> B;
        [[vk::binding(2, 0)]] SamplerState S;
        [[vk::binding(3, 0)]] cbuffer C { int c; int d; };
        [shader("pixel")] float4 PSMain(float2 uv : TEXCOORD0) : SV_Target
        {
            Texture2D<float4> t = c > 0 ? A : B;
            Texture2D<float4> u;
            if (d > 1) u = A; else u = B;
            if (c > 5) { u = B; }
            return t.Sample(S, uv) + u.Load(int3(0, 0, 0));
        }
        """;

    private static CompileResult Compile(string source, bool optimize = true)
    {
        var r = ShaderCompiler.Compile(source, "t.hlsl", new CompileOptions { Targets = All, Optimize = optimize }, TestContext.Current.CancellationToken);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics.Select(d => d.ToString())));
        Assert.Empty(r.Diagnostics);
        Validate(r);
        return r;
    }

    private static void Validate(CompileResult r)
    {
        string? val = Oracles.Find("spirv-val");
        string? naga = Oracles.Find("naga");
        string work = Path.Combine(Path.GetTempPath(), "osh-choice-" + Guid.NewGuid().ToString("N"));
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

    private static string Text(CompileResult r, CompileTarget target) =>
        System.Text.Encoding.UTF8.GetString(r.Blobs.First(b => b.Target == target).ToArray());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATextureChosenByTernaryOrIfSamplesAndLoadsTheRightOne(bool optimize)
    {
        var r = Compile(Pixel, optimize);
        string wgsl = Text(r, CompileTarget.Wgsl);
        Assert.Contains("textureSample(A", wgsl, StringComparison.Ordinal);
        Assert.Contains("textureSample(B", wgsl, StringComparison.Ordinal);
        Assert.Contains("textureLoad(A", wgsl, StringComparison.Ordinal);
        Assert.Contains("textureLoad(B", wgsl, StringComparison.Ordinal);
        string msl = Text(r, CompileTarget.Msl);
        Assert.Contains("A.sample(", msl, StringComparison.Ordinal);
        Assert.Contains("B.read(", msl, StringComparison.Ordinal);
    }

    [Fact]
    public void BufferSamplerAndCallVariants()
    {
        Compile("""
            StructuredBuffer<uint> A : register(t0);
            StructuredBuffer<uint> B : register(t1);
            ByteAddressBuffer RA : register(t2);
            ByteAddressBuffer RB : register(t3);
            RWStructuredBuffer<uint> O1 : register(u4);
            RWStructuredBuffer<uint> O2 : register(u5);
            Texture2D<float4> T : register(t6);
            SamplerState Near : register(s7);
            SamplerState Lin : register(s8);
            RWStructuredBuffer<float4> Out : register(u9);

            uint Pick(StructuredBuffer<uint> b, uint i) { return b[i] + 1; }
            void Put(RWStructuredBuffer<uint> o, uint i, uint v) { o[i] = v; }

            [shader("compute")] [numthreads(8, 1, 1)]
            void CSMain(uint t : SV_GroupIndex)
            {
                StructuredBuffer<uint> b = (t & 1) ? A : B;
                ByteAddressBuffer r = RA;
                if (t & 2) r = RB;
                RWStructuredBuffer<uint> o = O1;
                if (t & 4) { o = O2; }
                SamplerState s = Near;
                if (t > 3) s = Lin;
                Put(o, t, Pick(b, t) + r.Load(t * 4));
                // a choice passed on, and a choice made from another choice
                StructuredBuffer<uint> b2 = b;
                Out[t] = T.SampleLevel(s, float2(0.5, 0.5), 0) + Pick(t > 5 ? b2 : A, 0);
                // three-way choice, assignment inside a loop
                StructuredBuffer<uint> m = A;
                for (uint k = 0; k < 3; k++) { m = (k == 1) ? B : A; Out[t + 8] = Pick(m, k); }
            }
            """);
    }

    [Fact]
    public void TheLoweredModuleVerifies()
    {
        var r = FrontendCorpusTests.Run(Pixel);
        Assert.Empty(OneShader.IR.IrVerifier.Verify(r.Module!));
    }

    [Fact]
    public void ASelectionRepeatsTheUsePerCandidateUnderOneSwitch()
    {
        var r = ShaderCompiler.Compile(Pixel, "t.hlsl", new CompileOptions { Targets = [CompileTarget.Wgsl] }, TestContext.Current.CancellationToken);
        string wgsl = Text(r, CompileTarget.Wgsl);
        Assert.Contains("switch (", wgsl, StringComparison.Ordinal);
    }

    [Fact]
    public void AResourceArrayElementPickedAtRunTimeCannotBeOneOfTheChoices()
    {
        var r = ShaderCompiler.Compile("""
            Texture2D<float4> Arr[4] : register(t0);
            Texture2D<float4> B : register(t4);
            RWStructuredBuffer<float4> O : register(u5);
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain(uint3 id : SV_DispatchThreadID)
            {
                Texture2D<float4> t = B;
                if (id.x > 1) { t = Arr[id.x]; }
                O[0] = t.Load(int3(0, 0, 0));
            }
            """, "t.hlsl", new CompileOptions(), TestContext.Current.CancellationToken);
        Assert.False(r.Success);
        var d = Assert.Single(r.Diagnostics, x => x.Code == "OSH0331");
        Assert.Equal(7, d.Span.Line);
        Assert.Contains("not fixed", d.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AResourceVariableUsedBeforeAnyAssignmentIsStillOneError()
    {
        var r = ShaderCompiler.Compile("""
            Texture2D<float4> A : register(t0);
            RWStructuredBuffer<float4> O : register(u1);
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain(uint3 id : SV_DispatchThreadID)
            {
                Texture2D<float4> t;
                O[0] = t.Load(int3(0, 0, 0));
                if (id.x > 0) { t = A; }
            }
            """, "t.hlsl", new CompileOptions(), TestContext.Current.CancellationToken);
        Assert.False(r.Success);
        Assert.Contains(r.Diagnostics, x => x.Code == "OSH0331" && x.Span.Line == 6);
        Assert.DoesNotContain(r.Diagnostics, x => x.Code is "OSH7000" or "OSH0399");
    }
}
