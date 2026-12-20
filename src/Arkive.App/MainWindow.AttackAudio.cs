using System.IO;
using System.Text.Json;
using Arkive.Core.Audio;

namespace Arkive.App;

public partial class MainWindow
{
    private int _attackAudioRequest;
    private IReadOnlyList<AttackSoundCue> _attackSounds = [];
    private readonly Dictionary<uint, SoundClip> _attackClips = [];
    private Dictionary<uint, Dictionary<string, SoundClip>> _attackVoices = [];
    private CancellationTokenSource? _attackAudio;

    private void ResetAttackAudio()
    {
        _attackAudio?.Cancel();
        _attackAudio?.Dispose();
        _attackAudio = null;
        _attackAudioRequest = 0;
        _attackSounds = [];
        _attackClips.Clear();
        _attackVoices.Clear();
    }

    private async Task AttackAudioAsync(JsonElement message)
    {
        var request = message.GetProperty("request").GetInt32();
        if (request != _attackAudioRequest || _attackSounds.Count == 0) return;
        var token = (_attackAudio ??= CancellationTokenSource.CreateLinkedTokenSource(_musicLifetime.Token)).Token;
        var language = message.TryGetProperty("language", out var choice) ? choice.GetString() : null;
        var source = message.TryGetProperty("source", out var field) ? field.GetUInt32() : (uint?)null;
        try
        {
            if (source is null)
            {
                var catalog = await EnsureSoundCatalogAsync();
                token.ThrowIfCancellationRequested();
                if (catalog == null) throw new InvalidOperationException(SoundStatusText.Text);
                var ids = _attackSounds.Select(cue => cue.Event.Length == 0 ? 0 : SoundCatalog.WwiseId(cue.Event)).ToArray();
                var events = ids.Select(id => id == 0 ? new SoundEventSources([], 0, false) : catalog.ResolveSources(id)).ToArray();
                Dictionary<uint, AttackSoundRules> rules = [];
                Dictionary<uint, Dictionary<string, SoundClip>> voices = [];
                try
                {
                    rules = await Task.Run(() => catalog.AttackRules(ids, token), token);
                    voices = await Task.Run(() => catalog.AttackVoices(ids, token), token);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Log($"Attack audio rules unavailable: {ex.Message}");
                }
                token.ThrowIfCancellationRequested();
                foreach (var id in events.SelectMany(e => e.Available).Distinct())
                    if (catalog.Clip(id) is { } clip) _attackClips[id] = clip;
                var languages = _attackClips.ToDictionary(p => p.Key, p => p.Value.Files[0].Language);
                _attackVoices = voices;
                var variants = voices.ToDictionary(p => p.Key, p => p.Value.ToDictionary(v => v.Key, v => v.Value.SourceId));
                PostBossAttacks(new { type = "attackAudio", request, events, ids, rules, languages, variants });
                return;
            }
            if (!_attackClips.TryGetValue(source.Value, out var sound)) return;
            if (language != null && _attackVoices.TryGetValue(source.Value, out var choices) &&
                choices.TryGetValue(language, out var localized)) sound = localized;
            var preview = SoundPreview;
            var wav = await Task.Run(() => preview.GetWavAsync(sound, token), token);
            if (new FileInfo(wav).Length > 12 * 1024 * 1024)
                throw new InvalidDataException("Long clip: preview in Explore → Sounds.");
            var bytes = await File.ReadAllBytesAsync(wav, token);
            token.ThrowIfCancellationRequested();
            PostBossAttacks(new { type = "attackAudio", request, source, language, bytes });
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log($"Attack audio: {ex.Message}");
            PostBossAttacks(new { type = "attackAudio", request, source, language, error = ex.Message });
        }
    }
}
