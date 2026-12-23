using Microsoft.Win32;

namespace XBOXTool.Core;

/// <summary>Ricorda quando è stata fatta l'ultima volta un'operazione che non va ripetuta entro 24 ore.</summary>
internal static class History
{
    private const string Key = @"Software\XBOXTool";

    public static bool Recent(string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetValue(name) is long t && IsRecent(t, DateTime.UtcNow);
    }

    // Una data nel futuro (orologio spostato) non deve bloccare per sempre.
    internal static bool IsRecent(long ticks, DateTime now) => now.Ticks - ticks is >= 0 and < TimeSpan.TicksPerDay;

    public static void Mark(string name)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        k.SetValue(name, DateTime.UtcNow.Ticks, RegistryValueKind.QWord);
    }
}
