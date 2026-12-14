using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WSLCC.Core.Services;

namespace WSLCC.App.ViewModels;

public sealed record OnboardingStep(int Index, string Title, string Description, string State);

public partial class OnboardingViewModel : ObservableObject
{
    private readonly WslcHost _host;

    public ObservableCollection<OnboardingStep> Steps { get; } = new();

    [ObservableProperty]
    public partial int CurrentStep { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    public partial string DetailText { get; set; }

    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial string ErrorText { get; set; }

    [ObservableProperty]
    public partial bool RebootRequired { get; set; }

    [ObservableProperty]
    public partial bool ComponentsEnabled { get; set; }

    [ObservableProperty]
    public partial bool PackageInstalled { get; set; }

    [ObservableProperty]
    public partial bool ReadyToUse { get; set; }

    [ObservableProperty]
    public partial string VersionText { get; set; }

    [ObservableProperty]
    public partial string HealthText { get; set; }

    [ObservableProperty]
    public partial string RebootHintText { get; set; }

    public OnboardingViewModel(WslcHost host)
    {
        _host = host;
        StatusText = string.Empty;
        DetailText = string.Empty;
        ErrorText = string.Empty;
        VersionText = string.Empty;
        HealthText = string.Empty;
        RebootHintText = string.Empty;
    }

    public AsyncRelayCommand RefreshCommand => new(RefreshAsync);

    public AsyncRelayCommand EnableComponentsCommand => new(EnableComponentsAsync);

    public AsyncRelayCommand InstallCommand => new(InstallAsync);

    public async Task RefreshAsync()
    {
        IsBusy = true;
        HasError = false;
        try
        {
            var state = await _host.Provisioning.GetStateAsync();
            Apply(state);
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Apply(WslcProvisioningState state)
    {
        ComponentsEnabled = state.Features.All(f => f.Enabled);
        PackageInstalled = state.Health.PackagePresent;
        RebootRequired = state.RebootRequired;
        ReadyToUse = state.Stage is WslcLifecycleStage.Running or WslcLifecycleStage.Installed;

        VersionText = string.IsNullOrEmpty(state.InstalledVersion)
            ? "未检测到 wslc"
            : $"已安装 wslc {state.InstalledVersion}";

        HealthText = state.Health.Summary;

        RebootHintText = state.RebootRequired
            ? "需要重启系统才能完成。请重启后重新打开本程序继续。"
            : string.Empty;

        StatusText = state.Stage switch
        {
            WslcLifecycleStage.NotInstalled => "尚未安装 WSL 容器组件",
            WslcLifecycleStage.RebootRequired => "等待重启系统",
            WslcLifecycleStage.Installed => "已安装，会话尚未启动",
            WslcLifecycleStage.Running => "运行正常",
            WslcLifecycleStage.Degraded => "已安装但存在异常",
            _ => "状态未知",
        };

        DetailText = string.Join(
            "、",
            state.Features.Select(f => $"{f.DisplayName}：{(f.Enabled ? "已启用" : "未启用")}"));

        BuildSteps(state);
    }

    private void BuildSteps(WslcProvisioningState state)
    {
        Steps.Clear();
        Steps.Add(new OnboardingStep(1, "启用系统组件",
            "虚拟机平台与 WSL 子系统组件",
            ComponentsEnabled ? "done" : "pending"));
        Steps.Add(new OnboardingStep(2, "安装 WSL 容器组件",
            "安装 wslc 与配套运行时",
            PackageInstalled ? "done" : (ComponentsEnabled ? "active" : "pending")));
        Steps.Add(new OnboardingStep(3, "健康检查",
            "确认会话管理器与数据面可用",
            ReadyToUse ? "done" : (PackageInstalled ? "active" : "pending")));

        CurrentStep = Steps.FirstOrDefault(s => s.State == "active")?.Index ?? (ReadyToUse ? 3 : 1);
    }

    private async Task EnableComponentsAsync()
    {
        IsBusy = true;
        HasError = false;
        try
        {
            var progress = new Progress<string>(p => StatusText = p);
            var result = await _host.Provisioning.EnableComponentsAsync(progress);
            if (!result.Success)
            {
                HasError = true;
                ErrorText = result.Message;
                return;
            }
            RebootRequired = result.RebootRequired;
            StatusText = result.Message;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task InstallAsync()
    {
        IsBusy = true;
        HasError = false;
        try
        {
            var progress = new Progress<string>(p => StatusText = p);
            var result = await _host.Provisioning.InstallAsync(enableComponents: false, progress);
            if (!result.Success)
            {
                HasError = true;
                ErrorText = result.Message;
                return;
            }
            RebootRequired = result.RebootRequired;
            StatusText = result.Message;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
