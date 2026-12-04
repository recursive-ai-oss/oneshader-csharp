// SPDX-License-Identifier: MIT OR Apache-2.0
// Written for this repository.
// Declaration forms: a struct declared before its definition, 'using namespace',
// a scalar cast to a struct (every member takes the converted scalar) and Base::name() from a derived member function.

struct Mix;
struct Mix
{
    float a;
    int b;
    uint2 c;
    float2x2 m;
    float t[2];
};

namespace Math
{
    static const int Bias = 3;
    int Twice(int x) { return x * 2; }
}

using namespace Math;

struct Animal
{
    int legs;
    int Describe() { return legs * 10; }
};

struct Bird : Animal
{
    int wings;
    int Describe() { return wings * 100; }
    int Both() { return Animal::Describe() + Describe(); }
    int BaseOnly() { return Animal::Describe(); }
};

[[vk::binding(0, 0)]] StructuredBuffer<uint> In : register(t0);
[[vk::binding(1, 0)]] RWStructuredBuffer<uint> Out : register(u1);

[shader("compute")]
[numthreads(4, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint n = In[id.x];
    Mix z = (Mix)0;
    Mix k = (Mix)n;

    Bird bird;
    bird.legs = int(n) + 1;
    bird.wings = 2;

    uint o = id.x * 16;
    Out[o + 0] = asuint(z.a) + z.b + z.c.x + z.c.y + asuint(z.m[1][1]) + asuint(z.t[1]);
    Out[o + 1] = asuint(k.a);
    Out[o + 2] = uint(k.b);
    Out[o + 3] = k.c.x + k.c.y;
    Out[o + 4] = asuint(k.m[0][1]);
    Out[o + 5] = asuint(k.t[1]);
    Out[o + 6] = uint(Twice(int(n)));
    Out[o + 7] = uint(bird.Both());
    Out[o + 8] = uint(bird.BaseOnly());
    Out[o + 9] = uint(bird.Describe());
    Out[o + 10] = uint(Twice(Bias));
}
