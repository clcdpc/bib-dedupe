document.addEventListener('DOMContentLoaded', () => {
  const submitButton = document.getElementById('submit-decisions');
  const summaryElements = {
    total: document.getElementById('summary-total'),
    keepLeft: document.getElementById('summary-keep-left'),
    keepRight: document.getElementById('summary-keep-right'),
    notDuplicate: document.getElementById('summary-not-duplicate'),
    skip: document.getElementById('summary-skip'),
  };
  const modalElements = {
    total: document.getElementById('modal-total'),
    keepLeft: document.getElementById('modal-keep-left'),
    keepRight: document.getElementById('modal-keep-right'),
    notDuplicate: document.getElementById('modal-not-duplicate'),
    skip: document.getElementById('modal-skip'),
    unavailable: document.getElementById('modal-unavailable'),
  };
  const errorAlert = document.querySelector('[data-submit-error]');
  const confirmError = document.querySelector('[data-confirm-error]');
  const tableBody = document.querySelector('#decision-table tbody');
  const modalElement = document.getElementById('submitModal');
  const confirmButton = document.getElementById('confirm-submit');
  const submitForm = document.getElementById('submit-form');
  const removeForms = document.querySelectorAll('.remove-form');
  let pending = false;
  let submissionUncertain = false;
  let removalUncertain = false;
  let confirmedQueue = null;

  const getRows = () => Array.from(tableBody?.rows ?? []);
  const queueLocked = () => pending || removalUncertain || confirmedQueue !== null;

  const updateControls = () => {
    if (submitButton) {
      submitButton.disabled = queueLocked() || submissionUncertain || !tableBody?.rows.length;
    }
    if (confirmButton) {
      confirmButton.disabled = pending || submissionUncertain;
    }
    removeForms.forEach((form) => {
      form.querySelector('button[type="submit"]').disabled = queueLocked();
    });
  };

  const updateSummaryDisplay = (summary) => {
    if (!summaryElements.total) {
      return;
    }

    summaryElements.total.textContent = `Total: ${summary.total}`;
    summaryElements.keepLeft.textContent = `Keep Left: ${summary.keepLeft}`;
    summaryElements.keepRight.textContent = `Keep Right: ${summary.keepRight}`;
    summaryElements.notDuplicate.textContent = `Not Duplicate: ${summary.notDuplicate}`;
    summaryElements.skip.textContent = `Skip: ${summary.skip}`;
  };

  const updateModalSummary = (summary) => {
    modalElements.total.textContent = summary.total;
    modalElements.keepLeft.textContent = summary.keepLeft;
    modalElements.keepRight.textContent = summary.keepRight;
    modalElements.notDuplicate.textContent = summary.notDuplicate;
    modalElements.skip.textContent = summary.skip;
    modalElements.unavailable.textContent = `${summary.unavailable} with unavailable catalog details`;
    modalElements.unavailable.classList.toggle('d-none', summary.unavailable === 0);
  };

  const calculateSummary = (rows) => {
    const summary = {
      total: 0,
      keepLeft: 0,
      keepRight: 0,
      notDuplicate: 0,
      skip: 0,
      unavailable: 0,
    };

    rows.forEach((row) => {
      const action = Number(row.getAttribute('data-action'));
      if (!Number.isFinite(action)) {
        return;
      }

      summary.total += 1;
      if (row.dataset.unavailable === 'true') {
        summary.unavailable += 1;
      }

      switch (action) {
        case 1:
          summary.keepLeft += 1;
          break;
        case 2:
          summary.notDuplicate += 1;
          break;
        case 3:
          summary.skip += 1;
          break;
        case 4:
          summary.keepRight += 1;
          break;
        default:
          break;
      }
    });

    return summary;
  };

  const setError = (alert, message = '') => {
    if (!alert) {
      return;
    }

    alert.textContent = message;
    alert.classList.toggle('d-none', !message);
  };

  if (submitButton && modalElement) {
    const modal = new bootstrap.Modal(modalElement);

    const showSubmissionError = (message) => {
      setError(modalElement.classList.contains('show') ? confirmError : errorAlert, message);
    };

    submitButton.addEventListener('click', () => {
      if (queueLocked()) {
        return;
      }
      const rows = getRows();
      confirmedQueue = JSON.stringify(rows.map((row) => row.dataset.queueEntry));
      updateModalSummary(calculateSummary(rows));
      setError(errorAlert);
      setError(confirmError);
      updateControls();
      modal.show();
    });

    modalElement.addEventListener('hide.bs.modal', () => {
      if (confirmError?.textContent) {
        setError(errorAlert, confirmError.textContent);
        setError(confirmError);
      }
    });

    modalElement.addEventListener('hidden.bs.modal', () => {
      confirmedQueue = null;
      updateControls();
    });

    confirmButton?.addEventListener('click', async () => {
      if (!submitForm || pending || submissionUncertain || confirmedQueue === null) {
        return;
      }

      const token = submitForm.querySelector('input[name="__RequestVerificationToken"]').value;
      window.dispatchEvent(new Event('decision-start'));
      setError(confirmError);
      pending = true;
      updateControls();

      let submitted = false;
      try {
        const response = await fetch(submitForm.action, {
          method: 'POST',
          redirect: 'manual',
          headers: {
            RequestVerificationToken: token,
            'X-Requested-With': 'XMLHttpRequest',
          },
          body: new URLSearchParams({ queueSnapshot: confirmedQueue }),
        });

        const type = response.headers.get('Content-Type')?.split(';')[0].trim().toLowerCase();
        const data = type === 'application/json' ? await response.json() : null;
        if ((response.status === 400 || response.status === 409) && data?.error) {
          showSubmissionError(data.error);
          return;
        }
        if (!response.ok || data?.submitted !== true) throw new Error('Missing submission acknowledgment');
        submitted = true;
      } catch {
        // A lost acknowledgment can follow a real reservation. Require a fresh
        // view of the queue before allowing another submission.
        submissionUncertain = true;
        showSubmissionError('We could not confirm submission. Refresh Decisions and check Batch History before trying again.');
      } finally {
        window.dispatchEvent(new CustomEvent('decision-change', { detail: { pendingCount: submitted ? 0 : null } }));
        pending = false;
        updateControls();
      }
      if (submitted) {
        modal.hide();
        window.dispatchEvent(new Event('submission-reload'));
        window.location.reload();
      }
    });
  }

  removeForms.forEach((form) => {
    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      if (queueLocked()) {
        return;
      }
      setError(errorAlert);
      const body = new URLSearchParams(new FormData(form));
      window.dispatchEvent(new Event('decision-start'));
      pending = true;
      updateControls();

      let pendingCount;
      try {
        const response = await fetch(form.action, {
          method: 'POST',
          redirect: 'manual',
          headers: {
            'X-Requested-With': 'XMLHttpRequest',
          },
          body,
        });

        const type = response.headers.get('Content-Type')?.split(';')[0].trim().toLowerCase();
        const data = type === 'application/json' ? await response.json() : null;
        if ((response.status === 400 || response.status === 409) &&
            typeof data?.error === 'string' && data.error.trim() && data.removed === undefined) {
          setError(errorAlert, data.error);
          return;
        }
        if (response.status !== 200 || data?.removed !== true || data.error !== undefined ||
            data.leftBibId !== Number(body.get('leftBibId')) || data.rightBibId !== Number(body.get('rightBibId')) ||
            (data.pendingCount !== null && (!Number.isSafeInteger(data.pendingCount) || data.pendingCount < 0))) {
          throw new Error('Invalid removal acknowledgment');
        }

        pendingCount = data.pendingCount;
        const row = form.closest('tr');
        row?.remove();
        const badge = document.querySelector('.menu .badge');
        if (badge) {
          badge.textContent = Math.max(parseInt(badge.textContent || '0', 10) - 1, 0).toString();
        }

        updateSummaryDisplay(calculateSummary(getRows()));
      } catch {
        removalUncertain = true;
        const warning = document.getElementById('removal-uncertain');
        warning.hidden = false;
        warning.focus();
      } finally {
        window.dispatchEvent(new CustomEvent('decision-change', { detail: { pendingCount } }));
        pending = false;
        updateControls();
      }
    });
  });
});
