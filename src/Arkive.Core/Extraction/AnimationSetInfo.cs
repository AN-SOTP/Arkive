using System.Buffers.Binary;
using Arkive.Core.Assets;
using Arkive.Core.Discovery;

namespace Arkive.Core.Extraction;

/// <summary>What the game itself says about one sequence of an animation set (its keys are not read here).</summary>
/// <param name="LengthSeconds">How long the game plays the sequence at normal speed.</param>
/// <param name="RateScale">The speed the game plays it at, when the sequence states one (1 otherwise).</param>
public sealed record AnimationSequenceInfo(string Name, int? Frames, float? LengthSeconds, float? RateScale, IReadOnlyList<AnimationNotify> Notifies);

/// <summary>
/// What the game's package says about an animation set, read by Arkive itself: the bones it has tracks for, its
/// sequences, the mesh it was made on, and whether bones take their positions from the animation or from the mesh.
/// The keys themselves are compressed in a way Arkive does not decode; those come from the external tool.
/// </summary>
/// <param name="PreviewMesh">The mesh the set names as the one it was made on, as the game writes it (package.group.object).</param>
/// <param name="RotationOnly">True when the game takes only rotations from the set (and positions from the mesh), except for the first bone and <paramref name="UseTranslationBones"/>.</param>
/// <param name="RotationOnlyStated">False when the set does not say, and the engine's default (true) applies.</param>
public sealed record AnimationSetInfo(
    string Name,
    int ExportIndex,
    string? PreviewMesh,
    bool RotationOnly,
    bool RotationOnlyStated,
    IReadOnlyList<string> TrackBones,
    IReadOnlyList<string> UseTranslationBones,
    IReadOnlyList<string> ForceMeshTranslationBones,
    IReadOnlyList<AnimationSequenceInfo> Sequences)
{
    /// <summary>The rule for positions the set gives the game.</summary>
    public AnimationTranslationRule Translation => new(RotationOnly, UseTranslationBones, ForceMeshTranslationBones);

    /// <summary>The animation sets of a package: each one's number in the export table and its name.</summary>
    public static IReadOnlyList<(int ExportIndex, string Name)> SetsOf(ExportPackage package) =>
        package.ExportsOfClass("animset").Select(index => (index, package.NameOf(index))).ToArray();

    /// <summary>Reads a set's own properties and those of its sequences; null when its properties cannot be read.</summary>
    public static AnimationSetInfo? Read(ExportPackage package, int exportIndex)
    {
        var names = package.Catalog.Names;
        if (LevelProperties.Read(package.Read(exportIndex), names, out _) is not { } properties) return null;
        var sequences = new List<AnimationSequenceInfo>();
        foreach (var reference in properties.Objects("sequences"))
        {
            // A sequence kept in another package (an import) or one whose properties do not read is still counted.
            if (reference <= 0 || reference > package.Catalog.Exports.Count ||
                LevelProperties.Read(package.Read(reference), names, out _) is not { } sequence)
            {
                sequences.Add(new AnimationSequenceInfo(reference > 0 && reference <= package.Catalog.Exports.Count ? package.NameOf(reference) : string.Empty, null, null, null, []));
                continue;
            }
            sequences.Add(new AnimationSequenceInfo(sequence.Text("sequencename") ?? package.NameOf(reference),
                sequence.Int("numframes"), sequence.Float("sequencelength"), sequence.Float("ratescale"), Notifies(package, sequence)));
        }
        var stated = properties.Find("banimrotationonly") is not null;
        return new AnimationSetInfo(
            package.NameOf(exportIndex),
            exportIndex,
            properties.Text("previewskelmeshname"),
            // The engine's default for a set that does not say is rotation only.
            !stated || properties.Bool("banimrotationonly"),
            stated,
            Names(properties, "trackbonenames", names),
            Names(properties, "usetranslationbonenames", names),
            Names(properties, "forcemeshtranslationbonenames", names),
            sequences);
    }

    // The notifies a sequence fires: each an AnimNotifyEvent of a time, a notify object, a comment and a duration.
    private static AnimationNotify[] Notifies(ExportPackage package, IReadOnlyList<LevelProperty> sequence) =>
        sequence.Structs("notifies", package.Catalog.Names).Select(notify =>
        {
            var target = package.Reference(notify.Object("notify"));
            return new AnimationNotify(notify.Float("time"), notify.Float("duration"),
                target is null ? null : $"{target.Package}.{target.Object}", target?.Class, notify.Text("comment"));
        }).ToArray();

    // An array of names: a count, then a name number and a copy number for each.
    internal static string[] Names(IReadOnlyList<LevelProperty> properties, string name, IReadOnlyList<UnrealNameEntry> names)
    {
        if (properties.Find(name) is not { Type: "arrayproperty", Value.Length: >= 4 } property) return [];
        var count = BinaryPrimitives.ReadInt32LittleEndian(property.Value);
        if (count < 0 || 4 + count * 8L != property.Value.Length) return [];
        var values = new string[count];
        for (var index = 0; index < count; index++)
        {
            var entry = BinaryPrimitives.ReadInt32LittleEndian(property.Value.AsSpan(4 + index * 8));
            var number = BinaryPrimitives.ReadInt32LittleEndian(property.Value.AsSpan(8 + index * 8));
            values[index] = entry >= 0 && entry < names.Count && number >= 0 ? new UnrealNameReference(entry, number).Resolve(names) : string.Empty;
        }
        return values;
    }
}
