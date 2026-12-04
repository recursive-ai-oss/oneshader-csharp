using System;
using System.Collections.Generic;
using OneShader.Diagnostics;
using OneShader.IR;
using OneShader.Reflection;
using OneShader.Syntax;
using OneShader.Types;

namespace OneShader.Semantics;

/// <summary>Turns a checked syntax tree into an <see cref="IrModule"/>.</summary>
internal sealed partial class Lowerer
{
    private readonly Checker _ck;
    private readonly DiagnosticBag _diag;
    private readonly IrModule _mod = new();
    private readonly Dictionary<Constant, double> _exactLiterals = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FunctionSymbol, IrFunction> _fns = [];
    private readonly HashSet<string> _fnNames = new(StringComparer.Ordinal);
    private IrFunction _f = null!;
    private IrBuilder _b = null!;
    private bool _terminated;
    private HashSet<BasicBlock> _reached = [];
    private readonly List<(BasicBlock Break, BasicBlock? Continue)> _jumps = [];
    private int _depth;
    private SourceSpan _span;
    private readonly Dictionary<FunctionSymbol, SourceFunction> _sourceFns = [];
    private readonly HashSet<(string Path, int Offset)> _blockSeen = [];
    private SourceFunction? _curSource;

    private InstructionBudget? _budget;

    /// <summary>Most IR instructions to create; null for no limit.</summary>
    public int? MaxInstructions
    {
        set => _budget = value is { } n ? new InstructionBudget(n) : null;
    }

    public Lowerer(Checker checker, DiagnosticBag diag, string moduleName)
    {
        _ck = checker;
        _diag = diag;
        _mod.Name = moduleName;
        _mod.LayoutOptions = checker.Layout;
    }

    public IrModule Lower()
    {
        DeclareGlobals();
        // A function that takes resources has no run-time form: each call site with different resources gets
        // its own copy of the function with those resources bound (see Specialize).
        foreach (var f in _ck.Functions)
        {
            if (!f.HasResourceParams)
            {
                Declare(f);
            }
        }

        foreach (var f in _ck.Functions)
        {
            if (!f.HasResourceParams)
            {
                LowerFunction(f, _fns[f], null);
            }
        }

        for (int i = 0; i < _specQueue.Count; i++)
        {
            var (sym, fn, bound) = _specQueue[i];
            LowerFunction(sym, fn, bound);
        }

        foreach (var e in _ck.Entries)
        {
            BuildEntryWrapper(e);
        }

        // Uses of resources chosen at run time become one branch per candidate.
        foreach (var fn in _mod.Functions)
        {
            if (!IR.ResourceSelects.Expand(fn))
            {
                Fail("A resource chosen at run time is used in a way the compiler cannot expand.", fn.Span);
            }
        }

        return _mod;
    }

    private void Fail(string message, SourceSpan span) => _diag.Error(SemanticCodes.Internal, message, span);

    // ------------------------------------------------------------ globals

    private void DeclareGlobals()
    {
        foreach (var r in _ck.Resources)
        {
            AddressSpace space;
            HlslType valueType = r.Type;
            var element = r.Type is ArrayType at ? at.Element : r.Type;
            if (element is ResourceType rt)
            {
                space = r.IsPushConstant ? AddressSpace.PushConstant
                    : rt.ResourceKind == ResourceTypeKind.ConstantBuffer ? AddressSpace.Uniform
                    : rt.IsStorageBuffer ? AddressSpace.StorageBuffer : AddressSpace.UniformConstant;
            }
            else
            {
                space = AddressSpace.UniformConstant;
            }

            var g = new GlobalVariable(r.Name, GlobalKind.Resource, space, valueType)
            {
                Set = r.Set,
                Binding = r.Binding,
                ResourceCount = r.Count,
                DescriptorHeap = r.Heap == HeapKind.Resource ? DescriptorHeaps.Resource : r.Heap == HeapKind.Sampler ? DescriptorHeaps.Sampler : DescriptorHeaps.None,
                Layout = r.Layout,
                ImageFormat = r.ImageFormat,
                IsTextureBuffer = r.Buffer is { IsTextureBuffer: true },
                Span = r.Span,
            };
            r.Global = g;
            _mod.Globals.Add(g);
            if (r.HasCounter)
            {
                // The counter is a separate buffer of its own: one 32-bit word, addressed like a byte-address buffer.
                var counter = new GlobalVariable("counter.var." + r.Name, GlobalKind.Resource, AddressSpace.StorageBuffer, new ResourceType(ResourceTypeKind.RWByteAddressBuffer, null))
                {
                    Set = r.Set,
                    Binding = r.CounterBinding,
                    Span = r.Span,
                };
                r.CounterGlobal = counter;
                _counters[g] = counter;
                _mod.Globals.Add(counter);
            }
        }

        foreach (var v in _ck.GroupSharedGlobals)
        {
            var g = new GlobalVariable(v.Name, GlobalKind.Workgroup, AddressSpace.Workgroup, v.Type) { Span = v.Span };
            v.Ir = g;
            _mod.Globals.Add(g);
        }

        foreach (var v in _ck.SpecConstants)
        {
            var sc = new SpecConstant(v.Name, v.SpecId, Constant.FromBits((ScalarType)v.Type, v.SpecDefault.Bits())) { Span = v.Span };
            v.Ir = sc;
            _mod.SpecConstants.Add(sc);
        }

        foreach (var v in _ck.PrivateGlobals)
        {
            var g = new GlobalVariable(v.IrName ?? v.Name, GlobalKind.Private, AddressSpace.Private, v.Type) { Span = v.Span };
            v.Ir = g;
            _mod.Globals.Add(g);
            if (v.Initializer is null)
            {
                // HLSL static variables start at zero.
                g.Initializer = Constant.Zero(v.Type);
                continue;
            }

            if (v.Const is { } cv && v.Type is ScalarType)
            {
                g.Initializer = Constant.FromBits((ScalarType)v.Type, cv.Bits());
            }
            else
            {
                _pendingInit.Add(v);
            }
        }
    }

    private readonly List<VariableSymbol> _pendingInit = [];
    private bool _inStaticInit;

    private readonly List<(IrValue Global, IrFunction Init)> _initFns = [];
    private bool _initsBuilt;

    /// <summary>
    /// Builds one function per non-constant static initializer, in declaration order. Each entry point calls only the ones it can reach,
    /// so a specialization constant or resource read by an initializer reaches only the entry points that use the variable.
    /// </summary>
    private void EnsureInit()
    {
        if (_initsBuilt)
        {
            return;
        }

        _initsBuilt = true;
        foreach (var v in _pendingInit)
        {
            var f = new IrFunction(UniqueFunctionName("init_" + (v.IrName ?? v.Name)), HlslType.Void);
            _mod.Functions.Add(f);
            BeginFunction(f);
            _inStaticInit = true;
            _span = v.Span;
            var val = LowerInitializer(v.Initializer!, v.Type);
            _b.Store((IrValue)v.Ir!, val);
            _inStaticInit = false;
            _b.Return();
            _initFns.Add(((IrValue)v.Ir!, f));
        }
    }

    /// <summary>Calls the initializers of the static variables that <paramref name="body"/> (or what it calls) touches, directly or through another initializer.</summary>
    private void CallReachableInits(IrFunction body)
    {
        if (_initFns.Count == 0)
        {
            return;
        }

        var needed = new HashSet<IrValue>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<IrFunction>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<IrFunction>();
        pending.Push(body);
        var initOf = new Dictionary<IrValue, IrFunction>(ReferenceEqualityComparer.Instance);
        foreach (var (g, f) in _initFns)
        {
            initOf[g] = f;
        }

        while (pending.Count > 0)
        {
            var f = pending.Pop();
            if (!seen.Add(f))
            {
                continue;
            }

            foreach (var blk in f.Blocks)
            {
                foreach (var inst in blk.Instructions)
                {
                    foreach (var op in inst.Operands)
                    {
                        if (initOf.TryGetValue(op, out var init) && needed.Add(op))
                        {
                            pending.Push(init);
                        }
                    }

                    if (inst.Callee is { } callee)
                    {
                        pending.Push(callee);
                    }
                }
            }
        }

        foreach (var (g, f) in _initFns)
        {
            if (needed.Contains(g))
            {
                _b.Call(f);
            }
        }
    }

    private string UniqueFunctionName(string name)
    {
        string n = name;
        int i = 2;
        while (!_fnNames.Add(n))
        {
            n = name + "_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            i++;
        }

        return n;
    }

    // ------------------------------------------------------------ functions

    private static AddressSpace SpaceOfResource(HlslType t)
    {
        var e = t is ArrayType a ? a.Element : t;
        if (e is ResourceType rt)
        {
            return rt.ResourceKind == ResourceTypeKind.ConstantBuffer ? AddressSpace.Uniform : rt.IsStorageBuffer ? AddressSpace.StorageBuffer : AddressSpace.UniformConstant;
        }

        return AddressSpace.UniformConstant;
    }

    private void Declare(FunctionSymbol sym) => Declare(sym, null);

    /// <summary>The debug description of a source function, created on first use and shared by every IR copy of it.</summary>
    private SourceFunction SourceOf(FunctionSymbol sym)
    {
        if (_sourceFns.TryGetValue(sym, out var known))
        {
            return known;
        }

        var ps = new List<SourceParameter>(sym.Params.Count);
        foreach (var p in sym.Params)
        {
            ps.Add(new SourceParameter(p.Name, p.Type, p.Decl?.Span ?? sym.Span));
        }

        var extent = sym.Decl.Span;
        if (sym.Decl.Body is { } body && body.Span.Path == extent.Path && body.Span.Offset + body.Span.Length > extent.Offset + extent.Length)
        {
            extent = extent with { Length = body.Span.Offset + body.Span.Length - extent.Offset };
        }

        var made = new SourceFunction(sym.Name, sym.Span, extent, sym.ReturnType, ps);
        _sourceFns[sym] = made;
        _mod.SourceFunctions.Add(made);
        return made;
    }

    private IrFunction Declare(FunctionSymbol sym, IrValue?[]? bound)
    {
        string name = sym.Name;
        var f = new IrFunction(UniqueFunctionName(sym.IrName ?? name), sym.ReturnType) { Span = sym.Span, Source = SourceOf(sym) };
        for (int i = 0; i < sym.Params.Count; i++)
        {
            var p = sym.Params[i];
            HlslType t;
            if (bound is not null && bound[i] is { } boundResource)
            {
                // A run-time index into a resource array travels as an ordinary argument.
                int k = 0;
                foreach (var _ in DynamicIndices(boundResource))
                {
                    f.AddParameter(ScalarType.Int, p.Name + "_index" + (k++).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                continue;
            }

            if (p.Type is ResourceType or SamplerType or ArrayType { Element: ResourceType or SamplerType })
            {
                t = new PointerType(SpaceOfResource(p.Type), p.Type);
            }
            else if (p.IsOut)
            {
                t = new PointerType(AddressSpace.Function, p.Type);
            }
            else
            {
                t = p.Type;
            }

            f.AddParameter(t, p.Name);
        }

        if (bound is null)
        {
            _fns[sym] = f;
        }

        _mod.Functions.Add(f);
        return f;
    }

    // ------------------------------------------------------------ specialization on resource arguments

    private readonly Dictionary<(FunctionSymbol, string), IrFunction> _specs = [];
    private readonly List<(FunctionSymbol Sym, IrFunction Fn, IrValue?[] Bound)> _specQueue = [];

    /// <summary>The non-constant indices of a resource pointer, in order.</summary>
    private static List<IrValue> DynamicIndices(IrValue ptr)
    {
        var result = new List<IrValue>();
        if (ptr is Instruction { Op: Opcode.AccessChain } chain)
        {
            for (int i = 1; i < chain.Operands.Count; i++)
            {
                if (chain.Operands[i] is not Constant)
                {
                    result.Add(chain.Operands[i]);
                }
            }
        }

        return result;
    }

    /// <summary>A resource pointer in a form that survives into another function: the global itself or a chain of indices into it. Run-time indices show as '?' in the key and are passed as arguments.</summary>
    private static bool Describe(IrValue ptr, out string key)
    {
        key = "";
        switch (ptr)
        {
            case GlobalVariable g:
                key = g.Name + "#" + g.Binding + "/" + g.Set;
                return true;
            case Instruction { Op: Opcode.AccessChain } chain when chain.Operands.Count >= 2 && chain.Operands[0] is GlobalVariable root:
            {
                var sb = new System.Text.StringBuilder();
                Describe(root, out string rootKey);
                sb.Append(rootKey);
                for (int i = 1; i < chain.Operands.Count; i++)
                {
                    if (chain.Operands[i] is Constant { ConstantKind: ConstantKind.Scalar } c)
                    {
                        sb.Append('[').Append(c.Bits.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(']');
                    }
                    else
                    {
                        sb.Append("[?]");
                    }
                }

                key = sb.ToString();
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>Rebuilds a resource pointer inside a specialized function; <paramref name="dynamic"/> supplies this function's values for the run-time indices.</summary>
    private IrValue RebuildResource(IrValue ptr, IReadOnlyList<IrValue> dynamic)
    {
        if (ptr is Instruction { Op: Opcode.AccessChain } chain)
        {
            var idx = new IrValue[chain.Operands.Count - 1];
            int d = 0;
            for (int i = 0; i < idx.Length; i++)
            {
                idx[i] = chain.Operands[i + 1] is Constant ? chain.Operands[i + 1] : dynamic[d++];
            }

            return _b.AccessChain(chain.Operands[0], ((PointerType)chain.Type).Pointee, idx);
        }

        return ptr;
    }

    /// <summary>The copy of a function that takes resources, for these particular resource arguments; null (after reporting) when an argument is not a resource known at compile time.</summary>
    private IrFunction? Specialize(FunctionSymbol target, List<Expression> all, SourceSpan span, out IrValue?[] bound)
    {
        bound = new IrValue?[target.Params.Count];
        var key = new System.Text.StringBuilder();
        for (int i = 0; i < target.Params.Count; i++)
        {
            var p = target.Params[i];
            if (p.Type is not (ResourceType or SamplerType or ArrayType { Element: ResourceType or SamplerType }))
            {
                continue;
            }

            var ptr = i < all.Count ? ResourcePointer(all[i]) : null;
            if (ptr is null || !Describe(ptr, out string k))
            {
                _diag.Error(SemanticCodes.BadResource, "Argument " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " of '" + target.Name + "' must name a resource: a global resource, an element of a resource array, a resource parameter or a resource variable assigned from one. A resource chosen by a condition cannot be passed.", i < all.Count ? all[i].Span : span);
                return null;
            }

            bound[i] = ptr;
            key.Append(k).Append(';');
        }

        if (_specs.TryGetValue((target, key.ToString()), out var existing))
        {
            return existing;
        }

        var fn = Declare(target, bound);
        _specs[(target, key.ToString())] = fn;
        _specQueue.Add((target, fn, bound));
        return fn;
    }

    private IrFunction FunctionFor(FunctionSymbol sym) => _fns[sym.Definition ?? sym];

    private void BeginFunction(IrFunction f)
    {
        _f = f;
        _b = new IrBuilder(f) { Budget = _budget };
        var entry = f.AddBlock("entry");
        _b.Block = entry;
        _terminated = false;
        _reached = [entry];
        _jumps.Clear();
        _resLocals.Clear();
        _resSpan.Clear();
    }

    private void LowerFunction(FunctionSymbol sym, IrFunction f, IrValue?[]? bound)
    {
        EnsureInit();
        BeginFunction(f);
        _returnsPrecise = (sym.Decl.Modifiers & Modifiers.Precise) != 0;
        _span = sym.Span;
        _b.Span = _span;
        _curSource = f.Source;
        int next = 0;
        for (int i = 0; i < sym.Params.Count; i++)
        {
            var p = sym.Params[i];
            var vs = p.Symbol;
            if (bound is not null && bound[i] is { } resource)
            {
                // A specialization: the parameter names this resource directly.
                var dynamic = new List<IrValue>();
                for (int k = DynamicIndices(resource).Count; k > 0; k--)
                {
                    dynamic.Add(f.Parameters[next++]);
                }

                if (vs is not null)
                {
                    vs.Ir = RebuildResource(resource, dynamic);
                }

                continue;
            }

            var arg = f.Parameters[next++];
            if (vs is null)
            {
                continue;
            }

            if (arg.Type is PointerType && (p.Type is ResourceType or SamplerType or ArrayType || p.IsOut))
            {
                vs.Ir = arg;
            }
            else
            {
                var slot = _b.Alloca(p.Type, p.Name);
                slot.DebugVariable = new SourceVariable(p.Name, p.Type, p.Decl?.Span ?? sym.Span, i + 1);
                _b.Store(slot, arg);
                vs.Ir = slot;
            }
        }

        ScanDynamicResources(sym.Decl.Body!.Statements);
        LowerBlockBody(sym.Decl.Body!.Statements);
        if (!_terminated)
        {
            _b.Span = sym.Decl.Body.Span;
            if (sym.ReturnType.IsVoid)
            {
                _b.Return();
            }
            else if (_reached.Contains(_b.Block!))
            {
                _b.Return(Constant.Zero(sym.ReturnType));
            }
            else
            {
                _b.Unreachable();
            }
        }

        FinishDynamicResources();
    }


    // ------------------------------------------------------------ entry points

    private void BuildEntryWrapper(EntryInfo e)
    {
        var bodySym = e.Function;
        var body = _fns[bodySym];
        var wrapper = new IrFunction(UniqueFunctionName(bodySym.Name + "_entry"), HlslType.Void) { Span = bodySym.Span };
        wrapper.Source = new SourceFunction(bodySym.Name + "_entry", bodySym.Span, SourceOf(bodySym).Extent, HlslType.Void, []);
        // The wrapper carries the entry point's name; make that name available by renaming it after creation.
        // Another overload (or a helper) may hold the name already; the entry point's name is the one that must stay as written.
        foreach (var other in _mod.Functions)
        {
            if (other.Name == bodySym.Name && !ReferenceEquals(other, body))
            {
                other.Name = UniqueFunctionName(bodySym.Name + "_overload");
            }
        }

        wrapper.Name = bodySym.Name;
        body.Name = UniqueFunctionName(bodySym.Name + "_body");
        _mod.Functions.Add(wrapper);
        var ep = new EntryPoint(wrapper, e.Stage) { WorkgroupSize = e.NumThreads, WritesDepth = e.WritesDepth };
        BeginFunction(wrapper);
        _span = bodySym.Span;
        _b.Span = _span;

        var distanceSlots = new Dictionary<InterfaceVar, int>();
        foreach (var v in e.Inputs)
        {
            v.Global = IsDistance(v) ? DistanceGlobal(e, e.Inputs, v, GlobalKind.Input, AddressSpace.Input, ep.Inputs, distanceSlots) : MakeInterfaceGlobal(e, v, GlobalKind.Input, AddressSpace.Input);
            if (!ep.Inputs.Contains(v.Global))
            {
                ep.Inputs.Add(v.Global);
            }
        }

        foreach (var v in e.Outputs)
        {
            v.Global = IsDistance(v) ? DistanceGlobal(e, e.Outputs, v, GlobalKind.Output, AddressSpace.Output, ep.Outputs, distanceSlots) : MakeInterfaceGlobal(e, v, GlobalKind.Output, AddressSpace.Output);
            if (!ep.Outputs.Contains(v.Global))
            {
                ep.Outputs.Add(v.Global);
            }
        }

        CallReachableInits(body);

        FillLaneGlobals(body, ep);

        var slots = new IrValue[bodySym.Params.Count];
        var args = new IrValue[bodySym.Params.Count];
        for (int i = 0; i < slots.Length; i++)
        {
            var p = bodySym.Params[i];
            if (p.Type.IsError)
            {
                continue;
            }

            if (p.Type is ResourceType or SamplerType)
            {
                Fail("An entry point cannot take a resource as a parameter.", p.Decl?.Span ?? bodySym.Span);
                continue;
            }

            var slot = _b.Alloca(p.Type, p.Name);
            slots[i] = slot;
            if (p.IsIn)
            {
                foreach (var v in e.Inputs)
                {
                    if (v.ParamIndex != i)
                    {
                        continue;
                    }

                    var val = IsDistance(v) ? LoadDistance(v, distanceSlots[v]) : NarrowThreadId(v, _b.Load(v.Global!));
                    StoreAtPath(slot, p.Type, v.Path, val);
                }
            }

            args[i] = p.IsOut ? slot : _b.Load(slot);
        }

        var call = _b.Call(body, args);
        IrValue? retSlot = null;
        if (!bodySym.ReturnType.IsVoid)
        {
            retSlot = _b.Alloca(bodySym.ReturnType, "result");
            _b.Store(retSlot, call);
        }

        foreach (var v in e.Outputs)
        {
            IrValue slot;
            HlslType t;
            if (v.ParamIndex < 0)
            {
                slot = retSlot!;
                t = bodySym.ReturnType;
            }
            else
            {
                slot = slots[v.ParamIndex];
                t = bodySym.Params[v.ParamIndex].Type;
            }

            var value = LoadAtPath(slot, t, v.Path);
            if (IsDistance(v))
            {
                StoreDistance(v, distanceSlots[v], value);
            }
            else
            {
                _b.Store(v.Global!, value);
            }
        }

        _b.Return();
        _mod.EntryPoints.Add(ep);
    }

    private void StoreAtPath(IrValue root, HlslType rootType, List<int> path, IrValue value) =>
        _b.Store(PointerAtPath(root, rootType, path), value);

    private IrValue LoadAtPath(IrValue root, HlslType rootType, List<int> path) =>
        _b.Load(PointerAtPath(root, rootType, path));

    /// <summary>The address inside a parameter or result for a flattened stage variable: struct member, array element or matrix row.</summary>
    private IrValue PointerAtPath(IrValue root, HlslType rootType, List<int> path)
    {
        var ptr = root;
        var t = rootType;
        foreach (int idx in path)
        {
            var next = t is StructType st ? st.Fields[idx].Type : TypeOps.IndexedElement(t)!;
            ptr = _b.AccessChain(ptr, next, Constant.Int(idx));
            t = next;
        }

        return ptr;
    }

    private static bool IsDistance(InterfaceVar v) => v.BuiltIn is BuiltIn.ClipDistance or BuiltIn.CullDistance;

    /// <summary>
    /// Clip and cull distances are one built-in array each in SPIR-V; every variable with that semantic owns a slice of it,
    /// ordered by semantic index as DXC does. Returns the shared array variable and records the variable's first slot.
    /// </summary>
    private GlobalVariable DistanceGlobal(EntryInfo e, List<InterfaceVar> all, InterfaceVar first, GlobalKind kind, AddressSpace space, List<GlobalVariable> already, Dictionary<InterfaceVar, int> slots)
    {
        foreach (var g in already)
        {
            if (g.BuiltIn == first.BuiltIn)
            {
                return g;
            }
        }

        var members = new List<InterfaceVar>();
        foreach (var v in all)
        {
            if (v.BuiltIn != first.BuiltIn)
            {
                continue;
            }

            int at = members.Count;
            while (at > 0 && members[at - 1].SemanticIndex > v.SemanticIndex)
            {
                at--;
            }

            members.Insert(at, v);
        }

        int total = 0;
        foreach (var v in members)
        {
            slots[v] = total;
            total += TypeOps.Count(v.Type);
        }

        var array = new GlobalVariable(e.Function.Name + "." + (first.BuiltIn == BuiltIn.ClipDistance ? "ClipDistance" : "CullDistance"), kind, space, HlslType.Array(ScalarType.Float, total))
        {
            BuiltIn = first.BuiltIn,
            Semantic = first.Semantic,
            Span = first.Span,
        };
        _mod.Globals.Add(array);
        return array;
    }

    private void StoreDistance(InterfaceVar v, int slot, IrValue value)
    {
        int n = TypeOps.Count(v.Type);
        for (int j = 0; j < n; j++)
        {
            var ptr = _b.AccessChain(v.Global!, ScalarType.Float, Constant.Int(slot + j));
            _b.Store(ptr, n == 1 ? value : Extract(value, ScalarType.Float, j));
        }
    }

    private IrValue LoadDistance(InterfaceVar v, int slot)
    {
        int n = TypeOps.Count(v.Type);
        var parts = new IrValue[n];
        for (int j = 0; j < n; j++)
        {
            parts[j] = _b.Load(_b.AccessChain(v.Global!, ScalarType.Float, Constant.Int(slot + j)));
        }

        return n == 1 ? parts[0] : _b.Construct(v.Type, parts);
    }

    private static bool IsThreadId(InterfaceVar v) => v.BuiltIn is BuiltIn.GlobalInvocationId or BuiltIn.LocalInvocationId or BuiltIn.WorkgroupId;

    /// <summary>
    /// The thread, group and dispatch ids are three-component built-ins in Vulkan, but HLSL lets a shader ask for fewer
    /// (<c>uint2 id : SV_DispatchThreadID</c>): the variable stays a vector of three and the shader gets its leading components.
    /// </summary>
    private IrValue NarrowThreadId(InterfaceVar v, IrValue loaded)
    {
        if (!IsThreadId(v) || v.Global is null || v.Global.Type.Equals(v.Type))
        {
            return loaded;
        }

        int n = TypeOps.Count(v.Type);
        var element = v.Type.ScalarElement ?? ScalarType.UInt;
        var parts = new IrValue[n];
        for (int j = 0; j < n; j++)
        {
            parts[j] = Extract(loaded, element, j);
        }

        return v.Type is ScalarType ? parts[0] : _b.Construct(v.Type, parts);
    }

    private GlobalVariable? _laneIndexGlobal;
    private GlobalVariable? _laneCountGlobal;

    /// <summary>The private global that holds the subgroup lane index (or size), created on first use.</summary>
    private GlobalVariable LaneGlobal(bool count)
    {
        var existing = count ? _laneCountGlobal : _laneIndexGlobal;
        if (existing is not null)
        {
            return existing;
        }

        var g = new GlobalVariable(count ? SubgroupUse.LaneCountName : SubgroupUse.LaneIndexName, GlobalKind.Private, AddressSpace.Private, ScalarType.UInt)
        {
            Initializer = Constant.Zero(ScalarType.UInt),
        };
        _mod.Globals.Add(g);
        if (count)
        {
            _laneCountGlobal = g;
        }
        else
        {
            _laneIndexGlobal = g;
        }

        return g;
    }

    /// <summary>When the entry point's call tree reads the lane index or count, reads the built-in input once and stores it into the private copy.</summary>
    private void FillLaneGlobals(IrFunction body, EntryPoint ep)
    {
        if (_laneIndexGlobal is null && _laneCountGlobal is null)
        {
            return;
        }

        SubgroupUse.Scan(body, out bool index, out bool count);
        for (int k = 0; k < 2; k++)
        {
            bool isCount = k == 1;
            var priv = isCount ? _laneCountGlobal : _laneIndexGlobal;
            if (priv is null || !(isCount ? count : index))
            {
                continue;
            }

            var input = new GlobalVariable(ep.Function.Name + (isCount ? ".SubgroupSize" : ".SubgroupLocalInvocationId"), GlobalKind.Input, AddressSpace.Input, ScalarType.UInt)
            {
                BuiltIn = isCount ? BuiltIn.SubgroupSize : BuiltIn.SubgroupLocalInvocationId,
                Interpolation = Interpolation.Flat,
            };
            _mod.Globals.Add(input);
            ep.Inputs.Add(input);
            _b.Store(priv, _b.Load(input));
        }
    }

    private GlobalVariable MakeInterfaceGlobal(EntryInfo e, InterfaceVar v, GlobalKind kind, AddressSpace space)
    {
        var globalType = IsThreadId(v) && TypeOps.Count(v.Type) < 3 && v.Type.ScalarElement is { } ide ? HlslType.Vector(ide, 3) : v.Type;
        var g = new GlobalVariable(e.Function.Name + "." + v.Name, kind, space, globalType)
        {
            Location = v.Location,
            BuiltIn = v.BuiltIn,
            Interpolation = v.Interpolation,
            Semantic = v.Semantic,
            Span = v.Span,
        };
        _mod.Globals.Add(g);
        return g;
    }
}
