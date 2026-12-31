// node --test Prove/FinCache/test.js — nessun browser, pacchetto Siemens o dispositivo.
const test = require("node:test");
const assert = require("node:assert/strict");
const vm = require("node:vm");
const { webcrypto } = require("node:crypto");
const { readFileSync } = require("node:fs");
const path = require("node:path");

const source = readFileSync(path.join(__dirname, "catalog.js"), "utf8");
const clear = new vm.Script(readFileSync(path.join(__dirname, "../../Chrome/FinLabels/cache.js"), "utf8")
  + "\nclearFinCache()", { filename: "cache.js" });
function catalogFor(minutes) {
  const script = minutes === 2 ? source : source
    .replace("const lifetime = 120000;", "const lifetime = " + minutes * 60000 + ";")
    .replace("__abtFinComponents_v1", "__abtFinComponents_v2_" + String(minutes).padStart(4, "0"));
  return new vm.Script(script + '\n(["finBuilderComponents()","finBuilderModels()"], success, failure)', {
    filename: "catalog.js"
  });
}
const load = catalogFor(2);
const full = "finBuilderComponents(),finBuilderModels()";
const check = "finGetCurrentUser()";
const cold = full + "," + check;
const reuse = "finBuilderModels()," + check;
const slot = "__abtFinComponents_v1";
const origin = "https://pxg3.invalid";
const turn = () => new Promise(resolve => setImmediate(resolve));

// Run this fixture *inside* each editor's realm. In particular, a row supplied by
// Node would have another Object.prototype and fail the catalog's JSON guard.
function editor() {
  globalThis.window = globalThis;
  globalThis.location = { origin: site, pathname: "/graphicsBuilder/desigo/" };
  globalThis.navigator = { language: state.language };
  globalThis.performance = { now: () => state.elapsed };
  Date.now = () => state.wall;
  globalThis.e = { loaded: state.loaded };
  class Grid {
    constructor(rows, error = false) { this.rows = rows; this.isErrorGrid = error; }
    toObj() { return this.rows; }
  }
  globalThis.finstack = {
    projectName: state.project,
    evalAll(queries, success, failure) {
      calls.push(queries.join(","));
      const model = state.model = new Grid([{ model: state.version }], state.modelError);
      const user = new Grid(state.anonymous ? [{}] : [{ id: state.user }], state.userError);
      if (success) {
        if (state.fullError) return failure(state.fullError);
        const row = { component: state.version, nested: { label: "original" } };
        if (state.typed) row.typed = new Date(0);
        const components = new Grid(state.empty ? [] : [row], state.componentError);
        state.fullResponse = { result: queries.length === 3 ? [components, model, user] : [components, model] };
        return success(state.fullResponse);
      }
      if (state.failCheck) return Promise.reject(Error("context unavailable"));
      state.beforeCheck?.();
      return Promise.resolve({ result: queries.length === 2 ? [model, user] : [user] });
    }
  };
}

function session(loader = load) {
  const calls = [], timers = new Map(), events = new Map();
  const state = { project: "desigo", user: "private-user", language: "it", version: 1, elapsed: 0, wall: 10000 };
  const home = {
    document: {}, location: { origin, pathname: "/om/", href: origin + "/om/#room" },
    finstack: { device: { currentUser: {} } }, performance: { now: () => state.elapsed },
    setTimeout(fn, delay) { timers.set(fn, delay); return fn; },
    clearTimeout(fn) { timers.delete(fn); },
    addEventListener(event, fn) { events.set(event, fn); },
    removeEventListener(event, fn) { if (events.get(event) === fn) events.delete(event); }
  };
  function open(options = {}) {
    const pending = [], responses = [], errors = [];
    const crypto = { subtle: { digest(...args) {
      const digest = webcrypto.subtle.digest(...args);
      pending.push(digest);
      return digest;
    } } };
    const realm = vm.createContext({
      state, calls, site: origin, opener: { top: home }, TextEncoder, crypto, console: { info() {} },
      success: value => { responses.push(value); }, failure: error => { errors.push(error); }, ...options
    });
    vm.runInContext("(" + editor.toString() + ")()", realm);
    const run = async () => {
      const start = calls.length;
      await loader.runInContext(realm);
      // The initial digest may still be pending after the native grids were delivered.
      await turn();
      await Promise.allSettled(pending);
      await turn();
      assert.equal(responses.length + errors.length, 1, "un solo completamento per apertura");
      const response = responses.pop(), error = errors.pop();
      return { calls: calls.slice(start), response, error, rows: response?.result[0].toObj() };
    };
    run.clear = () => clear.runInContext(realm);
    return run;
  }
  const clearHome = () => clear.runInNewContext({ window: home, location: home.location, document: home.document });
  return { state, home, timers, events, open, clearHome, run: options => open(options)() };
}

function assertNative(response, state) {
  assert.equal(response.result.length, 2);
  assert.equal(response.result[0], state.fullResponse.result[0]);
  assert.equal(response.result[1], state.fullResponse.result[1]);
}

test("Prima apertura originale, riuso con utente verificato, modelli sempre aggiornati e copie indipendenti", async () => {
  const s = session();
  const first = await s.run();
  assert.deepEqual(first.calls, [cold]);
  assertNative(first.response, s.state);
  assert.equal(first.rows[0].component, 1);
  assert.doesNotMatch(JSON.stringify(s.home.document[slot]), /private-user/);
  assert.deepEqual(JSON.parse(s.home.document[slot].text), [{ component: 1, nested: { label: "original" } }]);
  first.rows[0].nested.label = "prima modifica";
  for (const version of [2, 3]) {
    s.state.version = version;
    const next = await s.run();
    assert.deepEqual(next.calls, [reuse]);
    assert.equal(next.response.result.length, 2);
    assert.equal(next.response.result[1], s.state.model);
    assert.equal(next.response.result[1].toObj()[0].model, version);
    assert.equal(next.rows[0].component, 1);
    assert.equal(next.rows[0].nested.label, "original");
    next.rows[0].nested.label = "modifica successiva";
  }
});

for (const minutes of [1, 2, 30, 1440]) test("Scadenza assoluta a " + minutes + " min con entrambi gli orologi", async () => {
  const ms = minutes * 60000;
  const loader = catalogFor(minutes);
  for (const clock of ["elapsed", "wall"]) {
    const s = session(loader);
    await s.run();
    assert.deepEqual([...s.timers.values()], [ms]);
    s.state[clock] += ms - 1;
    assert.deepEqual((await s.run()).calls, [reuse]);
    s.state[clock]++;
    assert.deepEqual((await s.run()).calls, [cold]);
    s.state[clock]--;
    assert.deepEqual((await s.run()).calls, [cold]);
  }
});

for (const [tab, minutes] of [["operatore", 2], ["Builder", 30]]) {
  test("Svuotamento da " + tab + " e rilettura da Edit con durata " + minutes + " min", async () => {
    const s = session(catalogFor(minutes));
    const page = s.home.document;
    assert.deepEqual((await s.run()).calls, [cold]);
    s.state.version++;
    const builder = s.open();
    const cached = await builder();
    assert.deepEqual(cached.calls, [reuse]);
    assert.equal(cached.rows[0].component, 1);
    assert.deepEqual([...s.timers.values()], [minutes * 60000]);
    assert.equal(s.events.size, 4);

    const click = tab === "Builder" ? builder.clear : s.clearHome;
    assert.equal(click(), "cleared");
    assert.equal(click(), "empty");
    assert.equal(s.home.document, page);
    assert.deepEqual(Object.keys(page), []);
    assert.equal(s.timers.size + s.events.size, 0);

    const fresh = await s.run();
    assert.deepEqual(fresh.calls, [cold]);
    assert.equal(fresh.rows[0].component, 2);
    assert.deepEqual((await s.run()).calls, [reuse]);
  });
}

test("Lo svuotamento durante la prima lettura impedisce alla firma tardiva di ripopolare la cache", async () => {
  const s = session();
  const pending = s.run();
  assert.equal(s.home.document[slot].text, undefined);
  assert.equal(s.clearHome(), "cleared");
  assertNative((await pending).response, s.state);
  assert.equal(s.home.document[slot], undefined);
  assert.equal(s.timers.size + s.events.size, 0);
  assert.deepEqual((await s.run()).calls, [cold]);
});

test("Timer, navigazione e offline eliminano dati, gestori e timer", async () => {
  for (const event of ["timeout", "pagehide", "hashchange", "popstate", "offline"]) {
    const s = session();
    await s.run();
    if (event === "timeout") s.timers.keys().next().value();
    else s.events.get(event)();
    assert.equal(s.home.document[slot], undefined);
    assert.equal(s.events.size + s.timers.size, 0);
    assert.deepEqual((await s.run()).calls, [cold]);
  }
});

test("Cambio di utente, progetto, pagina, identità dell’operatore o lingua impedisce il riuso", async () => {
  for (const [change, expectCheck] of [
    [s => s.state.user = "other", true],
    [s => s.state.language = "en", true],
    [s => s.state.project = "other", false],
    [s => s.home.location.href += "2", false],
    [s => s.home.document = {}, false],
    [s => s.home.finstack.device.currentUser = {}, false]
  ]) {
    const s = session();
    await s.run();
    change(s);
    s.state.version++;
    const next = await s.run();
    assert.deepEqual(next.calls, expectCheck ? [reuse, cold] : [cold]);
    assert.equal(next.rows[0].component, 2);
    assert.deepEqual((await s.run()).calls, [reuse]);
  }
});

test("Un cambio utente subito dopo la prima risposta non trasferisce il catalogo precedente", async () => {
  const s = session();
  const initial = s.run();
  // The opener still has the same object. Only the server-side user changes.
  s.state.user = "other";
  s.state.version++;
  assert.equal((await initial).rows[0].component, 1);
  const next = await s.run();
  assert.equal(next.rows[0].component, 2);
  assert.deepEqual(next.calls, [reuse, cold]);
  assert.deepEqual((await s.run()).calls, [reuse]);
});

test("La navigazione durante il controllo impedisce di consegnare i dati precedenti", async () => {
  const s = session();
  await s.run();
  s.state.version++;
  s.state.beforeCheck = () => { s.home.document = {}; };
  const next = await s.run();
  assert.deepEqual(next.calls, [reuse, full]);
  assert.equal(next.rows[0].component, 2);
});

test("Una risposta tardiva non rimpiazza un catalogo caricato in una nuova finestra", async () => {
  const s = session();
  const first = s.run();
  s.state.version++;
  const second = s.run();
  const [a, b] = await Promise.all([first, second]);
  assert.equal(a.rows[0].component, 1);
  assert.equal(b.rows[0].component, 2);
  s.state.version++;
  const next = await s.run();
  assert.deepEqual(next.calls, [reuse]);
  assert.equal(next.rows[0].component, 2);
  assert.equal(s.timers.size, 1);
});

test("Ricaricamento esplicito o seconda richiesta dello stesso editor invalidano la cache", async () => {
  for (const explicit of [true, false]) {
    const s = session(), same = s.open();
    await same();
    s.state.loaded = explicit;
    assert.deepEqual((await (explicit ? s.run() : same())).calls, [full]);
    assert.equal(s.home.document[slot], undefined);
    s.state.loaded = false;
    assert.deepEqual((await s.run()).calls, [cold]);
  }
});

test("Nessuna cache con componenti vuoti, tipizzati, in errore o controllo utente fallito", async () => {
  for (const fault of ["empty", "typed", "componentError", "modelError", "userError", "anonymous"]) {
    const s = session();
    s.state[fault] = true;
    const first = await s.run();
    assert.deepEqual(first.calls, [cold], fault);
    assertNative(first.response, s.state);
    s.state[fault] = false;
    assert.deepEqual((await s.run()).calls, [cold], fault);
  }
});

test("Recupero ordinario se il controllo, il modello o la lettura della cache falliscono", async () => {
  for (const fault of ["failCheck", "userError", "anonymous", "modelError", "corrupt"]) {
    const s = session();
    await s.run();
    if (fault === "corrupt") s.home.document[slot].text = "{";
    else s.state[fault] = true;
    s.state.version++;
    const next = await s.run();
    assert.deepEqual(next.calls, [reuse, cold], fault);
    assertNative(next.response, s.state);
    assert.equal(next.rows[0].component, 2);
  }
});

test("Errore di rete iniziale o dopo un controllo fallito, restituito senza altri tentativi", async () => {
  for (const warm of [false, true]) {
    const s = session();
    if (warm) await s.run();
    s.state.failCheck = true;
    s.state.fullError = Error("offline");
    const failed = await s.run();
    assert.deepEqual(failed.calls, warm ? [reuse, cold] : [cold]);
    assert.equal(failed.error, s.state.fullError);
    s.state.fullError = null;
    assert.deepEqual((await s.run()).calls, [cold]);
  }
});

test("Un errore sincrono di FIN senza opener non ripete la chiamata diretta", async () => {
  const s = session();
  let count = 0;
  const error = Error("FIN");
  await assert.rejects(s.run({ opener: null, success() { count++; throw error; } }), e => e === error);
  assert.equal(count, 1);
});

test("Percorso originale senza opener, digest, progetto o finestra operatore accessibile", async () => {
  for (const options of [{ opener: null }, { opener: { top: { closed: true } } },
    { opener: { get top() { throw Error("cross-origin"); } } }, { crypto: undefined }, { crypto: {} },
    { opener: { top: { location: { origin: "https://other.invalid" } } } }]) {
    const s = session();
    assert.deepEqual((await s.run(options)).calls, [full]);
    assert.equal(s.timers.size, 0);
  }
  const s = session();
  s.home.location.pathname = "/other/";
  assert.deepEqual((await s.run()).calls, [full]);
  s.home.location.pathname = "/om/";
  s.state.project = "";
  assert.deepEqual((await s.run()).calls, [full]);
});
