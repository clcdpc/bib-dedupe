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
  let signOutCheck;
  let postingTo;

  function setCount(value) {
    // Even a repeated count can describe a different set of decisions.
    observation++;
    count = value;
    form.setExitProtection(count === unavailable || count > 0);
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
    delete form.dataset.saveState;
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
      if (value !== unavailable) {
        // A read during a save may predate its commit. Only a subsequent
        // read can settle an unknown outcome after decision-change.
        if (form.dataset.saveState === 'uncertain') delete form.dataset.saveState;
        setCount(value);
      }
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
      signOutCheck = null;
      signOutButton.disabled = false;
      refresh();
    }
  });
  // Recovery can release a reservation without any tab initiating a mutation.
  setInterval(() => { if (!document.hidden) refresh(); }, 60000);

  window.addEventListener('submit', event => {
    if (event.defaultPrevented || !event.target.matches('form.remove-form[data-app-nav]')) return;
    if (signOutButton.disabled) return event.preventDefault();
    signOutCheck = null;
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
    } else if (current === 0 || (current === unavailable && count === 0)) {
      // CheckSignOut can sign out an empty queue or supply a current confirmation.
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
