using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Xunit;

namespace OneShader.Tests;

/// <summary>
/// HLSL's <c>%</c> and <c>fmod</c> truncate toward zero (the result takes the dividend's sign). SPIR-V spells that OpSRem and
/// OpFRem; OpSMod and OpFMod round toward negative infinity and would give -5 % 3 == 1.
/// </summary>
public class RemainderTests
{
    private const uint OpUMod = 137, OpSRem = 138, OpSMod = 139, OpFRem = 140, OpFMod = 141;

    private const string Dynamic = """
        [[vk::binding(0, 0)]] RWStructuredBuffer<int> I;
        [[vk::binding(1, 0)]] RWStructuredBuffer<float> F;

        [shader("compute")] [numthreads(1, 1, 1)]
        void CSMain()
        {
            int a = I[0];
            int b = I[1];
            uint ua = (uint)a;
            uint ub = (uint)b;
            float x = F[0];
            float y = F[1];
            I[2] = a % b;
            I[3] = (int)(ua % ub);
            int2 v = int2(a, b) % int2(b, a);
            I[4] = v.x;
            I[5] = v.y;
            F[2] = x % y;
            F[3] = fmod(x, y);
            float2 f = float2(x, y) % float2(y, x);
            F[4] = f.x;
            F[5] = f.y;
        }
        """;

    private const string Constants = """
        [[vk::binding(0, 0)]] RWStructuredBuffer<int> I;
        [[vk::binding(1, 0)]] RWStructuredBuffer<float> F;

        [shader("compute")] [numthreads(1, 1, 1)]
        void CSMain()
        {
            I[0] = -5 % 3;
            I[1] = 5 % -3;
            I[2] = -5 % -3;
            F[0] = -5.5 % 3.0;
            F[1] = fmod(5.5, -3.0);
        }
        """;

    private static byte[] Blob(string source, CompileTarget target, bool optimize)
    {
        CompileResult r = ShaderCompiler.Compile(source, "rem.hlsl", new CompileOptions { Targets = [target], Optimize = optimize }, TestContext.Current.CancellationToken);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        return r.Blobs.Single().Data.ToArray();
    }

    private static List<uint> Opcodes(byte[] spirv)
    {
        var ops = new List<uint>();
        for (int w = 5; w * 4 < spirv.Length;)
        {
            uint head = BitConverter.ToUInt32(spirv, w * 4);
            ops.Add(head & 0xFFFF);
            w += (int)(head >> 16);
        }

        return ops;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SpirvUsesTruncatingRemainders(bool optimize)
    {
        List<uint> ops = Opcodes(Blob(Dynamic, CompileTarget.SpirV, optimize));
        // int and int2 -> OpSRem; uint -> OpUMod; float, fmod and float2 -> OpFRem (the optimizer may merge x % y with fmod(x, y))
        Assert.True(ops.Count(o => o == OpSRem) >= 2);
        Assert.Equal(1, ops.Count(o => o == OpUMod));
        Assert.True(ops.Count(o => o == OpFRem) >= 2);
        Assert.DoesNotContain(OpSMod, ops);
        Assert.DoesNotContain(OpFMod, ops);
    }

    [Fact]
    public void ConstantsFoldToTruncatedValues()
    {
        byte[] spirv = Blob(Constants, CompileTarget.SpirV, optimize: true);
        List<uint> ops = Opcodes(spirv);
        Assert.DoesNotContain(OpSRem, ops);
        Assert.DoesNotContain(OpFRem, ops);
        var words = new HashSet<uint>();
        for (int w = 5; w * 4 + 4 <= spirv.Length; w++)
        {
            words.Add(BitConverter.ToUInt32(spirv, w * 4));
        }

        Assert.Contains(unchecked((uint)-2), words);                            // -5 % 3 and -5 % -3
        Assert.Contains(2u, words);                                             // 5 % -3
        Assert.Contains(BitConverter.SingleToUInt32Bits(-2.5f), words);         // -5.5 % 3
        Assert.Contains(BitConverter.SingleToUInt32Bits(2.5f), words);          // fmod(5.5, -3)
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MslAndWgslUseTheTruncatingOperators(bool optimize)
    {
        // C++ and WGSL integer % truncate toward zero; WGSL float % and MSL fmod are x - y * trunc(x / y).
        string msl = Encoding.UTF8.GetString(Blob(Dynamic, CompileTarget.Msl, optimize));
        Assert.Contains(" % ", msl);
        Assert.Contains("fmod(", msl);
        string wgsl = Encoding.UTF8.GetString(Blob(Dynamic, CompileTarget.Wgsl, optimize));
        Assert.Contains(" % ", wgsl);
        Assert.DoesNotContain("fmod", wgsl);
    }

    [Fact]
    public void WgslMostNegativeOverMinusOneStaysOutOfConstantExpressions()
    {
        // WGSL 8.7 rejects INT_MIN % -1 (and / -1) when both operands are constant expressions (at run time it is 0, or the dividend); the front end folds the scalar forms and the vector forms go through let bindings.
        const string src = """
            [[vk::binding(0, 0)]] RWStructuredBuffer<int> I;

            [shader("compute")] [numthreads(1, 1, 1)]
            void CSMain()
            {
                I[0] = -2147483647 % 1 + (-2147483647 - 1) % -1;
                I[1] = (-2147483647 - 1) / -1;
                int2 v = int2(-2147483647 - 1, 7) % int2(-1, -1);
                I[2] = v.x;
            }
            """;
        string wgsl = Encoding.UTF8.GetString(Blob(src, CompileTarget.Wgsl, optimize: false));
        Assert.DoesNotContain("-2147483648i % -1", wgsl);
        Assert.DoesNotContain("-2147483648i / -1", wgsl);
    }
}
