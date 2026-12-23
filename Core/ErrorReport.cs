using System.IO;
using System.Runtime.InteropServices;

namespace XBOXTool.Core;

/// <summary>Segnalazione tramite Segnalazione errori Windows. Usa un nome proprio, per non farsi passare per lo strumento Microsoft.</summary>
internal sealed class ErrorReport : IDisposable
{
    private const string EventName = "XBOXToolRepairFailed";
    private IntPtr _report;

    // Errori attesi o già spiegati all'utente, che nemmeno l'originale segnala.
    private static readonly HashSet<uint> Ignored = new()
    {
        0x80070642, 0x80240066, 0x800700EB, 0x80070644, 0x800705B3, 0x80548225, 0x80073CF4, 0x80073D23,
        0x8015DC19, 0x8024001E, 0x80072F8F, 0x800704C7, 0x800702E4, 0x80070BC2, 0x8007047E,
    };
    public static bool ShouldReport(uint hr) => (int)hr < 0 && !Ignored.Contains(hr) && !StoreRetry.Network.Contains(hr);

    public ErrorReport(params (string Name, string Value)[] parameters)
    {
        Marshal.ThrowExceptionForHR(WerReportCreate(EventName, 0, IntPtr.Zero, out _report));
        for (var i = 0; i < parameters.Length; i++)
            Marshal.ThrowExceptionForHR(WerReportSetParameter(_report, (uint)i, parameters[i].Name, parameters[i].Value));
    }

    public int AddFolder(string folder)
    {
        var n = 0;
        foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            if (WerReportAddFile(_report, f, 5, 0) >= 0) n++;     // 5 = altro
        return n;
    }

    public void AddDump(int pid)
    {
        var h = OpenProcess(0x100450, false, pid);
        if (h == IntPtr.Zero) Marshal.ThrowExceptionForHR(Marshal.GetHRForLastWin32Error());
        // 4 = estratto ridotto; 1 = senza memoria heap se la segnalazione resta in coda
        try { Marshal.ThrowExceptionForHR(WerReportAddDump(_report, h, IntPtr.Zero, 4, IntPtr.Zero, IntPtr.Zero, 1)); }
        finally { CloseHandle(h); }
    }

    /// <summary>Consegna la segnalazione a Windows. Da chiamare solo dopo il sì dell'utente.</summary>
    public string Submit()
    {
        Marshal.ThrowExceptionForHR(WerReportSubmit(_report, 2, 4, out var result));   // consenso dato, invio in coda
        return result switch
        {
            1 or 8 => "Segnalazione messa in coda: la invierà Windows",
            2 or 9 => "Segnalazione inviata a Microsoft",
            5 or 7 => "Segnalazione non inviata: la Segnalazione errori è disattivata su questo PC",
            _ => $"Segnalazione non inviata (esito {result})"
        };
    }

    public void Dispose() { if (_report != IntPtr.Zero) { WerReportCloseHandle(_report); _report = IntPtr.Zero; } }

    [DllImport("wer.dll", CharSet = CharSet.Unicode)] private static extern int WerReportCreate(string type, int reportType, IntPtr info, out IntPtr report);
    [DllImport("wer.dll", CharSet = CharSet.Unicode)] private static extern int WerReportSetParameter(IntPtr report, uint id, string name, string value);
    [DllImport("wer.dll", CharSet = CharSet.Unicode)] private static extern int WerReportAddFile(IntPtr report, string path, int type, uint flags);
    [DllImport("wer.dll")] private static extern int WerReportAddDump(IntPtr report, IntPtr process, IntPtr thread, int type, IntPtr exception, IntPtr options, uint flags);
    [DllImport("wer.dll")] private static extern int WerReportSubmit(IntPtr report, int consent, uint flags, out int result);
    [DllImport("wer.dll")] private static extern int WerReportCloseHandle(IntPtr report);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
