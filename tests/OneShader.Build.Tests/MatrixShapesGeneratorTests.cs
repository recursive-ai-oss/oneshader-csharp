using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using OneShader.Reflection;
using Xunit;

namespace OneShader.Build.Tests;

/// <summary>
/// Matrices with one row or one column are scalars and vectors in memory. The generated C# struct puts them where reflection says,
/// and the matrix property keeps C# element (i, j) equal to HLSL <c>M[i][j]</c> whichever way the matrix is packed.
/// </summary>
public class MatrixShapesGeneratorTests
{
    private static ShaderReflection Reflect(string source, bool sixteen = false)
    {
        var r = ShaderCompiler.Compile(source, "Shaders/MatrixShapes.hlsl", new CompileOptions { Targets = [CompileTarget.SpirV], Enable16BitTypes = sixteen }, TestContext.Current.CancellationToken);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        return r.Reflection!;
    }

    private static (List<(string Name, string Text)> Sources, string[] Errors) Generate(ShaderReflection reflection)
    {
        string text = ReflectionFormat.Write(reflection);
        var (sources, diagnostics) = Harness.Generate(("obj/oneshader/Shaders/MatrixShapes.hlsl.oneshader", text));
        return (sources, diagnostics.Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).ToArray());
    }

    [Fact]
    public void OneRowAndOneColumnMembersSitAtTheirReflectedOffsetsAndKeepElementSemantics()
    {
        string source = File.ReadAllText(Path.Combine(Harness.RepoRoot, "corpus", "types", "matrix_shapes.hlsl"));
        var reflection = Reflect(source);
        var (sources, errors) = Generate(reflection);
        Assert.Empty(errors);
        var asm = Harness.Compile([Assert.Single(sources).Text], out var ctx);
        try
        {
            foreach (string name in new[] { "CbRows", "CbColumns" })
            {
                var layout = reflection.Resources.Single(r => r.Name == name).Layout!;
                var type = FindType(asm, name);
                Assert.Equal((int)layout.Size, Marshal.SizeOf(type));
                Assert.Equal(layout.Size, (uint)type.GetField("Size")!.GetRawConstantValue()!);

                object boxed = Activator.CreateInstance(type)!;
                var expected = new byte[layout.Size];
                float serial = 1;
                foreach (var m in layout.Members)
                {
                    if (m.Type.Kind == ReflectedTypeKind.Scalar)
                    {
                        Assert.Equal((int)m.Offset, (int)Marshal.OffsetOf(type, m.Name));
                        continue;
                    }

                    Assert.Equal(ReflectedTypeKind.Matrix, m.Type.Kind);
                    var t = m.Type;
                    var value = default(Matrix4x4);
                    var elements = new float[4, 4];
                    for (int i = 0; i < t.Rows; i++)
                    {
                        for (int j = 0; j < t.Columns; j++)
                        {
                            elements[i, j] = serial++;

                            // The element's byte: stored lines are columns for ColumnMajor, rows for RowMajor.
                            uint at = t.Packing == OneShader.Types.MatrixPacking.ColumnMajor
                                ? m.Offset + ((uint)j * t.MatrixStride) + ((uint)i * 4)
                                : m.Offset + ((uint)i * t.MatrixStride) + ((uint)j * 4);
                            BitConverter.TryWriteBytes(expected.AsSpan((int)at), elements[i, j]);
                        }
                    }

                    value.M11 = elements[0, 0]; value.M12 = elements[0, 1]; value.M13 = elements[0, 2]; value.M14 = elements[0, 3];
                    value.M21 = elements[1, 0]; value.M22 = elements[1, 1]; value.M23 = elements[1, 2]; value.M24 = elements[1, 3];
                    value.M31 = elements[2, 0]; value.M32 = elements[2, 1]; value.M33 = elements[2, 2]; value.M34 = elements[2, 3];
                    value.M41 = elements[3, 0]; value.M42 = elements[3, 1]; value.M43 = elements[3, 2]; value.M44 = elements[3, 3];
                    var property = type.GetProperty(m.Name) ?? throw new InvalidOperationException("no property " + m.Name);
                    property.SetValue(boxed, value);
                    Assert.Equal(value, (Matrix4x4)property.GetValue(boxed)!);
                }

                var actual = new byte[layout.Size];
                IntPtr p = Marshal.AllocHGlobal(actual.Length);
                try
                {
                    Marshal.StructureToPtr(boxed, p, false);
                    Marshal.Copy(p, actual, 0, actual.Length);
                }
                finally
                {
                    Marshal.FreeHGlobal(p);
                }

                Assert.Equal(Convert.ToHexString(expected), Convert.ToHexString(actual));
            }
        }
        finally
        {
            ctx.Unload();
        }
    }

    private static Type FindType(System.Reflection.Assembly asm, string name) =>
        asm.GetTypes().First(t => t.Name == name);

    [Fact]
    public void MatricesOfSixteenBitElementsAreRefusedWithAnExplanation()
    {
        const string source = """
            cbuffer C : register(b0) { half2x2 M; };
            RWStructuredBuffer<float> Out : register(u1);
            [shader("compute")] [numthreads(1, 1, 1)] void CSMain(uint3 id : SV_DispatchThreadID) { Out[id.x] = M[0][0]; }
            """;
        var reflection = Reflect(source, sixteen: true);
        var (_, errors) = Generate(reflection);
        string message = Assert.Single(errors);
        Assert.Contains("16-bit", message, StringComparison.Ordinal);
        Assert.Contains("split", message, StringComparison.Ordinal);

        // Without 16-bit types half is a 4-byte float, and the matrix is generated as before.
        var plain = Reflect(source, sixteen: false);
        var (sources, plainErrors) = Generate(plain);
        Assert.Empty(plainErrors);
        Assert.Single(sources);
    }
}
