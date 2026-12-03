using System;
using System.Buffers.Binary;
using System.Net.Sockets;

namespace OhScrcpyDesktop;

/// <summary>
/// 控制通道：把 PC 端的鼠标/键盘事件按协议注入设备。
/// 对应 Python 的 CtrlClient，报文格式逐字节一致。
/// </summary>
public sealed class CtrlClient : IDisposable
{
    private readonly Socket _socket;
    private readonly object _gate = new();
    private volatile bool _closed;

    public bool IsClosed => _closed;

    public CtrlClient(string host, int port)
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        _socket.Connect(host, port);
        Log.Info($"[ctrl] 已连接 {host}:{port}");
    }

    public void MouseMove(int x, int y)
    {
        Span<byte> buf = stackalloc byte[9];
        buf[0] = Proto.MsgMouseMove;
        BinaryPrimitives.WriteInt32LittleEndian(buf[1..], x);
        BinaryPrimitives.WriteInt32LittleEndian(buf[5..], y);
        Send(buf);
    }

    public void MouseButton(int x, int y, byte button, bool down)
    {
        Span<byte> buf = stackalloc byte[10];
        buf[0] = down ? Proto.MsgMouseDown : Proto.MsgMouseUp;
        BinaryPrimitives.WriteInt32LittleEndian(buf[1..], x);
        BinaryPrimitives.WriteInt32LittleEndian(buf[5..], y);
        buf[9] = button;
        Send(buf);
    }

    public void MouseScroll(int x, int y, int delta)
    {
        Span<byte> buf = stackalloc byte[13];
        buf[0] = Proto.MsgMouseScroll;
        BinaryPrimitives.WriteInt32LittleEndian(buf[1..], x);
        BinaryPrimitives.WriteInt32LittleEndian(buf[5..], y);
        BinaryPrimitives.WriteInt32LittleEndian(buf[9..], delta);
        Send(buf);
    }

    /// <summary>
    /// 触摸按下/抬起。
    ///
    /// 这是触摸屏设备上最可靠的注入方式：设备端把它映射为
    /// PointerEvent POINTER_ACTION_DOWN/UP + SOURCE_TYPE_TOUCHSCREEN，
    /// 与真实手指操作完全等价（点击、拖动、长按、上滑解锁都能触发）。
    /// 鼠标系列（0x02/0x03）走的是 BUTTON_DOWN/UP，在部分系统版本上会被
    /// 当作鼠标键事件，桌面图标点不动，因此主路径统一用触摸。
    /// </summary>
    public void Touch(int fingerId, int x, int y, bool down)
    {
        Span<byte> buf = stackalloc byte[10];
        buf[0] = down ? Proto.MsgTouchDown : Proto.MsgTouchUp;
        buf[1] = (byte)fingerId;
        BinaryPrimitives.WriteInt32LittleEndian(buf[2..], x);
        BinaryPrimitives.WriteInt32LittleEndian(buf[6..], y);
        Send(buf);
    }

    public void TouchMove(int fingerId, int x, int y)
    {
        Span<byte> buf = stackalloc byte[10];
        buf[0] = Proto.MsgTouchMove;
        buf[1] = (byte)fingerId;
        BinaryPrimitives.WriteInt32LittleEndian(buf[2..], x);
        BinaryPrimitives.WriteInt32LittleEndian(buf[6..], y);
        Send(buf);
    }

    public void Key(int keyCode, bool down)
    {
        Span<byte> buf = stackalloc byte[5];
        buf[0] = down ? Proto.MsgKeyDown : Proto.MsgKeyUp;
        BinaryPrimitives.WriteInt32LittleEndian(buf[1..], keyCode);
        Send(buf);
    }

    /// <summary>
    /// 注入一次滑动：按下 → 分步移动 → 抬起（用触摸事件，等价于手指滑动）。
    /// 用于「静态画面设备不出帧」时触发编码器出帧，以及锁屏上滑解锁。
    /// </summary>
    public void Swipe(int x1, int y1, int x2, int y2, double durationSec = 0.12, int steps = 6)
    {
        if (_closed) return;
        Touch(0, x1, y1, down: true);
        double step = steps > 0 ? durationSec / steps : 0;
        for (int i = 1; i <= steps; i++)
        {
            if (step > 0) System.Threading.Thread.Sleep(TimeSpan.FromSeconds(step));
            TouchMove(0, x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps);
        }
        System.Threading.Thread.Sleep(30);
        Touch(0, x2, y2, down: false);
    }

    private void Send(ReadOnlySpan<byte> data)
    {
        if (_closed) return;
        lock (_gate)
        {
            if (_closed) return;
            try
            {
                int sent = 0;
                while (sent < data.Length)
                    sent += _socket.Send(data[sent..], SocketFlags.None);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                Log.Warn($"[ctrl] 发送失败: {ex.Message}，反控已断开");
                _closed = true;
            }
        }
    }

    public void Dispose()
    {
        _closed = true;
        try { _socket.Shutdown(SocketShutdown.Both); } catch { }
        try { _socket.Dispose(); } catch { }
    }
}
