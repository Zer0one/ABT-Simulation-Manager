namespace AbtSim;

// Al primo Avvia QEMU apre la base due volte, prima per convalidare il
// differenziale senza rete e poi nel worker. Su Proxmox il primo saluto
// QMP ha richiesto 30 s. I limiti sono massimi, non ritardi di avvio.
internal static class StartupTimeouts
{
    internal const int QmpSeconds = 90;
    // Include connessione al worker, switch, apertura del disco e comandi QMP.
    internal const int WorkerMs = (QmpSeconds + 90) * 1000;
    // Primo disco, eventuale creazione TAP con UAC e avvio del worker.
    internal const int HelperSeconds = QmpSeconds + WorkerMs / 1000 + 180;
    internal const int ClientSeconds = HelperSeconds + 15;
    // Il browser include anche la lettura del progetto (vedere Web/app.js).
}
