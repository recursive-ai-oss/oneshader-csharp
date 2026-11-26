// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: remainders with negative operands that the compiler cannot fold (every operand comes from a
// buffer). HLSL `%` and fmod truncate toward zero, so the result takes the sign of the dividend: -5 % 3 is -2 and 5 % -3 is 2.

[[vk::binding(0, 0)]] StructuredBuffer<uint> Input;         // per thread: int a, int b, float bits of x, float bits of y
[[vk::binding(1, 0)]] RWStructuredBuffer<uint> IntResults;   // per thread: a % b, uint(a) % uint(b), then (a, b) % (b, a) as a vector
[[vk::binding(2, 0)]] RWStructuredBuffer<uint> FloatResults; // per thread, as bits: x % y, fmod(x, y), then (x, y) % (y, x) as a vector

[shader("compute")]
[numthreads(8, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    int a = (int)Input[i * 4 + 0];
    int b = (int)Input[i * 4 + 1];
    float x = asfloat(Input[i * 4 + 2]);
    float y = asfloat(Input[i * 4 + 3]);

    int2 v = int2(a, b) % int2(b, a);
    IntResults[i * 4 + 0] = (uint)(a % b);
    IntResults[i * 4 + 1] = (uint)a % (uint)b;
    IntResults[i * 4 + 2] = (uint)v.x;
    IntResults[i * 4 + 3] = (uint)v.y;

    float2 f = float2(x, y) % float2(y, x);
    FloatResults[i * 4 + 0] = asuint(x % y);
    FloatResults[i * 4 + 1] = asuint(fmod(x, y));
    FloatResults[i * 4 + 2] = asuint(f.x);
    FloatResults[i * 4 + 3] = asuint(f.y);
}
