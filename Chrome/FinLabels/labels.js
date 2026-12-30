// Run in MAIN to read FIN's Polymer binding. Never change the row model or call FIN.
(() => {
  const treeSelector = "aux-panel ui-tree#equipments";
  const labelSelector = "li.finContextMenu > #itemContainer > span.label-item";
  const root = document.documentElement;
  const observed = new WeakSet();
  const previous = new WeakMap();
  const pending = new Set();
  let frame = 0;

  function tag(record, key) {
    try {
      if (!record?.hasTag?.(key)) return "";
      return record.getTag(key)?.toString().trim() || "";
    } catch {
      return "";
    }
  }

  function paint(label, mode) {
    // FIN binds a Text node. Keep that node and its parent intact for selection and drag.
    const text = label.firstChild;
    if (text?.nodeType !== Node.TEXT_NODE || text.nextSibling) return;
    const container = label.parentElement;
    const old = previous.get(label);
    if (!old && mode === "description") return;
    const original = container.getAttribute("title") ??
      (old && old.rendered === text.data ? old.original : text.data);
    const record = container.parentElement?.model?.nodeData;
    const name = mode === "description" ? "" : tag(record, "shortName");
    if (!name && !old) return;
    const description = name ? tag(record, "navName") || original : original;
    const combined = description && name !== description
      ? mode === "both" ? name + " [" + description + "]" : name + " · " + description
      : name;
    const next = name ? (mode === "name" ? name : combined) : original;

    if (name) {
      previous.set(label, {
        original, rendered: next, title: old ? old.title : label.getAttribute("title")
      });
      if (label.title !== combined) label.title = combined;
    } else if (old) {
      if (old.title === null) label.removeAttribute("title");
      else label.title = old.title;
      previous.delete(label);
    }
    if (text.data !== next) text.data = next;
  }

  function refresh() {
    frame = 0;
    const { finLabelEnabled, finLabelMode } = root.dataset;
    const mode = finLabelEnabled === "true" && ["name", "both"].includes(finLabelMode)
      ? finLabelMode : "description";
    for (const tree of pending) {
      if (tree.isConnected && tree.matches(treeSelector)) {
        for (const label of tree.querySelectorAll(labelSelector)) paint(label, mode);
      }
    }
    pending.clear();
  }

  function schedule(tree) {
    pending.add(tree);
    if (!frame) frame = requestAnimationFrame(refresh);
  }

  function attach(tree) {
    if (!observed.has(tree)) {
      observed.add(tree);
      // FIN builds subtrees lazily and sometimes reuses a row for another record.
      const rows = new MutationObserver(changes => {
        if (changes.some(change => {
          if (change.type === "attributes") return change.target.id === "itemContainer";
          if (change.type !== "characterData") return true;
          return previous.get(change.target.parentElement)?.rendered !== change.target.data;
        })) schedule(tree);
      });
      rows.observe(tree, { childList: true, subtree: true, characterData: true,
        attributes: true, attributeFilter: ["title"] });
    }
    schedule(tree);
  }

  const scan = () => document.querySelectorAll(treeSelector).forEach(attach);
  new MutationObserver(scan).observe(root, {
    attributes: true, attributeFilter: ["data-fin-label-mode", "data-fin-label-enabled"]
  });
  // Watch for panels created after startup, including the second and floating panels.
  new MutationObserver(changes => {
    for (const change of changes) {
      for (const node of change.addedNodes) {
        if (node.nodeType !== Node.ELEMENT_NODE) continue;
        if (node.matches(treeSelector)) attach(node);
        else if (node.childElementCount) node.querySelectorAll(treeSelector).forEach(attach);
      }
    }
  }).observe(root, { childList: true, subtree: true });
  scan();
})();
