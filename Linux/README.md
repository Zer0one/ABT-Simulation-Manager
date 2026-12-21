# ABT Simulation Manager · Linux x64

Anteprima per macchine fisiche e virtuali. GUI web e Helper sono servizi systemd separati. Il pacchetto contiene il runtime .NET 8 e usa il QEMU ARM della distribuzione. Proxmox è facoltativo.

## Installare o aggiornare

Dalla shell della macchina che eseguirà le simulazioni, con `curl` e `sudo` disponibili, esegui

```bash
curl -fsSL https://raw.githubusercontent.com/Zer0one/ABT-Simulation-Manager/main/Linux/install.sh | sudo bash
sudo abt-manager access
```

Se sei già root, ometti `sudo`. Puoi anche [leggere lo script](install.sh) e salvarlo localmente prima di eseguirlo. Richiede una macchina Linux x86_64 con glibc, [systemd 247 o successivo con LoadCredential](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html#Credentials), TUN/TAP, IPv4 di gestione e una rotta predefinita. L’installazione diretta sul nodo Proxmox è esclusa.

- Su Debian lo script installa da APT le dipendenze mancanti. Il collaudo completo dei servizi è stato eseguito su Debian 12. Su Debian 13 sono stati controllati i pacchetti e provati separatamente i binari QEMU 10.0.13 con dati sintetici.
- Su altre distribuzioni con systemd prepara prima Bash, curl, certificati CA, OpenSSL, ICU, zlib, libstdc++, tar, coreutils, util-linux, useradd e iproute2. Servono `/usr/bin/7z`, `/usr/bin/qemu-img` e `/usr/bin/qemu-system-arm` con TCG e macchina `virt-2.8`. Queste distribuzioni restano da collaudare.
- La prima esecuzione scarica il pacchetto del tag Linux indicato nello script, verifica SHA-256 e prova QEMU con un disco sintetico senza rete. Prima di passare dalla 0.1.3 o da una versione precedente ferma le AS una volta. Dalla 0.1.4 gli aggiornamenti compatibili mantengono le simulazioni attive. Rilanciare lo script sulla stessa versione funzionante lascia i servizi in esecuzione.

## Aggiornamento con AS in funzione

L’installer sostituisce GUI e Helper senza riavviare il bridge e i servizi delle VM. Mantieni attive anche le AS in pausa. A installazione conclusa, ricarica la GUI. Puoi ritrovare le macchine nel progetto o in **Sessioni e riserve**. Se provieni dalla 0.1.4 o da una versione precedente, inserisci la chiave della base una volta in **Chiavi Siemens** e premi **Applica**. Le versioni precedenti la conservavano solo in memoria.

Ogni TAP ha un canale locale di systemd, da `abt-vm@01.socket` ad `abt-vm@25.socket`. Un servizio dedicato parte su richiesta e controlla QEMU tramite QMP. Il servizio resta in esecuzione fino alla chiusura della VM. L’Helper registra l’identità della sessione prima dell’avvio. Dopo un’interruzione riprende il controllo solo se il servizio conferma l’identità. In caso di timeout la TAP e il disco rimangono riservati.

Per fermare una VM usa **Ferma** nella GUI. Il riavvio del sistema operativo arresta le VM. La sostituzione del runtime Siemens continua a richiedere tutte le AS ferme.

## Primo accesso

La GUI parte automaticamente al boot, anche senza desktop. Dalla versione 0.1.1 le nuove installazioni accettano l’utente **admin** con password **admin** su `https://IP_DI_GESTIONE:47891/`. Chiunque possa raggiungere la GUI e conosca queste credenziali può gestire le simulazioni. Usa una rete fidata. Dal pulsante **Helper** apri **Accesso remoto a questa GUI** per vedere indirizzo, porta e impronta TLS e impostare utente e password. La GUI headless resta attiva sull’IP di gestione alla porta 47891. Dopo una modifica, accedi di nuovo. La password impostata dal browser è salvata come hash. Per recuperare l’accesso, `sudo abt-manager passwd` ripristina il nome utente iniziale, imposta una nuova password e riavvia soltanto la GUI.

Gli aggiornamenti mantengono le credenziali esistenti. Se provieni dalla 0.1.0, l’utente rimane `abt` con la password già assegnata. L’accesso remoto diretto all’Helper resta disabilitato finché non viene associata una GUI remota.

1. Esegui `sudo abt-manager access` sul server. Apri nel browser l’URL indicato, confronta l’impronta del certificato autofirmato e usa le credenziali iniziali o quelle personalizzate. Riserva un IP stabile.
2. Con l’Helper locale, in **Chiavi Siemens** importa il file `.abtruntime` esportato dalla GUI Windows. Linux installa soltanto base, kernel e catalogo del simulatore, scartando i binari Windows. Inserisci la chiave della base e premi **Applica**. Quando la GUI mostra **Configurata**, il campo rimane vuoto.
3. Apri un file `.ABTArchive` con **Apri archivio** oppure scegli **Progetto aperto sulla GUI remota** nel selettore **Progetto**. La versione Linux non cerca cartelle di ABT Site. Il server conserva le informazioni delle stazioni dell’ultimo progetto e rimuove l’archivio temporaneo. Lo stesso file ritrova i suoi dischi anche se cambia nome. Un archivio con contenuto diverso identifica un nuovo progetto.
4. Avvia una stazione con assegnazione automatica o prenota una TAP. **Sessioni e riserve** permette di gestire le simulazioni rimaste aperte quando cambi progetto. **Ripristina** elimina il disco differenziale della singola AS ferma.

### Chiave del simulatore

Dalla 0.1.5 l’Helper conserva una chiave per immagine di base. La riutilizza per tutti i modelli collegati anche dopo un riavvio, un aggiornamento o una nuova importazione della stessa base. Una base diversa ha una voce separata. **Pulisci** rimuove la voce della base corrente. Le AS già attive rimangono gestibili.

Il salvataggio usa [AES-GCM di .NET](https://learn.microsoft.com/dotnet/api/system.security.cryptography.aesgcm) in `/var/lib/abt-sim/Vault`. L’installer genera una sola volta il segreto di protezione in `/etc/abt-sim/simulator-vault.key` con permessi `0600` e proprietario root. systemd lo fornisce all’Helper. Per un ripristino completo conserva anche questo file in un backup protetto, separato dai dati. Il solo archivio `.abtruntime` non trasferisce le chiavi. Se la voce è illeggibile, verifica il backup e i permessi prima di sostituirla o cancellarla.

### Collegare GUI e Helper

Dalla versione 0.1.3 il pulsante **Helper** permette di configurare le due direzioni indipendentemente. Il server della GUI può essere su un PC diverso da quello del browser. Il collegamento tra GUI e Helper richiede IPv4 sulla stessa sottorete. Su Windows usa la versione 0.4.13 o successiva.

1. Sul sistema che deve eseguire le AS apri la GUI collegata all’Helper **Locale**. Apri **Accesso remoto a questo Helper**, abilita il servizio, scegli l’IPv4 dell’Helper e la porta (predefinita `47890`). In **IPv4 GUI autorizzata** inserisci l’indirizzo della macchina che esegue il server della GUI client. Applica e premi **Copia codice**.
2. Nella GUI client seleziona **Remoto**, inserisci IP e porta dell’Helper, incolla il codice e scegli **Connetti**. Il codice contiene l’impronta del certificato e un valore riservato. Conservalo come una password. Il server verifica il certificato e il protocollo prima di salvare la destinazione.
3. Per tornare all’Helper della stessa macchina seleziona **Locale** e conferma. Se il collegamento remoto si interrompe la GUI mantiene il destinatario scelto e disabilita i comandi alle AS. La connessione è condivisa dalle schede dello stesso server GUI.
4. Per revocare l’accesso disabilitalo nella GUI locale dell’Helper. Anche **Sostituisci codice** invalida il codice precedente. L’operazione lascia le AS in esecuzione. Dalla shell Linux restano disponibili `sudo abt-manager pair IP_CLIENT` (nuovo codice, porta 47890) e `sudo abt-manager unpair`.

Le credenziali web, gli abbinamenti dell’Helper e il collegamento in uscita della GUI sono indipendenti. L’accesso diretto all’Helper è disattivato sulle nuove installazioni. Ogni Helper autorizza un solo IPv4. Configurazione dell’accesso, chiave e importazione del simulatore richiedono la GUI collegata all’Helper locale.

### Ultimo progetto remoto

Quando la GUI Windows o Linux autorizzata pubblica un progetto, l’Helper Linux ne salva le informazioni in `/var/lib/abt-sim/remote-project.json` nella cartella privata del servizio. La voce **Progetto aperto sulla GUI remota** rimane selezionabile come **Ultimo progetto remoto** dopo 15 secondi di inattività. Lo stato delle AS arriva dall’Helper locale. I comandi agiscono sulle stesse VM e sugli stessi dischi. La copia sopravvive al riavvio dell’Helper. La selezione dell’archivio locale è indipendente.

Se il progetto cambia, selezionalo di nuovo. Per le sessioni di altri progetti usa **Sessioni e riserve**. Una nuova associazione o la revoca dell’accesso remoto rimuove la copia. Non vengono memorizzati il percorso, l’archivio del Guest, la chiave o uno stato delle VM da riprodurre al riavvio.

### Rete di simulazione

Dalla 0.1.6 la GUI Linux e la GUI Windows 0.4.15 collegata a un Helper Linux possono selezionare il bridge e modificare gli indirizzi IPv4 in **Interfacce di rete**.

1. Per simulazioni interne usa `br-abt`. Il servizio prepara 25 TAP persistenti su questo bridge isolato. Per raggiungere le AS da ABT Site su un altro PC, predisponi sul sistema Linux un bridge dedicato, attivo e persistente, ad esempio `br-abt-lan`, con una porta verso la LAN di simulazione. In una VM puoi collegare una seconda scheda virtuale alla LAN e usarla come porta del bridge in Linux. Il traffico deve poter transitare anche con i MAC delle singole AS. Se vuoi usare una sola scheda per gestione e simulazione, segui la procedura per il bridge condiviso più sotto.
2. Ferma le AS prima di cambiare **Bridge di simulazione**. Controlla che il segmento sia autorizzato, senza conflitti di IP, MAC o istanze BACnet. Scegli il bridge e premi **Applica**. Cambia il collegamento comune alle 25 TAP, incluse quelle prenotate. Le associazioni per AS restano valide. Per tornare alla rete interna seleziona di nuovo `br-abt`. Il servizio protegge la gestione e i bridge con gateway predefinito.
3. Per il controllo BACnet scegli un **IPv4 del bridge** libero e distinto dalle AS. Indica il prefisso CIDR e premi **Aggiungi**. Ripeti per ogni rete desiderata. Le modifiche agli IP sono disponibili a VM accese. Puoi rimuovere soltanto gli indirizzi aggiunti tramite il Manager. Il servizio conserva i profili per bridge, ritira i propri indirizzi quando cambi bridge e li riapplica al ritorno. Gli IP di sistema rimangono al loro posto. Le sottoreti sovrapposte ad altre interfacce vengono rifiutate.
4. In **Stazioni**, passa sul nome della AS. **IP attuale** viene rilevato dai pacchetti della sua TAP e può differire dall’IP del progetto. Quando la AS richiede DHCP senza ancora un IPv4, il tooltip della spia lo segnala. Il Manager non assegna IP alle AS e non fornisce DHCP. **Assign** e **Load** si eseguono in ABT Site.

La spia verde richiede una risposta BACnet all’istanza del progetto sul MAC e sulla porta del bridge corrispondenti. Durante l’avvio o con Device Busy è gialla. La mancata risposta dopo l’avvio è rossa. La spia è grigia a VM ferma, in pausa o se mancano i requisiti della verifica. Il tooltip ne specifica il motivo. Dalla 0.1.7 l’Helper legge in unicast Device.Object_Identifier sull’IP osservato. Se la AS risponde con l’istanza 4194303, la spia gialla indica che è raggiungibile ed è ancora da assegnare. Un’altra istanza diversa da quella di progetto viene segnalata nel tooltip. La sola acquisizione di un IP tramite DHCP non conferma BACnet. Serve un indirizzo del bridge nella sottorete corrente della AS.

#### Una sola scheda per gestione e simulazione

Su una LAN di simulazione autorizzata puoi usare un solo bridge Linux anche per SSH, GUI e Helper. La configurazione è facoltativa. Il comportamento predefinito delle altre installazioni rimane invariato.

1. Prima di intervenire sulla rete, predisponi l’accesso alla console locale e salva la configurazione precedente. Tieni ferme le AS per il riavvio del sistema.
2. Configura nel sistema operativo un bridge persistente, per esempio `br-abt-lan`. Usa la scheda fisica o virtuale come sua porta. Trasferisci al bridge l’IP di gestione, il gateway e i DNS. Verifica che il bridge mantenga il MAC previsto, che il DHCP riconosca lo stesso client e che la LAN consenta i MAC delle AS. Evita di collegare due porte dello stesso segmento al bridge.
3. Per dichiarare il bridge di gestione come unico bridge di simulazione, salva il nome con `echo br-abt-lan | sudo tee /etc/abt-sim/shared-bridge` e riavvia la macchina. All’avvio il Manager verifica il bridge della rotta predefinita e vi collega le 25 TAP. Non crea il bridge interno. Il sistema operativo mantiene il controllo dell’IP di gestione e del gateway.
4. In **Interfacce di rete** aggiungi gli IPv4 delle altre sottoreti delle AS. L’indirizzo di gestione è già utilizzabile per la verifica BACnet e non può essere rimosso dalla GUI. Il Manager ripristina gli indirizzi del profilo associato al nome del bridge. Per tornare alla modalità precedente, ripristina dalla console la configurazione di rete salvata, rimuovi il file `/etc/abt-sim/shared-bridge` e riavvia. Controlla il bridge selezionato prima di avviare le AS.

Il servizio `abt-bridge` usa CAP_NET_ADMIN per la gestione del bridge. Le impostazioni persistenti sono in `/var/lib/abt-bridge`. Il servizio `abt-observer` usa CAP_NET_RAW per rilevare gli indirizzi dalle intestazioni sulle TAP delle AS attive. I campioni temporanei sono in `/run/abt-observer`. GUI, Helper e QEMU non ricevono queste capability.

### Differenze ancora presenti

- Il pool Linux ha 25 TAP, un unico bridge comune e nessuna creazione o rimozione manuale. Un Helper Windows continua a offrire TAP dinamiche e Npcap.
- Restano da portare su Linux il trasferimento dei dischi delle AS tramite `.abtsim`, la modifica della cartella dati, la seconda conferma di arresto forzato e l’esportazione del runtime. Linux importa il pacchetto creato da Windows e usa QEMU di sistema.
- Per controllare le medesime AS da due GUI sullo stesso Helper usa **Progetto aperto sulla GUI remota** o la copia in cache. Aprire lo stesso archivio separatamente può generare identificativi, dischi e MAC diversi.
- La GUI Linux headless resta attiva su HTTPS 47891. Il campo della chiave salvata resta vuoto. La selezione del progetto è limitata ad archivio e progetto remoto.

## Manutenzione

```bash
systemctl status abt-setup abt-bridge abt-observer abt-helper abt-gui
sudo journalctl -u abt-setup -u abt-bridge -u abt-observer -u abt-helper -u abt-gui -b
sudo systemctl restart abt-gui
systemctl list-units 'abt-vm@*.service'
```

Riavviare la GUI o l’Helper lascia attive le simulazioni. I dati sono in `/var/lib/abt-sim`, la configurazione riservata in `/etc/abt-sim`, i programmi in `/opt/abt-sim`. Il servizio usa l’account dedicato `abt-sim`. Fai il backup dei dati a stazioni ferme.

## Compilazione del pacchetto Linux

Con l’SDK .NET 8, da una copia pulita del repository su Linux, usa

```bash
dotnet publish Linux/ABTSimLinux.csproj -c Release -r linux-x64 --self-contained true -o Linux/bin/publish
install -m 755 Linux/manager.sh Linux/bin/publish/
tar -czf ABTSimManager-linux-x64.tar.gz -C Linux/bin/publish .
sha256sum ABTSimManager-linux-x64.tar.gz
```

Aggiorna la versione del progetto e le variabili `version` e `digest` in `install.sh` per ogni distribuzione. Pubblica il file come prerelease `linux-vX.Y.Z` separata dalla release stabile di Windows. Le immagini Siemens, i progetti e le chiavi restano sulla macchina dell’operatore.
