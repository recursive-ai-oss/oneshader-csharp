using System;
using System.Linq;
using OneShader.Diagnostics;
using OneShader.Reflection;
using Xunit;

namespace OneShader.Tests;

// [[vk::builtin("PointSize")]] on a vertex output.
public sealed partial class StageIoAndIntrinsicTests
{
    private const string PointSizeShader = """
        struct VO { float4 pos : SV_Position; [[vk::builtin("PointSize")]] float ps : PSIZE; float2 uv : TEXCOORD0; };
        [shader("vertex")] VO VSMain(float4 p : POSITION, float2 uv : TEXCOORD0) { VO o; o.pos = p; o.ps = 4.0; o.uv = uv; return o; }
        """;

    [Fact]
    public void PointSizeOutputIsTheBuiltInWithDxcsDeclarations()
    {
        byte[] vs = Valid(PointSizeShader, "VSMain", ShaderStage.Vertex);
        string dis = Disassemble(vs);
        var decorations = InterfaceDecorations(dis);
        Assert.Contains("BuiltIn PointSize", decorations);
        Assert.Contains("BuiltIn Position", decorations);
        Assert.Equal(["Location 0", "Location 0", "Location 1"], decorations.Where(d => d.StartsWith("Location", StringComparison.Ordinal)).ToArray());

        // DXC declares no capability beyond Shader for it, and gives the TEXCOORD0 output location 0.
        string dxc = DxcDisassemble(PointSizeShader, "VSMain", "vs_6_0");
        Assert.Contains("BuiltIn PointSize", dxc, StringComparison.Ordinal);
        Assert.Equal(dxc.Split('\n').Where(l => l.Contains("OpCapability", StringComparison.Ordinal)).Select(l => l.Trim()), dis.Split('\n').Where(l => l.Contains("OpCapability", StringComparison.Ordinal)).Select(l => l.Trim()));
    }

    [Fact]
    public void PointSizeIsABuiltInInReflectionAndTakesNoLocation()
    {
        var r = ShaderCompiler.Compile(PointSizeShader, "t.hlsl", new CompileOptions { Targets = [CompileTarget.SpirV, CompileTarget.Msl, CompileTarget.Wgsl] }, TestContext.Current.CancellationToken);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        var outs = r.Reflection!.EntryPoints.Single().Outputs;
        Assert.Equal(BuiltIn.PointSize, outs.Single(o => o.Name == "ps").BuiltIn);
        Assert.Equal(0u, outs.Single(o => o.Name == "uv").Location);
    }

    [Fact]
    public void PointSizeIsPointSizeInMslAndLeftOutOfWgsl()
    {
        var r = ShaderCompiler.Compile(PointSizeShader, "t.hlsl", new CompileOptions { Targets = [CompileTarget.Msl, CompileTarget.Wgsl] }, TestContext.Current.CancellationToken);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        string msl = r.Blobs.Single(b => b.Target == CompileTarget.Msl).AsText();
        Assert.Contains("float ps [[point_size]];", msl, StringComparison.Ordinal);
        Assert.Contains("user(locn0)", msl, StringComparison.Ordinal);
        string wgsl = r.Blobs.Single(b => b.Target == CompileTarget.Wgsl).AsText();
        Assert.Contains("@builtin(position)", wgsl, StringComparison.Ordinal);
        Assert.Contains("@location(0)", wgsl, StringComparison.Ordinal);
        // The member is dropped completely: no output field, no variable, no store.
        Assert.DoesNotContain("ps", wgsl, StringComparison.Ordinal);
        Assert.DoesNotContain("4.0", wgsl, StringComparison.Ordinal);

        // A value that is read back is still computed into a variable, so such a shader keeps compiling.
        var back = ShaderCompiler.Compile(PointSizeShader.Replace("o.ps = 4.0;", "o.ps = 4.0; o.uv += o.ps;", StringComparison.Ordinal), "t.hlsl", new CompileOptions { Targets = [CompileTarget.Wgsl], Optimize = false }, TestContext.Current.CancellationToken);
        Assert.True(back.Success, string.Join("\n", back.Diagnostics));
    }

    [Fact]
    public void UnsupportedBuiltInNamesAndPixelInputsAreDiagnosed()
    {
        var r = Compile("struct VO { float4 pos : SV_Position; [[vk::builtin(\"BaseVertex\")]] float ps : PSIZE; };\nVO VSMain() { VO o; o.pos = 0; o.ps = 1; return o; }\n", "VSMain", ShaderStage.Vertex);
        var d = Assert.Single(r.Diagnostics, x => x.Code == "OSH0350");
        Assert.Equal(("t.hlsl", 1, 39), (d.Span.Path, d.Span.Line, d.Span.Column));
        Assert.Contains("only \"PointSize\" is", d.Message, StringComparison.Ordinal);

        var p = Compile("struct PI { float4 pos : SV_Position; [[vk::builtin(\"PointSize\")]] float ps : PSIZE; };\nfloat4 PSMain(PI i) : SV_Target { return i.ps; }\n", "PSMain", ShaderStage.Pixel);
        var e = Assert.Single(p.Diagnostics, x => x.Code == "OSH0340");
        Assert.Equal(1, e.Span.Line);
    }

    private const string PointSizeResultShader = """
        [[vk::builtin("PointSize")]] [shader("vertex")] float VSMain(float4 p : POSITION, out float4 pos : SV_Position, out float2 uv : TEXCOORD0) : PSIZE
        {
            pos = p;
            uv = p.xy;
            return 4.0;
        }
        """;

    private const string PointSizeOutParameterShader = """
        [shader("vertex")] void VSMain(float4 p : POSITION, out float4 pos : SV_Position, [[vk::builtin("PointSize")]] out float ps : PSIZE, out float2 uv : TEXCOORD0)
        {
            pos = p;
            ps = 4.0;
            uv = p.xy;
        }
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PointSizeOnTheResultOrAnOutParameterIsTheBuiltIn(bool outParameter)
    {
        string src = outParameter ? PointSizeOutParameterShader : PointSizeResultShader;
        string dis = Disassemble(Valid(src, "VSMain", ShaderStage.Vertex));
        var decorations = InterfaceDecorations(dis);
        Assert.Contains("BuiltIn PointSize", decorations);
        Assert.Contains("Location 0", decorations);

        var r = ShaderCompiler.Compile(src, "t.hlsl", new CompileOptions { Targets = [CompileTarget.Msl, CompileTarget.Wgsl] }, TestContext.Current.CancellationToken);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        string msl = r.Blobs.Single(b => b.Target == CompileTarget.Msl).AsText();
        Assert.Contains(outParameter ? "float ps [[point_size]];" : "float result [[point_size]];", msl, StringComparison.Ordinal);
        Assert.Contains("user(locn0)", msl, StringComparison.Ordinal);
        string wgsl = r.Blobs.Single(b => b.Target == CompileTarget.Wgsl).AsText();
        Assert.Contains("@builtin(position)", wgsl, StringComparison.Ordinal);
        Assert.True(wgsl.Contains("@location(0) VSMain_uv", StringComparison.Ordinal), wgsl);
        Assert.DoesNotContain(outParameter ? "ps" : "result", wgsl, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[shader(\"vertex\")] void VSMain(float4 p : POSITION, [[vk::builtin(\"PointSize\")]] float ps : PSIZE, out float4 pos : SV_Position) { pos = p * ps; }")]
    [InlineData("[shader(\"vertex\")] void VSMain(float4 p : POSITION, out float4 pos : SV_Position, [[vk::builtin(\"PointSize\")]] out float2 ps : PSIZE) { pos = p; ps = 4.0; }")]
    public void PointSizeOnAnInputOrANonFloatIsAnAttributeError(string body)
    {
        var r = Compile("// x\n" + body + "\n", "VSMain", ShaderStage.Vertex);
        var d = Assert.Single(r.Diagnostics, x => x.Severity == DiagnosticSeverity.Error);
        Assert.Equal("OSH0340", d.Code);
        Assert.Equal(2, d.Span.Line);
    }
}
