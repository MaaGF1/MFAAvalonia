using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using MFAAvalonia.Configuration;

namespace MFAAvalonia.Helper;

/// <summary>
/// 管理 MFAAvalonia 内置增强功能所需的伴随进程：
/// 1. Luna 后台点击守护进程 (luna.exe --daemon)
/// 2. 变速 worker (speedhack\maa_speedhack.exe，按节点日志或固定倍速驱动)
/// 生命周期与 GUI 对齐：启动时恢复、退出时回收；变速 worker 会先恢复游戏 1.0x 再退出。
/// </summary>
public static class ExtensionProcessManager
{
    private const string StatusPrefix = "@@MAAEXT@@";
    private static readonly object SyncRoot = new();

    private static Process? _lunaProcess;
    private static Process? _speedhackProcess;
    private static StreamWriter? _speedhackInput;
    private static bool _hooksRegistered;
    private static bool _shuttingDown;

    private static string _lunaDetail = string.Empty;
    private static string _lunaLastError = string.Empty;
    private static string _speedhackDetail = string.Empty;
    private static string _speedhackLastError = string.Empty;

    public static event Action? StatusChanged;

    public static string LunaExePath => Path.Combine(AppContext.BaseDirectory, "luna.exe");
    public static string LunaLogPath => Path.Combine(AppContext.BaseDirectory, "luna_daemon.log");
    public static string SpeedhackExePath => Path.Combine(AppContext.BaseDirectory, "speedhack", "maa_speedhack.exe");
    public static string SpeedhackConfigPath => Path.Combine(AppContext.BaseDirectory, "speedhack", "speedog.conf");
    public static string SpeedhackLogPath => Path.Combine(AppContext.BaseDirectory, "speedhack", "speedhack.log");
    // MFAAvalonia 2.10.x / MaaFramework 5.8.x 的日志落盘在 debug\maa.log
    // （旧版整合包/旧 fork 使用 debug\maafw.log；这里跟随当前发行版 GUI）。
    public static string SpeedhackMaaLogPath => Path.Combine(AppContext.BaseDirectory, "debug", "maa.log");

    public static bool IsWindows => OperatingSystem.IsWindows();
    public static bool LunaAvailable => IsWindows && File.Exists(LunaExePath);
    public static bool SpeedhackAvailable => IsWindows && File.Exists(SpeedhackExePath) && File.Exists(SpeedhackConfigPath);

    public static bool IsLunaRunning
    {
        get
        {
            lock (SyncRoot)
            {
                return IsAlive(_lunaProcess);
            }
        }
    }

    public static bool IsSpeedhackRunning
    {
        get
        {
            lock (SyncRoot)
            {
                return IsAlive(_speedhackProcess);
            }
        }
    }

    public static string LunaStatusText
    {
        get
        {
            lock (SyncRoot)
            {
                if (!IsWindows)
                    return "仅支持 Windows";
                if (!File.Exists(LunaExePath))
                    return "未找到 luna.exe（仅 Luna 发行包内置）";
                if (IsAlive(_lunaProcess))
                    return string.IsNullOrWhiteSpace(_lunaDetail)
                        ? "运行中（后台点击守护进程）"
                        : _lunaDetail;
                if (!string.IsNullOrWhiteSpace(_lunaLastError))
                    return $"{_lunaLastError}（日志: luna_daemon.log）";
                return "未启用";
            }
        }
    }

    public static string SpeedhackStatusText
    {
        get
        {
            lock (SyncRoot)
            {
                if (!IsWindows)
                    return "仅支持 Windows";
                if (!File.Exists(SpeedhackExePath))
                    return "未找到 speedhack\\maa_speedhack.exe（需要新版发行包）";
                if (!File.Exists(SpeedhackConfigPath))
                    return "未找到 speedhack\\speedog.conf";
                if (IsAlive(_speedhackProcess))
                    return string.IsNullOrWhiteSpace(_speedhackDetail)
                        ? "运行中，等待就绪..."
                        : _speedhackDetail;
                if (!string.IsNullOrWhiteSpace(_speedhackLastError))
                    return $"{_speedhackLastError}（日志: speedhack\\speedhack.log）";
                return "未启用";
            }
        }
    }

    public static string LunaLogHint => "luna_daemon.log";
    public static string SpeedhackLogHint => "speedhack\\speedhack.log";

    /// <summary>
    /// 应用启动后恢复上次启用的增强功能。
    /// </summary>
    public static void RestoreOnStartup()
    {
        EnsureHooks();
        if (!IsWindows)
            return;

        var config = ConfigurationManager.Current;
        if (!config.GetValue(ConfigurationKeys.ExtensionDisclaimerAccepted, false))
        {
            if (config.GetValue(ConfigurationKeys.EnableLunaBackground, false)
                || config.GetValue(ConfigurationKeys.EnableSpeedhack, false))
            {
                config.SetValue(ConfigurationKeys.EnableLunaBackground, false);
                config.SetValue(ConfigurationKeys.EnableSpeedhack, false);
                LoggerHelper.Warning("[扩展] 尚未同意测试性功能免责声明，已关闭后台点击与变速；请到设置-扩展功能重新启用并同意免责声明");
            }
            return;
        }

        if (config.GetValue(ConfigurationKeys.EnableLunaBackground, false))
        {
            if (!StartLuna(out var error))
            {
                LoggerHelper.Warning($"[扩展] 启动 Luna 后台点击失败: {error}");
                config.SetValue(ConfigurationKeys.EnableLunaBackground, false);
            }
            else if (!IsLunaRunning)
            {
                LoggerHelper.Warning("[扩展] Luna 后台点击启动后未保持运行，已关闭自动启动");
                config.SetValue(ConfigurationKeys.EnableLunaBackground, false);
            }
        }

        if (config.GetValue(ConfigurationKeys.EnableSpeedhack, false))
        {
            var autoMode = config.GetValue(ConfigurationKeys.SpeedhackAutoMode, true);
            var manualSpeed = config.GetValue(ConfigurationKeys.SpeedhackManualSpeed, 10.0);
            if (!StartSpeedhack(autoMode, manualSpeed, out var error))
            {
                LoggerHelper.Warning($"[扩展] 启动变速 worker 失败: {error}");
                config.SetValue(ConfigurationKeys.EnableSpeedhack, false);
            }
        }
    }

    private static void EnsureHooks()
    {
        if (_hooksRegistered)
            return;
        _hooksRegistered = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownAll();
    }

    public static bool StartLuna(out string error)
    {
        error = string.Empty;
        var ok = false;
        var changed = false;
        EnsureHooks();

        lock (SyncRoot)
        {
            if (_shuttingDown)
            {
                error = "应用正在退出";
                return false;
            }
            if (!IsWindows)
            {
                error = "仅支持 Windows";
                return false;
            }
            if (IsAlive(_lunaProcess))
                return true;

            if (!File.Exists(LunaExePath))
            {
                error = "未找到 luna.exe，请使用 Luna 版发行包";
                _lunaLastError = error;
                changed = true;
            }
            else
            {
                TerminateStaleLunaProcesses();
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = LunaExePath,
                        WorkingDirectory = AppContext.BaseDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    psi.ArgumentList.Add("--daemon");

                    var process = new Process
                    {
                        StartInfo = psi,
                        EnableRaisingEvents = true,
                    };
                    process.Exited += OnLunaExited;
                    _lunaProcess = process;
                    _lunaDetail = "启动中...";
                    _lunaLastError = string.Empty;

                    if (process.Start())
                    {
                        // 守护进程缺少依赖/初始化失败时进程会立刻退出；这里做短暂健康检查，
                        // 避免把失败当成成功写入配置导致下次启动反复弹出失败窗口。
                        if (!WaitForStartupHealth(process, 700))
                        {
                            var code = TryGetExitCode(process);
                            _lunaProcess = null;
                            _lunaDetail = string.Empty;
                            error = $"Luna 守护进程启动后立即退出（代码 {code}），请查看 {LunaLogHint}";
                            _lunaLastError = error;
                            LoggerHelper.Warning($"[扩展] {error}");
                            TryDispose(process);
                        }
                        else
                        {
                            _lunaDetail = "运行中（等待游戏并自动注入）";
                            LoggerHelper.Info($"[扩展] 已启动 Luna 后台点击守护进程 PID={process.Id}");
                            ok = true;
                        }
                    }
                    else
                    {
                        _lunaProcess = null;
                        _lunaDetail = string.Empty;
                        error = "无法启动 luna.exe";
                        _lunaLastError = error;
                    }
                    changed = true;
                }
                catch (Exception ex)
                {
                    _lunaProcess = null;
                    _lunaDetail = string.Empty;
                    error = $"启动 luna.exe 失败: {ex.Message}";
                    _lunaLastError = error;
                    LoggerHelper.Error(error, ex);
                    changed = true;
                }
            }
        }

        if (changed)
            NotifyChanged();
        return ok;
    }

    public static void StopLuna()
    {
        Process? process;
        lock (SyncRoot)
        {
            process = _lunaProcess;
            _lunaProcess = null;
            _lunaDetail = string.Empty;
        }

        if (process != null)
        {
            LoggerHelper.Info("[扩展] 停止 Luna 后台点击守护进程");
            KillProcess(process, 1500);
        }
        NotifyChanged();
    }

    private static void OnLunaExited(object? sender, EventArgs e)
    {
        if (sender is not Process process)
            return;

        var notify = false;
        lock (SyncRoot)
        {
            if (!ReferenceEquals(_lunaProcess, process))
                return;

            _lunaProcess = null;
            _lunaDetail = string.Empty;
            if (!_shuttingDown)
            {
                var code = TryGetExitCode(process);
                _lunaLastError = $"Luna 守护进程已退出（代码 {code}）";
                LoggerHelper.Warning($"[扩展] {_lunaLastError}");
                // 异常退出后关闭持久化开关，避免下次启动自动重试并重复弹窗。
                try
                {
                    ConfigurationManager.Current.SetValue(ConfigurationKeys.EnableLunaBackground, false);
                }
                catch (Exception ex)
                {
                    LoggerHelper.Warning($"[扩展] 重置 Luna 开关失败: {ex.Message}");
                }
            }
            notify = true;
        }

        TryDispose(process);
        if (notify)
            NotifyChanged();
    }

    public static bool StartSpeedhack(bool autoMode, double manualSpeed, out string error)
    {
        error = string.Empty;
        var ok = false;
        var changed = false;
        manualSpeed = NormalizeSpeed(manualSpeed);
        EnsureHooks();

        lock (SyncRoot)
        {
            if (_shuttingDown)
            {
                error = "应用正在退出";
                return false;
            }
            if (!IsWindows)
            {
                error = "仅支持 Windows";
                return false;
            }
            if (IsAlive(_speedhackProcess))
            {
                ApplySpeedhackMode(autoMode, manualSpeed);
                return true;
            }

            if (!File.Exists(SpeedhackExePath))
            {
                error = "未找到 speedhack\\maa_speedhack.exe，请使用新版发行包";
                _speedhackLastError = error;
                changed = true;
            }
            else if (!File.Exists(SpeedhackConfigPath))
            {
                error = "未找到 speedhack\\speedog.conf";
                _speedhackLastError = error;
                changed = true;
            }
            else
            {
                try
                {
                    var workingDir = Path.GetDirectoryName(SpeedhackExePath) ?? AppContext.BaseDirectory;
                    var psi = new ProcessStartInfo
                    {
                        FileName = SpeedhackExePath,
                        WorkingDirectory = workingDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    };
                    psi.ArgumentList.Add("--headless");
                    psi.ArgumentList.Add("--control-stdin");
                    psi.ArgumentList.Add("--mode");
                    psi.ArgumentList.Add(autoMode ? "auto" : "manual");
                    psi.ArgumentList.Add("--speed");
                    psi.ArgumentList.Add(manualSpeed.ToString("0.###", CultureInfo.InvariantCulture));
                    psi.ArgumentList.Add("--config");
                    psi.ArgumentList.Add(SpeedhackConfigPath);
                    psi.ArgumentList.Add("--log");
                    psi.ArgumentList.Add(SpeedhackMaaLogPath);
                    psi.Environment["PYTHONIOENCODING"] = "utf-8";
                    psi.Environment["PYTHONUTF8"] = "1";

                    var process = new Process
                    {
                        StartInfo = psi,
                        EnableRaisingEvents = true,
                    };
                    process.OutputDataReceived += OnSpeedhackOutput;
                    process.ErrorDataReceived += OnSpeedhackError;
                    process.Exited += OnSpeedhackExited;

                    _speedhackProcess = process;
                    _speedhackDetail = autoMode ? "启动中（自动按节点变速）..." : $"启动中（固定 {manualSpeed:g}x）...";
                    _speedhackLastError = string.Empty;

                    if (process.Start())
                    {
                        _speedhackInput = process.StandardInput;
                        _speedhackInput.AutoFlush = true;
                        process.BeginOutputReadLine();
                        process.BeginErrorReadLine();
                        LoggerHelper.Info(
                            $"[扩展] 已启动变速 worker PID={process.Id} mode={(autoMode ? "auto" : "manual")} speed={manualSpeed:g}x");
                        ok = true;
                    }
                    else
                    {
                        _speedhackProcess = null;
                        _speedhackDetail = string.Empty;
                        error = "无法启动 maa_speedhack.exe";
                        _speedhackLastError = error;
                    }
                    changed = true;
                }
                catch (Exception ex)
                {
                    _speedhackProcess = null;
                    _speedhackInput = null;
                    _speedhackDetail = string.Empty;
                    error = $"启动 maa_speedhack.exe 失败: {ex.Message}";
                    _speedhackLastError = error;
                    LoggerHelper.Error(error, ex);
                    changed = true;
                }
            }
        }

        if (changed)
            NotifyChanged();
        return ok;
    }

    /// <summary>
    /// 向已运行的变速 worker 切换模式或固定倍速。
    /// </summary>
    public static void ApplySpeedhackMode(bool autoMode, double manualSpeed)
    {
        manualSpeed = NormalizeSpeed(manualSpeed);
        StreamWriter? input;
        Process? process;
        lock (SyncRoot)
        {
            input = _speedhackInput;
            process = _speedhackProcess;
        }

        if (input == null || !IsAlive(process))
            return;

        try
        {
            input.WriteLine(autoMode ? "auto" : $"speed {manualSpeed.ToString("0.###", CultureInfo.InvariantCulture)}");
            input.Flush();
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[扩展] 发送变速控制命令失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 优雅停止变速 worker：发送 quit 并关闭 stdin，worker 会先把游戏恢复到 1.0x 再退出。
    /// 超时后才强制结束进程树。
    /// </summary>
    public static void StopSpeedhack()
    {
        Process? process;
        StreamWriter? input;
        lock (SyncRoot)
        {
            process = _speedhackProcess;
            input = _speedhackInput;
            _speedhackProcess = null;
            _speedhackInput = null;
            _speedhackDetail = string.Empty;
            _speedhackLastError = string.Empty;
        }

        if (process == null)
            return;

        LoggerHelper.Info("[扩展] 停止变速 worker，等待恢复 1.0x...");
        try
        {
            if (input != null)
            {
                try
                {
                    input.WriteLine("quit");
                    input.Flush();
                    input.Close();
                }
                catch
                {
                    // stdin 可能已断开，直接等退出即可
                }
            }

            if (!WaitForExit(process, 4000))
            {
                LoggerHelper.Warning("[扩展] 变速 worker 未在 4 秒内退出，强制结束进程树");
                KillProcess(process, 1000);
            }
        }
        finally
        {
            TryDispose(process);
        }

        NotifyChanged();
    }

    /// <summary>
    /// 应用退出时调用（OnShutdownRequested / ProcessExit 兜底），同步回收伴随进程。
    /// </summary>
    public static void ShutdownAll()
    {
        Process? luna;
        Process? speedhack;
        StreamWriter? input;

        lock (SyncRoot)
        {
            if (_shuttingDown)
                return;
            _shuttingDown = true;
            luna = _lunaProcess;
            speedhack = _speedhackProcess;
            input = _speedhackInput;
            _lunaProcess = null;
            _speedhackProcess = null;
            _speedhackInput = null;
        }

        if (speedhack != null)
        {
            try
            {
                if (input != null)
                {
                    try
                    {
                        input.WriteLine("quit");
                        input.Flush();
                        input.Close();
                    }
                    catch
                    {
                    }
                }

                if (!WaitForExit(speedhack, 4000))
                    KillProcess(speedhack, 1000);
            }
            finally
            {
                TryDispose(speedhack);
            }
        }

        if (luna != null)
            KillProcess(luna, 1500);
    }

    private static void OnSpeedhackOutput(object sender, DataReceivedEventArgs e)
    {
        var line = e.Data;
        if (line == null)
            return;

        if (line.StartsWith(StatusPrefix, StringComparison.Ordinal))
        {
            var detail = line.Substring(StatusPrefix.Length).Trim();
            lock (SyncRoot)
            {
                _speedhackDetail = detail;
                _speedhackLastError = string.Empty;
            }
            NotifyChanged();
            return;
        }

        LoggerHelper.Info($"[speedhack] {line}");
    }

    private static void OnSpeedhackError(object sender, DataReceivedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(e.Data))
            LoggerHelper.Warning($"[speedhack:stderr] {e.Data}");
    }

    private static void OnSpeedhackExited(object? sender, EventArgs e)
    {
        if (sender is not Process process)
            return;

        var notify = false;
        lock (SyncRoot)
        {
            if (!ReferenceEquals(_speedhackProcess, process))
                return;

            _speedhackProcess = null;
            _speedhackInput = null;
            _speedhackDetail = string.Empty;
            if (!_shuttingDown)
            {
                var code = TryGetExitCode(process);
                _speedhackLastError = $"变速进程已退出（代码 {code}）";
                LoggerHelper.Warning($"[扩展] {_speedhackLastError}");
            }
            notify = true;
        }

        TryDispose(process);
        if (notify)
            NotifyChanged();
    }

    private static double NormalizeSpeed(double speed)
    {
        if (double.IsNaN(speed) || double.IsInfinity(speed) || speed <= 0)
            return 10.0;
        return Math.Round(Math.Clamp(speed, 0.1, 20.0), 3);
    }

    private static bool IsAlive(Process? process)
    {
        if (process == null)
            return false;
        try
        {
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static bool WaitForStartupHealth(Process process, int milliseconds)
    {
        try
        {
            if (process.WaitForExit(milliseconds))
                return false;
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static bool WaitForExit(Process process, int milliseconds)
    {
        try
        {
            return process.WaitForExit(milliseconds);
        }
        catch
        {
            return false;
        }
    }

    private static int TryGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static void TerminateStaleLunaProcesses()
    {
        // 上一次异常退出/重复启动可能残留 luna.exe。多个守护进程同时注入
        // 会叠加多套 Frida Hook，旧脚本的 fakePos 仍是 (0,0)，导致后台点击
        // 全部落到窗口左上角，因此启动新守护进程前先清理同路径的残留进程。
        try
        {
            var expectedPath = Path.GetFullPath(LunaExePath);
            foreach (var process in Process.GetProcessesByName("luna"))
            {
                try
                {
                    if (ReferenceEquals(process, _lunaProcess))
                    {
                        TryDispose(process);
                        continue;
                    }

                    string? processPath = null;
                    try
                    {
                        processPath = process.MainModule?.FileName;
                    }
                    catch
                    {
                        // 无法读取路径（例如更高权限的进程）时，仅按同名进程处理
                    }

                    if (!string.IsNullOrEmpty(processPath)
                        && !string.Equals(Path.GetFullPath(processPath), expectedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDispose(process);
                        continue;
                    }

                    LoggerHelper.Info($"[扩展] 发现残留 Luna 守护进程 PID={process.Id}，正在结束以避免重复注入");
                    KillProcess(process, 1500);
                }
                catch (Exception ex)
                {
                    LoggerHelper.Warning($"[扩展] 清理残留 Luna 进程失败: {ex.Message}");
                    TryDispose(process);
                }
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[扩展] 清理残留 Luna 进程失败: {ex.Message}");
        }
    }

    private static void KillProcess(Process process, int waitMs)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                process.WaitForExit(waitMs);
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[扩展] 结束伴随进程失败: {ex.Message}");
        }
        finally
        {
            TryDispose(process);
        }
    }

    private static void TryDispose(Process process)
    {
        try
        {
            process.Dispose();
        }
        catch
        {
        }
    }

    private static void NotifyChanged()
    {
        try
        {
            StatusChanged?.Invoke();
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[扩展] 刷新扩展状态失败: {ex.Message}");
        }
    }
}
