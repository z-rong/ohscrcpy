using System;
using System.Buffers.Binary;
using System.Net.Sockets;

namespace OhScrcpyDesktop;

/// <summary>
/// ohscrcpy 线路协议（小端序）。
///
/// ⚠ 帧头长度必须是 **29 字节**（带 rotation 字段），与设备端 server.cpp 的
///   NaluHeader 结构体严格对应。曾误用 25 字节导致每帧读少 4 字节，
///   负载起始码 00 00 00 01 被吞进帧头，从第二帧起整体错位
///   （日志表现为 magic 变成 0xC8E34A68 之类的乱值并无限重连）。
///
/// 真机字节流验证（client/ohscrcpy 发出，1920x1080）：
///   43 53 48 4F | 00 | 17 62 A7 DC 3A 56 00 00 | 20 00 00 00
///   | 80 07 00 00 | 38 04 00 00 | 00 00 00 00 | 00 00 00 01 67 4D ...
///   magic       flags  pts(int64)              size=32
///   width=1920                 height=1080    rotation=0   NALU
///
/// 视频帧：29 字节头 + NALU 负载
///   0  magic    uint32  固定 0x4F485343（"OHSC"，字节序 43 53 48 4F）
///   4  flags    uint8   bit0 = isKey（关键帧）
///   5  pts      int64   时间戳（微秒）
///   13 size     int32   NALU 字节数（含负载内的 00 00 00 01 起始码）
///   17 width    int32   编码帧宽度
///   21 height   int32   编码帧高度
///   25 rotation int32   画面相对正立方向的旋转角（0/90/180/270）
///   29 data     bytes   H.264 NALU（Annex-B，自带起始码）
///
/// 控制消息：1 字节类型 + 定长参数
///   0x01 MOUSE_MOVE   int32 x, int32 y
///   0x02 MOUSE_DOWN   int32 x, int32 y, uint8 button
///   0x03 MOUSE_UP     int32 x, int32 y, uint8 button
///   0x04 MOUSE_SCROLL int32 x, int32 y, int32 delta
///   0x11 TOUCH_DOWN   int32 x, int32 y
///   0x12 TOUCH_MOVE   int32 x, int32 y
///   0x13 TOUCH_UP     int32 x, int32 y
///   0x21 KEY_DOWN     int32 keyCode
///   0x22 KEY_UP       int32 keyCode
/// </summary>
internal static class Proto
{
    public const uint FrameMagic = 0x4F485343;   // "OHSC"
    public const int HeaderSize = 29;
    public const int MaxNaluSize = 8 * 1024 * 1024;
    public const byte FlagKeyFrame = 0x01;

    public const byte MsgMouseMove = 0x01;
    public const byte MsgMouseDown = 0x02;
    public const byte MsgMouseUp = 0x03;
    public const byte MsgMouseScroll = 0x04;
    public const byte MsgTouchDown = 0x11;
    public const byte MsgTouchMove = 0x12;
    public const byte MsgTouchUp = 0x13;
    public const byte MsgKeyDown = 0x21;
    public const byte MsgKeyUp = 0x22;

    public const string VideoSockName = "ohscrcpy_video";
    public const string CtrlSockName = "ohscrcpy_ctrl";
    public const string ServerBin = "ohscrcpy";
    public const string DevicePath = "/data/local/tmp/ohscrcpy";
    public const int BaseVideoPort = 8554;
    public const int BaseCtrlPort = 8555;
    public const int MaxDeviceSlots = 40;

    public readonly record struct FrameHeader(
        uint Magic, byte Flags, long Pts, int Size, int Width, int Height, int Rotation)
    {
        public bool IsKeyFrame => (Flags & FlagKeyFrame) != 0;
    }

    public static FrameHeader ParseHeader(ReadOnlySpan<byte> hdr)
    {
        if (hdr.Length < HeaderSize) throw new ArgumentException("帧头长度不足", nameof(hdr));
        return new FrameHeader(
            Magic: BinaryPrimitives.ReadUInt32LittleEndian(hdr),
            Flags: hdr[4],
            Pts: BinaryPrimitives.ReadInt64LittleEndian(hdr[5..]),
            Size: BinaryPrimitives.ReadInt32LittleEndian(hdr[13..]),
            Width: BinaryPrimitives.ReadInt32LittleEndian(hdr[17..]),
            Height: BinaryPrimitives.ReadInt32LittleEndian(hdr[21..]),
            Rotation: BinaryPrimitives.ReadInt32LittleEndian(hdr[25..]));
    }

    /// <summary>读取恰好 n 字节；对端关闭时抛 <see cref="ConnectionError"/>。</summary>
    public static void ReadExact(Socket socket, Span<byte> buffer)
    {
        int pos = 0;
        while (pos < buffer.Length)
        {
            int n = socket.Receive(buffer[pos..], SocketFlags.None);
            if (n <= 0) throw new ConnectionError("连接已关闭");
            pos += n;
        }
    }

    public static byte[] ReadExact(Socket socket, int count)
    {
        var buf = new byte[count];
        ReadExact(socket, buf);
        return buf;
    }
}

internal sealed class ConnectionError : Exception
{
    public ConnectionError(string message) : base(message) { }
    public ConnectionError(string message, Exception inner) : base(message, inner) { }
}
