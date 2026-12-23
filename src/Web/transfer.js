'use strict';

// Trasferimenti nel browser per un Helper Linux. Le due GUI mantengono
// l'autenticazione e l'endpoint utilizzati per i normali comandi.
function createArchiveTransfers({ connection, source, validate, onImport, error, RequestError }) {
  const input = document.getElementById('station-file');
  let selection = null;

  function choose(command) {
    selection = { command, connectionId: connection() };
    input.value = '';
    input.click();
  }

  input.addEventListener('cancel', () => { selection = null; });
  input.addEventListener('change', () => {
    const file = input.files[0];
    const pending = selection;
    input.value = '';
    selection = null;
    if (!file) return;
    if (!pending || pending.connectionId !== connection() || !validate(pending.command))
      return error('Helper, progetto o AS cambiati. Seleziona di nuovo l’archivio.');
    if (!file.size || !/\.abtsim$/i.test(file.name))
      return error('Scegli un archivio .abtsim non vuoto.');
    onImport({ ...pending.command, file });
  });

  async function save(response, name, handle) {
    if (!/^application\/(octet-stream|zip)(?:;|$)/i.test(response.headers.get('Content-Type') || '') ||
        !response.body || response.headers.get('Content-Length') === '0')
      throw new RequestError(502, 'Il server non ha restituito un archivio valido.');
    if (handle) {
      // Lo stream sostituisce il file di destinazione solo alla chiusura.
      await response.body.pipeTo(await handle.createWritable());
    } else {
      const file = await response.blob();
      if (!file.size) throw new RequestError(502, 'L’archivio ricevuto è vuoto.');
      const link = document.createElement('a');
      link.href = URL.createObjectURL(file);
      link.download = name;
      document.body.append(link);
      link.click();
      link.remove();
      setTimeout(() => URL.revokeObjectURL(link.href), 60000);
    }
  }

  async function send(command, headers, credentials, timeout) {
    const { file, ...params } = command;
    const upload = params.op === 'import';
    const path = upload ? '/station-import' : '/station-export';
    const name = (source(params.stationId)?.code || 'AS').replace(/[^a-zA-Z0-9._-]/g, '_').slice(0, 100) + '.abtsim';
    const guard = new AbortController();
    let expiry, handle;
    try {
      if (upload) {
        headers['Content-Type'] = 'application/octet-stream';
        headers['X-Request'] = encodeURIComponent(JSON.stringify(params));
        headers['X-Connection'] = params.connectionId;
      } else {
        headers['Content-Type'] = 'application/json';
        if (window.showSaveFilePicker) {
          try { handle = await window.showSaveFilePicker({ suggestedName: name }); }
          catch (e) {
            if (e.name === 'AbortError') return { cancelled: true };
            if (e.name !== 'SecurityError') throw e;
            // Alcuni browser consentono solo il normale download.
          }
        }
      }
      expiry = setTimeout(() => guard.abort(), timeout);
      const response = await fetch(path, {
        method: 'POST', mode: 'same-origin', credentials, cache: 'no-store', redirect: 'error',
        signal: guard.signal, headers, body: upload ? file : JSON.stringify(params)
      });
      if (response.status === 413) throw new RequestError(413, 'Archivio troppo grande.');
      if (upload || !response.ok || response.headers.get('Content-Type')?.startsWith('application/json')) {
        const reply = await response.json().catch(() => null);
        if (!response.ok || !reply?.ok || !upload)
          throw new RequestError(response.status, reply?.error || 'Trasferimento non confermato dal server.');
        return reply.data;
      }
      await save(response, name, handle);
      return { downloaded: true };
    } catch (e) {
      if (e instanceof RequestError) throw e;
      throw new RequestError(500, upload ?
        'Importazione interrotta. Verifica lo stato della AS prima di riprovare.' :
        'Esportazione interrotta. Controlla la connessione e la cartella di destinazione.');
    } finally {
      clearTimeout(expiry);
    }
  }

  return { choose, send, save };
}

// Il progetto resta completo. La vista segue i modelli installati sull’Helper connesso.
const unofficialPack = {
  ops: new Set(['deployUnofficial', 'exportUnofficial', 'removeUnofficial']),

  filter(inventory) {
    const installed = new Set((inventory.unofficialModels || []).map(model => model.toUpperCase()));
    const available = item => installed.has(item.model?.toUpperCase());
    const custom = item => item.unofficial || item.model?.toUpperCase() === 'PXG3.W100-2' || available(item);
    inventory.stations = inventory.stations.filter(item => {
      if (!custom(item)) return true;
      item.unofficial = true;
      // Se un file è stato rimosso fuori dal Manager, conserva i comandi di recupero.
      return item.recovery || available(item);
    });
    // I modelli del pacchetto non usano la chiave dell’immagine Siemens.
    inventory.models = inventory.models.filter(item => !custom(item));
  },

  controls(get, data, local) {
    const section = get('unofficial');
    const models = data.unofficialModels;
    section.hidden = !local || !Array.isArray(models);
    if (section.hidden) return;
    const installed = data.unofficialInstalled ?? models.length > 0;
    const status = !installed ? 'Nessun modello aggiuntivo installato.' :
      !models.length ? 'Pacchetto incompleto o incompatibile. Rimuovilo prima di importarne un altro.' :
      'Modelli sperimentali · ' + models.join(', ') + (data.unofficialBusy ?
        ' · Ferma le VM del pacchetto per rimuoverlo.' : ' · Rimuovi il pacchetto prima di importarne un altro.');
    const label = get('unofficial-status');
    if (label.textContent !== status) label.textContent = status;
    for (const button of section.querySelectorAll('[data-op]')) {
      const op = button.dataset.op;
      button.dataset.blocked = String(op === 'deployUnofficial' ? installed || !!data.unofficialBusy :
        op === 'removeUnofficial' ? !installed || !!data.unofficialBusy : !models.length);
    }
  },

  signature(data, endpoint) {
    return JSON.stringify([endpoint.connectionId, data.unofficialModels, data.unofficialInstalled]);
  },

  request(op, data, endpoint, ask, execute) {
    if (op !== 'removeUnofficial') return execute({ op });
    ask({ op }, data.unofficialModels.join(', ') || 'Unofficial Pack', 'Rimuovere l’Unofficial Pack?',
      'I modelli aggiuntivi scompariranno dall’elenco delle stazioni. Il simulatore ufficiale e i dischi delle VM resteranno invariati. Per riutilizzarli, importa di nuovo lo stesso pacchetto.',
      'Rimuovi', this.signature(data, endpoint));
  },

  run(command, perform) {
    const progress = {
      deployUnofficial: 'Importazione dell’Unofficial Pack…',
      exportUnofficial: 'Esportazione dell’Unofficial Pack…',
      removeUnofficial: 'Rimozione dell’Unofficial Pack…'
    };
    return perform(command, progress[command.op], 'Operazione completata.');
  }
};
