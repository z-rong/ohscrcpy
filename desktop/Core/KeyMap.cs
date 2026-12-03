using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace OhScrcpyDesktop;

/// <summary>
/// 键位映射：WPF 的 <see cref="Key"/> → OpenHarmony MMI KeyCode。
///
/// 重要：OHOS MMI 的 KeyEvent::KeyCode 是 2000+ 编号
/// （frameworks/proxy/events/src/key_event.cpp），与 Android 风格键码完全不同
/// （旧映射 Enter=66 之类在这个平台上全部无效）。以下数值与 Python 客户端一致，
/// 均为已在真机验证过的取值。
/// </summary>
internal static class KeyMap
{
    // 修饰键（作为普通键走 DOWN/UP 序列，组合键才能生效）
    public const int ModShift = 2047;
    public const int ModCtrl = 2072;
    public const int ModAlt = 2045;

    // 修饰键位图：随每个键事件一起发送，设备侧据此产生正确字符
    public const int OhModShift = 1;
    public const int OhModCtrl = 2;
    public const int OhModAlt = 4;

    /// <summary>非字符键：WPF Key → OH KeyCode。</summary>
    public static readonly Dictionary<Key, int> Special = new()
    {
        [Key.Tab] = 2049,
        [Key.Enter] = 2054,
        [Key.Return] = 2054,
        [Key.Back] = 2055,
        [Key.Delete] = 2071,
        [Key.Space] = 2050,
        [Key.Up] = 2012,
        [Key.Down] = 2013,
        [Key.Left] = 2014,
        [Key.Right] = 2015,
        [Key.Home] = 2081,
        [Key.End] = 2082,
        [Key.PageUp] = 2068,
        [Key.PageDown] = 2069,
        [Key.Insert] = 2083,

        // 符号 / 标点：是否加 Shift 由 PC 修饰键状态决定
        [Key.Oem3] = 2056,        // `
        [Key.OemMinus] = 2057,    // -
        [Key.OemPlus] = 2058,     // =
        [Key.OemOpenBrackets] = 2059,  // [
        [Key.OemCloseBrackets] = 2060, // ]
        [Key.OemPipe] = 2061,     // backslash
        [Key.OemSemicolon] = 2062, // ;
        [Key.OemQuotes] = 2063,   // '
        [Key.OemComma] = 2043,    // ,
        [Key.OemPeriod] = 2044,   // .
        [Key.OemQuestion] = 2064, // /
    };

    static KeyMap()
    {
        // 小键盘数字按对应数字注入（NumPad0..NumPad9 在 WPF 里不保证连续，
        // 逐个显式映射更稳妥）
        var numPad = new[]
        {
            (Key.NumPad0, 2000), (Key.NumPad1, 2001), (Key.NumPad2, 2002),
            (Key.NumPad3, 2003), (Key.NumPad4, 2004), (Key.NumPad5, 2005),
            (Key.NumPad6, 2006), (Key.NumPad7, 2007), (Key.NumPad8, 2008),
            (Key.NumPad9, 2009)
        };
        foreach (var (k, code) in numPad) Special[k] = code;

        // F1~F12 在 WPF 里是连续的（Key.F1 == 90 ... Key.F12 == 101）
        var functionKeys = new[]
        {
            (Key.F1, 2090), (Key.F2, 2091), (Key.F3, 2092), (Key.F4, 2093),
            (Key.F5, 2094), (Key.F6, 2095), (Key.F7, 2096), (Key.F8, 2097),
            (Key.F9, 2098), (Key.F10, 2099), (Key.F11, 2100), (Key.F12, 2101)
        };
        foreach (var (k, code) in functionKeys) Special[k] = code;
    }

    /// <summary>确保静态构造函数已执行（Special 字典已填充）。</summary>
    public static void EnsureLoaded() => _ = Special.Count;

    public enum Mods { None = 0, Shift = 1, Ctrl = 2, Alt = 4 }

    /// <summary>
    /// 把 WPF 按键映射成 (OH KeyCode, 随事件携带的修饰键位图)。
    /// 无法映射的类型（纯修饰键、CapsLock 等）返回 null，调用方应改为同步修饰键状态。
    /// </summary>
    public static (int Code, int Mods)? Map(Key key, ModifierKeys modifiers, bool capsLock)
    {
        int baseMods = (modifiers.HasFlag(ModifierKeys.Shift) ? OhModShift : 0)
                     | (modifiers.HasFlag(ModifierKeys.Control) ? OhModCtrl : 0)
                     | (modifiers.HasFlag(ModifierKeys.Alt) ? OhModAlt : 0);

        if (Special.TryGetValue(key, out int special))
            return (special, baseMods);

        bool shift = modifiers.HasFlag(ModifierKeys.Shift);

        // 字母 A-Z：Shift 与 CapsLock 异或决定大小写（设备侧无 CapsLock 状态）
        if (key is >= Key.A and <= Key.Z)
        {
            int code = 2017 + (key - Key.A);
            int mods = ((shift != capsLock) ? OhModShift : 0) | (baseMods & ~OhModShift);
            return (code, mods);
        }

        // 数字 0-9（主键盘）
        if (key is >= Key.D0 and <= Key.D9)
            return (2000 + (key - Key.D0), baseMods);

        return null;
    }

    /// <summary>从修饰键状态算出需要设备按住的 OH 修饰键集合。</summary>
    public static HashSet<int> RequiredModifiers(ModifierKeys modifiers)
    {
        var set = new HashSet<int>();
        if (modifiers.HasFlag(ModifierKeys.Shift)) set.Add(ModShift);
        if (modifiers.HasFlag(ModifierKeys.Control)) set.Add(ModCtrl);
        if (modifiers.HasFlag(ModifierKeys.Alt)) set.Add(ModAlt);
        return set;
    }

    public static int ModsBitmap(ModifierKeys modifiers)
        => (modifiers.HasFlag(ModifierKeys.Shift) ? OhModShift : 0)
         | (modifiers.HasFlag(ModifierKeys.Control) ? OhModCtrl : 0)
         | (modifiers.HasFlag(ModifierKeys.Alt) ? OhModAlt : 0);
}
