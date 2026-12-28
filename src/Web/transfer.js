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
  ops: new Set(['deployUnofficial', 'exportUnofficial', 'removeUnofficial', 'setPxcProfile']),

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

  row(pack, local) {
    const item = document.createElement('li');
    const family = document.createElement('strong');
    family.textContent = pack.family;
    const version = document.createElement('span');
    version.className = 'sub';
    version.textContent = pack.version ? 'v' + pack.version : '—';
    const models = document.createElement('div');
    if (pack.models.length > 1) {
      const details = document.createElement('details');
      const summary = document.createElement('summary');
      summary.textContent = pack.models.length + ' modelli';
      summary.title = pack.models.join('\n');
      const list = document.createElement('p');
      list.className = 'sub';
      list.textContent = pack.models.join(' · ');
      details.append(summary, list);
      models.append(details);
    } else models.textContent = pack.models[0] || '—';
    const status = document.createElement('span');
    status.className = pack.valid ? 'sub' : 'sub warn';
    status.textContent = !pack.valid ? 'Non valido' : pack.busy ? 'VM attive' : '';
    item.append(family, version, models, status);
    if (local) {
      const actions = document.createElement('div');
      actions.className = 'actions';
      for (const [op, label] of [['exportUnofficial', 'Esporta'], ['removeUnofficial', 'Rimuovi']]) {
        const button = document.createElement('button');
        button.type = 'button';
        button.dataset.op = op;
        button.dataset.family = pack.family;
        button.textContent = label;
        button.setAttribute('aria-label', label + ' pack ' + pack.family);
        if (op === 'removeUnofficial') button.className = 'danger';
        button.disabled = true;
        actions.append(button);
      }
      item.append(actions);
    }
    return item;
  },

  controls(get, data, local, canAct) {
    const section = get('unofficial');
    const packs = data.unofficialPacks;
    section.hidden = !Array.isArray(packs);
    if (section.hidden) return;
    get('unofficial-import').hidden = get('unofficial-note').hidden = !local;
    const status = data.unofficialTransfer ? 'Gestione pacchetti in corso…' :
      packs.length ? '' : 'Nessun pacchetto installato.';
    const label = get('unofficial-status');
    if (label.textContent !== status) label.textContent = status;
    // Non perdere focus o elenco aperto quando si aggiorna l’inventario.
    const signature = JSON.stringify([local, packs]);
    if (this.rendered !== signature) {
      get('unofficial-list').replaceChildren(...packs.map(pack => this.row(pack, local)));
      this.rendered = signature;
    }
    for (const button of section.querySelectorAll('[data-op]')) {
      const { op, family } = button.dataset;
      button.dataset.blocked = String(!local || !this.allowed(data, op, family));
    }
    const profile = get('pxc-profile');
    const installed = packs.some(p => p.family === 'PXC' && p.valid);
    const selected = data.pxcProfile === 'pxc';
    if ((installed || selected) && profile.options.length === 1)
      profile.add(new Option('Unofficial Pack PXC', 'pxc'));
    if (!installed && !selected && profile.options.length > 1) profile.remove(1);
    if (profile.options.length > 1) profile.options[1].disabled = !installed;
    profile.value = selected ? 'pxc' : 'siemens';
    profile.disabled = !local || !canAct || data.unofficialTransfer || data.pxcBusy || (!installed && !selected);
    get('pxc-note').textContent = !local ? 'Per cambiare profilo usa la GUI locale dell’Helper.' :
      !installed && !selected ? 'Importa il pack PXC per scegliere il profilo.' :
      data.pxcBusy ? 'Ferma tutte le PXC, comprese quelle in pausa, per cambiare profilo.' :
      'Si applica ai prossimi avvii delle PXC di tutti i progetti.';
  },

  // Solo l’Helper può conoscere la famiglia alla lettura del file di importazione.
  allowed(data, op, mode) {
    if (data.unofficialTransfer || !Array.isArray(data.unofficialPacks)) return false;
    if (op === 'deployUnofficial') return true;
    if (op === 'setPxcProfile')
      return !data.pxcBusy && mode !== data.pxcProfile &&
        (mode === 'siemens' || (mode === 'pxc' && data.unofficialPacks.some(p => p.family === 'PXC' && p.valid)));
    const pack = data.unofficialPacks.find(p => p.family === mode);
    return !!pack && (op === 'removeUnofficial' ? !pack.busy : op === 'exportUnofficial' && pack.valid);
  },

  signature(data, endpoint, mode) {
    return JSON.stringify([endpoint.connectionId, data.unofficialPacks?.find(p => p.family === mode),
      mode === 'PXC' && data.pxcProfile]);
  },

  request(op, mode, data, endpoint, ask, execute) {
    if (!this.allowed(data, op, mode)) return;
    if (op !== 'removeUnofficial') return execute({ op, mode });
    const effect = mode === 'PXC' && data.pxcProfile === 'siemens' ? 'Il profilo Siemens resta selezionato. Le PXC attive continueranno a funzionare.' :
      mode === 'PXC' ? 'Le PXC useranno il profilo Siemens ai prossimi avvii.' :
      'Le stazioni PXG3 scompariranno dall’elenco finché non importerai di nuovo il pack.';
    ask({ op, mode }, 'Unofficial Pack · ' + mode, 'Rimuovere il pack ' + mode + '?',
      effect + ' I dischi delle stazioni e gli altri pacchetti verranno conservati.',
      'Rimuovi', this.signature(data, endpoint, mode));
  },

  run(command, perform) {
    const progress = {
      deployUnofficial: 'Importazione dell’Unofficial Pack…',
      exportUnofficial: 'Esportazione dell’Unofficial Pack…',
      removeUnofficial: 'Rimozione dell’Unofficial Pack…',
      setPxcProfile: 'Salvataggio del profilo PXC…'
    };
    return perform(command, progress[command.op], 'Operazione completata.');
  }
};
