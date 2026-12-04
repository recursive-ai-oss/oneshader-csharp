// SPDX-License-Identifier: MIT OR Apache-2.0
// probe: VSMain vs
// A vertex output written with [[vk::builtin("PointSize")]]: the PointSize built-in in SPIR-V, [[point_size]] in MSL, left out in WGSL.
struct VO
{
    float4 pos : SV_Position;
    [[vk::builtin("PointSize")]] float ps : PSIZE;
    float2 uv : TEXCOORD0;
};

VO VSMain(float4 p : POSITION, float2 uv : TEXCOORD0)
{
    VO o;
    o.pos = p;
    o.ps = 4.0;
    o.uv = uv;
    return o;
}
