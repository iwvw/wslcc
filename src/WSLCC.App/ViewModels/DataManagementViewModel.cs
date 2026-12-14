using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WSLCC.Core.Services;

namespace WSLCC.App.ViewModels;

public sealed class SessionStorageViewModel
{
    public SessionStorageViewModel(WslcSessionStorage storage)
    {
        Name = storage.SessionName;
        SizeText = WslcDataInventory.FormatBytes(storage.SizeBytes);
    }

    public string Name { get; }

    public string SizeText { get; }
}

public partial class DataManagementViewModel : ObservableObject
{
    private readonly WslcHost _host;

    public ObservableCollection<SessionStorageViewModel> Sessions { get; } = new();

    [ObservableProperty]
    public partial string StorageRoot { get; set; }

    [ObservableProperty]
    public partial string SummaryText { get; set; }

    [ObservableProperty]
    public partial string OrphanText { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; }

    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public DataManagementViewModel(WslcHost host)
    {
        _host = host;
        StorageRoot = string.Empty;
        SummaryText = string.Empty;
        OrphanText = string.Empty;
        Message = string.Empty;
        ErrorMessage = string.Empty;
    }

    public AsyncRelayCommand RefreshCommand => new(RefreshAsync);

    public AsyncRelayCommand BackupCommand => new(BackupAsync);

    public AsyncRelayCommand RestoreCommand => new(RestoreAsync);

    public AsyncRelayCommand MigrateCommand => new(MigrateAsync);

    public AsyncRelayCommand CleanOrphansCommand => new(CleanOrphansAsync);

    public async Task RefreshAsync()
    {
        IsBusy = true;
        HasError = false;
        try
        {
            var inventory = await _host.DataManagement.InspectAsync();
            StorageRoot = inventory.StorageRoot;
            Sessions.Clear();
            foreach (var session in inventory.Sessions)
                Sessions.Add(new SessionStorageViewModel(session));

            SummaryText = inventory.Sessions.Count == 0
                ? "没有检测到会话数据。"
                : $"共 {inventory.Sessions.Count} 个会话，占用 {inventory.TotalText}。";

            OrphanText = inventory.Orphans.Count == 0
                ? "没有发现孤儿会话目录。"
                : $"发现 {inventory.Orphans.Count} 个孤儿目录：{string.Join("、", inventory.Orphans)}";
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SetResult(DataOperationResult result)
    {
        if (result.Success)
        {
            Message = result.Message + (result.Details.Count > 0
                ? Environment.NewLine + string.Join(Environment.NewLine, result.Details)
                : string.Empty);
            HasMessage = true;
        }
        else
        {
            ErrorMessage = result.Message;
            HasError = true;
        }
    }

    private async Task BackupAsync()
    {
        var path = GetPathFromPage("BackupPathBox");
        if (string.IsNullOrWhiteSpace(path)) return;
        await RunAsync(async progress => SetResult(await _host.DataManagement.BackupAsync(path, progress)));
    }

    private async Task RestoreAsync()
    {
        var path = GetPathFromPage("RestorePathBox");
        if (string.IsNullOrWhiteSpace(path)) return;
        await RunAsync(async progress => SetResult(await _host.DataManagement.RestoreAsync(path, progress)));
    }

    private async Task MigrateAsync()
    {
        var path = GetPathFromPage("MigratePathBox");
        if (string.IsNullOrWhiteSpace(path)) return;
        await RunAsync(async progress => SetResult(await _host.DataManagement.MigrateAsync(path, progress)));
    }

    private async Task CleanOrphansAsync()
    {
        await RunAsync(async progress => SetResult(await _host.DataManagement.CleanOrphansAsync(progress)));
    }

    private async Task RunAsync(Func<IProgress<string>, Task> action)
    {
        IsBusy = true;
        HasMessage = false;
        HasError = false;
        try
        {
            var progress = new Progress<string>(p =>
            {
                Message = p;
                HasMessage = true;
            });
            await action(progress);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private Func<string, string>? PathResolver { get; set; }

    public void AttachPathResolver(Func<string, string> resolver) => PathResolver = resolver;

    private string GetPathFromPage(string boxName) => PathResolver?.Invoke(boxName) ?? string.Empty;
}
