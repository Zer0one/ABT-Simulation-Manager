'use strict';

// La legenda e i singoli stati usano gli stessi testi su Windows e Linux.
function createVmStatus(heading, el, withTip) {
  // Con poche AS la legenda può essere più alta dell'intera tabella.
  // Aprirla sopra il contenitore scorrevole e tenerla entro la finestra.
  function place(trigger, tip) {
    if (tip.showPopover) {
      tip.popover = 'manual';
      tip.showPopover();
    }
    const ref = trigger.getBoundingClientRect();
    const { width, height } = tip.getBoundingClientRect();
    const gap = 6;
    const bottom = innerHeight - gap - height;
    const top = ref.bottom + gap <= bottom ? ref.bottom + gap : ref.top - gap - height;
    tip.style.top = Math.max(gap, Math.min(top, bottom)) + 'px';
    tip.style.left = Math.max(gap, Math.min(ref.left, document.documentElement.clientWidth - gap - width)) + 'px';
  }

  const states = {
    stopped: ['Ferma', '', 'La VM è spenta.'],
    running: ['In esecuzione', 'good', 'La VM è attiva. La AS può essere ancora in avvio.'],
    paused: ['In pausa', 'warn', 'Esecuzione sospesa. Lo stato resta in memoria.'],
    fault: ['Anomalia', 'bad', 'Errore della VM o del processo che la controlla.'],
    unknown: ['Da verificare', 'warn', 'Lo stato della VM non è confermato.']
  };
  const legend = el('div', 'net-tip vm-tip');
  legend.id = 'vm-legend';
  for (const [label, , detail] of Object.values(states)) {
    const line = el('div');
    line.append(el('strong', '', label), el('div', '', detail));
    legend.append(line);
  }
  withTip(heading.parentElement, heading, legend, place);

  // Sulle viste compatte l’intestazione è nascosta. Lo stato resta consultabile nella riga.
  return (code, index) => {
    const [label, color, detail] = Object.hasOwn(states, code) ? states[code] : states.unknown;
    const trigger = el('button', 'state ' + color, label);
    trigger.type = 'button';
    const tip = el('div', 'net-tip vm-detail');
    tip.id = 'vm-detail-' + index;
    tip.append(el('strong', '', 'VM QEMU · ' + label), el('div', '', detail));
    return withTip(el('div', 'vm-ref'), trigger, tip, place);
  };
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
