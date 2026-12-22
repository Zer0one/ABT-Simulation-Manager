'use strict';

// Eseguire con Node.js e Playwright. ABT_TEST_BROWSER è facoltativo.
// Browser in un profilo temporaneo, API e archivi sintetici, nessuna AS reale.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const path = require('node:path');
const fs = require('node:fs/promises');

async function check(browser, gui, helper = 'linux', legacy = false, lan = false, forceRemote = false) {
  const page = await browser.newPage({ acceptDownloads: true });
  const errors = [], sent = [], dir = path.join(__dirname, '../..', gui, 'Web');
  page.setDefaultTimeout(4500);
  page.on('pageerror', e => errors.push(e.message));
  const linux = helper === 'linux';
  const local = !forceRemote && (gui === 'Linux' ? linux : !linux);
  const endpoint = { connectionId: 'test-link', mode: local ? 'local' : 'remote', ip:'192.0.2.2', port:47890 };
  const network = { bridgeConfig:linux, mode:'tap', revision:'net-1', users:[],
    deviceId:linux ? 'br-qa' : null, deviceName:linux ? 'br-qa' : null,
    devices:linux ? [{ id:'br-qa', name:'br-qa', ports:['lan0'], addresses:[{ cidr:'192.0.2.2/24', managed:false }] }] : [] };
  const station = { id:'a', model:'MODEL', code:'AS-QA', description:'Prova', revision:'a-1', mode:'tap',
    state:'stopped', canImport:!legacy, canExport:!legacy, hasDisk:true, canReset:true, canStart:true };
  const project = { id:'p', name:'Progetto prova', kind:'archive', version:'6.1' };
  const inventory = { platform:helper, network, tapManagement:!legacy, stationTransfer:!legacy,
    projects:[project], projectId:project.id, stations:[station, { ...station, id:'b', code:'AS-ALT', canReset:false, hasDisk:false,
      canExport:false }, { ...station, id:'c', code:'AS-QA-VM', state:'running', forceStop:true, canStart:false, tap:7 }],
    taps:[{ number:3, name:'ABTSimTAP03', revision:'tap-3', status:'free' },
      {number:7,name:'ABTSimTAP07',revision:'tap-7',status:'used',owner:'AS-QA-VM'},
      {number:8,name:'ABTSimTAP08',revision:'tap-8',status:'reserved',fixed:true,owner:'Altra AS'}],
    storage:{ path:'/srv/abt-sim/source', defaultPath:'/var/lib/abt-sim', revision:'dir-1',busy:false },
    models:[],image:{ available:true, configured:true, revision:'img-1' } };
  station.mac = '02:aa:4b:05:6c:ed';
  const inferredSerial = '204B056CED', bacnetSerial = '2012345678';
  const file = Buffer.from('archive-test');
  if (!legacy) inventory.qemu = {
    selected:'system', revision:'q-1', issue:null, busy:false,
    options:[
      {id:'system',label:'APT · /usr/bin',version:'7.2.19',installed:true,available:true,removable:true},
      {id:'apt13',label:'Debian 13 · APT',version:'10.0',available:false,installable:true,removable:false},
      {id:'bad',label:'APT',version:null,installed:false,available:false,reason:'Macchina non supportata'}
    ]
  };
  let rejectQemu = false, qemuRevision = 1, nextRuntime;
  const pending = new Map();
  function hold(id) {
    let release;
    pending.set(id, new Promise(resolve => { release = resolve; }));
    return error => { pending.delete(id); release(error); };
  }
  let rejectExport = false;
  await page.addInitScript(() => { window.showSaveFilePicker = undefined; });
  await page.route('**/*', async route => {
    const req = route.request(), url = new URL(req.url());
    if (url.hostname !== 'gui.invalid') return route.abort();
    const res = data => route.fulfill({ json:{ ok:true, data } });
    if (req.method() === 'GET') {
      const file = url.pathname === '/' ? 'index.html' : url.pathname.slice(1);
      if (!['index.html','app.js','transfer.js','stationOps.js','drop.js','app.css'].includes(file)) return route.fulfill({status:404});
      const src = ['transfer.js','stationOps.js'].includes(file) ? path.join(dir,'../../src/Web',file) : path.join(dir,file);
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
      return res(gui === 'Linux' ? {inventory, projects:inventory.projects, version:'test'} : inventory);
    }
    sent.push({path:url.pathname,cmd,headers});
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
  const vmInfo = get('#vm-info'), vmTip = get('.vm-tip');
  const checkTooltip = async (trigger, tip) => {
    await tip.waitFor();
    assert.equal(await tip.getAttribute('role'),'tooltip');
    const ids = (await trigger.getAttribute('aria-describedby') || '').split(/\s+/);
    assert.ok(ids.includes(await tip.getAttribute('id')));
    // Per le spiegazioni VM controlla il primo piano reale, anche sopra le righe della tabella.
    // Per le spie l'intersezione tiene conto della viewport e dei contenitori con overflow.
    const clipped = await tip.evaluate(node => new Promise(resolve => {
      if (node.scrollWidth > node.clientWidth + 1 || node.scrollHeight > node.clientHeight + 1) return resolve('contenuto');
      if (node.matches('.vm-tip,.vm-detail')) {
        const rect = node.getBoundingClientRect();
        const previous = node.style.pointerEvents;
        try {
          node.style.pointerEvents = 'auto';
          for (const x of [rect.left+6,rect.right-6]) {
            for (const y of [rect.top+6,rect.bottom-6]) {
              const hit = document.elementFromPoint(x,y);
              if (!node.contains(hit)) return resolve(JSON.stringify({tip:node.className,rect,x,y,hit:hit?.className}));
            }
          }
          return resolve(null);
        } finally { node.style.pointerEvents = previous; }
      }
      const observer = new IntersectionObserver(([entry]) => {
        observer.disconnect();
        const {boundingClientRect:rect,intersectionRect:visible} = entry;
        if (!entry.isIntersecting || visible.width + 1 < rect.width || visible.height + 1 < rect.height)
          return resolve(JSON.stringify({tip:node.className,rect,visible}));
        resolve(null);
      });
      observer.observe(node);
    }));
    assert.equal(clipped,null,'Tooltip tagliato in ' + gui + ' a ' + page.viewportSize().width + ' px · ' + clipped);
  };
  const checkStatusTips = async () => {
    const initial = page.viewportSize();
    const light = get('[data-station=a] .bacnet-light'), bacnetTip = get('[data-station=a] .bacnet-tip');
    for (const viewport of local && !legacy ? [{width:890,height:660},initial] : [initial]) {
      await page.setViewportSize(viewport);
      await vmInfo.hover();
      await checkTooltip(vmInfo,vmTip);
      const text = await vmTip.innerText();
      for (const state of ['Ferma','In esecuzione','In pausa','Anomalia']) assert.ok(text.includes(state),state);
      await page.keyboard.press('Escape');
      await vmTip.waitFor({state:'hidden'});
      await light.hover();
      await checkTooltip(light,bacnetTip);
      assert.equal(await bacnetTip.locator(':scope > *').count(),2);
      assert.match(await bacnetTip.innerText(),/BACnet/);
      assert.ok((await bacnetTip.locator('.bacnet-detail').innerText()).trim());
      assert.doesNotMatch(await bacnetTip.textContent(),/QEMU|La spia indica se la AS risponde/i);
      await page.keyboard.press('Escape');
      await bacnetTip.waitFor({state:'hidden'});
    }
    if (local && !legacy) {
      await get('#station-filter').fill('AS-ALT');
      assert.equal(await get('[data-station]').count(),1);
      await vmInfo.hover();
      await checkTooltip(vmInfo,vmTip);
      await page.keyboard.press('Escape');
      await vmTip.waitFor({state:'hidden'});
      await get('#station-filter').fill('');
      await page.setViewportSize({width:360,height:800});
      assert.ok(await vmInfo.isHidden());
      const state = get('[data-station=a] .station-status .state');
      const detail = get('[data-station=a] .vm-ref .vm-detail');
      await state.hover();
      await checkTooltip(state,detail);
      assert.match(await detail.innerText(),/VM QEMU · Ferma/);
      assert.match(await detail.innerText(),/VM è spenta/);
      await page.mouse.move(0,0);
      await detail.waitFor({state:'hidden'});
      await state.focus();
      await checkTooltip(state,detail);
      await page.keyboard.press('Escape');
      await detail.waitFor({state:'hidden'});
      assert.ok(await state.evaluate(node => document.activeElement === node));
      await page.setViewportSize(initial);
      // Il polling ricrea le righe con il mouse fermo sulla spiegazione della prima AS.
      await get('#station-filter').focus();
      await state.hover();
      await checkTooltip(state,detail);
      const previous = inventory.stations[1].description;
      inventory.stations[1].description = 'Aggiornamento elenco';
      await get('[data-station=b] .station-description').filter({hasText:'Aggiornamento elenco'}).waitFor({timeout:8500});
      await vmInfo.hover();
      await checkTooltip(vmInfo,vmTip);
      assert.ok(await detail.isHidden());
      await page.keyboard.press('Escape');
      await vmTip.waitFor({state:'hidden'});
      inventory.stations[1].description = previous;
    }
  };
  const serial = get('[data-station=a] .station-serial b');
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
  try {
    await page.goto('https://gui.invalid/#synthetic');
    await ready();
    await checkStatusTips();
    const qemuTab = get('[data-view=qemu]');
    if (gui === 'Linux' && local && !legacy) {
      const current = get('#qemu-installed');
      const install = get('[data-qemu-id=apt13] [data-qemu-op=qemuInstall]');
      const remove = get('[data-qemu-op=qemuRemove]');
      const checkCommand = async (op, deviceId, revision) =>
        assert.deepEqual((await verify(op)).cmd,{op,deviceId,revision,connectionId:endpoint.connectionId});
      await qemuTab.click();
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
      await vmInfo.focus();
      await checkTooltip(vmInfo,vmTip);
      const focused = await vmInfo.elementHandle();
      inventory.stations[2].bacnet = 'online';
      // Nessun refresh manuale. Le spie si aggiornano anche con due risposte sospese.
      await get('[data-station=c] [data-bacnet=online]').waitFor({ timeout:8500 });
      assert.ok(await focused.evaluate(node => document.activeElement === node));
      assert.ok(await vmTip.isVisible());
      await page.keyboard.press('Escape');
      await vmTip.waitFor({state:'hidden'});
      assert.ok(await focused.evaluate(node => document.activeElement === node));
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
        await get('[data-station=g] .station-status').filter({hasText:'In attesa'}).waitFor();
        assert.deepEqual(sent.map(r => r.cmd.stationId),ids.slice(0,4));
        release[0]();
        await get('[data-station=f] .station-status').filter({hasText:'In avvio'}).waitFor();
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
      assert.deepEqual(v.cmd,{op:'import',projectId:'p',stationId:'a',revision:'a-1',connectionId:'test-link',force:true});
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
    await check(browser,'Linux');
    await check(browser,'Linux','linux',false,false,true);
    await check(browser,'src');
    await check(browser,'src','linux',false,true);
    await check(browser,'Linux','windows');
    await check(browser,'src','windows');
    await check(browser,'Linux','linux',true);
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
