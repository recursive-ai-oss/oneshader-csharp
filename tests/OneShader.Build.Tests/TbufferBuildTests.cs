using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using OneShader.Build.Tasks;
using Xunit;

namespace OneShader.Build.Tests;

/// <summary>A tbuffer through the task and generator: a read-only storage buffer whose members become a generated struct with the reflected offsets.</summary>
public sealed class TbufferBuildTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "osh-tbuffer-" + Guid.NewGuid().ToString("N"));

    public TbufferBuildTests() => Directory.CreateDirectory(Path.Combine(_dir, "Shaders"));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Engine : IBuildEngine
    {
        public List<BuildErrorEventArgs> Errors { get; } = [];

        public List<BuildWarningEventArgs> Warnings { get; } = [];

        public bool ContinueOnError => false;

        public int LineNumberOfTaskNode => 0;

        public int ColumnNumberOfTaskNode => 0;

        public string ProjectFileOfTaskNode => "";

        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs) => true;

        public void LogCustomEvent(CustomBuildEventArgs e)
        {
        }

        public void LogErrorEvent(BuildErrorEventArgs e) => Errors.Add(e);

        public void LogMessageEvent(BuildMessageEventArgs e)
        {
        }

        public void LogWarningEvent(BuildWarningEventArgs e) => Warnings.Add(e);
    }

    private (string Output, Engine Engine, bool Ok) Build(string name, string text, string outDir = "obj/oneshader")
    {
        string path = Path.Combine(_dir, "Shaders", name + ".hlsl");
        File.WriteAllText(path, text);
        var engine = new Engine();
        var task = new CompileShaders
        {
            BuildEngine = engine,
            Shaders = [new TaskItem(path)],
            OutputDirectory = outDir,
            ProjectDirectory = _dir,
            DefaultNamespace = "T.Shaders",
            DefaultTargets = "SpirV;Msl;Wgsl",
        };
        bool ok = task.Execute();
        return (Path.Combine(_dir, outDir, "Shaders", name + ".hlsl.oneshader"), engine, ok);
    }

    private static string Generate(string oneshaderFile)
    {
        var (sources, diagnostics) = Harness.Generate((oneshaderFile, File.ReadAllText(oneshaderFile)));
        Assert.Empty(diagnostics);
        return Assert.Single(sources).Text;
    }

    private const string Source = """
        struct P { float2 a; float b; };
        tbuffer Params : register(t2) { float4 tint; float3 dir; P p; float w[3]; float4x4 m; uint count; };
        [[vk::binding(0, 0)]] RWStructuredBuffer<float4> Out;
        [shader("compute")] [numthreads(1, 1, 1)] void CSMain() { Out[0] = tint + float4(dir, p.b) + w[1] + m[1] + count; }
        """;

    [Fact]
    public void GeneratedStructHasTheReflectedOffsetsAndBindingIsAReadOnlyBuffer()
    {
        var (output, engine, ok) = Build("Tb", Source);
        Assert.True(ok, string.Join("; ", engine.Errors.Select(e => e.Message)));
        var (sources, diagnostics) = Harness.Generate((output, File.ReadAllText(output)));
        Assert.Empty(diagnostics);
        string generated = Assert.Single(sources).Text;

        var compiled = ShaderCompiler.Compile(Source, "Shaders/Tb.hlsl", new CompileOptions { Targets = [CompileTarget.SpirV, CompileTarget.Msl, CompileTarget.Wgsl] }, TestContext.Current.CancellationToken);
        Assert.True(compiled.Success);
        var resource = Assert.Single(compiled.Reflection!.Resources, r => r.Name == "Params");
        Assert.Equal(ResourceKind.ReadOnlyStorageBuffer, resource.Kind);

        var asm = Harness.Compile([generated], out var ctx);
        try
        {
            var shaders = asm.GetType("T.Shaders.Tb")!;
            var type = shaders.GetNestedType("Params");
            Assert.NotNull(type);
            Assert.Equal(LayoutKind.Explicit, type.StructLayoutAttribute!.Value);
            Assert.Equal(resource.Layout!.Size, (uint)type.GetField("Size")!.GetRawConstantValue()!);
            Assert.Equal((int)resource.Layout.Size, Marshal.SizeOf(Activator.CreateInstance(type)!));
            var offsets = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Select(f => f.GetCustomAttribute<FieldOffsetAttribute>()!.Value).ToHashSet();
            foreach (var m in resource.Layout.Members)
            {
                Assert.Contains((int)m.Offset, offsets);
            }

            var binding = shaders.GetNestedType("Bindings")!.GetNestedType("Params")!;
            Assert.Equal(2u, (uint)binding.GetField("Binding")!.GetRawConstantValue()!);
            Assert.Equal(ResourceKind.ReadOnlyStorageBuffer, (ResourceKind)binding.GetField("Kind")!.GetRawConstantValue()!);
        }
        finally
        {
            ctx.Unload();
        }
    }
}
