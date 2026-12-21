(() => {
  'use strict';

  // Si lavora soltanto sugli Entry concessi dal browser con il trascinamento.
  const MiB = 1024 * 1024, maxPayload = 900 * 1024;
  const encoder = new TextEncoder();
  const decoder = new TextDecoder('utf-8', { fatal: true });
  const parser = new DOMParser();
  class DropError extends Error {}
  const incomplete = 'Lettura della cartella incompleta. Verifica gli accessi e i metadati ABT, poi riprova.';
  const tooLarge = 'Troppi dati ABT. Trascina una cartella più specifica.';
  const check = (ok, message = incomplete) => { if (!ok) throw new DropError(message); };
  const safeName = name => !!name && name !== '.' && name !== '..' && !/[\\/:*?"<>|\x00-\x1f]/.test(name);
  const attr = (node, key) => node?.getAttribute(key)?.trim() ?? '';
  const child = (node, name) => node && Array.from(node.children).find(e => e.localName === name);
  const compare = (a, b) => {
    const x = a.toUpperCase(), y = b.toUpperCase();
    return x < y ? -1 : x > y ? 1 : 0;
  };

  async function* directories(entry) {
    const reader = entry.createReader();
    for (;;) {
      // Chromium può restituire solo 100 voci per chiamata.
      const batch = await new Promise((ok, fail) => reader.readEntries(ok, fail));
      if (!batch.length) return;
      for (const item of batch) {
        if (!item.isDirectory) continue;
        check(safeName(item.name));
        yield item;
      }
    }
  }

  async function readXml(directory, filename) {
    // .meta-dmf può avere gli attributi Windows Hidden e System.
    const entry = await new Promise((ok, fail) => directory.getFile(filename, { create: false }, ok,
      error => error.name === 'NotFoundError' ? ok(null) : fail(error)));
    if (!entry) return null;
    const file = await new Promise((ok, fail) => entry.file(ok, fail));
    check(file.size > 0 && file.size <= MiB, 'Metadati ABT vuoti o superiori a 1 MiB.');
    const bytes = await file.arrayBuffer();
    check(bytes.byteLength === file.size);
    const text = decoder.decode(bytes);
    check(!/<!DOCTYPE/i.test(text), 'Metadati ABT non validi. Dichiarazione DOCTYPE non consentita.');
    const xml = parser.parseFromString(text, 'application/xml');
    check(xml.documentElement && !xml.getElementsByTagNameNS('*', 'parsererror').length);
    return { xml, size: file.size, modified: file.lastModified };
  }

  function describe(root) {
    if (root.localName !== 'MetaInfo') return null;
    const data = child(root, 'DmData');
    if (child(data, 'ConfigId')?.textContent.trim() !== 'CustomerProject') return null;
    const fields = Array.from(root.children).filter(e => e.localName === 'UserData');
    const field = key => child(fields.find(e => child(e, 'Key')?.textContent === key), 'Value')?.textContent ?? '';
    const name = child(data, 'Name')?.textContent.trim() ?? '';
    const uid = field('ID').trim();
    const version = field('VER').match(/ABT\s+V(\d+(?:\.\d+)+)/i)?.[1] ?? '';
    return { uid, version, name };
  }

  function link(cfg, tag, key, id) {
    if (!id) return null;
    let found = null;
    for (const el of cfg.getElementsByTagNameNS('*', tag)) {
      if (attr(el, key) !== id) continue;
      if (found) return null;
      found = el;
    }
    return found;
  }

  function station(id, xml) {
    const configs = xml.getElementsByTagNameNS('*', 'NodeConfig');
    if (!configs.length) return null;
    check(configs.length === 1);
    const cfg = configs[0];
    const devices = Array.from(cfg.children).filter(e => e.localName === 'BaDev');
    check(devices.length <= 1);
    const ba = devices[0], model = attr(cfg, 'ModelNam'), code = attr(ba, 'ObjNam');
    if (/^PXG/i.test(model) || (!/^PXC/i.test(model) && !/^AS/i.test(code))) return null;
    const raw = attr(ba, 'InstID');
    const instance = /^\d+$/.test(raw) && Number(raw) < 4194303 ? Number(raw) : null;
    const port = link(cfg, 'IPport', 'PID', attr(ba, 'PIDRef'));
    const udpText = attr(port, 'UdpPort');
    const udpPort = udpText === '' ? 47808 :
      /^\d+$/.test(udpText) && Number(udpText) > 0 && Number(udpText) <= 65535 ? Number(udpText) : null;
    const lan = link(cfg, 'Lan', 'NwID', attr(port, 'NwRef'));
    const address = attr(lan, 'IpAddr'), parts = address.split('.');
    const ip = parts.length === 4 && address !== '0.0.0.0' &&
      parts.every(p => /^(0|[1-9]\d{0,2})$/.test(p) && Number(p) <= 255) ? address : null;
    // Stessa sorgente e stessi limiti del lettore delle cartelle locali e degli archivi.
    const infos = ba ? Array.from(ba.children).filter(e => e.localName === 'DevInfo') : [];
    const des = infos.length === 1 ? attr(infos[0], 'Des') : '';
    const description = des && des.length <= 512 ? des.replace(/[\x00-\x1f\x7f-\x9f]+/g, ' ').trim() || null : null;
    return { id, code: code || id, model, instance, ip, description, udpPort };
  }

  async function readStations(entry) {
    const stations = [], seen = new Set();
    let total = 0;
    for await (const dev of directories(entry)) {
      if (!/^Dev_[A-Za-z0-9_-]{1,64}$/i.test(dev.name)) continue;
      const config = await readXml(dev, 'AbtNodeConfig.xml');
      if (!config) continue;
      const key = dev.name.toUpperCase();
      check(!seen.has(key), 'Identificativo di nodo ABT duplicato.');
      seen.add(key);
      total += config.size;
      check(seen.size <= 2048 && total <= 32 * MiB, 'Metadati del progetto ABT troppo estesi.');
      const as = station(dev.name, config.xml);
      if (as) stations.push(as);
    }
    return stations.sort((a, b) => compare(a.code, b.code) || compare(a.id, b.id));
  }

  window.readAbtDrop = async entry => {
    try {
      check(entry?.isDirectory && safeName(entry.name), 'Trascina una cartella di progetti ABT.');
      const pending = [{ entry, folder: '' }], projects = [];
      let visited = 1, skipped = 0, bytes = 0;
      while (pending.length) {
        const { entry: dir, folder } = pending.pop();
        const meta = await readXml(dir, '.meta-dmf');
        if (meta && meta.xml.documentElement.localName !== 'MetaInfo') { skipped++; continue; }
        const project = meta && describe(meta.xml.documentElement);
        if (project) {
          if (!project.uid || !project.name) { skipped++; continue; }
          check(projects.length < 256, tooLarge);
          const item = { folder, ...project, stations: await readStations(dir) };
          bytes += encoder.encode(JSON.stringify(item)).length;
          check(bytes <= maxPayload, tooLarge);
          projects.push({ item, modified: meta.modified });
          continue; // Le altre sottocartelle sono dati interni di questo progetto.
        }
        for await (const sub of directories(dir)) {
          check(++visited <= 20000, tooLarge);
          pending.push({ entry: sub, folder: folder ? folder + '/' + sub.name : sub.name });
        }
      }
      projects.sort((a, b) => b.modified - a.modified || compare(a.item.name, b.item.name) ||
        compare(a.item.folder, b.item.folder));
      const items = projects.map(p => p.item);
      const value = JSON.stringify({ name: entry.name, items, skipped });
      check(encoder.encode(value).length <= maxPayload, tooLarge);
      return { op: 'dropFolder', value };
    } catch (error) {
      // Non esporre al frontend XML, percorsi assoluti o dettagli delle eccezioni native.
      throw new Error(error instanceof DropError ? error.message : incomplete);
    }
  };
})();
