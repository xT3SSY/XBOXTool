using System.IO;
using System.Runtime.InteropServices;

namespace XBOXTool.Core;

/// <summary>Esegue una singola operazione dello Store in un secondo processo con i permessi normali dell'utente.</summary>
internal static class UserHelper
{
    /// <summary>Utente che ha aperto il programma: con l'UAC può essere diverso dall'amministratore che lo esegue.</summary>
    public static string TargetSid { get; set; } = Sys.UserSid;

    // Entrambi i processi ricavano la cartella dal profilo dello stesso utente, non dalla propria variabile TEMP.
    private static string ResultFile(Guid id)
    {
        var profile = Sys.Value($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{TargetSid}", "ProfileImagePath") as string
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(Environment.ExpandEnvironmentVariables(profile), "AppData", "Local", "Temp", $"XBOXTool-{id:N}.txt");
    }

    public static async Task<bool> RunAsync(AppComponent app, StoreAction action, Action<string, double> progress, CancellationToken ct, TimeSpan? limit = null)
    {
        var id = Guid.NewGuid();
        var file = ResultFile(id);
        try
        {
            await StaAsync(() => ShellLaunch(Environment.ProcessPath!, $"--store {action} {app.Id} {id:N}"));
            var end = DateTime.UtcNow + (limit ?? TimeSpan.FromMinutes(22));
            var seen = DateTime.UtcNow;
            var last = "";
            while (DateTime.UtcNow < end)
            {
                await Task.Delay(500, ct);
                var line = LastLine(file);
                if (line != last) { last = line; seen = DateTime.UtcNow; }
                // Il processo secondario scrive almeno ogni pochi secondi: se tace è terminato.
                if (DateTime.UtcNow - seen > TimeSpan.FromSeconds(60)) break;
                var p = line.Split('|', 3);
                if (p.Length < 3) continue;
                switch (p[0])
                {
                    case "P" when double.TryParse(p[1], System.Globalization.CultureInfo.InvariantCulture, out var v): progress(p[2], Math.Clamp(v, 0, 100)); break;
                    case "OK": return p[1] == "1";
                    case "ERR" when int.TryParse(p[1], out var hr): throw new COMException(p[2], hr);
                }
            }
            throw new TimeoutException("L'operazione eseguita come utente normale non ha risposto");
        }
        catch (OperationCanceledException) { try { File.WriteAllText(file + ".stop", ""); } catch (IOException) { } throw; }
        finally { try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>Punto d'ingresso del processo secondario. Accetta solo i componenti Xbox noti.</summary>
    public static async Task<int> ChildAsync(string[] a)
    {
        if (a.Length != 4 || !Enum.TryParse<StoreAction>(a[1], out var action) || !Enum.IsDefined(action)
            || Catalog.Apps.FirstOrDefault(x => x.Id == a[2]) is not { } app || !Guid.TryParseExact(a[3], "N", out var id)) return 87;
        var file = ResultFile(id);
        var stop = file + ".stop";
        using var cts = new CancellationTokenSource();
        var beat = 0;
        var latest = "P|0|Avvio come utente normale";
        var gate = new object();
        void Write(string s)
        {
            lock (gate)
            {
                if (s[0] == 'P') latest = s;
                using var f = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete));
                f.WriteLine(s.Replace('\r', ' ').Replace('\n', ' ') + (s[0] == 'P' ? new string(' ', ++beat % 2) : ""));
            }
        }
        // Segnale di vita anche quando lo Store non comunica avanzamenti.
        void Beat()
        {
            if (File.Exists(stop)) { cts.Cancel(); return; }
            try { Write(latest); } catch (IOException) { }
        }
        try
        {
            Write(latest);
            bool ok;
            using (new Timer(_ => Beat(), null, 5000, 5000))
                ok = await StoreInstaller.RunAsync(app, action, (t, p) =>
            {
                Write(FormattableString.Invariant($"P|{p}|{t}"));
            }, cts.Token);
            Write($"OK|{(ok ? 1 : 0)}|");
            return 0;
        }
        catch (OperationCanceledException) { try { File.Delete(file); File.Delete(stop); } catch (IOException) { } return 1223; }
        catch (Exception ex) { Write($"ERR|{ex.HResult}|{ex.Message}"); return 1; }
    }

    private static string LastLine(string file)
    {
        try
        {
            using var r = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            var t = r.ReadToEnd();
            var end = t.LastIndexOf('\n');                 // ignora una riga ancora in scrittura
            return end < 0 ? "" : t[..end].Split('\n')[^1].TrimEnd('\r');
        }
        catch (IOException) { return ""; }
    }

    /// <summary>Chiede a Esplora file, che gira senza privilegi elevati, di avviare il programma.</summary>
    private static void ShellLaunch(string exe, string args)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        dynamic windows = shell.Windows();
        int hwnd = 0;
        dynamic? desktop = windows.FindWindowSW(0, 0, 8, ref hwnd, 1);
        if (desktop == null) throw new InvalidOperationException("Il desktop di Windows non è disponibile");
        desktop.Document.Application.ShellExecute(exe, args, Path.GetDirectoryName(exe), "open", 0);
    }

    private static Task StaAsync(Action a)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() => { try { a(); tcs.SetResult(); } catch (Exception ex) { tcs.SetException(ex); } }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }
}
