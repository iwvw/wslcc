using WSLCC.Data;

namespace WSLCC.Core.Services;

public sealed record SessionConfig(string Name, string StoragePath, string CpuCount, string MemoryMb);

public sealed record WslcSessionOptions(
    string StoragePath,
    string CpuCount,
    string MemoryMb,
    string MaxStorageSize,
    string IdleTimeout,
    string DefaultBindingAddress,
    string HostLoopback,
    string CredentialStore);

public sealed record SettingsSnapshot(
    string SessionName,
    WslcSessionOptions SessionOptions,
    string RegistryMirror,
    int BackdropStyle,
    string Theme,
    string ComposeDirectory,
    string CloseBehavior,
    bool StartupContainersEnabled,
    bool AutoCheckUpdateEnabled,
    bool MinimizeNotifyEnabled,
    bool TrayMiniPanelEnabled,
    bool StartMinimized,
    WslcHostingMode HostingMode,
    string NavLayout);

public interface IWslcSettingsService
{
    Task<SessionConfig> GetSessionConfigAsync();
    Task SetSessionConfigAsync(SessionConfig config);
    Task<WslcSessionOptions> GetSessionOptionsAsync();
    Task SetSessionOptionsAsync(WslcSessionOptions options);
    Task<string> GetRegistryMirrorAsync();
    Task SetRegistryMirrorAsync(string mirror);
    Task<bool> GetMicaEnabledAsync();
    Task SetMicaEnabledAsync(bool enabled);
    Task<int> GetBackdropStyleAsync();
    Task SetBackdropStyleAsync(int style);
    Task<string> GetThemeAsync();
    Task SetThemeAsync(string theme);
    Task<string> GetComposeDirectoryAsync();
    Task SetComposeDirectoryAsync(string directory);
    Task<string> GetCloseBehaviorAsync();
    Task SetCloseBehaviorAsync(string behavior);
    Task<bool> GetStartupContainersEnabledAsync();
    Task SetStartupContainersEnabledAsync(bool enabled);
    Task<bool> GetAutoCheckUpdateEnabledAsync();
    Task SetAutoCheckUpdateEnabledAsync(bool enabled);
    Task<bool> GetMinimizeNotifyEnabledAsync();
    Task SetMinimizeNotifyEnabledAsync(bool enabled);
    Task<bool> GetTrayMiniPanelEnabledAsync();
    Task SetTrayMiniPanelEnabledAsync(bool enabled);
    Task<bool> GetStartMinimizedAsync();
    Task SetStartMinimizedAsync(bool enabled);
    Task<string> GetLanguageAsync();
    Task SetLanguageAsync(string language);
    Task<WslcHostingMode> GetHostingModeAsync();
    Task SetHostingModeAsync(WslcHostingMode mode);
    Task<bool> GetOnboardingCompletedAsync();
    Task SetOnboardingCompletedAsync(bool completed);
    Task<string> GetNavLayoutAsync();
    Task SetNavLayoutAsync(string layout);
    Task<Dictionary<string, string>> GetAllAsync();
    Task<SettingsSnapshot> GetSnapshotAsync();
}

public sealed class WslcSettingsService : IWslcSettingsService
{
    private const string KeyName = "session.name";
    private const string KeyPath = "session.storagePath";
    private const string KeyCpu = "session.cpuCount";
    private const string KeyMem = "session.memoryMb";
    private const string KeyMirror = "registry.mirror";
    private const string KeyMica = "ui.mica";
    private const string KeyBackdropStyle = "ui.backdropStyle";
    private const string KeyTheme = "ui.theme";
    private const string KeyComposeDir = "compose.defaultDir";
    private const string KeyCloseBehavior = "app.closeBehavior";
    private const string KeyStartupContainers = "app.startupContainers";
    private const string KeyAutoCheckUpdate = "app.autoCheckUpdate";
    private const string KeyMinimizeNotify = "app.minimizeTrayNotify";
    private const string KeyTrayMiniPanel = "app.trayMiniPanel";
    private const string KeyStartMinimized = "app.startMinimized";
    private const string KeyLanguage = "app.language";
    private const string KeyHostingMode = "app.hostingMode";
    private const string KeyOnboardingCompleted = "app.onboardingCompleted";
    private const string KeyNavLayout = "ui.navLayout";
    public const string DefaultRegistryMirror = "docker.1panel.live";

    private readonly SettingsRepository _repository;
    private readonly IWslcSettingsFileService _settingsFile;

    public WslcSettingsService(SettingsRepository repository, IWslcSettingsFileService settingsFile)
    {
        _repository = repository;
        _settingsFile = settingsFile;
    }

    public async Task<SessionConfig> GetSessionConfigAsync()
    {
        var all = await _repository.GetAllAsync();
        return new SessionConfig(
            all.TryGetValue(KeyName, out var n) ? n : WslcHost.SessionName,
            all.TryGetValue(KeyPath, out var p) ? p : string.Empty,
            all.TryGetValue(KeyCpu, out var c) ? c : string.Empty,
            all.TryGetValue(KeyMem, out var m) ? m : string.Empty);
    }

    public async Task SetSessionConfigAsync(SessionConfig config)
    {
        await _repository.SetAsync(KeyName, config.Name);
        // 空路径表示沿用官方默认，不写入显式值，避免把默认根目录固化进配置。
        if (!string.IsNullOrWhiteSpace(config.StoragePath))
            await _repository.SetAsync(KeyPath, config.StoragePath);
        await _repository.SetAsync(KeyCpu, config.CpuCount);
        await _repository.SetAsync(KeyMem, config.MemoryMb);
    }

    public async Task<WslcSessionOptions> GetSessionOptionsAsync()
    {
        var file = _settingsFile.Read();
        var all = await _repository.GetAllAsync();
        return new WslcSessionOptions(
            Normalize(file.StoragePath) ?? (all.TryGetValue(KeyPath, out var p) ? p : string.Empty),
            Normalize(file.CpuCount) ?? (all.TryGetValue(KeyCpu, out var c) ? c : string.Empty),
            Normalize(file.MemorySize) ?? (all.TryGetValue(KeyMem, out var m) ? m : string.Empty),
            Normalize(file.MaxStorageSize) ?? string.Empty,
            Normalize(file.IdleTimeout) ?? string.Empty,
            Normalize(file.DefaultBindingAddress) ?? string.Empty,
            Normalize(file.HostLoopback) ?? string.Empty,
            Normalize(file.CredentialStore) ?? "wincred");
    }

    public async Task SetSessionOptionsAsync(WslcSessionOptions options)
    {
        _settingsFile.Write(new WslcSessionFileSettings(
            ToFileValue(options.CpuCount),
            ToFileValue(options.MemoryMb),
            ToFileValue(options.MaxStorageSize),
            ToFileValue(options.StoragePath),
            ToFileValue(options.DefaultBindingAddress),
            ToFileValue(options.HostLoopback),
            ToFileValue(options.IdleTimeout),
            ToFileValue(options.CredentialStore)));

        await _repository.SetAsync(KeyPath, options.StoragePath);
        await _repository.SetAsync(KeyCpu, options.CpuCount);
        await _repository.SetAsync(KeyMem, options.MemoryMb);
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) || value == WslcSettingsFileService.DefaultSentinel ? null : value.Trim();

    private static string? ToFileValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<string> GetRegistryMirrorAsync()
        => await _repository.GetAsync(KeyMirror) ?? DefaultRegistryMirror;

    public Task SetRegistryMirrorAsync(string mirror)
        => _repository.SetAsync(KeyMirror, string.IsNullOrWhiteSpace(mirror) ? DefaultRegistryMirror : mirror.Trim());

    public async Task<bool> GetMicaEnabledAsync()
        => (await _repository.GetAsync(KeyMica)) != "0";

    public Task SetMicaEnabledAsync(bool enabled)
        => _repository.SetAsync(KeyMica, enabled ? "1" : "0");

    public async Task<int> GetBackdropStyleAsync()
    {
        var stored = await _repository.GetAsync(KeyBackdropStyle);
        if (int.TryParse(stored, out var style)) return Math.Clamp(style, 0, 2);
        return (await GetMicaEnabledAsync()) ? 1 : 2;
    }

    public Task SetBackdropStyleAsync(int style)
        => _repository.SetAsync(KeyBackdropStyle, Math.Clamp(style, 0, 2).ToString());

    public async Task<string> GetThemeAsync()
        => await _repository.GetAsync(KeyTheme) ?? "default";

    public Task SetThemeAsync(string theme)
        => _repository.SetAsync(KeyTheme, string.IsNullOrWhiteSpace(theme) ? "default" : theme.Trim());

    public async Task<string> GetComposeDirectoryAsync()
        => await _repository.GetAsync(KeyComposeDir) ?? string.Empty;

    public Task SetComposeDirectoryAsync(string directory)
        => _repository.SetAsync(KeyComposeDir, directory.Trim());

    public async Task<string> GetCloseBehaviorAsync()
        => await _repository.GetAsync(KeyCloseBehavior) ?? "ask";

    public Task SetCloseBehaviorAsync(string behavior)
        => _repository.SetAsync(KeyCloseBehavior, behavior is "tray" or "exit" ? behavior : "ask");

    public async Task<bool> GetStartupContainersEnabledAsync()
        => (await _repository.GetAsync(KeyStartupContainers)) == "1";

    public Task SetStartupContainersEnabledAsync(bool enabled)
        => _repository.SetAsync(KeyStartupContainers, enabled ? "1" : "0");

    public async Task<bool> GetAutoCheckUpdateEnabledAsync()
        => (await _repository.GetAsync(KeyAutoCheckUpdate)) != "0";

    public Task SetAutoCheckUpdateEnabledAsync(bool enabled)
        => _repository.SetAsync(KeyAutoCheckUpdate, enabled ? "1" : "0");

    public async Task<bool> GetMinimizeNotifyEnabledAsync()
        => (await _repository.GetAsync(KeyMinimizeNotify)) != "0";

    public Task SetMinimizeNotifyEnabledAsync(bool enabled)
        => _repository.SetAsync(KeyMinimizeNotify, enabled ? "1" : "0");

    public async Task<bool> GetTrayMiniPanelEnabledAsync()
        => (await _repository.GetAsync(KeyTrayMiniPanel)) != "0";

    public Task SetTrayMiniPanelEnabledAsync(bool enabled)
        => _repository.SetAsync(KeyTrayMiniPanel, enabled ? "1" : "0");

    public async Task<bool> GetStartMinimizedAsync()
        => (await _repository.GetAsync(KeyStartMinimized)) == "1";

    public Task SetStartMinimizedAsync(bool enabled)
        => _repository.SetAsync(KeyStartMinimized, enabled ? "1" : "0");

    public async Task<string> GetLanguageAsync()
        => await _repository.GetAsync(KeyLanguage) ?? "system";

    public Task SetLanguageAsync(string language)
        => _repository.SetAsync(KeyLanguage, language is "zh-Hans" or "en-US" ? language : "system");

    public async Task<WslcHostingMode> GetHostingModeAsync()
    {
        var stored = await _repository.GetAsync(KeyHostingMode);
        return stored == "manage" ? WslcHostingMode.ManageInstalled : WslcHostingMode.FullHosting;
    }

    public Task SetHostingModeAsync(WslcHostingMode mode)
        => _repository.SetAsync(KeyHostingMode, mode == WslcHostingMode.ManageInstalled ? "manage" : "full");

    public async Task<bool> GetOnboardingCompletedAsync()
        => (await _repository.GetAsync(KeyOnboardingCompleted)) == "1";

    public Task SetOnboardingCompletedAsync(bool completed)
        => _repository.SetAsync(KeyOnboardingCompleted, completed ? "1" : "0");

    public async Task<string> GetNavLayoutAsync()
        => await _repository.GetAsync(KeyNavLayout) ?? "left";

    public Task SetNavLayoutAsync(string layout)
        => _repository.SetAsync(KeyNavLayout, layout is "top" ? "top" : "left");

    public Task<Dictionary<string, string>> GetAllAsync() => _repository.GetAllAsync();

    /// <summary>单次 SQLite 读取 + 后台 YAML 读取，供设置页快速加载全部配置。</summary>
    public async Task<SettingsSnapshot> GetSnapshotAsync()
    {
        var allTask = _repository.GetAllAsync();
        var fileTask = Task.Run(() => _settingsFile.Read());
        await Task.WhenAll(allTask, fileTask).ConfigureAwait(false);

        var all = await allTask.ConfigureAwait(false);
        var file = await fileTask.ConfigureAwait(false);

        string? Get(string key) => all.TryGetValue(key, out var v) ? v : null;

        var sessionName = Get(KeyName) ?? WslcHost.SessionName;
        var sessionOptions = new WslcSessionOptions(
            Normalize(file.StoragePath) ?? Get(KeyPath) ?? string.Empty,
            Normalize(file.CpuCount) ?? Get(KeyCpu) ?? string.Empty,
            Normalize(file.MemorySize) ?? Get(KeyMem) ?? string.Empty,
            Normalize(file.MaxStorageSize) ?? string.Empty,
            Normalize(file.IdleTimeout) ?? string.Empty,
            Normalize(file.DefaultBindingAddress) ?? string.Empty,
            Normalize(file.HostLoopback) ?? string.Empty,
            Normalize(file.CredentialStore) ?? "wincred");

        int backdropStyle;
        if (int.TryParse(Get(KeyBackdropStyle), out var parsedStyle))
            backdropStyle = Math.Clamp(parsedStyle, 0, 2);
        else
            backdropStyle = Get(KeyMica) != "0" ? 1 : 2;

        return new SettingsSnapshot(
            SessionName: sessionName,
            SessionOptions: sessionOptions,
            RegistryMirror: Get(KeyMirror) ?? DefaultRegistryMirror,
            BackdropStyle: backdropStyle,
            Theme: Get(KeyTheme) ?? "default",
            ComposeDirectory: Get(KeyComposeDir) ?? string.Empty,
            CloseBehavior: Get(KeyCloseBehavior) ?? "ask",
            StartupContainersEnabled: Get(KeyStartupContainers) == "1",
            AutoCheckUpdateEnabled: Get(KeyAutoCheckUpdate) != "0",
            MinimizeNotifyEnabled: Get(KeyMinimizeNotify) != "0",
            TrayMiniPanelEnabled: Get(KeyTrayMiniPanel) != "0",
            StartMinimized: Get(KeyStartMinimized) == "1",
            HostingMode: Get(KeyHostingMode) == "manage" ? WslcHostingMode.ManageInstalled : WslcHostingMode.FullHosting,
            NavLayout: Get(KeyNavLayout) ?? "left");
    }
}