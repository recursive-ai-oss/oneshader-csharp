// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: byte_address_atomic64.hlsl on a structured buffer of uint64_t, which DXC compiles; element n is the word at byte offset 8 * n.
RWStructuredBuffer<uint64_t> U : register(u0);

[numthreads(64, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    uint64_t v = (uint64_t)t + 1;
    uint64_t wide = (v << 33) | (v * 3);
    InterlockedAdd(U[0], wide);
    InterlockedMin(U[1], wide ^ 0x5A5A5A5A5A5Aull);
    InterlockedMax(U[2], wide * 7);
    InterlockedOr(U[3], 1ull << (t % 61));
    InterlockedAnd(U[4], ~(1ull << (t % 47)));
    InterlockedXor(U[5], wide * 0x0100000001ull);
    DeviceMemoryBarrierWithGroupSync();
    if (t == 0)
    {
        uint64_t o;
        uint k = 16;
        U[k] = 0;
        InterlockedExchange(U[8], 0x1122334455667788ull, o); U[k++] = o;
        InterlockedAdd(U[8], 0xFFFFFFFFull, o); U[k++] = o;
        InterlockedCompareExchange(U[8], 0x1122334555667787ull, 0xABCDEF0123456789ull, o); U[k++] = o;
        InterlockedCompareStore(U[8], 0xABCDEF0123456789ull, 5ull);
        U[k] = U[8];
    }
}
