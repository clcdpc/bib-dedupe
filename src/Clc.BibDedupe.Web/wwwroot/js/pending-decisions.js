// Shared by the standard layout and the standalone Review page.
(() => {
  const form = document.getElementById('signout-form');
  const signOutButton = form.querySelector('button');
  const signOutError = document.getElementById('signout-error');
  const { appBase, countUrl, signoutUrl } = form.dataset;
  const dialog = document.getElementById('signout-modal');
  const modal = new bootstrap.Modal(dialog);
  const review = dialog.querySelector('a');
  const message = document.getElementById('signout-message');
  const signedOut = Symbol('signed out');
  const unavailable = Symbol('pending count unavailable');
  let count;
  let latest;
  let observation = 0;
  let mutationStart;
  let intent;
  let signOutCheck;
  let postingTo;

  function beforeUnload(event) {
    const navigation = intent;
    intent = null;
    if (navigation && !navigation.source.defaultPrevented &&
        !navigation.attempt?.defaultPrevented && !navigation.attempt?.signal.aborted) return;
    event.preventDefault();
    event.returnValue = true;
  }

  function setCount(value) {
    // Even a repeated count can describe a different set of decisions.
    observation++;
    count = value;
    if (count === unavailable || count > 0) window.addEventListener('beforeunload', beforeUnload);
    else window.removeEventListener('beforeunload', beforeUnload);
  }

  function describe(current) {
    if (count === unavailable) {
      message.textContent = 'We could not confirm your current queue.';
      return;
    }
    const quantity = count === 1 ? '1 decision' : count + ' decisions';
    message.textContent = current
      ? 'You have ' + quantity + ' waiting to be submitted.'
      : 'We could not confirm your current queue. The last known count was ' + quantity + '.';
  }

  async function readCount() {
    let timeout;
    try {
      const controller = new AbortController();
      timeout = setTimeout(() => controller.abort(), 5000);
      const response = await fetch(countUrl, {
        cache: 'no-store', signal: controller.signal, headers: { 'X-Requested-With': 'XMLHttpRequest' }
      });
      if (response.redirected) return unavailable;
      if (response.status === 401) return signedOut;
      if (!response.ok) return unavailable;
      const data = await response.json();
      return Number.isSafeInteger(data.count) && data.count >= 0 ? data.count : unavailable;
    } catch {
      return unavailable;
    } finally {
      clearTimeout(timeout);
    }
  }

  function clearSession() {
    // Superseded reads must also tell any waiting confirmation to stop.
    latest = signedOut;
    intent = null;
    setCount(null);
    modal.hide();
    message.textContent = '';
    signOutError.hidden = true;
    return signedOut;
  }

  function refresh() {
    const request = readCount().then(value => {
      // A sign-out check must also follow any newer refresh started while it was waiting.
      if (request !== latest) return latest;
      if (value === signedOut) return clearSession();
      if (value !== unavailable) setCount(value);
      if (dialog.classList.contains('show')) {
        if (value === 0) modal.hide();
        else describe(value !== unavailable);
      }
      return value;
    });
    latest = request;
    return request;
  }

  // Send invalidations only. Each tab reads its own authenticated queue.
  let channel;
  if ('BroadcastChannel' in window) {
    channel = new BroadcastChannel('bib-dedupe:queue:' + appBase);
    channel.onmessage = refresh;
  }

  function starting(event) {
    if (event.defaultPrevented) return;
    mutationStart = observation;
    signOutCheck = null;
    latest = null;
    modal.hide();
  }

  async function notifyTabs() {
    try {
      await channel?.postMessage('changed');
    } catch (error) {
      console.warn('Could not synchronize pending decisions.', error);
    }
  }

  function changed(event) {
    const { detail } = event;
    // A confirmed save proves at least one pending entry, even if the next
    // page fails to load. Submission reserves the whole confirmed queue.
    if (detail?.saved && count === 0) setCount(1);
    const remaining = detail?.pendingCount;
    // Delivery order cannot tell us which write committed last. If a read
    // intervened, keep positive protection until a new read settles the conflict.
    if (count !== null && Number.isSafeInteger(remaining) && remaining >= 0 &&
        (observation === mutationStart || count === 0)) setCount(remaining);
    refresh();
    notifyTabs();
  }

  window.addEventListener('focus', refresh);
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) refresh();
  });
  window.addEventListener('pageshow', event => {
    if (event.persisted) {
      intent = null;
      signOutCheck = null;
      signOutButton.disabled = false;
      refresh();
    }
  });
  // Recovery can release a reservation without any tab initiating a mutation.
  setInterval(() => { if (!document.hidden) refresh(); }, 60000);

  // A single unload can consume an intent. Check cancellation even for later
  // event listeners, and expire unused intents when the document stays put.
  function allowOnce(url, event) {
    intent = null;
    const target = new URL(url, location.href);
    if (target.origin !== location.origin || !target.pathname.startsWith(appBase)) return;
    // A fragment (even an empty #) on the current document won't unload it.
    if (target.href.includes('#') && target.pathname === location.pathname &&
        target.search === location.search) return;
    const path = target.pathname.slice(appBase.length);
    if (path && !/^(Pairs|Decisions(?:\/Batches|\/Remove|\/RemoveFlag)?|review(?:\/\d+\/\d+)?)\/?$/i.test(path)) return;
    expectNavigation(event);
  }

  function expectNavigation(event) {
    const next = { source: event };
    intent = next;
    setTimeout(() => { if (intent === next) intent = null; }, 250);
  }

  // A Navigation API handler may cancel the navigation after the click or
  // submit succeeded. Never transfer that exemption to a second attempt.
  window.navigation?.addEventListener('navigate', event => {
    if (!intent) return;
    if (intent.attempt) intent = null;
    else intent.attempt = event;
  });

  window.addEventListener('app-navigation', event => allowOnce(event.detail, event));
  // Submission reloads this document directly, regardless of its MVC route spelling.
  window.addEventListener('submission-reload', expectNavigation);

  window.addEventListener('click', event => {
    const link = event.target.closest('a[data-app-nav]');
    if (!link || event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey ||
        event.shiftKey || event.altKey || link.hasAttribute('download') || (link.target && link.target !== '_self')) return;
    allowOnce(link.href, event);
    if (link === review) modal.hide();
  });

  window.addEventListener('submit', event => {
    const target = event.target;
    if (event.defaultPrevented || !target.matches('form[data-app-nav]')) return;
    if (target.matches('.remove-form')) {
      if (signOutButton.disabled) return event.preventDefault();
      signOutCheck = null;
    }
    const destination = event.submitter?.formTarget || target.target;
    if (destination && destination !== '_self') return;
    allowOnce(event.submitter?.hasAttribute('formaction') ? event.submitter.formAction : target.action, event);
  });

  function reconcileConfirmation(attempt, pending) {
    if (count === null) return signedOut;
    // The server required confirmation. Neither a completed nor an in-flight
    // overlapping read can clear it. Supersede both with a post-conflict read.
    const overlap = observation !== attempt.observation || latest !== attempt.lastRead;
    // An unavailable check invalidates an earlier zero, but retains a known positive.
    if (pending !== unavailable || count === 0) setCount(pending);
    return overlap ? refresh() : pending;
  }

  async function postSignOut(event) {
    if (event.defaultPrevented || event.target !== form) return;
    event.preventDefault();
    if (signOutButton.disabled) return;
    signOutButton.disabled = true;
    signOutError.hidden = true;
    const recheck = postingTo === form.action;
    const attempt = { observation, lastRead: latest };
    signOutCheck = attempt;
    try {
      // Only explicit approval goes straight to SignOut. A zero GET can be
      // stale by the time the server receives the POST.
      const response = await fetch(postingTo, {
        method: 'POST', body: new URLSearchParams(new FormData(form)), redirect: 'manual',
        headers: { 'X-Requested-With': 'XMLHttpRequest' }
      });
      if (response.status === 401) {
        clearSession();
        signOutButton.disabled = false;
        return;
      }
      if (!response.ok) throw new Error('Sign-out failed');
      const data = await response.json();
      signOutButton.disabled = false;
      if (data.signedOut === true) {
        clearSession();
        notifyTabs();
        location.assign(appBase);
        return;
      }
      if (!recheck) throw new Error('Sign-out was not confirmed');
      const pending = data.unavailable === true ? unavailable : data.count;
      if (pending !== unavailable && (!Number.isSafeInteger(pending) || pending <= 0)) {
        throw new Error('Invalid pending count');
      }
      // The POST is finished. A write can now cancel the intent while
      // signOutCheck still prevents a duplicate sign-out.
      const current = await reconcileConfirmation(attempt, pending);
      if (signOutCheck !== attempt || current === 0 || current === signedOut) return;
      describe(current !== unavailable);
      modal.show();
    } catch {
      signOutButton.disabled = false;
      if (signOutCheck !== attempt) return;
      signOutError.hidden = false;
      signOutButton.focus();
    } finally {
      if (signOutCheck === attempt) signOutCheck = null;
    }
  }

  function signOut(destination) {
    if (signOutButton.disabled) return;
    modal.hide();
    postingTo = destination;
    // Let validation and other submit handlers cancel before sending the form.
    window.addEventListener('submit', postSignOut);
    try {
      if (typeof form.requestSubmit === 'function') form.requestSubmit();
      else signOutButton.click();
    } finally {
      window.removeEventListener('submit', postSignOut);
      postingTo = null;
    }
  }

  async function checkSignOut(event) {
    if (postingTo || event.defaultPrevented) return;
    event.preventDefault();
    if (signOutButton.disabled || signOutCheck || document.body.classList.contains('modal-open')) return;
    const check = refresh();
    signOutCheck = check;
    const current = await check;
    if (signOutCheck !== check) return;
    signOutCheck = null;
    if (count === null) {
      location.assign(appBase);
    } else if (current === 0) {
      signOut(form.action);
    } else {
      describe(current !== unavailable);
      modal.show();
    }
  }
  // Another dialog takes over immediately. Keep the count refresh, but discard its sign-out action.
  document.addEventListener('show.bs.modal', event => {
    if (event.target !== dialog) signOutCheck = null;
  });
  dialog.addEventListener('shown.bs.modal', () => review.focus());
  dialog.addEventListener('hidden.bs.modal', () => signOutButton.focus());
  document.getElementById('signout-anyway').addEventListener('click', () => signOut(signoutUrl));

  // Install the enhancement only after all its controls are ready. Until then
  // a normal POST checks the authenticated queue and renders the same choices.
  form.addEventListener('submit', checkSignOut);
  window.addEventListener('decision-start', starting);
  window.addEventListener('decision-change', changed);
  const initial = form.dataset.pendingCount;
  setCount(/^\d+$/.test(initial) && Number.isSafeInteger(Number(initial)) ? Number(initial) : unavailable);
  // The script can finish loading in the middle of a guarded write.
  mutationStart = observation;
  // A mutation can happen between rendering and subscription, even during parsing.
  refresh();
})();
