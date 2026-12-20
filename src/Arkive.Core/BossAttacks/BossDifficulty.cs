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
            if (ExtremePattern(boss.ActionFile, attack) is { } reason)
                Add("Extreme", "candidate", reason + " Exclusive use is unconfirmed.");
            var events = attack.Stages.SelectMany(s => s.Events).Where(e => e.Kind is not ("warning" or "move")).ToArray();
            var ids = events.Select(e => e.Hit?.Id ?? 0).Concat(events.SelectMany(e => e.Projectile?.Hits ?? []).Select(h => h.Hit.Id))
                .Where(id => id > 0).Distinct().ToArray();
            var matched = bySkill[attack.Id].Where(r => r.Type is 2 or 3 || r.Type == 1 && ids.Contains(r.Original))
                .Concat(ids.SelectMany(id => byEffect[id])).ToArray();
            // A mode has one badge. Prefer a skill-specific rule over a reference to an
            // effect that can also occur in unrelated skills.
            foreach (var row in matched.OrderBy(r => r.Skill == 0).ThenBy(r => r.Type == 1))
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
                        ? $"NPC {row.Npc}: effect {row.Original} → {row.Replacement}." +
                            (row.Skill == 0 ? " This rule targets the effect across skills. It does not establish that this attack plays in this mode." : "")
                        : $"NPC {row.Npc}: override for skill {attack.Id} (type {row.Type}). Exclusive use is unconfirmed.");
            }
            if (shadow && matched.Any(r => r.Type == 1 && r.Level == 1 && _modes[r.Npc].Contains("Nightmare") &&
                matched.Any(other => other.Npc == r.Npc && other.Level == 0 && other.Original == r.Original && other.Type == 1) &&
                !matched.Any(other => other.Npc == r.Npc && other.Level == 2 && other.Original == r.Original)))
                Add("Nightmare", "candidate", "Both Normal and Hard replace an effect. Nightmare may use the base effect, not necessarily an exclusive attack.");
            return evidence.Values.OrderBy(item => item.Mode, StringComparer.Ordinal).ToArray();
        }
    }

    // The Western event uses specific encounters. The same regional marker also appears on
    // Gate 1 Kazeros, outside Denouement Extreme. An override alone is not a new pattern.
    private static string? ExtremePattern(string file, BossAttack attack)
    {
        var (id, name) = (attack.Id, attack.Name);
        if (file is "MN_KZAY_00" or "MN_CUAS_03" or "MN_CUAS_05" or "MN_CNCT_00" or "MN_CNCU_00" &&
            name.Contains("호겁", StringComparison.Ordinal))
            return "Regional event marker (호겁) in this encounter’s action name.";
        return file switch
        {
            "MN_KZAY_00" when id is >= 4299901 and <= 4299909 &&
                (name.StartsWith("44_에기르_", StringComparison.Ordinal) || name.StartsWith("45_에기르_", StringComparison.Ordinal)
                 || name.StartsWith("46_에기르_", StringComparison.Ordinal))
                => "Aegir patterns 44–46 and their guard and interrupt branches.",
            // 4299910 has the same five stages as 4273843 variant 1. Adjacency to the
            // regional clones does not establish a distinct Extreme pattern.
            "MN_CUAS_05" when id == 4275361 && name.Contains("스킬38번", StringComparison.Ordinal)
                => "Stagger response specifically linked to Brelshaza’s regional pattern 38.",
            "MN_KZAN_00" when id is >= 4285589 and <= 4285596 && name.StartsWith("스킬 ", StringComparison.Ordinal)
                => "Mordum patterns 56–61, including both platform variants.",
            "MN_CNCU_00" when id is >= 4300082 and <= 4300086 && name.Contains("_카제로스 최종_", StringComparison.Ordinal)
                => "Death Incarnate patterns 46–50 in the Extreme replacement table.",
            _ => null
        };
    }

    [GeneratedRegex(@"(?:^|[\s_(/-])(익스트림(?:[ _]*(?:하드|노[말멀]))?|노[말멀]|하드|헬|나이트메어|나메)(?:[ _]*(?:모드|난이도))?(?:[ _]*(전용|만사용))?(?=$|[\s_)/-]|버전)")]
    private static partial Regex Label();

    [GeneratedRegex("미사용|사용안함|테스트|백업|프리로딩|(?:^|_)test(?:_|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Unused();
}
