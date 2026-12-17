(function () {
    const TAGS = {
        "LDR": "Leader", "001": "Control Number", "005": "Date/Time of Latest Transaction",
        "006": "Additional Material Characteristics", "007": "Physical Description Fixed Field",
        "008": "Fixed-Length Data Elements", "010": "LCCN", "016": "National Bibliographic Agency Control Number",
        "017": "Copyright Registration Number", "020": "ISBN", "022": "ISSN",
        "024": "Other Standard Identifier", "035": "System Control Number", "040": "Cataloging Source",
        "041": "Language Code", "050": "LC Call Number", "082": "Dewey Number",
        "100": "Main Entry—Personal Name", "110": "Main Entry—Corporate Name",
        "111": "Main Entry—Meeting Name", "130": "Uniform Title", "240": "Uniform Title",
        "245": "Title Statement", "246": "Varying Form of Title", "250": "Edition Statement",
        "260": "Publication, Distribution, etc.", "264": "Production/Publication/Distribution/Manufacture/Copyright",
        "300": "Physical Description", "336": "Content Type", "337": "Media Type", "338": "Carrier Type",
        "490": "Series Statement", "500": "General Note", "504": "Bibliography Note", "505": "Formatted Contents Note",
        "520": "Summary", "538": "System Details Note", "546": "Language Note",
        "600": "Subject Added Entry—Personal", "610": "Subject Added Entry—Corporate",
        "611": "Subject Added Entry—Meeting", "630": "Subject Added Entry—Uniform Title",
        "650": "Subject Added Entry—Topical", "651": "Subject Added Entry—Geographic", "655": "Index Term—Genre/Form",
        "700": "Added Entry—Personal", "710": "Added Entry—Corporate", "711": "Added Entry—Meeting",
        "730": "Added Entry—Uniform Title", "740": "Added Entry—Uncontrolled Title",
        "776": "Additional Physical Form", "780": "Preceding Entry", "785": "Succeeding Entry",
        "830": "Series Added Entry—Uniform Title", "852": "Location", "856": "Electronic Location and Access",
        "880": "Alternate Graphic Representation", "886": "Foreign MARC"
    };

    const SUBF = {
        "010": { a: "LCCN" },
        "020": { a: "ISBN", c: "Terms of availability", q: "Qualifying information", z: "Canceled/invalid ISBN", "6": "Linkage", "8": "Field link and sequence number" },
        "022": { a: "ISSN", l: "ISSN-L", m: "Canceled ISSN-L", y: "Incorrect ISSN", z: "Canceled ISSN", "2": "Source", "6": "Linkage", "8": "Field link and sequence number" },
        "035": { a: "System control number", z: "Canceled/invalid control number", "6": "Linkage", "8": "Field link and sequence number" },
        "040": { a: "Original cataloging agency", b: "Language of cataloging", e: "Description conventions", c: "Transcribing agency", d: "Modifying agency", f: "Subject heading/thesaurus conventions", g: "Other conventions", "6": "Linkage", "8": "Field link and sequence number" },
        "041": { a: "Language code of text/sound track", b: "Language code of summary/abstract", h: "Original language" },
        "050": { a: "Classification number", b: "Item number", "3": "Materials specified" },
        "082": { a: "Classification number", b: "Item number", "2": "Edition number" },
        "100": { a: "Personal name", b: "Numeration", c: "Titles and other words", d: "Dates", e: "Relator term", f: "Date of a work", g: "Miscellaneous information", q: "Fuller form of name", u: "Affiliation", 0: "Authority record control number", 1: "Real world object URI", 4: "Relationship", 6: "Linkage", 8: "Field link and sequence number" },
        "110": { a: "Corporate name", b: "Subordinate unit", e: "Relator term" },
        "111": { a: "Meeting name", c: "Location of meeting", d: "Date of meeting", e: "Subordinate unit" },
        "245": { a: "Title", b: "Remainder of title", c: "Statement of responsibility", f: "Inclusive dates", g: "Bulk dates", h: "Medium", k: "Form", l: "Language", n: "Number of part/section", p: "Name of part/section", s: "Version", "6": "Linkage", "8": "Field link and sequence number" },
        "246": { a: "Varying form of title", b: "Remainder of title", i: "Display text", n: "Number of part/section", p: "Name of part/section" },
        "250": { a: "Edition statement", b: "Remainder of edition statement" },
        "260": { a: "Place of publication", b: "Publisher", c: "Date of publication", e: "Place of manufacture", f: "Manufacturer", g: "Date of manufacture", "3": "Materials specified" },
        "264": { a: "Place", b: "Publisher", c: "Date", "3": "Materials specified" },
        "300": { a: "Extent", b: "Other physical details", c: "Dimensions", e: "Accompanying material", f: "Type of unit", g: "Size", 3: "Materials specified" },
        "336": { a: "Content type term", b: "Content type code", "2": "Source" },
        "337": { a: "Media type term", b: "Media type code", "2": "Source" },
        "338": { a: "Carrier type term", b: "Carrier type code", "2": "Source" },
        "490": { a: "Series statement", v: "Volume/sequential designation", x: "ISSN" },
        "500": { a: "Note" },
        "504": { a: "Bibliography, etc. note" },
        "505": { a: "Formatted contents", t: "Title of a work", r: "Statement of responsibility", g: "Miscellaneous information" },
        "520": { a: "Summary, etc." },
        "538": { a: "System details" },
        "546": { a: "Language note" },
        "600": { a: "Personal name", d: "Dates", q: "Fuller form", x: "Topical subdivision", y: "Chronological subdivision", z: "Geographic subdivision", "2": "Source" },
        "610": { a: "Corporate name", b: "Subordinate unit", x: "Topical subdivision", y: "Chronological subdivision", z: "Geographic subdivision", "2": "Source" },
        "611": { a: "Meeting name", c: "Location", d: "Date", x: "Topical subdivision", y: "Chronological subdivision", z: "Geographic subdivision", "2": "Source" },
        "630": { a: "Uniform title", x: "Topical subdivision", y: "Chronological subdivision", z: "Geographic subdivision", "2": "Source" },
        "650": { a: "Topical term", v: "Form subdivision", x: "Topical subdivision", y: "Chronological subdivision", z: "Geographic subdivision", "2": "Source" },
        "651": { a: "Geographic name", v: "Form subdivision", x: "Topical subdivision", y: "Chronological subdivision", z: "Geographic subdivision", "2": "Source" },
        "655": { a: "Genre/form term", "2": "Source of term" },
        "700": { a: "Personal name", b: "Numeration", c: "Titles", d: "Dates", e: "Relator term", f: "Date of a work", g: "Miscellaneous information", i: "Relationship information", j: "Attribution qualifier", k: "Form subheading", l: "Language of a work", n: "Number of part/section", p: "Name of part/section", q: "Fuller form", t: "Title of work", u: "Affiliation", 0: "Authority record control number", 1: "Real world object URI", 4: "Relationship", 6: "Linkage", 8: "Field link and sequence number" },
        "710": { a: "Corporate name", b: "Subordinate unit", e: "Relator term", t: "Title of work" },
        "711": { a: "Meeting name", c: "Location", d: "Date", e: "Subordinate unit", t: "Title of work" },
        "730": { a: "Uniform title" },
        "740": { a: "Uncontrolled related/analytical title" },
        "776": { i: "Display text", t: "Title", w: "Record control number", z: "ISBN" },
        "780": { t: "Title", w: "Record control number" },
        "785": { t: "Title", w: "Record control number" },
        "830": { a: "Series added entry—uniform title", v: "Volume/sequential designation" },
        "852": { a: "Location", b: "Sublocation or collection", c: "Shelving location", d: "Former shelving location", e: "Address", f: "Coded location qualifier", g: "Non-coded location qualifier", h: "Classification part", i: "Item part", j: "Shelving control number", k: "Call number prefix", l: "Shelving form of title", m: "Call number suffix", n: "Country code", p: "Piece designation", q: "Piece physical condition", t: "Copy number", u: "Uniform Resource Identifier", x: "Nonpublic note", z: "Public note", "2": "Source of classification or shelving scheme", "3": "Materials specified", "6": "Linkage", "8": "Field link and sequence number" },
        "856": { u: "URL", y: "Link text", z: "Public note", "2": "Access method", "3": "Materials specified", q: "Electronic format type", w: "Record control number", x: "Nonpublic note", "4": "Relationship", "6": "Linkage", "8": "Field link and sequence number" }
    };
    const INDS = {
        "245": {
            "1": { "0": "No added entry", "1": "Added entry", " ": "No information" },
            "2": { "0": "0 nonfiling characters", "1": "1 nonfiling character", "2": "2 nonfiling characters", "3": "3 nonfiling characters", "4": "4 nonfiling characters", "5": "5 nonfiling characters", "6": "6 nonfiling characters", "7": "7 nonfiling characters", "8": "8 nonfiling characters", "9": "9 nonfiling characters", " ": "No nonfiling characters specified" }
        },
        "100": { "1": { "0": "Forename", "1": "Surname", "3": "Family name", " ": "Not applicable" } },
        "700": {
            "1": { "0": "Forename", "1": "Surname", "3": "Family name", " ": "Not applicable" },
            "2": { " ": "No information", "2": "Analytical entry" }
        },
        "264": {
            "1": { "0": "Not applicable/No information", "1": "Primary", "2": "Intervening", "3": "Current/Latest" },
            "2": { "0": "Production", "1": "Publication", "2": "Distribution", "3": "Manufacture", "4": "Copyright notice date", " ": "No information" }
        },
        "650": { "2": { "0": "LCSH", "1": "LC children’s", "2": "MeSH", "3": "NAL", "4": "Source not specified", "5": "Canadian Subject Headings", "6": "RVM", "7": "Source in $2", " ": "No information" } },
        "856": {
            "1": { "0": "Email", "1": "FTP", "2": "Remote login (Telnet)", "3": "Dial-up", "4": "HTTP", "7": "Method in $2", " ": "No information" },
            "2": { "0": "Resource", "1": "Version of resource", "2": "Related resource", "8": "No display constant", " ": "No information" }
        },
        "041": {
            "1": { "0": "Item not a translation", "1": "Item is or includes translation", " ": "No information" },
            "2": { " ": "MARC code", "7": "Source in $2" }
        },
        "082": {
            "1": { "0": "Full edition", "1": "Abridged" },
            "2": { "0": "LC assigned", "4": "Assigned by other agency" }
        }
    };

    function setTitle(el, text) { if (!el.getAttribute('title')) el.setAttribute('title', text); }

    function initTooltips(root) {
        root.querySelectorAll('.t[data-marc-tag]').forEach(el => {
            const tag = el.dataset.marcTag;
            setTitle(el, TAGS[tag] ? `${tag} — ${TAGS[tag]}` : tag);
        });
        root.querySelectorAll('.sf[data-marc-tag][data-marc-code]').forEach(el => {
            const tag = el.dataset.marcTag, code = el.dataset.marcCode;
            const desc = (SUBF[tag] && SUBF[tag][code]) || "";
            setTitle(el, desc ? `${tag} $${code} — ${desc}` : `${tag} $${code}`);
        });
        root.querySelectorAll('.i[data-marc-tag][data-ind-pos]').forEach(el => {
            const tag = el.dataset.marcTag, pos = el.dataset.indPos, raw = el.dataset.indVal || " ";
            const val = raw === " " ? "(blank)" : raw;
            const map = (INDS[tag] && INDS[tag][pos]) || null;
            const label = map ? (map[raw] || map[" "] || "") : "";
            setTitle(el, label ? `Ind${pos}: ${val} — ${label}` : `Ind${pos}: ${val}`);
        });
    }
    window.initTooltips = initTooltips;
    document.addEventListener('DOMContentLoaded', () => initTooltips(document));
})();
(function () {
    const ACTION_LABELS = {
        KeepLeft: 'Kept left record',
        KeepRight: 'Kept right record',
        NotDuplicate: 'Marked as not duplicate',
        Skip: 'Skipped pair'
    };
    const STORAGE_KEY = 'bibDedupe:lastAction';
    const TOAST_MAX_AGE = 5 * 60 * 1000;
    const INITIAL_DISABLE_MS = 1500;

    function navigateInApp(url) {
        window.dispatchEvent(new CustomEvent('app-navigation', { detail: url }));
        location.assign(url);
    }

    const page = document.querySelector('.page');
    if (page?.dataset.reviewInitialized) return;
    if (page) page.dataset.reviewInitialized = 'true';
    const toastContainer = document.querySelector('.action-toast-container');
    if (page) {
        page.classList.add('initializing');
    }

    function formatBibLabel(bibIdValue) {
        if (bibIdValue === null || bibIdValue === undefined) {
            return '';
        }
        if (typeof bibIdValue === 'number' && !Number.isNaN(bibIdValue)) {
            return `Bib ${bibIdValue}`;
        }
        if (typeof bibIdValue === 'string') {
            const trimmed = bibIdValue.trim();
            if (trimmed) {
                return trimmed.toLowerCase().startsWith('bib ')
                    ? trimmed
                    : `Bib ${trimmed}`;
            }
        }
        return '';
    }

    function formatSummaryRecord(title, bibIdValue) {
        const trimmedTitle = (title || '').trim();
        const summaryTitle = trimmedTitle
            ? (trimmedTitle.length > 70 ? `${trimmedTitle.slice(0, 67)}…` : trimmedTitle)
            : '';
        const bibLabel = formatBibLabel(bibIdValue);

        if (summaryTitle && bibLabel) {
            return `${summaryTitle} (${bibLabel})`;
        }

        if (summaryTitle) {
            return summaryTitle;
        }

        if (bibLabel) {
            return bibLabel;
        }

        return 'this pair';
    }

    function buildSummary(action, data) {
        const actionLabel = ACTION_LABELS[action] || action;
        const leftLabel = formatSummaryRecord(data.leftTitle, data.leftBibId);
        const rightLabel = formatSummaryRecord(data.rightTitle, data.rightBibId);
        return `${actionLabel}: ${leftLabel} vs ${rightLabel}`;
    }

    function rememberLastAction(payload) {
        try {
            const summary = payload.summary || buildSummary(payload.action, payload);
            if (!summary) {
                return;
            }

            const actionLabel = ACTION_LABELS[payload.action] || payload.action || '';
            const data = {
                action: payload.action,
                actionLabel,
                leftBibId: payload.leftBibId,
                rightBibId: payload.rightBibId,
                leftTitle: payload.leftTitle || '',
                rightTitle: payload.rightTitle || '',
                reviewUrl: payload.reviewUrl || '',
                summary,
                target: payload.target || 'review',
                timestamp: Date.now()
            };
            sessionStorage.setItem(STORAGE_KEY, JSON.stringify(data));
        } catch (err) {
            console.warn('Unable to persist last action toast payload.', err);
        }
    }

    function loadLastAction(expectedTarget) {
        try {
            const raw = sessionStorage.getItem(STORAGE_KEY);
            if (!raw) {
                return null;
            }
            const data = JSON.parse(raw);
            if (!data || !data.action) {
                sessionStorage.removeItem(STORAGE_KEY);
                return null;
            }
            if (typeof data.timestamp === 'number' && Date.now() - data.timestamp > TOAST_MAX_AGE) {
                sessionStorage.removeItem(STORAGE_KEY);
                return null;
            }
            if (expectedTarget) {
                const target = data.target || 'review';
                if (target !== expectedTarget) {
                    return null;
                }
            }
            sessionStorage.removeItem(STORAGE_KEY);
            return data;
        } catch (err) {
            console.warn('Unable to load last action toast payload.', err);
            sessionStorage.removeItem(STORAGE_KEY);
            return null;
        }
    }

    function showToast(data) {
        if (!toastContainer) {
            return;
        }
        const summary = data.summary || buildSummary(data.action, data);
        if (!summary) {
            return;
        }
        const toast = document.createElement('div');
        toast.className = 'action-toast';
        toast.setAttribute('role', 'status');
        toast.setAttribute('aria-label', summary);

        const buildMessage = typeof window.buildActionToastMessage === 'function'
            ? window.buildActionToastMessage
            : null;
        const message = buildMessage ? buildMessage(data, summary) : null;
        if (message) {
            toast.appendChild(message);
        } else {
            const fallback = document.createElement('div');
            fallback.className = 'action-toast__message';
            fallback.textContent = summary;
            toast.appendChild(fallback);
        }

        const actions = document.createElement('div');
        actions.className = 'action-toast__actions';

        const reviewButton = document.createElement('button');
        reviewButton.type = 'button';
        reviewButton.className = 'action-toast__button';
        reviewButton.textContent = 'Review again';
        if (data.reviewUrl) {
            reviewButton.addEventListener('click', () => {
                clearTimeout(hideTimer);
                navigateInApp(data.reviewUrl);
            });
        } else {
            reviewButton.disabled = true;
        }
        actions.appendChild(reviewButton);

        const dismissButton = document.createElement('button');
        dismissButton.type = 'button';
        dismissButton.className = 'action-toast__dismiss';
        dismissButton.setAttribute('aria-label', 'Dismiss notification');
        dismissButton.textContent = '×';
        actions.appendChild(dismissButton);

        toast.appendChild(actions);
        toastContainer.appendChild(toast);

        const hideDelay = 6000;
        let hideTimer = null;

        const hideToast = (force = false) => {
            if (!force) {
                if (toast.matches(':hover')) {
                    hideTimer = null;
                    return;
                }
                if (document.activeElement && toast.contains(document.activeElement)) {
                    hideTimer = null;
                    return;
                }
            }

            toast.classList.remove('show');
            setTimeout(() => toast.remove(), 200);
        };

        const pauseHideTimer = () => {
            clearTimeout(hideTimer);
            hideTimer = null;
        };

        const resumeHideTimer = (event) => {
            if (event && event.type === 'focusout') {
                const nextFocused = event.relatedTarget || document.activeElement;
                if (nextFocused && toast.contains(nextFocused)) {
                    return;
                }
            }

            if (toast.matches(':hover')) {
                return;
            }

            if (document.activeElement && toast.contains(document.activeElement)) {
                return;
            }

            if (hideTimer === null) {
                hideTimer = setTimeout(hideToast, hideDelay);
            }
        };

        hideTimer = setTimeout(hideToast, hideDelay);

        dismissButton.addEventListener('click', () => {
            pauseHideTimer();
            hideToast(true);
        });

        const pauseEvents = ['mouseenter', 'pointerenter', 'focusin'];
        const resumeEvents = ['mouseleave', 'pointerleave', 'focusout'];

        pauseEvents.forEach((eventName) => {
            toast.addEventListener(eventName, pauseHideTimer);
        });

        resumeEvents.forEach((eventName) => {
            toast.addEventListener(eventName, resumeHideTimer);
        });

        const handlePointerOut = (event) => {
            const nextTarget = event.relatedTarget;
            if (nextTarget && toast.contains(nextTarget)) {
                return;
            }

            resumeHideTimer(event);
        };

        toast.addEventListener('mouseover', pauseHideTimer);
        toast.addEventListener('mouseout', handlePointerOut);
        toast.addEventListener('pointerover', pauseHideTimer);
        toast.addEventListener('pointerout', handlePointerOut);

        requestAnimationFrame(() => toast.classList.add('show'));
    }

    const storedAction = loadLastAction('review');
    if (storedAction) {
        showToast(storedAction);
    }

    const tokenInput = document.querySelector('#token-form input[name="__RequestVerificationToken"]');
    const token = tokenInput ? tokenInput.value : '';
    const url = page ? page.dataset.resolveUrl : '';
    const leftBibIdValue = page ? (page.dataset.leftBibId || '') : '';
    const rightBibIdValue = page ? (page.dataset.rightBibId || '') : '';
    const leftBibId = parseInt(leftBibIdValue, 10);
    const rightBibId = parseInt(rightBibIdValue, 10);
    const leftTitle = page ? page.dataset.leftTitle : '';
    const rightTitle = page ? page.dataset.rightTitle : '';
    const reviewMode = page?.dataset.reReview ?? '';
    const isReReview = reviewMode === 'true';
    const reReviewAction = page ? page.dataset.reReviewAction || '' : '';

    document.querySelectorAll('[data-flag-token]').forEach(button => {
        const status = button.parentElement.querySelector('[role="status"]');
        function showStatus(message, saved = false) {
            // A wrapped message can toggle the page scrollbar without a window resize.
            const width = page.clientWidth;
            const moveFocus = saved && document.activeElement === button;
            if (saved) button.remove();
            status.textContent = message;
            if (moveFocus) status.focus({ preventScroll: true });
            if (page.clientWidth !== width) syncRowHeights();
        }

        button.addEventListener('click', async () => {
            if (button.getAttribute('aria-disabled') === 'true') return;
            button.setAttribute('aria-disabled', 'true');
            showStatus('');
            const failure = 'Unable to confirm the flag. Refresh Review and try again.';
            try {
                const response = await fetch(page.dataset.flagUrl, {
                    method: 'POST',
                    headers: { RequestVerificationToken: token, 'X-Requested-With': 'XMLHttpRequest' },
                    body: new URLSearchParams({
                        leftBibId: leftBibIdValue,
                        rightBibId: rightBibIdValue,
                        bibId: button.dataset.bibId,
                        token: button.dataset.flagToken
                    })
                });
                const result = await response.json();
                if (response.ok && result.flagged === true) {
                    showStatus('Flagged for deletion review', true);
                    return;
                }
                showStatus(result.error || failure);
            } catch {
                showStatus(failure);
            }
            button.removeAttribute('aria-disabled');
        });
    });

    const actionButtons = Array.from(document.querySelectorAll('.controls button'));

    function getButtonLabel(btn) {
        if (!btn) {
            return '';
        }
        const datasetLabel = (btn.dataset.label || '').trim();
        if (datasetLabel) {
            return datasetLabel;
        }
        const text = (btn.textContent || '').trim();
        if (!text) {
            return '';
        }
        const firstSpace = text.indexOf(' ');
        return firstSpace >= 0 ? text.slice(firstSpace + 1).trim() : text;
    }

    function applyReReviewState() {
        if (!isReReview || !reReviewAction) {
            return;
        }
        const reReviewButton = actionButtons.find(btn => (btn.dataset.action || '') === reReviewAction);
        if (!reReviewButton) {
            return;
        }
        const label = getButtonLabel(reReviewButton);
        reReviewButton.textContent = label ? `✅ ${label}` : '✅';
        reReviewButton.classList.add('controls__button--re-review');
    }

    applyReReviewState();

    function isActionAvailable(btn) {
        return (btn.dataset.available || 'true') !== 'false';
    }

    function ensureUnavailableTooltip(btn) {
        if (typeof bootstrap !== 'undefined' && bootstrap.Tooltip) {
            const existing = bootstrap.Tooltip.getInstance(btn);
            if (existing) {
                existing.dispose();
            }
        }

        if (isActionAvailable(btn)) {
            btn.removeAttribute('data-bs-toggle');
            btn.removeAttribute('data-bs-title');
            btn.removeAttribute('data-bs-original-title');
            btn.removeAttribute('title');
            return;
        }

        const reason = btn.dataset.unavailableReason || 'This action conflicts with another decision in your queue.';
        btn.dataset.unavailableReason = reason;
        btn.setAttribute('title', reason);
        btn.setAttribute('data-bs-toggle', 'tooltip');
        btn.setAttribute('data-bs-title', reason);

        if (typeof bootstrap !== 'undefined' && bootstrap.Tooltip) {
            new bootstrap.Tooltip(btn, { title: reason });
        }
    }

    if (actionButtons.length) {
        actionButtons.forEach(btn => {
            ensureUnavailableTooltip(btn);
            const available = isActionAvailable(btn);
            btn.disabled = true;
            if (!available) {
                btn.dataset.locked = 'true';
            }
        });
        setTimeout(() => {
            actionButtons.forEach(btn => {
                ensureUnavailableTooltip(btn);
                if (btn.dataset.locked === 'true' || !isActionAvailable(btn)) {
                    return;
                }
                btn.disabled = false;
            });
        }, INITIAL_DISABLE_MS);
    }

    function setButtonsLocked(isLocked) {
        actionButtons.forEach(btn => {
            ensureUnavailableTooltip(btn);
            const available = isActionAvailable(btn);
            if (!available) {
                btn.dataset.locked = 'true';
                btn.disabled = true;
                return;
            }

            if (isLocked) {
                btn.dataset.locked = 'true';
                btn.disabled = true;
            } else {
                delete btn.dataset.locked;
                btn.disabled = false;
            }
        });
    }

    actionButtons.forEach(btn => {
        btn.addEventListener('click', async () => {
            if (btn.disabled) {
                return;
            }
            if (!url || !token) {
                console.error('Resolve endpoint is not configured.');
                return;
            }
            const body = new URLSearchParams({
                action: btn.dataset.action,
                leftBibId: leftBibIdValue,
                rightBibId: rightBibIdValue,
                isReReview: reviewMode,
                queueVersion: page?.dataset.queueVersion ?? ''
            });
            const currentPairUrl = page.dataset.reviewUrl + location.search + location.hash;
            window.dispatchEvent(new CustomEvent('decision-start', { detail: { save: true } }));
            let nextUrl;
            try {
                setButtonsLocked(true);
                const response = await fetch(url, {
                    method: 'POST',
                    redirect: 'manual',
                    headers: {
                        'RequestVerificationToken': token,
                        'X-Requested-With': 'XMLHttpRequest',
                        'Content-Type': 'application/x-www-form-urlencoded'
                    },
                    body: body.toString()
                });
                const type = response.headers.get('Content-Type')?.split(';')[0].trim().toLowerCase();
                const data = type === 'application/json' ? await response.json() : null;
                if ((response.status === 400 || response.status === 409) &&
                    typeof data?.error === 'string' && data.error.trim() && data.saved === undefined) {
                    window.alert(data.error);
                    setButtonsLocked(false);
                    return;
                }
                if (response.status !== 200 || data?.saved !== true || data.error !== undefined ||
                    data.leftBibId !== leftBibId || data.rightBibId !== rightBibId ||
                    data.action !== btn.dataset.action || data.reReview !== isReReview ||
                    typeof data.hasNextPair !== 'boolean' || (isReReview && data.hasNextPair) ||
                    typeof data.nextPairUrl !== 'string' || !data.nextPairUrl.startsWith('/') ||
                    new URL(data.nextPairUrl, location.href).origin !== location.origin) {
                    throw new Error('Invalid save acknowledgment');
                }
                const badge = document.querySelector('.menu .badge');
                if (badge && !data.reReview) {
                    badge.textContent = (parseInt(badge.textContent || '0', 10) + 1).toString();
                }
                const currentPairControl = document.querySelector('.menu [data-current-pair]');
                if (currentPairControl && currentPairControl.tagName === 'A') {
                    const disabled = document.createElement('span');
                    disabled.className = 'disabled';
                    disabled.dataset.currentPair = 'true';
                    disabled.setAttribute('aria-disabled', 'true');
                    disabled.textContent = currentPairControl.textContent;
                    currentPairControl.replaceWith(disabled);
                }
                rememberLastAction({
                    action: btn.dataset.action,
                    leftBibId: Number.isNaN(leftBibId) ? leftBibIdValue : leftBibId,
                    rightBibId: Number.isNaN(rightBibId) ? rightBibIdValue : rightBibId,
                    leftTitle,
                    rightTitle,
                    reviewUrl: currentPairUrl,
                    target: data.reReview ? 'list' : 'review'
                });
                nextUrl = data.nextPairUrl;
            } catch {
                // The save may have committed. Keep this pair locked until the queue is checked.
                const warning = document.getElementById('save-uncertain');
                warning.hidden = false;
                warning.focus();
            } finally {
                window.dispatchEvent(new Event('decision-change'));
            }
            if (nextUrl) navigateInApp(nextUrl);
        });
    });

    const leftDiv = document.getElementById('leftDiv');
    const rightDiv = document.getElementById('rightDiv');

    const alignedRows = [];
    const pairs = new WeakMap();
    let hovered;
    let focused;

    function readField(row) {
        const tag = row.querySelector('.t').dataset.marcTag;
        const value = row.querySelector('.wrap > .val');
        if (value) return { row, tag, value: value.textContent };

        const indicators = Array.from(row.querySelectorAll('.i'), el => el.dataset.indVal);
        const parts = [...row.querySelectorAll('.sf')];
        const subfields = parts.map(el => [el.dataset.marcCode, el.querySelector('.val').textContent]);
        return { row, tag, indicators, subfields, parts };
    }

    function createPlaceholder(tag) {
        const row = document.createElement('tr');
        row.className = 'placeholder-row';
        row.setAttribute('aria-hidden', 'true');
        const marker = document.createElement('span');
        marker.className = 't';
        marker.dataset.marcTag = tag;
        row.insertCell().append(marker);
        row.insertCell().colSpan = 3;
        return row;
    }

    function alignTables() {
        const leftBody = leftDiv.querySelector('tbody');
        const rightBody = rightDiv.querySelector('tbody');
        if (!leftBody || !rightBody) return;

        const fields = body => Array.from(body.rows, readField);
        for (const [left, right] of MarcComparison.align(fields(leftBody), fields(rightBody))) {
            const rows = [left?.row ?? createPlaceholder(right.tag), right?.row ?? createPlaceholder(left.tag)];
            alignedRows.push(rows);
            if (!left || !right) continue;

            for (const row of rows) {
                pairs.set(row, rows);
                if (!row.querySelector('a[href]')) row.tabIndex = 0;
            }
            if (left.subfields && right.subfields) {
                const [a, b] = MarcComparison.differences(left.subfields, right.subfields);
                a.forEach(i => left.parts[i].classList.add('marc-difference'));
                b.forEach(i => right.parts[i].classList.add('marc-difference'));
            }
        }
        leftBody.replaceChildren(...alignedRows.map(rows => rows[0]));
        rightBody.replaceChildren(...alignedRows.map(rows => rows[1]));
        syncRowHeights(leftDiv);
    }

    function updateCue(type, target) {
        const pair = pairs.get(target?.closest?.('tr'));
        const previous = type === 'hover' ? hovered : focused;
        if (pair === previous) return;
        if (type === 'hover') hovered = pair;
        else focused = pair;
        if (previous && previous !== hovered && previous !== focused) {
            previous.forEach(row => row.classList.remove('marc-cued'));
        }
        pair?.forEach(row => row.classList.add('marc-cued'));
    }

    function bindCues(pane) {
        pane.addEventListener('pointerover', e => updateCue('hover', e.target));
        pane.addEventListener('pointerout', e => updateCue('hover', e.relatedTarget));
        pane.addEventListener('focusin', e => updateCue('focus', e.target));
        pane.addEventListener('focusout', e => updateCue('focus', e.relatedTarget));
    }

    const scrollPositions = new Map([[leftDiv, {}], [rightDiv, {}]]);

    function applyScroll(pane, axis, value) {
        if (pane[axis] !== value) pane[axis] = value;
        // The browser may clamp or round the requested coordinate.
        scrollPositions.get(pane)[axis] = pane[axis];
    }

    function syncRowHeights(source) {
        if (!leftDiv.clientWidth || !rightDiv.clientWidth) return;
        // On resize, preserve pending vertical input and leave horizontal scrolling
        // alone. On tab restoration the pane that stayed visible supplies both axes.
        const rightMoved = rightDiv.scrollTop !== scrollPositions.get(rightDiv).scrollTop;
        const top = (source ?? (rightMoved ? rightDiv : leftDiv)).scrollTop;
        // Batch writes and reads. offsetHeight can round down below a cell's
        // natural minimum, accumulating a fraction of a pixel per visual row.
        for (const [a, b] of alignedRows) a.style.height = b.style.height = '';
        const heights = alignedRows.map(([a, b]) =>
            Math.ceil(Math.max(a.getBoundingClientRect().height, b.getBoundingClientRect().height)));
        alignedRows.forEach(([a, b], i) => {
            a.style.height = b.style.height = heights[i] + 'px';
        });
        for (const pane of [leftDiv, rightDiv]) {
            applyScroll(pane, 'scrollTop', top);
            if (source) applyScroll(pane, 'scrollLeft', source.scrollLeft);
        }
    }

    function bindScrollSync(a, b) {
        // An already visible focus target needs no native scroll. Cancel any
        // pending movement from the previous pane before it can hide the pair.
        a.addEventListener('focusin', e => {
            if (pairs.has(e.target.closest('tr')) && b.clientWidth &&
                b.scrollTop !== scrollPositions.get(b).scrollTop) {
                applyScroll(b, 'scrollTop', a.scrollTop);
            }
        });
        a.addEventListener('scroll', () => {
            if (!a.clientWidth || !b.clientWidth) return;
            // Scroll events can be delayed or coalesced. Only forward axes that
            // have moved since we last read or set this pane's position.
            const position = scrollPositions.get(a);
            for (const axis of ['scrollTop', 'scrollLeft']) {
                const value = a[axis];
                if (value === position[axis]) continue;
                position[axis] = value;
                // Focus may already have scrolled the opposite pane. Let its
                // queued event propagate that newer movement.
                if (b[axis] !== scrollPositions.get(b)[axis]) continue;
                applyScroll(b, axis, value);
            }
        });
    }

    function initTabs() {
        document.querySelectorAll('.frame').forEach(frame => {
            const buttons = frame.querySelectorAll('.tab-buttons .tab-button');
            const panes = frame.querySelectorAll('.tab-pane');
            buttons.forEach(btn => {
                btn.addEventListener('click', () => {
                    const target = btn.dataset.tab;
                    buttons.forEach(b => b.classList.toggle('active', b === btn));
                    panes.forEach(p => p.classList.toggle('active', p.dataset.tab === target));
                    if (target.endsWith('marc')) {
                        syncRowHeights(target === 'left-marc' ? rightDiv : leftDiv);
                    }
                    updateCue('hover', document.querySelector('.tab-pane.active .marc-table tr:hover'));
                    updateCue('focus', document.activeElement);
                });
            });
        });
    }

    try {
        alignTables();
        bindScrollSync(leftDiv, rightDiv);
        bindScrollSync(rightDiv, leftDiv);
        bindCues(leftDiv);
        bindCues(rightDiv);
        window.addEventListener('resize', () => syncRowHeights());
        initTabs();
    } catch (error) {
        console.error('MARC comparison initialization failed', error);
        setButtonsLocked(true);
        page.querySelector('.frames').hidden = true;
        page.querySelector('.controls').hidden = true;
        document.getElementById('comparison-error').hidden = false;
    }
    if (page) {
        requestAnimationFrame(() => page.classList.remove('initializing'));
    }
})();
