using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XBOXTool.Core;

/// <summary>
/// Verifica che Gaming Services sia pronto con le stesse chiamate di GamingRepairTool a gameplatformservices.dll.
/// L'interfaccia non è documentata: gira in un processo separato, così un blocco o un arresto non coinvolge XBOXTool.
/// </summary>
internal static class GamingProbe
{
    public const string Arg = "--probe-gs";
    private const int Timeout = unchecked((int)0x800705B4), Failed = unchecked((int)0x80004005);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int InitializeApi(ulong a, ulong b);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryApi(in Guid clsid, in Guid iid, out IntPtr api);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetState(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetValue(IntPtr self, out long value);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string name, IntPtr file, uint flags);

    /// <returns>0 se il servizio risponde, altrimenti il codice di errore.</returns>
    public static int Run(TimeSpan? limit = null)
    {
        using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, Arg) { UseShellExecute = false, CreateNoWindow = true });
        if (p == null) return Failed;
        if (p.WaitForExit((int)(limit ?? TimeSpan.FromSeconds(90)).TotalMilliseconds)) return p.ExitCode;
        p.Kill();
        return Timeout;
    }

    /// <summary>Eseguito nel processo secondario.</summary>
    public static int Child()
    {
        try
        {
            const uint system32Only = 0x800;
            var dll = LoadLibraryEx("gameplatformservices.dll", IntPtr.Zero, system32Only);
            if (dll == IntPtr.Zero) return Marshal.GetHRForLastWin32Error();
            T F<T>(string n) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(dll, n));

            var hr = F<InitializeApi>("InitializeApiImpl")(1, 0x36);
            if (hr < 0) return hr;
            var query = F<QueryApi>("QueryApiImpl");

            hr = query(new("77c5d568-2a98-4985-9d84-e4013b6dd035"), new("b10599dc-bd0b-43c6-8bc9-5ad72d06c559"), out var init);
            if (hr < 0) return hr;
            var clock = Stopwatch.StartNew();
            while (Method<GetState>(init)(init) != 0)          // 0 = pronto
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(75)) return Failed;
                Thread.Sleep(5000);
            }
            Marshal.Release(init);

            hr = query(new("f3b076a1-161e-4fbd-ae64-070aa4a94821"), new("740d8287-1c6e-4abf-b6be-5760986ac3ce"), out var api);
            if (hr < 0) return hr;
            hr = Method<GetValue>(api)(api, out _);
            Marshal.Release(api);
            return hr < 0 ? hr : 0;
        }
        catch (Exception ex) { return ex.HResult; }
    }

    // Primo metodo dopo i tre di IUnknown.
    private static T Method<T>(IntPtr o) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), 3 * IntPtr.Size));
}
