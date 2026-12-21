"use strict";
const $ = id => document.getElementById(id);
let inventory, busy = false, connected = false;
let selection = "", beforeSessions = "", filterProject, lastProjects;
let generation = 0, lastTable, lastTaps, lastError = "";
const names = {running:"In esecuzione", paused:"In pausa", stopped:"Ferma", fault:"Da verificare"};
const tapNames = {free:"Libera", reserved:"Riservata", used:"In uso", paused:"In pausa",
  blocked:"Non disponibile", missing:"Assente"};

function node(tag, label, cls) {
  const el = document.createElement(tag);
  if (label != null) el.textContent = label;
  if (cls) el.className = cls;
  return el;
}
function button(label, fn, enabled, cls) {
  const el = node("button", label, cls);
  el.disabled = !enabled;
  el.onclick = fn;
  return el;
}
function message(text, error = false) {
  $("message").textContent = text;
  $("message").classList.toggle("error", error);
}
async function post(cmd, file) {
  const headers = {"X-ABT":"1", "Content-Type":file ? "application/octet-stream" : "application/json"};
  if (file) headers["X-Filename"] = encodeURIComponent(file.name);
  let response;
  try {
    response = await fetch(file ? "/" + cmd.op : "/api", {
      method:"POST", headers, body:file || JSON.stringify(cmd), redirect:"error",
      signal:AbortSignal.timeout(cmd.op === "status" ? 12000 : 600000)
    });
  } catch {
    throw new Error("Nessuna risposta dal server. Verifica lo stato prima di riprovare.");
  }
  if (response.status === 413) throw new Error("Archivio troppo grande.");
  const reply = await response.json().catch(() => null);
  if (!response.ok || !reply?.ok) throw new Error(reply?.error || "Risposta del server non valida.");
  return reply.data;
}
function tab(id) {
  document.querySelectorAll("nav button").forEach(b => {
    const section = b.getAttribute("aria-controls");
    b.setAttribute("aria-pressed", String(section === id));
    $(section).hidden = section !== id;
  });
  if (id !== "simulator") $("key").value = "";
}
document.querySelectorAll("nav button").forEach(b => {
  b.onclick = () => tab(b.getAttribute("aria-controls"));
});

function controls() {
  const locked = !connected || busy;
  $("project").disabled = $("open").disabled = locked;
  $("helper").disabled = busy;
  $("import").disabled = locked || inventory?.storage.busy;
  $("import").title = inventory?.storage.busy ? "Ferma tutte le VM prima di importare" : "";
  const unavailable = locked || !inventory?.image.available;
  $("key").disabled = $("save").disabled = unavailable;
  $("clear").disabled = unavailable || !inventory.image.configured;
  $("rows").inert = locked;
  $("empty-action").disabled = locked;
}
function connection(ok) {
  connected = ok;
  $("helper").dataset.state = ok ? "ok" : "error";
  $("helper").textContent = ok ? "Helper connesso" : "Helper non raggiungibile";
  controls();
}
function projectList(local) {
  const remote = inventory.remoteProject;
  const unavailable = inventory.projectId === "remote:unavailable";
  const signature = JSON.stringify([local, remote, unavailable, selection]);
  if (lastProjects === signature) return;
  const options = [];
  function add(value, name, tooltip = name, disabled = false) {
    const option = node("option", name);
    option.value = value;
    option.title = tooltip;
    option.disabled = disabled;
    options.push(option);
  }
  add("", local?.name || "Nessun progetto locale");
  if (unavailable) add(selection, "Progetto remoto non disponibile",
    "Scegli un progetto dall’elenco.", true);
  if (remote && (!unavailable || remote.id !== selection)) {
    const label = remote.cached ? "Ultimo progetto remoto" : "Progetto della GUI remota";
    const source = remote.cached
      ? "Copia dell’ultimo progetto condiviso. Lo stato delle VM è aggiornato dall’Helper."
      : "Progetto condiviso dalla GUI Windows collegata all’Helper.";
    add(remote.id, label + " · " + remote.name, remote.name + " · " + source);
  }
  add("sessions", "Sessioni e riserve");
  $("project").replaceChildren(...options);
  $("project").value = selection;
  $("project").title = options.find(o => o.value === selection)?.title || "";
  lastProjects = signature;
}
async function refresh() {
  const current = ++generation;
  try {
    const data = await post({op:"status", projectId:selection || undefined});
    if (current !== generation) return;
    if (inventory?.image.revision !== data.inventory.image.revision) $("key").value = "";
    const view = selection || data.inventory.projectId;
    if (filterProject !== view) {
      $("filter").value = "";
      $("station-table").parentElement.scrollTop = 0;
      filterProject = view;
    }
    inventory = data.inventory;
    $("version").textContent = "Linux · " + data.version;
    projectList(data.project);
    if (lastError) message("Connessione ripristinata.");
    lastError = "";
    connection(true);
    paint();
  } catch (e) {
    if (current !== generation) return;
    connection(false);
    lastError = e.message;
    message(lastError, true);
    if (!inventory) $("empty-title").textContent = "In attesa dell’Helper";
  }
}
async function command(cmd, progress, done, file) {
  if (busy || !connected) return;
  ++generation;
  busy = true;
  controls();
  message(progress);
  try {
    await post(cmd, file);
    if (cmd.op === "project") {
      selection = "";
      tab("stations");
    }
    message(done);
  } catch (e) {
    message(e.message, true);
  } finally {
    lastTable = null;
    await refresh();
    busy = false;
    controls();
  }
}
function operate(s, op, number) {
  if (op === "reset" && !confirm("Eliminare il disco di " + s.code +
      "? Le modifiche salvate andranno perse. Al prossimo avvio verrà creato un disco nuovo.")) return;
  const action = {start:"Avvio", stop:"Arresto", restart:"Riavvio", pause:"Pausa",
    resume:"Ripresa", pin:"Associazione", reset:"Ripristino"}[op];
  command({op, projectId:inventory.projectId, stationId:s.id, revision:s.revision, number},
    action + " · " + s.code + "…", s.code + " · Comando completato.");
}
function stationRow(s) {
  const r = node("tr");
  const station = node("td");
  const title = node("strong", s.code);
  title.tabIndex = 0;
  title.title = ["IP di progetto · " + (s.ip || "—"), "Device Instance · " + (s.instance ?? "—"),
    "MAC · " + s.mac, s.pid ? "PID · " + s.pid : ""].filter(Boolean).join("\n");
  station.append(title, node("small", s.model || "—"));
  const state = node("td");
  const badge = node("span", names[s.state] || "Da verificare", "state");
  badge.dataset.state = s.state;
  state.append(badge);
  if (s.reason) state.append(node("small", s.reason));
  const stopped = s.state === "stopped", running = s.state === "running", paused = s.state === "paused";
  const select = node("select");
  select.setAttribute("aria-label", "Associazione di " + s.code);
  select.append(node("option", "Automatica"));
  select.options[0].value = "";
  for (const tap of inventory.taps) {
    const own = s.pin === tap.number;
    const option = node("option", tap.name);
    option.value = tap.number;
    option.disabled = !own && (s.recovery || tap.status !== "free");
    option.selected = own;
    option.title = tap.reason || tapNames[tap.status] || "";
    select.append(option);
  }
  select.disabled = !stopped;
  select.onchange = () => {
    const next = select.value ? Number(select.value) : null;
    select.value = s.pin ?? "";
    operate(s, "pin", next);
  };
  const association = node("td");
  association.append(select);
  const actions = node("div", null, "actions");
  actions.append(
    button(stopped ? "Avvia" : "Ferma", () => operate(s, stopped ? "start" : "stop"),
      !stopped || s.canStart, stopped ? "accent" : "stop"),
    button(paused ? "Riprendi" : "Pausa", () => operate(s, paused ? "resume" : "pause"), paused || running),
    button("Riavvia", () => operate(s, "restart"), paused || running),
    button("Ripristina", () => operate(s, "reset"), s.canReset)
  );
  const commands = node("td");
  commands.append(actions);
  r.append(station, node("td", s.description || "—"), state, association, node("td", s.link || "—"), commands);
  return r;
}
function filterRows() {
  if (!inventory) return;
  const all = inventory.stations;
  const q = $("filter").value.trim().toLocaleLowerCase("it");
  let shown = 0;
  all.forEach((s, i) => {
    const match = [s.code, s.description || ""].some(text => text.toLocaleLowerCase("it").includes(q));
    $("rows").rows[i].hidden = !match;
    if (match) shown++;
  });
  const count = state => all.filter(s => s.state === state).length;
  $("counts").textContent = (q ? shown + " di " : "") + all.length + " AS · In esecuzione " +
    count("running") + " · In pausa " + count("paused");
  $("station-table").hidden = !shown;
  $("empty").hidden = !!shown;
  if (shown) return;
  let heading, detail, action, fn;
  if (all.length) {
    heading = "Nessuna stazione corrisponde al filtro";
    action = "Cancella filtro";
    fn = () => { $("filter").value = ""; filterRows(); };
  } else if (inventory.projectId === "remote:unavailable") {
    heading = "Progetto remoto non disponibile";
    detail = "Il progetto condiviso è cambiato o non è più disponibile. Scegli un progetto dall’elenco.";
    action = "Verifica di nuovo";
    fn = refresh;
  } else if (selection === "sessions") {
    heading = "Nessuna sessione o riserva";
    detail = "Qui compaiono le VM attive e le stazioni con una TAP riservata.";
    action = "Torna al progetto";
    fn = () => selectProject(beforeSessions);
  } else if (selection.startsWith("remote:")) {
    heading = "Nessuna stazione nel progetto remoto";
    action = "Verifica di nuovo";
    fn = refresh;
  } else {
    heading = "Apri un progetto ABT";
    detail = "Seleziona un file .ABTArchive per visualizzare le stazioni.";
    action = "Apri archivio…";
    fn = () => $("archive").click();
  }
  $("empty-title").textContent = heading;
  $("empty-info").textContent = detail || "";
  $("empty-action").hidden = false;
  $("empty-action").textContent = action;
  $("empty-action").onclick = fn;
}
function paint() {
  const {stations, taps, models, image} = inventory;
  // Mantiene posizione, focus e menu aperti durante gli aggiornamenti periodici.
  const tapKey = JSON.stringify(taps);
  const tableKey = JSON.stringify([inventory.projectId, stations]) + tapKey;
  if (lastTable !== tableKey) {
    $("rows").replaceChildren(...stations.map(stationRow));
    lastTable = tableKey;
    filterRows();
  }
  if (lastTaps !== tapKey) {
    $("taps").replaceChildren(...taps.map(t => {
      const row = node("tr");
      row.append(node("td", t.name), node("td", t.reason || tapNames[t.status] || "—"),
        node("td", t.owner || "—"), node("td", t.project || "—"),
        node("td", t.fixed ? "Fissa" : t.owner ? "Automatica" : "—"));
      return row;
    }));
    $("tap-count").textContent = taps.filter(t => t.status === "free").length + " di " + taps.length + " TAP libere";
    lastTaps = tapKey;
  }
  $("installed").textContent = image.available ? image.name + " · " + models.length + " modelli" : "Simulatore assente";
  $("models").textContent = models.map(m => m.model).join(" · ");
  $("key-state").textContent = !image.available ? "Importa prima il simulatore." :
    image.configured ? "Chiave configurata." : "Chiave da inserire.";
}
function selectProject(id) {
  if (id === "sessions") beforeSessions = selection;
  selection = id;
  tab("stations");
  connected = false;
  controls();
  refresh();
}
$("project").onchange = () => selectProject($("project").value);
$("helper").onclick = refresh;
$("filter").oninput = filterRows;
$("open").onclick = () => $("archive").click();
$("import").onclick = () => $("runtime").click();
for (const id of ["archive", "runtime"]) {
  $(id).onchange = () => {
    const file = $(id).files[0];
    $(id).value = "";
    if (!file) return;
    if (id === "archive") command({op:"project"}, "Apertura archivio…", "Progetto aperto.", file);
    else if (!inventory.image.available || confirm("Sostituire il simulatore? Dovrai reinserire la chiave."))
      command({op:"runtime"}, "Importazione simulatore…", "Simulatore importato.", file);
  };
}
function setKey(clear) {
  if (!clear && !$("key").value.trim()) return message("Inserisci la chiave del simulatore.", true);
  const value = clear ? undefined : $("key").value;
  $("key").value = "";
  command({op:clear ? "keyClear" : "keySet", imageId:inventory.image.id, revision:inventory.image.revision, value},
    "Aggiornamento chiave…", clear ? "Chiave rimossa." : "Chiave configurata.");
}
$("save").onclick = () => setKey(false);
$("clear").onclick = () => setKey(true);
$("key").onkeydown = e => { if (e.key === "Enter") setKey(false); };
window.addEventListener("pagehide", () => { $("key").value = ""; });
let polling = false;
async function poll() {
  if (busy || polling || document.hidden) return;
  polling = true;
  try { await refresh(); } finally { polling = false; }
}
document.addEventListener("visibilitychange", poll);
setInterval(poll, 4000);
poll();
