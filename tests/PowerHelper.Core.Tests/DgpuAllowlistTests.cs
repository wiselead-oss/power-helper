using PowerHelper.Abstractions;
using PowerHelper.Core;
using PowerHelper.Models;
using PowerHelper.Platform;
using PowerHelper.Services;
using Xunit;

namespace PowerHelper.Core.Tests;

public sealed class DgpuAllowlistTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"powerhelper-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    // ---------------------------------------------------------------- matching & normalization

    [Theory]
    [InlineData("  blender.exe  ", "blender.exe")]
    [InlineData("\"C:\\Program Files\\Blender\\blender.exe\"", "C:\\Program Files\\Blender\\blender.exe")]
    [InlineData("  \"davinci\" ", "davinci")]
    public void NormalizeEntry_TrimsWhitespaceAndQuotes(string raw, string expected)
    {
        Assert.Equal(expected, DgpuAllowlist.NormalizeEntry(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"\"")]
    public void NormalizeEntry_ReturnsNullForBlankEntries(string? raw)
    {
        Assert.Null(DgpuAllowlist.NormalizeEntry(raw));
    }

    [Fact]
    public void Matches_ProcessNameEntryMatchesWithOrWithoutExeCaseInsensitively()
    {
        Assert.True(DgpuAllowlist.Matches("blender", "Blender", null));
        Assert.True(DgpuAllowlist.Matches("blender.exe", "BLENDER", null));
        Assert.True(DgpuAllowlist.Matches("Blender.EXE", "blender.exe", null));
        Assert.False(DgpuAllowlist.Matches("blender.exe", "notepad", null));
    }

    [Fact]
    public void Matches_FullPathEntryRequiresExactNormalizedPath()
    {
        const string path = @"C:\Program Files\Blender Foundation\Blender\blender.exe";

        Assert.True(DgpuAllowlist.Matches(path, "blender", @"c:/program files/blender foundation/blender/blender.exe"));
        Assert.False(DgpuAllowlist.Matches(path, "blender", @"D:\Other\blender.exe"));
        Assert.False(DgpuAllowlist.Matches(path, "blender", null));
    }

    [Fact]
    public void NormalizeList_DeduplicatesEquivalentEntries()
    {
        var normalized = DgpuAllowlist.NormalizeList(
        [
            "blender",
            "Blender.exe",
            @"C:\Apps\Resolve.exe",
            @"c:/apps/resolve.exe",
            "   ",
        ]);

        Assert.Equal(2, normalized.Count);
        Assert.Equal("blender", normalized[0]);
        Assert.Equal(@"C:\Apps\Resolve.exe", normalized[1]);
    }

    // ---------------------------------------------------------------- engine policy tests

    [Fact]
    public async Task Engine_EnablesDgpuWhenAllowlistedAppStartsOnBattery_AndDisablesWhenLastAppCloses()
    {
        var gpu = new FakeGpuController(GpuState.Enabled);
        var powerSource = new FakePowerSourceMonitor(onBattery: true);
        var monitor = new FakeAppProcessMonitor();
        var launcher = new FakeAppLauncher();

        using var engine = CreateEngine(gpu, powerSource, monitor, launcher);

        // On battery with no allowlisted app running -> dGPU disabled at startup.
        Assert.Equal(GpuState.Disabled, gpu.State);

        engine.AddDgpuAllowlistApp("blender.exe");
        engine.AddDgpuAllowlistApp("resolve.exe");
        await engine.ApplyDesiredStateAsync();
        Assert.Equal(GpuState.Disabled, gpu.State);

        // First allowlisted app launches -> dGPU enables.
        monitor.SetRunning(["blender.exe"]);
        await WaitUntilAsync(() => gpu.State == GpuState.Enabled);
        Assert.Equal(GpuState.Enabled, gpu.State);
        Assert.Equal(["blender.exe"], engine.LastStatus.ActiveDgpuApps);

        // Second allowlisted app launches, then first exits -> dGPU stays enabled.
        monitor.SetRunning(["blender.exe", "resolve.exe"]);
        monitor.SetRunning(["resolve.exe"]);
        await engine.ApplyDesiredStateAsync();
        Assert.Equal(GpuState.Enabled, gpu.State);

        // Last allowlisted app exits -> dGPU disables again.
        monitor.SetRunning([]);
        await WaitUntilAsync(() => gpu.State == GpuState.Disabled);
        Assert.Equal(GpuState.Disabled, gpu.State);
    }

    [Fact]
    public async Task Engine_KeepsDgpuDisabledOnAcWhenAutoDisableOnAcEnabled_UnlessAllowlistedAppRuns()
    {
        var gpu = new FakeGpuController(GpuState.Enabled);
        var powerSource = new FakePowerSourceMonitor(onBattery: false);
        var monitor = new FakeAppProcessMonitor();
        var launcher = new FakeAppLauncher();

        using var engine = CreateEngine(gpu, powerSource, monitor, launcher);

        // Default: AC leaves dGPU enabled.
        Assert.Equal(GpuState.Enabled, gpu.State);

        // Turning on AC-off-by-default disables dGPU immediately on AC.
        engine.Settings.AutoDisableDgpuOnAc = true;
        engine.NotifySettingsChanged();
        await WaitUntilAsync(() => gpu.State == GpuState.Disabled);
        Assert.Equal(GpuState.Disabled, gpu.State);

        // Allowlisted app starts on AC -> enables dGPU.
        engine.AddDgpuAllowlistApp("blender.exe");
        monitor.SetRunning(["blender.exe"]);
        await WaitUntilAsync(() => gpu.State == GpuState.Enabled);
        Assert.Equal(GpuState.Enabled, gpu.State);

        // Allowlisted app closes on AC -> disables dGPU again.
        monitor.SetRunning([]);
        await WaitUntilAsync(() => gpu.State == GpuState.Disabled);
        Assert.Equal(GpuState.Disabled, gpu.State);

        // Clean exit restores dGPU even while on AC with AutoDisableDgpuOnAc enabled.
        engine.RestoreOnExit();
        Assert.Equal(GpuState.Enabled, gpu.State);
    }

    [Fact]
    public void Engine_DoesNotDisableDgpuOnStartup_WhenAllowlistedAppIsAlreadyRunning()
    {
        var settingsPath = Path.Combine(_tempDir, "settings.json");
        var settingsService = new SettingsService(settingsPath);
        settingsService.Save(new AppSettings
        {
            AutoDisableDgpuOnBattery = true,
            DgpuAllowlistApps = ["blender.exe"],
        });

        var gpu = new FakeGpuController(GpuState.Enabled);
        var powerSource = new FakePowerSourceMonitor(onBattery: true);
        var monitor = new FakeAppProcessMonitor(["blender.exe"]);
        var launcher = new FakeAppLauncher();

        using var engine = CreateEngine(gpu, powerSource, monitor, launcher, settingsService);

        Assert.Equal(GpuState.Enabled, gpu.State);
        Assert.Equal(0, gpu.DisableCalls);
    }

    [Fact]
    public async Task Engine_LaunchWithDgpu_EnablesGpuBeforeLaunchingApp()
    {
        var gpu = new FakeGpuController(GpuState.Enabled);
        var powerSource = new FakePowerSourceMonitor(onBattery: true);
        var monitor = new FakeAppProcessMonitor();
        var events = new List<string>();
        gpu.OnEnable = () => events.Add("gpu-enable");
        var launcher = new FakeAppLauncher(
            canLaunch: _ => true,
            onLaunch: path =>
            {
                events.Add($"launch:{path}");
                return true;
            });

        using var engine = CreateEngine(gpu, powerSource, monitor, launcher);
        Assert.Equal(GpuState.Disabled, gpu.State);

        const string appPath = @"C:\Apps\blender.exe";
        var result = await engine.LaunchWithDgpuAsync(appPath);

        Assert.Equal(LaunchWithDgpuResult.Succeeded, result);
        Assert.Equal(GpuState.Enabled, gpu.State);
        Assert.Equal(["gpu-enable", $"launch:{appPath}"], events);
    }

    [Fact]
    public async Task Engine_LaunchWithDgpu_ReDisablesGpuWhenLaunchFails()
    {
        var gpu = new FakeGpuController(GpuState.Enabled);
        var powerSource = new FakePowerSourceMonitor(onBattery: true);
        var monitor = new FakeAppProcessMonitor();
        var launcher = new FakeAppLauncher(canLaunch: _ => true, onLaunch: _ => false);

        using var engine = CreateEngine(gpu, powerSource, monitor, launcher);
        Assert.Equal(GpuState.Disabled, gpu.State);

        var result = await engine.LaunchWithDgpuAsync(@"C:\Apps\broken.exe");

        Assert.Equal(LaunchWithDgpuResult.LaunchFailed, result);
        Assert.Equal(GpuState.Disabled, gpu.State);
    }

    private PowerHelperEngine CreateEngine(
        FakeGpuController gpu,
        FakePowerSourceMonitor powerSource,
        FakeAppProcessMonitor monitor,
        FakeAppLauncher launcher,
        SettingsService? settingsService = null)
    {
        var platform = new PlatformServices(
            Gpu: gpu,
            PowerProfile: new UnsupportedPowerProfileController("test"),
            RefreshRate: new UnsupportedRefreshRateController("test"),
            Brightness: new UnsupportedBrightnessController("test"),
            BatteryConservation: new UnsupportedBatteryConservationController("test"),
            Battery: new UnknownBatteryReader(),
            PowerSource: powerSource,
            Startup: new UnsupportedStartupManager("test"),
            ProcessMonitor: monitor,
            AppLauncher: launcher);

        return new PowerHelperEngine(
            platform,
            settingsService ?? new SettingsService(Path.Combine(_tempDir, $"{Guid.NewGuid():N}.json")),
            appExitDisableDelay: TimeSpan.Zero,
            launchGracePeriod: TimeSpan.FromSeconds(5));
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }
    }

    private sealed class FakeGpuController(GpuState initial) : IGpuController
    {
        public GpuState State { get; private set; } = initial;

        public int DisableCalls { get; private set; }

        public Action? OnEnable { get; set; }

        public CapabilitySupport Support => CapabilitySupport.Supported;

        public GpuState GetState() => State;

        public bool Enable()
        {
            State = GpuState.Enabled;
            OnEnable?.Invoke();
            return true;
        }

        public bool Disable()
        {
            DisableCalls++;
            State = GpuState.Disabled;
            return true;
        }
    }

    private sealed class FakePowerSourceMonitor(bool onBattery) : IPowerSourceMonitor
    {
        private bool _onBattery = onBattery;

        public event Action<bool>? PowerSourceChanged;

        public bool IsOnBattery() => _onBattery;

        public void SetOnBattery(bool value)
        {
            _onBattery = value;
            PowerSourceChanged?.Invoke(value);
        }

        public void Dispose() => PowerSourceChanged = null;
    }

    private sealed class FakeAppProcessMonitor(IReadOnlyList<string>? initiallyRunning = null) : IAppProcessMonitor
    {
        private IReadOnlyList<string> _running = initiallyRunning ?? [];

        public CapabilitySupport Support => CapabilitySupport.Supported;

        public event Action<IReadOnlyList<string>>? RunningWatchedAppsChanged;

        public void SetWatchedApps(IReadOnlyList<string> apps)
        {
        }

        public IReadOnlyList<string> GetRunningWatchedApps() => _running;

        public void SetRunning(IReadOnlyList<string> running)
        {
            _running = running;
            RunningWatchedAppsChanged?.Invoke(running);
        }

        public void Dispose() => RunningWatchedAppsChanged = null;
    }

    private sealed class FakeAppLauncher(Func<string, bool>? canLaunch = null, Func<string, bool>? onLaunch = null) : IAppLauncher
    {
        public CapabilitySupport Support => CapabilitySupport.Supported;

        public bool CanLaunch(string entry) => canLaunch?.Invoke(entry) ?? false;

        public bool Launch(string entry) => onLaunch?.Invoke(entry) ?? false;
    }
}
