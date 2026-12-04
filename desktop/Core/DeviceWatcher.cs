using System;
using System.Threading;
using System.Threading.Tasks;

namespace OhScrcpyDesktop;

/// <summary>
/// 设备在线监视器：周期性探测目标设备，超过宽限期没有一次成功就判定离线。
///
/// 为什么需要它：设备重启 / 拔线 / 断电之后，链路各部分都「安静地失败」——
///
///   · <see cref="VideoReceiver"/> 只会无限重连，标签页一直挂着最后一张定格的旧画面；
///   · <see cref="CtrlClient"/> 在首次发送失败时把自己置成 closed，之后所有输入
///     都变成空操作，没有任何提示；
///   · <see cref="CastSession.StartRotationPolling"/> 把异常吞成 Debug 日志。
///
/// 结果就是界面上完全看不出「这台设备已经没了」，用户会以为投屏卡住或程序坏了。
/// 这个监视器把「设备是否还在」变成显式信号，让窗口可以自动关掉对应标签。
///
/// 判据用 `hdc -t &lt;serial&gt; shell echo`，而不是 `hdc list targets`：后者在
/// 设备「还列着但已经不通」时依然会返回（重启过程中很常见），分不清死活。
///
/// <para><b>计时方式：按墙钟而非失败次数。</b></para>
/// 每个探测都要花时间（设备不可达时可能耗满 <see cref="ProbeTimeoutMs"/>），
/// 所以「失败 N 次」不等于「过了 N × 间隔」——实测计数法在探测慢于间隔时，
/// 6 秒的宽限会被拖成 18 秒。这里改为记录最后一次探测成功的时刻，
/// 一旦「距上次成功」超过 <see cref="DefaultOfflineAfterMs"/> 就判定离线，
/// 与实际探测快慢无关。
/// </summary>
internal sealed class DeviceWatcher : IDisposable
{
    /// <summary>探测时让设备回显的标记，用来区分「通了」和「hdc 返回了别的东西」。</summary>
    private const string PingToken = "ohscrcpy-ping";

    /// <summary>多久没有一次成功探测就判定离线。6 秒，不含单次探测自身的耗时。</summary>
    public const int DefaultOfflineAfterMs = 6000;

    private readonly string _serial;
    private readonly int _probeIntervalMs;
    private readonly int _probeTimeoutMs;
    private readonly int _offlineAfterMs;

    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private int _fired;

    /// <summary>最后一次探测成功的时刻（<see cref="Environment.TickCount64"/>）。</summary>
    private long _lastAliveMs;

    /// <summary>判定设备已离线（只会触发一次）。可能在后台线程触发。</summary>
    public event Action? Offline;

    public DeviceWatcher(string serial,
                         int offlineAfterMs = DefaultOfflineAfterMs,
                         int probeIntervalMs = 1000,
                         int probeTimeoutMs = 2000)
    {
        _serial = serial;
        _offlineAfterMs = Math.Max(1000, offlineAfterMs);
        _probeIntervalMs = Math.Clamp(probeIntervalMs, 200, _offlineAfterMs);
        _probeTimeoutMs = Math.Max(500, probeTimeoutMs);
    }

    public void Start()
    {
        if (_loop is not null) return;
        // 会话是在 Setup() 成功之后才启动监视的，此刻设备确定可达
        _lastAliveMs = Environment.TickCount64;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(_probeIntervalMs, token).ConfigureAwait(false);

                bool? alive = Probe();

                // null = hdc 自身不可用（找不到可执行文件 / 启动失败），
                // 这不是设备的问题：既不刷新存活时刻，也不判定离线。
                //
                // 但要**把计时基准挪到现在**：6 秒的承诺是「连续 6 秒探测不到设备」，
                // 而不是「墙钟 6 秒」。如果 hdc 自己挂了 1 分钟再恢复，第一枪失败
                // 时 gap 会是 60 秒，立刻误判离线 —— 那段时间我们根本没在探测设备。
                if (alive is null)
                {
                    _lastAliveMs = Environment.TickCount64;
                    continue;
                }

                if (alive.Value)
                {
                    _lastAliveMs = Environment.TickCount64;
                    continue;
                }

                long gap = Environment.TickCount64 - _lastAliveMs;
                Log.Debug($"[watch:{_serial}] 探测失败，已 {gap} ms 无成功响应（阈值 {_offlineAfterMs} ms）");
                if (gap < _offlineAfterMs) continue;

                if (Interlocked.Exchange(ref _fired, 1) == 0)
                {
                    Log.Info($"[watch:{_serial}] 超过 {_offlineAfterMs} ms 无法与设备通信，判定已离线");
                    try { Offline?.Invoke(); }
                    catch (Exception ex) { Log.Debug("[watch] 离线回调异常: " + ex.Message); }
                }
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭
        }
        catch (Exception ex)
        {
            Log.Debug($"[watch:{_serial}] 监视线程结束: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>探测一次。返回 null 表示「无法判断」（hdc 本身不可用）。</summary>
    private bool? Probe()
    {
        try
        {
            var r = HdcRunner.Run(
                new[] { "-t", _serial, "shell", "echo", PingToken },
                TimeSpan.FromMilliseconds(_probeTimeoutMs), quiet: true);

            if (r.Failed) return false;
            return r.Output.Contains(PingToken, StringComparison.Ordinal);
        }
        catch (OhScrcpyException)
        {
            // hdc 可执行文件找不到 / 拉不起来 —— 不是设备的错
            return null;
        }
        catch (Exception ex)
        {
            Log.Debug($"[watch:{_serial}] 探测异常（忽略本次）: {ex.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _loop?.Wait(TimeSpan.FromMilliseconds(200)); } catch { /* 线程还在探测，随它退出 */ }
        _cts.Dispose();
    }
}
