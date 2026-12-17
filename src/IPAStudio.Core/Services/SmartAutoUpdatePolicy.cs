namespace IPAStudio.Core.Services;

/// <summary>Decision returned by <see cref="SmartAutoUpdatePolicy.Evaluate"/>.</summary>
public enum AutoUpdateGateState
{
    /// <summary>Auto-install is turned off or no downloaded installer is ready.</summary>
    Disabled,

    /// <summary>At least one task or active session is running — never interrupt.</summary>
    BusyWithWork,

    /// <summary>No work is running, but the app has not been idle for the required window yet.</summary>
    WaitingForIdle,

    /// <summary>Safe to launch the silent installer now.</summary>
    ReadyToInstall,
}

/// <summary>Result of evaluating whether automatic update installation may proceed.</summary>
public sealed record AutoUpdateGateEvaluation(
    AutoUpdateGateState State,
    TimeSpan IdleElapsed,
    TimeSpan RemainingIdle,
    string? BusyReason = null);

/// <summary>
/// Pure, deterministic gate for intelligent automatic updates:
/// - Never installs while any foreground or background action is active.
/// - Requires continuous app inactivity of at least <see cref="DefaultIdleThreshold"/> (30 minutes)
///   after all tasks finish and after the last user interaction.
/// </summary>
public static class SmartAutoUpdatePolicy
{
    /// <summary>Minimum continuous inactivity before automatic update installation starts.</summary>
    public static readonly TimeSpan DefaultIdleThreshold = TimeSpan.FromMinutes(30);

    public static AutoUpdateGateEvaluation Evaluate(
        bool autoInstallEnabled,
        bool updateReady,
        bool hasActiveWork,
        DateTimeOffset lastActivityUtc,
        DateTimeOffset nowUtc,
        TimeSpan? idleThreshold = null,
        string? busyReason = null)
    {
        var threshold = idleThreshold is { Ticks: > 0 } custom ? custom : DefaultIdleThreshold;

        if (!autoInstallEnabled || !updateReady)
            return new AutoUpdateGateEvaluation(AutoUpdateGateState.Disabled, TimeSpan.Zero, threshold);

        if (hasActiveWork)
            return new AutoUpdateGateEvaluation(AutoUpdateGateState.BusyWithWork, TimeSpan.Zero, threshold, busyReason);

        var elapsed = nowUtc > lastActivityUtc ? nowUtc - lastActivityUtc : TimeSpan.Zero;
        if (elapsed < threshold)
            return new AutoUpdateGateEvaluation(AutoUpdateGateState.WaitingForIdle, elapsed, threshold - elapsed);

        return new AutoUpdateGateEvaluation(AutoUpdateGateState.ReadyToInstall, elapsed, TimeSpan.Zero);
    }

    /// <summary>Whole minutes remaining (rounded up, minimum 1) for user-facing status text.</summary>
    public static int RemainingWholeMinutes(TimeSpan remaining)
        => Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
}
