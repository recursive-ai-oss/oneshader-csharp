// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository.
// Load<T> and Store<T> on byte-address buffers with a struct of scalars, vectors and a nested struct.
// DXC reads and writes T at the offsets a StructuredBuffer<T> element has.

struct Inner
{
    float a;
    uint2 b;
};

struct Rec
{
    float3 v;
    float s;
    Inner n;
    uint flag;
    int4 q;
};

[[vk::binding(0, 0)]] ByteAddressBuffer Source;
[[vk::binding(1, 0)]] RWByteAddressBuffer Result;

[shader("compute")]
[numthreads(2, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    uint base = t * 96;
    Rec r = Source.Load<Rec>(base);
    r.v += 1.0;
    r.s = r.v.x + r.n.a;
    r.n.b = r.n.b.yx;
    r.flag = r.flag ^ 1u;
    r.q = r.q.wzyx;
    Result.Store<Rec>(base, r);
    Result.Store<uint2>(base + 80, Source.Load<uint2>(base + 24));
}
