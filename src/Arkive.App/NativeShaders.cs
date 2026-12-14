using System.Collections.Concurrent;
using Vortice.D3DCompiler;

namespace Arkive.App;

internal static class NativeShaders
{
    private static readonly ConcurrentDictionary<(string Source, string Entry, string Target), Lazy<byte[]>> Programs = [];

    public static Lazy<Task> Warmup(string source, params string[] entries) => new(() => Task.Run(() =>
    {
        foreach (var entry in entries)
        {
            try { Compile(source, entry, entry.EndsWith("VS", StringComparison.Ordinal) || entry is "Overlay" or "Quad" ? "vs_5_0" : "ps_5_0"); }
            catch (Exception) { return; } // The lazy program reports compiler errors through the normal viewer fallback.
        }
    }));

    public static byte[] Compile(string source, string entry, string target = "ps_5_0") =>
        Programs.GetOrAdd((source, entry, target), static key => new(() =>
            Compiler.Compile(key.Source, key.Entry, "Arkive", key.Target).ToArray())).Value;
}
