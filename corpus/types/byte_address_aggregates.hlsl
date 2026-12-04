// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository.
// Load<T> and Store<T> on byte-address buffers with matrices and arrays: a struct holding both matrix packings, an array and
// a nested struct, and matrices on their own. DXC places struct members at the offsets a StructuredBuffer<T> element has but
// moves every matrix as its columns one after another with no padding, whatever its declared packing.

struct Inner
{
    float a;
    uint2 b;
};

struct Rec
{
    float3 v;
    float s;
    float2x3 cm;
    row_major float3x2 rm;
    float arr[3];
    Inner n;
    bool flag;
    int4 q;
};

[[vk::binding(0, 0)]] ByteAddressBuffer Source;
[[vk::binding(1, 0)]] RWByteAddressBuffer Result;

[shader("compute")]
[numthreads(2, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    uint base = t * 192;
    Rec r = Source.Load<Rec>(base);
    float2x3 whole = Source.Load<float2x3>(base + 16);
    r.v += 1.0;
    r.s = r.cm[1][2] * 2.0;
    r.cm[0][1] = r.rm[2][0];
    r.rm[1][1] += r.arr[2];
    r.arr[1] = r.arr[0] + r.arr[2];
    r.n.b = r.n.b.yx;
    r.flag = !r.flag;
    r.q = r.q.wzyx;
    Result.Store<Rec>(base, r);
    Result.Store<float2x3>(base + 128, whole * 2.0);
    float3x3 square = Source.Load<float3x3>(base + 16);
    Result.Store<float3x3>(base + 152, square + 1.0);
}
