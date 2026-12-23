using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using XBOXTool.Core;

namespace XBOXTool;

public sealed record CheckRow(string Name, string Detail, Brush Fill, string Glyph);

public partial class MainWindow : Window
{
    private readonly string[] _args;
    private List<CheckResult> _state = new();
    private CancellationTokenSource? _cts;
    private TaskCompletionSource<bool>? _dialog;

    public MainWindow(string[] args)
    {
        _args = args;
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        AdminText.Text = Sys.IsAdmin ? "Amministratore" : "Utente standard";
        Loaded += async (_, _) => await StartAsync();
        Closing += OnClosing;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && _dialog != null) { CloseDialog(false); e.Handled = true; } };
    }

    private string? Arg(string name) { var i = Array.IndexOf(_args, name); return i >= 0 && i + 1 < _args.Length ? _args[i + 1] : null; }

    private async Task StartAsync()
    {
        if (Arg("--sid") is { } sid && sid != Sys.UserSid)
        {
            UserHelper.TargetSid = sid;
            WriteLog("ATTENZIONE: hai usato un altro account amministratore. App e aggiornamenti riguarderanno quell'account.");
        }
        await CheckAsync();
#if DEBUG
        if (await DebugHookAsync()) return;
#endif
        // Dopo l'elevazione si riprende dall'azione scelta; le conferme vengono comunque chieste.
        switch (Arg("--run"))
        {
            case "repair": Repair_Click(this, new()); break;
            case "update": Update_Click(this, new()); break;
            case "reinstall": Reinstall_Click(this, new()); break;
            case "store": Store_Click(this, new()); break;
            case "policy": Policy_Click(this, new()); break;
            case "logs": Logs_Click(this, new()); break;
        }
    }

    // ---------- controllo ----------

    private async Task CheckAsync()
    {
        Busy(true);
        SetStatus("Controllo in corso", "Verifico i componenti di gioco. Bastano pochi secondi.");
        _cts = new();
        var ct = _cts.Token;
        try
        {
            _state = await Task.Run(() => Diagnostics.Run(WriteLog, ct), ct);
            ShowState();
        }
        catch (OperationCanceledException) { SetStatus("Controllo annullato", "Premi Controlla di nuovo per ripartire."); }
        finally { Busy(false); }
    }

    private void ShowState()
    {
        Checks.ItemsSource = _state.OrderBy(c => c.Health == Health.Ok).Select(c => new CheckRow(c.Name, c.Detail,
            (Brush)FindResource(c.Health switch { Health.Ok => "Green", Health.Warning => "Amber", _ => "Red" }),
            c.Health == Health.Ok ? "✓" : "!")).ToList();
        int bad = _state.Count(c => c.Health == Health.Error), warn = _state.Count(c => c.Health == Health.Warning);
        if (bad > 0) SetStatus(bad == 1 ? "1 problema trovato" : $"{bad} problemi trovati", "Premi Ripara per risolverli automaticamente.");
        else if (warn > 0) SetStatus("Quasi tutto a posto", "C'è qualcosa da verificare: vedi le voci in giallo.");
        else SetStatus("È tutto a posto", "I componenti Xbox sono installati e funzionano. Se un gioco non parte, prova Aggiorna componenti.");
    }

    // ---------- azioni ----------

    private async void Check_Click(object s, RoutedEventArgs e) => await CheckAsync();

    private async void Repair_Click(object s, RoutedEventArgs e) => await RunAsync("repair", null, null, (x, ct) => x.RepairAsync(_state, ct));

    private async void Update_Click(object s, RoutedEventArgs e) => await RunAsync("update", null, null, (x, ct) => x.UpdateAsync(ct));

    private async void Reinstall_Click(object s, RoutedEventArgs e) =>
        await RunAsync("reinstall", "Reinstallare Gaming Services?", RepairEngine.ReinstallText, (x, ct) => x.ReinstallAsync(ct));

    private async void Store_Click(object s, RoutedEventArgs e) => await RunAsync("store", "Ripristinare Microsoft Store?",
        "Svuota la cache dello Store e riavvia il servizio di installazione. I download in corso potrebbero interrompersi e si aprirà la finestra dello Store.", (x, ct) => x.ResetStoreAsync(ct));

    private async void Policy_Click(object s, RoutedEventArgs e) => await RunAsync("policy", null, null, (x, ct) => x.UnlockUpdatesAsync(ct));

    private async void Logs_Click(object s, RoutedEventArgs e) => await RunAsync("logs", null, null, (x, ct) => x.CollectLogsAsync(ct));

    private void Help_Click(object s, RoutedEventArgs e) => Sys.Open("https://aka.ms/GamingRepairToolHelp");

    private async Task RunAsync(string id, string? title, string? text, Func<RepairEngine, CancellationToken, Task<Outcome>> action)
    {
        if (_cts != null) return;
        var simulate = Sim.IsChecked == true;
        if (!simulate && !Sys.IsAdmin) { Elevate(id); return; }
        if (!simulate && title != null && !await AskAsync(title, text!)) return;

        // Evita di lavorare insieme a un'altra copia o allo strumento Microsoft.
        using var mutex = new Mutex(false, @"Local\XBOXTool_Operazione", out var created);
        if (!created || OfficialToolRunning()) { SetStatus("Un'altra riparazione è in corso", "Attendi che finisca e riprova."); return; }

        Busy(true);
        _cts = new();
        var ct = _cts.Token;
        WriteLog($"--- {id}{(simulate ? " (simulazione)" : "")} ---");
        var engine = new RepairEngine
        {
            Simulate = simulate, Log = WriteLog, Ask = (t, m) => Dispatcher.InvokeAsync(() => AskAsync(t, m)).Task.Unwrap(),
            Progress = (t, p) => Dispatcher.BeginInvoke(() =>
            {
                if (_cts == null) return;
                SetStatus("Operazione in corso", t);
                Bar.IsIndeterminate = p < 0;
                if (p >= 0) Bar.Value = p;
            })
        };
        Outcome result;
        try { result = await Task.Run(() => id is "repair" or "update" or "reinstall" ? engine.TracedAsync(() => action(engine, ct), ct) : action(engine, ct)); }
        catch (OperationCanceledException) { result = new(false, false, "Operazione annullata. I passaggi già completati restano validi."); }
        catch (Exception ex) { result = new(false, false, ex.Message); }

        if (!simulate && id != "logs")
            try { _state = await Task.Run(() => Diagnostics.Run(_ => { }, default)); ShowState(); }
            catch (Exception ex) { WriteLog(ex.Message); }
        Busy(false);
        SetStatus(result.Reboot ? "Riavvio necessario" : result.Success ? "Fatto" : "Non completato",
            result.Reboot && !result.Success ? result.Message + "\nRiavvia il PC e premi di nuovo Ripara." : result.Message);
        WriteLog(result.Message);
        if (simulate || !result.Success) ShowLog(true);
    }

    private static bool OfficialToolRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting("GamingRepair_{979701AE-1432-4E7D-AB10-F3909B659630}", out var m)) return false;
            m.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    private void Elevate(string id)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", Arguments = $"--run {id} --sid {Sys.UserSid}" });
            Close();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { SetStatus("Servono i permessi di amministratore", "Senza autorizzazione posso solo controllare e simulare. Premi di nuovo per riprovare."); }
    }

    // ---------- interfaccia ----------

    private void Cancel_Click(object s, RoutedEventArgs e) { _cts?.Cancel(); CancelBtn.IsEnabled = false; SetStatus("Annullamento in corso", "Attendo la fine del passaggio attuale."); }

    private void Busy(bool on)
    {
        if (!on) { _cts?.Dispose(); _cts = null; }
        Tools.IsEnabled = Sim.IsEnabled = !on;
        CheckBtn.Visibility = RepairBtn.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        CancelBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        CancelBtn.IsEnabled = true;
        Bar.Visibility = on ? Visibility.Visible : Visibility.Hidden;
        Bar.IsIndeterminate = on;
    }

    private void SetStatus(string title, string text) { StatusTitle.Text = title; StatusText.Text = text; StatusText.ToolTip = text; }

    private void WriteLog(string text) => Dispatcher.BeginInvoke(() => { LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {text}\n"); LogBox.ScrollToEnd(); });

    private void Log_Click(object s, RoutedEventArgs e) => ShowLog(LogBox.Visibility != Visibility.Visible);

    private void ShowLog(bool on) { LogBox.Visibility = on ? Visibility.Visible : Visibility.Collapsed; LogBtn.Content = on ? "Nascondi dettagli" : "Mostra dettagli"; if (on) Dispatcher.BeginInvoke(LogBox.ScrollToEnd, System.Windows.Threading.DispatcherPriority.Background); }

    private Task<bool> AskAsync(string title, string text)
    {
        _dialog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DlgTitle.Text = title; DlgText.Text = text;
        Main.IsEnabled = false;
        Overlay.Visibility = Visibility.Visible;
        DlgNo.Focus();
        return _dialog.Task;
    }

    private void CloseDialog(bool yes) { Overlay.Visibility = Visibility.Collapsed; Main.IsEnabled = true; var d = _dialog; _dialog = null; d?.TrySetResult(yes); }
    private void DlgYes_Click(object s, RoutedEventArgs e) => CloseDialog(true);
    private void DlgNo_Click(object s, RoutedEventArgs e) => CloseDialog(false);

    private void OnClosing(object? s, CancelEventArgs e)
    {
        if (_cts == null) return;
        e.Cancel = true;
        SetStatus("Operazione in corso", "Annulla o attendi la fine prima di chiudere.");
    }

#if DEBUG
    // Solo per i test: --shot <png> [--broken] [--sim <azione>] [--ask]. Non è presente nella versione finale.
    private async Task<bool> DebugHookAsync()
    {
        if (Arg("--shot") is not { } png) return false;
        if (_args.Contains("--broken"))
        {
            _state = _state.Select(c => c with { Health = c.Id == "policy" ? Health.Warning : Health.Error, Detail = "Guasto simulato" }).ToList();
            ShowState();
        }
        if (Arg("--sim") is { } a)
        {
            Sim.IsChecked = true;
            var t = a switch
            {
                "update" => RunAsync(a, null, null, (x, c) => x.UpdateAsync(c)),
                "reinstall" => RunAsync(a, "", "", (x, c) => x.ReinstallAsync(c)),
                "store" => RunAsync(a, "", "", (x, c) => x.ResetStoreAsync(c)),
                "policy" => RunAsync(a, null, null, (x, c) => x.UnlockUpdatesAsync(c)),
                "logs" => RunAsync(a, null, null, (x, c) => x.CollectLogsAsync(c)),
                _ => RunAsync(a, null, null, (x, c) => x.RepairAsync(_state, c)),
            };
            while (!t.IsCompleted) { if (_dialog != null) { WriteLog("[test] conferma: " + DlgTitle.Text); CloseDialog(true); } await Task.Delay(50); }
            await t;
        }
        if (_args.Contains("--real-logs"))
        {
            var x = new RepairEngine { Log = WriteLog, Progress = (_, _) => { }, Ask = (_, _) => Task.FromResult(false) };
            WriteLog((await Task.Run(() => x.CollectLogsAsync(default))).Message);
        }
        if (_args.Contains("--ask")) _ = AskAsync("Reinstallare Gaming Services?", RepairEngine.ReinstallText);
        await Task.Delay(400);
        var v = (FrameworkElement)Content;
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Background, null, new Rect(0, 0, ActualWidth, ActualHeight));
            dc.DrawRectangle(new VisualBrush(v) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, v.ActualWidth, v.ActualHeight) }, null, new Rect(0, 0, v.ActualWidth, v.ActualHeight));
        }
        bmp.Render(dv);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using (var f = File.Create(png)) enc.Save(f);
        File.WriteAllText(png + ".log", LogBox.Text);
        Close();
        return true;
    }
#endif
}
