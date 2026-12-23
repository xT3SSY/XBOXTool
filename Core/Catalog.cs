namespace XBOXTool.Core;

internal sealed record AppComponent(string Id, string Name, string Family, string StoreId);
internal sealed record SysService(string Name, string Label, int DefaultStart, bool Win10Only = false);

internal static class Catalog
{
    public static readonly AppComponent GamingServices = new("gs", "Gaming Services", "Microsoft.GamingServices_8wekyb3d8bbwe", "9MWPM2CQNLHN");

    // Gaming Services va per ultimo, come nello strumento originale.
    public static readonly AppComponent[] Apps =
    {
        new("app", "App Xbox", "Microsoft.GamingApp_8wekyb3d8bbwe", "9MV0B5HZVK9Z"),
        new("identity", "Xbox Identity Provider", "Microsoft.XboxIdentityProvider_8wekyb3d8bbwe", "9WZDNCRD1HKW"),
        new("bar", "Game Bar", "Microsoft.XboxGamingOverlay_8wekyb3d8bbwe", "9NZKPSTSNW4P"),
        new("tcui", "Esperienza Xbox Live nei giochi", "Microsoft.Xbox.TCUI_8wekyb3d8bbwe", "9NKNC0LD5NN6"),
        GamingServices,
    };

    public static readonly SysService[] Services =
    {
        new("wuauserv", "Windows Update", 3),
        new("DoSvc", "Ottimizzazione recapito", 2),
        new("netprofm", "Elenco reti", 3, true),
        new("nlasvc", "Riconoscimento reti", 2, true),
        new("InstallService", "Installazione Microsoft Store", 3),
        new("LicenseManager", "Gestione licenze", 3),
        new("ClipSvc", "Licenze client", 3),
        new("TokenBroker", "Account Web", 3),
    };

    public static readonly string[] GamingServiceNames = { "GamingServices", "GamingServicesNet", "gameflt" };

    public static readonly string[] LeftoverFiles =
    {
        "xgameruntime.dll", "gameconfighelper.dll", "gameplatformservices.dll", "xgamecontrol.exe",
        "xgamehelper.exe", "gamingtcuihelpers.dll", "gamelaunchhelper.dll"
    };

    public const string WuPolicy = @"Software\Policies\Microsoft\Windows\WindowsUpdate";
    public static readonly string[] WuPolicyValues =
    {
        "DoNotConnectToWindowsUpdateInternetLocations", "DisableWindowsUpdateAccess",
        "WUServer", "WUStatusServer", "UpdateServiceUrlAlternate"
    };
}
