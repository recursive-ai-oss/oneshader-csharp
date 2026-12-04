// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: frac and tanh at the edges of their domains. HLSL defines frac(x) as x - floor(x), so frac of an
// infinity is NaN, and tanh of an infinity or of the largest finite float is exactly +-1. Inputs arrive as bit patterns so the
// edge values reach the shader unchanged.

[[vk::binding(0, 0)]] StructuredBuffer<uint> Bits;
[[vk::binding(1, 0)]] RWStructuredBuffer<float> Result;

[shader("compute")]
[numthreads(10, 1, 1)]
void CSMain(uint i : SV_GroupIndex)
{
    float x = asfloat(Bits[i]);
    Result[i * 2] = frac(x);
    Result[i * 2 + 1] = tanh(x);
}
