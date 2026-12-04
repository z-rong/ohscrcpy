using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace OhScrcpyDesktop;

/// <summary>hdc 命令执行结果。</summary>
internal readonly record struct HdcResult(int ExitCode, string StdOut, string StdErr)
{
    public string Output => string.IsNullOrWhiteSpace(StdOut) ? StdErr : StdOut;
    public bool Failed => ExitCode != 0
        || StdOut.Contains("[Fail]", StringComparison.Ordinal)
        || StdErr.Contains("[Fail]", StringComparison.Ordinal);
}

/// <summary>
/// hdc 命令封装：统一超时、编码(UTF-8)、失败判定和日志。
/// 不依赖 shell 中转，全部 argv 直传，避免引号/空格转义问题。
/// </summary>
internal static class HdcRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>hdc 可执行文件路径（优先内置，其次 PATH）。</summary>
    public static string Executable { get; set; } = "hdc";

    public static HdcResult Run(IEnumerable<string> args, TimeSpan? timeout = null, bool throwOnFail = false,
                                bool quiet = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        var sb = new StringBuilder(Executable);
        foreach (var a in args) sb.Append(' ').Append(a);
        var cmdLine = sb.ToString();
        // quiet：周期性探测（设备在线监视）每 2 秒一次，正常留痕会把日志刷满
        if (!quiet) Log.Debug($"$ {cmdLine}");

        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start())
                throw new OhScrcpyException($"无法启动 hdc：{Executable}");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new OhScrcpyException(
                $"找不到或无法运行 hdc（{Executable}）。请确认 hdc 已安装并在 PATH 中，或在设置里指定其完整路径。", ex);
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        var effective = timeout ?? DefaultTimeout;

        if (!proc.WaitForExit((int)effective.TotalMilliseconds))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            // 多设备并发投屏时 hdc server 忙于转发视频流，shell 命令可能排队超时。
            // 对「尽力而为」的命令（killall/fport rm）只记日志；对必需的命令抛错。
            var msg = $"hdc 命令超时（{effective.TotalSeconds:0}s）: {cmdLine}";
            if (throwOnFail) throw new OhScrcpyException(msg);
            Log.Warn(msg);
            return new HdcResult(-1, "", msg);
        }

        string output = stdoutTask.GetAwaiter().GetResult();
        string err = stderrTask.GetAwaiter().GetResult();
        var result = new HdcResult(proc.ExitCode, output, err);

        if (Log.Verbose && !quiet)
        {
            if (!string.IsNullOrWhiteSpace(output)) Log.Debug(output.TrimEnd());
            if (!string.IsNullOrWhiteSpace(err)) Log.Debug(err.TrimEnd());
        }

        if (throwOnFail && result.Failed)
            throw new OhScrcpyException(
                string.IsNullOrWhiteSpace(result.Output) ? $"hdc 命令失败（exit {result.ExitCode}）: {cmdLine}"
                                                         : result.Output.Trim());

        return result;
    }
}

internal sealed class OhScrcpyException : Exception
{
    public OhScrcpyException(string message) : base(message) { }
    public OhScrcpyException(string message, Exception inner) : base(message, inner) { }
}
