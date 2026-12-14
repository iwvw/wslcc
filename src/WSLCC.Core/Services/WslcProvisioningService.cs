using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WSLCC.Core.Cli;

namespace WSLCC.Core.Services;

public enum WslcLifecycleStage
{
    Unknown,
    NotInstalled,
    Installing,
    RebootRequired,
    Installed,
    Running,
    Degraded,
}

public enum WslcHostingMode
{
    ManageInstalled,
    FullHosting,
}

public sealed record WslcFeatureState(string FeatureName, string DisplayName, bool Enabled, bool RebootPending);

public sealed record WslcHealthReport(
    bool PackagePresent,
    bool ComponentsReady,
    bool SessionManagerReachable,
    bool DataPlaneResponsive,
    string Summary);

public sealed record WslcProvisioningState(
    WslcLifecycleStage Stage,
    string? InstalledVersion,
    string? LatestVersion,
    bool HasUpdate,
    bool RebootRequired,
    IReadOnlyList<WslcFeatureState> Features,
    WslcHealthReport Health);

public sealed record ProvisioningResult(bool Success, string Message, bool RebootRequired);

public interface IWslcProvisioningService
{
    Task<WslcProvisioningState> GetStateAsync(CancellationToken ct = default);

    Task<WslcProvisioningState> GetStateAsync(bool includeLatestVersion, CancellationToken ct = default);

    Task<ProvisioningResult> InstallAsync(bool enableComponents, IProgress<string>? progress = null, CancellationToken ct = default);

    Task<ProvisioningResult> UpgradeAsync(IProgress<string>? progress = null, CancellationToken ct = default);

    Task<ProvisioningResult> UninstallAsync(bool removeData, IProgress<string>? progress = null, CancellationToken ct = default);

    Task<ProvisioningResult> EnableComponentsAsync(IProgress<string>? progress = null, CancellationToken ct = default);

    Task<WslcHealthReport> DiagnoseHealthAsync(CancellationToken ct = default);
}

public sealed partial class WslcProvisioningService : IWslcProvisioningService
{
    private const string VmPlatformFeature = "VirtualMachinePlatform";
    private const string WslFeature = "Microsoft-Windows-Subsystem-Linux";

    private readonly WslcRunner _runner;
    private readonly IElevatedRunner _elevated;
    private readonly IWslcInstallService _install;
    private readonly IWslcSettingsFileService _settingsFile;

    public WslcProvisioningService(
        WslcRunner runner, IElevatedRunner elevated, IWslcInstallService install, IWslcSettingsFileService settingsFile)
    {
        _runner = runner;
        _elevated = elevated;
        _install = install;
        _settingsFile = settingsFile;
    }

    public async Task<WslcProvisioningState> GetStateAsync(CancellationToken ct = default)
        => await GetStateAsync(includeLatestVersion: true, ct).ConfigureAwait(false);

    /// <summary>
    /// 读取托管状态。<paramref name="includeLatestVersion"/> 为 false 时跳过
    /// GitHub 网络请求，只做本地探测（组件状态、wslc 版本、健康检查），
    /// 用于设置页打开这类需要快速返回的场景。
    /// </summary>
    public async Task<WslcProvisioningState> GetStateAsync(bool includeLatestVersion, CancellationToken ct = default)
    {
        // 三段探测相互独立且全部放在后台线程并行执行，避免阻塞 UI 线程，
        // 同时只做一次 WMI 查询，把总耗时从「串行求和」压到「并行取最大」。
        var featuresTask = ReadFeaturesAsync(ct);
        var runtimeTask = ProbeWslcRuntimeAsync(ct);
        var versionTask = ReadInstalledVersionAsync(ct);

        await Task.WhenAll(featuresTask, runtimeTask, versionTask).ConfigureAwait(false);

        var features = await featuresTask.ConfigureAwait(false);
        var runtime = await runtimeTask.ConfigureAwait(false);
        var installed = await versionTask.ConfigureAwait(false);

        var componentsReady = features.All(f => f.Enabled);
        var health = new WslcHealthReport(
            runtime.PackagePresent,
            componentsReady,
            runtime.SessionManagerReachable,
            runtime.DataPlaneResponsive,
            runtime.Summary);

        string? latest = null;
        if (includeLatestVersion)
        {
            var installInfo = await _install.GetStatusAsync(ct).ConfigureAwait(false);
            latest = installInfo.LatestWslVersion;
        }

        var hasUpdate = installed is not null
            && latest is not null
            && Version.TryParse(installed, out var current)
            && Version.TryParse(latest, out var newest)
            && newest > current;

        var rebootPending = features.Any(f => f.RebootPending) || IsRebootPending();

        var stage = DetermineStage(health, rebootPending, installed);

        return new WslcProvisioningState(
            stage, installed, latest, hasUpdate, rebootPending, features, health);
    }

    private async Task<string?> ReadInstalledVersionAsync(CancellationToken ct)
    {
        try
        {
            using var versionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            versionCts.CancelAfter(TimeSpan.FromSeconds(3));
            var json = await _runner.RunAsync(
                ["version", "--format", "json"],
                new WslcRunner.RunOptions(CheckOutputForErrors: false), versionCts.Token).ConfigureAwait(false);
            return ParseClientVersion(json);
        }
        catch
        {
            return null;
        }
    }

    private static WslcLifecycleStage DetermineStage(WslcHealthReport health, bool rebootPending, string? installed)
    {
        if (!health.PackagePresent) return WslcLifecycleStage.NotInstalled;
        if (rebootPending) return WslcLifecycleStage.RebootRequired;
        if (!health.ComponentsReady) return WslcLifecycleStage.Degraded;
        if (installed is null) return WslcLifecycleStage.Degraded;
        if (!health.DataPlaneResponsive) return WslcLifecycleStage.Degraded;
        return health.SessionManagerReachable ? WslcLifecycleStage.Running : WslcLifecycleStage.Installed;
    }

    public async Task<WslcHealthReport> DiagnoseHealthAsync(CancellationToken ct = default)
    {
        var featuresTask = ReadFeaturesAsync(ct);
        var runtimeTask = ProbeWslcRuntimeAsync(ct);
        await Task.WhenAll(featuresTask, runtimeTask).ConfigureAwait(false);

        var components = await featuresTask.ConfigureAwait(false);
        var runtime = await runtimeTask.ConfigureAwait(false);
        return new WslcHealthReport(
            runtime.PackagePresent,
            components.All(f => f.Enabled),
            runtime.SessionManagerReachable,
            runtime.DataPlaneResponsive,
            runtime.Summary);
    }

    private sealed record WslcRuntimeProbe(
        bool PackagePresent,
        bool SessionManagerReachable,
        bool DataPlaneResponsive,
        string Summary);

    private async Task<WslcRuntimeProbe> ProbeWslcRuntimeAsync(CancellationToken ct)
    {
        var packagePresent = await Task.Run(() => File.Exists(ResolveWslcPath()), ct).ConfigureAwait(false);
        if (!packagePresent)
        {
            return new WslcRuntimeProbe(false, false, false, "未检测到 wslc，WSL 容器组件尚未安装。");
        }

        var sessionManagerReachable = false;
        var dataPlaneResponsive = false;

        try
        {
            using var infoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            infoCts.CancelAfter(TimeSpan.FromSeconds(3));
            var info = await _runner.RunAsync(
                ["info", "--format", "json"],
                new WslcRunner.RunOptions(CheckOutputForErrors: false), infoCts.Token).ConfigureAwait(false);
            sessionManagerReachable = info.Contains("\"Server\"", StringComparison.Ordinal);
        }
        catch
        {
            sessionManagerReachable = false;
        }

        // 官方实现：info --format json 在会话服务不可达时整条命令失败，
        // 因此「info 成功但数据面命令失败」是会话虚拟机残留的可靠信号。
        // 这里用短超时探测，避免僵尸会话状态下卡住。
        if (sessionManagerReachable)
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await _runner.RunAsync(
                    ["list", "--format", "json"],
                    new WslcRunner.RunOptions(CheckOutputForErrors: false), probeCts.Token).ConfigureAwait(false);
                dataPlaneResponsive = true;
            }
            catch
            {
                dataPlaneResponsive = false;
            }
        }

        var summary = (sessionManagerReachable, dataPlaneResponsive) switch
        {
            (true, true) => "WSL 容器运行正常。",
            (true, false) => "会话管理器可达但数据面命令失败（常见于会话虚拟机残留），通常需要重启系统恢复。",
            (false, _) => "会话管理器不可达，容器功能暂不可用。",
        };

        return new WslcRuntimeProbe(true, sessionManagerReachable, dataPlaneResponsive, summary);
    }

    public async Task<ProvisioningResult> InstallAsync(
        bool enableComponents, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (enableComponents)
        {
            var components = await EnableComponentsAsync(progress, ct).ConfigureAwait(false);
            if (!components.Success) return components;
            if (components.RebootRequired)
                return new ProvisioningResult(true, "已启用所需系统组件，请重启后再继续安装 WSL 容器。", true);
        }

        progress?.Report("正在通过 wsl --install 安装 WSL 容器组件（可能需要几分钟）...");
        var result = await _elevated.RunAsync(
            "wsl.exe", ["--install", "--no-distribution", "--no-launch"], ct).ConfigureAwait(false);

        if (result.Success)
            return new ProvisioningResult(true, "WSL 容器组件安装完成。", false);

        progress?.Report("wsl --install 失败，尝试改用 Web 下载通道重试...");
        var webRetry = await _elevated.RunAsync(
            "wsl.exe", ["--install", "--no-distribution", "--no-launch", "--web-download"], ct).ConfigureAwait(false);
        if (webRetry.Success)
            return new ProvisioningResult(true, "WSL 容器组件安装完成（Web 下载通道）。", false);

        progress?.Report("两条官方通道均失败，回退到 MSI 静默安装...");
        var fallback = await InstallFromMsiAsync(progress, ct).ConfigureAwait(false);
        if (fallback.Success) return fallback;

        return new ProvisioningResult(false,
            $"安装失败。wsl --install：{Truncate(result.Output)}；MSI：{Truncate(fallback.Message)}", false);
    }

    private async Task<ProvisioningResult> InstallFromMsiAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var info = await _install.GetStatusAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(info.LatestWslVersion))
            return new ProvisioningResult(false, "无法确定可用的 WSL 版本，MSI 回退中止。", false);

        var version = info.LatestWslVersion;
        var url = $"https://github.com/microsoft/WSL/releases/download/{version}/wsl.{version}.0.x64.msi";
        var target = Path.Combine(Path.GetTempPath(), $"wsl.{version}.0.x64.msi");

        progress?.Report($"下载 WSL {version} MSI 安装包...");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("WSLCC/1.0");
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var targetStream = File.Create(target);
            await source.CopyToAsync(targetStream, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new ProvisioningResult(false, $"下载 MSI 失败：{ex.Message}", false);
        }

        progress?.Report("静默安装 MSI...");
        var result = await _elevated.RunAsync(
            "msiexec.exe",
            ["/i", target, "/qn", "/norestart", "/L*v", Path.Combine(Path.GetTempPath(), "wslcc-wsl-msi.log")],
            ct).ConfigureAwait(false);

        if (result.ExitCode is 0 or 3010)
        {
            var reboot = result.ExitCode == 3010;
            return new ProvisioningResult(true,
                reboot ? "MSI 安装完成，需要重启系统。" : "MSI 安装完成。", reboot);
        }

        return new ProvisioningResult(false, $"MSI 安装失败（退出码 {result.ExitCode}）：{Truncate(result.Output)}", false);
    }

    public async Task<ProvisioningResult> UpgradeAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        progress?.Report("正在通过 wsl --update 升级 WSL 容器组件...");
        var result = await _elevated.RunAsync("wsl.exe", ["--update"], ct).ConfigureAwait(false);
        if (result.Success)
            return new ProvisioningResult(true, "WSL 容器组件已更新到最新版。", false);

        progress?.Report("wsl --update 失败，尝试改用 Web 下载通道重试...");
        var webRetry = await _elevated.RunAsync("wsl.exe", ["--update", "--web-download"], ct).ConfigureAwait(false);
        if (webRetry.Success)
            return new ProvisioningResult(true, "WSL 容器组件已更新到最新版（Web 下载通道）。", false);

        progress?.Report("两条官方通道均失败，回退到 MSI 升级...");
        var fallback = await InstallFromMsiAsync(progress, ct).ConfigureAwait(false);
        if (fallback.Success) return fallback;

        return new ProvisioningResult(false,
            $"升级失败。wsl --update：{Truncate(result.Output)}；MSI：{Truncate(fallback.Message)}", false);
    }

    public async Task<ProvisioningResult> UninstallAsync(
        bool removeData, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        progress?.Report("正在停止 WSL 会话...");
        try
        {
            await _runner.RunAsync(
                ["system", "session", "terminate"],
                new WslcRunner.RunOptions(CheckOutputForErrors: false), ct).ConfigureAwait(false);
        }
        catch
        {
        }

        progress?.Report("正在卸载 WSL 容器组件...");
        var result = await _elevated.RunAsync("wsl.exe", ["--uninstall"], ct).ConfigureAwait(false);

        var uninstalled = result.Success;
        var detail = string.Empty;
        if (!uninstalled)
        {
            // MSI 安装的 WSL 没有 wsl --uninstall 路径，按注册表卸载项走 msiexec。
            progress?.Report("wsl --uninstall 不可用，尝试按 MSI 卸载...");
            var productCode = await FindWslProductCodeAsync(ct).ConfigureAwait(false);
            if (productCode is null)
                return new ProvisioningResult(false, $"卸载失败：{Truncate(result.Output)}", false);

            var msi = await _elevated.RunAsync(
                "msiexec.exe", ["/x", productCode, "/qn", "/norestart"], ct).ConfigureAwait(false);
            uninstalled = msi.ExitCode is 0 or 3010;
            detail = uninstalled ? "（MSI 卸载）" : $"（msiexec 退出码 {msi.ExitCode}）";
            if (!uninstalled)
                return new ProvisioningResult(false, $"卸载失败：{Truncate(msi.Output)}", false);
        }

        if (removeData)
        {
            progress?.Report("正在删除容器数据目录...");
            var removed = RemoveDataDirectories(_settingsFile);
            return new ProvisioningResult(true,
                removed.Count == 0
                    ? $"WSL 容器组件已卸载{detail}。"
                    : $"WSL 容器组件已卸载{detail}，并删除数据目录：{string.Join("、", removed)}。", false);
        }

        return new ProvisioningResult(true, $"WSL 容器组件已卸载{detail}，容器数据保留。", false);
    }

    private async Task<string?> FindWslProductCodeAsync(CancellationToken ct)
    {
        const string script = @"
$paths = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*','HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
Get-ItemProperty $paths -ErrorAction SilentlyContinue |
  Where-Object { $_.DisplayName -eq 'Windows Subsystem for Linux' } |
  ForEach-Object { $_.PSChildName }";
        var result = await _elevated.RunScriptAsync(script, ct).ConfigureAwait(false);
        foreach (var line in result.Output.Split('\n'))
        {
            var value = line.Trim();
            if (value.StartsWith('{') && value.EndsWith('}')) return value;
        }
        return null;
    }

    public async Task<ProvisioningResult> EnableComponentsAsync(
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var features = await ReadFeaturesAsync(ct).ConfigureAwait(false);
        var disabled = features.Where(f => !f.Enabled).Select(f => f.FeatureName).ToList();
        if (disabled.Count == 0)
            return new ProvisioningResult(true, "所需系统组件已全部启用。", IsRebootPending());

        progress?.Report($"正在启用系统组件：{string.Join("、", disabled)}...");
        var args = new List<string> { "/online", "/enable-feature" };
        foreach (var feature in disabled)
        {
            args.Add("/featurename:" + feature);
        }
        args.Add("/all");
        args.Add("/norestart");

        var result = await _elevated.RunAsync("dism.exe", args, ct).ConfigureAwait(false);
        var reboot = result.ExitCode == 3010 || IsRebootPending();
        if (result.ExitCode is 0 or 3010)
            return new ProvisioningResult(true,
                reboot ? "系统组件已启用，需要重启系统后生效。" : "系统组件已启用。", reboot);

        return new ProvisioningResult(false, $"启用系统组件失败（退出码 {result.ExitCode}）：{Truncate(result.Output)}", false);
    }

    private static readonly (string FeatureName, string FallbackDisplay)[] TrackedFeatures =
    [
        (VmPlatformFeature, "虚拟机平台"),
        (WslFeature, "适用于 Linux 的 Windows 子系统"),
    ];

    /// <summary>
    /// 查询系统组件状态。
    /// 关键：走 WMI（Win32_OptionalFeature），非提权即可读；
    /// 必须放在 Task.Run 后台线程中并合并为单次 WMI 查询，防止阻塞 UI 线程。
    /// </summary>
    private static Task<IReadOnlyList<WslcFeatureState>> ReadFeaturesAsync(CancellationToken ct)
        => Task.Run<IReadOnlyList<WslcFeatureState>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            var found = new Dictionary<string, WslcFeatureState>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var where = string.Join(" OR ", TrackedFeatures.Select(f => $"Name = '{f.FeatureName}'"));
                using var searcher = new System.Management.ManagementObjectSearcher(
                    $"SELECT Name, Caption, InstallState FROM Win32_OptionalFeature WHERE {where}");
                foreach (var item in searcher.Get())
                {
                    ct.ThrowIfCancellationRequested();
                    using var obj = item as System.Management.ManagementObject;
                    if (obj is null) continue;
                    var name = obj["Name"]?.ToString();
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    // InstallState: 1=Enabled, 2=Disabled, 3=Absent, 4=Unknown
                    var state = obj["InstallState"] is { } raw && int.TryParse(raw.ToString(), out var code) ? code : 4;
                    var enabled = state == 1;
                    var display = obj["Caption"]?.ToString();
                    var fallback = TrackedFeatures.FirstOrDefault(f => f.FeatureName.Equals(name, StringComparison.OrdinalIgnoreCase)).FallbackDisplay ?? name;
                    if (string.IsNullOrWhiteSpace(display)) display = fallback;
                    found[name] = new WslcFeatureState(name, display!, enabled, false);
                }
            }
            catch
            {
            }

            var features = new List<WslcFeatureState>(TrackedFeatures.Length);
            foreach (var (featureName, fallbackDisplay) in TrackedFeatures)
            {
                features.Add(found.TryGetValue(featureName, out var state)
                    ? state
                    : new WslcFeatureState(featureName, fallbackDisplay, false, false));
            }
            return features;
        }, ct);

    private static bool IsRebootPending()
    {
        try
        {
            // 只看与系统组件/更新相关的标记。
            // PendingFileRenameOperations 常被第三方安装器（如 EdgeUpdate）写入，
            // 据此判定「需要重启」会误报，故不纳入。
            if (File.Exists(@"C:\Windows\WinSxS\pending.xml")) return true;

            if (Microsoft.Win32.Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending",
                    null, null) is not null) return true;

            if (Microsoft.Win32.Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootInProgress",
                    null, null) is not null) return true;

            if (Microsoft.Win32.Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired",
                    null, null) is not null) return true;
        }
        catch
        {
        }
        return false;
    }

    private static IReadOnlyList<string> RemoveDataDirectories(IWslcSettingsFileService settingsFile)
    {
        var removed = new List<string>();
        var candidates = new List<string>();

        var defaultSessionsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wslc");
        candidates.Add(defaultSessionsRoot);

        // 自定义 storagePath 时数据在 <storagePath>\wslc；绝不能删到 %LOCALAPPDATA% 或盘符根。
        try
        {
            var stored = settingsFile.Read().StoragePath;
            if (!string.IsNullOrWhiteSpace(stored)
                && !string.Equals(stored.Trim(), WslcSettingsFileService.DefaultSentinel, StringComparison.OrdinalIgnoreCase))
            {
                var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(stored.Trim()));
                var custom = Path.Combine(root, "wslc");
                if (!string.Equals(Path.GetFullPath(custom), Path.GetFullPath(defaultSessionsRoot), StringComparison.OrdinalIgnoreCase)
                    && IsSafeToDelete(custom))
                {
                    candidates.Add(custom);
                }
            }
        }
        catch
        {
        }

        foreach (var path in candidates)
        {
            try
            {
                if (!Directory.Exists(path)) continue;
                var info = new DirectoryInfo(path);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    info.Delete();
                    removed.Add(path);
                    continue;
                }
                info.Delete(recursive: true);
                removed.Add(path);
            }
            catch
            {
            }
        }
        return removed;
    }

    private static bool IsSafeToDelete(string path)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            if (full.Length == 0) return false;

            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent)) return false;

            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root)
                && string.Equals(full, root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                return false;

            foreach (var special in new[]
            {
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolder.Windows,
            })
            {
                var value = Environment.GetFolderPath(special);
                if (!string.IsNullOrEmpty(value)
                    && string.Equals(full, Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveWslcPath()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var candidate in new[]
        {
            Path.Combine(programFiles, "WSL", "wslc.exe"),
            Path.Combine(localAppData, "Microsoft", "WindowsApps", "wslc.exe"),
        })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return "wslc.exe";
    }

    private static string? ParseClientVersion(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Client", out var client)
                && client.TryGetProperty("Version", out var version))
                return version.GetString();
        }
        catch
        {
        }
        return null;
    }

    private static string Truncate(string text, int max = 300)
    {
        text = text.Trim();
        if (text.Length == 0) return "无输出";
        return text.Length <= max ? text : text[..max] + "…";
    }
}
