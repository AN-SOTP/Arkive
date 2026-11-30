using Arkive.Core.Mods;
using Arkive.Core.Textures;

namespace Arkive.Core.Outfits;

/// <summary>
/// The pictures an artist's painting tool exports for one material: base colour, normal, roughness, metallic, ambient
/// occlusion and opacity. Any may be missing.
/// </summary>
public sealed record OutfitTextureSetSource(
    string? BaseColour, string? Normal, string? Roughness, string? Metallic, string? Occlusion, string? Opacity)
{
    /// <summary>The normal map is OpenGL style (green up, as Blender bakes); the game's are DirectX style (green down).</summary>
    public bool NormalIsOpenGl { get; init; }

    /// <summary>
    /// How much the ambient occlusion darkens the colour picture, 0 to 1. Many outfit materials ignore the occlusion
    /// channel of their combined picture, so without this the creases an artist baked would not show at all.
    /// </summary>
    public double OcclusionInColour { get; init; } = 0.5;

    public bool Any => new[] { BaseColour, Normal, Roughness, Metallic, Occlusion, Opacity }.Any(path => !string.IsNullOrWhiteSpace(path));
}

/// <summary>Which of an outfit material's pictures a mod has, by what each one holds.</summary>
/// <param name="Colour">Base colour with the cut-out in its alpha (name_d).</param>
/// <param name="Normal">Normal map (name_n).</param>
/// <param name="Combined">Occlusion, roughness and metallic in red, green and blue (name_orm).</param>
/// <param name="DyeMask">Where dyes tint the outfit; black is nowhere (name_cm).</param>
public sealed record OutfitTextureSetTargets(string? Colour, string? Normal, string? Combined, string? DyeMask)
{
    /// <summary>The game's suffixes for the pictures of its physically based outfit materials.</summary>
    public static readonly IReadOnlyList<string> Suffixes = ["_d", "_n", "_orm", "_cm"];

    /// <summary>The name the set's pictures share: pc_wr_av_197_dress for pc_wr_av_197_dress_orm; null for another kind of picture.</summary>
    public static string? Stem(string picture) =>
        Suffixes.FirstOrDefault(suffix => picture.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) is { } found ? picture[..^found.Length] : null;

    /// <summary>The set a picture belongs to among <paramref name="pictures"/>, or null when the picture is not one of a set.</summary>
    public static OutfitTextureSetTargets? For(string picture, IEnumerable<string> pictures)
    {
        if (Stem(picture) is not { } stem) return null;
        var names = pictures.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? Named(string suffix) => names.FirstOrDefault(name => name.Equals(stem + suffix, StringComparison.OrdinalIgnoreCase));
        return new OutfitTextureSetTargets(Named("_d"), Named("_n"), Named("_orm"), Named("_cm"));
    }
}

/// <summary>What importing a texture set wrote: the pictures by name, how much the normal map was softened, and notes for the artist.</summary>
public sealed record OutfitTextureSetResult(IReadOnlyList<string> Written, double NormalSoftening, IReadOnlyList<string> Notes);

/// <summary>
/// Turns a painting tool's texture set into the pictures an outfit material of the game's physically based kind draws:
/// the colour picture (base colour, darkened a little by the occlusion, opacity in its alpha), the normal map in the
/// game's DirectX style, the combined picture (occlusion in red, roughness in green, metallic in blue) and a black dye
/// mask, so dyes leave the artist's colours alone.
/// </summary>
public static class OutfitTextureSet
{
    private static readonly (string Role, string[] Names)[] FileNames =
    [
        ("BaseColour", ["basecolor", "base_color", "basecolour", "albedo", "diffuse", "color", "colour", "col", "diff"]),
        ("Normal", ["normal", "normalgl", "normaldx", "normal_opengl", "normal_directx", "nrm", "nor"]),
        ("Roughness", ["roughness", "rough"]),
        ("Metallic", ["metallic", "metalness", "metal"]),
        ("Occlusion", ["ambientocclusion", "ambient_occlusion", "occlusion", "ao"]),
        ("Opacity", ["opacity", "alpha", "mask"]),
    ];

    /// <summary>
    /// The set's other files in <paramref name="file"/>'s folder, found by the usual endings (name_BaseColor.png,
    /// name_Normal.png, ...). The file itself fills the role its own ending names, base colour when it names none.
    /// </summary>
    public static OutfitTextureSetSource Detect(string file)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
        var name = Path.GetFileNameWithoutExtension(file);
        static string? RoleOf(string name, out string stem)
        {
            foreach (var (role, names) in FileNames)
                foreach (var ending in names.OrderByDescending(item => item.Length))
                    if (name.EndsWith(ending, StringComparison.OrdinalIgnoreCase) && name.Length > ending.Length &&
                        name[^(ending.Length + 1)] is '_' or '-' or '.' or ' ')
                    {
                        stem = name[..^(ending.Length + 1)];
                        return role;
                    }
            stem = name;
            return null;
        }
        var ownRole = RoleOf(name, out var stem) ?? "BaseColour";
        var found = new Dictionary<string, string>(StringComparer.Ordinal) { [ownRole] = Path.GetFullPath(file) };
        foreach (var other in Directory.EnumerateFiles(folder).Where(path => Path.GetExtension(path).ToLowerInvariant() is ".png"))
        {
            if (RoleOf(Path.GetFileNameWithoutExtension(other), out var otherStem) is { } role &&
                otherStem.Equals(stem, StringComparison.OrdinalIgnoreCase))
                found.TryAdd(role, other);
        }
        var normal = found.GetValueOrDefault("Normal");
        return new OutfitTextureSetSource(found.GetValueOrDefault("BaseColour"), normal, found.GetValueOrDefault("Roughness"),
            found.GetValueOrDefault("Metallic"), found.GetValueOrDefault("Occlusion"), found.GetValueOrDefault("Opacity"))
        {
            // Painting tools name the style when they export both; one not named DirectX is taken as OpenGL only when it says so.
            NormalIsOpenGl = normal is not null && Path.GetFileNameWithoutExtension(normal).Contains("gl", StringComparison.OrdinalIgnoreCase) &&
                             !Path.GetFileNameWithoutExtension(normal).Contains("directx", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>The colour picture: base colour, darkened by the occlusion, with the opacity (solid when there is none) in its alpha.</summary>
    public static RgbaImage Colour(RgbaImage baseColour, RgbaImage? occlusion, RgbaImage? opacity, double occlusionInColour)
    {
        var pixels = baseColour.Pixels.ToArray();
        var ao = occlusion is null ? null : OutfitSwapPictures.Resize(occlusion, baseColour.Width, baseColour.Height).Pixels;
        var alpha = opacity is null ? null : OutfitSwapPictures.Resize(opacity, baseColour.Width, baseColour.Height).Pixels;
        var strength = Math.Clamp(occlusionInColour, 0, 1);
        for (var index = 0; index < pixels.Length; index += 4)
        {
            if (ao is not null && strength > 0)
            {
                // Occlusion multiplies light, so it is applied to the colour's brightness in the same sRGB picture.
                var shade = 1 - strength * (1 - ao[index] / 255.0);
                for (var channel = 0; channel < 3; channel++)
                    pixels[index + channel] = (byte)Math.Clamp(Math.Round(pixels[index + channel] * shade), 0, 255);
            }
            pixels[index + 3] = alpha is null ? (byte)255 : alpha[index];
        }
        return new RgbaImage(baseColour.Width, baseColour.Height, pixels);
    }

    /// <summary>The normal map in the game's style: an OpenGL one has its green turned over.</summary>
    public static RgbaImage Normal(RgbaImage normal, bool openGl)
    {
        var pixels = normal.Pixels.ToArray();
        for (var index = 0; index < pixels.Length; index += 4)
        {
            if (openGl) pixels[index + 1] = (byte)(255 - pixels[index + 1]);
            pixels[index + 3] = 255;
        }
        return new RgbaImage(normal.Width, normal.Height, pixels);
    }

    /// <summary>
    /// The combined picture: occlusion in red (none: fully lit), roughness in green (none: half), metallic in blue
    /// (none: not metal), sized as the largest of the three. The share of the occlusion that went into the colour
    /// picture is left out of the red channel, so a material that does use the channel does not darken creases twice.
    /// </summary>
    public static RgbaImage Combined(RgbaImage? occlusion, RgbaImage? roughness, RgbaImage? metallic, double occlusionInColour = 0)
    {
        var share = 1 - Math.Clamp(occlusionInColour, 0, 1);
        var size = new[] { occlusion, roughness, metallic }.Where(image => image is not null).OrderByDescending(image => image!.Width).First()!;
        byte[]? Sized(RgbaImage? image) => image is null ? null : OutfitSwapPictures.Resize(image, size.Width, size.Height).Pixels;
        var (ao, rough, metal) = (Sized(occlusion), Sized(roughness), Sized(metallic));
        var pixels = new byte[size.Pixels.Length];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = ao is null ? (byte)255 : (byte)Math.Clamp(Math.Round(255 - share * (255 - ao[index])), 0, 255);
            pixels[index + 1] = rough?[index] ?? 128;
            pixels[index + 2] = metal?[index] ?? 0;
            pixels[index + 3] = 255;
        }
        return new RgbaImage(size.Width, size.Height, pixels);
    }

    /// <summary>The same picture softened: a Gaussian blur of <paramref name="radius"/> pixels, each channel on its own.</summary>
    public static RgbaImage Soften(RgbaImage image, double radius)
    {
        if (radius <= 0) return image;
        var reach = (int)Math.Ceiling(radius * 3);
        var kernel = Enumerable.Range(-reach, reach * 2 + 1).Select(offset => Math.Exp(-offset * offset / (2 * radius * radius))).ToArray();
        var total = kernel.Sum();
        var source = image.Pixels;
        var middle = new byte[source.Length];
        var result = new byte[source.Length];
        void Pass(byte[] from, byte[] to, bool horizontal) => Parallel.For(0, image.Height, y =>
        {
            for (var x = 0; x < image.Width; x++)
                for (var channel = 0; channel < 4; channel++)
                {
                    double sum = 0;
                    for (var tap = -reach; tap <= reach; tap++)
                    {
                        var sx = horizontal ? Math.Clamp(x + tap, 0, image.Width - 1) : x;
                        var sy = horizontal ? y : Math.Clamp(y + tap, 0, image.Height - 1);
                        sum += from[(sy * image.Width + sx) * 4 + channel] * kernel[tap + reach];
                    }
                    to[(y * image.Width + x) * 4 + channel] = (byte)Math.Clamp(Math.Round(sum / total), 0, 255);
                }
        });
        Pass(source, middle, horizontal: true);
        Pass(middle, result, horizontal: false);
        return new RgbaImage(image.Width, image.Height, result);
    }

    /// <summary>The softenings a normal map is tried at when the game's two-channel format cannot hold its sharpest edges.</summary>
    public static readonly IReadOnlyList<double> NormalSoftenings = [0, 0.5, 0.7, 1.0, 1.5, 2.0];

    /// <summary>
    /// Writes the set into a mod's working pictures: whichever of the material's four pictures the mod has and the set
    /// has files for. Each is sized to a size its game picture accepts. The colour picture takes its transparency from
    /// the set (solid when it has no opacity file); the dye mask goes black with it, so dyes leave the new colours
    /// alone. The normal map is softened only as far as <paramref name="storesWell"/> needs to say the game's format
    /// holds it (not at all when that is null).
    /// </summary>
    /// <param name="storesWell">Whether a picture file would pass the checks made when the mod is applied.</param>
    public static async Task<OutfitTextureSetResult> ImportAsync(OutfitTextureSetSource source,
        GuidedTextureModProjectEntry? colour, GuidedTextureModProjectEntry? normal, GuidedTextureModProjectEntry? combined,
        GuidedTextureModProjectEntry? dyeMask, GuidedTextureModWorkspace workspace,
        Func<GuidedTextureModProjectEntry, string, Task<bool>>? storesWell, string scratchDirectory,
        CancellationToken cancellationToken = default)
    {
        var written = new List<string>();
        var notes = new List<string>();
        var softening = 0d;
        var colourWritten = false;
        async Task<RgbaImage?> ReadAsync(string? path) =>
            string.IsNullOrWhiteSpace(path) ? null : await PngRgbaCodec.ReadAsync(path, cancellationToken).ConfigureAwait(false);
        async Task WriteAsync(GuidedTextureModProjectEntry target, RgbaImage image, bool ownTransparency)
        {
            await PngRgbaCodec.WriteAsync(target.Manifest.EditableImagePath, image, cancellationToken, overwrite: true).ConfigureAwait(false);
            if (ownTransparency)
                await workspace.SetAlphaPolicyAsync(target.ManifestPath, TextureImportAlphaPolicy.UseEdited, cancellationToken).ConfigureAwait(false);
            written.Add(target.Manifest.ObjectName);
        }
        static RgbaImage Sized(RgbaImage image, GuidedTextureModProjectEntry target) =>
            OutfitSpareMaterials.Fit(image, target.Manifest.Width, target.Manifest.Height);

        var occlusion = await ReadAsync(source.Occlusion).ConfigureAwait(false);
        if (await ReadAsync(source.BaseColour).ConfigureAwait(false) is { } baseColour)
        {
            if (colour is null) notes.Add("The mod has no colour picture for this material, so the base colour was not used.");
            else
            {
                await WriteAsync(colour, Sized(Colour(baseColour, occlusion, await ReadAsync(source.Opacity).ConfigureAwait(false),
                    source.OcclusionInColour), colour), ownTransparency: true).ConfigureAwait(false);
                colourWritten = true;
                // Dyes tint through the mask; black keeps the colours as painted.
                if (dyeMask is not null)
                    await WriteAsync(dyeMask, new RgbaImage(dyeMask.Manifest.Width, dyeMask.Manifest.Height,
                        Enumerable.Range(0, dyeMask.Manifest.Width * dyeMask.Manifest.Height * 4).Select(index => index % 4 == 3 ? (byte)255 : (byte)0).ToArray()),
                        ownTransparency: false).ConfigureAwait(false);
            }
        }
        if (await ReadAsync(source.Normal).ConfigureAwait(false) is { } normalMap)
        {
            if (normal is null) notes.Add("The mod has no normal map for this material, so the normal map was not used.");
            else
            {
                var sized = Sized(Normal(normalMap, source.NormalIsOpenGl), normal);
                var chosen = sized;
                if (storesWell is not null)
                {
                    Directory.CreateDirectory(scratchDirectory);
                    var passed = false;
                    foreach (var radius in NormalSoftenings)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        chosen = Soften(sized, radius);
                        softening = radius;
                        var trial = Path.Combine(scratchDirectory, $"normal-{Guid.NewGuid():N}.png");
                        try
                        {
                            await PngRgbaCodec.WriteAsync(trial, chosen, cancellationToken).ConfigureAwait(false);
                            if (await storesWell(normal, trial).ConfigureAwait(false)) { passed = true; break; }
                        }
                        finally { if (File.Exists(trial)) File.Delete(trial); }
                    }
                    if (!passed)
                        notes.Add("Even softened by 2 pixels, the normal map has edges the game's format cannot hold; Apply will say so. Use a smoother normal map.");
                    else if (softening > 0)
                        notes.Add($"The normal map was softened by {softening:0.#} pixel(s): the game's format could not hold its sharpest edges.");
                }
                await WriteAsync(normal, chosen, ownTransparency: false).ConfigureAwait(false);
            }
        }
        var roughness = await ReadAsync(source.Roughness).ConfigureAwait(false);
        var metallic = await ReadAsync(source.Metallic).ConfigureAwait(false);
        if (occlusion is not null || roughness is not null || metallic is not null)
        {
            if (combined is null) notes.Add("The mod has no combined occlusion, roughness and metallic picture for this material, so those files were not used.");
            else await WriteAsync(combined, Sized(Combined(occlusion, roughness, metallic, colourWritten ? source.OcclusionInColour : 0), combined),
                ownTransparency: false).ConfigureAwait(false);
        }
        return new OutfitTextureSetResult(written, softening, notes);
    }
}
