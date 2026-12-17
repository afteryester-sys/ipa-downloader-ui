using System.Diagnostics;
using System.IO;
using IPAStudio.Core.Diagnostics;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace IPAStudio.App.Services;

/// <summary>
/// Loaded audio track decoded into memory-friendly PCM floats for waveform rendering,
/// real-time trimmed preview playback, and AAC-LC (.m4r) export.
/// </summary>
public sealed class LoadedAudioTrack
{
    public required string SourcePath { get; init; }
    public required string FileName { get; init; }
    public required string FormatBadge { get; init; }
    public required double DurationSeconds { get; init; }
    public required int SampleRate { get; init; }
    public required int Channels { get; init; }
    public required float[] Peaks { get; init; }

    /// <summary>
    /// Temporary decoded WAV file when FFmpeg was used to extract audio from an exotic
    /// container (e.g. MKV/OGG/WEBM/FLAC) that MediaFoundation cannot read natively.
    /// </summary>
    public string? TempDecodedWavPath { get; init; }
}

/// <summary>
/// Windows audio engine for the Ringtones Studio:
/// - Extracts audio from audio OR video files (MP3, WAV, M4A, AAC, MP4, MOV via built-in
///   Windows Media Foundation; MKV/OGG/WEBM/FLAC via optional FFmpeg fallback).
/// - Computes normalized waveform peaks for the interactive trimmer.
/// - Plays live preview of the selected range with real-time Fade In, Fade Out, and Normalize.
/// - Encodes the trimmed selection to iOS-compliant AAC-LC .m4r (44.1 kHz, 192 kbps).
/// </summary>
public sealed class RingtoneAudioEngine : IDisposable
{
    private readonly VideoTranscoder _transcoder;
    private readonly object _playLock = new();
    private WaveOutEvent? _waveOut;
    private RawSourceWaveStream? _previewStream;
    private bool _mfInitialized;

    public RingtoneAudioEngine(VideoTranscoder transcoder)
    {
        _transcoder = transcoder;
    }

    private void EnsureMediaFoundation()
    {
        if (_mfInitialized) return;
        MediaFoundationApi.Startup();
        _mfInitialized = true;
    }

    public Task<LoadedAudioTrack> LoadTrackAsync(string path, int peakBars = 140, CancellationToken ct = default)
        => Task.Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException("Файл не найден.", path);

            EnsureMediaFoundation();

            var ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
            var isVideo = IsVideoExtension(ext);
            string readablePath = path;
            string? tempWav = null;

            // Try Windows Media Foundation directly first (handles MP3, WAV, M4A, AAC, WMA, MP4, MOV).
            WaveStream? probe = null;
            try
            {
                probe = OpenWaveStream(path);
            }
            catch
            {
                // Fallback to FFmpeg for MKV / OGG / WEBM / FLAC / exotic codecs.
                var ffmpeg = _transcoder.LocateFfmpeg();
                if (ffmpeg is null)
                    throw new InvalidOperationException(
                        $"Формат .{ext} не поддерживается встроенным кодеком Windows (установите FFmpeg или выберите MP3/M4A/WAV/MP4/MOV).");

                tempWav = Path.Combine(Path.GetTempPath(), $"ipastudio_rt_{Guid.NewGuid():N}.wav");
                var ok = await ExtractToWavWithFfmpegAsync(ffmpeg, path, tempWav, ct).ConfigureAwait(false);
                if (!ok || !File.Exists(tempWav))
                    throw new InvalidOperationException("Не удалось извлечь аудиодорожку из файла через FFmpeg.");

                readablePath = tempWav;
                probe = OpenWaveStream(readablePath);
            }

            using (probe)
            {
                var sampleProvider = probe.ToSampleProvider();
                var sampleRate = sampleProvider.WaveFormat.SampleRate;
                var channels = sampleProvider.WaveFormat.Channels;
                var totalTime = probe.TotalTime.TotalSeconds;

                // Read through to build accurate waveform peaks (and exact duration if header lacked one).
                var peaks = new float[Math.Max(32, peakBars)];
                var chunk = new float[sampleRate * channels / 2]; // 0.5s buffer
                var allBlockMax = new List<float>(256);
                long totalSamples = 0;

                int read;
                while ((read = sampleProvider.Read(chunk, 0, chunk.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    totalSamples += read;

                    // Subdivide into ~0.05s micro-buckets so peak resampling is fast & low-memory.
                    var subStep = Math.Max(channels * 64, read / 10);
                    for (var s = 0; s < read; s += subStep)
                    {
                        var end = Math.Min(read, s + subStep);
                        var localMax = 0f;
                        for (var j = s; j < end; j += Math.Max(1, channels))
                        {
                            var a = MathF.Abs(chunk[j]);
                            if (a > localMax) localMax = a;
                        }
                        allBlockMax.Add(localMax);
                    }
                }

                var measuredSeconds = sampleRate > 0 && channels > 0
                    ? (double)totalSamples / (sampleRate * channels)
                    : totalTime;
                var duration = measuredSeconds > 0.1 ? measuredSeconds : Math.Max(0.5, totalTime);

                if (allBlockMax.Count > 0)
                {
                    for (var i = 0; i < peaks.Length; i++)
                    {
                        var from = (int)((double)i / peaks.Length * allBlockMax.Count);
                        var to = Math.Max(from + 1, (int)((double)(i + 1) / peaks.Length * allBlockMax.Count));
                        to = Math.Min(allBlockMax.Count, to);
                        var maxVal = 0f;
                        for (var k = from; k < to; k++)
                            if (allBlockMax[k] > maxVal) maxVal = allBlockMax[k];
                        peaks[i] = Math.Clamp(maxVal, 0.06f, 0.98f);
                    }
                }
                else
                {
                    Array.Fill(peaks, 0.15f);
                }

                var khz = sampleRate > 0 ? $"{sampleRate / 1000.0:0.#} kHz" : "";
                var badge = isVideo ? $"{ext} → AAC" : $"{ext} · {khz}".TrimEnd(' ', '·');

                return new LoadedAudioTrack
                {
                    SourcePath = path,
                    FileName = Path.GetFileName(path),
                    FormatBadge = badge,
                    DurationSeconds = duration,
                    SampleRate = sampleRate,
                    Channels = channels,
                    Peaks = peaks,
                    TempDecodedWavPath = tempWav,
                };
            }
        }, ct);

    /// <summary>
    /// Starts live playback of the trimmed selection with real-time Fade In, Fade Out, and Normalize applied.
    /// </summary>
    public void StartPreview(LoadedAudioTrack track, RingtoneTrimOptions options, Action onPlaybackStopped)
    {
        StopPreview();

        var (pcmBytes, waveFormat) = RenderTrimmedPcm16(track, options, CancellationToken.None);

        lock (_playLock)
        {
            _previewStream = new RawSourceWaveStream(new MemoryStream(pcmBytes), waveFormat);
            _waveOut = new WaveOutEvent();
            _waveOut.PlaybackStopped += (_, _) => onPlaybackStopped();
            _waveOut.Init(_previewStream);
            _waveOut.Play();
        }
    }

    public double GetPreviewElapsedSeconds()
    {
        lock (_playLock)
        {
            if (_previewStream is null) return 0;
            return _previewStream.CurrentTime.TotalSeconds;
        }
    }

    public void StopPreview()
    {
        lock (_playLock)
        {
            if (_waveOut is not null)
            {
                try { _waveOut.Stop(); } catch { }
                try { _waveOut.Dispose(); } catch { }
                _waveOut = null;
            }
            if (_previewStream is not null)
            {
                try { _previewStream.Dispose(); } catch { }
                _previewStream = null;
            }
        }
    }

    /// <summary>
    /// Encodes the trimmed audio range with Fade In / Fade Out / Normalization into an iOS-ready .m4r file.
    /// </summary>
    public Task EncodeTrimmedM4rAsync(
        LoadedAudioTrack track,
        RingtoneTrimOptions options,
        string destinationM4rPath,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            EnsureMediaFoundation();
            var dir = Path.GetDirectoryName(destinationM4rPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var (pcmBytes, waveFormat) = RenderTrimmedPcm16(track, options, ct);
            var tempM4a = Path.Combine(Path.GetTempPath(), $"ipastudio_enc_{Guid.NewGuid():N}.m4a");
            try
            {
                using (var raw = new RawSourceWaveStream(new MemoryStream(pcmBytes), waveFormat))
                {
                    // iOS accepts 44.1 kHz / 48 kHz stereo/mono AAC-LC at 192 kbps in M4A container renamed .m4r.
                    MediaFoundationEncoder.EncodeToAac(raw, tempM4a, desiredBitRate: 192000);
                }

                if (!File.Exists(tempM4a) || new FileInfo(tempM4a).Length < 512)
                    throw new InvalidOperationException("Не удалось закодировать AAC (.m4r).");

                File.Copy(tempM4a, destinationM4rPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempM4a)) File.Delete(tempM4a); } catch { }
            }
        }, ct);

    private (byte[] Pcm16Bytes, WaveFormat Format) RenderTrimmedPcm16(
        LoadedAudioTrack track,
        RingtoneTrimOptions options,
        CancellationToken ct)
    {
        var readable = track.TempDecodedWavPath ?? track.SourcePath;
        using var reader = OpenWaveStream(readable);

        var startSec = Math.Clamp(options.StartSeconds, 0, Math.Max(0, track.DurationSeconds - 0.2));
        var durSec = Math.Clamp(
            options.EndSeconds - startSec,
            0.2,
            Math.Min(options.MaxDurationSeconds, Math.Max(0.2, track.DurationSeconds - startSec)));

        // Seek to start (or skip if stream doesn't support exact seek)
        try
        {
            reader.CurrentTime = TimeSpan.FromSeconds(startSec);
        }
        catch { /* fallback handled below */ }

        // Normalize to 44.1 kHz stereo/mono float for predictable AAC encoding on Windows Media Foundation.
        var targetRate = reader.WaveFormat.SampleRate is 44100 or 48000 ? reader.WaveFormat.SampleRate : 44100;
        var targetChannels = Math.Clamp(reader.WaveFormat.Channels, 1, 2);

        IWaveProvider sourceProvider = reader;
        MediaFoundationResampler? resampler = null;
        try
        {
            if (reader.WaveFormat.SampleRate != targetRate || reader.WaveFormat.Channels != targetChannels)
            {
                resampler = new MediaFoundationResampler(reader, new WaveFormat(targetRate, 16, targetChannels))
                {
                    ResamplerQuality = 60,
                };
                sourceProvider = resampler;
            }

            var sp = sourceProvider.ToSampleProvider();
            var targetFrames = (int)Math.Ceiling(durSec * targetRate);
            var targetSamples = targetFrames * targetChannels;
            var floatBuf = new float[targetSamples];

            var filled = 0;
            while (filled < targetSamples)
            {
                ct.ThrowIfCancellationRequested();
                var n = sp.Read(floatBuf, filled, targetSamples - filled);
                if (n <= 0) break;
                filled += n;
            }

            if (filled < targetSamples)
                Array.Resize(ref floatBuf, filled);

            RingtoneService.ApplyFadeAndNormalizeSamples(
                floatBuf,
                targetRate,
                targetChannels,
                options.FadeIn,
                options.FadeInSeconds,
                options.FadeOut,
                options.FadeOutSeconds,
                options.NormalizeVolume);

            // Convert float [-1..1] to 16-bit PCM little-endian
            var pcm16 = new byte[floatBuf.Length * 2];
            for (var i = 0; i < floatBuf.Length; i++)
            {
                var clamped = Math.Clamp(floatBuf[i], -1f, 1f);
                var s16 = (short)(clamped * 32767f);
                pcm16[i * 2] = (byte)(s16 & 0xFF);
                pcm16[i * 2 + 1] = (byte)((s16 >> 8) & 0xFF);
            }

            return (pcm16, new WaveFormat(targetRate, 16, targetChannels));
        }
        finally
        {
            resampler?.Dispose();
        }
    }

    private static WaveStream OpenWaveStream(string path)
    {
        if (Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase))
            return new WaveFileReader(path);
        return new MediaFoundationReader(path);
    }

    private static bool IsVideoExtension(string ext) =>
        ext is "MP4" or "MOV" or "MKV" or "WEBM" or "M4V" or "AVI" or "WMV";

    private static async Task<bool> ExtractToWavWithFfmpegAsync(
        string ffmpegPath, string src, string destWav, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(src);
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-acodec");
        psi.ArgumentList.Add("pcm_s16le");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add("44100");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add(destWav);

        using var proc = Process.Start(psi);
        if (proc is null) return false;
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return proc.ExitCode == 0;
    }

    public void Dispose()
    {
        StopPreview();
        if (_mfInitialized)
        {
            try { MediaFoundationApi.Shutdown(); } catch { }
            _mfInitialized = false;
        }
    }
}
