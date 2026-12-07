using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace OhScrcpyDesktop;

/// <summary>设备信息。</summary>
internal sealed record DeviceInfo(string Serial, bool IsDefault = false)
{
    public override string ToString() => Serial;
}

/// <summary>
/// 单台设备的 hdc 自动化：推二进制、建端口转发、起服务端、必要时补齐虚拟屏 UI、清理。
///
/// 这里踩过三个 hdc 的坑（与 Python 版一致，必须按下面的方式处理）：
///
/// 1) hdc 的本地 TCP 端口是【全局】的，不按设备隔离。第二台设备再用 tcp:8554
///    会直接失败（[Fail]TCP Port listen failed at 8554）；旧实现把错误吞掉后
///    「直接复用」已有规则，于是两台设备同时看，画面永远来自第一台。
///    现在按设备 ID 分配互不冲突的端口槽（视频/控制成对）。
/// 2) `hdc fport rm` 的任务串必须拆成【两个参数】localnode + remotenode。
///    传成一个带空格的字符串只会得到 ruler is not exist，规则实际没删掉 ——
///    这就是切换设备时「端口转发移除没生效」、新设备连上还是老画面的根因。
/// 3) hdc server 有时会把「已经不在 fport ls 里」的端口继续占据着，这时再对
///    同一端口 fport 必然失败。所以选端口前一定先做本地 bind 探测，被占用就跳过，
///    绝不「假设已有规则可用」。
/// </summary>
internal sealed class DeviceSession : IDisposable
{
    private readonly List<(int Port, string SockName)> _forwards = new();
    private bool _serverStarted;
    private bool _filePushed;

    public string Target { get; private set; }
    public int VideoPort { get; private set; } = Proto.BaseVideoPort;
    public int CtrlPort { get; private set; } = Proto.BaseCtrlPort;
    public bool RestartUi { get; init; } = true;
    public string ServerArgs { get; init; } = "";
    /// <summary>设备端二进制本地路径；为空则用内置资源。</summary>
    public string? ServerBinaryPath { get; init; }

    public DeviceSession(string? target)
    {
        Target = target ?? "";
    }

    // ── hdc 基础 ─────────────────────────────────────────────────────────────
    private List<string> HdcArgs(params string[] args)
    {
        var list = new List<string>();
        if (!string.IsNullOrEmpty(Target))
        {
            list.Add("-t");
            list.Add(Target);
        }
        list.AddRange(args);
        return list;
    }

    private HdcResult Shell(string command, bool throwOnFail = false, TimeSpan? timeout = null)
        => HdcRunner.Run(HdcArgs("shell", command), timeout, throwOnFail);

    // ── 设备枚举 ─────────────────────────────────────────────────────────────
    public static List<DeviceInfo> ListDevices()
    {
        var result = HdcRunner.Run(new[] { "list", "targets" });
        var list = new List<DeviceInfo>();
        if (result.Failed && string.IsNullOrWhiteSpace(result.Output))
            return list;

        foreach (var raw in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line.Equals("[Empty]", StringComparison.OrdinalIgnoreCase)) continue;
            // `hdc list targets` 多设备时可能一并输出设备状态（如 "xxxx\t\tDevice"）
            var serial = line.Split('\t', ' ')[0].Trim();
            if (serial.Length == 0) continue;
            list.Add(new DeviceInfo(serial));
        }
        return list;
    }

    public static bool IsHdcAvailable()
    {
        try
        {
            var r = HdcRunner.Run(new[] { "-v" }, TimeSpan.FromSeconds(5));
            return !(r.ExitCode < 0);
        }
        catch (OhScrcpyException) { return false; }
    }

    // ── 端口转发 ─────────────────────────────────────────────────────────────
    /// <summary>解析 `hdc fport ls`，返回 {本地端口: (设备ID, remote node)}。</summary>
    private static Dictionary<int, (string Serial, string Remote)> ForwardRules()
    {
        var rules = new Dictionary<int, (string, string)>();
        var result = HdcRunner.Run(new[] { "fport", "ls" });
        if (result.Output.Length == 0) return rules;

        foreach (var line in result.Output.Split('\n'))
        {
            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            string serial = parts[0], local = parts[1], remote = parts[2];
            if (!local.StartsWith("tcp:", StringComparison.Ordinal)) continue;
            if (!int.TryParse(local.AsSpan(4), out int port)) continue;
            rules[port] = (serial, remote);
        }
        return rules;
    }

    /// <summary>本地端口是否空闲（hdc 的 forward 监听在 127.0.0.1）。</summary>
    private static bool PortFree(int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            s.Bind(new IPEndPoint(IPAddress.Loopback, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            s.Dispose();
        }
    }

    private bool AddForward(int port, string sockName)
    {
        var result = HdcRunner.Run(
            HdcArgs("fport", $"tcp:{port}", $"localabstract:{sockName}"),
            TimeSpan.FromSeconds(10));
        var text = result.Output;
        return text.Contains("OK", StringComparison.OrdinalIgnoreCase)
            || text.Contains("success", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 删除一条转发并确认真的删掉了。
    /// 正确写法是「localnode remotenode」两个独立参数：
    ///     hdc fport rm tcp:8554 localabstract:ohscrcpy_video
    /// 写成单个带空格的参数会返回 ruler is not exist，规则仍留在 hdc server 里，
    /// 导致切设备后依然连到上一台。
    /// </summary>
    private bool RemoveForward(int port, string sockName)
    {
        var result = HdcRunner.Run(
            HdcArgs("fport", "rm", $"tcp:{port}", $"localabstract:{sockName}"),
            TimeSpan.FromSeconds(10));

        if (!result.Output.Contains("success", StringComparison.OrdinalIgnoreCase))
        {
            // 兜底：某些 hdc 版本只按 localnode 删除
            var alt = HdcRunner.Run(HdcArgs("fport", "rm", $"tcp:{port}"), TimeSpan.FromSeconds(10));
            if (alt.Output.Length > 0) result = alt;
        }

        bool gone = !ForwardRules().ContainsKey(port);
        Log.Info($"[hdc] 移除端口转发 tcp:{port}→localabstract:{sockName}: " +
                 (gone ? "成功" : "失败") + (string.IsNullOrWhiteSpace(result.Output) ? "" : $" {result.Output.Trim()}"));
        return gone;
    }

    /// <summary>以设备 ID 的 CRC32 作为起点，尽量让不同设备落在不同槽位。</summary>
    private IEnumerable<int> CandidateSlots()
    {
        uint digest = Crc32(Encoding.UTF8.GetBytes(Target ?? ""));
        int start = (int)(digest % Proto.MaxDeviceSlots);
        for (int i = 0; i < Proto.MaxDeviceSlots; i++)
            yield return (start + i) % Proto.MaxDeviceSlots;
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }

    private void SetupForwards()
    {
        var rules = ForwardRules();
        var conflicts = new List<string>();

        foreach (int slot in CandidateSlots())
        {
            int vport = Proto.BaseVideoPort + slot * 2;
            int cport = vport + 1;
            var wanted = new[] { (Port: vport, Name: Proto.VideoSockName), (Port: cport, Name: Proto.CtrlSockName) };

            bool usable = true;
            foreach (var (port, name) in wanted)
            {
                if (rules.TryGetValue(port, out var owner))
                {
                    // 已被别的设备 / 别的 socket 占用 → 跳过本槽
                    if (!(owner.Serial == Target && owner.Remote.EndsWith(":" + name, StringComparison.Ordinal)))
                    {
                        usable = false;
                        conflicts.Add($"tcp:{port} 已被设备 {owner.Serial} 的 {owner.Remote} 占用");
                        break;
                    }
                }
                else if (!PortFree(port))
                {
                    usable = false;
                    conflicts.Add($"tcp:{port} 被其它程序占用");
                    break;
                }
            }
            if (!usable) continue;

            var created = new List<(int Port, string Name)>();
            bool ok = true;
            foreach (var (port, name) in wanted)
            {
                if (rules.ContainsKey(port) && !Reusable(port, name))
                {
                    // 规则还在，但本地已经不听（hdc server 留下的僵尸规则）：
                    // 直接删掉重建，否则视频通道会「连上就断」或干脆连不上。
                    Log.Info($"[hdc] tcp:{port} 规则存在但本地未监听（僵尸规则），重建");
                    RemoveForward(port, name);
                }

                if (rules.ContainsKey(port) && Reusable(port, name))
                {
                    // 本设备上次遗留的、remote 相同且仍可用的规则，直接复用
                    created.Add((port, name));
                    continue;
                }
                if (!AddForward(port, name))
                {
                    ok = false;
                    break;
                }
                created.Add((port, name));
            }

            if (ok)
            {
                VideoPort = vport;
                CtrlPort = cport;
                _forwards.Clear();
                _forwards.AddRange(created);
                return;
            }

            // 回滚本槽位里刚新建的规则，换下一个槽
            foreach (var (port, name) in created)
                if (!rules.ContainsKey(port))
                    RemoveForward(port, name);
        }

        throw new OhScrcpyException(
            "找不到可用的本地端口建立端口转发（视频/控制各一个）。\n  " +
            string.Join("\n  ", conflicts.TakeLast(6).DefaultIfEmpty("无可用槽位")) +
            "\n  可用 `hdc fport ls` 查看现有规则，" +
            "或 `hdc fport rm tcp:<端口> localabstract:<名字>` 手工清理。");
    }

    /// <summary>
    /// 已存在的转发规则是否真的可用。
    ///
    /// hdc server 有个已知毛病：端口规则已经从设备侧断开（比如上次投屏异常退出），
    /// 但 `fport ls` 里仍然列着，本地 127.0.0.1:port 却不监听。此时如果不加判断
    /// 直接「复用」，视频连接会立刻被拒（ConnectionRefused）或连上就读到 EOF。
    /// 这里用「本地端口是否在 LISTEN」作为判据。
    /// </summary>
    private static bool Reusable(int port, string sockName)
    {
        var rules = ForwardRules();
        if (!rules.TryGetValue(port, out var owner)) return false;
        if (!owner.Remote.EndsWith(":" + sockName, StringComparison.Ordinal)) return false;
        return IsListening(port);
    }

    /// <summary>本地端口是否处于 LISTEN（hdc forward 的监听）。</summary>
    private static bool IsListening(int port)
    {
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            var task = tcp.ConnectAsync(IPAddress.Loopback, port);
            if (!task.Wait(300)) return false;
            tcp.Close();
            return true;
        }
        catch (Exception ex) when (ex is AggregateException or SocketException)
        {
            return false;
        }
    }

    // ── 建立会话 ─────────────────────────────────────────────────────────────
    public void Setup()
    {
        var devices = ListDevices();
        if (devices.Count == 0)
            throw new OhScrcpyException("没有在线设备，请先用 hdc 检查连接（hdc list targets）。");

        // 无论是否显式指定 target，都解析出具体设备 ID：
        // 端口槽位分配和转发规则归属都要靠它区分设备，否则多设备会串台。
        if (!string.IsNullOrEmpty(Target))
        {
            if (!devices.Any(d => d.Serial == Target))
                throw new OhScrcpyException(
                    $"设备 {Target} 不在线\n  当前设备列表:\n    " +
                    string.Join("\n    ", devices.Select(d => d.Serial)));
            Log.Info($"[hdc] 设备 {Target} 已连接");
        }
        else
        {
            if (devices.Count > 1)
                throw new OhScrcpyException(
                    $"检测到 {devices.Count} 个设备，请选择要投屏的设备：\n    " +
                    string.Join("\n    ", devices.Select(d => d.Serial)));
            Target = devices[0].Serial;
            Log.Info($"[hdc] 使用默认设备: {Target}");
        }

        // 清掉设备上遗留的旧服务端。另一台设备正在投屏时 hdc server 忙着转发视频流，
        // 这条命令可能排队较久，超时给足到 15s；即便超时也只是忽略
        // （旧进程真没杀掉的话，下面 file send 会报 Text file busy 自然暴露）
        Shell($"killall {Proto.ServerBin}", timeout: TimeSpan.FromSeconds(15));

        // killall 是异步的：旧进程收到 SIGTERM 后还需要时间退出。
        // 不等它退干净就 file send，会撞上 "Text file busy"；即便侥幸推上去，
        // 旧进程也可能还占着 abstract socket，导致新进程 bind 失败并静默退出 ——
        // 表现就是「服务端已启动」但 /proc/net/unix 里永远查不到 socket。
        WaitServerStopped(TimeSpan.FromSeconds(3));

        var localBin = ResolveServerBinary();
        HdcRunner.Run(HdcArgs("file", "send", localBin, Proto.DevicePath),
                     TimeSpan.FromSeconds(30), throwOnFail: true);
        Shell($"chmod 755 {Proto.DevicePath}", throwOnFail: true);
        _filePushed = true;
        Log.Info($"[hdc] 已推送 {Path.GetFileName(localBin)} → {Proto.DevicePath}");

        SetupForwards();
        Log.Info($"[hdc] 端口转发已建立: " +
                 $"tcp:{VideoPort}→localabstract:{Proto.VideoSockName}, " +
                 $"tcp:{CtrlPort}→localabstract:{Proto.CtrlSockName}");

        // setsid 让进程脱离 hdc shell 的进程组，hdc shell 退出后不会被杀
        string extra = string.IsNullOrWhiteSpace(ServerArgs) ? "" : " " + ServerArgs.Trim();
        if (extra.Length > 0) Log.Info($"[hdc] 追加设备端编码参数:{extra}");
        Shell($"setsid {Proto.DevicePath}{extra} > /dev/null 2>&1 &", timeout: TimeSpan.FromSeconds(5));
        _serverStarted = true;
        Log.Info($"[hdc] 服务端已启动（{Proto.DevicePath}）");

        if (!WaitServerListening(TimeSpan.FromSeconds(8)))
            Log.Warn("[hdc] 服务端 socket 未出现，视频通道可能连不上（日志：/data/local/tmp/ohscrcpy.log）");

        EnsureUiReadyOnVirtualScreen();
    }

    /// <summary>等旧服务端进程完全退出（killall 之后立即操作会撞车）。</summary>
    private void WaitServerStopped(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var r = Shell($"pidof {Proto.ServerBin}", timeout: TimeSpan.FromSeconds(3));
            var text = r.Output.Trim();
            // pidof 没找到时返回空（或非 0 退出码），说明已经退干净
            if (text.Length == 0 || !text.Any(char.IsDigit)) return;
            Thread.Sleep(200);
        }
        Log.Debug("[hdc] 旧服务端进程未在超时内退出，继续（file send 可能失败）");
    }

    /// <summary>等待服务端真正监听（最多 8 秒）。
    /// 通过 /proc/net/unix 里 abstract socket 是否出现来确认，
    /// 不直接 TCP connect（否则会消耗服务端的 accept 槽位）。
    ///
    /// 注意：设备端 ohscrcpy 启动约需 1~3 秒才能建出 socket。之前 8 秒窗口里
    /// 一直读到 0，是因为上一个 killall 与启动之间没有间隔，旧进程尚在退出中，
    /// 新进程的 exec 被旧进程占用的文件句柄拖住。这里在启动后先等一小段，
    /// 并且一旦发现 socket 就立刻返回。</summary>
    private bool WaitServerListening(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        int attempts = 0;
        while (DateTime.UtcNow < deadline)
        {
            var r = Shell("grep -c ohscrcpy_video /proc/net/unix 2>/dev/null || echo 0",
                          timeout: TimeSpan.FromSeconds(5));
            var token = r.Output.Trim().Split(' ', '\n', '\r').LastOrDefault(t => t.Length > 0) ?? "0";
            attempts++;
            if (int.TryParse(token, out int count) && count > 0)
            {
                Log.Debug($"[hdc] 服务端 socket 已就绪（第 {attempts} 次探测）");
                return true;
            }
            Thread.Sleep(300);
        }
        Log.Warn($"[hdc] 警告：服务端在 {timeout.TotalSeconds:0}s 内未就绪，继续尝试连接...");
        return false;
    }

    private string ResolveServerBinary()
    {
        if (!string.IsNullOrEmpty(ServerBinaryPath))
        {
            if (!File.Exists(ServerBinaryPath))
                throw new OhScrcpyException($"指定的设备端二进制不存在: {ServerBinaryPath}");
            return ServerBinaryPath;
        }

        // 1) exe 同目录下的同名文件优先（便于替换调试）
        // 用 AppPaths.ExeDir 而不是 AppContext.BaseDirectory ——
        // 单文件发布时后者是解压临时目录，用户放旁边的二进制永远找不到。
        string exeDir = AppPaths.ExeDir;
        foreach (var name in new[] { Proto.ServerBin, Proto.ServerBin + "-com260" })
        {
            string candidate = Path.Combine(exeDir, name);
            if (File.Exists(candidate)) return candidate;
        }

        // 2) 就在 exe 同目录里找；找不到会抛出带修复指引的异常。
        //    不再回退到运行时解包 —— 那条路在某些机器上会因目录权限直接失败。
        return EmbeddedAssets.LocateDeviceBinary();
    }

    // ── 虚拟屏 UI 补齐 ───────────────────────────────────────────────────────
    private string DumpWindows()
        => Shell("hidumper -s WindowManagerService -a '-a'", timeout: TimeSpan.FromSeconds(10)).Output;

    private static readonly Regex WindowSizeRegex =
        new(@"\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]\s*$", RegexOptions.Compiled);

    private static (int W, int H)? WindowSize(string dump, string name)
    {
        foreach (var line in dump.Split('\n'))
        {
            if (!line.TrimStart().StartsWith(name, StringComparison.Ordinal)) continue;
            var m = WindowSizeRegex.Match(line.TrimEnd());
            if (m.Success)
                return (int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value));
        }
        return null;
    }

    private (int W, int H)? DisplaySize()
    {
        var output = Shell("hidumper -s DisplayManagerService -a '-d -a'", timeout: TimeSpan.FromSeconds(10)).Output;
        var m = Regex.Match(output, @"\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]");
        return m.Success ? (int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value)) : null;
    }

    /// <summary>屏幕方向与尺寸的查询结果。</summary>
    public readonly record struct DisplayInfo(int Width, int Height, int Rotation);

    /// <summary>
    /// 查询设备默认屏的分辨率与旋转角。
    ///
    /// 设备端帧头里**没有** rotation 字段（实测协议只有 25 字节头），所以方向只能
    /// 从 DisplayManagerService 的 dump 里取。dump 行形如：
    ///   DisplayId ScreenId RefreshRate VPR Rotation Orientation ... FreezeFlag [x y w h]
    ///   0         0        60          1.5 3        8           1          1  [0 0 1920 1200]
    ///
    /// <para><b>重要：Rotation 不能直接当作「画面需要旋转的角度」。</b></para>
    /// 实测 nantiandev1 的 Rotation=3（270°），但它的编码帧是 1920x1200，
    /// 与设备原生截图完全一致 —— 画面本来就是正立的，再转 270° 反而会把它转倒、
    /// 并在 16:9 画布上缩成一小块。Rotation 描述的是**面板相对外壳的安装方向**，
    /// 不是内容方向。是否需要真正旋转，必须由调用方结合编码尺寸判断，
    /// 见 <see cref="ResolveRotation"/>。
    /// </summary>
    public DisplayInfo QueryDisplay()
    {
        int rotation = 0;
        int width = 0, height = 0;

        try
        {
            var output = Shell("hidumper -s DisplayManagerService -a '-d -a'",
                               timeout: TimeSpan.FromSeconds(5)).Output;

            foreach (var raw in output.Split('\n'))
            {
                var line = raw.Trim();
                var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 8) continue;
                if (!int.TryParse(parts[0], out _)) continue;   // 数据行以 DisplayId 开头

                // [4]=Rotation(0..3)  [5]=Orientation(角度)
                if (int.TryParse(parts[4], out int step) && step is >= 0 and <= 3)
                    rotation = step * 90;
                else if (int.TryParse(parts[5], out int orientation))
                    rotation = ((orientation % 360) + 360) % 360;

                // 末尾 [ x y w h ] 给出逻辑分辨率
                var m = Regex.Match(line, @"\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]");
                if (m.Success)
                {
                    width = int.Parse(m.Groups[3].Value);
                    height = int.Parse(m.Groups[4].Value);
                }
                break;
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"[hdc] 查询屏幕方向失败: {ex.Message}");
        }

        return new DisplayInfo(width, height, rotation);
    }

    /// <summary>
    /// 由「编码帧尺寸 + 屏幕信息」推断画面需要旋转的角度，返回 0/90/180/270。
    ///
    /// 实测背景（真机验证）：
    ///   · com3k3321280036：屏幕 1920x1080、Rotation=0，编码帧 1920x1080 —— 内容正立，不转。
    ///   · nantiandev1：屏幕 1920x1200、Rotation=3，编码帧 1920x1200 —— 但把帧**逆时针
    ///     转 90°** 后文字才正（原始帧里文字是竖排倒的）。这类设备是面板横装、系统按竖屏
    ///     渲染，DMS 的 Rotation=3 正确描述了需要归正的方向。
    ///
    /// 因此判据是：
    ///   1) 编码长宽比与屏幕一致 **且** Rotation==0 → 不转（常见情况）；
    ///   2) Rotation 非 0 → 按 Rotation 归正（90/270 互换宽高）；
    ///   3) 编码方向与屏幕方向相反 → 补 90°。
    /// </summary>
    public static int ResolveRotation(int codedW, int codedH, DisplayInfo display)
    {
        if (codedW <= 0 || codedH <= 0) return 0;

        // Rotation 明确指示了面板方向：按它归正
        if (display.Rotation is 90 or 180 or 270)
        {
            // DMS 的 Rotation 是「面板相对正立方向」的步进，归正需要反向旋转，
            // 即 90°→逆时针 90°（渲染侧用 270° 表示顺时针 270°，两者等价）。
            return display.Rotation;
        }

        // Rotation=0：只有当编码方向与屏幕方向相反时才需要转
        if (display.Width > 0 && display.Height > 0)
        {
            bool codedLandscape = codedW >= codedH;
            bool screenLandscape = display.Width >= display.Height;
            if (codedLandscape != screenLandscape) return 90;
        }

        return 0;
    }

    private string ScreensDump()
        => Shell("hidumper -s DisplayManagerService -a '-s -a'", timeout: TimeSpan.FromSeconds(10)).Output;

    private bool HasDisplay()
    {
        var output = Shell("hidumper -s DisplayManagerService -a '-d -a'", timeout: TimeSpan.FromSeconds(10)).Output;
        return Regex.IsMatch(output, @"\[\s*\d+\s+\d+\s+\d+\s+\d+\s*\]");
    }

    /// <summary>等服务端把虚拟屏真正建出来。
    /// 服务端的 abstract socket **先于**虚拟屏创建，所以监听就绪时虚拟屏往往还不存在；
    /// 此时若立刻重启 SystemUI，它依然在「没有屏」的状态下启动，窗口还是 0x0。</summary>
    private bool WaitVirtualDisplay(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        bool sawScreen = false;
        while (DateTime.UtcNow < deadline)
        {
            var dump = ScreensDump();
            if (dump.Contains("DevEcoViewer", StringComparison.Ordinal))
            {
                sawScreen = true;
                if (HasDisplay()) return true;
            }
            else if (HasDisplay() && !sawScreen)
            {
                // 系统里已有显示但不含我们的虚拟屏 —— 有真实屏的设备，不需要处理
                return false;
            }
            Thread.Sleep(800);
        }
        Log.Warn(sawScreen
            ? "[hdc] 警告：虚拟屏已出现但默认屏迟迟未生效，跳过 UI 重启"
            : "[hdc] 等待虚拟屏超时（若设备有真实屏则属正常），跳过 UI 重启");
        return false;
    }

    private bool IsLocked()
    {
        // 不要用 WMS dump 里的 ScreenLockWindow 判断：该窗口在「熄屏但未锁」等状态下
        // 仍会留在窗口列表里。以 ScreenlockService 的 screenLocked 字段为准。
        var output = Shell("hidumper -s ScreenlockService -a \"-all\"", timeout: TimeSpan.FromSeconds(10)).Output;
        var m = Regex.Match(output, @"screenLocked\s+(true|false)");
        return m.Success && m.Groups[1].Value == "true";
    }

    /// <summary>
    /// 无屏设备：虚拟屏是后加的，SystemUI/桌面都比它先启动，需要补三件事。
    ///   1. SystemUI（状态栏 / 导航栏 / 锁屏）
    ///      SystemUI 开机时（此刻系统里一块屏都没有）执行 NavBarConfiguration 的初始化，
    ///      取不到默认屏 → 窗口按 0x0 创建；之后只注册了 display.on('change')，
    ///      而虚拟屏是 display.on('add') 事件，永远不会触发重排。
    ///      重启 SystemUI 让它按真实分辨率重建窗口即可。
    ///   2. 桌面：DisplayManager.createMainWindow() 特意跳过默认屏，
    ///      所以虚拟屏建好后桌面不会在上面建出真正的桌面窗口，只剩一张壁纸。
    ///   3. 解锁：SystemUI 起来后 keyguard 才真正生效，会盖住桌面，需要上滑解锁。
    /// </summary>
    private void EnsureUiReadyOnVirtualScreen()
    {
        if (!RestartUi) return;
        if (!WaitVirtualDisplay(TimeSpan.FromSeconds(20))) return;

        // 1) SystemUI：状态栏/导航栏还是 0x0（或不存在）就重启它
        var wm = DumpWindows();
        var statusBar = WindowSize(wm, "SystemUi_StatusBar");
        var navBar = WindowSize(wm, "SystemUi_NavigationB");
        bool statusBad = statusBar is null || statusBar == (0, 0);
        bool navBad = navBar is null || navBar == (0, 0);
        if (statusBad || navBad)
        {
            Log.Info($"[hdc] SystemUI 窗口为 0x0（status={Fmt(statusBar)} nav={Fmt(navBar)}）：" +
                     "虚拟屏晚于 SystemUI 启动，重启 SystemUI 让它按真实分辨率重建");
            Shell("killall com.ohos.systemui", timeout: TimeSpan.FromSeconds(10));
            Thread.Sleep(3500);
            wm = DumpWindows();
            Log.Info($"[hdc] 重启后 SystemUI: " +
                     $"status={Fmt(WindowSize(wm, "SystemUi_StatusBar"))} " +
                     $"nav={Fmt(WindowSize(wm, "SystemUi_NavigationB"))}");
        }

        // 2) 桌面：只有在主窗口确实没建好时才重启（有真实屏的设备不会进这里）
        var entry = WindowSize(wm, "EntryView");
        if (entry is null || entry == (0, 0))
        {
            Log.Info($"[hdc] 桌面主窗口 EntryView={Fmt(entry)}，重启桌面让它在虚拟屏上重建");
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                var r = Shell("aa force-stop com.ohos.launcher", timeout: TimeSpan.FromSeconds(10));
                var text = r.Output.ToLowerInvariant();
                if (!text.Contains("[fail]") && !text.Contains("error")) break;
                Log.Info($"[hdc] 重启桌面第 {attempt} 次失败（系统可能还没起完），1s 后重试: " +
                         $"{(r.Output.Length == 0 ? "" : r.Output.Split('\n')[0])}");
                Thread.Sleep(1000);
            }
            Thread.Sleep(2000);
            wm = DumpWindows();
        }

        // 3) 解锁：SystemUI 重启后 keyguard 才真正生效，会盖住桌面，需要上滑解锁
        if (IsLocked())
        {
            var size = DisplaySize();
            if (size is null)
            {
                Log.Info("[hdc] 检测到锁屏，但取不到分辨率，请手工上滑解锁");
                return;
            }
            var (w, h) = size.Value;
            Log.Info($"[hdc] 检测到锁屏（{w}x{h}），注入一次上滑解锁");
            try
            {
                using var ctrl = new CtrlClient("127.0.0.1", CtrlPort);
                ctrl.Swipe(w / 2, (int)(h * 0.85), w / 2, (int)(h * 0.15), 0.18, 8);
                Thread.Sleep(1000);
            }
            catch (Exception ex) when (ex is SocketException or OhScrcpyException)
            {
                Log.Info($"[hdc] 解锁注入失败（可忽略，手工上滑即可）: {ex.Message}");
            }
        }
    }

    private static string Fmt((int W, int H)? value)
        => value is null ? "null" : $"{value.Value.W}x{value.Value.H}";

    // ── 清理 ─────────────────────────────────────────────────────────────────
    public void Dispose()
    {
        // 先撤端口转发：它是「切设备仍看到上一台」的直接原因，
        // 放在最前面才能保证即使后面 killall / rm 卡住也已经切干净了。
        foreach (var (port, sockName) in _forwards.ToArray())
        {
            try { RemoveForward(port, sockName); }
            catch (Exception ex) { Log.Info($"[hdc] 清理端口转发 tcp:{port} 时出错（可忽略）: {ex.Message}"); }
        }
        _forwards.Clear();

        if (_serverStarted)
        {
            try
            {
                Shell($"killall {Proto.ServerBin}", timeout: TimeSpan.FromSeconds(5));
                Log.Info($"[hdc] 已终止设备端 {Proto.ServerBin} 进程");
            }
            catch (Exception ex) { Log.Info($"[hdc] 终止进程时出错（可忽略）: {ex.Message}"); }
            _serverStarted = false;
        }

        if (_filePushed)
        {
            try
            {
                Shell($"rm -f {Proto.DevicePath}", timeout: TimeSpan.FromSeconds(5));
                Log.Info($"[hdc] 已删除设备端 {Proto.DevicePath}");
            }
            catch (Exception ex) { Log.Info($"[hdc] 删除文件时出错（可忽略）: {ex.Message}"); }
            _filePushed = false;
        }
    }
}
