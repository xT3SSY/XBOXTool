#if DEBUG
using System.IO;
using System.Runtime.InteropServices;

namespace XBOXTool.Core;

/// <summary>Prove senza modifiche al sistema. Escluse dalla versione finale.</summary>
internal static class SelfTest
{
    public static async Task<int> RunAsync(string report)
    {
        var o = new List<string>();
        var bad = 0;
        async Task T(string name, Func<Task<bool>> f)
        {
            bool ok; var extra = "";
            try { ok = await f(); } catch (Exception ex) { ok = false; extra = " " + ex.GetType().Name + ": " + ex.Message; }
            if (!ok) bad++;
            o.Add((ok ? "OK    " : "FALLITO ") + name + extra);
        }
        static Exception E(uint hr) => new COMException("finto", unchecked((int)hr));

        // Esegue la sequenza di errori e restituisce cosa ha fatto la logica dei tentativi.
        static async Task<(string Trace, uint Error)> Seq(bool admin, params Exception?[] steps)
        {
            var tr = new List<string>(); var i = 0;
            var r = new StoreRetry
            {
                Operation = _ => { tr.Add("op"); var e = i < steps.Length ? steps[i++] : null; return e == null ? Task.FromResult(true) : Task.FromException<bool>(e); },
                CancelQueued = _ => { tr.Add("annulla"); return Task.FromException(E(0x800706BA)); },   // anche se fallisce si prosegue
                ResetStore = (stuck, _) => { tr.Add(stuck ? "reset" : "reset?"); return Task.FromResult(stuck); },
                AsUser = admin ? _ => { tr.Add("utente"); return Task.FromResult(true); } : null,
                Log = _ => { }, Delay = (t, _) => { tr.Add("attesa" + t.TotalSeconds); return Task.CompletedTask; }
            };
            try { await r.RunAsync(default); return (string.Join(",", tr), 0); }
            catch (Exception ex) { return (string.Join(",", tr), (uint)ex.HResult); }
        }
        var net = E(0x80072EE7);
        await T("riesce subito", async () => await Seq(true) == ("op", 0));
        await T("rete assente per un momento", async () => await Seq(true, net, net) == ("op,attesa20,op,attesa20,op", 0));
        await T("rete sempre assente: si ferma", async () => await Seq(true, net, net, net, net) == ("op,attesa20,op,attesa20,op", 0x80072EE7));
        var rpc = E(0x800706BA); var again = E(0x800704D5);
        await T("servizio RPC assente: 10 attese da 4 secondi", async () => { var x = await Seq(true, Enumerable.Repeat(rpc, 30).ToArray()); return x.Error == 0x800706BA && x.Trace.Split(',').Count(s => s == "op") == 11 && x.Trace.Split(',').Count(s => s == "attesa4") == 10; });
        await T("lo Store chiede di ripetere: 10 prove", async () => await Seq(true, Enumerable.Repeat(again, 30).ToArray()) == (string.Join(",", Enumerable.Repeat("op", 10)), 0x800704D5));
        await T("servizio Store che non parte: ripristino solo se serve", async () => await Seq(true, E(0x8007042E)) == ("op,annulla,reset?", 0x8007042E));
        await T("Store bloccato: annulla, ripristina, riprova", async () => await Seq(true, new TimeoutException()) == ("op,annulla,reset,op", 0));
        await T("Store bloccato due volte: un solo ripristino", async () => (await Seq(true, E(0x87E60002), E(0x87E60002))).Trace == "op,annulla,reset,op");
        await T("sessione amministratore rifiutata: passa a utente", async () => await Seq(true, E(0x80070520)) == ("op,utente", 0));
        await T("sessione rifiutata ma già utente: errore", async () => await Seq(false, E(0x80070520)) == ("op", 0x80070520));
        await T("errore definitivo: nessun tentativo", async () => await Seq(true, E(0x80073CFB)) == ("op", 0x80073CFB));
        await T("annullamento rispettato", async () => (await Seq(true, new OperationCanceledException())).Trace == "op");

        await T("Gaming Services risponde", () => Task.FromResult(Diagnostics.IsHealthy(Catalog.GamingServices)));
        await T("verifica che non risponde: scade il tempo", () => Task.FromResult((uint)GamingProbe.Run(TimeSpan.FromMilliseconds(1)) == 0x800705B4));
        await T("limite di 24 ore", () => { var n = DateTime.UtcNow; return Task.FromResult(History.IsRecent(n.AddHours(-23).Ticks, n) && !History.IsRecent(n.AddHours(-25).Ticks, n) && !History.IsRecent(n.AddDays(2).Ticks, n)); });
        await T("errori da segnalare", () => Task.FromResult(ErrorReport.ShouldReport(0x8007042E) && !ErrorReport.ShouldReport(0x800704C7) && !ErrorReport.ShouldReport(0x80072EE7) && !ErrorReport.ShouldReport(0)));
        await T("segnalazione creata e scartata senza invio", () =>
        {
            var d = Directory.CreateTempSubdirectory("XBOXTool-prova").FullName;
            try { File.WriteAllText(Path.Combine(d, "a.txt"), "prova"); using var r = new ErrorReport(("HRESULT", "0x0"), ("Step", "prova")); return Task.FromResult(r.AddFolder(d) == 1); }
            finally { Directory.Delete(d, true); }
        });
        await T("tracce registrate e chiuse", async () =>
        {
            var d = Directory.CreateTempSubdirectory("XBOXTool-prova").FullName;
            try
            {
                var t = new Traces();
                var denied = await t.StartAsync("Prova", Traces.Apps.Concat(Traces.Services).Concat(Traces.Com).ToArray(), d);
                _ = Diagnostics.Find(Catalog.GamingServices.Family);
                await t.StopAsync();
                var (code, _) = await Sys.RunAsync("logman.exe", new[] { "query", "XBOXTool_Prova", "-ets" }, TimeSpan.FromSeconds(20), default);
                var files = Directory.GetFiles(d).Select(f => $"{Path.GetFileName(f)}={new FileInfo(f).Length}").ToList();
                var ok = denied <= 2 && !t.Has("Prova") && code != 0 && files.Count == 1 && !files[0].EndsWith("=0");
                return ok ? true : throw new InvalidOperationException($"negati {denied}, query {code}, file {string.Join(" ", files)}");
            }
            finally { Directory.Delete(d, true); }
        });
        await T("servizio inesistente", () => Task.FromResult(Sys.Service("XBOXTool_non_esiste") == SvcState.Missing && !Sys.CanStart("XBOXTool_non_esiste")));
        await T("processo secondario tramite Esplora file", () => UserHelper.RunAsync(Catalog.GamingServices, StoreAction.Probe, (_, _) => { }, default, TimeSpan.FromSeconds(20)));
        await T("processo secondario rifiuta app sconosciute", async () => await UserHelper.ChildAsync(new[] { "--store", "Install", "altro", Guid.NewGuid().ToString("N") }) == 87);
        await T("processo secondario rifiuta azioni non valide", async () => await UserHelper.ChildAsync(new[] { "--store", "99", "gs", Guid.NewGuid().ToString("N") }) == 87);
        await T("driver in inglese e in italiano", () => Task.FromResult(
            RepairEngine.ParseDrivers("Published Name:     oem1.inf\r\nOriginal Name:      xvdd.inf\r\nProvider Name: X\r\n\r\nPublished Name:     oem2.inf\r\nOriginal Name:      altro.inf\r\n").SequenceEqual(new[] { ("oem1.inf", "xvdd.inf") }) &&
            RepairEngine.ParseDrivers("Nome pubblicato:     oem7.inf\r\nNome originale:      gameflt.inf\r\n").SequenceEqual(new[] { ("oem7.inf", "gameflt.inf") })));

        File.WriteAllLines(report, o.Append($"Falliti: {bad} su {o.Count}"));
        return bad;
    }
}
#endif
