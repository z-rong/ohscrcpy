# ohscrcpy Desktop

OpenHarmony 投屏客户端 —— 纯 .NET 原生窗口（WPF），ffmpeg 解码，Windows Terminal 风格的标签式界面。
是 [ohscrcpy](../) 的 PC 端重写版：不再需要 Python / pygame，单个 exe 拷走即用。

> 这份文档讲**实现细节**（协议、hdc 坑、渲染、无边框窗口等），面向改代码的人。
> 只想用的话看[仓库根 README](../README.md#net-桌面版wpf-原生客户端)的「.NET 桌面版」一节。

目录结构：

```
desktop/
├── OhScrcpyDesktop.csproj   工程文件（net11.0-windows, WPF, 单文件发布）
├── MainWindow.xaml{,.cs}    主窗口：自定义标题栏、多标签、设备下拉
├── CastView.xaml{,.cs}      单个投屏视图：画面渲染 + 鼠标键盘注入
├── AppOptions.cs            命令行参数解析（正常使用不需要）
├── Program.cs               入口
├── Core/                    核心逻辑（见下）
├── Assets/                  图标 + 内嵌的设备端二进制
├── make_icon.py             生成应用图标
└── build.ps1                发布脚本
```

`Core/` 各模块：

| 文件 | 职责 |
|---|---|
| `CastSession.cs` | 一个标签页的完整生命周期（连接、状态、渲染调度、旋转轮询、设备离线处理） |
| `DeviceWatcher.cs` | 设备在线探测：连续失联判定离线，触发自动关标签 |
| `DeviceSession.cs` | 设备侧准备：推二进制、建 fport、启动服务端、查询显示信息 |
| `HdcRunner.cs` | hdc 命令封装 |
| `VideoReceiver.cs` | TCP 接收视频流，按 29 字节帧头切分 NALU |
| `FfmpegDecoder.cs` | ffmpeg 子进程解码，只保留最新帧 |
| `FrameRenderer.cs` | NV12 → BGRA + 黑边裁剪 + 旋转，写入 WriteableBitmap |
| `LetterboxDetector.cs` | 检测编码帧里的真实内容区（有些设备带黑边） |
| `CtrlClient.cs` | 输入事件发送（触摸/按键） |
| `KeyMap.cs` | PC 键码 → 设备键码映射 |
| `Proto.cs` | 线路协议常量与结构 |
| `WindowChromeHelper.cs` | 无边框窗口：缩放热区、标题栏拖动、DWM 阴影 |
| `EmbeddedAssets.cs` | 从程序集资源取出内嵌的设备端二进制 |
| `Log.cs` / `DpiHelper.cs` | 日志、DPI 换算 |

## 界面

Windows Terminal 风格的标题栏：标签、加号、窗口按钮全部在同一行，没有独立状态栏。

```
┌──────────────────────────────────────────────────────────────┐
│ 🖥 │ ● com3k3321280036 ✕ │ + │            ─  □  ✕ │ ← 标题栏
├──────────────────────────────────────────────────────────────┤
│                                                              │
│                     （投屏画面，16:9 无黑边）                  │
│                                                              │
└──────────────────────────────────────────────────────────────┘
```

- 无边框窗口（`WindowStyle=None`），标题栏自己画
- **标题栏用深灰 `#1F1F1F`，画面区用纯黑 `#0C0C0C`** —— 两者同色会糊成一片，
  分不清边界
- 标题栏固定 34px 高（用 `Auto` 会在窗口较矮时被挤到 12px，控件显示不全）
- 顶部一行同时容纳：应用图标、标签、加号、最小化/最大化/关闭
- **窗口打开时画面区正好 16:9**，1920×1080 的设备投上来直接铺满、无黑边
- 没有底部状态栏，设备数据不常驻显示（需要时看日志）

**纯 UI 操作，不需要任何命令行参数。**

### 应用图标

图标是**两台交叠的显示器**：白色在前、蓝色在后，各带支架和底座，
表达「画面投到另一块屏幕上」的含义。由 `make_icon.py` 生成（需要 Pillow）：

```powershell
python make_icon.py
```

设计要点：

- **两台都只描边、内部透明**。白色那台如果用实心填充压上去，会把蓝色框的
  线条盖掉，看起来像「白块贴蓝块」；只有描边才能让蓝线穿过白框，
  形成真正的「框图叠框图」效果。
- **重叠**：蓝色那台偏右上、白色那台偏左下，两个框交叠约 1/3。
- **配色**：黑色背景（纯黑 `#0C0C0C` 小尺寸 / 渐变 `#161616→#080808` 大尺寸）、
  白色 `#FFFFFF` 前景、蓝色 `#4A9EFF` 投影。

调整位置时只需改 `draw_glyph` 里两个 `draw_display` 的归一化坐标
（`x0, y0, x1, y1` 是屏幕框，`base_y` 是底座高度）。

脚本会输出多套资源，**分别按目标尺寸绘制而不是简单缩小**，这样小尺寸才不糊：

| 文件 | 用途 |
|---|---|
| `Assets/app.ico` | exe 图标（16/24/32/48/64/128/256 七个尺寸） |
| `Assets/app-title.png` | 标题栏 22px，按 22px 直接绘制 |
| `Assets/app-24.png` / `app-32.png` | 小尺寸显示场景（任务栏缩略图等） |
| `Assets/app-64.png` / `app-256.png` | 窗口 `Window.Icon`、文档配图 |

小尺寸版单独走 `small=True` 分支：线条更粗、偏移更小，因为直接缩小 256px
母版会在 20px 左右糊成一团。

exe 图标来自 csproj 的 `<ApplicationIcon>Assets\app.ico</ApplicationIcon>`；
窗口自己（标题栏、Alt+Tab）还要在 `MainWindow` 里单独设 `Window.Icon`
（`ApplyWindowIcon()` 从 pack URI 加载 256px 版本），否则显示默认白纸图标。

| 操作 | 效果 |
|---|---|
| 点左上角 **+** | 下拉列出所有在线设备 |
| 在下拉里选一台设备 | 新建标签并开始投屏 |
| 点标签 | 切换到该设备的画面 |
| 点标签上的 **✕** | 关闭标签，并清理设备端（停进程、删转发、删文件） |
| 设备重启 / 拔线 / 关机 | **标签自动关闭**（6 秒内没有成功通信就关，不等重启） |
| 点画面 | 触摸注入（等价手指点按、拖动） |
| 右键画面 | 从屏幕左缘向内滑（返回手势） |
| 滚轮 | 滚动 |
| PC 键盘 | 直接输入到设备（含 Shift/Ctrl/Alt 组合键） |

快捷键：

| 快捷键 | 效果 |
|---|---|
| `Ctrl+T` | 打开设备下拉（同点 +） |
| `Ctrl+W` | 关闭当前标签 |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | 下一个 / 上一个标签 |
| `Ctrl+1` … `Ctrl+9` | 跳到第 N 个标签 |
| `Ctrl+S` | 截图到「图片\ohscrcpy」 |
| `Esc` | 关闭窗口（`--keep-esc` 可改为发给设备） |

## 为什么不用 Media Foundation

最初方案是用系统自带的 Media Foundation 解码 H.264（零依赖、硬件加速）。实测在
**Windows 11 企业版 LTSC** 上不可行：

| 验证项 | 结果 |
|---|---|
| `MFTEnumEx` 枚举 VIDEO_DECODER 类别 | ✅ 列出了 `Microsoft H264 Video Decoder MFT` |
| 激活该 MFT + `SetInputType` | ❌ 一律 `0x80004001`（E_NOTIMPL） |
| SourceReader 读 mp4 | ✅ 能读出 H.264 压缩帧 |
| 请求任何解码输出（NV12/RGB32） | ❌ 一律 `0x80070057` |
| 同一段流用 ffmpeg 解码 | ✅ 全部正常 |

根因是 LTSC 版的解码器 MFT 是非功能代理对象。这个限制会跟着程序走（用户换台
LTSC 机器就坏），所以改用 ffmpeg 进程解码：兼容性最好，且 ffmpeg 自己做
`-hwaccel auto` 硬件加速协商（本机实测成功用上 dxva2）。

## 架构

```
每个标签页 = 一个 CastSession
┌──────────────────────────────────────────────────────────────┐
│ CastSession                                                   │
│   ├ DeviceSession   hdc 自动化：推二进制/端口槽/虚拟屏 UI 补齐 │
│   ├ CtrlClient      控制通道：触摸/按键注入                    │
│   ├ VideoReceiver   TCP 收帧、断线重连、分辨率维护             │
│   ├ FfmpegDecoder   stdin 喂 NALU → stdout 收原始帧            │
│   └ FrameRenderer   NV12→BGRA、旋转、复用 WriteableBitmap      │
└──────────────────────────────────────────────────────────────┘
        ↕ 事件（PropertyChanged / BitmapChanged）
   CastView（画面 + 输入层 + 状态遮罩）
        ↕
   MainWindow（标签栏、+ 下拉、状态栏、键盘路由）
```

后台标签不占 CPU：渲染循环只画当前活动标签。

## 关键实现要点

### 线路协议（真机字节流验证）

**帧头是 29 字节**，与设备端 `server.cpp` 的 `NaluHeader` 结构体严格对应。

> 曾经误判为 25 字节（以为没有 rotation 字段），结果每帧少读 4 字节，
> 负载起始码 `00 00 00 01` 被吞进下一帧的帧头，从第二帧起整体错位 ——
> 表现为 `magic` 变成 `0xC8E34A68` 之类的随机值并无限重连。
> 用 `client/ohscrcpy` 发出的真实字节流核对后确认是 29 字节。

真机抓到的前 29 字节（`client/ohscrcpy`，1920×1080）：

```
43 53 48 4F | 00 | 17 62 A7 DC 3A 56 00 00 | 20 00 00 00
| 80 07 00 00 | 38 04 00 00 | 00 00 00 00
magic        flags  pts (int64)              size=32
width=1920                   height=1080    rotation=0
```

| 偏移 | 字段 | 类型 | 说明 |
|---|---|---|---|
| 0 | magic | uint32 | 固定 `0x4F485343`（"OHSC"） |
| 4 | flags | uint8 | bit0 = 关键帧 |
| 5 | pts | int64 | 时间戳（微秒） |
| 13 | size | int32 | NALU 字节数（含负载内的起始码） |
| 17 | width | int32 | 编码帧宽度 |
| 21 | height | int32 | 编码帧高度 |
| 25 | rotation | int32 | 画面相对正立方向的旋转角（0/90/180/270） |
| 29 | data | bytes | H.264 NALU（Annex-B） |

**rotation 用于转正画面**：设备端每帧下发这个字段，客户端优先用它；
只有帧头给 0（老版本二进制）时才退化为查询 `hidumper -s DisplayManagerService`。

控制消息：`0x01/0x02/0x03` 鼠标、`0x04` 滚轮、`0x11/0x12/0x13` 触摸、
`0x21/0x22` 按键。

**触摸（0x11/0x12/0x13）是主路径**：设备端把它映射为
`SOURCE_TYPE_TOUCHSCREEN` 的 DOWN/MOVE/UP，与真实手指操作等价，桌面图标、
列表滚动、长按菜单都能响应。鼠标系列走 `BUTTON_DOWN/UP`，部分系统版本上
桌面图标点不动，因此只用作后备。

### 三个 hdc 坑

1. **本地 TCP 端口是全局的**，不按设备隔离。第二台设备再用 `tcp:8554` 会直接
   失败（`[Fail]TCP Port listen failed`）。本实现按设备 ID 的 CRC32 分配端口槽
   （视频/控制成对），最多 40 个槽位。
2. **`hdc fport rm` 必须拆成两个参数**：`rm tcp:8554 localabstract:xxx`。
   传成一个带空格的字符串只会得到 `ruler is not exist`，规则实际没删掉 ——
   这就是「切设备后还是上一台画面」的根因。
3. **僵尸转发规则**：`fport ls` 里列着规则，但本地 `127.0.0.1:port` 根本不监听
   （hdc server 和设备侧断开后留下的）。直接「复用」会导致视频连接被拒或连上就读到
   EOF。本实现用「本地端口能否连上」作为判据，不可用就删掉重建。

### 虚拟屏设备的 UI 补齐

无屏设备上虚拟屏是后加的，SystemUI / 桌面都比它先启动：

- **SystemUI**：开机时 `NavBarConfiguration` 取不到默认屏 → 窗口按 0x0 创建，
  之后只监听 `display.on('change')`，而虚拟屏是 `add` 事件，永不重排。
  重启 SystemUI 让它按真实分辨率重建。
- **桌面**：`DisplayManager.createMainWindow()` 特意跳过默认屏，虚拟屏建好后
  桌面不会在上面建主窗口，只剩一张壁纸。需要 `aa force-stop` 重启桌面。
- **解锁**：SystemUI 起来后 keyguard 才真正生效，会盖住桌面，需要上滑解锁。

判断锁屏状态**不要**用 WMS dump 里的 `ScreenLockWindow`（熄屏未锁时也会留在
窗口列表里），以 `ScreenlockService` 的 `screenLocked` 字段为准。

### ffmpeg 参数：不要加 `-fflags nobuffer`**这是个会让人黑屏且极难自查的坑。**

`nobuffer` 让 ffmpeg 完全不缓冲输入，于是在 SPS/PPS 还没进到解码器时就开始
解析 slice，日志刷屏：

```
[h264 @ ...] non-existing PPS 1 referenced
[h264 @ ...] decode_slice_header error
[h264 @ ...] no frame!
Error while decoding stream #0:0: Invalid data found when processing input
```

结果**一帧都出不来**（实测 shihuan：输出 0 字节，界面全黑）。

根因与设备端的分帧方式有关：`server.cpp` 把缓存的 SPS/PPS 作为**独立的一帧**
先推一次，`flags` 还不是关键帧；真正的 IDR 在下一帧。`nobuffer` 会把这个
「参数集帧」丢掉。

注意这个坑**和 ffmpeg 是完整版还是精简版无关** —— 两个版本都会失败。
偶尔能跑起来只是因为某些设备的第一帧恰好是 SPS+PPS+IDR 打包在一起。

低延迟不靠 `nobuffer`：读取侧本来就只保留最新帧、旧帧直接丢弃，
这才是延迟控制的关键。`probesize` 保持小值（512）让 ffmpeg 尽快开始输出即可。

真机验证（修复后，三台设备各取 30 帧真实码流）：

| 设备 | 编码分辨率 | 解码结果 |
|---|---|---|
| shihuan | 1920×1080 | 29 帧，无错误 |
| nantiandev1 | 1200×1920 | 29 帧，无错误 |
| 10.0.91.202:55555 | 1920×1080 | 29 帧，无错误 |

（29 而非 30：首帧是 SPS/PPS 参数集，不产生画面，属正常）

### 屏幕方向与黑边（重要）

方向**优先用帧头的 rotation 字段**（设备端每帧下发）。只有帧头给 0（老版本
二进制）时才退化为查询 `hidumper -s DisplayManagerService`。

但 DMS 的 `Rotation` 字段**不能直接当作「画面需要转多少度」**，实测两台设备的表现完全不同：

| 设备 | 屏幕 | Rotation | 编码帧 | 实际需要的处理 |
|---|---|---|---|---|
| com3k3321280036 | 1920×1080 | 0 | 1920×1080 | 不转，画面已正立 |
| nantiandev1 | 1920×1200 | 3 (270°) | 1920×1200 | **逆时针 90°**（顺时针 270°）|

nantiandev1 的特殊之处：编码帧是 1920×1200 的横画布，但真实内容只占中间
**748×1198** 的竖条（两侧纯黑填充），且内容上下颠倒。直接整帧旋转会把黑边
一起转过去，画面看起来「缩成一小块」。

**处理顺序必须是「先裁黑边、再旋转」**：

1. 在原始帧坐标系里检测连续纯黑的边（`LetterboxDetector`，扫描 NV12 的 Y 平面）
2. 裁出内容区 748×1198
3. 顺时针转 270° → 得到 1198×748 的正立画面

这套逻辑在 `FrameRenderer.Render` 里，`LetterboxDetector` 做黑边检测。
检测会缓存（尺寸不变就不重复扫），且黑边超过单边 45% 时放弃裁剪，
避免把画面本身就有的深色区域误裁掉。

> 坐标映射也必须用「裁剪+旋转后」的实际显示尺寸。用编码帧尺寸（1920×1200）
> 算点击位置会整体错位，所以 `CastSession.TryRender` 每帧校正
> `DeviceWidth/Height`。

### 渲染

- letterbox 等比缩放，**上限 1:1 不放大**（放大必然发虚）。
- 复用同一个 `WriteableBitmap` 原地覆写，避免每帧分配。
- Per-Monitor DPI Aware（`app.manifest` + `SetProcessDpiAwareness`），
  高分屏下按物理像素渲染。
- **窗口尺寸按 DPI 换算**。WPF 的 `Width/Height` 是逻辑像素，物理像素 =
  逻辑 × (DPI/96)。系统缩放 200% 时，1280×800 的屏幕只剩 640×400 逻辑像素可用；
  写死 1120 宽会让窗口变成物理 2240 宽（屏幕的 1.75 倍），右侧的窗口按钮被完全
  推到屏幕外 —— 表现为「最小化/最大化/关闭看不见」。所以启动时按
  `SystemParameters.WorkArea` 收敛并居中。

### 无边框窗口

`WindowStyle="None"` 会丢掉全部原生窗口行为，需要自己补。这里踩了两个坑：

**坑 1：四周出现一圈纯白 12px 边框**
`WindowStyle=None` 时 DWM 仍会保留一圈"不可见边框"（用于缩放热区），
当窗口背景是深色时它会合成成**纯白 (255,255,255)**。实测像素：

```
y=0..11  RGB=(255,255,255)   ← 白边，12 像素
y=12     RGB=(32,32,32)      ← 实际内容
```

光去掉 XAML 里的 `BorderThickness` 是没用的，那圈边框是 DWM 画的。正确解法：

1. `DwmExtendFrameIntoClientArea` 的 margins 全部设为 **-1**（"sheet of glass"），
   表示整个客户区交给 DWM 合成 —— 之前传的是 1，DWM 才会保留那圈边框
2. 拦截 **`WM_NCCALCSIZE`** 并返回 0，把非客户区压成 0，窗口没有系统标题栏和边框
3. 拦截 `WM_NCACTIVATE` 返回 1，防止激活/失活时重画标题栏

改完后再测像素：`y=0` 就是 `(31,31,31)` 标题栏色，白边彻底消失。

**坑 2：标题栏里放控件后窗口拖不动**

标题栏里要同时放标签、加号、窗口按钮，所以**不能**整个标题栏返回 `HTCAPTION`
（否则这些控件全部点不动）；但如果整个返回 `HTCLIENT`，窗口又完全拖不动。

解法是二者结合：`WM_NCHITTEST` 里对标题栏区域**先问宿主**该点是否落在交互控件上
（`IsInteractivePoint` 回调，遍历标题栏里的 Button 和标签做矩形命中），
落在控件上返回 `HTCLIENT` 放行给 WPF，落在空白处返回 `HTCAPTION` 交给系统拖动。
这样拖动、双击最大化、Aero Snap、贴边全部由 DWM 原生完成，控件也正常工作。

**其他需要补的原生行为：**

- **边缘缩放**：`WM_NCHITTEST` 返回 `HTLEFT`/`HTTOP`/`HTTOPLEFT` 等
- **最大化不盖任务栏**：`WM_GETMINMAXINFO` 按 `rcWork` 修正。注意用了
  `WM_NCCALCSIZE=0` 之后窗口没有边框，**不能**再补偿 frame 宽度，否则会溢出屏幕

**坑 3：Windows 10 上标题栏高度不对（Win11 正常）**

`WM_NCCALCSIZE` 直接 `return 0` 在 Win11 上看起来完美，但在 **Win10 上会真的
留出系统标题栏那段高度**，导致内容整体下移、标题栏和画面之间多出一截。

原因：返回 0 只是表示「用系统给的默认客户区矩形」，而那个矩形已经扣掉了标题栏。
Win11 的 DWM 对无边框窗口更宽容，掩盖了这个问题。

正确做法是在 `wParam != 0` 时手动把 `NCCALCSIZE_PARAMS.rgrc[0]` 改成整窗矩形
（用 `GetWindowRect` 拿），改完再返回 0 —— 这样两个系统上都正确。

```csharp
var ps = Marshal.PtrToStructure<NCCALCSIZE_PARAMS>(lParam);
if (GetWindowRect(hwnd, out var wr))
{
    ps.rgrc0.Left = wr.Left;  ps.rgrc0.Top = wr.Top;
    ps.rgrc0.Right = wr.Right; ps.rgrc0.Bottom = wr.Bottom;
}
Marshal.StructureToPtr(ps, lParam, false);
return IntPtr.Zero;
```

### 窗口尺寸与 16:9

窗口要「打开就正好 16:9 装满画面」，这里踩了两个坑：

1. **WPF 的 `Width/Height` 是窗口外框尺寸，不是客户区**。直接设成 16:9 会让
   画面区比 16:9 更扁（标题栏还要占 34px）。正确解法是解方程
   `Height = contentW * 9/16 + captionH`。

2. **改 `Width/Height` 会被无边框窗口的尺寸同步干扰**，实测设 364 却得到 353。
   最终方案是「量一次 → 修一次」迭代两轮，并且**同时**设置 WPF 属性（逻辑像素）
   和 `SetWindowPos`（物理像素），两者数值等价，避免互相覆盖。

3. **测量窗口尺寸时注意 DPI 虚拟化**。PowerShell 不是 DPI aware 进程，
   它调 `GetWindowRect` 拿到的是逻辑值（1187×707），而实际物理尺寸是
   2354×1404。验证时要用 `DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS)`
   或直接 `PrintWindow` 截图看像素尺寸。

### 输入

- 鼠标事件挂在**透明 Border**上而不是 Image —— Image 在 Source 为 null 或
  像素透明处不参与命中测试，事件挂上去会「点不动」。
- 键盘映射到 OHOS MMI KeyCode（2000+ 编号，与 Android 完全不同）。
  修饰键作为普通键走 DOWN/UP 序列，组合键才能生效。
- 切标签 / 窗口失焦时自动释放所有按下的键，避免设备端卡键。

### 设备下拉为什么用 Popup 不用 ContextMenu

ContextMenu 是独立弹出窗口，会抢键盘焦点，和「按键转发给设备」互相打架；
把 MenuItem 样式套到 Separator 上还会直接抛 `InvalidOperationException` 导致
菜单弹不出来。改用 `Popup` + 手工构建列表项，行为完全可控。

另外 `StaysOpen` 必须是 `True`：设 `False` 时，点击触发它的「+」按钮本身会被
判定为「点到外面」，Popup 立刻关闭 —— 表现就是「点了 + 什么都没出现」。

## 为什么是 60 MB（运行时构成）

**先说结论：这些体积里，自己的代码只有 0.26 MB，其余全是 .NET + WPF 运行时。**

实测构成（自包含目录版，未压缩 145 MB）：

| 组成 | 体积 | 说明 |
|---|---|---|
| `System.*` 运行时程序集 | 74.9 MB | .NET 基础类库 |
| WPF（Presentation*/WindowsBase） | 39.0 MB | 界面框架 |
| 原生运行时（clrjit/coreclr/hostfxr） | 10.5 MB | JIT、GC、宿主 |
| 其他 | 20.9 MB | 诊断、WinRT 互操作等 |
| **本项目代码** | **0.26 MB** | `OhScrcpyDesktop.dll`（188 KB） |

单文件 + Deflate 压缩后 ≈ **61 MB**（压缩率约 42%）。

### 为什么不能更小

1. **WPF 不支持裁剪**。`-p:PublishTrimmed=true` 直接报错：
   ```
   error NETSDK1168: 启用剪裁时，不支持或不推荐使用 WPF。
   ```
   这是 .NET 官方硬限制（WPF 大量使用反射，裁剪会切掉运行时需要的类型）。
   对比：同样空的 WinForms 程序自包含单文件是 **52 MB**，WPF 是 61 MB ——
   也就是说换成 WinForms 也只省 9 MB，量级不变。

2. **裁剪属性对 WPF 基本无效**。试过 `InvariantGlobalization`、
   `EventSourceSupport=false`、`UseSystemResourceKeys` 等一整套，体积反而从
   61 MB 涨到 64 MB（部分选项会改变资源打包方式）。

3. **不能去掉 `IncludeAllContentForSelfExtract`**。删掉后体积几乎不变，但启动
   直接崩溃（WPF 找不到 `DirectWriteForwarder.dll`）。这是 WPF 单文件的必需项。

## 为什么是 65 MB（以及为什么这么小）

**结论：一个单文件 exe，目标机器什么都不用装。** 66 MB 里绝大部分是 .NET 运行时和 WPF。

### 体积构成

| 部分 | 大小 | 说明 |
|---|---|---|
| .NET 自包含运行时 | ~60 MB | System.* + WPF + 原生运行时，压完约 60 MB |
| **ffmpeg（精简构建）** | **3.6 MB** | 只含 h264 解码器 + 硬解 + swscale，见下 |
| 设备端 riscv64 二进制 | 0.08 MB | 运行时推送到设备 |
| 本工程代码 | 0.35 MB | 30 个源文件 |
| 图标 | 0.03 MB | 多尺寸 ico + png |

### ffmpeg 为什么要自己裁剪编译

官方发布的 ffmpeg.exe 是 **111 MB 全量构建** —— 290 个解码器、119 个编码器、
533 个滤镜。而本项目只需要「h264 解码 + rawvideo 输出」，其余全部用不到。

用 `build-minimal-ffmpeg.sh` 裁剪后：**111 MB → 3.6 MB**（降到 3.2%），
而且**解码性能比完整版还略好**（单线程 271 vs 246 fps，裁剪后代码更紧凑）。

```bash
# 需要 MSYS2 UCRT64 环境
pacman -S mingw-w64-ucrt-x86_64-clang make nasm
bash desktop/build-minimal-ffmpeg.sh
# 产物：desktop/Assets/ffmpeg.exe
```

裁剪的关键选择（每一条都是踩过坑的）：

- `--disable-everything` 先全关，再逐个打开 `h264` 解码器、`h264` demuxer/parser、
  `rawvideo` 输出、`file`/`pipe` 协议 —— 就这些。

- **必须启用 `--enable-swscale --enable-avfilter --enable-filter=scale`**。

  硬件解码（dxva2/d3d11va）的输出在 GPU 显存里，格式是 `dxva2_vld` /
  `d3d11va`。要求输出 CPU 内存格式（`yuv420p`）就必须经 swscale 回读。
  砍掉 swscale 会导致**硬解完全用不了，全程软解** —— 现象是画面明显卡顿，
  而日志里一切"正常"，极难排查。

- **不要 `--disable-asm`，并且用 clang 而不是 gcc 编译**。

  砍掉 SIMD 后单线程 1080p 解码从 236 fps 掉到 134 fps（慢 43%）。
  但 GCC 16 编译 ffmpeg 6.0 的 `h264dec.c` 会生成非法的 `shrl $-16`
  （移位量为负）—— `operand type mismatch for 'shr'`，这是 GCC 的代码生成
  bug，换 `-O1` / `-fno-strict-overflow` 都绕不过。改用 clang 即可正常编译。

- `--enable-hwaccel=h264_dxva2 --enable-hwaccel=h264_d3d11va`
  必须显式打开，`--disable-everything` 会把硬解一起关掉。

### 硬件加速：固定用 dxva2

实测（同一段 1080p 码流）：

| 参数 | 结果 |
|---|---|
| 不加 `-hwaccel` | 纯软解，卡顿 |
| `-hwaccel auto` | 能生效，但选择不稳定 |
| **`-hwaccel dxva2`** | **`dxva2_vld` + `Using D3D9Ex device`，稳定 ✓** |
| `-hwaccel d3d11va` | `pix_fmt` 仍是 `yuv420p`，**静默回退软解** ✗ |

`d3d11va` 更现代，但在部分驱动上不可用时**不报任何错**，只是悄悄变慢。
所以固定用 `dxva2`（Win7 起就有，兼容性最好）。硬解真的不可用时，
`ReportHardwareStatus()` 会在启动后把「当前是软件解码」写进日志并给出原因。

### 与 Python 版的差异

### 为什么不能再小

1. **.NET 运行时占大头**，约 60 MB，动不了。
2. **不能用裁剪（trimming）**：WPF 不支持，`NETSDK1168` 直接报错。
3. **不能去掉 `IncludeAllContentForSelfExtract`**。删掉后体积几乎不变，但启动
   直接崩溃（WPF 找不到 `DirectWriteForwarder.dll`）。这是 WPF 单文件的必需项。

> 历史记录：最初内嵌的是官方 111 MB 全量 ffmpeg，产物 106 MB。换成裁剪版后
> 降到 65 MB，功能完全不变。

## 构建

### 一次性准备：生成精简 ffmpeg

`desktop/Assets/ffmpeg.exe` 是仓库自带的精简构建。**正常情况下不需要重新生成**
（已提交进仓库）。只有想升级 ffmpeg 版本或改裁剪选项时才需要：

```bash
# 需要 MSYS2 UCRT64 环境
pacman -S mingw-w64-ucrt-x86_64-gcc make nasm
bash desktop/build-minimal-ffmpeg.sh
```

脚本会下载 ffmpeg 源码、裁剪编译、校验，最后输出 `desktop/Assets/ffmpeg.exe`
（约 2.5 MB，只含 h264 解码器）。详见上面「ffmpeg 为什么要自己裁剪编译」。

### 编译客户端

在仓库根目录执行（`desktop\build.ps1` 会自动找 SDK，依次尝试
`-DotnetRoot` 参数、`$env:DOTNET_ROOT`、PATH、`C:\Program Files\dotnet`）：

```powershell
# 标准构建（内嵌仓库自带的精简 ffmpeg）
powershell -ExecutionPolicy Bypass -File desktop\build.ps1

# 不内嵌 ffmpeg（产物约 63 MB，目标机器需自备 ffmpeg）
powershell -ExecutionPolicy Bypass -File desktop\build.ps1 -NoFfmpeg

# 用指定的 ffmpeg（比如想换成完整版调试）
powershell -ExecutionPolicy Bypass -File desktop\build.ps1 -FfmpegPath C:\tools\ffmpeg.exe

# 保留 obj/bin 中间产物，便于排查编译问题
powershell -ExecutionPolicy Bypass -File desktop\build.ps1 -KeepBuild
```

脚本会打印内嵌情况，并在产物上做反射校验（确认设备端二进制和 ffmpeg 真的进了包）。

产物 `dist\OhScrcpyDesktop.exe`（约 65 MB）内嵌了：.NET 运行时、精简 ffmpeg、
设备端 riscv64 二进制 —— 拷走一个文件就能投屏。

## 可选参数（一般用不到）

```
-v, --verbose          详细日志（含每帧/每条 hdc 命令）
    --log <file>       日志写到指定文件（默认已是 exe 同目录 ohscrcpy.log）
    --log-dir <dir>    日志写到指定目录
    --no-log           关闭文件日志
    --server-args <s>  追加设备端编码参数，如 "-b 20000000 -i 500"
    --decode-threads <n>
                       ffmpeg 解码线程数（默认 1）
    --no-ui-restart    虚拟屏设备上也【不】自动重启 SystemUI/桌面
    --hdc <path>       指定 hdc 路径（默认走 PATH）
    --server-bin <p>   指定设备端二进制（默认用内嵌资源）
    --keep-esc         把 Esc 发给设备
-h, --help             帮助
```

## 日志

**默认开启，写在程序同目录的 `ohscrcpy.log`。** 不需要任何参数。

这是刻意的默认：用户遇到「打不开 / 黑屏 / 闪退」时，往往没法复现、
也不知道要加什么参数。日志默认就落盘，出问题直接把这个文件发出来即可。

```
（程序目录）/
├── OhScrcpyDesktop.exe
└── ohscrcpy.log        ← 自动生成
```

日志格式：

```
===== ohscrcpy v1.0.0 · 2026-12-04 11:33:31 · Microsoft Windows NT 10.0.26100.0 · C:\...\OhScrcpyDesktop.exe =====
11:33:31.328 [I] [app] 启动，参数 0 个
11:33:31.330 [I] [app] 日志文件: C:\...\ohscrcpy.log
11:33:32.035 [I] [app] 主窗口已显示
```

设计要点：

- **追加而不是覆盖**。保留历史，方便对比「上次正常、这次不行」。
  每次启动写一行 `=====` 分隔头（版本 / 时间 / 系统 / exe 路径）。
- **exe 目录不可写时自动回退**（装在 Program Files、只读介质）到
  `%LOCALAPPDATA%\ohscrcpy\ohscrcpy.log`，并在日志里说明原因。
- **日志系统自身失败不影响主程序**。写不进去就只留内存 + 控制台。
- **`-v` 才记录 Debug 级**（每帧、每条 hdc 命令）。默认记 Info 及以上，
  文件不会无限膨胀。

### 会记录哪些「打开失败」

这些以前都是静默失败或者只弹一个没有上下文的框，现在全部进日志（带堆栈）：

| 场景 | 以前 | 现在 |
|---|---|---|
| 命令行参数写错 | 只弹框 | 日志 + 堆栈 + 提示日志位置 |
| 主窗口创建失败（缺资源/XAML） | 弹框后退出 | 日志 + 堆栈 |
| 后台线程崩了（接收/解码） | **画面定格，无任何提示** | 日志 + 弹框 |
| 未观察的任务异常 | 静默 | 日志 |
| 致命错误退出 | 无记录 | 日志 + 堆栈 |

### 设备断开后自动关闭投屏

设备**重启、拔线、断电**之后，标签页会自动关掉，不会留一张定格的旧画面。

为什么必须显式处理：链路各部分的失败都是「安静的」——

| 组件 | 设备消失后的行为 |
|---|---|
| `VideoReceiver` | 每 3 秒无限重连，画面停在最后一帧 |
| `CtrlClient` | 首次发送失败就把自己置成 closed，之后所有输入静默变成空操作 |
| `StartRotationPolling` | 查询异常被吞成 Debug 日志 |

三者叠加的结果是**界面上完全看不出设备已经没了**，用户会以为投屏卡住或者程序坏了。

现在的做法（`Core/DeviceWatcher.cs`）：

- 每个会话起一个探测器，每 1 秒执行一次 `hdc -t <serial> shell echo ohscrcpy-ping`
  （单次探测超时 2 秒）。
- **超过 6 秒没有一次成功探测**就判定离线。设备重启后不等它回来，直接关标签。
- 判定离线后：取消 `_cts`（同时中断方向轮询）、停接收器、断开控制通道，
  然后通知窗口自动关闭标签。
- 视频接收线程遇到「连接被拒 / 主机不可达 / 超时」时**直接结束，不再重连** ——
  设备都没了，重连只会空转、刷日志、占端口。
- 全部标签都关掉时，标题栏提示「设备 xxx 已断开 · 点击 + 重新连接」，
  让用户知道标签是被系统关掉的，而不是自己点没的。
- hdc 自身不可用（找不到可执行文件）时**不判定离线**，因为那不是设备的问题；
  同时把计时基准挪到当前时刻，避免 hdc 恢复后第一次探测就误判。

**计时为什么按墙钟而不是按失败次数**：每个探测本身要花时间（设备不可达时会耗满
2 秒超时），所以「失败 3 次」不等于「过了 6 秒」。按次数计的做法实测会被拖成
18 秒才关标签。现在记录「最后一次探测成功的时刻」，超过 6 秒就判定，
与实际探测快慢无关。

判据为什么不用 `hdc list targets`：设备「还列着但已经不通」在重启过程中很常见，
`list targets` 依然会返回它，分不清死活。`shell echo` 要求真的往返一次。

探测器调用 hdc 时带 `quiet: true`，不写 `$ hdc ...` 的 Debug 行 ——
否则每 1 秒一条，两小时就是 7200 行噪音。

### 相关参数

```
    --log <file>       写到指定文件（覆盖默认位置）
    --log-dir <dir>    写到指定目录（文件名仍为 ohscrcpy.log）
    --no-log           关闭文件日志
-v, --verbose          记录 Debug 级（每帧/每条命令）
```

> 实现细节：`Program` 启动时先**缓冲**日志（不建文件），等参数解析完再决定
> 最终路径并一次性刷盘。否则用户加 `--no-log` / `--log-dir` 时，
> 默认位置会先留下一个多余的半截文件 —— 这个问题实测复现过。

> 另一个坑：单文件发布时 `AppContext.BaseDirectory` 指向**解压临时目录**
> （`%TEMP%\.net\...`），不是 exe 所在目录。所有「exe 同目录」的定位
> （日志、ffmpeg、设备端二进制）都必须用 `AppPaths.ExeDir`
> （基于 `Environment.ProcessPath`），否则文件会写进一个用户找不到的地方。

## 依赖

- **ffmpeg**：**已内嵌**，无需安装。想替换版本时放 exe 同目录或设 `OHSCRCPY_FFMPEG`。
- **hdc**：默认走 PATH，可用 `--hdc <path>` 指定。
- **.NET 运行时**：已内嵌（自包含发布），无需安装。

## 与 Python 版的差异

| | Python 版 | 本版 |
|---|---|---|
| 界面 | pygame 单窗口 | Windows Terminal 风格多标签 |
| 选设备 | `-t` 命令行参数 | 点「+」下拉选择 |
| 运行时 | Python + numpy + pygame | 无（自包含 exe） |
| 解码 | ffmpeg 子进程 | ffmpeg 子进程（相同策略） |
| 协议 | 29 字节头 | 29 字节头（相同） |
| 输入 | 鼠标事件 | **触摸事件**（更可靠） |
| 虚拟屏 UI 补齐 | ✅ | ✅ |
| 多设备端口隔离 | ✅ | ✅ |
| 僵尸转发规则自愈 | ❌ | ✅ |
| 多设备同时投屏 | 需开多个进程 | **一个窗口多个标签** |
