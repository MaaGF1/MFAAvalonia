using System;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using MaaFramework.Binding;
using MFAAvalonia.Configuration;
using MFAAvalonia.Helper.Converters;

namespace MFAAvalonia.Helper;

/// <summary>
/// 任务运行期间的“后台独占游戏窗口”服务：
/// 1. 不移动/不占用真实鼠标，不抢焦点，不切换前台窗口，用户可正常使用电脑；
/// 2. 通过命名管道向 Luna 发送 LOCK/UNLOCK 心跳，让 hook.js 在任务期间保持坐标伪造并忽略物理鼠标输入，
///    鼠标移动或点击其他窗口都不会让后台点击落空；
/// 3. 安装低级鼠标钩子，仅拦截落在游戏窗口上的真实鼠标按键/滚轮（其他窗口完全不受影响），
///    避免任务期间误点游戏界面干扰脚本；
/// 4. 任务结束、手动停止或进程退出后立即解除锁定；即使进程被强制结束，Luna 锁也会在 TTL 内自动过期。
/// </summary>
public static class GameWindowGuardService
{
    private const string LunaPipeName = @"\\.\pipe\MaaLunaPipe";
    private const int LockHeartbeatIntervalMs = 250;
    private const int LockTtlMs = 2000; // 与 hook.js 中的 LOCK_TTL_MS 保持一致

    private static readonly object SyncRoot = new();
    private static readonly ManualResetEvent StopEvent = new(false);
    private static volatile bool _active;
    private static nint _gameHwnd;
    private static nint _gameRootHwnd;
    private static Thread? _pipeThread;
    private static Thread? _hookThread;
    private static uint _hookThreadId;
    private static ManualResetEventSlim? _hookReady;
    private static nint _mouseHook;
    private static string _lastStatusText = string.Empty;

    public static bool IsActive => _active;
    public static string LastStatusText => _lastStatusText;

    /// <summary>
    /// 是否启用“任务运行时后台独占游戏窗口”：
    /// 需要开启 Luna 后台点击扩展 + 本选项，并且当前配置的鼠标输入不是 Seize（Seize 属于前台真实鼠标模式）。
    /// </summary>
    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            var config = ConfigurationManager.Current;
            if (!config.GetValue(ConfigurationKeys.EnableLunaBackground, false))
                return false;
            if (!config.GetValue(ConfigurationKeys.LunaWindowGuard, true))
                return false;

            var mouse = ConfigurationManager.CurrentInstance.GetValue(
                ConfigurationKeys.Win32ControlMouseType,
                Win32InputMethod.SendMessage, Win32InputMethod.None,
                new UniversalEnumConverter<Win32InputMethod>());
            return mouse != Win32InputMethod.Seize;
        }
        catch
        {
            return false;
        }
    }

    public static bool Start(nint gameHwnd, string reason = "")
    {
        if (!OperatingSystem.IsWindows() || gameHwnd == 0 || !IsWindow(gameHwnd))
            return false;

        lock (SyncRoot)
        {
            if (_active)
                return true;

            _gameHwnd = gameHwnd;
            var root = GetAncestor(gameHwnd, GaRoot);
            _gameRootHwnd = root != 0 ? root : gameHwnd;
            _active = true;
            StopEvent.Reset();

            _pipeThread = new Thread(PipeLoop)
            {
                IsBackground = true,
                Name = "GameWindowGuardPipe",
            };
            _pipeThread.Start();

            _hookReady = new ManualResetEventSlim(false);
            _hookThread = new Thread(HookThreadProc)
            {
                IsBackground = true,
                Name = "GameWindowGuardMouseHook",
            };
            _hookThread.Start();
            _hookReady.Wait(1000);
        }

        _lastStatusText = "运行中（后台独占游戏窗口，鼠标键盘仍可正常使用）";
        LoggerHelper.Info($"[后台独占] 已锁定游戏窗口 0x{gameHwnd:X}（{reason}）：任务期间使用后台点击，不占用系统鼠标/不抢前台；仅屏蔽直接落在游戏窗口上的真实鼠标操作");
        return true;
    }

    public static void Stop(string reason = "")
    {
        if (!OperatingSystem.IsWindows())
            return;

        Thread? pipeThread;
        Thread? hookThread;
        uint hookThreadId;
        lock (SyncRoot)
        {
            if (!_active)
                return;
            _active = false;
            pipeThread = _pipeThread;
            _pipeThread = null;
            hookThread = _hookThread;
            _hookThread = null;
            hookThreadId = _hookThreadId;
            _gameHwnd = 0;
            _gameRootHwnd = 0;
        }

        StopEvent.Set();
        try
        {
            pipeThread?.Join(900);
        }
        catch
        {
        }

        try
        {
            if (hookThreadId != 0)
                PostThreadMessage(hookThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
        }
        try
        {
            hookThread?.Join(900);
        }
        catch
        {
        }

        _lastStatusText = "空闲（游戏窗口已恢复，未占用鼠标）";
        LoggerHelper.Info($"[后台独占] 已释放游戏窗口锁定（{reason}）：Luna 坐标伪造已解除，游戏窗口恢复正常操作");
    }

    private static void PipeLoop()
    {
        NamedPipeClientStream? pipe = null;
        try
        {
            while (_active)
            {
                if (pipe == null)
                {
                    pipe = LunaPipeClient.Connect(400);
                    if (pipe == null)
                    {
                        if (StopEvent.WaitOne(300))
                            break;
                        continue;
                    }
                }

                if (!LunaPipeClient.TryExchange(pipe, "LOCK", 400, out _))
                {
                    try
                    {
                        pipe.Dispose();
                    }
                    catch
                    {
                    }
                    pipe = null;
                    if (StopEvent.WaitOne(200))
                        break;
                    continue;
                }

                if (StopEvent.WaitOne(LockHeartbeatIntervalMs))
                    break;
            }
        }
        finally
        {
            if (pipe != null)
            {
                LunaPipeClient.TryExchange(pipe, "UNLOCK", 300, out _);
                try
                {
                    pipe.Dispose();
                }
                catch
                {
                }
            }
        }
    }

    private static void HookThreadProc()
    {
        _hookThreadId = GetCurrentThreadId();
        PeekMessage(out _, IntPtr.Zero, 0, 0, PmNoRemove);

        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseHookProcPtr, GetModuleHandle(null), 0);
        if (_mouseHook == IntPtr.Zero)
        {
            LoggerHelper.Warning($"[后台独占] 安装低级鼠标钩子失败：win32error={Marshal.GetLastWin32Error()}，仍继续使用 Luna 后台锁定");
            _hookReady?.Set();
            _hookThreadId = 0;
            return;
        }

        _hookReady?.Set();
        try
        {
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (_mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
            _hookThreadId = 0;
        }
    }

    private static nint MouseHookProc(int nCode, nint wParam, nint lParam)
    {
        try
        {
            if (nCode >= 0 && _active)
            {
                var msg = wParam.ToInt32();
                if (IsBlockedMouseMessage(msg))
                {
                    var info = Marshal.PtrToStructure<MsllHookStruct>(lParam);
                    var injected = (info.flags & (LlMhfInjected | LlMhfLowerIlInjected)) != 0;
                    if (!injected && IsPointOnGameWindow(info.pt))
                        return 1; // 吞掉落在游戏窗口上的真实鼠标按键/滚轮
                }
            }
        }
        catch
        {
        }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static bool IsBlockedMouseMessage(int msg)
    {
        return msg is WmLeftButtonDown or WmLeftButtonUp
            or WmRightButtonDown or WmRightButtonUp
            or WmMiddleButtonDown or WmMiddleButtonUp
            or WmMouseWheel or WmXButtonDown or WmXButtonUp or WmMouseHWheel
            or WmNcLeftButtonDown or WmNcLeftButtonUp
            or WmNcRightButtonDown or WmNcRightButtonUp
            or WmNcMiddleButtonDown or WmNcMiddleButtonUp
            or WmNcXButtonDown or WmNcXButtonUp;
    }

    private static bool IsPointOnGameWindow(Point pt)
    {
        var gameRoot = _gameRootHwnd;
        if (gameRoot == 0 || !IsWindow(gameRoot))
            return false;

        var hit = WindowFromPoint(pt);
        if (hit == 0)
            return false;
        var hitRoot = GetAncestor(hit, GaRoot);
        if (hitRoot == 0)
            hitRoot = hit;
        return hitRoot == gameRoot;
    }

    private static readonly LowLevelMouseProc _mouseHookProcDelegate = MouseHookProc;
    private static readonly nint _mouseHookProcPtr = Marshal.GetFunctionPointerForDelegate(_mouseHookProcDelegate);
    private const uint WmQuit = 0x0012;
    private const uint PmNoRemove = 0x0000;
    private const int WhMouseLl = 14;
    private const uint GaRoot = 2;
    private const int LlMhfInjected = 0x00000001;
    private const int LlMhfLowerIlInjected = 0x00000002;

    private const int WmNcLeftButtonDown = 0x00A1;
    private const int WmNcLeftButtonUp = 0x00A2;
    private const int WmNcRightButtonDown = 0x00A4;
    private const int WmNcRightButtonUp = 0x00A5;
    private const int WmNcMiddleButtonDown = 0x00A7;
    private const int WmNcMiddleButtonUp = 0x00A8;
    private const int WmNcXButtonDown = 0x00AB;
    private const int WmNcXButtonUp = 0x00AC;
    private const int WmLeftButtonDown = 0x0201;
    private const int WmLeftButtonUp = 0x0202;
    private const int WmRightButtonDown = 0x0204;
    private const int WmRightButtonUp = 0x0205;
    private const int WmMiddleButtonDown = 0x0207;
    private const int WmMiddleButtonUp = 0x0208;
    private const int WmMouseWheel = 0x020A;
    private const int WmXButtonDown = 0x020B;
    private const int WmXButtonUp = 0x020C;
    private const int WmMouseHWheel = 0x020E;

    private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct
    {
        public Point pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public Point pt;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, nint lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);
}
