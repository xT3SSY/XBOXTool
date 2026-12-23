using System.Runtime.InteropServices;
using Windows.ApplicationModel.Store.Preview.InstallControl;
using Windows.Management.Deployment;

namespace XBOXTool.Core;

public enum Health { Ok, Warning, Error }

public sealed record CheckResult(string Id, string Name, Health Health, string Detail);

internal static class Diagnostics
{
    public static List<CheckResult> Run(Action<string> log, CancellationToken ct)
    {
        var list = new List<CheckResult>();
        void Check(string id, string name, Func<(Health, string)> f)
        {
            ct.ThrowIfCancellationRequested();
            CheckResult r;
            try { var (h, d) = f(); r = new(id, name, h, d); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { r = new(id, name, Health.Warning, $"Controllo non riuscito (0x{ex.HResult:X8})"); log($"{name}: {ex.Message}"); }
            list.Add(r);
            log($"{name}: {r.Detail}");
        }

        foreach (var app in Catalog.Apps)
            Check(app.Id, app.Name, () => app == Catalog.GamingServices ? GamingServices() : App(app));

        Check("auth", "Accesso Xbox Live", () => Sys.Service("XblAuthManager") switch
        {
            SvcState.Missing => (Health.Error, "Servizio mancante"),
            SvcState.Disabled => (Health.Error, "Servizio disabilitato"),
            _ => (Health.Ok, "Pronto")
        });
        Check("services", "Servizi di Windows", () =>
        {
            var bad = BrokenServices().Select(s => s.Label).ToList();
            return bad.Count == 0 ? (Health.Ok, "Tutti disponibili") : (Health.Error, "Da ripristinare: " + string.Join(", ", bad));
        });
        Check("store", "Microsoft Store", () =>
        {
            try { _ = new AppInstallManager().AppInstallItems.Count; return (Health.Ok, "Installazioni disponibili"); }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or TypeLoadException)
            { return (Health.Error, $"Non risponde (0x{ex.HResult:X8})"); }
        });
        Check("repo", "Archivio delle app", () => RepositoryCorrupted() ? (Health.Error, "Database delle app danneggiato") : (Health.Ok, "Integro"));
        Check("policy", "Criteri di Windows Update", () =>
        {
            var n = ActivePolicies().Count;
            return n == 0 ? (Health.Ok, "Nessun blocco") : (Health.Warning, n == 1 ? "1 criterio può bloccare i download" : $"{n} criteri possono bloccare i download");
        });
        return list;
    }

    public static Windows.ApplicationModel.Package? Find(string family) =>
        new PackageManager().FindPackagesForUser("", family).OrderByDescending(p => Ver(p)).FirstOrDefault();

    public static Version Ver(Windows.ApplicationModel.Package p)
    { var v = p.Id.Version; return new(v.Major, v.Minor, v.Build, v.Revision); }

    public static bool IsHealthy(AppComponent app) => (app == Catalog.GamingServices ? GamingServices() : App(app)).Item1 == Health.Ok;

    private static (Health, string) App(AppComponent app)
    {
        var p = Find(app.Family);
        if (p == null) return (Health.Error, "Non installato");
        return p.Status.VerifyIsOK() ? (Health.Ok, $"Versione {Ver(p)}") : (Health.Error, "Installazione danneggiata");
    }

    private static (Health, string) GamingServices()
    {
        var basic = App(Catalog.GamingServices);
        if (basic.Item1 != Health.Ok) return basic;
        foreach (var name in Catalog.GamingServiceNames.Append("xvdd"))
        {
            var s = Sys.Service(name);
            if (s == SvcState.Missing) return (Health.Error, $"Servizio {name} mancante");
            if (s == SvcState.Disabled) return (Health.Error, $"Servizio {name} disabilitato");
            if (s != SvcState.Running)
                return (Health.Error, StartupFailure() is { } f ? $"Non riesce ad avviarsi (0x{f.Hr:X8}, {f.Count} tentativi)" : $"Servizio {name} non in esecuzione");
        }
        var hr = GamingProbe.Run();
        return hr == 0 ? basic : (Health.Error, $"In esecuzione ma non risponde (0x{hr:X8})");
    }

    /// <summary>Errore di avvio che Gaming Services registra da sé; null se non ce n'è.</summary>
    public static (int Hr, int Count)? StartupFailure() =>
        Sys.Value(@"SOFTWARE\Microsoft\GamingServices", "StartupFailureHr") is int hr && hr < 0
            ? (hr, Sys.Value(@"SOFTWARE\Microsoft\GamingServices", "StartupFailureCount") as int? ?? 0) : null;

    public static List<SysService> BrokenServices() => Catalog.Services
        .Where(s => !s.Win10Only || Sys.Build < 22000)
        .Where(s => Sys.Service(s.Name) is SvcState.Missing or SvcState.Disabled).ToList();

    public static bool RepositoryCorrupted()
    {
        try
        {
            _ = new PackageManager().FindPackagesForUser("", "Microsoft.VCLibs.140.00.UWPDesktop",
                "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US").Count();
            return false;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (Exception ex) { return (uint)ex.HResult is not (0x80070490 or 0x87AF000B); }
    }

    /// <summary>Solo i valori che bloccano davvero: un criterio a 0 non è un problema.</summary>
    public static List<string> ActivePolicies()
    {
        var l = Catalog.WuPolicyValues.Where(v => Sys.Value(Catalog.WuPolicy, v) switch
        { null => false, int i => i != 0, string s => s.Length > 0, _ => true }).ToList();
        if (Sys.Value(Catalog.WuPolicy + @"\AU", "UseWUServer") is int u && u != 0) l.Add("UseWUServer");
        return l;
    }
}
