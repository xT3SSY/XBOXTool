using System.IO;

namespace XBOXTool.Core;

/// <summary>Tracce ETW registrate durante una riparazione, con gli stessi provider di GamingRepairTool. Restano sul PC.</summary>
internal sealed class Traces
{
    public static string Folder => Path.Combine(RepairEngine.DataFolder, "Tracce");
    private const string Prefix = "XBOXTool_";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private readonly List<string> _running = new();

    public static readonly string[] Apps =
    {
        "ba723d81-0d0c-4f1e-80c8-54740f508ddf", "fe0ab4b4-19b6-485b-89bb-60fd931fdd56", "9b9cb5f6-76f7-5daa-cd46-536646cceb40", "d7c4072e-0fe3-580c-7ea5-5367644777ba",
        "f1ef270a-0d32-4352-ba52-dbab41e1d859", "fa386406-8e25-47f7-a03f-413635a55dc0", "eadb8f1b-577d-4d09-8104-b61a3d9036e5", "fe762fb1-341a-4dd4-b399-be1868b3d918",
        "b89fa39d-0d71-41c6-ba55-effb40eb2098", "b749553b-d950-5e03-6282-3145a61b1002", "05f95efe-7f75-49c7-a994-60a55cc09571", "68df64c5-44d1-4db9-9ac1-87628a83b30d",
        "bf4c9654-66d1-5720-7b51-d2ae226735ea", "3d658ea9-b286-4026-adab-1a5e159b29c9", "0e71a49b-ca69-5999-a395-626493eb0cbd", "cf69df80-7690-41da-99c9-186e46860e7d",
        "a9f17d57-43d6-498c-94e4-eb0e9e7e19c2", "b16d37f8-5c56-47ca-9ee0-7575347ebe5f", "724a3824-7387-449a-825e-b135f2ca4c57", "f10f4696-dd8a-40f0-90be-cd013d0db9c7",
    };
    public static readonly string[] Services =
    {
        "6545939f-3398-411a-88b7-6a8914b8cec7", "ebcca1c2-ab46-4a1d-8c2a-906c2ff25f39", "b8ddcea7-b520-4909-bceb-e0170c9f0e99",
        "06184c97-5201-480e-92af-3a3626c5b140", "0063715b-eeda-4007-9429-ad526f62696e",
    };
    public static readonly string[] Com = { "1aff6089-e863-4d36-bdfd-3581f07440be", "bda92ae8-9f11-4d49-ba1d-a4c2abca692e", "9474a749-a989-4f52-9f45-5b20247e4f01" };

    public bool Has(string name) => _running.Contains(name);

    /// <returns>Quanti provider Windows non ha permesso di registrare.</returns>
    public async Task<int> StartAsync(string name, string[] providers, string? folder = null)
    {
        folder ??= Folder;
        Directory.CreateDirectory(folder);
        await StopSessionAsync(name);                             // eventuale sessione rimasta da un arresto improvviso
        var etl = Path.Combine(folder, name + ".etl");
        var list = Path.Combine(folder, name + ".provider");
        const string all = "0xffffffffffffffff";
        // File circolare di 5 MB: la traccia non può riempire il disco.
        Task<(int Code, string Output)> Start(params string[] source)
        {
            File.Delete(etl);
            return Logman(new[] { "start", Prefix + name }.Concat(source).Concat(new[] { "-o", etl, "-mode", "circular", "-max", "5", "-bs", "256", "-ets" }));
        }
        try
        {
            await File.WriteAllLinesAsync(list, providers.Select(g => $"{{{g}}} {all} 5"));
            if ((await Start("-pf", list)).Code == 0) { _running.Add(name); return 0; }

            // Basta un provider negato per far fallire tutto, lasciando però la sessione aperta: si riparte uno alla volta.
            await StopSessionAsync(name);
            var (on, denied, error) = (false, 0, "");
            foreach (var g in providers)
            {
                var source = new[] { "-p", $"{{{g}}}", all, "5" };
                Task<(int Code, string Output)> Enable() => on ? Logman(new[] { "update", "trace", Prefix + name }.Concat(source).Append("-ets")) : Start(source);
                var (code, output) = await Enable();
                if (code != 0)                                    // con il PC occupato logman a volte rifiuta un provider consentito
                {
                    if (!on) await StopSessionAsync(name);
                    await Task.Delay(300);
                    (code, output) = await Enable();
                }
                if (code == 0) { if (!on) _running.Add(name); on = true; continue; }
                denied++; error = output;
                if (!on) await StopSessionAsync(name);
            }
            return on ? denied : throw new IOException(error.Trim().ReplaceLineEndings(" "));
        }
        finally { File.Delete(list); }
    }

    private static Task<(int Code, string Output)> Logman(IEnumerable<string> args) => Sys.RunAsync("logman.exe", args, Limit, default);

    public async Task StopAsync()
    {
        foreach (var n in _running.ToList()) { await StopSessionAsync(n); _running.Remove(n); }
    }

    private static Task<(int Code, string Output)> StopSessionAsync(string name) => Logman(new[] { "stop", Prefix + name, "-ets" });
}
