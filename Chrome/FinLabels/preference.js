// Isolated world. Persist only the two display preferences, never FIN data.
(() => {
  const modes = new Set(["description", "name", "both"]);
  const settings = { enabled: true, labelMode: "description" };
  const publish = () => {
    const root = document.documentElement.dataset;
    root.finLabelMode = modes.has(settings.labelMode) ? settings.labelMode : "description";
    root.finLabelEnabled = String(settings.enabled !== false);
  };
  const changed = new Set();
  chrome.storage.onChanged.addListener((changes, area) => {
    if (area !== "local") return;
    for (const key of Object.keys(settings)) {
      if (changes[key]) {
        changed.add(key);
        settings[key] = changes[key].newValue;
      }
    }
    publish();
  });
  chrome.storage.local.get(Object.keys(settings)).then(saved => {
    for (const key of Object.keys(settings)) {
      if (!changed.has(key) && key in saved) settings[key] = saved[key];
    }
    publish();
  });
})();
