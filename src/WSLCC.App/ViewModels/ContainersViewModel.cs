using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using WSLCC.Core.Models;
using WSLCC.Core.Services;
using WSLCC_App;

namespace WSLCC.App.ViewModels;

public partial class ContainersViewModel : ObservableObject
{
    private readonly IWslcContainerService _containers;
    private readonly IWslcComposeService _compose;
    private readonly IWslcSettingsService _settings;
    private readonly IWslcHistoryService _history;
    private readonly DispatcherTimer _statsTimer;
    private readonly WSLCC.App.Services.ContainerIconService _icons = WSLCC.App.Services.ContainerIconService.Shared;

    public ObservableCollection<ContainerItemViewModel> Containers { get; } = new();

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; }

    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial bool HasContainers { get; set; }

    [ObservableProperty]
    public partial string NetworkWarningText { get; set; }

    [ObservableProperty]
    public partial bool HasNetworkWarning { get; set; }

    [ObservableProperty]
    public partial string ReparseWarningText { get; set; }

    [ObservableProperty]
    public partial bool HasReparseWarning { get; set; }

    [ObservableProperty]
    public partial ContainerItemViewModel? SelectedContainer { get; set; }

    public ContainersViewModel(
        IWslcContainerService containers, IWslcComposeService compose, IWslcSettingsService settings,
        IWslcHistoryService history)
    {
        _containers = containers;
        _compose = compose;
        _settings = settings;
        _history = history;
        ErrorMessage = string.Empty;
        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _statsTimer.Tick += async (_, _) => await RefreshStatsAsync();
    }

    public void StartAutoRefresh() => _statsTimer.Start();

    public void StopAutoRefresh() => _statsTimer.Stop();

    private CancellationTokenSource? _operationCts;
    private string? _lastStatsError;

    private CancellationToken BeginOperation()
    {
        _operationCts?.Dispose();
        _operationCts = new CancellationTokenSource();
        return _operationCts.Token;
    }

    public void CancelCurrentOperation()
    {
        try
        {
            _operationCts?.Cancel();
        }
        catch
        {
        }
    }

    private async Task RefreshStatsAsync()
    {
        try
        {
            var stats = await _containers.GetStatsAsync();
            _lastStatsError = null;
            foreach (var item in Containers)
            {
                stats.TryGetValue(item.Source.Name, out var stat);
                item.UpdateStats(stat);
            }
        }
        catch (Exception ex)
        {
            if (ex.Message == _lastStatsError) return;
            _lastStatsError = ex.Message;
            global::WSLCC_App.App.WriteLog($"容器统计刷新失败：{ex}");
            CheckReparseWarning(ex.Message);
        }
    }

    public AsyncRelayCommand RefreshCommand => new(() => LoadAsync(forceFull: true));

    private bool _hasLoadedOnce;

    public async Task LoadAsync() => await LoadAsync(forceFull: false);

    public async Task LoadAsync(bool forceFull)
    {
        // 首次进入或用户主动刷新才显示骨架屏；从其它页面返回时走软刷新，
        // 保留现有列表与滚动位置，只更新数据，避免闪一下加载中。
        var fullRefresh = forceFull || !_hasLoadedOnce;
        if (fullRefresh) IsLoading = true;
        HasError = false;

        try
        {
            var list = await _containers.ListAsync();

            // 软刷新时统计失败不应影响列表展示，单独兜住。
            IReadOnlyDictionary<string, ContainerStats> stats;
            try
            {
                stats = await _containers.GetStatsAsync();
            }
            catch (Exception ex)
            {
                stats = new Dictionary<string, ContainerStats>(StringComparer.OrdinalIgnoreCase);
                if (ex.Message != _lastStatsError)
                {
                    _lastStatsError = ex.Message;
                    global::WSLCC_App.App.WriteLog($"容器统计获取失败：{ex}");
                    CheckReparseWarning(ex.Message);
                }
            }

            var snapshotPorts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var snap in await _history.QueryLatestSnapshotsAsync())
            {
                if (!string.IsNullOrEmpty(snap.Ports))
                    snapshotPorts[snap.Name] = snap.Ports;
            }

            MergeContainers(list, snapshotPorts);
            foreach (var item in Containers)
            {
                stats.TryGetValue(item.Source.Name, out var stat);
                item.UpdateStats(stat);
            }
            HasContainers = Containers.Count > 0;
            _hasLoadedOnce = true;
            _ = ResolveIconsAsync();
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            if (fullRefresh) IsLoading = false;
        }
    }

    private void MergeContainers(IReadOnlyList<ContainerItem> list, IReadOnlyDictionary<string, string> snapshotPorts)
    {
        var byName = Containers.ToDictionary(x => x.Source.Name, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list)
        {
            seen.Add(item.Name);
            var ports = item.Ports.Length > 0
                ? item.Ports
                : snapshotPorts.TryGetValue(item.Name, out var cachedPorts) && cachedPorts.Length > 0
                    ? cachedPorts
                    : "";
            if (byName.TryGetValue(item.Name, out var vm))
            {
                var merged = ports.Length > 0 ? item with { Ports = ports } : item with { Ports = vm.Source.Ports };
                vm.UpdateSource(merged);
            }
            else
            {
                var fresh = ports.Length > 0 ? item with { Ports = ports } : item;
                Containers.Add(new ContainerItemViewModel(fresh));
            }
        }
        for (var i = Containers.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(Containers[i].Source.Name))
                Containers.RemoveAt(i);
        }
    }

    public Task StartContainerAsync(ContainerItemViewModel item)
        => ExecuteContainerOpAsync(item, c => _containers.StartAsync(c.Source.Name));
    public Task StopContainerAsync(ContainerItemViewModel item)
        => ExecuteContainerOpAsync(item, c => _containers.StopAsync(c.Source.Name));

    public Task RestartContainerAsync(ContainerItemViewModel item)
        => ExecuteContainerOpAsync(item, c => _containers.RestartAsync(c.Source.Name));

    public Task DeleteContainerAsync(ContainerItemViewModel item)
        => ExecuteRemoveAsync(item);

    public Task<string> GetRegistryMirrorAsync() => _settings.GetRegistryMirrorAsync();

    public async Task<IReadOnlyList<ComposeDeploymentResult>> DeployComposeAsync(
        string composeFilePath, IProgress<string>? progress = null, string? registryMirror = null, bool forcePull = false)
    {
        try
        {
            var results = await _compose.DeployAsync(composeFilePath, progress, registryMirror, forcePull, BeginOperation());
            await LoadAsync();
            return results;
        }
        catch (Exception ex)
        {
            ShowError(ex);
            return Array.Empty<ComposeDeploymentResult>();
        }
    }

    public async Task<IReadOnlyList<ComposeServiceDefinition>> ParseComposeAsync(string composeFilePath)
    {
        try
        {
            var info = await _compose.LoadProjectAsync(composeFilePath);
            return info.Services;
        }
        catch (Exception ex)
        {
            ShowError(ex);
            return Array.Empty<ComposeServiceDefinition>();
        }
    }

    public async Task<IReadOnlyList<string>> StopComposeAsync(
        string composeFilePath, IProgress<string>? progress = null)
    {
        try
        {
            var stopped = await _compose.StopAsync(composeFilePath, progress, BeginOperation());
            await LoadAsync();
            return stopped;
        }
        catch (Exception ex)
        {
            ShowError(ex);
            return Array.Empty<string>();
        }
    }

    public async Task CopyFilesAsync(string source, string target, bool followLink = false)
    {
        try
        {
            await _containers.CopyAsync(source, target, followLink);
        }
        catch (Exception ex)
        {
            ShowError(ex);
            throw;
        }
    }

    public async Task<string?> PruneStoppedAsync()
    {
        try
        {
            var output = await WslcHost.Default.Prune.PruneContainersAsync();
            await LoadAsync();
            return output;
        }
        catch (Exception ex)
        {
            ShowError(ex);
            return null;
        }
    }

    private async Task ExecuteContainerOpAsync(
        ContainerItemViewModel item, Func<ContainerItemViewModel, Task> operation)
    {
        try
        {
            await operation(item);
            var updated = await _containers.InspectAsync(item.Source.Name);
            if (updated is not null)
            {
                var merged = updated.Ports.Length > 0
                    ? updated
                    : updated with { Ports = item.Source.Ports };
                item.UpdateSource(merged);
            }
            else
            {
                await LoadAsync();
            }
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
    }

    private async Task ExecuteRemoveAsync(ContainerItemViewModel item)
    {
        try
        {
            await _containers.RemoveAsync(item.Source.Name, force: true);
            Containers.Remove(item);
            HasContainers = Containers.Count > 0;
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
    }

    private void ShowError(Exception ex)
    {
        ErrorMessage = ex.Message;
        HasError = true;
        CheckNetworkWarning(ex.Message);
        CheckReparseWarning(ex.Message);
    }

    private void CheckReparseWarning(string message)
    {
        var text = message ?? "";
        var reparse = text.Contains("800701c0", StringComparison.OrdinalIgnoreCase)
            || text.Contains("不受信任的装入点", StringComparison.OrdinalIgnoreCase)
            || text.Contains("untrusted mount point", StringComparison.OrdinalIgnoreCase);
        var paths = reparse
            ? WslcStorageLocations.DetectReparsePoints()
            : [];
        if (!reparse && paths.Count == 0)
        {
            HasReparseWarning = false;
            return;
        }
        HasReparseWarning = true;
        ReparseWarningText = paths.Count > 0
            ? L.GetFormat("ContainersPage.ReparseWarningWithPaths",
                string.Join(L.Get("ContainersPage.ListSeparator"), paths))
            : L.Get("ContainersPage.ReparseWarning");
    }

    private async Task ResolveIconsAsync()
    {
        foreach (var item in Containers.ToList())
        {
            if (!item.ShouldResolveIcon()) continue;
            var url = item.WebUrl;
            if (url is null) continue;
            try
            {
                var cached = _icons.TryGetCached(url);
                var path = cached ?? await _icons.ResolveAsync(url);
                if (path is null)
                {
                    item.ApplyIcon(null);
                    continue;
                }
                var source = await WSLCC.App.Services.ContainerIconLoader.LoadAsync(path);
                item.ApplyIcon(source);
            }
            catch (Exception ex)
            {
                global::WSLCC_App.App.WriteLog($"容器图标解析失败（{item.Name}）：{ex}");
                item.ApplyIcon(null);
            }
        }
    }

    private void CheckNetworkWarning(string message)
    {
        HasNetworkWarning = false;
        NetworkWarningText = "";
        var text = message ?? "";
        var networkIssue = text.Contains("E_UNEXPECTED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("灾难性故障", StringComparison.OrdinalIgnoreCase)
            || text.Contains("catastrophic", StringComparison.OrdinalIgnoreCase)
            || text.Contains("网络", StringComparison.OrdinalIgnoreCase)
            || text.Contains("超时", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || text.Contains("拒绝", StringComparison.OrdinalIgnoreCase)
            || text.Contains("refused", StringComparison.OrdinalIgnoreCase);
        if (!networkIssue) return;
        var tunInterfaces = WslcNetworkDiagnostics.DetectProxyTunInterfaces();
        if (tunInterfaces.Count == 0) return;
        HasNetworkWarning = true;
        NetworkWarningText = L.GetFormat("ContainersPage.NetworkWarning",
            string.Join(L.Get("ContainersPage.ListSeparator"), tunInterfaces));
    }
}