using System.Linq;
using OneShader.Diagnostics;
using Xunit;

namespace OneShader.Tests;

/// <summary>Invalid HLSL that DXC rejects is rejected here at the same place, and the valid forms DXC accepts compile.</summary>
public class DxcRejectedFormsTests
{
    private static string[] Errors(string text) =>
        ShaderCompiler.Compile(text, "main.hlsl", new CompileOptions(), TestContext.Current.CancellationToken).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToArray();

    private static string[] All(string text) =>
        ShaderCompiler.Compile(text, "main.hlsl", new CompileOptions(), TestContext.Current.CancellationToken).Diagnostics.Select(d => d.ToString()).ToArray();

    [Theory]
    [InlineData("GroupMemoryBarrier();", "[shader(\"vertex\")] float4 main() : SV_Position", 50)]
    [InlineData("GroupMemoryBarrierWithGroupSync();", "[shader(\"vertex\")] float4 main() : SV_Position", 50)]
    [InlineData("AllMemoryBarrierWithGroupSync();", "[shader(\"pixel\")] float4 main() : SV_Target", 47)]
    public void GroupBarrierInAGraphicsEntryPointIsAnError(string call, string head, int col)
    {
        var e = Errors(head + " { " + call + " return 0; }");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1," + col.ToString(System.Globalization.CultureInfo.InvariantCulture) + "): error OSH0314: '" + call[..^3], e[0]);
    }

    [Fact]
    public void GroupBarrierReachedThroughAHelperIsReportedAtTheCall()
    {
        var e = Errors("void g() { GroupMemoryBarrierWithGroupSync(); }\n[shader(\"vertex\")] float4 main() : SV_Position { g(); return 0; }");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,12): error OSH0314: 'GroupMemoryBarrierWithGroupSync'", e[0]);
    }

    [Fact]
    public void GroupBarrierInAComputeEntryPointIsAccepted() =>
        Assert.Empty(Errors("groupshared float a;\n[shader(\"compute\")] [numthreads(4,1,1)] void main() { a = 1; GroupMemoryBarrierWithGroupSync(); }"));

    [Fact]
    public void NumthreadsWithOneArgumentPointsAtTheArgument()
    {
        var e = Errors("[shader(\"compute\")] [numthreads(1)] void main() {}");
        Assert.Equal(["main.hlsl(1,33): error OSH0340: 'numthreads' takes exactly three arguments, [numthreads(x, y, z)], but 1 was given."], e);
    }

    [Fact]
    public void NumthreadsWithTwoArgumentsPointsAtTheLastArgument()
    {
        var e = Errors("[shader(\"compute\")] [numthreads(1, 1)] void main() {}");
        Assert.Equal(["main.hlsl(1,36): error OSH0340: 'numthreads' takes exactly three arguments, [numthreads(x, y, z)], but 2 were given."], e);
    }

    [Fact]
    public void NumthreadsWithFourArgumentsPointsAtTheExtraOne()
    {
        var e = Errors("[shader(\"compute\")] [numthreads(1, 1, 1, 1)] void main() {}");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,42): error OSH0340: 'numthreads' takes exactly three arguments", e[0]);
    }

    [Theory]
    [InlineData("1, 1, 65", "main.hlsl(1,39): error OSH0320: numthreads Z must be between 1 and 64, but it is 65.")]
    [InlineData("1025, 1, 1", "main.hlsl(1,33): error OSH0320: numthreads X must be between 1 and 1024, but it is 1025.")]
    [InlineData("1, 1025, 1", "main.hlsl(1,36): error OSH0320: numthreads Y must be between 1 and 1024, but it is 1025.")]
    [InlineData("0, 1, 1", "main.hlsl(1,33): error OSH0320: numthreads X must be between 1 and 1024, but it is 0.")]
    public void NumthreadsOutsideItsRangeIsAnErrorAtTheValue(string args, string expected)
    {
        Assert.Equal([expected], Errors("[shader(\"compute\")] [numthreads(" + args + ")] void main() {}"));
    }

    [Fact]
    public void NumthreadsProductOverTheLimitIsAnError()
    {
        var e = Errors("[shader(\"compute\")] [numthreads(32, 32, 2)] void main() {}");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,21): error OSH0320: The thread group has 2048 threads (32 * 32 * 2); the most allowed is 1024.", e[0]);
    }

    [Theory]
    [InlineData("1024, 1, 1")]
    [InlineData("16, 16, 4")]
    [InlineData("1, 1, 64")]
    public void NumthreadsAtTheLimitsIsAccepted(string args) =>
        Assert.Empty(Errors("[shader(\"compute\")] [numthreads(" + args + ")] void main() {}"));

    [Fact]
    public void TwoConflictingShaderAttributesAreAnError()
    {
        var e = Errors("[shader(\"compute\")] [shader(\"pixel\")] [numthreads(1,1,1)] void main() {}");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,21): error OSH0340: A function has one [shader(...)] attribute", e[0]);
    }

    [Fact]
    public void DiscardInAComputeEntryPointIsAnError()
    {
        var e = Errors("[shader(\"compute\")] [numthreads(1,1,1)] void main() { discard; }");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,55): error OSH0313: 'discard' discards a pixel", e[0]);
    }

    [Fact]
    public void DiscardReachedFromAVertexEntryPointThroughAHelperIsAnError()
    {
        var e = Errors("void g() { discard; }\n[shader(\"vertex\")] float4 main() : SV_Position { g(); return 0; }");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,12): error OSH0313:", e[0]);
    }

    [Fact]
    public void DiscardAndClipInAPixelEntryPointAreAccepted() =>
        Assert.Empty(Errors("[shader(\"pixel\")] float4 main(float4 c : COLOR) : SV_Target { if (c.x < 0) discard; clip(c.y); return c; }"));

    [Fact]
    public void PackoffsetOnAStructMemberIsAnErrorAtTheKeyword()
    {
        var e = Errors("struct S { float a : packoffset(c0); };\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() {}");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,22): error OSH0332: packoffset is only allowed on the members of a cbuffer", e[0]);
    }

    [Fact]
    public void PackoffsetOnAGlobalIsAnErrorAtTheKeyword()
    {
        var e = Errors("float4 x : packoffset(c0);\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() {}");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,12): error OSH0332: packoffset is only allowed on the members of a cbuffer", e[0]);
    }

    [Fact]
    public void PackoffsetInACbufferIsAccepted() =>
        Assert.Empty(Errors("cbuffer C { float4 a : packoffset(c0); float b : packoffset(c1.y); };\nRWStructuredBuffer<float> O;\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() { O[0] = a.x + b; }"));

    [Fact]
    public void DuplicateEnumeratorIsAnErrorAtTheSecondName()
    {
        var e = Errors("enum E { A, A };\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() {}");
        Assert.Equal(["main.hlsl(1,13): error OSH0301: The enumerator 'A' is already declared in this enum. Rename or remove one of them."], e);
    }

    [Fact]
    public void EmptyArgumentAfterACommaIsExpectedExpressionAtTheParenthesis()
    {
        var e = All("int g(int a, int b) { return a; }\nstatic int v = g(1, );");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(2,21): error OSH0201: Expected an expression after ','", e[0]);
    }

    [Fact]
    public void EmptyParameterAfterACommaIsExpectedType()
    {
        var e = Errors("void f(int a, ) {}");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,15): error OSH0204: Expected a parameter type after ','", e[0]);
    }

    [Theory]
    [InlineData("SamplerState", "")]
    [InlineData("SamplerComparisonState", "")]
    public void SamplerStateBlockIsAWarningAndIgnored(string type, string _)
    {
        string src = "Texture2D<float4> Tex : register(t0);\n" + type + " Res : register(s3) { Filter = MIN_MAG_MIP_LINEAR; AddressU = Wrap; };\n"
            + "RWStructuredBuffer<float4> O : register(u1);\n"
            + "[shader(\"compute\")] [numthreads(1, 1, 1)] void main() { O[0] = Tex.SampleLevel(Res, float2(0.5, 0.5), 0); }";
        if (type == "SamplerComparisonState")
        {
            src = src.Replace("Tex.SampleLevel(Res, float2(0.5, 0.5), 0)", "Tex.SampleCmpLevelZero(Res, float2(0.5, 0.5), 0.5)");
        }

        var r = ShaderCompiler.Compile(src, "main.hlsl", new CompileOptions(), TestContext.Current.CancellationToken);
        Assert.True(r.Success);
        var w = Assert.Single(r.Diagnostics);
        Assert.StartsWith("main.hlsl(2," + (type == "SamplerState" ? 33 : 43) + "): warning OSH0368: The state block on the sampler 'Res' has no effect", w.ToString());
        Assert.Contains(r.Reflection!.Resources, b => b.Name == "Res" && b.Slots.Any(t => t.Target == CompileTarget.SpirV && t.Binding == 3));
    }

    [Fact]
    public void StateBlockOnANonSamplerIsAnError()
    {
        var e = Errors("Texture2D<float4> T { Filter = X; };\n[shader(\"compute\")] [numthreads(1, 1, 1)] void main() {}");
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,21): error OSH0351:", e[0]);
    }

    [Fact]
    public void AndOrSelectOnBoolVectorsCompileOnEveryTarget()
    {
        const string src = "RWStructuredBuffer<uint> Out : register(u0);\nStructuredBuffer<uint> In : register(t1);\n"
            + "[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() {\n"
            + "  bool3 p = bool3(In[0] != 0, In[1] != 0, In[2] != 0); bool3 q = bool3(In[3] != 0, In[4] != 0, In[5] != 0);\n"
            + "  bool3 a = and(p, q); bool3 o = or(p, q); bool s = and(p.x, true) || or(false, q.y);\n"
            + "  int3 pick = select(a, int3(1, 2, 3), int3(4, 5, 6));\n"
            + "  Out[0] = (uint)a.x + (uint)o.y + (uint)s + (uint)pick.z; }";
        var r = ShaderCompiler.Compile(src, "main.hlsl", new CompileOptions { Targets = [CompileTarget.SpirV, CompileTarget.Msl, CompileTarget.Wgsl] }, TestContext.Current.CancellationToken);
        Assert.Empty(r.Diagnostics);
        Assert.Equal(3, r.Blobs.Count);
    }

    [Fact]
    public void StaticConstMemberIsReadThroughTheTypeName()
    {
        const string src = "struct S { static const int K = 3; static const float W = 0.5; int x; };\nRWStructuredBuffer<uint> Out : register(u0);\n"
            + "[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() {\n"
            + "  int i = (int)Out[0]; Out[1] = asuint((int)(S::K)); Out[2] = asuint((float)(S::W)); Out[3] = asuint((int)(S::K + i)); Out[4] = S::K; }";
        var r = ShaderCompiler.Compile(src, "main.hlsl", new CompileOptions(), TestContext.Current.CancellationToken);
        Assert.Empty(r.Diagnostics);
        Assert.True(r.Success);
    }
}
