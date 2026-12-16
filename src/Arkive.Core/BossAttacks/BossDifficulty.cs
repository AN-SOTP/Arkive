using System.Text.RegularExpressions;
using Arkive.Core.GameData;
using Microsoft.Data.Sqlite;

namespace Arkive.Core.BossAttacks;

public sealed record BossDifficulty(string Mode, string Evidence, string Detail);

internal sealed partial class BossDifficultyIndex
{
    internal readonly record struct Rule(long Npc, int Skill, int Type, int Level, int Rank, long Original, long Replacement);
    private readonly ILookup<long, Rule> _rules;
    private readonly ILookup<long, string> _modes;

    internal BossDifficultyIndex(IEnumerable<Rule> rules, IEnumerable<(long Npc, string Mode)> modes)
    {
        _rules = rules.ToLookup(row => row.Npc);
        _modes = modes.ToLookup(row => row.Npc, row => row.Mode);
    }

    public static BossDifficultyIndex Load(Func<string, string> table, Func<IReadOnlyList<BossPlacement>> placements, CancellationToken token)
    {
        var rules = new List<Rule>();
        var modes = new List<(long, string)>();
        void Read(string name, string sql, Action<SqliteDataReader> read)
        {
            try
            {
                using var db = GameDataTables.Open(table($"EFTable_{name}.db"), readOnly: true);
                using var command = db.CreateCommand();
                command.CommandText = sql;
                using var rows = command.ExecuteReader();
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    read(rows);
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException or SqliteException or InvalidCastException or KeyNotFoundException) { }
        }
        Read("NpcSkillReplace", """
            SELECT PrimaryKey, SecondaryKey, ReplaceType, ConditionValue, ConditionZoneLevelLowRankType,
                   OriginSkillEffectId, ReplaceSkillEffectId FROM NpcSkillReplace
            WHERE ConditionType=1 AND ConditionZoneId=0 AND ConditionValue IN (0,1,2,5)
            """, r => rules.Add(new(r.GetInt64(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3),
                r.GetInt32(4), r.GetInt64(5), r.GetInt64(6))));
        var gates = new Dictionary<int, string>();
        Read("ZoneEpicGate", "SELECT ClassifyIndex, GateType, ChallengePresetType FROM ZoneEpicGate WHERE SecondaryKey=2", r =>
        {
            if (r.GetInt32(1) == 3 && r.GetInt32(2) == 1) gates[r.GetInt32(0)] = "Hell";
            if (r.GetInt32(1) == 9) gates[r.GetInt32(0)] = "Nightmare";
        });
        var zones = new Dictionary<long, string>();
        Read("ZoneLevel", "SELECT PrimaryKey, ClassifyIndex FROM ZoneLevel WHERE SecondaryKey=2", r =>
        {
            if (gates.TryGetValue(r.GetInt32(1), out var mode)) zones[r.GetInt32(0)] = mode;
        });
        if (zones.Count != 0)
        {
            try
            {
                foreach (var placement in placements())
                    if (zones.TryGetValue(placement.ZoneId, out var mode)) modes.Add((placement.NpcId, mode));
            }
            catch (Exception e) when (e is IOException or InvalidDataException) { }
        }
        return new(rules, modes.Distinct());
    }

    public IReadOnlyList<BossAttack> Catalogue(BossEntry boss, IReadOnlyList<BossAttack> attacks)
    {
        var rules = boss.NpcIds.SelectMany(id => _rules[id]).ToArray();
        var bySkill = rules.Where(r => r.Skill != 0).ToLookup(r => r.Skill);
        var byEffect = rules.Where(r => r.Type == 1 && r.Skill == 0 && r.Original > 0 && r.Replacement > 0)
            .ToLookup(r => r.Original);
        var shadow = boss.NpcIds.Any(id => _modes[id].Contains("Nightmare"));
        return attacks.Select(a => a with { Difficulties = Classify(a) }).ToArray();

        IReadOnlyList<BossDifficulty> Classify(BossAttack attack)
        {
            var evidence = new Dictionary<string, BossDifficulty>();
            void Add(string mode, string kind, string reason) => evidence.TryAdd(mode, new(mode, kind, reason));
            var name = attack.Name;
            if (Unused().IsMatch(name)) return [];
            foreach (Match label in Label().Matches(name))
            {
                var mode = label.Groups[1].Value.Replace("_", "").Replace(" ", "") switch
                {
                    "노말" or "노멀" => "Normal",
                    "하드" => "Hard",
                    "헬" => "Hell",
                    "나이트메어" or "나메" => "Nightmare",
                    "익스트림하드" => "Extreme Hard",
                    "익스트림노멀" or "익스트림노말" => "Extreme Normal",
                    _ => "Extreme",
                };
                Add(mode, label.Groups[2].Success ? "exclusive" : "label",
                    $"Action name: {label.Value.Trim(' ', '_', '(')}");
            }
            if (name.Contains("하드노멀", StringComparison.Ordinal))
            {
                Add("Hard", "label", "Action name lists Hard and Normal.");
                Add("Normal", "label", "Action name lists Hard and Normal.");
            }
            if (boss.ActionFile == "MN_KZAN_00" && attack.Id is >= 4285589 and <= 4285596 &&
                name.StartsWith("스킬 ", StringComparison.Ordinal))
                Add("Extreme", "candidate", "Mordum patterns 56–61 match the event comparison. Not confirmed exclusive.");
            if (boss.ActionFile is "MN_CNCT_00" or "MN_CNCU_00" && name.EndsWith("_호겁", StringComparison.Ordinal))
                Add("Extreme", "candidate", "Regional pattern (호겁); Western event use unverified.");
            var events = attack.Stages.SelectMany(s => s.Events).Where(e => e.Kind is not ("warning" or "move")).ToArray();
            var ids = events.Select(e => e.Hit?.Id ?? 0).Concat(events.SelectMany(e => e.Projectile?.Hits ?? []).Select(h => h.Hit.Id))
                .Where(id => id > 0).Distinct().ToArray();
            var matched = bySkill[attack.Id].Where(r => r.Type is 2 or 3 || r.Type == 1 && ids.Contains(r.Original))
                .Concat(ids.SelectMany(id => byEffect[id])).ToArray();
            foreach (var row in matched.OrderBy(r => r.Type))
            {
                string? mode = (row.Level, row.Rank) switch
                {
                    (0, 0) => "Normal",
                    (1, 0) => "Hard",
                    (2, 0) => _modes[row.Npc].Count() == 1 ? _modes[row.Npc].First() : null,
                    (5, 2) => "Extreme Normal",
                    (5, 3) => "Extreme Hard",
                    _ => null,
                };
                if (mode != null)
                    Add(mode, row.Type == 1 ? "variant" : "rule", row.Type == 1
                        ? $"NPC {row.Npc}: effect {row.Original} → {row.Replacement}."
                        : $"NPC {row.Npc}: skill override (type {row.Type}). Not an availability list.");
            }
            if (shadow && matched.Any(r => r.Type == 1 && r.Level == 1 && _modes[r.Npc].Contains("Nightmare") &&
                matched.Any(other => other.Npc == r.Npc && other.Level == 0 && other.Original == r.Original && other.Type == 1) &&
                !matched.Any(other => other.Npc == r.Npc && other.Level == 2 && other.Original == r.Original)))
                Add("Nightmare", "candidate", "Both Normal and Hard replace an effect. Nightmare may use the base effect, not necessarily an exclusive attack.");
            return evidence.Values.OrderBy(item => item.Mode, StringComparer.Ordinal).ToArray();
        }
    }

    [GeneratedRegex(@"(?:^|[\s_(/-])(익스트림(?:[ _]*(?:하드|노[말멀]))?|노[말멀]|하드|헬|나이트메어|나메)(?:[ _]*(?:모드|난이도))?(?:[ _]*(전용|만사용))?(?=$|[\s_)/-]|버전)")]
    private static partial Regex Label();

    [GeneratedRegex("미사용|사용안함|테스트|백업|프리로딩|(?:^|_)test(?:_|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Unused();
}
