# XBOXTool

Controlla e ripara i componenti Xbox su PC: app Xbox, Gaming Services, Game Bar, accesso Xbox Live, Microsoft Store e servizi di Windows.

> Programma **non ufficiale**, non affiliato a Microsoft né approvato da Microsoft. Xbox e Windows sono marchi di Microsoft.

![Schermata di XBOXTool](Assets/Schermata.png)

## Scaricare e usare

1. Scarica `XBOXTool.exe` dalla pagina **Releases** e aprilo: è un solo file, senza installazione e con .NET già incluso.
2. Il controllo parte da solo e non modifica nulla.
3. Attiva **Simulazione** e premi **Ripara** per vedere cosa farebbe, poi disattivala per eseguire davvero.

Serve Windows 10 2004 o successivo, a 64 bit. L'eseguibile non è firmato: SmartScreen può mostrare un avviso.

## Funzioni

- **Ripara**: corregge ciò che è guasto, prova ad avviare i servizi necessari e cerca gli aggiornamenti dei componenti.
- **Strumenti**: aggiornamento, reinstallazione di Gaming Services, ripristino dello Store, criteri di Windows Update, raccolta dei log.
- **Simulazione**: elenca le operazioni senza eseguirle.
- **Tracce**: durante riparazione, aggiornamento e reinstallazione registra eventi di Windows (massimo 5 MB per file).
- **Segnalazione**: se un'operazione fallisce chiede ogni volta se inviare l'errore e i log a Microsoft. Senza un sì non parte nulla.

Copie di sicurezza, log e tracce finiscono in `Documenti\XBOXTool`.

## Stato

Controlli e simulazioni sono stati provati. Le riparazioni reali **non sono ancora state provate su un PC guasto**: modificano servizi, driver e registro di Windows, quindi usale a tuo rischio e crea prima un punto di ripristino.

Il comportamento è ricavato dall'analisi di GamingRepairTool di Microsoft; il codice è scritto da zero. Per lo strumento ufficiale vedi la [guida Microsoft](https://aka.ms/GamingRepairToolHelp).

## Compilare

Con .NET SDK 8:

    dotnet publish -c Release -p:Portable=true -o dist

Senza `-p:Portable=true` si ottiene una versione più piccola che richiede .NET 8 Desktop Runtime.

| File in `Core` | Contenuto |
|---|---|
| `Diagnostics.cs`, `GamingProbe.cs` | controlli |
| `RepairEngine.cs` | riparazioni |
| `StoreInstaller.cs`, `StoreRetry.cs`, `UserHelper.cs` | installazioni dallo Store e tentativi |
| `Traces.cs`, `ErrorReport.cs` | tracce e segnalazioni |
| `Catalog.cs`, `ComKeys.cs` | dati |
| `SelfTest.cs` | prove, solo in Debug: `XBOXTool.exe --selftest <file>` |
