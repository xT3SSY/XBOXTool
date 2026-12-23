using System.Diagnostics;
using Windows.ApplicationModel.Store.Preview.InstallControl;

namespace XBOXTool.Core;

internal enum StoreAction { Install, Repair, Update, Probe }

internal static class StoreInstaller
{
    private static readonly TimeSpan Total = TimeSpan.FromMinutes(20), Stall = TimeSpan.FromMinutes(8);

    /// <returns>false solo se non c'erano aggiornamenti.</returns>
    public static async Task<bool> RunAsync(AppComponent app, StoreAction action, Action<string, double> progress, CancellationToken ct)
    {
        var mgr = new AppInstallManager();
        if (action == StoreAction.Probe) { _ = mgr.AppInstallItems.Count; return true; }

        // Un'installazione già attiva si segue; una ferma si annulla, altrimenti bloccherebbe quella nuova.
        foreach (var q in Queued(mgr, app))
        {
            if (IsActive(q.GetCurrentStatus().InstallState)) { await WaitAsync(q, app.Name, progress, ct); return true; }
            await CancelAsync(q, ct);
        }

        if (action == StoreAction.Update)
        {
            var item = await mgr.UpdateAppByPackageFamilyNameAsync(app.Family).AsTask(ct);
            if (item == null) return false;
            await WaitAsync(item, app.Name, progress, ct);
            return true;
        }
        var items = await mgr.StartProductInstallAsync(app.StoreId, "", "", "XBOXTool", action == StoreAction.Repair, false, "", null).AsTask(ct);
        if (items.Count == 0) throw new InvalidOperationException("Microsoft Store non ha avviato alcuna installazione");
        foreach (var i in items) await WaitAsync(i, app.Name, progress, ct);
        return true;
    }

    /// <summary>Annulla solo le operazioni del componente indicato, mai quelle di altre app.</summary>
    public static async Task CancelQueuedAsync(AppComponent app, CancellationToken ct)
    {
        foreach (var q in Queued(new AppInstallManager(), app)) await CancelAsync(q, ct);
    }

    public static bool HasQueued(AppComponent app) => Queued(new AppInstallManager(), app).Count > 0;

    private static List<AppInstallItem> Queued(AppInstallManager mgr, AppComponent app) => mgr.AppInstallItems
        .Where(i => string.Equals(i.ProductId, app.StoreId, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(i.PackageFamilyName, app.Family, StringComparison.OrdinalIgnoreCase))
        .Where(i => i.GetCurrentStatus().InstallState is not (AppInstallState.Completed or AppInstallState.Canceled)).ToList();

    private static async Task CancelAsync(AppInstallItem item, CancellationToken ct)
    {
        item.Cancel();
        for (var i = 0; i < 60; i++)
        {
            if (item.GetCurrentStatus().InstallState is AppInstallState.Canceled or AppInstallState.Completed) return;
            await Task.Delay(500, ct);
        }
        throw new TimeoutException("Microsoft Store non ha annullato il download in coda");
    }

    private static bool IsActive(AppInstallState s) => s is not (AppInstallState.Error or AppInstallState.Paused or AppInstallState.PausedLowBattery
        or AppInstallState.PausedWiFiRecommended or AppInstallState.PausedWiFiRequired or AppInstallState.Canceled or AppInstallState.Completed);

    private static async Task WaitAsync(AppInstallItem item, string name, Action<string, double> progress, CancellationToken ct)
    {
        var all = Stopwatch.StartNew();
        var idle = Stopwatch.StartNew();
        (AppInstallState, double) last = default;
        var resumed = false;
        while (true)
        {
            var s = item.GetCurrentStatus();
            if ((s.InstallState, s.PercentComplete) != last) { last = (s.InstallState, s.PercentComplete); idle.Restart(); }
            switch (s.InstallState)
            {
                case AppInstallState.Completed: return;
                case AppInstallState.Canceled: throw new InvalidOperationException($"Installazione di {name} annullata da Microsoft Store");
                case AppInstallState.Error: throw s.ErrorCode ?? new InvalidOperationException($"Installazione di {name} non riuscita");
                case AppInstallState.Paused or AppInstallState.PausedLowBattery or AppInstallState.PausedWiFiRecommended or AppInstallState.PausedWiFiRequired when !resumed:
                    resumed = true; item.Restart(); break;
            }
            progress($"{name}: {Label(s.InstallState)}", s.PercentComplete);
            if (all.Elapsed > Total || idle.Elapsed > Stall) throw new TimeoutException($"{name}: Microsoft Store è fermo da troppo tempo");
            await Task.Delay(1000, ct);
        }
    }

    private static string Label(AppInstallState s) => s switch
    {
        AppInstallState.Downloading => "download in corso",
        AppInstallState.Installing or AppInstallState.RestoringData => "installazione in corso",
        AppInstallState.AcquiringLicense => "verifica licenza",
        AppInstallState.Paused or AppInstallState.PausedLowBattery or AppInstallState.PausedWiFiRecommended or AppInstallState.PausedWiFiRequired => "in pausa",
        _ => "in attesa"
    };
}
