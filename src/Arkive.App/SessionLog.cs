using System.IO;
using System.Text;
using Arkive.Core.External;

namespace Arkive.App;

internal sealed class SessionLog
{
    private readonly object _sync = new();

    public static SessionLog? Current { get; private set; }

    /// <summary>The data-folder subfolder logs go to; a measuring run uses its own so real session logs stay clean.</summary>
    public static string FolderName { get; set; } = "logs";

    public SessionLog()
    {
        var root = ArkiveRuntimePaths.ResolveDataRoot();
        var directory = Path.Combine(root, FolderName);
        Directory.CreateDirectory(directory);
        FilePath = Path.Combine(directory, $"arkive-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.log");
        using var stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write);
        Current = this;
    }

    public string FilePath { get; }

    public string Write(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
        lock (_sync)
        {
            File.AppendAllText(FilePath, line + Environment.NewLine, Encoding.UTF8);
        }

        return line;
    }

    /// <summary>Logs an unhandled exception and returns the log file it went to, or null when it could not be written.</summary>
    public static string? WriteUnhandled(string source, Exception exception)
    {
        try
        {
            var message = $"Unhandled application exception ({source}): {exception}";
            if (Current is not null)
            {
                Current.Write(message);
                return Current.FilePath;
            }

            var root = ArkiveRuntimePaths.ResolveDataRoot();
            var directory = Path.Combine(root, FolderName);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"arkive-crash-{DateTime.Now:yyyyMMdd-HHmmssfff}.log");
            File.WriteAllText(
                path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return path;
        }
        catch
        {
            // Crash logging must never mask the original exception.
            return null;
        }
    }
}
