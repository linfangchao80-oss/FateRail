using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace GenshinMulti;

/// <summary>
/// 原生键盘输入（user32!SendInput P/Invoke）。
/// </summary>
/// <remarks>
/// 2026-12-09 core 去 WinForms 化：Orchestrator 原先引用
/// <c>System.Windows.Forms.SendKeys.SendWait("%{F4}")</c> 只为发 Alt+F4 优雅关游戏，
/// 但 core 一旦 <c>UseWindowsForms=true</c> 就会拉上 WindowsDesktop 框架引用，
/// 让未来的 WinUI3 宿主（GenshinMulti.App）框架引用打架。改用 SendInput 直发
/// Alt down → F4 down → F4 up → Alt up，行为等价且不依赖任何 UI 框架。
/// </remarks>
public static class NativeInput
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_MENU = 0x12;   // Alt
    private const ushort VK_F4 = 0x73;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    /// <summary>
    /// 向当前前台窗口发送一次 Alt+F4（按下前短暂停顿让前台切换完成）。
    /// 成功返回 true；SendInput 未完整送达或抛异常返回 false（绝不抛出）。
    /// </summary>
    /// <param name="preDelayMs">按键前等待（让 SetForegroundWindow 类调用生效）。</param>
    /// <param name="keyHoldMs">按下与抬起之间的间隔（保证目标窗口收到完整击键）。</param>
    public static bool SendAltF4(int preDelayMs = 150, int keyHoldMs = 50)
    {
        try
        {
            if (preDelayMs > 0) Thread.Sleep(preDelayMs);

            var size = Marshal.SizeOf<INPUT>();
            var downAlt = Key(VK_MENU, KEYEVENTF_KEYUP * 0);
            var downF4 = Key(VK_F4, 0);
            var upF4 = Key(VK_F4, KEYEVENTF_KEYUP);
            var upAlt = Key(VK_MENU, KEYEVENTF_KEYUP);

            // 1) Alt 按下 + F4 按下
            var sent1 = SendInput(2, new[] { downAlt, downF4 }, size);
            if (keyHoldMs > 0) Thread.Sleep(keyHoldMs);
            // 2) F4 抬起 + Alt 抬起（KEYUP 顺序与按下相反）
            var sent2 = SendInput(2, new[] { upF4, upAlt }, size);

            return sent1 == 2 && sent2 == 2;
        }
        catch
        {
            return false;
        }
    }

    private static INPUT Key(ushort vk, uint flags) => new()
    {
        Type = INPUT_KEYBOARD,
        Union = new InputUnion
        {
            Keyboard = new KEYBDINPUT
            {
                Vk = vk,
                Scan = 0,
                Flags = flags,
                Time = 0,
                ExtraInfo = IntPtr.Zero,
            },
        },
    };
}
