# ABT Simulation Manager

Gestione delle stazioni di automazione simulate. La GUI apre i progetti e l’Helper gestisce QEMU, i dischi differenziali e le interfacce di rete. Assign e Load si eseguono in ABT Site.

## Aggiornare senza interrompere le AS

Le funzioni comuni avanzano in parallelo su Windows e Linux. Le due piattaforme mantengono pacchetti separati. Le AS avviate da **Windows 0.4.14** o **Linux 0.1.4** conservano processo QEMU, stato di esecuzione o pausa e collegamento di rete mentre riavvii o aggiorni GUI e Helper. I comandi tornano disponibili quando il nuovo Helper si ricollega. Puoi usare anche **Sessioni e riserve**.

Per il primo passaggio dalle versioni precedenti ferma le AS avviate con quelle versioni. Per le successive versioni compatibili non serve. **Ferma** chiude sempre la singola VM. Il riavvio del sistema operativo e la disconnessione della sessione utente Windows possono interrompere le simulazioni.

## Gestire le AS quando la GUI remota si disconnette

Da Windows 0.4.13 e Linux 0.1.2 l’Helper conserva sul proprio disco l’ultimo progetto di simulazione ricevuto da una GUI remota autorizzata. Nella GUI collegata all’Helper locale, apri **Progetto** e scegli **Progetto della GUI remota** oppure **Ultimo progetto remoto**. Dopo 15 secondi senza aggiornamenti cambia l’etichetta e la selezione resta valida. Puoi continuare a comandare le AS anche dopo aver chiuso il browser o la GUI remota.

La copia contiene i dati delle stazioni, comprese le descrizioni. L’Helper rilegge lo stato delle VM e delle interfacce a ogni aggiornamento. Il progetto rimane selezionabile al riavvio dell’Helper. Un nuovo progetto remoto sostituisce la copia. Per le AS di altri progetti usa **Sessioni e riserve**. Revocare o sostituire l’abbinamento cancella la copia attiva.

## Linux x64 · Anteprima

Con **Windows 0.4.16** e **Linux 0.1.7** la spia gialla distingue una risposta BACnet prima di Assign (istanza 4194303). La spia verde conferma l’istanza di progetto. Servono un IP attuale rilevato per il MAC della VM e un IPv4 compatibile sull’interfaccia. Linux ora supporta anche [un bridge condiviso con la gestione](https://github.com/Zer0one/ABT-Simulation-Manager/tree/main/Linux#una-sola-scheda-per-gestione-e-simulazione).

Con **Linux 0.1.6** o con **Windows 0.4.15** collegato a un Helper Linux 0.1.6, apri **Interfacce di rete** per scegliere un bridge Linux già configurato e aggiungere più IPv4 al bridge attivo. Il passaggio sposta le 25 TAP e richiede le AS ferme. Puoi cambiare gli indirizzi a VM accese. Il tooltip mostra l’IP osservato sulla TAP e la spia indica la risposta BACnet. Per collegare ABT Site esterno serve una porta del bridge sulla rete di prova. Leggi [configurazione e limiti](https://github.com/Zer0one/ABT-Simulation-Manager/tree/main/Linux#rete-di-simulazione).

Dalla 0.1.5 l’Helper Linux conserva la chiave Siemens per immagine di base, come su Windows. Dopo il primo aggiornamento apri **Chiavi Siemens**, inserisci la chiave e premi **Applica** una volta. Ritroverai lo stato **Configurata** dopo i riavvii. **Pulisci** rimuove la chiave per tutti i modelli della base corrente.

Per installare o aggiornare GUI e Helper su una macchina fisica o virtuale con systemd, esegui nella shell Linux

```bash
curl -fsSL https://raw.githubusercontent.com/Zer0one/ABT-Simulation-Manager/main/Linux/install.sh | sudo bash
sudo abt-manager access
```

La GUI parte al boot ed è raggiungibile su HTTPS alla porta 47891. Dalla 0.1.1 le nuove installazioni usano **admin** / **admin**. Usa una rete fidata e cambia la password con `sudo abt-manager passwd`. Gli aggiornamenti mantengono le credenziali esistenti.

Da Linux 0.1.3 la GUI permette di configurare **Accesso remoto a questo Helper** e di selezionare un Helper locale o remoto, Windows o Linux. I progetti si aprono da archivio oppure dalla GUI remota autorizzata. La GUI headless parte già in HTTPS sulla porta 47891. L’Helper richiede un abbinamento distinto.

Il pacchetto Linux ha una serie di release separata. Il primo collaudo è su Debian 12 con TAP su un bridge interno isolato. Leggi [requisiti, configurazione e limiti della versione Linux](https://github.com/Zer0one/ABT-Simulation-Manager/tree/main/Linux).

## Windows x64 · Installazione

1. Scarica [ABTSimManager-win-x64.zip dall’ultima release](https://github.com/Zer0one/ABT-Simulation-Manager/releases/latest) ed estrai la cartella.
2. Verifica di avere i runtime x64 .NET 8 Desktop e ASP.NET Core 8. Servono anche il simulatore Siemens già disponibile e il driver corrispondente alla modalità di rete scelta.
3. Apri **ABTSimGui.exe**. In modalità locale viene avviato anche **ABTSimHelper.exe**. Per l’uso in rete configura l’Helper dalla GUI locale del PC di simulazione.

La GUI rimane attiva anche se chiudi il browser. Dal menu dell’Helper nell’area di notifica, **Apri WebApp** riapre la pagina e **Ferma GUI** chiude il server lasciando attivi l’Helper e le AS.

## Windows · Aggiornamento

Dalla versione 0.4.9 il comando usa Windows PowerShell e scarica la release pubblica senza GitHub CLI o account GitHub. Se hai ancora il comando della 0.4.7 o 0.4.8, sostituisci una sola volta **Aggiorna da GitHub.cmd** con la copia inclusa nello ZIP più recente.

Nel menu dell’Helper nell’area di notifica scegli **Chiudi GUI e Helper**. Fai doppio clic su **Aggiorna da GitHub.cmd**, poi riapri il Manager. Il comando usa l’ultima release stabile, scarica lo ZIP nella cartella temporanea di Windows, ne verifica il digest e aggiorna solo i due eseguibili nella cartella corrente. Se usi cartelle diverse su più PC, ripeti l’aggiornamento in ciascuna cartella.

Il monitor di ciascuna AS e lo switch Npcap condiviso girano come **ABTSimVm.exe** in copie distinte per build nel profilo locale. Lasciali in esecuzione. Riapri il Manager con lo stesso account Windows. La GUI e l’Helper devono essere della stessa versione. I controllori già attivi conservano la versione con cui sono partiti fino alla chiusura delle rispettive VM.

## Windows · Sviluppo

Con l’SDK .NET 8 per Windows x64, chiudi il Manager e avvia PowerShell nella cartella del repository.

```powershell
.\Compila.ps1
.\Distribuzione\Crea-Release.ps1
```

Per pubblicare, usa un tag `vX.Y.Z` corrispondente alla versione del progetto e allega `Distribuzione\ABTSimManager-win-x64.zip` alla release GitHub. I test sono nella cartella `Prove`. Le prove che richiedono il simulatore vanno eseguite solo su una rete isolata.

Il repository contiene il codice del Manager e gli strumenti di compilazione. Archivi di progetto, immagini Siemens, chiavi, impostazioni utente e dischi delle stazioni restano sul PC dell’operatore.
