using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OneShader.Diagnostics;
using OneShader.Lexing;
using OneShader.Preprocessing;
using Xunit;

namespace OneShader.Tests;

/// <summary>Hostile input: every limit ends the run with its diagnostic, with memory bounded by the limits, and no option value throws.</summary>
public class PreprocessorSafetyTests
{
    private static Dictionary<string, string> Chain(int length)
    {
        var files = new Dictionary<string, string>();
        for (int i = 0; i < length; i++)
        {
            files[$"c{i}.h"] = $"#include \"c{i + 1}.h\"\n";
        }

        files[$"c{length}.h"] = "int end;\n";
        return files;
    }

    private static string[] Codes(DiagnosticBag bag) => bag.Items.Select(d => d.Code).ToArray();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void IncludeDepthLimitsAtOrBelowTwoReportTheLimit(int depth)
    {
        (_, DiagnosticBag d) = Pp.Run("#include \"c0.h\"\n", Chain(100), new PreprocessorOptions { MaxIncludeDepth = depth });
        Assert.Equal(["OSH0122"], Codes(d));
    }

    [Fact]
    public void IncludeDepthLimitWithoutAnyIncludeIsHarmless()
    {
        (PreprocessResult r, DiagnosticBag d) = Pp.Run("int a;\n", options: new PreprocessorOptions { MaxIncludeDepth = -1 });
        Assert.Empty(d.Items);
        Assert.Equal(["int", "a", ";"], Pp.Texts(r));
    }

    [Fact]
    public void IncludeDepthLimitAllowsExactlyThatManyLevels()
    {
        (_, DiagnosticBag ok) = Pp.Run("#include \"c0.h\"\n", Chain(1), new PreprocessorOptions { MaxIncludeDepth = 3 });
        Assert.Empty(ok.Items);
        (_, DiagnosticBag deep) = Pp.Run("#include \"c0.h\"\n", Chain(5), new PreprocessorOptions { MaxIncludeDepth = 3 });
        Assert.Equal(["OSH0122"], Codes(deep));
    }

    public static TheoryData<int> Extremes => new() { 0, 1, -1, int.MinValue, int.MaxValue };

    // Every numeric option, at values a caller (or a build property) could plausibly pass, on input that uses
    // includes, macros, nesting and pasting: the result is diagnostics or tokens, never an exception.
    [Theory]
    [MemberData(nameof(Extremes))]
    public void NoOptionValueThrows(int value)
    {
        var files = Chain(4);
        files["m.h"] = "#define P(a,b) a##b\n#define F(x) x x\nint P(q,r) = F(F(F(1)));\n";
        const string Main = "#include \"c0.h\"\n#include \"m.h\"\n#define G(x) F(x)\nint z = G(G(2));\n";
        foreach (Action<PreprocessorOptions> set in new Action<PreprocessorOptions>[]
        {
            o => o.MaxIncludeDepth = value,
            o => o.MaxIncludeCount = value,
            o => o.MaxExpansionSteps = value,
            o => o.MaxOutputTokens = value,
            o => o.MaxMacroNesting = value,
        })
        {
            var opt = new PreprocessorOptions();
            set(opt);
            (PreprocessResult r, DiagnosticBag d) = Pp.Run(Main, new Dictionary<string, string>(files), opt);
            Assert.NotNull(r);
            Assert.All(d.Items, x => Assert.StartsWith("OSH", x.Code, StringComparison.Ordinal));
        }
    }

    private static (PreprocessResult R, DiagnosticBag D, long Allocated) Measure(string source)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        (PreprocessResult r, DiagnosticBag d) = Pp.Run(source);
        return (r, d, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // Total allocation (not peak) is bounded far below what these inputs used to take (several GiB); the
    // peak working set measured by a probe is a fraction of this.
    private const long AllocationBound = 1L << 30;

    [Fact]
    public void DoublingChainOfAThousandMacrosStopsAtTheLimit()
    {
        var sb = new StringBuilder("#define A0 1,\n");
        for (int i = 1; i <= 1000; i++)
        {
            sb.Append("#define A").Append(i).Append(" A").Append(i - 1).Append(" A").Append(i - 1).Append('\n');
        }

        sb.Append("int x[] = { A1000 };\n");
        (_, DiagnosticBag d, long alloc) = Measure(sb.ToString());
        Assert.Equal(["OSH0128"], Codes(d));
        Assert.True(alloc < AllocationBound, $"allocated {alloc} bytes");
    }

    [Fact]
    public void FunctionMacroThatQuadruplesItsArgumentStopsAtTheLimit()
    {
        string src = "#define F(x) x x x x\nint a[] = { " + string.Concat(Enumerable.Repeat("F(", 20)) + "1" + new string(')', 20) + " };\n";
        (_, DiagnosticBag d, long alloc) = Measure(src);
        Assert.Equal(["OSH0128"], Codes(d));
        Assert.True(alloc < AllocationBound, $"allocated {alloc} bytes");
    }

    [Fact]
    public void HundredThousandNestedCallsStopAtTheNestingLimit()
    {
        string src = "#define F(x) x\nint a = " + string.Concat(Enumerable.Repeat("F(", 100_000)) + "1" + new string(')', 100_000) + ";\n";
        (_, DiagnosticBag d, long alloc) = Measure(src);
        Assert.Equal(["OSH0127"], Codes(d));
        Assert.True(alloc < AllocationBound, $"allocated {alloc} bytes");
    }

    [Fact]
    public void NestingBelowTheLimitStillExpands()
    {
        string src = "#define F(x) x\nint a = " + string.Concat(Enumerable.Repeat("F(", 100)) + "1" + new string(')', 100) + ";\n";
        (PreprocessResult r, DiagnosticBag d) = Pp.Run(src);
        Assert.Empty(d.Items);
        Assert.Equal(["int", "a", "=", "1", ";"], Pp.Texts(r));
    }

    [Fact]
    public void DeepNestingInAnArgumentThatIsNeverExpandedIsNotRefused()
    {
        string src = "#define F(x) x\n#define S(x) #x\nconst char* a = S(" + string.Concat(Enumerable.Repeat("F(", 300)) + "1" + new string(')', 300) + ");\n";
        (_, DiagnosticBag d) = Pp.Run(src);
        Assert.Empty(d.Items);
    }

    [Fact]
    public void HundredThousandPastesJoinInLinearTime()
    {
        string src = "#define P(a) a" + string.Concat(Enumerable.Repeat("##a", 100_000)) + "\nint P(x);\n";
        (PreprocessResult r, DiagnosticBag d, long alloc) = Measure(src);
        Assert.Empty(d.Items);
        Assert.Equal(["int", new string('x', 100_001), ";"], Pp.Texts(r));
        Assert.True(alloc < AllocationBound / 4, $"allocated {alloc} bytes");
    }

    [Fact]
    public void PastedTokenStillMustBeValid()
    {
        (_, DiagnosticBag d) = Pp.Run("#define J(a,b) a##b\nint x = J(+,1);\n");
        Assert.Equal(["OSH0126"], Codes(d));
        (PreprocessResult r, DiagnosticBag ok) = Pp.Run("#define J(a,b,c) a##b##c\nint J(x,1,_y) = J(1,2,3);\n");
        Assert.Empty(ok.Items);
        Assert.Equal(["int", "x1_y", "=", "123", ";"], Pp.Texts(r));
    }

    [Theory]
    [InlineData("#if 1 / 0\nint a;\n#endif\n")]
    [InlineData("#if 1 % 0\nint a;\n#endif\n")]
    [InlineData("#if 5 / (2 - 2)\nint a;\n#endif\n")]
    public void DivisionByZeroInAConditionHasItsOwnCode(string src)
    {
        (_, DiagnosticBag d) = Pp.Run(src);
        Assert.Equal(["OSH0130"], Codes(d));
        Assert.Equal(1, d.Items[0].Span.Line);
    }

    [Fact]
    public void DivisionByZeroInAnUnevaluatedBranchIsFine()
    {
        (_, DiagnosticBag d) = Pp.Run("#if 0 && (1 / 0)\n#endif\n#if 1 || (1 % 0)\n#endif\n");
        Assert.Empty(d.Items);
    }

    // The accepted and rejected sets below are what DXC does with the same literals (checked with a released binary).
    [Theory]
    [InlineData("u")]
    [InlineData("U")]
    [InlineData("l")]
    [InlineData("L")]
    [InlineData("ul")]
    [InlineData("uL")]
    [InlineData("Ul")]
    [InlineData("UL")]
    [InlineData("lu")]
    [InlineData("lU")]
    [InlineData("Lu")]
    [InlineData("LU")]
    [InlineData("ll")]
    [InlineData("LL")]
    [InlineData("ull")]
    [InlineData("uLL")]
    [InlineData("Ull")]
    [InlineData("ULL")]
    [InlineData("llu")]
    [InlineData("LLu")]
    [InlineData("llU")]
    [InlineData("LLU")]
    public void IntegerSuffixesDxcAcceptAreIntegers(string suffix)
    {
        foreach (string body in new[] { "1", "0x1F" })
        {
            Token t = Assert.Single(Lexer.Lex(new SourceFile("t.hlsl", body + suffix)), x => x.Kind != TokenKind.EndOfFile);
            Assert.Equal(TokenKind.IntLiteral, t.Kind);
        }
    }

    [Theory]
    [InlineData("lL")]
    [InlineData("Ll")]
    [InlineData("lul")]
    [InlineData("lLu")]
    [InlineData("ulu")]
    [InlineData("uu")]
    [InlineData("lll")]
    [InlineData("ullu")]
    [InlineData("uul")]
    [InlineData("ulL")]
    public void IntegerSuffixesDxcRejectAreInvalidNumbers(string suffix)
    {
        var bag = new DiagnosticBag();
        List<Token> toks = Lexer.Lex(new SourceFile("t.hlsl", "x = 1" + suffix + ";"), bag);
        Assert.Equal(TokenKind.InvalidNumber, toks[2].Kind);
        Assert.Equal(["OSH0103"], Codes(bag));
        Assert.Equal(5, bag.Items[0].Span.Column);
        Assert.Contains($"'1{suffix}'", bag.Items[0].Message, StringComparison.Ordinal);
    }
}
