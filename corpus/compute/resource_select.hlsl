// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: a local resource variable chosen by a branch: a conditional initializer, an if and else that assign it,
// an if with no else, a nested if, a sampler picked the same way, and a call that passes the variable on. DXC refuses these forms, so
// resource_select_reference.hlsl spells the same computation out for the reference side of the comparison.
StructuredBuffer<uint> A : register(t0);
StructuredBuffer<uint> B : register(t1);
Texture2D<float4> T0 : register(t2);
Texture2D<float4> T1 : register(t3);
Texture2D<float4> T2 : register(t4);
SamplerState Near : register(s5);
SamplerState Lin : register(s6);
StructuredBuffer<uint> Sel : register(t7);
RWStructuredBuffer<float4> Out : register(u8);

float4 Fetch(Texture2D<float4> t, SamplerState s, float2 uv) { return t.SampleLevel(s, uv, 0); }

[shader("compute")]
[numthreads(16, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    uint c = Sel[t];
    StructuredBuffer<uint> buf = (c & 1) ? A : B;
    Texture2D<float4> tex = T0;
    if (c & 2) { tex = T1; if (c & 4) tex = T2; }
    Texture2D<float4> other;
    if (c & 8) other = T2; else other = T0;
    SamplerState smp = Near;
    if ((c & 1) != 0) smp = Lin;
    float2 uv = float2((t & 3) + 0.5, (t >> 2) + 0.5) / 4.0;
    uint w, h;
    tex.GetDimensions(w, h);
    float4 r = Fetch(tex, smp, uv) + other.Load(int3(t & 3, (t >> 2) & 3, 0)) * 0.5;
    Out[t] = r + float4(buf[t & 3], w, h, 0);
}
