using System;
using System.Buffers.Binary;
using System.Net.Sockets;

namespace OhScrcpyDesktop;

/// <summary>
/// ohscrcpy 线路协议（小端序）。
///
/// ⚠ 已通过真机字节流逐帧验证：帧头实际为 **25 字节**，没有 rotation 字段。
///   早期 README 写的 29 字节（多一个 rotation int32）与实际二进制不符 ——
///   多读 4 字节会把负载起始码 00 00 00 01 吞进帧头，从第二帧起整体错位。
///
/// 视频帧：25 字节头 + NALU 负载
///   0  magic  uint32  固定 0x4F485343（"OHSC"，字节序 43 53 48 4F）
///   4  flags  uint8   bit0 = isKey（关键帧）
///   5  pts    int64   时间戳（微秒）
///   13 size   int32   NALU 字节数（含负载内的 00 00 00 01 起始码）
///   17 width  int32   编码帧宽度
///   21 height int32   编码帧高度
///   25 data   bytes   H.264 NALU（Annex-B，自带起始码）
///
/// 控制消息：1 字节类型 + 定长参数
///   0x01 MOUSE_MOVE   int32 x, int32 y
///   0x02 MOUSE_DOWN   int32 x, int32 y, uint8 button
///   0x03 MOUSE_UP     int32 x, int32 y, uint8 button
///   0x04 MOUSE_SCROLL int32 x, int32 y, int32 delta
///   0x21 KEY_DOWN     int32 keyCode
///   0x22 KEY_UP       int32 keyCode
/// </summary>
internal static class Proto
{
    public const uint FrameMagic = 0x4F485343;   // "OHSC"
    public const int HeaderSize = 25;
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
        uint Magic, byte Flags, long Pts, int Size, int Width, int Height)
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
            Height: BinaryPrimitives.ReadInt32LittleEndian(hdr[21..]));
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
