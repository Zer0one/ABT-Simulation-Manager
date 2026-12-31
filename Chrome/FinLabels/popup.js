const enabled = document.querySelector("#enabled");
const modes = document.querySelector("fieldset");
function display() {
  modes.disabled = !enabled.checked;
  document.querySelector("#state").textContent = enabled.checked ? "Attiva" : "Disattiva";
}
chrome.storage.local.get({enabled: true, labelMode: "description"}).then(prefs => {
  enabled.checked = prefs.enabled !== false;
  enabled.disabled = false;
  const radios = Array.from(modes.querySelectorAll("input"));
  (radios.find(radio => radio.value === prefs.labelMode) || radios[0]).checked = true;
  display();
});
enabled.addEventListener("change", () => {
  display();
  chrome.storage.local.set({ enabled: enabled.checked });
});
modes.addEventListener("change", event => {
  chrome.storage.local.set({ labelMode: event.target.value });
});

const clearButton = document.querySelector("#clear-fin");
const cacheStatus = document.querySelector("#cache-status");
const feedback = {
  cleared: "Cache FIN svuotata. Alla prossima apertura il Builder rileggerà i componenti.",
  empty: "Cache FIN già vuota o non attiva.",
  operator: "Builder senza pagina collegata. Ripeti il comando dalla pagina operatore.",
  unsupported: "Apri la pagina operatore del PXG3 o il suo Graphics Builder.",
  error: "Impossibile svuotare la cache. Riprova dalla pagina operatore."
};

clearButton.addEventListener("click", async () => {
  clearButton.disabled = true;
  let outcome = "unsupported";
  try {
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    if (tab?.id != null && /^https?:\/\/[^/]+\/(?:om\/|graphicsBuilder\/desigo(?:[/?#]|$))/.test(tab.url)) {
      const [reply] = await chrome.scripting.executeScript({
        target: { tabId: tab.id }, world: "MAIN", func: clearFinCache
      });
      outcome = reply?.result ?? "error";
    }
  } catch {
    outcome = "error";
  } finally {
    cacheStatus.dataset.result = outcome;
    cacheStatus.textContent = feedback[outcome] ?? feedback.error;
    clearButton.disabled = false;
  }
});
