using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;

namespace MFAAvalonia.Helper;

/// <summary>
/// 句柄看护：移植自群友整合包 watchdog.py。
/// 游戏句柄数达到软阈值后，等待 MaaFW 日志里出现指定的完成节点，再停止任务并重启游戏与 MFA；
/// 达到硬阈值则立即重启。重启通过 --watchdog-restart 助手进程完成，确保游戏重新启动后
/// 以 --autostart -i &lt;实例&gt; 拉起新 GUI 并自动继续任务。
/// </summary>
public static class GameWatchdogService
{
    private sealed record WatchdogConfig(
        int SoftThreshold,
        int HardThreshold,
        int CheckIntervalSeconds,
        int StopWaitMs,
        HashSet<string> CompleteNodes);

    private static readonly string[] GameProcessNames = { "GirlsFrontLine", "GrilsFrontLine" };
    private static readonly object SyncRoot = new();

    private static CancellationTokenSource? _cts;
    private static Task? _loopTask;
    private static string _status = "未启用";
    private static int _triggering;

    public static event Action? StatusChanged;

    public static bool IsRunning
    {
        get
        {
            lock (SyncRoot)
            {
                return _cts != null;
            }
        }
    }

    public static string StatusText
    {
        get
        {
            lock (SyncRoot)
            {
                return _status;
            }
        }
    }

    public static string DetectedGamePath
    {
        get
        {
            try
            {
                return ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogGamePath, string.Empty);
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    public static bool Start(out string error)
    {
        error = string.Empty;
        lock (SyncRoot)
        {
            if (_cts != null)
                return true;
            if (!OperatingSystem.IsWindows())
            {
                error = "仅支持 Windows";
                SetStatusLocked(error);
                return false;
            }

            Interlocked.Exchange(ref _triggering, 0);
            _cts = new CancellationTokenSource();
            SetStatusLocked("运行中（等待检测游戏进程）");
            _loopTask = Task.Run(() => LoopAsync(_cts.Token));
            return true;
        }
    }

    public static void Stop()
    {
        CancellationTokenSource? cts;
        lock (SyncRoot)
        {
            cts = _cts;
            _cts = null;
            _loopTask = null;
            if (Volatile.Read(ref _triggering) == 0)
                _status = "未启用";
        }

        if (cts != null)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch
            {
            }
        }
        NotifyChanged();
    }

    /// <summary>配置变化后重新启动看护循环，让新阈值立即生效。</summary>
    public static void ApplyConfiguration(bool enabled, out string error)
    {
        error = string.Empty;
        if (!enabled)
        {
            Stop();
            return;
        }

        Stop();
        Start(out error);
    }

    public static void RestoreOnStartup()
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            var config = ConfigurationManager.Current;
            if (!config.GetValue(ConfigurationKeys.ExtensionDisclaimerAccepted, false))
            {
                if (config.GetValue(ConfigurationKeys.EnableWatchdog, false))
                {
                    config.SetValue(ConfigurationKeys.EnableWatchdog, false);
                    LoggerHelper.Warning("[句柄看护] 尚未同意测试性功能免责声明，已关闭句柄看护；请到设置-扩展功能重新启用并同意免责声明");
                }
                return;
            }

            if (ConfigurationManager.Current.GetValue(ConfigurationKeys.EnableWatchdog, false))
            {
                if (!Start(out var error))
                    LoggerHelper.Warning($"[句柄看护] 启动失败: {error}");
                else
                    LoggerHelper.Info("[句柄看护] 已随程序启动");
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"[句柄看护] 恢复启动失败: {ex.Message}");
        }
    }

    public static void Shutdown()
    {
        try
        {
            Stop();
        }
        catch
        {
        }
    }

    private static WatchdogConfig ReadConfig()
    {
        var config = ConfigurationManager.Current;
        var soft = config.GetValue(ConfigurationKeys.WatchdogSoftThreshold, 60000);
        var hard = config.GetValue(ConfigurationKeys.WatchdogHardThreshold, 100000);
        var interval = config.GetValue(ConfigurationKeys.WatchdogCheckInterval, 30);
        var stopWait = config.GetValue(ConfigurationKeys.WatchdogStopWaitMs, 5000);
        var nodesRaw = config.GetValue(ConfigurationKeys.WatchdogCompleteNodes,
            "134重置_再次作战,81N重置_重新作战,跑步机_再次作战,ad逃亡_结束回合1,灰域_确认切换");
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in (nodesRaw ?? string.Empty)
                     .Replace('，', ',')
                     .Replace('；', ',')
                     .Replace(';', ',')
                     .Split(new[] { ',', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var node = part.Trim();
            if (node.Length > 0)
                nodes.Add(node);
        }

        return new WatchdogConfig(
            Math.Max(100, soft),
            Math.Max(0, hard),
            Math.Clamp(interval, 2, 3600),
            Math.Clamp(stopWait, 0, 60000),
            nodes);
    }

    private static async Task LoopAsync(CancellationToken token)
    {
        var waiting = false;
        var logOffset = 0L;
        var pending = string.Empty;
        var nextSample = DateTime.MinValue;
        string? gameExe = null;

        while (!token.IsCancellationRequested)
        {
            try
            {
                var cfg = ReadConfig();
                var now = DateTime.UtcNow;

                if (now >= nextSample)
                {
                    nextSample = now.AddSeconds(cfg.CheckIntervalSeconds);

                    var processes = FindGameProcesses();
                    if (processes.Count == 0)
                    {
                        if (waiting)
                        {
                            waiting = false;
                            pending = string.Empty;
                        }
                        SetStatus("运行中：未检测到游戏进程（等待启动）");
                    }
                    else
                    {
                        var process = processes[0];
                        var path = TryGetProcessPath(process);
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            gameExe = path;
                            SaveGamePath(path);
                        }

                        int handles;
                        try
                        {
                            process.Refresh();
                            handles = process.HandleCount;
                        }
                        catch (Exception ex)
                        {
                            SetStatus($"运行中：无法读取游戏句柄（{ex.Message}），请以管理员身份运行 MFA");
                            await DelayWithToken(1000, token);
                            continue;
                        }

                        if (cfg.HardThreshold > 0 && handles >= cfg.HardThreshold)
                        {
                            await TriggerRestartAsync($"句柄 {handles} 达到硬阈值 {cfg.HardThreshold}", gameExe);
                            return;
                        }

                        if (handles >= cfg.SoftThreshold)
                        {
                            if (!waiting)
                            {
                                waiting = true;
                                pending = string.Empty;
                                logOffset = 0;
                                var logPath = GetMaaLogPath();
                                try
                                {
                                    if (File.Exists(logPath))
                                        logOffset = new FileInfo(logPath).Length;
                                }
                                catch
                                {
                                    logOffset = 0;
                                }
                                LoggerHelper.Warning(
                                    $"[句柄看护] 游戏句柄 {handles} 达到软阈值 {cfg.SoftThreshold}，开始等待完成节点: {string.Join("、", cfg.CompleteNodes)}");
                            }
                        }
                        else if (!waiting)
                        {
                            SetStatus($"运行中：游戏句柄 {handles}（软阈值 {cfg.SoftThreshold} / 硬阈值 {cfg.HardThreshold}）");
                        }

                        // 等待节点期间仍然按采样间隔检查硬阈值（下面下一轮采样会处理）。
                        if (waiting)
                        {
                            var matched = PollLog(GetMaaLogPath(), ref logOffset, ref pending, cfg.CompleteNodes);
                            if (matched != null)
                            {
                                LoggerHelper.Warning($"[句柄看护] 命中完成节点 {matched}（当前句柄 {handles}），准备停止任务并重启");
                                await TriggerRestartAsync($"命中完成节点 {matched}（句柄 {handles}）", gameExe);
                                return;
                            }
                            SetStatus($"游戏句柄 {handles} 已超过软阈值 {cfg.SoftThreshold}，等待完成节点: {string.Join("、", cfg.CompleteNodes)}");
                        }

                        foreach (var p in processes.Skip(1))
                            DisposeQuietly(p);
                        DisposeQuietly(process);
                    }
                }

                // 等待节点时加快日志轮询；平时等待下一次句柄采样。
                if (waiting)
                    await DelayWithToken(200, token);
                else
                    await DelayWithToken(300, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LoggerHelper.Warning($"[句柄看护] 监控循环异常: {ex.Message}");
                SetStatus($"运行异常: {ex.Message}");
                try
                {
                    await Task.Delay(3000, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private static async Task DelayWithToken(int milliseconds, CancellationToken token)
    {
        try
        {
            await Task.Delay(milliseconds, token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static string GetMaaLogPath() => Path.Combine(AppContext.BaseDirectory, "debug", "maa.log");

    private static List<Process> FindGameProcesses()
    {
        var list = new List<Process>();
        foreach (var name in GameProcessNames)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        if (!p.HasExited)
                            list.Add(p);
                        else
                            DisposeQuietly(p);
                    }
                    catch
                    {
                        DisposeQuietly(p);
                    }
                }
            }
            catch
            {
            }
        }
        return list;
    }

    private static string? TryGetProcessPath(Process process)
    {
        try
        {
            var path = process.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return path;
        }
        catch
        {
        }
        return null;
    }

    private static string? FindGameExePath()
    {
        foreach (var name in GameProcessNames)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        var path = TryGetProcessPath(p);
                        if (!string.IsNullOrWhiteSpace(path))
                            return path;
                    }
                    finally
                    {
                        DisposeQuietly(p);
                    }
                }
            }
            catch
            {
            }
        }
        try
        {
            var saved = ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogGamePath, string.Empty);
            if (!string.IsNullOrWhiteSpace(saved))
                return saved;
        }
        catch
        {
        }
        return null;
    }

    private static void SaveGamePath(string path)
    {
        try
        {
            var current = ConfigurationManager.Current.GetValue(ConfigurationKeys.WatchdogGamePath, string.Empty);
            if (!string.Equals(current, path, StringComparison.OrdinalIgnoreCase))
                ConfigurationManager.Current.SetValue(ConfigurationKeys.WatchdogGamePath, path);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 增量读取 debug/maa.log，匹配新版 MaaFW 实际执行节点的日志行：
    /// [Actuator.cpp][L27][MaaNS::TaskNS::Actuator::run] [pipeline_data.name=节点名]
    /// 只匹配真正执行的节点，不匹配启动时 parse_node 的批量解析日志。
    /// </summary>
    private static string? PollLog(string path, ref long offset, ref string pending, HashSet<string> nodes)
    {
        if (nodes.Count == 0)
            return null;

        try
        {
            if (!File.Exists(path))
            {
                offset = 0;
                pending = string.Empty;
                return null;
            }

            long length;
            using (var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                length = probe.Length;
            }

            if (length < offset)
            {
                offset = 0;
                pending = string.Empty;
            }
            if (length <= offset)
                return null;

            string chunk;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                var buffer = new byte[Math.Min(256 * 1024, (int)Math.Min(int.MaxValue, fs.Length - offset))];
                var read = fs.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    return null;
                offset += read;
                chunk = Encoding.UTF8.GetString(buffer, 0, read);
            }

            var text = pending + chunk;
            var lastNewline = text.LastIndexOf('\n');
            if (lastNewline < 0)
            {
                pending = text;
                return null;
            }
            pending = text[(lastNewline + 1)..];

            foreach (var rawLine in text[..lastNewline].Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (!line.Contains("Actuator::run", StringComparison.Ordinal))
                    continue;
                var marker = "[pipeline_data.name=";
                var start = line.IndexOf(marker, StringComparison.Ordinal);
                if (start < 0)
                    continue;
                start += marker.Length;
                var end = line.IndexOf(']', start);
                if (end <= start)
                    continue;
                var name = line[start..end].Trim();
                if (nodes.Contains(name))
                    return name;
            }
        }
        catch
        {
            // 日志正被写入或正在切换，下次轮询重试
        }
        return null;
    }

    private static async Task TriggerRestartAsync(string reason, string? gameExe)
    {
        if (Interlocked.Exchange(ref _triggering, 1) != 0)
            return;

        try
        {
            LoggerHelper.Warning($"[句柄看护] 触发重启：{reason}");
            SetStatus($"触发重启：{reason}，正在停止任务...");

            var instanceId = "default";
            try
            {
                instanceId = MaaProcessorManager.Instance.Current?.InstanceId ?? "default";
            }
            catch
            {
            }

            // 1. 先在 UI 线程停止当前任务，避免带任务状态关闭。
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try
                    {
                        var vm = Instances.InstanceTabBarViewModel?.ActiveTab?.TaskQueueViewModel;
                        if (vm != null && vm.IsRunning)
                            vm.StopTask();
                    }
                    catch (Exception ex)
                    {
                        LoggerHelper.Warning($"[句柄看护] 停止任务失败: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                LoggerHelper.Warning($"[句柄看护] 调度停止任务失败: {ex.Message}");
            }

            for (var i = 0; i < 25; i++)
            {
                await Task.Delay(200);
                var running = false;
                try
                {
                    running = await Dispatcher.UIThread.InvokeAsync(() =>
                        Instances.InstanceTabBarViewModel?.ActiveTab?.TaskQueueViewModel?.IsRunning ?? false);
                }
                catch
                {
                }
                if (!running)
                    break;
            }
            await Task.Delay(800);

            // 2. 先停变速 worker，再结束游戏。
            try
            {
                ExtensionProcessManager.StopSpeedhack();
            }
            catch (Exception ex)
            {
                LoggerHelper.Warning($"[句柄看护] 停止变速 worker 失败: {ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(gameExe))
                gameExe = FindGameExePath();
            if (!string.IsNullOrWhiteSpace(gameExe))
                SaveGamePath(gameExe);
            else
                LoggerHelper.Warning("[句柄看护] 未获取到游戏可执行文件路径，重启助手将回退到 Steam URI 启动");

            SetStatus("正在结束游戏进程...");
            KillGameProcesses();
            await Task.Delay(1500);

            // 3. 启动重启助手：等待旧 GUI 退出 -> 启动游戏 -> 等窗口稳定 -> 用 --autostart 启动新 GUI。
            try
            {
                var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MFAAvalonia.exe");
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("--watchdog-restart");
                psi.ArgumentList.Add(Environment.ProcessId.ToString());
                psi.ArgumentList.Add(instanceId);
                psi.ArgumentList.Add(gameExe ?? string.Empty);
                psi.ArgumentList.Add("2500");
                Process.Start(psi);
                LoggerHelper.Warning($"[句柄看护] 重启助手已启动（实例={instanceId}, 游戏={gameExe ?? "Steam URI"}），正在关闭当前 MFA");
            }
            catch (Exception ex)
            {
                LoggerHelper.Error($"[句柄看护] 启动重启助手失败: {ex.Message}", ex);
                Interlocked.Exchange(ref _triggering, 0);
                SetStatus($"重启助手启动失败: {ex.Message}");
                return;
            }

            SetStatus("正在重启游戏与 MFA，完成后会自动继续任务...");
            try
            {
                Instances.PersistRuntimeState();
            }
            catch
            {
            }
            await Task.Delay(300);
            try
            {
                Instances.ShutdownApplication();
            }
            catch
            {
                Environment.Exit(0);
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Error($"[句柄看护] 重启流程异常: {ex.Message}", ex);
            SetStatus($"重启流程异常: {ex.Message}");
            Interlocked.Exchange(ref _triggering, 0);
        }
    }

    private static void KillGameProcesses()
    {
        foreach (var name in GameProcessNames)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        if (p.HasExited)
                            continue;
                        LoggerHelper.Warning($"[句柄看护] 结束游戏进程 {name}.exe PID={p.Id}");
                        p.Kill();
                        p.WaitForExit(3000);
                    }
                    catch (Exception ex)
                    {
                        LoggerHelper.Warning($"[句柄看护] 结束游戏进程失败: {ex.Message}");
                    }
                    finally
                    {
                        DisposeQuietly(p);
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static void SetStatus(string status)
    {
        lock (SyncRoot)
        {
            if (_status == status)
                return;
            _status = status;
        }
        NotifyChanged();
    }

    private static void SetStatusLocked(string status)
    {
        _status = status;
        NotifyChanged();
    }

    private static void NotifyChanged()
    {
        try
        {
            StatusChanged?.Invoke();
        }
        catch
        {
        }
    }

    private static void DisposeQuietly(Process process)
    {
        try
        {
            process.Dispose();
        }
        catch
        {
        }
    }
}

/// <summary>
/// --watchdog-restart 助手模式：由 GameWatchdogService 在重启前拉起，独立于旧 GUI 进程存在。
/// 负责等待旧 GUI 退出、重新启动游戏、等待窗口稳定，再以 --autostart -i &lt;实例&gt; 启动新 GUI。
/// </summary>
public static class GameWatchdogRestartHelper
{
    private static readonly string[] GameProcessNames = { "GirlsFrontLine", "GrilsFrontLine" };

    public static bool TryRun(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], "--watchdog-restart", StringComparison.Ordinal))
            return false;

        var oldPid = args.Length > 1 && int.TryParse(args[1], out var pid) ? pid : 0;
        var instanceId = args.Length > 2 && !string.IsNullOrWhiteSpace(args[2]) ? args[2] : "default";
        var gameExe = args.Length > 3 ? args[3] : string.Empty;
        var delayMs = args.Length > 4 && int.TryParse(args[4], out var delay) ? delay : 2500;

        try
        {
            RunAsync(oldPid, instanceId, gameExe, delayMs).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log($"异常: {ex}");
        }
        return true;
    }

    private static async Task RunAsync(int oldPid, string instanceId, string gameExe, int delayMs)
    {
        Log($"重启助手启动：oldPid={oldPid}, instance={instanceId}, gameExe={(string.IsNullOrWhiteSpace(gameExe) ? "(空)" : gameExe)}");

        // 等待旧 GUI 退出，释放单实例互斥锁和日志文件。
        if (oldPid > 0)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 20000)
            {
                try
                {
                    using var oldProcess = Process.GetProcessById(oldPid);
                    if (oldProcess.HasExited)
                        break;
                }
                catch
                {
                    break;
                }
                await Task.Delay(200);
            }
        }

        await Task.Delay(Math.Max(500, delayMs));

        var started = false;
        if (!string.IsNullOrWhiteSpace(gameExe) && File.Exists(gameExe))
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = gameExe,
                    WorkingDirectory = Path.GetDirectoryName(gameExe) ?? string.Empty,
                    UseShellExecute = true,
                };
                Process.Start(psi);
                started = true;
                Log($"已启动游戏：{gameExe}");
            }
            catch (Exception ex)
            {
                Log($"直接启动游戏失败：{ex.Message}");
            }
        }

        if (!started)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "steam://rungameid/3347970",
                    UseShellExecute = true,
                });
                started = true;
                Log("已通过 Steam URI 启动游戏");
            }
            catch (Exception ex)
            {
                Log($"通过 Steam URI 启动游戏失败：{ex.Message}");
            }
        }

        if (started)
        {
            var found = false;
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 180000)
            {
                foreach (var name in GameProcessNames)
                {
                    Process[] processes;
                    try
                    {
                        processes = Process.GetProcessesByName(name);
                    }
                    catch
                    {
                        continue;
                    }
                    foreach (var p in processes)
                    {
                        try
                        {
                            p.Refresh();
                            if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                            {
                                found = true;
                                break;
                            }
                        }
                        catch
                        {
                        }
                        finally
                        {
                            try { p.Dispose(); } catch { }
                        }
                    }
                    if (found)
                        break;
                }
                if (found)
                    break;
                await Task.Delay(1000);
            }

            Log(found ? "已检测到游戏窗口，等待 20 秒稳定" : "等待游戏窗口超时，仍尝试启动 MFA");
            await Task.Delay(found ? 20000 : 1000);
        }

        try
        {
            var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MFAAvalonia.exe");
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--autostart");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(instanceId);
            Process.Start(psi);
            Log($"已启动新的 MFAAvalonia --autostart -i {instanceId}");
        }
        catch (Exception ex)
        {
            Log($"启动新的 MFA 失败：{ex.Message}");
        }
    }

    private static void Log(string message)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "watchdog_restart.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch
        {
        }
    }
}
