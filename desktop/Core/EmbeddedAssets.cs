using System;
using System.IO;
using System.Reflection;
namespace OhScrcpyDesktop;

/// <summary>
/// 内嵌资源访问：设备端 riscv64 二进制 + ffmpeg 都打包进 exe，运行时解到临时目录。
/// 这样单文件 exe 拷走即用，目标机器无需预装任何东西。
/// </summary>
internal static class EmbeddedAssets
{
    private const string DeviceBinaryResource = "OhScrcpyDesktop.Assets.ohscrcpy";

    /// <summary>
    /// 内嵌 ffmpeg 的资源名。故意用普通（非压缩）资源：ffmpeg 本身已是
    /// 高度优化的二进制，单文件打包时的 Deflate 只能压到约 38%，而解压
    /// 41 MB 到磁盘每次启动都要多花一两秒 —— 得不偿失。
    /// </summary>
    private const string FfmpegResource = "OhScrcpyDesktop.Assets.ffmpeg.exe";

    private static string? _cachedPath;
    private static string? _cachedFfmpeg;

    /// <summary>是否内嵌了 ffmpeg（构建时带了才会有）。</summary>
    public static bool HasEmbeddedFfmpeg
    {
        get
        {
            try
            {
                return Assembly.GetExecutingAssembly().GetManifestResourceInfo(FfmpegResource) is not null;
            }
            catch (Exception) { return false; }
        }
    }

    /// <summary>把内置的设备端二进制解到临时目录，返回其路径（同一进程内只解一次）。</summary>
    public static string ExtractDeviceBinary()
    {
        if (_cachedPath is not null && File.Exists(_cachedPath)) return _cachedPath;

        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(DeviceBinaryResource)
            ?? throw new OhScrcpyException(
                "程序内缺少设备端二进制（内置资源 OhScrcpyDesktop.Assets.ohscrcpy 不存在）。\n" +
                "  请把编译好的 riscv64 版 ohscrcpy 放到 exe 同目录，或用完整包重新构建。");

        string dir = Path.Combine(Path.GetTempPath(), "ohscrcpy-desktop", Environment.ProcessId.ToString());
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "ohscrcpy");

        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            stream.CopyTo(fs);

        // 确保可执行（对 hdc file send 无实质影响，但便于本地校验）
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception) { /* 尽力而为 */ }

        _cachedPath = path;
        Log.Debug($"[assets] 已解出设备端二进制 → {path}（{new FileInfo(path).Length} 字节）");
        return path;
    }

    /// <summary>
    /// 把内置的 ffmpeg 解到临时目录，返回路径；没内嵌时返回 null。
    ///
    /// 解压目标带版本号目录，避重复解压：exe 内嵌的 ffmpeg 大小与时间不变时
    /// 直接复用上次解出的文件，冷启动也能省一两秒。
    /// </summary>
    public static string? ExtractFfmpeg()
    {
        if (_cachedFfmpeg is not null && File.Exists(_cachedFfmpeg)) return _cachedFfmpeg;

        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(FfmpegResource);
        if (stream is null) return null;

        long size = stream.Length;
        string dir = Path.Combine(Path.GetTempPath(), "ohscrcpy-desktop", "ffmpeg-" + size);
        string path = Path.Combine(dir, "ffmpeg.exe");

        // 已经解过且大小对得上，直接复用
        if (File.Exists(path) && new FileInfo(path).Length == size)
        {
            _cachedFfmpeg = path;
            Log.Debug($"[assets] 复用已解出的 ffmpeg → {path}");
            return path;
        }

        Directory.CreateDirectory(dir);
        // 先写临时名再改名，避免解压中途退出留下半截文件
        string tmp = path + ".tmp" + Environment.ProcessId;
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            stream.CopyTo(fs);
        File.Move(tmp, path, overwrite: true);

        _cachedFfmpeg = path;
        Log.Debug($"[assets] 已解出内嵌 ffmpeg → {path}（{new FileInfo(path).Length} 字节）");
        return path;
    }

    /// <summary>启动时清理上次残留的解包目录（进程异常退出可能留下）。</summary>
    public static void CleanupStale()
    {
        try
        {
            string root = Path.Combine(Path.GetTempPath(), "ohscrcpy-desktop");
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(dir);
                // ffmpeg-<size> 这类缓存目录不按 pid 命名，保留（复用能加快启动）
                if (name.StartsWith("ffmpeg-", StringComparison.Ordinal)) continue;
                if (!int.TryParse(name, out int pid)) continue;
                if (pid == Environment.ProcessId) continue;
                // 进程还活着就跳过，避免误删正在使用的文件
                try
                {
                    using var proc = System.Diagnostics.Process.GetProcessById(pid);
                    if (!proc.HasExited) continue;
                }
                catch (ArgumentException) { /* 进程不存在，可以删 */ }
                catch (InvalidOperationException) { }

                try { Directory.Delete(dir, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>清理本次进程留下的临时解包目录（退出时调用）。</summary>
    public static void CleanupCurrent()
    {
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "ohscrcpy-desktop",
                                      Environment.ProcessId.ToString());
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
