using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WSLCC.App.ViewModels;
using WSLCC.Core.Services;
using WSLCC_App;

namespace WSLCC.App.Pages;

public sealed partial class OnboardingPage : Page
{
    public OnboardingViewModel ViewModel { get; }

    public OnboardingPage()
    {
        ViewModel = new OnboardingViewModel(WslcHost.Default);
        InitializeComponent();
        DataContext = ViewModel;
        FullHostingRadio.IsChecked = true;
        Loaded += async (_, _) => await ViewModel.RefreshAsync();
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (FullHostingPanel is null || ManageInstalledPanel is null) return;
        var fullHosting = FullHostingRadio.IsChecked == true;
        FullHostingPanel.Visibility = fullHosting ? Visibility.Visible : Visibility.Collapsed;
        ManageInstalledPanel.Visibility = fullHosting ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Continue_Click(object sender, RoutedEventArgs e)
    {
        var mode = FullHostingRadio.IsChecked == true
            ? WslcHostingMode.FullHosting
            : WslcHostingMode.ManageInstalled;

        await WslcHost.Default.Settings.SetHostingModeAsync(mode);

        if (mode == WslcHostingMode.FullHosting && !ViewModel.ReadyToUse)
        {
            await ShowIncompleteDialogAsync();
            return;
        }

        await WslcHost.Default.Settings.SetOnboardingCompletedAsync(true);
        global::WSLCC_App.App.Main?.NavigateToHome();
    }

    private async void Skip_Click(object sender, RoutedEventArgs e)
    {
        var mode = FullHostingRadio.IsChecked == true
            ? WslcHostingMode.FullHosting
            : WslcHostingMode.ManageInstalled;

        await WslcHost.Default.Settings.SetHostingModeAsync(mode);
        global::WSLCC_App.App.Main?.NavigateToHome();
    }

    private async Task ShowIncompleteDialogAsync()
    {
        var dialog = new ContentDialog
        {
            Title = "初始化尚未完成",
            Content = string.IsNullOrEmpty(ViewModel.RebootHintText)
                ? "WSL 容器环境还没有就绪。可以现在完成安装，或先跳过，下次启动时会再次提示。"
                : ViewModel.RebootHintText,
            PrimaryButtonText = "继续处理",
            CloseButtonText = "稍后再说",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        await dialog.ShowAsync();
    }
}
