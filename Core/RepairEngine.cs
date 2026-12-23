using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace XBOXTool.Core;

public sealed record Outcome(bool Success, bool Reboot, string Message);

internal sealed class RepairEngine
{
    public required Action<string> Log { get => _log; init => _log = s => { lock (_lines) _lines.Add($"{DateTime.Now:HH:mm:ss}  {s}"); value(s); }; }
    public required Action<string, double> Progress { get; init; }          // -1 = durata non nota
    public required Func<string, string, Task<bool>> Ask { get; init; }
    public bool Simulate { get; init; }

    private readonly List<string> _failures = new();
    private readonly HashSet<string> _fresh = new();   // installati ora: non serve cercare aggiornamenti
    private readonly Action<string> _log = _ => { };
    private readonly List<string> _lines = new();
    private readonly Traces _traces = new();
    private (uint Hr, string Step)? _error;            // primo errore, per la segnalazione
    private bool _storeDown;
    private bool _reboot;

    // Aggiornamenti che falliscono così si risolvono solo reinstallando Gaming Services.
    private static readonly HashSet<uint> NeedsReinstall = new() { 0x80073D26, 0x80073D27, 0x80070002, 0x80073D25 };
    private static readonly HashSet<uint> StoreDown = new() { 0x8007042E, 0x87E60002, 0x800706BA };
    private string? _backup;
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(60);

    public static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "XBOXTool");

    // ---------- azioni ----------

    public async Task<Outcome> RepairAsync(IReadOnlyList<CheckResult> state, CancellationToken ct)
    {
        bool Bad(string id) => state.Any(c => c.Id == id && c.Health == Health.Error);

        await Step("Verifica dei servizi di Windows", () => FixServicesAsync(ct));
        if (Bad("repo")) await Step("Riparazione dell'archivio delle app", FixRepositoryAsync);
        if (state.Any(c => c.Id == "policy" && c.Health != Health.Ok)) await Step("Criteri di Windows Update", () => FixPoliciesAsync(ct));
        if (Bad("store")) await Step("Ripristino di Microsoft Store", () => ResetStoreCoreAsync(ct));
        if (Bad("auth")) await Step("Ripristino dell'accesso Xbox Live", () => EnableServiceAsync("XblAuthManager", "demand", ct));

        // Servizi o database modificati: senza riavvio le installazioni fallirebbero.
        if (_reboot) return Finish("");

        foreach (var app in Catalog.Apps.Where(a => a != Catalog.GamingServices && Bad(a.Id)).TakeWhile(_ => !_storeDown))
            await Step($"Riparazione di {app.Name}", () => InstallAppAsync(app, ct));
        if (Bad("gs")) await Step("Riparazione di Gaming Services", () => FixGamingServicesAsync(ct));
        if (_reboot) return Finish("");

        // Come l'originale, dopo la riparazione si cercano gli aggiornamenti dei componenti presenti.
        await UpdateAllAsync(false, ct);
        return Finish("Riparazione completata. Prova di nuovo ad avviare il gioco.");
    }

    public async Task<Outcome> UpdateAsync(CancellationToken ct)
    {
        await UpdateAllAsync(true, ct);
        return Finish("Tutti i componenti sono aggiornati.");
    }

    /// <param name="always">false: salta i componenti già controllati nelle ultime 24 ore, come l'originale.</param>
    private async Task UpdateAllAsync(bool always, CancellationToken ct)
    {
        if (_storeDown) { Log("Microsoft Store non risponde: aggiornamenti non controllati"); return; }
        foreach (var app in Catalog.Apps.Where(a => !_fresh.Contains(a.Id)).TakeWhile(_ => !_storeDown && !_reboot))
            await Step($"Aggiornamento di {app.Name}", async () =>
            {
                if (Diagnostics.Find(app.Family) == null) { Log($"{app.Name} non è installato: usa Ripara"); return; }
                if (!always && !Simulate && History.Recent("Aggiornamento_" + app.Id) && !StoreInstaller.HasQueued(app)) { Log($"{app.Name}: aggiornamenti già controllati nelle ultime 24 ore"); return; }
                var updated = false;
                await Do($"Cerca e installa aggiornamenti di {app.Name}", async () =>
                {
                    try
                    {
                        updated = await StoreAsync(app, StoreAction.Update, ct);
                        History.Mark("Aggiornamento_" + app.Id);
                        Log(updated ? $"{app.Name} aggiornato" : $"{app.Name} è già aggiornato");
                    }
                    catch (Exception ex) when (app == Catalog.GamingServices && NeedsReinstall.Contains((uint)ex.HResult))
                    {
                        Log($"L'installazione di Gaming Services è danneggiata (0x{ex.HResult:X8}): la reinstallo automaticamente");
                        await ReinstallCoreAsync(ct);
                    }
                    // Lo stesso pacchetto è già presente: conta solo che funzioni.
                    catch (Exception ex) when ((uint)ex.HResult == 0x80073CFB && Diagnostics.IsHealthy(app)) { Log($"{app.Name} è già installato e funziona"); }
                });
                if (updated && app == Catalog.GamingServices && !await WaitHealthyAsync(ct)) await FixGamingServicesAsync(ct);
            });
    }

    public async Task<Outcome> ReinstallAsync(CancellationToken ct)
    {
        await Step("Reinstallazione di Gaming Services", () => ReinstallCoreAsync(ct));
        return Finish("Gaming Services è stato reinstallato.");
    }

    public async Task<Outcome> ResetStoreAsync(CancellationToken ct)
    {
        await Step("Ripristino di Microsoft Store", () => ResetStoreCoreAsync(ct));
        return Finish("Microsoft Store è stato ripristinato.");
    }

    public async Task<Outcome> UnlockUpdatesAsync(CancellationToken ct)
    {
        if (Diagnostics.ActivePolicies().Count == 0) return new(true, false, "Nessun criterio blocca Windows Update: non c'è nulla da cambiare.");
        await Step("Criteri di Windows Update", () => FixPoliciesAsync(ct));
        return Finish("Operazione completata.");
    }

    /// <summary>Esegue un'operazione registrando le tracce; se fallisce propone di segnalarlo a Microsoft.</summary>
    public async Task<Outcome> TracedAsync(Func<Task<Outcome>> action, CancellationToken ct)
    {
        await Try("Registra le tracce delle installazioni", () => TraceAsync("Installazioni", Traces.Apps), false);
        await Try("Registra le tracce dei servizi", () => TraceAsync("Servizi", Traces.Services), false);
        var before = InstalledApps();
        Outcome result;
        try { result = await action(); }
        finally { await Try("Chiudi le tracce", _traces.StopAsync, false); }
        if (Simulate) Log("[Simulazione] In caso di errore chiederebbe se inviare una segnalazione a Microsoft");
        else if (!result.Success && _error is { } e && ErrorReport.ShouldReport(e.Hr))
            await Try("Prepara la segnalazione", () => ReportAsync(e.Hr, e.Step, before, ct), false);
        return result;
    }

    private async Task TraceAsync(string name, string[] providers)
    {
        var denied = await _traces.StartAsync(name, providers);
        if (denied > 0) Log($"Traccia {name}: {denied} origini su {providers.Length} non consentite da Windows");
    }

    private static string InstalledApps() => string.Join(",", Catalog.Apps.Where(a => Diagnostics.Find(a.Family) != null).Select(a => a.Id));

    public const string ReportText =
        "XBOXTool può inviare a Microsoft, tramite la Segnalazione errori di Windows, il codice dell'errore e i log raccolti ora: eventi, tracce, chiavi di registro dei componenti Xbox ed elenco delle app installate. " +
        "Se lo Store è bloccato può includere anche un estratto della memoria dei servizi coinvolti.\n\n" +
        "I log possono contenere il nome utente e altri dati personali. Se scegli No non viene inviato nulla.";

    private async Task ReportAsync(uint hr, string step, string before, CancellationToken ct)
    {
        if (!await Ask("Segnalare l'errore a Microsoft?", ReportText)) { Log("Segnalazione non inviata"); return; }
        var tmp = Path.Combine(Path.GetTempPath(), "XBOXTool-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            await CollectIntoAsync(tmp, ct);
            using var r = new ErrorReport(("HRESULT", $"0x{hr:X8}"), ("CallerVersion", GetType().Assembly.GetName().Version?.ToString() ?? ""), ("Step", step),
                ("ComponentsBefore", before), ("ComponentsAfter", InstalledApps()));
            Log($"{r.AddFolder(tmp)} file aggiunti alla segnalazione");
            if (hr is 0x8007042E or 0x87E60002) await AddDumpAsync(r, "InstallService");
            if (hr == 0x8007042E) await AddDumpAsync(r, "rpcss");
            Log(r.Submit());
        }
        finally { DeleteTemp(tmp); }
    }

    private async Task AddDumpAsync(ErrorReport r, string service)
    {
        if (History.Recent("Memoria_" + service)) return;
        await Try($"Aggiungi l'estratto di memoria di {service}", async () =>
        {
            var (_, text) = await Sys.RunAsync("sc.exe", new[] { "queryex", service }, Short, default);
            if (!int.TryParse(Regex.Match(text, @"PID\s*:\s*(\d+)").Groups[1].Value, out var pid) || pid == 0) throw new IOException("il servizio non è attivo");
            r.AddDump(pid);
            History.Mark("Memoria_" + service);
        }, false);
    }

    // ---------- singole riparazioni ----------

    private async Task FixServicesAsync(CancellationToken ct)
    {
        var troubleshoot = false;
        var fixedNow = new HashSet<string>();
        foreach (var s in Diagnostics.BrokenServices())
        {
            if (Sys.Service(s.Name) == SvcState.Missing)
            {
                if (s.Name is "wuauserv" or "DoSvc") troubleshoot = true;
                else Fail($"{s.Label}: servizio mancante, non riparabile da qui");
                continue;
            }
            fixedNow.Add(s.Name);
            await Do($"Riattiva il servizio {s.Label} ({s.Name})", () =>
            {
                using var h = Sys.Hklm;
                using var k = h.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{s.Name}", true) ?? throw new IOException("Chiave del servizio non trovata");
                k.SetValue("Start", s.DefaultStart, RegistryValueKind.DWord);
                _reboot = true;
                return Task.CompletedTask;
            });
        }
        // Un servizio può essere abilitato e non partire comunque.
        await Do("Prova ad avviare i servizi necessari", () => Task.Run(() =>
        {
            foreach (var s in Catalog.Services.Where(s => !s.Win10Only || Sys.Build < 22000))
            {
                if (fixedNow.Contains(s.Name) || Sys.Service(s.Name) is SvcState.Missing or SvcState.Disabled || Sys.CanStart(s.Name)) continue;
                if (s.Name is "wuauserv" or "DoSvc") { Log($"{s.Label} non si avvia"); troubleshoot = true; }
                else Fail($"{s.Label}: il servizio non si avvia e non è riparabile da qui");
            }
        }, ct));
        if (!troubleshoot) return;
        if (File.Exists(Path.Combine(Sys.System32, "msdt.exe")))
            await Do("Avvia la risoluzione problemi di Windows Update", async () =>
            { await Sys.RunAsync("msdt.exe", new[] { "/id", "WindowsUpdateDiagnostic", "/skip", "TRUE" }, TimeSpan.FromMinutes(15), ct, true); _reboot = true; });
        else Fail("Windows Update non funziona e la risoluzione problemi non è disponibile in questa versione di Windows");
    }

    private Task FixRepositoryAsync() => Do("Richiedi il controllo del database delle app al prossimo riavvio", () =>
    {
        using var h = Sys.Hklm;
        using var k = h.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModel\StateRepositoryStatus", true) ?? throw new IOException("Chiave non trovata");
        k.SetValue("AutoCheckIntegrity", 5, RegistryValueKind.DWord);
        _reboot = true;
        return Task.CompletedTask;
    });

    private async Task FixPoliciesAsync(CancellationToken ct)
    {
        var active = Diagnostics.ActivePolicies();
        if (!await Ask("Sbloccare Windows Update?",
            "Questi criteri possono impedire a Microsoft Store di scaricare i componenti Xbox:\n\n• " + string.Join("\n• ", active) +
            "\n\nSe il PC è gestito da un'azienda o da una scuola, scegli No. Prima della modifica viene salvata una copia di sicurezza."))
        { Log("Criteri di Windows Update lasciati invariati"); return; }
        await BackupKeyAsync(@"HKLM\" + Catalog.WuPolicy, "WindowsUpdate.reg", ct);
        await Do("Rimuovi i criteri che bloccano Windows Update", () =>
        {
            using var h = Sys.Hklm;
            using (var k = h.OpenSubKey(Catalog.WuPolicy, true)) foreach (var v in Catalog.WuPolicyValues) k?.DeleteValue(v, false);
            using (var au = h.OpenSubKey(Catalog.WuPolicy + @"\AU", true)) au?.DeleteValue("UseWUServer", false);
            return Task.CompletedTask;
        });
    }

    private async Task ResetStoreCoreAsync(CancellationToken ct)
    {
        await Do("Svuota la cache di Microsoft Store", async () => await Sys.RunAsync("wsreset.exe", Array.Empty<string>(), Short, ct, true));
        await Do("Riavvia il servizio di installazione", () => Task.Run(() => { Sys.Stop("InstallService", Short); Sys.Start("InstallService", Short); History.Mark("RipristinoStore"); }, ct));
    }

    private Task EnableServiceAsync(string name, string start, CancellationToken ct) => Do($"Riattiva il servizio {name}", async () =>
    {
        var (code, output) = await Sys.RunAsync("sc.exe", new[] { "config", name, "start=", start }, Short, ct);
        if (code != 0) throw new IOException($"sc.exe ha restituito {code}: {output.Trim()}");
    });

    private async Task InstallAppAsync(AppComponent app, CancellationToken ct)
    {
        var installed = Diagnostics.Find(app.Family) != null;
        await Do($"{(installed ? "Ripara" : "Installa")} {app.Name} da Microsoft Store", async () =>
        {
            try { await StoreAsync(app, installed ? StoreAction.Repair : StoreAction.Install, ct); _fresh.Add(app.Id); }
            catch (Exception ex) when ((uint)ex.HResult == 0x80073CFB)
            {
                Log("Il pacchetto è già presente sul PC: lo registro per questo utente");
                await new PackageManager().RegisterPackageByFamilyNameAsync(app.Family, null, DeploymentOptions.None, null, null).AsTask(ct);
            }
        });
    }

    private async Task FixGamingServicesAsync(CancellationToken ct)
    {
        var gs = Catalog.GamingServices;
        if (Diagnostics.Find(gs.Family) == null)
        {
            await InstallAppAsync(gs, ct);
            if (!Simulate && !await WaitHealthyAsync(ct)) FailHealth();
            return;
        }

        // Prima il tentativo leggero; la pulizia completa solo se non basta.
        if (Catalog.GamingServiceNames.All(n => Sys.Service(n) != SvcState.Missing))
        {
            try
            {
                foreach (var n in Catalog.GamingServiceNames.Where(n => Sys.Service(n) == SvcState.Disabled)) await EnableServiceAsync(n, "auto", ct);
                await RestartGamingServicesAsync(ct);
                if (Simulate) { Log("[Simulazione] Se non bastasse, proporrebbe la reinstallazione completa"); return; }
                if (await WaitHealthyAsync(ct)) { Log("Gaming Services funziona di nuovo"); return; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log($"La riparazione rapida non è bastata: {ex.Message}"); }
        }
        if (await Ask("Reinstallare Gaming Services?", ReinstallText)) await ReinstallCoreAsync(ct);
        else Fail("Gaming Services ha bisogno di essere reinstallato");
    }

    /// <summary>Attende fino a 3 minuti che Gaming Services risponda; se tace lo riavvia una volta e riprova.</summary>
    private async Task<bool> WaitHealthyAsync(CancellationToken ct)
    {
        for (var round = 0; round < 2; round++)
        {
            var end = DateTime.UtcNow.AddMinutes(3);
            while (DateTime.UtcNow < end)
            {
                Progress("Attendo che Gaming Services risponda", -1);
                if (await Task.Run(() => Diagnostics.IsHealthy(Catalog.GamingServices), ct)) return true;
                // File o servizi mancanti non si risolvono aspettando.
                if (Diagnostics.Find(Catalog.GamingServices.Family) != null && Catalog.GamingServiceNames.Append("xvdd").Any(n => Sys.Service(n) == SvcState.Missing)) return false;
                await Task.Delay(5000, ct);
            }
            if (round == 0) await RestartGamingServicesAsync(ct);
        }
        return false;
    }

    private async Task<bool> StoreAsync(AppComponent app, StoreAction action, CancellationToken ct)
    {
        try { return await Retry(app, action).RunAsync(ct); }
        catch (Exception ex) when (StoreDown.Contains((uint)ex.HResult)) { _storeDown = true; throw; }
    }

    private StoreRetry Retry(AppComponent app, StoreAction action) => new()
    {
        Operation = async c =>
        {
            try { return await StoreInstaller.RunAsync(app, action, Progress, c); }
            catch (Exception ex) when (StoreRetry.Rpc.Contains((uint)ex.HResult) && !_traces.Has("Com"))
            {
                await Try("Registra anche la traccia COM", () => TraceAsync("Com", Traces.Com), false);
                throw;
            }
        },
        CancelQueued = c => StoreInstaller.CancelQueuedAsync(app, c),
        ResetStore = AutoResetStoreAsync,
        AsUser = Sys.IsAdmin ? c => UserHelper.RunAsync(app, action, Progress, c) : null,
        Log = Log
    };

    /// <summary>Ripristino automatico: al massimo una volta al giorno e, se lo Store non è bloccato di certo, solo con molte installazioni sospese.</summary>
    private async Task<bool> AutoResetStoreAsync(bool stuck, CancellationToken ct)
    {
        if (History.Recent("RipristinoStore")) { Log("Microsoft Store è già stato ripristinato nelle ultime 24 ore"); return false; }
        if (!stuck)
        {
            var dir = Path.Combine(Sys.System32, @"config\systemprofile\AppData\Local\Microsoft\InstallService");
            var pending = 0;
            try { pending = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.checkpoint").Count() : 0; }
            catch (UnauthorizedAccessException) { }
            if (pending < 200) { Log($"Ripristino dello Store non necessario ({pending} installazioni sospese)"); return false; }
        }
        await ResetStoreCoreAsync(ct);
        return true;
    }

    public const string ReinstallText =
        "La riparazione completa rimuove Gaming Services per tutti gli utenti, insieme ai suoi driver, servizi e chiavi di registro, e poi lo reinstalla.\n\n" +
        "I giochi non vengono disinstallati, ma chiudili prima di continuare. Le chiavi e i file rimossi vengono salvati in Documenti\\XBOXTool. Può servire un riavvio.";

    private Task RestartGamingServicesAsync(CancellationToken ct) => Do("Riavvia Gaming Services", () => Task.Run(() =>
    {
        foreach (var n in new[] { "GamingServicesNet", "GamingServices" }) Sys.Stop(n, Short);
        foreach (var n in new[] { "xvdd", "gameflt", "GamingServices", "GamingServicesNet" }) Sys.Start(n, Short);
    }, ct));

    private async Task ReinstallCoreAsync(CancellationToken ct)
    {
        // Non togliere nulla se poi non si può reinstallare.
        if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()) throw new IOException("Nessuna connessione di rete: impossibile scaricare Gaming Services");
        _ = new Windows.ApplicationModel.Store.Preview.InstallControl.AppInstallManager().AppInstallItems.Count;

        await BackupKeyAsync(@"HKLM\SOFTWARE\Microsoft\GamingServices", "GamingServices.reg", ct);
        foreach (var n in Catalog.GamingServiceNames.Append("xvdd")) await BackupKeyAsync($@"HKLM\SYSTEM\CurrentControlSet\Services\{n}", $"Servizio-{n}.reg", ct);

        await Try("Annulla i download di Gaming Services in coda", () => StoreInstaller.CancelQueuedAsync(Catalog.GamingServices, ct), false);
        await Do("Rimuovi il pacchetto Gaming Services per tutti gli utenti", async () =>
        {
            var pm = new PackageManager();
            foreach (var p in pm.FindPackages(Catalog.GamingServices.Family).ToList())
                await pm.RemovePackageAsync(p.Id.FullName, RemovalOptions.RemoveForAllUsers).AsTask(ct);
        });

        // Da qui in poi non si interrompe: una pulizia a metà sarebbe peggio di una completa.
        await Try("Rimuovi il dispositivo virtuale Xbox", async () =>
            Exit(await Sys.RunAsync("pnputil.exe", new[] { "/remove-device", @"SWD\XvddEnum\XvddRootDevice_Instance" }, Short, default)));
        foreach (var inf in await GamingDriversAsync())
            await Try($"Rimuovi il driver {inf.Original} ({inf.Published})", async () =>
                Exit(await Sys.RunAsync("pnputil.exe", new[] { "/delete-driver", inf.Published, "/uninstall" }, Short, default)));
        await CleanRegistryAsync();
        foreach (var f in Catalog.LeftoverFiles.Select(f => Path.Combine(Sys.System32, f)).Where(File.Exists))
            await Try($"Elimina {f}", () => { File.Copy(f, Path.Combine(Backup, Path.GetFileName(f)), true); File.Delete(f); return Task.CompletedTask; });

        if (!Simulate && new[] { "GamingServices", "GamingServicesNet" }.Any(n => Sys.Service(n) != SvcState.Missing)) _reboot = true;
        if (_reboot) { Log("Serve un riavvio prima di reinstallare Gaming Services"); return; }

        await Do("Installa Gaming Services da Microsoft Store", async () =>
        {
            try { await StoreAsync(Catalog.GamingServices, StoreAction.Install, ct); }
            catch (Exception ex) when (NeedsReinstall.Contains((uint)ex.HResult))
            { Log($"Windows non ha ancora liberato i vecchi file (0x{ex.HResult:X8}): serve un riavvio"); _reboot = true; return; }
            _fresh.Add(Catalog.GamingServices.Id);
            if (await WaitHealthyAsync(ct)) return;
            FailHealth();
        });
    }

    private void Exit((int Code, string Output) r)
    {
        if (r.Code is 3010 or 1641) _reboot = true;
        else if (r.Code is not (0 or 259)) throw new IOException($"pnputil ha restituito {r.Code}");
    }

    /// <summary>Riconosce i driver dai nomi dei file, così funziona con Windows in qualsiasi lingua.</summary>
    private static async Task<List<(string Published, string Original)>> GamingDriversAsync()
    {
        var (_, text) = await Sys.RunAsync("pnputil.exe", new[] { "/enum-drivers" }, Short, default);
        return ParseDrivers(text);
    }

    internal static List<(string Published, string Original)> ParseDrivers(string text) =>
        Regex.Matches(text, @":\s*(oem\d+\.inf)[ \t]*\r?\n[^\r\n:]*:\s*(gameflt\.inf|xvdd\.inf)[ \t]*(?:\r?\n|$)", RegexOptions.IgnoreCase)
            .Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList();

    private async Task CleanRegistryAsync()
    {
        const string cls = @"SOFTWARE\Classes\", store = @"SOFTWARE\Microsoft\Windows\CurrentVersion\InstallService\";
        var trees = new List<string> { cls + @"AppId\" + ComKeys.AppId };
        trees.AddRange(ComKeys.Clsids.Select(g => cls + @"CLSID\" + g));
        trees.AddRange(ComKeys.Interfaces.Select(g => cls + @"Interface\" + g));
        trees = trees.Where(Sys.KeyExists).ToList();

        await Try($"Salva e rimuovi {trees.Count} registrazioni COM di Gaming Services", async () =>
        {
            for (var i = 0; i < trees.Count; i++)
            {
                await ExportAsync(@"HKLM\" + trees[i], Path.Combine(Backup, $"COM-{i:000}.reg"), default);
                using var h = Sys.Hklm; h.DeleteSubKeyTree(trees[i], false);
            }
        });
        await Try("Rimuovi impostazioni e servizi di Gaming Services", () =>
        {
            using var h = Sys.Hklm;
            using (var k = h.OpenSubKey(@"SOFTWARE\Microsoft\GamingServices", true)) foreach (var v in k?.GetValueNames() ?? Array.Empty<string>()) k!.DeleteValue(v, false);
            using (var k = h.OpenSubKey(store + "InstallEventHandlers", true)) k?.DeleteValue(ComKeys.InstallHandler, false);
            using (var k = h.OpenSubKey(store + @"State\PlugInList", true)) k?.DeleteValue(Catalog.GamingServices.Family, false);
            foreach (var n in new[] { "GamingServices", "GamingServicesNet" })
            {
                var path = $@"SYSTEM\CurrentControlSet\Services\{n}";
                if (!Sys.KeyExists(path)) continue;
                h.DeleteSubKeyTree(path, false);
                _reboot = true;
            }
            return Task.CompletedTask;
        });
    }

    // ---------- log ----------

    public async Task<Outcome> CollectLogsAsync(CancellationToken ct)
    {
        var zip = Path.Combine(DataFolder, $"Log-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var tmp = Path.Combine(Path.GetTempPath(), "XBOXTool-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (!Simulate) Directory.CreateDirectory(tmp);
            await CollectIntoAsync(tmp, ct);
            await Do($"Crea {zip}", () => Task.Run(() => { Directory.CreateDirectory(DataFolder); ZipFile.CreateFromDirectory(tmp, zip); }, ct));
            return Simulate ? Finish("") : new(true, false, $"Log salvati in {zip}. Restano sul tuo PC: controllali prima di condividerli.");
        }
        finally { DeleteTemp(tmp); }
    }

    private void DeleteTemp(string dir)
    {
        if (Directory.Exists(dir)) try { Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log(ex.Message); }
    }

    private async Task CollectIntoAsync(string tmp, CancellationToken ct)
    {
        string[] lines;
        lock (_lines) lines = _lines.ToArray();
        if (!Simulate && lines.Length > 0) await File.WriteAllLinesAsync(Path.Combine(tmp, "XBOXTool.txt"), lines, ct);
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var all = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var ch in new[] { "AppXDeploymentServer/Operational", "AppXDeployment/Operational", "AppxPackaging/Operational", "AppModel-Runtime/Admin" })
            await Try($"Registro eventi {ch}", async () =>
            {
                var (code, _) = await Sys.RunAsync("wevtutil.exe", new[] { "epl", "Microsoft-Windows-" + ch, Path.Combine(tmp, ch.Replace('/', '-') + ".evtx"), "/ow:true" }, Short, ct);
                if (code != 0) throw new IOException($"codice {code}");
            }, false);
        foreach (var (dir, mask, name) in new[]
        {
            (Path.Combine(Sys.System32, @"config\systemprofile\AppData\Local\Packages\Microsoft.GamingServices_8wekyb3d8bbwe\LocalState"), "*.etl", "GamingServices"),
            (Path.Combine(Sys.System32, @"LogFiles\WMI"), "gamingservice*", "WMI"),
            (Path.Combine(local, @"Packages\Microsoft.GamingApp_8wekyb3d8bbwe\LocalState\DiagOutputDir"), "*", "AppXbox"),
            (Path.Combine(all, @"Microsoft\Windows\AppRepository"), "StateRepository*", "ArchivioApp"),
            (Path.Combine(win, "inf"), "setupapi*.log", "Driver"),
            (Traces.Folder, "*.etl", "Tracce"),
        }) await Try($"Copia i log {name}", () => Task.Run(() => CopyLogs(dir, mask, Path.Combine(tmp, name)), ct), false);
        if (File.Exists(Path.Combine(Sys.System32, "wscollect.exe")))
            await Try("Log di Microsoft Store", async () => await Sys.RunAsync("wscollect.exe", new[] { Path.Combine(tmp, "MicrosoftStore.cab") }, TimeSpan.FromMinutes(2), ct), false);
        foreach (var (key, name) in RegistryLogs)
            await Try($"Registro {name}", () => ExportAsync(key, Path.Combine(tmp, name + ".reg"), ct), false);
        ct.ThrowIfCancellationRequested();
    }

    private static readonly (string, string)[] RegistryLogs = new[]
    {
        (@"HKLM\SOFTWARE\Microsoft\GamingServices", "HKLM_GamingServices"), (@"HKCU\SOFTWARE\Microsoft\GamingServices", "HKCU_GamingServices"),
        (@"HKCU\SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel", "HKCU_AppModel"),
        (@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModel", "HKLM_AppModel"), (@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Appx", "HKLM_Appx"),
        (@"HKCU\SOFTWARE\Classes\ActivatableClasses\Package", "HKCU_Package"), (@"HKLM\" + Catalog.WuPolicy, "HKLM_WindowsUpdate"),
    }.Concat(new[] { "GamingServices", "GamingServicesNet", "GameFlt", "Xvdd", "XblAuthManager", "XblGameSave", "GameInput Service", "DoSvc", "InstallService", "wuauserv" }
        .Select(s => ($@"HKLM\SYSTEM\CurrentControlSet\Services\{s}", "Servizio_" + s))).ToArray();

    private void CopyLogs(string from, string mask, string to)
    {
        if (!Directory.Exists(from)) return;
        foreach (var f in Directory.EnumerateFiles(from, mask))
            try
            {
                Directory.CreateDirectory(to);
                using var i = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var o = File.Create(Path.Combine(to, Path.GetFileName(f)));
                i.CopyTo(o);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log($"Saltato {Path.GetFileName(f)}: {ex.Message}"); }
    }

    // ---------- supporto ----------

    private string Backup
    {
        get
        {
            _backup ??= Path.Combine(DataFolder, $"Backup-{DateTime.Now:yyyyMMdd-HHmmss}");
            Directory.CreateDirectory(_backup);
            return _backup;
        }
    }

    private async Task BackupKeyAsync(string key, string file, CancellationToken ct)
    {
        if (!Sys.KeyExists(key[5..])) return;
        await Do($"Salva una copia di {key}", () => ExportAsync(key, Path.Combine(Backup, file), ct));
    }

    private static async Task ExportAsync(string key, string file, CancellationToken ct)
    {
        var (code, _) = await Sys.RunAsync("reg.exe", new[] { "export", key, file, "/y" }, Short, ct);
        if (code != 0) throw new IOException($"{key} non presente o non leggibile");
    }

    /// <summary>Unico punto da cui passano le modifiche al sistema: in simulazione vengono solo elencate.</summary>
    private async Task Do(string what, Func<Task> action)
    {
        if (Simulate) { Log("[Simulazione] " + what); return; }
        Log(what);
        Progress(what, -1);
        await action();
    }

    private async Task Try(string what, Func<Task> action, bool countsAsFailure = true)
    {
        try { await Do(what, action); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { if (countsAsFailure) Fail($"{what}: {ex.Message}"); else Log($"{what}: non disponibile ({ex.Message})"); }
    }

    private async Task Step(string title, Func<Task> action)
    {
        Progress(title, -1);
        try { await action(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _error ??= ((uint)ex.HResult, title);
            Fail($"{title}: {ex.Message.Trim()} (0x{ex.HResult:X8})");
        }
    }

    private void FailHealth()
    {
        var f = Diagnostics.StartupFailure();
        // 0x8007047E: errore di avvio già noto a Microsoft, da non segnalare di nuovo.
        _error ??= (f is { Count: >= 10 } ? 0x8007047E : 0x8000FFFF, "Verifica di Gaming Services");
        Fail(f is { } x ? $"Gaming Services è installato ma non riesce ad avviarsi (0x{x.Hr:X8})" : "Gaming Services è installato ma non risponde");
    }

    private void Fail(string text) { _failures.Add(text); Log("ERRORE " + text); }

    private Outcome Finish(string ok)
    {
        if (_failures.Count > 0) return new(false, _reboot, string.Join("\n", _failures));
        if (Simulate) return new(true, false, "Simulazione completata: non è stato modificato nulla. Le operazioni previste sono nei dettagli.");
        return _reboot ? new(true, true, "Riavvia il PC, poi apri di nuovo XBOXTool e premi Ripara per completare.") : new(true, false, ok);
    }
}
