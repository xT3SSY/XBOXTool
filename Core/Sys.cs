using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;

namespace XBOXTool.Core;

internal enum SvcState { Missing, Disabled, Stopped, Running, Other }

internal static class Sys
{
    public static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
    public static readonly int Build = Environment.OSVersion.Version.Build;

    public static bool IsAdmin
    {
        get { using var id = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }
    }

    public static string UserSid { get { using var id = WindowsIdentity.GetCurrent(); return id.User?.Value ?? ""; } }

    public static RegistryKey Hklm => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    public static bool KeyExists(string path) { using var h = Hklm; using var k = h.OpenSubKey(path); return k != null; }

    public static object? Value(string path, string name) { using var h = Hklm; using var k = h.OpenSubKey(path); return k?.GetValue(name); }

    public static SvcState Service(string name)
    {
        try
        {
            using var s = new ServiceController(name);
            var status = s.Status;
            if (s.StartType == ServiceStartMode.Disabled) return SvcState.Disabled;
            return status switch
            {
                ServiceControllerStatus.Running => SvcState.Running,
                ServiceControllerStatus.Stopped => SvcState.Stopped,
                _ => SvcState.Other
            };
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1060 }) { return SvcState.Missing; }
        catch (InvalidOperationException) { return SvcState.Other; }
    }

    public static void Start(string name, TimeSpan timeout)
    {
        using var s = new ServiceController(name);
        if (s.Status == ServiceControllerStatus.Running) return;
        if (s.Status != ServiceControllerStatus.StartPending) s.Start();
        s.WaitForStatus(ServiceControllerStatus.Running, timeout);
    }

    /// <summary>true se il servizio parte o è già attivo; un rifiuto per permessi non indica un guasto.</summary>
    public static bool CanStart(string name)
    {
        try { Start(name, TimeSpan.FromSeconds(15)); return true; }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 5 }) { return true; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException) { return false; }
    }

    public static void Stop(string name, TimeSpan timeout)
    {
        using var s = new ServiceController(name);
        if (s.Status == ServiceControllerStatus.Stopped || !s.CanStop) return;
        s.Stop();
        s.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
    }

    /// <summary>Esegue un programma di sistema con percorso completo, senza passare da una shell.</summary>
    public static async Task<(int Code, string Output)> RunAsync(string exe, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct, bool window = false)
    {
        var psi = new ProcessStartInfo(Path.Combine(System32, exe))
        {
            UseShellExecute = false, CreateNoWindow = !window, WorkingDirectory = System32,
            RedirectStandardOutput = !window, RedirectStandardError = !window
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Impossibile avviare {exe}");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var o = window ? Task.FromResult("") : p.StandardOutput.ReadToEndAsync(cts.Token);
            var e = window ? Task.FromResult("") : p.StandardError.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, await o + await e);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            ct.ThrowIfCancellationRequested();
            throw new System.TimeoutException($"{exe} non ha risposto entro {timeout.TotalSeconds:0} secondi");
        }
    }

    public static void Open(string uri)
    {
        using var _ = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }
}
