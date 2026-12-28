'use strict';

// Il selettore rimane in tabella anche quando il modello offre un solo profilo.
function stationProfile(station, defaultProfile, enabled) {
  const cell = document.createElement('div');
  cell.className = 'station-profile';
  const label = document.createElement('span');
  label.className = 'narrow';
  label.textContent = 'Profilo';
  const menu = document.createElement('select');
  menu.dataset.profile = station.id;
  menu.setAttribute('aria-label', 'Profilo di ' + station.code);
  const labels = { siemens: 'Siemens', pxc: 'Unofficial Pack PXC', pxg3: 'Unofficial Pack PXG3' };
  const pxc = /^PXC/i.test(station.model);
  const selected = station.profile || (/^PXG3/i.test(station.model) ? 'pxg3' : pxc && defaultProfile);
  const editable = pxc && station.canChangeProfile === true && !station.recovery && station.state === 'stopped';
  if (editable) {
    menu.add(new Option('Predefinito · ' + (defaultProfile === 'pxc' ? 'PXC' : 'Siemens'), 'default'));
    menu.add(new Option(labels.siemens, 'siemens'));
    menu.add(new Option(labels.pxc, 'pxc'));
    menu.value = station.profileMode || 'default';
  } else menu.add(new Option(labels[selected] || '—', selected || ''));
  menu.title = station.profileMode === 'default' && labels[selected] ?
    'Profilo predefinito · ' + labels[selected] : menu.selectedOptions[0]?.textContent || '';
  menu.dataset.blocked = String(!editable);
  menu.disabled = !editable || !enabled;
  cell.append(label, menu);
  return cell;
}

// L’Helper sceglie le VM dall’intero progetto. Il filtro resta confinato alla tabella.
function createProjectControls({ get, inventory, connection, ready, projectLabel, ask, send, refresh, announce, failed }) {
  const group = get('project-controls'), pause = get('project-pause'), progress = get('project-progress');
  const actions = {
    stopProject: ['canStop', 'Arresto'],
    pauseProject: ['canPause', 'Pausa'],
    resumeProject: ['canResume', 'Ripresa'],
    restartProject: ['canRestart', 'Riavvio']
  };
  const sending = new Set();
  const scope = () => JSON.stringify([connection(), inventory().projectId]);
  let lastScope, lastJob, wasRunning;

  function allowed(op) {
    const control = inventory().projectControl;
    return ready() && !sending.has(scope()) && control?.revision && !control.operation &&
      Object.hasOwn(actions, op) && control[actions[op][0]] === true;
  }

  function update() {
    const control = inventory().projectControl;
    group.hidden = !control;
    if (!control) return;
    const active = control.operation;
    const resume = active === 'resumeProject' || (active !== 'pauseProject' && control.remembered > 0);
    pause.dataset.projectOp = resume ? 'resumeProject' : 'pauseProject';
    pause.textContent = resume ? 'Riprendi' : 'Pausa';
    pause.classList.toggle('accent', resume && !!control.canResume);
    pause.title = resume ?
      'Riprende solo le VM ancora sospese dalla pausa di progetto (' + control.remembered + ' memorizzate).' :
      'Sospende tutte le VM in esecuzione, anche quelle nascoste dal filtro. Le VM già in pausa restano escluse.';
    for (const button of group.querySelectorAll('button')) button.disabled = !allowed(button.dataset.projectOp);

    const text = active ? (actions[active]?.[1] || 'Progetto') + ' ' + control.completed + '/' + control.total : 'Progetto';
    if (progress.textContent !== text) progress.textContent = text;
    const key = scope();
    if (!active && control.message && key === lastScope && (wasRunning || lastJob !== control.jobId))
      announce(control.message, control.failed ? 'error' : 'ok');
    lastScope = key;
    lastJob = control.jobId;
    wasRunning = Boolean(active);
  }

  function valid(command, signature) {
    return signature === scope() && command.projectId === inventory().projectId &&
      allowed(command.op) && command.revision === inventory().projectControl.revision;
  }

  async function run(command) {
    const key = scope();
    if (!valid(command, key)) return;
    sending.add(key);
    update();
    try {
      await send(command);
    } catch (error) {
      if (key === scope()) failed(error);
    } finally {
      if (key === scope()) await refresh();
      sending.delete(key);
      update();
    }
  }

  group.addEventListener('click', event => {
    const op = event.target.closest('button')?.dataset.projectOp;
    if (!allowed(op)) return;
    const data = inventory();
    const command = { op, projectId: data.projectId, revision: data.projectControl.revision };
    if (op === 'pauseProject' || op === 'resumeProject') return run(command);
    const stop = op === 'stopProject';
    const target = stop ? 'Tutte le VM in esecuzione e in pausa verranno fermate.' :
      'Verranno riavviate solo le VM in esecuzione. Le VM già in pausa resteranno sospese.';
    ask(command, projectLabel(), stop ? 'Fermare le VM del progetto?' : 'Riavviare le VM del progetto?',
      target + ' Il comando include anche le AS nascoste dal filtro. Le modifiche non salvate possono andare perse.',
      stop ? 'Ferma' : 'Riavvia', scope());
  });

  return { update, valid, run, handles: op => Object.hasOwn(actions, op) };
}

// Le impostazioni appartengono all’Helper connesso, indipendentemente dal progetto.
function createAutoStartControls(get, perform) {
  const toggle = get('auto-start-enabled');
  const form = get('auto-start-delay-form');
  const input = get('auto-start-delay');
  const apply = get('auto-start-apply');
  const status = get('auto-start-status');
  const issue = get('auto-start-issue');
  let helperId, savedDelay;
  let edited = false;

  function validate() {
    const valid = input.validity.valid && Number.isInteger(input.valueAsNumber);
    get('auto-start-range').hidden = input.disabled || valid;
    apply.disabled = input.disabled || !valid || input.valueAsNumber === savedDelay;
  }

  input.addEventListener('input', () => {
    edited = input.valueAsNumber !== savedDelay;
    validate();
  });
  form.addEventListener('submit', event => {
    event.preventDefault();
    if (apply.disabled) return;
    perform({ op: 'autoStartSet', mode: 'delay', number: input.valueAsNumber },
      'Salvataggio dell’intervallo…', 'Intervallo tra gli avvii aggiornato.');
  });
  toggle.addEventListener('change', () => {
    if (toggle.disabled) return;
    perform({ op: 'autoStartSet', mode: toggle.checked ? 'on' : 'off' },
      'Salvataggio del riavvio automatico…', toggle.checked ? 'Riavvio automatico attivato.' : 'Riavvio automatico disattivato.');
  });

  return ({ connectionId, cfg, local, windows, busy, pending }) => {
    if (helperId !== connectionId) {
      helperId = connectionId;
      edited = false;
      input.value = '';
    }
    const hasDelay = Number.isInteger(cfg?.delaySeconds);
    const visible = typeof cfg?.enabled === 'boolean' && (local || hasDelay);
    get('auto-start').hidden = !visible;
    get('auto-start-login').hidden = !windows;
    // Durante il recupero resta possibile annullare gli avvii ancora in coda.
    toggle.disabled = !visible || busy || (!cfg.enabled && (pending || cfg.busy));
    if (!busy || !visible) toggle.checked = visible && cfg.enabled;
    form.hidden = !visible || !hasDelay;
    input.disabled = form.hidden || busy;
    if (!form.hidden) {
      savedDelay = cfg.delaySeconds;
      // Anche un altro client può aver applicato esattamente il valore in bozza.
      if (input.valueAsNumber === savedDelay) edited = false;
      if (!edited && input.value !== String(savedDelay)) input.value = String(savedDelay);
    }
    validate();

    let message = '';
    if (cfg?.enabled) {
      message = cfg.count + (cfg.count === 1 ? ' AS memorizzata' : ' AS memorizzate');
      if (cfg.busy) message += ' · Riavvio in corso… Deseleziona per annullare gli avvii in attesa.';
    } else if (cfg?.busy) message = 'Annullamento in corso…';
    if (status.textContent !== message) status.textContent = message;
    if (issue.textContent !== (cfg?.issue || '')) issue.textContent = cfg?.issue || '';
  };
}

function createVmStatus(el, withTip) {
  const states = {
    stopped: ['Ferma', 'vm-stopped', 'La VM è spenta.'],
    running: ['In esecuzione', 'good', 'QEMU sta eseguendo la VM.'],
    paused: ['In pausa', 'warn', 'VM sospesa, stato in memoria.'],
    fault: ['Anomalia', 'bad', 'Errore della VM o del controllore.'],
    unknown: ['Da verificare', 'warn', 'Stato della VM non confermato.']
  };
  const operations = {
    start: ['In avvio…', 'L’Helper prepara e avvia QEMU.'],
    stop: ['Arresto…', 'QEMU sta chiudendo la VM.'],
    pause: ['Sospensione…', 'La VM sta entrando in pausa.'],
    resume: ['Ripresa…', 'La VM riparte dal punto di pausa.'],
    restart: ['Riavvio…', 'Reset della VM senza chiudere QEMU.'],
    reset: ['Ripristino…', 'Eliminazione del disco della AS.'],
    pin: ['Associazione…', 'Modifica del collegamento di rete.'],
    setStationProfile: ['Profilo…', 'Salvataggio del profilo della AS.'],
    import: ['Importazione…', 'Lettura del disco da archivio.'],
    export: ['Esportazione…', 'Salvataggio del disco in archivio.'],
    queued: ['In attesa…', 'Comando in coda.'],
    checking: ['Verifica…', 'Controllo dello stato aggiornato.'],
    other: ['In corso…', 'L’Helper sta elaborando il comando.']
  };
  const template = el('div', 'net-tip vm-detail');
  function addLine(name, tone, detail) {
    const line = el('div');
    line.append(el('strong', tone, name), ' · ' + detail);
    template.append(line);
  }
  template.append(el('strong', '', 'VM QEMU'));
  for (const entry of Object.values(states)) addLine(...entry);
  template.append(el('strong', '', 'Operazioni'));
  for (const [name, detail] of Object.values(operations)) addLine(name, 'warn', detail);

  return (code, index, operation) => {
    const current = Object.hasOwn(states, code) ? states[code] : states.unknown;
    const progress = Object.hasOwn(operations, operation) ? operations[operation] : operations.other;
    const [label, color] = operation ? [progress[0], 'warn'] : current;
    const trigger = el('button', 'state ' + color, label);
    trigger.type = 'button';
    const tip = template.cloneNode(true);
    tip.id = 'vm-detail-' + index;
    trigger.addEventListener('keydown', event => {
      if (tip.hidden || !tip.classList.contains('scrollable')) return;
      if (event.key !== 'ArrowUp' && event.key !== 'ArrowDown') return;
      event.preventDefault();
      tip.scrollTop += event.key === 'ArrowDown' ? 42 : -42;
    });
    return withTip(el('div', 'vm-ref'), trigger, tip);
  };
}

// Con una sola AS la tabella può essere più bassa del tooltip.
function positionVmTip(tip) {
  const ref = tip.previousElementSibling.getBoundingClientRect();
  const viewport = document.documentElement.clientWidth;
  tip.style.maxWidth = tip.style.maxHeight = '';
  // Quando l’elenco richiede lo scorrimento, lascia raggiungibili sia la voce sia il testo.
  if (tip.scrollHeight > tip.clientHeight) {
    const side = Math.max(ref.left, viewport - ref.right) - 5;
    if (side >= 280) tip.style.maxWidth = side + 'px';
    else tip.style.maxHeight = (Math.max(ref.top, innerHeight - ref.bottom) - 5) + 'px';
  }
  const { width, height } = tip.getBoundingClientRect();
  tip.classList.toggle('scrollable', tip.scrollHeight > tip.clientHeight);
  const right = viewport - width - 4;
  const bottom = innerHeight - height - 4;
  let left = ref.left, top = ref.bottom;
  if (top > bottom) {
    if (ref.top >= height + 4) top = ref.top - height;
    else {
      // Se manca spazio sopra e sotto, lascia visibile la voce a lato del tooltip.
      if (ref.right <= right) left = ref.right;
      else if (ref.left >= width + 4) left = ref.left - width;
      top = ref.top + (ref.height - height) / 2;
    }
  }
  tip.style.top = Math.max(4, Math.min(top, bottom)) + 'px';
  tip.style.left = Math.max(4, Math.min(left, right)) + 'px';
}

// Le due GUI condividono la coda. Lasciare libere connessioni HTTP/1.1 per
// l'inventario e la navigazione anche durante trasferimenti lunghi.
function createStationOperations({ connection, project, ready, stationById, confirmationSignature,
  send, refresh, announce, failed, changed, vmStatus }) {
  const limit = 4;
  const jobs = new Map();
  const errors = new Map();
  let version = 0;
  let refreshTimer;
  const key = id => JSON.stringify([connection(), project(), String(id)]);
  const blocked = station => Boolean(station.operation || jobs.has(key(station.id)));
  const active = () => [...jobs.values()].some(job => job.connection === connection() && !job.finished);

  function decorate(row, station, index) {
    const id = key(station.id);
    const job = jobs.get(id);
    const op = job?.op || station.operation;
    const status = row.querySelector('.station-status');
    const progress = job?.queued ? 'queued' : job?.finished ? 'checking' : op;
    const indicator = vmStatus(station.state, index, progress);
    if (op) {
      row.dataset.operation = op;
      row.setAttribute('aria-busy', 'true');
      status.replaceChildren(indicator);
      row.querySelectorAll('[data-op], [data-pin], [data-profile]').forEach(control => {
        control.dataset.blocked = 'true';
        control.disabled = true;
      });
      return;
    }
    status.prepend(indicator);
    if (errors.has(id)) {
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
