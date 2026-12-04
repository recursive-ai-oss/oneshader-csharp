// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: 64-bit integers read and written through byte-address buffers with the templated Load and Store,
// as scalars, as a pair, and inside a struct that mixes 32-bit and 64-bit members.

struct Mixed
{
    uint tag;
    uint64_t wide;
};

[[vk::binding(0, 0)]] ByteAddressBuffer Source;
[[vk::binding(1, 0)]] RWByteAddressBuffer Result;

[shader("compute")]
[numthreads(4, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    uint base = t * 64;
    uint64_t a = Source.Load<uint64_t>(base);
    int64_t b = Source.Load<int64_t>(base + 8);
    uint64_t2 pair = Source.Load<uint64_t2>(base + 16);
    Mixed m = Source.Load<Mixed>(base + 32);

    Result.Store<uint64_t>(base, a * 3ull + 1ull);
    Result.Store<int64_t>(base + 8, -b);
    Result.Store<uint64_t2>(base + 16, uint64_t2(pair.y, pair.x ^ a));
    Result.Store<uint64_t>(base + 32, m.wide + (uint64_t)m.tag);
    Result.Store(base + 40, m.tag + 1u);
}
