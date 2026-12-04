using System.Runtime.InteropServices;
using SE2Core;
using SE2MergedProjects;

namespace SE2LootAll.Game;

/// <summary>
/// The loot modifier key (default Shift, id "lootModifier"): held together with the game's own Use
/// key (F) = loot instead of open. Read with GetAsyncKeyState, only while the game window is in front.
/// </summary>
internal static class KeyPoller
{
    private static readonly int ModifierVk = ResolveModifier();

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    private static int ResolveModifier()
    {
        int vk = PluginKeys.GetVirtualKey("lootModifier", "Keyboard::Shift");
        if (vk <= 0) vk = 0x10; // VK_SHIFT
        Log.Write($"Loot modifier key: virtual-key 0x{vk:X2}.");
        return vk;
    }

    private static bool Focused()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    public static bool LootModifierHeld()
    {
        try { return Focused() && (GetAsyncKeyState(ModifierVk) & 0x8000) != 0; }
        catch { return false; }
    }
}
