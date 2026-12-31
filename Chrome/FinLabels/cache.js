// Chrome serializza questa funzione per eseguirla nel mondo MAIN della sola
// scheda attiva. Restituisce al popup solo l'esito, mai il catalogo o l'utente.
function clearFinCache() {
  const { pathname, origin } = window.location;
  let home = window;
  if (/^\/graphicsBuilder\/desigo(?:\/|$)/.test(pathname)) {
    try {
      home = window.opener?.top;
      if (!home || home.closed || home.location.origin !== origin ||
          !home.location.pathname.startsWith("/om/")) return "operator";
    } catch {
      return "operator";
    }
  } else if (!pathname.startsWith("/om/")) return "unsupported";

  // Il pack 1.1 salva i componenti sul documento operatore. Il flag omonimo
  // sulla finestra del Builder va lasciato intatto.
  const page = home.document;
  let cleared = false;
  for (const name of Object.getOwnPropertyNames(page)) {
    const duration = /^__abtFinComponents_v2_(\d{4})$/.exec(name);
    if (name !== "__abtFinComponents_v1" &&
        !(duration && +duration[1] >= 1 && +duration[1] <= 1440)) continue;
    const item = Object.getOwnPropertyDescriptor(page, name)?.value;
    if (!item || typeof item.dispose !== "function" || !Object.hasOwn(item, "timer") ||
        !Number.isFinite(item.created) || !Number.isFinite(item.wall)) continue;
    // Rimuovere subito il riferimento invalida anche una lettura ancora in corso.
    if (!Reflect.deleteProperty(page, name)) return "error";
    home.clearTimeout(item.timer);
    item.dispose();
    cleared = true;
  }
  return cleared ? "cleared" : "empty";
}
