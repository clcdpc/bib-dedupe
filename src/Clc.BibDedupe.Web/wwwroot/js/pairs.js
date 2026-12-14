document.addEventListener('DOMContentLoaded', () => {
  const rows = document.querySelector('.pairs-table tbody');
  let press;
  rows?.addEventListener('pointerdown', (event) => {
    press = { x: event.clientX, y: event.clientY };
  });

  rows?.addEventListener('click', (event) => {
    // Chromium can send a click after dragging across blank space with no selection.
    const start = press;
    press = null;
    if (event.detail && start && Math.hypot(event.clientX - start.x, event.clientY - start.y) > 5) {
      return;
    }

    if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
      return;
    }

    const row = event.target.closest('.pairs-row');
    if (!row || event.target.closest('a, button, input, select, textarea, label, summary, [role="button"], [role="link"], [contenteditable]')) {
      return;
    }

    const selection = window.getSelection();
    if (selection && !selection.isCollapsed && selection.containsNode(row, true)) {
      return;
    }

    row.querySelector('a.review-btn[href]')?.click();
  });

  const filterForm = document.getElementById('pairsFilters');
  if (!filterForm) {
    return;
  }

  const filterInputs = filterForm.querySelectorAll('select');
  filterInputs.forEach((select) => {
    select.addEventListener('change', () => {
      if (typeof filterForm.requestSubmit === 'function') {
        filterForm.requestSubmit();
      } else {
        filterForm.submit();
      }
    });
  });
});
