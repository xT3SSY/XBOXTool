namespace XBOXTool.Core;

/// <summary>Regole di GamingRepairTool per ritentare un'operazione dello Store, separate da Windows per poterle provare con errori simulati.</summary>
internal sealed class StoreRetry
{
    public required Func<CancellationToken, Task<bool>> Operation { get; init; }
    public required Func<CancellationToken, Task> CancelQueued { get; init; }
    /// <summary>Ripristina lo Store. Il primo argomento dice se lo Store è bloccato di certo; restituisce false se il ripristino non serve o è troppo recente.</summary>
    public required Func<bool, CancellationToken, Task<bool>> ResetStore { get; init; }
    /// <summary>Ripete l'operazione senza privilegi elevati; null se il processo non è elevato.</summary>
    public Func<CancellationToken, Task<bool>>? AsUser { get; init; }
    public required Action<string> Log { get; init; }
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    private const uint NoLogonSession = 0x80070520, Retry = 0x800704D5, StartHang = 0x8007042E;
    private const int MaxWait = 40;

    public static readonly HashSet<uint> Network = new()
    {
        0x80244021, 0x80244022, 0x8024402C, 0x80240438, 0x80072EFE, 0x80072EE2, 0x80072EFD, 0x80D03805, 0x80072EE7,
    };
    public static readonly HashSet<uint> Rpc = new()
    {
        0x800706BA, 0x800706BF, 0x800706A6, 0x8007071A, 0x80010007, 0x80010108,
        0x800706B5, 0x800706BB, 0x800706BE, 0x800706D9, 0x800706EF, 0x800706F1, 0x800706F2,
    };
    private static readonly HashSet<uint> Stuck = new() { 0x8000000B, 0x80070057, 0x80070102, 0x87E60002 };

    public async Task<bool> RunAsync(CancellationToken ct)
    {
        int retries = 10, network = 3, waited = 0;
        var reset = false;
        while (true)
        {
            try { return await Operation(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var hr = (uint)ex.HResult;
                if (hr == NoLogonSession && AsUser != null)
                {
                    Log("Microsoft Store non accetta la sessione da amministratore: ripeto come utente normale");
                    return await AsUser(ct);
                }
                if (hr == Retry)
                {
                    waited = 0;
                    if (--retries == 0) throw;
                    Log("Microsoft Store chiede di ripetere l'operazione");
                    continue;
                }
                if (Rpc.Contains(hr) || Network.Contains(hr))
                {
                    var wait = Rpc.Contains(hr) ? 4 : 20;
                    if (wait == 20) network--;
                    waited += wait;
                    // Inutile aspettare se poi non si riprova.
                    if (network == 0 || waited > MaxWait) throw;
                    Log($"Errore temporaneo 0x{hr:X8}: nuovo tentativo tra {wait} secondi");
                    await Delay(TimeSpan.FromSeconds(wait), ct);
                    continue;
                }
                var stuck = ex is TimeoutException || Stuck.Contains(hr);
                if ((stuck || hr == StartHang) && !reset)
                {
                    reset = true;
                    Log($"Microsoft Store è bloccato (0x{hr:X8})");
                    // Se lo Store è fermo anche l'annullamento può fallire: il ripristino va tentato comunque.
                    try { await CancelQueued(ct); }
                    catch (Exception e) when (e is not OperationCanceledException) { Log($"Annullamento non riuscito: {e.Message.Trim()}"); }
                    var done = false;
                    try { done = await ResetStore(stuck, ct); }
                    catch (Exception e) when (e is not OperationCanceledException) { Log($"Ripristino dello Store non riuscito: {e.Message.Trim()}"); }
                    if (done) continue;
                }
                throw;
            }
        }
    }
}
