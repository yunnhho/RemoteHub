using System.Runtime.InteropServices;
using RemoteHub.Protocol;

namespace RemoteHub.Console.Logic;

public static class KeyMapper
{
    public const int VkTab = 0x09, VkMenu = 0x12, VkControl = 0x11, VkLWin = 0x5B, VkShift = 0x10;

    private static readonly HashSet<int> Extended = new()
    {
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, // PgUp PgDn End Home arrows
        0x2D, 0x2E,                                      // Insert Delete
        0x5B, 0x5C, 0x5D,                                // LWin RWin Apps
        0x6F, 0x90, 0xA3, 0xA5, 0x2C,                    // Divide NumLock RCtrl RAlt PrtSc
    };

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    public static bool IsExtended(int vk) => Extended.Contains(vk);

    public static int ScanCode(int vk) => (int)MapVirtualKeyW((uint)vk, 0 /* MAPVK_VK_TO_VSC */);

    public static KeyEvent Make(int vk, bool down) =>
        new() { VirtualKey = vk, ScanCode = ScanCode(vk), Down = down, Extended = IsExtended(vk) };

    /// <summary>Win key tap.</summary>
    public static IReadOnlyList<KeyEvent> WinKey() => new[] { Make(VkLWin, true), Make(VkLWin, false) };

    /// <summary>Alt down, Tab tap, Alt up.</summary>
    public static IReadOnlyList<KeyEvent> AltTab() =>
        new[] { Make(VkMenu, true), Make(VkTab, true), Make(VkTab, false), Make(VkMenu, false) };

    public static MouseButton ToButton(int wpfButton) => wpfButton switch
    {
        0 => MouseButton.Left,
        1 => MouseButton.Middle,
        2 => MouseButton.Right,
        3 => MouseButton.X1,
        4 => MouseButton.X2,
        _ => MouseButton.None,
    };
}
