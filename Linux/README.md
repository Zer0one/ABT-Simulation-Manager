# ABT Simulation Manager · Linux x64

Anteprima per macchine fisiche e virtuali. GUI web e Helper sono servizi systemd separati. Il pacchetto contiene il runtime .NET 8 e usa il QEMU ARM della distribuzione. Proxmox è facoltativo.

## Installare o aggiornare

Dalla shell della macchina che eseguirà le simulazioni, con `curl` e `sudo` disponibili, esegui

```bash
curl -fsSL https://raw.githubusercontent.com/Zer0one/ABT-Simulation-Manager/main/Linux/install.sh | sudo bash
sudo abt-manager access
```

Se sei già root, ometti `sudo`. Puoi anche [leggere lo script](install.sh) e salvarlo localmente prima di eseguirlo. Richiede una macchina Linux x86_64 con glibc, systemd, TUN/TAP, IPv4 di gestione e una rotta predefinita. L’installazione diretta sul nodo Proxmox è esclusa.

- Su Debian lo script installa da APT le dipendenze mancanti. Il collaudo completo dei servizi è stato eseguito su Debian 12. Su Debian 13 sono stati controllati i pacchetti e provati separatamente i binari QEMU 10.0.13 con dati sintetici.
- Su altre distribuzioni con systemd prepara prima Bash, curl, certificati CA, OpenSSL, ICU, zlib, libstdc++, tar, coreutils, util-linux, useradd e iproute2. Servono `/usr/bin/7z`, `/usr/bin/qemu-img` e `/usr/bin/qemu-system-arm` con TCG e macchina `virt-2.8`. Queste distribuzioni restano da collaudare.
- La prima esecuzione scarica il pacchetto del tag Linux indicato nello script, verifica SHA-256 e prova QEMU con un disco sintetico senza rete. Prima di un aggiornamento ferma le AS. L’Helper rifiuta il cambio di versione durante la simulazione. Rilanciare lo script sulla stessa versione funzionante lascia i servizi in esecuzione.

## Primo accesso

La GUI parte automaticamente al boot, anche senza desktop. Dalla versione 0.1.1 le nuove installazioni accettano l’utente **admin** con password **admin** su `https://IP_DI_GESTIONE:47891/`. Chiunque possa raggiungere la GUI e conosca queste credenziali può gestire le simulazioni. Usa una rete fidata e cambia subito la password dalla shell Linux con `sudo abt-manager passwd`. Il comando riavvia soltanto la GUI.

Gli aggiornamenti mantengono le credenziali esistenti. Se provieni dalla 0.1.0, l’utente rimane `abt` con la password già assegnata. L’accesso remoto diretto all’Helper resta disabilitato finché non viene associata una GUI remota.

1. Esegui `sudo abt-manager access` sul server. Apri nel browser l’URL indicato, confronta l’impronta del certificato autofirmato e usa le credenziali mostrate. Riserva un IP stabile.
2. In **Simulatore** importa il file `.abtruntime` esportato dalla GUI Windows. Linux installa soltanto base, kernel e catalogo del simulatore, scartando i binari Windows. Inserisci la chiave della base. Resta in memoria fino al riavvio dell’Helper o alla successiva importazione.
3. Usa **Apri archivio** per selezionare un progetto `.ABTArchive`. Il server conserva le informazioni delle stazioni dell’ultimo progetto e rimuove l’archivio temporaneo. Lo stesso file ritrova i suoi dischi anche se cambia nome. Un archivio con contenuto diverso identifica un nuovo progetto.
4. Avvia una stazione con assegnazione automatica o prenota una TAP. **Sessioni e riserve** permette di gestire le simulazioni rimaste aperte quando cambi progetto. **Ripristina** elimina il disco differenziale della singola AS ferma.

### Ultimo progetto remoto

Quando la GUI Windows autorizzata pubblica un progetto, l’Helper Linux ne salva le informazioni in `/var/lib/abt-sim/remote-project.json` nella cartella privata del servizio. La voce **Progetto della GUI remota** rimane selezionabile come **Ultimo progetto remoto** dopo 15 secondi di inattività. Lo stato delle AS arriva dall’Helper locale. I comandi agiscono sulle stesse VM e sugli stessi dischi. La copia sopravvive al riavvio dell’Helper, che su Linux arresta le VM. La selezione dell’archivio locale è indipendente.

Se il progetto cambia, selezionalo di nuovo. Per le sessioni di altri progetti usa **Sessioni e riserve**. Una nuova associazione o la revoca dell’accesso remoto rimuove la copia. Non vengono memorizzati il percorso, l’archivio del Guest, la chiave o uno stato delle VM da riprodurre al riavvio.

### Rete di simulazione

Il servizio di preparazione crea 25 TAP, da `ABTSimTAP01` a `ABTSimTAP25`, sul bridge interno `br-abt`. Le VM condividono questo segmento isolato. La scheda di gestione rimane separata. In questa versione ABT Site esterno non può raggiungere le AS attraverso il bridge. La GUI mostra lo stato QEMU. La verifica BACnet, il collegamento esterno e il trasferimento dei dischi delle singole AS restano da implementare su Linux.

La GUI Linux comunica con l’Helper tramite socket Unix. Per abilitare facoltativamente il canale di gestione da una GUI Windows sulla stessa LAN, ferma le AS ed esegui `sudo abt-manager pair IP_DEL_PC`. Usa il codice stampato e la porta 47890. Per revocare la connessione esegui `sudo abt-manager unpair`. Entrambi i comandi riavviano l’Helper. Questo canale va collaudato con la GUI Windows. L’accesso remoto alla gestione non collega le reti BACnet.

## Manutenzione

```bash
systemctl status abt-setup abt-helper abt-gui
sudo journalctl -u abt-setup -u abt-helper -u abt-gui -b
sudo systemctl restart abt-gui
```

Riavviare la sola GUI lascia attive le simulazioni. I dati sono in `/var/lib/abt-sim`, la configurazione riservata in `/etc/abt-sim`, i programmi in `/opt/abt-sim`. Il servizio usa l’account dedicato `abt-sim`. Fai il backup dei dati a stazioni ferme.

## Compilazione del pacchetto Linux

Con l’SDK .NET 8, da una copia pulita del repository su Linux, usa

```bash
dotnet publish Linux/ABTSimLinux.csproj -c Release -r linux-x64 --self-contained true -o Linux/bin/publish
install -m 755 Linux/manager.sh Linux/bin/publish/
tar -czf ABTSimManager-linux-x64.tar.gz -C Linux/bin/publish .
sha256sum ABTSimManager-linux-x64.tar.gz
```

Aggiorna la versione del progetto e le variabili `version` e `digest` in `install.sh` per ogni distribuzione. Pubblica il file come prerelease `linux-vX.Y.Z` separata dalla release stabile di Windows. Le immagini Siemens, i progetti e le chiavi restano sulla macchina dell’operatore.
