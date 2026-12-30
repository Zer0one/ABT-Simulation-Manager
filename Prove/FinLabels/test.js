// Eseguire con node Prove/FinLabels/test.js. Nessun browser o dispositivo richiesto.
const test = require("node:test");
const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = name => readFileSync(path.join(__dirname, "../../Chrome/FinLabels", name), "utf8");
const manifest = JSON.parse(source("manifest.json"));
const flush = () => new Promise(resolve => setImmediate(resolve));

test("Manifest V3 limitato a Graphics Builder, con accesso al solo storage", () => {
  assert.equal(manifest.manifest_version, 3);
  assert.deepEqual(manifest.permissions, ["storage"]);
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
