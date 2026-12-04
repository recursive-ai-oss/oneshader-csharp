using System.Collections.Generic;
using OneShader.Types;

namespace OneShader.IR;

/// <summary>
/// Removes the run-time choices between resources that lowering leaves behind. A texture, sampler or buffer has no value
/// that SPIR-V, Metal and WGSL let a branch select, so a use of a chosen resource is repeated once per candidate under a
/// <see cref="Opcode.Switch"/> on the choice, and the results rejoin in a phi.
/// </summary>
/// <remarks>
/// A choice is an <see cref="Opcode.Select"/> whose first operand is an integer index and whose other operands are the
/// candidates (resource pointers, or choices again); an index past the last candidate picks the last one.
/// </remarks>
internal static class ResourceSelects
{
    /// <summary>True for a choice between resources (as opposed to an ordinary value select).</summary>
    public static bool IsChoice(IrValue v) =>
        v is Instruction { Op: Opcode.Select } i && i.Operands.Count >= 1 && i.Operands[0].Type is ScalarType { IsInteger: true };

    /// <summary>Rewrites every use of a choice in <paramref name="f"/>; returns false when one could not be rewritten.</summary>
    public static bool Expand(IrFunction f)
    {
        bool any = false;
        foreach (var b in f.Blocks)
        {
            foreach (var i in b.Instructions)
            {
                if (IsChoice(i))
                {
                    any = true;
                    break;
                }
            }

            if (any)
            {
                break;
            }
        }

        if (!any)
        {
            return true;
        }

        var map = new Dictionary<IrValue, IrValue>(ReferenceEqualityComparer.Instance);
        for (int bi = 0; bi < f.Blocks.Count; bi++)
        {
            var block = f.Blocks[bi];
            for (int ii = 0; ii < block.Instructions.Count; ii++)
            {
                var inst = block.Instructions[ii];
                if (IsChoice(inst) || inst.Op == Opcode.AccessChain || inst.Op == Opcode.Phi)
                {
                    continue;
                }

                var choice = FindChoice(inst);
                if (choice is null)
                {
                    continue;
                }

                int inserted = Split(f, bi, ii, inst, choice, map);
                if (inserted < 0)
                {
                    break;
                }

                // The instruction stays; revisit it in case it names another choice.
                ii += inserted - 1;
            }
        }

        // Rewrite users of the replaced results in one sweep.
        foreach (var b in f.Blocks)
        {
            foreach (var i in b.Instructions)
            {
                for (int k = 0; k < i.Operands.Count; k++)
                {
                    var o = i.Operands[k];
                    for (int guard = 0; guard < 100_000 && map.TryGetValue(o, out var next); guard++)
                    {
                        o = next;
                    }

                    i.Operands[k] = o;
                }
            }
        }

        return Sweep(f);
    }

    private static Instruction? FindChoice(Instruction inst)
    {
        foreach (var op in inst.Operands)
        {
            var found = FindIn(op, 0);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static Instruction? FindIn(IrValue v, int depth)
    {
        if (depth > 64)
        {
            return null;
        }

        if (IsChoice(v))
        {
            return (Instruction)v;
        }

        if (v is Instruction { Op: Opcode.AccessChain } chain && chain.Operands.Count > 0)
        {
            return FindIn(chain.Operands[0], depth + 1);
        }

        return null;
    }

    private static IrValue Substitute(IrValue v, Instruction choice, IrValue leaf, List<Instruction> into, BasicBlock where)
    {
        if (ReferenceEquals(v, choice))
        {
            return leaf;
        }

        if (v is Instruction { Op: Opcode.AccessChain } chain && FindIn(chain, 0) is { } inner && ReferenceEquals(inner, choice))
        {
            var ops = new List<IrValue>(chain.Operands) { [0] = Substitute(chain.Operands[0], choice, leaf, into, where) };
            var copy = new Instruction(Opcode.AccessChain, leaf.Type is PointerType lp && chain.Type is PointerType cp ? new PointerType(lp.Space, cp.Pointee) : chain.Type, ops)
            {
                Span = chain.Span,
                Parent = where,
            };
            into.Add(copy);
            return copy;
        }

        return v;
    }

    private static int Split(IrFunction f, int bi, int ii, Instruction inst, Instruction choice, Dictionary<IrValue, IrValue> map)
    {
        var block = f.Blocks[bi];
        int n = choice.Operands.Count - 1;
        if (n == 1)
        {
            // One candidate: use it directly, with no branch.
            var before = new List<Instruction>();
            for (int o = 0; o < inst.Operands.Count; o++)
            {
                inst.Operands[o] = Substitute(inst.Operands[o], choice, choice.Operands[1], before, block);
            }

            block.Instructions.InsertRange(ii, before);
            return before.Count;
        }

        var tail = block.Instructions.GetRange(ii + 1, block.Instructions.Count - ii - 1);
        block.Instructions.RemoveRange(ii, block.Instructions.Count - ii);

        var merge = new BasicBlock(f, "choice.end");
        var arms = new List<BasicBlock>(n);
        for (int k = 0; k < n; k++)
        {
            arms.Add(new BasicBlock(f, "choice.arm"));
        }

        // The original terminator moves to the merge block, with any structured role of the block it ended.
        merge.Instructions.AddRange(tail);
        foreach (var t in tail)
        {
            t.Parent = merge;
        }

        merge.Structure = block.Structure;
        merge.MergeBlock = block.MergeBlock;
        merge.ContinueBlock = block.ContinueBlock;
        merge.Hint = block.Hint;
        block.Structure = StructureKind.None;
        block.MergeBlock = null;
        block.ContinueBlock = null;
        block.Hint = ControlHint.None;
        if (merge.Terminator is { } term)
        {
            foreach (var s in term.Targets)
            {
                RenamePhiPred(s, block, merge);
            }
        }

        var results = new List<KeyValuePair<BasicBlock, IrValue>>(n);
        for (int k = 0; k < n; k++)
        {
            var arm = arms[k];
            var leaf = choice.Operands[k + 1];
            var clone = new Instruction(inst.Op, inst.Type, new List<IrValue>(inst.Operands))
            {
                Span = inst.Span,
                Precise = inst.Precise,
                Callee = inst.Callee,
                Intrinsic = inst.Intrinsic,
                InlinedAt = inst.InlinedAt,
                Parent = arm,
            };
            clone.Immediates.AddRange(inst.Immediates);
            clone.Targets.AddRange(inst.Targets);
            for (int o = 0; o < clone.Operands.Count; o++)
            {
                clone.Operands[o] = Substitute(clone.Operands[o], choice, leaf, arm.Instructions, arm);
            }

            arm.Instructions.Add(clone);
            var br = new Instruction(Opcode.Branch, HlslType.Void, new List<IrValue>()) { Span = inst.Span, Parent = arm };
            br.Targets.Add(merge);
            arm.Instructions.Add(br);
            if (!inst.IsVoid)
            {
                results.Add(new KeyValuePair<BasicBlock, IrValue>(arm, clone));
            }
        }

        if (!inst.IsVoid)
        {
            var phi = new Instruction(Opcode.Phi, inst.Type, new List<IrValue>()) { Span = inst.Span, Parent = merge };
            foreach (var r in results)
            {
                phi.Operands.Add(r.Value);
                phi.Targets.Add(r.Key);
            }

            merge.Instructions.Insert(0, phi);
            map[inst] = phi;
        }

        var sw = new Instruction(Opcode.Switch, HlslType.Void, new List<IrValue> { choice.Operands[0] }) { Span = inst.Span, Parent = block };
        sw.Targets.Add(arms[n - 1]);
        for (int k = 0; k < n - 1; k++)
        {
            sw.Immediates.Add(k);
            sw.Targets.Add(arms[k]);
        }

        block.Instructions.Add(sw);
        block.Structure = StructureKind.Selection;
        block.MergeBlock = merge;

        f.Blocks.InsertRange(bi + 1, arms);
        f.Blocks.Insert(bi + 1 + n, merge);
        return -1;
    }

    private static void RenamePhiPred(BasicBlock block, BasicBlock oldPred, BasicBlock newPred)
    {
        foreach (var i in block.Instructions)
        {
            if (i.Op != Opcode.Phi)
            {
                break;
            }

            for (int k = 0; k < i.Targets.Count; k++)
            {
                if (ReferenceEquals(i.Targets[k], oldPred))
                {
                    i.Targets[k] = newPred;
                }
            }
        }
    }

    /// <summary>Drops the choices and address computations nothing uses any more; false when something still needs one.</summary>
    private static bool Sweep(IrFunction f)
    {
        var live = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        var work = new Stack<Instruction>();
        foreach (var b in f.Blocks)
        {
            foreach (var i in b.Instructions)
            {
                if (IsPure(i))
                {
                    continue;
                }

                foreach (var o in i.Operands)
                {
                    if (o is Instruction oi && IsPure(oi) && live.Add(oi))
                    {
                        work.Push(oi);
                    }
                }
            }
        }

        bool ok = true;
        while (work.Count > 0)
        {
            var i = work.Pop();
            if (FindChoice(i) is not null || IsChoice(i))
            {
                ok = false;
            }

            foreach (var o in i.Operands)
            {
                if (o is Instruction oi && IsPure(oi) && live.Add(oi))
                {
                    work.Push(oi);
                }
            }
        }

        foreach (var b in f.Blocks)
        {
            b.Instructions.RemoveAll(i => IsPure(i) && (IsChoice(i) || FindChoice(i) is not null) && !live.Contains(i));
        }

        return ok;
    }

    private static bool IsPure(Instruction i) => IsChoice(i) || (i.Op == Opcode.AccessChain && FindChoice(i) is not null);
}
