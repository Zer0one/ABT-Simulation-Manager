'use strict';

function createVmStatus(el, withTip) {
  const states = {
    stopped: ['Ferma', 'vm-stopped', 'La VM è spenta.'],
    running: ['In esecuzione', 'good', 'QEMU sta eseguendo la VM.'],
    paused: ['In pausa', 'warn', 'VM sospesa, stato in memoria.'],
    fault: ['Anomalia', 'bad', 'Errore della VM o del controllore.'],
    unknown: ['Da verificare', 'warn', 'Stato della VM non confermato.']
  };
  return (code, index) => {
    const [label, color] = Object.hasOwn(states, code) ? states[code] : states.unknown;
    const trigger = el('button', 'state ' + color, label);
    trigger.type = 'button';
    const tip = el('div', 'net-tip vm-detail');
    tip.id = 'vm-detail-' + index;
    tip.append(el('strong', '', 'VM QEMU'));
    for (const [name, tone, detail] of Object.values(states)) {
      const line = el('div');
      line.append(el('strong', tone, name), ' · ' + detail);
      tip.append(line);
    }
    return withTip(el('div', 'vm-ref'), trigger, tip);
  };
}

// Con una sola AS la tabella può essere più bassa del tooltip.
function positionVmTip(tip) {
  const ref = tip.previousElementSibling.getBoundingClientRect();
  const { width, height } = tip.getBoundingClientRect();
  const top = ref.bottom + 3 + height <= innerHeight ? ref.bottom + 3 : ref.top - height - 3;
  tip.style.top = Math.max(4, top) + 'px';
  tip.style.left = Math.max(4, Math.min(ref.left, document.documentElement.clientWidth - width - 4)) + 'px';
}

// Le due GUI condividono la coda. Lasciare libere connessioni HTTP/1.1 per
// l'inventario e la navigazione anche durante trasferimenti lunghi.
function createStationOperations({ connection, project, ready, stationById, confirmationSignature,
  send, refresh, announce, failed, changed, state }) {
  const limit = 4;
  const jobs = new Map();
  const errors = new Map();
  const labels = {
    start: 'In avvio…', stop: 'Arresto…', pause: 'Sospensione…', resume: 'Ripresa…',
    restart: 'Riavvio…', reset: 'Ripristino…', pin: 'Associazione…',
    import: 'Importazione…', export: 'Esportazione…'
  };
  let version = 0;
  let refreshTimer;
  const key = id => JSON.stringify([connection(), project(), String(id)]);
  const blocked = station => Boolean(station.operation || jobs.has(key(station.id)));
  const active = () => [...jobs.values()].some(job => job.connection === connection() && !job.finished);

  function decorate(row, station) {
    const id = key(station.id);
    const job = jobs.get(id);
    const op = job?.op || station.operation;
    const status = row.querySelector('.station-status');
    if (op) {
      row.dataset.operation = op;
      row.setAttribute('aria-busy', 'true');
      const progress = job?.queued ? 'In attesa…' : job?.finished ? 'Verifica…' : labels[op] || 'In corso…';
      status.replaceChildren(state(progress, 'warn'));
      row.querySelectorAll('[data-op], [data-pin]').forEach(control => {
        control.dataset.blocked = 'true';
        control.disabled = true;
      });
    } else if (errors.has(id)) {
      const issue = document.createElement('div');
      issue.className = 'reason';
      issue.textContent = errors.get(id).message;
      status.append(issue);
    }
  }

  async function dispatch(job) {
    job.queued = false;
    announce(job.progress);
    try {
      const transfer = job.op === 'export' || job.op === 'import';
      const result = await send(job.command, transfer ? 900000 : job.op === 'start' ? 540000 : 220000);
      if (job.key === key(job.id)) {
        if (result?.cancelled) announce('Operazione annullata.');
        else announce(job.completed, 'ok');
      }
    } catch (error) {
      if (error.status === 401 || error.status === 403) failed(error);
      else if (job.key === key(job.id)) {
        errors.set(job.key, { message: error.message, revision: job.command.revision, id: job.id });
        announce(error.message, 'error');
      }
    } finally {
      job.command = null; // rilascia anche l'eventuale archivio selezionato
      job.finished = ++version;
      changed();
      clearTimeout(refreshTimer);
      refreshTimer = setTimeout(() => { if (ready()) refresh(); }, 0);
    }
  }

  function run(command, progress, completed) {
    const station = stationById(command.stationId);
    if (!ready() || command.projectId !== project() || !station || blocked(station) ||
        command.revision !== station.revision) return;
    const id = key(station.id);
    const job = { key: id, connection: connection(), id: station.id, op: command.op,
      signature: confirmationSignature(station, command.op), command, progress, completed, queued: true };
    errors.delete(id);
    jobs.set(id, job);
    if (jobs.size <= limit) dispatch(job);
    else announce(station.code + ' in attesa di un posto libero.');
    version++;
    changed();
  }

  // Uno status richiesto prima della risposta al comando non può sbloccare
  // la riga. Prima di inviare la coda controllare nuovamente AS e contesto.
  function accept(mark) {
    for (const [id, job] of jobs) {
      if (job.finished && job.finished <= mark) {
        jobs.delete(id);
        version++;
      }
    }
    for (const [id, error] of errors) {
      const station = stationById(error.id);
      if (!station || station.operation || error.revision !== station.revision) {
        errors.delete(id);
        version++;
      }
    }
    let slots = limit - [...jobs.values()].filter(job => !job.queued).length;
    for (const [id, job] of jobs) {
      if (!job.queued) continue;
      const station = stationById(job.id);
      if (!ready() || id !== key(job.id) || !station || station.operation ||
          job.signature !== confirmationSignature(station, job.op)) {
        jobs.delete(id);
        announce('Stato cambiato. Comando in attesa annullato.', 'error');
      } else if (slots > 0) {
        slots--;
        dispatch(job);
      } else continue;
      version++;
    }
  }

  function cancelQueued() {
    clearTimeout(refreshTimer);
    errors.clear();
    for (const [id, job] of jobs) {
      if (job.queued) {
        jobs.delete(id);
        announce('Cambio di contesto. Comandi in attesa annullati.');
      }
    }
    version++;
  }

  return { run, active, blocked, decorate, accept, cancelQueued, get version() { return version; } };
}
