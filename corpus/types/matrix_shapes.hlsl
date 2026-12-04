// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository: matrices with one row or one column in constant and structured buffers, in both packings, read
// element by element, and integer matrices (casts, arithmetic, transpose, products, row indexing) that only exist in registers.
// A one-row or one-column matrix is stored like a scalar or vector, so the members sit where a float2/float3/float4 would.

struct Rows
{
    float a;
    float1x2 m12;
    float s12;
    column_major float1x3 m13;
    float s13;
    row_major float1x4 m14;
    float s14;
};

struct Columns
{
    float a;
    float2x1 n21;
    float s21;
    row_major float3x1 n31;
    float s31;
    column_major float4x1 n41;
    float s41;
};

[[vk::binding(0, 0)]] ConstantBuffer<Rows> CbRows;
[[vk::binding(1, 0)]] ConstantBuffer<Columns> CbColumns;
[[vk::binding(2, 0)]] StructuredBuffer<Rows> SbRows;
[[vk::binding(3, 0)]] StructuredBuffer<Columns> SbColumns;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> Out;

void DumpRows(Rows r, uint at)
{
    Out[at + 0] = asuint(r.a);
    Out[at + 1] = asuint(r.m12[0][0]);
    Out[at + 2] = asuint(r.m12[0][1]);
    Out[at + 3] = asuint(r.s12);
    Out[at + 4] = asuint(r.m13[0][0]);
    Out[at + 5] = asuint(r.m13[0][1]);
    Out[at + 6] = asuint(r.m13[0][2]);
    Out[at + 7] = asuint(r.s13);
    Out[at + 8] = asuint(r.m14[0][0]);
    Out[at + 9] = asuint(r.m14[0][1]);
    Out[at + 10] = asuint(r.m14[0][2]);
    Out[at + 11] = asuint(r.m14[0][3]);
    Out[at + 12] = asuint(r.s14);
}

void DumpColumns(Columns c, uint at)
{
    Out[at + 0] = asuint(c.a);
    Out[at + 1] = asuint(c.n21[0][0]);
    Out[at + 2] = asuint(c.n21[1][0]);
    Out[at + 3] = asuint(c.s21);
    Out[at + 4] = asuint(c.n31[0][0]);
    Out[at + 5] = asuint(c.n31[1][0]);
    Out[at + 6] = asuint(c.n31[2][0]);
    Out[at + 7] = asuint(c.s31);
    Out[at + 8] = asuint(c.n41[0][0]);
    Out[at + 9] = asuint(c.n41[1][0]);
    Out[at + 10] = asuint(c.n41[2][0]);
    Out[at + 11] = asuint(c.n41[3][0]);
    Out[at + 12] = asuint(c.s41);
}

[shader("compute")]
[numthreads(1, 1, 1)]
void CSMain()
{
    DumpRows(CbRows, 0);
    DumpColumns(CbColumns, 16);
    DumpRows(SbRows[1], 32);
    DumpColumns(SbColumns[1], 48);

    // Whole one-row and one-column values: the row a matrix member is, and arithmetic on it.
    float4 row = CbRows.m14[0] + float4(SbRows[0].m14[0]);
    float4 col = float4(CbColumns.n41[0][0], CbColumns.n41[1][0], CbColumns.n41[2][0], CbColumns.n41[3][0]);
    float4 sum = row + col;
    Out[64] = asuint(sum.x);
    Out[65] = asuint(sum.y);
    Out[66] = asuint(sum.z);
    Out[67] = asuint(sum.w);

    // Integer matrices live in registers only.
    float2x2 f = float2x2(CbRows.m12[0][0], CbRows.m12[0][1], CbColumns.n21[0][0], CbColumns.n21[1][0]);
    int2x2 m = (int2x2)(f * 3.5);
    int2x2 n = (int2x2)(-f);
    int2x2 t = transpose(m * 2 + n);
    int2x2 p = mul(m, t);
    int2 v = mul(int2(3, -2), p) + mul(p, int2(1, 5));
    uint k = (uint)m[1][1] & 1;
    Out[72] = asuint(m[0][0]);
    Out[73] = asuint(m[0][1]);
    Out[74] = asuint(m[1][0]);
    Out[75] = asuint(m[1][1]);
    Out[76] = asuint(n[0][0]);
    Out[77] = asuint(n[1][1]);
    Out[78] = asuint(t[0][1]);
    Out[79] = asuint(t[1][0]);
    Out[80] = asuint(p[0][0]);
    Out[81] = asuint(p[0][1]);
    Out[82] = asuint(p[1][0]);
    Out[83] = asuint(p[1][1]);
    Out[84] = asuint(v.x);
    Out[85] = asuint(v.y);
    Out[86] = asuint(p[k][1]);
    Out[87] = asuint(n._m10);
}
