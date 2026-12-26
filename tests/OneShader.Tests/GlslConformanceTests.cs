using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using OneShader.Glsl;
using Xunit;

namespace OneShader.Tests;

/// <summary>
/// Compiles the shaders of the Khronos WebGL conformance suite and compares with what each page
/// expects. The suite is not part of this repository: point ONESHADER_WEBGL_SUITE at its
/// <c>sdk/tests</c> folder. Only compile status is checked here.
/// </summary>
public sealed class GlslConformanceTests
{
    [Fact]
    public void SuiteShadersCompileAsExpected()
    {
        string? suite = Environment.GetEnvironmentVariable("ONESHADER_WEBGL_SUITE");
        Assert.SkipUnless(suite is not null, "ONESHADER_WEBGL_SUITE is not set");

        var failures = new StringBuilder();
        int checkedShaders = 0;
        int failed = 0;
        foreach ((string folder, int webgl) in new[] { ("conformance/glsl", 1), ("conformance2/glsl3", 2), ("conformance/ogles", 1), ("conformance2/glsl", 2) })
        {
            string root = Path.Combine(suite!, folder);
            if (!Directory.Exists(root))
            {
                continue;
            }

            string[] pages = Directory.GetFiles(root, "*.html", SearchOption.AllDirectories);
            Array.Sort(pages, StringComparer.Ordinal);
            foreach (string page in pages)
            {
                foreach (Case test in folder.EndsWith("ogles", StringComparison.Ordinal) ? Ogles(page) : Page(page))
                {
                    checkedShaders++;
                    GlslFrontResult result = GlslFrontEnd.Analyze(
                        test.Source, test.Stage, new GlslFrontOptions { WebGl2 = webgl == 2 }, TestContext.Current.CancellationToken);
                    bool success = result.Unit is not null;
                    if (success != test.Success)
                    {
                        failed++;
                        string log = success ? "accepted" : result.InfoLog.Split('\n')[0];
                        failures.Append(Path.GetRelativePath(suite!, page)).Append(" [").Append(test.Name).Append("] ")
                            .Append(test.Success ? "expected success: " : "expected failure: ").Append(log).Append('\n');
                    }
                }
            }
        }

        string? report = Environment.GetEnvironmentVariable("ONESHADER_WEBGL_REPORT");
        if (report is not null)
        {
            File.WriteAllText(report, $"checked {checkedShaders}, different {failed}\n{failures}");
        }

        Assert.True(checkedShaders > 0);
        Assert.True(failed == 0, $"{failed} of {checkedShaders} differ:\n{failures}");
    }

    private sealed record Case(string Name, string Source, ShaderStage Stage, bool Success);

    private static IEnumerable<Case> Page(string page)
    {
        string html = File.ReadAllText(page);
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(html, "<script([^>]*type=[\"']x-shader/x-(?:vertex|fragment)[\"'][^>]*)>(.*?)</script>", RegexOptions.Singleline))
        {
            Match id = Regex.Match(m.Groups[1].Value, "id=[\"']([^\"']+)[\"']");
            if (id.Success)
            {
                scripts[id.Groups[1].Value] = m.Groups[2].Value;
            }
        }

        // The expectations are object literals in the page's script.
        foreach (Match m in Regex.Matches(html, @"\{[^{}]*\b[vf]Shader(?:Id|Source|Success)\s*:[^{}]*\}"))
        {
            string entry = m.Value;
            Match link = Regex.Match(entry, @"linkSuccess\s*:\s*(true|false)");
            foreach ((string prefix, ShaderStage stage) in new[] { ("v", ShaderStage.Vertex), ("f", ShaderStage.Pixel) })
            {
                Match id = Regex.Match(entry, prefix + @"Shader(?:Id|Source)\s*:\s*(?:wtu\.getScript\()?[""']([\w-]+)[""']");
                Match success = Regex.Match(entry, prefix + @"ShaderSuccess\s*:\s*(true|false)");
                if (!id.Success || !success.Success || !scripts.TryGetValue(id.Groups[1].Value, out string? source))
                {
                    continue;
                }

                // A program that links shows that both shaders compile; a shader expected to fail
                // may also be one that compiles and fails to link.
                bool expected = success.Groups[1].Value == "true";
                if (!expected && link.Success && link.Groups[1].Value == "true")
                {
                    continue;
                }

                yield return new Case(id.Groups[1].Value, source, stage, expected);
            }
        }
    }

    private static IEnumerable<Case> Ogles(string page)
    {
        string folder = Path.GetDirectoryName(page)!;
        string html = File.ReadAllText(page);
        foreach (string test in html.Split("\"pattern\"", StringSplitOptions.None))
        {
            Match program = Regex.Match(test, "\"testProgram\"\\s*:\\s*\\{([^}]*)\\}");
            if (!program.Success)
            {
                continue;
            }

            bool compiles = !Regex.IsMatch(test, "\"compstat\"\\s*:\\s*false");
            bool links = !Regex.IsMatch(test, "\"linkstat\"\\s*:\\s*false");
            foreach ((string key, ShaderStage stage) in new[] { ("vertexShader", ShaderStage.Vertex), ("fragmentShader", ShaderStage.Pixel) })
            {
                Match file = Regex.Match(program.Groups[1].Value, "\"" + key + "\"\\s*:\\s*\"([^\"]+)\"");
                if (!file.Success)
                {
                    continue;
                }

                string path = Path.Combine(folder, file.Groups[1].Value);
                if (File.Exists(path) && compiles && links)
                {
                    yield return new Case(file.Groups[1].Value, File.ReadAllText(path), stage, true);
                }
                else if (File.Exists(path) && !compiles)
                {
                    // The other shader of a failing program is the suite's default one.
                    if (!file.Groups[1].Value.Contains("default", StringComparison.Ordinal))
                    {
                        yield return new Case(file.Groups[1].Value, File.ReadAllText(path), stage, false);
                    }
                }
            }
        }
    }
}
