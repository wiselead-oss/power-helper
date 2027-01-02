using PowerHelper.Abstractions;
using PowerHelper.Models;
using PowerHelper.Services;
using PowerHelper.Versioning;

namespace PowerHelper.Core;

public enum GpuActionResult
{
    Succeeded,
    Failed,
    Unsupported,
    Busy,
}

public enum LaunchWithDgpuResult
{
    Succeeded,
    GpuEnableFailed,
    LaunchFailed,
    InvalidApp,
    Unsupported,
    Busy,
}

/// <summary>One consistent read of everything the tray and the window both display.</summary>
public readonly record struct StatusSnapshot(
    BatteryStatus Battery,
    GpuState Gpu,
    bool GpuPresent,
    bool OnBattery,
    IReadOnlyList<string> ActiveDgpuApps)
{
    public bool GpuEnabled => GpuPresent && Gpu != GpuState.Disabled;
}

/// <summary>
/// The single owner of settings, hardware policy and status polling, shared by every
/// surface the app has.
///
/// <para>
/// It knows nothing about which operating system it is running on. Everything that touches
/// a device arrives as <see cref="PlatformServices"/>, and every capability question is
/// answered by asking the implementation rather than by testing the platform - so a
/// half-ported OS degrades to disabled controls with reasons instead of to methods that
/// quietly return false.
/// </para>
///
/// <para>
/// Events are raised on whichever thread completed the work. Handlers are expected to
/// marshal to their own UI thread; the engine deliberately doesn't guess which that is,
/// because it has two consumers on two different message pumps.
/// </para>
/// </summary>
public sealed class PowerHelperEngine : IDisposable
{
    private const int ThrottledRefreshRateHertz = 60;

    // Slow enough to be invisible while the app sits in the tray, quick enough that a
    // percentage doesn't look frozen while someone is watching the window.
    public static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ActivePollInterval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan DefaultAppExitDisableDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultLaunchGracePeriod = TimeSpan.FromSeconds(15);

    private readonly PlatformServices _platform;
    private readonly SettingsService _settingsService;
    private readonly UpdateCheckService _updateCheckService = new();
    private readonly TimeSpan _appExitDisableDelay;
    private readonly TimeSpan _launchGracePeriod;

    // Every device call and every status read passes through this. The platform
    // implementations are all slow enough to overlap - process launches, WMI, D-Bus - and a
    // battery reader that keeps rolling samples for a charge-rate estimate would have its
    // arithmetic corrupted by two concurrent readers.
    private readonly SemaphoreSlim _hardwareGate = new(1, 1);

    private readonly System.Threading.Timer _pollTimer;
    private readonly System.Threading.Timer _appExitDisableTimer;

    private readonly object _allowlistLock = new();
    private IReadOnlyList<string> _activeDgpuApps = [];
    private DateTimeOffset _launchGraceUntilUtc = DateTimeOffset.MinValue;

    // Coalesces policy-apply requests so a transition arriving while a status read or earlier
    // apply holds _hardwareGate is never dropped, yet bursts collapse into one trailing pass.
    private int _applyRequested;
    private int _applyLoopActive;

    private bool _lowBatteryWarningShown;
    private bool _disposed;

    // The "unlock" half of the lock/unlock brightness feature: the level captured right
    // before capping it for battery, so returning to AC restores exactly what the user had
    // rather than a guessed default. Null whenever nothing is currently capped.
    private int? _brightnessBeforeCap;

    public AppSettings Settings { get; }

    public CapabilitySupport GpuSupport => _platform.Gpu.Support;

    public CapabilitySupport PowerProfileSupport => _platform.PowerProfile.Support;

    public CapabilitySupport RefreshRateSupport => _platform.RefreshRate.Support;

    public CapabilitySupport BrightnessSupport => _platform.Brightness.Support;

    public CapabilitySupport BatteryConservationSupport => _platform.BatteryConservation.Support;

    public CapabilitySupport StartupSupport => _platform.Startup.Support;

    public CapabilitySupport ProcessMonitorSupport => _platform.ProcessMonitor.Support;

    public CapabilitySupport AppLauncherSupport => _platform.AppLauncher.Support;

    /// <summary>Names the battery power profile for the UI - "Power saver", "Low Power Mode".</summary>
    public string BatteryProfileName => _platform.PowerProfile.BatteryProfileName;

    /// <summary>
    /// Registering at logon is a process launch or a file write on every platform, so the
    /// answer is cached rather than re-queried. The previous code shelled out roughly once
    /// every three seconds for as long as the settings window stayed open.
    /// </summary>
    public bool StartupRegistered { get; private set; }

    public UpdateInfo? AvailableUpdate { get; private set; }

    public StatusSnapshot LastStatus { get; private set; }

    public IReadOnlyList<string> ActiveDgpuApps
    {
        get
        {
            lock (_allowlistLock)
            {
                return _activeDgpuApps;
            }
        }
    }

    public event Action<StatusSnapshot>? StatusChanged;

    /// <summary>Raised when a setting is changed through one surface so the other can redraw.</summary>
    public event Action? SettingsChanged;

    public event Action<BatteryStatus>? LowBatteryWarning;

    public event Action<UpdateInfo>? UpdateFound;

    public PowerHelperEngine(PlatformServices platform)
        : this(platform, settingsService: null, appExitDisableDelay: null, launchGracePeriod: null)
    {
    }

    public PowerHelperEngine(
        PlatformServices platform,
        SettingsService? settingsService,
        TimeSpan? appExitDisableDelay = null,
        TimeSpan? launchGracePeriod = null)
    {
        _platform = platform;
        _settingsService = settingsService ?? new SettingsService();
        _appExitDisableDelay = appExitDisableDelay ?? DefaultAppExitDisableDelay;
        _launchGracePeriod = launchGracePeriod ?? DefaultLaunchGracePeriod;

        Settings = _settingsService.Load();
        StartupRegistered = _platform.Startup.Support.IsSupported && _platform.Startup.IsRegistered();

        // Seed watched apps before the first policy apply so launching Power Helper while an
        // allowlisted app is already open does not momentarily disable its GPU.
        if (_platform.Gpu.Support.IsSupported && _platform.ProcessMonitor.Support.IsSupported)
        {
            _platform.ProcessMonitor.SetWatchedApps(Settings.DgpuAllowlistApps);
            _activeDgpuApps = _platform.ProcessMonitor.GetRunningWatchedApps();
        }

        _appExitDisableTimer = new System.Threading.Timer(
            _ => OnAppExitDisableTimerElapsed(),
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        // Synchronous on purpose: no surface should be presented before the automatic policy
        // has been applied once, or the app would briefly report a state it hasn't
        // actually established yet.
        ApplyDesiredStateCore(_platform.PowerSource.IsOnBattery());
        LastStatus = ReadSnapshot();

        _platform.PowerSource.PowerSourceChanged += OnPowerSourceChanged;
        if (_platform.Gpu.Support.IsSupported && _platform.ProcessMonitor.Support.IsSupported)
        {
            _platform.ProcessMonitor.RunningWatchedAppsChanged += OnRunningWatchedAppsChanged;
        }

        // Power-source transitions trigger an immediate refresh, but charge % and
        // time-to-full/empty drift continuously in between, so poll too.
        _pollTimer = new System.Threading.Timer(_ => _ = RefreshStatusAsync(), null, IdlePollInterval, IdlePollInterval);
    }

    /// <summary>
    /// Polls faster while the window is on screen and backs off when it closes, rather
    /// than running one rate that is either wasteful or visibly stale.
    /// </summary>
    public void SetPollInterval(TimeSpan interval)
    {
        if (!_disposed)
        {
            _pollTimer.Change(interval, interval);
        }
    }

    // ---------------------------------------------------------------- status

    public async Task<StatusSnapshot> RefreshStatusAsync()
    {
        // A skipped tick costs nothing: another is always close behind, and waiting would
        // just queue reads against hardware that is already being read.
        if (!await _hardwareGate.WaitAsync(0).ConfigureAwait(false))
        {
            return LastStatus;
        }

        try
        {
            var snapshot = await Task.Run(ReadSnapshot).ConfigureAwait(false);
            PublishSnapshot(snapshot);
            return snapshot;
        }
        catch (Exception)
        {
            // A failed status read is cosmetic - the previous values stay on screen until
            // the next tick rather than taking the app down.
            return LastStatus;
        }
        finally
        {
            _hardwareGate.Release();
        }
    }

    private StatusSnapshot ReadSnapshot()
    {
        var battery = _platform.Battery.GetStatus();
        var onBattery = _platform.PowerSource.IsOnBattery();
        var gpuPresent = _platform.Gpu.Support.IsSupported;
        var gpu = gpuPresent ? _platform.Gpu.GetState() : GpuState.NotFound;
        return new StatusSnapshot(battery, gpu, gpuPresent, onBattery, ActiveDgpuApps);
    }

    private void PublishSnapshot(StatusSnapshot snapshot)
    {
        LastStatus = snapshot;
        EvaluateLowBatteryWarning(snapshot.Battery);
        StatusChanged?.Invoke(snapshot);
    }

    private void EvaluateLowBatteryWarning(BatteryStatus battery)
    {
        if (!Settings.LowBatteryWarningEnabled || !battery.BatteryPresent || battery.PluggedIn)
        {
            _lowBatteryWarningShown = false;
            return;
        }

        if (!_lowBatteryWarningShown && battery.PercentCharged <= Settings.LowBatteryWarningThresholdPercent)
        {
            _lowBatteryWarningShown = true;
            LowBatteryWarning?.Invoke(battery);
        }
        // Hysteresis band above the threshold avoids re-alerting on every poll while
        // hovering right at the cutoff.
        else if (battery.PercentCharged > Settings.LowBatteryWarningThresholdPercent + 5)
        {
            _lowBatteryWarningShown = false;
        }
    }

    // ---------------------------------------------------------------- settings

    /// <summary>
    /// Persists whatever the caller just changed on <see cref="Settings"/>, tells the other
    /// surfaces, and re-applies the automatic policy in the background so no UI thread is
    /// ever held while a device call runs.
    /// </summary>
    public void NotifySettingsChanged()
    {
        _settingsService.Save(Settings);
        SettingsChanged?.Invoke();
        _ = ApplyDesiredStateAsync();
    }

    public bool AddDgpuAllowlistApp(string rawEntry)
    {
        var normalized = DgpuAllowlist.NormalizeEntry(rawEntry);
        if (normalized is null)
        {
            return false;
        }

        if (Settings.DgpuAllowlistApps.Any(existing => DgpuAllowlist.AreEquivalent(existing, normalized)))
        {
            return false;
        }

        Settings.DgpuAllowlistApps.Add(normalized);
        SyncProcessMonitorWithSettings();
        NotifySettingsChanged();
        return true;
    }

    public bool RemoveDgpuAllowlistApp(string entry)
    {
        var index = Settings.DgpuAllowlistApps.FindIndex(existing => DgpuAllowlist.AreEquivalent(existing, entry));
        if (index < 0)
        {
            return false;
        }

        Settings.DgpuAllowlistApps.RemoveAt(index);
        SyncProcessMonitorWithSettings();
        NotifySettingsChanged();
        return true;
    }

    private void SyncProcessMonitorWithSettings()
    {
        if (!_platform.Gpu.Support.IsSupported || !_platform.ProcessMonitor.Support.IsSupported)
        {
            return;
        }

        _platform.ProcessMonitor.SetWatchedApps(Settings.DgpuAllowlistApps);
        var active = _platform.ProcessMonitor.GetRunningWatchedApps();
        lock (_allowlistLock)
        {
            _activeDgpuApps = active;
        }
    }

    public async Task<bool> SetStartupAsync(bool enabled)
    {
        if (!_platform.Startup.Support.IsSupported)
        {
            return false;
        }

        var succeeded = await Task.Run(() => enabled ? _platform.Startup.Register() : _platform.Startup.Unregister())
            .ConfigureAwait(false);

        // Re-query rather than trust the action's own return value, so every surface
        // reflects what the OS actually did, not what we asked it to do.
        StartupRegistered = await Task.Run(_platform.Startup.IsRegistered).ConfigureAwait(false);
        SettingsChanged?.Invoke();
        return succeeded && StartupRegistered == enabled;
    }

    // ---------------------------------------------------------------- gpu

    /// <summary>
    /// A direct, one-off override of whatever the automatic policy last set - useful when
    /// the discrete GPU is needed right now despite being on battery. It is not sticky: the
    /// next power-source transition or allowlisted-app transition re-applies the automatic
    /// policy over this choice.
    /// </summary>
    public async Task<GpuActionResult> ToggleGpuManuallyAsync()
    {
        if (!_platform.Gpu.Support.IsSupported)
        {
            return GpuActionResult.Unsupported;
        }

        // A device switch takes long enough on real hardware that a second request arriving
        // mid-run would race the first and leave the adapter in whichever state finished last.
        if (!await _hardwareGate.WaitAsync(0).ConfigureAwait(false))
        {
            return GpuActionResult.Busy;
        }

        try
        {
            var succeeded = await Task.Run(() =>
                _platform.Gpu.GetState() == GpuState.Disabled
                    ? _platform.Gpu.Enable()
                    : _platform.Gpu.Disable()).ConfigureAwait(false);

            PublishSnapshot(await Task.Run(ReadSnapshot).ConfigureAwait(false));
            return succeeded ? GpuActionResult.Succeeded : GpuActionResult.Failed;
        }
        catch (Exception)
        {
            return GpuActionResult.Failed;
        }
        finally
        {
            _hardwareGate.Release();
        }
    }

    public bool CanLaunchApp(string entry) =>
        _platform.Gpu.Support.IsSupported
        && _platform.AppLauncher.Support.IsSupported
        && _platform.AppLauncher.CanLaunch(entry);

    /// <summary>
    /// Enables the discrete GPU before launching <paramref name="entry"/>, so applications
    /// that enumerate DXGI/Vulkan/CUDA adapters during startup see the adapter immediately.
    /// Holds a short grace window while the process starts so background policy checks do not
    /// turn the GPU back off before the process appears in the monitor.
    /// </summary>
    public async Task<LaunchWithDgpuResult> LaunchWithDgpuAsync(string entry)
    {
        if (!_platform.Gpu.Support.IsSupported || !_platform.AppLauncher.Support.IsSupported)
        {
            return LaunchWithDgpuResult.Unsupported;
        }

        var normalized = DgpuAllowlist.NormalizeEntry(entry);
        if (normalized is null || !_platform.AppLauncher.CanLaunch(normalized))
        {
            return LaunchWithDgpuResult.InvalidApp;
        }

        if (!await _hardwareGate.WaitAsync(0).ConfigureAwait(false))
        {
            return LaunchWithDgpuResult.Busy;
        }

        try
        {
            var gpuReady = await Task.Run(() =>
                _platform.Gpu.GetState() != GpuState.Disabled || _platform.Gpu.Enable()).ConfigureAwait(false);

            if (!gpuReady)
            {
                PublishSnapshot(await Task.Run(ReadSnapshot).ConfigureAwait(false));
                return LaunchWithDgpuResult.GpuEnableFailed;
            }

            lock (_allowlistLock)
            {
                _launchGraceUntilUtc = DateTimeOffset.UtcNow + _launchGracePeriod;
            }

            var launched = await Task.Run(() => _platform.AppLauncher.Launch(normalized)).ConfigureAwait(false);
            if (!launched)
            {
                lock (_allowlistLock)
                {
                    _launchGraceUntilUtc = DateTimeOffset.MinValue;
                }

                // Do not leave the dGPU stranded on if the launch itself failed.
                await Task.Run(() => ApplyGpuState(_platform.PowerSource.IsOnBattery())).ConfigureAwait(false);
                PublishSnapshot(await Task.Run(ReadSnapshot).ConfigureAwait(false));
                return LaunchWithDgpuResult.LaunchFailed;
            }

            if (_platform.ProcessMonitor.Support.IsSupported)
            {
                var active = await Task.Run(_platform.ProcessMonitor.GetRunningWatchedApps).ConfigureAwait(false);
                lock (_allowlistLock)
                {
                    _activeDgpuApps = active;
                }
            }

            // Re-evaluate once the grace window elapses in case the launched process exited
            // immediately or spawned a different executable not in the allowlist.
            if (!_disposed && _launchGracePeriod > TimeSpan.Zero)
            {
                _appExitDisableTimer.Change(_launchGracePeriod + TimeSpan.FromMilliseconds(250), Timeout.InfiniteTimeSpan);
            }

            PublishSnapshot(await Task.Run(ReadSnapshot).ConfigureAwait(false));
            return LaunchWithDgpuResult.Succeeded;
        }
        catch (Exception)
        {
            return LaunchWithDgpuResult.LaunchFailed;
        }
        finally
        {
            _hardwareGate.Release();
        }
    }

    // ---------------------------------------------------------------- policy

    private void OnPowerSourceChanged(bool onBattery) => _ = ApplyDesiredStateAsync();

    private void OnRunningWatchedAppsChanged(IReadOnlyList<string> activeApps)
    {
        bool transitionedToActive;
        bool transitionedToIdle;

        lock (_allowlistLock)
        {
            var hadActive = _activeDgpuApps.Count > 0;
            var hasActive = activeApps.Count > 0;

            _activeDgpuApps = activeApps;
            transitionedToActive = !hadActive && hasActive;
            transitionedToIdle = hadActive && !hasActive;

            if (transitionedToIdle)
            {
                // The app was observed running and has now exited, so no launch grace remains.
                _launchGraceUntilUtc = DateTimeOffset.MinValue;
            }
        }

        if (_disposed)
        {
            return;
        }

        if (transitionedToActive)
        {
            _appExitDisableTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _ = ApplyDesiredStateAsync();
        }
        else if (transitionedToIdle)
        {
            if (_appExitDisableDelay <= TimeSpan.Zero)
            {
                _ = ApplyDesiredStateAsync();
            }
            else
            {
                // Brief debounce prevents flapping the PCI device if an app restarts itself
                // (e.g. a splash screen or updater handing off to the main process).
                _appExitDisableTimer.Change(_appExitDisableDelay, Timeout.InfiniteTimeSpan);
                _ = RefreshStatusAsync();
            }
        }
        else
        {
            // Active app list changed while staying non-empty (e.g. second app opened/closed):
            // update status labels without touching hardware.
            _ = RefreshStatusAsync();
        }
    }

    private void OnAppExitDisableTimerElapsed()
    {
        if (_disposed)
        {
            return;
        }

        bool stillIdle;
        lock (_allowlistLock)
        {
            stillIdle = _activeDgpuApps.Count == 0 && DateTimeOffset.UtcNow >= _launchGraceUntilUtc;
        }

        if (stillIdle)
        {
            _ = ApplyDesiredStateAsync();
        }
    }

    /// <summary>
    /// Re-applies the automatic policy without blocking the caller. Concurrent requests are
    /// coalesced into a single trailing pass so a power-source or allowlisted-app transition
    /// arriving while a status read holds the gate is never lost.
    /// </summary>
    public async Task ApplyDesiredStateAsync()
    {
        Volatile.Write(ref _applyRequested, 1);
        if (Interlocked.CompareExchange(ref _applyLoopActive, 1, 0) != 0)
        {
            return;
        }

        try
        {
            while (!_disposed && Interlocked.Exchange(ref _applyRequested, 0) == 1)
            {
                await _hardwareGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_disposed)
                    {
                        return;
                    }

                    var onBattery = _platform.PowerSource.IsOnBattery();
                    await Task.Run(() => ApplyDesiredStateCore(onBattery)).ConfigureAwait(false);
                    PublishSnapshot(await Task.Run(ReadSnapshot).ConfigureAwait(false));
                }
                catch (Exception)
                {
                    // Implementations already report failure through their return values; a throw
                    // here means something unexpected, and the next transition will retry.
                }
                finally
                {
                    _hardwareGate.Release();
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _applyLoopActive, 0);

            // Re-check once after releasing _applyLoopActive in case another caller set
            // _applyRequested right before the loop exited.
            if (!_disposed && Volatile.Read(ref _applyRequested) == 1)
            {
                _ = ApplyDesiredStateAsync();
            }
        }
    }

    private void ApplyDesiredStateCore(bool onBattery)
    {
        ApplyGpuState(onBattery);
        ApplyPowerProfile(onBattery);
        ApplyRefreshRate(onBattery);
        ApplyBrightness(onBattery);
        ApplyBatteryConservation();
    }

    private void ApplyGpuState(bool onBattery)
    {
        if (!_platform.Gpu.Support.IsSupported)
        {
            return;
        }

        var policyWantsDisable = onBattery
            ? Settings.AutoDisableDgpuOnBattery
            : Settings.AutoDisableDgpuOnAc;

        bool keepOnForApp;
        lock (_allowlistLock)
        {
            keepOnForApp = _activeDgpuApps.Count > 0 || DateTimeOffset.UtcNow < _launchGraceUntilUtc;
        }

        var shouldDisable = policyWantsDisable && !keepOnForApp;
        var currentState = _platform.Gpu.GetState();

        if (shouldDisable && currentState != GpuState.Disabled)
        {
            _platform.Gpu.Disable();
        }
        else if (!shouldDisable && currentState == GpuState.Disabled)
        {
            _platform.Gpu.Enable();
        }
    }

    private void ApplyPowerProfile(bool onBattery)
    {
        if (!Settings.AutoSwitchPowerPlanOnBattery || !_platform.PowerProfile.Support.IsSupported)
        {
            return;
        }

        if (onBattery)
        {
            _platform.PowerProfile.ApplyBatteryProfile();
        }
        else
        {
            // Never the platform's maximum-performance profile. On Windows that pins the
            // CPU's minimum clock state at 100% even at idle, which ramps the fan from
            // sustained clock speed rather than from actual heat. Performance stays a
            // manual choice the user makes in the OS.
            _platform.PowerProfile.ApplyPluggedInProfile();
        }
    }

    private void ApplyRefreshRate(bool onBattery)
    {
        if (!Settings.ThrottleRefreshRateOnBattery || !_platform.RefreshRate.Support.IsSupported)
        {
            return;
        }

        if (onBattery)
        {
            _platform.RefreshRate.ThrottleToLowRate();
        }
        else
        {
            _platform.RefreshRate.RestoreNativeRate();
        }
    }

    private void ApplyBrightness(bool onBattery)
    {
        if (!_platform.Brightness.Support.IsSupported)
        {
            return;
        }

        if (Settings.CapBrightnessOnBattery && onBattery)
        {
            // Lock: remember whatever the level was right before capping, but only on the
            // transition into a capped state - re-running this while already capped (e.g.
            // a periodic re-apply) must not overwrite the saved level with the capped value.
            _brightnessBeforeCap ??= _platform.Brightness.GetPercent();

            _platform.Brightness.SetPercent(Settings.BatteryBrightnessPercent);
        }
        else if (_brightnessBeforeCap is { } saved)
        {
            // Unlock: restore exactly what the user had, then clear so the next cap starts
            // from a fresh capture instead of restoring a now-stale remembered value.
            _platform.Brightness.SetPercent(saved);
            _brightnessBeforeCap = null;
        }
    }

    private void ApplyBatteryConservation()
    {
        if (!_platform.BatteryConservation.Support.IsSupported)
        {
            return;
        }

        _platform.BatteryConservation.SetEnabled(Settings.BatteryConservationModeEnabled);
    }

    // ---------------------------------------------------------------- updates

    public async Task<UpdateInfo?> CheckForUpdatesAsync(SemanticVersion currentVersion)
    {
        var update = await _updateCheckService.CheckForUpdateAsync(currentVersion).ConfigureAwait(false);
        if (update is { } found)
        {
            AvailableUpdate = found;
            UpdateFound?.Invoke(found);
        }

        return update;
    }

    // ---------------------------------------------------------------- shutdown

    /// <summary>
    /// Leaving the GPU disabled, the refresh rate throttled, or a battery-saver profile
    /// active with no running process to undo it would strand the user in that state, so a
    /// clean exit always restores. This is the app's central bargain - anything added to
    /// <see cref="ApplyDesiredStateCore"/> has to be undone here.
    /// </summary>
    public void RestoreOnExit()
    {
        if (_platform.Gpu.Support.IsSupported && _platform.Gpu.GetState() == GpuState.Disabled)
        {
            _platform.Gpu.Enable();
        }

        if (Settings.ThrottleRefreshRateOnBattery && _platform.RefreshRate.Support.IsSupported)
        {
            _platform.RefreshRate.RestoreNativeRate();
        }

        if (Settings.AutoSwitchPowerPlanOnBattery && _platform.PowerProfile.Support.IsSupported)
        {
            _platform.PowerProfile.ApplyPluggedInProfile();
        }

        if (_brightnessBeforeCap is { } savedBrightness)
        {
            _platform.Brightness.SetPercent(savedBrightness);
            _brightnessBeforeCap = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pollTimer.Dispose();
        _appExitDisableTimer.Dispose();
        _platform.ProcessMonitor.RunningWatchedAppsChanged -= OnRunningWatchedAppsChanged;
        _platform.ProcessMonitor.Dispose();
        _platform.PowerSource.PowerSourceChanged -= OnPowerSourceChanged;
        _platform.PowerSource.Dispose();
        _hardwareGate.Dispose();
    }

    /// <summary>The low rate every platform throttles to. 60 Hz is universally supported.</summary>
    public static int ThrottledRefreshRate => ThrottledRefreshRateHertz;
}
