// The standalone viewer supplies the same rows and handlers as the web grids.
async function startFinPlanGrids() {
  await Blazor.start();
  const main = document.querySelector('main');
  const popovers = document.createElement('div');
  main.prepend(popovers);
  await Blazor.rootComponents.add(popovers, 'fin-grid-popovers', {});
  const active = new Map();
  const selector = 'table[data-fin-grid]';
  const dataset = location.pathname.slice(0, location.pathname.lastIndexOf('/') + 1);
  let scheduled = false;

  function cellText(element) {
    return Array.from(element.childNodes, node => {
      if (node.nodeName === 'BR') return '\n';
      return node.textContent;
    }).join('').trim();
  }

  function readTable(table) {
    const actions = new Map();
    const allRows = Array.from(table.rows);
    const heading = allRows[0];
    const hasHeading = heading?.cells[0]?.tagName === 'TH';
    const rows = [];
    let emptyText = 'Нет записей';
    for (const row of allRows.slice(hasHeading ? 1 : 0)) {
      if (row.cells.length === 1 && row.cells[0].colSpan > 1) {
        emptyText = row.textContent.trim();
        continue;
      }
      const cells = Array.from(row.cells, (cell, i) => {
        const button = cell.querySelector('button');
        const anchor = cell.querySelector('a');
        const detail = cell.querySelector('.muted');
        const tag = cell.querySelector('.tag');
        const primary = button || anchor || tag;
        const copy = cell.cloneNode(true);
        copy.querySelector('button, a, .tag')?.remove();
        copy.querySelector('.muted')?.remove();
        const action = button ? `${rows.length}:${i}` : null;
        if (button) actions.set(action, button);
        const href = anchor && anchor.origin === location.origin && anchor.pathname.startsWith(dataset)
          ? anchor.pathname + anchor.search + anchor.hash : null;
        return {
          text: primary ? primary.textContent.trim() : cellText(copy),
          detail: detail?.textContent.trim(),
          style: tag?.className || cell.className,
          href,
          download: anchor?.hasAttribute('download') || false,
          suffix: anchor ? copy.textContent : null,
          action,
          label: button?.getAttribute('aria-label')
        };
      });
      rows.push({ style: row.className, cells });
    }
    const columnCount = rows.reduce((count, row) => Math.max(count, row.cells.length), heading?.cells.length || 0);
    const columns = Array.from({ length: columnCount }, (_, i) =>
      (hasHeading && heading.cells[i]?.textContent.trim()) || `Столбец ${i + 1}`);
    return { data: { columns, rows, emptyText }, actions };
  }

  function refresh() {
    scheduled = false;
    for (const [table, state] of active) {
      if (state.busy || (table.isConnected && !table.closest('details[name="read-preview-file"]:not([open])'))) continue;
      active.delete(table);
      state.root?.dispose().catch(console.error);
      state.host.remove();
    }
    for (const table of main.querySelectorAll(selector)) {
      if (table.closest('[hidden], details:not([open])')) continue;
      let state = active.get(table);
      if (!state) {
        const host = document.createElement('div');
        host.className = 'fin-grid';
        table.after(host);
        state = { host };
        active.set(table, state);
      }
      const version = table.innerHTML;
      if (state.busy || state.version === version) continue;
      state.busy = true;
      state.version = version;
      const { data, actions } = readTable(table);
      const stream = DotNet.createJSStreamReference(new Blob([JSON.stringify(data)]));
      const parameters = { source: stream, onAction: key => actions.get(key)?.click() };
      const update = state.root ? state.root.setParameters(parameters) :
        Blazor.rootComponents.add(state.host, 'fin-grid', parameters).then(root => { state.root = root; });
      update.catch(error => {
        state.root?.dispose().catch(console.error);
        state.root = null;
        state.host.replaceChildren();
        console.error('FinPlan grid:', error);
      }).finally(() => {
        state.busy = false;
        if (!table.isConnected || table.closest('details[name="read-preview-file"]:not([open])') ||
            table.innerHTML !== version) schedule();
      });
    }
  }

  function schedule() {
    if (scheduled) return;
    scheduled = true;
    requestAnimationFrame(refresh);
  }

  const observer = new MutationObserver(changes => {
    if (changes.some(change => !change.target.parentElement?.closest('.fin-grid') &&
                              !change.target.closest?.('.fin-grid'))) schedule();
  });
  observer.observe(main, { subtree: true, childList: true, attributes: true, attributeFilter: ['hidden', 'open', 'class'] });
  schedule();
}

startFinPlanGrids().catch(console.error);
