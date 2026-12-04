// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: byte_address_atomic64_minmax.hlsl on a structured buffer of uint64_t, which DXC compiles.
RWStructuredBuffer<uint64_t> U : register(u0);

[numthreads(64, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    uint64_t v = (uint64_t)t + 1;
    uint64_t wide = (v << 33) | (v * 3);
    InterlockedMin(U[0], wide ^ 0x5A5A5A5A5A5Aull);
    InterlockedMax(U[1], wide * 7);
    InterlockedMax(U[2 + (t & 3)], wide);
}
