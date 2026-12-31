# FIN · Etichette Equipments

L’estensione per Chrome cambia il testo nell’albero **Equipments** di Graphics Builder. Funziona in autonomia, anche senza il Manager. Il menu è disponibile dall’icona **Etichette Equipments** nella barra di Chrome o dal pulsante Estensioni.

| Modalità | Esempio |
|---|---|
| Descrizione | Humidity evaluation |
| Nome | HuEval |
| Nome [Descrizione] | HuEval [Humidity evaluation] |

Con l’interruttore spento, Equipments torna alla vista originale. Riaccendendolo ritrovi la modalità precedente. Le scelte si applicano subito alle schede già aperte con l’estensione e alle aperture successive sullo stesso profilo Chrome. Alla prima installazione è selezionata **Descrizione**.

Quando manca `shortName`, la riga conserva il testo originale. Se più punti hanno lo stesso nome, passa il mouse sull’etichetta per leggere anche la descrizione oppure usa **Nome [Descrizione]**. Se la descrizione manca o coincide con il nome, compare solo il nome.

## Cache FIN dei PXG3

Con la scheda della **pagina operatore** o del **Graphics Builder** aperto tramite **Edit** in primo piano, apri l’estensione e premi **Svuota cache FIN**. Il pulsante è disponibile anche con le etichette personalizzate disattivate. Se il Builder non è collegato alla finestra operatore, esegui il comando dalla pagina operatore.

Il pulsante svuota **Cache componenti FIN** del pack PXG3 1.1 nella sola finestra operatore interessata. Alla prossima apertura con **Edit**, FIN rilegge il catalogo dei componenti. Il Builder già aperto mantiene la grafica e le modifiche in corso. Le altre finestre operatore, la sessione, la cache del browser e la cache TCG rimangono invariate.

Puoi ripetere il comando anche se la cache è vuota, disattivata o assente. La durata impostata nel Manager resta invariata, con un valore predefinito di **120 secondi**. Il pulsante non attiva la cache sui PXG3 fisici.

Il popup usa `activeTab` e `scripting` per eseguire il comando solo su richiesta, sui percorsi `/om/` e `/graphicsBuilder/desigo` della scheda attiva. Dal Builder può raggiungere il documento operatore soltanto se le due finestre hanno la stessa origine. Riceve soltanto l’esito dell’operazione.

## Installazione

1. Scarica [FinLabels-1.1.0.zip](https://github.com/Zer0one/ABT-Simulation-Manager/releases/download/chrome-v1.1.0/FinLabels-1.1.0.zip) ed estrailo in una cartella permanente. Dal sorgente puoi usare direttamente `Chrome/FinLabels`.
2. Apri `chrome://extensions/` e attiva **Modalità sviluppatore**. Seleziona **Carica estensione non pacchettizzata** e indica la cartella contenente `manifest.json`. Mantieni accessibile quella cartella. Chrome 159 richiede che la modalità sviluppatore resti attiva per usare la copia locale.
3. Apri Graphics Builder. Se avevi già una scheda aperta prima dell’installazione, salva il lavoro e ricaricala una volta.

Per aggiornare, sostituisci i file nella stessa cartella e premi **Ricarica** sulla scheda dell’estensione in `chrome://extensions/`. Il comando di svuotamento è utilizzabile anche nelle schede già aperte. Per aggiornare le etichette delle schede aperte prima dell’installazione, salva il lavoro e riaprile.

## Funzionamento

Gli script si avviano nelle pagine HTTP o HTTPS con percorso `/graphicsBuilder/desigo` o un suo sottopercorso, su qualsiasi host. La versione 1.0.0 è stata provata sul PXG3.W100-2. Il codice usa i dati FIN già associati alle righe e non invia richieste di rete. Sostituisce solo il testo visibile e il tooltip delle etichette, lasciando invariati i record, gli identificatori, l’ordine e la grafica.

L’estensione conserva in `chrome.storage.local` il solo interruttore e la modalità, senza copiare nomi o dati di progetto. Dipende dalla struttura dell’albero e dal collegamento fra elementi e record della versione FIN del Builder. Se il collegamento manca, mantiene la visualizzazione originale.

Per eseguire le prove offline dalla radice del repository usa `node --test Prove/FinLabels/test.js Prove/FinCache/test.js`. Con Playwright e Chromium puoi anche eseguire `node Prove/FinLabels/browser.js` per verificare le due finestre e il popup con API Chrome e risposte FIN simulate. La variabile facoltativa `ABT_TEST_BROWSER` indica il percorso del browser di prova.
