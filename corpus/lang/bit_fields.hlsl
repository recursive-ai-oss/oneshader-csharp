// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository.
// Bit-fields: consecutive members of one integer type share a storage unit from the lowest bit up; a member of another
// type, or one that does not fit in the bits left, starts a new unit. Reads sign-extend signed fields, writes drop the
// bits above the width, and compound assignment and ++ wrap inside the field. The structured buffers hold the units.

struct Packed
{
    uint a : 3;
    uint b : 5;
    uint c : 24;
    uint d : 4;
    int e : 3;
    int f : 12;
    uint g : 17;
    float h;
};

[[vk::binding(0, 0)]] StructuredBuffer<Packed> In : register(t0);
[[vk::binding(1, 0)]] RWStructuredBuffer<Packed> Out : register(u1);
[[vk::binding(2, 0)]] RWStructuredBuffer<uint4> Results : register(u2);

[shader("compute")]
[numthreads(8, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    Packed p = In[id.x];
    Results[id.x * 2 + 0] = uint4(p.a, p.b, p.c, p.d);
    Results[id.x * 2 + 1] = uint4(asuint(p.e), asuint(p.f), p.g, asuint(p.h));

    p.a = id.x + 9;
    p.e = p.e - 5;
    p.f += 700;
    p.g ^= 0x1ABCD;
    p.b++;
    p.b += 40;
    p.d = p.a + p.b;
    Out[id.x] = p;

    Packed z = (Packed)0;
    z.d = 15;
    z.c = id.x * 1000;
    z.e = -1;
    z.f = id.x - 4;
    Out[8 + id.x] = z;
}
