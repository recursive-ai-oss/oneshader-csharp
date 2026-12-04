// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: every 64-bit atomic method of RWByteAddressBuffer (shader model 6.6) at byte offsets that are multiples of 8,
// with the original values recorded. DXC has no such methods, so byte_address_atomic64_reference.hlsl does the same on a structured buffer.
RWByteAddressBuffer U : register(u0);

[numthreads(64, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    uint64_t v = (uint64_t)t + 1;
    uint64_t wide = (v << 33) | (v * 3);
    U.InterlockedAdd64(0, wide);
    U.InterlockedMin64(8, wide ^ 0x5A5A5A5A5A5Aull);
    U.InterlockedMax64(16, wide * 7);
    U.InterlockedOr64(24, 1ull << (t % 61));
    U.InterlockedAnd64(32, ~(1ull << (t % 47)));
    U.InterlockedXor64(40, wide * 0x0100000001ull);
    DeviceMemoryBarrierWithGroupSync();
    if (t == 0)
    {
        uint64_t o;
        uint k = 128;
        U.Store2(k, uint2(0, 0));
        U.InterlockedExchange64(64, 0x1122334455667788ull, o); U.Store2(k, uint2((uint)o, (uint)(o >> 32))); k += 8;
        U.InterlockedAdd64(64, 0xFFFFFFFFull, o); U.Store2(k, uint2((uint)o, (uint)(o >> 32))); k += 8;
        U.InterlockedCompareExchange64(64, 0x1122334555667787ull, 0xABCDEF0123456789ull, o); U.Store2(k, uint2((uint)o, (uint)(o >> 32))); k += 8;
        U.InterlockedCompareStore64(64, 0xABCDEF0123456789ull, 5ull);
        U.Store2(k, U.Load2(64));
    }
}
