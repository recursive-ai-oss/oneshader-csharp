using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace OneShader.ParityTests;

/// <summary>
/// The list in <c>corpus/known-gaps.txt</c>: cases and probes the compiler does not pass yet. A listed entry that
/// fails is skipped with its reason; a listed entry that passes fails, asking for the line to be removed.
/// An entry may be scoped to one GPU and driver (<c>NAME [device=TEXT driver=TEXT]: reason</c>): it then applies only on a device
/// whose name contains the device text and whose driver version text contains the driver text; elsewhere the case runs as usual.
/// </summary>
public static class KnownGaps
{
    /// <summary>One line of the file.</summary>
    public sealed record Entry(string Name, string Reason, string? Device, string? Driver)
    {
        /// <summary>True when the entry has no device or driver scope.</summary>
        public bool IsUnscoped => Device is null && Driver is null;

        /// <summary>True when the entry applies on the given device (case-sensitive substring tests; a missing scope part matches anything).</summary>
        public bool Applies(string? deviceName, string? driverInfo) =>
            (Device is null || (deviceName?.Contains(Device, StringComparison.Ordinal) ?? false))
            && (Driver is null || (driverInfo?.Contains(Driver, StringComparison.Ordinal) ?? false));
    }

    /// <summary>Every entry in file order.</summary>
    public static IReadOnlyList<Entry> All { get; } = Parse(File.ReadAllLines(Path.Combine(Tools.CorpusDir, "known-gaps.txt")));

    /// <summary>Unscoped entries, name to reason. Scoped entries apply only to the Vulkan device named in them, so they are not listed here.</summary>
    public static IReadOnlyDictionary<string, string> Entries { get; } = All.Where(e => e.IsUnscoped).ToDictionary(e => e.Name, e => e.Reason, StringComparer.Ordinal);

    /// <summary>Parses the file's lines: <c>NAME: reason</c> or <c>NAME [device=TEXT driver=TEXT]: reason</c>.</summary>
    public static List<Entry> Parse(IEnumerable<string> lines)
    {
        var list = new List<Entry>();
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }
            int colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0)
            {
                throw new FormatException($"known-gaps.txt: '{line}' is not 'NAME: reason'");
            }
            string head = line[..colon];
            string reason = line[(colon + 2)..];
            string name = head;
            string? device = null, driver = null;
            int open = head.IndexOf(" [", StringComparison.Ordinal);
            if (open >= 0)
            {
                if (!head.EndsWith(']'))
                {
                    throw new FormatException($"known-gaps.txt: '{line}' has an unclosed scope");
                }
                name = head[..open];
                string scope = head[(open + 2)..^1];
                int d = scope.IndexOf("device=", StringComparison.Ordinal);
                int v = scope.IndexOf("driver=", StringComparison.Ordinal);
                if (d < 0 && v < 0)
                {
                    throw new FormatException($"known-gaps.txt: '{line}' has a scope without device= or driver=");
                }
                // The texts may contain spaces, so each runs to the start of the other key.
                if (d >= 0)
                {
                    device = scope[(d + 7)..(v > d ? v : scope.Length)].Trim();
                }
                if (v >= 0)
                {
                    driver = scope[(v + 7)..(d > v ? d : scope.Length)].Trim();
                }
            }
            list.Add(new Entry(name, reason, device, driver));
        }
        return list;
    }

    /// <summary>The entry for <paramref name="name"/> that applies on this device (a scoped entry wins over an unscoped one), or null.</summary>
    public static Entry? Find(IEnumerable<Entry> entries, string name, string? deviceName, string? driverInfo) =>
        entries.Where(e => e.Name == name && e.Applies(deviceName, driverInfo)).OrderBy(e => e.IsUnscoped ? 1 : 0).FirstOrDefault();

    /// <summary>
    /// Runs <paramref name="check"/> (an assertion about the compiler under test). For a listed name a failure becomes a skip
    /// and a pass becomes a failure. Do any tool or device gating before calling, since a skip raised inside would count as a gap.
    /// </summary>
    public static void Check(string name, Action check) => Check(name, true, check);

    /// <summary>True when a device-scoped entry for <paramref name="name"/> applies on the current device: a driver bug rather than a compiler gap.</summary>
    public static bool IsDriverBug(string name)
    {
        var ctx = Gpu.Context;
        var entry = Find(All, name, ctx?.DeviceName, ctx?.DriverInfo);
        return entry is { IsUnscoped: false };
    }

    /// <summary>As <see cref="Check(string, Action)"/>, but the entry is only consulted when <paramref name="honorEntry"/> is true; otherwise the check just runs.</summary>
    public static void Check(string name, bool honorEntry, Action check)
    {
        var ctx = Gpu.Context;
        var entry = honorEntry ? Find(All, name, ctx?.DeviceName, ctx?.DriverInfo) : null;
        if (entry is null)
        {
            check();
            return;
        }
        try
        {
            check();
        }
        catch (Exception)
        {
            Assert.Skip($"known gap: {entry.Reason}");
            return;
        }
        Assert.Fail($"{name} is listed in corpus/known-gaps.txt but now passes: remove it from known-gaps.txt");
    }
}

public class KnownGapsTests
{
    [Fact]
    public void EveryEntryNamesACaseOrProbe()
    {
        var names = Corpus.CaseNames.Concat(Corpus.ProbePaths.Select(p => Path.GetFileName(p))).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in KnownGaps.All)
        {
            Assert.True(names.Contains(entry.Name), $"known-gaps.txt lists '{entry.Name}', which is not a case or probe");
        }
    }

    [Fact]
    public void ScopedEntriesParseAndMatchOnlyTheirDevice()
    {
        var all = KnownGaps.Parse(
        [
            "# comment",
            "plain: broken everywhere",
            "rem [device=RTX 4070 driver=595.99.02]: driver bug",
            "drv_only [driver=1.2.3]: one driver",
        ]);
        Assert.Equal(3, all.Count);
        Assert.True(all[0].IsUnscoped);
        Assert.Equal(("rem", "RTX 4070", "595.99.02", "driver bug"), (all[1].Name, all[1].Device, all[1].Driver, all[1].Reason));
        Assert.Equal((null, "1.2.3"), (all[2].Device, all[2].Driver));

        Assert.Equal("driver bug", KnownGaps.Find(all, "rem", "NVIDIA GeForce RTX 4070", "595.99.02")!.Reason);
        Assert.Null(KnownGaps.Find(all, "rem", "NVIDIA GeForce RTX 4070", "590.00.00"));
        Assert.Null(KnownGaps.Find(all, "rem", "llvmpipe (LLVM 20.1.2, 256 bits)", "Mesa 25.0"));
        Assert.Null(KnownGaps.Find(all, "rem", null, null));
        Assert.NotNull(KnownGaps.Find(all, "drv_only", "anything", "1.2.3.4"));
        Assert.Equal("broken everywhere", KnownGaps.Find(all, "plain", null, null)!.Reason);
        Assert.Throws<FormatException>(() => KnownGaps.Parse(["x [device=a: reason"]));
        Assert.Throws<FormatException>(() => KnownGaps.Parse(["x [what=a]: reason"]));
    }

    [Fact]
    public void TheRemainderEntryIsScopedToTheNvidiaDriver()
    {
        var es = KnownGaps.All.Where(x => x.Name == "rem_negative").ToList();
        Assert.All(es, e => Assert.False(e.IsUnscoped));
        Assert.NotNull(KnownGaps.Find(es, "rem_negative", "NVIDIA GeForce RTX 4070", "595.99.02"));
        Assert.NotNull(KnownGaps.Find(es, "rem_negative", "NVIDIA GeForce RTX 4070", "620.73.04"));
        Assert.Null(KnownGaps.Find(es, "rem_negative", "AMD Ryzen 9 7950X3D 16-Core Processor (RADV RAPHAEL_MENDOCINO)", "Mesa 25.0.7"));
        Assert.Null(KnownGaps.Find(es, "rem_negative", "NVIDIA GeForce RTX 4070", "590.00.00"));
    }
}
