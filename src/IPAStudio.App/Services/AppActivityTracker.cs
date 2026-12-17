using System.Collections.Concurrent;
using IPAStudio.Core.Services;

namespace IPAStudio.App.Services;

/// <summary>
/// Tracks user interaction timestamps and active background/foreground work probes across
/// the entire application so intelligent auto-updates never interrupt ongoing tasks and only
/// trigger after 30+ minutes of true inactivity.
/// </summary>
public sealed class AppActivityTracker
{
    private readonly ConcurrentDictionary<string, Func<bool>> _busyProbes = new(StringComparer.OrdinalIgnoreCase);
    private long _lastActivityUtcTicks = DateTimeOffset.UtcNow.Ticks;

    /// <summary>Minimum interval for throttled high-frequency input (mouse move).</summary>
    private static readonly long MouseMoveThrottleTicks = TimeSpan.FromMilliseconds(1500).Ticks;

    /// <summary>Raised whenever explicit user/app activity resets the inactivity timer.</summary>
    public event Action? ActivityRecorded;

    public DateTimeOffset LastActivityUtc => new(Volatile.Read(ref _lastActivityUtcTicks), TimeSpan.Zero);

    /// <summary>
    /// Registers a named probe returning true whenever that subsystem is performing active work
    /// (transfers, downloads, servers, scans, audio playback, etc.).
    /// </summary>
    public void RegisterBusyProbe(string name, Func<bool> probe)
    {
        if (string.IsNullOrWhiteSpace(name) || probe is null) return;
        _busyProbes[name] = probe;
    }

    /// <summary>Records user or device activity, resetting the 30-minute inactivity timer.</summary>
    public void RecordActivity(bool throttle = false)
    {
        var nowTicks = DateTimeOffset.UtcNow.Ticks;
        if (throttle)
        {
            var prev = Volatile.Read(ref _lastActivityUtcTicks);
            if (nowTicks - prev < MouseMoveThrottleTicks)
                return;
        }

        Volatile.Write(ref _lastActivityUtcTicks, nowTicks);
        ActivityRecorded?.Invoke();
    }

    /// <summary>Returns the name of the first busy subsystem, or null when completely idle.</summary>
    public string? GetBusyReason()
    {
        foreach (var kv in _busyProbes)
        {
            try
            {
                if (kv.Value())
                    return kv.Key;
            }
            catch
            {
                // A failing probe must never break the update tracker.
            }
        }
        return null;
    }

    public bool HasActiveWork => GetBusyReason() is not null;

    /// <summary>
    /// Evaluates whether silent auto-update may start now. If any work is active, refreshes
    /// <see cref="LastActivityUtc"/> so the full 30-minute idle window begins only AFTER all
    /// tasks finish.
    /// </summary>
    public AutoUpdateGateEvaluation EvaluateAutoUpdate(
        bool autoInstallEnabled,
        bool updateReady,
        TimeSpan? idleThreshold = null)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var busyReason = GetBusyReason();
        if (busyReason is not null)
        {
            Volatile.Write(ref _lastActivityUtcTicks, nowUtc.Ticks);
        }

        return SmartAutoUpdatePolicy.Evaluate(
            autoInstallEnabled: autoInstallEnabled,
            updateReady: updateReady,
            hasActiveWork: busyReason is not null,
            lastActivityUtc: LastActivityUtc,
            nowUtc: nowUtc,
            idleThreshold: idleThreshold,
            busyReason: busyReason);
    }
}
