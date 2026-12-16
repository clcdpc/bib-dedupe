// Supplement the rendered count. Neither sign-out nor queue writes wait for this script.
(() => {
  const { appBase, countUrl } = document.currentScript.dataset;
  let channel;
  try {
    channel = new BroadcastChannel('bib-dedupe:queue:' + appBase);
  } catch {
    // Storage restrictions can disable broadcasts. Lifecycle refreshes still work.
  }

  async function notifyTabs() {
    try {
      await channel?.postMessage('changed');
    } catch {
      // Each tab can still check its own queue.
    }
  }

  // The anonymous landing page is reached after the server clears the cookie.
  if (!countUrl) {
    notifyTabs();
    return;
  }

  let generation = 0;
  async function refresh() {
    const request = ++generation;
    try {
      const response = await fetch(countUrl, {
        cache: 'no-store', redirect: 'manual', signal: AbortSignal.timeout(5000),
        headers: { 'X-Requested-With': 'XMLHttpRequest' }
      });
      // Only a direct 401 confirms the session ended. Other failures change nothing.
      if (!response.ok && response.status !== 401) return;
      const count = response.status === 401 ? null : (await response.json()).count;
      if (request !== generation || (response.ok && (!Number.isSafeInteger(count) || count < 0))) return;
      window.dispatchEvent(new CustomEvent('pending-count', { detail: count }));

      const message = document.getElementById('pending-message');
      if (message) {
        const button = document.querySelector('#signout-form button');
        button.hidden = count === null;
        button.textContent = count ? 'Sign out anyway' : 'Sign out';
        message.textContent = count === null ? 'You are signed out.' :
          'You have ' + (count || 'no') + (count === 1 ? ' decision' : ' decisions') + ' waiting to be submitted.';
      }
    } catch {
      // Retain the last known state until a successful refresh.
    }
  }

  if (channel) channel.onmessage = refresh;
  window.addEventListener('decision-start', () => { generation++; });
  window.addEventListener('decision-change', () => {
    notifyTabs();
    refresh();
  });
  window.addEventListener('focus', refresh);
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) refresh();
  });
  window.addEventListener('pageshow', event => {
    if (event.persisted) refresh();
  });
  // Recovery can release a reservation without a local mutation.
  setInterval(() => { if (!document.hidden) refresh(); }, 60000);
  refresh();
})();
