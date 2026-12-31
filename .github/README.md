# ABT Simulation Manager

Gestione delle stazioni di automazione simulate. La GUI apre i progetti e l’Helper gestisce QEMU, i dischi differenziali e le interfacce di rete. Assign e Load si eseguono in ABT Site.

Per usare tutte le funzioni aggiorna entrambi i sistemi a **Windows 0.4.40** e **Linux 0.1.34**.

Se appare **Helper occupato**, puoi continuare a premere **Avvia**, **Ferma**, **Pausa**, **Riprendi** e **Riavvia** sulle altre AS disponibili. La GUI mostra **In attesa** e invia il comando solo dopo aver verificato lo stato aggiornato della stazione. Se lo stato è cambiato, scarta il comando. Cambiare progetto o Helper annulla quelli ancora in coda. Restano attive fino a quattro richieste contemporanee.

Il pack privato PXG3 1.2 include una coda per i file ricevuti da FIN. La coda è attiva anche con cache spenta. I pack 1.0 e 1.1 restano utilizzabili. Prima di sostituire il pack ferma le WS della famiglia interessata. Il Manager verifica il manifesto firmato dei pack dalla 1.2. Le revisioni compatibili del caricatore FIN e della cache si distribuiscono con il solo file `.abtruntime`, senza aggiornare di nuovo il Manager.

Per accelerare le riaperture del Graphics Builder sui PXG3 simulati, importa il pack privato PXG3 1.1 o successivo e abilita **Cache componenti FIN**. Su Linux è in **QEMU → Ottimizzazioni**, su Windows in **Chiavi Siemens → Ottimizzazioni · PXG3**. Puoi cambiare la scelta per una singola WS in **Stazioni**. La cache è disattivata di default. Se il PXG3 è acceso, usa **Ferma** e poi **Avvia** quando puoi interromperlo.

In **Durata FIN** inserisci un numero intero da 1 a 1.440 minuti e premi **Applica** o Invio. Il valore predefinito è **2 minuti (120 secondi)**. La durata è comune ai PXG3 con cache attiva, anche quando la abiliti per una sola WS. Per applicare una modifica a una WS già accesa, usa **Ferma** e poi **Avvia**. Il comando **Riavvia** mantiene il processo QEMU e la durata precedente. Il pack 1.1 già installato resta valido.

Il tempo decorre dalla lettura completa del catalogo. Riaprire il Builder non prolunga la scadenza. Dopo un Load o una modifica alle librerie, premi **Svuota cache FIN** nell’estensione [Chrome](../Chrome/README.md#cache-fin-dei-pxg3) dalla pagina operatore o dal Builder collegato. Alla prossima apertura con **Edit**, FIN rileggerà i componenti. Senza estensione puoi salvare il lavoro, chiudere il Builder e ricaricare la pagina operatore con **F5**.

Da **Edit**, la prima apertura scarica l’intero catalogo. Fino alla scadenza le riaperture dalla stessa finestra operatore possono riutilizzare i componenti in memoria. FIN controlla l’utente e rilegge i modelli ogni volta. [Dettagli e limiti](../Linux/README.md#cache-componenti-fin).

Per mostrare nomi brevi o descrizioni nell’albero Equipments di Graphics Builder usa [FIN · Etichette Equipments](../Chrome/README.md). L’estensione Chrome ha un pacchetto separato e funziona anche sui PXG3 fisici.

Su Linux, in **QEMU → Ottimizzazioni**, puoi attivare la cache TCG da 256 MiB e l’affinità CPU fissa separatamente per PXC e PXG3. In **Stazioni → Ottimizzazioni** puoi personalizzare una o entrambe le scelte per una singola AS. Le modifiche valgono dal prossimo avvio del processo QEMU. [Uso e dettagli](../Linux/README.md#qemu).

## Comandi di progetto e profili delle AS

Nella pagina **Stazioni**, i comandi accanto al filtro agiscono sull’intero progetto selezionato, comprese le righe nascoste dal filtro. Sono disponibili anche da una GUI remota autorizzata. La vista aggregata delle sessioni mantiene i soli comandi individuali.

- **Pausa** sospende le VM in esecuzione e memorizza le sessioni sospese. Le AS che erano già in pausa restano escluse.
- **Riprendi** invia il comando a tutte le sessioni memorizzate senza una scansione preliminare. L’AS ferma resta ferma e quella già in esecuzione continua senza errori. Se la spegni e la riavvii, la nuova sessione resta esclusa. Se la riprendi e la rimetti in pausa nella stessa sessione, il comando collettivo la riprende. L’Helper svuota l’elenco anche se una AS non risponde e segnala le AS da verificare singolarmente.
- **Ferma** chiude le VM in esecuzione e in pausa. L’Helper ricorda per ogni progetto solo le AS che il comando ha effettivamente fermato. L’elenco si perde al riavvio dell’Helper.
- **Avvia** riaccende le AS dell’ultimo **Ferma** ancora ferme e avviabili. Se una AS era in pausa prima dell’arresto, riparte in esecuzione. Le AS avviate manualmente o in pausa al momento del comando restano come sono. In caso di errore puoi riprovare con **Avvia**.
- Per includere anche le AS che erano già ferme, apri la freccia accanto al pulsante e scegli **Avvia tutte**. La conferma preseleziona tutte le AS avviabili del progetto. Togli la spunta a quelle da escludere. Entrambe le modalità di avvio rispettano l’intervallo configurato sull’Helper.
- **Riavvia** esegue il reset delle sole VM in esecuzione, con l’intervallo tra gli avvii dell’Helper. Le AS ferme o in pausa restano come sono.

La pausa mantiene impegnate la RAM e le interfacce di rete. Puoi cambiare progetto o chiudere la GUI. L’elenco resta in memoria fino al riavvio dell’Helper. Dopo il solo riavvio dell’Helper le VM sospese si possono riprendere singolarmente. Dopo il riavvio dell’host le VM in pausa restano spente.

Nella colonna **Profilo**, a PXC ferma e con un pack valido, la voce **Predefinito · Siemens** o **Predefinito · Unofficial Pack PXC** segue il profilo generale in **Chiavi Siemens**. Per fissare il profilo di una singola AS, scegli **Siemens** o **Unofficial Pack PXC**. L’Helper conserva la preferenza per progetto e AS anche per gli avvii automatici. Il campo è grigio per i PXG3, per le PXC senza pack e quando la VM è attiva o impegnata.

## Riavvio automatico delle AS

Apri il pannello **Helper** nella GUI locale o in una GUI remota già autorizzata. Seleziona **Riavvia automaticamente le AS precedentemente in esecuzione**. L’opzione è disattivata nelle nuove installazioni. Quando la attivi, l’Helper a cui sei collegato memorizza le AS già in esecuzione sulla sua macchina. **Ferma** e **Pausa** le escludono. **Avvia** e **Riprendi** le includono nuovamente.

In **Intervallo tra gli avvii** inserisci un numero intero da **0 a 300 secondi** e premi **Applica** o Invio. Il valore predefinito è **3 secondi**. Tutte le GUI collegate allo stesso Helper condividono entrambe le impostazioni.

All’avvio l’Helper si ricollega alle VM già attive e avvia le altre dai dischi esistenti, una alla volta. La prima AS parte senza ritardo aggiuntivo. Per le successive l’intervallo decorre dalla fine del comando **Avvia** precedente, indipendentemente dalla risposta BACnet. Con **0** l’Helper passa subito alla AS successiva. Se cambi l’intervallo durante l’attesa, l’Helper tiene conto del tempo già trascorso.

La GUI può restare chiusa. Il programma riparte dall’ultimo salvataggio su disco e lo stato in RAM si perde. La spia BACnet indica quando la AS risponde.

Il pannello mostra quante AS sono memorizzate e segnala eventuali problemi con il disco, la chiave o la rete. Se l’avvio fallisce, verifica il problema prima di usare **Avvia**. Disattivando l’opzione cancelli l’elenco e annulli gli avvii ancora in attesa. Le VM già in esecuzione restano accese. Se più Helper hanno una copia della stessa AS, abilita la ripartenza su uno solo per evitare conflitti in rete.

Su Windows l’opzione registra l’avvio dell’Helper all’accesso dell’utente. Mantieni disponibile il percorso dell’eseguibile, soprattutto se si trova in una cartella condivisa. Disattivandola rimuovi anche l’avvio all’accesso. Su Linux l’Helper parte con il servizio systemd.

Per configurare Windows da terminale, con l’Helper locale in esecuzione, usa `ABTSimGui.exe --local-auto-start on`. Sostituisci `on` con `off` per disattivare l’opzione o con `status` per leggerla. Il comando usa il canale locale della GUI e lascia invariata la connessione a un eventuale Helper remoto.

## Trasferire il simulatore o una stazione

### Unofficial Pack PXC e PXG3

Nella GUI collegata all’Helper locale, apri **Chiavi Siemens → Unofficial Pack**. Premi **Importa** e scegli un file `.abtruntime`. Il Manager riconosce la famiglia e aggiorna solo quella. Nella stessa sezione trovi versione, modelli, **Esporta** e **Rimuovi** per ogni pack installato. Con un Helper remoto puoi consultare l’elenco e il profilo attivo.

Le PXC in esecuzione con **Siemens** lasciano libero il pack PXC. Per cambiare il profilo generale devi fermare tutte le PXC di tutti i progetti, comprese quelle in pausa, e attendere la fine delle operazioni in corso.

Se le VM usano il pack PXC o PXG3, puoi esportarlo mentre sono attive. Prima di aggiornarlo o rimuoverlo devi fermare le VM che lo utilizzano. Le VM dell’altra famiglia possono restare in funzione. La rimozione conserva i dischi delle stazioni.

**PXC** · Il profilo generale iniziale è **Siemens**. L’impostazione generale riguarda solo le stazioni su **Predefinito**. Se rimuovi il pack, le AS impostate esplicitamente su **Unofficial Pack PXC** tornano a **Predefinito** e il profilo generale torna a Siemens. Le scelte esplicite Siemens restano memorizzate. Il profilo sperimentale richiede la base e il kernel Siemens compatibili e usa un livello in sola lettura. Se un disco della AS copre l’area del profilo, il Manager blocca l’avvio e conserva il disco.

**PXG3.W100-2** · Le stazioni compaiono dopo l’importazione del pack. Il Manager riconosce anche le installazioni PXG3 della versione precedente. Per riusare i dischi esistenti importa la stessa base. Il trasferimento dei singoli PXG3 tramite `.abtsim` rimane escluso. Su Windows QEMU AArch64, qemu-img e qemu-io provengono dal simulatore ufficiale.

Le stazioni compatibili nel progetto compaiono dopo l’importazione. Il seriale è inizializzato sul disco della singola VM. Esegui Assign e Load da ABT Site, su una rete di prova senza conflitti. Il profilo comprende RTC virtuale e porta Ethernet. La verifica del Clear Device dopo operazioni ripetute è ancora aperta.

I pack sono file privati, distribuiti separatamente dalle release del Manager.

### Stazioni

In **Stazioni**, passa sul nome della AS per vedere i dati. Fai clic sulla ⓘ per tenere aperto il riquadro, selezionare il testo o copiare un singolo valore. **Copia tutto** include il codice AS e una riga per campo, con etichetta e valore separati da una tabulazione. Per chiudere usa **Esc**, la ×, la stessa ⓘ o un clic esterno.

**PID QEMU** identifica il processo della VM sulla macchina dell’Helper, anche quando ti colleghi da remoto. Se la VM è ferma o l’Helper non ha confermato il processo, il campo mostra **—**.

Passa il mouse sulla voce della colonna **VM QEMU** per leggere il significato degli stati della VM e delle operazioni in corso. Il tooltip resta disponibile anche durante l’avvio e gli altri comandi. La spia mostra l’esito della verifica BACnet e il relativo dettaglio.

Quando avvii o fermi una AS, la sua riga indica l’operazione in corso. Puoi usare il filtro, cambiare pagina, controllare le spie e comandare altre AS. L’Helper rifiuta un secondo comando sulla stessa AS anche se arriva da un’altra GUI.

Ogni scheda del browser invia fino a quattro comandi contemporaneamente. Gli altri mostrano **In attesa…** per lasciare spazio agli aggiornamenti di stato. Cambiando progetto vengono annullati solo i comandi ancora in coda. Per cambiare Helper attendi la conclusione dei comandi inviati.

Il riquadro della stazione mostra subito il MAC della VM e un seriale calcolato anche a VM ferma. La regola iniziale è stata verificata su PXC7.E400L. Appena la AS risponde, l’Helper legge il seriale via BACnet anche prima di **Assign** e lo legge di nuovo quando riconosce l’istanza di progetto. Il valore comunicato dalla AS ha la precedenza per la sessione, anche in pausa. La spia continua a indicare se la AS è ancora da assegnare.

| File | Cosa contiene | Come usarlo |
|---|---|---|
| `.abtruntime` | QEMU per Windows, kernel, base e catalogo dei modelli | Usa **Chiavi Siemens → Esporta simulatore** su Windows. Su Linux è disponibile solo **Importa simulatore** con l’Helper locale. Linux usa il proprio QEMU e scarta i binari Windows. Per preparare un altro host Windows conserva il pacchetto originale. |
| `.ABTArchive` | Progetto ABT | Con **Apri archivio** le due GUI riconoscono lo stesso file dal contenuto. Su Linux l’altra sorgente è **Progetto aperto sulla GUI remota**, disponibile anche dalla cache locale. |
| `.abtsim` | Disco differenziale e dati identificativi di una AS | Nella riga della AS ferma scegli **Esporta** e sulla destinazione **Importa**. Il trasferimento funziona in entrambe le direzioni fra Linux e Windows. Servono lo stesso progetto, la stessa stazione e una base compatibile. |

Per i dischi creati con un vecchio ID Windows, riapri l’archivio originale nella GUI Windows dalla posizione iniziale. Vedi [compatibilità e trasferimento dei dischi](https://github.com/Zer0one/ABT-Simulation-Manager/tree/main/Linux#trasferire-una-as).

## Aggiornare senza interrompere le AS

Le funzioni comuni avanzano in parallelo su Windows e Linux. Le due piattaforme mantengono pacchetti separati. Le AS avviate da **Windows 0.4.14** o **Linux 0.1.4** conservano processo QEMU, stato di esecuzione o pausa e collegamento di rete mentre riavvii o aggiorni GUI e Helper. I comandi tornano disponibili quando il nuovo Helper si ricollega. Puoi usare anche **Sessioni e riserve**.

Per il primo passaggio dalle versioni precedenti ferma le AS avviate con quelle versioni. Il riavvio del sistema operativo e la disconnessione della sessione utente Windows possono interrompere le simulazioni.

**Ferma** invia `quit` alla singola VM. Se QEMU resta in esecuzione e il controllore lo consente, premi di nuovo **Ferma** e conferma **Forza chiusura**. Le ultime scritture potrebbero andare perse. Su Linux i controllori precedenti alla 0.1.8 acquisiscono questa funzione solo dopo aver fermato e avviato di nuovo la AS.

## Gestire le AS quando la GUI remota si disconnette

L’Helper conserva sul proprio disco l’ultimo progetto di simulazione ricevuto da una GUI remota autorizzata. Nella GUI collegata all’Helper locale, apri **Progetto** e scegli **Progetto della GUI remota** su Windows o **Progetto aperto sulla GUI remota** su Linux. Dopo 15 secondi senza aggiornamenti l’etichetta diventa **Ultimo progetto remoto** e la selezione resta valida. Puoi continuare a comandare le AS anche dopo aver chiuso il browser o la GUI remota.

La copia contiene i dati delle stazioni, comprese le descrizioni. L’Helper rilegge lo stato delle VM e delle interfacce a ogni aggiornamento. Il progetto rimane selezionabile al riavvio dell’Helper. Un nuovo progetto remoto sostituisce la copia. Per le AS di altri progetti usa **Sessioni e riserve**. Revocare o sostituire l’abbinamento cancella la copia attiva.

## Linux x64 · Anteprima

Su Debian x64 la scheda **QEMU** gestisce una versione ARM alla volta tramite APT. Con QEMU già installata, **Importa simulatore** carica soltanto le VM. In sua assenza puoi scegliere **Solo VM** o installare la versione compatibile più vicina a quella del pacchetto, se disponibile. [Guida Linux](../Linux/README.md).

Per installare o aggiornare GUI e Helper su una macchina fisica o virtuale con systemd, esegui nella shell Linux

```bash
curl -fsSL https://raw.githubusercontent.com/Zer0one/ABT-Simulation-Manager/main/Linux/install.sh | sudo bash
sudo abt-manager access
```

La GUI parte al boot ed è raggiungibile su HTTPS alla porta 47891. Dalla 0.1.1 le nuove installazioni usano **admin** / **admin**. Usa una rete fidata e cambia la password con `sudo abt-manager passwd`. Gli aggiornamenti mantengono le credenziali esistenti.

Dal menu **Helper** puoi selezionare un Helper locale o remoto, Windows o Linux. **Accesso remoto a questo Helper** richiede un abbinamento distinto. Con l’Helper locale puoi anche cambiare la **Cartella dati Helper** a VM ferme. I dischi esistenti restano al loro posto.

In **Interfacce di rete** puoi gestire le TAP, scegliere il bridge e aggiungere più IPv4. All’avvio di una AS in automatico l’Helper riusa una TAP libera o ne crea una. La numerazione arriva a `ABTSimTAP9999`. Il numero di AS eseguibili dipende dalle risorse dell’host. Per raggiungerle da ABT Site esterno serve un bridge con una porta verso la LAN di simulazione. Leggi [requisiti e configurazione Linux](https://github.com/Zer0one/ABT-Simulation-Manager/tree/main/Linux).

La spia gialla può indicare una risposta BACnet prima di Assign (istanza 4194303). La spia verde conferma l’istanza di progetto. Il tooltip indica l’IP osservato e il motivo dello stato.

Se una AS ha sia un IPv4 principale sia un Auto-IP `169.254.x.x`, l’Helper riprova prima il principale anche dopo un periodo senza traffico. Verifica il MAC e la risposta BACnet prima di confermare l’indirizzo recuperato. Dopo Assign o un cambio DHCP ha precedenza il nuovo IPv4 principale rilevato sulla AS.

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
