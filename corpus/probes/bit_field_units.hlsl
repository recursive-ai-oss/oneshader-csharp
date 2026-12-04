// SPDX-License-Identifier: MIT OR Apache-2.0
// probe: CSMain cs
// Bit-field packing in structured buffers: bit-fields of one type share a unit until one does not fit, a different type
// (even of the same size) starts a new unit, a unit that is full is followed by a new one.
struct A { uint a : 3; int b : 3; };
struct B { uint a : 3; uint b : 30; uint c : 2; };
struct C { uint a : 3; float f; uint b : 3; };
struct G { uint a : 32; uint b : 1; };
struct M { uint a : 1; uint b : 7; uint c : 24; uint d : 1; };
[[vk::binding(0, 0)]] RWStructuredBuffer<A> OA;
[[vk::binding(1, 0)]] RWStructuredBuffer<B> OB;
[[vk::binding(2, 0)]] RWStructuredBuffer<C> OC;
[[vk::binding(3, 0)]] RWStructuredBuffer<G> OG;
[[vk::binding(4, 0)]] RWStructuredBuffer<M> OM;

[numthreads(1, 1, 1)]
void CSMain()
{
    A a = OA[0]; B b = OB[0]; C c = OC[0]; G g = OG[0]; M m = OM[0];
    a.b = -2; b.c = 3; c.b = 7; g.b = 1; m.d = 1;
    OA[1] = a; OB[1] = b; OC[1] = c; OG[1] = g; OM[1] = m;
}
