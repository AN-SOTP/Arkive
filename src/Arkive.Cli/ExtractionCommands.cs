using System.Text.Json;
using Arkive.Core.Archives;
using Arkive.Core.Extraction;
using Arkive.Core.External;
using Arkive.Core.Packages;

/// <summary>
/// The export commands: each saves something the game holds (a map's layout, terrain, lights, effects, animations,
/// sounds, videos, cutscenes, or a whole zone) into a folder. They only read the game's files. Every command takes the
/// game's Packages folder first and an --out folder, prints progress on the error stream, and exits with 0 when
/// everything asked for was written, 1 when something failed or was stopped, and 2 for a wrong command line.
/// </summary>
internal static class ExtractionCommands
{
    private static readonly (string Name, string Usage, Func<ExportArguments, CancellationToken, Task<int>> Run)[] Commands =
    [
        (ZoneSceneExportCommand.Name, ZoneSceneExportCommand.Usage, ZoneSceneExportCommand.RunAsync),
        (EffectExportCommand.Name, EffectExportCommand.Usage, EffectExportCommand.RunAsync),
        (AnimationExportCommand.Name, AnimationExportCommand.Usage, AnimationExportCommand.RunAsync),
        (CharacterKitExportCommand.Name, CharacterKitExportCommand.Usage, CharacterKitExportCommand.RunAsync),
        (SoundExportCommand.Name, SoundExportCommand.Usage, SoundExportCommand.RunAsync),
        (VideoExportCommand.Name, VideoExportCommand.Usage, VideoExportCommand.RunAsync),
        (CutsceneExportCommand.Name, CutsceneExportCommand.Usage, CutsceneExportCommand.RunAsync),
        (ZoneKitExportCommand.Name, ZoneKitExportCommand.Usage, ZoneKitExportCommand.RunAsync),
    ];

    public static bool Handles(string command) => Commands.Any(item => item.Name == command);

    public static void PrintUsage()
    {
        foreach (var (_, usage, _) in Commands) Console.WriteLine("  arkive " + usage);
    }

    public static int Run(string command, string target, string[] arguments, bool json)
    {
        var run = Commands.First(item => item.Name == command).Run;
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            return run(new ExportArguments(target, arguments, json), cancellation.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"{command} was stopped. What it had finished is kept; run it again to carry on.");
            return 1;
        }
        catch (ExportUsageException exception)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or
                                              InvalidOperationException or ArgumentException or JsonException or PackageFormatException or
                                              PackageAccessException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }
}

/// <summary>A command line an export command cannot use; the message says what is wrong with it.</summary>
internal sealed class ExportUsageException(string message) : Exception(message);

/// <summary>An export command's arguments: the Packages folder, then options.</summary>
internal sealed class ExportArguments(string target, string[] arguments, bool json)
{
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private ExportGame? _game;

    /// <summary>The game's Packages folder, as given.</summary>
    public string Target { get; } = target;

    /// <summary>True when the result is to be printed as JSON and progress kept quiet.</summary>
    public bool Json { get; } = json;

    /// <summary>The game's files, opened on first use.</summary>
    public ExportGame Game => _game ??= ExportGame.Open(Target);

    /// <summary>An option's value, or null when it was not given.</summary>
    public string? Text(string option)
    {
        for (var index = 2; index < arguments.Length; index++)
        {
            if (!arguments[index].Equals(option, StringComparison.OrdinalIgnoreCase)) continue;
            if (index + 1 >= arguments.Length || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ExportUsageException($"{option} needs a value.");
            return arguments[index + 1];
        }
        return null;
    }

    /// <summary>Every value of an option that may be given several times; each value may also list several, separated by commas.</summary>
    public IReadOnlyList<string> Texts(string option)
    {
        var values = new List<string>();
        for (var index = 2; index < arguments.Length; index++)
        {
            if (!arguments[index].Equals(option, StringComparison.OrdinalIgnoreCase)) continue;
            if (index + 1 >= arguments.Length || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ExportUsageException($"{option} needs a value.");
            values.AddRange(arguments[index + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        return values;
    }

    public bool Flag(string option) => arguments.Skip(2).Contains(option, StringComparer.OrdinalIgnoreCase);

    public string Required(string option) => Text(option) ?? throw new ExportUsageException($"{option} is required.");

    /// <summary>The folder to export into (--out), made if it is not there.</summary>
    public string OutputFolder()
    {
        var folder = Path.GetFullPath(Required("--out"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    public int? Number(string option) =>
        Text(option) is not { } text ? null
        : int.TryParse(text, out var value) ? value
        : throw new ExportUsageException($"{option} needs a whole number, not '{text}'.");

    public long[] Numbers(string option) =>
        Texts(option).Select(text => long.TryParse(text, out var value) ? value : throw new ExportUsageException($"{option} needs whole numbers, not '{text}'.")).ToArray();

    /// <summary>One of a few words (--textures dds|png|tga), or the first of them when the option was not given.</summary>
    public string Choice(string option, params string[] choices)
    {
        var text = Text(option);
        if (text is null) return choices[0];
        return choices.FirstOrDefault(choice => choice.Equals(text, StringComparison.OrdinalIgnoreCase))
               ?? throw new ExportUsageException($"{option} must be one of: {string.Join(", ", choices)}.");
    }

    public ExportTextureFormat TextureFormat(string option = "--textures") => Choice(option, "dds", "png", "tga") switch
    {
        "png" => ExportTextureFormat.Png,
        "tga" => ExportTextureFormat.Tga,
        _ => ExportTextureFormat.Dds,
    };

    /// <summary>Progress lines on the error stream; nothing with --json.</summary>
    public IProgress<ExportProgress>? Progress()
    {
        if (Json) return null;
        var last = string.Empty;
        return new InlineProgress<ExportProgress>(update =>
        {
            var line = update.Total > 0 ? $"[{update.Stage} {update.Done:N0}/{update.Total:N0}] {update.Item}" : $"[{update.Stage}] {update.Item}";
            if (line == last) return;
            last = line;
            Console.Error.WriteLine(line);
        });
    }

    public void WriteJson<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, Indented));

    /// <summary>
    /// The usual ending of an export command: what was written and what was left out, as text or JSON, and the exit
    /// code (1 when anything failed).
    /// </summary>
    public int Finish(string what, ExportManifest manifest, int failures, IReadOnlyList<string>? notes = null)
    {
        manifest.Save();
        var files = manifest.Files;
        var skipped = manifest.Skipped;
        if (Json)
        {
            WriteJson(new
            {
                export = what,
                folder = manifest.Root,
                files = files.Count,
                bytes = files.Sum(file => file.Bytes),
                failures,
                skipped,
                notes = notes ?? [],
                manifest = Path.Combine(manifest.Root, ExportManifest.FileName),
            });
        }
        else
        {
            Console.WriteLine($"{what}: {files.Count:N0} file(s), {files.Sum(file => file.Bytes) / (1024d * 1024):N1} MB in {manifest.Root}");
            foreach (var note in notes ?? []) Console.WriteLine("  " + note);
            if (skipped.Count > 0)
            {
                Console.WriteLine($"  Left out: {skipped.Count:N0} (each with its reason in {ExportManifest.FileName})");
                foreach (var item in skipped.Take(12)) Console.WriteLine($"    {item.What}: {item.Reason}");
                if (skipped.Count > 12) Console.WriteLine($"    … and {skipped.Count - 12:N0} more");
            }
            if (failures > 0) Console.Error.WriteLine($"{failures:N0} part(s) failed.");
        }
        return failures > 0 ? 1 : 0;
    }
}
