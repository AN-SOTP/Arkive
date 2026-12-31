using System.Globalization;
using System.Text.RegularExpressions;
using Arkive.Core.Physics;

namespace Arkive.Core.Proportions;

/// <summary>
/// The slider settings a Simple upscale mod was made with, so it can be reopened in the proportion editor. EveryOutfit
/// marks a body-wide mod (Apply preset to every outfit of its body), which is saved again over every outfit of its body.
/// MatchPhysics fits the body's collision shapes (what hair, skirts and capes rest on) to the new shape too.
/// </summary>
public sealed record BodyProportionModSettings(
    BodyProfile Profile,
    IReadOnlyDictionary<string, double> Settings,
    BodyProportionFollow Follow,
    bool EveryOutfit = false,
    bool MatchPhysics = false)
{
    public BodyMotionSettings Motion { get; init; } = new();
    // A motion-only overlay has no mesh assets. Remember which outfit to open.
    public string? MotionOutfit { get; init; }
}

/// <summary>
/// Stores a Simple upscale mod's settings in its tags ("upscale:body=female-warrior", "upscale:chest=25",
/// "upscale:follow=clothing+hair", "upscale:scope=every-outfit", "upscale:physics=match"), which travel with the .arkive file, and reads them back. Mods made before the tags
/// existed are read from the description Arkive wrote for them ("Body proportions for Female Warrior: Chest size +25%, …").
/// </summary>
public static partial class BodyProportionModTags
{
    private const string Prefix = "upscale:";

    /// <summary>
    /// The description of a Simple upscale mod: the changed sliders, what follows the body and its pieces (only a count
    /// past 20, since a mod's description holds at most 8,000 characters and body-wide mods have hundreds of pieces).
    /// </summary>
    public static string Description(BodyProportionModSettings settings, IReadOnlyList<string> pieceNames)
    {
        var changes = settings.Profile.Zones
            .Where(zone => settings.Settings.TryGetValue(zone.Id, out var value) && value != 0)
            .Select(zone => $"{zone.Label} {settings.Settings[zone.Id].ToString("+0;-0", CultureInfo.InvariantCulture)}%");
        var outfits = pieceNames.Select(name => BodyProfiles.OutfitStem(name) ?? name).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var shape = string.Join(", ", changes);
        return $"Body proportions for {settings.Profile.DisplayName}: {(shape.Length == 0 ? "original shape" : shape)}" +
               (settings.Motion.Changed ? $"; shared springs: breast {settings.Motion.Chest}% / stiffness {settings.Motion.ChestStiffness}%, hips {settings.Motion.Hips}% / stiffness {settings.Motion.HipsStiffness}% / damping {settings.Motion.HipsDamping}%" : "") +
               (settings.Motion.Helpers ? $"; belly motion {settings.Motion.Belly}%, thigh motion {settings.Motion.Thighs}% on compatible pieces" : "") +
               (settings.Follow.LooseClothing ? "; loose clothing follows the body" : "") +
               (settings.Follow.Hair ? "; hair follows the body" : "") +
               (settings.MatchPhysics ? "; physics match the new shape" : "") +
               (pieceNames.Count <= 20
                   ? $". Pieces: {string.Join(", ", pieceNames)}."
                   : $". {pieceNames.Count.ToString("N0", CultureInfo.InvariantCulture)} pieces of {outfits.ToString("N0", CultureInfo.InvariantCulture)} outfits.");
    }

    public static IReadOnlyList<string> Write(BodyProportionModSettings settings)
    {
        var follow = string.Join('+', new[] { settings.Follow.LooseClothing ? "clothing" : null, settings.Follow.Hair ? "hair" : null }
            .OfType<string>().DefaultIfEmpty("none"));
        var changes = settings.Profile.Zones
            .Where(zone => settings.Settings.TryGetValue(zone.Id, out var value) && Math.Abs(value) > 1e-6)
            .Select(zone => (zone.Id, Value: settings.Settings[zone.Id].ToString("0.##", CultureInfo.InvariantCulture))).ToArray();
        // Keep the readable legacy tags for typical edits. Dense presets would exceed
        // the file format's 32 tags: store short blocks of values in a stable, named order.
        var shapeTags = changes.Length <= 24
            ? changes.Select(change => $"{Prefix}{change.Id}={change.Value}")
            : PackedZones.Chunk(4).Select((ids, i) => $"{Prefix}z{i}=" +
                string.Join(':', ids.Select(id => changes.FirstOrDefault(change => change.Id == id).Value ?? "0")));
        return [
            $"{Prefix}body={settings.Profile.Id}",
            $"{Prefix}follow={follow}",
            .. settings.EveryOutfit ? [$"{Prefix}scope=every-outfit"] : Array.Empty<string>(),
            .. settings.MatchPhysics ? [$"{Prefix}physics=match"] : Array.Empty<string>(),
            .. settings.Motion.Changed ? [$"{Prefix}motion={settings.Motion.Chest}:{settings.Motion.Hips}"] : Array.Empty<string>(),
            .. settings.Motion.Changed ? [$"{Prefix}tuning={settings.Motion.ChestStiffness}:{settings.Motion.HipsStiffness}:{settings.Motion.HipsDamping}"] : Array.Empty<string>(),
            .. settings.MotionOutfit is { } outfit ? [$"{Prefix}outfit={outfit}"] : Array.Empty<string>(),
            .. settings.Motion.Helpers ? [$"{Prefix}secondary={settings.Motion.Belly}:{settings.Motion.Thighs}"] : Array.Empty<string>(),
            .. shapeTags,
        ];
    }

    private static readonly string[] PackedZones = [
        "neck", "shoulders", "upperArms", "forearms", "chest", "chestWidth", "chestProjection", "chestHeight",
        "chestLift", "chestSpacing", "chestSag", "waist", "waistWidth", "waistDepth", "belly", "hips", "buttocks",
        "buttocksWidth", "buttocksProjection", "buttocksHeight", "buttocksLift", "buttocksSag", "thighs", "thighWidth",
        "thighDepth", "calves", "bellyUpper", "bellyLower", "flanks", "hipCurve", "buttocksLower", "innerThigh",
        "outerThigh", "frontThigh", "bellyFat", "thighFat"
    ];

    /// <summary>The mod's other tags, without its upscale settings.</summary>
    public static IReadOnlyList<string> Others(IReadOnlyList<string>? tags) =>
        (tags ?? []).Where(tag => !tag.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).ToArray();

    /// <summary>
    /// The settings of a Simple upscale mod, or null for any other mod. Body-wide mods saved before the scope tag
    /// existed are known by the name Arkive gave them ("preset 1 · every Female Warrior outfit").
    /// </summary>
    public static BodyProportionModSettings? Read(IReadOnlyList<string>? tags, string? description, string? name)
    {
        var settings = Read(tags, description);
        return settings is { EveryOutfit: false, Profile.IsNpc: false } && name is not null &&
               name.EndsWith($"every {settings.Profile.DisplayName} outfit", StringComparison.OrdinalIgnoreCase)
            ? settings with { EveryOutfit = true }
            : settings;
    }

    /// <summary>The settings of a Simple upscale mod, or null for any other mod.</summary>
    public static BodyProportionModSettings? Read(IReadOnlyList<string>? tags, string? description)
    {
        var values = (tags ?? []).Where(tag => tag.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            .Select(tag => tag[Prefix.Length..].Split('=', 2))
            .Where(pair => pair.Length == 2)
            .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.OrdinalIgnoreCase);
        if (values.TryGetValue("body", out var bodyId) && BodyProfiles.All.FirstOrDefault(profile => profile.Id == bodyId) is { } body)
        {
            var follow = values.GetValueOrDefault("follow", "clothing+hair").Split('+');
            for (int i = 0; i < PackedZones.Length; i += 4)
            {
                if (!values.TryGetValue($"z{i / 4}", out var block)) continue;
                var parts = block.Split(':');
                for (int j = 0; j < Math.Min(4, parts.Length) && i + j < PackedZones.Length; j++)
                    if (parts[j] != "0") values.TryAdd(PackedZones[i + j], parts[j]);
            }
            var settings = body.Zones
                .Where(zone => values.TryGetValue(zone.Id, out var text) &&
                               double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                .ToDictionary(zone => zone.Id, zone => double.Parse(values[zone.Id], CultureInfo.InvariantCulture), StringComparer.Ordinal);
            var motion = new BodyMotionSettings();
            if (values.TryGetValue("motion", out var pair) && pair.Split(':') is [var chest, var hips] &&
                int.TryParse(chest, out var c) && int.TryParse(hips, out var h) &&
                new BodyMotionSettings(c, h) is { Valid: true } saved)
                motion = saved;
            if (values.TryGetValue("tuning", out var tuning) && tuning.Split(':') is [var cs, var hs, var hd] &&
                int.TryParse(cs, out var a) && int.TryParse(hs, out var b) && int.TryParse(hd, out var d) &&
                (motion with { ChestStiffness = a, HipsStiffness = b, HipsDamping = d }) is { Valid: true } tuned)
                motion = tuned;
            if (values.TryGetValue("secondary", out var secondary) && secondary.Split(':') is [var belly, var thighs] &&
                int.TryParse(belly, out var bellyValue) && int.TryParse(thighs, out var thighValue) &&
                (motion with { Belly = bellyValue, Thighs = thighValue }) is { Valid: true } independent)
                motion = independent;
            return new BodyProportionModSettings(body, settings,
                new BodyProportionFollow(follow.Contains("clothing", StringComparer.OrdinalIgnoreCase), follow.Contains("hair", StringComparer.OrdinalIgnoreCase)),
                values.GetValueOrDefault("scope")?.Equals("every-outfit", StringComparison.OrdinalIgnoreCase) == true,
                values.GetValueOrDefault("physics")?.Equals("match", StringComparison.OrdinalIgnoreCase) == true)
                { Motion = motion, MotionOutfit = motion.Changed ? values.GetValueOrDefault("outfit") : null };
        }
        return description is null ? null : ReadDescription(description);
    }

    private static BodyProportionModSettings? ReadDescription(string description)
    {
        var match = Description().Match(description);
        if (!match.Success || BodyProfiles.All.FirstOrDefault(profile =>
                profile.DisplayName.Equals(match.Groups["body"].Value, StringComparison.OrdinalIgnoreCase)) is not { } body)
            return null;
        var settings = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var part in match.Groups["changes"].Value.Split(", ", StringSplitOptions.RemoveEmptyEntries))
        {
            var change = Change().Match(part.Trim());
            if (change.Success && body.Zones.FirstOrDefault(zone => zone.Label.Equals(change.Groups["label"].Value, StringComparison.OrdinalIgnoreCase)) is { } zone)
                settings[zone.Id] = double.Parse(change.Groups["value"].Value, CultureInfo.InvariantCulture);
        }
        var rest = match.Groups["rest"].Value;
        return settings.Count == 0 ? null : new BodyProportionModSettings(body, settings, new BodyProportionFollow(
            rest.Contains("loose clothing follows the body", StringComparison.OrdinalIgnoreCase),
            rest.Contains("hair follows the body", StringComparison.OrdinalIgnoreCase)));
    }

    [GeneratedRegex(@"^Body proportions for (?<body>[^:]+): (?<changes>[^;.]*)(?<rest>[^.]*)\.")]
    private static partial Regex Description();

    [GeneratedRegex(@"^(?<label>.+) (?<value>[+-]\d+(?:\.\d+)?)%$")]
    private static partial Regex Change();
}
