// Eseguire con node Prove/FinLabels/test.js. Nessun browser o dispositivo richiesto.
const test = require("node:test");
const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = name => readFileSync(path.join(__dirname, "../../Chrome/FinLabels", name), "utf8");
const manifest = JSON.parse(source("manifest.json"));
const flush = () => new Promise(resolve => setImmediate(resolve));

test("Manifest V3 con script automatici solo sul Builder e comando sulla scheda attiva", () => {
  assert.equal(manifest.manifest_version, 3);
  assert.deepEqual(manifest.permissions, ["storage", "activeTab", "scripting"]);
  assert.equal(manifest.host_permissions, undefined);
  assert.equal(manifest.background, undefined);
  assert.equal(manifest.action.default_popup, "popup.html");
  const scripts = manifest.content_scripts;
  assert.equal(scripts.length, 2);
  const scope = [
    "http://*/graphicsBuilder/desigo", "http://*/graphicsBuilder/desigo/*",
    "https://*/graphicsBuilder/desigo", "https://*/graphicsBuilder/desigo/*"
  ];
  for (const script of scripts) {
    const matches = script.matches.flatMap(pattern => pattern.startsWith("*://")
      ? ["http", "https"].map(scheme => scheme + pattern.slice(1)) : [pattern]);
    assert.deepEqual(matches.sort(), [...scope].sort());
    assert.ok(!script.all_frames);
  }
  assert.deepEqual(scripts.find(s => s.world === "MAIN").js, ["labels.js"]);
  assert.deepEqual(scripts.find(s => (s.world ?? "ISOLATED") === "ISOLATED").js, ["preference.js"]);
});

test("Solo le chiavi FIN valide della pagina operatore, senza modifiche al Builder", () => {
  const timers = [], disposed = [];
  const slot = "__abtFinComponents_v1";
  const entry = id => ({ created: 0, wall: 3, timer: id, dispose: () => disposed.push(id) });
  const doc = { [slot]: entry(1), __abtFinComponents_v2_0001: entry(2), __abtFinComponents_v2_1440: entry(3),
    __abtFinComponents_v2_0000: entry(4), __abtFinComponents_v2_1441: entry(5), __abtFinComponents_v2_0300_old: entry(6),
    __abtFinComponents_v2_0030: { unrelated: true }, draft: "pending" };
  const origin = "https://pxg3.invalid";
  const home = { document: doc, location: { origin, pathname: "/om/" }, clearTimeout(id) { timers.push(id); } };
  const window = { location: { origin, pathname: "/graphicsBuilder/desigo" }, [slot]: true, opener: {top:home} };
  const clear = () => vm.runInNewContext(source("cache.js") + "\nclearFinCache()", { window });
  assert.equal(clear(), "cleared");
  assert.equal(clear(), "empty");
  assert.deepEqual(timers, [1,2,3]);
  assert.deepEqual(disposed, timers);
  assert.equal(window[slot], true);
  assert.equal(doc.draft, "pending");
  assert.equal(Object.keys(doc).length, 5);
  doc[slot] = entry(7);
  for (const opener of [null, {top:{...home, closed:true}}, { get top() { throw Error("cross-origin"); } },
    {top:{...home, location:{origin:"https://other.invalid", pathname:"/om/"}}},
    {top:{...home, location:{origin, pathname:"/other/"}}}]) {
    window.opener = opener;
    assert.equal(clear(), "operator");
    assert.equal(doc[slot].timer, 7);
  }
  window.location.pathname = "/graphicsBuilder/desigoOther";
  window.opener = {top:home};
  assert.equal(clear(), "unsupported");
  assert.equal(doc[slot].timer, 7);
});

test("Il pulsante funziona anche con etichette disattivate e senza richiedere l’elenco delle schede", async () => {
  const html = source("popup.html");
  assert.ok(html.indexOf('id="clear-fin"') > html.indexOf("</fieldset>"));
  assert.match(html, /src="cache.js"[\s\S]+src="popup.js"/);
  const controls = {};
  const document = { querySelector(selector) {
    return controls[selector] ||= { dataset:{}, addEventListener(name,fn) { this[name]=fn; },
      querySelectorAll: () => [{value:"description"}] };
  }};
  let url = "https://pxg3.invalid/om/#edit", executions = 0;
  const chrome = {
    storage:{local:{get:async () => ({enabled:false})}},
    tabs:{query: async opts => {
      assert.deepEqual({...opts}, {active:true,currentWindow:true});
      return [{id:8,url}];
    }},
    scripting:{executeScript:async ({target,world,func}) => {
      executions++;
      assert.equal(world, "MAIN");
      assert.deepEqual({...target},{tabId:8});
      if (executions === 3) throw Error("closed");
      const window = { document:{}, location:new URL(url) };
      return [{result:vm.runInNewContext("(" + func.toString() + ")()", {window})}];
    }}
  };
  vm.runInNewContext(source("cache.js") + "\n" + source("popup.js"), {chrome,document});
  await flush();
  assert.ok(controls.fieldset.disabled);
  const clear = controls["#clear-fin"], status = controls["#cache-status"];
  await clear.click();
  assert.equal(status.dataset.result, "empty");
  url = "https://pxg3.invalid/graphicsBuilder/desigo/?id=123";
  await clear.click();
  assert.equal(status.dataset.result, "operator");
  await clear.click();
  assert.equal(status.dataset.result, "error");
  assert.equal(clear.disabled, false);
  for (url of ["https://other.invalid/", "https://other.invalid/graphicsBuilder/desigoOther", "chrome://extensions/"]) {
    await clear.click();
    assert.equal(status.dataset.result, "unsupported");
  }
  assert.equal(executions, 3);
  assert.ok(controls.fieldset.disabled);
});

// The page can read the two preferences but has no write access in this stub.
function page(saved = {}) {
  const dataset = {};
  const document = { documentElement: { dataset } };
  let changed;
  const storage = {
    local: { get: keys => {
      assert.deepEqual([...keys].sort(), ["enabled", "labelMode"]);
      return Promise.resolve(saved);
    } },
    onChanged: { addListener(fn) { changed = fn; } }
  };
  vm.runInNewContext(source("preference.js"), { document, chrome: { storage } });
  return {
    dataset,
    update(values, area = "local") {
      const changes = Object.entries(values).map(([key, newValue]) => [key, { newValue }]);
      changed(Object.fromEntries(changes), area);
    }
  };
}

test("Descrizione iniziale, tre scelte salvate e aggiornamento a vista aperta", async () => {
  const tab = page();
  await flush();
  assert.deepEqual(tab.dataset, { finLabelEnabled: "true", finLabelMode: "description" });
  for (const labelMode of ["name", "both", "description"]) {
    tab.update({ labelMode });
    assert.equal(tab.dataset.finLabelMode, labelMode);
    const reopened = page({ labelMode });
    await flush();
    assert.deepEqual(reopened.dataset, tab.dataset);
  }
});

test("Interruttore indipendente dalla scelta e ripristino dei valori predefiniti", async () => {
  const tab = page({ enabled: false, labelMode: "name" });
  await flush();
  assert.deepEqual(tab.dataset, { finLabelEnabled: "false", finLabelMode: "name" });
  tab.update({ enabled: true });
  assert.deepEqual(tab.dataset, { finLabelEnabled: "true", finLabelMode: "name" });
  tab.update({ enabled: false, labelMode: "both" });
  assert.deepEqual(tab.dataset, { finLabelEnabled: "false", finLabelMode: "both" });
  tab.update({ enabled: undefined, labelMode: undefined });
  assert.deepEqual(tab.dataset, { finLabelEnabled: "true", finLabelMode: "description" });
});

test("Solo modifiche locali e modalità note", async () => {
  const tab = page({ labelMode: "invalid" });
  await flush();
  tab.update({ enabled: false, labelMode: "both" }, "sync");
  assert.deepEqual(tab.dataset, { finLabelEnabled: "true", finLabelMode: "description" });
  tab.update({ labelMode: "name" });
  tab.update({ labelMode: "unknown" });
  assert.equal(tab.dataset.finLabelMode, "description");
});

test("Una lettura iniziale tardiva non sovrascrive una scelta più recente", async () => {
  const tab = page({ enabled: false, labelMode: "description" });
  tab.update({ labelMode: "both" });
  await flush();
  assert.deepEqual(tab.dataset, { finLabelEnabled: "false", finLabelMode: "both" });
});

// Minimal rendering fixture with the same bound Text node retained across repaints.
function treeFixture() {
  const rows = [];
  const dataset = { finLabelMode: "description", finLabelEnabled: "true" };
  const observers = new Map();
  const tree = { isConnected: true, matches: () => true, querySelectorAll: () => rows };
  const root = { dataset };
  const document = { documentElement: root, querySelectorAll: () => [tree] };
  let paint;
  const schedule = callback => { paint = callback; return 1; };
  class MutationObserver {
    constructor(callback) { this.callback = callback; }
    observe(target, options) {
      if (options.attributes) observers.set(target, this.callback);
    }
  }
  vm.runInNewContext(source("labels.js"), {
    document, MutationObserver, Node: { TEXT_NODE: 3 }, requestAnimationFrame: schedule
  });
  return {
    add(shortName, navName) {
      const tags = Object.freeze({shortName, navName});
      const nodeData = Object.freeze({
        hasTag: key => tags[key] != null,
        getTag: key => tags[key]
      });
      const container = { parentElement: {model: {nodeData}}, getAttribute: () => navName };
      const label = {
        firstChild: {nodeType: 3, data: navName}, parentElement: container,
        getAttribute() { return this.title ?? null; }, removeAttribute() { delete this.title; }
      };
      rows.push(label);
      observers.get(tree)([{type: "childList"}]);
      paint();
      return label;
    },
    mode(mode, enabled = true) {
      dataset.finLabelMode = mode;
      dataset.finLabelEnabled = String(enabled);
      observers.get(root)();
      paint();
    }
  };
}

test("Il popup mostra Nome [Descrizione] mantenendo la preferenza both", () => {
  assert.match(source("popup.html"), /value="both"><span>Nome \[Descrizione\]<small>HuEval \[Humidity evaluation\]<\/small>/);
});

test("Etichette e tooltip reversibili, incluse righe caricate dopo la scelta", () => {
  const tree = treeFixture();
  const first = tree.add("Temp", "Room 1");
  const originalNode = first.firstChild;
  tree.mode("name");
  const second = tree.add("Temp", "Room 2");
  assert.equal(first.firstChild.data, "Temp");
  assert.equal(second.firstChild.data, "Temp");
  assert.equal(first.title, "Temp · Room 1");
  assert.equal(second.title, "Temp · Room 2");
  tree.mode("both");
  assert.equal(first.firstChild.data, "Temp [Room 1]");
  assert.equal(first.title, "Temp [Room 1]");
  assert.equal(second.firstChild.data, "Temp [Room 2]");
  assert.equal(tree.add("Temp", "Room 3").firstChild.data, "Temp [Room 3]");
  tree.mode("both", false);
  assert.equal(first.firstChild, originalNode);
  assert.equal(first.firstChild.data, "Room 1");
  assert.equal(second.firstChild.data, "Room 2");
  assert.equal(first.title, undefined);
  tree.mode("name");
  tree.mode("description");
  assert.equal(first.firstChild.data, "Room 1");
});

test("Nome assente, vuoto o identico alla descrizione", () => {
  const tree = treeFixture();
  tree.mode("both");
  assert.equal(tree.add(undefined, "Config Points").firstChild.data, "Config Points");
  assert.equal(tree.add("  ", "Site").firstChild.data, "Site");
  assert.equal(tree.add("Unit", "Unit").firstChild.data, "Unit");
  assert.equal(tree.add("Unit", "").firstChild.data, "Unit");
});
