using System;
using System.Collections.Generic;

namespace OneShader.Glsl;

/// <summary>
/// Evaluates constant expressions on their bits. Where the language leaves a result undefined
/// (division by zero, an oversized shift) nothing is folded, so the operation stays for the device
/// with the same defined result as when its operands are not constant.
/// </summary>
internal static class GlslFolder
{
    public static uint[] Field(GlslConstantExpr aggregate, int field)
    {
        IReadOnlyList<GlslField> fields = aggregate.Type.Struct!.Fields;
        int start = 0;
        for (int i = 0; i < field; i++)
        {
            start += fields[i].Type.ComponentCount;
        }

        return aggregate.Bits.AsSpan(start, fields[field].Type.ComponentCount).ToArray();
    }

    public static uint[] Element(GlslConstantExpr aggregate, int index)
    {
        GlslType type = aggregate.Type;
        int size = type.IsArray ? type.Element!.ComponentCount : type.IsMatrix ? type.Rows : 1;
        return aggregate.Bits.AsSpan(index * size, size).ToArray();
    }

    public static uint[] Construct(GlslType type, IReadOnlyList<GlslExpr> arguments)
    {
        var bits = new uint[type.ComponentCount];
        if (type.IsArray || type.IsStruct)
        {
            int at = 0;
            foreach (GlslExpr argument in arguments)
            {
                uint[] source = ((GlslConstantExpr)argument).Bits;
                source.CopyTo(bits, at);
                at += source.Length;
            }

            return bits;
        }

        var first = (GlslConstantExpr)arguments[0];
        GlslBasicType to = type.Basic;
        if (arguments.Count == 1 && first.Type.IsScalar)
        {
            uint value = Convert(first.Bits[0], first.Type.Basic, to);
            for (int i = 0; i < bits.Length; i++)
            {
                bits[i] = !type.IsMatrix || i / type.Rows == i % type.Rows ? value : 0;
            }

            return bits;
        }

        if (type.IsMatrix && first.Type.IsMatrix)
        {
            for (int column = 0; column < type.Columns; column++)
            {
                for (int row = 0; row < type.Rows; row++)
                {
                    bits[(column * type.Rows) + row] = column < first.Type.Columns && row < first.Type.Rows
                        ? first.Bits[(column * first.Type.Rows) + row]
                        : column == row ? Bits(1f) : 0;
                }
            }

            return bits;
        }

        int next = 0;
        foreach (GlslExpr argument in arguments)
        {
            var constant = (GlslConstantExpr)argument;
            foreach (uint source in constant.Bits)
            {
                if (next < bits.Length)
                {
                    bits[next++] = Convert(source, constant.Type.Basic, to);
                }
            }
        }

        return bits;
    }

    private static uint Convert(uint value, GlslBasicType from, GlslBasicType to)
    {
        if (from == to)
        {
            return value;
        }

        if (to == GlslBasicType.Bool)
        {
            return from == GlslBasicType.Float ? (Float(value) != 0 ? 1u : 0u) : value != 0 ? 1u : 0u;
        }

        if (to == GlslBasicType.Float)
        {
            return from switch
            {
                GlslBasicType.Int => Bits((float)unchecked((int)value)),
                _ => Bits((float)value),
            };
        }

        if (from == GlslBasicType.Float)
        {
            // Out of range is undefined; .NET saturates and turns NaN into zero.
            float f = Float(value);
            return to == GlslBasicType.Int ? unchecked((uint)(int)f) : f < 0 ? unchecked((uint)(int)f) : (uint)f;
        }

        return value;
    }

    public static uint[]? Unary(GlslUnaryOp op, GlslConstantExpr operand)
    {
        var bits = new uint[operand.Bits.Length];
        for (int i = 0; i < bits.Length; i++)
        {
            uint v = operand.Bits[i];
            switch (op)
            {
                case GlslUnaryOp.Negate:
                    bits[i] = operand.Type.Basic == GlslBasicType.Float ? v ^ 0x8000_0000u : unchecked(0u - v);
                    break;
                case GlslUnaryOp.Not:
                    bits[i] = v ^ 1;
                    break;
                case GlslUnaryOp.BitNot:
                    bits[i] = ~v;
                    break;
                default:
                    return null;
            }
        }

        return bits;
    }

    public static uint[]? Binary(GlslBinaryOp op, GlslConstantExpr a, GlslConstantExpr b, GlslType result)
    {
        if (op is GlslBinaryOp.Equal or GlslBinaryOp.NotEqual)
        {
            bool equal = AllEqual(a.Type, a.Bits, b.Bits);
            return [equal == (op == GlslBinaryOp.Equal) ? 1u : 0u];
        }

        if (op == GlslBinaryOp.Multiply && (a.Type.IsMatrix || b.Type.IsMatrix) && !a.Type.IsScalar && !b.Type.IsScalar)
        {
            return LinearMultiply(a, b);
        }

        var bits = new uint[result.ComponentCount];
        GlslBasicType basic = a.Type.Basic;
        for (int i = 0; i < bits.Length; i++)
        {
            uint x = a.Bits[a.Bits.Length == 1 ? 0 : i];
            uint y = b.Bits[b.Bits.Length == 1 ? 0 : i];
            uint? value = Scalar(op, basic, b.Type.Basic, x, y);
            if (value is null)
            {
                return null;
            }

            bits[i] = value.Value;
        }

        return bits;
    }

    private static bool AllEqual(GlslType type, uint[] a, uint[] b)
    {
        if (type.IsArray)
        {
            int size = type.Element!.ComponentCount;
            for (int i = 0; i < type.Length; i++)
            {
                if (!AllEqual(type.Element, a.AsSpan(i * size, size).ToArray(), b.AsSpan(i * size, size).ToArray()))
                {
                    return false;
                }
            }

            return true;
        }

        if (type.IsStruct)
        {
            int start = 0;
            foreach (GlslField field in type.Struct!.Fields)
            {
                int size = field.Type.ComponentCount;
                if (!AllEqual(field.Type, a.AsSpan(start, size).ToArray(), b.AsSpan(start, size).ToArray()))
                {
                    return false;
                }

                start += size;
            }

            return true;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (type.Basic == GlslBasicType.Float ? Float(a[i]) != Float(b[i]) : a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }

    private static uint? Scalar(GlslBinaryOp op, GlslBasicType basic, GlslBasicType right, uint x, uint y)
    {
        unchecked
        {
            if (basic == GlslBasicType.Float)
            {
                float f = Float(x);
                float g = Float(y);
                return op switch
                {
                    GlslBinaryOp.Add => Bits(f + g),
                    GlslBinaryOp.Subtract => Bits(f - g),
                    GlslBinaryOp.Multiply => Bits(f * g),
                    GlslBinaryOp.Divide => g == 0 ? null : Bits(f / g),
                    GlslBinaryOp.Less => f < g ? 1u : 0u,
                    GlslBinaryOp.Greater => f > g ? 1u : 0u,
                    GlslBinaryOp.LessEqual => f <= g ? 1u : 0u,
                    GlslBinaryOp.GreaterEqual => f >= g ? 1u : 0u,
                    _ => null,
                };
            }

            bool signed = basic == GlslBasicType.Int;
            int s = (int)x;
            int t = (int)y;
            bool badShift = (right == GlslBasicType.Int && t < 0) || y > 31;
            bool badDivision = y == 0 || (signed && s == int.MinValue && t == -1);
            return op switch
            {
                GlslBinaryOp.Add => x + y,
                GlslBinaryOp.Subtract => x - y,
                GlslBinaryOp.Multiply => x * y,
                GlslBinaryOp.Divide => badDivision ? null : signed ? (uint)(s / t) : x / y,

                // The sign of a remainder with a negative operand is undefined.
                GlslBinaryOp.Remainder => badDivision || (signed && (s < 0 || t < 0)) ? null : x % y,
                GlslBinaryOp.ShiftLeft => badShift ? null : x << t,
                GlslBinaryOp.ShiftRight => badShift ? null : signed ? (uint)(s >> t) : x >> t,
                GlslBinaryOp.BitAnd => x & y,
                GlslBinaryOp.BitOr or GlslBinaryOp.LogicalOr => x | y,
                GlslBinaryOp.BitXor or GlslBinaryOp.LogicalXor => x ^ y,
                GlslBinaryOp.LogicalAnd => x & y,
                GlslBinaryOp.Less => (signed ? s < t : x < y) ? 1u : 0u,
                GlslBinaryOp.Greater => (signed ? s > t : x > y) ? 1u : 0u,
                GlslBinaryOp.LessEqual => (signed ? s <= t : x <= y) ? 1u : 0u,
                GlslBinaryOp.GreaterEqual => (signed ? s >= t : x >= y) ? 1u : 0u,
                _ => null,
            };
        }
    }

    private static uint[] LinearMultiply(GlslConstantExpr a, GlslConstantExpr b)
    {
        // A vector on the left is a row, on the right a column.
        int rows = a.Type.IsMatrix ? a.Type.Rows : 1;
        int inner = a.Type.IsMatrix ? a.Type.Columns : a.Type.Rows;
        int columns = b.Type.IsMatrix ? b.Type.Columns : 1;
        var bits = new uint[rows * columns];
        for (int column = 0; column < columns; column++)
        {
            for (int row = 0; row < rows; row++)
            {
                float sum = 0;
                for (int k = 0; k < inner; k++)
                {
                    sum += Float(a.Bits[(k * rows) + row]) * Float(b.Bits[(column * inner) + k]);
                }

                bits[(column * rows) + row] = Bits(sum);
            }
        }

        return bits;
    }

    public static uint[]? BuiltIn(GlslBuiltInFunction function, IReadOnlyList<GlslConstantExpr> arguments, GlslType result)
    {
        GlslConstantExpr a = arguments[0];
        GlslBasicType basic = a.Type.Basic;
        int count = result.ComponentCount;
        uint[] x = a.Bits;
        uint[]? y = arguments.Count > 1 ? arguments[1].Bits : null;
        uint[]? z = arguments.Count > 2 ? arguments[2].Bits : null;
        static uint At(uint[] v, int i) => v[v.Length == 1 ? 0 : i];
        float F(uint[] v, int i) => Float(At(v, i));
        float Dot(uint[] u, uint[] v)
        {
            float sum = 0;
            for (int i = 0; i < u.Length; i++)
            {
                sum += Float(u[i]) * Float(v[i]);
            }

            return sum;
        }

        var bits = new uint[count];
        switch (function)
        {
            case GlslBuiltInFunction.Length:
                return [Bits(MathF.Sqrt(Dot(x, x)))];
            case GlslBuiltInFunction.Distance:
                {
                    float sum = 0;
                    for (int i = 0; i < x.Length; i++)
                    {
                        float d = Float(x[i]) - Float(y![i]);
                        sum += d * d;
                    }

                    return [Bits(MathF.Sqrt(sum))];
                }

            case GlslBuiltInFunction.Dot:
                return [Bits(Dot(x, y!))];
            case GlslBuiltInFunction.Normalize:
                {
                    float length = MathF.Sqrt(Dot(x, x));
                    if (length == 0)
                    {
                        return null;
                    }

                    for (int i = 0; i < count; i++)
                    {
                        bits[i] = Bits(Float(x[i]) / length);
                    }

                    return bits;
                }

            case GlslBuiltInFunction.Cross:
                for (int i = 0; i < 3; i++)
                {
                    int j = (i + 1) % 3;
                    int k = (i + 2) % 3;
                    bits[i] = Bits((Float(x[j]) * Float(y![k])) - (Float(y[j]) * Float(x[k])));
                }

                return bits;
            case GlslBuiltInFunction.Reflect:
                {
                    float d = Dot(y!, x);
                    for (int i = 0; i < count; i++)
                    {
                        bits[i] = Bits(Float(x[i]) - (2 * d * Float(y![i])));
                    }

                    return bits;
                }

            case GlslBuiltInFunction.Refract:
                {
                    float eta = Float(z![0]);
                    float d = Dot(y!, x);
                    float k = 1 - (eta * eta * (1 - (d * d)));
                    for (int i = 0; i < count; i++)
                    {
                        bits[i] = Bits(k < 0 ? 0 : (eta * Float(x[i])) - (((eta * d) + MathF.Sqrt(k)) * Float(y![i])));
                    }

                    return bits;
                }

            case GlslBuiltInFunction.FaceForward:
                {
                    bool keep = Dot(z!, y!) < 0;
                    for (int i = 0; i < count; i++)
                    {
                        bits[i] = keep ? x[i] : x[i] ^ 0x8000_0000u;
                    }

                    return bits;
                }

            case GlslBuiltInFunction.Any or GlslBuiltInFunction.All:
                {
                    int set = 0;
                    foreach (uint v in x)
                    {
                        set += v != 0 ? 1 : 0;
                    }

                    return [(function == GlslBuiltInFunction.Any ? set > 0 : set == x.Length) ? 1u : 0u];
                }

            case GlslBuiltInFunction.Transpose:
                for (int column = 0; column < result.Columns; column++)
                {
                    for (int row = 0; row < result.Rows; row++)
                    {
                        bits[(column * result.Rows) + row] = x[(row * a.Type.Rows) + column];
                    }
                }

                return bits;
            case GlslBuiltInFunction.OuterProduct:
                for (int column = 0; column < result.Columns; column++)
                {
                    for (int row = 0; row < result.Rows; row++)
                    {
                        bits[(column * result.Rows) + row] = Bits(Float(x[row]) * Float(y![column]));
                    }
                }

                return bits;
            case GlslBuiltInFunction.Determinant or GlslBuiltInFunction.Inverse or GlslBuiltInFunction.Modf or
                GlslBuiltInFunction.PackSnorm2x16 or GlslBuiltInFunction.UnpackSnorm2x16 or
                GlslBuiltInFunction.PackUnorm2x16 or GlslBuiltInFunction.UnpackUnorm2x16 or
                GlslBuiltInFunction.PackHalf2x16 or GlslBuiltInFunction.UnpackHalf2x16 or
                GlslBuiltInFunction.Dfdx or GlslBuiltInFunction.Dfdy or GlslBuiltInFunction.Fwidth:
                return null;
        }

        for (int i = 0; i < count; i++)
        {
            uint v = At(x, i);
            float f = Float(v);
            switch (function)
            {
                case GlslBuiltInFunction.Abs:
                    bits[i] = basic == GlslBasicType.Float ? v & 0x7fff_ffffu : unchecked((int)v < 0 ? 0u - v : v);
                    break;
                case GlslBuiltInFunction.Sign:
                    bits[i] = basic == GlslBasicType.Float
                        ? Bits(f > 0 ? 1 : f < 0 ? -1 : 0)
                        : unchecked((uint)Math.Sign((int)v));
                    break;
                case GlslBuiltInFunction.Min or GlslBuiltInFunction.Max:
                    bits[i] = Pick(function == GlslBuiltInFunction.Min, basic, v, At(y!, i));
                    break;
                case GlslBuiltInFunction.Clamp:
                    bits[i] = Pick(true, basic, Pick(false, basic, v, At(y!, i)), At(z!, i));
                    break;
                case GlslBuiltInFunction.Mix:
                    bits[i] = arguments[2].Type.Basic == GlslBasicType.Bool
                        ? At(z!, i) != 0 ? At(y!, i) : v
                        : Bits((f * (1 - F(z!, i))) + (F(y!, i) * F(z!, i)));
                    break;
                case GlslBuiltInFunction.Step:
                    bits[i] = Bits(F(y!, i) < f ? 0 : 1);
                    break;
                case GlslBuiltInFunction.SmoothStep:
                    {
                        float low = f;
                        float high = F(y!, i);
                        if (low >= high)
                        {
                            return null;
                        }

                        float t = Math.Clamp((F(z!, i) - low) / (high - low), 0, 1);
                        bits[i] = Bits(t * t * (3 - (2 * t)));
                        break;
                    }

                case GlslBuiltInFunction.IsNan:
                    bits[i] = float.IsNaN(f) ? 1u : 0u;
                    break;
                case GlslBuiltInFunction.IsInf:
                    bits[i] = float.IsInfinity(f) ? 1u : 0u;
                    break;
                case GlslBuiltInFunction.FloatBitsToInt or GlslBuiltInFunction.FloatBitsToUint or
                    GlslBuiltInFunction.IntBitsToFloat or GlslBuiltInFunction.UintBitsToFloat:
                    bits[i] = v;
                    break;
                case GlslBuiltInFunction.MatrixCompMult:
                    bits[i] = Bits(f * F(y!, i));
                    break;
                case GlslBuiltInFunction.Not:
                    bits[i] = v ^ 1;
                    break;
                case GlslBuiltInFunction.LessThan or GlslBuiltInFunction.LessThanEqual or
                    GlslBuiltInFunction.GreaterThan or GlslBuiltInFunction.GreaterThanEqual:
                    {
                        GlslBinaryOp op = function switch
                        {
                            GlslBuiltInFunction.LessThan => GlslBinaryOp.Less,
                            GlslBuiltInFunction.LessThanEqual => GlslBinaryOp.LessEqual,
                            GlslBuiltInFunction.GreaterThan => GlslBinaryOp.Greater,
                            _ => GlslBinaryOp.GreaterEqual,
                        };
                        bits[i] = Scalar(op, basic, basic, v, At(y!, i))!.Value;
                        break;
                    }

                case GlslBuiltInFunction.Equal or GlslBuiltInFunction.NotEqual:
                    {
                        bool equal = basic == GlslBasicType.Float ? f == F(y!, i) : v == At(y!, i);
                        bits[i] = equal == (function == GlslBuiltInFunction.Equal) ? 1u : 0u;
                        break;
                    }

                default:
                    {
                        float g = y is null ? 0 : F(y, i);
                        float value = function switch
                        {
                            GlslBuiltInFunction.Radians => f * (MathF.PI / 180),
                            GlslBuiltInFunction.Degrees => f * (180 / MathF.PI),
                            GlslBuiltInFunction.Sin => MathF.Sin(f),
                            GlslBuiltInFunction.Cos => MathF.Cos(f),
                            GlslBuiltInFunction.Tan => MathF.Tan(f),
                            GlslBuiltInFunction.Asin => MathF.Asin(f),
                            GlslBuiltInFunction.Acos => MathF.Acos(f),
                            GlslBuiltInFunction.Atan => y is null ? MathF.Atan(f) : MathF.Atan2(f, g),
                            GlslBuiltInFunction.Sinh => MathF.Sinh(f),
                            GlslBuiltInFunction.Cosh => MathF.Cosh(f),
                            GlslBuiltInFunction.Tanh => MathF.Tanh(f),
                            GlslBuiltInFunction.Asinh => MathF.Asinh(f),
                            GlslBuiltInFunction.Acosh => MathF.Acosh(f),
                            GlslBuiltInFunction.Atanh => MathF.Atanh(f),
                            GlslBuiltInFunction.Pow => f < 0 ? float.NaN : MathF.Pow(f, g),
                            GlslBuiltInFunction.Exp => MathF.Exp(f),
                            GlslBuiltInFunction.Log => MathF.Log(f),
                            GlslBuiltInFunction.Exp2 => MathF.Pow(2, f),
                            GlslBuiltInFunction.Log2 => MathF.Log2(f),
                            GlslBuiltInFunction.Sqrt => MathF.Sqrt(f),
                            GlslBuiltInFunction.InverseSqrt => 1 / MathF.Sqrt(f),
                            GlslBuiltInFunction.Floor => MathF.Floor(f),
                            GlslBuiltInFunction.Trunc => MathF.Truncate(f),
                            GlslBuiltInFunction.Round or GlslBuiltInFunction.RoundEven => MathF.Round(f),
                            GlslBuiltInFunction.Ceil => MathF.Ceiling(f),
                            GlslBuiltInFunction.Fract => f - MathF.Floor(f),
                            GlslBuiltInFunction.Mod => f - (g * MathF.Floor(f / g)),
                            _ => float.NaN,
                        };

                        // An undefined result stays for the device.
                        if (!float.IsFinite(value))
                        {
                            return null;
                        }

                        bits[i] = Bits(value);
                        break;
                    }
            }
        }

        return bits;
    }

    private static uint Pick(bool smaller, GlslBasicType basic, uint a, uint b)
    {
        bool less = basic switch
        {
            GlslBasicType.Float => Float(b) < Float(a),
            GlslBasicType.Int => unchecked((int)b < (int)a),
            _ => b < a,
        };
        bool greater = basic switch
        {
            GlslBasicType.Float => Float(a) < Float(b),
            GlslBasicType.Int => unchecked((int)a < (int)b),
            _ => a < b,
        };
        return (smaller ? less : greater) ? b : a;
    }

    private static float Float(uint bits) => BitConverter.UInt32BitsToSingle(bits);

    private static uint Bits(float value) => BitConverter.SingleToUInt32Bits(value);
}
