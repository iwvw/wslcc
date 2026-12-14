using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WSLCC.App.ViewModels;
using WSLCC.Core.Services;
using WSLCC_App;

namespace WSLCC.App.Pages;

public sealed partial class DataManagementPage : Page
{
    public DataManagementViewModel ViewModel { get; }

    public DataManagementPage()
    {
        InitializeComponent();
        ViewModel = new DataManagementViewModel(WslcHost.Default);
        ViewModel.AttachPathResolver(ResolvePath);
        DataContext = ViewModel;
        Loaded += async (_, _) => await ViewModel.RefreshAsync();
    }

    private string ResolvePath(string boxName) => boxName switch
    {
        "BackupPathBox" => BackupPathBox.Text?.Trim() ?? string.Empty,
        "RestorePathBox" => RestorePathBox.Text?.Trim() ?? string.Empty,
        "MigratePathBox" => MigratePathBox.Text?.Trim() ?? string.Empty,
        _ => string.Empty,
    };
}
