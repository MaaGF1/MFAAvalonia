using MFAAvalonia.Extensions.MaaFW;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;

namespace MFAAvalonia.Helper;

/// <summary>
/// 管理员权限检查辅助类
/// </summary>
public static class AdminHelper
{
    #region 管理员权限检查

    /// <summary>
    /// 检查当前进程是否以管理员身份运行
    /// </summary>
    /// <returns>如果以管理员身份运行则返回 true</returns>
    [SupportedOSPlatform("windows")]
    public static bool IsRunningAsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"检查管理员权限失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 检查指定进程是否以管理员身份运行
    /// </summary>
    /// <param name="processId">进程 ID</param>
    /// <returns>如果以管理员身份运行则返回 true，无法确定时返回 null</returns>
    [SupportedOSPlatform("windows")]
    public static bool? IsProcessRunningAsAdministrator(int processId)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        nint processHandle = nint.Zero;
        try
        {
            // PROCESS_QUERY_LIMITED_INFORMATION 允许低权限进程查询高完整性进程的基本信息，
            // 而 process.Handle 会申请过大的权限导致跨权限级别时“拒绝访问”。
            processHandle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (processHandle == nint.Zero)
            {
                LoggerHelper.Warning($"检查进程 {processId} 管理员权限失败：无法打开进程句柄（错误 {Marshal.GetLastWin32Error()}）");
                return null;
            }

            if (!OpenProcessToken(processHandle, TOKEN_QUERY, out var tokenHandle))
            {
                LoggerHelper.Warning($"无法打开进程 {processId} 的令牌");
                return null;
            }

            try
            {
                var elevation = new TOKEN_ELEVATION();
                var elevationSize = Marshal.SizeOf(elevation);
                var elevationPtr = Marshal.AllocHGlobal(elevationSize);

                try
                {
                    if (GetTokenInformation(tokenHandle, TOKEN_INFORMATION_CLASS.TokenElevation,
                        elevationPtr, elevationSize, out _))
                    {
                        elevation = Marshal.PtrToStructure<TOKEN_ELEVATION>(elevationPtr);
                        return elevation.TokenIsElevated != 0;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(elevationPtr);
                }

                return null;
            }
            finally
            {
                CloseHandle(tokenHandle);
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"检查进程 {processId} 管理员权限失败: {ex.Message}");
            return null;
        }
        finally
        {
            if (processHandle != nint.Zero)
                CloseHandle(processHandle);
        }
    }

    /// <summary>
    /// 检查指定进程是否以管理员身份运行
    /// </summary>
    /// <param name="process">进程对象</param>
    /// <returns>如果以管理员身份运行则返回 true，无法确定时返回 null</returns>
    [SupportedOSPlatform("windows")]
    public static bool? IsProcessRunningAsAdministrator(Process process)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            return IsProcessRunningAsAdministrator(process.Id);
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"检查进程 {process.Id} 管理员权限失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 检查指定窗口句柄对应的进程是否以管理员身份运行
    /// </summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <returns>如果以管理员身份运行则返回 true，无法确定时返回 null</returns>
    [SupportedOSPlatform("windows")]
    public static bool? IsWindowProcessRunningAsAdministrator(nint hwnd)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        if (hwnd == nint.Zero || !IsWindow(hwnd))
            return null;

        if (GetWindowThreadProcessId(hwnd, out var pid) == 0 || pid == 0)
            return null;

        return IsProcessRunningAsAdministrator((int)pid);
    }

    /// <summary>
    /// 管理员重启助手模式：等待旧实例完全退出后再以管理员身份启动主程序，
    /// 避免旧进程仍持有单实例互斥锁时新实例弹出“同一路径下只能启动一个实例！”。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool TryRunRestartHelper(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        if (args.Length < 2 || !string.Equals(args[0], RestartAsAdminHelperArg, StringComparison.Ordinal))
            return false;

        int.TryParse(args[1], out var parentPid);
        if (parentPid > 0)
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                if (!parent.HasExited)
                    parent.WaitForExit(15000);
            }
            catch
            {
            }
        }

        // 给旧进程释放互斥锁、关闭命令管道留一点余量
        Thread.Sleep(400);

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = AppContext.BaseDirectory
                };
                Process.Start(startInfo);
            }
        }
        catch
        {
            // 用户取消 UAC 或启动失败时保持静默：旧实例此时已退出
        }

        return true;
    }

    private const string RestartAsAdminHelperArg = "--restart-as-admin-helper";

    /// <summary>
    /// 以管理员身份重启当前应用程序
    /// </summary>
    /// <returns>如果成功启动重启助手则返回 true</returns>
    [SupportedOSPlatform("windows")]
    public static bool RestartAsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                LoggerHelper.Error("无法获取当前进程路径");
                return false;
            }

            // 启动一个同路径的普通权限助手进程，由它等待当前实例退出后再
            // 通过 runas 拉起管理员实例，避免两个实例短时间内同时存在。
            var helperInfo = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            helperInfo.ArgumentList.Add(RestartAsAdminHelperArg);
            helperInfo.ArgumentList.Add(Environment.ProcessId.ToString());

            var helper = Process.Start(helperInfo);
            return helper != null;
        }
        catch (Exception ex)
        {
            LoggerHelper.Error($"以管理员身份重启失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 以管理员身份启动指定程序
    /// </summary>
    /// <param name="filePath">程序路径</param>
    /// <param name="arguments">启动参数</param>
    /// <param name="workingDirectory">工作目录</param>
    /// <returns>启动的进程，失败时返回 null</returns>
    [SupportedOSPlatform("windows")]
    public static Process? StartAsAdministrator(string filePath, string? arguments = null, string? workingDirectory = null)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true,
                Verb = "runas", // 请求管理员权限
                WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(filePath) ?? AppContext.BaseDirectory
            };

            if (!string.IsNullOrEmpty(arguments))
            {
                startInfo.Arguments = arguments;
            }

            return Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            LoggerHelper.Error($"以管理员身份启动程序失败: {ex.Message}");
            return null;
        }
    }

    #endregion

    #region Windows API声明

    private const uint TOKEN_QUERY = 0x0008;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint ProcessHandle, uint DesiredAccess, out nint TokenHandle);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(nint TokenHandle, TOKEN_INFORMATION_CLASS TokenInformationClass,
        nint TokenInformation, int TokenInformationLength, out int ReturnLength);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [SupportedOSPlatform("windows")]
    private enum TOKEN_INFORMATION_CLASS
    {
        TokenUser = 1,
        TokenGroups,
        TokenPrivileges,
        TokenOwner,
        TokenPrimaryGroup,
        TokenDefaultDacl,
        TokenSource,
        TokenType,
        TokenImpersonationLevel,
        TokenStatistics,
        TokenRestrictedSids,
        TokenSessionId,
        TokenGroupsAndPrivileges,
        TokenSessionReference,
        TokenSandBoxInert,
        TokenAuditPolicy,
        TokenOrigin,
        TokenElevationType,
        TokenLinkedToken,
        TokenElevation,
        TokenHasRestrictions,
        TokenAccessInformation,
        TokenVirtualizationAllowed,
        TokenVirtualizationEnabled,
        TokenIntegrityLevel,
        TokenUIAccess,
        TokenMandatoryPolicy,
        TokenLogonSid,
        MaxTokenInfoClass
    }

    [SupportedOSPlatform("windows")]
    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_ELEVATION
    {
        public int TokenIsElevated;
    }

    #endregion
}