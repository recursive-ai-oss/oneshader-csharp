// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: Texture2D.Load with a constant texel offset at mip levels 0 and 1. The offset is added to the
// texel coordinate before the fetch; every fetch stays inside the texture.

[[vk::binding(0, 0)]] Texture2D<float4> Source;
[[vk::binding(1, 0)]] RWStructuredBuffer<float4> Result;

[shader("compute")]
[numthreads(16, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    uint k = t * 2;
    Result[k] = Source.Load(int3((int)(t & 3), (int)((t >> 1) & 3), 0), int2(1, 1));
    Result[k + 1] = Source.Load(int3((int)(t & 1) + 1, (int)((t >> 1) & 3), 1), int2(-1, 0));
}
