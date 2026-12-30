'use strict';

// Eseguire con Node.js e Playwright. ABT_TEST_BROWSER è facoltativo.
// Browser in un profilo temporaneo, API e archivi sintetici, nessuna AS reale.
// Con --project esegue solo i test dei comandi di progetto e dei profili per AS.
// Con --tuning verifica solo le ottimizzazioni QEMU della GUI Linux.
// Con --fin-duration verifica la durata della cache FIN nelle due GUI.
// Con --burst verifica gli avvii ravvicinati con Helper locali e remoti.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const path = require('node:path');
const fs = require('node:fs/promises');
const tuningTests = process.argv.includes('--tuning');
const finDurationTests = process.argv.includes('--fin-duration');
const burstTests = process.argv.includes('--burst');

async function checkBurst({page, get, op, ready, hold, sent, inventory, endpoint, station, mock}) {
  const { network } = inventory;
  const initialNetwork = structuredClone(network);
  const ids = [...'abcdef'];
  const requests = () => sent.map(r => r.cmd.stationId);
  const state = id => get('[data-station=' + id + '] .vm-ref .state');
  const wait = async (test, what) => {
    const deadline = Date.now() + 4500;
    while (!test()) {
      if (Date.now() > deadline) assert.fail(what + ' · richieste ' + requests().join(', '));
      await new Promise(resolve => setTimeout(resolve, 10));
    }
  };
  inventory.projects.push({...inventory.projects[0],id:'other',name:'Altro progetto'});
  const open = async (running = '', paused = '') => {
    inventory.projectId = 'p';
    inventory.pxcProfile = 'siemens';
    inventory.stations = ids.map((id,i) => ({...station, id, code:'AS-0' + i, model:'PXC7.E400L',
      mac:'02:BB:01:02:03:0' + i, ip:'192.0.2.' + (10 + i), instance:71000 + i,
      revision:id + '-1', profile:'siemens', profileMode:'default'}));
    inventory.taps = ids.map((id,i) => ({number:i+1,name:'ABTSimTAP0' + (i+1),revision:'tap-' + id,status:'free'}));
    for (const id of running + paused) {
      const i = ids.indexOf(id);
      const state = paused.includes(id) ? 'paused' : 'running';
      Object.assign(inventory.stations[i],{state,canStart:false,tap:i+1});
      Object.assign(inventory.taps[i],{status:state === 'paused' ? 'paused' : 'used',owner:inventory.stations[i].code});
    }
    Object.assign(network,structuredClone(initialNetwork));
    sent.length = 0;
    await page.goto('https://gui.invalid/?burst=' + mock.reads + '#synthetic');
    await ready();
  };
  const queue = async () => {
    await open();
    const release = Object.fromEntries(ids.slice(0,4).map(id => [id,hold(id)]));
    for (const id of ids) await op('start',id).click();
    for (const id of ids.slice(4)) assert.equal(await state(id).innerText(),'In attesa…');
    assert.deepEqual(requests(),ids.slice(0,4));
    return release;
  };
  const verify = expected => {
    assert.deepEqual(requests().sort(),[...expected]);
    for (const {cmd} of sent) {
      assert.equal(cmd.op,'start');
      assert.equal(cmd.projectId,'p');
      assert.equal(cmd.connectionId,'test-link');
      assert.equal(cmd.revision,cmd.stationId + '-1');
    }
  };

  // Una contesa prima di qualsiasi invio non deve bloccare i comandi sulle
  // altre AS. Si può confermare Ferma e Riavvia anche con la lettura sospesa.
  for (const disconnected of [false,true]) {
    await open('bcde','f');
    const diskOps = ['reset','import','export'];
    for (const action of diskOps) assert.ok(await op(action).isEnabled());
    const busy = hold('status');
    const mark = mock.reads;
    await get('#asm-helper').click();
    await get('#refresh').click();
    await wait(() => mock.reads > mark,'Aggiornamento manuale');
    await get('#asm-helper').click();
    busy('helper');
    const resume = hold('status');
    await get('#helper-status').filter({hasText:'Helper occupato'}).waitFor();
    for (const action of diskOps) assert.ok(await op(action).isDisabled());
    const commands = {c:'stop',d:'restart',a:'start',b:'pause',e:'stop',f:'resume'};
    for (const [id,action] of Object.entries(commands)) {
      const button = op(action,id);
      assert.ok(await button.isEnabled(),action + ' disabilitato durante la contesa');
      await button.click();
      if (action === 'stop' || action === 'restart') {
        await get('#confirm').waitFor();
        assert.equal(await get('#confirm').innerText(),action === 'stop' ? 'Ferma' : 'Riavvia');
        await get('#confirm').click();
      }
      await state(id).filter({hasText:'In attesa…'}).waitFor();
      assert.ok(await button.isDisabled());
    }
    await wait(() => mock.reads > mark + 1,'Lettura di verifica');
    assert.deepEqual(requests(),[]);
    inventory.stations[4].revision = 'e-2';
    resume(disconnected ? 'offline' : undefined);
    if (disconnected) {
      await get('#asm-helper[data-mode="down"]').waitFor();
      await get('#asm-helper').click();
      await get('#refresh').click();
    }
    await ready();
    assert.deepEqual(sent.map(({cmd}) => cmd.stationId + ':' + cmd.op).sort(),
      disconnected ? [] : ['a:start','b:pause','c:stop','d:restart','f:resume']);
    if (!disconnected) {
      assert.equal(await state('b').innerText(),'In pausa');
      assert.equal(await state('c').innerText(),'Ferma');
      assert.equal(await state('e').innerText(),'In esecuzione');
      assert.equal(await state('f').innerText(),'In esecuzione');
    }
  }

  // La lettura avviata dopo A si sovrappone alla fine di B, C e D. La prima
  // risposta è di contesa, la seconda porta le TAP aggiornate. Nessun comando
  // può uscire dalla coda durante l'attesa, né ripartire se la risposta si perde.
  for (const contention of ['helper','legacy','gui','timeout']) {
    const release = await queue();
    const busy = hold('status');
    const mark = mock.reads;
    release.a();
    await wait(() => mock.reads > mark,'Inventario dopo A');
    release.b(); release.c(); release.d();
    for (const id of 'bcd') await state(id).filter({hasText:'Verifica'}).waitFor();
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    busy(contention);
    const resume = hold('status');
    await wait(() => mock.reads > mark + 1,'Nuovo tentativo dopo contesa ' + contention);
    assert.equal(mock.peakReads,1,'Letture simultanee');
    assert.equal(await get('#helper-status').textContent(),'Helper occupato');
    assert.match(await get('#stale').textContent(),/Ultimo stato noto/);
    assert.equal(await state('f').innerText(),'In attesa…');
    verify('abcd');
    mock.loseReply = 'e';
    resume();
    await ready();
    verify('abcdef');
    for (const id of ids) assert.equal(await state(id).innerText(),'In esecuzione');
    mock.loseReply = null;
  }

  // La disconnessione vera deve annullare la coda, anche dopo la riconnessione.
  const offline = await queue();
  const disconnect = hold('status');
  const mark = mock.reads;
  offline.a();
  await wait(() => mock.reads > mark,'Verifica prima della disconnessione');
  disconnect('offline');
  await get('#asm-helper[data-mode="down"]').waitFor();
  offline.b(); offline.c(); offline.d();
  await get('#asm-helper').click();
  await get('#refresh').click();
  await ready();
  verify('abcd');

  // Un nuovo inventario può invece invalidare singole righe o l'intero contesto.
  for (const change of ['station','profile','network','project','helper']) {
    const pending = await queue();
    if (change === 'station') inventory.stations[4].revision = 'e-2';
    if (change === 'profile') inventory.pxcProfile = 'pxc';
    if (change === 'network') {
      if (network.bridgeConfig) network.devices[0].addresses[0].cidr = '192.0.2.3/24';
      else network.deviceId = 'other-device';
    }
    if (change === 'project') {
      // Scartare anche l'inventario già richiesto per il progetto precedente.
      const previous = hold('status');
      const mark = mock.reads;
      pending.a();
      delete pending.a;
      await wait(() => mock.reads > mark,'Inventario del progetto precedente');
      await get('#asm-project').selectOption('other');
      previous();
      await ready();
      assert.equal(await get('#asm-project').inputValue(),'other');
    }
    if (change === 'helper') endpoint.connectionId = 'new-link';
    for (const done of Object.values(pending)) done();
    await ready();
    verify(change === 'station' ? 'abcdf' : 'abcd');
  }
}

async function check(browser, gui, helper = 'linux', legacy = false, lan = false, forceRemote = false) {
  const page = await browser.newPage({ acceptDownloads: true });
  const errors = [], sent = [], dir = path.join(__dirname, '../..', gui, 'Web');
  page.setDefaultTimeout(4500);
  page.on('pageerror', e => errors.push(e.message));
  const linux = helper === 'linux';
  const local = !forceRemote && (gui === 'Linux' ? linux : !linux);
  const endpoint = { connectionId: 'test-link', mode: local ? 'local' : 'remote', ip:'192.0.2.2', port:47890, paired:true };
  const network = { bridgeConfig:linux, mode:'tap', revision:'net-1', users:[],
    deviceId:linux ? 'br-qa' : null, deviceName:linux ? 'br-qa' : null,
    devices:linux ? [{ id:'br-qa', name:'br-qa', ports:['lan0'], addresses:[{ cidr:'192.0.2.2/24', managed:false }] }] : [] };
  const station = { id:'a', model:'MODEL', code:'AS-QA', description:'Prova', revision:'a-1', mode:'tap',
    state:'stopped', canImport:!legacy, canExport:!legacy, hasDisk:true, canReset:true, canStart:true };
  const project = { id:'p', name:'Progetto prova', kind:'archive', version:'6.1' };
  const projectTests = process.argv.includes('--project');
  const inventory = { platform:helper, network, tapManagement:!legacy, stationTransfer:!legacy,
    projects:[project], projectId:project.id, stations:[station, { ...station, id:'b', code:'AS-ALT', canReset:false, hasDisk:false,
      canExport:false }, { ...station, id:'c', code:'AS-QA-VM', state:'running', forceStop:true, canStart:false, tap:7 }],
    taps:[{ number:3, name:'ABTSimTAP03', revision:'tap-3', status:'free' },
      {number:7,name:'ABTSimTAP07',revision:'tap-7',status:'used',owner:'AS-QA-VM'},
      {number:8,name:'ABTSimTAP08',revision:'tap-8',status:'reserved',fixed:true,owner:'Altra AS'}],
    storage:{ path:'/srv/abt-sim/source', defaultPath:'/var/lib/abt-sim', revision:'dir-1',busy:false },
    models:[],image:{ available:true, configured:true, revision:'img-1' } };
  if (projectTests && !legacy) {
    inventory.pxcProfile = 'siemens';
    inventory.projectControl = {canPause:true,canStop:true,canResume:false,canRestart:true,
      canStart:false,canStartAll:true,startRevision:'s-1',stopped:0,rememberedIds:[],startableIds:['a','b'],
      revision:'p-1',remembered:0,operation:null,completed:0,total:0,failed:0,skipped:0,jobId:null};
    if (!linux) {
      Object.assign(network,{deviceId:'qa',deviceName:'Ethernet QA',devices:[{id:'qa',name:'Ethernet QA',up:true}]});
      inventory.stations[2].mode = 'npcap';
    }
    inventory.unofficialModels = ['PXG3.W100-2'];
    Object.assign(station,{model:'PXC7.E400L',description:'Ventilazione',profileMode:'default',profile:'siemens',canChangeProfile:true});
    Object.assign(inventory.stations[1],{model:'PXG3.W100-2',profileMode:'pxg3',profile:'pxg3',canChangeProfile:false});
    Object.assign(inventory.stations[2],{model:'PXC7.E400L',profileMode:'pxc',profile:'pxc',canChangeProfile:false});
  }
  station.mac = '02:aa:4b:05:6c:ed';
  const inferredSerial = '204B056CED', bacnetSerial = '2012345678';
  Object.assign(inventory.stations[2],{ip:'192.0.2.20',instance:71003,mac:'02:BB:01:02:03:04',serialNumber:bacnetSerial,pid:4321});
  const file = Buffer.from('archive-test');
  if (!legacy) inventory.qemu = {
    selected:'system', revision:'q-1', issue:null, busy:false,
    tuning:{pxcCache:true,pxcAffinity:false,pxg3Cache:false,pxg3Affinity:false,revision:'t-1'},
    options:[
      {id:'system',label:'APT · /usr/bin',version:'7.2.19',installed:true,available:true,removable:true},
      {id:'apt13',label:'Debian 13 · APT',version:'10.0',available:false,installable:true,removable:false},
      {id:'bad',label:'APT',version:null,installed:false,available:false,reason:'Macchina non supportata'}
    ]
  };
  if (finDurationTests) {
    inventory.unofficialModels = ['PXG3.W100-2'];
    Object.assign(inventory.qemu.tuning, {pxg3FinCache:false,finCacheAvailable:true,pxg3FinCacheMinutes:2});
    Object.assign(inventory.stations[2], {model:'PXG3.W100-2',profile:'pxg3',profileMode:'pxg3',canChangeTuning:true,
      tuning:{finCache:'on',defaultFinCache:false,finCacheAvailable:true,runningFinCache:true,
        finCacheMinutes:2,runningFinCacheMinutes:2}});
  }
  if (tuningTests && linux && !legacy) {
    inventory.unofficialModels = ['PXG3.W100-2'];
    const pxc = { cache:'default',affinity:'default',defaultCache:true,defaultAffinity:false,
      runningCache:null,runningAffinity:null };
    Object.assign(station,{model:'PXC7.E400L',canChangeTuning:true,tuning:pxc});
    Object.assign(inventory.stations[1],{model:'PXG3.W100-2',profile:'pxg3',profileMode:'pxg3',
      unofficial:true,state:'paused',canStart:false,canChangeTuning:true,
      tuning:{...pxc,defaultCache:false,runningCache:false,runningAffinity:false}});
    Object.assign(inventory.stations[2],{model:'PXC7.E400L',canChangeTuning:true,
      tuning:{...pxc,runningCache:true,runningAffinity:false}});
    inventory.stations.push({...station,id:'d',code:'AS-LOCKED',canChangeTuning:false,recovery:true});
  }
  if (!legacy) {
    inventory.autoStart = {enabled:false,count:0,busy:false,issue:null};
    // Il precedente Helper locale supportava già la casella, ma nessun intervallo.
    if (!local) inventory.autoStart.delaySeconds = 3;
  }
  let rejectAutoStart = false;
  let rejectQemu = false, qemuRevision = 1, tuningRevision = 1, nextRuntime;
  const pending = new Map();
  const mock = {reads:0,activeReads:0,peakReads:0};
  function hold(id) {
    let release;
    pending.set(id, new Promise(resolve => { release = resolve; }));
    return error => { pending.delete(id); release(error); };
  }
  let rejectExport = false;
  await page.addInitScript(() => {
    window.showSaveFilePicker = undefined;
    window.copied = [];
    Object.defineProperty(navigator,'clipboard',{value:{writeText:async text => { window.copied.push(text); }}});
  });
  await page.route('**/*', async route => {
    const req = route.request(), url = new URL(req.url());
    if (url.hostname !== 'gui.invalid') return route.abort();
    const res = data => route.fulfill({ json:{ ok:true, data } });
    if (req.method() === 'GET') {
      const file = url.pathname === '/' ? 'index.html' : url.pathname.slice(1);
      const shared = ['transfer.js','stationOps.js','stationInfo.js'].includes(file);
      if (!shared && !['index.html','app.js','drop.js','app.css'].includes(file)) return route.fulfill({status:404});
      const src = shared ? path.join(dir,'../../src/Web',file) : path.join(dir,file);
      let body = await fs.readFile(src,'utf8');
      if (lan && file === 'index.html') body = body.replace('<html ', '<html data-lan="true" ');
      return route.fulfill({body,contentType:file.endsWith('.html')?'text/html':file.endsWith('.css')?'text/css':'text/javascript'});
    }
    const headers = req.headers();
    if (url.pathname === '/runtime') {
      Object.assign(inventory.qemu,nextRuntime);
      return res({qemu:inventory.qemu});
    }
    const meta = headers['x-request'];
    const cmd = meta ? JSON.parse(decodeURIComponent(meta)) : req.postDataJSON();
    if (cmd.op === 'connectionInfo') return res(endpoint);
    if (cmd.op === 'status') {
      if (cmd.projectId && inventory.projects.some(p => p.id === cmd.projectId)) inventory.projectId = cmd.projectId;
      const snapshot = data => res(gui === 'Linux' ? {inventory:data, projects:data.projects, version:'test'} : data);
      if (burstTests) {
        mock.reads++;
        mock.peakReads = Math.max(mock.peakReads,++mock.activeReads);
        const reply = await pending.get('status');
        mock.activeReads--;
        if (reply === 'gui') return route.fulfill({status:409,json:{ok:false,error:gui === 'Linux'
          ? 'GUI occupata. Attendi il termine del comando.' : 'GUI occupata. Riprovare al termine del comando.'}});
        if (reply === 'timeout') return route.fulfill({status:408,json:{ok:false,error:'Tempo scaduto.'}});
        if (reply) {
          const error = reply === 'offline' ? {helperError:'Helper non raggiungibile.'} :
            reply === 'helper' ? {helperBusy:true,helperError:'Inventario temporaneamente indisponibile.'} :
            {helperError:linux ? 'Helper occupato. Riprovare.' : 'Helper occupato. Riprovare dopo l’aggiornamento.'};
          return snapshot({ ...error, projects:inventory.projects, projectId:inventory.projectId,
            stations:inventory.stations.map(({id,code,model})=>({id,code,model,state:'unknown',mode:'unknown',bacnet:'off'})),
            taps:[],models:[],network:null,storage:null,image:null });
        }
      }
      return snapshot(inventory);
    }
    sent.push({path:url.pathname,cmd,headers});
    if (projectTests && cmd.op === 'setStationProfile')
      Object.assign(station,{profileMode:cmd.mode,profile:cmd.mode === 'default' ? inventory.pxcProfile : cmd.mode});
    if (projectTests && cmd.op === 'pauseProject')
      Object.assign(inventory.projectControl,{operation:cmd.op,jobId:'pause-1',completed:1,total:2,remembered:1});
    if (projectTests && cmd.op === 'resumeProject')
      Object.assign(inventory.projectControl,{operation:null,jobId:'resume-2',message:'Ripresa completata.',
        remembered:0,canResume:false,canPause:true,canRestart:true});
    if (projectTests && cmd.op === 'stopProject') {
      Object.assign(inventory.stations[2],{state:'stopped',canStart:true});
      Object.assign(inventory.projectControl,{startRevision:'s-2',stopped:1,rememberedIds:['c'],canStart:true,
        startableIds:['a','b','c'],canStop:false,canPause:false,canRestart:false});
    }
    if (projectTests && cmd.op === 'startProject') {
      Object.assign(inventory.stations[1],{state:'stopped',canStart:true});
      if (!linux) inventory.stations[forceRemote ? 0 : 1].mode = 'npcap';
      Object.assign(inventory.stations[2],{state:'running',canStart:false});
      Object.assign(inventory.projectControl,{startRevision:'s-4',stopped:0,rememberedIds:[],canStart:false,
        startableIds:['a','b'],canStop:true,canPause:true,canRestart:true});
    }
    if (projectTests && cmd.op === 'startAllProject')
      Object.assign(inventory.projectControl,{operation:cmd.op,jobId:'start-1',completed:1,total:cmd.stationIds.length});
    if (cmd.op === 'autoStartSet') {
      if (rejectAutoStart) return route.fulfill({status:409,json:{ok:false,error:'Salvataggio non riuscito'}});
      if (cmd.mode === 'delay') {
        inventory.autoStart.delaySeconds = cmd.number;
        return res(null);
      }
      const enabled = cmd.mode === 'on';
      Object.assign(inventory.autoStart,{enabled,count:enabled ? 1 : 0});
      return res(null);
    }
    if (cmd.op === 'qemuTune') {
      const t = inventory.qemu.tuning;
      const duration = finDurationTests && cmd.mode === 'pxg3FinCacheMinutes';
      const valid = duration ? Number.isInteger(cmd.number) && cmd.number >= 1 && cmd.number <= 1440 :
        typeof t[cmd.mode] === 'boolean';
      if (rejectQemu || t.revision !== cmd.revision || !valid)
        return route.fulfill({status:409,json:{ok:false,error:'Revisione non valida'}});
      t[cmd.mode] = duration ? cmd.number : cmd.number === 1;
      if (duration) inventory.stations[2].tuning.finCacheMinutes = cmd.number;
      t.revision = 't-' + (++tuningRevision);
      return res(null);
    }
    if (cmd.op.startsWith('qemu')) {
      if (rejectQemu) return route.fulfill({status:409,json:{ok:false,error:'Versione non applicabile'}});
      const cfg = inventory.qemu;
      const item = cfg.options.find(item => item.id === cmd.deviceId);
      const install = cmd.op === 'qemuInstall';
      cfg.busy = true;
      if (install) await pending.get('install');
      cfg.busy = false;
      Object.assign(item,{installed:install,available:install,installable:!install,removable:install});
      cfg.selected = install ? item.id : null;
      cfg.revision = 'q-' + (++qemuRevision);
    }
    if (pending.has(cmd.stationId)) {
      const error = await pending.get(cmd.stationId);
      if (error) return route.fulfill({status:409,json:{ok:false,error}});
    }
    if (burstTests && ['start','stop','pause','restart','resume'].includes(cmd.op)) {
      const i = inventory.stations.findIndex(s => s.id === cmd.stationId);
      const vm = inventory.stations[i], tap = inventory.taps[i];
      const stop = cmd.op === 'stop', pause = cmd.op === 'pause';
      Object.assign(vm,{state:stop ? 'stopped' : pause ? 'paused' : 'running', canStart:stop,
        tap:stop ? null : tap.number, revision:vm.id + '-' + cmd.op});
      Object.assign(tap,{status:stop ? 'free' : pause ? 'paused' : 'used',owner:stop ? null : vm.code,revision:vm.revision});
      if (linux) network.revision += vm.id;
      if (cmd.stationId === mock.loseReply) return route.abort('failed');
    }
    if (cmd.op === 'setStationTuning') {
      const target = inventory.stations.find(s => s.id === cmd.stationId);
      if (!target?.canChangeTuning || cmd.revision !== target.revision || rejectQemu)
        return route.fulfill({status:409,json:{ok:false,error:'Revisione AS non valida'}});
      const [cache,affinity] = cmd.mode.split(',');
      Object.assign(target.tuning,{cache,affinity});
      target.revision += '+';
      return res(null);
    }
    if (cmd.stationId === 'a' && cmd.op === 'stop')
      Object.assign(station, { state:'stopped', canStart:true, bacnet:'off', serialNumber:null });
    if (url.pathname === '/station-export') {
      if (rejectExport) return route.fulfill({status:409,json:{ok:false,error:'Disco occupato'}});
      return route.fulfill({contentType:'application/octet-stream',body:file});
    }
    return res({revision:'ok'});
  });
  const get = css => page.locator(css);
  const op = (name, id='a') => get('[data-station="'+id+'"] [data-op="'+name+'"]');
  const confirm = get('#confirm');
  const transient = ['In avvio…','Arresto…','Sospensione…','Ripresa…','Riavvio…','Ripristino…',
    'Associazione…','Profilo…','Ottimizzazioni…','Importazione…','Esportazione…','In attesa…','Verifica…','In corso…'];
  const checkTip = async (trigger,tip,title) => {
    await trigger.hover();
    await tip.waitFor();
    assert.equal(await tip.getAttribute('role'),'tooltip');
    assert.equal(await trigger.getAttribute('aria-describedby'),await tip.getAttribute('id'));
    assert.match(await tip.innerText(),title);
    const clipped = await tip.evaluate(node => {
      const rect = node.getBoundingClientRect();
      const {left,right,top,bottom} = rect;
      if (node.scrollWidth > node.clientWidth + 1) return {rect,width:node.scrollWidth,client:node.clientWidth};
      if (node.scrollHeight > node.clientHeight + 1 && !/auto|scroll/.test(getComputedStyle(node).overflowY))
        return {rect,height:node.scrollHeight,client:node.clientHeight};
      const saved = node.style.pointerEvents;
      try {
        node.style.pointerEvents = 'auto';
        for (const x of [left+6,right-6]) for (const y of [top+6,bottom-6]) {
          const hit = document.elementFromPoint(x,y);
          if (!node.contains(hit)) return {rect,x,y,hit:hit?.outerHTML.slice(0,150)};
        }
        return null;
      } finally { node.style.pointerEvents = saved; }
    });
    assert.equal(clipped,null,'Tooltip tagliato a ' + page.viewportSize().width + ' px');
    await page.mouse.move(0,0);
    await tip.waitFor({state:'hidden'});
    await trigger.focus();
    await tip.waitFor();
    await page.keyboard.press('Escape');
    await tip.waitFor({state:'hidden'});
    assert.ok(await trigger.evaluate(node => node === document.activeElement));
  };
  const serial = get('[data-station=a] .station-serial b');
  const checkStationInfo = async () => {
    const ref = get('[data-station=c] .station-ref'), code = ref.locator('.station-code');
    const icon = code.locator('.info'), tip = ref.locator('.net-tip');
    const panel = get('.station-popover[role=dialog]'), fields = panel.locator('.station-field');
    const current = fields.filter({hasText:'IP attuale'});
    const pid = fields.filter({hasText:'PID QEMU'});
    await code.hover();
    await tip.waitFor();
    assert.match(await tip.innerText(),/PID QEMU\s*4321/);
    await icon.click();
    await panel.waitFor();
    assert.ok(await tip.isHidden());
    assert.ok(await current.locator('.copy-field').isDisabled());
    const missing = await current.locator('b').textContent();
    await panel.locator('.copy-all').click();
    const ip = '192.0.2.21';
    inventory.stations[2].currentIp = ip;
    const value = current.locator('b').filter({hasText:ip});
    await value.waitFor({timeout:8500});
    await value.selectText();
    assert.equal(await page.evaluate(() => getSelection().toString()),ip);
    await current.locator('.copy-field').click();
    await pid.locator('.copy-field').click();
    await panel.locator('.copy-all').click();
    const lines = ['AS-QA-VM','IP di progetto\t192.0.2.20','IP attuale\t'+ip,'Device Instance\t71003',
      'Seriale\t'+bacnetSerial,'MAC della VM\t02:BB:01:02:03:04','PID QEMU\t4321'];
    const all = lines.join('\n');
    assert.deepEqual(await page.evaluate(() => window.copied),[all.replace(ip,missing),ip,'4321',all]);
    await icon.click();
    await panel.waitFor({state:'hidden'});
    for (const dismiss of [() => page.keyboard.press('Escape'),() => page.mouse.click(1,1)]) {
      await code.press('Enter');
      await panel.waitFor();
      await dismiss();
      await panel.waitFor({state:'hidden'});
    }
    if (local && !legacy) {
      const size = page.viewportSize();
      await page.setViewportSize({width:360,height:800});
      await icon.click();
      await panel.waitFor();
      const box = await panel.boundingBox();
      assert.ok(box.x >= 0 && box.y >= 0 && box.x + box.width <= 360 && box.y + box.height <= 800);
      await panel.locator('.popover-close').click();
      await panel.waitFor({state:'hidden'});
      await page.setViewportSize(size);
    }
    await get('#station-filter').fill('alt');
    await get('[data-station=b] .station-code').press('Enter');
    await panel.waitFor();
    assert.equal(await pid.locator('b').textContent(),'—');
    assert.ok(await pid.locator('.copy-field').isDisabled());
    await page.keyboard.press('Escape');
  };
  const checkInferredSerial = async () => {
    await get('[data-station=a] .station-code').hover();
    await serial.waitFor({state:'visible'});
    assert.equal(await serial.textContent(), inferredSerial);
  };
  const ready = async () => {
    await get('#asm-helper[data-mode="up"]').waitFor();
    await get('#station-list [data-station="a"]').waitFor({state:'attached'});
    await get('#refresh:enabled').waitFor({state:'attached'});
    await get('[data-station][aria-busy=true]').first().waitFor({state:'detached'});
  };
  const verify = async (name, api='/api') => {
    await ready();
    const last = sent.at(-1);
    assert.ok(last);
    assert.equal(last.cmd.op, name);
    assert.equal(last.path, api);
    assert.equal(last.cmd.connectionId, endpoint.connectionId);
    if (gui === 'Linux') assert.equal(last.headers['x-abt'],'1');
    else if (!lan) assert.equal(last.headers.authorization, 'Bearer synthetic');
    return last;
  };
  // Il gestore "close" del dialogo può partire dopo il completamento del clic.
  // Aspetta la risposta al nuovo comando prima di controllare che la GUI sia pronta.
  const confirmAndVerify = async (name, api='/api') => {
    const before = sent.length;
    await Promise.all([
      page.waitForResponse(response => {
        const request = response.request();
        if (request.method() !== 'POST' || new URL(response.url()).pathname !== api) return false;
        const meta = request.headers()['x-request'];
        const cmd = meta ? JSON.parse(decodeURIComponent(meta)) : request.postDataJSON();
        return cmd.op === name;
      }),
      confirm.click()
    ]);
    const result = await verify(name,api);
    assert.equal(sent.length,before + 1);
    return result;
  };
  const pick = async (id='a', name='input.abtsim') => {
    const [chooser] = await Promise.all([page.waitForEvent('filechooser'), op('import',id).click()]);
    await chooser.setFiles({ name, mimeType:'application/octet-stream', buffer:file });
  };
  const checkTuning = async () => {
    const panel = get('#qemu-tuning'), note = get('#pxg3-affinity-note');
    const settings = { 'pxc-cache':'pxcCache', 'pxc-affinity':'pxcAffinity',
      'pxg3-cache':'pxg3Cache', 'pxg3-affinity':'pxg3Affinity' };
    const cfg = inventory.qemu.tuning, size = page.viewportSize();
    const checkValues = async () => {
      for (const [id,mode] of Object.entries(settings)) {
        assert.equal(await get('#'+id).isChecked(), cfg[mode] === true);
        assert.equal(await get('#'+id).isEnabled(), typeof cfg[mode] === 'boolean');
      }
    };
    await panel.waitFor();
    await checkValues();
    assert.ok(await note.isHidden());
    for (const width of [320,480,768,1280]) {
      await page.setViewportSize({width,height:820});
      assert.ok(await panel.evaluate(n => n.scrollWidth <= n.clientWidth));
    }
    await page.setViewportSize(size);
    for (const id of Object.keys(settings).concat(Object.keys(settings).reverse())) {
      const mode = settings[id], revision = cfg.revision, number = Number(!cfg[mode]);
      await get('#'+id).click();
      assert.deepEqual((await verify('qemuTune')).cmd,
        {op:'qemuTune',mode,number,revision,connectionId:endpoint.connectionId});
      await checkValues();
    }
    rejectQemu = true;
    await get('#pxg3-affinity').click();
    await get('#message').filter({hasText:'Revisione non valida'}).waitFor();
    await ready();
    await checkValues();
    rejectQemu = false;
    // L’Helper 0.1.27 espone le altre tre opzioni, ma non l’affinità dei PXG3.
    const count = sent.length;
    delete cfg.pxg3Affinity;
    await note.waitFor({timeout:8500});
    await checkValues();
    assert.equal(sent.length,count);
    cfg.pxg3Affinity = false;
    await note.waitFor({state:'hidden',timeout:8500});
    await checkValues();
    sent.length = 0;
  };
  const checkStationTuning = async () => {
    const trigger = id => get('[data-station-tuning="' + id + '"]');
    const dialog = get('#station-tuning'), cache = get('#station-cache'), affinity = get('#station-affinity');
    const save = get('#station-tuning-save'), cancel = get('#station-tuning-cancel');
    const open = async (id,cacheMode,affinityMode) => {
      await trigger(id).click();
      await dialog.waitFor();
      assert.ok(await save.isDisabled());
      assert.equal(await cache.inputValue(),cacheMode);
      assert.equal(await affinity.inputValue(),affinityMode);
    };
    const apply = async (id,cacheMode,affinityMode) => {
      const revision = inventory.stations.find(s => s.id === id).revision, count = sent.length;
      await cache.selectOption(cacheMode);
      await affinity.selectOption(affinityMode);
      await Promise.all([page.waitForResponse(r => r.request().method()==='POST' &&
        r.request().postDataJSON()?.op === 'setStationTuning'), save.click()]);
      await dialog.waitFor({state:'hidden'});
      assert.deepEqual((await verify('setStationTuning')).cmd,{op:'setStationTuning',projectId:'p',stationId:id,
        mode:cacheMode+','+affinityMode,revision,connectionId:endpoint.connectionId});
      assert.equal(sent.length,count+1);
    };
    if (legacy || !linux) {
      assert.ok(await get('#station-tuning-heading').isHidden());
      assert.equal(await get('[data-station-tuning]:enabled').count(),0);
      return;
    }
    const defaults = {...inventory.qemu.tuning};
    assert.ok(await trigger('d').isDisabled());
    await open('a','default','default');
    if (local && !lan) {
      const size = page.viewportSize();
      for (const width of [320,480,768,1280,1500,1920]) {
        await page.setViewportSize({width,height:820});
        assert.ok(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1),'Dialogo tagliato a '+width);
        assert.ok(await page.evaluate(() => [...document.querySelectorAll('#station-table .row')].every(
          el => el.scrollWidth <= el.clientWidth + 1)),'Riga tagliata a '+width);
      }
      await page.setViewportSize(size);
    }
    for (const select of [cache,affinity])
      assert.deepEqual(await select.locator('option').evaluateAll(nodes => nodes.map(n=>n.value).sort()),['default','off','on']);
    assert.match(await cache.locator('option:checked').innerText(),/\battiva\b/i);
    assert.match(await affinity.locator('option:checked').innerText(),/disattiva/i);
    await cache.selectOption('off');
    await cancel.click();
    assert.equal(sent.length,0);
    await open('a','default','default');
    // Una revisione ricevuta durante la modifica invalida la bozza.
    await cache.selectOption('off');
    station.revision += '+';
    await dialog.waitFor({state:'hidden',timeout:8500});
    assert.equal(sent.length,0);
    await open('a','default','default');
    // Un salvataggio in corso deve bloccare soltanto la riga coinvolta.
    const release = hold('a');
    const saved = apply('a','off','default');
    try {
      await get('[data-station=a][aria-busy=true]').waitFor();
      assert.ok(await trigger('a').isDisabled());
      assert.ok(await trigger('b').isEnabled());
    } finally {
      release();
      await saved;
    }
    await open('b','default','default');
    assert.match(await cache.locator('option:checked').innerText(),/disattiva/i);
    await apply('b','default','on');
    await open('c','default','default');
    await apply('c','off','on');
    await open('c','off','on');
    assert.ok(await get('#station-tuning-current').isVisible());
    assert.deepEqual([inventory.stations[2].tuning.runningCache,inventory.stations[2].tuning.runningAffinity],[true,false]);
    await apply('c','default','default');
    await open('c','default','default');
    await page.keyboard.press('Escape');
    await open('b','default','on');
    await cancel.click();
    await open('a','off','default');
    rejectQemu = true;
    await apply('a','on','on');
    rejectQemu = false;
    await get('[data-station=a] .reason').filter({hasText:'Revisione AS non valida'}).waitFor();
    await open('a','off','default');
    await apply('a','default','default');
    assert.deepEqual(inventory.qemu.tuning,defaults);
    sent.length = 0;
  };
  try {
    if (burstTests) {
      await checkBurst({page,get,op,ready,hold,sent,inventory,endpoint,station,mock});
      assert.deepEqual(errors,[]);
      console.log('OK avvii ravvicinati',gui,helper,local ? 'locale' : 'remoto');
      return;
    }
    if (local && !legacy && !projectTests && !tuningTests) for (const state of ['paused','fault','unknown'])
      inventory.stations.push({...station,id:state,code:'AS-'+state,state});
    await page.goto('https://gui.invalid/#synthetic');
    await ready();
    if (finDurationTests) {
      const tab = get(linux ? '#qemu-tab' : '[data-view=keys]');
      await tab.click();
      const field = get('#pxg3-fin-minutes'), apply = get('#fin-duration-apply');
      await field.waitFor();
      assert.equal(await field.inputValue(),'2');
      assert.ok(await apply.isDisabled());
      assert.ok(!await get('#pxg3-fin-cache').isChecked());
      for (const width of [390,768,1280]) {
        await page.setViewportSize({width,height:800});
        assert.ok(await get('#qemu-tuning').evaluate(node => node.scrollWidth <= node.clientWidth + 1));
      }
      for (const invalid of ['','0','1.5','1441']) {
        await field.fill(invalid);
        assert.ok(await apply.isDisabled());
        assert.ok(await get('#fin-duration-range').isVisible());
      }
      assert.equal(sent.length,0);
      for (const [i,value] of [1,1440,30].entries()) {
        await field.fill(String(value));
        if (!i) {
          // Un aggiornamento dello stato mentre si digita deve conservare la bozza.
          const t = inventory.qemu.tuning;
          t.pxg3FinCache = true;
          await get('#pxg3-fin-cache:checked').waitFor({timeout:8500});
          assert.equal(await field.inputValue(),String(value));
          await field.press('Enter');
        } else await apply.click();
        await page.waitForFunction(() => !document.querySelector('#pxg3-fin-minutes').disabled &&
          document.querySelector('#fin-duration-apply').disabled);
        assert.equal(sent.length,i+1);
        const {op,mode,number,revision} = sent[i].cmd;
        assert.deepEqual([op,mode,number,revision],['qemuTune','pxg3FinCacheMinutes',value,'t-'+(i+1)]);
        assert.equal(await field.inputValue(),String(value));
      }
      await get('[data-view=stations]').click();
      const row = get('[data-station=c]');
      const pendingText = linux ? await row.locator('[data-station-tuning]').getAttribute('title') : await row.innerText();
      assert.match(pendingText,/2 min/);
      assert.match(pendingText,/30 min/);
      await tab.click();
      delete inventory.qemu.tuning.pxg3FinCacheMinutes;
      await field.waitFor({state:'hidden',timeout:8500});
      assert.ok(await get('#pxg3-fin-cache').isVisible());
      assert.deepEqual(errors,[]);
      console.log('OK FIN duration',gui);
      return;
    }
    if (tuningTests) {
      await checkStationTuning();
      if (local && !legacy) {
        await get('#qemu-tab').click();
        await checkTuning();
      } else {
        assert.ok(await get('#qemu-tab').isHidden());
        assert.ok(await get('#qemu-tuning').isHidden());
      }
      assert.deepEqual(errors,[]);
      console.log('OK tuning',helper,legacy ? 'legacy' : !local ? 'remote' : lan ? 'LAN' : 'local');
      return;
    }
    if (projectTests) {
      const menu = get('[data-profile=a]'), toggle = get('#project-pause');
      if (legacy) {
        assert.ok(await menu.isDisabled());
        assert.ok(await get('#project-controls').isHidden());
      } else {
        const ctl = inventory.projectControl;
        const filter = get('#station-filter');
        const click = async (target, name) => {
          await Promise.all([page.waitForResponse(r => r.request().method()==='POST' &&
            r.request().postDataJSON()?.op === name), target.click()]);
          return (await verify(name)).cmd;
        };
        assert.equal(await menu.inputValue(),'default');
        assert.equal(await menu.locator('option:checked').innerText(),'Predefinito · Siemens');
        inventory.pxcProfile = station.profile = 'pxc';
        await menu.locator('option:checked').filter({hasText:'Predefinito · Unofficial Pack PXC'})
          .waitFor({state:'attached',timeout:8500});
        assert.equal(await menu.inputValue(),'default');
        assert.deepEqual(await menu.locator('option').allTextContents(),
          ['Predefinito · Unofficial Pack PXC','Siemens','Unofficial Pack PXC']);
        assert.ok(await get('[data-profile=b]').isDisabled());
        assert.match(await get('[data-profile=b] option:checked').innerText(),/PXG3/);
        assert.ok(await get('[data-profile=c]').isDisabled());
        assert.equal(await get('[data-profile=c] option:checked').innerText(),'Unofficial Pack PXC');
        if (local) {
          const previous = page.viewportSize();
          for (const width of [320,390,600,768,860,930,1024,1130,1245,1280,1380,1440,1540,1920]) {
            await page.setViewportSize({width,height:900});
            const fits = await menu.evaluate(el => {
              const sample = el.cloneNode(true);
              sample.style.cssText = 'position:fixed;visibility:hidden;width:auto;max-width:none';
              el.after(sample);
              const fits = el.offsetWidth >= sample.offsetWidth;
              sample.remove();
              return fits;
            });
            assert.ok(fits,gui+' profilo troncato a '+width);
            const clipped = await page.evaluate(() => [...document.querySelectorAll(
              'body, main, .view-tools, #station-filter-tools, #project-controls, #station-table .row, .commands button'
            )].filter(el=>el.scrollWidth>el.clientWidth+1).map(el=>el.id||el.className||el.tagName));
            assert.deepEqual(clipped,[],gui+' overflow '+width+' '+clipped);
            if (width === 320) {
              await get('#project-options').click();
              const popup = await get('#project-menu').boundingBox();
              assert.ok(popup.x >= 0 && popup.x + popup.width <= width);
              await get('[data-project-op=startAllProject]').click();
              assert.equal(await get('#project-selection input:checked').count(),2);
              assert.ok(await get('#confirmation').evaluate(node => node.scrollWidth <= node.clientWidth + 1));
              await page.keyboard.press('Escape');
            }
          }
          await page.setViewportSize(previous);
        }
        inventory.pxcProfile = station.profile = 'siemens';
        for (const choice of ['pxc','siemens','default']) {
          await menu.selectOption(choice);
          await page.waitForFunction(value=>document.querySelector('[data-profile=a]:enabled')?.value === value,choice);
          const {cmd} = await verify('setStationProfile');
          assert.deepEqual(cmd,{op:'setStationProfile',projectId:'p',stationId:'a',mode:choice,
            revision:'a-1',connectionId:endpoint.connectionId});
        }
        station.canChangeProfile = false;
        await get('[data-profile=a]:disabled').waitFor({timeout:8500});
        assert.equal(await menu.locator('option:checked').innerText(),'Siemens');

        await filter.fill('ventilazione');
        assert.equal(await get('[data-station]').count(),1);
        assert.deepEqual(await click(toggle,'pauseProject'),{op:'pauseProject',projectId:'p',revision:'p-1',connectionId:endpoint.connectionId});
        await get('#project-progress').filter({hasText:'Pausa 1/2'}).waitFor();
        assert.equal(await get('#project-controls button:enabled').count(),0);
        assert.ok(await filter.isEnabled());
        Object.assign(ctl,{operation:null,canPause:false,canResume:true,canRestart:false,revision:'p-2',completed:2,remembered:2});
        await get('#project-pause:enabled').filter({hasText:'Riprendi'}).waitFor({timeout:8500});
        assert.deepEqual(await click(toggle,'resumeProject'),{op:'resumeProject',projectId:'p',revision:'p-2',connectionId:endpoint.connectionId});
        await get('#message').filter({hasText:'Ripresa completata.'}).waitFor();
        const count = sent.length;
        await get('[data-project-op=stopProject]').click();
        await confirm.waitFor();
        ctl.revision = 'p-3';
        await page.waitForSelector('#confirmation[open]',{state:'detached',timeout:8500});
        assert.equal(sent.length,count);
        for (const name of ['restartProject','stopProject']) {
          await get('[data-project-op='+name+']').click();
          await confirm.waitFor();
          assert.match(await get('#confirm-target').innerText(),/Progetto prova/);
          assert.match(await get('#confirm-body').innerText(),/nascoste dal filtro/);
          const {cmd} = await confirmAndVerify(name);
          assert.deepEqual(cmd,{op:name,projectId:'p',revision:'p-3',connectionId:endpoint.connectionId});
        }

        const primary = get('#project-primary'), options = get('#project-options');
        const all = get('[data-project-op=startAllProject]'), list = get('#project-selection');
        const checks = list.locator('input:checked');
        const before = sent.length;
        await get('#project-primary:enabled').filter({hasText:'Avvia'}).waitFor();
        await options.press('ArrowDown');
        assert.ok(await all.evaluate(button => button === document.activeElement));
        assert.ok(await get('#project-stop').isHidden());
        await page.keyboard.press('Escape');
        assert.equal(await options.getAttribute('aria-expanded'),'false');
        assert.ok(await options.evaluate(button => button === document.activeElement));
        await options.click();
        await all.click();
        assert.match(await get('#confirm-body').innerText(),/nascoste dal filtro/);
        assert.match(await get('#confirm-target').innerText(),/Progetto prova/);
        assert.equal(await get('[data-station]').count(),1);
        assert.equal(await checks.count(),3);
        assert.match(await list.innerText(),/AS-QA.*Ventilazione/);
        assert.match(await list.innerText(),/AS-ALT/);
        assert.match(await list.innerText(),/AS-QA-VM/);
        if (!linux) {
          assert.match(await get('#confirm-body').innerText(),/Npcap.*Ethernet QA.*isolata/);
          assert.match(await list.innerText(),/192\.0\.2\.20.*71003/);
        }
        await list.locator('input[value=c]').uncheck();
        assert.doesNotMatch(await get('#confirm-body').innerText(),/Npcap/);
        await list.locator('input[value=b]').uncheck();
        await list.locator('input[value=a]').uncheck();
        assert.ok(await confirm.isDisabled());
        // Cambia solo la revisione di avvio. Il dialogo deve chiudersi senza inviare il comando.
        await list.locator('input[value=b]').check();
        ctl.startRevision = 's-3';
        Object.assign(inventory.stations[1],{state:'running',canStart:false});
        Object.assign(ctl,{canStop:true,startableIds:['a','c']});
        await get('#confirmation').waitFor({state:'hidden',timeout:8500});
        assert.equal(sent.length,before);

        await options.click();
        await get('#project-stop').click();
        assert.equal(await confirm.innerText(),'Ferma');
        assert.ok(await list.isHidden());
        await page.keyboard.press('Escape');
        assert.equal(sent.length,before);

        await options.click();
        await all.click();
        assert.equal(await checks.count(),2);
        await list.locator('input[value=c]').uncheck();
        await page.keyboard.press('Escape');
        assert.equal(sent.length,before);
        const expected = {op:'startProject',projectId:'p',revision:'s-3',connectionId:endpoint.connectionId};
        if (linux) assert.deepEqual(await click(primary,'startProject'),expected);
        else {
          await primary.click();
          assert.match(await get('#confirm-body').innerText(),/Npcap.*Ethernet QA/);
          assert.match(await list.innerText(),/AS-QA-VM/);
          assert.doesNotMatch(await list.innerText(),/Ventilazione|AS-ALT/);
          assert.equal(await checks.count(),0);
          assert.deepEqual((await confirmAndVerify('startProject')).cmd,{...expected,force:true});
        }

        await get('#project-primary:enabled').filter({hasText:'Ferma'}).waitFor();
        await options.click();
        await all.click();
        assert.equal(await checks.count(),2);
        assert.doesNotMatch(await list.innerText(),/AS-QA-VM/);
        await list.locator('input[value=a]').uncheck();
        const npcap = !linux && !forceRemote;
        assert.equal((await get('#confirm-body').innerText()).includes('Npcap'),npcap);
        assert.deepEqual((await confirmAndVerify('startAllProject')).cmd,
          {op:'startAllProject',projectId:'p',revision:'s-4',stationIds:['b'],connectionId:endpoint.connectionId,
            ...(npcap ? {force:true} : {})});
        await get('#project-progress').filter({hasText:'Avvio 1/1'}).waitFor();
        assert.equal(await get('#project-controls button:enabled').count(),0);
      }
      assert.deepEqual(errors,[]);
      console.log('OK progetti',gui,helper,legacy ? 'legacy' : forceRemote ? 'remote' : lan ? 'LAN' : 'standard');
      return;
    }
    await get('#asm-helper').click();
    const auto = get('#auto-start-enabled'), status = get('#auto-start-status');
    const delay = get('#auto-start-delay'), apply = get('#auto-start-apply');
    assert.equal(await auto.isVisible(),!legacy);
    assert.equal(await auto.isDisabled(),legacy);
    assert.equal(await delay.isVisible(),!local && !legacy);
    if (!legacy) {
      assert.equal(await auto.isChecked(),false);
      assert.equal(await get('#auto-start-login').isVisible(),!linux);
      await get('#helper-mode').selectOption(local ? 'remote' : 'local');
      assert.ok(await auto.isHidden() && await auto.isDisabled() && await delay.isHidden());
      await get('#helper-mode').selectOption(endpoint.mode);
      if (local) {
        inventory.storage.busy = true; // Un disco in uso non blocca la preferenza.
        inventory.autoStart.delaySeconds = 3;
        await get('#refresh').click();
        await get('#storage-busy').waitFor();
      }
      assert.equal(await delay.inputValue(),'3');
      assert.ok(await apply.isDisabled());
      for (const invalid of ['', '-1','301','1.5']) {
        await delay.fill(invalid);
        assert.ok(await apply.isDisabled() && await get('#auto-start-range').isVisible());
        await delay.press('Enter');
      }
      assert.equal(sent.length,0);
      await delay.fill('0');
      await delay.press('Enter');
      assert.deepEqual((await verify('autoStartSet')).cmd,
        {op:'autoStartSet',mode:'delay',number:0,connectionId:endpoint.connectionId});
      assert.ok(!await auto.isChecked() && await apply.isDisabled());
      await auto.click();
      assert.deepEqual((await verify('autoStartSet')).cmd,{op:'autoStartSet',mode:'on',connectionId:endpoint.connectionId});
      assert.equal(await status.textContent(),'1 AS memorizzata');
      await delay.fill('300');
      // Durante i poll un secondo client modifica l’intervallo mentre c’è una bozza.
      Object.assign(inventory.autoStart,{busy:true,count:2,issue:'Errore AS <test>',delaySeconds:8});
      await get('#auto-start-issue').filter({hasText:'Errore AS <test>'}).waitFor({timeout:8500});
      assert.equal(await delay.inputValue(),'300');
      assert.match(await status.textContent(),/2 AS memorizzate.*Riavvio in corso/);
      assert.ok(await auto.isEnabled() && await auto.isChecked());
      const size = page.viewportSize();
      await page.setViewportSize({width:360,height:800});
      assert.ok(await get('#auto-start').evaluate(node => node.scrollWidth <= node.clientWidth));
      await page.setViewportSize(size);
      rejectAutoStart = true;
      await apply.click();
      await verify('autoStartSet');
      assert.match(await get('#message').textContent(),/Salvataggio non riuscito/);
      assert.equal(await delay.inputValue(),'300');
      assert.ok(await apply.isEnabled());
      rejectAutoStart = false;
      await apply.click();
      assert.deepEqual((await verify('autoStartSet')).cmd,
        {op:'autoStartSet',mode:'delay',number:300,connectionId:endpoint.connectionId});
      assert.ok(await auto.isChecked() && await apply.isDisabled());
      rejectAutoStart = true;
      await auto.click();
      await verify('autoStartSet');
      assert.ok(await auto.isChecked());
      assert.match(await get('#message').textContent(),/Salvataggio non riuscito/);
      rejectAutoStart = false;
      inventory.storage.busy = false;
      await auto.click();
      assert.deepEqual((await verify('autoStartSet')).cmd,{op:'autoStartSet',mode:'off',connectionId:endpoint.connectionId});
      assert.equal(await auto.isChecked(),false);
      assert.ok(await auto.isDisabled());
      assert.match(await status.textContent(),/Annullamento/);
      Object.assign(inventory.autoStart,{busy:false,issue:null,delaySeconds:19});
      await get('#auto-start-issue').waitFor({state:'hidden',timeout:8500});
      assert.ok(await auto.isEnabled() && !await auto.isChecked());
      assert.equal(await delay.inputValue(),'19');
      await delay.fill('22');
      endpoint.connectionId = 'test-link-2';
      inventory.autoStart.delaySeconds = 12;
      await get('#refresh').click();
      await page.waitForFunction(() => document.getElementById('auto-start-delay').value === '12');
      assert.ok(await apply.isDisabled());
      assert.equal(sent.length,6);
      sent.length = 0;
    }
    await get('#asm-helper').click();
    if (local && !legacy) {
      // Lo scroll chiude i tooltip. Tieni visibili insieme tutte le righe del campione.
      const size = page.viewportSize();
      await page.setViewportSize({width:1440,height:1100});
      const states = get('[data-station]:not([data-station=b]) .vm-ref .state');
      for (const colorScheme of ['dark','light']) {
        await page.emulateMedia({colorScheme});
        await page.mouse.move(0,0);
        const colors = await states.evaluateAll(nodes => nodes.map(n => [n.innerText,getComputedStyle(n).color]));
        assert.equal(colors.length,5);
        const yellow = colors.find(([label]) => label === 'In pausa')[1];
        const legend = colors.concat(transient.map(label => [label,yellow]));
        for (const [i,trigger] of (await states.all()).entries()) {
          await trigger.hover();
          const tip = trigger.locator('..').locator('.vm-detail');
          await tip.waitFor();
          assert.equal(await trigger.evaluate(n => getComputedStyle(n).color),colors[i][1]);
          assert.deepEqual(await tip.locator(':scope > div > strong').evaluateAll(nodes =>
            nodes.map(n => [n.innerText,getComputedStyle(n).color])),legend);
          const text = await tip.locator(':scope > div').evaluateAll(nodes => nodes.map(n => getComputedStyle(n).color));
          assert.equal(new Set(text).size,1);
          assert.ok([colors[0][1],await tip.evaluate(n => getComputedStyle(n).color)].includes(text[0]));
        }
      }
      inventory.stations.splice(3);
      await get('[data-station=unknown]').waitFor({state:'detached',timeout:8500});
      await page.setViewportSize(size);
    }
    await get('#station-filter').fill('alt');
    assert.equal(await get('[data-station]').count(),1);
    const row = get('[data-station=b]'), initial = page.viewportSize();
    const vmTip = () => checkTip(row.locator('.vm-ref .state'),row.locator('.vm-ref .vm-detail'),
      /VM QEMU.+Ferma.+In esecuzione.+In pausa.+Anomalia.+Da verificare.+/s);
    await vmTip();
    await checkTip(row.locator('.bacnet-light'),row.locator('.bacnet-tip'),/BACnet/);
    assert.equal(await row.locator('.bacnet-tip > *').count(),2);
    assert.doesNotMatch(await row.locator('.bacnet-tip').textContent(),/QEMU|La spia indica se la AS risponde/i);
    if (local && !legacy) {
      await page.setViewportSize({width:360,height:800});
      await vmTip();
      await page.setViewportSize(initial);
    }
    await get('#station-filter').fill('qa-vm');
    await checkStationInfo();
    await get('#station-filter').fill('');
    const qemuTab = get('[data-view=qemu]');
    if (gui === 'Linux' && local && !legacy) {
      const current = get('#qemu-installed');
      const install = get('[data-qemu-id=apt13] [data-qemu-op=qemuInstall]');
      const remove = get('[data-qemu-op=qemuRemove]');
      const checkCommand = async (op, deviceId, revision) =>
        assert.deepEqual((await verify(op)).cmd,{op,deviceId,revision,connectionId:endpoint.connectionId});
      await qemuTab.click();
      await checkTuning();
      assert.match(await current.textContent(),/7\.2\.19.*\/usr\/bin.*Attiva/);
      assert.match(await get('[data-qemu-id=bad]').textContent(),/Macchina non supportata/);
      assert.equal(await get('[data-qemu-id=bad] button').count(),0);
      assert.equal(await install.count(),0);
      assert.ok(await remove.isDisabled()); // AS in esecuzione
      for (const width of [360,765,1280]) {
        await page.setViewportSize({width,height:820});
        assert.ok(await get('#qemu').evaluate(node => node.scrollWidth <= node.clientWidth));
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      }
      const running = inventory.stations[2];
      inventory.stations[2] = {...running,state:'stopped',forceStop:false};
      await remove.click({timeout:8500});
      assert.match(await get('#confirm-body').textContent(),/rimosso qemu-system-arm.*dipendenze condivise/);
      await page.keyboard.press('Escape');
      assert.equal(sent.length,0);
      await remove.click();
      await confirm.click();
      await install.waitFor();
      await checkCommand('qemuRemove','system','q-1');
      inventory.qemu.busy = true;
      inventory.qemu.issue = 'Operazione in corso';
      await get('#qemu-issue').filter({hasText:inventory.qemu.issue}).waitFor({timeout:8500});
      assert.equal(await get('[data-tuning]:enabled').count(),0);
      assert.ok(await install.isDisabled());
      assert.ok(await op('start').isDisabled());
      inventory.qemu.busy = false;
      inventory.qemu.issue = null;
      await install.click({timeout:8500});
      assert.match(await get('#confirm-body').textContent(),/installerà/);
      const installed = hold('install');
      await confirm.click();
      await get('#qemu-progress').filter({hasText:'installazione'}).waitFor();
      assert.ok(await install.isDisabled());
      await get('[data-view=stations]').click();
      assert.ok(await op('start').isDisabled());
      await get('#station-filter').fill('alt');
      assert.ok(await op('start','b').isDisabled());
      await get('#station-filter').fill('');
      inventory.stations[2].bacnet = 'off';
      await get('[data-station=c] [data-bacnet=off]').waitFor({timeout:8500});
      await qemuTab.click();
      installed();
      await remove.waitFor();
      await checkCommand('qemuInstall','apt13','q-2');
      assert.match(await current.textContent(),/10\.0.*Attiva/);
      assert.equal(await get('[data-qemu-op=qemuInstall]').count(),0);

      // L'importazione dell'ambiente Windows è indipendente da QEMU.
      const upload = async (packageVersion,recommendedId) => {
        await get('[data-view=keys]').click();
        nextRuntime = {packageVersion,recommendedId};
        page.once('dialog', d => d.accept());
        const [picker] = await Promise.all([page.waitForEvent('filechooser'), get('[data-op=deployRuntime]').click()]);
        const received = page.waitForResponse(r => r.url().endsWith('/runtime'));
        await picker.setFiles({ name:'base.abtruntime',mimeType:'application/octet-stream',buffer:file });
        await received;
        await ready();
      };
      await upload('7.2.19','system');
      assert.ok(await get('#confirmation').isHidden());
      inventory.qemu.selected = null;
      const apt = inventory.qemu.options.find(item => item.id === 'apt13');
      apt.available = false;
      await upload('7.2.19','system');
      assert.ok(await get('#confirmation').isHidden()); // installata, ma incompatibile
      await qemuTab.click();
      assert.match(await current.textContent(),/Non compatibile/);
      await remove.click();
      await confirm.click();
      await install.waitFor();
      await checkCommand('qemuRemove','apt13','q-3');
      await upload('10.3.0','apt13');
      await confirm.waitFor();
      assert.match(await get('#confirm-body').textContent(),/10\.3\.0.*più vicina.*10\.0/);
      assert.equal(await get('#confirm-cancel').textContent(),'Solo VM');
      assert.ok(await get('#confirm-cancel').evaluate(node => node === document.activeElement));
      const n = sent.length;
      await page.keyboard.press('Enter');
      await get('#runtime-result').filter({hasText:'Nessuna modifica'}).waitFor();
      assert.equal(sent.length,n);
      await upload(null,null);
      assert.ok(await get('#confirmation').isHidden());
      await upload('6.0',null);
      await get('#runtime-result').filter({hasText:'Nessuna versione compatibile'}).waitFor();
      assert.ok(await get('#confirmation').isHidden());
      const options = inventory.qemu.options;
      inventory.qemu.options = [];
      await qemuTab.click();
      await get('#qemu-available').filter({hasText:'Nessuna versione disponibile'}).waitFor({timeout:8500});
      assert.match(await current.textContent(),/Nessuna versione installata/);
      inventory.qemu.options = options;
      rejectQemu = true;
      await upload('7.2.19','system');
      await confirm.waitFor();
      assert.equal(await confirm.textContent(),'Installa QEMU');
      await confirm.click();
      await get('#runtime-result').filter({hasText:'VM importate. Versione non applicabile'}).waitFor();
      rejectQemu = false;
      await upload('10.0.0','apt13');
      await confirm.waitFor();
      assert.match(await get('#confirm-body').textContent(),/versione corrispondente/);
      await confirm.click();
      await get('#runtime-result').filter({hasText:'Installazione completata'}).waitFor();
      await checkCommand('qemuInstall','apt13','q-4');
      inventory.stations[2] = running;
      await get('[data-station=c] [data-op=pause]:enabled').waitFor({state:'attached',timeout:8500});
      sent.length = 0;
    } else assert.ok(await qemuTab.isHidden());
    await get('[data-view=stations]').click();
    assert.equal(await op('import').isEnabled(), !legacy);
    assert.equal(await op('export','c').isDisabled(), true);
    assert.equal(await get('[data-op=createTap]').evaluate(n => n.hidden), legacy);
    await checkInferredSerial();
    if (!legacy) {
      const first = hold('a'), second = hold('b');
      await op('start').click();
      await get('[data-station=a][aria-busy=true][data-operation=start]').waitFor();
      assert.match(await get('[data-station=a] .station-status').textContent(), /avvio/i);
      const startState = get('[data-station=a] .vm-ref .state'), detail = get('[data-station=a] .vm-ref .vm-detail');
      assert.equal(await startState.innerText(),'In avvio…');
      if (local) await page.setViewportSize({width:360,height:800});
      await checkTip(startState,detail,/VM QEMU.+In avvio….+In corso…/s);
      await startState.hover();
      await detail.waitFor();
      const yellow = detail.locator('div > strong').filter({hasText:'In pausa'});
      assert.equal(await startState.evaluate(n => getComputedStyle(n).color),await yellow.evaluate(n => getComputedStyle(n).color));
      await page.mouse.move(0,0);
      if (local) await page.setViewportSize(initial);
      await checkInferredSerial();
      assert.equal(await get('[data-station=a] :enabled:is([data-op],[data-pin])').count(),0);
      await op('start').evaluate(node => node.click());
      assert.ok(await op('start','b').isEnabled());
      assert.ok(await get('#helper-connect').isDisabled());
      assert.ok(await get('#refresh').isEnabled());
      await get('#station-filter').fill('alt');
      assert.equal(await get('[data-station]').count(),1);
      await op('start','b').click();
      await get('[data-view=interfaces]').click();
      await get('[data-view=stations]').click();
      await get('#station-filter').fill('');
      await get('[data-station=b][data-operation=start]').waitFor();
      inventory.stations[2].bacnet = 'online';
      // Nessun refresh manuale. Le spie si aggiornano anche con due risposte sospese.
      await get('[data-station=c] [data-bacnet=online]').waitFor({ timeout:8500 });
      assert.deepEqual(sent.map(r => [r.cmd.stationId,r.cmd.op]),[['a','start'],['b','start']]);
      assert.ok(await op('pause','c').isEnabled());
      second('Errore di prova');
      await get('[data-station=b] .reason').filter({ hasText:'Errore di prova' }).waitFor();
      assert.ok(await op('start','b').isEnabled());
      assert.ok(await op('start').isDisabled());
      await get('[data-pin=b]').selectOption('3');
      await get('[data-station=b][aria-busy=true]').waitFor({state:'detached'});
      assert.equal(sent.at(-1).cmd.op,'pin');
      inventory.stations[2].operation = 'restart';
      await get('#asm-helper').click();
      await get('#refresh').click();
      await get('[data-station=c][data-operation=restart]').waitFor();
      if (await get('#refresh').isVisible()) await get('#asm-helper').click();
      assert.ok(await op('pause','c').isDisabled());
      assert.ok(await op('start','b').isEnabled());
      delete inventory.stations[2].operation;
      Object.assign(station, { state:'running', canStart:false, bacnet:'starting' });
      first();
      await ready();
      assert.ok(await get('#helper-connect').isEnabled());
      assert.ok(await op('pause','c').isEnabled());
      await checkInferredSerial();
      // Il seriale letto prende il posto di quello calcolato anche a tooltip aperto.
      const openSerial = await serial.elementHandle();
      Object.assign(station, { bacnet:'online', serialNumber:bacnetSerial });
      await serial.filter({hasText:bacnetSerial}).waitFor({state:'visible',timeout:8500});
      assert.equal(await openSerial.textContent(), bacnetSerial);
      assert.ok(await openSerial.isVisible());
      await op('stop').click();
      assert.equal((await confirmAndVerify('stop')).cmd.stationId,'a');
      assert.ok(await op('start').isEnabled());
      await checkInferredSerial();
      sent.length = 0;
      if (local) {
        // A saturazione resta spazio per leggere status, eseguire un comando in
        // attesa e annullare il successivo se si passa a un altro progetto.
        inventory.projects.push({...project, id:'other', name:'Secondo progetto'});
        for (const id of ['d','e','f','g']) inventory.stations.push({...station,id,code:'AS-'+id});
        await get('[data-station=g]').waitFor({timeout:8500});
        const ids = ['a','b','d','e','f','g'];
        const release = ids.map(hold);
        for (const id of ids) await op('start',id).click();
        await get('[data-station=g] .vm-ref .state').filter({hasText:'In attesa'}).waitFor();
        assert.deepEqual(sent.map(r => r.cmd.stationId),ids.slice(0,4));
        release[0]();
        await get('[data-station=f] .vm-ref .state').filter({hasText:'In avvio'}).waitFor();
        assert.ok(await get('#asm-project').isEnabled());
        await get('#asm-project').selectOption('other');
        await ready();
        assert.equal(await get('#asm-project').inputValue(),'other');
        assert.ok(await get('#helper-connect').isDisabled());
        for (const done of release.slice(1)) done();
        await get('#helper-connect:enabled').waitFor({state:'attached'});
        assert.deepEqual(sent.map(r => r.cmd.stationId),ids.slice(0,5));
        inventory.stations.splice(3);
        await get('#asm-project').selectOption(project.id);
        await ready();
        assert.equal(await get('#asm-project').inputValue(),project.id);
        sent.length = 0;
      }
    }
    if (legacy) {
      assert.equal(await get('[data-op=removeTap]').count(),0);
    } else if (linux) {
      await pick('a','bad.zip');
      assert.match(await get('#message').textContent(),/non vuoto/);
      assert.equal(sent.length,0);
      await pick();
      assert.equal(await confirm.textContent(),'Sostituisci');
      await page.keyboard.press('Escape');
      assert.equal(sent.length,0);
      await pick();
      let v = await confirmAndVerify('import','/station-import');
      assert.equal(v.headers['x-connection'],endpoint.connectionId);
      assert.equal(v.headers['content-type'],'application/octet-stream');
      assert.deepEqual(v.cmd,{op:'import',projectId:'p',stationId:'a',revision:'a-1',connectionId:endpoint.connectionId,force:true});
      await pick('b');
      assert.equal(await confirm.textContent(),'Importa');
      v = await confirmAndVerify('import','/station-import');
      assert.equal(v.cmd.stationId,'b');
      assert.ok(!v.cmd.force);
      const [download] = await Promise.all([page.waitForEvent('download'),op('export').click()]);
      assert.equal(download.suggestedFilename(), 'AS-QA.abtsim');
      assert.deepEqual(await fs.readFile(await download.path()),file);
      await verify('export','/station-export');
      rejectExport = true;
      await op('export').click();
      await ready();
      assert.equal(await get('#message').textContent(),'Disco occupato');
      rejectExport = false;
      if (local) {
        const n = sent.length;
        await page.evaluate(() => {
          window.showSaveFilePicker = async () => { throw new DOMException('Cancel', 'AbortError'); };
        });
        await op('export').click();
        await ready();
        assert.equal(sent.length,n);
        assert.match(await get('#message').textContent(),/annullata/i);
        await page.evaluate(() => {
          window.showSaveFilePicker = async ({suggestedName}) => ({
            createWritable: async () => {
              window.savedFile = {suggestedName,bytes:[]};
              return new WritableStream({
                write(chunk) { window.savedFile.bytes.push(...chunk); },
                close() { window.savedFile.closed = true; }
              });
            }
          });
        });
        await op('export').click();
        await verify('export','/station-export');
        const result = await page.evaluate(() => window.savedFile);
        assert.ok(result.closed);
        assert.equal(result.suggestedName, 'AS-QA.abtsim');
        assert.deepEqual(Buffer.from(result.bytes), file);
        // Una seconda GUI può cambiare stato mentre l’operatore prova l’importazione.
        await pick();
        const requests = sent.length;
        station.revision = 'a-2';
        await get('#confirmation').waitFor({state:'hidden',timeout:8500});
        assert.equal(sent.length, requests);
        const [stale] = await Promise.all([page.waitForEvent('filechooser'), op('import').click()]);
        station.revision = 'a-3';
        station.code = 'AS-NEW';
        await get('[data-station=a] .station-code').filter({hasText:'AS-NEW'}).waitFor({timeout:8500});
        await stale.setFiles({ name:'stale.abtsim',mimeType:'application/octet-stream',buffer:file });
        assert.match(await get('#message').textContent(),/Seleziona di nuovo/);
        assert.equal(sent.length, requests);
      }
      await op('stop','c').click();
      assert.equal(await confirm.textContent(),'Forza chiusura');
      assert.equal((await confirmAndVerify('stop')).cmd.force,true);
      await get('[data-view=interfaces]').click();
      await get('[data-op=createTap]').click();
      await verify('createTap');
      for (const n of [7,8]) assert.equal(await get('[data-tap="'+n+'"] [data-op=removeTap]').isDisabled(),true);
      await get('[data-tap="3"] [data-op=removeTap]').click();
      assert.ok(!(await get('#confirm-body').textContent()).includes('Windows'));
      assert.deepEqual((await confirmAndVerify('removeTap')).cmd,{op:'removeTap',number:3,revision:'tap-3',connectionId:endpoint.connectionId});
      await get('#asm-helper').click();
      assert.equal(await get('#storage-actions').isVisible(), local);
      if (local) {
        await get('#storage-input').fill('/srv/abt-sim/target');
        await get('#storage-apply').click();
        v = await confirmAndVerify('helperFolder');
        assert.equal(v.cmd.mode,'pick');
        assert.equal(v.cmd.value,'/srv/abt-sim/target');
        assert.equal(v.cmd.revision,'dir-1');
        await get('#storage-default').click();
        v = await confirmAndVerify('helperFolder');
        assert.equal(v.cmd.mode,'default');
        assert.equal(await get('[data-op=exportRuntime]').count(),0);
        inventory.storage.busy = true;
        await get('#storage-busy').waitFor({timeout:8500});
        assert.ok(await get('#storage-input').isDisabled());
        assert.ok(await get('#storage-default').isDisabled());
      }
    } else {
      await op('import').click();
      await verify('import');
      await op('export').click();
      await verify('export');
    }
    assert.deepEqual(errors,[]);
    console.log('OK',gui,helper,legacy ? 'legacy' : forceRemote ? 'remote' : lan ? 'LAN' : 'standard');
  } catch(e) {
    console.error(gui,helper,errors,await get('#message').textContent());
    throw e;
  } finally { await page.close(); }
}

(async () => {
  const browser = await chromium.launch({executablePath:process.env.ABT_TEST_BROWSER});
  try {
    if (burstTests) {
      for (const gui of ['Linux','src']) for (const helper of ['linux','windows']) await check(browser,gui,helper);
      return;
    }
    await check(browser,'Linux');
    if (finDurationTests) return await check(browser,'src','windows');
    await check(browser,'Linux','linux',false,false,true);
    if (tuningTests) {
      await check(browser,'Linux','linux',false,true);
      await check(browser,'Linux','linux',true);
      await check(browser,'Linux','windows');
      return;
    }
    await check(browser,'src');
    await check(browser,'src','linux',false,true);
    await check(browser,'Linux','windows');
    await check(browser,'src','windows');
    await check(browser,'src','windows',false,false,true);
    await check(browser,'Linux','linux',true);
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
