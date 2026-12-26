using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using OneShader.IR;
using OneShader.Types;

namespace OneShader.Glsl;

internal sealed partial class GlslLowerer
{
    /// <summary>Something that can be assigned to: a pointer, and for a swizzle the components of the vector it points to.</summary>
    private readonly record struct Place(IrValue Pointer, int[]? Swizzle = null);

    private static HlslType Pointee(IrValue pointer) => ((PointerType)pointer.Type).Pointee;

    private static Constant ScalarConstant(GlslBasicType basic, uint bits) => Constant.FromBits(GlslTypeMap.Scalar(basic), bits);

    private Constant ConstantOf(GlslType type, uint[] bits)
    {
        if (bits.Length > GlslTypeMap.MaxElements * 4)
        {
            throw new GlslUnsupportedException("A constant is too large.");
        }

        int at = 0;
        return ConstantOf(type, bits, ref at);
    }

    private Constant ConstantOf(GlslType type, uint[] bits, ref int at)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (type.Kind)
        {
            case GlslTypeKind.Scalar:
                return ScalarConstant(type.Basic, bits[at++]);
            case GlslTypeKind.Vector:
            {
                var parts = new Constant[type.Rows];
                for (int i = 0; i < parts.Length; i++)
                {
                    parts[i] = ScalarConstant(type.Basic, bits[at++]);
                }

                return Constant.Composite(_types.Of(type), parts);
            }

            default:
            {
                int length = type.IsMatrix ? type.Columns : type.IsArray ? type.Length : type.Struct!.Fields.Count;
                var parts = new Constant[length];
                for (int i = 0; i < length; i++)
                {
                    var element = type.IsMatrix ? GlslType.Vector(type.Basic, type.Rows) : type.IsArray ? type.Element! : type.Struct!.Fields[i].Type;
                    parts[i] = ConstantOf(element, bits, ref at);
                }

                return Constant.Composite(_types.Of(type), parts);
            }
        }
    }

    // ---- uniform blocks -----------------------------------------------------------------------

    private readonly Dictionary<(string, int), GlobalVariable> _blocks = [];

    private GlobalVariable BlockGlobal(GlslBlockMemberExpr member)
    {
        var block = member.Block;
        int element = member.InstanceIndex switch
        {
            null => 0,
            GlslConstantExpr constant => (int)Math.Min(constant.Bits[0], (uint)block.ArraySize - 1),
            _ => throw new GlslUnsupportedException("An array of uniform blocks can only be indexed with a constant."),
        };
        if (!_blocks.TryGetValue((block.Name, element), out var global))
        {
            var (type, layout) = _types.UniformBlock(block);
            global = Resource(block.Name, AddressSpace.Uniform, new ResourceType(ResourceTypeKind.ConstantBuffer, type), _plan.BlockBindings[block.Name] + element);
            global.Layout = layout;
            _blocks.Add((block.Name, element), global);
        }

        return global;
    }

    // ---- places -------------------------------------------------------------------------------

    /// <summary>True when the expression names storage (a variable or a part of one).</summary>
    private static bool Stored(GlslExpr expression)
    {
        while (true)
        {
            switch (expression)
            {
                case GlslVariableExpr or GlslBlockMemberExpr:
                    return true;
                case GlslFieldExpr field:
                    expression = field.Target;
                    break;
                case GlslIndexExpr index:
                    expression = index.Target;
                    break;
                case GlslSwizzleExpr swizzle:
                    expression = swizzle.Target;
                    break;
                default:
                    return false;
            }
        }
    }

    private Place PlaceOf(GlslExpr expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case GlslVariableExpr named:
            {
                var variable = named.Variable;
                if (_locals.TryGetValue(variable, out var local))
                {
                    return new Place(local);
                }

                if (variable.Storage == GlslStorage.Uniform)
                {
                    var type = _types.Of(variable.Type);
                    return new Place(_b.AccessChain(_defaultBlock!, type, Constant.Int(_plan.MemberIndex[variable.Name])));
                }

                return new Place(PrivateOf(variable));
            }

            case GlslBlockMemberExpr member:
            {
                var block = BlockGlobal(member);
                return new Place(_b.AccessChain(block, _types.Of(member.Type), Constant.Int(member.Member)));
            }

            case GlslFieldExpr field:
            {
                var target = PlaceOf(field.Target);
                int at = _types.ValueField(field.Target.Type.Struct!, field.Field);
                return new Place(_b.AccessChain(target.Pointer, _types.Of(field.Type), Constant.Int(at)));
            }

            case GlslIndexExpr index:
            {
                var target = PlaceOf(index.Target);
                var element = _types.Of(index.Type);
                var at = Index(index.Index, Length(index.Target.Type));
                if (target.Swizzle is { } components)
                {
                    at = at is Constant constant ? Constant.UInt((uint)components[(int)constant.Bits]) : Component(components, at);
                }

                return new Place(_b.AccessChain(target.Pointer, element, at));
            }

            case GlslSwizzleExpr swizzle:
            {
                var target = PlaceOf(swizzle.Target);
                var components = new int[swizzle.Components.Length];
                for (int i = 0; i < components.Length; i++)
                {
                    components[i] = target.Swizzle is { } under ? under[swizzle.Components[i]] : swizzle.Components[i];
                }

                return new Place(target.Pointer, components);
            }

            default:
                throw new GlslUnsupportedException("An expression cannot be assigned to.");
        }
    }

    private IrValue Component(int[] components, IrValue at)
    {
        var parts = new Constant[components.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = Constant.UInt((uint)components[i]);
        }

        return _b.Emit(Opcode.VectorExtractDynamic, ScalarType.UInt, Constant.Composite(HlslType.Vector(ScalarType.UInt, parts.Length), parts), at);
    }

    private IrValue Load(Place place)
    {
        var value = _b.Load(place.Pointer);
        if (place.Swizzle is not { } components)
        {
            return value;
        }

        var element = Pointee(place.Pointer).ScalarElement!;
        return components.Length == 1
            ? _b.Extract(value, element, components[0])
            : _b.Shuffle(value, value, HlslType.Vector(element, components.Length), components);
    }

    private void Store(Place place, IrValue value)
    {
        if (place.Swizzle is not { } components)
        {
            _b.Store(place.Pointer, value);
            return;
        }

        var element = Pointee(place.Pointer).ScalarElement!;
        for (int i = 0; i < components.Length; i++)
        {
            var part = components.Length == 1 ? value : _b.Extract(value, element, i);
            _b.Store(_b.AccessChain(place.Pointer, element, Constant.Int(components[i])), part);
        }
    }

    private static int Length(GlslType type) => type.Kind switch
    {
        GlslTypeKind.Array => type.Length,
        GlslTypeKind.Matrix => type.Columns,
        _ => type.Rows,
    };

    /// <summary>An index that is always in range: a negative or too large one selects the last element.</summary>
    private IrValue Index(GlslExpr index, int length)
    {
        if (index is GlslConstantExpr constant)
        {
            return Constant.UInt(Math.Min(constant.Bits[0], (uint)length - 1));
        }

        var value = Value(index);
        if (index.Type.Basic == GlslBasicType.Int)
        {
            value = _b.Bitcast(value, ScalarType.UInt);
        }

        return _b.CallIntrinsic(Intrinsic.Min, ScalarType.UInt, value, Constant.UInt((uint)length - 1));
    }

    // ---- values -------------------------------------------------------------------------------

    /// <summary>Lowers an expression whose value nobody wants.</summary>
    private void Effect(GlslExpr expression)
    {
        if (expression is GlslCallExpr call)
        {
            Call(call);
        }
        else
        {
            Value(expression);
        }
    }

    private IrValue Value(GlslExpr expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        _b.Span = default;
        switch (expression)
        {
            case GlslConstantExpr constant:
                return ConstantOf(constant.Type, constant.Bits);
            case GlslVariableExpr or GlslBlockMemberExpr:
                return Load(PlaceOf(expression));
            case GlslFieldExpr field:
            {
                if (Stored(field))
                {
                    return Load(PlaceOf(field));
                }

                return _b.Extract(Value(field.Target), _types.Of(field.Type), _types.ValueField(field.Target.Type.Struct!, field.Field));
            }

            case GlslIndexExpr index:
                return Stored(index) ? Load(PlaceOf(index)) : Indexed(index);
            case GlslSwizzleExpr swizzle:
            {
                if (Stored(swizzle))
                {
                    return Load(PlaceOf(swizzle));
                }

                var target = Value(swizzle.Target);
                var element = GlslTypeMap.Scalar(swizzle.Type.Basic);
                return swizzle.Components.Length == 1
                    ? _b.Extract(target, element, swizzle.Components[0])
                    : _b.Shuffle(target, target, _types.Of(swizzle.Type), swizzle.Components);
            }

            case GlslUnaryExpr unary:
                return Unary(unary);
            case GlslBinaryExpr binary:
                return Binary(binary);
            case GlslAssignExpr assign:
            {
                var place = PlaceOf(assign.Target);
                IrValue value;
                if (assign.Op is { } op)
                {
                    var current = Load(place);
                    value = Arithmetic(op, current, assign.Target.Type, Value(assign.Value), assign.Value.Type, assign.Type);
                }
                else
                {
                    value = Value(assign.Value);
                }

                Store(place, value);
                return value;
            }

            case GlslConditionalExpr conditional:
                return Conditional(conditional);
            case GlslCommaExpr comma:
                Effect(comma.Left);
                return Value(comma.Right);
            case GlslCallExpr call:
                return Call(call) ?? throw new GlslUnsupportedException("A function without a value is used as one.");
            case GlslBuiltInCallExpr builtIn:
                return BuiltInCall(builtIn);
            case GlslTextureExpr texture:
                return Texture(texture);
            case GlslConstructorExpr constructor:
                return Construct(constructor);
            default:
                throw new GlslUnsupportedException("An expression is not supported.");
        }
    }

    private IrValue Indexed(GlslIndexExpr index)
    {
        var target = Value(index.Target);
        var type = _types.Of(index.Type);
        var at = Index(index.Index, Length(index.Target.Type));
        if (at is Constant constant)
        {
            return _b.Extract(target, type, (int)constant.Bits);
        }

        if (index.Target.Type.IsVector)
        {
            return _b.Emit(Opcode.VectorExtractDynamic, type, target, at);
        }

        var spill = _b.Alloca(target.Type);
        _b.Store(spill, target);
        return _b.Load(_b.AccessChain(spill, type, at));
    }

    private IrValue Unary(GlslUnaryExpr unary)
    {
        switch (unary.Op)
        {
            case GlslUnaryOp.Negate:
                return _b.Unary(Opcode.Neg, Value(unary.Operand));
            case GlslUnaryOp.Not:
                return _b.Unary(Opcode.LogicalNot, Value(unary.Operand));
            case GlslUnaryOp.BitNot:
                return _b.Unary(Opcode.BitNot, Value(unary.Operand));
            default:
            {
                var type = unary.Operand.Type;
                var place = PlaceOf(unary.Operand);
                var old = Load(place);
                uint one = type.Basic == GlslBasicType.Float ? BitConverter.SingleToUInt32Bits(1) : 1;
                var step = Splat(ScalarConstant(type.Basic, one), _types.Of(type));
                bool up = unary.Op is GlslUnaryOp.PreIncrement or GlslUnaryOp.PostIncrement;
                var result = _b.Binary(up ? Opcode.Add : Opcode.Sub, old, step);
                Store(place, result);
                return unary.Op is GlslUnaryOp.PreIncrement or GlslUnaryOp.PreDecrement ? result : old;
            }
        }
    }

    /// <summary>A scalar repeated into every component of a vector or matrix type.</summary>
    private IrValue Splat(IrValue scalar, HlslType type)
    {
        switch (type)
        {
            case VectorType:
                return _b.Construct(type, scalar);
            case MatrixType matrix:
            {
                var row = _b.Construct(HlslType.Vector(matrix.Element, matrix.Columns), scalar);
                var rows = new IrValue[matrix.Rows];
                System.Array.Fill(rows, row);
                return _b.Construct(type, rows);
            }

            default:
                return scalar;
        }
    }

    private IrValue Binary(GlslBinaryExpr binary)
    {
        if (binary.Op is GlslBinaryOp.LogicalAnd or GlslBinaryOp.LogicalOr)
        {
            // The right side runs only when it decides the result.
            bool and = binary.Op == GlslBinaryOp.LogicalAnd;
            var result = _b.Alloca(ScalarType.Bool);
            var first = Value(binary.Left);
            _b.Store(result, first);
            If(and ? first : _b.Unary(Opcode.LogicalNot, first), () => _b.Store(result, Value(binary.Right)), null);
            return _b.Load(result);
        }

        var left = Value(binary.Left);
        var right = Value(binary.Right);
        switch (binary.Op)
        {
            case GlslBinaryOp.LogicalXor:
                return _b.Compare(Opcode.Ne, left, right);
            case GlslBinaryOp.Equal:
                return Equal(left, right, binary.Left.Type);
            case GlslBinaryOp.NotEqual:
                return _b.Unary(Opcode.LogicalNot, Equal(left, right, binary.Left.Type));
            case GlslBinaryOp.Less:
                return _b.Compare(Opcode.Lt, left, right);
            case GlslBinaryOp.Greater:
                return _b.Compare(Opcode.Gt, left, right);
            case GlslBinaryOp.LessEqual:
                return _b.Compare(Opcode.Le, left, right);
            case GlslBinaryOp.GreaterEqual:
                return _b.Compare(Opcode.Ge, left, right);
            default:
                return Arithmetic(binary.Op, left, binary.Left.Type, right, binary.Right.Type, binary.Type);
        }
    }

    private IrValue Arithmetic(GlslBinaryOp op, IrValue left, GlslType leftType, IrValue right, GlslType rightType, GlslType result)
    {
        var type = _types.Of(result);
        if (op == GlslBinaryOp.Multiply && ((leftType.IsMatrix && !rightType.IsScalar) || (rightType.IsMatrix && !leftType.IsScalar)))
        {
            // The IR matrices are the transposes of GLSL's, so every product is taken in the other order.
            return _b.Emit(Opcode.MatMul, type, right, left);
        }

        bool shift = op is GlslBinaryOp.ShiftLeft or GlslBinaryOp.ShiftRight;
        if (shift && rightType.Basic != leftType.Basic)
        {
            var to = GlslTypeMap.Scalar(leftType.Basic);
            right = _b.Bitcast(right, rightType.IsScalar ? to : HlslType.Vector(to, rightType.Rows));
        }

        if (leftType.IsScalar && !result.IsScalar)
        {
            left = Splat(left, type);
        }

        if (rightType.IsScalar && !result.IsScalar)
        {
            right = Splat(right, type);
        }

        var opcode = op switch
        {
            GlslBinaryOp.Add => Opcode.Add,
            GlslBinaryOp.Subtract => Opcode.Sub,
            GlslBinaryOp.Multiply => Opcode.Mul,
            GlslBinaryOp.Divide => Opcode.Div,
            GlslBinaryOp.Remainder => Opcode.Rem,
            GlslBinaryOp.ShiftLeft => Opcode.Shl,
            GlslBinaryOp.ShiftRight => Opcode.Shr,
            GlslBinaryOp.BitAnd => Opcode.BitAnd,
            GlslBinaryOp.BitOr => Opcode.BitOr,
            _ => Opcode.BitXor,
        };

        if (opcode is Opcode.Div or Opcode.Rem && result.Basic is GlslBasicType.Int or GlslBasicType.UInt)
        {
            right = SafeDivisor(left, right, result);
        }

        return _b.Emit(opcode, type, left, right);
    }

    /// <summary>Replaces the divisors SPIR-V leaves undefined (zero, and -1 under the smallest int) by one.</summary>
    private IrValue SafeDivisor(IrValue left, IrValue right, GlslType type)
    {
        var scalar = GlslTypeMap.Scalar(type.Basic);
        HlslType bools = type.IsScalar ? ScalarType.Bool : HlslType.Vector(ScalarType.Bool, type.Rows);
        var shape = _types.Of(type);
        var one = Splat(Constant.FromBits(scalar, 1), shape);
        IrValue bad = _b.Compare(Opcode.Eq, right, Splat(Constant.FromBits(scalar, 0), shape));
        if (type.Basic == GlslBasicType.Int)
        {
            var smallest = _b.Compare(Opcode.Eq, left, Splat(Constant.FromBits(scalar, 0x80000000), shape));
            var minusOne = _b.Compare(Opcode.Eq, right, Splat(Constant.FromBits(scalar, 0xFFFFFFFF), shape));
            bad = _b.Emit(Opcode.LogicalOr, bools, bad, _b.Emit(Opcode.LogicalAnd, bools, smallest, minusOne));
        }

        return _b.Select(bad, one, right);
    }

    private IrValue Equal(IrValue left, IrValue right, GlslType type)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (type.Kind)
        {
            case GlslTypeKind.Scalar:
                return _b.Compare(Opcode.Eq, left, right);
            case GlslTypeKind.Vector:
                return _b.CallIntrinsic(Intrinsic.All, ScalarType.Bool, _b.Compare(Opcode.Eq, left, right));
            default:
            {
                int length = type.IsMatrix ? type.Columns : type.IsArray ? type.Length : type.Struct!.Fields.Count;
                IrValue all = Constant.Bool(true);
                for (int i = 0; i < length; i++)
                {
                    var element = type.IsMatrix ? GlslType.Vector(type.Basic, type.Rows) : type.IsArray ? type.Element! : type.Struct!.Fields[i].Type;
                    var ir = _types.Of(element);
                    var same = Equal(_b.Extract(left, ir, i), _b.Extract(right, ir, i), element);
                    all = i == 0 ? same : _b.Binary(Opcode.LogicalAnd, all, same);
                }

                return all;
            }
        }
    }

    private IrValue Conditional(GlslConditionalExpr conditional)
    {
        var condition = Value(conditional.Condition);
        if (Trivial(conditional.WhenTrue) && Trivial(conditional.WhenFalse))
        {
            return _b.Select(condition, Value(conditional.WhenTrue), Value(conditional.WhenFalse));
        }

        var type = _types.OfVariable(conditional.Type);
        var result = _b.Alloca(type);
        If(condition, () => _b.Store(result, Value(conditional.WhenTrue)), () => _b.Store(result, Value(conditional.WhenFalse)));
        return _b.Load(result);
    }

    private static bool Trivial(GlslExpr expression) => expression is GlslConstantExpr or GlslVariableExpr;

    private IrValue? Call(GlslCallExpr call)
    {
        var source = call.Function;
        var samplers = new SamplerRef?[source.Parameters.Count];
        var arguments = new List<IrValue>();
        var copyBack = new List<(Place Target, IrValue Temporary)>();
        for (int i = 0; i < source.Parameters.Count; i++)
        {
            var parameter = source.Parameters[i];
            var argument = call.Arguments[i];
            if (parameter.Type.IsSampler)
            {
                var sampler = Sampler(argument);
                samplers[i] = sampler;
                if (sampler.Index is { } index)
                {
                    arguments.Add(index);
                }

                continue;
            }

            if (parameter.Type.ContainsSampler)
            {
                throw new GlslUnsupportedException("Passing samplers inside a struct or array to a function is not supported.");
            }

            if (parameter.Storage == GlslStorage.ParameterIn)
            {
                arguments.Add(Value(argument));
                continue;
            }

            // Out and inout parameters are copied in and copied back.
            var target = PlaceOf(argument);
            var type = _types.OfVariable(parameter.Type);
            var temporary = _b.Alloca(type);
            _b.Store(temporary, parameter.Storage == GlslStorage.ParameterInOut ? Load(target) : Constant.Zero(type));
            arguments.Add(temporary);
            copyBack.Add((target, temporary));
        }

        var function = Specialize(source, samplers);
        var result = _b.Call(function, [.. arguments]);
        foreach (var (target, temporary) in copyBack)
        {
            Store(target, _b.Load(temporary));
        }

        return function.ReturnType.IsVoid ? null : result;
    }
}
