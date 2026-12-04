using System.Collections.Generic;
using OneShader.Diagnostics;
using OneShader.IR;
using OneShader.Syntax;
using OneShader.Types;

namespace OneShader.Semantics;

// Resource variables whose resource is chosen at run time: `Texture2D t = c > 0 ? A : B;`, or a variable assigned inside
// an if. Such a variable is kept as a small integer (an index into the resources it may name); every use of it becomes a
// choice (see ResourceSelects) that is turned into one branch per candidate after the function is lowered.
internal sealed partial class Lowerer
{
    /// <summary>Candidate limit: each use is repeated per candidate.</summary>
    private const int MaxResourceCandidates = 64;

    private sealed class DynRes
    {
        public required IrValue Index { get; init; }

        public List<IrValue> Candidates { get; } = [];
    }

    private readonly HashSet<VariableSymbol> _dynSet = [];
    private readonly Dictionary<VariableSymbol, DynRes> _dyn = [];
    private readonly List<(Instruction Node, DynRes Source)> _dynNodes = [];
    private readonly Dictionary<Instruction, DynRes> _dynNodeSource = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Expression, IrValue> _resOverride = new(ReferenceEqualityComparer.Instance);

    // ------------------------------------------------------------ which variables need the run-time form

    private void ScanDynamicResources(IReadOnlyList<Statement> body)
    {
        _dynSet.Clear();
        var depthOf = new Dictionary<VariableSymbol, int>();
        ScanList(body, 0, depthOf);
    }

    private void ScanList(IReadOnlyList<Statement> list, int depth, Dictionary<VariableSymbol, int> depthOf)
    {
        foreach (var s in list)
        {
            Scan(s, depth, depthOf);
        }
    }

    private void Scan(Statement? s, int depth, Dictionary<VariableSymbol, int> depthOf)
    {
        if (depth > 200)
        {
            return;
        }

        switch (s)
        {
            case BlockStatement b:
                ScanList(b.Statements, depth, depthOf);
                break;
            case DeclarationStatement { Declaration: VariableDeclaration v }:
                foreach (var d in v.Declarators)
                {
                    if (d.Symbol is VariableSymbol { Kind: VarKind.Local } sym && sym.Type is ResourceType or SamplerType)
                    {
                        depthOf[sym] = depth;
                        if (d.Initializer is not null)
                        {
                            ScanAssignment(sym, d.Initializer, depth, depthOf);
                        }
                    }
                }

                break;
            case ExpressionStatement e:
                ScanExpression(e.Expression, depth, depthOf);
                break;
            case IfStatement i:
                Scan(i.Then, depth + 1, depthOf);
                Scan(i.Else, depth + 1, depthOf);
                break;
            case ForStatement f:
                Scan(f.Initializer, depth, depthOf);
                if (f.Step is { } step)
                {
                    ScanExpression(step, depth + 1, depthOf);
                }

                Scan(f.Body, depth + 1, depthOf);
                break;
            case WhileStatement w:
                Scan(w.Body, depth + 1, depthOf);
                break;
            case DoWhileStatement dw:
                Scan(dw.Body, depth + 1, depthOf);
                break;
            case SwitchStatement sw:
                foreach (var sec in sw.Sections)
                {
                    ScanList(sec.Statements, depth + 1, depthOf);
                }

                break;
        }
    }

    private void ScanExpression(Expression e, int depth, Dictionary<VariableSymbol, int> depthOf)
    {
        if (UnwrapParen(e) is AssignmentExpression { Operator: null } a
            && UnwrapParen(a.Target) is NameExpression { Info.Symbol: VariableSymbol { Kind: VarKind.Local } sym }
            && sym.Type is ResourceType or SamplerType)
        {
            ScanAssignment(sym, a.Value, depth, depthOf);
        }
    }

    private void ScanAssignment(VariableSymbol target, Expression value, int depth, Dictionary<VariableSymbol, int> depthOf)
    {
        bool dynamic = UnwrapParen(value) is ConditionalExpression
            || (UnwrapParen(value) is NameExpression { Info.Symbol: VariableSymbol src } && _dynSet.Contains(src))
            || (depthOf.TryGetValue(target, out int declared) && depth > declared);
        if (dynamic)
        {
            _dynSet.Add(target);
        }
    }

    // ------------------------------------------------------------ declaring, assigning, using

    private void DeclareDynamicResource(VariableSymbol sym, Expression? initializer, SourceSpan span)
    {
        var slot = _b.Alloca(ScalarType.Int, sym.Name + ".choice");
        var d = new DynRes { Index = slot };
        _dyn[sym] = d;
        sym.Ir = null;
        if (initializer is not null)
        {
            AssignDynamicResource(sym, d, initializer, span);
        }
        else
        {
            _b.Store(slot, Constant.Int(0));
        }
    }

    private void AssignDynamicResource(VariableSymbol sym, DynRes d, Expression value, SourceSpan span)
    {
        var ptr = ResourcePointer(value);
        if (ptr is null)
        {
            _diag.Error(SemanticCodes.BadResource, "The resource variable '" + sym.Name + "' is given something that is not a named resource, so the compiler cannot tell which resource it stands for. Assign a global resource, a resource parameter, an element of a resource array or a condition that picks between them.", span);
            return;
        }

        var index = IndexOfChoice(sym, d, ptr, span);
        if (index is not null)
        {
            _b.Store(d.Index, index);
        }
    }

    /// <summary>The integer that says which of <paramref name="d"/>'s candidates <paramref name="ptr"/> stands for.</summary>
    private IrValue? IndexOfChoice(VariableSymbol sym, DynRes d, IrValue ptr, SourceSpan span)
    {
        if (!ResourceSelects.IsChoice(ptr))
        {
            int at = -1;
            for (int k = 0; k < d.Candidates.Count; k++)
            {
                if (SameResource(d.Candidates[k], ptr))
                {
                    at = k;
                    break;
                }
            }

            if (at < 0)
            {
                if (!IsFixedResource(ptr) || d.Candidates.Count >= MaxResourceCandidates)
                {
                    _diag.Error(SemanticCodes.BadResource, "The resource variable '" + sym.Name + "' is chosen at run time between resources, and one of them (" + ResName(ptr) + ") is not fixed: an element of a resource array picked by a run-time index cannot be one of the choices. Index the array where you use the resource, or choose between at most " + MaxResourceCandidates.ToString(System.Globalization.CultureInfo.InvariantCulture) + " fixed resources.", span);
                    return null;
                }

                at = d.Candidates.Count;
                d.Candidates.Add(ptr);
            }

            return Constant.Int(at);
        }

        var choice = (Instruction)ptr;
        var leaves = LeavesOf(choice);
        IrValue? result = null;
        for (int k = leaves.Count - 1; k >= 0; k--)
        {
            var one = IndexOfChoice(sym, d, leaves[k], span);
            if (one is null)
            {
                return null;
            }

            result = result is null ? one : _b.Select(_b.Compare(Opcode.Eq, choice.Operands[0], Constant.Int(k)), one, result);
        }

        return result;
    }

    /// <summary>A resource whose identity does not depend on where it is read: a global, or an entry-block value such as a parameter's resource.</summary>
    private bool IsFixedResource(IrValue ptr) => ptr switch
    {
        GlobalVariable or Argument => true,
        Instruction { Op: Opcode.AccessChain } chain => ReferenceEquals(chain.Parent, _f.Entry) || (chain.Operands.Count > 0 && chain.Operands[0] is GlobalVariable && AllConstant(chain)),
        Instruction i => ReferenceEquals(i.Parent, _f.Entry),
        _ => false,
    };

    private static bool AllConstant(Instruction chain)
    {
        for (int k = 1; k < chain.Operands.Count; k++)
        {
            if (chain.Operands[k] is not Constant)
            {
                return false;
            }
        }

        return true;
    }

    private List<IrValue> LeavesOf(Instruction choice)
    {
        if (_dynNodeSource.TryGetValue(choice, out var src))
        {
            return [.. src.Candidates];
        }

        var list = new List<IrValue>(choice.Operands.Count - 1);
        for (int k = 1; k < choice.Operands.Count; k++)
        {
            list.Add(choice.Operands[k]);
        }

        return list;
    }

    /// <summary>The resource a run-time variable names at this point: a choice that is completed when the function is done.</summary>
    private IrValue? DynamicPointer(DynRes d)
    {
        if (d.Candidates.Count == 0)
        {
            return null;
        }

        var node = _b.Emit(Opcode.Select, d.Candidates[0].Type, _b.Load(d.Index));
        _dynNodes.Add((node, d));
        _dynNodeSource[node] = d;
        return node;
    }

    /// <summary>`cond ? a : b` used as a resource.</summary>
    private IrValue? ResourceConditional(ConditionalExpression c)
    {
        var cond = Condition(c.Condition);
        var a = ResourcePointer(c.WhenTrue);
        var b = ResourcePointer(c.WhenFalse);
        if (a is null || b is null)
        {
            return null;
        }

        var index = _b.Select(cond, Constant.Int(0), Constant.Int(1));
        return _b.Emit(Opcode.Select, a.Type, index, a, b);
    }

    /// <summary>Gives the choices of this function their candidates, now that every assignment has been seen.</summary>
    private void FinishDynamicResources()
    {
        foreach (var (node, src) in _dynNodes)
        {
            node.Operands.AddRange(src.Candidates);
        }

        _dynNodes.Clear();
        _dynNodeSource.Clear();
        _dyn.Clear();
        _dynSet.Clear();
    }

    /// <summary>The first plain resource a pointer can stand for (its layout is the same for every candidate).</summary>
    private IrValue FirstResource(IrValue ptr)
    {
        for (int guard = 0; guard < 64 && ResourceSelects.IsChoice(ptr); guard++)
        {
            var leaves = LeavesOf((Instruction)ptr);
            if (leaves.Count == 0)
            {
                break;
            }

            ptr = leaves[0];
        }

        return ptr;
    }

    /// <summary>
    /// A call whose resource arguments may be chosen at run time: the call is repeated once per candidate under a switch.
    /// Every resource argument is evaluated once and remembered, so the call sees the same pointers on every look.
    /// </summary>
    private IrValue CallUser(SourceSpan span, FunctionSymbol sym, Expression? thisArg, IReadOnlyList<Expression> callArgs)
    {
        var target = sym.Definition ?? sym;
        if (!target.HasResourceParams)
        {
            return CallUserCore(span, sym, thisArg, callArgs);
        }

        var all = new List<Expression>(callArgs.Count + 1);
        if (sym.HasThis && thisArg is not null)
        {
            all.Add(thisArg);
        }

        all.AddRange(callArgs);
        var added = new List<Expression>();
        try
        {
            Expression? pickedArg = null;
            Instruction? picked = null;
            for (int i = 0; i < target.Params.Count && i < all.Count; i++)
            {
                if (target.Params[i].Type is not (ResourceType or SamplerType or ArrayType { Element: ResourceType or SamplerType }))
                {
                    continue;
                }

                if (!_resOverride.TryGetValue(all[i], out var p))
                {
                    p = ResourcePointer(all[i])!;
                    if (p is null)
                    {
                        continue;
                    }

                    _resOverride[all[i]] = p;
                    added.Add(all[i]);
                }

                if (picked is null && ResourceSelects.IsChoice(p))
                {
                    picked = (Instruction)p;
                    pickedArg = all[i];
                }
            }

            if (picked is not null && pickedArg is not null)
            {
                return ExpandCall(span, sym, thisArg, callArgs, pickedArg, picked);
            }

            return CallUserCore(span, sym, thisArg, callArgs);
        }
        finally
        {
            foreach (var a in added)
            {
                _resOverride.Remove(a);
            }
        }
    }

    private IrValue ExpandCall(SourceSpan span, FunctionSymbol sym, Expression? thisArg, IReadOnlyList<Expression> callArgs, Expression arg, Instruction choice)
    {
        var leaves = LeavesOf(choice);
        if (leaves.Count == 0)
        {
            return Constant.Zero(sym.ReturnType.IsVoid ? ScalarType.Int : sym.ReturnType);
        }

        var resultType = sym.ReturnType;
        var slot = resultType.IsVoid ? null : _b.Alloca(resultType, "call.result");
        var hdr = _b.Block!;
        var arms = new List<BasicBlock>(leaves.Count);
        for (int k = 0; k < leaves.Count; k++)
        {
            arms.Add(_f.AddBlock("choice.arm"));
        }

        var merge = _f.AddBlock("choice.end");

        var cases = new List<KeyValuePair<int, BasicBlock>>();
        for (int k = 0; k < leaves.Count - 1; k++)
        {
            cases.Add(new KeyValuePair<int, BasicBlock>(k, arms[k]));
        }

        _b.Switch(choice.Operands[0], arms[^1], cases);
        foreach (var a in arms)
        {
            _reached.Add(a);
        }

        IrBuilder.MarkSelection(hdr, merge, ControlHint.None);
        for (int k = 0; k < leaves.Count; k++)
        {
            _b.Block = arms[k];
            _terminated = false;
            _resOverride[arg] = leaves[k];
            var r = CallUser(span, sym, thisArg, callArgs);
            if (slot is not null)
            {
                _b.Store(slot, r);
            }

            Br(merge);
        }

        _resOverride[arg] = choice;
        _b.Block = merge;
        _terminated = false;
        return slot is null ? Constant.Zero(ScalarType.Int) : _b.Load(slot);
    }
}
