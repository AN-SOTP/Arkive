using System.IO;
using System.Text.Json;
using Arkive.Core.Audio;

namespace Arkive.App;

public partial class MainWindow
{
    private int _attackAudioRequest;
    private IReadOnlyList<AttackSoundCue> _attackSounds = [];
    private readonly Dictionary<uint, SoundClip> _attackClips = [];
    private CancellationTokenSource? _attackAudio;

    private void ResetAttackAudio()
    {
        _attackAudio?.Cancel();
        _attackAudio?.Dispose();
        _attackAudio = null;
        _attackAudioRequest = 0;
        _attackSounds = [];
        _attackClips.Clear();
    }

    private async Task AttackAudioAsync(JsonElement message)
    {
        var request = message.GetProperty("request").GetInt32();
        if (request != _attackAudioRequest || _attackSounds.Count == 0) return;
        var token = (_attackAudio ??= CancellationTokenSource.CreateLinkedTokenSource(_musicLifetime.Token)).Token;
        var source = message.TryGetProperty("source", out var field) ? field.GetUInt32() : (uint?)null;
        try
        {
            if (source is null)
            {
                var catalog = await EnsureSoundCatalogAsync();
                token.ThrowIfCancellationRequested();
                if (catalog == null) throw new InvalidOperationException(SoundStatusText.Text);
                var events = _attackSounds.Select(cue => cue.Event.Length == 0 ? new SoundEventSources([], 0, false) :
                    catalog.ResolveSources(SoundCatalog.WwiseId(cue.Event))).ToArray();
                foreach (var id in events.SelectMany(e => e.Available).Distinct())
                    if (catalog.Clip(id) is { } clip) _attackClips[id] = clip;
                PostBossAttacks(new { type = "attackAudio", request, events });
                return;
            }
            if (!_attackClips.TryGetValue(source.Value, out var sound)) return;
            var preview = SoundPreview;
            var wav = await Task.Run(() => preview.GetWavAsync(sound, token), token);
            if (new FileInfo(wav).Length > 12 * 1024 * 1024)
                throw new InvalidDataException("Long clip: preview in Explore → Sounds.");
            var bytes = await File.ReadAllBytesAsync(wav, token);
            token.ThrowIfCancellationRequested();
            PostBossAttacks(new { type = "attackAudio", request, source, bytes });
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log($"Attack audio: {ex.Message}");
            PostBossAttacks(new { type = "attackAudio", request, source, error = ex.Message });
        }
    }
}
