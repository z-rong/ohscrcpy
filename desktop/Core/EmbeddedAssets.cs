using System;
using System.IO;
using System.Reflection;
namespace OhScrcpyDesktop;

/// <summary>
/// 内嵌资源访问：设备端 riscv64 二进制打包进 exe，运行时解到临时目录再推给设备。
/// 这样单文件 exe 拷走即用，无需旁边放设备端二进制。
/// </summary>
internal static class EmbeddedAssets
{
    private const string DeviceBinaryResource = "OhScrcpyDesktop.Assets.ohscrcpy";
    private static string? _cachedPath;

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
}
