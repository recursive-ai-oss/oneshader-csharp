// SPDX-License-Identifier: MIT OR Apache-2.0
// probe: CSMain cs
// Two tbuffers, one with an explicit register: a read-only storage buffer laid out like a structured-buffer element.
struct P { float2 a; float b; };
[[vk::binding(3, 0)]] tbuffer T : register(t3) { float4 c; float3 d; P p; float e[3]; float4x4 m; };
[[vk::binding(1, 0)]] tbuffer U { uint u; };
[[vk::binding(0, 0)]] RWStructuredBuffer<float4> O;

[numthreads(1, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    O[0] = c + float4(d, p.b) + e[id.x] + m[1] + u;
}
