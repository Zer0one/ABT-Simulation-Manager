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
