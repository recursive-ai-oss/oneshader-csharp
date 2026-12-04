using System;
using System.IO;
using System.Linq;
using OneShader.IR;
using Xunit;

namespace OneShader.Tests;

/// <summary>Declaration forms that DXC accepts: forward-declared structs, using-directives, unsized array parameters, scalar-to-struct casts, qualified base calls, tbuffer and bit-fields.</summary>
public class DeclarationFormTests
{
    private const string Entry = "[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() {}\n";

    private static string[] Lines(string source) =>
        FrontendCorpusTests.Run(source).Diagnostics.Items
            .Select(d => $"{d.Span.Line},{d.Span.Column} {d.Severity} {d.Code}: {d.Message}").ToArray();

    private static CompileResult Compile(string source, bool optimize = true, params CompileTarget[] targets)
    {
        var r = ShaderCompiler.Compile(source, "forms.hlsl", new CompileOptions { Targets = targets.Length == 0 ? [CompileTarget.SpirV] : targets, Optimize = optimize }, TestContext.Current.CancellationToken);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        return r;
    }

    private static void SpirvValidates(byte[] blob)
    {
        string? val = Oracles.Find("spirv-val");
        if (val is null)
        {
            return;
        }

        string dir = Path.Combine(Path.GetTempPath(), "osh-forms-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "m.spv");
            File.WriteAllBytes(file, blob);
            var (code, output) = Oracles.Run(val, ["--target-env", "vulkan1.2", file], dir);
            Assert.True(code == 0, output);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- forward declarations

    [Fact]
    public void StructDeclaredBeforeItsDefinition()
    {
        Assert.Empty(Lines("struct S;\nstruct S { int a; };\nstatic S s;\nint f() { return s.a; }\n" + Entry));
    }

    [Fact]
    public void StructDefinedTwiceIsStillAnError()
    {
        var l = Lines("struct S;\nstruct S { int a; };\nstruct S { int b; };\n" + Entry);
        Assert.Single(l);
        Assert.Contains("OSH0301", l[0], StringComparison.Ordinal);
        Assert.StartsWith("3,8 ", l[0], StringComparison.Ordinal);
    }

    [Fact]
    public void StructUsedButNeverDefinedIsReportedAtTheUse()
    {
        var l = Lines("struct S;\nint f() { S s; return 0; }\n" + Entry);
        Assert.Contains(l, x => x.StartsWith("2,", StringComparison.Ordinal) && x.Contains("OSH0300", StringComparison.Ordinal));
    }

    // ---- using namespace

    [Fact]
    public void UsingNamespaceMakesItsNamesVisible()
    {
        Assert.Empty(Lines("namespace N { static int k = 2; int f() { return k; } }\nusing namespace N;\nint g() { return f() + k; }\n" + Entry));
    }

    [Fact]
    public void UsingNamespaceInsideAnotherNamespaceAndQualified()
    {
        Assert.Empty(Lines("namespace A { namespace B { int one() { return 1; } } }\nnamespace C { using namespace A::B; int two() { return one() + one(); } }\nint g() { return C::two(); }\n" + Entry));
    }

    [Fact]
    public void UsingNamespaceThatDoesNotExistNamesTheLine()
    {
        var l = Lines("using namespace Nope;\n" + Entry);
        Assert.Equal(["1,17 Error OSH0300: 'Nope' is not a namespace; name a namespace declared above this line."], l);
    }

    [Fact]
    public void LocalNamesStillHideNamesFromUsingDirectives()
    {
        var r = Compile("namespace N { static int k = 2; }\nusing namespace N;\n[[vk::binding(0, 0)]] RWStructuredBuffer<int> O;\n[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() { int k = 5; O[0] = k; }\n");
        SpirvValidates(r.Blobs.Single().Data.ToArray());
    }

    // ---- unsized array parameters

    private const string Unsized = """
        float Total(float v[], int n) { float s = 0; for (int i = 0; i < n; i++) { s += v[i]; } return s; }
        [[vk::binding(0, 0)]] RWStructuredBuffer<float> O;
        [shader("compute")] [numthreads(1, 1, 1)] void CSMain()
        {
            float a[3] = { 1, 2, 3 };
            float b[5] = { 1, 2, 3, 4, 5 };
            O[0] = Total(a, 3) + Total(b, 5);
        }
        """;

    [Fact]
    public void ArrayParameterWithoutASizeTakesArraysOfAnyLength()
    {
        foreach (var target in new[] { CompileTarget.SpirV, CompileTarget.Msl, CompileTarget.Wgsl })
        {
            var r = Compile(Unsized, true, target);
            if (target == CompileTarget.SpirV)
            {
                SpirvValidates(r.Blobs.Single().Data.ToArray());
            }
        }
    }

    [Fact]
    public void UnsizedArrayParameterRejectsAScalarArgument()
    {
        var l = Lines("float f(float a[]) { return a[0]; }\n[shader(\"compute\")] [numthreads(1, 1, 1)] void CSMain() { float x = 1; float y = f(x); }\n");
        Assert.Single(l);
        Assert.Contains("OSH0", l[0], StringComparison.Ordinal);
        Assert.StartsWith("2,", l[0], StringComparison.Ordinal);
    }

    [Fact]
    public void UnsizedArrayParameterOfAMemberFunction()
    {
        Assert.Empty(Lines("struct S { float k; float Sum(float v[]) { return v[0] * k + v[1]; } };\nfloat g() { S s; s.k = 2; float a[2] = { 1, 2 }; return s.Sum(a); }\n" + Entry));
    }

    // ---- scalar cast to a struct

    [Fact]
    public void ScalarCastToStructConvertsTheScalarToEveryMember()
    {
        var r = Compile("""
            struct In { float x; float2 y; };
            struct S { float a; int b; In n; uint4 q[2]; float2x2 m; };
            [[vk::binding(0, 0)]] RWStructuredBuffer<uint> O;
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain(uint3 id : SV_DispatchThreadID)
            {
                S t = (S)1;
                S z = (S)id.x;
                O[0] = asuint(t.a) + t.b + asuint(t.n.x) + t.q[1].w + asuint(z.m[1][0]);
            }
            """);
        SpirvValidates(r.Blobs.Single().Data.ToArray());
    }

    [Fact]
    public void CastOfAVectorToAStructIsStillRefused()
    {
        var l = Lines("struct S { float a; float b; };\nvoid f() { S t = (S)float2(1, 2); }\n" + Entry);
        Assert.Equal(["2,18 Error OSH0302: Cannot convert 'float2' to 'S' with a cast."], l);
    }

    [Fact]
    public void ScalarCastToAStructWithAResourceIsRefused()
    {
        var l = Lines("struct S { float a; Texture2D t; };\nvoid f() { S t = (S)0; }\n" + Entry);
        Assert.Contains(l, x => x.Contains("OSH03", StringComparison.Ordinal));
    }

    // ---- qualified base call

    [Fact]
    public void BaseQualifiedCallReachesTheHiddenBaseFunction()
    {
        var r = FrontendCorpusTests.Run("""
            struct A { int v; int who() { return 1; } };
            struct B : A { int w; int who() { return 2; } int basewho() { return A::who(); } int own() { return B::who(); } };
            struct C : B { int dummy; int deep() { return A::who() + B::who(); } };
            [[vk::binding(0, 0)]] RWStructuredBuffer<uint> Out;
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain()
            {
                B b; b.v = 5; b.w = 6;
                C c; c.dummy = 1;
                Out[0] = b.basewho() + b.own() * 10 + c.deep() * 100;
            }
            """);
        Assert.Empty(r.Diagnostics.Items);
        string Called(string caller) => r.Module!.Functions.Single(f => f.Name == caller)
            .Blocks.SelectMany(b => b.Instructions).Where(i => i.Op == Opcode.Call).Select(i => i.Callee!.Name).Single();
        Assert.Equal("A.who", Called("B.basewho"));
        Assert.Equal("B.who", Called("B.own"));
        Assert.Equal(["A.who", "B.who"], r.Module!.Functions.Single(f => f.Name == "C.deep")
            .Blocks.SelectMany(b => b.Instructions).Where(i => i.Op == Opcode.Call).Select(i => i.Callee!.Name).ToArray());
    }

    [Fact]
    public void QualifiedCallToAStructThatIsNotABaseKeepsTheError()
    {
        var l = Lines("struct A { int who() { return 1; } };\nstruct B { int f() { return A::who(); } };\n" + Entry);
        Assert.Single(l);
        Assert.Contains("OSH0352", l[0], StringComparison.Ordinal);
    }

    // ---- tbuffer

    private const string Tbuffer = """
        struct P { float2 a; float b; };
        tbuffer T : register(t3) { float4 c; float3 d; P p; float e[3]; float4x4 m; };
        tbuffer U { uint u; };
        [[vk::binding(0, 0)]] RWStructuredBuffer<float4> O;
        [shader("compute")] [numthreads(1, 1, 1)] void CSMain(uint3 id : SV_DispatchThreadID)
        {
            O[0] = c + float4(d, p.b) + e[id.x] + m[1] + u;
        }
        """;

    [Fact]
    public void TbufferIsAReadOnlyStorageBufferLaidOutLikeAnElement()
    {
        var r = Compile(Tbuffer, true, CompileTarget.SpirV, CompileTarget.Msl, CompileTarget.Wgsl);
        var t = Assert.Single(r.Reflection!.Resources, x => x.Name == "T");
        Assert.Equal(ResourceKind.ReadOnlyStorageBuffer, t.Kind);
        Assert.Equal(3u, t.Slots.Single(s => s.Target == CompileTarget.SpirV).Binding);
        Assert.Equal(1u, Assert.Single(r.Reflection.Resources, x => x.Name == "U").Slots.Single(s => s.Target == CompileTarget.SpirV).Binding);
        // The offsets DXC gives the same members (vector-relaxed std430).
        int[] offsets = [.. t.Layout!.Members.Select(m => (int)m.Offset)];
        Assert.Equal([0, 16, 32, 48, 64], offsets);
        Assert.Equal(128u, t.Layout.Size);
        SpirvValidates(r.Blobs.First(b => b.Target == CompileTarget.SpirV).Data.ToArray());
    }

    [Fact]
    public void TbufferBlockIsTheStructItselfWithNoRuntimeArray()
    {
        var r = Compile(Tbuffer);
        string? dis = Oracles.Find("spirv-dis");
        Assert.SkipUnless(dis is not null, "spirv-dis is not installed");
        string dir = Path.Combine(Path.GetTempPath(), "osh-tb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "m.spv");
            File.WriteAllBytes(file, r.Blobs.Single().Data.ToArray());
            var (_, text) = Oracles.Run(dis!, ["--no-header", file], dir);
            Assert.Contains("OpMemberDecorate %type_T 4 Offset 64", text, StringComparison.Ordinal);
            Assert.Contains("OpMemberDecorate %type_T 0 NonWritable", text, StringComparison.Ordinal);
            Assert.Contains("OpDecorate %type_T Block", text, StringComparison.Ordinal);
            // Only the RWStructuredBuffer's array is a runtime array; the tbuffers are not wrapped in one.
            Assert.Equal(1, text.Split("OpTypeRuntimeArray").Length - 1);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TbufferMembersAreReadOnly()
    {
        var l = Lines("tbuffer T { float4 c; };\nvoid f() { c = 1; }\n" + Entry);
        Assert.Single(l);
        Assert.StartsWith("2,12 Error", l[0], StringComparison.Ordinal);
    }

    // ---- bit-fields

    [Fact]
    public void BitFieldsOfOneTypeShareAStorageUnit()
    {
        var r = Compile("""
            struct S { uint a : 3; uint b : 5; uint c : 24; uint d : 4; int e : 3; float f; };
            [[vk::binding(0, 0)]] RWStructuredBuffer<S> O;
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain() { S s = O[0]; s.a = 9; s.e = -2; s.b++; O[1] = s; }
            """);
        var buffer = Assert.Single(r.Reflection!.Resources, x => x.Name == "O");
        Assert.Equal([0, 4, 8, 12], buffer.Layout!.Members.Select(m => (int)m.Offset).ToArray());
        Assert.Equal(16u, buffer.Layout.Size);
        Assert.Equal(["a", "d", "e", "f"], buffer.Layout.Members.Select(m => m.Name).ToArray());
        SpirvValidates(r.Blobs.Single().Data.ToArray());
    }

    [Fact]
    public void BitFieldsAcrossTypesWidthsAndTargets()
    {
        const string source = """
            struct S { int16_t p : 3; int16_t q : 13; uint64_t r : 40; uint64_t s : 24; int t : 31; int u : 1; };
            [[vk::binding(0, 0)]] RWStructuredBuffer<S> O;
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain() { S s = O[0]; s.p = -1; s.r += 5; s.u = -1; s.t--; O[1] = s; S z = (S)0; z.s = 7; O[2] = z; }
            """;
        var r = ShaderCompiler.Compile(source, "forms.hlsl", new CompileOptions { Targets = [CompileTarget.SpirV], Enable16BitTypes = true }, TestContext.Current.CancellationToken);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        // Two 16-bit fields share a 16-bit unit, two 64-bit fields a 64-bit unit, two ints a 32-bit unit.
        Assert.Equal([0, 8, 16], Assert.Single(r.Reflection!.Resources).Layout!.Members.Select(m => (int)m.Offset).ToArray());
        SpirvValidates(r.Blobs.Single().Data.ToArray());
    }

    [Fact]
    public void BitFieldStructsFillFromInitializerListsAndZeroCasts()
    {
        var r = Compile("""
            struct S { uint a : 3; uint b : 5; int c : 4; float d; };
            [[vk::binding(0, 0)]] RWStructuredBuffer<S> O;
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain(uint3 id : SV_DispatchThreadID)
            {
                S s = { 1, 2, -3, 4.0 };
                S t = (S)1;
                O[0] = s;
                O[1] = t;
            }
            """);
        SpirvValidates(r.Blobs.Single().Data.ToArray());
    }

    [Theory]
    [InlineData("struct S { bool a : 1; };", "1,17 Error OSH0311")]
    [InlineData("struct S { float a : 3; };", "1,18 Error OSH0311")]
    [InlineData("struct S { uint a : 33; };", "1,21 Error OSH0311")]
    [InlineData("struct S { uint a : 0; };", "1,21 Error OSH0311")]
    [InlineData("struct S { uint a : 3; uint a : 2; };", "1,29 Error OSH0301")]
    public void BadBitFieldsAreReportedOnTheDeclaration(string source, string prefix)
    {
        var l = Lines(source + "\n" + Entry);
        Assert.StartsWith(prefix, l[0], StringComparison.Ordinal);
    }

    [Fact]
    public void BitFieldsInsideACbufferBodyAreRefusedWithAnExplanation()
    {
        var l = Lines("cbuffer C { uint a : 3; };\n" + Entry);
        Assert.Single(l);
        Assert.Contains("only supported in structs", l[0], StringComparison.Ordinal);
    }

    // ---- interactions with static members, compile limits and template limits

    [Fact]
    public void QualifiedBaseCallAndStaticMemberAccessWorkTogether()
    {
        Assert.Empty(Lines("struct A { static const int K = 3; int who() { return K; } };\nstruct B : A { int who() { return 2; } int both() { return A::who() + A::K + B::who(); } };\n" + Entry));
    }

    [Fact]
    public void LimitsStillApplyToBitFieldStructsAndUnsizedParameterInstances()
    {
        var tooBig = ShaderCompiler.Compile("struct S { uint a : 3; uint b : 5; };\nstatic S big[60000];\n" + Entry, "forms.hlsl", new CompileOptions { MaxArrayBytes = 1024 }, TestContext.Current.CancellationToken);
        Assert.False(tooBig.Success);
        Assert.Contains(tooBig.Diagnostics, d => d.Code == "OSH0353");

        var instances = ShaderCompiler.Compile("float F(float v[]) { return v[0]; }\nfloat g() { float a[1]; float b[2]; float c[3]; return F(a) + F(b) + F(c); }\n" + Entry, "forms.hlsl", new CompileOptions { MaxTemplateInstantiations = 2 }, TestContext.Current.CancellationToken);
        Assert.False(instances.Success);
        Assert.Contains(instances.Diagnostics, d => d.Code == "OSH0353");
    }
}
