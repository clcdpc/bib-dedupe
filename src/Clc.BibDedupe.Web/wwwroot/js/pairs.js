document.querySelector('.pairs-table tbody')?.addEventListener('click', (event) => {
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

document.addEventListener('DOMContentLoaded', () => {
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
