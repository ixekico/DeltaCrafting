using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeltaCrafter.App.Services;
using DeltaCrafter.Core.L0;
using DeltaCrafter.Core.L1;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeltaCrafter.App.ViewModels;

/// <summary>
/// 设置页。所有属性即改即存;开机自启走 schtasks,失败原因原样显示在
/// AutostartError(InfoBar),开关状态回弹到真实值——不假装成功。
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppHost _host;
    private readonly ThemeService _theme;
    private bool _autostartEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAutostartError))]
    private string autostartError = "";

    [ObservableProperty] private string gamePath;
    [ObservableProperty] private string windowRuleText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckingRingVisibility))]
    private bool isCheckingUpdate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateStatus))]
    private string updateStatus = "";

    [ObservableProperty] private InfoBarSeverity updateSeverity = InfoBarSeverity.Informational;

    public bool HasAutostartError => !string.IsNullOrEmpty(AutostartError);
    public bool HasUpdateStatus => !string.IsNullOrEmpty(UpdateStatus);

    /// <summary>检查中才显示按钮内的进度环(项目惯例:VM 直出 Visibility,不引入布尔转换器)。</summary>
    public Visibility CheckingRingVisibility =>
        IsCheckingUpdate ? Visibility.Visible : Visibility.Collapsed;

    public SettingsViewModel(AppHost host, ThemeService theme)
    {
        _host = host;
        _theme = theme;
        gamePath = S.GamePath;
        windowRuleText = DescribeRule();
        try { _autostartEnabled = host.Autostart.IsEnabled(); }
        catch (Exception ex) { AutostartError = ex.Message; }
    }

    private AppSettings S => _host.Settings;
    private void Save() => _host.SaveSettings();

    partial void OnGamePathChanged(string value)
    {
        S.GamePath = value ?? "";
        Save();
    }

    public double LaunchTimeoutSeconds
    {
        get => S.LaunchTimeoutSeconds;
        set
        {
            if (!double.IsFinite(value)) return;
            int seconds = (int)Math.Clamp(value, 30, 900);
            if (seconds == S.LaunchTimeoutSeconds) return;
            S.LaunchTimeoutSeconds = seconds;
            Save();
            OnPropertyChanged();
        }
    }

    public double LobbyTimeoutSeconds
    {
        get => S.LobbyTimeoutSeconds;
        set
        {
            if (!double.IsFinite(value)) return;
            int seconds = (int)Math.Clamp(value, 30, 900);
            if (seconds == S.LobbyTimeoutSeconds) return;
            S.LobbyTimeoutSeconds = seconds;
            Save();
            OnPropertyChanged();
        }
    }

    public double FailureRetryMinutes
    {
        get => S.FailureRetryMinutes;
        set
        {
            if (!double.IsFinite(value)) return;
            int minutes = (int)Math.Clamp(value, 1, 720);
            if (minutes == S.FailureRetryMinutes) return;
            S.FailureRetryMinutes = minutes;
            Save();
            OnPropertyChanged();
        }
    }

    public int AfterRunIndex
    {
        get => (int)S.AfterRun;
        set
        {
            if (!Enum.IsDefined((AfterRunAction)value) || value == AfterRunIndex) return;
            S.AfterRun = (AfterRunAction)value;
            Save();
            OnPropertyChanged();
        }
    }

    public bool PreventSleep
    {
        get => S.PreventSleepWhileWaiting;
        set
        {
            if (S.PreventSleepWhileWaiting == value) return;
            S.PreventSleepWhileWaiting = value;
            Save();
            OnPropertyChanged();
        }
    }

    public bool CloseToTray
    {
        get => S.CloseToTray;
        set
        {
            if (S.CloseToTray == value) return;
            S.CloseToTray = value;
            Save();
            OnPropertyChanged();
        }
    }

    public int ThemeIndex
    {
        get => (int)S.Theme;
        set
        {
            if (!Enum.IsDefined((ThemeChoice)value) || value == ThemeIndex) return;
            S.Theme = (ThemeChoice)value;
            Save();
            _theme.Apply(S.Theme);
            OnPropertyChanged();
        }
    }

    public bool AutostartEnabled
    {
        get => _autostartEnabled;
        set
        {
            if (_autostartEnabled == value) return;
            try
            {
                if (value) _host.Autostart.Enable(Environment.ProcessPath!);
                else _host.Autostart.Disable();
                _autostartEnabled = value;
                AutostartError = "";
            }
            catch (Exception ex)
            {
                AutostartError = ex.Message; // 开关回弹到真实状态
            }
            OnPropertyChanged();
        }
    }

    /// <summary>开发者模式:控制总览页「单步调试」显隐,改动即刻生效。</summary>
    public bool DeveloperMode
    {
        get => S.DeveloperMode;
        set
        {
            if (S.DeveloperMode == value) return;
            S.DeveloperMode = value;
            Save();
            OnPropertyChanged();
            _host.OverviewVm.NotifyDeveloperModeChanged();
        }
    }

    public string VersionText =>
        "v" + (typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");

    /// <summary>手动检查更新。检查/下载失败把原因显示在 UpdateStatus,不静默吞掉;
    /// 发现新版由 UpdateService 弹窗接管后续下载与安装。CanExecute 防并发点击。</summary>
    [RelayCommand(CanExecute = nameof(CanCheckUpdate))]
    private async Task CheckUpdateAsync()
    {
        IsCheckingUpdate = true;
        CheckUpdateCommand.NotifyCanExecuteChanged();
        UpdateSeverity = InfoBarSeverity.Informational;
        UpdateStatus = "正在检查更新…";
        try
        {
            UpdateStatus = await _host.Updater.CheckFromSettingsAsync();
        }
        catch (Exception ex)
        {
            UpdateSeverity = InfoBarSeverity.Error; // 明确失败:红色错误条,不用蓝色信息条弱化
            UpdateStatus = $"检查失败:{ex.Message}";
        }
        finally
        {
            IsCheckingUpdate = false;
            CheckUpdateCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanCheckUpdate() => !IsCheckingUpdate;

    [RelayCommand]
    private void BrowseGamePath()
    {
        nint hwnd = App.MainWindowRef is { } w ? WinRT.Interop.WindowNative.GetWindowHandle(w) : 0;
        var picked = Win32Dialogs.PickExeFile(hwnd);
        if (picked is not null) GamePath = picked; // 属性变更钩子负责落盘
    }

    [RelayCommand]
    private void OpenDataFolder() =>
        Process.Start(new ProcessStartInfo { FileName = _host.Paths.Root, UseShellExecute = true });

    /// <summary>供窗口选择对话框使用:候选窗口(剔除本进程自己)。</summary>
    public IReadOnlyList<GameWindowInfo> ListCandidateWindows()
    {
        int selfPid = Environment.ProcessId;
        return _host.WindowBrick.ListCandidates().Where(w => w.ProcessId != selfPid).ToList();
    }

    public void ApplyWindowChoice(GameWindowInfo chosen)
    {
        S.WindowMatch = S.WindowMatch with { ExactTitle = chosen.Title, ClassName = chosen.ClassName };
        Save();
        WindowRuleText = DescribeRule();
        _host.Log.Information("窗口匹配规则已绑定:{Title} / {Class}", chosen.Title, chosen.ClassName);
    }

    [RelayCommand]
    private void ResetWindowRule()
    {
        S.WindowMatch = S.WindowMatch with { ExactTitle = null, ClassName = null };
        Save();
        WindowRuleText = DescribeRule();
    }

    private string DescribeRule() => S.WindowMatch.ExactTitle is { Length: > 0 } t
        ? $"精确标题:{t}"
        : $"标题包含:{S.WindowMatch.TitleContains}";
}
