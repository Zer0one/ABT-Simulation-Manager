'use strict';

(() => {
  const get = id => document.getElementById(id);
  const selector = get('asm-project');
  const folderPath = get('folder-path');
  const main = document.querySelector('main');
  const stationsView = get('stations');
  const stationFilter = get('station-filter');
  const networkMode = get('network-mode');
  const networkDevice = get('network-device');
  const helper = get('asm-helper');
  const helperForm = get('connection');
  const helperMode = get('helper-mode');
  const helperIp = get('helper-ip');
  const helperPort = get('helper-port');
  const helperCode = get('helper-code');
  const helperResult = get('connection-result');
  const autoStartControls = createAutoStartControls(get, perform);
  const finDurationControls = createFinDurationControls(get, (...args) => {
    if (keyState !== 'clean') return announce('Concludi prima la modifica alla chiave.', 'error');
    return perform(...args);
  });
  const access = get('access');
  const accessEnabled = get('access-enabled');
  const accessIp = get('access-ip');
  const accessPort = get('access-port');
  const accessClient = get('access-client');
  const manualCode = get('access-code');
  const localKeyNote = get('key-scope').textContent;
  const runtimeOps = new Set(['exportRuntime', 'deployRuntime', ...unofficialPack.ops]);
  const defaultPort = 47890;
  const feedback = get('message');
  const dialog = get('confirmation');
  const tabs = Array.from(document.querySelectorAll('[data-view]'));
  const folderOps = new Set(['folder', 'pickFolder', 'dropFolder']);
  const projectOps = new Set([...folderOps, 'resetFolder', 'browse']);
  const pollMs = 2500;

  // Il launcher locale consegna la sessione nel frammento, mai nei parametri HTTP.
  // Sulla LAN il browser ha già eseguito l’accesso HTTPS.
  const lanPage = document.documentElement.dataset.lan === 'true';
  const session = lanPage ? null : (() => {
    const initial = location.hash.slice(1);
    if (initial) history.replaceState(null, '', location.pathname);
    try {
      if (initial) sessionStorage.setItem('asm.session', initial);
      return initial || sessionStorage.getItem('asm.session');
    } catch {
      return initial;
    }
  })();

  const emptyInventory = () => ({ projects: [], projectId: null, stations: [], taps: [], models: [], image: null,
    catalog: null, network: null, storage: null });
  let data = emptyInventory();
  let endpoint = null;
  let newPairing = false;
  let accessInfo = null;
  let accessDraft = null;
  let accessRead = 0;
  let manualExpiry = 0;
  let view = 'stations';
  const viewPositions = new Map();
  let mode = 'checking';
  let catalogReady = false;
  let selected = null;
  let rememberChoice = null;
  let lastCheck = '';
  let bacnetExpiry = 0;
  let bacnetExpired = true;
  let timer = 0;
  let revision = 0;
  let busy = false;
  let authorized = lanPage || Boolean(session);
  let confirmation = null;
  let projectSignature = null;
  let editingPath = false;
  let folderError = '';
  let stationSignature = null;
  let tapSignature = null;
  let networkSignature = null;
  let networkRevision = null;
  let keysSignature = null;
  let keyRevision = 0;
  let keyState = 'clean';
  let nextView = null;
  const linux = () => remote() && Boolean(data.network) && (data.platform === 'linux' || data.network.bridgeConfig === true ||
    (!data.network.deviceId && data.network.deviceName === 'br-abt'));
  const windows = () => !linux() && Boolean(data.network);

  // Tutte le stringhe dei progetti e dell’Helper diventano nodi di testo.
  function el(tag, css = '', text) {
    const item = document.createElement(tag);
    if (css) item.className = css;
    if (text !== undefined) item.textContent = text;
    return item;
  }

  function box(...children) {
    const item = el('div');
    item.append(...children);
    return item;
  }

  const sub = value => el('div', 'sub', value);
  const state = (value, css = '') => el('span', 'state ' + css, value);
  const narrow = label => el('span', 'narrow', label);
  const stationById = id => data.stations.find(item => String(item.id) === String(id));
  const tapByNumber = number => data.taps.find(item => item.number === Number(number));
  const currentProject = () => data.projects.find(item => item.id === data.projectId);
  const projectLabel = () => selector.selectedOptions[0]?.textContent || currentProject()?.name;
  const tapName = number => tapByNumber(number)?.name || 'ABTSimTAP' + String(number).padStart(2, '0');
  const free = tap => tap.status === 'free' && !tap.fixed && !tap.owner;
  const connected = () => mode === 'up' && authorized;
  const canAct = () => connected() && !busy;
  const canBrowse = () => catalogReady && authorized && !busy;
  const waitingForStations = () => mode === 'waiting' && authorized && !busy && Boolean(lastCheck) &&
    selected === data.projectId && selectable(currentProject());
  const canQueue = op => queueableStationOps.has(op) && waitingForStations();
  const canRun = op => projectOps.has(op) ? canBrowse() : canAct() || canQueue(op);
  const local = () => endpoint?.mode === 'local';
  const remote = () => endpoint?.mode === 'remote';
  const selectable = project => Boolean(project && (project.kind !== 'remote' || (local() && project.available === true)));
  const managesTaps = () => windows() || (linux() && data.tapManagement === true);
  const stationFiles = () => linux() && data.stationTransfer === true;

  function button(op, label, active = true, css = '') {
    const b = el('button', css, label);
    b.type = 'button';
    b.dataset.op = op;
    b.dataset.blocked = String(!active);
    b.disabled = !active || !canRun(op);
    return b;
  }

  function announce(message, level = '') {
    feedback.dataset.level = level;
    feedback.textContent = message;
  }

  class RequestError extends Error {
    constructor(status, text) {
      super(text);
      this.status = status;
    }
  }

  const refresh = createInventoryReader(readInventory);

  const projectControls = createProjectControls({
    get, el, inventory: () => data, connection: () => endpoint?.connectionId, device: () => selectedDevice(),
    ready: () => canAct() && selectable(currentProject()),
    projectLabel, ask, send, refresh, announce, failed
  });

  const jobs = createStationOperations({
    connection: () => endpoint?.connectionId,
    project: () => data.projectId,
    ready: () => canAct() && selectable(currentProject()),
    canQueue, stationById, confirmationSignature, send, refresh, announce, failed, vmStatus: createVmStatus(el, withTip),
    changed() {
      renderStations();
      synchronizeControls();
    }
  });

  const transfers = createArchiveTransfers({
    connection: () => endpoint?.connectionId,
    source: stationById,
    RequestError,
    error: message => announce(message, 'error'),
    validate(command) {
      const station = stationById(command.stationId);
      return canAct() && stationFiles() && data.projectId === command.projectId && selectable(currentProject()) &&
        station?.state === 'stopped' && !jobs.blocked(station) && station.canImport && station.revision === command.revision;
    },
    onImport(command) {
      const station = stationById(command.stationId);
      const replace = station.hasDisk ?? station.canReset;
      const target = [station.code, station.model, projectLabel(), command.file.name].filter(Boolean).join(' · ');
      if (replace) command.force = true;
      ask(command, target, replace ? 'Sostituire il disco della AS?' : 'Importare il disco della AS?',
        (replace ? 'Il programma e i dati salvati nel disco attuale verranno sostituiti. Per conservarli, annulla e scegli Esporta. ' : '') +
        'Importa solo archivi attendibili. La VM resterà ferma.', replace ? 'Sostituisci' : 'Importa',
        confirmationSignature(station, 'import'));
    }
  });

  async function send(command, timeout = 48000) {
    const isKey = command.op === 'keyGet' || command.op === 'keySet';
    if ((isKey || runtimeOps.has(command.op) || command.op === 'helperFolder' || command.op === 'qemuTune' || command.op.startsWith('access')) && !local())
      throw new RequestError(409, 'Operazione disponibile solo con l’Helper locale.');
    if (command.op !== 'connectionInfo' && (endpoint || !['lanInfo', 'lanSet'].includes(command.op))) {
      if (!endpoint) throw new RequestError(409, 'Verifica prima la connessione all’Helper.');
      command = { ...command, connectionId: endpoint.connectionId };
    }
    if (stationFiles() && (command.op === 'import' || command.op === 'export'))
      return transfers.send(command, lanPage ? {} : { Authorization: 'Bearer ' + session },
        lanPage ? 'same-origin' : 'omit', timeout);
    const guard = new AbortController();
    const expiry = setTimeout(() => guard.abort(), timeout);
    try {
      const response = await fetch('/api', {
        method: 'POST',
        mode: 'same-origin',
        referrerPolicy: 'same-origin',
        credentials: lanPage ? 'same-origin' : 'omit',
        cache: 'no-store',
        redirect: 'error',
        signal: guard.signal,
        headers: lanPage ? { 'Content-Type': 'application/json' } :
          { 'Content-Type': 'application/json', Authorization: 'Bearer ' + session },
        body: JSON.stringify(command)
      });
      const reply = await response.json().catch(() => null);
      if (guard.signal.aborted) throw new RequestError(408, 'Tempo di risposta scaduto.');
      if (!response.ok || !reply?.ok) {
        const error = !isKey && typeof reply?.error === 'string' ? reply.error :
          isKey ? 'Operazione sulla chiave non riuscita.' : 'Risposta del servizio locale non valida.';
        throw new RequestError(response.status, error);
      }
      return reply.data;
    } catch (error) {
      if (error instanceof RequestError) throw error;
      if (guard.signal.aborted) throw new RequestError(408, 'Tempo di risposta scaduto.');
      throw new RequestError(0, 'Collegamento interrotto.');
    } finally {
      clearTimeout(expiry);
    }
  }

  function synchronizeControls() {
    selector.disabled = !canBrowse() || keyState === 'saving';
    get('refresh').disabled = busy || !authorized;
    lanControls();
    helperControls();
    unofficialPack.controls(get, data, local(), canAct());
    const tuning = local() && data.qemu?.tuning;
    const fin = get('pxg3-fin-cache');
    get('qemu-tuning').hidden = !tuning?.revision || typeof tuning.pxg3FinCache !== 'boolean';
    get('fin-cache-pack').hidden = tuning?.finCacheAvailable === true;
    fin.checked = tuning?.pxg3FinCache === true;
    fin.disabled = !tuning?.revision || !canAct() || data.unofficialTransfer || (!tuning.finCacheAvailable && !fin.checked);
    finDurationControls(endpoint?.connectionId, tuning, !canAct() || data.unofficialTransfer);
    projectControls.update();
    document.querySelectorAll('main [data-op], [data-pin], [data-profile], [data-fin-cache], #key-list input').forEach(item => {
      // Un inventario temporaneamente occupato non cancella la modifica in corso.
      if (item.id === 'asm-key-entry') {
        item.readOnly = !canAct() || keyState === 'saving';
        item.disabled = item.dataset.blocked === 'true';
      } else {
        item.disabled = !canRun(item.dataset.op) || item.dataset.blocked === 'true' ||
          (runtimeOps.has(item.dataset.op) && !local()) ||
          (item.dataset.op === 'exportRuntime' && !data.image?.available) ||
          (item.dataset.op === 'deployRuntime' && data.image?.available) ||
          (item.dataset.op === 'createTap' && !managesTaps()) ||
          (item.dataset.op === 'clear-key' && keyState === 'saving');
      }
    });
    if (dialog.open) get('confirm').disabled = !canRun(confirmation?.command.op) || confirmation?.command.stationIds?.length === 0;
    folderPath.readOnly = !canBrowse();
    networkControls();
    folderControls();
  }

  function connection(newMode, reason = '', validCatalog = false) {
    const previous = mode;
    if ((previous === 'up' || previous === 'waiting') && newMode !== 'up' && newMode !== 'waiting') jobs.cancelQueued();
    mode = newMode;
    // Solo una risposta status valida autorizza l'uso del catalogo della GUI.
    catalogReady = validCatalog;
    helper.dataset.mode = mode === 'waiting' ? 'checking' : mode;
    const label = { up: 'Helper connesso', waiting: 'Helper occupato', checking: 'Helper in verifica', down: 'Helper non raggiungibile' };
    if (previous !== newMode) get('helper-status').textContent = label[mode];
    const isOnline = connected();
    const stale = get('stale');
    stale.hidden = isOnline;
    main.classList.toggle('stale', !isOnline);
    const last = lastCheck ? 'Ultimo stato noto alle ' + lastCheck + '. ' : '';
    if (!isOnline) {
      updateBacnet();
      const notice = waitingForStations() ? last + 'Puoi mettere in coda i comandi delle altre AS.' :
        catalogReady ? reason + ' Progetti disponibili sul PC della GUI. Comandi dell’Helper disabilitati.' :
        reason + ' ' + last + 'Comandi disabilitati.';
      if (stale.textContent !== notice) stale.textContent = notice;
      if (newMode === 'down' || !authorized) {
        if (helperResult.dataset.level === 'ok') connectionResult();
        if (dialog.open) dialog.close('cancel');
        if (!authorized || keyState === 'clean') clearKeys();
      }
    } else if (previous === 'down' && !feedback.dataset.level) {
      announce('Helper riconnesso. Inventario aggiornato.', 'ok');
    }
    get('detail').textContent = isOnline ? 'Inventario aggiornato alle ' + lastCheck + '.' :
      mode === 'waiting' ? 'Lettura automatica in corso. I comandi in attesa saranno verificati prima dell’invio.' :
      !authorized ? (lanPage ? 'Ricarica la pagina per accedere di nuovo.' : 'Riapri la WebApp dal collegamento di Windows.') :
        remote() ? 'Verifica l’Helper sul PC remoto e la sua disponibilità in rete.' :
          'La pagina riprova il collegamento. Se hai chiuso l’Helper, riapri ABTSimGui.exe oppure avvia ABTSimHelper.exe.';
    synchronizeControls();
  }

  function waitForInventory() {
    connection('waiting', 'Inventario in attesa. Nuovo tentativo automatico.');
  }

  function failed(error, poll = false) {
    if (poll && inventoryDelayed(error)) return waitForInventory();
    if (error.status === 401 || error.status === 403) {
      authorized = false;
      connection('checking', lanPage ? 'Sessione non valida. Ricarica la pagina per accedere di nuovo.' :
        'Sessione non valida. Riapri la WebApp dal collegamento di Windows.');
    } else if (error.status === 503 || error.status === 0) {
      connection('down', (error.status === 503 && poll ? error.message : 'Helper non raggiungibile.') + ' Nuovo tentativo di connessione automatico.');
    } else if (poll) {
      connection('checking', error.message);
    }
    if (!poll) announce(error.message, 'error');
  }

  function schedule() {
    clearTimeout(timer);
    const fast = (mode === 'waiting' && jobs.active()) || (connected() && data.projectControl?.operation);
    if (authorized) timer = setTimeout(refresh, fast ? 900 : pollMs);
  }

  function connectionResult(message = '', level = '') {
    helperResult.dataset.level = level;
    helperResult.textContent = message;
  }

  // Il modulo propone una destinazione. L'intestazione indica sempre quella effettiva.
  function helperControls() {
    const locked = !authorized || !endpoint || !catalogReady || busy || jobs.active() || keyState === 'saving';
    const showRemote = helperMode.value === 'remote';
    const paired = endpoint?.paired && endpoint.ip === helperIp.value.trim() &&
      endpoint.port === helperPort.valueAsNumber;
    const needsCode = showRemote && (!paired || newPairing);
    helperMode.disabled = get('helper-connect').disabled = locked;
    get('helper-ip-field').hidden = get('helper-port-field').hidden = !showRemote;
    helperIp.disabled = helperPort.disabled = locked || !showRemote;
    get('helper-code-field').hidden = get('pairing-note').hidden = !needsCode;
    helperCode.disabled = locked || !needsCode;
    if (!needsCode || !authorized) helperCode.value = '';
    get('pair-again').hidden = !showRemote || needsCode;
    get('pair-again').disabled = locked;
    get('remote-note').hidden = !showRemote;
    storageControls();
    const current = connected() && helperMode.value === endpoint.mode && !needsCode;
    autoStartControls({ connectionId: endpoint?.connectionId, cfg: current ? data.autoStart : null,
      local: local(), windows: data.platform !== 'linux' && !linux(), busy, pending: jobs.active() });
    accessControls();
  }

  function canEditStorage() {
    return canAct() && !jobs.active() && local() && helperMode.value === 'local' && !data.storage?.busy &&
      Boolean(data.storage?.path && data.storage.revision);
  }

  function storageControls() {
    const storage = connected() ? data.storage : null;
    const path = storage?.path || '';
    get('storage-folder').hidden = !path;
    const field = get('storage-path');
    if (field.textContent !== path) field.textContent = path;
    get('storage-actions').hidden = !local() || !path;
    get('storage-busy').hidden = !storage?.busy;
    get('storage-pick').disabled = !canEditStorage();
    get('storage-default').disabled = !canEditStorage() || path === storage?.defaultPath;
    get('storage-default').title = local() ? storage?.defaultPath || '' : '';
  }

  function changeHelperFolder(mode) {
    if (!canEditStorage() || get('storage-' + mode).disabled) return;
    perform({ op: 'helperFolder', mode, revision: data.storage.revision },
      mode === 'pick' ? 'Scegli la cartella dati dell’Helper e conferma lo spostamento…' : 'Ripristino della cartella dati predefinita…',
      'Cartella dati dell’Helper aggiornata. I dischi esistenti restano al loro posto.');
  }

  get('storage-pick').addEventListener('click', () => changeHelperFolder('pick'));
  get('storage-default').addEventListener('click', () => changeHelperFolder('default'));

  function resetHelperForm() {
    newPairing = false;
    helperCode.value = '';
    helperMode.value = endpoint?.mode || 'local';
    helperIp.value = endpoint?.ip || '';
    helperIp.setCustomValidity('');
    helperPort.value = endpoint?.port || defaultPort;
    connectionResult();
    helperControls();
  }

  function useEndpoint(info) {
    if (!info?.connectionId || !['local', 'remote'].includes(info.mode))
      throw new RequestError(500, 'Configurazione della connessione non disponibile.');
    if (endpoint?.connectionId === info.connectionId) return;
    const changed = Boolean(endpoint);
    jobs.cancelQueued();
    endpoint = info;
    const address = get('helper-address');
    address.hidden = !remote();
    address.textContent = !remote() ? '' : info.ip ? 'Remoto · ' + info.ip + ':' + info.port : 'Remoto · Da configurare';
    get('project-name').textContent = remote() ? 'Simulazione remota' : 'Simulazione locale';
    get('runtime').hidden = get('key-list').hidden = !local();
    get('key-scope').textContent = local() ? localKeyNote :
      'Per importare il simulatore o gestire le chiavi, apri la GUI sul PC dell’Helper e scegli Locale. Nella scheda Chiavi Siemens trovi Importa simulatore.';
    access.open = false;
    accessInfo = accessDraft = null;
    ++accessRead;
    clearManualCode();
    accessResult();
    resetHelperForm();
    if (!changed) return;

    // Anche un'altra scheda della GUI può aver cambiato Helper.
    clearTimeout(bacnetExpiry);
    bacnetExpired = true;
    lastCheck = '';
    selected = rememberChoice = null;
    projectSignature = stationSignature = tapSignature = networkSignature = networkRevision = null;
    folderError = folderPath.value = stationFilter.value = '';
    editingPath = false;
    viewPositions.clear();
    scrollArea().scrollTop = 0;
    data = emptyInventory();
    if (dialog.open) dialog.close('cancel');
    clearKeys();
    connection('checking', 'Cambio di Helper in corso.');
    renderData();
    hint();
  }

  for (const field of [helperMode, helperIp, helperPort]) {
    field.addEventListener(field === helperMode ? 'change' : 'input', () => {
      helperIp.setCustomValidity('');
      helperCode.value = '';
      newPairing = false;
      connectionResult();
      helperControls();
    });
  }
  get('pair-again').addEventListener('click', () => {
    newPairing = true;
    helperControls();
    helperCode.focus();
  });
  function validIPv4(ip) {
    const octets = ip.split('.');
    return octets.length === 4 && octets.every(n => /^(?:0|[1-9]\d{0,2})$/.test(n) && Number(n) <= 255);
  }

  function showAddresses(field, info) {
    const options = info.addresses.map(ip => new Option(ip, ip));
    const selectedIp = info.ip || (options.length === 1 ? info.addresses[0] : '');
    if (!info.addresses.includes(selectedIp)) {
      const label = selectedIp ? selectedIp + ' · Assente' : options.length ? 'Seleziona IPv4' : 'Nessun IPv4';
      options.unshift(new Option(label, ''));
    }
    field.replaceChildren(...options);
    field.value = info.addresses.includes(selectedIp) ? selectedIp : '';
  }

  // La GUI può mettere in ascolto il proprio server anche se l’Helper è remoto o assente.
  const lan = get('lan');
  const lanEnabled = get('lan-enabled');
  const lanIp = get('lan-ip');
  const lanPort = get('lan-port');
  const lanUser = get('lan-user');
  const lanPassword = get('lan-password');
  const lanResult = get('lan-result');
  let lanInfo = null;
  let lanRead = 0;

  function lanControls() {
    const locked = !authorized || !lanInfo || busy || !lan.open;
    lanEnabled.disabled = locked;
    lanIp.disabled = lanPort.disabled = lanUser.disabled = lanPassword.disabled = locked || !lanEnabled.checked;
    get('lan-apply').disabled = locked || (lanEnabled.checked === lanInfo.enabled &&
      (!lanEnabled.checked || (!lanInfo.issue && lanInfo.ip === lanIp.value &&
        lanInfo.port === lanPort.valueAsNumber && lanInfo.user === lanUser.value.trim() && !lanPassword.value)));
    if (!authorized || !lanEnabled.checked) lanPassword.value = '';
  }

  function showLan(info) {
    if (!info?.revision || !Array.isArray(info.addresses))
      throw new RequestError(500, 'Impostazioni LAN non disponibili.');
    lanInfo = info;
    lanEnabled.checked = info.enabled;
    showAddresses(lanIp, info);
    lanPort.value = info.port || 47891;
    lanUser.value = info.user || '';
    lanUser.setCustomValidity('');
    lanPassword.value = '';
    lanPassword.required = !info.configured;
    lanPassword.placeholder = info.configured ? 'Invariata' : 'Almeno 8 caratteri';
    get('lan-password-note').textContent = info.configured ? 'Lascia vuota la password per conservare quella attuale.' : '';
    const status = get('lan-status');
    status.classList.toggle('warn', Boolean(info.issue));
    status.textContent = info.issue || (info.active ? 'Indirizzo da aprire nel browser' :
      info.enabled ? 'Accesso configurato ma non attivo.' : 'Accesso LAN disabilitato.');
    get('lan-url').textContent = info.active ? info.url : '';
    get('lan-url').hidden = !info.active;
    get('lan-fingerprint').textContent = info.fingerprint || '';
    get('lan-cert').hidden = !info.fingerprint;
    lanControls();
  }

  async function readLan() {
    if (!lan.open || !authorized) return;
    const read = ++lanRead;
    lanInfo = null;
    lanControls();
    get('lan-status').textContent = 'Lettura delle impostazioni…';
    get('lan-cert').hidden = get('lan-url').hidden = true;
    try {
      const info = await send({ op: 'lanInfo' });
      if (read === lanRead) showLan(info);
    } catch (error) {
      if (read !== lanRead) return;
      get('lan-status').textContent = '';
      lanResult.dataset.level = 'error';
      lanResult.textContent = error.message;
    }
  }

  lan.addEventListener('toggle', () => {
    lanPassword.value = '';
    lanResult.textContent = '';
    ++lanRead;
    if (lan.open) readLan();
  });
  get('lan-settings').addEventListener('input', () => {
    lanUser.setCustomValidity('');
    lanResult.textContent = '';
    lanControls();
  });
  get('lan-settings').addEventListener('submit', async event => {
    event.preventDefault();
    if (get('lan-apply').disabled || !lanInfo || busy) return;
    const user = lanUser.value.trim();
    if (lanEnabled.checked && (!user || user.includes(':'))) {
      lanUser.setCustomValidity('Inserisci un nome utente senza il carattere «:».');
      lanUser.reportValidity();
      return;
    }
    const changedLogin = user !== lanInfo.user || Boolean(lanPassword.value);
    const command = { op: 'lanSet', revision: lanInfo.revision, user, value: lanPassword.value,
      mode: lanEnabled.checked ? 'enabled' : 'disabled', deviceId: lanIp.value, number: lanPort.valueAsNumber || 47891 };
    lanPassword.value = '';
    const current = ++revision;
    clearTimeout(timer);
    ++lanRead;
    busy = true;
    synchronizeControls();
    lanResult.dataset.level = '';
    lanResult.textContent = 'Salvataggio in corso…';
    try {
      const info = await send(command);
      if (current !== revision) return;
      showLan(info);
      if (lanPage && (!info.active || changedLogin || new URL(info.url).origin !== location.origin)) {
        const message = info.active ? 'Per accedere di nuovo apri ' + info.url :
          'Accesso LAN disabilitato. Puoi riattivarlo sul PC della GUI.';
        authorized = false;
        connection('checking', message);
        lanResult.textContent = message;
      } else {
        lanResult.dataset.level = 'ok';
        lanResult.textContent = info.issue ? '' : 'Impostazioni salvate.';
      }
    } catch (error) {
      if (current !== revision) return;
      lanResult.dataset.level = 'error';
      lanResult.textContent = error.message;
      if (error.status === 409) await readLan();
    } finally {
      command.value = '';
      busy = false;
      if (current === revision) {
        synchronizeControls();
        if (authorized) await refresh();
      }
    }
  });

  // Sezione locale. Il polling legge solo impostazioni e stato, mai il codice.
  const accessVisible = () => local() && connected() && !helperForm.hidden && !access.hidden && access.open;

  function accessResult(text = '', level = '') {
    const result = get('access-result');
    result.dataset.level = level;
    result.textContent = text;
  }

  function clearManualCode() {
    clearTimeout(manualExpiry);
    manualCode.value = '';
    get('access-manual').hidden = true;
  }

  function accessControls() {
    access.hidden = !local() || !connected() || helperMode.value !== 'local';
    const dirty = accessDraft !== null;
    const conflict = dirty && accessDraft !== accessInfo?.revision;
    const locked = !accessVisible() || busy || !accessInfo;
    accessEnabled.disabled = locked;
    accessIp.disabled = accessPort.disabled = accessClient.disabled = locked || !accessEnabled.checked;
    get('access-apply').disabled = locked || conflict || (!dirty && !accessInfo?.issue);
    get('access-cancel').hidden = !dirty;
    get('access-cancel').disabled = locked;
    get('access-copy').disabled = locked || dirty || !accessInfo?.active;
    get('access-rotate').disabled = locked || dirty || !accessInfo?.enabled;
    if (!accessVisible()) clearManualCode();
    const status = get('access-status');
    const text = conflict ? 'Impostazioni cambiate in un’altra finestra. Annulla le modifiche per rileggerle.' :
      !accessInfo ? 'Lettura delle impostazioni…' : accessInfo.issue ||
      (accessInfo.active ? 'In ascolto su ' + accessInfo.ip + ':' + accessInfo.port + ' · GUI autorizzata ' + accessInfo.client :
        accessInfo.enabled ? 'Accesso configurato ma non attivo.' : 'Accesso remoto disabilitato.');
    status.classList.toggle('warn', Boolean(conflict || accessInfo?.issue));
    if (status.textContent !== text) status.textContent = text;
  }

  function showAccess(info, reset = false) {
    if (!info?.revision || !Array.isArray(info.addresses))
      throw new RequestError(500, 'Impostazioni di accesso non disponibili.');
    const changed = info.revision !== accessInfo?.revision;
    const addressesChanged = JSON.stringify(info.addresses) !== JSON.stringify(accessInfo?.addresses);
    accessInfo = info;
    if (changed || !info.active) clearManualCode();
    if (reset || (accessDraft === null && (changed || addressesChanged))) {
      accessDraft = null;
      accessEnabled.checked = info.enabled;
      showAddresses(accessIp, info);
      accessPort.value = info.port || defaultPort;
      accessClient.value = info.client || '';
      accessClient.setCustomValidity('');
    }
    accessControls();
  }

  async function readAccess() {
    if (!accessVisible() || busy) return;
    const read = ++accessRead;
    try {
      const info = await send({ op: 'accessInfo' });
      if (read === accessRead && accessVisible()) showAccess(info);
    } catch (error) {
      if (read === accessRead && accessVisible()) accessResult(error.message, 'error');
    }
  }

  async function runAccess(op, force = false) {
    if (!accessVisible() || busy || !accessInfo) return;
    const copy = op === 'accessCode';
    if (get(copy ? 'access-copy' : force ? 'access-rotate' : 'access-apply').disabled) return;
    if (accessEnabled.checked && !validIPv4(accessClient.value.trim())) {
      accessClient.setCustomValidity('Inserisci l’indirizzo IPv4 del PC della GUI.');
      accessClient.reportValidity();
      return;
    }
    if (force && !window.confirm('Sostituire il codice di abbinamento? Il precedente verrà revocato. Dovrai abbinare di nuovo la GUI remota.')) return;
    const command = { op, revision: accessInfo.revision };
    if (!copy) Object.assign(command, {
      mode: accessEnabled.checked ? 'enabled' : 'disabled', force,
      deviceId: accessIp.value, number: accessPort.valueAsNumber || defaultPort, value: accessClient.value.trim()
    });
    ++accessRead;
    const current = ++revision;
    clearTimeout(timer);
    clearManualCode();
    busy = true;
    synchronizeControls();
    accessResult(copy ? 'Copia in corso…' : 'Salvataggio in corso…');
    try {
      const result = await send(command);
      if (current !== revision) return;
      if (!copy) {
        showAccess(result, true);
        if (result.issue) accessResult();
        else accessResult(force ? 'Codice sostituito. Copia il nuovo codice per la GUI remota.' :
          result.enabled ? 'Configurazione salvata.' : 'Accesso remoto disabilitato.', 'ok');
      } else {
        if (!accessVisible()) return;
        if (typeof result?.code !== 'string' || !result.code) throw new RequestError(500, 'Codice non disponibile.');
        try {
          await navigator.clipboard.writeText(result.code);
          accessResult('Codice copiato negli appunti.', 'ok');
        } catch {
          if (current !== revision || !accessVisible()) return;
          accessResult('Copia automatica non disponibile.', 'error');
          get('access-manual').hidden = false;
          manualCode.value = result.code;
          manualCode.focus();
          manualCode.select();
          manualExpiry = setTimeout(clearManualCode, 30000);
        }
      }
    } catch (error) {
      if (current === revision) accessResult(error.message, 'error');
    } finally {
      busy = false;
      if (current === revision) {
        synchronizeControls();
        await refresh();
      }
    }
  }

  access.addEventListener('toggle', () => {
    accessControls();
    if (access.open) readAccess();
    else {
      ++accessRead;
      clearManualCode();
      accessResult();
    }
  });
  get('access-settings').addEventListener('input', () => {
    if (!accessInfo) return;
    accessDraft ??= accessInfo.revision;
    accessClient.setCustomValidity('');
    clearManualCode();
    accessResult();
    accessControls();
  });
  get('access-settings').addEventListener('submit', event => {
    event.preventDefault();
    runAccess('accessSet');
  });
  get('access-cancel').addEventListener('click', () => {
    showAccess(accessInfo, true);
    accessResult();
  });
  get('access-copy').addEventListener('click', () => runAccess('accessCode'));
  get('access-rotate').addEventListener('click', () => runAccess('accessSet', true));
  get('access-hide').addEventListener('click', clearManualCode);

  get('connection-settings').addEventListener('submit', async event => {
    event.preventDefault();
    // Il server GUI è locale anche quando l'Helper scelto non risponde.
    if (!authorized || !endpoint || busy || jobs.active() || keyState === 'saving') return;
    const mode = helperMode.value;
    const ip = helperIp.value.trim();
    const port = helperPort.valueAsNumber;
    if (mode === 'remote' && !validIPv4(ip)) {
      helperIp.setCustomValidity('Inserisci un indirizzo IPv4 valido.');
      helperIp.reportValidity();
      return;
    }
    if (keyState !== 'clean' && !window.confirm('Scartare la modifica alla chiave e cambiare Helper?')) return;
    const requestId = ++revision;
    clearTimeout(timer);
    const command = { op: 'setConnection', mode,
      deviceId: mode === 'remote' ? ip : endpoint.ip, number: mode === 'remote' ? port : endpoint.port,
      value: helperCode.disabled ? '' : helperCode.value.trim() };
    helperCode.value = '';
    busy = true;
    clearKeys();
    synchronizeControls();
    connectionResult('Verifica del collegamento in corso…');
    try {
      const info = await send(command);
      if (requestId !== revision) return;
      useEndpoint(info);
      connectionResult('Connessione verificata.', 'ok');
    } catch (error) {
      if (requestId !== revision) return;
      connectionResult(error.message, 'error');
    } finally {
      command.value = '';
      busy = false;
      if (requestId === revision) {
        synchronizeControls();
        await refresh();
      }
    }
  });

  async function readInventory(remember) {
    if (busy || !authorized) return;
    clearTimeout(timer);
    const mark = jobs.version;
    const current = ++revision;
    const command = { op: 'status' };
    try {
      const info = await send({ op: 'connectionInfo' });
      if (current !== revision) return;
      useEndpoint(info);
      if (selected) command.projectId = selected;
      if (selected && remember === true) rememberChoice = selected;
      if (selected && rememberChoice === selected) command.remember = true;
      const updated = await send(command);
      if (current !== revision) return;
      if (inventoryBusy(updated)) return waitForInventory();
      if (!updated || !['projects', 'stations', 'taps', 'models'].every(k => Array.isArray(updated[k]))) {
        throw new RequestError(500, 'Inventario non disponibile.');
      }
      unofficialPack.filter(updated);
      if (command.remember) rememberChoice = null;
      if (data.projectId !== updated.projectId) {
        jobs.cancelQueued();
        stationFilter.value = '';
        viewPositions.delete('stations');
        if (view === 'stations') scrollArea().scrollTop = 0;
      }
      const helperError = updated.helperError?.trim() || '';
      data = { ...updated, helperError, storage: helperError ? null : updated.storage ?? null };
      clearTimeout(bacnetExpiry);
      bacnetExpired = Boolean(helperError);
      if (!helperError) bacnetExpiry = setTimeout(() => {
        bacnetExpired = true;
        updateBacnet();
      }, 12000);
      selected = data.projectId || null;
      lastCheck = helperError ? '' : new Date().toLocaleTimeString('it-IT');
      connection(helperError ? 'down' : 'up', helperError, true);
      if (!helperError) jobs.accept(mark);
      renderData();
      if (accessVisible()) readAccess();
      if (view === 'keys') await displayKeys();
    } catch (error) {
      if (current !== revision) return;
      if (command.projectId && (error.status === 400 || error.status === 404)) selected = null;
      failed(error, true);
    } finally {
      if (current === revision) schedule();
    }
  }

  // Una richiesta di modifica ha un solo invio. Anche dopo un timeout si rilegge l'inventario.
  async function perform(command, progress, completed, directory = null) {
    if (!canRun(command.op)) return false;
    busy = true;
    const requestId = ++revision;
    clearTimeout(timer);
    if (folderOps.has(command.op)) folderError = '';
    synchronizeControls();
    announce(progress);
    let ok = false;
    try {
      if (directory) {
        const drop = await window.readAbtDrop(directory);
        if (revision !== requestId) return false;
        if (drop?.op !== 'dropFolder' || typeof drop.value !== 'string') throw new Error('Cartella non leggibile.');
        command = { op: drop.op, value: drop.value, projectId: command.projectId };
        announce('Ricerca dei progetti ABT Site…');
      }
      const runtime = runtimeOps.has(command.op);
      const transfer = runtime || command.op === 'helperFolder';
      const result = await send(command, transfer ? 900000 : 220000);
      if (transfer && result?.cancelled) {
        announce('Operazione annullata.');
        return false;
      }
      if (command.op === 'browse' || folderOps.has(command.op)) {
        if (result === null) completed = 'Apertura annullata.';
        else {
          rememberChoice = null;
          selected = result.projectId;
          if (folderOps.has(command.op)) editingPath = false;
        }
      }
      if (command.op === 'keySet' && result?.revision) data.image.revision = result.revision;
      if (runtime) {
        if (typeof result?.message !== 'string' || !result.message.trim())
          throw new RequestError(500, 'Il servizio non ha confermato il trasferimento del simulatore.');
        completed = result.message;
        if (command.op === 'deployRuntime') clearKeys();
      }
      if (command.op === 'network' && command.mode === 'addressAdd') bridgeIp.value = '';
      announce(completed, 'ok');
      ok = true;
    } catch (error) {
      if (folderOps.has(command.op)) {
        folderError = error?.message || 'Impossibile leggere la cartella.';
        if (error instanceof RequestError) failed(error);
        else announce(folderError, 'error');
        folderControls();
      } else failed(error);
    } finally {
      busy = false;
      await refresh();
    }
    return ok;
  }

  function projectHeader() {
    const projects = data.projects.filter(project => project.kind !== 'remote');
    const shared = local() && data.projects.find(project => project.kind === 'remote' && project.available);
    const expired = selected === 'remote:unavailable';
    const hasProjects = projects.length > 0 || Boolean(shared);
    const signature = JSON.stringify([data.projects, selected, data.catalog?.path]);
    if (projectSignature !== signature) {
      const options = [];
      if (selected == null) {
        const placeholder = new Option(hasProjects ? 'Seleziona un progetto' : 'Nessun progetto', '');
        placeholder.disabled = true;
        placeholder.hidden = true;
        options.push(placeholder);
      }
      if (local()) {
          // Non trasferire i comandi al nuovo progetto senza una scelta esplicita.
        if (!shared || expired) {
          const unavailable = new Option('Progetto della GUI remota · Non disponibile', 'remote:unavailable');
          unavailable.disabled = true;
          unavailable.hidden = Boolean(shared);
          options.push(unavailable);
        }
        if (shared) {
            const option = new Option((shared.cached ? 'Ultimo progetto remoto · ' : 'Progetto della GUI remota · ') + shared.name, shared.id);
            option.title = [option.textContent, shared.version, shared.cached ?
              'Copia salvata sull’Helper. Stato delle VM aggiornato in tempo reale.' : ''].filter(Boolean).join(' · ');
          options.push(option);
        }
      }
      const counts = new Map();
      for (const { name } of projects) counts.set(name, (counts.get(name) || 0) + 1);
      const base = (data.catalog?.path || '').replace(/[\\/]+$/, '') + '\\';
      for (const project of projects) {
        let folder = counts.get(project.name) > 1 ? project.folder : '';
        if (base.length > 1 && folder?.toLowerCase().startsWith(base.toLowerCase())) folder = folder.slice(base.length);
        const label = [project.name, folder, project.kind === 'archive' ? 'Archivio' : ''].filter(Boolean).join(' · ');
        const option = new Option(label, project.id);
        option.title = [project.name, project.folder, project.version].filter(Boolean).join(' · ');
        options.push(option);
      }
      selector.replaceChildren(...options);
      selector.value = selected || '';
      projectSignature = signature;
    }
    const label = selected ? projectLabel() : remote() ? 'Simulazione remota' : 'Simulazione locale';
    get('project-name').textContent = label;
    selector.title = selector.selectedOptions[0]?.title || label;
    const catalog = data.catalog;
    if (!editingPath && folderPath.value !== catalog?.path) folderPath.value = catalog?.path || '';
    const count = catalog?.count ?? 0;
    get('project-count').textContent = count === 1 ? '1 progetto' : count + ' progetti';
    const empty = get('no-project');
    empty.querySelector('h2').textContent = expired ? 'Progetto remoto non più disponibile' :
      hasProjects ? 'Seleziona un progetto' : 'Nessun progetto trovato';
    empty.querySelector('p').textContent = expired ?
        'Il progetto remoto è cambiato o è stato rimosso. Seleziona di nuovo il progetto dal menu in alto.' : hasProjects ?
      'Scegli un progetto dal menu in alto per visualizzare le stazioni.' :
      'Scegli la cartella dei progetti ABT Site. La ricerca include le sottocartelle. Puoi anche aprire un file .ABTArchive.';
    folderControls();
  }

  // Le due scelte si salvano insieme. Il polling preserva il modulo in modifica
  // e invalida una scelta basata su impostazioni cambiate in un'altra finestra.
  const selectedDevice = () => data.network?.devices.find(d => d.id === data.network.deviceId);
  const deviceName = () => selectedDevice()?.name || data.network?.deviceName;

  const bridgeDevice = get('bridge-device');
  const bridgeIp = get('bridge-cidr');
  const bridgeAddresses = get('bridge-addresses');
  const bridgeName = () => deviceName() || 'br-abt';
  const bridgeConfig = () => linux() && data.network?.bridgeConfig === true;
  let bridgeTarget = null;
  let bridgeOptions = null;
  let bridgeList = null;

  function bridgeText(id, value) {
    const field = get(id);
    if (field.textContent !== value) field.textContent = value;
  }

  function bridgePorts(item) {
    if (item.id === 'br-abt') return 'Bridge interno';
    return item.ports?.length ? 'Porte ' + item.ports.join(', ') : 'Bridge dedicato';
  }

  // Il campo IPv4 si riferisce sempre al bridge attivo, anche durante una
  // scelta non ancora applicata. Il polling mantiene la bozza e il focus.
  function bridgeControls() {
    const net = data.network;
    const available = bridgeConfig();
    get('linux-network').hidden = !linux();
    get('bridge-settings').hidden = get('bridge-open').hidden = !available;
    const target = available ? JSON.stringify([endpoint.connectionId, net.deviceId]) : null;
    if (bridgeTarget !== target) {
      bridgeTarget = target;
      bridgeIp.value = '';
      bridgeIp.setCustomValidity('');
      bridgeOptions = bridgeList = null;
    }
    if (!linux()) return;
    const current = selectedDevice();
    const addresses = current?.addresses || [];
    bridgeText('bridge-current', bridgeName());
    bridgeText('bridge-summary', net.issue || current?.issue || (!available ?
      'Bridge interno. Aggiorna l’Helper Linux per configurare la rete.' :
      [current && bridgePorts(current), ...addresses.map(a => a.cidr)].filter(Boolean).join(' · ') || 'Bridge non disponibile'));
    get('bridge-summary').classList.toggle('warn', Boolean(net.issue || current?.issue));
    if (!available) return;

    const options = JSON.stringify(net.devices.map(d => [d.id, d.name, d.issue]));
    if (options !== bridgeOptions) {
      const selection = bridgeOptions && net.devices.some(d => d.id === bridgeDevice.value && !d.issue)
        ? bridgeDevice.value : net.deviceId;
      const items = net.devices.map(item => {
        const suffix = item.issue ? ' · ' + item.issue : item.id === 'br-abt' ? ' · Interno' : '';
        const option = new Option(item.name + suffix, item.id);
        option.disabled = Boolean(item.issue);
        option.title = item.issue || bridgePorts(item);
        return option;
      });
      if (!current) items.unshift(new Option(bridgeName() + ' · Non disponibile', net.deviceId));
      bridgeDevice.replaceChildren(...items);
      bridgeDevice.value = selection;
      bridgeOptions = options;
    }
    const choice = net.devices.find(d => d.id === bridgeDevice.value);
    const dirty = Boolean(choice && choice.id !== net.deviceId);
    const locked = !canAct() || !net.revision;
    bridgeDevice.disabled = locked || net.busy;
    get('bridge-apply').disabled = bridgeDevice.disabled || !dirty || Boolean(choice?.issue);
    const info = [];
    if (net.issue || current?.issue) info.push(net.issue || current.issue);
    if (choice) info.push(bridgePorts(choice) + '.');
    if (net.busy) info.push('Ferma tutte le VM per cambiare bridge.');
    else if (dirty && choice.id !== 'br-abt') info.push('Usa solo una rete di prova isolata.');
    else info.push('Il bridge è comune alle TAP di tutti i progetti.');
    bridgeText('bridge-info', info.join(' '));
    get('bridge-info').classList.toggle('warn', Boolean(net.issue || current?.issue || (dirty && choice.id !== 'br-abt')));

    bridgeText('bridge-target', bridgeName());
    const addressLocked = locked || !current || Boolean(current.issue);
    bridgeIp.disabled = get('bridge-add-button').disabled = addressLocked;
    const signature = JSON.stringify(addresses);
    if (bridgeList !== signature) {
      const focused = bridgeAddresses.contains(document.activeElement) && document.activeElement.dataset.cidr;
      const rows = addresses.map(address => {
        const row = el('li');
        row.append(el('span', '', address.cidr));
        if (address.managed) {
          const remove = el('button', '', 'Rimuovi');
          remove.type = 'button';
          remove.dataset.cidr = address.cidr;
          remove.setAttribute('aria-label', 'Rimuovi ' + address.cidr + ' da ' + bridgeName());
          row.append(remove);
        } else row.append(el('span', 'sub', 'Di sistema'));
        return row;
      });
      if (!rows.length) rows.push(el('li', 'sub', 'Nessun IPv4 sul bridge'));
      bridgeAddresses.replaceChildren(...rows);
      bridgeList = signature;
      if (focused && !addressLocked)
        Array.from(bridgeAddresses.querySelectorAll('button')).find(b => b.dataset.cidr === focused)?.focus({ preventScroll: true });
    }
    for (const button of bridgeAddresses.querySelectorAll('button')) button.disabled = addressLocked;
  }

  get('bridge-open').addEventListener('click', () => {
    if (!bridgeConfig() || !selectView('interfaces')) return;
    scrollArea().scrollTop = 0;
    (bridgeDevice.disabled ? bridgeIp : bridgeDevice).focus({ preventScroll: true });
  });
  bridgeDevice.addEventListener('change', bridgeControls);
  get('bridge-apply').addEventListener('click', () => {
    if (!bridgeConfig() || !canAct() || get('bridge-apply').disabled) return;
    const net = data.network;
    const next = net.devices.find(d => d.id === bridgeDevice.value);
    if (net.busy || !next || next.issue || next.id === net.deviceId) return;
    const impact = next.id === 'br-abt' ? 'Le AS simulate torneranno sulla rete interna, separata dalla rete fisica.' :
      'Le AS simulate potranno comunicare con i dispositivi della rete collegata. Verifica che la rete sia isolata e che IP, MAC e Device Instance siano univoci.';
    ask({ op: 'network', mode: 'bridge', deviceId: next.id, revision: net.revision },
      bridgeName() + ' → ' + next.name, 'Cambiare bridge per tutte le TAP?',
      bridgePorts(next) + '. ' + impact, 'Cambia bridge', endpoint.connectionId);
  });

  bridgeIp.addEventListener('input', () => bridgeIp.setCustomValidity(''));
  get('bridge-add').addEventListener('submit', event => {
    event.preventDefault();
    if (!bridgeConfig() || !canAct() || bridgeIp.disabled) return;
    const value = bridgeIp.value.trim();
    const match = /^((?:\d{1,3}\.){3}\d{1,3})\/([1-9]|[12]\d|3[0-2])$/.exec(value);
    if (!match || match[1].split('.').some(o => Number(o) > 255 || String(Number(o)) !== o)) {
      bridgeIp.setCustomValidity('Inserisci un IPv4 con prefisso, ad esempio 192.0.2.2/24.');
      bridgeIp.reportValidity();
      return;
    }
    perform({ op: 'network', mode: 'addressAdd', deviceId: data.network.deviceId, value, revision: data.network.revision },
      'Aggiunta dell’indirizzo al bridge…', value + ' aggiunto a ' + bridgeName() + '.');
  });
  bridgeAddresses.addEventListener('click', event => {
    const button = event.target.closest('button[data-cidr]');
    if (!button || button.disabled || !canAct() || !bridgeConfig()) return;
    const value = button.dataset.cidr;
    if (!selectedDevice()?.addresses.some(a => a.managed && a.cidr === value)) return;
    ask({ op: 'network', mode: 'addressRemove', deviceId: data.network.deviceId, value, revision: data.network.revision },
      value + ' · ' + bridgeName(), 'Rimuovere l’indirizzo dal bridge?',
      'L’Helper potrebbe non raggiungere più le AS di questa sottorete. Gli indirizzi delle AS restano invariati.',
      'Rimuovi indirizzo', endpoint.connectionId);
  });

  function networkControls() {
    bridgeControls();
    if (linux()) return;
    const net = data.network;
    const locked = !canAct() || !net;
    const inUse = net?.users?.some(user => user.active);
    networkMode.disabled = locked;
    networkDevice.disabled = locked || inUse;
    if (inUse) networkDevice.value = net.deviceId || '';
    const useNpcap = networkMode.value === 'npcap';
    const dirty = Boolean(net && (networkMode.value !== net.mode || networkDevice.value !== (net.deviceId || '')));
    const device = net?.devices.find(d => d.id === networkDevice.value);
    const needsDevice = useNpcap && !device;
    networkDevice.required = useNpcap;
    networkDevice.setAttribute('aria-invalid', String(needsDevice));
    networkDevice.title = networkDevice.selectedOptions[0]?.title || '';
    get('network-apply').disabled = locked || !dirty || needsDevice;
    get('network-cancel').hidden = !dirty;
    get('network-cancel').disabled = locked;
    const info = get('network-info');
    let message = net?.issue || 'Automatica usa il collegamento predefinito. Vale per tutti i progetti.';
    let warning = Boolean(net?.issue && (net.deviceId || useNpcap || net.users?.length));
    if (inUse && !warning) message = 'Ferma tutte le AS collegate a Npcap per cambiare interfaccia.';
    if (needsDevice && dirty) {
      message = 'Scegli un’interfaccia per usare Npcap.';
      warning = true;
    } else if (dirty) {
      message = 'Applica le scelte a tutti i progetti. Le VM già avviate mantengono il proprio collegamento.';
      warning = false;
    }
    info.classList.toggle('warn', warning);
    if (info.textContent !== message) info.textContent = message;
  }

  function renderNetwork(reset = false) {
    const net = data.network;
    get('network-settings').hidden = !windows();
    if (!windows()) return;
    const signature = JSON.stringify([net.revision, net.deviceId, net.deviceName, net.devices]);
    if (reset || signature !== networkSignature) {
      const keep = !reset && networkRevision === net.revision;
      const chosen = keep ? networkDevice.value : net.deviceId || '';
      if (!keep) networkMode.value = net.mode;
      const options = [new Option('Seleziona interfaccia…', '')];
      for (const device of net.devices) {
        const name = device.name + (device.up ? '' : ' · Scollegata');
        const option = new Option(name, device.id);
        option.title = [name, device.detail].filter(Boolean).join(' · ');
        options.push(option);
      }
      if (chosen && !options.some(o => o.value === chosen)) {
        const missing = new Option((chosen === net.deviceId ? net.deviceName : '') || 'Interfaccia', chosen);
        missing.textContent += ' · Mancante';
        missing.disabled = true;
        options.push(missing);
      }
      networkDevice.replaceChildren(...options);
      networkDevice.value = chosen;
      networkRevision = net.revision;
      networkSignature = signature;
    }
    networkControls();
  }

  networkMode.addEventListener('change', networkControls);
  networkDevice.addEventListener('change', networkControls);
  get('network-cancel').addEventListener('click', () => renderNetwork(true));
  get('network-apply').addEventListener('click', () => {
    if (!windows() || !canAct() || get('network-apply').disabled) return;
    perform({ op: 'network', mode: networkMode.value, deviceId: networkDevice.value || null, revision: networkRevision },
      'Salvataggio delle impostazioni di rete…', 'Impostazioni salvate per i prossimi avvii di tutti i progetti.');
  });

  function folderControls() {
    const catalog = data.catalog;
    const path = folderPath.value.trim();
    const same = path === (catalog?.path || '');
    const scan = get('catalog').querySelector('[data-op=folder]');
    scan.disabled = !canBrowse() || (catalog?.temporary && same) || (!path && !(same && catalog?.automatic));
    folderPath.title = folderPath.value;
    const info = get('catalog-info');
    if (catalog?.temporary) {
      info.textContent = 'Cartella trascinata · Metadati salvati sul PC della GUI e simulazioni separate. Trascina di nuovo per aggiornare o indica il percorso per la lettura diretta.';
    } else if (editingPath && !same) {
      info.textContent = 'Premi Invio per cercare i progetti o Esc per annullare la modifica.';
    } else {
      info.textContent = (catalog?.automatic ? 'Percorso ABT Site · ' : '') +
        'Cartelle e archivi ABT sul PC della GUI. Trascina qui una cartella per cercare anche nelle sottocartelle.';
    }
    const notice = get('catalog-notice');
    const message = folderError || catalog?.notice || '';
    if (notice.textContent !== message) notice.textContent = message;
    notice.hidden = !message;
    notice.classList.toggle('bad', Boolean(folderError));
  }

  // Accetta anche "Copia come percorso" di Windows e i collegamenti file:.
  function windowsPath(text) {
    let path = text.trim().replace(/^"([^"]+)"$/, '$1');
    if (/^file:/i.test(path)) {
      try {
        const url = new URL(path);
        path = (url.hostname ? '//' + url.hostname : '') + decodeURIComponent(url.pathname);
        path = path.replace(/^\/([A-Za-z]:\/)/, '$1');
      } catch {
        return '';
      }
    }
    path = path.replaceAll('/', '\\');
    if (/[\x00-\x1f"]/.test(path) || !/^(?:[A-Za-z]:\\|\\\\[^\\]+\\[^\\]+)/.test(path)) return '';
    return path;
  }

  function folderWarning(message) {
    folderError = message;
    folderControls();
    announce(message, 'error');
  }

  function scanFolder(reset) {
    if (!canBrowse() || folderPath.readOnly) return;
    const same = folderPath.value.trim() === (data.catalog?.path || '');
    if (!reset && same && data.catalog?.temporary) {
      folderWarning('Trascina di nuovo la cartella o inserisci il percorso completo.');
      return;
    }
    const automatic = reset || (same && data.catalog?.automatic);
    const value = automatic ? '' : windowsPath(folderPath.value);
    if (!automatic && !value) {
      folderWarning('Inserisci il percorso completo di una cartella Windows.');
      return;
    }
    perform({ op: 'folder', value, projectId: selected }, 'Ricerca dei progetti ABT Site…', 'Elenco dei progetti aggiornato.');
  }

  folderPath.addEventListener('input', () => {
    editingPath = true;
    folderError = '';
    folderControls();
  });
  folderPath.addEventListener('keydown', event => {
    if (event.isComposing || folderPath.readOnly) return;
    if (event.key === 'Enter') {
      event.preventDefault();
      scanFolder(false);
    } else if (event.key === 'Escape') {
      editingPath = false;
      folderError = '';
      folderPath.value = data.catalog?.path || '';
      folderControls();
    }
  });

  stationsView.addEventListener('dragover', event => {
    event.preventDefault();
    const ready = canBrowse() && !folderPath.readOnly;
    event.dataTransfer.dropEffect = ready ? 'copy' : 'none';
    stationsView.classList.toggle('dragging', ready);
  });
  stationsView.addEventListener('dragleave', event => {
    if (!stationsView.contains(event.relatedTarget)) stationsView.classList.remove('dragging');
  });
  stationsView.addEventListener('drop', event => {
    event.preventDefault();
    stationsView.classList.remove('dragging');
    if (!canBrowse() || folderPath.readOnly) return;
    const transfer = event.dataTransfer;
    const files = Array.from(transfer.items).filter(item => item.kind === 'file');
    if (files.length || transfer.files.length) {
      // L'accesso a webkitGetAsEntry è consentito solo dentro l'evento drop.
      let directory;
      try {
        if (files.length === 1) directory = files[0].webkitGetAsEntry?.();
      } catch {
        folderWarning('Il browser non può leggere la cartella. Usa Sfoglia per selezionarla.');
        return;
      }
      if (!directory?.isDirectory || typeof window.readAbtDrop !== 'function') {
        folderWarning('Trascina una sola cartella oppure usa Sfoglia. Per un archivio usa Apri archivio.');
        return;
      }
      perform({ op: 'dropFolder', projectId: selected }, 'Lettura della cartella trascinata…', 'Elenco dei progetti aggiornato.', directory);
      return;
    }
    const uri = transfer.getData('text/uri-list').split(/\r?\n/).filter(line => line && !line.startsWith('#'));
    const path = windowsPath(uri.length === 1 ? uri[0] : transfer.getData('text/plain'));
    if (!path) {
      folderWarning('Trascina una cartella o il suo percorso Windows completo.');
      return;
    }
    editingPath = true;
    folderPath.value = path;
    scanFolder(false);
  });
  // Evita che un file rilasciato fuori dalla barra apra un'altra pagina.
  for (const type of ['dragover', 'drop']) document.addEventListener(type, event => {
    if (event.dataTransfer.types.includes('Files')) event.preventDefault();
  });

  const stationPopover = createStationPopover({
    el, list: get('station-list'), hideTips,
    context: () => JSON.stringify([endpoint?.connectionId, data.projectId])
  });

  function hideTips() {
    get('station-list').querySelectorAll('[role=tooltip]:not([hidden])').forEach(tip => {
      tip.previousElementSibling.setAttribute('aria-expanded', 'false');
      tip.hidden = true;
    });
  }

  function positionStationTip(tip) {
    if (tip.hidden) return;
    tip.style.translate = '';
    const area = main.getBoundingClientRect();
    const top = Math.max(0, area.top, stationEdge()) + 3;
    const bottom = Math.min(innerHeight, area.bottom) - 3;
    const rect = tip.getBoundingClientRect();
    const ref = tip.parentElement.getBoundingClientRect();
    // Su schermi stretti il riquadro è sotto il codice. Se manca spazio aprilo sopra.
    const above = ref.top - rect.height - 3;
    const y = rect.top >= ref.bottom - 1 && rect.bottom > bottom && above >= top ? above : rect.top;
    const dy = Math.max(top, Math.min(y, bottom - rect.height)) - rect.top;
    const dx = Math.min(0, area.right - rect.right - 3);
    if (dy || dx) tip.style.translate = `${dx}px ${dy}px`;
  }

  function withTip(ref, trigger, tip, pinnable = false) {
    tip.hidden = true;
    tip.setAttribute('role', 'tooltip');
    trigger.setAttribute('aria-describedby', tip.id);
    trigger.setAttribute('aria-controls', pinnable ? 'station-popover' : tip.id);
    trigger.setAttribute('aria-expanded', 'false');
    const hide = () => {
      if (tip.hidden) return;
      tip.hidden = true;
      trigger.setAttribute('aria-expanded', 'false');
    };
    const show = () => {
      if (stationPopover.open) return;
      hideTips();
      tip.hidden = false;
      if (!pinnable) trigger.setAttribute('aria-expanded', 'true');
      if (tip.classList.contains('bacnet-tip')) {
        tip.classList.remove('above');
        const bottom = Math.min(innerHeight, main.getBoundingClientRect().bottom);
        if (tip.getBoundingClientRect().bottom > bottom) tip.classList.add('above');
      } else if (tip.classList.contains('vm-detail')) positionVmTip(tip);
      else positionStationTip(tip);
    };
    ref.addEventListener('pointerenter', event => { if (event.pointerType === 'mouse') show(); });
    ref.addEventListener('pointerleave', event => { if (event.pointerType === 'mouse') hide(); });
    trigger.addEventListener('focus', show);
    trigger.addEventListener('blur', hide);
    if (pinnable) {
      trigger.setAttribute('aria-haspopup', 'dialog');
      trigger.addEventListener('click', () => stationPopover.toggle(trigger));
    } else {
      let closeOnTap = false;
      trigger.addEventListener('pointerdown', event => {
        closeOnTap = event.pointerType !== 'mouse' && !tip.hidden;
      });
      trigger.addEventListener('click', () => { if (closeOnTap) hide(); else show(); closeOnTap = false; });
    }
    ref.append(trigger, tip);
    return ref;
  }

  function currentIpText(station) {
    if (station.state !== 'running' || !connected()) return '—';
    return station.currentIp || (linux() && !bridgeConfig() ? 'Non verificato' : 'In attesa');
  }

  function serialText(station) {
    if (station.serialNumber) return station.serialNumber;
    // Stima dal MAC iniziale, verificata su PXC7.E400L. Un disco importato può avere un altro seriale.
    const mac = station.mac?.toUpperCase();
    return /^02(:[0-9A-F]{2}){5}$/.test(mac) ? '20' + mac.slice(6).replaceAll(':', '') : 'Non disponibile';
  }

  function stationInfo(station, index) {
    const ref = el('div', 'station-ref');
    const trigger = el('button', 'station-code');
    trigger.type = 'button';
    trigger.dataset.code = station.code;
    const name = el('strong', '', station.code);
    const icon = el('span', 'info', 'i');
    icon.setAttribute('aria-hidden', 'true');
    name.append(icon);
    const model = station.model || 'Modello non indicato';
    trigger.append(name, el('span', 'sub', station.unofficial ? model + ' · Sperimentale' : model));
    const tip = el('div', 'net-tip');
    tip.id = 'network-' + index;
    for (const [label, value, css] of [
      ['IP di progetto', station.ip || 'Non indicato'],
      ['IP attuale', currentIpText(station), 'station-current-ip'],
      ['Device Instance', station.instance ?? 'Non indicata'],
      ['Seriale', serialText(station), 'station-serial'],
      ['MAC della VM', station.mac?.toUpperCase() || 'Non disponibile'],
      ['PID QEMU', station.pid ?? '—']
    ]) {
      const line = el('span', css);
      line.append(el('span', 'sub', label), el('b', '', value));
      tip.append(line);
    }
    return withTip(ref, trigger, tip, true);
  }

  const trackVmTip = event => {
    if (event.target.closest?.('.vm-detail')) return;
    const trigger = get('station-list').querySelector('.vm-ref [aria-expanded=true]');
    if (!trigger) return;
    const rect = trigger.getBoundingClientRect();
    if (trigger.parentElement.matches(':hover,:focus-within') && rect.bottom > Math.max(0, stationEdge()) &&
        rect.top < Math.min(innerHeight, main.getBoundingClientRect().bottom)) {
      positionVmTip(trigger.nextElementSibling);
    } else hideTips();
  };
  window.addEventListener('scroll', trackVmTip, true);
  window.addEventListener('resize', trackVmTip);

  const bacnetStatus = {
    off: ['Controllo inattivo', 'La VM è ferma.'],
    starting: ['In attesa', 'Avvio in corso. In attesa della prima risposta della AS.'],
    busy: ['AS occupata', 'La AS ha risposto Device Busy. Il controllo BACnet verrà ripetuto.'],
    unassigned: ['AS da assegnare', 'AS raggiungibile via BACnet, da assegnare (istanza 4194303).'],
    online: ['Online', 'La AS ha risposto al controllo BACnet.'],
    offline: ['Nessuna risposta', 'La AS non risponde al controllo BACnet dopo l’avvio.'],
    paused: ['Controllo sospeso', 'La VM è in pausa.'],
    unavailable: ['Non verificabile', 'Il controllo BACnet non è disponibile.']
  };

  function bacnetInfo(index) {
    const trigger = el('button', 'bacnet-light');
    trigger.type = 'button';
    const tip = el('div', 'net-tip bacnet-tip');
    tip.id = 'bacnet-' + index;
    tip.append(el('strong'), el('div', 'bacnet-detail'));
    return withTip(el('div', 'bacnet-ref'), trigger, tip);
  }

  // Aggiorna i dati rilevati senza chiudere il tooltip o cambiare il focus.
  function updateStationTip(row, station) {
    const ip = row.querySelector('.station-current-ip').lastElementChild;
    const serial = row.querySelector('.station-serial').lastElementChild;
    const nextIp = currentIpText(station);
    const nextSerial = serialText(station);
    if (ip.textContent === nextIp && serial.textContent === nextSerial) return;
    if (ip.textContent !== nextIp) ip.textContent = nextIp;
    if (serial.textContent !== nextSerial) serial.textContent = nextSerial;
    positionStationTip(serial.closest('.net-tip'));
  }

  // La verifica BACnet cambia indipendentemente dallo stato e dai comandi QEMU.
  function updateBacnet() {
    const byId = new Map(data.stations.map(item => [String(item.id), item]));
    for (const light of get('station-list').querySelectorAll('.bacnet-light')) {
      const row = light.closest('[data-station]');
      const station = byId.get(row.dataset.station);
      if (station) updateStationTip(row, station);
      const expired = bacnetExpired && station?.state === 'running';
      const code = connected() && !expired && Object.hasOwn(bacnetStatus, station?.bacnet) ? station.bacnet : 'unavailable';
      const [label, fallback] = bacnetStatus[code];
      const detail = !connected() ? 'Il collegamento con l’Helper non è confermato.' :
        expired ? 'Verifica BACnet scaduta. In attesa di un nuovo controllo.' :
        station?.bacnetDetail?.trim() || fallback;
      const tip = light.nextElementSibling;
      if (light.dataset.bacnet !== code) {
        light.dataset.bacnet = code;
        light.setAttribute('aria-label', 'BACnet · ' + label);
        tip.firstElementChild.textContent = 'BACnet · ' + label;
      }
      const message = tip.querySelector('.bacnet-detail');
      if (message.textContent !== detail) message.textContent = detail;
    }
    stationPopover.sync();
  }

  // Le letture di rete non invalidano la conferma di un comando sulla VM.
  function stationSnapshot({ bacnet, bacnetDetail, serialNumber, currentIp, ...station }) {
    return station;
  }

  function associationValue(station) {
    return station.npcap ? 'npcap' : station.pin ? String(station.pin) : '';
  }

  function association(station) {
    const cell = box(narrow('Associazione'));
    if (station.state === 'unknown') {
      cell.append('—');
      return cell;
    }
    const selected = associationValue(station);
    if (station.state !== 'stopped' || (station.recovery && !selected)) {
      cell.append(station.npcap ? 'Npcap' : station.pin ? 'Fissa' : 'Automatica');
      return cell;
    }
    const menu = el('select');
    menu.dataset.pin = station.id;
    menu.setAttribute('aria-label', 'Associazione di ' + station.code);
    const automatic = new Option('Automatica', '');
    automatic.title = data.network?.mode === 'npcap' ? 'Automatica · Npcap' : 'Automatica · TAP';
    menu.add(automatic);
    if (windows() && (!station.recovery || station.npcap)) {
      const npcap = new Option('Npcap', 'npcap');
      npcap.title = 'Npcap · ' + (deviceName() || 'Scegli un’interfaccia');
      npcap.disabled = Boolean(station.recovery);
      menu.add(npcap);
    }
    const options = data.taps.filter(t => (!station.recovery && free(t)) || station.pin === t.number).map(t => t.number);
    if (station.pin && !options.includes(station.pin)) options.push(station.pin);
    options.sort((a, b) => a - b).forEach(n => menu.add(new Option(tapName(n), String(n))));
    menu.value = selected;
    menu.title = menu.selectedOptions[0]?.title || menu.selectedOptions[0]?.textContent || '';
    cell.append(menu);
    return cell;
  }

  function effectiveLink(station) {
    const cell = box(narrow('Collegamento effettivo'));
    if (station.mode === 'npcap') {
      if (station.state !== 'stopped') {
        cell.append(station.link || '—', sub('Npcap'));
      } else if (!selectedDevice() || data.network?.issue) {
        cell.title = data.network?.issue || 'Seleziona un’interfaccia per Npcap.';
        cell.append(state('Non disponibile', 'warn'), sub(deviceName() || 'Npcap'));
      } else {
        cell.append('Condivisa', sub('Npcap · ' + deviceName()));
      }
    } else if (station.tap) {
      cell.append(station.link || tapName(station.tap));
    } else if (station.pin) {
      const tap = tapByNumber(station.pin);
      if (!tap || tap.status === 'missing') {
        cell.append(state('Mancante', 'warn'), sub(managesTaps() ? 'Ricreata all’avvio' : 'Controlla ' + bridgeName()));
      } else if (tap.status === 'blocked') {
        cell.append(state('Non disponibile', 'warn'));
      } else {
        cell.append('Riservata');
      }
    } else cell.append('—');
    return cell;
  }

  function profileCell(station) {
    const cell = stationProfile(station, data.pxcProfile, canAct());
    const t = station.tuning;
    if (!t?.finCache || !/^PXG3/i.test(station.model)) return cell;
    const label = value => value ? 'attiva' : 'disattivata';
    const menu = el('select');
    menu.dataset.finCache = station.id;
    menu.setAttribute('aria-label', 'Cache componenti FIN di ' + station.code);
    menu.add(new Option('FIN · Predefinita (' + label(t.defaultFinCache && t.finCacheAvailable) + ')', 'default'));
    menu.add(new Option('FIN · Attiva', 'on'));
    menu.add(new Option('FIN · Disattivata', 'off'));
    menu.value = t.finCache;
    menu.options[1].disabled = !t.finCacheAvailable;
    const editable = station.canChangeTuning && (t.finCacheAvailable || t.finCache === 'on' || t.defaultFinCache);
    menu.dataset.blocked = String(!editable);
    menu.disabled = !editable || !canAct();
    menu.title = t.finCacheAvailable ? 'Cache componenti FIN dal prossimo Avvia' +
      (t.finCacheMinutes ? ' · ' + t.finCacheMinutes + ' min' : '') :
      'Per attivarla importa l’Unofficial Pack PXG3 con il modulo FIN.';
    cell.append(menu);
    const next = t.finCacheAvailable && (t.finCache === 'default' ? t.defaultFinCache : t.finCache === 'on');
    if (!t.finCacheAvailable && (t.finCache === 'on' || (t.finCache === 'default' && t.defaultFinCache)))
      cell.append(sub('Cache FIN non disponibile con il pack attuale.'));
    else if (typeof t.runningFinCache === 'boolean' && t.runningFinCache !== next)
      cell.append(sub('Cache FIN ora ' + label(t.runningFinCache) + ' · Modifica al prossimo Avvia'));
    else if (next && t.runningFinCacheMinutes && t.finCacheMinutes && t.runningFinCacheMinutes !== t.finCacheMinutes)
      cell.append(sub('FIN ora ' + t.runningFinCacheMinutes + ' min · ' + t.finCacheMinutes + ' min al prossimo Avvia'));
    return cell;
  }

  function stationRow(station, index) {
    const item = el('div', 'row');
    item.dataset.station = station.id;
    item.setAttribute('role', 'group');
    item.setAttribute('aria-label', station.code);
    const run = station.state === 'running';
    const paused = station.state === 'paused';
    const fault = station.state === 'fault';
    const stopped = station.state === 'stopped';
    const active = run || paused;
    const status = box();
    const identity = box(bacnetInfo(index), stationInfo(station, index));
    identity.className = 'station-identity';
    const idle = stopped && !station.recovery;
    const start = idle && station.canStart === true;
    let reason = station.reason || (station.recovery && !linux() ? 'Progetto non disponibile' : '');
    if (stopped && !reason && !start) reason = 'Avvio non disponibile';
    // L'indisponibilità Npcap è già segnalata nella colonna del collegamento.
    if (reason && !(stopped && station.mode === 'npcap' && reason === data.network?.issue))
      status.append(el('div', 'reason', reason));
    const actions = el('div', 'commands');
    actions.setAttribute('role', 'group');
    actions.setAttribute('aria-label', 'Comandi per ' + station.code);
    actions.append(
      active || fault || station.forceStop ? button('stop', 'Ferma', true, 'danger') : button('start', 'Avvia', start, 'accent'),
      paused ? button('resume', 'Riprendi', true, 'accent') : button('pause', 'Pausa', run),
      button('restart', 'Riavvia', active),
      button('reset', 'Ripristina', idle && station.canReset === true),
      button('export', 'Esporta', idle && (windows() || stationFiles()) && station.canExport === true),
      button('import', 'Importa', idle && (windows() || stationFiles()) && station.canImport === true)
    );
    if (station.forceStop) actions.firstElementChild.title = 'Chiusura forzata disponibile dopo conferma';
    const description = el('div', 'station-description', station.description?.trim() || '—');
    status.className = 'station-status';
    item.append(identity, description, status, profileCell(station),
      association(station), effectiveLink(station), actions);
    jobs.decorate(item, station, index);
    return item;
  }

  function npcapRow(net) {
    const item = el('div', 'row taprow');
    item.id = 'npcap-row';
    item.setAttribute('role', 'group');
    item.setAttribute('aria-label', 'Npcap');
    const users = [...(net.users || [])].sort((a, b) => Number(b.active) - Number(a.active));
    const active = users.filter(user => user.active);
    const device = selectedDevice();
    const name = box(el('strong', '', 'Npcap'), sub(deviceName() || 'Interfaccia da scegliere'));
    if (device?.detail) name.title = device.detail;
    const problem = net.issue || (!device ? 'Seleziona un’interfaccia.' : !device.up ? 'Interfaccia scollegata.' : '');
    const paused = active.length && active.every(user => user.state === 'paused');
    const status = box(problem ? state('Non disponibile', 'warn') : paused ? state('In pausa', 'warn') :
      active.length ? state('In uso', 'good') : state('Disponibile', 'good'));
    if (problem) status.title = problem;
    const owners = box();
    let extra;
    if (users.length > 2) {
      extra = el('details');
      extra.open = get('npcap-row')?.querySelector('details')?.open || false;
      extra.append(el('summary', '', users.length === 3 ? 'Un’altra AS' : 'Altre ' + (users.length - 2) + ' AS'));
    }
    const labels = { running: 'In esecuzione', paused: 'In pausa', stopped: 'Ferma', fault: 'Anomalia' };
    users.forEach((user, i) => {
      const owner = box(user.code, sub([user.project, user.fixed ? 'Fissa' : 'Automatica',
        labels[user.state] || 'Da verificare', user.name !== deviceName() ? user.name : ''].filter(Boolean).join(' · ')));
      (i < 2 ? owners : extra).append(owner);
    });
    if (!users.length) owners.append('—');
    if (extra) owners.append(extra);
    const activity = active.length === 1 ? '1 VM attiva' : active.length + ' VM attive';
    item.append(name, status, owners, box('Condivisa', sub(activity)));
    return item;
  }

  function tapRow(tap) {
    const item = el('div', 'row taprow');
    item.dataset.tap = tap.number;
    item.setAttribute('role', 'group');
    item.setAttribute('aria-label', tap.name);
    const statuses = {
      free: ['Libera', 'good'], reserved: ['Riservata', ''], blocked: ['Non disponibile', 'warn'],
      used: ['In uso', 'good'], paused: ['In pausa', 'warn'], missing: ['Mancante', 'warn']
    };
    const [label, color] = statuses[tap.status] || ['Da verificare', 'warn'];
    const status = box(state(label, color));
    if (tap.reason) status.append(el('div', 'reason', tap.reason));
    const owner = box(tap.owner || '—');
    if (tap.owner || tap.project) owner.append(sub([tap.project, tap.fixed ? 'Fissa' : 'Automatica'].filter(Boolean).join(' · ')));
    const actions = el('div', 'actions');
    if (managesTaps()) actions.append(button('removeTap', 'Rimuovi', free(tap)));
    else actions.append(sub(bridgeName()));
    item.append(box(el('strong', '', tap.name)), status, owner, actions);
    return item;
  }

  function empty(text) {
    const item = el('div', 'empty');
    item.append(el('p', '', text));
    return item;
  }

  // Su desktop scorre main, nelle finestre basse o strette scorre il documento.
  function scrollArea() {
    return getComputedStyle(main).overflowY === 'auto' ? main : document.scrollingElement;
  }

  function stationEdge() {
    return Math.max(get('station-filter-tools').parentElement.getBoundingClientRect().bottom,
      get('station-table').firstElementChild.getBoundingClientRect().bottom);
  }

  // L'ID mantiene la stessa AS in vista anche se le righe sopra cambiano altezza.
  function readPosition() {
    const top = scrollArea().scrollTop;
    if (!top || view !== 'stations') return { top };
    const edge = stationEdge();
    const first = Array.from(get('station-list').children)
      .find(row => row.dataset.station && row.getBoundingClientRect().bottom > edge);
    return first ? { top, id: first.dataset.station, offset: first.getBoundingClientRect().top - edge } : { top };
  }

  function restorePosition(position) {
    const area = scrollArea();
    area.scrollTop = position?.top || 0;
    if (!position?.id) return;
    const row = Array.from(get('station-list').children).find(item => item.dataset.station === position.id);
    if (row) area.scrollTop += row.getBoundingClientRect().top - stationEdge() - position.offset;
  }

  function filterChanged() {
    renderStations(false);
    main.scrollTop = 0;
    // Nelle finestre piccole è la pagina a scorrere sotto la barra del filtro.
    const offset = get('station-table').getBoundingClientRect().top -
      get('station-filter-tools').parentElement.getBoundingClientRect().bottom;
    if (offset < 0) window.scrollBy(0, offset);
  }

  function clearFilter() {
    stationFilter.value = '';
    stationFilter.focus({ preventScroll: true });
    filterChanged();
  }

  stationFilter.addEventListener('input', filterChanged);
  stationFilter.addEventListener('keydown', event => {
    if (event.key === 'Escape' && !event.isComposing && stationFilter.value) {
      event.preventDefault();
      clearFilter();
    }
  });
  get('clear-filter').addEventListener('click', clearFilter);

  function renderStations(keepPosition = true) {
    const query = stationFilter.value.trim().toLowerCase();
    get('clear-filter').hidden = !stationFilter.value;
    const nextStations = JSON.stringify([data.projectId, data.pxcProfile, data.stations.map(stationSnapshot), data.taps,
      data.network?.revision, data.network?.issue, deviceName(), query, managesTaps(), stationFiles(), jobs.version]);
    if (stationSignature !== nextStations) {
      const position = keepPosition && view === 'stations' ? readPosition() : null;
      const hadSelection = get('station-list').contains(document.activeElement);
      const old = hadSelection && document.activeElement;
      const oldId = old && old.closest('[data-station]')?.dataset.station;
      const oldCommand = old && old.closest('.commands') ?
        Array.from(old.parentElement.children).indexOf(old) : -1;
      const activeProject = selectable(currentProject());
      get('no-project').hidden = activeProject;
      get('station-table').hidden = !activeProject;
      stationFilter.disabled = !activeProject;
      // Filtra solo la vista. Conteggi di attività e comandi restano riferiti all’inventario completo.
      const visible = query ? data.stations.filter(station =>
        station.code.toLowerCase().includes(query) ||
        station.description?.toLowerCase().includes(query)) : data.stations;
      const count = visible.length + ' / ' + data.stations.length;
      if (get('station-count').textContent !== count) get('station-count').textContent = count;
      const message = data.stations.length ? 'Nessuna AS corrisponde al filtro.' :
        'Nessuna AS disponibile per il progetto selezionato.';
      get('station-list').replaceChildren(...(visible.length ? visible.map(stationRow) : [empty(message)]));
      stationSignature = nextStations;
      if (oldId) {
        const replacement = Array.from(get('station-list').children).find(item => item.dataset.station === oldId);
        const focus = oldCommand >= 0 ? replacement?.querySelector('.commands').children[oldCommand] :
          replacement?.querySelector(old.matches('[data-profile]') ? '[data-profile]' : old.matches('[data-pin]') ? '[data-pin]' :
            old.matches('[data-fin-cache]') ? '[data-fin-cache]' :
            old.matches('.bacnet-light') ? '.bacnet-light' :
            old.matches('.vm-ref .state') ? '.vm-ref .state' : '.station-code');
        if (focus && !focus.disabled) focus.focus({ preventScroll: true });
      }
      if (position) restorePosition(position);
    }
    updateBacnet();
  }

  function renderData() {
    projectHeader();
    get('interfaces-note').textContent = linux() ? 'TAP persistenti · Bridge ' + bridgeName() :
      'Interfacce gestite · Tutti i progetti';
    get('tap-action-title').textContent = managesTaps() ? 'Gestione' : 'Bridge';
    get('interfaces').querySelector('[data-op=createTap]').hidden = !managesTaps();
    renderNetwork();
    renderStations();
    const nextTaps = JSON.stringify([data.taps, data.network, managesTaps(), Boolean(data.helperError)]);
    if (tapSignature !== nextTaps) {
      const sorted = [...data.taps].sort((a, b) => a.number - b.number);
      const rows = sorted.map(tapRow);
      if (windows()) rows.unshift(npcapRow(data.network));
      if (!sorted.length) rows.push(empty(data.helperError ? 'Collega l’Helper per consultare le interfacce di rete.' :
        !managesTaps() ? 'Nessuna TAP rilevata sul bridge ' + bridgeName() + '.' :
        'Nessuna TAP gestita. Puoi crearne una qui o al primo avvio su TAP.'));
      get('tap-list').replaceChildren(...rows);
      tapSignature = nextTaps;
    }
    if (dialog.open && !stillValid()) dialog.close('cancel');
    summarize();
  }

  function summarize() {
    const machines = data.stations.filter(item => item.state === 'running' || item.state === 'paused');
    const paused = machines.filter(item => item.state === 'paused').length;
    const available = data.taps.filter(free).length;
    if (catalogReady && data.helperError) {
      get('summary').textContent = view === 'stations' ? data.stations.length + ' AS · Stato VM non disponibile' : '';
    } else if (!lastCheck) get('summary').textContent = '';
    else if (view === 'stations') {
      get('summary').textContent = data.stations.length + ' AS · In esecuzione ' + (machines.length - paused) +
        ' · In pausa ' + paused + ' · TAP libere ' + available;
    } else if (view === 'interfaces') {
      const users = data.network?.users?.filter(user => user.active).length || 0;
      get('summary').textContent = (linux() ? '' : 'VM su Npcap ' + users + ' · ') + 'TAP presenti ' + data.taps.filter(t => t.status !== 'missing').length +
        ' · Libere ' + available + ' · In uso ' + data.taps.filter(tap => tap.status === 'used' || tap.status === 'paused').length;
    } else {
      get('summary').textContent = remote() ? 'Helper remoto' : 'Configurazione sul PC locale';
    }
  }

  // La chiave compare solo nel campo della scheda attiva. In memoria di pagina
  // non vengono mantenuti valori precedenti, copie dei comandi o code di ritrasmissione.
  function clearKeys() {
    ++keyRevision;
    keysSignature = null;
    keyState = 'clean';
    nextView = null;
    const list = get('key-list');
    for (const input of list.querySelectorAll('input')) input.value = '';
    list.replaceChildren();
    if (view === 'keys' && !connected() && local()) {
      list.append(empty('Collega l’Helper per consultare la chiave del profilo locale.'));
    }
  }

  function buildKeyField(line, status, imageId) {
    let imageRevision = data.image.revision;
    const group = box();
    group.className = 'key-edit';
    const label = el('label', 'key-field', 'Chiave simulatore');
    const input = el('input');
    input.type = 'text';
    input.id = 'asm-key-entry';
    input.autocomplete = 'off';
    input.spellcheck = false;
    input.setAttribute('autocapitalize', 'off');
    input.setAttribute('autocorrect', 'off');
    input.setAttribute('aria-describedby', 'key-note');
    input.placeholder = 'Lettura in corso…';
    input.disabled = true;
    input.dataset.blocked = 'true';
    label.append(input);
    const clear = button('clear-key', 'Pulisci', false);
    clear.setAttribute('aria-describedby', 'key-note');
    group.append(label, clear);
    line.append(group);

    const updateClear = () => {
      clear.dataset.blocked = String(input.dataset.blocked === 'true' || input.value === '');
      clear.disabled = !canAct() || clear.dataset.blocked === 'true';
    };
    const show = () => {
      status.replaceChildren(input.value ? state('Inserita', 'good') : state('Mancante', 'warn'));
      updateClear();
    };
    async function apply() {
      if (!local() || !input.isConnected || !canAct() || keyState !== 'dirty' || input.disabled) return;
      if (!data.image?.available || imageId !== data.image.id || imageRevision !== data.image.revision) {
        keyState = 'retry';
        status.replaceChildren(state('Non salvata', 'bad'), sub('Configurazione cambiata o assente. Riapri la scheda.'));
        return;
      }
      keyState = 'saving';
      if (!input.value.trim()) input.value = '';
      status.replaceChildren(state('Salvataggio…'));
      updateClear();
      const saved = await perform(
        { op: 'keySet', imageId, revision: imageRevision, value: input.value },
        'Aggiornamento della configurazione locale…',
        input.value ? 'Chiave comune salvata sul PC.' : 'Chiave rimossa per tutti i modelli collegati.'
      );
      if (!input.isConnected) return;
      const destination = nextView;
      nextView = null;
      keyState = saved ? 'clean' : 'retry';
      synchronizeControls();
      if (saved) {
        imageRevision = data.image.revision;
        show();
        if (destination) selectView(destination);
        else if (!connected()) clearKeys();
      } else {
        status.replaceChildren(state('Non salvata', 'bad'), sub('Invio per riprovare'));
        updateClear();
      }
    }

    input.addEventListener('input', () => {
      keyState = 'dirty';
      status.replaceChildren(state('Modificata', 'warn'));
      updateClear();
    });
    input.addEventListener('keydown', event => {
      if (event.key === 'Enter' && !event.isComposing) {
        event.preventDefault();
        if (keyState === 'retry' && canAct()) keyState = 'dirty';
        apply();
      }
    });
    input.addEventListener('blur', () => { if (!document.hidden) apply(); });
    // Impedisce il commit intermedio quando si passa dal campo a Pulisci.
    clear.addEventListener('pointerdown', event => event.preventDefault());
    clear.addEventListener('click', () => {
      if (!canAct() || clear.disabled) return;
      input.value = '';
      keyState = 'dirty';
      apply();
    });

    return value => {
      input.value = value;
      input.placeholder = 'Inserisci la chiave';
      input.dataset.blocked = 'false';
      input.disabled = false;
      input.readOnly = !canAct();
      show();
    };
  }

  function modelGroup(title, models, css, name) {
    const group = el('div', 'model-group');
    group.dataset.group = name;
    const heading = el('h3');
    heading.append(state(title, css));
    const items = el('ul', 'model-list');
    for (const { model } of models) items.append(el('li', '', model));
    group.append(heading, items);
    return group;
  }

  function imageModels() {
    const section = el('div', 'image-models');
    const linked = data.models.filter(item => item.required);
    const tested = linked.filter(item => item.bootTested);
    const pending = linked.filter(item => !item.bootTested);
    const other = data.models.filter(item => !item.required);
    const groups = el('div', 'model-groups');
    groups.id = 'image-models';
    const heading = el('h2', '', 'Modelli collegati');
    heading.append(el('span', 'sub', String(linked.length)));
    section.append(heading, groups);
    if (!linked.length) groups.append(sub('Nessun modello collegato a questa immagine.'));
    if (tested.length) groups.append(modelGroup('Avvio iniziale verificato senza rete', tested, 'good', 'tested'));
    if (pending.length) {
      const title = data.image?.available ? 'Abilitati · Avvio offline da verificare' : 'Avvio offline da verificare';
      groups.append(modelGroup(title, pending, 'warn', 'pending'));
    }
    if (other.length) section.append(modelGroup('Modelli del progetto senza associazione confermata', other, '', 'other'));
    return section;
  }

  async function displayKeys() {
    if (!local() || view !== 'keys' || keyState !== 'clean') return;
    if (!connected()) {
      clearKeys();
      return;
    }
    const image = data.image;
    const exportBtn = get('runtime').querySelector('[data-op="exportRuntime"]');
    const importBtn = get('runtime').querySelector('[data-op="deployRuntime"]');
    exportBtn.title = image?.available ? 'Salva il simulatore in un file .abtruntime' : 'Su questo PC manca il simulatore.';
    importBtn.title = image?.available ? 'Simulatore già presente su questo PC.' : 'Installa il pacchetto nel profilo Windows corrente';
    const signature = JSON.stringify([image?.id, image?.name, image?.available, image?.configured, image?.revision,
      data.models.map(item => [item.model, item.required, item.bootTested])]);
    if (signature === keysSignature) return;
    const list = get('key-list');
    // Evita di sostituire i campi durante una modifica o una richiesta in corso.
    if (busy) return;
    clearKeys();
    keysSignature = signature;
    const requestId = keyRevision;
    if (!image?.id) {
      list.append(empty('Nessuna immagine di simulazione disponibile.'), imageModels());
      return;
    }
    const row = el('div', 'key-line');
    const message = box(state('In verifica'));
    message.id = 'key-status';
    message.setAttribute('role', 'status');
    row.append(box(sub('Immagine di base'), el('b', '', image.name)), message);
    const setValue = buildKeyField(row, message, image.id);
    const note = sub('Pulisci elimina la chiave dal profilo locale. Dovrai reinserirla per avviare qualsiasi modello collegato.');
    note.id = 'key-note';
    row.append(note);
    list.append(row, imageModels());
    if (!image.available) {
      message.replaceChildren(state('Immagine assente', 'warn'));
      get('asm-key-entry').placeholder = 'Immagine non disponibile';
      return;
    }
    if (!image.configured) {
      setValue('');
      return;
    }
    try {
      const result = await send({ op: 'keyGet', imageId: image.id });
      if (keyRevision !== requestId || view !== 'keys' || !connected()) return;
      if (typeof result?.value !== 'string' && result?.value !== null) throw new RequestError(500, 'Chiave non disponibile.');
      setValue(result.value ?? '');
    } catch (error) {
      if (keyRevision !== requestId) return;
      message.replaceChildren(state('Lettura non riuscita', 'bad'));
      const input = get('asm-key-entry');
      if (input) input.placeholder = 'Riapri la scheda per riprovare';
      failed(error);
    }
  }

  function selectView(next) {
    // Il blur del campo precede il click sulla scheda. Se il salvataggio
    // fallisce, il testo resta nel campo e solo Invio ripete l'operazione.
    if (keyState === 'saving') {
      nextView = next === view ? null : next;
      return false;
    }
    if (view === next) return true;
    stationPopover.close();
    if (view === 'keys' && keyState !== 'clean' &&
        !window.confirm('La modifica alla chiave non è salvata. Scartarla e cambiare scheda?')) return false;
    viewPositions.set(view, readPosition());
    if (view === 'keys') clearKeys();
    view = next;
    get('station-filter-tools').hidden = view !== 'stations';
    if (view === 'interfaces') get('interfaces').prepend(get('network-settings'));
    if (view === 'stations') get('catalog').after(get('network-settings'));
    for (const tab of tabs) {
      const active = tab.dataset.view === view;
      tab.setAttribute('aria-pressed', String(active));
      get(tab.dataset.view).hidden = !active;
    }
    if (view === 'keys') displayKeys();
    if (!busy) hint();
    summarize();
    restorePosition(viewPositions.get(view));
    return true;
  }

  function hint() {
    const hints = {
      stations: 'Passa sul nome della AS per vedere i dati. Fai clic sulla ⓘ per selezionarli o copiarli. Assign e Load restano in ABT Site.',
      interfaces: linux() ? 'Una TAP fissa rimane riservata anche quando la AS è ferma.' :
        'Ogni TAP fissa è riservata a una AS. Più AS possono condividere Npcap.',
      keys: remote() ? 'Chiavi e pacchetto del simulatore sono disponibili solo in modalità Locale.' :
        'Premi Invio o esci dal campo per applicare le modifiche a tutti i modelli collegati.'
    };
    announce(hints[view]);
  }

  // La conferma è vincolata allo stesso oggetto e allo stesso stato mostrati.
  function confirmationSignature(station, op) {
    const network = op === 'start' && startNetworkSignature(data.network, selectedDevice());
    const profile = op === 'start' && /^PXC/i.test(station.model) && data.pxcProfile;
    return JSON.stringify([stationSnapshot(station), network, profile]);
  }

  function stillValid() {
    if (!confirmation || !canRun(confirmation.command.op)) return false;
    const { command, signature } = confirmation;
    if (projectControls.handles(command.op)) return projectControls.valid(command, signature);
    if (command.op === 'removeUnofficial')
      return local() && unofficialPack.allowed(data, command.op, command.mode) &&
        signature === unofficialPack.signature(data, endpoint, command.mode);
    if (command.op === 'network') {
      const net = data.network;
      if (!bridgeConfig() || signature !== endpoint.connectionId || command.revision !== net.revision) return false;
      if (command.mode === 'bridge') return !net.busy && net.deviceId !== command.deviceId &&
        net.devices.some(d => d.id === command.deviceId && !d.issue);
      return command.mode === 'addressRemove' && net.deviceId === command.deviceId &&
        !selectedDevice()?.issue && selectedDevice()?.addresses.some(a => a.managed && a.cidr === command.value);
    }
    if (command.op === 'removeTap') {
      const tap = tapByNumber(command.number);
      return managesTaps() && Boolean(tap) && free(tap) && signature === JSON.stringify(tap);
    }
    const target = stationById(command.stationId);
    return data.projectId === command.projectId && selectable(currentProject()) &&
      target && !jobs.blocked(target) && signature === confirmationSignature(target, command.op);
  }

  function ask(command, target, title, description, confirmLabel, signature) {
    if (dialog.open || !canRun(command.op)) return;
    confirmation = { command, signature };
    get('confirm-title').textContent = title;
    get('confirm-target').textContent = remote() ? target + ' · Helper ' + endpoint.ip + ':' + endpoint.port : target;
    get('confirm-body').textContent = description;
    get('confirm').textContent = confirmLabel;
    get('confirm').className = 'danger';
    get('confirm').disabled = false;
    projectControls.prepareConfirmation(command);
    dialog.returnValue = '';
    dialog.showModal();
  }

  dialog.addEventListener('close', () => {
    const approved = dialog.returnValue === 'confirm' && stillValid();
    const previous = confirmation;
    confirmation = null;
    if (approved) execute(previous.command);
    else if (connected()) announce('Operazione annullata.');
  });

  function execute(command) {
    if (projectControls.handles(command.op)) return projectControls.run(command);
    if (unofficialPack.ops.has(command.op)) return unofficialPack.run(command, perform);
    if (command.op === 'network') {
      const change = command.mode === 'bridge';
      return perform(command, change ? 'Cambio del bridge…' : 'Rimozione dell’indirizzo…',
        change ? 'TAP collegate a ' + command.deviceId + '.' : command.value + ' rimosso da ' + command.deviceId + '.');
    }
    const code = stationById(command.stationId)?.code;
    const name = command.number && tapName(command.number);
    const where = remote() ? ' sul PC dell’Helper (' + endpoint.ip + ')' : '';
    const labels = {
      browse: ['Seleziona un archivio ABT sul PC della GUI…', 'Archivio aperto in sola lettura.'],
      createTap: [linux() ? 'Creazione TAP su ' + bridgeName() + '…' :
        'Creazione TAP in corso. Controlla la richiesta di Windows' + where + '.', 'Interfaccia TAP creata.'],
      removeTap: [linux() ? 'Rimozione di ' + name + ' da ' + bridgeName() + '…' :
        'Rimozione TAP in corso. Controlla la richiesta di Windows' + where + '.', name + ' rimossa.'],
      setStationProfile: ['Salvataggio del profilo di ' + code + '…', 'Profilo di ' + code + ' aggiornato.'],
      setStationTuning: ['Salvataggio delle ottimizzazioni di ' + code + '…',
        'Ottimizzazioni di ' + code + ' salvate per i prossimi avvii.'],
      pin: ['Aggiornamento dell’associazione…', command.mode === 'npcap' ? code + ' associata a Npcap.' :
        name ? name + ' riservata a ' + code + '.' : code + ' in modalità automatica.'],
      start: ['Avvio di ' + code + where + '…', linux() ? 'VM di ' + code + ' avviata sul bridge ' + bridgeName() + '.' :
        'Avvio richiesto per ' + code + '. Verifica la AS in ABT Site.'],
      stop: [command.force ? 'Terminazione forzata di ' + code + '…' : 'Chiusura di ' + code + '…', 'VM di ' + code + ' chiusa.'],
      pause: ['Sospensione di ' + code + '…', 'Pausa richiesta per ' + code + '.'],
      resume: ['Ripresa di ' + code + '…', 'Ripresa richiesta per ' + code + '.'],
      restart: ['Riavvio di ' + code + '…', 'Riavvio richiesto per ' + code + '.'],
      reset: ['Eliminazione del disco di ' + code + '…', 'Disco di ' + code + ' eliminato. Al prossimo avvio verrà creato un disco nuovo. Ripeti Assign e Load in ABT Site.'],
      export: [stationFiles() ? 'Esportazione di ' + code + '…' :
        'Scegli dove salvare l’archivio .abtsim di ' + code + ' nella finestra di Windows' + where + '…', 'Disco di ' + code + ' esportato.'],
      import: [stationFiles() ? 'Importazione di ' + code + '…' :
        'Seleziona l’archivio .abtsim di ' + code + ' nella finestra di Windows' + where + '…', 'Disco di ' + code + ' importato. La VM è ferma.']
    };
    const messages = labels[command.op];
    if (messages && command.stationId != null) jobs.run(command, ...messages);
    else if (messages) perform(command, ...messages);
  }

  function stationCommand(op, station) {
    if (!station || jobs.blocked(station) || !selectable(currentProject()) || !canRun(op)) return;
    if (station.state === 'fault' && op !== 'stop') return;
    if (station.recovery && ['start', 'reset', 'export', 'import'].includes(op)) return;
    const command = { op, projectId: data.projectId, stationId: station.id, revision: station.revision };
    if (linux() && (op === 'import' || op === 'export')) {
      if (!stationFiles() || station.state !== 'stopped' || !(op === 'import' ? station.canImport : station.canExport)) return;
      if (op === 'import') return transfers.choose(command);
    }
    if (op === 'stop' && station.forceStop) command.force = true;
    const npcapStart = op === 'start' && station.mode === 'npcap';
    if (npcapStart) {
      if (station.canStart !== true || !selectedDevice()?.up || data.network.issue) {
        announce(data.network?.issue || 'Verifica l’interfaccia Npcap prima di avviare la AS.', 'error');
        return;
      }
      command.force = true;
    }
    const target = [station.code, station.model, projectLabel()].filter(Boolean).join(' · ');
    const prompts = {
      reset: ['Eliminare il disco della AS?', 'Perderai l’assegnazione, il programma e i dati salvati nella VM. Per conservarli, annulla e scegli Esporta. Il progetto ABT e l’associazione TAP restano invariati. Al prossimo avvio verrà creato un disco nuovo.', 'Elimina disco'],
      restart: ['Riavviare la VM?', 'Il reset hardware interrompe l’esecuzione della AS. Eventuali modifiche non salvate possono andare perse.', 'Riavvia'],
      stop: command.force
        ? ['Terminare il processo QEMU?', 'QEMU è ancora attiva dopo il comando di chiusura. La terminazione forzata può interrompere le scritture sul disco della AS.', 'Forza chiusura']
        : ['Fermare la VM?', 'QEMU verrà chiusa subito. Le modifiche che la AS non ha ancora salvato possono andare perse.', 'Ferma']
    };
    if (npcapStart) {
      const identity = [station.ip && 'IP di progetto ' + station.ip,
        station.instance != null && 'Device Instance ' + station.instance].filter(Boolean).join(' · ');
      prompts.start = ['Collegare la AS alla rete fisica?',
        'Npcap userà l’interfaccia «' + deviceName() + '». ' + (identity ? identity + '. ' : '') +
        'Verifica che la rete sia isolata e che indirizzo IP, MAC e Device Instance della AS siano univoci.',
        'Avvia con Npcap'];
    }
    if (prompts[op]) ask(command, target, ...prompts[op], confirmationSignature(station, op));
    else execute(command);
  }

  selector.addEventListener('change', () => {
    if (!canBrowse()) return;
    const choice = selector.value;
    selector.value = selected || '';
    const project = data.projects.find(entry => String(entry.id) === choice);
    if (!selectable(project) || !selectView('stations')) return;
    ++revision; // Scarta la lettura del progetto precedente, anche se la prossima è accodata.
    selected = project.id;
    projectSignature = null;
    connection('checking', 'Apertura del progetto in corso.');
    refresh(project.kind !== 'remote');
  });

  get('station-list').addEventListener('change', event => {
    const fin = event.target.closest('[data-fin-cache]');
    if (fin) {
      const station = stationById(fin.dataset.finCache);
      const t = station?.tuning;
      if (!t?.finCache || fin.disabled || !station.canChangeTuning || jobs.blocked(station) ||
          !selectable(currentProject()) || !canAct()) return;
      const choice = fin.value;
      fin.value = t.finCache;
      if (choice === t.finCache || !['default', 'on', 'off'].includes(choice) || (choice === 'on' && !t.finCacheAvailable)) return;
      // Con un Helper Linux conserva anche le scelte TCG e affinità della stazione.
      execute({ op: 'setStationTuning', projectId: data.projectId, stationId: station.id,
        revision: station.revision, mode: [t.cache || 'default', t.affinity || 'default', choice].join(',') });
      return;
    }
    const profile = event.target.closest('[data-profile]');
    if (profile) {
      const station = stationById(profile.dataset.profile);
      if (!station || profile.disabled || !station.canChangeProfile || jobs.blocked(station) ||
          station.state !== 'stopped' || !selectable(currentProject()) || !canAct()) return;
      const mode = profile.value;
      profile.value = station.profileMode;
      if (mode !== profile.value && ['default', 'siemens', 'pxc'].includes(mode))
        execute({ op: 'setStationProfile', projectId: data.projectId, stationId: station.id, revision: station.revision, mode });
      return;
    }
    const menu = event.target.closest('[data-pin]');
    if (!menu || !selectable(currentProject()) || !canAct()) return;
    const station = stationById(menu.dataset.pin);
    if (!station || jobs.blocked(station) || station.state !== 'stopped') return;
    const choice = menu.value;
    menu.value = associationValue(station);
    if (choice === menu.value || (station.recovery && choice)) return;
    const command = { op: 'pin', projectId: data.projectId, stationId: station.id, revision: station.revision, number: null };
    if (choice === 'npcap') {
      if (!selectedDevice()) {
        announce('Scegli e applica un’interfaccia Npcap prima di associarla alla AS.', 'error');
        networkDevice.focus();
        return;
      }
      command.mode = 'npcap';
    } else if (choice) command.number = Number(choice);
    execute(command);
  });

  get('pxg3-fin-cache').addEventListener('change', event => {
    const tuning = data.qemu?.tuning;
    const fin = event.target;
    const enabled = fin.checked;
    fin.checked = tuning?.pxg3FinCache === true;
    if (!local() || !canAct() || fin.disabled || !tuning?.revision || enabled === fin.checked) return;
    if (keyState !== 'clean') return announce('Concludi prima la modifica alla chiave.', 'error');
    perform({ op: 'qemuTune', mode: 'pxg3FinCache', number: Number(enabled), revision: tuning.revision },
      'Salvataggio delle ottimizzazioni…', 'Ottimizzazioni salvate per i prossimi avvii.');
  });

  get('pxc-profile').addEventListener('change', event => {
    const profile = event.target;
    const choice = profile.value;
    // Mostra il valore confermato dall’Helper anche se il salvataggio fallisce.
    profile.value = data.pxcProfile || 'siemens';
    if (!local() || !canAct() || profile.disabled) return;
    if (keyState !== 'clean') return announce('Concludi prima la modifica alla chiave.', 'error');
    unofficialPack.request('setPxcProfile', choice, data, endpoint, ask, execute);
  });

  document.querySelector('main').addEventListener('click', event => {
    const trigger = event.target.closest('[data-op]');
    if (!trigger || trigger.disabled || !canRun(trigger.dataset.op)) return;
    const op = trigger.dataset.op;
    if (op === 'clear-key') return;
    if (runtimeOps.has(op)) {
      if (!local()) return;
      if (keyState !== 'clean') {
        announce('Salva prima le modifiche alla chiave o riapri la scheda.', 'error');
        return;
      }
      if (unofficialPack.ops.has(op)) return unofficialPack.request(op, trigger.dataset.family, data, endpoint, ask, execute);
      const action = op === 'exportRuntime' ? 'Scegli dove salvare il pacchetto del simulatore…' :
        'Scegli il pacchetto del simulatore da importare…';
      perform({ op }, action);
      return;
    }
    if (op === 'folder' || op === 'resetFolder') scanFolder(op === 'resetFolder');
    else if (op === 'pickFolder') perform({ op, projectId: selected }, 'Seleziona una cartella sul PC della GUI…', 'Elenco dei progetti aggiornato.');
    else if (op === 'browse' || (op === 'createTap' && managesTaps())) execute({ op });
    else if (op === 'removeTap') {
      const tap = tapByNumber(trigger.closest('[data-tap]').dataset.tap);
      if (tap && free(tap)) ask({ op, number: tap.number, revision: tap.revision }, tap.name,
        'Rimuovere l’interfaccia TAP?', linux() ? 'La TAP libera sarà eliminata dal bridge ' + bridgeName() + '.' :
          'Windows disinstallerà questa interfaccia dal PC.', 'Rimuovi', JSON.stringify(tap));
    } else stationCommand(op, stationById(trigger.closest('[data-station]')?.dataset.station));
  });

  for (const tab of tabs) tab.addEventListener('click', () => selectView(tab.dataset.view));
  helper.addEventListener('click', () => {
    helperForm.hidden = !helperForm.hidden;
    helper.setAttribute('aria-expanded', String(!helperForm.hidden));
    if (helperForm.hidden) {
      lan.open = false;
      lanPassword.value = '';
      access.open = false;
      clearManualCode();
      resetHelperForm();
    }
  });
  helperForm.addEventListener('keydown', event => {
    if (event.key === 'Escape' && !event.isComposing) {
      helper.click();
      helper.focus();
    }
  });
  get('refresh').addEventListener('click', refresh);
  document.addEventListener('pointerdown', event => {
    if (!event.target.closest('.station-ref,.bacnet-ref,.vm-ref')) hideTips();
  });
  document.addEventListener('keydown', event => {
    if (event.key === 'Escape') hideTips();
  });
  window.addEventListener('pagehide', () => {
    jobs.cancelQueued();
    lanPassword.value = '';
    ++revision;
    clearTimeout(timer);
    helperCode.value = '';
    clearManualCode();
    clearKeys();
  });
  window.addEventListener('pageshow', event => {
    if (event.persisted) {
      connection('checking', 'Verifica del collegamento in corso.');
      refresh();
    }
  });

  hint();
  if (authorized) refresh();
  else connection('checking', 'Apri la WebApp dal collegamento di Windows.');
})();
