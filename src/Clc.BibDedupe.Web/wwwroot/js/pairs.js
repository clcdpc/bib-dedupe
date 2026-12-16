document.addEventListener('DOMContentLoaded', () => {
  const rows = document.querySelector('.pairs-table tbody');
  const interactive = 'a, button, input, select, textarea, label, summary, [role="button"], [role="link"], [contenteditable]';
  const isPlainClick = event => event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey;
  let press;

  document.addEventListener('pointerdown', (event) => {
    press = null;
    const row = event.target.closest('.pairs-row');
    if (event.isPrimary && isPlainClick(event) && rows?.contains(row) && !event.target.closest(interactive)) {
      // Selection is live. Keep its endpoints so a later badge click can leave it unchanged.
      const { anchorNode, anchorOffset, focusNode, focusOffset } = window.getSelection() ?? {};
      press = {
        row, id: event.pointerId, x: event.clientX, y: event.clientY,
        selection: { anchorNode, anchorOffset, focusNode, focusOffset }
      };
    }
  });

  // A drag stays disqualified even if it leaves the table and returns to its start.
  // Keep an eligible press through pointerup for the browser's subsequent click.
  function trackPress(event) {
    if (!press || event.pointerId !== press.id) {
      return;
    }
    const movedTooFar = sample => Math.hypot(sample.clientX - press.x, sample.clientY - press.y) > 5;
    if (event.type === 'pointercancel' || movedTooFar(event) || event.getCoalescedEvents?.().some(movedTooFar) ||
        (event.type === 'pointerup' && !press.row.contains(event.target))) {
      press = null;
    }
  }
  document.addEventListener('pointermove', trackPress);
  document.addEventListener('pointerup', trackPress);
  document.addEventListener('pointercancel', trackPress);
  window.addEventListener('blur', () => { press = null; });

  rows?.addEventListener('click', (event) => {
    if (!press || !event.detail || (event.pointerId != null && event.pointerId !== press.id)) {
      return;
    }
    const { row, selection: initial } = press;
    press = null;
    if (event.defaultPrevented || !isPlainClick(event) || !row.contains(event.target) || event.target.closest(interactive)) {
      return;
    }

    const selection = window.getSelection();
    if (selection && !selection.isCollapsed && selection.containsNode(row, true) &&
        (selection.anchorNode !== initial.anchorNode || selection.anchorOffset !== initial.anchorOffset ||
         selection.focusNode !== initial.focusNode || selection.focusOffset !== initial.focusOffset)) {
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
        window.dispatchEvent(new CustomEvent('app-navigation', { detail: filterForm.action }));
        filterForm.submit();
      }
    });
  });
});
