using System.Collections.Generic;
using OneShader.IR;
using OneShader.Syntax;
using OneShader.Types;

namespace OneShader.Semantics;

/// <summary>Lowering of atomics, byte-address buffer access and the out-parameter math intrinsics.</summary>
internal sealed partial class Lowerer
{
    private IrValue LowerAtomic(CallExpression c, BuiltinCall bi)
    {
        int form = bi.Extra;
        int valueArgs = form == 0 ? 1 : 2;
        var target = bi.ParamTypes[0];
        // InterlockedXxx64 on a byte-address buffer: the checker typed the value operands uint64_t.
        bool wide = bi.HasOffset && bi.ParamTypes.Length > 1 && bi.ParamTypes[1] is ScalarType { ScalarKind: ScalarKind.UInt64 };
        if (wide)
        {
            target = bi.ParamTypes[1];
        }

        IrValue? pointer = null;
        IrValue? texture = null;
        IrValue? coord = null;
        int firstValue = 1;
        if (bi.HasOffset)
        {
            // RWByteAddressBuffer method: a one-index access chain addresses one 32-bit word.
            var ma = (MemberAccessExpression)c.Callee;
            var buf = ResourcePointer(ma.Target);
            var word = _b.Binary(Opcode.Shr, Coerce(Rv(c.Arguments[0]), ScalarType.UInt), Constant.UInt(2));
            // The index stays a 32-bit word index even for 64-bit atomics (the offset must be a multiple of 8); backends scale it for their 64-bit view.
            pointer = buf is null ? null : _b.AccessChain(buf, wide ? target : ScalarType.UInt, word);
        }
        else if (StripScalarSwizzle(c.Arguments[0]) is IndexExpression { Target.Type: ResourceType { IsTexture: true } or ResourceType { ResourceKind: ResourceTypeKind.RWBuffer } } tix)
        {
            texture = ResourcePointer(tix.Target);
            int dims = tix.Index.Type is VectorType iv ? iv.Count : 1;
            coord = Coerce(Rv(tix.Index), dims == 1 ? ScalarType.UInt : HlslType.Vector(ScalarType.UInt, dims));
        }
        else
        {
            pointer = Address(StripScalarSwizzle(c.Arguments[0]));
        }

        if (pointer is null && texture is null)
        {
            Fail("This atomic target cannot be addressed.", c.Arguments[0].Span);
            return Constant.Zero(ScalarType.Int);
        }

        var values = new IrValue[valueArgs];
        for (int i = 0; i < valueArgs; i++)
        {
            values[i] = Coerce(Rv(c.Arguments[firstValue + i]), target);
        }

        Instruction inst;
        if (form == 0)
        {
            inst = texture is null
                ? _b.Emit(Opcode.AtomicRmw, target, pointer!, values[0])
                : _b.Emit(Opcode.AtomicRmw, target, texture, coord!, values[0]);
            inst.Immediates.Add((int)bi.Atomic);
        }
        else
        {
            // Operands: target, comparand, new value (HLSL order: compare then value).
            inst = texture is null
                ? _b.Emit(Opcode.AtomicCompareExchange, target, pointer!, values[0], values[1])
                : _b.Emit(Opcode.AtomicCompareExchange, target, texture, coord!, values[0], values[1]);
        }

        if (c.Arguments.Count > firstValue + valueArgs)
        {
            var outArg = c.Arguments[^1];
            Store(outArg, Coerce(inst, outArg.Type!));
        }

        return Constant.Zero(ScalarType.Int);
    }

    /// <summary>Drops parentheses and a <c>.x</c> on a scalar, which names the same storage.</summary>
    private static Expression StripScalarSwizzle(Expression e)
    {
        while (true)
        {
            e = UnwrapParen(e);
            if (e is MemberAccessExpression { SwizzleComponents: not null, Target.Type: ScalarType } m)
            {
                e = m.Target;
                continue;
            }

            return e;
        }
    }

    private IrValue AddBytes(IrValue offset, int bytes) =>
        bytes == 0 ? offset : _b.Binary(Opcode.Add, offset, Constant.UInt((uint)bytes));

    /// <summary>
    /// The layout a struct or array has as an element of a structured buffer: DXC reads and writes <c>Load&lt;T&gt;</c> and
    /// <c>Store&lt;T&gt;</c> at those member offsets (vector-relaxed std430), not at the C-style offsets sizeof reports.
    /// </summary>
    private TypeLayout? ByteLayout(HlslType t)
    {
        if (t is not (StructType or ArrayType))
        {
            return null;
        }

        if (BufferLayout.TryCompute(t, BufferLayoutRules.StorageBuffer, _mod.LayoutOptions, out var l, out string? why))
        {
            return l;
        }

        Fail("'" + t + "' cannot be read from or written to a byte-address buffer: " + why + ".", default);
        return null;
    }

    private IrValue LoadBytes(IrValue buf, IrValue offset, HlslType t, TypeLayout? layout = null, bool layoutDone = false)
    {
        if (!layoutDone)
        {
            layout = ByteLayout(t);
        }

        switch (t)
        {
            case StructType st when layout is not null:
            {
                var parts = new IrValue[st.Fields.Count];
                for (int i = 0; i < parts.Length; i++)
                {
                    var m = layout.Members[i];
                    parts[i] = LoadBytes(buf, AddBytes(offset, m.Offset), st.Fields[i].Type, m.Layout, true);
                }

                return _b.Construct(st, parts);
            }

            case ArrayType at when layout is not null:
            {
                var parts = new IrValue[at.Length];
                for (int i = 0; i < parts.Length; i++)
                {
                    parts[i] = LoadBytes(buf, AddBytes(offset, i * layout.ArrayStride), at.Element, layout.Element, true);
                }

                return _b.Construct(at, parts);
            }

            case MatrixType mt:
            {
                // DXC moves a matrix as its columns one after another with no padding, whatever its declared packing.
                int es = mt.Element.StorageBytes(false) == 8 ? 8 : 4;
                HlslType colType = mt.Rows == 1 ? mt.Element : HlslType.Vector(mt.Element, mt.Rows);
                var cols = new IrValue[mt.Columns];
                for (int c = 0; c < cols.Length; c++)
                {
                    cols[c] = LoadBytes(buf, AddBytes(offset, c * mt.Rows * es), colType, null, true);
                }

                var rows = new IrValue[mt.Rows];
                for (int r = 0; r < rows.Length; r++)
                {
                    var cells = new IrValue[mt.Columns];
                    for (int c = 0; c < cells.Length; c++)
                    {
                        cells[c] = mt.Rows == 1 ? cols[c] : _b.Extract(cols[c], mt.Element, r);
                    }

                    rows[r] = mt.Columns == 1 ? cells[0] : _b.Construct(HlslType.Vector(mt.Element, mt.Columns), cells);
                }

                return _b.Construct(mt, rows);
            }

            case VectorType bv when bv.Element.ScalarKind == ScalarKind.Bool:
            {
                // A bool is a 32-bit word: nonzero reads as true.
                var lanes = new IrValue[bv.Count];
                for (int i = 0; i < lanes.Length; i++)
                {
                    lanes[i] = LoadBytes(buf, AddBytes(offset, 4 * i), ScalarType.Bool, null, true);
                }

                return _b.Construct(bv, lanes);
            }

            case ScalarType { ScalarKind: ScalarKind.Bool }:
                return _b.Compare(Opcode.Ne, _b.Emit(Opcode.ByteAddressLoad, ScalarType.UInt, buf, offset), Constant.UInt(0));

            case ScalarType or VectorType when t.ScalarElement is { } wide && TypeOps.BitWidth(wide) == 64:
            {
                // A 64-bit element is two 32-bit words, low word first, as DXC reads it.
                var pair = HlslType.Vector(ScalarType.UInt, 2);
                if (t is not VectorType wv)
                {
                    return _b.Bitcast(_b.Emit(Opcode.ByteAddressLoad, pair, buf, offset), t);
                }

                var lanes = new IrValue[wv.Count];
                for (int i = 0; i < lanes.Length; i++)
                {
                    lanes[i] = _b.Bitcast(_b.Emit(Opcode.ByteAddressLoad, pair, buf, AddBytes(offset, 8 * i)), wv.Element);
                }

                return _b.Construct(wv, lanes);
            }

            case ScalarType or VectorType:
            {
                var bits = t is VectorType vt ? (HlslType)HlslType.Vector(ScalarType.UInt, vt.Count) : ScalarType.UInt;
                IrValue v = _b.Emit(Opcode.ByteAddressLoad, bits, buf, offset);
                return t.ScalarElement == ScalarType.UInt ? v : _b.Bitcast(v, t);
            }

            default:
                Fail("This type cannot be loaded from a byte-address buffer.", default);
                return Constant.Zero(t);
        }
    }

    private void StoreBytes(IrValue buf, IrValue offset, IrValue value, TypeLayout? layout = null, bool layoutDone = false)
    {
        var t = value.Type;
        if (!layoutDone)
        {
            layout = ByteLayout(t);
        }

        switch (t)
        {
            case StructType st when layout is not null:
            {
                for (int i = 0; i < st.Fields.Count; i++)
                {
                    var m = layout.Members[i];
                    StoreBytes(buf, AddBytes(offset, m.Offset), _b.Extract(value, st.Fields[i].Type, i), m.Layout, true);
                }

                break;
            }

            case ArrayType at when layout is not null:
            {
                for (int i = 0; i < at.Length; i++)
                {
                    StoreBytes(buf, AddBytes(offset, i * layout.ArrayStride), _b.Extract(value, at.Element, i), layout.Element, true);
                }

                break;
            }

            case MatrixType mt:
            {
                int es = mt.Element.StorageBytes(false) == 8 ? 8 : 4;
                HlslType colType = mt.Rows == 1 ? mt.Element : HlslType.Vector(mt.Element, mt.Rows);
                for (int c = 0; c < mt.Columns; c++)
                {
                    var cells = new IrValue[mt.Rows];
                    for (int r = 0; r < cells.Length; r++)
                    {
                        cells[r] = _b.Extract(value, mt.Element, r, c);
                    }

                    StoreBytes(buf, AddBytes(offset, c * mt.Rows * es), mt.Rows == 1 ? cells[0] : _b.Construct(colType, cells), null, true);
                }

                break;
            }

            case VectorType bv when bv.Element.ScalarKind == ScalarKind.Bool:
            {
                for (int i = 0; i < bv.Count; i++)
                {
                    StoreBytes(buf, AddBytes(offset, 4 * i), _b.Extract(value, bv.Element, i), null, true);
                }

                break;
            }

            case ScalarType { ScalarKind: ScalarKind.Bool }:
                _b.Emit(Opcode.ByteAddressStore, HlslType.Void, buf, offset, _b.Select(value, Constant.UInt(1), Constant.UInt(0)));
                break;

            case ScalarType or VectorType when t.ScalarElement is { } wide && TypeOps.BitWidth(wide) == 64:
            {
                var pair = HlslType.Vector(ScalarType.UInt, 2);
                if (t is not VectorType wv)
                {
                    _b.Emit(Opcode.ByteAddressStore, HlslType.Void, buf, offset, _b.Bitcast(value, pair));
                    break;
                }

                for (int i = 0; i < wv.Count; i++)
                {
                    _b.Emit(Opcode.ByteAddressStore, HlslType.Void, buf, AddBytes(offset, 8 * i), _b.Bitcast(_b.Extract(value, wv.Element, i), pair));
                }

                break;
            }

            case ScalarType or VectorType:
            {
                var bits = t is VectorType vt ? (HlslType)HlslType.Vector(ScalarType.UInt, vt.Count) : ScalarType.UInt;
                var v = t.ScalarElement == ScalarType.UInt ? value : _b.Bitcast(value, bits);
                _b.Emit(Opcode.ByteAddressStore, HlslType.Void, buf, offset, v);
                break;
            }

            default:
                Fail("This type cannot be stored to a byte-address buffer.", default);
                break;
        }
    }

    private IrValue LowerByteAddress(CallExpression c, BuiltinCall bi)
    {
        var ma = (MemberAccessExpression)c.Callee;
        var buf = ResourcePointer(ma.Target);
        if (buf is null)
        {
            Fail("The byte-address buffer must be a resource variable.", ma.Span);
            return Constant.Zero(bi.Result);
        }

        var offset = Arg(c, bi, 0);
        if (bi.Extra == 0)
        {
            return LoadBytes(buf, offset, bi.Result);
        }

        StoreBytes(buf, offset, Arg(c, bi, 1));
        return Constant.Zero(ScalarType.Int);
    }

    private IrValue LowerOutIntrinsic(CallExpression c, BuiltinCall bi)
    {
        var ops = new List<IrValue> { Arg(c, bi, 0) };
        var copyOut = new List<(IrValue Temp, Expression Arg)>();
        for (int i = 1; i < bi.ParamTypes.Length; i++)
        {
            var arg = c.Arguments[i];
            var pt = bi.ParamTypes[i];
            var addr = Address(arg);
            if (addr is not null && addr.Type is PointerType { Space: AddressSpace.Function } && arg.Type!.Equals(pt))
            {
                ops.Add(addr);
                continue;
            }

            var tmp = _b.Alloca(pt, "out");
            ops.Add(tmp);
            copyOut.Add((tmp, arg));
        }

        var r = _b.CallIntrinsic(bi.Ir, bi.Result, [.. ops]);
        foreach (var (tmp, arg) in copyOut)
        {
            Store(arg, Coerce(_b.Load(tmp), arg.Type!));
        }

        return bi.Result.IsVoid ? Constant.Zero(ScalarType.Int) : r;
    }
}
