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
    menu.add(new Option('Predefinito · ' + (labels[defaultProfile] || labels.siemens), 'default'));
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
function createProjectControls({ get, el, inventory, connection, ready, device, projectLabel, ask, send, refresh, announce, failed }) {
  const group = get('project-controls'), pause = get('project-pause'), progress = get('project-progress');
  const power = get('project-power'), primary = get('project-primary'), stop = get('project-stop');
  const options = get('project-options'), menu = get('project-menu');
  const stopTitle = 'Ferma tutte le VM in esecuzione e in pausa, anche quelle nascoste dal filtro.';
  const actions = {
    startProject: ['canStart', 'Avvio'],
    startAllProject: ['canStartAll', 'Avvio'],
    stopProject: ['canStop', 'Arresto'],
    pauseProject: ['canPause', 'Pausa'],
    resumeProject: ['canResume', 'Ripresa'],
    restartProject: ['canRestart', 'Riavvio']
  };
  const sending = new Set();
  const scope = () => JSON.stringify([connection(), inventory().projectId]);
  const starts = op => op === 'startProject' || op === 'startAllProject';
  const revision = (control, op) => starts(op) ? control.startRevision : control.revision;
  let lastScope, lastJob, wasRunning;

  function allowed(op) {
    const control = inventory().projectControl;
    return ready() && !sending.has(scope()) && control && revision(control, op) && !control.operation &&
      Object.hasOwn(actions, op) && control[actions[op][0]] === true;
  }

  function showMenu(open) {
    menu.hidden = !open;
    options.setAttribute('aria-expanded', String(open));
  }

  options.addEventListener('click', () => showMenu(menu.hidden));
  power.addEventListener('keydown', event => {
    if (event.key === 'Escape' && !menu.hidden) {
      showMenu(false);
      options.focus();
    } else if (event.key === 'ArrowDown' && !options.hidden && !options.disabled) {
      event.preventDefault();
      showMenu(true);
      menu.querySelector('button:enabled')?.focus();
    }
  });
  function dismiss(event) {
    if (!menu.hidden && !power.contains(event.target)) showMenu(false);
  }
  document.addEventListener('pointerdown', dismiss);
  document.addEventListener('focusin', dismiss);

  function update() {
    const control = inventory().projectControl;
    group.hidden = !control;
    if (!control) return showMenu(false);
    const active = control.operation;
    const start = active === 'startProject' || (active !== 'stopProject' && control.stopped > 0);
    primary.dataset.projectOp = start ? 'startProject' : 'stopProject';
    primary.textContent = start ? 'Avvia' : 'Ferma';
    primary.className = start ? 'accent' : 'danger';
    primary.title = start ? 'Avvia solo le AS fermate dal comando di progetto (' +
      control.rememberedIds.length + ' di ' + control.stopped + ' avviabili).' : stopTitle;
    stop.title = stopTitle;
    stop.hidden = !start || !control.canStop;
    stop.dataset.projectOp = start ? 'stopProject' : '';
    options.hidden = !control.startRevision;
    options.disabled = options.hidden || !ready() || !!active || sending.has(scope());
    if (options.disabled || lastScope !== scope()) showMenu(false);
    const resume = active === 'resumeProject' || (active !== 'pauseProject' && control.remembered > 0);
    pause.dataset.projectOp = resume ? 'resumeProject' : 'pauseProject';
    pause.textContent = resume ? 'Riprendi' : 'Pausa';
    pause.classList.toggle('accent', resume && !!control.canResume);
    pause.title = resume ?
      'Riprende solo le VM ancora sospese dalla pausa di progetto (' + control.remembered + ' memorizzate).' :
      'Sospende tutte le VM in esecuzione, anche quelle nascoste dal filtro. Le VM già in pausa restano escluse.';
    for (const button of group.querySelectorAll('[data-project-op]'))
      button.disabled = button.hidden || !allowed(button.dataset.projectOp);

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
      allowed(command.op) && command.revision === revision(inventory().projectControl, command.op);
  }

  async function run(command) {
    const key = scope();
    if (!valid(command, key) || (command.op === 'startAllProject' && !command.stationIds?.length)) return;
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

  function targets(op) {
    const { stations, projectControl } = inventory();
    const ids = op === 'startAllProject' ? projectControl.startableIds : projectControl.rememberedIds;
    const wanted = new Set(ids);
    const rows = stations.filter(station => wanted.has(station.id));
    return rows.length === wanted.size ? rows : [];
  }

  // La selezione vive solo nella conferma. Un aggiornamento dello stato non deve ripristinare le spunte.
  function prepareConfirmation(command) {
    const list = get('project-selection'), confirm = get('confirm'), body = get('confirm-body');
    list.replaceChildren();
    list.onchange = null;
    list.hidden = !starts(command.op);
    if (list.hidden) return;
    const all = command.op === 'startAllProject';
    const description = body.textContent;
    const rows = targets(command.op).map(station => {
      const row = el(all ? 'label' : 'div'), text = el('span');
      const checkbox = all ? el('input') : null;
      if (checkbox) {
        checkbox.type = 'checkbox';
        checkbox.checked = true;
        checkbox.value = station.id;
        row.append(checkbox);
      }
      text.append(el('strong', '', station.code), station.description ? ' · ' + station.description : '');
      if (station.mode === 'npcap') text.append(el('span', 'sub', ['Npcap', station.ip && 'IP di progetto ' + station.ip,
        station.instance != null && 'Device Instance ' + station.instance, station.mac].filter(Boolean).join(' · ')));
      row.append(text);
      list.append(row);
      return { station, checkbox };
    });
    function select() {
      const selected = rows.filter(row => !row.checkbox || row.checkbox.checked).map(row => row.station);
      if (all) command.stationIds = selected.map(station => station.id);
      const npcap = selected.some(station => station.mode === 'npcap');
      if (npcap) command.force = true;
      else delete command.force;
      body.textContent = description + (npcap ? ' Npcap userà l’interfaccia «' + device().name +
        '». Verifica che la rete sia isolata e che IP, MAC e Device Instance siano univoci.' : '');
      confirm.className = 'accent';
      confirm.textContent = (npcap ? 'Avvia con Npcap' : 'Avvia') + ' (' + selected.length + ')';
      confirm.disabled = !ready() || !selected.length;
    }
    list.onchange = select;
    select();
  }

  group.addEventListener('click', event => {
    const op = event.target.closest('button')?.dataset.projectOp;
    if (!allowed(op)) return;
    if (menu.contains(event.target)) options.focus();
    showMenu(false);
    const data = inventory();
    const command = { op, projectId: data.projectId, revision: revision(data.projectControl, op) };
    if (op === 'pauseProject' || op === 'resumeProject') return run(command);
    if (starts(op)) {
      const rows = targets(op);
      if (!rows.length) return announce('Elenco delle AS cambiato. Aggiorna il progetto.', 'error');
      const npcap = rows.some(station => station.mode === 'npcap');
      if (npcap && (!device()?.up || data.network.issue))
        return announce(data.network?.issue || 'Verifica l’interfaccia Npcap prima di avviare le AS.', 'error');
      const all = op === 'startAllProject';
      if (!all && !npcap) return run(command);
      return ask(command, projectLabel(), all ? 'Avvia tutte le AS' : 'Avviare le AS fermate dal progetto?',
        all ? 'L’elenco include tutte le AS avviabili, anche quelle nascoste dal filtro. Deseleziona quelle da lasciare ferme.' :
          'Verranno avviate solo le AS fermate dal comando di progetto.', 'Avvia', scope());
    }
    const stop = op === 'stopProject';
    const target = stop ? 'Tutte le VM in esecuzione e in pausa verranno fermate.' :
      'Verranno riavviate solo le VM in esecuzione. Le VM già in pausa resteranno sospese.';
    ask(command, projectLabel(), stop ? 'Fermare le VM del progetto?' : 'Riavviare le VM del progetto?',
      target + ' Il comando include anche le AS nascoste dal filtro. Le modifiche non salvate possono andare perse.',
      stop ? 'Ferma' : 'Riavvia', scope());
  });

  return { update, valid, run, prepareConfirmation, handles: op => Object.hasOwn(actions, op) };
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

// La durata vale anche quando solo alcune WS hanno la cache attiva.
function createFinDurationControls(get, perform) {
  const form = get('fin-duration-form');
  const input = get('pxg3-fin-minutes');
  const apply = get('fin-duration-apply');
  let helperId, saved, revision;
  let edited = false;

  function validate() {
    const valid = input.validity.valid && Number.isInteger(input.valueAsNumber);
    get('fin-duration-range').hidden = input.disabled || valid;
    apply.disabled = input.disabled || !valid || input.valueAsNumber === saved;
  }

  input.addEventListener('input', () => {
    edited = input.valueAsNumber !== saved;
    validate();
  });
  form.addEventListener('submit', event => {
    event.preventDefault();
    validate();
    if (apply.disabled) return;
    perform({ op: 'qemuTune', mode: 'pxg3FinCacheMinutes', number: input.valueAsNumber, revision },
      'Salvataggio della durata della cache FIN…', 'Durata della cache FIN salvata per i prossimi avvii.');
  });

  return (connectionId, tuning, blocked) => {
    if (connectionId !== helperId) {
      helperId = connectionId;
      edited = false;
    }
    revision = tuning?.revision;
    saved = tuning?.pxg3FinCacheMinutes;
    form.hidden = !revision || !Number.isInteger(saved);
    input.disabled = form.hidden || blocked;
    if (!form.hidden) {
      if (input.valueAsNumber === saved) edited = false;
      if (!edited && input.value !== String(saved)) input.value = String(saved);
    }
    validate();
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
    setStationTuning: ['Ottimizzazioni…', 'Salvataggio delle ottimizzazioni della AS.'],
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

// Una sola lettura in corso. Se nel frattempo termina un altro comando,
// serve un inventario successivo alla sua risposta, anche con più clic su Aggiorna.
function createInventoryReader(read) {
  let pending = null;
  let again = false;
  let remember = false;
  async function drain() {
    try {
      do {
        again = false;
        const save = remember;
        remember = false;
        await read(save);
      } while (again);
    } finally {
      pending = null;
    }
  }
  return function refresh(save) {
    again = true;
    remember ||= save === true;
    return pending ??= drain();
  };
}

// I peer meno recenti inviano soltanto il messaggio nel campo helperError.
function inventoryBusy(inventory) {
  return inventory?.helperBusy === true || /^Helper (?:temporaneamente )?occupato\b/i.test(inventory?.helperError?.trim());
}

function inventoryDelayed(error) {
  return error.status === 408 || error.status === 504 ||
    (error.status === 409 && /^(?:GUI|Helper) (?:temporaneamente )?occupat[ao]\b/i.test(error.message));
}

function startNetworkSignature(network, device) {
  // La revisione globale del bridge comprende anche lo stato delle TAP
  // delle altre AS. Per Avvia conta la configurazione del bridge scelto.
  const config = network?.bridgeConfig
    ? [device?.issue, [...(device?.ports || [])].sort(),
       (device?.addresses || []).map(a => [a.cidr, a.managed]).sort()]
    : network?.revision;
  return [network?.mode, network?.deviceId, device?.name || network?.deviceName, device?.up, network?.issue, config];
}

// Solo i comandi di esecuzione possono essere accodati sull'ultimo stato noto.
// Ripristino, archivi e modifiche di configurazione richiedono dati aggiornati.
const queueableStationOps = new Set(['start', 'stop', 'restart', 'pause', 'resume']);

// Le due GUI condividono la coda. Lasciare libere connessioni HTTP/1.1 per
// l'inventario e la navigazione anche durante trasferimenti lunghi.
function createStationOperations({ connection, project, ready, canQueue, stationById, confirmationSignature,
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
      row.querySelectorAll('[data-op], [data-pin], [data-profile], [data-fin-cache]').forEach(control => {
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
        const uncertain = job.op === 'start' && [0, 408, 504].includes(error.status);
        const message = uncertain ? 'Avvio senza conferma. Controlla lo stato aggiornato della VM.' : error.message;
        errors.set(job.key, { message, revision: job.command.revision, id: job.id });
        announce(message, 'error');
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
    const immediate = ready();
    if ((!immediate && !canQueue(command.op)) || command.projectId !== project() || !station || blocked(station) ||
        command.revision !== station.revision) return;
    const id = key(station.id);
    const job = { key: id, connection: connection(), id: station.id, op: command.op,
      signature: confirmationSignature(station, command.op), command, progress, completed, queued: true };
    errors.delete(id);
    jobs.set(id, job);
    if (immediate && jobs.size <= limit) dispatch(job);
    else announce(station.code + (immediate ? ' in attesa di un posto libero.' : ' in attesa di verifica.'));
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
