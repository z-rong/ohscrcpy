using System;
using System.IO;
using System.Reflection;
namespace OhScrcpyDesktop;

/// <summary>
/// 外部资源定位：设备端 riscv64 二进制 + ffmpeg。
///
/// <para><b>这些文件只从 exe 同目录读取，不再往 %TEMP% 解包。</b></para>
///
/// 原实现是把它们内嵌进程序集、运行时解到临时目录。这在某些机器上不可行：
/// 解包用的 <see cref="Directory.CreateDirectory(string)"/> 会稳定抛
/// UnauthorizedAccessException（连 %LOCALAPPDATA% 也不行），而同一个用户身份
/// 的其它进程、同一路径建目录却是成功的 —— 失败不来自 ACL，排查成本极高，
/// 而且一旦发生就是「连不上」这种致命症状。
///
/// 现在改成分发时就把两个文件放在 exe 旁边（构建脚本自动复制），运行期只做
/// 存在性检查。好处：
///   · 启动路径里没有任何写文件操作，不会再被目录权限挡住；
///   · 换设备端二进制 / 换 ffmpeg 不用重新编译，直接替换文件即可；
///   · 用户能一眼看到程序依赖了什么。
///
/// 代价是分发不能只拷一个 exe（约 3.9 MB 的两个附加文件），这是明确取舍。
/// </summary>
internal static class EmbeddedAssets
{
    private const string DeviceBinaryResource = "OhScrcpyDesktop.Assets.ohscrcpy";
    private const string FfmpegResource = "OhScrcpyDesktop.Assets.ffmpeg.exe";

    /// <summary>设备端二进制在 exe 同目录下的文件名（无扩展名，推送到设备后同名）。</summary>
    private const string DeviceBinaryName = "ohscrcpy";

    /// <summary>
    /// 程序集里是否还内嵌着设备端二进制。
    ///
    /// 保留这个探测是为了在「老版本构建、文件没复制出来」时给出可操作的提示，
    /// 而不是让人对着一个空目录猜。
    /// </summary>
    public static bool HasEmbeddedDeviceBinary
    {
        get
        {
            try { return Assembly.GetExecutingAssembly().GetManifestResourceInfo(DeviceBinaryResource) is not null; }
            catch (Exception) { return false; }
        }
    }

    /// <summary>程序集里是否内嵌着 ffmpeg（同上，仅用于诊断提示）。</summary>
    public static bool HasEmbeddedFfmpeg
    {
        get
        {
            try { return Assembly.GetExecutingAssembly().GetManifestResourceInfo(FfmpegResource) is not null; }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// 找到设备端的 ohscrcpy 二进制，返回本地路径。
    ///
    /// 只找 exe 同目录，找不到就报一个能照着做的错 —— 绝不再回退到解包。
    /// </summary>
    public static string LocateDeviceBinary()
    {
        string exeDir = AppPaths.ExeDir;

        // 依次尝试几个历史用过的名字，避免换了文件名就找不到
        foreach (var name in new[] { DeviceBinaryName, DeviceBinaryName + "-com260" })
        {
            string candidate = Path.Combine(exeDir, name);
            if (File.Exists(candidate)) return candidate;
        }

        string hint = HasEmbeddedDeviceBinary
            ? "本程序是旧的内嵌版本，但不再支持运行时解包。\n" +
              "  请把 ohscrcpy 二进制放到程序同目录：" + exeDir
            : "请把 ohscrcpy 二进制放到程序同目录：" + exeDir;

        throw new OhScrcpyException(
            "找不到设备端二进制 ohscrcpy。\n  " + hint +
            "\n  （构建脚本会把 client\\ohscrcpy 自动复制到 dist\\app\\）");
    }

    /// <summary>
    /// 启动时的资源自检：缺什么就记一条明确的日志。
    ///
    /// 放在启动阶段而不是首次连接时，是为了让问题在日志开头就出现 ——
    /// 以前这类缺失混在连接错误里，很难看出是这个原因。
    /// </summary>
    public static void VerifyLayout()
    {
        string exeDir = AppPaths.ExeDir;
        Log.Info($"[assets] 资源目录: {exeDir}");

        try
        {
            var bin = LocateDeviceBinary();
            long size = new FileInfo(bin).Length;
            Log.Info($"[assets] 设备端二进制: {Path.GetFileName(bin)}（{size:N0} 字节）");
            if (size < 1024)
                Log.Warn("[assets] 设备端二进制过小，可能不是有效的 riscv64 可执行文件");
        }
        catch (OhScrcpyException ex)
        {
            Log.Error("[assets] " + ex.Message);
        }

        string ff = Path.Combine(exeDir, "ffmpeg.exe");
        if (File.Exists(ff))
            Log.Info($"[assets] ffmpeg: {Path.GetFileName(ff)}（{new FileInfo(ff).Length:N0} 字节）");
        else
            Log.Warn($"[assets] 同目录没有 ffmpeg.exe，将尝试 PATH / 环境变量（{exeDir}）");
    }
}
