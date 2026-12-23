# Verifica del seriale in isolamento

La prova legge la proprietà BACnet `Serial_Number` (372) prima di Assign. Registra il MAC impostato in QEMU e il seriale restituito dalla VM. Confronta la lettura con il comportamento osservato sulla PXC7.E400L virtuale. Al primo avvio ci si aspetta `20` seguito dagli ultimi quattro byte del MAC in esadecimale maiuscolo. Il disco già inizializzato deve mantenere il suo seriale.

## Esecuzione

Servono il profilo Windows di prova con il simulatore e la chiave già configurati e l’SDK .NET 8. Dalla cartella del Manager, con le altre prove di simulazione ferme, usare PowerShell.

```powershell
dotnet build .\Prove\SerialeIsolato\SerialeIsolato.csproj -c Release
dotnet run --project .\Prove\SerialeIsolato\SerialeIsolato.csproj -c Release --no-build -- --isolated
```

Con `--isolated` si esegue un solo avvio con MAC sintetico `02:62:AF:37:49:BC`. Per confrontare due avvii consecutivi sullo stesso disco, sostituire il comando `dotnet run` con il seguente.

```powershell
dotnet run --project .\Prove\SerialeIsolato\SerialeIsolato.csproj -c Release --no-build -- --compare-mac
```

La prova chiude la prima VM, controlla il disco e riavvia lo stesso modello con MAC `02:62:AF:37:49:BD`. Mostra se il seriale è cambiato.

Per il controllo finale, partire con il secondo MAC su un nuovo disco.

```powershell
dotnet run --project .\Prove\SerialeIsolato\SerialeIsolato.csproj -c Release --no-build -- --isolated-b
```

## Confronto con il profilo PXG3

Per la PXC di riferimento usare `--reference`. Per il PXG3 usare `--custom` con il percorso della cartella dati di prova che contiene `Runtime\UnofficialPack`. Il percorso riguarda solo il processo del test. Servono un profilo compatibile con il segnaposto per il seriale, QEMU ARM64 e qemu-io. Eseguire i comandi separatamente.

```powershell
dotnet run --project .\Prove\SerialeIsolato\SerialeIsolato.csproj -c Release --no-build -- --reference
dotnet run --project .\Prove\SerialeIsolato\SerialeIsolato.csproj -c Release --no-build -- --custom "$cartellaProva"
dotnet run --project .\Prove\SerialeIsolato\SerialeIsolato.csproj -c Release --no-build -- --custom-b "$cartellaProva"
dotnet run --project .\Prove\SerialeIsolato\SerialeIsolato.csproj -c Release --no-build -- --custom-clock "$cartellaProva"
```

Con `--custom-clock` si usa un nuovo disco e il secondo MAC. Dopo il seriale, il test legge `Local_Time` (57) ogni cinque secondi. Confronta la prima risposta con UTC e ora locale del PC, sceglie il riferimento più vicino e lo mantiene fisso. Richiede almeno 12 campioni entro tre secondi di scarto, con l’ultima risposta ad almeno otto minuti dall’avvio. Il timeout di questa prova è 600 secondi. Il test rileva salti dell’ora ma non certifica il fuso impostato né la sincronizzazione con un Time Manager esterno.

| Prova | MAC iniziale | Seriale atteso |
|---|---|---|
| PXC di riferimento e PXG3 nuovo | `02:50:8A:7D:41:3B` | `208A7D413B` |
| Secondo avvio dello stesso PXG3 con MAC diverso | `02:62:AF:37:49:BD` al riavvio | `208A7D413B` |
| PXG3 su altro disco nuovo con `--custom-b` | `02:62:AF:37:49:BD` | `20AF3749BD` |

Il test usa solo MAC locali di prova. Il formato osservato sulle PXC virtuali non descrive i numeri di serie dei dispositivi fisici.

## Perimetro e ripristino

- Il processo `Guest` del Manager avvia QEMU con la base originale in sola lettura e un differenziale nuovo in una cartella temporanea dedicata.
- Una singola connessione TCP su `127.0.0.1` trasporta i frame Ethernet tra QEMU e un peer in memoria. Il peer individua l’Auto-IP, risponde ad ARP per il proprio indirizzo simulato e legge il seriale via BACnet. Il destinatario è la VM di prova. Nessun collegamento a TAP, Npcap o rete fisica, nessuna modifica alle interfacce Windows, nessun Assign o Load.
- Il limite di 350 secondi si applica a ciascun avvio e alla relativa lettura. Alla conclusione, anche su timeout, il Manager richiede l’uscita del solo QEMU di prova e rilascia il relativo job Windows. La procedura elimina il differenziale e le cartelle temporanee create. Attendere la conferma di pulizia. Un’interruzione esterna del processo può lasciare una cartella `ABTSimSerial-*` sotto `%TEMP%`.
- Il risultato riguarda il modello, l’immagine e i MAC provati.

| Codice di uscita | Esito |
|---|---|
| 0 | Seriali conformi per tutti gli avvii richiesti e pulizia conclusa |
| 1 | Prova incompleta, timeout o errore di pulizia |
| 2 | Argomento di avvio mancante o diverso |
