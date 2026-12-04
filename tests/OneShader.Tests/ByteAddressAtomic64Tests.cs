using System;
using System.IO;
using System.Linq;
using OneShader.Reflection;
using Xunit;

namespace OneShader.Tests;

/// <summary>The shader model 6.6 64-bit atomic methods of RWByteAddressBuffer on every target.</summary>
public sealed class ByteAddressAtomic64Tests
{
    private const string All = """
        [[vk::binding(0, 0)]] RWByteAddressBuffer U;
        [shader("compute")] [numthreads(1, 1, 1)]
        void CSMain(uint3 id : SV_DispatchThreadID)
        {
            uint64_t o;
            U.InterlockedAdd64(0, 5ull, o);
            U.InterlockedMax64(8, (uint64_t)id.x);
            U.InterlockedCompareExchange64(16, 1ull, 2ull, o);
            U.Store2(24, uint2((uint)o, (uint)(o >> 32)));
        }
        """;

    private const string MinMax = """
        [[vk::binding(0, 0)]] RWByteAddressBuffer U;
        [shader("compute")] [numthreads(1, 1, 1)]
        void CSMain(uint3 id : SV_DispatchThreadID)
        {
            U.InterlockedMax64(8 * id.x, (uint64_t)id.x);
            U.InterlockedMin64(0, 5ull);
        }
        """;

    private static CompileResult Compile(string src, bool optimize, params CompileTarget[] targets) =>
        ShaderCompiler.Compile(src, "t.hlsl", new CompileOptions { Targets = targets, Optimize = optimize }, TestContext.Current.CancellationToken);

    /// <summary>Capabilities and decorations of a SPIR-V module, read word by word.</summary>
    private static (bool Int64Atomics, int Aliased, int Variables64) Scan(byte[] spirv)
    {
        var words = new uint[spirv.Length / 4];
        Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);
        bool cap = false;
        int aliased = 0;
        for (int at = 5; at < words.Length;)
        {
            int count = (int)(words[at] >> 16);
            uint op = words[at] & 0xFFFF;
            if (count == 0)
            {
                break;
            }

            if (op == 17 && words[at + 1] == 12)
            {
                cap = true; // OpCapability Int64Atomics
            }

            if (op == 71 && words[at + 2] == 20)
            {
                aliased++; // OpDecorate Aliased
            }

            at += count;
        }

        return (cap, aliased, 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SpirvAddressesTheBufferThroughAnAliased64BitView(bool optimize)
    {
        var r = Compile(All, optimize, CompileTarget.SpirV);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        var scan = Scan(r.Blobs.Single().ToArray());
        Assert.True(scan.Int64Atomics);
        Assert.Equal(2, scan.Aliased);
        Assert.Equal(DeviceFeatures.Int64 | DeviceFeatures.Int64Atomics, r.Reflection!.EntryPoints[0].RequiredFeatures);

        string? val = Oracles.Find("spirv-val");
        Assert.SkipUnless(val is not null, "spirv-val is not installed");
        string dir = Path.Combine(Path.GetTempPath(), "osh-a64-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "t.spv");
            File.WriteAllBytes(file, r.Blobs[0].ToArray());
            var run = Oracles.Run(val, ["--target-env", "vulkan1.2", file], dir);
            Assert.True(run.ExitCode == 0, run.Output);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void SpirvOutputIsDeterministic()
    {
        var a = Compile(All, true, CompileTarget.SpirV).Blobs.Single().ToArray();
        var b = Compile(All, true, CompileTarget.SpirV).Blobs.Single().ToArray();
        Assert.Equal(a, b);
    }

    [Fact]
    public void MslKeepsUnsignedMinAndMaxAndRefusesTheRestAtTheirLine()
    {
        var refused = Compile(All, true, CompileTarget.Msl);
        Assert.False(refused.Success);
        var d = refused.Diagnostics.First(x => x.Code == "OSH5102");
        Assert.Equal((6, 5), (d.Span.Line, d.Span.Column));

        var ok = Compile(MinMax, true, CompileTarget.Msl);
        Assert.True(ok.Success, string.Join("\n", ok.Diagnostics));
        string msl = ok.Blobs.Single().AsText();
        Assert.Contains("atomic_max_explicit((device atomic_ulong*)", msl, StringComparison.Ordinal);
        Assert.Contains("atomic_min_explicit((device atomic_ulong*)", msl, StringComparison.Ordinal);
    }

    [Fact]
    public void WgslRefusesThemAtTheFirstUse()
    {
        var r = Compile(All, true, CompileTarget.Wgsl);
        Assert.False(r.Success);
        var d = r.Diagnostics.First(x => x.Code == "OSH5202");
        Assert.Equal((6, 5), (d.Span.Line, d.Span.Column));
    }

    [Fact]
    public void MisuseIsReportedOnTheCall()
    {
        // A read-only buffer has no atomics; the original value of a 64-bit method must be assignable.
        var ro = Compile("ByteAddressBuffer U;\n[shader(\"compute\")] [numthreads(1,1,1)]\nvoid CSMain() {\n    U.InterlockedAdd64(0, 1ull);\n}\n", true, CompileTarget.SpirV);
        Assert.False(ro.Success);
        Assert.Equal(4, ro.Diagnostics.First(x => x.Severity == Diagnostics.DiagnosticSeverity.Error).Span.Line);

        var arity = Compile("RWByteAddressBuffer U;\n[shader(\"compute\")] [numthreads(1,1,1)]\nvoid CSMain() {\n    U.InterlockedCompareExchange64(0, 1ull);\n}\n", true, CompileTarget.SpirV);
        Assert.False(arity.Success);
        Assert.Equal(4, arity.Diagnostics.First(x => x.Severity == Diagnostics.DiagnosticSeverity.Error).Span.Line);
    }
}
