using System;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MFAAvalonia.Helper;

/// <summary>
/// Luna 命名管道客户端（\\.\pipe\MaaLunaPipe）：
/// 所有读写都带超时，避免 Luna 守护进程卡死时阻塞调用线程。
/// </summary>
internal static class LunaPipeClient
{
    private const string PipeName = "MaaLunaPipe";

    public static NamedPipeClientStream? Connect(int timeoutMs)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        NamedPipeClientStream? pipe = null;
        try
        {
            pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(timeoutMs);
            pipe.ReadMode = PipeTransmissionMode.Message;
            return pipe;
        }
        catch
        {
            try
            {
                pipe?.Dispose();
            }
            catch
            {
            }
            return null;
        }
    }

    public static bool TryExchange(NamedPipeClientStream pipe, string command, int timeoutMs, out string response)
    {
        response = string.Empty;
        try
        {
            var data = Encoding.ASCII.GetBytes(command);
            if (!WaitTask(pipe.WriteAsync(data, 0, data.Length), timeoutMs))
                return false;

            var buffer = new byte[64];
            var readTask = pipe.ReadAsync(buffer, 0, buffer.Length);
            if (!WaitTask(readTask, timeoutMs))
                return false;

            var read = readTask.Result;
            if (read <= 0)
                return false;

            response = Encoding.ASCII.GetString(buffer, 0, read).Trim();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryPing(int timeoutMs, out string response)
    {
        response = string.Empty;
        using var pipe = Connect(timeoutMs);
        if (pipe == null)
            return false;
        return TryExchange(pipe, "PING", timeoutMs, out response);
    }

    public static bool TrySendOneShot(string command, int timeoutMs, out string response)
    {
        response = string.Empty;
        using var pipe = Connect(timeoutMs);
        if (pipe == null)
            return false;
        return TryExchange(pipe, command, timeoutMs, out response);
    }

    private static bool WaitTask(Task task, int timeoutMs)
    {
        if (task.Wait(timeoutMs))
            return true;
        Observe(task);
        return false;
    }

    private static bool WaitTask<T>(Task<T> task, int timeoutMs)
    {
        if (task.Wait(timeoutMs))
            return true;
        Observe(task);
        return false;
    }

    private static void Observe(Task task)
    {
        _ = task.ContinueWith(
            t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }
}
