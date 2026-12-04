using System.Linq;
using System.Text;
using OneShader.Diagnostics;
using Xunit;

namespace OneShader.Tests;

/// <summary>Hostile or generated input meets a size limit: one diagnostic at the construct that crosses it, and bounded work before that.</summary>
public class CompileLimitTests
{
    private const string Cs = "[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() ";

    private static CompileResult Compile(string text, CompileOptions? o = null) => ShaderCompiler.Compile(text, "main.hlsl", o ?? new CompileOptions());

    private static string[] Errors(CompileResult r) => r.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToArray();

    [Fact]
    public void ManyStatementsStopAtTheInstructionLimit()
    {
        var sb = new StringBuilder("RWStructuredBuffer<int> o : register(u0);\n" + Cs + "{ int x = 0;\n");
        for (int i = 0; i < 20000; i++)
        {
            sb.Append("x += o[").Append(i).Append(" & 7];\n");
        }

        sb.Append("o[0] = x; }\n");
        var r = Compile(sb.ToString(), new CompileOptions { MaxIrInstructions = 10000 });
        Assert.False(r.Success);
        string[] e = Errors(r);
        Assert.Single(e);
        Assert.Contains("error OSH0353: The shader needs more than 10000 IR instructions", e[0]);
        Assert.StartsWith("main.hlsl(", e[0]);
        Assert.True(Compile(sb.ToString()).Success);
    }

    [Fact]
    public void AFileOverTheTokenLimitStopsBeforeEverythingIsLexed()
    {
        var sb = new StringBuilder("RWStructuredBuffer<int> o : register(u0);\n" + Cs + "{ int x = 0;\n");
        for (int i = 0; i < 250000; i++)
        {
            sb.Append("x += o[").Append(i).Append(" & 7];\n");
        }

        sb.Append("o[0] = x; }\n");
        string[] e = Errors(Compile(sb.ToString()));
        Assert.Single(e);
        Assert.Contains("error OSH0128", e[0]);
        Assert.Contains("has more than 2000000 tokens", e[0]);
    }

    private static string Instantiations(int n)
    {
        var sb = new StringBuilder("template<int N> int f() { return N; }\n" + Cs + "{ int x = 0;\n");
        for (int i = 0; i < n; i++)
        {
            sb.Append("x += f<").Append(i).Append(">();\n");
        }

        return sb.Append("}\n").ToString();
    }

    [Fact]
    public void DistinctTemplateInstantiationsStopAtTheLimit()
    {
        string[] e = Errors(Compile(Instantiations(3000)));
        Assert.Single(e);
        Assert.Contains("error OSH0353: The shader instantiates more than 2000 templates", e[0]);
        Assert.StartsWith("main.hlsl(2003,", e[0]);

        Assert.True(Compile(Instantiations(100)).Success);
        Assert.False(Compile(Instantiations(100), new CompileOptions { MaxTemplateInstantiations = 50 }).Success);
    }

    [Theory]
    [InlineData("groupshared float a[65536][65536][65536];\n")]
    [InlineData("static float a[65536][65536];\n")]
    [InlineData("struct S { float4 x[65536]; };\nstruct T { S s[65536]; };\n")]
    [InlineData("struct S { float4 x[65536]; };\nstatic S a[65536];\n")]
    public void ArraysAndStructsOverTheByteLimitAreRefused(string decl)
    {
        var r = Compile(decl + Cs + "{ }\n");
        Assert.False(r.Success);
        string[] e = Errors(r);
        Assert.Contains(e, l => l.Contains("error OSH0353:") && l.Contains("CompileOptions.MaxArrayBytes"));
    }

    [Fact]
    public void ALocalArrayOverTheByteLimitIsRefused()
    {
        string[] e = Errors(Compile(Cs + "{ float a[65536][65536]; a[0][0] = 1; }\n"));
        Assert.Single(e);
        Assert.StartsWith("main.hlsl(1,", e[0]);
        Assert.Contains("OSH0353", e[0]);
    }

    [Fact]
    public void LargeButReasonableArraysStillCompile()
    {
        Assert.True(Compile("groupshared float4 a[2048];\nstatic float b[1024][1024];\n" + Cs + "{ a[0] = 1; b[0][0] = 1; }\n").Success);
    }

    [Fact]
    public void GroupSharedMemoryHasAHardCeilingAndTargetWarnings()
    {
        string two = "groupshared float4 a[8192];\ngroupshared float4 b[8192];\n" + Cs + "{ a[0] = b[0]; }\n";
        var big = Compile("groupshared float4 a[16384];\ngroupshared float4 b[1024];\n" + Cs + "{ a[0] = b[0]; }\n");
        Assert.False(big.Success);
        Assert.Contains(Errors(big), l => l.Contains("OSH0353") && l.Contains("Groupshared memory totals"));

        var wgsl = Compile(two, new CompileOptions { Targets = [CompileTarget.SpirV, CompileTarget.Wgsl, CompileTarget.Msl] });
        Assert.True(wgsl.Success);
        string[] warn = wgsl.Diagnostics.Where(d => d.Code == "OSH0368").Select(d => d.ToString()).ToArray();
        Assert.Equal(2, warn.Length);
        Assert.Contains("WebGPU guarantees only 16384", warn[0]);
        Assert.Contains("Metal allows at most 32768", warn[1]);

        Assert.DoesNotContain(Compile(two).Diagnostics, d => d.Code == "OSH0368");
    }

    private static string Nested(int n) =>
        "template<typename T> struct S { T v; };\nvoid f() { " + string.Concat(Enumerable.Repeat("S<", n)) + "int" + string.Concat(Enumerable.Repeat("> ", n)) + " x; }\n" + Cs + "{ f(); }\n";

    [Theory]
    [InlineData(20)]
    [InlineData(30)]
    [InlineData(50)]
    public void NestedTemplateArgumentListsCompile(int depth) => Assert.True(Compile(Nested(depth)).Success);

    [Fact]
    public void NestedTemplateArgumentListsPastTheStructNestingLimitAreOneLimitError()
    {
        string[] e = Errors(Compile(Nested(100)));
        Assert.Contains(e, l => l.Contains("error OSH0353:") && l.Contains("more than 60 levels deep"));
        Assert.DoesNotContain(e, l => l.Contains("OSH0351"));
    }

    [Fact]
    public void NestedTemplateArgumentListsPastTheParserLimitAreOneSyntaxError()
    {
        string[] e = Errors(Compile(Nested(300)));
        Assert.Single(e);
        Assert.Contains("error OSH0203", e[0]);
    }

    [Fact]
    public void ATemplateBodyIsCheckedForTheArgumentsItIsInstantiatedWith()
    {
        var r = Compile("template<typename T> T f(T a) { return a.x; }\nvoid g() { f(1); }\n" + Cs + "{ g(); }\n");
        Assert.False(r.Success);
        var d = r.Diagnostics.ToArray();
        Assert.Equal("OSH0308", d[0].Code);
        Assert.Equal(1, d[0].Span.Line);
        Assert.Contains("is not a structure or union", d[0].Message);
        Assert.Equal("OSH0354", d[1].Code);
        Assert.Equal(2, d[1].Span.Line);
    }

    [Theory]
    [InlineData("template<typename T> float f(T a) { return a.x; }\nvoid g() { float3 v = 1; float y = f(v); }\n")]
    [InlineData("template<typename T> float f(T a) { float s = 1; return s.x; }\nvoid g() { float y = f(1); }\n")]
    [InlineData("template<typename T> float f(T a) { return a.x; }\nvoid g() { }\n")]
    public void ScalarMemberAccessInTemplatesStillAcceptedWhereDxcAcceptsIt(string decl) =>
        Assert.True(Compile(decl + Cs + "{ g(); }\n").Success);
}
