// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: InterlockedMin64 / InterlockedMax64 on a byte-address buffer with no original value, the only 64-bit atomics Metal has.
// byte_address_atomic64_minmax_reference.hlsl does the same on a structured buffer of uint64_t.
RWByteAddressBuffer U : register(u0);

[numthreads(64, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    uint64_t v = (uint64_t)t + 1;
    uint64_t wide = (v << 33) | (v * 3);
    U.InterlockedMin64(0, wide ^ 0x5A5A5A5A5A5Aull);
    U.InterlockedMax64(8, wide * 7);
    U.InterlockedMax64(16 + 8 * (t & 3), wide);
}
