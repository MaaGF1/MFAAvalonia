using CommunityToolkit.Mvvm.ComponentModel;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Views.Windows;
using System;
using System.Threading.Tasks;

namespace MFAAvalonia.ViewModels.UsersControls.Settings;

/// <summary>
/// “实验性功能”页：管理内置的后台点击、变速与句柄看护。
/// </summary>
public partial class ExtensionSettingsUserControlModel : ViewModelBase
{
    private bool _isSyncing;
    private bool _statusHooked;
    private bool _disclaimerPromptOpen;
    private bool _speedhackDisclaimerPromptOpen;

    private static bool IsDisclaimerAccepted =>
        ConfigurationManager.Current.GetValue(ConfigurationKeys.ExtensionDisclaimerAccepted, false);

    private static bool IsSpeedhackDisclaimerAccepted =>
        ConfigurationManager.Current.GetValue(ConfigurationKeys.SpeedhackDisclaimerAccepted, false);

    protected override void Initialize()
    {
        if (!_statusHooked)
        {
            _statusHooked = true;
            ExtensionProcessManager.StatusChanged += OnExtensionStatusChanged;
            GameWatchdogService.StatusChanged += OnExtensionStatusChanged;
        }
        EnsureDisclaimerState();
        RefreshStatus();
    }

    #region 实验性功能免责声明

    private void EnsureDisclaimerState()
    {
        if (IsDisclaimerAccepted)
        {
            EnsureSpeedhackDisclaimerState();
            ApplyWatchdogConfiguration(false);
            return;
        }

        var config = ConfigurationManager.Current;
        var hadEnabled = config.GetValue(ConfigurationKeys.EnableLunaBackground, false)
                         || config.GetValue(ConfigurationKeys.EnableSpeedhack, false)
                         || config.GetValue(ConfigurationKeys.EnableWatchdog, false);
        config.SetValue(ConfigurationKeys.EnableLunaBackground, false);
        config.SetValue(ConfigurationKeys.EnableSpeedhack, false);
        config.SetValue(ConfigurationKeys.EnableWatchdog, false);

        _isSyncing = true;
        try
        {
            LunaBackgroundEnabled = false;
            SpeedhackEnabled = false;
            WatchdogEnabled = false;
        }
        finally
        {
            _isSyncing = false;
        }

        if (hadEnabled)
            LoggerHelper.Warning("[扩展] 尚未同意实验性功能免责声明，已关闭此前启用的实验性功能");

        try
        {
            ExtensionProcessManager.StopLuna();
            ExtensionProcessManager.StopSpeedhack();
            GameWatchdogService.Stop();
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[扩展] 关闭未授权实验性功能时出错: {ex.Message}");
        }
    }

    /// <summary>
    /// 变速功能有单独的风险告知与免责声明（5 秒倒计时 + 手动输入确认词）。
    /// 未确认时不允许变速保持开启。
    /// </summary>
    private void EnsureSpeedhackDisclaimerState()
    {
        if (IsSpeedhackDisclaimerAccepted)
            return;

        var config = ConfigurationManager.Current;
        var hadSpeedhack = config.GetValue(ConfigurationKeys.EnableSpeedhack, false);
        if (hadSpeedhack)
        {
            config.SetValue(ConfigurationKeys.EnableSpeedhack, false);
            LoggerHelper.Warning("[扩展] 尚未确认变速功能风险告知与免责声明，已关闭变速功能");
        }

        _isSyncing = true;
        try
        {
            SpeedhackEnabled = false;
        }
        finally
        {
            _isSyncing = false;
        }

        if (hadSpeedhack)
        {
            try
            {
                ExtensionProcessManager.StopSpeedhack();
            }
            catch (Exception ex)
            {
                LoggerHelper.Warning($"[扩展] 关闭未确认变速功能时出错: {ex.Message}");
            }
        }
    }

    private async Task PromptDisclaimerAndEnableAsync(Action enable)
    {
        if (_disclaimerPromptOpen)
        {
            ToastHelper.Info("请先完成免责声明确认", "需要先同意实验性功能免责声明后才能启用实验性功能。");
            return;
        }

        _disclaimerPromptOpen = true;
        try
        {
            var accepted = await ExtensionDisclaimerWindow.ShowAsync();
            if (!accepted)
            {
                ToastHelper.Info("已取消启用", "未同意免责声明，实验性功能保持关闭。");
                return;
            }

            ConfigurationManager.Current.SetValue(ConfigurationKeys.ExtensionDisclaimerAccepted, true);
            // 先释放通用弹窗占用标记，允许后续继续弹出变速专用声明
            _disclaimerPromptOpen = false;
            enable();
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[扩展] 显示免责声明窗口失败: {ex.Message}");
            ToastHelper.Warn("无法显示免责声明", "未能显示免责声明窗口，实验性功能保持关闭。");
        }
        finally
        {
            _disclaimerPromptOpen = false;
        }
    }

    /// <summary>
    /// 变速专用：5 秒倒计时结束后手动输入 y / yes / 同意上述条款 才能确认启用。
    /// </summary>
    private async Task PromptSpeedhackDisclaimerAndEnableAsync()
    {
        if (_speedhackDisclaimerPromptOpen || _disclaimerPromptOpen)
        {
            ToastHelper.Info("请先完成变速功能确认", "需要先完成变速功能风险告知与免责声明确认后才能启用变速。");
            return;
        }

        _speedhackDisclaimerPromptOpen = true;
        try
        {
            var accepted = await SpeedhackDisclaimerWindow.ShowAsync();
            if (!accepted)
            {
                ToastHelper.Info("已取消启用变速", "未输入确认词或未同意变速风险告知，变速功能保持关闭。");
                return;
            }

            ConfigurationManager.Current.SetValue(ConfigurationKeys.SpeedhackDisclaimerAccepted, true);
            SetSpeedhackEnabledWithoutCallbacks(true);
            ApplySpeedhackEnabled(true);
            LoggerHelper.Info("[扩展] 已确认变速功能风险告知与免责声明，变速功能已启用");
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[扩展] 显示变速免责声明窗口失败: {ex.Message}");
            ToastHelper.Warn("无法显示变速免责声明", "未能显示变速免责声明窗口，变速功能保持关闭。");
        }
        finally
        {
            _speedhackDisclaimerPromptOpen = false;
        }
    }

    private void RevertWatchdogToggle()
    {
        _isSyncing = true;
        try
        {
            WatchdogEnabled = false;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    #endregion

    #region 后台点击（Luna）

    [ObservableProperty]
    private bool _lunaBackgroundEnabled =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableLunaBackground, false);

    partial void OnLunaBackgroundEnabledChanged(bool value)
    {
        if (_isSyncing) return;
        if (value && !IsDisclaimerAccepted)
        {
            SetLunaEnabledWithoutCallbacks(false);
            _ = PromptDisclaimerAndEnableAsync(() =>
            {
                SetLunaEnabledWithoutCallbacks(true);
                ApplyLunaBackgroundEnabled(true);
            });
            return;
        }
        ApplyLunaBackgroundEnabled(value);
    }

    /// <summary>
    /// 任务运行时后台独占游戏窗口：仍使用后台 PostMessage 控制游戏，不占用系统鼠标/不抢前台；
    /// 只锁定 Luna 坐标同步并屏蔽落在游戏窗口上的真实鼠标操作，任务结束后自动恢复。
    /// </summary>
    [ObservableProperty]
    private bool _lunaWindowGuard =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.LunaWindowGuard, true);

    partial void OnLunaWindowGuardChanged(bool value)
    {
        if (_isSyncing) return;
        ConfigurationManager.Current.SetValue(ConfigurationKeys.LunaWindowGuard, value);
        LoggerHelper.Info($"[扩展] 任务运行时后台独占游戏窗口：{(value ? "已开启" : "已关闭")}");
    }

    private void ApplyLunaBackgroundEnabled(bool value)
    {
        ConfigurationManager.Current.SetValue(ConfigurationKeys.EnableLunaBackground, value);

        if (value)
        {
            if (!ExtensionProcessManager.StartLuna(out var error))
            {
                ToastHelper.Warn("后台点击未启动", error);
                SetLunaEnabledWithoutCallbacks(false);
                ConfigurationManager.Current.SetValue(ConfigurationKeys.EnableLunaBackground, false);
            }
        }
        else
        {
            ExtensionProcessManager.StopLuna();
        }

        RefreshStatus();
    }

    private void SetLunaEnabledWithoutCallbacks(bool value)
    {
        _isSyncing = true;
        try
        {
            LunaBackgroundEnabled = value;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    /// <summary>
    /// 一键回收 Luna：解除游戏窗口锁定、结束 luna.exe 并关闭 Luna 后台点击开关，立即拿回游戏控制权。
    /// </summary>
    public void ReclaimLuna()
    {
        try
        {
            SetLunaEnabledWithoutCallbacks(false);
            var summary = ExtensionProcessManager.ReclaimLuna("设置页一键回收");
            RefreshStatus();
            ToastHelper.Success("已回收 Luna", summary);
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[扩展] 一键回收 Luna 失败: {ex.Message}");
            ToastHelper.Warn("回收 Luna 失败", ex.Message);
            RefreshStatus();
        }
    }

    #endregion

    #region 变速

    [ObservableProperty]
    private bool _speedhackEnabled =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableSpeedhack, false);

    [ObservableProperty]
    private bool _speedhackAutoMode =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.SpeedhackAutoMode, true);

    [ObservableProperty]
    private double _speedhackManualSpeed =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.SpeedhackManualSpeed, 10.0);

    partial void OnSpeedhackEnabledChanged(bool value)
    {
        if (_isSyncing) return;

        if (value && !IsDisclaimerAccepted)
        {
            // 首次启用任一实验性功能：先同意通用免责声明；变速还需要再通过专用的 5 秒 + 输入确认弹窗
            SetSpeedhackEnabledWithoutCallbacks(false);
            _ = PromptDisclaimerAndEnableAsync(() =>
            {
                if (IsSpeedhackDisclaimerAccepted)
                {
                    SetSpeedhackEnabledWithoutCallbacks(true);
                    ApplySpeedhackEnabled(true);
                }
                else
                {
                    _ = PromptSpeedhackDisclaimerAndEnableAsync();
                }
            });
            return;
        }

        if (value && !IsSpeedhackDisclaimerAccepted)
        {
            // 变速首次启用（或尚未确认变速专用声明）：必须通过 5 秒 + 手动输入 y/yes/同意上述条款
            SetSpeedhackEnabledWithoutCallbacks(false);
            _ = PromptSpeedhackDisclaimerAndEnableAsync();
            return;
        }

        ApplySpeedhackEnabled(value);
    }

    private void ApplySpeedhackEnabled(bool value)
    {
        ConfigurationManager.Current.SetValue(ConfigurationKeys.EnableSpeedhack, value);

        if (value)
        {
            if (!ExtensionProcessManager.StartSpeedhack(SpeedhackAutoMode, SpeedhackManualSpeed, out var error))
            {
                ToastHelper.Warn("变速未启动", error);
                SetSpeedhackEnabledWithoutCallbacks(false);
                ConfigurationManager.Current.SetValue(ConfigurationKeys.EnableSpeedhack, false);
            }
        }
        else
        {
            ExtensionProcessManager.StopSpeedhack();
        }

        RefreshStatus();
    }

    partial void OnSpeedhackAutoModeChanged(bool value)
    {
        if (_isSyncing) return;
        ConfigurationManager.Current.SetValue(ConfigurationKeys.SpeedhackAutoMode, value);
        if (SpeedhackEnabled)
            ExtensionProcessManager.ApplySpeedhackMode(value, SpeedhackManualSpeed);
        RefreshStatus();
    }

    partial void OnSpeedhackManualSpeedChanged(double value)
    {
        if (_isSyncing) return;
        if (double.IsNaN(value) || value <= 0)
            return;
        value = System.Math.Round(System.Math.Clamp(value, 0.5, 10.0), 2);
        if (System.Math.Abs(value - SpeedhackManualSpeed) > 0.0001)
        {
            _isSyncing = true;
            try
            {
                SpeedhackManualSpeed = value;
            }
            finally
            {
                _isSyncing = false;
            }
        }
        ConfigurationManager.Current.SetValue(ConfigurationKeys.SpeedhackManualSpeed, value);
        if (SpeedhackEnabled && !SpeedhackAutoMode)
            ExtensionProcessManager.ApplySpeedhackMode(false, value);
        RefreshStatus();
    }

    private void SetSpeedhackEnabledWithoutCallbacks(bool value)
    {
        _isSyncing = true;
        try
        {
            SpeedhackEnabled = value;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    #endregion

    #region 句柄看护（自动重启游戏）

    [ObservableProperty]
    private bool _watchdogEnabled =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableWatchdog, false);

    [ObservableProperty]
    private double _watchdogSoftThreshold =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogSoftThreshold, 60000);

    [ObservableProperty]
    private double _watchdogHardThreshold =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogHardThreshold, 100000);

    [ObservableProperty]
    private double _watchdogCheckInterval =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogCheckInterval, 30);

    [ObservableProperty]
    private string _watchdogCompleteNodes =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogCompleteNodes,
            "134重置_再次作战,81N重置_重新作战,跑步机_再次作战,ad逃亡_结束回合1,灰域_确认切换");

    partial void OnWatchdogEnabledChanged(bool value)
    {
        if (_isSyncing) return;
        if (value && !IsDisclaimerAccepted)
        {
            RevertWatchdogToggle();
            _ = PromptDisclaimerAndEnableAsync(() =>
            {
                _isSyncing = true;
                try
                {
                    WatchdogEnabled = true;
                }
                finally
                {
                    _isSyncing = false;
                }
                ApplyWatchdogEnabled(true);
            });
            return;
        }
        ApplyWatchdogEnabled(value);
    }

    private void ApplyWatchdogEnabled(bool value)
    {
        ConfigurationManager.Current.SetValue(ConfigurationKeys.EnableWatchdog, value);
        if (!value)
        {
            GameWatchdogService.Stop();
            RefreshStatus();
            return;
        }
        StartWatchdogWithToast(true);
        RefreshStatus();
    }

    partial void OnWatchdogSoftThresholdChanged(double value)
    {
        if (_isSyncing) return;
        var normalized = NormalizeThreshold(value, 60000);
        if (System.Math.Abs(normalized - WatchdogSoftThreshold) > 0.0001)
        {
            _isSyncing = true;
            try
            {
                WatchdogSoftThreshold = normalized;
            }
            finally
            {
                _isSyncing = false;
            }
        }
        ConfigurationManager.Current.SetValue(ConfigurationKeys.WatchdogSoftThreshold, (int)normalized);
        if (WatchdogEnabled) ApplyWatchdogConfiguration(false);
        RefreshStatus();
    }

    partial void OnWatchdogHardThresholdChanged(double value)
    {
        if (_isSyncing) return;
        var normalized = NormalizeThreshold(value, 0);
        if (System.Math.Abs(normalized - WatchdogHardThreshold) > 0.0001)
        {
            _isSyncing = true;
            try
            {
                WatchdogHardThreshold = normalized;
            }
            finally
            {
                _isSyncing = false;
            }
        }
        ConfigurationManager.Current.SetValue(ConfigurationKeys.WatchdogHardThreshold, (int)normalized);
        if (WatchdogEnabled) ApplyWatchdogConfiguration(false);
        RefreshStatus();
    }

    partial void OnWatchdogCheckIntervalChanged(double value)
    {
        if (_isSyncing) return;
        var normalized = System.Math.Round(System.Math.Clamp(value, 2, 3600), 0);
        if (System.Math.Abs(normalized - WatchdogCheckInterval) > 0.0001)
        {
            _isSyncing = true;
            try
            {
                WatchdogCheckInterval = normalized;
            }
            finally
            {
                _isSyncing = false;
            }
        }
        ConfigurationManager.Current.SetValue(ConfigurationKeys.WatchdogCheckInterval, (int)normalized);
        if (WatchdogEnabled) ApplyWatchdogConfiguration(false);
        RefreshStatus();
    }

    partial void OnWatchdogCompleteNodesChanged(string value)
    {
        if (_isSyncing) return;
        var normalized = value ?? string.Empty;
        ConfigurationManager.Current.SetValue(ConfigurationKeys.WatchdogCompleteNodes, normalized);
        if (WatchdogEnabled) ApplyWatchdogConfiguration(false);
        RefreshStatus();
    }

    private static double NormalizeThreshold(double value, double minimum)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return minimum;
        return System.Math.Round(System.Math.Clamp(value, minimum, 10000000), 0);
    }

    private void ApplyWatchdogConfiguration(bool showToast)
    {
        if (!WatchdogEnabled)
        {
            GameWatchdogService.Stop();
            return;
        }
        StartWatchdogWithToast(showToast);
    }

    private void StartWatchdogWithToast(bool showToast)
    {
        try
        {
            if (!GameWatchdogService.Start(out var error) && showToast && !string.IsNullOrWhiteSpace(error))
                ToastHelper.Warn("句柄看护未启动", error);
        }
        catch (Exception ex)
        {
            if (showToast)
                ToastHelper.Warn("句柄看护未启动", ex.Message);
        }
    }

    #endregion

    #region 状态显示

    [ObservableProperty]
    private string _lunaStatus = ExtensionProcessManager.LunaStatusText;

    [ObservableProperty]
    private string _speedhackStatus = ExtensionProcessManager.SpeedhackStatusText;

    [ObservableProperty]
    private string _watchdogStatus = GameWatchdogService.StatusText;

    [ObservableProperty]
    private string _watchdogGamePathHint = string.Empty;

    [ObservableProperty]
    private string _lunaComponentHint = ExtensionProcessManager.LunaAvailable
        ? "已检测到 luna.exe"
        : "仅 Luna 发行包内置 luna.exe；标准包/Agent 包不会启动该功能。";

    [ObservableProperty]
    private string _speedhackComponentHint = ExtensionProcessManager.SpeedhackAvailable
        ? "已检测到 speedhack\\maa_speedhack.exe 与节点配置 speedog.conf"
        : "未检测到变速组件；新版 x86_64 发行包会内置 speedhack\\ 目录。";

    [ObservableProperty]
    private string _speedhackModeHint = "按 MAA 日志节点自动变速（规则见 speedhack\\speedog.conf）";

    public void ReloadFromConfiguration()
    {
        _isSyncing = true;
        try
        {
            LunaBackgroundEnabled = ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableLunaBackground, false);
            LunaWindowGuard = ConfigurationManager.Current.GetValue(ConfigurationKeys.LunaWindowGuard, true);
            SpeedhackEnabled = ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableSpeedhack, false);
            SpeedhackAutoMode = ConfigurationManager.Current.GetValue(ConfigurationKeys.SpeedhackAutoMode, true);
            SpeedhackManualSpeed = ConfigurationManager.Current.GetValue(ConfigurationKeys.SpeedhackManualSpeed, 10.0);
            WatchdogEnabled = ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableWatchdog, false);
            WatchdogSoftThreshold = ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogSoftThreshold, 60000);
            WatchdogHardThreshold = ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogHardThreshold, 100000);
            WatchdogCheckInterval = ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogCheckInterval, 30);
            WatchdogCompleteNodes = ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogCompleteNodes,
                "134重置_再次作战,81N重置_重新作战,跑步机_再次作战,ad逃亡_结束回合1,灰域_确认切换");
        }
        finally
        {
            _isSyncing = false;
        }
        EnsureDisclaimerState();
        RefreshStatus();
    }

    private void OnExtensionStatusChanged()
    {
        DispatcherHelper.PostOnMainThread(RefreshStatus);
    }

    public void RefreshStatus()
    {
        LunaStatus = ExtensionProcessManager.LunaStatusText;
        SpeedhackStatus = ExtensionProcessManager.SpeedhackStatusText;
        WatchdogStatus = GameWatchdogService.StatusText;
        var gamePath = GameWatchdogService.DetectedGamePath;
        WatchdogGamePathHint = string.IsNullOrWhiteSpace(gamePath)
            ? "尚未记录游戏路径；触发重启时会自动从运行中的游戏进程获取，也可在配置中手动填写 Extensions.Watchdog.GamePath。"
            : $"游戏路径：{gamePath}";
        LunaComponentHint = ExtensionProcessManager.LunaAvailable
            ? "已检测到 luna.exe"
            : "仅 Luna 发行包内置 luna.exe；标准包/Agent 包不会启动该功能。";
        SpeedhackComponentHint = ExtensionProcessManager.SpeedhackAvailable
            ? "已检测到 speedhack\\maa_speedhack.exe 与节点配置 speedog.conf"
            : "未检测到变速组件；新版 x86_64 发行包会内置 speedhack\\ 目录。";
        SpeedhackModeHint = SpeedhackAutoMode
            ? "按 MAA 日志节点自动变速（规则见 speedhack\\speedog.conf）"
            : "固定倍速；切换任务或游戏重启后会自动重连并保持该倍速";
    }

    #endregion
}
