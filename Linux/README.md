# ABT Simulation Manager · Linux x64

**Linux 0.1.34** · Anteprima per macchine fisiche e virtuali. GUI web e Helper sono servizi systemd separati. Il pacchetto contiene il runtime .NET 8 e si può installare anche senza QEMU ARM. Proxmox è facoltativo. Per il collegamento con Windows e il trasferimento delle AS usa **Windows 0.4.40**.

Se appare **Helper occupato**, puoi continuare a premere **Avvia**, **Ferma**, **Pausa**, **Riprendi** e **Riavvia** sulle altre AS disponibili. La GUI mostra **In attesa** e invia il comando solo dopo aver verificato lo stato aggiornato della stazione. Se lo stato è cambiato, scarta il comando. Cambiare progetto o Helper annulla quelli ancora in coda. Restano attive fino a quattro richieste contemporanee.

In **Stazioni**, passa sul nome della AS per vedere i dati. Fai clic sulla ⓘ per tenere aperto il riquadro, selezionare il testo o copiare un singolo valore. **Copia tutto** include il codice AS e una riga per campo, con etichetta e valore separati da una tabulazione. Per chiudere usa **Esc**, la ×, la stessa ⓘ o un clic esterno.

Passa il mouse sulla voce della colonna **VM QEMU** per leggere il significato degli stati della VM e delle operazioni in corso. Il tooltip resta disponibile anche durante l’avvio e gli altri comandi. La spia mostra l’esito della verifica BACnet e il relativo dettaglio.

Quando avvii o fermi una AS, la sua riga indica l’operazione in corso. Puoi usare il filtro, cambiare pagina, controllare le spie e comandare altre AS. L’Helper rifiuta un secondo comando sulla stessa AS anche se arriva da un’altra GUI.

Ogni scheda del browser invia fino a quattro comandi contemporaneamente. Gli altri mostrano **In attesa…** per lasciare spazio agli aggiornamenti di stato. Cambiando progetto vengono annullati solo i comandi ancora in coda. Per cambiare Helper attendi la conclusione dei comandi inviati.

Il riquadro della stazione mostra subito il MAC della VM e un seriale calcolato anche a VM ferma. La regola iniziale è stata verificata su PXC7.E400L. Appena la AS risponde, l’Helper legge il seriale via BACnet anche prima di **Assign** e lo legge di nuovo quando riconosce l’istanza di progetto. Il valore comunicato dalla AS ha la precedenza per la sessione, anche in pausa. La spia continua a indicare se la AS è ancora da assegnare.

## Installare o aggiornare

Dalla shell della macchina che eseguirà le simulazioni, con `curl` e `sudo` disponibili, esegui

```bash
curl -fsSL https://raw.githubusercontent.com/Zer0one/ABT-Simulation-Manager/main/Linux/install.sh | sudo bash
sudo abt-manager access
```

Se sei già root, ometti `sudo`. Puoi anche [leggere lo script](install.sh) e salvarlo localmente prima di eseguirlo. Richiede una macchina Linux x86_64 con glibc, [systemd 247 o successivo con LoadCredential](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html#Credentials), TUN/TAP, IPv4 di gestione e una rotta predefinita. L’installazione diretta sul nodo Proxmox è esclusa.

- Su Debian lo script installa da APT le dipendenze del Manager. La scelta di QEMU rimane separata e gli aggiornamenti mantengono la versione ARM presente.
- Su altre distribuzioni con systemd prepara prima Bash, curl, certificati CA, OpenSSL, ICU, zlib, libstdc++, tar, coreutils, util-linux, useradd e iproute2. Servono `/usr/bin/7z`, `/usr/bin/qemu-img` e `/usr/bin/qemu-system-arm` con TCG e macchina `virt-2.8`. Queste distribuzioni restano da collaudare.
- La prima esecuzione scarica il pacchetto del tag Linux indicato nello script e verifica SHA-256. Prima di passare dalla 0.1.3 o da una versione precedente ferma le AS una volta. Dalla 0.1.4 gli aggiornamenti compatibili mantengono le simulazioni attive. Rilanciare lo script sulla stessa versione funzionante lascia i servizi in esecuzione.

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

Al riavvio di Linux, systemd avvia l’Helper e i servizi di rete. Per ritrovare le AS dopo lo spegnimento della macchina, lasciale in esecuzione. Se scegli **Ferma** prima di spegnere la macchina, alla riaccensione quelle AS rimarranno ferme.

## Aggiornamento con AS in funzione

L’installer aggiorna GUI, Helper e servizi di rete lasciando in esecuzione QEMU e i controllori delle AS, anche in pausa. A installazione conclusa, ricarica la GUI. Ritrovi le macchine nel progetto o in **Sessioni e riserve**. Se provieni dalla 0.1.4 o da una versione precedente, inserisci di nuovo la chiave della base in **Chiavi Siemens** e premi **Applica**.

Ogni VM mantiene il controllore con cui è partita fino alla chiusura del processo QEMU. Una AS avviata prima della 0.1.8 acquisisce la nuova gestione dell’arresto al successivo **Ferma** seguito da **Avvia**. **Riavvia** esegue un reset della VM e mantiene il controllore precedente.

**Ferma** invia `quit` tramite QMP. Se QEMU resta in esecuzione, premi di nuovo **Ferma** e conferma **Forza chiusura** solo se accetti la possibile perdita delle scritture in corso. Il controllore termina esclusivamente il proprio processo QEMU. Se non può confermare l’uscita, il disco e la TAP restano riservati. Il riavvio del sistema operativo interrompe le simulazioni.

## Primo accesso

La GUI parte automaticamente al boot, anche senza desktop. Dalla versione 0.1.1 le nuove installazioni accettano l’utente **admin** con password **admin** su `https://IP_DI_GESTIONE:47891/`. Chiunque possa raggiungere la GUI e conosca queste credenziali può gestire le simulazioni. Usa una rete fidata. Dal pulsante **Helper** apri **Accesso remoto a questa GUI** per vedere indirizzo, porta e impronta TLS e impostare utente e password. La GUI headless resta attiva sull’IP di gestione alla porta 47891. Dopo una modifica, accedi di nuovo. La password impostata dal browser è salvata come hash. Per recuperare l’accesso, `sudo abt-manager passwd` ripristina il nome utente iniziale, imposta una nuova password e riavvia soltanto la GUI.

Gli aggiornamenti mantengono le credenziali esistenti. Se provieni dalla 0.1.0, l’utente rimane `abt` con la password già assegnata. L’accesso remoto diretto all’Helper resta disabilitato finché non viene associata una GUI remota.

1. Esegui `sudo abt-manager access` sul server. Apri nel browser l’URL indicato, confronta l’impronta del certificato autofirmato e usa le credenziali iniziali o quelle personalizzate. Riserva un IP stabile.
2. Con l’Helper locale e tutte le AS ferme scegli **Chiavi Siemens → Importa simulatore**. Seleziona un file `.abtruntime` esportato da Windows. Inserisci la chiave della base e premi **Applica**. Quando la GUI mostra **Configurata**, il campo rimane vuoto.
3. In **Progetto** ci sono due sole sorgenti. **Apri archivio** carica un file `.ABTArchive` dal browser. **Progetto aperto sulla GUI remota** usa le stazioni ricevute dall’Helper locale, anche [dalla cache](#ultimo-progetto-remoto). La GUI Linux conserva i dati dell’ultimo progetto e rimuove l’archivio temporaneo.
4. Avvia una stazione con assegnazione automatica o prenota una TAP. **Sessioni e riserve** permette di gestire le simulazioni rimaste aperte quando cambi progetto. **Ripristina** elimina il disco differenziale della singola AS ferma.

### QEMU

In **QEMU → Ottimizzazioni** puoi impostare la cache TCG da 256 MiB separatamente per **PXC** e **PXG3**. Con la casella vuota vale il valore predefinito della versione QEMU installata. La cache contiene il codice tradotto e non cambia la RAM assegnata alla stazione.

Ogni famiglia ha una casella **Affinità CPU fissa** indipendente dalla cache. Se attiva, ogni PXC vincola il proprio thread di emulazione a una CPU logica. Ogni PXG3 assegna i suoi due thread di emulazione a due CPU logiche distinte. L’aggiornamento dalla 0.1.27 lascia disattivata l’affinità PXG3 e mantiene le tre scelte precedenti.

Il Manager preferisce le CPU consentite da Linux che hanno meno thread di emulazione già assegnati. Stazioni diverse possono condividere una CPU. I thread di servizio restano liberi. Se Linux consente una sola CPU, disattiva l’affinità per i PXG3.

In **Stazioni** apri il pulsante **Ottimizzazioni** della AS. Nel pannello scegli separatamente **Cache TCG da 256 MiB** e **Affinità CPU fissa**, poi premi **Salva**. Ogni selettore offre tre scelte.

- **Predefinita** segue la famiglia PXC o PXG3 anche quando ne cambi le impostazioni. Il valore tra parentesi mostra la scelta attuale della famiglia.
- **Attiva** e **Disattivata** prevalgono sulla famiglia solo per questa AS in questo progetto.

L’Helper conserva le preferenze anche dopo il riavvio. Le AS esistenti partono con entrambe le scelte su **Predefinita**. La colonna è disponibile nella GUI Linux anche con un Helper Linux remoto aggiornato. Apri un progetto per usarla. Se leggi **Dal prossimo avvio**, nel pannello trovi anche i valori in uso nella VM accesa o in pausa.

La GUI del sistema Linux collegata al proprio Helper salva le opzioni anche quando la apri dal browser di un altro PC. Inizialmente sono tutte disattivate. Valgono dal prossimo avvio manuale, di progetto o automatico. **Riavvia** esegue il reset all’interno dello stesso processo QEMU e ne conserva le impostazioni. Per applicare una modifica a una stazione già in esecuzione usa **Ferma** e poi **Avvia** quando puoi interromperla. Le scritture più recenti, per esempio gli ultimi campioni dei Trend Log, potrebbero andare perse con Ferma.

Apri la GUI della macchina Linux collegata al proprio Helper. Puoi usare il browser da un altro PC. La scheda **QEMU** mostra la versione installata e le versioni presenti negli indici APT locali di Debian amd64. Per aggiornare gli indici esegui `sudo apt-get update` sul sistema. L’Helper rilegge l’elenco ogni minuto e dopo ogni operazione.

1. Scegli **Installa**. La versione installata diventa attiva. Il Manager verifica macchina ARM `virt-2.8`, CPU `cortex-a15` e corrispondenza tra emulatore e `qemu-img`. QEMU 10.1 e successive hanno rimosso [la macchina richiesta](https://github.com/qemu/qemu/blob/v10.1.0/hw/arm/virt.c). Il catalogo segnala queste versioni come incompatibili.
2. Per cambiare versione ferma tutte le AS e scegli **Rimuovi**. La rimozione interessa soltanto `qemu-system-arm`. Restano i dati del simulatore, i dischi delle AS e le dipendenze condivise.
3. Premi **Installa** sulla nuova versione. APT allinea anche `qemu-utils` e `qemu-system-common` alla versione scelta, che può essere precedente a quella presente. Il Manager blocca richieste concorrenti e impedisce l’avvio delle AS durante la modifica.

Il servizio `abt-qemu.socket` accetta solo richieste locali dell’account del Manager. Il servizio privilegiato su richiesta ricontrolla i pacchetti, le VM e il piano APT prima di procedere. Mantieni aggiornati gli indici. Se il repository ha ritirato una versione, la relativa installazione può fallire. Il Manager non aggiunge sorgenti APT.

### Simulatore e chiave

Su Linux è disponibile solo **Importa simulatore**. Dell’archivio Windows il Manager installa base, kernel e catalogo dei modelli. Conserva il numero di versione QEMU se presente e valido. Scarta i binari Windows. Per esportare un `.abtruntime` usa la GUI Windows collegata al proprio Helper Windows.

- Se QEMU ARM è presente, l’importazione termina senza proporre installazioni o sostituzioni.
- Se manca, il Manager propone prima la corrispondenza esatta, poi la versione compatibile più vicina per versione principale, secondaria e revisione. Puoi scegliere **Solo VM** oppure **Installa QEMU**. Le VM restano importate anche se APT fallisce.
- Se manca un numero valido o APT non offre una versione compatibile, puoi gestire l’emulatore separatamente. Per avviare le AS o importare un singolo disco `.abtsim` occorre una versione funzionante.

Dalla 0.1.5 l’Helper conserva una chiave per immagine di base. La riutilizza per tutti i modelli collegati anche dopo un riavvio, un aggiornamento o una nuova importazione della stessa base. Una base diversa ha una voce separata. **Pulisci** rimuove la voce della base corrente. Le AS già attive rimangono gestibili.

Il salvataggio usa [AES-GCM di .NET](https://learn.microsoft.com/dotnet/api/system.security.cryptography.aesgcm) nella sottocartella `Vault` dei dati dell’Helper. L’installer genera una sola volta il segreto di protezione in `/etc/abt-sim/simulator-vault.key` con permessi `0600` e proprietario root. systemd lo fornisce all’Helper. Per un ripristino completo conserva anche questo file in un backup protetto, separato dai dati. Gli archivi `.abtruntime` e `.abtsim` non trasferiscono le chiavi del simulatore.

### Trasferire una AS

Un file `.abtsim` contiene il disco differenziale della singola AS e i dati per verificarne l’identità. Puoi trasferirlo da Windows a Linux e da Linux a Windows.

1. Ferma la AS di origine. In **Stazioni**, sulla sua riga, premi **Esporta** e salva il file.
2. Sulla destinazione prepara lo stesso simulatore e la chiave. Apri lo stesso progetto e seleziona la stessa stazione, ferma. Premi **Importa** e scegli il file. Se esiste già un disco, il Manager richiede conferma prima di sostituirlo. Per conservarlo esportalo prima.
3. Con un Helper Linux il browser legge e salva i file anche se la GUI è su Windows. Con un Helper Windows le finestre di selezione si aprono sul PC dell’Helper. La prenotazione TAP resta quella di destinazione.

**Identità del progetto.** Le due GUI identificano i nuovi archivi ABT dal contenuto. Puoi spostare o rinominare una copia identica. Una nuova esportazione con contenuto diverso identifica un altro progetto. Se l’origine è una cartella di ABT Site, mantieni aperta quella cartella nella GUI Windows e collegala all’Helper di destinazione.

**Vecchi ID Windows.** Per ritrovare un disco creato con l’ID precedente, apri nella GUI Windows l’archivio originale nello stesso percorso, con dimensione e data di modifica invariate. Per trasferirlo collega questa GUI all’Helper di destinazione e importa sulla stessa AS prima di avviarla o associarle una TAP. Il Manager verifica anche il nodo e il MAC. Per gestirla dalla GUI locale Linux scegli **Progetto aperto sulla GUI remota**. Il solo nome della AS non basta a recuperare l’ID.

### Cartella dati Helper

Con la GUI Linux collegata all’Helper locale, ferma tutte le AS e apri **Helper → Cartella dati Helper**. Inserisci per esempio `/srv/abt-sim/data`, premi **Applica** e conferma. L’Helper può creare una sottocartella privata di `/srv/abt-sim`. Altrove prepara prima una cartella vuota riservata ad `abt-sim` con permessi `0700` e autorizza i servizi systemd a scriverci.

Il Manager copia il registro, il simulatore, le chiavi protette, l’abbinamento e il progetto remoto. I nuovi dischi nascono nella cartella scelta. **I dischi esistenti restano nei percorsi precedenti.** Conserva anche quelle cartelle. **Predefinita** riporta i dati dell’Helper in `/var/lib/abt-sim` con lo stesso criterio.

### Collegare GUI e Helper

Il pulsante **Helper** permette di configurare le due direzioni indipendentemente. Il server della GUI può essere su un PC diverso da quello del browser. Il collegamento tra GUI e Helper richiede IPv4 sulla stessa sottorete.

1. Sul sistema che deve eseguire le AS apri la GUI collegata all’Helper **Locale**. Apri **Accesso remoto a questo Helper**, abilita il servizio, scegli l’IPv4 dell’Helper e la porta (predefinita `47890`). In **IPv4 GUI autorizzata** inserisci l’indirizzo della macchina che esegue il server della GUI client. Applica e premi **Copia codice**.
2. Nella GUI client seleziona **Remoto**, inserisci IP e porta dell’Helper, incolla il codice e scegli **Connetti**. Il codice contiene l’impronta del certificato e un valore riservato. Conservalo come una password. Il server verifica il certificato e il protocollo prima di salvare la destinazione.
3. Per tornare all’Helper della stessa macchina seleziona **Locale** e conferma. Se il collegamento remoto si interrompe la GUI mantiene il destinatario scelto e disabilita i comandi alle AS. La connessione è condivisa dalle schede dello stesso server GUI.
4. Per revocare l’accesso disabilitalo nella GUI locale dell’Helper. Anche **Sostituisci codice** invalida il codice precedente. L’operazione lascia le AS in esecuzione. Dalla shell Linux restano disponibili `sudo abt-manager pair IP_CLIENT` (nuovo codice, porta 47890) e `sudo abt-manager unpair`.

Le credenziali web, gli abbinamenti dell’Helper e il collegamento in uscita della GUI sono indipendenti. L’accesso diretto all’Helper è disattivato sulle nuove installazioni. Ogni Helper autorizza un solo IPv4. Configurazione dell’accesso, chiave e importazione del simulatore richiedono la GUI collegata all’Helper locale.

### Ultimo progetto remoto

Quando la GUI Windows o Linux autorizzata pubblica un progetto, l’Helper Linux ne salva le informazioni in `remote-project.json` nella propria cartella dati. La voce **Progetto aperto sulla GUI remota** rimane selezionabile come **Ultimo progetto remoto** dopo 15 secondi di inattività. Lo stato delle AS arriva dall’Helper locale. I comandi agiscono sulle stesse VM e sugli stessi dischi. La copia sopravvive al riavvio dell’Helper. La selezione dell’archivio locale è indipendente.

Se il progetto cambia, selezionalo di nuovo. Per le sessioni di altri progetti usa **Sessioni e riserve**. Una nuova associazione o la revoca dell’accesso remoto rimuove la copia. Non vengono memorizzati il percorso, l’archivio del Guest, la chiave o uno stato delle VM da riprodurre al riavvio.

### Rete di simulazione

Con un Helper Linux tutte le TAP usano un bridge comune. In **Interfacce di rete** puoi gestirle sia dalla GUI Linux sia da quella Windows. Npcap è disponibile con un Helper Windows.

- **Automatica** usa la prima TAP libera o ne crea una. Quando la AS si ferma la TAP torna disponibile. Puoi anche usare **+ Crea TAP** e rimuovere le TAP libere.
- In **Associazione** puoi riservare una TAP a una AS anche quando è ferma. Se manca, l’Helper prova a ricrearla all’avvio. Se è occupata o disabilitata, l’avvio si blocca. Per liberare la riserva torna su **Automatica**.
- L’aggiornamento mantiene le TAP esistenti. Le prime 25 socket systemd restano predisposte per compatibilità e le successive si attivano su richiesta. La numerazione da `ABTSimTAP01` a `ABTSimTAP9999` identifica le interfacce. CPU, RAM e risorse di rete determinano quante AS puoi simulare contemporaneamente.

1. Per simulazioni interne usa il bridge isolato `br-abt`. Per raggiungere le AS da ABT Site su un altro PC, prepara un bridge persistente con una porta verso la LAN di simulazione. Puoi usare una scheda dedicata oppure [condividere la scheda di gestione](#una-sola-scheda-per-gestione-e-simulazione). Il traffico deve poter transitare anche con i MAC delle singole AS.
2. Ferma le AS prima di cambiare **Bridge di simulazione**. Controlla che il segmento sia autorizzato, senza conflitti di IP, MAC o istanze BACnet. Scegli il bridge e premi **Applica**. Tutte le TAP seguono il bridge selezionato e le prenotazioni restano valide. Per tornare alla rete interna seleziona di nuovo `br-abt`. Il servizio protegge la gestione e i bridge con gateway predefinito.
3. Per il controllo BACnet scegli un **IPv4 del bridge** libero e distinto dalle AS. Indica il prefisso CIDR e premi **Aggiungi**. Ripeti per ogni rete desiderata. Le modifiche agli IP sono disponibili a VM accese. Puoi rimuovere soltanto gli indirizzi aggiunti tramite il Manager. Il servizio conserva i profili per bridge, ritira i propri indirizzi quando cambi bridge e li riapplica al ritorno. Gli IP di sistema rimangono al loro posto. Le sottoreti sovrapposte ad altre interfacce vengono rifiutate.
4. In **Stazioni**, passa sul nome della AS. **IP attuale** viene rilevato dai pacchetti della sua TAP e può differire dall’IP del progetto. Quando la AS richiede DHCP senza ancora un IPv4, il tooltip della spia lo segnala. Il Manager non assegna IP alle AS e non fornisce DHCP. **Assign** e **Load** si eseguono in ABT Site.

L’Auto-IP `169.254.x.x` può rispondere al ping anche quando BACnet usa l’indirizzo DHCP. Dopo due minuti senza traffico sull’IP principale, l’Helper lo riprova prima dell’Auto-IP. L’osservatore conserva in `/run` un candidato per la stessa sessione, TAP e MAC. Se manca, l’Helper può ricavarlo da una voce ARP univoca sul bridge. Per confermarlo occorrono una risposta BACnet e il MAC corretto sulla TAP prevista. Un nuovo IPv4 principale osservato dopo Assign o un cambio DHCP prevale subito sui dati precedenti.

La spia verde richiede una risposta BACnet all’istanza del progetto sul MAC e sulla porta del bridge corrispondenti. Durante l’avvio o con Device Busy è gialla. La mancata risposta dopo l’avvio è rossa. La spia è grigia a VM ferma, in pausa o se mancano i requisiti della verifica. Il tooltip ne specifica il motivo. Dalla 0.1.7 l’Helper legge in unicast Device.Object_Identifier sull’IP osservato. Se la AS risponde con l’istanza 4194303, la spia gialla indica che è raggiungibile ed è ancora da assegnare. Un’altra istanza diversa da quella di progetto viene segnalata nel tooltip. La sola acquisizione di un IP tramite DHCP non conferma BACnet. Serve un indirizzo del bridge nella sottorete corrente della AS.

#### Una sola scheda per gestione e simulazione

Su una LAN di simulazione autorizzata puoi usare un solo bridge Linux anche per SSH, GUI e Helper. La configurazione è facoltativa. Il comportamento predefinito delle altre installazioni rimane invariato.

1. Prima di intervenire sulla rete, predisponi l’accesso alla console locale e salva la configurazione precedente. Tieni ferme le AS per il riavvio del sistema.
2. Configura nel sistema operativo un bridge persistente, per esempio `br-abt-lan`. Usa la scheda fisica o virtuale come sua porta. Trasferisci al bridge l’IP di gestione, il gateway e i DNS. Verifica che il bridge mantenga il MAC previsto, che il DHCP riconosca lo stesso client e che la LAN consenta i MAC delle AS. Evita di collegare due porte dello stesso segmento al bridge.
3. Per dichiarare il bridge di gestione come unico bridge di simulazione, salva il nome con `echo br-abt-lan | sudo tee /etc/abt-sim/shared-bridge` e riavvia la macchina. All’avvio il Manager verifica il bridge della rotta predefinita e vi collega le TAP registrate. Non crea il bridge interno. Il sistema operativo mantiene il controllo dell’IP di gestione e del gateway.
4. In **Interfacce di rete** aggiungi gli IPv4 delle altre sottoreti delle AS. L’indirizzo di gestione è già utilizzabile per la verifica BACnet e non può essere rimosso dalla GUI. Il Manager ripristina gli indirizzi del profilo associato al nome del bridge. Per tornare alla modalità precedente, ripristina dalla console la configurazione di rete salvata, rimuovi il file `/etc/abt-sim/shared-bridge` e riavvia. Controlla il bridge selezionato prima di avviare le AS.

Il servizio `abt-bridge` usa CAP_NET_ADMIN per la gestione del bridge. Le impostazioni persistenti sono in `/var/lib/abt-bridge`. Il servizio `abt-observer` usa CAP_NET_RAW per rilevare gli indirizzi dalle intestazioni sulle TAP delle AS attive. I campioni temporanei sono in `/run/abt-observer`. GUI, Helper e QEMU non ricevono queste capability.

## Unofficial Pack PXC e PXG3

Nella GUI collegata all’Helper locale, apri **Chiavi Siemens → Unofficial Pack**. Premi **Importa** e scegli un file `.abtruntime`. Il Manager riconosce la famiglia e aggiorna solo quella. Nella stessa sezione trovi versione, modelli, **Esporta** e **Rimuovi** per ogni pack installato. Con un Helper remoto puoi consultare l’elenco e il profilo attivo.

Le PXC in esecuzione con **Siemens** lasciano libero il pack PXC. Per cambiare il profilo generale devi fermare tutte le PXC di tutti i progetti, comprese quelle in pausa, e attendere la fine delle operazioni in corso.

Se le VM usano il pack PXC o PXG3, puoi esportarlo mentre sono attive. Prima di aggiornarlo o rimuoverlo devi fermare le VM che lo utilizzano. Le VM dell’altra famiglia possono restare in funzione. La rimozione conserva i dischi delle stazioni.

**PXC** · Il profilo generale iniziale è **Siemens**. L’impostazione generale riguarda solo le stazioni su **Predefinito**. Se rimuovi il pack, le AS impostate esplicitamente su **Unofficial Pack PXC** tornano a **Predefinito** e il profilo generale torna a Siemens. Le scelte esplicite Siemens restano memorizzate. Il profilo sperimentale richiede la base e il kernel Siemens compatibili e usa un livello in sola lettura. Se un disco della AS copre l’area del profilo, il Manager blocca l’avvio e conserva il disco.

**PXG3.W100-2** · Le stazioni compaiono dopo l’importazione del pack. Il Manager riconosce anche le installazioni PXG3 della versione precedente. Per riusare i dischi esistenti importa la stessa base. Il trasferimento dei singoli PXG3 tramite `.abtsim` rimane escluso. Servono circa 2,1 GiB liberi nella cartella dati, oltre allo spazio per il caricamento e i dischi personali.

Il profilo sperimentale usa QEMU AArch64 da `qemu-system-arm` e gli strumenti `qemu-img` e `qemu-io` da `qemu-utils`. Il seriale si inizializza sul disco di ogni VM. L’RTC virtuale usa l’ora dell’host all’avvio. La porta Ethernet utilizza la TAP sul bridge scelto nel Manager. Assign e Load restano in ABT Site. Il comportamento di Clear Device dopo operazioni ripetute è ancora in verifica.

Il simulatore ufficiale resta di sola importazione e i binari QEMU non vengono esportati.

## Manutenzione

```bash
systemctl status abt-setup abt-bridge abt-observer abt-helper abt-gui
sudo journalctl -u abt-setup -u abt-bridge -u abt-observer -u abt-helper -u abt-gui -b
sudo systemctl restart abt-gui
systemctl list-units 'abt-vm@*.service'
```

Riavviare la GUI o l’Helper lascia attive le simulazioni. L’account dedicato è `abt-sim` e i programmi sono in `/opt/abt-sim`. A stazioni ferme salva `/var/lib/abt-sim`, l’eventuale cartella dati personalizzata e i percorsi dei dischi precedenti. Proteggi separatamente la configurazione in `/etc/abt-sim`.

## Cache componenti FIN

Per il PXG3.W100-2 simulato, aggiorna prima il Manager e poi importa l’Unofficial Pack PXG3 1.2 privato. Per sostituire il pack devono essere fermi i PXG3 interessati. La coda FIN 1.2 si applica al prossimo avvio della WS anche con cache spenta. Restano supportati i pack 1.1 con la sola opzione cache e 1.0 senza moduli. Il Manager verifica il manifesto firmato dei pack dalla 1.2. Le revisioni compatibili del caricatore FIN e della cache si distribuiscono con il solo file `.abtruntime`, senza aggiornare di nuovo il Manager.

In **QEMU → Ottimizzazioni → PXG3**, spunta **Cache componenti FIN**. In **Stazioni → Ottimizzazioni** puoi ereditare la scelta o cambiarla per la singola WS. Il valore iniziale è disattivato. Per applicare la modifica a una WS attiva usa **Ferma** e poi **Avvia**. Al cambio di modalità serve spazio libero per una copia temporanea del disco differenziale. L’Helper controlla il modulo e il disco prima della sostituzione. Se la versione del modulo è sconosciuta, interrompe l’avvio e conserva il disco.

In **Durata FIN** inserisci un numero intero da 1 a 1.440 minuti e premi **Applica** o Invio. Il valore predefinito è **2 minuti (120 secondi)**. La durata è comune ai PXG3 con cache attiva, anche quando la abiliti per una sola WS. Per applicare una modifica a una WS già accesa, usa **Ferma** e poi **Avvia**. Il comando **Riavvia** mantiene il processo QEMU e la durata precedente. Il pack 1.1 già installato resta valido.

Il tempo decorre dalla lettura completa del catalogo. Riaprire il Builder non prolunga la scadenza. Dopo un Load o una modifica alle librerie, salva il lavoro, chiudi il Builder, premi **F5 nella pagina operatore** da cui hai aperto **Edit**, poi riapri con **Edit**. La pagina operatore conserva la cache in memoria, quindi ricaricare il solo Builder può lasciarla attiva.

Apri Builder con **Edit** dalla finestra operatore in HTTPS. Finché resti nella stessa pagina, con lo stesso progetto, utente e lingua, il Builder può riutilizzare il catalogo. I modelli vengono riletti e l’identità viene verificata prima del riuso. Le aperture dirette seguono il percorso ordinario. La cache non accelera il primo accesso o la normale navigazione tra grafiche.

## Compilazione del pacchetto Linux

Con l’SDK .NET 8, da una copia pulita del repository su Linux, usa

```bash
dotnet publish Linux/ABTSimLinux.csproj -c Release -r linux-x64 --self-contained true -o Linux/bin/publish
install -m 755 Linux/manager.sh Linux/qemu-packages.sh Linux/bin/publish/
tar -czf ABTSimManager-linux-x64.tar.gz -C Linux/bin/publish .
sha256sum ABTSimManager-linux-x64.tar.gz
```

Aggiorna la versione del progetto e le variabili `version` e `digest` in `install.sh` per ogni distribuzione. Pubblica il file come prerelease `linux-vX.Y.Z` separata dalla release stabile di Windows. Le immagini Siemens, i progetti e le chiavi restano sulla macchina dell’operatore.
