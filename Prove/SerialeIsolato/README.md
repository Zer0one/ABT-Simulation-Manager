# Verifica del seriale in isolamento

La prova legge la proprietà BACnet `Serial_Number` di una PXC7.E400L senza Assign. Registra il MAC impostato in QEMU e il seriale restituito dalla VM. Non presuppone un formato o una corrispondenza tra i due valori.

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

Senza una delle tre opzioni la prova termina prima di avviare QEMU.

## Perimetro e ripristino

- Il processo `Guest` del Manager avvia QEMU con la base originale in sola lettura e un differenziale nuovo in una cartella temporanea dedicata.
- Una singola connessione TCP su `127.0.0.1` trasporta i frame Ethernet tra QEMU e un peer in memoria. Il peer individua l’Auto-IP, risponde ad ARP per il proprio indirizzo simulato e legge il seriale via BACnet. Il destinatario è la VM di prova. Nessun collegamento a TAP, Npcap o rete fisica, nessuna modifica alle interfacce Windows, nessun Assign o Load.
- Il limite di 350 secondi si applica a ciascun avvio e alla relativa lettura. Alla conclusione, anche su timeout, il Manager richiede l’uscita del solo QEMU di prova e rilascia il relativo job Windows. La procedura elimina il differenziale e le cartelle temporanee create. Attendere la conferma di pulizia. Un’interruzione esterna del processo può lasciare una cartella `ABTSimSerial-*` sotto `%TEMP%`.
- Il risultato riguarda il modello, l’immagine e i MAC provati.

| Codice di uscita | Esito |
|---|---|
| 0 | Seriali letti per tutti gli avvii richiesti e pulizia conclusa |
| 1 | Prova incompleta, timeout o errore di pulizia |
| 2 | Argomento di avvio mancante o diverso |
