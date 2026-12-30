'use strict';

(() => {
  const get = id => document.getElementById(id);
  const selector = get('asm-project');
  const main = document.querySelector('main');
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
  const finDurationControls = createFinDurationControls(get, perform);
  const access = get('access');
  const accessEnabled = get('access-enabled');
  const accessIp = get('access-ip');
  const accessPort = get('access-port');
  const accessClient = get('access-client');
  const manualCode = get('access-code');
  const localKeyNote = get('key-scope').textContent;
  const keyEntry = get('asm-key-entry');
  const defaultPort = 47890;
  const feedback = get('message');
  const dialog = get('confirmation');
  const tuningDialog = get('station-tuning');
  const cacheChoice = get('station-cache');
  const affinityChoice = get('station-affinity');
  const finChoice = get('station-fin-cache');
  let tuningDraft = null;
  const tabs = Array.from(document.querySelectorAll('[data-view]'));
  const pollMs = 2500;

  const emptyInventory = () => ({ projects: [], projectId: null, stations: [], taps: [], models: [], image: null,
    network: null, storage: null });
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
  let helperView = null;
  let fileContext = null;
  let lastCheck = '';
  let bacnetExpiry = 0;
  let bacnetExpired = true;
  let timer = 0;
  let revision = 0;
  let busy = false;
  let authorized = true;
  let confirmation = null;
  let projectSignature = null;

  let stationSignature = null;
  let tapSignature = null;
  let networkSignature = null;
  let networkRevision = null;
  let keysSignature = null;
  let qemuPending = null;
  const qemuCommand = op => op === 'qemuInstall' || op === 'qemuRemove';
  const qemuBusy = () => Boolean(qemuPending || data.qemu?.busy);
  const linux = () => Boolean(data.network) && (data.platform === 'linux' || data.network.bridgeConfig === true ||
    (!data.network.deviceId && data.network.deviceName === 'br-abt'));
  const windows = () => remote() && !linux() && Boolean(data.network);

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
  const canRun = op => op === 'project' ? canBrowse() : (canAct() || canQueue(op)) && !(op === 'start' && qemuBusy());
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
    const isKey = command.op === 'keyClear' || command.op === 'keySet';
    if ((isKey || command.op === 'runtime' || unofficialPack.ops.has(command.op) || qemuCommand(command.op) ||
        command.op === 'qemuTune' || command.op === 'helperFolder' || command.op.startsWith('access')) && !local())
      throw new RequestError(409, 'Operazione disponibile solo con l’Helper locale.');
    if (command.op !== 'connectionInfo' && !endpoint)
      throw new RequestError(409, 'Verifica prima la connessione all’Helper.');
    const connectionId = endpoint?.connectionId;
    if (stationFiles() && (command.op === 'import' || command.op === 'export'))
      return transfers.send({ ...command, connectionId }, { 'X-ABT': '1' }, 'same-origin', timeout);
    const deploy = command.op === 'deployUnofficial';
    const download = command.op === 'exportUnofficial';
    const upload = command.op === 'project' || command.op === 'runtime' || deploy;
    const path = download ? '/api/exportUnofficial?mode=' + encodeURIComponent(command.mode) :
      deploy ? '/api/deployUnofficial' : upload ? '/' + command.op : '/api';
    const headers = { 'X-ABT': '1', 'Content-Type': upload ? 'application/octet-stream' : 'application/json' };
    if (upload || download) headers['X-Connection'] = connectionId;
    if (upload) headers['X-Filename'] = encodeURIComponent(command.file.name);
    const guard = new AbortController();
    const expiry = setTimeout(() => guard.abort(), timeout);
    try {
      const response = await fetch(path, {
        method: 'POST', mode: 'same-origin', credentials: 'same-origin', cache: 'no-store', redirect: 'error',
        signal: guard.signal, headers, body: upload ? command.file : download ? null : JSON.stringify({ ...command, connectionId })
      });
      if (response.status === 413) throw new RequestError(413, 'Archivio troppo grande.');
      if (download && response.ok) {
        await transfers.save(response, 'Unofficial_Pack_' + command.mode + '.abtruntime');
        return { message: 'Download dell’Unofficial Pack avviato.' };
      }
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
    selector.disabled = get('browse').disabled = !canBrowse();
    get('refresh').disabled = busy || !authorized;
    lanControls();
    helperControls();
    unofficialPack.controls(get, data, local(), canAct());
    projectControls.update();
    document.querySelectorAll('main [data-op], [data-pin], [data-profile]').forEach(item => {
      const op = item.dataset.op;
      item.disabled = !canRun(op) || item.dataset.blocked === 'true' ||
        (op === 'deployRuntime' && (!local() || data.storage?.busy || qemuBusy())) ||
        (op === 'createTap' && !managesTaps());
    });
    const readOnly = !canAct() || !local() || !data.image?.available;
    keyEntry.disabled = get('save-key').disabled = readOnly;
    get('clear-key').disabled = readOnly || !(data.image?.configured || data.image?.issue);
    qemuControls();
    if (tuningDialog.open && !validTuningDraft()) tuningDialog.close('stale');
    if (dialog.open) get('confirm').disabled = !canRun(confirmation?.command.op) || confirmation?.command.stationIds?.length === 0;
    networkControls();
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
        clearKeys();
      }
    } else if (previous === 'down' && !feedback.dataset.level) {
      announce('Helper riconnesso. Inventario aggiornato.', 'ok');
    }
    get('detail').textContent = isOnline ? 'Inventario aggiornato alle ' + lastCheck + '.' :
      mode === 'waiting' ? 'Lettura automatica in corso. I comandi in attesa saranno verificati prima dell’invio.' :
      !authorized ? 'Ricarica la pagina per accedere di nuovo.' :
        remote() ? 'Verifica l’Helper remoto o scegli Locale.' :
          'Verifica il servizio abt-helper sul server Linux.';
    synchronizeControls();
  }

  function waitForInventory() {
    connection('waiting', 'Inventario in attesa. Nuovo tentativo automatico.');
  }

  function failed(error, poll = false) {
    if (poll && inventoryDelayed(error)) return waitForInventory();
    if (error.status === 401 || error.status === 403) {
      authorized = false;
      connection('checking', 'Sessione non valida. Ricarica la pagina per accedere di nuovo.');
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
    const locked = !authorized || !endpoint || busy || jobs.active() || Boolean(qemuPending);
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

  const storageInput = get('storage-input');
  let storageRevision = null;
  function canEditStorage() {
    return canAct() && !jobs.active() && local() && helperMode.value === 'local' && !data.storage?.busy &&
      Boolean(data.storage?.path && data.storage.revision);
  }

  function storageControls() {
    const storage = connected() ? data.storage : null;
    const path = storage?.path || '';
    get('storage-folder').hidden = !path;
    if (get('storage-path').textContent !== path) get('storage-path').textContent = path;
    get('storage-actions').hidden = !local() || helperMode.value !== 'local' || !storage?.revision;
    if (storage && storageRevision !== storage.revision) {
      storageRevision = storage.revision;
      storageInput.value = '';
    }
    const editable = canEditStorage();
    storageInput.disabled = !editable;
    get('storage-busy').hidden = !storage?.busy;
    get('storage-default').disabled = !editable || !storage?.defaultPath || path === storage.defaultPath;
    get('storage-default').title = local() ? storage?.defaultPath || '' : '';
    get('storage-apply').disabled = !editable || !storageInput.value.trim() || storageInput.value.trim() === path;
  }

  storageInput.addEventListener('input', storageControls);
  get('storage-actions').addEventListener('submit', event => {
    event.preventDefault();
    if (!get('storage-apply').disabled) changeHelperFolder('pick');
  });
  get('storage-default').addEventListener('click', () => changeHelperFolder('default'));

  function changeHelperFolder(mode) {
    if (!canEditStorage()) return;
    const path = mode === 'default' ? data.storage.defaultPath : storageInput.value.trim();
    if (!path || path === data.storage.path) return;
    if (!path.startsWith('/') || path === '/')
      return announce('Specifica un percorso assoluto dedicato sull’Helper Linux.', 'error');
    const command = { op: 'helperFolder', mode, revision: data.storage.revision };
    if (mode === 'pick') command.value = path;
    ask(command, path, 'Cambiare la cartella dati dell’Helper?',
      'L’Helper copierà i dati nella nuova cartella e la userà per i prossimi dischi. I dischi esistenti resteranno nel percorso attuale.',
      'Cambia cartella', endpoint.connectionId);
  }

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
    qemuPending = null;
    get('runtime-result').textContent = '';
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
    ++lanRead;
    lan.open = false;
    lanInfo = null;
    lanPassword.value = '';
    fileContext = null;
    storageInput.value = '';
    storageRevision = null;
    clearManualCode();
    accessResult();
    resetHelperForm();
    if (!changed) return;

    // Anche un'altra scheda della GUI può aver cambiato Helper.
    clearTimeout(bacnetExpiry);
    bacnetExpired = true;
    lastCheck = '';
    selected = helperView = rememberChoice = null;
    projectSignature = stationSignature = tapSignature = networkSignature = networkRevision = null;
    stationFilter.value = '';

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
  const lanIp = get('lan-ip');
  const lanPort = get('lan-port');
  const lanUser = get('lan-user');
  const lanPassword = get('lan-password');
  const lanResult = get('lan-result');
  let lanInfo = null;
  let lanRead = 0;

  function lanControls() {
    const locked = !authorized || !endpoint || !lanInfo || busy || !lan.open;
    lanUser.disabled = lanPassword.disabled = locked;
    get('lan-apply').disabled = locked || (lanInfo.user === lanUser.value.trim() && !lanPassword.value);
    if (!authorized) lanPassword.value = '';
  }

  function showLan(info) {
    if (!info?.revision || !Array.isArray(info.addresses))
      throw new RequestError(500, 'Impostazioni LAN non disponibili.');
    lanInfo = info;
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
    if (lan.open && endpoint) readLan();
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
    if (!user || user.includes(':')) {
      lanUser.setCustomValidity('Inserisci un nome utente senza il carattere «:».');
      lanUser.reportValidity();
      return;
    }
    const changedLogin = user !== lanInfo.user || Boolean(lanPassword.value);
    const command = { op: 'lanSet', revision: lanInfo.revision, user, value: lanPassword.value,
      mode: 'enabled', deviceId: lanIp.value, number: lanPort.valueAsNumber || 47891 };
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
      if (changedLogin) {
        const message = 'Credenziali aggiornate. Ricarica la pagina per accedere di nuovo.';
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
    if (force && !window.confirm('Sostituire il codice di abbinamento? Il precedente verrà revocato e la copia del progetto remoto sarà rimossa.')) return;
    if (!copy && !force && accessInfo.enabled && (!accessEnabled.checked ||
        accessInfo.client !== accessClient.value.trim() || accessInfo.ip !== accessIp.value ||
        accessInfo.port !== accessPort.valueAsNumber) &&
        !window.confirm('Modificare l’accesso remoto? La GUI già abbinata potrebbe perdere l’accesso e la copia del progetto condiviso.')) return;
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
    if (!authorized || !endpoint || busy || jobs.active() || qemuPending) return;
    const mode = helperMode.value;
    const ip = helperIp.value.trim();
    const port = helperPort.valueAsNumber;
    if (mode === 'remote' && !validIPv4(ip)) {
      helperIp.setCustomValidity('Inserisci un indirizzo IPv4 valido.');
      helperIp.reportValidity();
      return;
    }
    if (keyEntry.value && !window.confirm('Scartare la modifica alla chiave e cambiare Helper?')) return;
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
    const target = endpoint?.connectionId;
    try {
      const info = await send({ op: 'connectionInfo' });
      if (current !== revision) return;
      useEndpoint(info);
      // La GUI conserva l’ultimo progetto locale. Le viste dell’Helper sono
      // temporanee e non passano mai alla connessione successiva.
      const cmd = { op: 'status' };
      if (remember && selected && target === endpoint.connectionId) rememberChoice = selected;
      if (helperView) cmd.projectId = helperView;
      else if (selected && rememberChoice === selected) {
        cmd.projectId = selected;
        cmd.remember = true;
      }
      const result = await send(cmd);
      if (current !== revision) return;
      const updated = result?.inventory;
      if (inventoryBusy(updated)) return waitForInventory();
      rememberChoice = null;
      if (!updated || !['stations', 'taps', 'models'].every(k => Array.isArray(updated[k])))
        throw new RequestError(500, 'Inventario non disponibile.');
      unofficialPack.filter(updated);
      const projects = [...(result.projects || (result.project ? [result.project] : []))];
      if (local() && updated.remoteProject)
        projects.push({ ...updated.remoteProject, kind: 'remote', available: true });
      const hasSessions = updated.hasSessions && (updated.projectId !== 'sessions' || updated.stations.length > 0);
      if (hasSessions)
        projects.push({ id: 'sessions', name: 'Sessioni e riserve', kind: 'sessions' });
      if (helperView === 'sessions' && !hasSessions && !updated.helperError) helperView = null;
      if (data.projectId !== updated.projectId) {
        jobs.cancelQueued();
        stationFilter.value = '';
        viewPositions.delete('stations');
        if (view === 'stations') scrollArea().scrollTop = 0;
      }
      const helperError = updated.helperError?.trim() || '';
      data = { ...updated, projects, helperError };
      get('version').textContent = 'ABT Simulation Manager · Linux ' + result.version;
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
      if (view === 'keys') displayKeys();
    } catch (error) {
      if (current !== revision) return;
      failed(error, true);
    } finally {
      if (current === revision) schedule();
    }
  }

  async function perform(command, progress, completed) {
    if (!canRun(command.op)) return;
    const connectionId = endpoint?.connectionId;
    let importedQemu;
    busy = true;
    const requestId = ++revision;
    clearTimeout(timer);
    synchronizeControls();
    announce(progress);
    try {
      const transfer = ['project', 'runtime', 'helperFolder'].includes(command.op) || unofficialPack.ops.has(command.op);
      const result = await send(command, transfer ? 900000 : 220000);
      if (revision !== requestId) return;
      if (result?.cancelled) return announce('Operazione annullata.');
      if (command.op === 'project') {
        helperView = null;
        selectView('stations');
      }
      if (command.op === 'runtime') {
        clearKeys();
        importedQemu = result?.qemu;
      }
      if (unofficialPack.ops.has(command.op) && result?.message) completed = result.message;
      if (command.op === 'network' && command.mode === 'addressAdd') bridgeIp.value = '';
      announce(completed, 'ok');
    } catch (error) {
      if (revision !== requestId) return;
      failed(error);
    } finally {
      command.value = '';
      busy = false;
      if (revision === requestId) await refresh();
    }
    if (importedQemu && endpoint?.connectionId === connectionId) suggestQemu(importedQemu);
  }

  function projectHeader() {
    const projects = data.projects.filter(p => p.kind !== 'remote' && p.id !== 'sessions');
    const shared = local() && data.projects.find(p => p.kind === 'remote');
    const expired = selected === 'remote:unavailable';
    const signature = JSON.stringify([data.projects, selected]);
    if (projectSignature !== signature) {
      const options = [];
      const hasSessions = data.projects.some(p => p.kind === 'sessions');
      if (selected == null || expired || (selected === 'sessions' && !hasSessions)) {
        const label = expired ? 'Progetto remoto non disponibile' :
          projects.length || shared ? 'Seleziona un progetto' : 'Nessun progetto';
        const placeholder = new Option(label, selected || '');
        placeholder.disabled = true;
        options.push(placeholder);
      }
      if (shared) {
        const label = shared.cached ? 'Ultimo progetto remoto' : 'Progetto aperto sulla GUI remota';
        const option = new Option(label + ' · ' + shared.name, shared.id);
        option.title = [option.textContent, shared.version, shared.cached ?
          'Copia salvata sull’Helper. Stato delle VM aggiornato in tempo reale.' : ''].filter(Boolean).join(' · ');
        options.push(option);
      } else if (local() && !expired) {
        const unavailable = new Option('Progetto aperto sulla GUI remota · Non disponibile', 'remote:unavailable');
        unavailable.disabled = true;
        options.push(unavailable);
      }
      for (const project of projects) {
        const option = new Option(project.name + ' · Archivio', project.id);
        option.title = [project.name, project.version].filter(Boolean).join(' · ');
        options.push(option);
      }
      if (hasSessions) {
        const management = el('optgroup');
        management.label = 'Gestione';
        management.append(new Option('Sessioni e riserve', 'sessions'));
        options.push(management);
      }
      selector.replaceChildren(...options);
      selector.value = selected || '';
      projectSignature = signature;
    }
    const label = selected ? projectLabel() : remote() ? 'Simulazione remota' : 'Simulazione locale';
    get('project-name').textContent = label;
    selector.title = selector.selectedOptions[0]?.title || label;
    const empty = get('no-project');
    empty.querySelector('h2').textContent = expired ? 'Progetto remoto non più disponibile' :
      projects.length || shared ? 'Seleziona un progetto' : 'Progetti ABT Site';
    empty.querySelector('p').textContent = expired ?
      'Il progetto remoto è cambiato o è stato rimosso. Seleziona di nuovo il progetto dal menu in alto.' :
      projects.length || shared ? 'Scegli un progetto dal menu in alto per visualizzare le stazioni.' :
      'Apri un archivio .ABTArchive per visualizzare le stazioni.';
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
    const locked = !canAct() || !windows();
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

  function chooseFile(field) {
    fileContext = { field, id: endpoint.connectionId };
    field.click();
  }

  get('browse').addEventListener('click', () => {
    if (canBrowse()) chooseFile(get('archive'));
  });

  function upload(file, runtime) {
    if (!file) return;
    if (runtime) {
      if (!local() || !canAct() || data.storage?.busy || qemuBusy()) return;
      if (data.image?.available && !window.confirm('Sostituire il simulatore? Se la base cambia, dovrai configurare la chiave per la nuova immagine.')) return;
      get('runtime-result').textContent = '';
      perform({ op: 'runtime', file }, 'Importazione del simulatore…', 'Simulatore importato.');
    } else {
      perform({ op: 'project', file }, 'Apertura archivio…', 'Archivio aperto in sola lettura.');
    }
  }

  for (const id of ['archive', 'runtime-file', 'unofficial-file']) {
    const field = get(id);
    field.addEventListener('change', () => {
      try {
        if (!field.files.length) return;
        // La scelta del file può durare più di un ciclo di aggiornamento.
        if (!fileContext || fileContext.field !== field || fileContext.id !== endpoint?.connectionId)
          return announce('Helper cambiato. Seleziona di nuovo il file.', 'error');
        if (id === 'unofficial-file') {
          if (!local() || !canAct() || !unofficialPack.allowed(data, 'deployUnofficial'))
            return announce('Importazione non disponibile. Verifica lo stato dell’Helper.', 'error');
          if (keyEntry.value) return announce('Concludi prima la modifica alla chiave.', 'error');
          const file = field.files[0];
          if (!file.size || !/\.abtruntime$/i.test(file.name)) return announce('Seleziona un file .abtruntime non vuoto.', 'error');
          return execute({ op: 'deployUnofficial', file });
        }
        upload(field.files[0], id === 'runtime-file');
      } catch (error) {
        announce(error.message, 'error');
      } finally {
        field.value = '';
        fileContext = null;
      }
    });
  }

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

  function tuningSummary(t, cache = t.cache, affinity = t.affinity, fin = t.finCache) {
    const options = [];
    function add(name, short, choice, fallback, running, available = true) {
      if (typeof choice !== 'string') return;
      const active = available && (choice === 'default' ? fallback : choice === 'on');
      options.push({ name, short, choice, active, running, available });
    }
    if (t.cache) add('Cache TCG', 'TCG', cache, t.defaultCache, t.runningCache);
    if (t.affinity) add('Affinità CPU', 'CPU', affinity, t.defaultAffinity, t.runningAffinity);
    if (t.finCache) add('Cache FIN', 'FIN', fin, t.defaultFinCache, t.runningFinCache, !!t.finCacheAvailable);
    const describe = current => options.map(o => {
      if (!current && !o.available) return o.name + ' non disponibile';
      if (!(current ? o.running : o.active)) return o.name + ' disattivata';
      const minutes = current ? t.runningFinCacheMinutes : t.finCacheMinutes;
      return o.name + ' attiva' + (o.short === 'FIN' && minutes ? ' (' + minutes + ' min)' : '');
    }).join(' · ');
    const changed = options.some(o => typeof o.running === 'boolean' && o.running !== o.active) ||
      (t.runningFinCacheMinutes && t.finCacheMinutes && t.runningFinCacheMinutes !== t.finCacheMinutes);
    const active = options.filter(o => o.active);
    let label;
    if (options.every(o => o.choice === 'default')) label = 'Predefinite';
    else if (!active.length) label = 'Disattivate';
    else if (t.finCache) label = active.length === 3 ? 'Tutte attive' : active.map(o => o.short).join(' + ');
    else if (active.length === 2) label = 'Entrambe attive';
    else label = active[0].short === 'TCG' ? 'Solo cache' : 'Solo affinità';
    return {
      label, next: describe(false), current: changed ? 'In uso ora · ' + describe(true) : ''
    };
  }

  function stationTuning(station) {
    const cell = box(narrow('Ottimizzazioni'));
    cell.className = 'station-tuning-cell';
    if (!station.tuning) {
      cell.append('—');
      return cell;
    }
    const summary = tuningSummary(station.tuning);
    const trigger = button('stationTuning', summary.label, station.canChangeTuning && !station.recovery);
    trigger.dataset.stationTuning = station.id;
    trigger.setAttribute('aria-haspopup', 'dialog');
    trigger.title = ['Prossimo avvio · ' + summary.next, summary.current].filter(Boolean).join('\n');
    trigger.setAttribute('aria-label', 'Ottimizzazioni di ' + station.code + ' · ' + summary.label + ' · ' + trigger.title);
    cell.append(trigger);
    if (summary.current) cell.append(el('div', 'sub warn', 'Dal prossimo avvio'));
    return cell;
  }

  function validTuningDraft() {
    if (!tuningDraft || !canAct() || !selectable(currentProject())) return false;
    const station = stationById(tuningDraft.id);
    return station?.canChangeTuning && !station.recovery && !jobs.blocked(station) &&
      endpoint.connectionId === tuningDraft.connection && data.projectId === tuningDraft.projectId &&
      station.revision === tuningDraft.revision && JSON.stringify(station.tuning) === JSON.stringify(tuningDraft.settings);
  }

  function updateTuningDraft() {
    const t = tuningDraft.settings;
    const current = tuningSummary(t, cacheChoice.value, affinityChoice.value, finChoice.value).current;
    get('station-tuning-current').textContent = current;
    get('station-tuning-current').hidden = !current;
    get('station-tuning-save').disabled = cacheChoice.value === (t.cache ?? 'default') &&
      affinityChoice.value === (t.affinity ?? 'default') && finChoice.value === (t.finCache ?? 'default');
  }

  function editStationTuning(station) {
    if (!station?.tuning || tuningDialog.open) return;
    const t = station.tuning;
    tuningDraft = { id: station.id, settings: t, revision: station.revision,
      projectId: data.projectId, connection: endpoint?.connectionId };
    if (!validTuningDraft()) return;
    get('station-tuning-target').textContent = station.code + ' · ' + station.model;
    function options(select, selected, active) {
      select.parentElement.hidden = typeof selected !== 'string';
      select.replaceChildren(new Option('Predefinita (' + (active ? 'attiva' : 'disattivata') + ')', 'default'),
        new Option('Attiva', 'on'), new Option('Disattivata', 'off'));
      select.value = selected ?? 'default';
    }
    options(cacheChoice, t.cache, t.defaultCache);
    options(affinityChoice, t.affinity, t.defaultAffinity);
    options(finChoice, t.finCache, t.defaultFinCache && t.finCacheAvailable);
    finChoice.options[1].disabled = !t.finCacheAvailable;
    get('station-fin-note').hidden = !t.finCache || t.finCacheAvailable;
    updateTuningDraft();
    tuningDialog.returnValue = '';
    tuningDialog.showModal();
  }

  tuningDialog.addEventListener('change', updateTuningDraft);
  tuningDialog.addEventListener('close', () => {
    const draft = tuningDraft;
    const valid = validTuningDraft();
    tuningDraft = null;
    if (tuningDialog.returnValue === 'stale' && connected())
      return announce('Impostazioni cambiate. Riapri le ottimizzazioni della AS.', 'error');
    if (tuningDialog.returnValue !== 'save' || !valid || get('station-tuning-save').disabled) return;
    const choices = [cacheChoice.value, affinityChoice.value];
    if (draft.settings.finCache) choices.push(finChoice.value);
    execute({ op: 'setStationTuning', projectId: draft.projectId, stationId: draft.id,
      revision: draft.revision, mode: choices.join(',') });
  });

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
      button('reset', 'Ripristina', idle && station.canReset === true)
    );
    for (const [op, label, allowed] of [['export', 'Esporta', station.canExport], ['import', 'Importa', station.canImport]]) {
      const transfer = button(op, label, (windows() || stationFiles()) && idle && allowed === true);
      if (linux() && !stationFiles()) transfer.title = 'Aggiorna l’Helper Linux per trasferire i dischi delle AS.';
      actions.append(transfer);
    }
    if (station.forceStop) actions.firstElementChild.title = 'Chiusura forzata disponibile dopo conferma';
    const description = el('div', 'station-description', station.description?.trim() || '—');
    status.className = 'station-status';
    item.append(identity, description, status, stationProfile(station, data.pxcProfile, canAct()));
    if (!get('station-tuning-heading').hidden) item.append(stationTuning(station));
    item.append(association(station), effectiveLink(station), actions);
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
    const nextStations = JSON.stringify([windows(), linux(), data.projectId, data.pxcProfile, data.stations.map(stationSnapshot), data.taps,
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
      const showTuning = data.projectId !== 'sessions' && data.stations.some(s => s.tuning && !s.recovery);
      get('station-tuning-heading').hidden = !showTuning;
      get('station-table').classList.toggle('has-tuning', showTuning);
      stationFilter.disabled = !activeProject;
      // Filtra solo la vista. Conteggi di attività e comandi restano riferiti all’inventario completo.
      const visible = query ? data.stations.filter(station =>
        station.code.toLowerCase().includes(query) ||
        station.description?.toLowerCase().includes(query)) : data.stations;
      const count = visible.length + ' / ' + data.stations.length;
      if (get('station-count').textContent !== count) get('station-count').textContent = count;
      const message = data.stations.length ? 'Nessuna AS corrisponde al filtro.' :
        data.projectId === 'sessions' ? 'Nessuna sessione attiva o riserva TAP.' : 'Nessuna AS disponibile per il progetto selezionato.';
      get('station-list').replaceChildren(...(visible.length ? visible.map(stationRow) : [empty(message)]));
      stationSignature = nextStations;
      if (oldId) {
        const replacement = Array.from(get('station-list').children).find(item => item.dataset.station === oldId);
        const focus = oldCommand >= 0 ? replacement?.querySelector('.commands').children[oldCommand] :
          replacement?.querySelector(old.matches('[data-profile]') ? '[data-profile]' : old.matches('[data-pin]') ? '[data-pin]' :
            old.matches('[data-station-tuning]') ? '[data-station-tuning]' : old.matches('.bacnet-light') ? '.bacnet-light' :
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
      if (!sorted.length) rows.push(empty(!connected() ? 'Collega l’Helper per consultare le interfacce di rete.' :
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
      get('summary').textContent = (windows() ? 'VM su Npcap ' + users + ' · ' : '') + 'TAP presenti ' + data.taps.filter(t => t.status !== 'missing').length +
        ' · Libere ' + available + ' · In uso ' + data.taps.filter(tap => tap.status === 'used' || tap.status === 'paused').length;
    } else {
      get('summary').textContent = remote() ? 'Helper remoto' : 'Configurazione sul PC locale';
    }
  }

  let qemuSignature = null;
  const qemuName = item => [item.version && 'QEMU ' + item.version, item.label].filter(Boolean).join(' · ');
  const qemuItem = id => data.qemu?.options?.find(item => item.id === id);
  const qemuLocal = () => local() && linux() && Array.isArray(data.qemu?.options);
  const qemuInstalled = config => config?.selected || config?.options?.some(item => item.installed);
  const isInstalled = item => item.installed || item.id === data.qemu.selected;

  function tuningControls() {
    const tuning = qemuLocal() && data.qemu.tuning;
    const panel = get('qemu-tuning');
    panel.hidden = !tuning?.revision;
    get('pxg3-affinity-note').hidden = panel.hidden || typeof tuning.pxg3Affinity === 'boolean';
    get('pxg3-fin-cache').parentElement.hidden = typeof tuning?.pxg3FinCache !== 'boolean';
    get('pxg3-fin-note').hidden = panel.hidden || typeof tuning.pxg3FinCache !== 'boolean' || tuning.finCacheAvailable;
    finDurationControls(endpoint?.connectionId, tuning, !canAct() || qemuBusy());
    panel.querySelectorAll('[data-tuning]').forEach(control => {
      const value = tuning?.[control.dataset.tuning];
      control.disabled = panel.hidden || !canAct() || qemuBusy() || typeof value !== 'boolean' ||
        (control.dataset.tuning === 'pxg3FinCache' && !tuning.finCacheAvailable && !value);
      if (!busy || panel.hidden) control.checked = value === true;
    });
  }

  get('qemu-tuning').addEventListener('change', event => {
    const control = event.target;
    const mode = control.dataset.tuning;
    const tuning = data.qemu?.tuning;
    if (control.disabled || !qemuLocal() || !canAct() || qemuBusy() || !tuning?.revision ||
        typeof tuning[mode] !== 'boolean' || control.checked === tuning[mode]) return;
    perform({ op: 'qemuTune', mode, number: Number(control.checked), revision: tuning.revision },
      'Salvataggio delle ottimizzazioni…', 'Ottimizzazioni salvate per i prossimi avvii.');
  });

  function canApplyQemu(command) {
    const config = data.qemu;
    if (!qemuLocal() || !canAct() || qemuBusy() || !config.revision ||
        config.revision !== command.revision) return false;
    const item = qemuItem(command.deviceId);
    if (!item) return false;
    if (command.op === 'qemuInstall') return item.installable && !qemuInstalled(config);
    return command.op === 'qemuRemove' && isInstalled(item) && item.removable &&
      !jobs.active() && !data.storage?.busy && !data.stations.some(station => station.state !== 'stopped');
  }

  function qemuLine(item) {
    const row = el('div', 'qemu-line');
    row.dataset.qemuId = item.id;
    row.setAttribute('role', 'group');
    row.setAttribute('aria-label', qemuName(item));
    const installed = isInstalled(item);
    const status = box(installed ? (item.available ? state('Attiva', 'good') : state('Non compatibile', 'warn')) :
      item.installable ? state('Disponibile') : state('Non disponibile', 'warn'));
    if (!installed && !qemuInstalled(data.qemu) && item.id === data.qemu.recommendedId)
      status.append(sub('Suggerita per il simulatore'));
    if (item.reason) status.append(el('div', 'sub warn', item.reason));
    const actions = el('div', 'actions');
    if (installed ? item.removable : item.installable && !qemuInstalled(data.qemu)) {
      const control = el('button', installed ? 'danger' : 'accent', installed ? 'Rimuovi' : 'Installa');
      control.type = 'button';
      control.dataset.qemuOp = installed ? 'qemuRemove' : 'qemuInstall';
      actions.append(control);
    }
    row.append(box(el('strong', '', item.version ? 'QEMU ' + item.version : 'Versione sconosciuta'),
      sub(item.label)), status, actions);
    return row;
  }

  function qemuControls() {
    tuningControls();
    const visible = qemuLocal();
    get('qemu-tab').hidden = !visible;
    if (!visible) {
      qemuSignature = null;
      if (view === 'qemu') selectView('keys');
      return;
    }
    const config = data.qemu;
    const signature = JSON.stringify([endpoint.connectionId, config.revision, config.selected,
      config.options, config.packageVersion, config.recommendedId, config.issue]);
    if (signature !== qemuSignature) {
      get('qemu-package').textContent = config.packageVersion ? 'Versione nel pacchetto · QEMU ' + config.packageVersion : '';
      get('qemu-issue').textContent = config.issue || '';
      const installed = [], available = [];
      for (const item of config.options)
        (isInstalled(item) ? installed : available).push(qemuLine(item));
      get('qemu-installed').replaceChildren(...(installed.length ? installed : [empty('Nessuna versione installata.')]));
      get('qemu-available').replaceChildren(...(available.length ? available : [empty('Nessuna versione disponibile.')]));
      qemuSignature = signature;
    }
    const progress = qemuPending?.progress || (config.busy ? 'Operazione APT in corso sull’Helper…' : '');
    if (get('qemu-progress').textContent !== progress) get('qemu-progress').textContent = progress;
    get('qemu').querySelectorAll('[data-qemu-op]').forEach(control => {
      control.disabled = !canApplyQemu(qemuRequest(control));
    });
  }

  function runtimeResult(message, level = 'ok') {
    const result = 'VM importate. ' + message;
    get('runtime-result').textContent = result;
    get('runtime-result').classList.toggle('warn', level === 'error');
    announce(result, level);
  }

  // Il pacchetto è già stato importato. QEMU presente, anche incompatibile, non viene sostituita.
  function suggestQemu(imported) {
    if (qemuInstalled(imported) || qemuInstalled(data.qemu) || !imported.packageVersion) return;
    const id = imported.recommendedId;
    const item = id && qemuItem(id);
    const command = { op: 'qemuInstall', deviceId: id, revision: imported.revision };
    if (!item || !canApplyQemu(command) || data.qemu.recommendedId !== id) {
      const reason = item?.reason || imported.issue || (!id ? 'Nessuna versione compatibile disponibile.' :
        'La versione suggerita non è disponibile al momento.');
      return runtimeResult(reason + ' Verifica la scheda QEMU.', 'error');
    }
    const normalize = version => String(version).replace(/(\.0)+$/, '');
    const exact = normalize(item.version) === normalize(imported.packageVersion);
    const description = 'Il pacchetto indica QEMU ' + imported.packageVersion + '. ' +
      (exact ? 'La versione corrispondente è ' : 'La versione disponibile più vicina è ') + qemuName(item) + '. ' +
      'APT allinea anche qemu-utils e qemu-system-common alla versione scelta, anche se precedente. Con Solo VM i pacchetti rimangono invariati.';
    ask(command, qemuName(item), 'VM importate. Installare QEMU?', description,
      'Installa QEMU', qemuSignature, true);
  }

  // APT può richiedere minuti. L'inventario e le spie continuano ad aggiornarsi.
  async function applyQemu(command, imported = false) {
    if (!canApplyQemu(command)) return;
    const label = qemuName(qemuItem(command.deviceId));
    const remove = command.op === 'qemuRemove';
    const pending = { progress: (remove ? 'Rimozione' : 'Download e installazione') + ' di ' + label + '…' };
    qemuPending = pending;
    synchronizeControls();
    announce(pending.progress);
    try {
      await send(command, 900000);
      if (qemuPending !== pending) return;
      const message = (remove ? 'Rimozione completata · ' : 'Installazione completata · ') + label + '.';
      if (imported) runtimeResult(message);
      else announce(message, 'ok');
    } catch (error) {
      if (qemuPending !== pending) return;
      if (error.status === 401) failed(error);
      if (imported) runtimeResult(error.message + ' Puoi riprovare dalla scheda QEMU.', 'error');
      else announce(error.message, 'error');
    } finally {
      if (qemuPending === pending && canAct()) await refresh();
      if (qemuPending === pending) {
        qemuPending = null;
        synchronizeControls();
      }
    }
  }

  function qemuRequest(control) {
    const deviceId = control.closest('[data-qemu-id]').dataset.qemuId;
    return { op: control.dataset.qemuOp, deviceId, revision: data.qemu.revision };
  }

  get('qemu').addEventListener('click', event => {
    const trigger = event.target.closest('[data-qemu-op]');
    if (!trigger || trigger.disabled || !qemuLocal()) return;
    const command = qemuRequest(trigger);
    if (!canApplyQemu(command)) return;
    const label = qemuName(qemuItem(command.deviceId));
    if (command.op === 'qemuRemove') return ask(command, label, 'Rimuovere QEMU con APT?',
      'Verrà rimosso qemu-system-arm. Le dipendenze condivise, le VM importate e i dischi delle AS resteranno salvati. Per avviare le AS dovrai reinstallare QEMU.',
      'Rimuovi', qemuSignature);
    ask(command, label, 'Installare QEMU con APT?',
      'APT installerà QEMU e allineerà qemu-utils e qemu-system-common alla versione scelta, anche se precedente. Durante l’installazione non potrai avviare AS.',
      'Installa', qemuSignature);
  });

  function clearKeys() {
    keyEntry.value = '';
    get('image-name').textContent = '';
    get('key-status').replaceChildren();
    get('key-issue').textContent = '';
    get('model-list').replaceChildren();
    keysSignature = null;
  }

  get('key-edit').addEventListener('submit', event => {
    event.preventDefault();
    if (!local() || !canAct() || !data.image?.available || !keyEntry.value.trim()) return;
    const value = keyEntry.value;
    keyEntry.value = '';
    perform({ op: 'keySet', imageId: data.image.id, revision: data.image.revision, value },
      'Salvataggio della chiave…', 'Chiave salvata per questa base.');
  });

  get('clear-key').addEventListener('click', () => {
    if (!local() || !canAct() || !data.image?.available || !(data.image.configured || data.image.issue)) return;
    keyEntry.value = '';
    perform({ op: 'keyClear', imageId: data.image.id, revision: data.image.revision },
      'Rimozione della chiave…', 'Chiave rimossa.');
  });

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

  function displayKeys() {
    if (!local() || !connected()) return clearKeys();
    const image = data.image;
    const signature = JSON.stringify([image, data.models]);
    if (signature === keysSignature) return;
    clearKeys();
    keysSignature = signature;
    get('image-name').textContent = image?.available ? image.name : 'Da importare';
    get('key-issue').textContent = image?.issue || '';
    get('key-status').replaceChildren(image?.configured ? state('Configurata', 'good') :
      image?.issue ? state('Chiave illeggibile', 'warn') :
      state(image?.available ? 'Chiave mancante' : 'Simulatore assente', 'warn'));
    keyEntry.placeholder = image?.configured ? 'Nuova chiave' : 'Inserisci la chiave';
    get('model-list').replaceChildren(imageModels());
  }

  function selectView(next) {
    if (view === next) return true;
    stationPopover.close();
    if (view === 'keys' && keyEntry.value &&
        !window.confirm('La modifica alla chiave non è salvata. Scartarla e cambiare scheda?')) return false;
    viewPositions.set(view, readPosition());
    if (view === 'keys') clearKeys();
    view = next;
    get('station-filter-tools').hidden = view !== 'stations';
    if (view === 'interfaces' || view === 'stations')
      get(view).prepend(get('network-settings'));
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
      interfaces: windows() ? 'Ogni TAP fissa è riservata a una AS. Più AS possono condividere Npcap.' :
        'Una TAP fissa rimane riservata anche quando la AS è ferma.',
      qemu: 'Durante le operazioni APT non è possibile avviare AS.',
      keys: remote() ? 'Chiavi e pacchetto del simulatore sono disponibili solo in modalità Locale.' :
        'Premi Invio o Applica per configurare la chiave di tutti i modelli collegati.'
    };
    announce(hints[view]);
  }

  // La conferma è vincolata allo stesso oggetto e allo stesso stato mostrati.
  function confirmationSignature(station, op) {
    const network = op === 'start' && [qemuBusy(), startNetworkSignature(data.network, selectedDevice())];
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
    if (qemuCommand(command.op)) return signature === qemuSignature && canApplyQemu(command);
    if (command.op === 'helperFolder')
      return canEditStorage() && endpoint.connectionId === signature && command.revision === data.storage.revision;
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

  function ask(command, target, title, description, confirmLabel, signature, imported = false) {
    if (dialog.open || !canRun(command.op)) return;
    confirmation = { command, signature, imported };
    get('confirm-title').textContent = title;
    get('confirm-target').textContent = remote() ? target + ' · Helper ' + endpoint.ip + ':' + endpoint.port : target;
    get('confirm-body').textContent = description;
    get('confirm-cancel').textContent = imported ? 'Solo VM' : 'Annulla';
    get('confirm').className = command.op === 'qemuInstall' ? 'accent' : 'danger';
    get('confirm').textContent = confirmLabel;
    get('confirm').disabled = false;
    projectControls.prepareConfirmation(command);
    dialog.returnValue = '';
    dialog.showModal();
  }

  dialog.addEventListener('close', () => {
    const approved = dialog.returnValue === 'confirm' && stillValid();
    const previous = confirmation;
    confirmation = null;
    if (approved && qemuCommand(previous.command.op)) applyQemu(previous.command, previous.imported);
    else if (approved) execute(previous.command);
    else if (previous?.imported && connected()) runtimeResult('Nessuna modifica a QEMU.');
    else if (connected()) announce('Operazione annullata.');
  });

  function execute(command) {
    if (projectControls.handles(command.op)) return projectControls.run(command);
    if (unofficialPack.ops.has(command.op)) return unofficialPack.run(command, perform);
    if (command.op === 'helperFolder')
      return perform(command, 'Cambio della cartella dati dell’Helper…', 'Cartella dati dell’Helper aggiornata.');
    if (command.op === 'network') {
      const change = command.mode === 'bridge';
      return perform(command, change ? 'Cambio del bridge…' : 'Rimozione dell’indirizzo…',
        change ? 'TAP collegate a ' + command.deviceId + '.' : command.value + ' rimosso da ' + command.deviceId + '.');
    }
    const code = stationById(command.stationId)?.code;
    const name = command.number && tapName(command.number);
    const where = remote() ? ' sul PC dell’Helper (' + endpoint.ip + ')' : '';
    const labels = {
      createTap: [linux() ? 'Creazione TAP su ' + bridgeName() + '…' :
        'Creazione TAP in corso. Controlla la richiesta di Windows' + where + '.', 'Interfaccia TAP creata.'],
      removeTap: [linux() ? 'Rimozione di ' + name + ' da ' + bridgeName() + '…' :
        'Rimozione TAP in corso. Controlla la richiesta di Windows' + where + '.', name + ' rimossa.'],
      setStationProfile: ['Salvataggio del profilo di ' + code + '…', 'Profilo di ' + code + ' aggiornato.'],
      setStationTuning: ['Salvataggio delle ottimizzazioni di ' + code + '…',
        'Ottimizzazioni di ' + code + ' salvate per il prossimo avvio.'],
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
      reset: ['Eliminare il disco della AS?', 'Perderai l’assegnazione, il programma e i dati salvati nella VM.' +
        (station.canExport ? ' Per conservarli, annulla e scegli Esporta.' : '') +
        ' Il progetto ABT e l’associazione TAP restano invariati. Al prossimo avvio verrà creato un disco nuovo.', 'Elimina disco'],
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
    helperView = project.kind === 'remote' || project.id === 'sessions' ? project.id : null;
    ++revision; // Scarta la lettura del progetto precedente, anche se la prossima è accodata.
    selected = project.id;
    projectSignature = null;
    connection('checking', 'Apertura del progetto in corso.');
    refresh(!helperView);
  });

  get('station-list').addEventListener('change', event => {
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

  get('pxc-profile').addEventListener('change', event => {
    const profile = event.target;
    const choice = profile.value;
    // Mostra il valore confermato dall’Helper anche se il salvataggio fallisce.
    profile.value = data.pxcProfile || 'siemens';
    if (!local() || !canAct() || profile.disabled) return;
    if (keyEntry.value) return announce('Concludi prima la modifica alla chiave.', 'error');
    unofficialPack.request('setPxcProfile', choice, data, endpoint, ask, execute);
  });

  document.querySelector('main').addEventListener('click', event => {
    const trigger = event.target.closest('[data-op]');
    if (!trigger || trigger.disabled || !canRun(trigger.dataset.op)) return;
    const op = trigger.dataset.op;
    if (op === 'stationTuning') return editStationTuning(stationById(trigger.dataset.stationTuning));
    if (unofficialPack.ops.has(op)) {
      if (!local()) return;
      if (keyEntry.value) return announce('Concludi prima la modifica alla chiave.', 'error');
      if (op === 'deployUnofficial') return chooseFile(get('unofficial-file'));
      return unofficialPack.request(op, trigger.dataset.family, data, endpoint, ask, execute);
    }
    if (op === 'deployRuntime') {
      if (!local() || data.storage?.busy || keyEntry.value) {
        announce('Ferma le VM e concludi la modifica alla chiave prima di importare.', 'error');
        return;
      }
      chooseFile(get('runtime-file'));
    } else if (op === 'createTap' && managesTaps()) execute({ op });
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
  refresh();
})();
