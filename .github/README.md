# ABT Simulation Manager

Gestione delle stazioni di automazione simulate in Windows x64. La GUI apre i progetti ABT locali o gli archivi. L’Helper gestisce i processi QEMU, i dischi differenziali e le interfacce TAP o Npcap. Assign e Load si eseguono in ABT Site.

## Installazione

1. Scarica [ABTSimManager-win-x64.zip dall’ultima release](https://github.com/Zer0one/ABT-Simulation-Manager/releases/latest) ed estrai la cartella.
2. Verifica di avere i runtime x64 .NET 8 Desktop e ASP.NET Core 8. Servono anche il simulatore Siemens già disponibile e il driver corrispondente alla modalità di rete scelta.
3. Apri **ABTSimGui.exe**. In modalità locale viene avviato anche **ABTSimHelper.exe**. Per l’uso in rete configura l’Helper dalla GUI locale del PC di simulazione.

La GUI rimane attiva anche se chiudi il browser. Dal menu dell’Helper nell’area di notifica, **Apri WebApp** riapre la pagina e **Ferma GUI** chiude il server lasciando attivi l’Helper e le AS.

## Aggiornamento

Dalla versione 0.4.9 il comando usa Windows PowerShell e scarica la release pubblica senza GitHub CLI o account GitHub. Se hai ancora il comando della 0.4.7 o 0.4.8, sostituisci una sola volta **Aggiorna da GitHub.cmd** con la copia inclusa nello ZIP più recente.

Ferma le AS. Nel menu dell’Helper nell’area di notifica scegli **Chiudi GUI e Helper**. Fai doppio clic su **Aggiorna da GitHub.cmd**, poi riapri il Manager. Il comando usa l’ultima release stabile, scarica lo ZIP nella cartella temporanea di Windows, ne verifica il digest e aggiorna solo i due eseguibili nella cartella corrente. Se usi cartelle diverse su più PC, ripeti l’aggiornamento in ciascuna cartella.

## Sviluppo

Con l’SDK .NET 8 per Windows x64, chiudi il Manager e avvia PowerShell nella cartella del repository.

```powershell
.\Compila.ps1
.\Distribuzione\Crea-Release.ps1
```

Per pubblicare, usa un tag `vX.Y.Z` corrispondente alla versione del progetto e allega `Distribuzione\ABTSimManager-win-x64.zip` alla release GitHub. I test sono nella cartella `Prove`. Le prove che richiedono il simulatore vanno eseguite solo su un banco isolato.

Il repository contiene il codice del Manager e gli strumenti di compilazione. Archivi di progetto, immagini Siemens, chiavi, impostazioni utente e dischi delle stazioni restano sul PC dell’operatore.
