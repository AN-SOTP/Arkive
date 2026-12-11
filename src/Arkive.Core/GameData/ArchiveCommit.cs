using System.Security.Cryptography;
using System.Text.Json;

namespace Arkive.Core.GameData;

internal static class ArchiveCommit
{
    internal static void Replace(string staged, string archive, string statePath, string state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        var pending = statePath + ".pending";
        File.WriteAllText(statePath + ".tmp", state);
        File.Move(statePath + ".tmp", pending, overwrite: true);
        File.Move(staged, archive, overwrite: true);
        File.Move(pending, statePath, overwrite: true);
    }

    // Readers must not move a writer's pending record. The next writer finishes the interrupted commit.
    internal static T? Read<T>(string archive, string statePath, bool writing, JsonSerializerOptions options,
        Func<T, string> appliedHash) where T : class
    {
        T? Load(string path)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), options)
                    ?? throw new InvalidDataException($"Empty restore record: {path}");
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (JsonException exception) { throw new InvalidDataException($"Unreadable restore record: {path}", exception); }
        }

        var pending = statePath + ".pending";
        if (File.Exists(pending) && Load(pending) is { } staged)
        {
            var hash = appliedHash(staged);
            if (hash is not { Length: 64 }) throw new InvalidDataException($"Invalid pending restore record: {pending}");
            if (File.Exists(archive) && Matches(archive, hash))
            {
                if (writing) File.Move(pending, statePath, overwrite: true);
                return staged;
            }
            if (writing) File.Delete(pending);
        }
        return File.Exists(statePath) ? Load(statePath) : null;
    }

    internal static bool Matches(string path, string? expected)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
}
