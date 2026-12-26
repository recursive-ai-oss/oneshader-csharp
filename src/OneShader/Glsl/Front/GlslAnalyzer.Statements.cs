using System.Collections.Generic;

namespace OneShader.Glsl;

internal sealed partial class GlslAnalyzer
{
    private readonly HashSet<GlslVariable> _loopIndices = [];
    private GlslFunction? _function;
    private int _loops;
    private int _switches;
    private bool _returnsValue;

    /// <summary>The minimum functionality of GLSL ES 1.00, Appendix A, which WebGL 1 makes the limit.</summary>
    private bool Restricted => !_options.WebGl2;

    private GlslBlockStmt FunctionBody(GlslFunction function)
    {
        _function = function;
        _returnsValue = false;
        int line = Line;
        Expect("{");
        List<GlslStmt> statements = Statements();
        if (function.ReturnType.Kind != GlslTypeKind.Void && !_returnsValue)
        {
            Error(line, function.Name, "function does not return a value");
        }

        _function = null;
        return new GlslBlockStmt(statements, line);
    }

    /// <summary>Statements up to and including the closing brace.</summary>
    private List<GlslStmt> Statements()
    {
        var statements = new List<GlslStmt>();
        while (!Accept("}"))
        {
            if (Current.Kind == GlslTokenKind.End)
            {
                throw SyntaxError("expected '}'");
            }

            statements.Add(Statement());
        }

        return statements;
    }

    private GlslStmt Statement(bool newScope = true)
    {
        Enter();
        GlslStmt result = StatementCore(newScope);
        Leave();
        return result;
    }

    private GlslStmt StatementCore(bool newScope)
    {
        int line = Line;
        if (Accept("{"))
        {
            if (newScope)
            {
                PushScope();
            }

            List<GlslStmt> statements = Statements();
            if (newScope)
            {
                PopScope();
            }

            return new GlslBlockStmt(statements, line);
        }

        if (Accept(";"))
        {
            return new GlslBlockStmt([], line);
        }

        switch (Current.Text)
        {
            case "if":
                {
                    Next();
                    Expect("(");
                    GlslExpr condition = Condition(Expression(), "if");
                    Expect(")");
                    GlslStmt then = ScopedStatement();
                    GlslStmt? otherwise = Accept("else") ? ScopedStatement() : null;
                    return new GlslIfStmt(condition, then, otherwise, line);
                }

            case "for":
                return For(line);
            case "while":
                return While(line);
            case "do":
                {
                    Next();
                    if (_version == 100 && Restricted)
                    {
                        Error(line, "do", "WebGL 1 does not support do-while loops");
                    }

                    _loops++;
                    GlslStmt body = ScopedStatement();
                    _loops--;
                    Expect("while");
                    Expect("(");
                    int calls = _userCalls;
                    GlslExpr condition = Condition(Expression(), "do");
                    Expect(")");
                    Expect(";");
                    return new GlslDoStmt(body, condition, line) { ConditionCalls = _userCalls != calls };
                }

            case "switch" when _version == 300:
                return Switch(line);
            case "case" or "default" when _version == 300:
                throw SyntaxError("a label is only allowed directly inside a switch");
            case "break":
                Next();
                Expect(";");
                if (_loops == 0 && _switches == 0)
                {
                    Error(line, "break", "not inside a loop or switch");
                }

                return new GlslBreakStmt(line);
            case "continue":
                Next();
                Expect(";");
                if (_loops == 0)
                {
                    Error(line, "continue", "not inside a loop");
                }

                return new GlslContinueStmt(line);
            case "discard":
                Next();
                Expect(";");
                if (IsVertex)
                {
                    Error(line, "discard", "only a fragment shader can discard");
                }

                _usesDiscard = true;
                return new GlslDiscardStmt(line);
            case "return":
                return Return(line);
            case "precision":
                PrecisionStatement();
                return new GlslBlockStmt([], line);
        }

        if (AtDeclaration())
        {
            return Declaration(line);
        }

        GlslExpr expression = Expression();
        Expect(";");
        return new GlslExpressionStmt(expression, line);
    }

    private GlslStmt ScopedStatement()
    {
        PushScope();
        GlslStmt statement = Statement();
        PopScope();
        return statement;
    }

    private GlslExpr Condition(GlslExpr condition, string where)
    {
        if (!condition.Type.IsError && !condition.Type.Equals(GlslType.Bool))
        {
            Error(condition.Line, where, "the condition must be a bool");
        }

        return condition;
    }

    private GlslStmt Return(int line)
    {
        Next();
        GlslType expected = _function!.ReturnType;
        if (Accept(";"))
        {
            if (expected.Kind != GlslTypeKind.Void)
            {
                Error(line, "return", "the function must return a value");
            }

            return new GlslReturnStmt(null, line);
        }

        GlslExpr value = Expression();
        Expect(";");
        _returnsValue = true;
        if (expected.Kind == GlslTypeKind.Void)
        {
            Error(line, "return", "a void function cannot return a value");
        }
        else if (!value.Type.IsError && !value.Type.Equals(expected))
        {
            Error(line, "return", "cannot return '" + value.Type + "' from a function returning '" + expected + "'");
        }

        return new GlslReturnStmt(value, line);
    }

    private bool AtDeclaration()
    {
        GlslToken token = Current;
        if (token.Kind != GlslTokenKind.Identifier)
        {
            return false;
        }

        string text = token.Text;
        if (text is "const" or "struct" or "uniform" or "invariant" or "attribute" or "varying" or "in" or "out" or
            "flat" or "smooth" or "centroid" or "layout" || PrecisionWord(text) != GlslPrecision.None)
        {
            return true;
        }

        if (TypeByName(text) is null && Lookup(text) is not GlslStruct)
        {
            return false;
        }

        // A type name starts a constructor call when '(' follows it, after an array size too.
        int ahead = 1;
        if (Peek(ahead).Is("["))
        {
            int depth = 0;
            do
            {
                GlslToken next = Peek(ahead++);
                if (next.Kind == GlslTokenKind.End)
                {
                    return false;
                }

                depth += next.Is("[") ? 1 : next.Is("]") ? -1 : 0;
            }
            while (depth > 0);
        }

        return !Peek(ahead).Is("(");
    }

    private GlslStmt Declaration(int line)
    {
        Qualifiers q = ParseQualifiers();
        if (q.Invariant || q.Interpolation is not null || q.Centroid || q.HasLayout || q.Storage is not (null or "const"))
        {
            Error(line, q.Storage ?? "invariant", "this qualifier is only allowed on global declarations");
        }

        GlslType type = ParseTypeSpecifier(out _, out bool unsizedType);
        if (Accept(";"))
        {
            return new GlslBlockStmt([], line);
        }

        // The grammar lets the first declarator be empty: "float, a;".
        Accept(",");
        var declarations = new List<GlslStmt>();
        do
        {
            declarations.Add(LocalDeclarator(q, type, unsizedType));
        }
        while (Accept(","));

        Expect(";");
        return declarations.Count == 1 ? declarations[0] : new GlslBlockStmt(declarations, line);
    }

    private GlslDeclarationStmt LocalDeclarator(Qualifiers q, GlslType type, bool unsized)
    {
        int line = Line;
        string name = Identifier();
        if (Accept("["))
        {
            if (_version == 300 && Accept("]"))
            {
                unsized = true;
            }
            else
            {
                type = ArrayOfSize(type, line);
            }
        }

        GlslExpr? initializer = null;
        if (Accept("="))
        {
            initializer = Assignment();
            if (unsized && initializer.Type.IsArray)
            {
                type = initializer.Type;
                unsized = false;
            }
        }

        if (unsized)
        {
            Error(line, name, "an array without a size needs an array initializer");
            type = MakeArray(type, 1, line);
        }

        if (type.Kind == GlslTypeKind.Void)
        {
            Error(line, name, "a variable cannot be void");
            type = GlslType.Float;
        }

        if (type.ContainsSampler)
        {
            Error(line, name, "samplers must be uniforms or function parameters");
        }

        CheckStorageSize(type, line, name);
        bool isConst = q.Storage == "const";
        var variable = new GlslVariable(name, type, isConst ? GlslStorage.Const : GlslStorage.Local, line)
        {
            Precision = PrecisionOf(type, q.Precision, line),
            IsReadOnly = isConst,
        };
        if (initializer is not null)
        {
            CheckInitializer(variable, ref initializer, line);
        }
        else if (isConst)
        {
            Error(line, name, "a const variable needs an initializer");
            variable.ConstantValue = Zeros(type);
        }

        // The name is visible only after its initializer.
        Declare(name, variable, line);
        return new GlslDeclarationStmt(variable, initializer, line);
    }

    private GlslStmt While(int line)
    {
        Next();
        if (_version == 100 && Restricted)
        {
            Error(line, "while", "WebGL 1 does not support while loops");
        }

        Expect("(");
        PushScope();
        GlslExpr? condition = null;
        List<GlslStmt>? prologue = null;
        if (AtDeclaration())
        {
            prologue = ConditionDeclaration(line);
        }
        else
        {
            condition = Condition(Expression(), "while");
        }

        Expect(")");
        GlslStmt body = LoopBody(prologue);
        PopScope();
        return new GlslForStmt(null, condition, null, body, line);
    }

    /// <summary><c>while (bool more = test())</c> becomes a declaration and a break at the start of the body.</summary>
    private List<GlslStmt> ConditionDeclaration(int line)
    {
        Qualifiers q = ParseQualifiers();
        GlslType type = ParseTypeSpecifier(out _);
        int at = Line;
        GlslDeclarationStmt declaration = LocalDeclarator(q, type, unsized: false);
        if (declaration.Initializer is null || !declaration.Variable.Type.Equals(GlslType.Bool))
        {
            Error(at, declaration.Variable.Name, "a declaration in a condition needs a bool with an initializer");
        }

        var use = new GlslVariableExpr(declaration.Variable, line);
        var exit = new GlslIfStmt(
            new GlslUnaryExpr(GlslUnaryOp.Not, use, line), new GlslBreakStmt(line), null, line);
        return [declaration, exit];
    }

    private GlslStmt LoopBody(List<GlslStmt>? prologue)
    {
        _loops++;

        // The body shares the loop's scope: it cannot declare the loop's variables again.
        GlslStmt body = Statement(newScope: false);
        _loops--;
        if (prologue is null)
        {
            return body;
        }

        prologue.Add(body);
        return new GlslBlockStmt(prologue, body.Line);
    }

    private GlslStmt For(int line)
    {
        Next();
        Expect("(");
        PushScope();
        GlslStmt? initializer = null;
        if (!Accept(";"))
        {
            if (AtDeclaration())
            {
                initializer = Declaration(Line);
            }
            else
            {
                GlslExpr expression = Expression();
                Expect(";");
                initializer = new GlslExpressionStmt(expression, expression.Line);
            }
        }

        GlslExpr? condition = null;
        List<GlslStmt>? prologue = null;
        if (!At(";"))
        {
            if (AtDeclaration())
            {
                prologue = ConditionDeclaration(line);
            }
            else
            {
                condition = Condition(Expression(), "for");
            }
        }

        Expect(";");
        int calls = _userCalls;
        GlslExpr? step = At(")") ? null : Expression();
        bool stepCalls = _userCalls != calls;
        Expect(")");

        GlslVariable? index = null;
        if (_version == 100)
        {
            index = CheckLoopForm(initializer, condition, step, line);
            if (index is not null)
            {
                _loopIndices.Add(index);
            }
        }

        GlslStmt body = LoopBody(prologue);
        if (index is not null)
        {
            _loopIndices.Remove(index);
        }

        PopScope();
        return new GlslForStmt(initializer, condition, step, body, line) { StepCalls = stepCalls };
    }

    private GlslVariable? CheckLoopForm(GlslStmt? initializer, GlslExpr? condition, GlslExpr? step, int line)
    {
        if (initializer is not GlslDeclarationStmt { Initializer: GlslConstantExpr } declaration ||
            !(declaration.Variable.Type.Equals(GlslType.Int) || declaration.Variable.Type.Equals(GlslType.Float)))
        {
            LoopError(line, "the loop must declare one int or float index with a constant value");
            return null;
        }

        GlslVariable index = declaration.Variable;
        if (condition is not GlslBinaryExpr
            {
                Op: GlslBinaryOp.Less or GlslBinaryOp.Greater or GlslBinaryOp.LessEqual or GlslBinaryOp.GreaterEqual or
                    GlslBinaryOp.Equal or GlslBinaryOp.NotEqual,
                Left: GlslVariableExpr compared,
                Right: GlslConstantExpr,
            } || compared.Variable != index)
        {
            LoopError(line, "the loop condition must compare the index with a constant");
        }

        bool stepped = step switch
        {
            GlslUnaryExpr
            {
                Op: GlslUnaryOp.PreIncrement or GlslUnaryOp.PreDecrement or GlslUnaryOp.PostIncrement or GlslUnaryOp.PostDecrement,
                Operand: GlslVariableExpr operand,
            } => operand.Variable == index,
            GlslAssignExpr
            {
                Op: GlslBinaryOp.Add or GlslBinaryOp.Subtract,
                Target: GlslVariableExpr target,
                Value: GlslConstantExpr,
            } => target.Variable == index,
            _ => false,
        };
        if (!stepped)
        {
            LoopError(line, "the loop step must add or subtract a constant");
        }

        return index;
    }

    /// <summary>WebGL 2 does not limit the form of loops; the index still counts as constant for indexing.</summary>
    private void LoopError(int line, string message)
    {
        if (Restricted)
        {
            Error(line, "for", message);
        }
    }

    private GlslStmt Switch(int line)
    {
        Next();
        Expect("(");
        GlslExpr selector = Expression();
        Expect(")");
        if (!selector.Type.IsError && !(selector.Type.Equals(GlslType.Int) || selector.Type.Equals(GlslType.UInt)))
        {
            Error(line, "switch", "the selector must be a scalar integer");
        }

        Expect("{");
        PushScope();
        _switches++;
        var sections = new List<GlslSwitchSection>();
        var seen = new HashSet<uint>();
        var values = new List<uint>();
        var statements = new List<GlslStmt>();
        bool isDefault = false;
        bool hasDefault = false;
        bool labelled = false;
        while (!Accept("}"))
        {
            if (Current.Kind == GlslTokenKind.End)
            {
                throw SyntaxError("expected '}'");
            }

            int at = Line;
            bool isCase = Current.Text == "case";
            if (isCase || Current.Text == "default")
            {
                if (statements.Count > 0)
                {
                    sections.Add(new GlslSwitchSection(values, isDefault, statements));
                    values = [];
                    statements = [];
                    isDefault = false;
                }

                Next();
                if (isCase)
                {
                    GlslExpr label = Expression();
                    if (label is GlslConstantExpr constant && label.Type.Equals(selector.Type))
                    {
                        if (!seen.Add(constant.Bits[0]))
                        {
                            Error(at, "case", "duplicate case label");
                        }

                        values.Add(constant.Bits[0]);
                    }
                    else if (!label.Type.IsError && !selector.Type.IsError)
                    {
                        Error(at, "case", "a case label must be a constant of the selector's type");
                    }
                }
                else
                {
                    if (hasDefault)
                    {
                        Error(at, "default", "duplicate default label");
                    }

                    hasDefault = true;
                    isDefault = true;
                }

                Expect(":");
                labelled = true;
                continue;
            }

            if (!labelled)
            {
                Error(at, "switch", "a statement cannot come before the first label");
                labelled = true;
            }

            statements.Add(Statement());
        }

        if (statements.Count > 0)
        {
            sections.Add(new GlslSwitchSection(values, isDefault, statements));
        }
        else if (labelled)
        {
            Error(line, "switch", "a statement must follow the last label");
        }

        _switches--;
        PopScope();
        return new GlslSwitchStmt(selector, sections, line);
    }
}
