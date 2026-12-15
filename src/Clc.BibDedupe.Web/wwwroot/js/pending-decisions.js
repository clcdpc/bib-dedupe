// Shared by the standard layout and the standalone Review page.
window.pendingDecisions = (() => {
  const form = document.getElementById('signout-form');
  const { appBase, countUrl } = form.dataset;
  const dialog = document.getElementById('signout-modal');
  const modal = new bootstrap.Modal(dialog);
  const review = dialog.querySelector('a');
  const message = document.getElementById('signout-message');
  let count;
  let latest;
  let intent;
  let checking = false;
  let submitting = false;
  let confirmed = false;

  function beforeUnload(event) {
    const navigation = intent;
    intent = null;
    if (navigation && !navigation.defaultPrevented) return;
    event.preventDefault();
    event.returnValue = true;
  }

  function setCount(value) {
    count = value;
    if (count > 0) window.addEventListener('beforeunload', beforeUnload);
    else window.removeEventListener('beforeunload', beforeUnload);
  }

  function describe(current) {
    const quantity = count === 1 ? '1 decision' : count + ' decisions';
    message.textContent = current
      ? 'You have ' + quantity + ' waiting to be submitted.'
      : 'We could not confirm your current queue. The last known count was ' + quantity + '.';
  }

  async function readCount() {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 5000);
    try {
      const response = await fetch(countUrl, {
        cache: 'no-store', signal: controller.signal, headers: { 'X-Requested-With': 'XMLHttpRequest' }
      });
      if (!response.ok || response.redirected) return null;
      const data = await response.json();
      return Number.isSafeInteger(data.count) && data.count >= 0 ? data.count : null;
    } catch {
      return null;
    } finally {
      clearTimeout(timeout);
    }
  }

  function refresh() {
    const request = readCount().then(value => {
      // A sign-out check must also follow any newer refresh started while it was waiting.
      if (request !== latest) return latest;
      if (value !== null) setCount(value);
      if (dialog.classList.contains('show')) describe(value !== null);
      return value;
    });
    latest = request;
    return request;
  }

  setCount(Number(form.dataset.pendingCount));
  // Send invalidations only. Each tab reads its own authenticated queue.
  let channel;
  if ('BroadcastChannel' in window) {
    channel = new BroadcastChannel('bib-dedupe:queue:' + appBase);
    channel.onmessage = refresh;
  }
  function changed(result) {
    // A confirmed save proves at least one pending entry, even if the next
    // page fails to load. Submission reserves the whole confirmed queue.
    if (result === 'saved' && !count) setCount(1);
    if (result === 'submitted') setCount(0);
    channel?.postMessage('changed');
    return refresh();
  }

  window.addEventListener('focus', refresh);
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) refresh();
  });
  window.addEventListener('pageshow', event => {
    if (event.persisted) {
      intent = null;
      submitting = checking = false;
      refresh();
    }
  });
  // Recovery can release a reservation without any tab initiating a mutation.
  setInterval(() => { if (!document.hidden) refresh(); }, 60000);

  // A single unload can consume an intent. Check cancellation even for later
  // event listeners, and expire unused intents when the document stays put.
  function allowOnce(url, event = {}) {
    const target = new URL(url, location.href);
    if (target.origin !== location.origin || !target.pathname.startsWith(appBase) || target.hash) return;
    const path = target.pathname.slice(appBase.length);
    if (!/^(Pairs|Decisions(?:\/Batches|\/RemoveFlag)?|review(?:\/\d+\/\d+)?|Account\/SignOut)\/?$/i.test(path)) return;
    intent = event;
    setTimeout(() => { if (intent === event) intent = null; }, 250);
  }

  function navigate(url) {
    allowOnce(url);
    location.assign(url);
  }

  window.addEventListener('click', event => {
    const link = event.target.closest('a[data-app-nav]');
    if (!link || event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey ||
        event.shiftKey || event.altKey || link.hasAttribute('download') || (link.target && link.target !== '_self')) return;
    allowOnce(link.href, event);
    if (link === review) modal.hide();
  });

  window.addEventListener('submit', event => {
    const target = event.target;
    if (event.defaultPrevented || (!target.matches('form[data-app-nav]') && target !== form)) return;
    const destination = event.submitter?.formTarget || target.target;
    if (destination && destination !== '_self') return;
    allowOnce(event.submitter?.hasAttribute('formaction') ? event.submitter.formAction : target.action, event);
  });

  function signOut() {
    if (submitting || !form.reportValidity()) return;
    submitting = confirmed = true;
    modal.hide();
    try {
      form.requestSubmit();
    } finally {
      confirmed = false;
      // A no-content response can leave this page active.
      setTimeout(() => { submitting = false; }, 5000);
    }
  }

  form.addEventListener('submit', async event => {
    if (confirmed) {
      confirmed = false;
      queueMicrotask(() => { if (event.defaultPrevented) submitting = false; });
      return;
    }
    if (event.defaultPrevented) return;
    event.preventDefault();
    if (submitting || checking || dialog.classList.contains('show')) return;
    checking = true;
    const current = await refresh();
    checking = false;
    if (current === 0) {
      signOut();
    } else {
      describe(current !== null);
      modal.show();
    }
  });
  dialog.addEventListener('shown.bs.modal', () => review.focus());
  dialog.addEventListener('hidden.bs.modal', () => form.querySelector('button').focus());
  document.getElementById('signout-anyway').addEventListener('click', signOut);

  return { changed, navigate, allowOnce };
})();
