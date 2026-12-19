using System.Buffers.Binary;
using System.Numerics;

namespace Arkive.Core.Outfits;

internal sealed record FaceShape(
    IReadOnlyDictionary<string, float> Morphs, string? Animation, FaceShape.BoneOffset[] Offsets, int Controls)
{
    internal readonly record struct BoneOffset(Vector3 Translation, Quaternion Rotation, Vector3 Scale);

    internal static FaceShape Read(byte[] face, byte[] rules, IReadOnlyDictionary<string, float> sliders)
    {
        var morphs = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i <= face.Length - 8; i++)
        {
            if (OutfitLooks.TextAt(face, i) is not { Text.Length: > 6 } item || item.End > face.Length - 4 ||
                !item.Text.EndsWith("_ui", StringComparison.OrdinalIgnoreCase)) continue;
            var weight = BinaryPrimitives.ReadSingleLittleEndian(face.AsSpan(item.End));
            if (weight is not (>= 0 and <= 1)) continue;
            if (item.Text.StartsWith("MM_", StringComparison.OrdinalIgnoreCase) && weight > 0)
                morphs[item.Text] = weight;
            if (item.Text.StartsWith("ADD_", StringComparison.OrdinalIgnoreCase))
                values[item.Text] = sliders.GetValueOrDefault(item.Text, weight);
            i = item.End - 1;
        }

        for (var i = 0; i <= rules.Length - 12; i++)
        {
            if (rules[i + 4] != 'A' || OutfitLooks.TextAt(rules, i) is not { Text: "AnimSet" } type ||
                OutfitLooks.TextAt(rules, type.End + 4) is not { } first ||
                !first.Text.StartsWith("ADD_", StringComparison.OrdinalIgnoreCase)) continue;
            var count = BinaryPrimitives.ReadInt32LittleEndian(rules.AsSpan(type.End));
            if (count is < 1 or > 64) continue;
            for (var j = i - 6; j >= Math.Max(i - 260, 0); j--)
            {
                if (OutfitLooks.TextAt(rules, j) is not { } path || path.End != i) continue;
                try
                {
                    return ReadTracks(rules, first.Start, count, OutfitLooks.ObjectName(path.Text), morphs, values);
                }
                catch (InvalidDataException) { break; }
            }
        }
        return new FaceShape(morphs, null, [], 0);
    }

    private static FaceShape ReadTracks(byte[] rules, int cursor, int count, string animation,
        Dictionary<string, float> morphs, Dictionary<string, float> values)
    {
        int Next()
        {
            if (cursor > rules.Length - 4) throw new InvalidDataException("Incomplete face track.");
            cursor += 4;
            return BinaryPrimitives.ReadInt32LittleEndian(rules.AsSpan(cursor - 4));
        }
        float Number()
        {
            var value = BitConverter.Int32BitsToSingle(Next());
            return float.IsFinite(value) ? value : throw new InvalidDataException("Invalid face track value.");
        }
        Vector3 Vector() => new(Number(), Number(), Number());
        Quaternion Rotation() => new(Number(), Number(), Number(), Number());

        // These are additive tracks. Sample the two intervals relative to the neutral middle key.
        Vector3 Offset(float amount, Vector3 neutral)
        {
            var keys = Next();
            if (keys == 1) { Vector(); return neutral; }
            if (keys != 3) throw new InvalidDataException("Unsupported face track.");
            var low = Vector();
            var mid = Vector();
            var high = Vector();
            return neutral + ((amount < 0 ? low : high) - mid) * MathF.Abs(amount);
        }

        Quaternion Turn(float amount)
        {
            var keys = Next();
            if (keys == 1) { Rotation(); return Quaternion.Identity; }
            if (keys != 3) throw new InvalidDataException("Unsupported face rotation.");
            var low = Rotation();
            var mid = Rotation();
            var high = Rotation();
            if (mid.LengthSquared() is not (> 0.9f and < 1.1f)) throw new InvalidDataException("Invalid neutral rotation.");
            var delta = (amount < 0 ? low : high) * Quaternion.Inverse(mid);
            if (delta.LengthSquared() is not (> 0.9f and < 1.1f)) throw new InvalidDataException("Invalid face rotation.");
            return Quaternion.Slerp(Quaternion.Identity, Quaternion.Normalize(delta), MathF.Abs(amount));
        }

        BoneOffset[] offsets = [];
        var applied = 0;
        for (var control = 0; control < count; control++)
        {
            var key = OutfitLooks.TextAt(rules, cursor) ?? throw new InvalidDataException("Missing face track name.");
            cursor = key.End;
            var bones = Next();
            if (bones is <= 0 or > 2048 || (control > 0 && bones != offsets.Length))
                throw new InvalidDataException("Face track count mismatch.");
            if (control == 0)
                offsets = Enumerable.Repeat(new BoneOffset(Vector3.Zero, Quaternion.Identity, Vector3.One), bones).ToArray();
            if (values.TryGetValue(key.Text, out var weight)) applied++;
            else weight = 0.5f;
            var amount = weight * 2 - 1;
            for (var bone = 0; bone < bones; bone++)
            {
                var current = offsets[bone];
                var move = Offset(amount, Vector3.Zero);
                var turn = Turn(amount);
                var scale = Offset(amount, Vector3.One);
                offsets[bone] = new BoneOffset(current.Translation + new Vector3(move.X, move.Z, move.Y) * 0.01f,
                    current.Rotation * new Quaternion(turn.X, turn.Z, turn.Y, turn.W),
                    current.Scale * new Vector3(scale.X, scale.Z, scale.Y));
            }
        }
        return new FaceShape(morphs, animation, offsets, applied);
    }
}
