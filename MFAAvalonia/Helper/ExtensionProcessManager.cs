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

    // Luna 健康检查：定期 PING 命名管道；连续失败视为无响应，按预算自动重启。
    private const int LunaHealthIntervalMs = 5000;
    private const int LunaHealthTimeoutMs = 1500;
    private const int LunaHealthFailureThreshold = 2;
    private const int LunaMaxAutoRestarts = 3;
    private static readonly TimeSpan LunaRestartBudgetWindow = TimeSpan.FromMinutes(10);

    private static Process? _lunaProcess;
    private static Process? _speedhackProcess;
    private static StreamWriter? _speedhackInput;
    private static bool _hooksRegistered;
    private static bool _shuttingDown;

    private static Thread? _lunaHealthThread;
    private static readonly ManualResetEventSlim LunaHealthStopEvent = new(false);
    private static bool _lunaHealthRunning;
    private static int _lunaHealthFailures;
    private static bool _lunaHealthHealthy;
    private static bool _lunaRestarting;
    private static int _lunaAutoRestartCount;
    private static DateTime _lunaAutoRestartWindowStart = DateTime.MinValue;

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
                LoggerHelper.Warning("[扩展] 尚未同意实验性功能免责声明，已关闭后台点击与变速；请到设置-实验性功能重新启用并同意免责声明");
            }
            return;
        }

        if (config.GetValue(ConfigurationKeys.EnableSpeedhack, false)
            && !config.GetValue(ConfigurationKeys.SpeedhackDisclaimerAccepted, false))
        {
            config.SetValue(ConfigurationKeys.EnableSpeedhack, false);
            LoggerHelper.Warning("[扩展] 尚未确认变速功能风险告知与免责声明，已关闭变速；请到设置-实验性功能重新启用变速并完成确认");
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

    public static bool StartLuna(out string error) => StartLunaCore(out error, false);

    private static bool StartLunaCore(out string error, bool fromAutoRestart)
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

            if (fromAutoRestart)
            {
                // 自动重启期间用户可能已手动关闭/回收：此时放弃启动，避免“关了又起”
                if (LunaHealthStopEvent.IsSet
                    || !ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableLunaBackground, false))
                {
                    error = "已取消自动重启";
                    return false;
                }
            }

            if (!fromAutoRestart)
            {
                // 用户手动开启/恢复启动：重置自动重启预算与健康计数
                _lunaAutoRestartCount = 0;
                _lunaAutoRestartWindowStart = DateTime.MinValue;
                _lunaHealthFailures = 0;
                _lunaHealthHealthy = false;
            }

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
                            _lunaDetail = fromAutoRestart
                                ? $"运行中（已自动重启，PID={process.Id}）"
                                : "运行中（等待游戏并自动注入）";
                            LoggerHelper.Info(fromAutoRestart
                                ? $"[扩展][Luna健康检查] Luna 已自动重启成功（PID={process.Id}），将重新注入游戏"
                                : $"[扩展] 已启动 Luna 后台点击守护进程 PID={process.Id}");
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

        if (ok)
            EnsureLunaHealthMonitor();

        return ok;
    }

    public static void StopLuna()
    {
        StopLunaHealthMonitor();

        Process? process;
        lock (SyncRoot)
        {
            process = _lunaProcess;
            _lunaProcess = null;
            _lunaDetail = string.Empty;
            _lunaHealthFailures = 0;
            _lunaHealthHealthy = false;
        }

        if (process != null)
        {
            LoggerHelper.Info("[扩展] 停止 Luna 后台点击守护进程");
            KillProcess(process, 1500);
        }
        NotifyChanged();
    }

    /// <summary>
    /// 只结束当前 Luna 守护进程（不修改配置、不停止健康检查线程），供自动重启与一键回收复用。
    /// 先把 _lunaProcess 置空，确保随后的 Exited 事件不会再次触发自动重启。
    /// </summary>
    private static Process? DetachLunaProcess(string reason, bool log)
    {
        Process? process;
        lock (SyncRoot)
        {
            process = _lunaProcess;
            _lunaProcess = null;
            _lunaDetail = string.Empty;
            _lunaHealthFailures = 0;
            _lunaHealthHealthy = false;
        }

        if (process != null)
        {
            if (log)
                LoggerHelper.Info($"[扩展] 停止 Luna 守护进程（{reason}）");
            KillProcess(process, 1500);
        }
        return process;
    }

    private static void OnLunaExited(object? sender, EventArgs e)
    {
        if (sender is not Process process)
            return;

        var notify = false;
        var autoRestart = false;
        lock (SyncRoot)
        {
            if (!ReferenceEquals(_lunaProcess, process))
                return;

            _lunaProcess = null;
            _lunaDetail = string.Empty;
            _lunaHealthFailures = 0;
            _lunaHealthHealthy = false;
            if (!_shuttingDown)
            {
                var code = TryGetExitCode(process);
                _lunaLastError = $"Luna 守护进程已退出（代码 {code}）";
                LoggerHelper.Warning($"[扩展] {_lunaLastError}");

                var stillEnabled = false;
                try
                {
                    stillEnabled = ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableLunaBackground, false);
                }
                catch
                {
                }

                if (stillEnabled)
                {
                    // 用户仍开着 Luna 后台点击：视为中途掉线，交由健康检查自动重启；
                    // 达到重启预算仍失败时才关闭开关并报警。
                    LoggerHelper.Warning("[扩展][Luna健康检查] 报警：Luna 守护进程在启用期间意外退出，后台点击暂时失效，正在尝试自动重启");
                    _lunaLastError = $"Luna 守护进程意外退出（代码 {code}），正在自动重启";
                    autoRestart = true;
                }
            }
            notify = true;
        }

        TryDispose(process);
        if (notify)
            NotifyChanged();

        if (autoRestart)
            ThreadPool.QueueUserWorkItem(_ => TryAutoRestartLuna("守护进程意外退出"));
    }

    #region Luna 健康检查与一键回收

    private static void EnsureLunaHealthMonitor()
    {
        lock (SyncRoot)
        {
            if (_shuttingDown)
                return;
            if (_lunaHealthRunning && _lunaHealthThread != null && _lunaHealthThread.IsAlive)
                return;

            LunaHealthStopEvent.Reset();
            _lunaHealthFailures = 0;
            _lunaHealthHealthy = false;
            _lunaHealthRunning = true;
            _lunaHealthThread = new Thread(LunaHealthLoop)
            {
                IsBackground = true,
                Name = "LunaHealthMonitor",
            };
            _lunaHealthThread.Start();
        }
    }

    private static void StopLunaHealthMonitor()
    {
        LunaHealthStopEvent.Set();
        var thread = _lunaHealthThread;
        _lunaHealthThread = null;
        _lunaHealthRunning = false;
        if (thread != null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            try
            {
                thread.Join(600);
            }
            catch
            {
            }
        }
    }

    private static void LunaHealthLoop()
    {
        LoggerHelper.Info($"[扩展][Luna健康检查] 已启动（每 {LunaHealthIntervalMs / 1000} 秒 PING 一次管道，连续 {LunaHealthFailureThreshold} 次无响应触发自动重启）");
        while (!LunaHealthStopEvent.IsSet)
        {
            if (LunaHealthStopEvent.Wait(LunaHealthIntervalMs))
                break;
            try
            {
                CheckLunaHealthOnce();
            }
            catch (Exception ex)
            {
                LoggerHelper.Warning($"[扩展][Luna健康检查] 检查异常: {ex.Message}");
            }
        }
        LoggerHelper.Info("[扩展][Luna健康检查] 已停止");
    }

    private static void CheckLunaHealthOnce()
    {
        Process? proc;
        lock (SyncRoot)
        {
            if (_shuttingDown || _lunaRestarting)
                return;
            proc = _lunaProcess;
        }

        var enabled = false;
        try
        {
            enabled = ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableLunaBackground, false);
        }
        catch
        {
        }

        if (!enabled)
            return;

        if (!IsAlive(proc))
        {
            if (proc != null)
                return; // 进程刚退出，由 OnLunaExited 负责处理

            // 开关仍开启但守护进程不在（例如上一次自动重启失败），继续按预算重试
            _lunaHealthFailures++;
            if (_lunaHealthFailures >= LunaHealthFailureThreshold)
            {
                _lunaHealthFailures = 0;
                LoggerHelper.Warning("[扩展][Luna健康检查] 报警：Luna 守护进程未在运行，正在尝试自动重启");
                TryAutoRestartLuna("守护进程未运行");
            }
            return;
        }

        if (LunaPipeClient.TryPing(LunaHealthTimeoutMs, out var response))
        {
            var recovered = !_lunaHealthHealthy || _lunaHealthFailures > 0;
            _lunaHealthFailures = 0;
            if (!_lunaHealthHealthy)
            {
                _lunaHealthHealthy = true;
                lock (SyncRoot)
                {
                    if (IsAlive(_lunaProcess))
                    {
                        _lunaDetail = "运行中（健康检查正常）";
                        _lunaLastError = string.Empty;
                    }
                }
                LoggerHelper.Info($"[扩展][Luna健康检查] 管道响应正常（{response}），Luna 运行健康");
                NotifyChanged();
            }
            else if (recovered)
            {
                LoggerHelper.Info("[扩展][Luna健康检查] 管道已恢复响应，Luna 运行健康");
            }
            return;
        }

        _lunaHealthHealthy = false;
        _lunaHealthFailures++;
        LoggerHelper.Warning($"[扩展][Luna健康检查] 管道无响应或超时（{LunaHealthTimeoutMs}ms，第 {_lunaHealthFailures}/{LunaHealthFailureThreshold} 次），Luna 可能已卡死或管道阻塞");
        if (_lunaHealthFailures < LunaHealthFailureThreshold)
            return;

        _lunaHealthFailures = 0;
        lock (SyncRoot)
        {
            if (IsAlive(_lunaProcess))
            {
                _lunaDetail = "无响应，正在自动重启…";
                _lunaLastError = "Luna 无响应，正在自动重启";
            }
        }
        NotifyChanged();
        LoggerHelper.Warning("[扩展][Luna健康检查] 报警：检测到 Luna 守护进程无响应，后台点击已失效，正在尝试自动重启 Luna");
        ToastHelper.Warn("Luna 无响应", "检测到 Luna 守护进程无响应，正在尝试自动重启以恢复后台点击。");
        TryAutoRestartLuna("健康检查无响应");
    }

    private static void TryAutoRestartLuna(string reason)
    {
        lock (SyncRoot)
        {
            if (_shuttingDown || _lunaRestarting)
                return;
            _lunaRestarting = true;
        }

        try
        {
            var now = DateTime.UtcNow;
            if (now - _lunaAutoRestartWindowStart > LunaRestartBudgetWindow)
            {
                _lunaAutoRestartWindowStart = now;
                _lunaAutoRestartCount = 0;
            }

            if (_lunaAutoRestartCount >= LunaMaxAutoRestarts)
            {
                LoggerHelper.Error($"[扩展][Luna健康检查] 报警：{LunaRestartBudgetWindow.TotalMinutes:0} 分钟内已自动重启 {LunaMaxAutoRestarts} 次仍未恢复，停止自动重启并关闭 Luna 后台点击；请检查游戏状态与 luna_daemon.log 后手动重新开启");
                DetachLunaProcess("自动重启次数超限", true);
                lock (SyncRoot)
                {
                    _lunaLastError = "Luna 多次无响应/异常退出，已停止自动重启（详见 luna_daemon.log）";
                    _lunaDetail = string.Empty;
                }
                try
                {
                    ConfigurationManager.Current.SetValue(ConfigurationKeys.EnableLunaBackground, false);
                }
                catch (Exception ex)
                {
                    LoggerHelper.Warning($"[扩展] 重置 Luna 开关失败: {ex.Message}");
                }
                StopLunaHealthMonitor();
                NotifyChanged();
                ToastHelper.Error("Luna 自动重启失败", "Luna 多次无响应/异常退出，已停止自动重启并关闭 Luna 后台点击，请检查后手动重新开启。");
                return;
            }

            _lunaAutoRestartCount++;
            var attempt = _lunaAutoRestartCount;
            LoggerHelper.Warning($"[扩展][Luna健康检查] 开始第 {attempt}/{LunaMaxAutoRestarts} 次自动重启 Luna（原因：{reason}）");

            DetachLunaProcess(reason, false);

            // 第一次快速重启，之后稍作退避，避免守护进程/游戏尚未就绪时连环重启
            var backoffMs = attempt <= 1 ? 800 : 2000;
            if (LunaHealthStopEvent.Wait(backoffMs))
                return;

            if (StartLunaCore(out var error, true))
            {
                LoggerHelper.Info($"[扩展][Luna健康检查] 第 {attempt} 次自动重启完成，后台点击已恢复（如任务仍在运行会自动重新注入并继续）");
                ToastHelper.Success("Luna 已自动重启", "Luna 守护进程已自动重启，后台点击已恢复。");
            }
            else
            {
                LoggerHelper.Error($"[扩展][Luna健康检查] 第 {attempt} 次自动重启失败: {error}");
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Error($"[扩展][Luna健康检查] 自动重启 Luna 异常: {ex.Message}", ex);
        }
        finally
        {
            lock (SyncRoot)
            {
                _lunaRestarting = false;
            }
        }
    }

    /// <summary>
    /// 一键回收 Luna：解除游戏窗口锁定与鼠标钩子、通知 hook 复位、结束所有 luna.exe 并关闭 Luna 后台点击开关。
    /// 用于 Luna 无响应/管道卡死/任务异常中断时立即拿回游戏控制权。
    /// </summary>
    public static string ReclaimLuna(string reason = "设置页一键回收")
    {
        LoggerHelper.Info($"[扩展] 开始一键回收 Luna（{reason}）…");

        try
        {
            GameWindowGuardService.Stop("一键回收 Luna");
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[扩展] 一键回收：释放游戏窗口锁定失败: {ex.Message}");
        }

        // 若管道仍可用，先让 hook 立即解除锁定/坐标伪造/滚轮屏蔽
        var pipeNotified = false;
        try
        {
            if (LunaPipeClient.TrySendOneShot("UNLOCK", 300, out _))
            {
                LunaPipeClient.TrySendOneShot("RESET", 300, out _);
                pipeNotified = true;
            }
        }
        catch
        {
        }

        StopLunaHealthMonitor();

        var killed = 0;
        var current = DetachLunaProcess("一键回收", false);
        if (current != null)
            killed++;
        killed += TerminateStaleLunaProcesses();

        try
        {
            ConfigurationManager.Current.SetValue(ConfigurationKeys.EnableLunaBackground, false);
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[扩展] 一键回收：关闭 Luna 开关失败: {ex.Message}");
        }

        lock (SyncRoot)
        {
            _lunaDetail = string.Empty;
            _lunaLastError = string.Empty;
            _lunaHealthFailures = 0;
            _lunaHealthHealthy = false;
            _lunaRestarting = false;
            _lunaAutoRestartCount = 0;
            _lunaAutoRestartWindowStart = DateTime.MinValue;
        }

        LoggerHelper.Info($"[扩展] 一键回收完成：已释放游戏窗口控制权，结束 {killed} 个 Luna 进程{(pipeNotified ? "，已通知 hook 复位" : "（管道无响应，已强制结束）")}");
        NotifyChanged();

        if (killed > 0)
            return $"已回收 Luna 并释放游戏窗口控制权（结束进程 {killed} 个）";
        return pipeNotified
            ? "已释放游戏窗口控制权并复位 Luna（未发现运行中的 Luna 进程）"
            : "已释放游戏窗口控制权（未发现运行中的 Luna 进程）";
    }

    #endregion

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

        StopLunaHealthMonitor();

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

    private static int TerminateStaleLunaProcesses()
    {
        // 上一次异常退出/重复启动可能残留 luna.exe。多个守护进程同时注入
        // 会叠加多套 Frida Hook，旧脚本的 fakePos 仍是 (0,0)，导致后台点击
        // 全部落到窗口左上角，因此启动新守护进程前先清理同路径的残留进程。
        var killed = 0;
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
                    if (KillProcess(process, 1500))
                        killed++;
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
        return killed;
    }

    private static bool KillProcess(Process process, int waitMs)
    {
        var killed = false;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                process.WaitForExit(waitMs);
                killed = true;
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
        return killed;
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
