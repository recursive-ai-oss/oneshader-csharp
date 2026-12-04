// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: integer and bool matrices (arithmetic, mul, transpose, row access) in registers, and row_major integer matrices
// stored in structured and constant buffers. They are arrays of row vectors in memory, so they must not carry MatrixStride or majorness decorations.
// (rows are stored as vectors, 16 bytes apart for three columns, 8 for two).
struct B { row_major int2x3 m; int k; row_major uint3x2 u[2]; };
StructuredBuffer<B> In : register(t0);
cbuffer C : register(b1) { row_major int2x2 cm; };
RWStructuredBuffer<B> Out : register(u2);
RWStructuredBuffer<int> Res : register(u3);

[shader("compute")] [numthreads(4, 1, 1)]
void CSMain(uint t : SV_GroupIndex)
{
    int2x3 a = In[0].m;
    int3x2 b = int3x2(In[0].k, 2, 3, 4, 5, (int)t);
    int2x2 c = mul(a, b);
    int3x2 tr = transpose(a);
    int2 v = mul(a, int3(1, 2, (int)t));
    int3 w = mul(int2(1, (int)t), a);
    c += cm;
    c[1][0] = (int)t * 7;
    int2 r = c[1];
    bool2x2 m = bool2x2(In[0].k > 0, true, false, t > 1);
    int base = (int)t * 16;
    Res[base + 0] = c[0][0]; Res[base + 1] = c[0][1]; Res[base + 2] = r.x; Res[base + 3] = r.y;
    Res[base + 4] = tr[2][1]; Res[base + 5] = v.x; Res[base + 6] = v.y; Res[base + 7] = w.z;
    Res[base + 8] = (m[0][0] ? 1 : 0) + (m[0][1] ? 2 : 0) + (m[1][0] ? 4 : 0) + (m[1][1] ? 8 : 0);
    Res[base + 9] = any(m[1]) ? 1 : 0;
    Res[base + 10] = (int)In[0].u[1][2][1] + (int)In[0].u[0][1][0];
    if (t == 0)
    {
        Out[0].m = int2x3(c[0][0], c[0][1], r.x, r.y, 1, 2);
        Out[0].k = c[1][1];
        Out[0].u[0] = uint3x2(1, 2, 3, 4, 5, 6);
        Out[0].u[1] = In[0].u[1];
    }
}
