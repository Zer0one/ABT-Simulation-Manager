'use strict';

// Eseguire con Node.js e Playwright. ABT_TEST_BROWSER è facoltativo.
// Browser in un profilo temporaneo, API e archivi sintetici, nessuna AS reale.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const path = require('node:path');
const fs = require('node:fs/promises');

async function check(browser, gui, helper = 'linux', legacy = false, lan = false) {
  const page = await browser.newPage({ acceptDownloads: true });
  const errors = [], sent = [], dir = path.join(__dirname, '../..', gui, 'Web');
  page.setDefaultTimeout(4500);
  page.on('pageerror', e => errors.push(e.message));
  const linux = helper === 'linux';
  const local = gui === 'Linux' ? linux : !linux;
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
    const meta = headers['x-request'];
    const cmd = meta ? JSON.parse(decodeURIComponent(meta)) : req.postDataJSON();
    if (cmd.op === 'connectionInfo') return res(endpoint);
    if (cmd.op === 'status') {
      if (cmd.projectId && inventory.projects.some(p => p.id === cmd.projectId)) inventory.projectId = cmd.projectId;
      return res(gui === 'Linux' ? {inventory, projects:inventory.projects, version:'test'} : inventory);
    }
    sent.push({path:url.pathname,cmd,headers});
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
  const pick = async (id='a', name='input.abtsim') => {
    const [chooser] = await Promise.all([page.waitForEvent('filechooser'), op('import',id).click()]);
    await chooser.setFiles({ name, mimeType:'application/octet-stream', buffer:file });
  };
  try {
    await page.goto('https://gui.invalid/#synthetic');
    await ready();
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
      await confirm.click();
      assert.equal((await verify('stop')).cmd.stationId,'a');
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
      await confirm.click();
      let v = await verify('import','/station-import');
      assert.equal(v.headers['x-connection'],endpoint.connectionId);
      assert.equal(v.headers['content-type'],'application/octet-stream');
      assert.deepEqual(v.cmd,{op:'import',projectId:'p',stationId:'a',revision:'a-1',connectionId:'test-link',force:true});
      await pick('b');
      assert.equal(await confirm.textContent(),'Importa');
      await confirm.click();
      v = await verify('import','/station-import');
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
      await confirm.click();
      assert.equal((await verify('stop')).cmd.force,true);
      await get('[data-view=interfaces]').click();
      await get('[data-op=createTap]').click();
      await verify('createTap');
      for (const n of [7,8]) assert.equal(await get('[data-tap="'+n+'"] [data-op=removeTap]').isDisabled(),true);
      await get('[data-tap="3"] [data-op=removeTap]').click();
      assert.ok(!(await get('#confirm-body').textContent()).includes('Windows'));
      await confirm.click();
      assert.deepEqual((await verify('removeTap')).cmd,{op:'removeTap',number:3,revision:'tap-3',connectionId:endpoint.connectionId});
      await get('#asm-helper').click();
      assert.equal(await get('#storage-actions').isVisible(), local);
      if (local) {
        await get('#storage-input').fill('/srv/abt-sim/target');
        await get('#storage-apply').click();
        await confirm.click();
        v = await verify('helperFolder');
        assert.equal(v.cmd.mode,'pick');
        assert.equal(v.cmd.value,'/srv/abt-sim/target');
        assert.equal(v.cmd.revision,'dir-1');
        await get('#storage-default').click();
        await confirm.click();
        v = await verify('helperFolder');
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
    console.log('OK',gui,helper,legacy ? 'legacy' : lan ? 'LAN' : 'standard');
  } catch(e) {
    console.error(gui,helper,errors,await get('#message').textContent());
    throw e;
  } finally { await page.close(); }
}

(async () => {
  const browser = await chromium.launch({executablePath:process.env.ABT_TEST_BROWSER});
  try {
    await check(browser,'Linux');
    await check(browser,'src');
    await check(browser,'src','linux',false,true);
    await check(browser,'Linux','windows');
    await check(browser,'src','windows');
    await check(browser,'Linux','linux',true);
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
