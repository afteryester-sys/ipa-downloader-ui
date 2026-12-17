namespace IPAStudio.Core.Models;

/// <summary>
/// A custom ringtone currently registered on a connected iOS device
/// (inside /iTunes_Control/iTunes/Ringtones.plist and /iTunes_Control/Ringtones/).
/// </summary>
public sealed class DeviceRingtone
{
    public required string FileName { get; init; }
    public required string Name { get; init; }
    public string? Guid { get; init; }
    public long TotalTimeMs { get; init; }
    public long SizeBytes { get; init; }

    public double DurationSeconds => TotalTimeMs > 0 ? TotalTimeMs / 1000.0 : 0.0;
}

/// <summary>
/// Trimming and audio processing parameters for creating an iOS .m4r ringtone or alert tone.
/// </summary>
public sealed class RingtoneTrimOptions
{
    public double StartSeconds { get; init; }
    public double EndSeconds { get; init; }
    public double MaxDurationSeconds { get; init; } = 30.0;
    public bool FadeIn { get; init; } = true;
    public bool FadeOut { get; init; } = true;
    public double FadeInSeconds { get; init; } = 1.5;
    public double FadeOutSeconds { get; init; } = 2.0;
    public bool NormalizeVolume { get; init; }
    public string DisplayName { get; init; } = "Ringtone";

    public double EffectiveDurationSeconds =>
        Math.Clamp(EndSeconds - StartSeconds, 0.2, Math.Max(0.2, MaxDurationSeconds));
}

/// <summary>
/// Progress report emitted while encoding and pushing a ringtone to an iPhone.
/// </summary>
public readonly record struct RingtoneProgress(double Percent, string StageKey);

/// <summary>
/// Outcome of installing a custom .m4r ringtone onto an iOS device.
/// </summary>
public sealed record RingtoneInstallResult(
    bool Success,
    DeviceRingtone? Installed = null,
    string? Error = null);
