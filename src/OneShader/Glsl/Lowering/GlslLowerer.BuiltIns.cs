using System;
using System.Collections.Generic;
using OneShader.IR;
using OneShader.Types;

namespace OneShader.Glsl;

internal sealed partial class GlslLowerer
{
    private static HlslType Shape(ScalarType scalar, int size) => size == 1 ? scalar : HlslType.Vector(scalar, size);

    private IrValue Apply(Intrinsic intrinsic, HlslType type, params IrValue[] arguments) => _b.CallIntrinsic(intrinsic, type, arguments);

    /// <summary>A scalar or vector converted between float, int, uint and bool.</summary>
    private IrValue Convert(IrValue value, GlslBasicType from, GlslBasicType to, int size)
    {
        if (from == to)
        {
            return value;
        }

        var type = Shape(GlslTypeMap.Scalar(to), size);
        uint one = from == GlslBasicType.Float ? BitConverter.SingleToUInt32Bits(1) : 1;
        if (from == GlslBasicType.Bool)
        {
            uint set = to == GlslBasicType.Float ? BitConverter.SingleToUInt32Bits(1) : one;
            return _b.Select(value, Splat(ScalarConstant(to, set), type), Splat(ScalarConstant(to, 0), type));
        }

        if (to == GlslBasicType.Bool)
        {
            return _b.Compare(Opcode.Ne, value, Splat(ScalarConstant(from, 0), Shape(GlslTypeMap.Scalar(from), size)));
        }

        return from != GlslBasicType.Float && to != GlslBasicType.Float ? _b.Bitcast(value, type) : _b.Convert(value, type);
    }

    private IrValue Construct(GlslConstructorExpr constructor)
    {
        var type = constructor.Type;
        var arguments = constructor.Arguments;
        var values = new IrValue[arguments.Count];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = Value(arguments[i]);
        }

        if (type.IsArray || type.IsStruct)
        {
            return _b.Construct(_types.OfVariable(type), values);
        }

        var ir = _types.Of(type);
        var first = arguments[0].Type;
        var column = GlslTypeMap.Scalar(type.Basic);
        if (arguments.Count == 1)
        {
            if (first.Equals(type))
            {
                return values[0];
            }

            if (first.IsScalar)
            {
                var scalar = Convert(values[0], first.Basic, type.Basic, 1);
                return type.IsMatrix ? Matrix(type, (c, r) => c == r ? scalar : Constant.Float(0)) : Splat(scalar, ir);
            }

            if (first.IsMatrix && type.IsMatrix)
            {
                var source = values[0];
                return Matrix(type, (c, r) => c < first.Columns && r < first.Rows
                    ? _b.Extract(_b.Extract(source, HlslType.Vector(ScalarType.Float, first.Rows), c), ScalarType.Float, r)
                    : Constant.Float(c == r ? 1 : 0));
            }

            if (first.IsVector && type.IsVector && first.Rows == type.Rows)
            {
                return Convert(values[0], first.Basic, type.Basic, type.Rows);
            }
        }

        // Any mix of scalars, vectors and matrices: their components in order, as far as needed.
        var parts = new List<IrValue>(type.ComponentCount);
        for (int i = 0; i < arguments.Count && parts.Count < type.ComponentCount; i++)
        {
            var from = arguments[i].Type;
            for (int c = 0; c < from.Columns && parts.Count < type.ComponentCount; c++)
            {
                var vector = from.IsMatrix ? _b.Extract(values[i], HlslType.Vector(ScalarType.Float, from.Rows), c) : values[i];
                for (int r = 0; r < from.Rows && parts.Count < type.ComponentCount; r++)
                {
                    var part = from.IsScalar ? vector : _b.Extract(vector, GlslTypeMap.Scalar(from.Basic), r);
                    parts.Add(Convert(part, from.Basic, type.Basic, 1));
                }
            }
        }

        if (type.IsScalar)
        {
            return parts[0];
        }

        return type.IsMatrix ? Matrix(type, (c, r) => parts[(c * type.Rows) + r]) : _b.Construct(HlslType.Vector(column, type.Rows), [.. parts]);
    }

    private IrValue Matrix(GlslType type, Func<int, int, IrValue> element)
    {
        var columns = new IrValue[type.Columns];
        var column = HlslType.Vector(ScalarType.Float, type.Rows);
        for (int c = 0; c < columns.Length; c++)
        {
            var parts = new IrValue[type.Rows];
            for (int r = 0; r < parts.Length; r++)
            {
                parts[r] = element(c, r);
            }

            columns[c] = _b.Construct(column, parts);
        }

        return _b.Construct(_types.Of(type), columns);
    }

    private IrValue BuiltInCall(GlslBuiltInCallExpr call)
    {
        var function = call.Function;
        var arguments = call.Arguments;
        var result = call.Type;
        var type = _types.Of(result);
        if (function == GlslBuiltInFunction.Modf)
        {
            var x = Value(arguments[0]);
            var target = PlaceOf(arguments[1]);
            var whole = _b.Alloca(type);
            var fraction = Apply(Intrinsic.Modf, type, x, whole);
            Store(target, _b.Load(whole));
            return fraction;
        }

        var v = new IrValue[arguments.Count];
        for (int i = 0; i < v.Length; i++)
        {
            v[i] = Value(arguments[i]);
        }

        var first = arguments[0].Type;

        // A scalar argument beside vectors stands for that value in every component.
        IrValue Wide(int i) => arguments[i].Type.IsScalar && !result.IsScalar
            ? Splat(v[i], Shape(GlslTypeMap.Scalar(arguments[i].Type.Basic), result.Rows))
            : v[i];

        IrValue Unary(Intrinsic intrinsic) => Apply(intrinsic, type, v[0]);
        IrValue Compare(Opcode opcode) => _b.Compare(opcode, v[0], v[1]);

        switch (function)
        {
            case GlslBuiltInFunction.Radians: return Unary(Intrinsic.Radians);
            case GlslBuiltInFunction.Degrees: return Unary(Intrinsic.Degrees);
            case GlslBuiltInFunction.Sin: return Unary(Intrinsic.Sin);
            case GlslBuiltInFunction.Cos: return Unary(Intrinsic.Cos);
            case GlslBuiltInFunction.Tan: return Unary(Intrinsic.Tan);
            case GlslBuiltInFunction.Asin: return Unary(Intrinsic.Asin);
            case GlslBuiltInFunction.Acos: return Unary(Intrinsic.Acos);
            case GlslBuiltInFunction.Atan:
                return v.Length == 1 ? Unary(Intrinsic.Atan) : Apply(Intrinsic.Atan2, type, v[0], v[1]);
            case GlslBuiltInFunction.Sinh: return Unary(Intrinsic.Sinh);
            case GlslBuiltInFunction.Cosh: return Unary(Intrinsic.Cosh);
            case GlslBuiltInFunction.Tanh: return Unary(Intrinsic.Tanh);
            case GlslBuiltInFunction.Asinh: return Unary(Intrinsic.Asinh);
            case GlslBuiltInFunction.Acosh: return Unary(Intrinsic.Acosh);
            case GlslBuiltInFunction.Atanh: return Unary(Intrinsic.Atanh);
            case GlslBuiltInFunction.Pow: return Apply(Intrinsic.Pow, type, v[0], v[1]);
            case GlslBuiltInFunction.Exp: return Unary(Intrinsic.Exp);
            case GlslBuiltInFunction.Log: return Unary(Intrinsic.Log);
            case GlslBuiltInFunction.Exp2: return Unary(Intrinsic.Exp2);
            case GlslBuiltInFunction.Log2: return Unary(Intrinsic.Log2);
            case GlslBuiltInFunction.Sqrt: return Unary(Intrinsic.Sqrt);
            case GlslBuiltInFunction.InverseSqrt: return Unary(Intrinsic.Rsqrt);
            case GlslBuiltInFunction.Abs: return Unary(Intrinsic.Abs);
            case GlslBuiltInFunction.Sign: return Unary(Intrinsic.Sign);
            case GlslBuiltInFunction.Floor: return Unary(Intrinsic.Floor);
            case GlslBuiltInFunction.Trunc: return Unary(Intrinsic.Trunc);
            case GlslBuiltInFunction.Round or GlslBuiltInFunction.RoundEven: return Unary(Intrinsic.Round);
            case GlslBuiltInFunction.Ceil: return Unary(Intrinsic.Ceil);
            case GlslBuiltInFunction.Fract: return Unary(Intrinsic.Frac);
            case GlslBuiltInFunction.Mod:
            {
                // x - y * floor(x / y): the sign of the divisor, unlike a remainder.
                var y = Wide(1);
                var quotient = Apply(Intrinsic.Floor, type, _b.Binary(Opcode.Div, v[0], y));
                return _b.Binary(Opcode.Sub, v[0], _b.Binary(Opcode.Mul, y, quotient));
            }

            case GlslBuiltInFunction.Min: return Apply(Intrinsic.Min, type, v[0], Wide(1));
            case GlslBuiltInFunction.Max: return Apply(Intrinsic.Max, type, v[0], Wide(1));
            case GlslBuiltInFunction.Clamp: return Apply(Intrinsic.Clamp, type, v[0], Wide(1), Wide(2));
            case GlslBuiltInFunction.Mix:
                return arguments[2].Type.Basic == GlslBasicType.Bool
                    ? _b.Select(v[2], v[1], v[0])
                    : Apply(Intrinsic.Lerp, type, v[0], v[1], Wide(2));
            case GlslBuiltInFunction.Step: return Apply(Intrinsic.Step, type, Wide(0), v[1]);
            case GlslBuiltInFunction.SmoothStep: return Apply(Intrinsic.SmoothStep, type, Wide(0), Wide(1), v[2]);
            case GlslBuiltInFunction.IsNan: return Unary(Intrinsic.IsNan);
            case GlslBuiltInFunction.IsInf: return Unary(Intrinsic.IsInf);
            case GlslBuiltInFunction.FloatBitsToInt or GlslBuiltInFunction.FloatBitsToUint or
                GlslBuiltInFunction.IntBitsToFloat or GlslBuiltInFunction.UintBitsToFloat:
                return _b.Bitcast(v[0], type);
            case GlslBuiltInFunction.PackUnorm2x16 or GlslBuiltInFunction.PackSnorm2x16:
            {
                bool signed = function == GlslBuiltInFunction.PackSnorm2x16;
                var float2 = HlslType.Vector(ScalarType.Float, 2);
                var clamped = Apply(Intrinsic.Clamp, float2, v[0], Splat(Constant.Float(signed ? -1 : 0), float2), Splat(Constant.Float(1), float2));
                var scaled = Apply(Intrinsic.Round, float2, _b.Binary(Opcode.Mul, clamped, Splat(Constant.Float(signed ? 32767 : 65535), float2)));
                IrValue Half(int i)
                {
                    var part = _b.Extract(scaled, ScalarType.Float, i);
                    return signed ? _b.Bitcast(_b.Convert(part, ScalarType.Int), ScalarType.UInt) : _b.Convert(part, ScalarType.UInt);
                }

                return Join(Half(0), Half(1));
            }

            case GlslBuiltInFunction.PackHalf2x16:
            {
                var halves = Apply(Intrinsic.PackHalf, HlslType.Vector(ScalarType.UInt, 2), v[0]);
                return Join(_b.Extract(halves, ScalarType.UInt, 0), _b.Extract(halves, ScalarType.UInt, 1));
            }

            case GlslBuiltInFunction.UnpackHalf2x16:
            {
                var uint2 = HlslType.Vector(ScalarType.UInt, 2);
                var halves = _b.Construct(uint2,
                    _b.Binary(Opcode.BitAnd, v[0], Constant.UInt(0xFFFF)), _b.Binary(Opcode.Shr, v[0], Constant.UInt(16)));
                return Apply(Intrinsic.UnpackHalf, type, halves);
            }

            case GlslBuiltInFunction.UnpackUnorm2x16 or GlslBuiltInFunction.UnpackSnorm2x16:
            {
                bool signed = function == GlslBuiltInFunction.UnpackSnorm2x16;
                IrValue Half(int i)
                {
                    IrValue part = i == 0 ? _b.Binary(Opcode.Shl, v[0], Constant.UInt(16)) : v[0];
                    if (signed)
                    {
                        var shifted = _b.Binary(Opcode.Shr, _b.Bitcast(part, ScalarType.Int), Constant.Int(16));
                        var value = _b.Binary(Opcode.Div, _b.Convert(shifted, ScalarType.Float), Constant.Float(32767));
                        return Apply(Intrinsic.Clamp, ScalarType.Float, value, Constant.Float(-1), Constant.Float(1));
                    }

                    return _b.Binary(Opcode.Div, _b.Convert(_b.Binary(Opcode.Shr, part, Constant.UInt(16)), ScalarType.Float), Constant.Float(65535));
                }

                return _b.Construct(type, Half(0), Half(1));
            }

            case GlslBuiltInFunction.Length: return Unary(Intrinsic.Length);
            case GlslBuiltInFunction.Distance: return Apply(Intrinsic.Distance, type, v[0], v[1]);
            case GlslBuiltInFunction.Dot:
                return first.IsScalar ? _b.Binary(Opcode.Mul, v[0], v[1]) : Apply(Intrinsic.Dot, type, v[0], v[1]);
            case GlslBuiltInFunction.Cross: return Apply(Intrinsic.Cross, type, v[0], v[1]);
            case GlslBuiltInFunction.Normalize: return Unary(Intrinsic.Normalize);
            case GlslBuiltInFunction.FaceForward: return Apply(Intrinsic.FaceForward, type, v[0], v[1], v[2]);
            case GlslBuiltInFunction.Reflect: return Apply(Intrinsic.Reflect, type, v[0], v[1]);
            case GlslBuiltInFunction.Refract: return Apply(Intrinsic.Refract, type, v[0], v[1], v[2]);
            case GlslBuiltInFunction.MatrixCompMult: return _b.Binary(Opcode.Mul, v[0], v[1]);

            // outerProduct(c, r) is c times r transposed; transposed again for the IR that is r times c transposed.
            case GlslBuiltInFunction.OuterProduct: return _b.Emit(Opcode.OuterProduct, type, v[1], v[0]);
            case GlslBuiltInFunction.Transpose: return _b.Emit(Opcode.Transpose, type, v[0]);
            case GlslBuiltInFunction.Determinant: return Unary(Intrinsic.Determinant);
            case GlslBuiltInFunction.Inverse: return Unary(Intrinsic.MatrixInverse);
            case GlslBuiltInFunction.LessThan: return Compare(Opcode.Lt);
            case GlslBuiltInFunction.LessThanEqual: return Compare(Opcode.Le);
            case GlslBuiltInFunction.GreaterThan: return Compare(Opcode.Gt);
            case GlslBuiltInFunction.GreaterThanEqual: return Compare(Opcode.Ge);
            case GlslBuiltInFunction.Equal: return Compare(Opcode.Eq);
            case GlslBuiltInFunction.NotEqual: return Compare(Opcode.Ne);
            case GlslBuiltInFunction.Any: return Unary(Intrinsic.Any);
            case GlslBuiltInFunction.All: return Unary(Intrinsic.All);
            case GlslBuiltInFunction.Not: return _b.Unary(Opcode.LogicalNot, v[0]);
            case GlslBuiltInFunction.Dfdx: return Unary(Intrinsic.Ddx);
            case GlslBuiltInFunction.Dfdy: return Unary(Intrinsic.Ddy);
            case GlslBuiltInFunction.Fwidth: return Unary(Intrinsic.Fwidth);
            default:
                throw new GlslUnsupportedException("The built-in function " + function + " is not supported.");
        }
    }

    /// <summary>Two 16-bit values in one uint, the first in the low half.</summary>
    private IrValue Join(IrValue low, IrValue high) => _b.Binary(Opcode.BitOr,
        _b.Binary(Opcode.BitAnd, low, Constant.UInt(0xFFFF)), _b.Binary(Opcode.Shl, high, Constant.UInt(16)));
}
