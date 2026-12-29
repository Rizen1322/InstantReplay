using Aura.Core.Audio;
using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace Aura.Core.Tools;

public static partial class VideoAssembly
{
    internal static async Task RenderWindowsAsync(IReadOnlyList<VideoSegment> segments, string temp,
        int? targetMegabytes, IProgress<double>? progress, CancellationToken ct,
        IReadOnlyList<VideoSegment>? audioSegments = null, double bitrateScale = 0.90)
    {
        using var files = new RenderFiles(temp, "windows");
        var project = new WindowsComposition(files, ct);
        Logging.Log.Info("Editor", $"Windows: подготовка {segments.Count} видеофрагментов");
        foreach (var segment in segments) await project.AddVideoAsync(segment);
        Logging.Log.Info("Editor", "Windows: подготовка звуковых источников");
        await project.AddAudioAsync(audioSegments ?? segments);
        var profile = project.Profile(segments[0].Path, targetMegabytes, bitrateScale);
        await project.RenderAsync(temp, profile, progress);
    }

    private static MediaClip BlackClip(TimeSpan duration)
    {
        // WinRT шагает на целое число 100-нс отсчётов. При 30 кадрах/с тридцать
        // шагов занимают 9 999 990 отсчётов. Оставшийся хвост даёт лишний
        // чёрный кадр с тем же DTS, что у первого кадра следующего клипа.
        const int colorFramesPerSecond = 30;
        double frames = duration.TotalSeconds * colorFramesPerSecond;
        long whole = (long)Math.Round(frames);
        if (whole > 0 && Math.Abs(frames - whole) <= 1e-5)
        {
            long aligned = whole * (TimeSpan.TicksPerSecond / colorFramesPerSecond);
            if (aligned < duration.Ticks) duration = TimeSpan.FromTicks(aligned);
        }
        return MediaClip.CreateFromColor(Windows.UI.Color.FromArgb(255, 0, 0, 0), duration);
    }

    private sealed class WindowsComposition(RenderFiles files, CancellationToken ct)
    {
        private readonly MediaComposition _composition = new();
        private readonly Dictionary<string, MediaClip> _sources = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyList<Mp4Trim.TrackTiming>> _timings = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Path, int Track, TimeSpan Start, TimeSpan End), string> _waveFiles = [];
        private TimeSpan _duration;

        private IReadOnlyList<Mp4Trim.TrackTiming> TimingsOf(string path)
        {
            if (!_timings.TryGetValue(path, out var list))
                _timings[path] = list = Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                    ? Mp4Trim.InspectTimings(path, ct) : [];
            return list;
        }

        private async Task<StorageFile> OpenAsync(string path) =>
            await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(ct);

        private async Task<MediaClip> VideoAsync(string path) =>
            await MediaClip.CreateFromFileAsync(await OpenAsync(path)).AsTask(ct);

        private async Task<BackgroundAudioTrack> SoundAsync(string path) =>
            await BackgroundAudioTrack.CreateFromFileAsync(await OpenAsync(path)).AsTask(ct);

        private void AddBlack(TimeSpan duration)
        {
            if (duration <= TimeSpan.Zero) return;
            _composition.Clips.Add(BlackClip(duration));
            _duration += duration;
        }

        public async Task AddVideoAsync(VideoSegment segment)
        {
            ct.ThrowIfCancellationRequested();
            AddBlack(segment.Gap);
            string path = Path.GetFullPath(segment.Path);
            var original = await VideoAsync(path);
            _sources[segment.Path] = original;
            var timing = TimingsOf(path).FirstOrDefault(t => !t.Audio);
            if (timing is { EmptySeconds: > 0 } && segment.End.TotalSeconds <= timing.EmptySeconds)
            {
                AddBlack(segment.Duration);
                return;
            }

            // Длительность Windows включает паузу, даже если декодер показывает
            // первый кадр с нуля. Передаём ему отдельный GOP без смещения.
            var clip = original;
            double origin = 0;
            if (timing is { HiddenVideoLeadIn: true } or { EmptySeconds: > 0 })
            {
                string cut = files.Reserve("gop", "part.mp4");
                origin = await Task.Run(() => Mp4Trim.CutWithAnchor(path, cut,
                    segment.Start.TotalSeconds, segment.End.TotalSeconds, audioTrack: -2, ct), ct);
                clip = await VideoAsync(cut);
            }
            var end = clip.OriginalDuration + TimeSpan.FromSeconds(origin);
            if (segment.Start >= end || segment.End > end + TimeSpan.FromMilliseconds(100))
                throw new InvalidDataException(Loc.Text("Границы фрагмента выходят за конец видео.", "Segment extends beyond the end of the video."));
            if (VideoSyncTiming.MapVideoWindow(segment.Start, segment.End, clip.OriginalDuration, origin) is not { } trim)
            {
                AddBlack(segment.Duration);
                return;
            }
            AddBlack(trim.LeadingBlack);
            clip.TrimTimeFromStart = trim.TrimFromStart;
            clip.TrimTimeFromEnd = trim.TrimFromEnd;
            clip.Volume = 0;
            _composition.Clips.Add(clip);
            _duration += clip.OriginalDuration - trim.TrimFromStart - trim.TrimFromEnd;
        }

        public async Task AddAudioAsync(IReadOnlyList<VideoSegment> segments)
        {
            // После нормализации VLC видео подменено, а звук всё ещё читаем из
            // исходников. При отказе Windows сюда попадают отдельные файлы M4A.
            foreach (string path in SourcePaths(segments))
                if (!_sources.ContainsKey(path) && !Path.GetExtension(path).Equals(".m4a", StringComparison.OrdinalIgnoreCase))
                    _sources[path] = await VideoAsync(path);

            var sounds = ResolveSounds(segments, p => _sources.TryGetValue(p, out var video) ? video.EmbeddedAudioTracks.Count : 1);
            TimeSpan end = _duration;
            foreach (var sound in sounds)
            {
                ct.ThrowIfCancellationRequested();
                if (sound.Removed) continue;
                if (sound.Finish > end) end = sound.Finish;
                if (sound.Gain > 0) await AddSoundAsync(sound);
            }
            AddBlack(end - _duration);
        }

        private async Task AddSoundAsync(AssemblySound sound)
        {
            string path = Path.GetFullPath(sound.Path);
            var timing = TimingsOf(path).Where(t => t.Audio).ElementAtOrDefault(sound.Track);
            if (timing is { HasGaps: true } or { EmptySeconds: > 0.005 } or { MediaStartSeconds: > 0.005 })
            {
                try
                {
                    var prepared = await PrepareWaveAsync(path, sound);
                    foreach (var wav in prepared) _composition.BackgroundAudioTracks.Add(wav);
                    return;
                }
                catch (NotSupportedException ex)
                {
                    Logging.Log.Info("Editor", "Звуковая дорожка обрабатывается средствами Windows: " + ex.Message);
                }
            }

            BackgroundAudioTrack audio;
            double offset = 0;
            if (_sources.TryGetValue(sound.Path, out var source))
            {
                int nativeTrack = (int)VideoEditor.WindowsAudioTrackIndex(path, source.EmbeddedAudioTracks.Count, sound.Track);
                audio = BackgroundAudioTrack.CreateFromEmbeddedAudioTrack(source.EmbeddedAudioTracks[nativeTrack]);
                if (timing is not null && VideoSyncTiming.ShouldApplyEmptyEdit(
                        audio.OriginalDuration.TotalSeconds, timing.EmptySeconds, timing.MediaDurationSeconds))
                    offset = timing.EmptySeconds;
            }
            else audio = await SoundAsync(path);

            if (VideoSyncTiming.MapAudioWindow(sound.Start, sound.End, sound.Position, audio.OriginalDuration, offset) is not { } trim)
                return;
            audio.TrimTimeFromStart = trim.TrimFromStart;
            audio.TrimTimeFromEnd = trim.TrimFromEnd;
            audio.Delay = trim.Delay;
            audio.Volume = sound.Gain;
            _composition.BackgroundAudioTracks.Add(audio);
        }

        private async Task<List<BackgroundAudioTrack>> PrepareWaveAsync(string path, AssemblySound sound)
        {
            var prepared = new List<BackgroundAudioTrack>();
            // Начинаем добавлять в композицию только после открытия всех частей.
            // Иначе при резервном чтении звука его начало прозвучало бы дважды.
            foreach (var (wavePath, delay) in WaveWindows(path, sound))
            {
                var wav = await SoundAsync(wavePath);
                wav.Delay = delay;
                wav.Volume = sound.Gain;
                prepared.Add(wav);
            }
            return prepared;
        }

        private IEnumerable<(string File, TimeSpan Delay)> WaveWindows(string path, AssemblySound sound)
        {
            Mp4AudioSource? file = null;
            Mp4AudioSource.Track? track = null;
            try
            {
                // Каждый RIFF остаётся в пределах 32-битного размера. При попадании
                // в кэш не загружаем индекс длинной записи повторно.
                var limit = TimeSpan.FromMinutes(30);
                for (TimeSpan from = sound.Start; from < sound.End;)
                {
                    ct.ThrowIfCancellationRequested();
                    var to = sound.End - from > limit ? from + limit : sound.End;
                    var key = (path, sound.Track, from, to);
                    if (!_waveFiles.TryGetValue(key, out string? wavePath))
                    {
                        file ??= new Mp4AudioSource(path, ct);
                        track ??= file.Select(sound.Track, ct);
                        wavePath = files.Reserve("audio", "wav");
                        AudioMixdown.WriteGapFilledWav(track, from, to, wavePath, ct);
                        _waveFiles[key] = wavePath;
                    }
                    yield return (wavePath, sound.Position + (from - sound.Start));
                    from = to;
                }
            }
            finally { file?.Dispose(); }
        }

        public MediaEncodingProfile Profile(string firstPath, int? targetMegabytes, double bitrateScale)
        {
            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
            var original = _composition.CreateDefaultEncodingProfile().Video;
            var first = _sources[firstPath].GetVideoEncodingProperties();
            var source = first.Width > 0 && first.Height > 0 ? first : original;
            var rate = source.FrameRate.Numerator > 0 ? source.FrameRate : original.FrameRate;
            bool validRate = rate.Denominator > 0 && (double)rate.Numerator / rate.Denominator is >= 1 and <= 240;
            profile.Video.FrameRate.Numerator = validRate ? rate.Numerator : 30u;
            profile.Video.FrameRate.Denominator = validRate ? rate.Denominator : 1u;
            profile.Video.Bitrate = targetMegabytes is int limit
                ? TargetBitrate(limit, _duration.TotalSeconds, bitrateScale) : Math.Max(20_000_000u, original.Bitrate);
            var size = OutputSize((int)source.Width, (int)source.Height, targetMegabytes.HasValue ? profile.Video.Bitrate : null);
            profile.Video.Width = (uint)size.Width;
            profile.Video.Height = (uint)size.Height;
            // Иначе WinRT даже для немого видео дописывает пустой AAC, удлиняя файл.
            if (_composition.BackgroundAudioTracks.Count == 0) profile.Audio = null;
            else
            {
                profile.Audio.Bitrate = 128000;
                profile.Audio.SampleRate = 48000;
                profile.Audio.ChannelCount = 2;
            }
            return profile;
        }

        public async Task RenderAsync(string output, MediaEncodingProfile profile, IProgress<double>? progress)
        {
            ct.ThrowIfCancellationRequested();
            var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(Path.GetFullPath(output))!).AsTask(ct);
            var target = await folder.CreateFileAsync(Path.GetFileName(output), CreationCollisionOption.FailIfExists).AsTask(ct);
            try { await EncodeAsync(target, profile, progress); }
            catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0xC00D6D60))
            {
                ct.ThrowIfCancellationRequested();
                // MF_E_TRANSFORM_TYPE_NOT_SET: некоторые AVC-кодеры отклоняют ширину до 144 px.
                // Сначала всегда пробуем исходный размер. Только при отказе на крошечном
                // видео подбираем чётные размеры с теми же пропорциями, без растяжения одной оси.
                uint width = profile.Video.Width, height = profile.Video.Height;
                if (width == 0 || height == 0 || (width >= 160 && height >= 64)) throw;
                double scale = Math.Max(160d / width, 64d / height);
                if (Math.Max(width, height) * scale > 8192) throw;
                profile.Video.Width = (uint)Math.Round(width * scale / 2) * 2;
                profile.Video.Height = (uint)Math.Round(height * scale / 2) * 2;
                Logging.Log.Warn("Editor", $"Windows: отказ кодера для {width}×{height} (0x{ex.HResult:X8}), повтор в {profile.Video.Width}×{profile.Video.Height}");
                using (var stream = await target.OpenAsync(FileAccessMode.ReadWrite).AsTask(ct)) stream.Size = 0;
                await EncodeAsync(target, profile, progress);
            }
        }

        private async Task EncodeAsync(StorageFile target, MediaEncodingProfile profile, IProgress<double>? progress)
        {
            ct.ThrowIfCancellationRequested();
            Logging.Log.Info("Editor", $"Windows: кодирование {profile.Video.Width}×{profile.Video.Height}, {profile.Video.FrameRate.Numerator}/{profile.Video.FrameRate.Denominator} fps, звук {_composition.BackgroundAudioTracks.Count} фрагментов, длительность {_duration.TotalSeconds:F3} с");
            var render = _composition.RenderToFileAsync(target, MediaTrimmingPreference.Precise, profile);
            TranscodeFailureReason result;
            await using (var updates = RenderProgress.Create(progress))
            {
                if (updates is not null)
                    render.Progress = (_, value) => updates.Report(Math.Clamp(value / 100.0, 0, .99));
                await using var cancel = ct.Register(render.Cancel);
                result = await render;
            }
            ct.ThrowIfCancellationRequested();
            if (result != TranscodeFailureReason.None)
                throw new WindowsTranscodeException(Loc.English
                    ? $"Windows could not process the video format ({result}). Choose FFmpeg in the assembly window."
                    : $"Windows не смогла обработать формат видео ({result}). Выберите ffmpeg в окне сборки.");
        }

    }
}
