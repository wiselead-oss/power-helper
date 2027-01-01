using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using PowerHelper.Abstractions;
using PowerHelper.Models;

namespace PowerHelper.Windows;

/// <summary>
/// Watches running processes against the user's discrete-GPU allowlist.
///
/// <para>
/// Uses WMI ETW trace events (<c>Win32_ProcessStartTrace</c> / <c>Win32_ProcessStopTrace</c>)
/// for near-instant, near-zero-CPU detection when an allowlisted app starts or exits (Power
/// Helper already runs elevated, which these trace classes require), with a lightweight
/// fallback timer if WMI event subscriptions are unavailable. When the allowlist is empty,
/// neither watchers nor timers run.
/// </para>
/// </summary>
public sealed class WindowsAppProcessMonitor : IAppProcessMonitor
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    // Periodic safety-net interval when WMI events are active, and primary polling interval
    // when WMI event subscriptions could not be started.
    private static readonly TimeSpan WmiReconcileInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FallbackPollInterval = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private readonly System.Threading.Timer _reconcileTimer;

    private IReadOnlyList<string> _watchedApps = [];
    private HashSet<string> _watchedKeys = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _activeApps = [];

    private ManagementEventWatcher? _startWatcher;
    private ManagementEventWatcher? _stopWatcher;
    private bool _disposed;

    public CapabilitySupport Support => CapabilitySupport.Supported;

    public event Action<IReadOnlyList<string>>? RunningWatchedAppsChanged;

    public WindowsAppProcessMonitor()
    {
        _reconcileTimer = new System.Threading.Timer(
            _ => RefreshAndNotify(),
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    public void SetWatchedApps(IReadOnlyList<string> apps)
    {
        IReadOnlyList<string>? changedTo = null;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _watchedApps = DgpuAllowlist.NormalizeList(apps);
            _watchedKeys = new HashSet<string>(
                _watchedApps.Select(DgpuAllowlist.GetProcessNameKey).Where(k => k.Length > 0),
                StringComparer.OrdinalIgnoreCase);

            if (_watchedApps.Count == 0)
            {
                StopMonitoringLocked();
                if (_activeApps.Count > 0)
                {
                    _activeApps = [];
                    changedTo = _activeApps;
                }
            }
            else
            {
                StartMonitoringLocked();
                var current = ScanRunningApps(_watchedApps, _watchedKeys);
                if (!AreSameSet(_activeApps, current))
                {
                    _activeApps = current;
                    changedTo = current;
                }
            }
        }

        if (changedTo is not null)
        {
            RunningWatchedAppsChanged?.Invoke(changedTo);
        }
    }

    public IReadOnlyList<string> GetRunningWatchedApps()
    {
        IReadOnlyList<string> watched;
        HashSet<string> keys;

        lock (_gate)
        {
            if (_disposed || _watchedApps.Count == 0)
            {
                return [];
            }

            watched = _watchedApps;
            keys = _watchedKeys;
        }

        var current = ScanRunningApps(watched, keys);
        lock (_gate)
        {
            if (!_disposed)
            {
                _activeApps = current;
            }
        }

        return current;
    }

    private void StartMonitoringLocked()
    {
        var wmiReady = _startWatcher is not null && _stopWatcher is not null;
        if (!wmiReady)
        {
            wmiReady = TryStartWmiWatchersLocked();
        }

        var interval = wmiReady ? WmiReconcileInterval : FallbackPollInterval;
        _reconcileTimer.Change(interval, interval);
    }

    private void StopMonitoringLocked()
    {
        _reconcileTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        DisposeWmiWatchersLocked();
    }

    private bool TryStartWmiWatchersLocked()
    {
        DisposeWmiWatchersLocked();

        try
        {
            var startWatcher = new ManagementEventWatcher(
                new WqlEventQuery("SELECT ProcessName FROM Win32_ProcessStartTrace"));
            startWatcher.EventArrived += OnProcessTraceArrived;
            startWatcher.Start();

            var stopWatcher = new ManagementEventWatcher(
                new WqlEventQuery("SELECT ProcessName FROM Win32_ProcessStopTrace"));
            stopWatcher.EventArrived += OnProcessTraceArrived;
            stopWatcher.Start();

            _startWatcher = startWatcher;
            _stopWatcher = stopWatcher;
            return true;
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            DisposeWmiWatchersLocked();
            return false;
        }
    }

    private void DisposeWmiWatchersLocked()
    {
        DisposeWatcher(ref _startWatcher);
        DisposeWatcher(ref _stopWatcher);
    }

    private static void DisposeWatcher(ref ManagementEventWatcher? watcher)
    {
        if (watcher is null)
        {
            return;
        }

        var instance = watcher;
        watcher = null;

        try
        {
            instance.Stop();
        }
        catch (Exception)
        {
            // Best-effort cleanup on teardown.
        }

        instance.Dispose();
    }

    private void OnProcessTraceArrived(object sender, EventArrivedEventArgs e)
    {
        var processName = e.NewEvent.Properties["ProcessName"]?.Value as string;
        if (string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        var key = DgpuAllowlist.GetProcessNameKey(processName);
        lock (_gate)
        {
            if (_disposed || !_watchedKeys.Contains(key))
            {
                return;
            }
        }

        RefreshAndNotify();
    }

    private void RefreshAndNotify()
    {
        IReadOnlyList<string> watched;
        HashSet<string> keys;

        lock (_gate)
        {
            if (_disposed || _watchedApps.Count == 0)
            {
                return;
            }

            watched = _watchedApps;
            keys = _watchedKeys;
        }

        var current = ScanRunningApps(watched, keys);
        IReadOnlyList<string>? changedTo = null;

        lock (_gate)
        {
            if (!_disposed && !AreSameSet(_activeApps, current))
            {
                _activeApps = current;
                changedTo = current;
            }
        }

        if (changedTo is not null)
        {
            RunningWatchedAppsChanged?.Invoke(changedTo);
        }
    }

    private static IReadOnlyList<string> ScanRunningApps(IReadOnlyList<string> watchedApps, HashSet<string> watchedKeys)
    {
        if (watchedApps.Count == 0 || watchedKeys.Count == 0)
        {
            return [];
        }

        var matched = new List<string>();
        var runningByKey = new Dictionary<string, List<string?>>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in watchedKeys)
        {
            var needsFullPath = watchedApps.Any(entry =>
                DgpuAllowlist.IsFullPath(entry)
                && string.Equals(DgpuAllowlist.GetProcessNameKey(entry), key, StringComparison.OrdinalIgnoreCase));

            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(key);
            }
            catch (Exception)
            {
                continue;
            }

            var paths = new List<string?>(processes.Length);
            foreach (var process in processes)
            {
                using (process)
                {
                    paths.Add(needsFullPath ? TryGetProcessImagePath(process.Id) : null);
                }
            }

            if (paths.Count > 0)
            {
                runningByKey[key] = paths;
            }
        }

        foreach (var entry in watchedApps)
        {
            var key = DgpuAllowlist.GetProcessNameKey(entry);
            if (!runningByKey.TryGetValue(key, out var paths))
            {
                continue;
            }

            if (!DgpuAllowlist.IsFullPath(entry))
            {
                matched.Add(entry);
                continue;
            }

            if (paths.Any(path => DgpuAllowlist.Matches(entry, key, path)))
            {
                matched.Add(entry);
            }
        }

        return matched;
    }

    /// <summary>
    /// Queries a process's full executable path using <c>PROCESS_QUERY_LIMITED_INFORMATION</c>,
    /// which succeeds on protected/elevated processes where <see cref="Process.MainModule"/>
    /// fails with access denied.
    /// </summary>
    private static string? TryGetProcessImagePath(int processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new char[1024];
            var size = buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0
                ? new string(buffer, 0, size)
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool AreSameSet(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopMonitoringLocked();
            _reconcileTimer.Dispose();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr processHandle, uint flags, [Out] char[] exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
