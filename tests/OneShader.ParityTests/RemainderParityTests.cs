using System;
using System.Linq;
using Xunit;

namespace OneShader.ParityTests;

/// <summary>
/// Truncating remainders on the device: the reference compiler's binary, ours with the optimizer off and ours with it on
/// must return the same words, and those words must equal the CPU's truncating result. The raw values are printed so a
/// driver that disagrees with the SPIR-V (OpSRem) shows up as numbers, not only as a failed comparison.
/// </summary>
public class RemainderParityTests(Xunit.ITestOutputHelper output)
{
    [Fact]
    public void RemaindersTruncateInEveryBuild()
    {
        ToolGate.RequireDxc();
        var ctx = Gpu.RequireOrSkip();
        var model = Corpus.Load("rem_negative");
        var data = CaseData.Build(model);
        var cpu = CpuReferences.Compute("rem_negative", model, data);
        var runs = new (string Name, ParityCompiler Compiler)[]
        {
            ("reference", ParityCompilers.Reference),
            ("oneshader optimize=false", OneShaderCompiler.Create("oneshader (optimizer off)", false)),
            ("oneshader optimize=true", OneShaderCompiler.Create("oneshader (optimizer on)", true)),
        };
        output.WriteLine("device: " + ctx.DeviceName);
        var failures = new System.Collections.Generic.List<string>();
        foreach (var (name, compiler) in runs)
        {
            string source = System.IO.Path.Combine(Tools.CorpusDir, model.Shader);
            byte[] spirv = compiler.Compile(new ShaderRequest(source, "CSMain", ShaderStage.Compute, model.Defines));
            string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rem-{name.Replace(' ', '_')}.spv");
            System.IO.File.WriteAllBytes(file, spirv);
            if (Tools.SpirvVal is not null)
            {
                var (code, text) = Tools.Run(Tools.SpirvVal, ["--target-env", "vulkan1.2", file]);
                output.WriteLine($"{name}: spirv-val exit {code} {text}");
                Assert.Equal(0, code);
            }

            var run = Parity.Run(ctx, model, data, compiler);
            Assert.Empty(run.ValidationMessages);
            foreach (var e in cpu)
            {
                byte[] got = run.Get(e.Key).Bytes;
                int[] words = Enumerable.Range(0, got.Length / 4).Select(i => BitConverter.ToInt32(got, i * 4)).ToArray();
                output.WriteLine($"{name} {e.Key}: {string.Join(" ", words)}");
                if (name == "reference")
                {
                    int[] want = Enumerable.Range(0, e.Bytes.Length / 4).Select(i => BitConverter.ToInt32(e.Bytes, i * 4)).ToArray();
                    output.WriteLine($"cpu {e.Key}: {string.Join(" ", want)}");
                }

                if (!e.Bytes.AsSpan().SequenceEqual(got))
                {
                    failures.Add($"{name}: {e.Key} differs from the CPU's truncating remainders");
                }
            }
        }

        // The same device-scoped entry as the corpus runs: skipped on the listed driver, and a pass there asks for the entry to go.
        KnownGaps.Check("rem_negative", () => Assert.True(failures.Count == 0, string.Join("\n", failures)));
    }
}
