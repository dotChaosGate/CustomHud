using System.Runtime.InteropServices;

namespace PartyHud;

internal static partial class Input
{
    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vKey);

    // Physical buttons; both are checked because swapped buttons make the right one ImGui's drag button.
    public static bool MouseButtonHeld() => (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
}
