using System;
using System.Collections.Generic;
using System.Globalization;

namespace OneShader.Glsl;

internal sealed partial class GlslAnalyzer
{
    /// <summary>The tallest expression tree handed on, so that walking one by recursion is safe.</summary>
    private const int MaxExpressionDepth = 1000;

    private static GlslConstantExpr ErrorExpr(int line) => new(GlslType.Error, [], line);

    private T Node<T>(T node, GlslExpr? a, GlslExpr? b = null, GlslExpr? c = null)
        where T : GlslExpr
    {
        int depth = Math.Max(a?.Depth ?? 0, Math.Max(b?.Depth ?? 0, c?.Depth ?? 0));
        return Sized(node, depth);
    }

    private T Node<T>(T node, IReadOnlyList<GlslExpr> children)
        where T : GlslExpr
    {
        int depth = 0;
        foreach (GlslExpr child in children)
        {
            depth = Math.Max(depth, child.Depth);
        }

        return Sized(node, depth);
    }

    private T Sized<T>(T node, int childDepth)
        where T : GlslExpr
    {
        node.Depth = childDepth + 1;
        if (node.Depth > MaxExpressionDepth)
        {
            throw _log.Fatal(node.Line, "", "expression is too complex");
        }

        return node;
    }

    private GlslExpr Expression()
    {
        GlslExpr expression = Assignment();
        while (At(","))
        {
            int line = Line;
            Next();
            GlslExpr right = Assignment();
            expression = Comma(expression, right, line);
        }

        return expression;
    }

    private GlslExpr Comma(GlslExpr left, GlslExpr right, int line)
    {
        if (left.Type.IsError || right.Type.IsError)
        {
            return ErrorExpr(line);
        }

        if (_version == 300)
        {
            if (left.Type.Kind == GlslTypeKind.Void || right.Type.Kind == GlslTypeKind.Void ||
                left.Type.ContainsArray || right.Type.ContainsArray)
            {
                Error(line, ",", "the sequence operator does not take void or arrays");
                return ErrorExpr(line);
            }
        }
        else if (left is GlslConstantExpr && right is GlslConstantExpr)
        {
            // Constant in 1.00, where 3.00 says it is not.
            return right;
        }

        return Node(new GlslCommaExpr(left, right, line), left, right);
    }

    private static bool TryAssignmentOperator(string text, out GlslBinaryOp? op)
    {
        op = text switch
        {
            "+=" => GlslBinaryOp.Add,
            "-=" => GlslBinaryOp.Subtract,
            "*=" => GlslBinaryOp.Multiply,
            "/=" => GlslBinaryOp.Divide,
            "%=" => GlslBinaryOp.Remainder,
            "<<=" => GlslBinaryOp.ShiftLeft,
            ">>=" => GlslBinaryOp.ShiftRight,
            "&=" => GlslBinaryOp.BitAnd,
            "|=" => GlslBinaryOp.BitOr,
            "^=" => GlslBinaryOp.BitXor,
            _ => null,
        };
        return op is not null || text == "=";
    }

    private GlslExpr Assignment()
    {
        Enter();
        GlslExpr left = Conditional();
        if (Current.Kind == GlslTokenKind.Punctuator && TryAssignmentOperator(Current.Text, out GlslBinaryOp? op))
        {
            string text = Current.Text;
            int line = Line;
            Next();
            GlslExpr value = Assignment();
            left = Assign(op, left, value, text, line);
        }

        Leave();
        return left;
    }

    private GlslExpr Assign(GlslBinaryOp? op, GlslExpr target, GlslExpr value, string text, int line)
    {
        if (target.Type.IsError || value.Type.IsError || !CheckWritable(target, text, line))
        {
            return ErrorExpr(line);
        }

        GlslType? result = op is null ? value.Type : BinaryType(op.Value, target.Type, value.Type);
        bool arrays = _version == 100 && target.Type.ContainsArray;
        if (result is null || !result.Equals(target.Type) || arrays)
        {
            Error(line, text, "cannot apply to '" + target.Type + "' and '" + value.Type + "'");
            return ErrorExpr(line);
        }

        return Node(new GlslAssignExpr(op, target, value, line), target, value);
    }

    /// <summary>Checks that an expression is an l-value and records the write.</summary>
    private bool CheckWritable(GlslExpr target, string token, int line)
    {
        GlslExpr e = target;
        while (true)
        {
            switch (e)
            {
                case GlslSwizzleExpr swizzle:
                    int mask = 0;
                    foreach (int component in swizzle.Components)
                    {
                        if ((mask & (1 << component)) != 0)
                        {
                            Error(line, token, "cannot write a swizzle that repeats a component");
                            return false;
                        }

                        mask |= 1 << component;
                    }

                    e = swizzle.Target;
                    continue;
                case GlslIndexExpr index:
                    e = index.Target;
                    continue;
                case GlslFieldExpr field:
                    e = field.Target;
                    continue;
                case GlslVariableExpr { Variable: { } variable }:
                    {
                        bool writable = variable.Storage switch
                        {
                            GlslStorage.Local or GlslStorage.Global or GlslStorage.ParameterOut or
                                GlslStorage.ParameterInOut or GlslStorage.FragmentOutput => true,
                            GlslStorage.ParameterIn => !variable.IsReadOnly,
                            GlslStorage.Varying => IsVertex,
                            GlslStorage.BuiltIn => variable.BuiltIn is GlslBuiltInVariable.Position or
                                GlslBuiltInVariable.PointSize or GlslBuiltInVariable.FragColor or
                                GlslBuiltInVariable.FragData or GlslBuiltInVariable.FragDepth,
                            _ => false,
                        };
                        if (!writable || variable.Type.ContainsSampler)
                        {
                            Error(line, variable.Name, "cannot be written");
                            return false;
                        }

                        if (Restricted && _loopIndices.Contains(variable))
                        {
                            Error(line, variable.Name, "a loop index cannot be changed inside its loop");
                            return false;
                        }

                        variable.IsWritten = true;
                        return true;
                    }

                default:
                    Error(line, token, "needs something that can be written (an l-value)");
                    return false;
            }
        }
    }

    private GlslExpr Conditional()
    {
        GlslExpr condition = Binary(0);
        if (!At("?"))
        {
            return condition;
        }

        int line = Line;
        Next();
        Enter();
        GlslExpr whenTrue = Expression();
        Expect(":");
        GlslExpr whenFalse = Assignment();
        Leave();
        if (condition.Type.IsError || whenTrue.Type.IsError || whenFalse.Type.IsError)
        {
            return ErrorExpr(line);
        }

        if (!condition.Type.Equals(GlslType.Bool))
        {
            Error(line, "?:", "the condition must be a bool");
            return ErrorExpr(line);
        }

        GlslType type = whenTrue.Type;
        if (!type.Equals(whenFalse.Type) || type.ContainsArray || type.ContainsSampler || type.Kind == GlslTypeKind.Void)
        {
            Error(line, "?:", "cannot choose between '" + whenTrue.Type + "' and '" + whenFalse.Type + "'");
            return ErrorExpr(line);
        }

        if (condition is GlslConstantExpr c && whenTrue is GlslConstantExpr a && whenFalse is GlslConstantExpr b)
        {
            return c.Bits[0] != 0 ? a : b;
        }

        return Node(new GlslConditionalExpr(condition, whenTrue, whenFalse, line), condition, whenTrue, whenFalse);
    }

    private static (GlslBinaryOp Op, int Precedence) BinaryOperator(string text) => text switch
    {
        "||" => (GlslBinaryOp.LogicalOr, 1),
        "^^" => (GlslBinaryOp.LogicalXor, 2),
        "&&" => (GlslBinaryOp.LogicalAnd, 3),
        "|" => (GlslBinaryOp.BitOr, 4),
        "^" => (GlslBinaryOp.BitXor, 5),
        "&" => (GlslBinaryOp.BitAnd, 6),
        "==" => (GlslBinaryOp.Equal, 7),
        "!=" => (GlslBinaryOp.NotEqual, 7),
        "<" => (GlslBinaryOp.Less, 8),
        ">" => (GlslBinaryOp.Greater, 8),
        "<=" => (GlslBinaryOp.LessEqual, 8),
        ">=" => (GlslBinaryOp.GreaterEqual, 8),
        "<<" => (GlslBinaryOp.ShiftLeft, 9),
        ">>" => (GlslBinaryOp.ShiftRight, 9),
        "+" => (GlslBinaryOp.Add, 10),
        "-" => (GlslBinaryOp.Subtract, 10),
        "*" => (GlslBinaryOp.Multiply, 11),
        "/" => (GlslBinaryOp.Divide, 11),
        "%" => (GlslBinaryOp.Remainder, 11),
        _ => (default, 0),
    };

    private GlslExpr Binary(int minimum)
    {
        GlslExpr left = Unary();
        while (Current.Kind == GlslTokenKind.Punctuator)
        {
            (GlslBinaryOp op, int precedence) = BinaryOperator(Current.Text);
            if (precedence == 0 || precedence <= minimum)
            {
                break;
            }

            string text = Current.Text;
            int line = Line;
            Next();
            GlslExpr right = Binary(precedence);
            left = MakeBinary(op, left, right, text, line);
        }

        return left;
    }

    private GlslExpr MakeBinary(GlslBinaryOp op, GlslExpr left, GlslExpr right, string text, int line)
    {
        if (left.Type.IsError || right.Type.IsError)
        {
            return ErrorExpr(line);
        }

        GlslType? type = BinaryType(op, left.Type, right.Type);
        if (type is null)
        {
            Error(line, text, "cannot apply to '" + left.Type + "' and '" + right.Type + "'");
            return ErrorExpr(line);
        }

        if (left is GlslConstantExpr a && right is GlslConstantExpr b && GlslFolder.Binary(op, a, b, type) is { } bits)
        {
            return new GlslConstantExpr(type, bits, line);
        }

        return Node(new GlslBinaryExpr(type, op, left, right, line), left, right);
    }

    /// <summary>The type of a binary operation, or null when the operand types do not fit it.</summary>
    private GlslType? BinaryType(GlslBinaryOp op, GlslType a, GlslType b)
    {
        bool integers = _version == 300 && a.IsNumeric && b.IsNumeric && !a.IsMatrix && !b.IsMatrix &&
            a.Basic is GlslBasicType.Int or GlslBasicType.UInt && b.Basic is GlslBasicType.Int or GlslBasicType.UInt;
        switch (op)
        {
            case GlslBinaryOp.LogicalAnd or GlslBinaryOp.LogicalOr or GlslBinaryOp.LogicalXor:
                return a.Equals(GlslType.Bool) && b.Equals(GlslType.Bool) ? GlslType.Bool : null;
            case GlslBinaryOp.Equal or GlslBinaryOp.NotEqual:
                return a.Equals(b) && !a.ContainsSampler && a.Kind != GlslTypeKind.Void &&
                    !(_version == 100 && a.ContainsArray)
                    ? GlslType.Bool
                    : null;
            case GlslBinaryOp.Less or GlslBinaryOp.Greater or GlslBinaryOp.LessEqual or GlslBinaryOp.GreaterEqual:
                return a.Equals(b) && a.IsScalar && a.IsNumeric ? GlslType.Bool : null;
            case GlslBinaryOp.ShiftLeft or GlslBinaryOp.ShiftRight:
                return integers && (b.IsScalar || b.Rows == a.Rows) ? a : null;
            case GlslBinaryOp.Remainder or GlslBinaryOp.BitAnd or GlslBinaryOp.BitOr or GlslBinaryOp.BitXor:
                if (!integers || a.Basic != b.Basic)
                {
                    return null;
                }

                return a.IsScalar ? b : b.IsScalar || b.Rows == a.Rows ? a : null;
        }

        if (!a.IsNumeric || !b.IsNumeric || a.Basic != b.Basic)
        {
            return null;
        }

        if (a.IsScalar)
        {
            return b;
        }

        if (b.IsScalar)
        {
            return a;
        }

        if (op == GlslBinaryOp.Multiply && (a.IsMatrix || b.IsMatrix))
        {
            if (a.IsMatrix && b.IsMatrix)
            {
                return a.Columns == b.Rows ? GlslType.Matrix(b.Columns, a.Rows) : null;
            }

            return a.IsMatrix
                ? b.Rows == a.Columns ? GlslType.Vector(GlslBasicType.Float, a.Rows) : null
                : a.Rows == b.Rows ? GlslType.Vector(GlslBasicType.Float, b.Columns) : null;
        }

        return a.Equals(b) ? a : null;
    }

    private GlslExpr Unary()
    {
        if (Current.Kind == GlslTokenKind.Punctuator)
        {
            string text = Current.Text;
            if (text is "++" or "--" or "+" or "-" or "!" or "~")
            {
                int line = Line;
                Next();
                Enter();
                GlslExpr operand = Unary();
                Leave();
                return MakeUnary(text, operand, line, postfix: false);
            }
        }

        return Postfix();
    }

    private GlslExpr MakeUnary(string text, GlslExpr operand, int line, bool postfix)
    {
        GlslType type = operand.Type;
        if (type.IsError)
        {
            return operand;
        }

        bool valid = text switch
        {
            "!" => type.Equals(GlslType.Bool),
            "~" => _version == 300 && type.Basic is GlslBasicType.Int or GlslBasicType.UInt && (type.IsScalar || type.IsVector),
            _ => type.IsNumeric,
        };
        if (!valid)
        {
            Error(line, text, "cannot apply to '" + type + "'");
            return ErrorExpr(line);
        }

        GlslUnaryOp op;
        switch (text)
        {
            case "+":
                if (operand is GlslConstantExpr)
                {
                    return operand;
                }

                // Not an l-value: +x = 1.0 must not be accepted.
                return MakeUnary("-", MakeUnary("-", operand, line, false), line, false);
            case "-":
                op = GlslUnaryOp.Negate;
                break;
            case "!":
                op = GlslUnaryOp.Not;
                break;
            case "~":
                op = GlslUnaryOp.BitNot;
                break;
            default:
                if (!CheckWritable(operand, text, line))
                {
                    return ErrorExpr(line);
                }

                op = text == "++"
                    ? postfix ? GlslUnaryOp.PostIncrement : GlslUnaryOp.PreIncrement
                    : postfix ? GlslUnaryOp.PostDecrement : GlslUnaryOp.PreDecrement;
                break;
        }

        if (operand is GlslConstantExpr constant && GlslFolder.Unary(op, constant) is { } bits)
        {
            return new GlslConstantExpr(type, bits, line);
        }

        return Node(new GlslUnaryExpr(op, operand, line), operand);
    }

    private GlslExpr Postfix()
    {
        GlslExpr expression = Primary();
        while (true)
        {
            int line = Line;
            if (Accept("["))
            {
                GlslExpr index = Expression();
                Expect("]");
                expression = Index(expression, index, line);
            }
            else if (Accept("."))
            {
                if (Current.Kind != GlslTokenKind.Identifier)
                {
                    throw SyntaxError("expected a field name");
                }

                string name = Next().Text;
                expression = name == "length" && At("(") ? Length(expression, line) : Member(expression, name, line);
            }
            else if (At("++") || At("--"))
            {
                expression = MakeUnary(Next().Text, expression, line, postfix: true);
            }
            else
            {
                return expression;
            }
        }
    }

    private GlslExpr Length(GlslExpr target, int line)
    {
        Expect("(");
        Expect(")");
        if (target.Type.IsError)
        {
            return ErrorExpr(line);
        }

        if (_version != 300 || !target.Type.IsArray)
        {
            Error(line, "length", "only an array of GLSL ES 3.00 has a length method");
            return ErrorExpr(line);
        }

        var length = new GlslConstantExpr(GlslType.Int, [(uint)target.Type.Length], line);

        // The array expression is still evaluated when doing so changes something.
        return HasSideEffects(target) ? Node(new GlslCommaExpr(target, length, line), target) : length;
    }

    private static bool HasSideEffects(GlslExpr e) => e switch
    {
        GlslAssignExpr or GlslCallExpr => true,
        GlslUnaryExpr u => u.Op >= GlslUnaryOp.PreIncrement || HasSideEffects(u.Operand),
        GlslBinaryExpr b => HasSideEffects(b.Left) || HasSideEffects(b.Right),
        GlslCommaExpr c => HasSideEffects(c.Left) || HasSideEffects(c.Right),
        GlslConditionalExpr c => HasSideEffects(c.Condition) || HasSideEffects(c.WhenTrue) || HasSideEffects(c.WhenFalse),
        GlslIndexExpr i => HasSideEffects(i.Target) || HasSideEffects(i.Index),
        GlslFieldExpr f => HasSideEffects(f.Target),
        GlslSwizzleExpr s => HasSideEffects(s.Target),
        GlslConstructorExpr c => AnySideEffects(c.Arguments),
        GlslBuiltInCallExpr c => c.Function == GlslBuiltInFunction.Modf || AnySideEffects(c.Arguments),
        _ => false,
    };

    private static bool AnySideEffects(IReadOnlyList<GlslExpr> list)
    {
        foreach (GlslExpr e in list)
        {
            if (HasSideEffects(e))
            {
                return true;
            }
        }

        return false;
    }

    private GlslExpr Member(GlslExpr target, string name, int line)
    {
        GlslType type = target.Type;
        if (type.IsError)
        {
            return target;
        }

        if (type.IsStruct)
        {
            IReadOnlyList<GlslField> fields = type.Struct!.Fields;
            for (int i = 0; i < fields.Count; i++)
            {
                if (fields[i].Name == name)
                {
                    return target is GlslConstantExpr constant
                        ? new GlslConstantExpr(fields[i].Type, GlslFolder.Field(constant, i), line)
                        : Node(new GlslFieldExpr(target, i, line), target);
                }
            }

            Error(line, name, "no such field in struct");
            return ErrorExpr(line);
        }

        if (!type.IsVector || name.Length > 4)
        {
            Error(line, name, "'" + type + "' has no such field");
            return ErrorExpr(line);
        }

        int set = -1;
        int[] components = new int[name.Length];
        for (int i = 0; i < name.Length; i++)
        {
            int at = "xyzwrgbastpq".IndexOf(name[i], StringComparison.Ordinal);
            if (at < 0 || (set >= 0 && at / 4 != set) || at % 4 >= type.Rows)
            {
                Error(line, name, "not a selection of '" + type + "'");
                return ErrorExpr(line);
            }

            set = at / 4;
            components[i] = at % 4;
        }

        if (target is GlslConstantExpr value)
        {
            var bits = new uint[components.Length];
            for (int i = 0; i < bits.Length; i++)
            {
                bits[i] = value.Bits[components[i]];
            }

            return new GlslConstantExpr(GlslType.Vector(type.Basic, bits.Length), bits, line);
        }

        return Node(new GlslSwizzleExpr(target, components, line), target);
    }

    private GlslExpr Index(GlslExpr target, GlslExpr index, int line)
    {
        GlslType type = target.Type;
        if (type.IsError || index.Type.IsError)
        {
            return ErrorExpr(line);
        }

        GlslType element;
        int length;
        if (type.IsArray)
        {
            element = type.Element!;
            length = type.Length;
        }
        else if (type.IsVector)
        {
            element = GlslType.Scalar(type.Basic);
            length = type.Rows;
        }
        else if (type.IsMatrix)
        {
            element = GlslType.Vector(type.Basic, type.Rows);
            length = type.Columns;
        }
        else
        {
            Error(line, "[]", "'" + type + "' cannot be indexed");
            return ErrorExpr(line);
        }

        if (!index.Type.Equals(GlslType.Int) && !index.Type.Equals(GlslType.UInt))
        {
            Error(line, "[]", "an index must be an integer");
            return ErrorExpr(line);
        }

        if (index is GlslConstantExpr constant)
        {
            uint at = constant.Bits[0];
            if (at >= (uint)length)
            {
                Error(line, "[]", "index " + Invariant(unchecked((int)at)) + " is out of range");
                return ErrorExpr(line);
            }

            if (target is GlslConstantExpr aggregate)
            {
                return new GlslConstantExpr(element, GlslFolder.Element(aggregate, (int)at), line);
            }
        }
        else
        {
            CheckDynamicIndex(target, index, line);
        }

        return Node(new GlslIndexExpr(element, target, index, line), target, index);
    }

    private void CheckDynamicIndex(GlslExpr target, GlslExpr index, int line)
    {
        GlslExpr root = target;
        while (true)
        {
            if (root is GlslIndexExpr i)
            {
                root = i.Target;
            }
            else if (root is GlslFieldExpr f)
            {
                root = f.Target;
            }
            else if (root is GlslSwizzleExpr s)
            {
                root = s.Target;
            }
            else
            {
                break;
            }
        }

        GlslVariable? variable = (root as GlslVariableExpr)?.Variable;
        bool constantIndexExpression = IsConstantIndex(index);
        if (target.Type.IsArray && target.Type.Element!.ContainsSampler)
        {
            if (_version == 300 || !constantIndexExpression)
            {
                Error(line, "[]", "an array of samplers needs a constant index");
            }
        }
        else if (variable is { Storage: GlslStorage.FragmentOutput } || variable is { BuiltIn: GlslBuiltInVariable.FragData })
        {
            Error(line, "[]", "fragment outputs need a constant index");
        }
        else if (_version == 100 && Restricted && !constantIndexExpression &&
            !(IsVertex && variable is { Storage: GlslStorage.Uniform }))
        {
            Error(line, "[]", "WebGL 1 only allows indices made of constants and loop indices here");
        }
    }

    private bool IsConstantIndex(GlslExpr e) => e switch
    {
        GlslConstantExpr => true,
        GlslVariableExpr v => _loopIndices.Contains(v.Variable),
        GlslUnaryExpr u => u.Op < GlslUnaryOp.PreIncrement && IsConstantIndex(u.Operand),
        GlslBinaryExpr b => IsConstantIndex(b.Left) && IsConstantIndex(b.Right),
        GlslConditionalExpr c => IsConstantIndex(c.Condition) && IsConstantIndex(c.WhenTrue) && IsConstantIndex(c.WhenFalse),
        GlslConstructorExpr c => AllConstantIndex(c.Arguments),
        GlslBuiltInCallExpr c => AllConstantIndex(c.Arguments),
        GlslSwizzleExpr s => IsConstantIndex(s.Target),
        _ => false,
    };

    private bool AllConstantIndex(IReadOnlyList<GlslExpr> list)
    {
        foreach (GlslExpr e in list)
        {
            if (!IsConstantIndex(e))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Constants, uniforms and plain globals only: what 1.00 lets a global initializer read.</summary>
    private static bool IsUniformExpression(GlslExpr e) => e switch
    {
        GlslConstantExpr => true,
        GlslVariableExpr v => v.Variable.Storage is GlslStorage.Uniform or GlslStorage.Global,
        GlslUnaryExpr u => u.Op < GlslUnaryOp.PreIncrement && IsUniformExpression(u.Operand),
        GlslBinaryExpr b => IsUniformExpression(b.Left) && IsUniformExpression(b.Right),
        GlslConditionalExpr c => IsUniformExpression(c.Condition) && IsUniformExpression(c.WhenTrue) && IsUniformExpression(c.WhenFalse),
        GlslConstructorExpr c => AllUniform(c.Arguments),
        GlslBuiltInCallExpr c => c.Function != GlslBuiltInFunction.Modf && AllUniform(c.Arguments),
        GlslSwizzleExpr s => IsUniformExpression(s.Target),
        GlslFieldExpr f => IsUniformExpression(f.Target),
        GlslIndexExpr i => IsUniformExpression(i.Target) && IsUniformExpression(i.Index),
        _ => false,
    };

    private static bool AllUniform(IReadOnlyList<GlslExpr> list)
    {
        foreach (GlslExpr e in list)
        {
            if (!IsUniformExpression(e))
            {
                return false;
            }
        }

        return true;
    }

    private GlslExpr Primary()
    {
        GlslToken token = Current;
        int line = token.Line;
        if (token.Kind == GlslTokenKind.Number)
        {
            Next();
            return Literal(token.Text, line);
        }

        if (Accept("("))
        {
            Enter();
            GlslExpr inner = Expression();
            Leave();
            Expect(")");
            return inner;
        }

        if (token.Kind != GlslTokenKind.Identifier)
        {
            throw SyntaxError("expected an expression");
        }

        string name = token.Text;
        if (name is "true" or "false")
        {
            Next();
            return new GlslConstantExpr(GlslType.Bool, [name == "true" ? 1u : 0u], line);
        }

        if (TypeByName(name) is { } builtInType)
        {
            Next();
            return ConstructorCall(builtInType, line);
        }

        if (IsReservedOrKeyword(name))
        {
            throw SyntaxError("expected an expression");
        }

        Next();
        object? symbol = Lookup(name);
        if (At("("))
        {
            if (symbol is GlslStruct declaration)
            {
                return ConstructorCall(GlslType.Of(declaration), line);
            }

            if (symbol is not (null or List<GlslFunction>))
            {
                Error(line, name, "is not a function");
                Arguments();
                return ErrorExpr(line);
            }

            return Call(name, symbol as List<GlslFunction>, line);
        }

        if (At("[") && symbol is GlslStruct array)
        {
            return ConstructorCall(GlslType.Of(array), line);
        }

        switch (symbol ?? BuiltInVariable(name, line))
        {
            case GlslVariable variable:
                variable.IsUsed = true;
                return variable.Storage == GlslStorage.Const && variable.ConstantValue is { } bits
                    ? new GlslConstantExpr(variable.Type, bits, line)
                    : new GlslVariableExpr(variable, line);
            case GlslConstantExpr constant:
                return constant;
            case BlockMemberSymbol member:
                member.Block.IsUsed = true;
                return new GlslBlockMemberExpr(member.Block, null, member.Member, line);
            case BlockSymbol block:
                return BlockInstance(block.Block, line);
            default:
                Error(line, name, "undeclared identifier");

                // Declared now as an error, so that it is reported once.
                _scopes[^1].TryAdd(name, new GlslVariable(name, GlslType.Error, GlslStorage.Local, line));
                return ErrorExpr(line);
        }
    }

    private GlslExpr BlockInstance(GlslBlock block, int line)
    {
        block.IsUsed = true;
        GlslExpr? instance = null;
        if (block.ArraySize > 0)
        {
            Expect("[");
            instance = Expression();
            Expect("]");
            if (!instance.Type.IsError && (instance is not GlslConstantExpr constant ||
                !(instance.Type.Equals(GlslType.Int) || instance.Type.Equals(GlslType.UInt)) ||
                constant.Bits[0] >= (uint)block.ArraySize))
            {
                Error(line, block.InstanceName, "a block array needs a constant index in range");
                instance = null;
            }
        }

        Expect(".");
        string name = Next().Text;
        for (int i = 0; i < block.Members.Count; i++)
        {
            if (block.Members[i].Name == name)
            {
                return block.ArraySize > 0 && instance is null
                    ? ErrorExpr(line)
                    : new GlslBlockMemberExpr(block, instance, i, line);
            }
        }

        Error(line, name, "no such member in uniform block");
        return ErrorExpr(line);
    }

    private GlslConstantExpr Literal(string text, int line)
    {
        bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!hex && (text.Contains('.', StringComparison.Ordinal) || text.Contains('e', StringComparison.OrdinalIgnoreCase)))
        {
            ReadOnlySpan<char> digits = text;
            if (digits[^1] is 'f' or 'F')
            {
                if (_version != 300)
                {
                    Error(line, text, "the 'f' suffix needs GLSL ES 3.00");
                }

                digits = digits[..^1];
            }

            if (!float.TryParse(digits, NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out float f))
            {
                Error(line, text, "not a number");
            }

            return new GlslConstantExpr(GlslType.Float, [BitConverter.SingleToUInt32Bits(f)], line);
        }

        bool unsigned = text[^1] is 'u' or 'U';
        if (unsigned && _version != 300)
        {
            Error(line, text, "unsigned integers need GLSL ES 3.00");
        }

        if (!GlslPreprocessor.TryParseInteger(unsigned ? text[..^1] : text, out long value))
        {
            Error(line, text, "not a number");
        }
        else if (value > uint.MaxValue)
        {
            Error(line, text, "integer is too large");
        }

        return new GlslConstantExpr(unsigned ? GlslType.UInt : GlslType.Int, [unchecked((uint)value)], line);
    }

    private List<GlslExpr> Arguments()
    {
        Expect("(");
        var arguments = new List<GlslExpr>();
        if (Current.Text == "void" && Peek(1).Is(")"))
        {
            Next();
        }

        if (Accept(")"))
        {
            return arguments;
        }

        Enter();
        do
        {
            if (arguments.Count >= 4096)
            {
                throw SyntaxError("too many arguments");
            }

            arguments.Add(Assignment());
        }
        while (Accept(","));

        Leave();
        Expect(")");
        return arguments;
    }

    private static bool AnyError(List<GlslExpr> arguments)
    {
        foreach (GlslExpr argument in arguments)
        {
            if (argument.Type.IsError)
            {
                return true;
            }
        }

        return false;
    }

    private GlslExpr Call(string name, List<GlslFunction>? overloads, int line)
    {
        List<GlslExpr> arguments = Arguments();
        if (AnyError(arguments))
        {
            return ErrorExpr(line);
        }

        foreach (GlslFunction function in overloads ?? [])
        {
            if (function.Parameters.Count != arguments.Count)
            {
                continue;
            }

            bool match = true;
            for (int i = 0; i < arguments.Count && match; i++)
            {
                match = function.Parameters[i].Type.Equals(arguments[i].Type);
            }

            if (!match)
            {
                continue;
            }

            for (int i = 0; i < arguments.Count; i++)
            {
                if (function.Parameters[i].Storage is GlslStorage.ParameterOut or GlslStorage.ParameterInOut)
                {
                    CheckWritable(arguments[i], name, line);
                }
            }

            _userCalls++;
            if (_function is not null && !_function.Callees.Contains(function))
            {
                _function.Callees.Add(function);
            }

            if (_called.Add(function))
            {
                _callLines[function] = line;
            }

            return Node(new GlslCallExpr(function, arguments, line), arguments);
        }

        if (BuiltInCall(name, arguments, line) is { } result)
        {
            return result;
        }

        Error(line, name, overloads is not null || IsBuiltInFunctionName(name)
            ? "no matching overloaded function"
            : "no function with this name");
        return ErrorExpr(line);
    }

    private GlslExpr ConstructorCall(GlslType type, int line)
    {
        bool unsized = false;
        if (Accept("["))
        {
            if (_version != 300)
            {
                Error(line, "[]", "array constructors need GLSL ES 3.00");
            }

            if (Accept("]"))
            {
                unsized = true;
            }
            else
            {
                type = ArrayOfSize(type, line);
            }
        }

        List<GlslExpr> arguments = Arguments();
        if (AnyError(arguments) || type.IsError)
        {
            return ErrorExpr(line);
        }

        if (unsized)
        {
            if (arguments.Count == 0)
            {
                Error(line, "[]", "an array constructor needs arguments");
                return ErrorExpr(line);
            }

            type = MakeArray(type, arguments.Count, line);
        }

        if (ConstructorProblem(type, arguments) is { } problem)
        {
            Error(line, type.ToString(), problem);
            return ErrorExpr(line);
        }

        bool constant = true;
        foreach (GlslExpr argument in arguments)
        {
            constant &= argument is GlslConstantExpr;
        }

        return constant
            ? new GlslConstantExpr(type, GlslFolder.Construct(type, arguments), line)
            : Node(new GlslConstructorExpr(type, arguments, line), arguments);
    }

    private static string? ConstructorProblem(GlslType type, List<GlslExpr> arguments)
    {
        if (type.IsArray || type.IsStruct)
        {
            if (type.ContainsSampler)
            {
                return "a sampler cannot be constructed";
            }

            int count = type.IsArray ? type.Length : type.Struct!.Fields.Count;
            if (arguments.Count != count)
            {
                return "wrong number of arguments for the constructor";
            }

            for (int i = 0; i < count; i++)
            {
                if (!arguments[i].Type.Equals(type.IsArray ? type.Element! : type.Struct!.Fields[i].Type))
                {
                    return "an argument of the constructor has the wrong type";
                }
            }

            return null;
        }

        if (!(type.IsScalar || type.IsVector || type.IsMatrix) || arguments.Count == 0)
        {
            return "cannot be constructed from these arguments";
        }

        long total = 0;
        int needed = type.ComponentCount;
        foreach (GlslExpr argument in arguments)
        {
            GlslType a = argument.Type;
            if (!(a.IsScalar || a.IsVector || a.IsMatrix))
            {
                return "constructor arguments must be scalars, vectors or matrices";
            }

            if (a.IsMatrix && type.IsMatrix && arguments.Count > 1)
            {
                return "a matrix cannot be constructed from a matrix and other arguments";
            }

            // An argument none of whose components are used is an error.
            if (total >= needed)
            {
                return "too many arguments for the constructor";
            }

            total += a.ComponentCount;
        }

        bool fills = arguments.Count == 1 &&
            (arguments[0].Type.IsScalar || (type.IsMatrix && arguments[0].Type.IsMatrix));
        return fills || total >= needed ? null : "not enough data for the constructor";
    }
}
