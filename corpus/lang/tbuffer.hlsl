// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository.
// A tbuffer: a read-only buffer whose members are read like globals. On Vulkan it is a storage buffer laid out like a
// structured-buffer element (a float3 followed by a float, a struct and an array, a matrix at the end).

struct Inner
{
    float2 a;
    float b;
};

[[vk::binding(0, 0)]] tbuffer Params : register(t0)
{
    float4 tint;
    float3 dir;
    Inner inner;
    float weights[3];
    float4x4 m;
    uint count;
};

[[vk::binding(1, 0)]] RWStructuredBuffer<float4> Out : register(u1);

[shader("compute")]
[numthreads(4, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    float4 v = tint * weights[id.x % 3] + float4(dir, inner.b) + float4(inner.a, 0, 0);
    Out[id.x] = v + mul(m, float4(1, 2, 3, 4)) + count;
    Out[4 + id.x] = m[id.x];
}
