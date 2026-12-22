'use strict';

// La scheda rimane fuori dall’elenco, che viene ricreato durante gli aggiornamenti.
function createStationPopover({ el, list, hideTips, context }) {
  const panel = el('div', 'station-popover');
  panel.id = 'station-popover';
  panel.hidden = true;
  panel.setAttribute('popover', 'manual');
  panel.setAttribute('role', 'dialog');
  panel.setAttribute('aria-labelledby', 'station-popover-title');
  const heading = el('div', 'station-heading');
  const title = el('strong');
  title.id = 'station-popover-title';
  const dismiss = el('button', 'popover-close', '×');
  dismiss.type = 'button';
  dismiss.setAttribute('aria-label', 'Chiudi dettagli AS');
  heading.append(title, dismiss);
  const fields = el('div', 'station-fields');
  const foot = el('div', 'station-copy-bar');
  const message = el('span', 'sub');
  message.setAttribute('role', 'status');
  const manual = el('textarea', 'station-manual-copy');
  manual.readOnly = true;
  manual.hidden = true;
  manual.setAttribute('aria-label', 'Testo da copiare');
  let active = null, feedbackTimer, lastButton;

  function copyButton(label, all = false) {
    const button = el('button', all ? 'copy-all' : 'copy-field');
    button.type = 'button';
    button.setAttribute('aria-label', label);
    button.title = label;
    const ns = 'http://www.w3.org/2000/svg';
    const icon = document.createElementNS(ns, 'svg');
    icon.setAttribute('viewBox', '0 0 24 24');
    icon.setAttribute('aria-hidden', 'true');
    const path = document.createElementNS(ns, 'path');
    path.setAttribute('d', 'M9 9h11v12H9z M15 6V3H4v12h2');
    icon.append(path);
    button.append(icon);
    if (all) button.append(label);
    return button;
  }

  const copyAll = copyButton('Copia tutto', true);
  foot.append(message, copyAll);
  panel.append(heading, fields, foot, manual);
  document.body.append(panel);

  function clearFeedback() {
    clearTimeout(feedbackTimer);
    lastButton?.classList.remove('copied');
    lastButton = null;
    message.textContent = '';
    manual.hidden = true;
    manual.value = '';
  }

  async function copy(button) {
    const current = active;
    const text = button === copyAll
      ? [title.textContent, ...current.rows.map(r => r.label + '\t' + r.value.textContent)].join('\n')
      : button.previousElementSibling.textContent;
    clearFeedback();
    lastButton = button;
    try {
      await navigator.clipboard.writeText(text);
      if (current !== active || lastButton !== button) return;
      button.classList.add('copied');
      message.textContent = button === copyAll ? 'Dati copiati' : 'Valore copiato';
      feedbackTimer = setTimeout(clearFeedback, 1600);
    } catch {
      if (current !== active || lastButton !== button) return;
      message.textContent = 'Copia il testo selezionato';
      manual.value = text;
      manual.hidden = false;
      position();
      manual.focus({ preventScroll: true });
      manual.select();
    }
  }

  function close(restore = false) {
    if (!active) return;
    const { anchor } = active;
    if (panel.hidePopover && panel.matches(':popover-open')) panel.hidePopover();
    panel.hidden = true;
    anchor.setAttribute('aria-expanded', 'false');
    clearFeedback();
    if (restore && anchor.isConnected) anchor.focus({ preventScroll: true });
    active = null;
  }

  function position() {
    if (!active) return;
    const rect = active.anchor.getBoundingClientRect();
    const area = list.closest('main').getBoundingClientRect();
    if (!rect.width || rect.bottom <= Math.max(0, area.top) || rect.top >= Math.min(innerHeight, area.bottom)) {
      close();
      return;
    }
    const gap = 8;
    const edge = document.documentElement.clientWidth - gap;
    const { width, height } = panel.getBoundingClientRect();
    let x = rect.right + gap, y = rect.top + (rect.height - height) / 2;
    if (x + width > edge) {
      x = Math.min(rect.left, edge - width);
      const above = rect.top - gap, below = innerHeight - rect.bottom - gap;
      y = below >= height || below >= above ? rect.bottom + gap : above - height;
    }
    panel.style.left = Math.max(gap, x) + 'px';
    panel.style.top = Math.max(gap, Math.min(y, innerHeight - height - gap)) + 'px';
  }

  // Usa i valori dell’anteprima, inclusi PID su Linux e seriale rilevato o stimato.
  // Aggiorna solo ciò che cambia per conservare selezione del testo e focus.
  function sync() {
    if (!active) return;
    if (active.context !== context()) return close();
    if (!active.anchor.isConnected) {
      const row = Array.from(list.children).find(item => item.dataset.station === active.id);
      if (!row) return close();
      active.anchor = row.querySelector('.station-code');
    }
    const anchor = active.anchor;
    anchor.setAttribute('aria-expanded', 'true');
    const code = anchor.dataset.code;
    if (title.textContent !== code) title.textContent = code;
    Array.from(anchor.nextElementSibling.children).forEach((line, i) => {
      const text = line.lastElementChild.textContent;
      let field = active.rows[i];
      if (!field) {
        const label = line.firstElementChild.textContent;
        const row = el('div', 'station-field');
        field = { label, value: el('b'), button: copyButton('Copia ' + label) };
        active.rows.push(field);
        row.append(el('span', 'sub', label), field.value, field.button);
        fields.append(row);
      }
      if (field.value.textContent === text) return;
      field.value.textContent = text;
      field.button.disabled = !text || /^(—|Non indicat[oa]|Non disponibile|Non verificato|In attesa)$/.test(text);
    });
    position();
  }

  function toggle(anchor) {
    if (active?.anchor === anchor) return close(true);
    close();
    hideTips();
    fields.replaceChildren();
    active = { anchor, id: anchor.closest('[data-station]').dataset.station, context: context(), rows: [] };
    panel.hidden = false;
    panel.showPopover?.();
    sync();
    panel.scrollTop = 0;
    dismiss.focus({ preventScroll: true });
  }

  function outside(event) {
    if (active && !panel.contains(event.target) && !active.anchor.contains(event.target)) close();
  }
  dismiss.addEventListener('click', () => close(true));
  panel.addEventListener('click', event => {
    const button = event.target.closest('.copy-field,.copy-all');
    if (button && !button.disabled) copy(button);
  });
  document.addEventListener('pointerdown', outside);
  document.addEventListener('focusin', outside);
  document.addEventListener('keydown', event => {
    if (active && event.key === 'Escape') {
      event.preventDefault();
      close(true);
    }
  });
  window.addEventListener('resize', position);
  window.addEventListener('scroll', event => {
    if (active && !panel.contains(event.target)) position();
  }, true);
  window.addEventListener('pagehide', () => close());
  return { toggle, sync, close, get open() { return Boolean(active); } };
}
