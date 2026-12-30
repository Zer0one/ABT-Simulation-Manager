// Called only by Graphics Builder's initial component loader, never a generic request cache.
(function loadCatalog(queries, success, failure) {
  "use strict";
  const api = finstack;
  const slot = "__abtFinComponents_v1";
  const lifetime = 120000;
  const contextQueries = ["finGetCurrentUser()"];
  const project = api.projectName;
  let home, page;
  const status = code => console.info("[FIN catalog] " + code);
  const ordinary = () => api.evalAll(queries, success, failure);
  try {
    home = window.opener?.top;
    if (project && home && !home.closed && home.location.origin === location.origin &&
        home.location.pathname.startsWith("/om/") && window.crypto?.subtle) page = home.document;
  } catch (_) { /* A cross-origin opener is not a cache scope. */ }
  if (!page) { status("direct"); return ordinary(); }

  function current() {
    try {
      return !home.closed && home.document === page && home.location.origin === location.origin &&
        home.location.pathname.startsWith("/om/") && api.projectName === project;
    } catch (_) { return false; }
  }

  function invalidate() {
    const entry = page[slot];
    if (entry) {
      home.clearTimeout(entry.timer);
      entry.dispose();
      delete page[slot];
    }
  }

  // Never reuse on explicit reload, library edits or a second load in this editor.
  if (e.loaded || window[slot]) {
    invalidate();
    return ordinary();
  }
  window[slot] = true;

  // Only JSON data that survives a lossless round trip can enter the cache.
  function serialize(rows) {
    if (!Array.isArray(rows) || rows.length === 0) throw Error("empty");
    return JSON.stringify(rows, function (key, v) {
      const o = this[key];
      if (v !== o || o === undefined || typeof o === "function" || typeof o === "symbol" ||
          (typeof o === "number" && (!Number.isFinite(o) || Object.is(o, -0))) ||
          (o && typeof o === "object" && !Array.isArray(o) &&
            Object.getPrototypeOf(o) !== Object.prototype && Object.getPrototypeOf(o) !== null)) {
        throw Error("non-JSON");
      }
      return v;
    });
  }

  // Never place user or project records in the opener. Keep a digest only.
  async function signature(grids) {
    if (grids.length !== contextQueries.length || grids.some(g => !g || g.isErrorGrid)) throw Error("scope");
    const rows = grids.map(g => g.toObj());
    if (rows.some(list => !Array.isArray(list) || !list.length) || !(rows[0][0].id || rows[0][0].username || rows[0][0].name)) throw Error("scope");
    const bytes = new TextEncoder().encode(JSON.stringify([project, navigator.language, rows]));
    const digest = await crypto.subtle.digest("SHA-256", bytes);
    return Array.from(new Uint8Array(digest)).join(".");
  }

  function usable(item) {
    if (!current() || !item || item !== page[slot] || item.project !== project ||
        item.address !== home.location.href || item.identity !== home.finstack?.device?.currentUser) return false;
    const age = home.performance.now() - item.created;
    const wall = Date.now() - item.wall;
    return age >= 0 && age < lifetime && wall >= 0 && wall < lifetime;
  }

  // FIN still receives its original typed component and model grids.
  function cold() {
    if (!current()) return ordinary();
    invalidate();
    const item = { project, address: home.location.href, identity: home.finstack?.device?.currentUser,
      created: home.performance.now(), wall: Date.now() };
    const events = ["pagehide", "offline", "hashchange", "popstate"];
    for (const event of events) home.addEventListener(event, invalidate);
    item.dispose = () => { for (const event of events) home.removeEventListener(event, invalidate); };
    page[slot] = item;
    const started = performance.now();
    status("full");
    item.timer = home.setTimeout(() => { if (page[slot] === item) invalidate(); }, lifetime);
    // The user and catalog must be read in the very same authorized request.
    return api.evalAll([...queries, ...contextQueries], response => {
      let text, key;
      try {
        if (usable(item) && response.result.length === 3 && !response.result.some(g => g.isErrorGrid)) {
          text = serialize(response.result[0].toObj());
          key = signature(response.result.slice(2));
        }
      } catch (_) { text = null; status("not serializable"); }
      if (text) key.then(value => {
        if (usable(item)) { item.key = value; item.text = text; status("ready"); }
      }).catch(() => { status("context unavailable"); if (page[slot] === item) invalidate(); });
      else if (page[slot] === item) invalidate();
      status("received " + Math.round(performance.now()-started) + " ms");
      success({ result: response.result.slice(0, 2) });
    }, failure);
  }

  const item = page[slot];
  if (!usable(item) || !item.text || !item.key) return cold();
  const started = performance.now();
  // No cached row is given to the Builder before a fresh authorized check. Never cache models.
  return Promise.resolve().then(() => api.evalAll([queries[1], ...contextQueries])).then(async r => {
    const model = r.result[0];
    const key = await signature(r.result.slice(1));
    if (!model || model.isErrorGrid || key !== item.key || !usable(item)) return null;
    const rows = JSON.parse(item.text);
    return { result: [{ isErrorGrid: false, toObj: () => rows }, model] };
  }).catch(() => null).then(response => {
    if (!response) return cold();
    status("reuse " + Math.round(performance.now()-started) + " ms");
    success(response);
    return response;
  });
})
