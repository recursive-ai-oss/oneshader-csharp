// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: resource_select.hlsl with every selection written out, which DXC accepts.
StructuredBuffer<uint> A : register(t0);
StructuredBuffer<uint> B : register(t1);
Texture2D<float4> T0 : register(t2);
Texture2D<float4> T1 : register(t3);
Texture2D<float4> T2 : register(t4);
SamplerState Near : register(s5);
SamplerState Lin : register(s6);
StructuredBuffer<uint> Sel : register(t7);
RWStructuredBuffer<float4> Out : register(u8);

[shader("compute")]
[numthreads(16, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    uint c = Sel[t];
    uint bv = (c & 1) ? A[t & 3] : B[t & 3];
    uint idx = 0;
    if (c & 2) { idx = 1; if (c & 4) idx = 2; }
    float2 uv = float2((t & 3) + 0.5, (t >> 2) + 0.5) / 4.0;
    uint w, h;
    float4 a;
    if (idx == 0) { T0.GetDimensions(w, h); if (c & 1) a = T0.SampleLevel(Lin, uv, 0); else a = T0.SampleLevel(Near, uv, 0); }
    else if (idx == 1) { T1.GetDimensions(w, h); if (c & 1) a = T1.SampleLevel(Lin, uv, 0); else a = T1.SampleLevel(Near, uv, 0); }
    else { T2.GetDimensions(w, h); if (c & 1) a = T2.SampleLevel(Lin, uv, 0); else a = T2.SampleLevel(Near, uv, 0); }
    float4 o = (c & 8) ? T2.Load(int3(t & 3, (t >> 2) & 3, 0)) : T0.Load(int3(t & 3, (t >> 2) & 3, 0));
    float4 r = a + o * 0.5;
    Out[t] = r + float4(bv, w, h, 0);
}
