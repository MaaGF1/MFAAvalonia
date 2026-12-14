using CommunityToolkit.Mvvm.ComponentModel;
using MFAAvalonia.Configuration;
using MFAAvalonia.Helper;

namespace MFAAvalonia.ViewModels.UsersControls.Settings;

/// <summary>
/// “扩展功能”页：管理内置的后台点击与变速。
/// </summary>
public partial class ExtensionSettingsUserControlModel : ViewModelBase
{
    private bool _isSyncing;
    private bool _statusHooked;

    protected override void Initialize()
    {
        if (!_statusHooked)
        {
            _statusHooked = true;
            ExtensionProcessManager.StatusChanged += OnExtensionStatusChanged;
        }
        RefreshStatus();
    }

    #region 后台点击（Luna）

    [ObservableProperty]
    private bool _lunaBackgroundEnabled =
        ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableLunaBackground, false);

    partial void OnLunaBackgroundEnabledChanged(bool value)
    {
        if (_isSyncing) return;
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

    #region 状态显示

    [ObservableProperty]
    private string _lunaStatus = ExtensionProcessManager.LunaStatusText;

    [ObservableProperty]
    private string _speedhackStatus = ExtensionProcessManager.SpeedhackStatusText;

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
            SpeedhackEnabled = ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableSpeedhack, false);
            SpeedhackAutoMode = ConfigurationManager.Current.GetValue(ConfigurationKeys.SpeedhackAutoMode, true);
            SpeedhackManualSpeed = ConfigurationManager.Current.GetValue(ConfigurationKeys.SpeedhackManualSpeed, 10.0);
        }
        finally
        {
            _isSyncing = false;
        }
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
