using System.Buffers.Binary;
using System.Numerics;
using Arkive.Core.Discovery;
using Arkive.Core.GameData;
using Arkive.Core.Skills;
using Microsoft.Data.Sqlite;

namespace Arkive.Core.BossAttacks;

public sealed partial class BossAttackGameData
{
    private readonly Dictionary<long, IReadOnlyList<ZoneProp>> _arenaProps = [];

    /// <summary>Intact, blocking props, e.g. the destructible outer ring of Valtan's arena.
    /// Triggers, quest interactions and break animation fragments are separate from this geometry.</summary>
    public IReadOnlyList<ZoneProp> ArenaProps(long zone, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_arenaProps.TryGetValue(zone, out var result)) return result;
            try
            {
                if (ZoneMapSidecar.FindArchive(Packages) is not { } path) return [];
                using var stream = File.OpenRead(path);
                var entry = LostArkDataArchive.ReadEntries(stream, token)
                    .FirstOrDefault(e => e.Path.EndsWith($"/{zone}/DeployData.loa", StringComparison.OrdinalIgnoreCase));
                if (entry == null) return [];
                var actors = BossArenas.PropPlacements(LostArkDataArchive.Read(stream, entry), zone);
                if (actors.Count == 0) return _arenaProps[zone] = [];
                using var connection = GameDataTables.Open(Table("EFTable_Prop.db", token), readOnly: true);
                using var query = connection.CreateCommand();
                query.CommandText = """
                    SELECT Model, Scale FROM Prop
                    WHERE PrimaryKey = $id AND Type = 2 AND Blocking = 1 AND HitAmount > 0
                    """;
                var parameter = query.Parameters.Add("$id", SqliteType.Integer);
                var props = new List<ZoneProp>();
                foreach (var group in actors.GroupBy(a => a.Id))
                {
                    token.ThrowIfCancellationRequested();
                    parameter.Value = group.Key;
                    using var row = query.ExecuteReader();
                    if (!row.Read() || row.IsDBNull(0) || row.IsDBNull(1) ||
                        BossArenas.PropKey(row.GetString(0)) is not { } key) continue;
                    var scale = row.GetFloat(1) * .01f;
                    if (row.Read() || scale is not (> 0 and <= 100)) continue;
                    foreach (var actor in group)
                        props.Add(new(key, Matrix4x4.CreateScale(scale) * actor.World));
                }
                return _arenaProps[zone] = props;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                SqliteException or InvalidCastException or NotSupportedException or OverflowException)
            {
                // Older builds may lack the table or the deployment. The map remains usable.
                return [];
            }
        }
    }
}

public static partial class BossArenas
{
    // The asset name ends in _sk for both static and animated props. Only the
    // actual StaticMesh class is accepted by the map builder.
    internal static string? PropKey(string model)
    {
        const string prefix = "EFDLProp_";
        if (!model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || model.Length != prefix.Length + 19) return null;
        var name = model[prefix.Length..(prefix.Length + 9)].ToLowerInvariant();
        return name.StartsWith("itr_", StringComparison.Ordinal) && name.AsSpan(4).IndexOfAnyExceptInRange('0', '9') == -1 &&
            model.EndsWith("." + name, StringComparison.OrdinalIgnoreCase) ? name + "." + name + "_sk" : null;
    }

    internal static List<(int Id, Matrix4x4 World)> PropPlacements(ReadOnlySpan<byte> data, long zone)
    {
        static int Int(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadInt32LittleEndian(b);
        static float Float(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadSingleLittleEndian(b);
        if (data.Length < 16 || Int(data) != 0x3f800000 || Int(data[4..]) != 3 ||
            Int(data[8..]) != zone || Int(data[12..]) != zone) return [];

        ReadOnlySpan<byte> marker = "\u0014\0\0\0CEFDeployActor_Prop\0"u8;
        var placements = new List<(int, Matrix4x4)>();
        while (data.IndexOf(marker) is >= 0 and var offset)
        {
            data = data[(offset + marker.Length)..];
            if (data.Length < 48) break;
            int count = Int(data[44..]);
            if (count is < -2048 or > 2048) continue;
            int bytes = count < 0 ? -2 * count : count;
            if (data.Length < 48 + bytes + 412 || count != 0 && data[47 + bytes] != 0 ||
                count < 0 && data[46 + bytes] != 0) continue;
            var actor = data[(48 + bytes)..];
            if (Int(actor[48..]) != 1 || Int(actor[52..]) is not (> 0 and var id)) continue;
            var position = new Vector3(Float(data), Float(data[4..]), Float(data[8..]));
            if (!(position.LengthSquared() < 1e14f)) continue;
            var world = ZoneMapSceneBuilder.Rotation((Int(data[12..]), Int(data[16..]), Int(data[20..])));
            world.Translation = position;
            placements.Add((id, ZoneMapSceneBuilder.ToViewer(world)));
        }
        return placements;
    }
}
