using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using OneShader.IR;
using OneShader.Types;

namespace OneShader.Glsl;

internal sealed partial class GlslLowerer
{
    /// <summary>One copy of a function: the same source for each set of samplers it is called with.</summary>
    private sealed record Copy(IrFunction Function, GlslFunction Source, SamplerRef?[] Samplers);

    private sealed class Loop(BasicBlock merge, BasicBlock? next, IrValue? continueFlag, Loop? outer)
    {
        /// <summary>Where <c>break</c> goes.</summary>
        public BasicBlock Merge { get; } = merge;

        /// <summary>Where <c>continue</c> goes; null for a switch, which raises <see cref="ContinueFlag"/> and leaves.</summary>
        public BasicBlock? Next { get; } = next;

        public IrValue? ContinueFlag { get; } = continueFlag;

        public Loop? Outer { get; } = outer;

        public bool Broken { get; set; }

        public bool Continued { get; set; }
    }

    private readonly Dictionary<string, Copy> _copies = new(StringComparer.Ordinal);
    private readonly Queue<Copy> _pending = new();
    private readonly Dictionary<GlslFunction, int> _functionNumbers = [];
    private Dictionary<GlslVariable, IrValue> _locals = [];
    private Dictionary<GlslVariable, SamplerRef> _samplerParameters = [];
    private Loop? _loop;

    private bool Ended => _b.Block!.Terminator is not null;

    private IrFunction Specialize(GlslFunction source, SamplerRef?[] samplers)
    {
        if (!_functionNumbers.TryGetValue(source, out int number))
        {
            number = _functionNumbers.Count;
            _functionNumbers.Add(source, number);
        }

        var key = new System.Text.StringBuilder().Append(number);
        foreach (var sampler in samplers)
        {
            sampler?.AppendKey(key);
        }

        if (_copies.TryGetValue(key.ToString(), out var made))
        {
            return made.Function;
        }

        if (_copies.Count >= MaxSpecializations)
        {
            throw new GlslUnsupportedException("Functions are called with too many different samplers.");
        }

        string name = source == _unit.Main ? "main_body" : source.Name + "_" + _copies.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var function = new IrFunction(name, source.ReturnType.Kind == GlslTypeKind.Void ? HlslType.Void : _types.OfVariable(source.ReturnType));
        for (int i = 0; i < source.Parameters.Count; i++)
        {
            var parameter = source.Parameters[i];
            if (parameter.Type.IsSampler)
            {
                if (samplers[i] is { Index: not null })
                {
                    function.AddParameter(ScalarType.UInt, parameter.Name);
                }

                continue;
            }

            var type = _types.OfVariable(parameter.Type);
            function.AddParameter(parameter.Storage == GlslStorage.ParameterIn ? type : new PointerType(AddressSpace.Function, type), parameter.Name);
        }

        var copy = new Copy(function, source, samplers);
        _copies.Add(key.ToString(), copy);
        _pending.Enqueue(copy);
        _module.Functions.Add(function);
        return function;
    }

    private void LowerPending()
    {
        while (_pending.Count > 0)
        {
            var (function, source, samplers) = _pending.Dequeue();
            Begin(function);
            _locals = [];
            _samplerParameters = [];
            _loop = null;
            int at = 0;
            for (int i = 0; i < source.Parameters.Count; i++)
            {
                var parameter = source.Parameters[i];
                if (parameter.Type.IsSampler)
                {
                    var given = samplers[i]!;
                    _samplerParameters[parameter] = given.Index is null ? given : given with { Index = function.Parameters[at++] };
                    continue;
                }

                IrValue argument = function.Parameters[at++];
                if (parameter.Storage == GlslStorage.ParameterIn)
                {
                    var local = _b.Alloca(_types.OfVariable(parameter.Type), parameter.Name);
                    _b.Store(local, argument);
                    argument = local;
                }

                _locals[parameter] = argument;
            }

            Statement(source.Body!);
            if (!Ended)
            {
                _b.Return(function.ReturnType.IsVoid ? null : Constant.Zero(function.ReturnType));
            }
        }
    }

    private BasicBlock NewBlock(string name) => _function.AddBlock(name);

    private void Branch(BasicBlock target)
    {
        if (!Ended)
        {
            _b.Branch(target);
        }
    }

    private void Statement(GlslStmt statement)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (Ended)
        {
            return;
        }

        switch (statement)
        {
            case GlslBlockStmt block:
                foreach (var inner in block.Statements)
                {
                    Statement(inner);
                }

                break;
            case GlslDeclarationStmt declaration:
            {
                var variable = declaration.Variable;
                if (variable.Storage == GlslStorage.Const)
                {
                    break;
                }

                var local = Local(variable);
                _b.Store(local, declaration.Initializer is { } initializer ? Value(initializer) : Constant.Zero(Pointee(local)));
                break;
            }

            case GlslExpressionStmt expression:
                Effect(expression.Expression);
                break;
            case GlslIfStmt branch:
                If(Value(branch.Condition), () => Statement(branch.Then), branch.Else is null ? null : () => Statement(branch.Else));
                break;
            case GlslForStmt loop:
                if (loop.Initializer is not null)
                {
                    Statement(loop.Initializer);
                }

                LowerLoop(loop.Condition, loop.Body, loop.Step, false, loop.StepCalls);
                break;
            case GlslDoStmt loop:
                LowerLoop(loop.Condition, loop.Body, null, true, loop.ConditionCalls);
                break;
            case GlslSwitchStmt choice:
                Switch(choice);
                break;
            case GlslBreakStmt:
                _loop!.Broken = true;
                _b.Branch(_loop.Merge);
                break;
            case GlslContinueStmt:
                Continue();
                break;
            case GlslDiscardStmt:
                _b.Kill();
                break;
            case GlslReturnStmt result:
                _b.Return(result.Value is null ? null : Value(result.Value));
                break;
            default:
                throw new GlslUnsupportedException("A statement is not supported.");
        }
    }

    private IrValue Local(GlslVariable variable)
    {
        if (!_locals.TryGetValue(variable, out var local))
        {
            Count(variable.Type);
            local = _b.Alloca(_types.OfVariable(variable.Type), variable.Name);
            _locals.Add(variable, local);
        }

        return local;
    }

    private void Continue()
    {
        var loop = _loop!;
        loop.Continued = true;
        if (loop.Next is not null)
        {
            _b.Branch(loop.Next);
        }
        else
        {
            _b.Store(loop.ContinueFlag!, Constant.Bool(true));
            _b.Branch(loop.Merge);
        }
    }

    private void If(IrValue condition, Action then, Action? otherwise)
    {
        var header = _b.Block!;
        var yes = NewBlock("if.then");
        var no = otherwise is null ? null : NewBlock("if.else");
        var merge = NewBlock("if.end");
        _b.CondBranch(condition, yes, no ?? merge);
        IrBuilder.MarkSelection(header, merge);

        _b.Block = yes;
        then();
        bool reached = !Ended;
        Branch(merge);

        if (no is not null)
        {
            _b.Block = no;
            otherwise!();
            reached |= !Ended;
            Branch(merge);
        }

        _b.Block = merge;
        if (!reached && no is not null)
        {
            _b.Unreachable();
        }
    }

    // SPIR-V wants a loop's continue construct, where the step and the condition of a do loop go, to always reach the back
    // edge. A function can discard or never return, so when they call one they run at the start of the next round instead.
    private void LowerLoop(GlslExpr? condition, GlslStmt body, GlslExpr? step, bool testAfter, bool calls)
    {
        IrValue? again = null;
        GlslExpr? repeatCondition = null;
        GlslExpr? repeatStep = null;
        if (calls)
        {
            again = _b.Alloca(ScalarType.Bool, "loop.again");
            _b.Store(again, Constant.Bool(false));
            if (testAfter)
            {
                (repeatCondition, condition, testAfter) = (condition, null, false);
            }
            else
            {
                (repeatStep, step) = (step, null);
            }
        }

        var header = NewBlock("loop.header");
        var test = NewBlock("loop.test");
        var inside = testAfter ? test : NewBlock("loop.body");
        var next = NewBlock("loop.continue");
        var merge = NewBlock("loop.end");
        _b.Branch(header);
        _b.Block = header;
        _b.Branch(test);
        IrBuilder.MarkLoop(header, merge, next);

        var loop = new Loop(merge, next, null, _loop);
        _loop = loop;
        bool leaves = false;
        _b.Block = test;
        if (again is not null)
        {
            If(_b.Load(again), () =>
            {
                if (repeatStep is not null)
                {
                    Effect(repeatStep);
                }

                if (repeatCondition is not null)
                {
                    leaves = true;
                    If(Value(repeatCondition), () => { }, () => _b.Branch(merge));
                }
            }, null);
            _b.Store(again, Constant.Bool(true));
        }

        if (!testAfter)
        {
            if (condition is null)
            {
                _b.Branch(inside);
            }
            else
            {
                leaves = true;
                _b.CondBranch(Value(condition), inside, merge);
            }

            _b.Block = inside;
        }

        Statement(body);
        Branch(next);

        _b.Block = next;
        if (testAfter)
        {
            // The back edge itself tests the condition.
            leaves = true;
            _b.CondBranch(Value(condition!), header, merge);
        }
        else
        {
            if (step is not null)
            {
                Effect(step);
            }

            _b.Branch(header);
        }

        _loop = loop.Outer;
        _b.Block = merge;
        if (!leaves && !loop.Broken)
        {
            _b.Unreachable();
        }
    }

    /// <summary>
    /// A switch is a loop that runs once, holding one <c>if</c> per section and a flag for falling through, so that a section
    /// may run into the next one (which a SPIR-V switch allows only in some orders).
    /// </summary>
    private void Switch(GlslSwitchStmt choice)
    {
        var selector = Value(choice.Selector);
        var fell = _b.Alloca(ScalarType.Bool, "fall");
        var again = _b.Alloca(ScalarType.Bool, "continue");
        _b.Store(fell, Constant.Bool(false));
        _b.Store(again, Constant.Bool(false));

        // A later section may name a local that an earlier one declares, and reach it without passing the declaration.
        foreach (var section in choice.Sections)
        {
            foreach (var inner in section.Statements)
            {
                if (inner is GlslDeclarationStmt { Variable.Storage: not GlslStorage.Const } declaration)
                {
                    var local = Local(declaration.Variable);
                    _b.Store(local, Constant.Zero(Pointee(local)));
                }
            }
        }

        IrValue Matches(IReadOnlyList<uint> values, IrValue start)
        {
            var result = start;
            foreach (uint value in values)
            {
                var equal = _b.Compare(Opcode.Eq, selector, Constant.FromBits((ScalarType)selector.Type, value));
                result = result is Constant ? equal : _b.Binary(Opcode.LogicalOr, result, equal);
            }

            return result;
        }

        IrValue anyCase = Constant.Bool(false);
        foreach (var section in choice.Sections)
        {
            anyCase = Matches(section.Values, anyCase);
        }

        var header = NewBlock("switch.header");
        var body = NewBlock("switch.body");
        var next = NewBlock("switch.continue");
        var merge = NewBlock("switch.end");
        _b.Branch(header);
        _b.Block = header;
        _b.Branch(body);
        IrBuilder.MarkLoop(header, merge, next);
        _b.Block = next;
        _b.Branch(header);

        var loop = new Loop(merge, null, again, _loop);
        _loop = loop;
        _b.Block = body;
        foreach (var section in choice.Sections)
        {
            IrValue matched = Matches(section.Values, Constant.Bool(false));
            if (section.IsDefault)
            {
                IrValue none = anyCase is Constant ? Constant.Bool(true) : _b.Unary(Opcode.LogicalNot, anyCase);
                matched = matched is Constant ? none : _b.Binary(Opcode.LogicalOr, none, matched);
            }

            var taken = _b.Binary(Opcode.LogicalOr, _b.Load(fell), matched);
            If(taken, () =>
            {
                _b.Store(fell, Constant.Bool(true));
                foreach (var inner in section.Statements)
                {
                    Statement(inner);
                }
            }, null);
        }

        Branch(merge);
        _loop = loop.Outer;
        _b.Block = merge;
        if (loop.Continued)
        {
            If(_b.Load(again), Continue, null);
        }
    }
}
