/* ===========================================================================
   hotel-workspace.js                                route: /PropertySettings

   Property Control laid out as a Hotel Workspace: the property is picked once
   in the list on the left, and View Details, Property Settings, Hotel
   Permissions, Subscription and Fiscal Integration open as tabs on the right.

   NOTHING NEW HAPPENS ON THE SERVER HERE. Every write goes to the endpoint the
   older screens already used:

     View Details, Subscription, Requests   POST /ActivateProperties/...
     Hotel Permissions (pages)              /PagesToHotel/Allocated|Allocate|Remove
     Hotel Permissions (actions)            /AssignHotelActionPermissions/Cards|Save
     Fiscal Integration                     /FiscalIntegrationSettings (its own script)
     Property Settings                      its own form and PropertySettings.js
     New property                           /HotelSignUp/Cities|Create

   The two reads added for this page are GET /PropertySettings/SignUpLists and
   GET /PropertySettings/CopySource.

   Everything is inside one IIFE and nothing is attached to window. A value
   that came from the database only reaches the page through esc() or
   textContent, never as markup.
   =========================================================================== */
(function () {
  'use strict';

  var root = document.getElementById('hotelwsRoot');
  if (!root) { return; }

  /* ---------------------------------------------------------------- helpers */
  function $(sel, ctx) { return (ctx || root).querySelector(sel); }
  function $$(sel, ctx) { return Array.prototype.slice.call((ctx || root).querySelectorAll(sel)); }
  function esc(v) {
    return String(v == null ? '' : v).replace(/[&<>"']/g, function (c) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
    });
  }
  function ic(name) { return '<svg class="hotelws-ic" aria-hidden="true"><use href="#hotelws-i-' + name + '"/></svg>'; }
  function pad(n) { return (n < 10 ? '0' : '') + n; }
  function plural(n, one, many) { return n + ' ' + (n === 1 ? one : (many || one + 's')); }
  function val(id) { var el = document.getElementById(id); return el ? el.value.trim() : ''; }
  function same(a, b) { return String(a == null ? '' : a).trim().toLowerCase() === String(b == null ? '' : b).trim().toLowerCase(); }
  function initials(name) { var w = String(name || '').trim().split(/\s+/); return ((w[0] || '').charAt(0) + (w[1] || '').charAt(0)).toUpperCase() || '?'; }
  /** A reply's field, whichever way the server cased it. */
  function pick(o, key) {
    if (!o) { return undefined; }
    if (o[key] !== undefined) { return o[key]; }
    return o[key.charAt(0).toUpperCase() + key.slice(1)];
  }
  function island(id, fallback) {
    var el = document.getElementById(id);
    if (!el) { return fallback; }
    try { var parsed = JSON.parse(el.textContent || ''); return parsed == null ? fallback : parsed; } catch (e) { return fallback; }
  }
  function attr(name, fallback) { return (root.getAttribute(name) || fallback || '').replace(/\/+$/, ''); }

  var MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
  /** The expiry column is MM-dd-yyyy. Anything else comes back as null. */
  function parseMdy(text) {
    var m = /^\s*(\d{1,2})-(\d{1,2})-(\d{4})\s*$/.exec(String(text || ''));
    if (!m) { return null; }
    var d = new Date(Number(m[3]), Number(m[1]) - 1, Number(m[2]));
    return (isNaN(d.getTime()) || d.getMonth() !== Number(m[1]) - 1) ? null : d;
  }
  /** "12-30-2026" -> "30 Dec 2026". A date in another shape is shown as it was stored. */
  function longMdy(text) {
    var d = parseMdy(text);
    return d ? d.getDate() + ' ' + MONTHS[d.getMonth()] + ' ' + d.getFullYear() : String(text || '');
  }
  function today() { var d = new Date(); d.setHours(0, 0, 0, 0); return d; }

  /* ------------------------------------------------------------ server data */
  var DATA = island('hotelwsData', {}) || {};
  var IS_SUPER = root.getAttribute('data-super') === 'true';
  var CAN_PERMIT = root.getAttribute('data-permit') === 'true';
  var HN = root.getAttribute('data-hn') || '';
  var URLS = {
    page: attr('data-url-page', '/PropertySettings'),
    activate: attr('data-url-activate', '/ActivateProperties'),
    pages: attr('data-url-pages', '/PagesToHotel'),
    actions: attr('data-url-actions', '/AssignHotelActionPermissions'),
    fiscal: attr('data-url-fiscal', '/FiscalIntegrationSettings'),
    fiscalJs: root.getAttribute('data-url-fiscaljs') || '/js/FiscalIntegrationSettings.js',
    signup: attr('data-url-signup', '/HotelSignUp'),
    lists: attr('data-url-lists', '/PropertySettings/SignUpLists'),
    copy: attr('data-url-copy', '/PropertySettings/CopySource'),
    reservation: root.getAttribute('data-url-reservation') || ''
  };
  var TOKEN = (function () {
    var input = document.querySelector('#hotelwsToken input[name="__RequestVerificationToken"]');
    return input ? input.value : '';
  })();

  /* The rows of Property Control, as the page always handed them over. */
  var HOTELS = (DATA.properties || []).map(function (p) {
    return {
      id: String(p.hotelId || ''), name: String(p.name || ''), address: String(p.address || ''), phone: String(p.phone || ''),
      user: String(p.username || ''), email: String(p.email || ''), currency: String(p.currency || ''),
      reg: String(p.registration || ''), exp: String(p.expiry || ''), propertyId: String(p.propertyId || ''),
      fee: String(p.stripeFee == null ? '' : p.stripeFee), subscription: String(p.subscription || ''), active: String(p.status || ''),
      checkIn: !!p.checkInPolicy, card: !!p.cardPayment, bucketName: String(p.bucket || '')
    };
  });
  var REQUESTS = (DATA.trials || []).map(function (t) {
    return { id: String(t.id || ''), person: String(t.name || ''), email: String(t.email || ''), phone: String(t.phone || ''), property: String(t.property || ''), country: String(t.country || '') };
  });
  /* Someone who is not a super user has no Property Control rows: the list is
     then the Property Settings picker's own list (their own property). */
  var PLAIN = (DATA.hotels || []).map(function (h) { return { id: String(h.id || ''), name: String(h.name || '') }; });
  var SELECTED = DATA.selected || null;
  var ZONES = (DATA.zones || []).filter(function (z) { return z && z[0]; }).map(function (z) { return { id: String(z[0]), name: String(z[1] || z[0]) }; });

  var STATUS = { ta: 'Trial & Active', ti: 'Trial & Inactive', sa: 'Subscribed & Active', si: 'Subscribed & Inactive' };
  var BUCKET_LABEL = { requests: 'Requests', trial: 'Trial', approved: 'Approved', expired: 'Expired' };
  var TABS = ['details', 'settings', 'permissions', 'subscription', 'fiscal'];
  var TAB_LABEL = { details: 'View Details', settings: 'Property Settings', permissions: 'Hotel Permissions', subscription: 'Subscription', fiscal: 'Fiscal Integration', register: 'New property' };
  var DIRTY_KEYS = ['settings', 'permissions', 'register'];
  var TRIAL_DAYS = 7; /* HotelSignUpService.TrialDays */
  /* What is left after Create Account. Each step is simply the tab with the same key.
     SignUp already saves profile, time zone, currency and tax, starts the 7-day trial and allows
     the default menu pages, so every step is a check, not a requirement. */
  var SETUP_STEPS = [
    { key: 'settings', label: 'Property Settings', optional: true },
    { key: 'permissions', label: 'Hotel Permissions', optional: true },
    { key: 'subscription', label: 'Subscription', optional: true },
    { key: 'fiscal', label: 'Fiscal Integration', optional: true }
  ];
  var NEW = '__new__', CANCEL = '__cancel__', REQ = 'request:', HOTEL = 'hotel:';

  var state = { mode: 'hotel', bucket: 'approved', q: '', hotelId: String(root.getAttribute('data-hotel') || ''), tab: 'details', dirty: {}, pending: null,
    permModule: 'all', permView: 'all', alsoApply: {}, regStep: 1, regUserAuto: '', regCurAuto: '', regZoneAuto: '',
    requestId: null, regRequest: '', regDone: null, regCarry: null, pendingTab: '' };

  function isTrial(h) { return same(h.subscription, 'trial'); }
  function isActive(h) { return same(h.active, 'ACTIVE'); }
  function statusKey(h) { return (isTrial(h) ? 't' : 's') + (isActive(h) ? 'a' : 'i'); }
  /* Which list a property is in. The server's own answer when it gave one; otherwise the page's
     rule: Expired = the expiry date has passed AND the property is inactive. */
  function bucketOf(h) {
    if (h.bucketName) { return h.bucketName; }
    var d = parseMdy(h.exp);
    if (d && d < today() && !isActive(h)) { return 'expired'; }
    return isTrial(h) ? 'trial' : 'approved';
  }
  function hotelById(id) { for (var i = 0; i < HOTELS.length; i++) { if (same(HOTELS[i].id, id)) { return HOTELS[i]; } } return null; }
  /* The selected property. A Property Control row when there is one; otherwise what Property
     Settings loaded for it (an account that is not a super user has no rows). */
  var fallbackHotel = SELECTED ? {
    id: String(SELECTED.id || ''), name: String(SELECTED.name || ''), address: String(SELECTED.address || ''), phone: String(SELECTED.phone || ''),
    user: String(SELECTED.user || ''), email: String(SELECTED.email || ''), currency: String(SELECTED.currency || ''), reg: String(SELECTED.reg || ''),
    exp: String(SELECTED.exp || ''), propertyId: '', fee: String(SELECTED.fee || ''), subscription: String(SELECTED.subscription || ''),
    active: SELECTED.active ? 'ACTIVE' : 'INACTIVE', checkIn: false, card: false, bucketName: '', plain: true
  } : null;
  function current() { return hotelById(state.hotelId) || (fallbackHotel && same(fallbackHotel.id, state.hotelId) ? fallbackHotel : null); }
  function dirtyKeys() { return DIRTY_KEYS.filter(function (t) { return state.dirty[t]; }); }
  function pageUrl(hotelId, tab) {
    var q = [];
    if (hotelId) { q.push('hotelId=' + encodeURIComponent(hotelId)); }
    if (tab) { q.push('tab=' + encodeURIComponent(tab)); }
    if (HN) { q.push('hn=' + encodeURIComponent(HN)); } /* the page was opened with it, so it rides along as before */
    return URLS.page + (q.length ? '?' + q.join('&') : '');
  }

  /* ------------------------------------------------------- talking to the server */
  var EXPIRED = 'Your session has expired. Please reload the page and sign in again.';
  var GENERIC = 'Something went wrong. Please try again later.';

  function timed(ms) {
    var abort = null, timer = null;
    if (typeof AbortController === 'function') {
      abort = new AbortController();
      timer = window.setTimeout(function () { abort.abort(); }, ms || 75000);
    }
    return { signal: abort ? abort.signal : undefined, timer: timer };
  }
  /* Cookie sign-in does not answer 401: it REDIRECTS to the login page and fetch follows it, so an
     ended session is a 200 with an HTML body. Every reply is checked for that before it is read. */
  /* A reply that is not going to be read is read to its end anyway and thrown away: an unread
     body keeps its connection open, and a browser only has a few per site. */
  function drain(response) { try { if (response && !response.bodyUsed) { response.text().then(function () {}, function () {}); } } catch (e) { /* nothing to release */ } }
  function settleJson(response, timer) {
    window.clearTimeout(timer);
    if (response.redirected) { drain(response); return { ok: false, message: EXPIRED }; }
    if (!response.ok) {
      drain(response);
      if (response.status === 401) { return { ok: false, message: EXPIRED }; }
      if (response.status === 403) { return { ok: false, message: 'You are not ELIGIBLE to do this!' }; }
      if (response.status === 400) {
        var kind = response.headers.get('content-type') || '';
        return { ok: false, message: kind.indexOf('problem+json') !== -1 ? GENERIC : EXPIRED };
      }
      return { ok: false, message: GENERIC };
    }
    if ((response.headers.get('content-type') || '').indexOf('json') === -1) { drain(response); return { ok: false, message: EXPIRED }; }
    return response.json();
  }
  function failed() { return { ok: false, message: GENERIC }; }
  function getJson(url, ms) {
    var t = timed(ms);
    return fetch(url, { method: 'GET', credentials: 'same-origin', cache: 'no-store', signal: t.signal, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
      .then(function (r) { return settleJson(r, t.timer); })
      .catch(function () { window.clearTimeout(t.timer); return failed(); });
  }
  function postJson(url, body, ms) {
    var t = timed(ms);
    return fetch(url, {
      method: 'POST', credentials: 'same-origin', cache: 'no-store', signal: t.signal,
      headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': TOKEN, 'X-Requested-With': 'XMLHttpRequest' },
      body: JSON.stringify(body || {})
    }).then(function (r) { return settleJson(r, t.timer); })
      .catch(function () { window.clearTimeout(t.timer); return failed(); });
  }
  /** A form post (multipart). The token rides in the header AND the body, as each endpoint reads it. */
  function postForm(url, form, ms) {
    var t = timed(ms);
    if (!form.has('__RequestVerificationToken')) { form.append('__RequestVerificationToken', TOKEN); }
    return fetch(url, {
      method: 'POST', credentials: 'same-origin', cache: 'no-store', signal: t.signal, body: form,
      headers: { 'RequestVerificationToken': TOKEN, 'X-Requested-With': 'XMLHttpRequest' }
    }).then(function (r) { window.clearTimeout(t.timer); return r; })
      .catch(function () { window.clearTimeout(t.timer); return null; });
  }
  function isOk(r) { return !!r && pick(r, 'ok') === true; }
  function messageOf(r, fallback) { return (r && pick(r, 'message')) || fallback || GENERIC; }

  /* ---------------------------------------------------------------- feedback */
  var toastTimer = null;
  function toast(msg, kind) {
    var el = $('#hotelwsToast');
    if (!el || !msg) { return; }
    el.textContent = msg;
    el.className = 'hotelws-toast' + (kind === 'error' ? ' is-error' : '');
    el.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { el.hidden = true; }, kind === 'error' ? 7000 : 3600);
  }
  var busyCount = 0;
  function busy(on, text) {
    var el = $('#hotelwsBusy');
    busyCount = Math.max(0, busyCount + (on ? 1 : -1));
    if (!el) { return; }
    if (on && text) { $('#hotelwsBusyText').textContent = text; }
    el.hidden = busyCount === 0;
    if (busyCount === 0) { $('#hotelwsBusyText').textContent = 'Working\u2026'; }
  }
  function busyText(text) { var t = $('#hotelwsBusyText'); if (t) { t.textContent = text; } }

  /* --------------------------------------------------------------- one dialog
     Used for every question the older screens asked in a popup. `password: true` adds the
     "enter your password to continue" box those popups had. `buttons` are the choices; the
     chosen key and the password are handed to `run`, which returns a promise of the server's
     reply. A refused reply keeps the dialog open with the server's own message, so a mistyped
     password can be typed again without starting over. */
  var dialogState = null, dialogReturn = null;
  function openDialog(opts) {
    var box = $('#hotelwsDialog');
    dialogState = opts;
    dialogReturn = document.activeElement;
    $('#hotelwsDialogTitle').textContent = opts.title || 'Please confirm';
    /* opts.html is a literal template with the one database value passed through esc() */
    $('#hotelwsDialogText').innerHTML = opts.html || '';
    $('#hotelwsDialogSub').textContent = opts.sub || '';
    $('#hotelwsDialogSub').hidden = !opts.sub;
    $('#hotelwsDialogPassWrap').hidden = !opts.password;
    var pwd = $('#hotelwsDialogPass');
    pwd.value = ''; pwd.type = 'password';
    var eye = $('#hotelwsDialogEye');
    eye.innerHTML = ic('eye'); eye.setAttribute('aria-pressed', 'false'); eye.setAttribute('aria-label', 'Show password');
    dialogError('');
    $('#hotelwsDialogBtns').innerHTML = '<button type="button" class="hotelws-btn" data-dialog="cancel">' + esc(opts.cancel || 'Cancel') + '</button>' +
      (opts.buttons || []).map(function (b) {
        return '<button type="button" class="hotelws-btn ' + (b.danger ? 'is-danger' : 'is-primary') + '" data-dialog="' + esc(b.key) + '">' + esc(b.label) + '</button>';
      }).join('');
    box.hidden = false;
    (opts.password ? pwd : $('[data-dialog]:not([data-dialog="cancel"])', box) || $('[data-dialog="cancel"]', box)).focus();
  }
  function dialogError(msg) {
    var err = $('#hotelwsDialogErr');
    err.textContent = msg || '';
    err.hidden = !msg;
  }
  function closeDialog() {
    var box = $('#hotelwsDialog');
    if (box.hidden) { return; }
    $('#hotelwsDialogPass').value = '';
    box.hidden = true;
    dialogState = null;
    if (dialogReturn && document.contains(dialogReturn)) { dialogReturn.focus(); }
    dialogReturn = null;
  }
  function dialogBusy(on) { $$('#hotelwsDialogBtns button').forEach(function (b) { b.disabled = on; }); $('#hotelwsDialogPass').disabled = on; }
  function dialogChoose(key) {
    var opts = dialogState, pwd = $('#hotelwsDialogPass');
    if (!opts) { return; }
    if (key === 'cancel') { closeDialog(); return; }
    var password = pwd.value;
    if (opts.password && !password) { dialogError('Enter your password to continue.'); pwd.focus(); return; }
    dialogError('');
    dialogBusy(true);
    Promise.resolve(opts.run(key, password)).then(function (r) {
      dialogBusy(false);
      if (dialogState !== opts) { return; }
      if (r === true || isOk(r)) { closeDialog(); if (opts.done) { opts.done(r, key); } return; }
      pwd.value = '';
      dialogError(messageOf(r));
      if (opts.password) { pwd.focus(); }
    }, function () {
      dialogBusy(false);
      if (dialogState === opts) { dialogError(GENERIC); }
    });
  }

  /* ---------------------------------------------- setup steps of a new property
     Kept for this browser tab only (sessionStorage): it is a reminder of what can still be
     checked after Create Account, not something the server needs to know. */
  var SETUP_KEY = 'hotelws.setup', RAIL_KEY = 'hotelws.rail';
  function readStore(key) { try { return JSON.parse(window.sessionStorage.getItem(key) || 'null'); } catch (e) { return null; } }
  function writeStore(key, value) { try { if (value == null) { window.sessionStorage.removeItem(key); } else { window.sessionStorage.setItem(key, JSON.stringify(value)); } } catch (e) { /* private mode: the page works without it */ } }
  var setupAll = readStore(SETUP_KEY) || {};
  function setupOf(h) { return h ? (setupAll[h.id.toLowerCase()] || null) : null; }
  function setSetup(h, value) {
    if (value) { setupAll[h.id.toLowerCase()] = value; } else { delete setupAll[h.id.toLowerCase()]; }
    writeStore(SETUP_KEY, Object.keys(setupAll).length ? setupAll : null);
  }
  function nextStep(h) {
    var s = setupOf(h);
    if (!s) { return null; }
    for (var i = 0; i < SETUP_STEPS.length; i++) { if (!s[SETUP_STEPS[i].key]) { return SETUP_STEPS[i]; } }
    return null;
  }
  /* the next unfinished step to the right of `key`; falls back to the first unfinished one */
  function nextStepAfter(h, key) {
    var s = setupOf(h), from = SETUP_STEPS.map(function (st) { return st.key; }).indexOf(key), i;
    for (i = from + 1; i < SETUP_STEPS.length; i++) { if (!s[SETUP_STEPS[i].key]) { return SETUP_STEPS[i]; } }
    return nextStep(h);
  }
  function stepPending(h, key) { var s = setupOf(h); return !!(s && Object.prototype.hasOwnProperty.call(s, key) && !s[key]); }
  function finishIfDone(h) {
    if (nextStep(h)) { return false; }
    setSetup(h, null);
    renderRail(); renderSetup(); setTab('details');
    toast('Setup complete for ' + h.name + '.');
    return true;
  }
  /* Ticks a step without moving the user anywhere (a tab that was only opened and looked at). */
  function tickStep(key) {
    var h = current(), s = setupOf(h);
    if (!s || s[key]) { return; }
    s[key] = true;
    setSetup(h, s);
    if (!nextStep(h)) { setSetup(h, null); toast('Setup complete for ' + h.name + '.'); }
    renderRail(); renderSetup();
  }
  /* Called after a tab saved successfully. Returns true when it moved the user on. */
  function completeStep(key, savedMsg) {
    var h = current();
    if (!h || !stepPending(h, key)) { if (savedMsg) { toast(savedMsg); } return false; }
    var s = setupOf(h);
    s[key] = true;
    setSetup(h, s);
    if (finishIfDone(h)) { return true; }
    var next = nextStepAfter(h, key);
    renderRail(); setTab(next.key);
    toast((savedMsg ? savedMsg + ' ' : '') + 'Next: ' + next.label + (next.optional ? ' (optional).' : '.'));
    return true;
  }

  /* ---------------------------------------------------------------- hotel list */
  function renderRail() {
    var q = state.q.trim().toLowerCase(), listEl = $('#hotelwsRailList');
    if (!IS_SUPER) {
      var mine = PLAIN.filter(function (h) { return !q || h.name.toLowerCase().indexOf(q) !== -1; });
      $('#hotelwsRailCount').textContent = mine.length;
      listEl.innerHTML = mine.length ? mine.map(function (h) {
        var on = state.mode === 'hotel' && same(h.id, state.hotelId);
        return '<button type="button" class="hotelws-hotel' + (on ? ' is-active' : '') + '" data-hotel="' + esc(h.id) + '"' + (on ? ' aria-current="true"' : '') + '>' +
          '<span class="hotelws-dot" aria-hidden="true"></span><span class="hotelws-hotel-text"><span class="hotelws-hotel-name">' + esc(h.name) + '</span>' +
          '<span class="hotelws-hotel-meta">Hotel ID ' + esc(h.id) + '</span></span></button>';
      }).join('') : '<p class="hotelws-empty">' + (q ? 'No property matches this search.' : 'No properties found.') + '</p>';
      return;
    }
    var counts = { requests: REQUESTS.length, trial: 0, approved: 0, expired: 0 };
    HOTELS.forEach(function (h) { var b = bucketOf(h); if (counts[b] !== undefined) { counts[b] += 1; } });
    $$('.hotelws-bucket').forEach(function (b) {
      var key = b.getAttribute('data-bucket');
      b.classList.toggle('is-active', key === state.bucket);
      b.setAttribute('aria-pressed', key === state.bucket ? 'true' : 'false');
      $('b', b).textContent = counts[key];
    });
    var newBtn = $('#hotelwsNewBtn');
    if (newBtn) { newBtn.setAttribute('aria-pressed', state.mode === 'new' ? 'true' : 'false'); }
    if (state.bucket === 'requests') {
      var reqs = REQUESTS.filter(function (r) { return !q || (r.property + ' ' + r.email + ' ' + r.person + ' ' + r.phone + ' ' + r.country).toLowerCase().indexOf(q) !== -1; });
      $('#hotelwsRailCount').textContent = reqs.length;
      listEl.innerHTML = reqs.length ? reqs.map(function (r) {
        var on = state.mode === 'request' && r.id === state.requestId;
        return '<button type="button" class="hotelws-hotel' + (on ? ' is-active' : '') + '" data-request="' + esc(r.id) + '"' + (on ? ' aria-current="true"' : '') + '>' +
          '<span class="hotelws-dot is-request" title="Trial request"></span>' +
          '<span class="hotelws-hotel-text"><span class="hotelws-hotel-name">' + esc(r.property || r.person) + '</span>' +
          '<span class="hotelws-hotel-meta"><span class="hotelws-sr">Trial request. </span>Requested by ' + esc(r.person) + '</span></span></button>';
      }).join('') : '<p class="hotelws-empty">' + (q ? 'No request matches this search.' : 'No trial requests found.') + '</p>';
      return;
    }
    var list = HOTELS.filter(function (h) {
      if (bucketOf(h) !== state.bucket) { return false; }
      return !q || (h.name + ' ' + h.email + ' ' + h.address + ' ' + h.user + ' ' + h.phone + ' ' + h.id).toLowerCase().indexOf(q) !== -1;
    });
    $('#hotelwsRailCount').textContent = list.length;
    listEl.innerHTML = list.length ? list.map(function (h) {
      var on = state.mode === 'hotel' && same(h.id, state.hotelId), key = statusKey(h);
      return '<button type="button" class="hotelws-hotel' + (on ? ' is-active' : '') + '" data-hotel="' + esc(h.id) + '"' + (on ? ' aria-current="true"' : '') + '>' +
        '<span class="hotelws-dot is-' + key + '" title="' + esc(STATUS[key]) + '"></span>' +
        '<span class="hotelws-hotel-text"><span class="hotelws-hotel-name">' + esc(h.name) + '</span>' +
        '<span class="hotelws-hotel-meta"><span class="hotelws-sr">' + esc(STATUS[key]) + '. </span>' + (h.fresh ? 'Just created' : 'Expiry ' + esc(longMdy(h.exp) || 'not set')) + '</span></span>' +
        (setupOf(h) ? '<span class="hotelws-tag is-setup">Setup</span>' : '') + '</button>';
    }).join('') : '<p class="hotelws-empty">' + (q ? 'No property matches this search in ' : 'No properties in ') + BUCKET_LABEL[state.bucket] + '.</p>';
  }

  /* ------------------------------ selecting a hotel / a request / the new-property form */
  function setMode(mode) {
    if (mode !== 'hotel') { forgetSecrets(''); }
    state.mode = mode;
    $('#hotelwsHotelView').hidden = mode !== 'hotel';
    $('#hotelwsNewView').hidden = mode !== 'new';
    $('#hotelwsReqView').hidden = mode !== 'request';
    $('#hotelwsNoneView').hidden = mode !== 'none';
    if (mode !== 'new') { /* a sign-up that was left takes its typed values, password included, with it */
      $$('#hotelwsNewView .hotelws-file-thumb').forEach(function (img) { if (img.getAttribute('src')) { URL.revokeObjectURL(img.getAttribute('src')); } });
      $('#hotelwsNewView').innerHTML = '';
      state.regCarry = null;
    }
    renderRail();
  }
  /* A property is opened by loading the page for it: Property Settings is rendered on the server
     for one property, exactly as its own picker always did. The list keeps its place; the search
     box always starts empty on a new page. */
  function goToHotel(id, tab) {
    var list = $('#hotelwsRailList');
    writeStore(RAIL_KEY, { top: state.q ? 0 : (list ? list.scrollTop : 0) });
    busy(true, 'Opening the property\u2026');
    window.location.href = pageUrl(id, tab || state.tab);
  }
  /* What would be lost by going to `target`. Opening New property or a request only hides the
     open property, so its unsaved tabs are kept; loading ANOTHER property is what discards them.
     A sign-up that is not created yet is lost by anything that leaves it. */
  function isOtherHotel(target) { return String(target).indexOf(HOTEL) === 0 && !same(String(target).slice(HOTEL.length), state.hotelId); }
  function lostBy(target) {
    var lost = [];
    refreshDirty();
    if (state.mode === 'new' && state.dirty.register && !state.regDone) { lost.push('register'); }
    if (isOtherHotel(target)) { ['settings', 'permissions'].forEach(function (k) { if (state.dirty[k]) { lost.push(k); } }); }
    return lost;
  }
  /* `tab` = the tab the property should open on, when it is not the one that is open now */
  function attempt(target, tab) {
    var lost = lostBy(target);
    state.pendingTab = tab || '';
    if (lost.length) { state.pending = target; showGuard(lost); return; }
    proceed(target);
  }
  function proceed(target) {
    state.pending = null;
    hideGuard();
    if (target === NEW) { delete state.dirty.register; startNew(null, null); return; }
    if (target === CANCEL) { delete state.dirty.register; leaveNew(); return; }
    if (String(target).indexOf(REQ) === 0) { delete state.dirty.register; selectRequest(String(target).slice(REQ.length)); return; }
    if (String(target).indexOf(HOTEL) === 0) {
      var id = String(target).slice(HOTEL.length);
      if (same(id, state.hotelId)) { delete state.dirty.register; backToHotel(); } else { goToHotel(id, state.pendingTab); }
    }
  }
  function requestHotel(id) {
    if (state.mode === 'hotel' && same(id, state.hotelId)) { return; }
    attempt(HOTEL + id);
  }
  function backToHotel() {
    state.pending = null;
    hideGuard();
    setMode(current() ? 'hotel' : 'none');
    syncTabs();
  }
  function requestRequest(id) {
    if (!requestById(id) || (state.mode === 'request' && id === state.requestId)) { return; }
    attempt(REQ + id);
  }
  /* Cancel in SignUp goes back to where it was opened from: the request, or the property that was open. */
  function leaveNew() {
    if (state.regRequest && requestById(state.regRequest)) { selectRequest(state.regRequest); } else { backToHotel(); }
  }
  function requestNew() {
    if (state.mode === 'new' && !state.regDone) { return; }
    attempt(NEW);
  }

  function renderHeader() {
    var h = current();
    if (!h) { return; }
    var key = statusKey(h);
    $('#hotelwsAvatar').textContent = initials(h.name);
    $('#hotelwsName').textContent = h.name;
    var pill = $('#hotelwsStatus');
    pill.className = 'hotelws-pill is-' + key;
    pill.innerHTML = '<i class="hotelws-dot is-' + key + '"></i>' + esc(STATUS[key]);
    $('#hotelwsId').textContent = h.id;
    $('#hotelwsExp').textContent = longMdy(h.exp) || 'Not set';
    renderSetup();
  }
  /* Setup progress lives in ONE place: the tab row. Step tabs show a number or a tick, and the
     header shows "n of 5 done" with one button. */
  function renderSetup() {
    var h = current(), box = $('#hotelwsSetup'), note = $('#hotelwsSetupNote');
    if (!h || !box) { return; }
    var s = setupOf(h), next = nextStep(h);
    SETUP_STEPS.forEach(function (st, i) {
      var btn = $('#hotelwsTab-' + st.key), mark = $('.hotelws-tabstep', btn), icon = $('.hotelws-tab-ic', btn), sr = $('.hotelws-tabstep-sr', btn);
      if (!s) { mark.hidden = true; mark.innerHTML = ''; icon.removeAttribute('hidden'); sr.textContent = ''; return; }
      var done = !!s[st.key], cur = !!next && next.key === st.key;
      mark.className = 'hotelws-tabstep ' + (done ? 'is-done' : cur ? 'is-next' : 'is-todo');
      mark.innerHTML = done ? ic('check') : String(i + 2);
      mark.hidden = false;
      icon.setAttribute('hidden', '');
      sr.textContent = done ? ' (setup step done)' : cur ? ' (next setup step, optional)' : ' (setup step to do, optional)';
    });
    if (!s) { box.hidden = true; box.innerHTML = ''; note.hidden = true; note.textContent = ''; return; }
    var total = SETUP_STEPS.length + 1, doneCount = 1 + SETUP_STEPS.filter(function (st) { return s[st.key]; }).length;
    box.className = 'hotelws-setup';
    box.innerHTML = '<span class="hotelws-setup-label">Setup</span><span class="hotelws-meter" aria-hidden="true"><i style="width:' + Math.round(doneCount / total * 100) + '%"></i></span>' +
      '<span class="hotelws-setup-count">' + doneCount + ' of ' + total + ' done</span>' +
      '<button type="button" class="hotelws-btn is-small is-primary" data-act="setup-finish">Finish setup</button>';
    box.hidden = false;
    var left = SETUP_STEPS.filter(function (st) { return !s[st.key]; }).map(function (st) { return st.label; });
    var list = left.length > 1 ? left.slice(0, -1).join(', ') + ' and ' + left[left.length - 1] : left[0];
    var already = stepPending(h, 'subscription') && stepPending(h, 'permissions') ? 'The ' + TRIAL_DAYS + '-day trial is running and the default menu pages are allowed. '
      : stepPending(h, 'subscription') ? 'The ' + TRIAL_DAYS + '-day trial is already running. ' : stepPending(h, 'permissions') ? 'The default menu pages are allowed. ' : '';
    note.textContent = already + list + (left.length > 1 ? ' are' : ' is') + ' optional. Save ' + (left.length > 1 ? 'them' : 'it') + ', or choose Finish setup.';
    note.hidden = false;
  }

  /* --------------------------------------------------- unsaved-changes guard */
  function settingsDirty() { var el = document.getElementById('propSettingsDirty'); return !!el && !el.hidden; }
  function refreshDirty() {
    if (settingsDirty()) { state.dirty.settings = true; } else { delete state.dirty.settings; }
  }
  function plainById(id) { for (var i = 0; i < PLAIN.length; i++) { if (same(PLAIN[i].id, id)) { return PLAIN[i]; } } return null; }
  function showGuard(lost) {
    var p = String(state.pending), cancel = p === CANCEL, h = current(), text, stay, go = 'Discard and switch';
    var req = p.indexOf(REQ) === 0 ? requestById(p.slice(REQ.length)) : null;
    var to = p.indexOf(HOTEL) === 0 ? (hotelById(p.slice(HOTEL.length)) || plainById(p.slice(HOTEL.length))) : null;
    var nextName = cancel ? '' : p === NEW ? 'New property' : req ? 'the request for ' + (req.property || req.person) : to ? to.name : 'that property';
    var tabs = lost.filter(function (k) { return k !== 'register'; }).map(function (k) { return TAB_LABEL[k]; }).join(' and ');
    if (lost.indexOf('register') !== -1) {
      text = 'The new property is not created yet. ' + (cancel ? 'Cancelling' : 'Opening ' + nextName) + ' will discard what you typed.' +
        (tabs ? ' Unsaved changes in ' + tabs + (h ? ' for ' + h.name : '') + ' will be discarded too.' : '');
      stay = 'Keep editing';
      if (cancel) { go = 'Discard'; }
    } else {
      text = 'Unsaved changes in ' + tabs + (h ? ' for ' + h.name : '') + '. Opening ' + nextName + ' will discard them.';
      stay = h ? 'Stay on ' + h.name : 'Stay';
    }
    $('#hotelwsGuardText').textContent = text;
    $('#hotelwsGuardStay').textContent = stay;
    $('#hotelwsGuardGo').textContent = go;
    $('#hotelwsGuard').hidden = false;
    $('#hotelwsGuardStay').focus();
  }
  function hideGuard() { $('#hotelwsGuard').hidden = true; }

  /* --------------------------------------------------------------------- tabs */
  var opened = {};
  function setTab(tab) {
    if (TABS.indexOf(tab) === -1) { return; }
    forgetSecrets(tab);
    state.tab = tab;
    syncTabs();
    renderSetup();
    writeAddress();
    openTab(tab);
    if (tab === 'permissions') { queueFitModNav(); }
  }
  /* A password that was shown, and the one held while Extend Subscription is open, do not outlive
     the tab they were on - the popups they replace were closed before anything else could be done. */
  function forgetSecrets(nextTab) {
    if (revealed != null && nextTab !== 'details') { revealed = null; renderDetails(); }
    if (sub && nextTab !== 'subscription') { dropSubscription(); renderSubscription(); }
  }
  /* A tab's content is read from the server the first time it is opened, not on every page load. */
  function openTab(tab) {
    if (state.mode !== 'hotel' || !current()) { return; }
    if (tab === 'permissions' && !opened.permissions) { opened.permissions = true; loadPermissions(); }
    if (tab === 'fiscal' && !opened.fiscal) { opened.fiscal = true; loadFiscal(); }
  }
  function syncTabs() {
    refreshDirty();
    TABS.forEach(function (t) {
      var btn = $('#hotelwsTab-' + t), panel = $('#hotelwsPanel-' + t), on = t === state.tab;
      btn.classList.toggle('is-active', on);
      btn.setAttribute('aria-selected', on ? 'true' : 'false');
      btn.tabIndex = on ? 0 : -1;
      panel.hidden = !on;
      var dot = $('.hotelws-tab-dot', btn);
      if (state.dirty[t] && !dot) { btn.insertAdjacentHTML('beforeend', '<i class="hotelws-tab-dot" title="Unsaved changes"></i><span class="hotelws-sr">(unsaved changes)</span>'); }
      if (!state.dirty[t] && dot) { dot.nextElementSibling.remove(); dot.remove(); }
    });
  }
  function markDirty(key) { if (!state.dirty[key]) { state.dirty[key] = true; syncTabs(); } }
  function clearDirty(key) {
    if (state.dirty[key]) { delete state.dirty[key]; syncTabs(); }
    if (!dirtyKeys().length) { state.pending = null; hideGuard(); }
  }
  /* The open tab is kept in the address (?hotelId=..&tab=..), so a refresh opens the same one. */
  function writeAddress() {
    if (!state.hotelId) { return; }
    try { window.history.replaceState(null, '', pageUrl(state.hotelId, state.tab)); } catch (e) { /* an old browser keeps the address as it is */ }
  }

  /* ----------------------------------------------------------- small builders */
  function card(icon, title, desc, body) {
    return '<div class="hotelws-card"><div class="hotelws-card-head"><span class="hotelws-card-ic">' + ic(icon) + '</span><div><h4 class="hotelws-card-title">' + esc(title) + '</h4>' +
      (desc ? '<p class="hotelws-card-desc">' + esc(desc) + '</p>' : '') + '</div></div><div class="hotelws-card-body">' + body + '</div></div>';
  }
  function fact(label, value) { return '<dt>' + esc(label) + '</dt><dd>' + (value ? esc(value) : '<span class="hotelws-none">Not set</span>') + '</dd>'; }
  function factHtml(label, html) { return '<dt>' + esc(label) + '</dt><dd>' + html + '</dd>'; }
  function pill(h) { var key = statusKey(h); return '<span class="hotelws-pill is-' + key + '"><i class="hotelws-dot is-' + key + '"></i>' + esc(STATUS[key]) + '</span>'; }
  function setError(id, msg) {
    var el = document.getElementById(id), err = document.getElementById(id + 'Err');
    if (el) { el.setAttribute('aria-invalid', msg ? 'true' : 'false'); }
    if (err) { err.textContent = msg || ''; err.hidden = !msg; }
    return !msg;
  }
  /* copies text; resolves true when the browser allowed it */
  function copyToClipboard(text) {
    try {
      if (navigator.clipboard && navigator.clipboard.writeText) { return navigator.clipboard.writeText(text).then(function () { return true; }, function () { return legacyCopy(text); }); }
    } catch (e) { /* fall through */ }
    return Promise.resolve(legacyCopy(text));
  }
  function legacyCopy(text) {
    var ta = document.createElement('textarea'), ok = false;
    ta.value = text; ta.setAttribute('readonly', ''); ta.style.position = 'fixed'; ta.style.top = '-1000px';
    document.body.appendChild(ta); ta.select();
    try { ok = document.execCommand('copy'); } catch (e) { ok = false; }
    document.body.removeChild(ta);
    return ok;
  }

  /* ================= TAB 1: VIEW DETAILS =================
     What the row menu of Property Control offered: View Details (address, password, currency,
     property id, Stripe fee), Link / Unlink From Channel Manager, Active / Inactive and Delete.
     Every button posts to the same /ActivateProperties action, with the same password check. */
  var RESERVATION_LINK = 'http://www.smartpmspro.com:443/smartapi/api/Reservation/GetReservation?id=';
  function reservationLink(propertyId) {
    var id = String(propertyId || '').trim();
    if (!id || id.toLowerCase() === 'blank') { return ''; }
    return RESERVATION_LINK + encodeURIComponent(id);
  }
  var revealed = null, feeEditing = false;
  function superOnly(panelId, title) {
    $('#' + panelId).innerHTML = '<div class="hotelws-panel-head"><div class="hotelws-panel-heading"><h3 class="hotelws-panel-title">' + esc(title) + '</h3></div></div>' +
      '<div class="hotelws-card"><p class="hotelws-empty">This page is available to super users only.</p></div>';
  }
  function renderDetails() {
    var h = current(), panel = $('#hotelwsPanel-details');
    if (!h) { return; }
    if (!IS_SUPER || h.plain) {
      if (!IS_SUPER) { superOnly('hotelwsPanel-details', 'View Details'); return; }
      panel.innerHTML = '<div class="hotelws-panel-head"><div class="hotelws-panel-heading"><h3 class="hotelws-panel-title">View Details</h3></div></div>' +
        '<div class="hotelws-card"><p class="hotelws-empty">' + esc(h.name) + ' is not in the Property Control list, so its details and actions are not available here. Property Settings is.</p></div>';
      return;
    }
    var s = SELECTED && same(SELECTED.id, h.id) ? SELECTED : {}, active = isActive(h), link = reservationLink(h.propertyId), linked = !!h.propertyId;
    var zone = s.timeZone ? (ZONES.filter(function (z) { return z.id === s.timeZone; })[0] || { name: s.timeZone }).name : '';
    var feeHtml = feeEditing
      ? '<span class="hotelws-inline"><input class="hotelws-input is-short" id="hotelwsFee" type="text" inputmode="decimal" maxlength="10" value="' + esc(h.fee) + '" aria-label="Stripe fee" aria-describedby="hotelwsFeeErr" autocomplete="off">' +
        '<button type="button" class="hotelws-btn is-small is-primary" data-act="det-fee-save">Save</button><button type="button" class="hotelws-btn is-small" data-act="det-fee-cancel">Cancel</button></span>' +
        '<p class="hotelws-err" id="hotelwsFeeErr" hidden></p>'
      : '<span class="hotelws-inline"><span data-fee title="Double click to edit">' + (h.fee ? esc(h.fee) : '<span class="hotelws-none">Not set</span>') + '</span>' +
        '<button type="button" class="hotelws-link" data-act="det-fee-edit">' + ic('edit') + 'Edit</button></span>';
    var passHtml = revealed != null
      ? '<span class="hotelws-inline"><code class="hotelws-secret" id="hotelwsSecret"></code>' +
        '<button type="button" class="hotelws-link" data-act="det-pass-copy">' + ic('copy') + 'Copy</button><button type="button" class="hotelws-link" data-act="det-pass-hide">' + ic('eyeoff') + 'Hide</button></span>'
      : '<span class="hotelws-inline"><span>Hidden</span><button type="button" class="hotelws-link" data-act="det-pass-show">' + ic('eye') + 'Show</button></span>';
    panel.innerHTML =
      '<div class="hotelws-panel-head"><div class="hotelws-panel-heading"><h3 class="hotelws-panel-title">View Details</h3><p class="hotelws-panel-sub">Address, password, currency and fee for ' + esc(h.name) + '.</p></div></div>' +
      '<div class="hotelws-detgrid">' +
        card('building', 'Property', '', '<dl class="hotelws-facts">' + fact('Property name', h.name) + fact('Address', h.address) + (s.city ? fact('City', s.city) : '') + (s.postcode ? fact('Post code', s.postcode) : '') +
          (zone ? fact('Time zone', zone) : '') + fact('Email', h.email) + fact('Contact', h.phone) + (s.website ? fact('Website', s.website) : '') + '</dl>') +
        card('card', 'Plan and billing', '', '<dl class="hotelws-facts">' + factHtml('Status', pill(h)) + fact('Currency', h.currency) + factHtml('Stripe fee', feeHtml) +
          fact('Registration date', longMdy(h.reg)) + fact('Expiry', longMdy(h.exp)) + '</dl>' +
          '<p class="hotelws-actions"><button type="button" class="hotelws-btn" data-act="goto" data-goto="subscription">' + ic('calendar') + 'Extend the subscription</button></p>') +
        card('user', 'Hotel Login', '', '<dl class="hotelws-facts">' + fact('Username', h.user) + factHtml('Password', passHtml) + '</dl>' +
          '<p class="hotelws-help" id="hotelwsPassNote" role="status"></p>' +
          '<p class="hotelws-actions"><button type="button" class="hotelws-btn" data-act="det-password">' + ic('lock') + 'Change password</button></p>') +
        card('plug', 'Channel manager and status', '',
          '<dl class="hotelws-facts">' + factHtml('Property ID', link
            ? '<span class="hotelws-inline"><a class="hotelws-anchor" href="' + esc(link) + '" target="_blank" rel="noopener noreferrer">' + esc(h.propertyId) + '</a>' +
              '<button type="button" class="hotelws-link" data-act="det-link-copy">' + ic('copy') + 'Copy link</button></span>'
            : (h.propertyId ? esc(h.propertyId) : '<span class="hotelws-none">Not set</span>')) + '</dl>' +
          '<p class="hotelws-help" id="hotelwsLinkNote" role="status"></p>' +
          '<div class="hotelws-row"><div class="hotelws-row-text"><div class="hotelws-row-title">Channel manager: ' + (linked ? 'linked' : 'not linked') + '</div><div class="hotelws-row-desc">' + (linked ? 'Disconnect the channel manager.' : 'Connect the channel manager.') + '</div></div>' +
            (linked ? '<button type="button" class="hotelws-btn is-danger" data-act="det-unlink">Unlink From Channel Manager</button>' : '<button type="button" class="hotelws-btn" data-act="det-link">Link To Channel Manager</button>') + '</div>' +
          '<div class="hotelws-row"><div class="hotelws-row-text"><div class="hotelws-row-title">Property is ' + (active ? 'active' : 'inactive') + '</div><div class="hotelws-row-desc">' + (active ? 'Make this property inactive.' : 'Make this property active.') + '</div></div>' +
            '<button type="button" class="hotelws-btn' + (active ? ' is-danger' : '') + '" data-act="' + (active ? 'det-inactive' : 'det-active') + '">' + (active ? 'Inactive' : 'Active') + '</button></div>' +
          /* Delete only once the property is inactive - the server refuses it otherwise, with the same rule */
          (same(h.active, 'INACTIVE') ? '<div class="hotelws-row"><div class="hotelws-row-text"><div class="hotelws-row-title">Delete</div><div class="hotelws-row-desc">Remove this property. This cannot be undone.</div></div>' +
            '<button type="button" class="hotelws-btn is-danger" data-act="det-delete">' + ic('trash') + 'Delete</button></div>' : '')) +
      '</div>';
    /* textContent, never innerHTML - a stored password is data */
    if (revealed != null) { $('#hotelwsSecret').textContent = revealed; }
  }
  /* What a reply of /ActivateProperties changed on the row (applyRow of the old script). */
  function applyRow(r) {
    var h = hotelById(pick(r, 'hotelId')) || current();
    if (!h) { return; }
    if (pick(r, 'expiryDate')) { h.exp = pick(r, 'expiryDate'); }
    if (pick(r, 'subscriptionType')) { h.subscription = pick(r, 'subscriptionType'); }
    if (pick(r, 'activeStatus')) { h.active = pick(r, 'activeStatus'); }
    if (pick(r, 'bucket')) { h.bucketName = pick(r, 'bucket'); }
    /* propertyId is cleared by Unlink and set by Link, so an empty string is a real value here */
    if (typeof pick(r, 'propertyId') === 'string') { h.propertyId = pick(r, 'propertyId'); }
    if (same(h.id, state.hotelId)) { state.bucket = bucketOf(h); }
    renderRail(); renderHeader(); renderDetails(); renderSubscription();
  }
  function named(template, name) { return template.replace('{name}', function () { return esc(name); }); }
  function askPassword(h, opts) {
    openDialog({
      title: opts.title, html: named(opts.ask, h.name), sub: opts.sub, password: true, buttons: opts.buttons,
      run: opts.run,
      done: function (r, key) {
        if (opts.done) { opts.done(r, key); return; }
        applyRow(r);
        toast(messageOf(r, opts.okMsg), pick(r, 'isWarning') ? 'error' : '');
      }
    });
  }
  function detailsAct(act) {
    var h = current();
    if (!h || h.plain) { return; }
    var base = URLS.activate + '/';
    switch (act) {
      case 'det-pass-show':
        askPassword(h, { title: 'Show password', ask: 'Show the stored password for <b>{name}</b>?', buttons: [{ key: 'go', label: 'Show password' }],
          run: function (k, pwd) { return postJson(base + 'Reveal', { hotelId: h.id, password: pwd }); },
          done: function (r) { revealed = String(pick(r, 'revealedPassword') || ''); renderDetails(); var b = $('[data-act="det-pass-hide"]'); if (b) { b.focus(); } } });
        break;
      case 'det-pass-hide': revealed = null; renderDetails(); var show = $('[data-act="det-pass-show"]'); if (show) { show.focus(); } break;
      case 'det-pass-copy':
        copyToClipboard(revealed || '').then(function (ok) { $('#hotelwsPassNote').textContent = ok ? 'Password copied.' : 'Could not copy automatically. Select the password and press Ctrl+C.'; });
        break;
      case 'det-link-copy':
        copyToClipboard(reservationLink(h.propertyId)).then(function (ok) { $('#hotelwsLinkNote').textContent = ok ? 'Link copied.' : 'Could not copy automatically. Open the link and copy it from the address bar.'; });
        break;
      case 'det-password':
        setTab('settings');
        var box = document.getElementById('propSettingsPassword');
        if (box) { box.focus(); }
        break;
      case 'det-fee-edit': feeEditing = true; renderDetails(); var fee = $('#hotelwsFee'); fee.focus(); fee.select(); break;
      case 'det-fee-cancel': feeEditing = false; renderDetails(); $('[data-act="det-fee-edit"]').focus(); break;
      case 'det-fee-save': saveFee(h); break;
      case 'det-link':
        askPassword(h, { title: 'Link To Channel Manager', ask: 'Link <b>{name}</b> to the channel manager?', sub: 'Where do you want to link the property?',
          buttons: [{ key: 'staging', label: 'Staging' }, { key: 'app', label: 'Live' }], okMsg: 'Linked to the channel manager.',
          run: function (k, pwd) { return postJson(base + 'Link', { hotelId: h.id, channel: k, password: pwd }, 120000); } });
        break;
      case 'det-unlink':
        askPassword(h, { title: 'Unlink From Channel Manager', ask: 'Unlink <b>{name}</b> from the channel manager?', buttons: [{ key: 'go', label: 'Unlink', danger: true }], okMsg: 'Unlinked from the channel manager.',
          run: function (k, pwd) { return postJson(base + 'Unlink', { hotelId: h.id, propertyId: h.propertyId || '', password: pwd }, 120000); } });
        break;
      case 'det-inactive':
      case 'det-active':
        var toActive = act === 'det-active';
        askPassword(h, { title: toActive ? 'Active' : 'Inactive', ask: toActive ? 'Set <b>{name}</b> to active?' : 'Set <b>{name}</b> to inactive?',
          buttons: [{ key: 'go', label: toActive ? 'Set active' : 'Set inactive', danger: !toActive }], okMsg: toActive ? 'Property is active.' : 'Property is inactive.',
          run: function (k, pwd) { return postJson(base + 'Status', { hotelId: h.id, status: toActive ? 'ACTIVE' : 'INACTIVE', password: pwd }); } });
        break;
      case 'det-delete':
        askPassword(h, { title: 'Delete property', ask: 'Are you sure you want to delete <b>{name}</b>? This cannot be undone.', buttons: [{ key: 'go', label: 'Delete', danger: true }],
          run: function (k, pwd) { return postJson(base + 'Delete', { hotelId: h.id, propertyId: h.propertyId || '', password: pwd }, 120000); },
          done: function (r) { afterDelete(h, r); } });
        break;
    }
  }
  function saveFee(h) {
    var box = $('#hotelwsFee'), value = box.value.trim();
    if (!/^\d+(\.\d+)?$/.test(value)) { setError('hotelwsFee', 'Stripe fee must be a number, e.g. 1.50'); box.focus(); return; }
    setError('hotelwsFee', '');
    busy(true);
    postJson(URLS.activate + '/Field', { hotelId: h.id, field: 'stripefee', value: value }).then(function (r) {
      busy(false);
      if (!isOk(r)) { setError('hotelwsFee', messageOf(r)); box.focus(); return; }
      h.fee = String(pick(r, 'value') != null && pick(r, 'value') !== '' ? pick(r, 'value') : value);
      feeEditing = false;
      renderDetails();
      toast(messageOf(r, 'Stripe fee updated.'));
      $('[data-act="det-fee-edit"]').focus();
    });
  }
  /* The property is gone, so the page is opened again without it. A delete the channel manager
     did not confirm is not something to show as a tick and forget: it has to be read first. */
  function afterDelete(h, r) {
    var i = HOTELS.indexOf(h), msg = messageOf(r, 'Property deleted.');
    if (i !== -1) { HOTELS.splice(i, 1); }
    setSetup(h, null);
    function leave() { busy(true, 'Opening the list\u2026'); window.location.href = pageUrl('', 'details'); }
    if (pick(r, 'isWarning')) {
      openDialog({ title: 'Property deleted', html: esc(msg), cancel: 'Close', buttons: [{ key: 'ok', label: 'OK' }], run: function () { return true; }, done: leave });
      $('[data-dialog="cancel"]').hidden = true;
      return;
    }
    toast(msg);
    window.setTimeout(leave, 1200);
  }

  /* ================= TAB 2: PROPERTY SETTINGS =================
     The form, its rules and its Save are the existing page's own (PropertySettings.js). This file
     only adds "Copy tax and options from...", and listens for the form's own "unsaved" marker and
     its "saved" event. */
  function settingsForm() { return document.getElementById('propSettingsForm'); }
  function fillCopyList() {
    var box = $('#hotelwsSetCopy'), h = current();
    if (!box || !h) { return; }
    var others = PLAIN.filter(function (o) { return !same(o.id, h.id); });
    if (!others.length || !settingsForm()) { box.hidden = true; return; }
    box.innerHTML = '<option value="">Copy tax and options from\u2026</option>' + others.map(function (o) { return '<option value="' + esc(o.id) + '">' + esc(o.name) + '</option>'; }).join('');
    box.hidden = false;
    if (box.getAttribute('data-wired')) { return; }
    box.setAttribute('data-wired', 'true');
    /* The select sits in the form's own head, where the form's script counts every input or change
       as an edit of the form. Its events are handled here and go no further. */
    box.addEventListener('input', function (e) { e.stopPropagation(); });
    box.addEventListener('change', function (e) {
      var id = box.value, name = box.selectedIndex > 0 ? box.options[box.selectedIndex].text : '';
      e.stopPropagation();
      box.value = '';
      if (id) { copySettingsFrom(id, name); }
    });
  }
  function fire(el, type) { el.dispatchEvent(new Event(type, { bubbles: true })); }
  /* Each value is put in through the form's own checkbox and box, with the same events a person
     would cause, so the form's own rules (one of GST / VAT / bed tax, read-only boxes, the
     "Unsaved changes" marker) all run as if it had been typed. */
  function setTax(form, key, value) {
    var check = form.querySelector('[data-tax="' + key + '"]'), box = form.querySelector('[data-taxbox="' + key + '"]'), on = String(value || '').trim() !== '';
    if (!check || !box) { return; }
    if (check.checked !== on) { check.checked = on; fire(check, 'change'); }
    if (on) { box.readOnly = false; box.value = String(value).trim(); fire(box, 'input'); }
  }
  function setCheck(id, on) {
    var el = document.getElementById(id);
    if (!el || el.checked === !!on) { return; }
    el.checked = !!on;
    fire(el, 'change');
  }
  /* Copy = tax + property options of another property, loaded into the form as unsaved changes.
     Property information (name, login, contact, address), "Property active", branding, FBR and
     the channel-manager switches are never copied. */
  function copySettingsFrom(id, name) {
    var form = settingsForm(), back = $('#hotelwsSetCopy');
    if (!form) { return; }
    busy(true, 'Reading ' + name + '\u2026');
    getJson(URLS.copy + '?hotelId=' + encodeURIComponent(id)).then(function (r) {
      busy(false);
      if (!isOk(r)) { toast(messageOf(r, 'That property\u2019s settings could not be read.'), 'error'); return; }
      ['gst', 'bedtax', 'vat', 'banktransfertax'].forEach(function (k) { setTax(form, k, ''); });
      setTax(form, 'gst', pick(r, 'gst')); setTax(form, 'bedtax', pick(r, 'bedTax')); setTax(form, 'vat', pick(r, 'vat')); setTax(form, 'banktransfertax', pick(r, 'bankTransferTax'));
      setCheck('propSettingsIncludeVat', pick(r, 'includeInRate'));
      setCheck('propSettingsShowVatOnInvoice', pick(r, 'showVatOnInvoice'));
      setCheck('propSettingsMonthWise', pick(r, 'monthWise'));
      setCheck('propSettingsIsRestaurant', pick(r, 'isRestaurant'));
      setCheck('propSettingsClosingEnabled', pick(r, 'isClosing'));
      setCheck('propSettingsRoundTotal', pick(r, 'isRoundTotal'));
      if (back) { back.focus(); }
      syncTabs();
      toast('Tax and property options copied from ' + (pick(r, 'name') || name) + '. Check them, then save.');
    });
  }
  /* After the form's own Save: the list, the header and View Details show the new values. */
  function settingsSaved() {
    var h = current(), form = settingsForm();
    if (h && form && !h.plain) {
      var el = form.elements;
      if (el.Name && el.Name.value.trim()) { h.name = el.Name.value.trim(); }
      if (el.Email) { h.email = el.Email.value.trim(); }
      if (el.Phone) { h.phone = el.Phone.value.trim(); }
      if (el.Address) { h.address = el.Address.value.trim(); }
      if (el.Username) { h.user = el.Username.value.trim(); }
      if (el.StripeFee) { h.fee = el.StripeFee.value.trim(); }
      var active = document.getElementById('propSettingsActive');
      if (active) { h.active = active.checked ? 'ACTIVE' : 'INACTIVE'; h.bucketName = ''; state.bucket = bucketOf(h); }
      renderRail(); renderHeader(); renderDetails(); renderSubscription();
    }
    syncTabs();
    completeStep('settings', '');
  }
  function watchSettings() {
    var marker = document.getElementById('propSettingsDirty');
    document.addEventListener('propsettings:saved', settingsSaved);
    if (marker && typeof MutationObserver === 'function') {
      new MutationObserver(function () { syncTabs(); if (!dirtyKeys().length) { state.pending = null; hideGuard(); } }).observe(marker, { attributes: true, attributeFilter: ['hidden'] });
    }
  }

  /* ================= TAB 3: HOTEL PERMISSIONS =================
     A switch per page: on = this property has the page. Nothing is sent until Save.

       pages added     POST /PagesToHotel/Allocate    (the old "Allocate" / "Allocate All")
       pages removed   POST /PagesToHotel/Remove      (the old "Remove")
       actions         POST /AssignHotelActionPermissions/Save - only the actions that were changed,
                       so nothing a property already has is switched off by accident

     What a property already has is read from /PagesToHotel/Allocated and
     /AssignHotelActionPermissions/Cards, the reads "Preview" used. The server writes pages BY
     NAME and allocates by the property's e-mail; actions are saved by "hotelId|userId". */
  var PAGES = (island('hotelwsPagesData', []) || []).map(function (r, n) {
    return { key: 'r' + n, pageName: String(r[0] || ''), id: String(r[0] || '').trim().toLowerCase(), menu: String(r[1] || ''), category: String(r[2] || '') || 'Other', location: String(r[3] || ''), show: Number(r[4]) };
  }).filter(function (p) { return p.id; });
  var GROUPS = [];
  (function () {
    var byName = {};
    PAGES.forEach(function (p) {
      var k = p.category.toLowerCase();
      if (!byName[k]) { byName[k] = { group: p.category, items: [] }; GROUPS.push(byName[k]); }
      byName[k].items.push(p);
    });
  })();
  var PAGE_BY_KEY = {};
  PAGES.forEach(function (p) { PAGE_BY_KEY[p.key] = p; });
  var ACTIONS = {}; /* page name (lower) -> [{ m: menuId, a: actionId, n: caption }] */
  (function () {
    var raw = island('hotelwsActionsData', {}) || {};
    Object.keys(raw).forEach(function (page) {
      ACTIONS[page.trim().toLowerCase()] = (raw[page] || []).map(function (x) { return { m: Number(x[0]), a: Number(x[1]), n: String(x[2] || '') }; });
    });
  })();
  var PAGE_OF_MENU = {};
  Object.keys(ACTIONS).forEach(function (p) { ACTIONS[p].forEach(function (x) { PAGE_OF_MENU[x.m] = p; }); });
  var PERM_HOTELS = (island('hotelwsPermHotels', []) || []).filter(function (h) { return h && h[0]; }).map(function (h) { return { email: String(h[0]), name: String(h[1] || h[0]) }; });
  var KEY_BY_EMAIL = {};
  (island('hotelwsKeysData', []) || []).forEach(function (k) { if (k && k[0] && k[1]) { KEY_BY_EMAIL[String(k[0]).trim().toLowerCase()] = String(k[1]); } });

  function actKey(pageId, actionId) { return pageId + '\n' + actionId; }
  function cloneSet(o) { var c = {}; Object.keys(o).forEach(function (k) { c[k] = true; }); return c; }
  /* The e-mail this property is allocated by: the hotel account whose key starts with this
     hotel id (how "?hotelId=" always found it), else the property's own e-mail. */
  function permTarget(h) {
    var email = '';
    Object.keys(KEY_BY_EMAIL).forEach(function (k) { if (!email && same(KEY_BY_EMAIL[k].split('|')[0], h.id)) { email = k; } });
    if (!email) { email = h.email.trim().toLowerCase(); }
    var hit = PERM_HOTELS.filter(function (o) { return o.email.trim().toLowerCase() === email; })[0];
    return hit ? { email: hit.email, name: hit.name, key: KEY_BY_EMAIL[email] || '' } : null;
  }
  var perm = { target: null, loaded: false, saved: { pages: {}, support: {}, actions: {} }, draft: { pages: {}, actions: {} } };

  /** What one property has: { pages, support, actions } - or { error }. */
  function readPermissions(email, key) {
    var pagesReq = getJson(URLS.pages + '/Allocated?email=' + encodeURIComponent(email));
    var cardsReq = !key ? Promise.resolve('') : (function () {
      var body = new FormData();
      body.append('hotels', key);
      return postForm(URLS.actions + '/Cards', body).then(function (r) {
        if (!r) { return null; }
        if (r.redirected || !r.ok) { drain(r); return null; }
        return r.text();
      });
    })();
    return Promise.all([pagesReq, cardsReq]).then(function (both) {
      var res = both[0], html = both[1], out = { pages: {}, support: {}, actions: {}, actionsMissing: html === null };
      if (!isOk(res)) { return { error: messageOf(res, 'That property could not be read.') }; }
      (pick(res, 'rows') || []).forEach(function (row) {
        var id = String(pick(row, 'pageName') || '').trim().toLowerCase();
        if (!id) { return; }
        out.pages[id] = true;
        if (pick(row, 'support')) { out.support[id] = true; }
      });
      if (html) {
        /* the reply is the server's own partial; it is only read here, never put into the page */
        var doc = new DOMParser().parseFromString(html, 'text/html');
        Array.prototype.forEach.call(doc.querySelectorAll('[data-perm]'), function (label) {
          var page = PAGE_OF_MENU[Number(label.getAttribute('data-menu'))], input = label.querySelector('input');
          if (page && input && input.checked) { out.actions[actKey(page, Number(label.getAttribute('data-action')))] = true; }
        });
      }
      return out;
    });
  }
  function permMessage(text) {
    $('#hotelwsPanel-permissions').innerHTML = '<div class="hotelws-panel-head"><div class="hotelws-panel-heading"><h3 class="hotelws-panel-title">Hotel Permissions</h3></div></div>' +
      '<div class="hotelws-card"><p class="hotelws-empty" id="hotelwsPermMsg">' + esc(text) + '</p>' +
      (perm.target ? '<p class="hotelws-actions is-center"><button type="button" class="hotelws-btn" data-act="perm-reload">Try again</button></p>' : '') + '</div>';
  }
  function loadPermissions() {
    var h = current(), panel = $('#hotelwsPanel-permissions');
    if (!h) { return Promise.resolve(false); }
    if (!CAN_PERMIT) { perm.target = null; permMessage(root.getAttribute('data-permit-message') || 'Only authorised super users can allocate hotel permissions.'); return Promise.resolve(false); }
    perm.target = permTarget(h);
    if (!perm.target) { permMessage('No hotel account was found for ' + h.name + ', so its permissions cannot be shown here.'); return Promise.resolve(false); }
    if (!PAGES.length) { perm.target = null; permMessage('No menu pages were found to allocate.'); return Promise.resolve(false); }
    panel.innerHTML = '<div class="hotelws-card"><p class="hotelws-empty" role="status">Reading what ' + esc(h.name) + ' already has\u2026</p></div>';
    return readPermissions(perm.target.email, perm.target.key).then(function (got) {
      if (got.error) { perm.loaded = false; permMessage(got.error); return false; }
      perm.loaded = true;
      perm.saved = { pages: got.pages, support: got.support, actions: got.actions };
      perm.actionsOff = !perm.target.key || got.actionsMissing;
      perm.draft = { pages: cloneSet(got.pages), actions: cloneSet(got.actions) };
      state.permModule = 'all'; state.permView = 'all'; state.alsoApply = {};
      clearDirty('permissions');
      renderPermissions();
      return true;
    });
  }
  function actionsOf(p) { return perm.actionsOff ? [] : (ACTIONS[p.id] || []); }
  function setPage(p, on) {
    var d = perm.draft;
    if (on) {
      d.pages[p.id] = true;
      actionsOf(p).forEach(function (x) { var k = actKey(p.id, x.a); if (perm.saved.actions[k]) { d.actions[k] = true; } });
    } else {
      delete d.pages[p.id];
      actionsOf(p).forEach(function (x) { delete d.actions[actKey(p.id, x.a)]; });
    }
  }
  /* One entry per page NAME (the same page can sit under two menus; the server knows it by name). */
  function uniquePages() {
    var seen = {}, out = [];
    PAGES.forEach(function (p) { if (!seen[p.id]) { seen[p.id] = true; out.push(p); } });
    return out;
  }
  function permDiff() {
    var saved = perm.saved, d = perm.draft, out = { addP: [], remP: [], acts: [] };
    uniquePages().forEach(function (p) {
      var isOn = !!d.pages[p.id], was = !!saved.pages[p.id];
      if (isOn && !was) { out.addP.push(p.pageName); }
      if (!isOn && was) { out.remP.push(p.pageName); }
      if (!isOn) { return; }
      actionsOf(p).forEach(function (x) {
        var k = actKey(p.id, x.a), now = !!d.actions[k];
        if (now !== !!saved.actions[k]) { out.acts.push({ menuId: x.m, actionId: x.a, allowed: now }); }
      });
    });
    out.count = out.addP.length + out.remP.length + out.acts.length;
    return out;
  }
  function diffText(diff) {
    var parts = [];
    if (diff.addP.length) { parts.push(plural(diff.addP.length, 'page') + ' added'); }
    if (diff.remP.length) { parts.push(plural(diff.remP.length, 'page') + ' removed'); }
    if (diff.acts.length) { parts.push(plural(diff.acts.length, 'action') + ' changed'); }
    return parts.join(', ');
  }
  function permOthers() { var mine = perm.target.email.trim().toLowerCase(); return PERM_HOTELS.filter(function (o) { return o.email.trim().toLowerCase() !== mine; }); }
  /* The module list scrolls inside its own box. Its height is whatever is left of the window under
     it (above the save bar), so the last module can be reached without scrolling the page. */
  function fitModNav() {
    var nav = $('#hotelwsModNav');
    if (!nav) { return; }
    if (window.getComputedStyle(nav).position === 'static' || !nav.offsetParent) { nav.style.maxHeight = ''; return; } /* narrow layout: modules are chips */
    /* the room the save bar takes is reserved by its height, not by where it happens to be: its
       place depends on how tall this list is, and the list must not depend on it in return */
    var bar = $('.hotelws-savebar', nav.closest('.hotelws-panel') || root);
    var room = window.innerHeight - nav.getBoundingClientRect().top - (bar ? bar.offsetHeight + 14 : 0) - 8;
    nav.style.maxHeight = Math.max(180, Math.floor(room)) + 'px';
  }
  var fitQueued = false;
  function queueFitModNav() {
    if (fitQueued) { return; }
    fitQueued = true;
    window.requestAnimationFrame(function () { fitQueued = false; fitModNav(); });
  }
  window.addEventListener('scroll', queueFitModNav, { passive: true });
  window.addEventListener('resize', queueFitModNav);

  function renderPermissions() {
    var h = current(), others = permOthers();
    $('#hotelwsPanel-permissions').innerHTML =
      '<div class="hotelws-panel-head"><div class="hotelws-panel-heading"><h3 class="hotelws-panel-title">Hotel Permissions</h3><p class="hotelws-panel-sub">' +
        (stepPending(h, 'permissions') ? 'SignUp allowed the default menu pages for ' + esc(h.name) + '. Switch pages on or off, or copy another property\u2019s permissions.' : 'Switch a page on to give ' + esc(h.name) + ' access to it. Actions appear under each allowed page.') + '</p></div></div>' +
      '<div class="hotelws-card hotelws-permbar">' +
        '<div class="hotelws-permsum"><span><b id="hotelwsPermCount"></b> pages allowed</span><span class="hotelws-meter" aria-hidden="true"><i id="hotelwsPermMeter"></i></span></div>' +
        '<label class="hotelws-search">' + ic('search') + '<input class="hotelws-input" type="search" id="hotelwsPermSearch" placeholder="Search menu, page or category" aria-label="Search menu, page or category" autocomplete="off" maxlength="100"></label>' +
        '<span class="hotelws-seg" role="group" aria-label="Show pages">' +
          '<button type="button" data-act="perm-view" data-view="all" class="is-active" aria-pressed="true">All</button>' +
          '<button type="button" data-act="perm-view" data-view="on" aria-pressed="false">Allowed</button>' +
          '<button type="button" data-act="perm-view" data-view="off" aria-pressed="false">Not allowed</button></span>' +
        '<select class="hotelws-select is-auto" id="hotelwsPermCopy" aria-label="Copy permissions from another property"><option value="">Copy permissions from\u2026</option>' +
          others.map(function (o, i) { return '<option value="' + i + '">' + esc(o.name) + '</option>'; }).join('') + '</select>' +
      '</div>' +
      (perm.actionsOff ? '<p class="hotelws-hint">' + ic('info') + '<span>' + (perm.target.key ? 'The actions of this property could not be read just now, so only pages are shown.' : 'No hotel account key was found for this property, so only pages can be set here, not actions.') + '</span></p>' : '') +
      '<div class="hotelws-permgrid">' +
        '<nav class="hotelws-card hotelws-modnav" id="hotelwsModNav" aria-label="Modules"></nav>' +
        '<div class="hotelws-card" id="hotelwsPermPages"></div>' +
      '</div>' +
      '<div class="hotelws-savebar">' +
        '<p id="hotelwsPermPending"></p>' +
        '<button type="button" class="hotelws-btn" data-act="perm-discard" id="hotelwsPermDiscard">Discard</button>' +
        '<div class="hotelws-popwrap"><button type="button" class="hotelws-btn" data-act="perm-scope" id="hotelwsScopeBtn" aria-expanded="false" aria-controls="hotelwsScopePop"><span id="hotelwsScopeLabel"></span>' + ic('chev') + '</button>' +
          '<div class="hotelws-pop" id="hotelwsScopePop" hidden><p>The same additions and removals are also applied to the properties you tick. Their other pages stay as they are.</p>' +
          '<label class="hotelws-popall"><input type="checkbox" class="hotelws-check" id="hotelwsAlsoAll">All other properties (' + others.length + ')</label>' +
          others.map(function (o, i) { return '<label><input type="checkbox" class="hotelws-check" data-also="' + i + '">' + esc(o.name) + '</label>'; }).join('') + '</div></div>' +
        '<button type="button" class="hotelws-btn is-primary" data-act="perm-save" id="hotelwsPermSave">' + ic('check') + 'Save permissions</button>' +
      '</div>';
    drawPerm();
  }
  function drawPerm() {
    var panel = $('#hotelwsPanel-permissions'), saved = perm.saved, d = perm.draft;
    if (!$('#hotelwsPermSearch', panel)) { return; }
    var q = $('#hotelwsPermSearch', panel).value.trim().toLowerCase();
    var total = 0, on = 0, nav = '', body = '';
    GROUPS.forEach(function (g, gi) {
      var gOn = 0, gChanged = false, rows = '';
      g.items.forEach(function (p) {
        var isOn = !!d.pages[p.id], was = !!saved.pages[p.id], acts = actionsOf(p), actOn = 0, actChanged = false;
        acts.forEach(function (x) { var k = actKey(p.id, x.a); if (d.actions[k]) { actOn += 1; } if (!!d.actions[k] !== !!saved.actions[k]) { actChanged = true; } });
        total += 1;
        if (isOn) { on += 1; gOn += 1; }
        if (isOn !== was || (isOn && actChanged)) { gChanged = true; }
        if (state.permModule !== 'all' && state.permModule !== String(gi)) { return; }
        if (q && (p.menu + ' ' + p.pageName + ' ' + p.category + ' ' + p.location).toLowerCase().indexOf(q) === -1) { return; }
        if ((state.permView === 'on' && !isOn) || (state.permView === 'off' && isOn)) { return; }
        var id = 'hotelwsPg-' + p.key;
        rows += '<div data-pitem>' +
          '<div class="hotelws-pageline' + (isOn ? '' : ' is-off') + (isOn && !was ? ' is-added' : '') + (!isOn && was ? ' is-removed' : '') + '">' +
            '<label class="hotelws-sw"><input type="checkbox" id="' + id + '" data-page="' + p.key + '"' + (isOn ? ' checked' : '') + '><span></span></label>' +
            '<label class="hotelws-page-name" for="' + id + '">' + esc(p.menu || p.pageName) + '</label><span class="hotelws-page-file">' + esc(p.pageName) + '</span><span class="hotelws-spacer"></span>' +
            (acts.length && isOn ? '<span class="hotelws-page-acts">' + actOn + ' of ' + acts.length + ' actions</span>' : '') +
            (isOn && !was ? '<span class="hotelws-tag is-added">Will be added</span>' : '') + (!isOn && was ? '<span class="hotelws-tag is-removed">Will be removed</span>' : '') +
          '</div>';
        if (acts.length && isOn) {
          rows += '<div class="hotelws-acts" role="group" aria-label="Actions on ' + esc(p.menu || p.pageName) + '">' + acts.map(function (x) {
            return '<label class="hotelws-chip"><input type="checkbox" class="hotelws-check" data-action="' + p.key + ':' + x.a + '"' + (d.actions[actKey(p.id, x.a)] ? ' checked' : '') + '>' + esc(x.n) + '</label>';
          }).join('') + '<button type="button" class="hotelws-link" data-act="perm-actall" data-pagekey="' + p.key + '">' + (actOn === acts.length ? 'Clear all actions' : 'Allow all actions') + '</button></div>';
        }
        rows += '</div>';
      });
      nav += '<button type="button" class="hotelws-mod' + (state.permModule === String(gi) ? ' is-active' : '') + '" data-act="perm-mod" data-mod="' + gi + '"' + (state.permModule === String(gi) ? ' aria-current="true"' : '') + '>' +
        '<span class="hotelws-mod-name">' + esc(g.group) + (gChanged ? '<i class="hotelws-mod-dot" title="Unsaved changes"></i><span class="hotelws-sr">(unsaved changes)</span>' : '') + '</span>' +
        '<span class="hotelws-mod-count">' + gOn + ' of ' + g.items.length + '</span>' +
        '<span class="hotelws-meter" aria-hidden="true"><i style="width:' + Math.round(gOn / g.items.length * 100) + '%"></i></span></button>';
      if (rows) {
        body += '<section class="hotelws-pgroup" data-pgroup><div class="hotelws-pgroup-head"><h5 class="hotelws-pgroup-name">' + esc(g.group) + '</h5>' +
          '<span class="hotelws-pgroup-count">' + gOn + ' of ' + g.items.length + ' allowed</span><span class="hotelws-spacer"></span>' +
          '<button type="button" class="hotelws-link" data-act="perm-groupall" data-group="' + gi + '">Allow all</button>' +
          '<button type="button" class="hotelws-link" data-act="perm-groupnone" data-group="' + gi + '">Remove all</button></div>' + rows + '</section>';
      }
    });
    fitModNav();
    $('#hotelwsModNav', panel).innerHTML =
      '<button type="button" class="hotelws-mod' + (state.permModule === 'all' ? ' is-active' : '') + '" data-act="perm-mod" data-mod="all"' + (state.permModule === 'all' ? ' aria-current="true"' : '') + '>' +
      '<span class="hotelws-mod-name">All modules</span><span class="hotelws-mod-count">' + on + ' of ' + total + '</span></button>' + nav;
    var title = state.permModule === 'all' ? 'All modules' : GROUPS[Number(state.permModule)].group;
    $('#hotelwsPermPages', panel).innerHTML =
      '<div class="hotelws-pages-head"><h4 class="hotelws-pages-title">' + esc(title) + '</h4>' +
      /* the old "select all" tick: every page that is shown right now, whatever the filters are */
      (body ? '<button type="button" class="hotelws-link" data-act="perm-shownall">Allow all shown</button><button type="button" class="hotelws-link" data-act="perm-shownnone">Remove all shown</button>' : '') +
      '</div>' +
      (body || '<p class="hotelws-empty" id="hotelwsPermEmpty">' + (q ? 'No page matches this search.' : state.permView === 'on' ? 'No page is allowed here yet.' : state.permView === 'off' ? 'Every page here is already allowed.' : 'No pages to show.') + '</p>');
    $('#hotelwsPermCount', panel).textContent = on + ' of ' + total;
    $('#hotelwsPermMeter', panel).style.width = (total ? Math.round(on / total * 100) : 0) + '%';
    syncPermFooter();
  }
  function syncPermFooter() {
    var h = current(), pending = $('#hotelwsPermPending');
    if (!pending || !h) { return; }
    var diff = permDiff(), n = Object.keys(state.alsoApply).length, others = permOthers().length;
    pending.className = diff.count ? 'is-pending' : '';
    pending.textContent = diff.count
      ? plural(diff.count, 'unsaved change') + ' for ' + h.name + ': ' + diffText(diff) + '.'
      : (stepPending(h, 'permissions') ? 'Check the pages for ' + h.name + ', then save to continue.' : 'No unsaved changes. Switch pages on or off, then save.');
    $('#hotelwsPermDiscard').disabled = !diff.count;
    $('#hotelwsPermSave').disabled = !diff.count && !stepPending(h, 'permissions');
    $('#hotelwsScopeLabel').textContent = 'Also apply to: ' + (n === 0 ? 'no other property' : n === others ? 'all ' + others + ' other properties' : plural(n, 'other property', 'other properties'));
    var all = $('#hotelwsAlsoAll');
    all.checked = others > 0 && n === others;
    all.indeterminate = n > 0 && n < others;
    if (diff.count) { markDirty('permissions'); } else { clearDirty('permissions'); }
  }
  /* Redraw the list but keep keyboard focus on the control that was just used. */
  function redrawPerm() {
    var a = document.activeElement, sel = null;
    if (a && root.contains(a)) {
      if (a.hasAttribute('data-page')) { sel = '[data-page="' + a.getAttribute('data-page') + '"]'; }
      else if (a.hasAttribute('data-action')) { sel = '[data-action="' + a.getAttribute('data-action') + '"]'; }
      else if (a.getAttribute('data-act') === 'perm-mod') { sel = '[data-mod="' + a.getAttribute('data-mod') + '"]'; }
      else if (a.getAttribute('data-act') === 'perm-actall') { sel = '[data-pagekey="' + a.getAttribute('data-pagekey') + '"]'; }
      else if (a.hasAttribute('data-group')) { sel = '[data-act="' + a.getAttribute('data-act') + '"][data-group="' + a.getAttribute('data-group') + '"]'; }
      else if (/^perm-shown/.test(a.getAttribute('data-act') || '')) { sel = '[data-act="' + a.getAttribute('data-act') + '"]'; }
    }
    drawPerm();
    if (sel) { var el = $(sel, $('#hotelwsPanel-permissions')); if (el) { el.focus(); } }
  }
  function permDiscard(quiet) {
    var h = current();
    perm.draft = { pages: cloneSet(perm.saved.pages), actions: cloneSet(perm.saved.actions) };
    redrawPerm();
    if (!quiet && h) { toast('Unsaved permission changes discarded for ' + h.name + '.'); }
  }
  function permCopyFrom(src) {
    busy(true, 'Reading ' + src.name + '\u2026');
    readPermissions(src.email, KEY_BY_EMAIL[src.email.trim().toLowerCase()] || '').then(function (got) {
      busy(false);
      if (got.error) { toast(got.error, 'error'); return; }
      perm.draft = { pages: cloneSet(got.pages), actions: perm.actionsOff ? cloneSet(perm.saved.actions) : cloneSet(got.actions) };
      redrawPerm();
      toast('Permissions copied from ' + src.name + '. Check the changes, then save.');
    });
  }
  function closeScope() {
    var pop = $('#hotelwsScopePop'), btn = $('#hotelwsScopeBtn');
    if (pop) { pop.hidden = true; }
    if (btn) { btn.setAttribute('aria-expanded', 'false'); }
  }
  function chunks(list, size) { var out = [], i; for (i = 0; i < list.length; i += size) { out.push(list.slice(i, i + size)); } return out; }
  /* Save: confirm first (every write on the older screen asked), then run the calls one after
     another and stop at the first one the server refuses. */
  function savePermissions() {
    var h = current(), diff = permDiff(), others = permOthers();
    var targets = Object.keys(state.alsoApply).map(function (i) { return others[Number(i)]; }).filter(Boolean), everyone = targets.length > 0 && targets.length === others.length;
    if (!diff.count) { if (stepPending(h, 'permissions')) { completeStep('permissions', 'Permissions checked for ' + h.name + '.'); } return; }
    closeScope();
    openDialog({
      title: 'Save permissions',
      html: 'For <b>' + esc(h.name) + '</b>: ' + esc(diffText(diff)) + '.',
      sub: (targets.length ? 'The same ' + (diff.remP.length ? 'additions and removals are' : 'changes are') + ' also applied to ' + (everyone ? 'every other property (' + targets.length + ')' : plural(targets.length, 'other property', 'other properties')) + '. Their other pages stay as they are. '
        : 'Only this property is affected. ') + (diff.addP.length ? 'Pages already allocated will be updated.' : ''),
      buttons: [{ key: 'go', label: 'Save permissions' }],
      run: function () { return runPermSave(h, diff, targets, everyone); },
      done: function (r) {
        state.alsoApply = {};
        loadPermissions().then(function () {
          completeStep('permissions', 'Permissions saved for ' + h.name + (targets.length ? ' and ' + plural(targets.length, 'other property', 'other properties') : '') + ': ' + diffText(diff) + '.' + (r.note ? ' ' + r.note : ''));
        });
      }
    });
  }
  function runPermSave(h, diff, targets, everyone) {
    var d = perm.draft, steps = [], note = '';
    if (diff.addP.length) {
      /* this property: every page that is on, exactly what the old Allocate sent - allocated rows
         are refreshed, missing ones are added, and each keeps the Support flag it already had */
      var onPages = uniquePages().filter(function (p) { return d.pages[p.id]; });
      steps.push(function () {
        busyText('Allocating pages\u2026');
        return postJson(URLS.pages + '/Allocate', { allHotels: false, emails: [perm.target.email], pageNames: onPages.map(function (p) { return p.pageName; }),
          supportNames: onPages.filter(function (p) { return perm.saved.support[p.id]; }).map(function (p) { return p.pageName; }) });
      });
      if (targets.length) {
        steps.push(function () {
          busyText('Allocating pages to ' + (everyone ? 'every property' : plural(targets.length, 'other property', 'other properties')) + '\u2026');
          return postJson(URLS.pages + '/Allocate', everyone
            ? { allHotels: true, emails: null, pageNames: diff.addP, supportNames: [] }
            : { allHotels: false, emails: targets.map(function (t) { return t.email; }), pageNames: diff.addP, supportNames: [] }, 180000);
        });
      }
    }
    if (diff.remP.length) {
      [perm.target].concat(targets).forEach(function (t, i, all) {
        steps.push(function () {
          busyText('Removing pages\u2026 ' + (all.length > 1 ? (i + 1) + ' of ' + all.length : ''));
          return postJson(URLS.pages + '/Remove', { email: t.email, pageNames: diff.remP });
        });
      });
    }
    if (diff.acts.length) {
      var keys = [perm.target.key], missing = 0;
      targets.forEach(function (t) { var k = KEY_BY_EMAIL[t.email.trim().toLowerCase()]; if (k) { keys.push(k); } else { missing += 1; } });
      if (missing) { note = plural(missing, 'property has', 'properties have') + ' no hotel account, so the actions were not saved there.'; }
      chunks(keys, 400).forEach(function (part) {
        steps.push(function () {
          busyText('Saving actions\u2026');
          var body = new FormData();
          body.append('payload', JSON.stringify({ hotels: part, permissions: diff.acts }));
          return postForm(URLS.actions + '/Save', body, 180000).then(function (r) { return r ? settleJson(r, null) : failed(); });
        });
      });
    }
    busy(true, 'Saving\u2026');
    function next(i) {
      if (i >= steps.length) { return Promise.resolve({ ok: true, note: note }); }
      return steps[i]().then(function (r) {
        if (isOk(r)) { return next(i + 1); }
        return { ok: false, partial: i > 0, message: messageOf(r) + (i > 0 ? ' Some changes were already saved, so the list was read again.' : '') };
      });
    }
    return next(0).then(function (r) {
      busy(false);
      /* never leave the screen showing something the server does not have */
      if (!isOk(r) && r.partial) { loadPermissions(); }
      return r;
    }, function () { busy(false); return failed(); });
  }

  /* ================= TAB 4: SUBSCRIPTION =================
     The "Extend Subscription" popup of Property Control, as a tab: the same two calls in the same
     order. /Subscription (with the password) says which date the months are added to, the slider
     picks 1 to 12 months, and /UpdateSubscription saves it. The password is held only while the
     form is open, exactly as the popup held it, and is dropped when the tab is left. */
  var sub = null; /* { from, old, name, password } once the password was accepted */
  function monthsLater(mdy, months) {
    var parts = String(mdy || '').split('-'), month = parseInt(parts[0], 10), day = parseInt(parts[1], 10), year = parseInt(parts[2], 10);
    if (isNaN(month) || isNaN(day) || isNaN(year)) { return '\u2014'; }
    /* DateTime.AddMonths, exactly: carry the months, then clamp the day to the month it lands in */
    var zero = (month - 1) + months, newYear = year + Math.floor(zero / 12), newMonth = (zero % 12) + 1;
    var newDay = Math.min(day, new Date(newYear, newMonth, 0).getDate());
    return pad(newMonth) + '-' + pad(newDay) + '-' + newYear;
  }
  function dropSubscription() { if (sub) { sub.password = ''; sub = null; } }
  function renderSubscription() {
    var h = current(), panel = $('#hotelwsPanel-subscription');
    if (!h || !panel) { return; }
    if (!IS_SUPER || h.plain) {
      if (!IS_SUPER) { superOnly('hotelwsPanel-subscription', 'Subscription'); return; }
      panel.innerHTML = '<div class="hotelws-panel-head"><div class="hotelws-panel-heading"><h3 class="hotelws-panel-title">Subscription</h3></div></div>' +
        '<div class="hotelws-card"><p class="hotelws-empty">' + esc(h.name) + ' is not in the Property Control list, so its subscription cannot be changed here.</p></div>';
      return;
    }
    var exp = parseMdy(h.exp), left = exp ? Math.round((exp - today()) / 86400000) : null;
    var form = sub
      ? '<dl class="hotelws-facts">' + fact('Property Name', sub.name || h.name) + fact('Subscription Expiry Date', sub.old) + factHtml('New Expiry Date', '<b id="hotelwsSubNew"></b>') + '</dl>' +
        '<div class="hotelws-field"><label class="hotelws-label" for="hotelwsSubMonths">Extend by <b id="hotelwsSubMonthsText">1</b> <span id="hotelwsSubMonthsWord">month</span></label>' +
          '<input class="hotelws-range" id="hotelwsSubMonths" type="range" min="1" max="12" step="1" value="1" aria-describedby="hotelwsSubHelp">' +
          '<p class="hotelws-rangeticks" aria-hidden="true"><span>1</span><span>3</span><span>6</span><span>9</span><span>12</span></p>' +
          '<p class="hotelws-help" id="hotelwsSubHelp">The months are added to ' + esc(sub.from) + '.</p></div>' +
        '<p class="hotelws-err" id="hotelwsSubErr" role="alert" hidden></p>' +
        '<p class="hotelws-actions"><button type="button" class="hotelws-btn is-primary" data-act="sub-update">' + ic('save') + 'Update Subscription</button>' +
          '<button type="button" class="hotelws-btn" data-act="sub-cancel">Cancel</button></p>'
      : '<p class="hotelws-card-desc">Extend the subscription of ' + esc(h.name) + ' by 1 to 12 months. Your password is asked first, as before.</p>' +
        '<p class="hotelws-actions"><button type="button" class="hotelws-btn is-primary" data-act="sub-open">' + ic('calendar') + 'Extend Subscription</button></p>';
    panel.innerHTML =
      '<div class="hotelws-panel-head"><div class="hotelws-panel-heading"><h3 class="hotelws-panel-title">Subscription</h3><p class="hotelws-panel-sub">Extend the subscription for ' + esc(h.name) + '.</p></div></div>' +
      '<div class="hotelws-subgrid">' +
        card('info', 'Current plan', '', '<dl class="hotelws-facts">' + factHtml('Status', pill(h)) + fact('Subscription', h.subscription) + fact('Registration date', h.reg) + fact('Expiry', longMdy(h.exp)) +
          factHtml('Time left', left == null ? '<span class="hotelws-none">Not set</span>' : esc(left >= 0 ? plural(left, 'day') : 'Expired ' + plural(-left, 'day') + ' ago')) + '</dl>') +
        '<div class="hotelws-card"><div class="hotelws-card-head"><span class="hotelws-card-ic">' + ic('calendar') + '</span><div><h4 class="hotelws-card-title">Extend Subscription</h4></div></div>' +
          '<div class="hotelws-card-body">' + form + '</div></div>' +
      '</div>';
    if (sub) { paintSubscription(); }
  }
  function paintSubscription() {
    var box = $('#hotelwsSubMonths');
    if (!box || !sub) { return; }
    var months = parseInt(box.value, 10) || 1;
    $('#hotelwsSubMonthsText').textContent = String(months);
    $('#hotelwsSubMonthsWord').textContent = months === 1 ? 'month' : 'months';
    /* the server's own starting date, so no clock or time zone of this browser is in the answer */
    $('#hotelwsSubNew').textContent = months === 1 && sub.next ? sub.next : monthsLater(sub.from, months);
  }
  function subscriptionAct(act) {
    var h = current();
    if (!h || h.plain) { return; }
    if (act === 'sub-cancel') { dropSubscription(); renderSubscription(); $('[data-act="sub-open"]').focus(); return; }
    if (act === 'sub-open') {
      askPassword(h, { title: 'Subscription', ask: 'Update the subscription for <b>{name}</b>?', buttons: [{ key: 'go', label: 'Continue' }],
        run: function (k, pwd) {
          return postJson(URLS.activate + '/Subscription', { hotelId: h.id, password: pwd }).then(function (r) {
            if (isOk(r)) { r.heldPassword = pwd; return r; }
            return { ok: false, message: messageOf(r, 'You can not update subscription of this property') };
          });
        },
        done: function (r) {
          var old = String(pick(r, 'expiryDate') || '');
          sub = { name: String(pick(r, 'name') || ''), old: old, from: String(pick(r, 'fromDate') || old), next: String(pick(r, 'newExpiryDate') || ''), password: r.heldPassword };
          r.heldPassword = '';
          renderSubscription();
          $('#hotelwsSubMonths').focus();
        } });
      return;
    }
    if (act === 'sub-update' && sub) {
      var months = parseInt($('#hotelwsSubMonths').value, 10) || 1, err = $('#hotelwsSubErr');
      err.hidden = true;
      busy(true, 'Updating the subscription\u2026');
      postJson(URLS.activate + '/UpdateSubscription', { hotelId: h.id, months: months, password: sub.password }).then(function (r) {
        busy(false);
        if (!isOk(r)) { err.textContent = messageOf(r); err.hidden = false; return; }
        dropSubscription();
        applyRow(r);
        completeStep('subscription', messageOf(r, 'Subscription updated to ' + (pick(r, 'expiryDate') || h.exp) + '.'));
      });
    }
  }

  /* ================= TAB 5: FISCAL INTEGRATION =================
     The existing Fiscal Integration Settings screen for THIS property, with its own markup and
     its own script (network card, Add Integration, Test, Edit, Delete). It is asked for the first
     time the tab is opened: GET /FiscalIntegrationSettings?hotelId=..&embed=true answers with the
     same view without the layout, and the same access rules decide what comes back. */
  var fiscalScript = false;
  function fiscalMessage(text, again) {
    $('#hotelwsPanel-fiscal').innerHTML = '<div class="hotelws-panel-head"><div class="hotelws-panel-heading"><h3 class="hotelws-panel-title">Fiscal Integration</h3></div></div>' +
      '<div class="hotelws-card"><p class="hotelws-empty" id="hotelwsFiscalMsg">' + esc(text) + '</p>' +
      (again ? '<p class="hotelws-actions is-center"><button type="button" class="hotelws-btn" data-act="fiscal-reload">Try again</button></p>' : '') + '</div>';
  }
  function loadFiscal() {
    var h = current(), panel = $('#hotelwsPanel-fiscal');
    if (!h) { return; }
    panel.innerHTML = '<div class="hotelws-card"><p class="hotelws-empty" role="status">Opening fiscal integration for ' + esc(h.name) + '\u2026</p></div>';
    var t = timed();
    fetch(URLS.fiscal + '?hotelId=' + encodeURIComponent(h.id) + '&embed=true', { method: 'GET', credentials: 'same-origin', cache: 'no-store', signal: t.signal, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
      .then(function (r) {
        window.clearTimeout(t.timer);
        /* an ended session: a redirect to the sign-in page, or the screen's own 401 for a script */
        if (r.redirected || r.status === 401 || r.headers.get('X-Session-Expired')) { drain(r); return { expired: true }; }
        /* 403 is the screen's own "this account may not open it" page, which is worth showing */
        if (!r.ok && r.status !== 403) { drain(r); return { failed: true }; }
        return r.text().then(function (html) { return { html: html }; });
      })
      .then(function (got) {
        if (got.expired) { fiscalMessage(EXPIRED, false); return; }
        if (got.failed) { opened.fiscal = false; fiscalMessage('Fiscal integration could not be opened. Please try again.', true); return; }
        var doc = new DOMParser().parseFromString(got.html, 'text/html'), screen = doc.querySelector('[data-fiscalint-root]');
        if (!screen) { fiscalMessage(EXPIRED, false); return; }
        var shown = screen.getAttribute('data-hotel') || '';
        /* the screen for another property must never sit under this property's name */
        if (shown && !same(shown, h.id)) { fiscalMessage('Fiscal integration settings are not available for ' + h.name + ' on this account.', false); return; }
        /* the server's own, already encoded markup - moved in as nodes, not rebuilt from text */
        panel.innerHTML = '';
        panel.appendChild(document.importNode(screen, true));
        if (!fiscalScript) {
          fiscalScript = true;
          var s = document.createElement('script');
          s.src = URLS.fiscalJs;
          s.onerror = function () { fiscalScript = false; opened.fiscal = false; fiscalMessage('Fiscal integration could not be opened. Please try again.', true); };
          document.body.appendChild(s);
        }
        tickStep('fiscal'); /* its saves are the screen's own; opening it is the check */
      })
      .catch(function () { window.clearTimeout(t.timer); opened.fiscal = false; fiscalMessage('Fiscal integration could not be opened. Please try again.', true); });
  }

  /* ================= TRIAL REQUEST (was: Requests tab > Accept / Delete) =================
     A request is picked in the left list like a property. Accept runs the existing AcceptTrial
     (with the password) and then opens Property SignUp here, with the request's own details
     filled in - the page the old link pointed at. Delete runs the existing DeleteTrial. */
  function requestById(id) { for (var i = 0; i < REQUESTS.length; i++) { if (REQUESTS[i].id === id) { return REQUESTS[i]; } } return null; }
  function selectRequest(id) {
    var r = requestById(id);
    if (!r) { backToHotel(); return; }
    state.requestId = id;
    state.pending = null;
    state.regDone = null;
    hideGuard();
    $('#hotelwsReqView').innerHTML =
      '<div class="hotelws-card hotelws-request">' +
        '<div class="hotelws-request-head"><span class="hotelws-avatar" aria-hidden="true">' + esc(initials(r.property || r.person)) + '</span>' +
          '<div class="hotelws-htitle"><h2 class="hotelws-hname" id="hotelwsReqName" tabindex="-1"><span>' + esc(r.property || r.person) + '</span><span class="hotelws-pill">Trial request</span></h2>' +
          '<p class="hotelws-hnote">Not a property yet. Accept it to create the account, or delete the request.</p></div></div>' +
        '<div class="hotelws-request-body"><dl class="hotelws-facts">' + fact('Name', r.person) + fact('Email', r.email) + fact('Contact', r.phone) + fact('Property Name', r.property) + fact('Country', r.country) + '</dl>' +
          '<p class="hotelws-hint">' + ic('info') + '<span>Accept opens Property SignUp with the property name, country, phone and email already filled in. The request leaves this list when the account is created.</span></p>' +
          '<p class="hotelws-actions"><button type="button" class="hotelws-btn is-primary" data-act="req-accept">' + ic('check') + 'Accept</button>' +
            '<button type="button" class="hotelws-btn is-danger" data-act="req-delete">' + ic('trash') + 'Delete</button></p></div>' +
      '</div>';
    setMode('request');
  }
  /* The link AcceptTrial answers with: HotelSignUp.aspx?UN=..&UD=..&hd=..&rl=..&hr=..&hn=..&nn=..&ne=..
     Its values are read here instead of being followed. '+' is part of base64, so the query is
     split by hand: URLSearchParams would turn every '+' into a space. */
  function readLink(url) {
    var out = {}, q = String(url || '').split('?')[1] || '';
    q.split('#')[0].split('&').forEach(function (kv) {
      var i = kv.indexOf('=');
      if (i < 1) { return; }
      var v = kv.slice(i + 1);
      try { v = decodeURIComponent(v); } catch (e) { /* keep it as it came */ }
      out[kv.slice(0, i)] = v;
    });
    return out;
  }
  function requestAct(act) {
    var r = requestById(state.requestId);
    if (!r) { return; }
    var label = r.person || r.property;
    if (act === 'req-accept') {
      openDialog({ title: 'Accept request', html: named('Accept the trial request from <b>{name}</b>?', label), password: true, buttons: [{ key: 'go', label: 'Accept' }],
        run: function (k, pwd) { return postJson(URLS.activate + '/AcceptTrial', { hn: HN, id: r.id, password: pwd }); },
        done: function (res) {
          var q = readLink(pick(res, 'redirectUrl'));
          /* The values SignUp carries through so the request is marked as handled. "hn" was the one
             the address bar used to supply; when this page was opened without it, the signed-in
             user's own name (UN, from the server) stands in, so the request still leaves the list. */
          startNew(r, { Rl: q.rl || '', Un: q.UN || '', Ud: q.UD || '', Hd: q.hd || '', Hr: q.hr || '', Hn: q.hn || q.UN || '', Ne: q.ne || '' });
        } });
      return;
    }
    if (act === 'req-delete') {
      openDialog({ title: 'Delete request', html: named('Are you sure you want to delete the trial request from <b>{name}</b>?', label), password: true, buttons: [{ key: 'go', label: 'Delete', danger: true }],
        run: function (k, pwd) { return postJson(URLS.activate + '/DeleteTrial', { id: r.id, password: pwd }); },
        done: function (res) {
          var i = REQUESTS.indexOf(r);
          if (i !== -1) { REQUESTS.splice(i, 1); }
          state.requestId = null;
          backToHotel();
          toast(messageOf(res, 'Trial request deleted.'));
        } });
    }
  }

  /* ================= NEW PROPERTY =================
     The existing 3-step Property SignUp inside the workspace. Field limits, typing filters, rules
     and messages are the ones in HotelSignUpForm.cs / HotelSignUp.js. The form posts to the same
     /HotelSignUp/Create; cities come from the same /HotelSignUp/Cities. Added here: Time Zone
     (saved to HotelsSignUpTB.timezone_id), a
     sign-up that can start from a trial request, and the confirmation after Create Account.
     Copying from another property is NOT here: it lives in Property Settings and Hotel Permissions.
     All three steps stay in the page, so Back never loses a value. */
  var COUNTRIES = null, CURRENCIES = null, citySeq = 0;
  /* Only suggestions, for the countries most properties are in: the lists themselves come from
     the database, and a value is suggested only when it is in them. */
  var COUNTRY_HINTS = {
    'united kingdom': { zone: 'GMT Standard Time', currency: 'GBP', phone: '+44 161 000 0000' },
    'pakistan': { zone: 'Pakistan Standard Time', currency: 'PKR', phone: '+92 51 000 0000' },
    'singapore': { zone: 'Singapore Standard Time', currency: 'SGD', phone: '+65 6000 0000' },
    'united arab emirates': { zone: 'Arabian Standard Time', currency: 'AED', phone: '+971 4 000 0000' },
    'saudi arabia': { zone: 'Arab Standard Time', currency: 'SAR', phone: '+966 11 000 0000' },
    'ireland': { zone: 'GMT Standard Time', currency: 'EUR', phone: '+353 1 000 0000' },
    'india': { zone: 'India Standard Time', currency: 'INR', phone: '+91 11 0000 0000' }
  };
  /* Windows time zone id (what TimeZonesTB stores) -> the name the browser knows, used only for
     the "local time there now" line. A zone that is not here simply shows no local time. */
  var ZONE_IANA = {
    'GMT Standard Time': 'Europe/London', 'Greenwich Standard Time': 'Atlantic/Reykjavik', 'UTC': 'UTC', 'W. Europe Standard Time': 'Europe/Berlin',
    'Central Europe Standard Time': 'Europe/Budapest', 'Central European Standard Time': 'Europe/Warsaw', 'Romance Standard Time': 'Europe/Paris',
    'GTB Standard Time': 'Europe/Bucharest', 'Turkey Standard Time': 'Europe/Istanbul', 'Arab Standard Time': 'Asia/Riyadh', 'Arabian Standard Time': 'Asia/Dubai',
    'Pakistan Standard Time': 'Asia/Karachi', 'India Standard Time': 'Asia/Kolkata', 'Bangladesh Standard Time': 'Asia/Dhaka', 'Singapore Standard Time': 'Asia/Singapore',
    'China Standard Time': 'Asia/Shanghai', 'Tokyo Standard Time': 'Asia/Tokyo', 'AUS Eastern Standard Time': 'Australia/Sydney',
    'Eastern Standard Time': 'America/New_York', 'Central Standard Time': 'America/Chicago', 'Mountain Standard Time': 'America/Denver', 'Pacific Standard Time': 'America/Los_Angeles'
  };
  /* a currency of the real list by its code or name; '' when the list has none like it */
  function currencyValue(code) {
    if (!code) { return ''; }
    var hit = (CURRENCIES || []).filter(function (c) { return same(c[0], code) || same(c[1], code) || c[1].toUpperCase().indexOf(code) === 0 || c[0].toUpperCase().indexOf(code) === 0; })[0];
    return hit ? hit[0] : '';
  }
  var REG_STEPS = [
    { name: 'Property', desc: 'Name, address, contact', title: 'Property details', sub: 'Step 1 of 3 \u2014 where the property is and how to reach it.',
      eyebrow: 'Start your 7-day trial', head: 'Set up your property in three short steps.', lead: 'Nothing is saved until the last step, so you can go back any time.', first: 'hotelwsRegName' },
    { name: 'Login', desc: 'Email, username, password', title: 'Account login', sub: 'Step 2 of 3 \u2014 what you will sign in with.',
      eyebrow: 'Halfway there', head: 'Choose how you will sign in.', lead: 'Use an email you check \u2014 it is how we reach you about the account.', first: 'hotelwsRegEmail' },
    { name: 'Currency & tax', desc: 'Logo, currency, tax rates', title: 'Currency & tax', sub: 'Step 3 of 3 \u2014 how your rates and invoices are calculated.',
      eyebrow: 'Almost there', head: 'One last step and your property is live.', lead: 'You can change any of this later from Property Settings.', first: 'hotelwsRegCurrency' }
  ];
  var TAX_LABEL = { gst: 'GST', bed: 'Bed Tax', vat: 'VAT' };
  /* the lengths the existing page allows (HotelSignUpForm.Max*) */
  var REG_MAX = { hotelwsRegName: 100, hotelwsRegPost: 20, hotelwsRegState: 20, hotelwsRegNtn: 20, hotelwsRegStrn: 20, hotelwsRegAddr: 70, hotelwsRegPhone: 20, hotelwsRegEmail: 50, hotelwsRegUser: 40, hotelwsRegPass: 30, hotelwsRegPass2: 30 };
  /* what the existing page removes while you type, and the line shown when it removes something */
  var REG_FILTERS = {
    letters: { clean: function (v) { return v.replace(/[^a-zA-Z\s]/g, ''); }, say: 'Letters and spaces only.' },
    address: { clean: function (v) { return v.replace(/[^a-zA-Z0-9\s.,#'\/-]/g, ''); }, say: 'Only letters, numbers, spaces and . , # \' / - can be used here.' },
    email: { clean: function (v) { return v.replace(/[^a-zA-Z0-9@._-]/g, ''); }, say: 'Only letters, numbers and @ . _ - can be used here.' },
    phone: { clean: function (v) { return (v.replace(/^\s+/, '').charAt(0) === '+' ? '+' : '') + v.replace(/[^0-9]/g, ''); }, say: 'Digits only, with an optional leading +.' },
    reg: { clean: function (v) { v = v.replace(/[^0-9-]/g, ''); var i = v.indexOf('-'); return i === -1 ? v : v.slice(0, i + 1) + v.slice(i + 1).replace(/-/g, ''); }, say: 'Digits, with one hyphen allowed.' },
    digits: { clean: function (v) { return v.replace(/[^0-9]/g, ''); }, say: 'Whole numbers only, 0 to 99.' }
  };
  var RE_LETTERS = /^[a-zA-Z\s]+$/, RE_ADDRESS = /^[a-zA-Z0-9\s.,#'\/-]+$/, RE_REG = /^[0-9]+(-[0-9]+)?$/, RE_PHONE = /^\+?[0-9]+$/, RE_EMAIL = /^[^@\s]+@[^@\s.]+(\.[^@\s.]+)+$/;
  var FILE_PROMPT = 'Choose a file \u2014 PNG or JPG, up to 1 MB';
  var FILE_TYPES = ['image/png', 'image/jpeg', 'image/gif', 'image/webp'];
  var DEFAULT_PHONE = '+44 161 000 0000';
  function star() { return ' <span class="hotelws-req" aria-hidden="true">*</span>'; }
  function countryOf(value) { return (COUNTRIES || []).filter(function (c) { return c.value === value; })[0] || null; }
  function passwordOk(p) { return p.length >= 8 && /[A-Za-z]/.test(p) && /\d/.test(p); }
  function passwordScore(p) {
    if (!p) { return 0; }
    if (!passwordOk(p)) { return 1; }
    return (p.length >= 12 || /[^A-Za-z0-9]/.test(p) || (/[a-z]/.test(p) && /[A-Z]/.test(p))) ? 3 : 2;
  }
  function zoneOf(id) { return ZONES.filter(function (z) { return z.id === id; })[0] || null; }
  function zoneName(id) { var z = zoneOf(id); return z ? z.name : id; }
  function zoneNow(id) {
    var iana = id.indexOf('/') !== -1 ? id : ZONE_IANA[id];
    try { return iana ? new Intl.DateTimeFormat('en-GB', { hour: '2-digit', minute: '2-digit', hour12: false, timeZone: iana }).format(new Date()) : ''; } catch (e) { return ''; }
  }
  /* One rule per field, used when leaving a field, on Continue, and on Create Account.
     Texts are the existing page's own, except Time Zone. Whether an email or username is already
     used is answered by the server on Create Account, as on the existing page. */
  var REG_RULES = {
    hotelwsRegName: function () { var v = val('hotelwsRegName'); return !v ? 'Property name is required.' : RE_LETTERS.test(v) ? '' : 'Letters and spaces only.'; },
    hotelwsRegCountry: function () { return val('hotelwsRegCountry') ? '' : 'Please select a country.'; },
    hotelwsRegCity: function () { return val('hotelwsRegCity') ? '' : 'Please select a city.'; },
    hotelwsRegAddr: function () { var v = val('hotelwsRegAddr'); return !v ? 'Address is required.' : RE_ADDRESS.test(v) ? '' : 'That address contains characters we cannot store.'; },
    hotelwsRegZone: function () { return !ZONES.length || val('hotelwsRegZone') ? '' : 'Please select a time zone.'; },
    hotelwsRegNtn: function () { var v = val('hotelwsRegNtn'); return !v || RE_REG.test(v) ? '' : 'Digits, with one hyphen allowed.'; },
    hotelwsRegStrn: function () { var v = val('hotelwsRegStrn'); return !v || RE_REG.test(v) ? '' : 'Digits, with one hyphen allowed.'; },
    hotelwsRegPhone: function () { var v = val('hotelwsRegPhone'); return !v ? 'Phone number is required.' : RE_PHONE.test(v.replace(/\s/g, '')) ? '' : 'Digits only, with an optional leading +.'; },
    hotelwsRegEmail: function () { var v = val('hotelwsRegEmail'); return !v ? 'Email is required.' : RE_EMAIL.test(v) ? '' : 'That does not look like an email address.'; },
    hotelwsRegUser: function () { var v = val('hotelwsRegUser'); return !v ? 'Username is required.' : RE_LETTERS.test(v) ? '' : 'Letters and spaces only.'; },
    hotelwsRegPass: function () { var p = $('#hotelwsRegPass').value; return !p ? 'Password is required.' : passwordOk(p) ? '' : 'At least 8 characters, with one letter and one number.'; },
    hotelwsRegPass2: function () { var a = $('#hotelwsRegPass').value, b = $('#hotelwsRegPass2').value; return !b ? 'Please type the password again.' : a === b ? '' : 'The two passwords do not match.'; },
    hotelwsRegCurrency: function () { return val('hotelwsRegCurrency') ? '' : 'Please choose a currency.'; }
  };
  var REG_FIELDS = [
    ['hotelwsRegName', 'hotelwsRegCountry', 'hotelwsRegCity', 'hotelwsRegAddr', 'hotelwsRegZone', 'hotelwsRegNtn', 'hotelwsRegStrn', 'hotelwsRegPhone'],
    ['hotelwsRegEmail', 'hotelwsRegUser', 'hotelwsRegPass', 'hotelwsRegPass2'],
    ['hotelwsRegCurrency']
  ];
  function regTaxTicked() { return $$('[data-regtax]', $('#hotelwsNewView')).filter(function (b) { return b.checked; }); }
  function regTaxValue(key) { return $('[data-regpct="' + key + '"]', $('#hotelwsNewView')).value; }
  function regTaxProblem() {
    var ticked = regTaxTicked();
    if (!ticked.length) { return 'Tick at least one tax and give it a value.'; }
    return ticked.some(function (b) { return regTaxValue(b.getAttribute('data-regtax')) === ''; }) ? 'Enter a value for every tax you ticked.' : '';
  }
  function regInput(id, label, opts) {
    opts = opts || {};
    return '<div class="hotelws-field' + (opts.wide ? ' is-wide' : '') + '"><label class="hotelws-label" for="' + id + '">' + esc(label) + (opts.required ? star() : '') + '</label>' +
      '<input class="hotelws-input" id="' + id + '" type="' + (opts.type || 'text') + '" placeholder="' + esc(opts.placeholder || '') + '"' + (REG_MAX[id] ? ' maxlength="' + REG_MAX[id] + '"' : '') +
      (opts.filter ? ' data-regfilter="' + opts.filter + '"' : '') + (opts.mode ? ' inputmode="' + opts.mode + '"' : '') + (opts.required ? ' required' : '') + ' autocomplete="off" aria-describedby="' + id + 'Err ' + id + 'Note' + (opts.help ? ' ' + id + 'Help' : '') + '">' +
      '<p class="hotelws-err" id="' + id + 'Err" hidden></p>' + (opts.help ? '<p class="hotelws-help" id="' + id + 'Help" hidden></p>' : '') + '<p class="hotelws-help is-note" id="' + id + 'Note" hidden></p></div>';
  }
  /* options: plain strings, or [value, label] pairs */
  function regSelect(id, label, placeholder, options, opts) {
    opts = opts || {};
    return '<div class="hotelws-field' + (opts.wide ? ' is-wide' : '') + '"><label class="hotelws-label" for="' + id + '">' + esc(label) + (opts.required ? star() : '') + '</label>' +
      '<select class="hotelws-select" id="' + id + '"' + (opts.required ? ' required' : '') + ' aria-describedby="' + id + 'Err' + (opts.help ? ' ' + id + 'Help' : '') + '"><option value="">' + esc(placeholder) + '</option>' +
      options.map(function (o) { var pair = typeof o === 'string' ? [o, o] : o; return '<option value="' + esc(pair[0]) + '">' + esc(pair[1]) + '</option>'; }).join('') + '</select><p class="hotelws-err" id="' + id + 'Err" hidden></p>' +
      (opts.help ? '<p class="hotelws-help" id="' + id + 'Help" hidden></p>' : '') + '</div>';
  }
  function regPassword(id, label, placeholder) {
    return '<div class="hotelws-field"><label class="hotelws-label" for="' + id + '">' + esc(label) + star() + '</label>' +
      '<div class="hotelws-pass"><input class="hotelws-input" id="' + id + '" type="password" placeholder="' + esc(placeholder) + '" maxlength="' + REG_MAX[id] + '" required autocomplete="new-password" aria-describedby="' + id + 'Err hotelwsRegRules">' +
      '<button type="button" class="hotelws-eye" data-act="reg-eye" data-for="' + id + '" aria-label="Show ' + esc(label.toLowerCase()) + '" aria-pressed="false">' + ic('eye') + '</button></div>' +
      '<p class="hotelws-err" id="' + id + 'Err" hidden></p></div>';
  }
  function regFile(id, label, wide) {
    return '<div class="hotelws-field' + (wide ? ' is-wide' : '') + '"><span class="hotelws-label" id="' + id + 'Label">' + esc(label) + ' <span class="hotelws-optional">optional</span></span>' +
      '<div class="hotelws-file" id="' + id + 'Box"><label class="hotelws-file-pick" for="' + id + '"><img class="hotelws-file-thumb" id="' + id + 'Thumb" alt="" hidden>' + ic('upload') + '<span id="' + id + 'Name">' + FILE_PROMPT + '</span></label>' +
      '<input class="hotelws-sr" type="file" id="' + id + '" data-regfile accept=".png,.jpg,.jpeg,.gif,.webp" aria-labelledby="' + id + 'Label" aria-describedby="' + id + 'Err">' +
      '<button type="button" class="hotelws-link" data-act="reg-file-clear" data-for="' + id + '" hidden>Remove</button></div>' +
      '<p class="hotelws-err" id="' + id + 'Err" hidden></p></div>';
  }
  function regTax(key) {
    return '<div class="hotelws-taxbox"><label class="hotelws-taxbox-name"><input type="checkbox" class="hotelws-check" data-regtax="' + key + '">' + esc(TAX_LABEL[key]) + '</label>' +
      '<span class="hotelws-taxbox-rate"><input class="hotelws-input" type="text" inputmode="numeric" maxlength="2" placeholder="0" data-regpct="' + key + '" data-regfilter="digits" aria-label="' + esc(TAX_LABEL[key]) + ' percent" disabled><span>%</span></span></div>';
  }
  function regGroup(title, optional, body) {
    return '<fieldset class="hotelws-group"><legend class="hotelws-group-title">' + esc(title) + (optional ? ' <span class="hotelws-optional">optional</span>' : '') + '</legend><div class="hotelws-fields">' + body + '</div></fieldset>';
  }
  function regRule(key, text) { return '<li class="hotelws-rule" data-rule="' + key + '"><span class="hotelws-rule-dot" aria-hidden="true"></span>' + esc(text) + '<span class="hotelws-sr"></span></li>'; }
  /* request: a row of REQUESTS when the sign-up was started with "Accept", otherwise nothing */
  function openNew(request) {
    delete state.dirty.register;
    state.pending = null;
    state.regStep = 1;
    state.regUserAuto = '';
    state.regCurAuto = '';
    state.regZoneAuto = '';
    state.regDone = null;
    state.regRequest = request ? request.id : '';
    hideGuard();
    $('#hotelwsNewView').innerHTML =
      '<div class="hotelws-card hotelws-reg" data-dirty="register">' +
        '<aside class="hotelws-reg-side" aria-label="Sign-up steps">' +
          '<p class="hotelws-reg-eyebrow">' + ic('shield') + '<span id="hotelwsRegEyebrow"></span></p>' +
          '<p class="hotelws-reg-title" id="hotelwsRegHead"></p>' +
          '<p class="hotelws-reg-lead" id="hotelwsRegLead"></p>' +
          '<ol class="hotelws-reg-steps">' + REG_STEPS.map(function (st, i) {
            return '<li class="hotelws-reg-step" data-regitem="' + (i + 1) + '"><button type="button" class="hotelws-reg-stepbtn" data-act="reg-goto" data-step="' + (i + 1) + '" disabled>' +
              '<span class="hotelws-reg-num"></span><span><span class="hotelws-reg-step-name">' + esc(st.name) + '</span><span class="hotelws-reg-step-desc">' + esc(st.desc) + '</span></span><span class="hotelws-sr"></span></button></li>';
          }).join('') + '</ol>' +
          '<p class="hotelws-reg-listhead is-after"><span>After Create Account</span><span>all optional</span></p>' +
          '<ul class="hotelws-reg-checks is-after">' + SETUP_STEPS.map(function (st) {
            return '<li class="hotelws-rule"><span class="hotelws-rule-dot" aria-hidden="true"></span>' + esc(st.label) + '</li>';
          }).join('') + '</ul>' +
          '<p class="hotelws-reg-after">The default menu pages are allowed automatically. Tax, options and page permissions can be copied from another property there.</p>' +
          '<p class="hotelws-reg-safe">' + ic('shield') + '<span>Your details are sent over a protected connection.</span></p>' +
        '</aside>' +
        '<div class="hotelws-reg-main">' +
          '<div class="hotelws-reg-head"><div><h2 class="hotelws-reg-h" id="hotelwsRegTitle" tabindex="-1"></h2><p class="hotelws-reg-sub" id="hotelwsRegSub"></p></div><span class="hotelws-spacer"></span>' +
            '<button type="button" class="hotelws-btn is-small" data-act="new-cancel">Cancel</button></div>' +
          '<div class="hotelws-reg-progress" id="hotelwsRegProgress" role="progressbar" aria-label="Registration step" aria-valuemin="1" aria-valuemax="3" aria-valuenow="1"><i class="hotelws-reg-seg"></i><i class="hotelws-reg-seg"></i><i class="hotelws-reg-seg"></i></div>' +

          /* ---- step 1: Property details ---- */
          '<div class="hotelws-reg-body" data-regstep="1">' +
            (request ? '<p class="hotelws-reg-from" id="hotelwsRegFrom">' + ic('user') + '<span>From the trial request of <b>' + esc(request.person) + '</b>. Property name, country, phone and email are filled in from it \u2014 check them, then add the rest.</span></p>' : '') +
            '<div class="hotelws-fields">' + regInput('hotelwsRegName', 'Property Name', { required: true, wide: true, placeholder: 'e.g. Trivelles Mayfair', filter: 'letters' }) + '</div>' +
            regGroup('Location', false,
              regSelect('hotelwsRegCountry', 'Country', '--Select Country--', COUNTRIES.map(function (c) { return [c.value, c.name]; }), { required: true }) +
              regSelect('hotelwsRegCity', 'City', '--Select City--', [], { required: true }) +
              regInput('hotelwsRegPost', 'Post Code', { placeholder: 'M1 4AA' }) +
              regInput('hotelwsRegState', 'State', { placeholder: 'Greater Manchester' }) +
              regInput('hotelwsRegAddr', 'Address', { required: true, wide: true, placeholder: 'Street, area, landmark', filter: 'address' }) +
              (ZONES.length ? regSelect('hotelwsRegZone', 'Time Zone', '--Select Time Zone--', ZONES.map(function (z) { return [z.id, z.name]; }), { required: true, wide: true, help: true }) : '')) +
            regGroup('Tax registration', true,
              regInput('hotelwsRegNtn', 'VAT / NTN #', { placeholder: '1234567-8', filter: 'reg', mode: 'numeric' }) +
              regInput('hotelwsRegStrn', 'STRN #', { placeholder: '9876543-2', filter: 'reg', mode: 'numeric' })) +
            regGroup('Contact', false,
              regInput('hotelwsRegPhone', 'Phone Number', { required: true, wide: true, type: 'tel', placeholder: DEFAULT_PHONE, filter: 'phone' })) +
          '</div>' +

          /* ---- step 2: Account login ---- */
          '<div class="hotelws-reg-body" data-regstep="2" hidden>' +
            '<div class="hotelws-fields">' +
              regInput('hotelwsRegEmail', 'Email', { required: true, wide: true, type: 'email', placeholder: 'name@property.com', filter: 'email' }) +
              regInput('hotelwsRegUser', 'UserName', { required: true, wide: true, placeholder: 'Used to sign in', help: true, filter: 'letters' }) +
              regPassword('hotelwsRegPass', 'Password', 'At least 8 characters') +
              regPassword('hotelwsRegPass2', 'Confirm password', 'Type it again') +
            '</div>' +
            '<div class="hotelws-strength" id="hotelwsRegStrength" aria-hidden="true"><i></i><i></i><i></i></div>' +
            '<p class="hotelws-sr" id="hotelwsRegStrengthText" aria-live="polite"></p>' +
            '<ul class="hotelws-rules" id="hotelwsRegRules" aria-label="Password rules">' + regRule('len', '8 characters or more') + regRule('letter', 'One letter') + regRule('number', 'One number') + regRule('match', 'Both passwords match') + '</ul>' +
            '<div class="hotelws-passtools"><button type="button" class="hotelws-btn is-small" data-act="reg-genpass">' + ic('key') + 'Generate a strong password</button>' +
              '<button type="button" class="hotelws-btn is-small" data-act="reg-copypass" id="hotelwsRegCopyPass" hidden>' + ic('copy') + 'Copy password</button>' +
              '<span class="hotelws-help" id="hotelwsRegPassNote" role="status"></span></div>' +
          '</div>' +

          /* ---- step 3: Currency & tax ---- */
          '<div class="hotelws-reg-body" data-regstep="3" hidden>' +
            '<div class="hotelws-fields">' +
              regSelect('hotelwsRegCurrency', 'Currency', '--Select Currency--', CURRENCIES, { required: true, help: true }) +
              regFile('hotelwsRegLogo', 'Upload Logo', false) +
              regFile('hotelwsRegCover', 'Upload Cover Photo', true) +
            '</div>' +
            '<p class="hotelws-divider" id="hotelwsRegTaxLabel">Taxes \u2014 at least one</p>' +
            '<div class="hotelws-taxgrid" role="group" aria-labelledby="hotelwsRegTaxLabel" aria-describedby="hotelwsRegTaxErr">' + regTax('gst') + regTax('bed') + regTax('vat') + '</div>' +
            '<p class="hotelws-err" id="hotelwsRegTaxErr" hidden></p>' +
            '<p class="hotelws-help is-note" id="hotelwsRegTaxNote" hidden></p>' +
            '<label class="hotelws-checkline"><input type="checkbox" class="hotelws-check" id="hotelwsRegVatIncl">Include VAT in Rate?</label>' +
            '<p class="hotelws-hint">' + ic('info') + '<span>VAT cannot be combined with GST or Bed Tax \u2014 ticking VAT clears the other two, exactly as before.</span></p>' +
          '</div>' +

          '<p class="hotelws-alert" id="hotelwsRegAlert" role="alert" tabindex="-1" hidden></p>' +
          '<div class="hotelws-reg-foot">' +
            '<button type="button" class="hotelws-btn is-large" data-act="reg-back" id="hotelwsRegBack" hidden><svg class="hotelws-ic is-left" aria-hidden="true"><use href="#hotelws-i-chev"/></svg>Back</button>' +
            '<span class="hotelws-reg-foot-note">7-day trial \u2014 no card needed.</span><span class="hotelws-spacer"></span>' +
            '<button type="button" class="hotelws-btn is-primary is-large" data-act="reg-next" id="hotelwsRegNext"><span id="hotelwsRegNextLabel"></span><svg class="hotelws-ic is-right" id="hotelwsRegNextIcon" aria-hidden="true"><use href="#hotelws-i-chev"/></svg></button>' +
          '</div>' +
        '</div>' +
      '</div>';
    setMode('new');
    if (request) { regPrefill(request); }
    regSync();
    regRules();
    $('#hotelwsRegName').focus();
  }
  /* The request's own values, cleaned by the same filters as typing. A country that is not in the list is left for the user to pick. */
  function regPrefill(request) {
    $('#hotelwsRegName').value = REG_FILTERS.letters.clean(request.property).slice(0, REG_MAX.hotelwsRegName);
    var c = COUNTRIES.filter(function (x) { return same(x.name, request.country) || same(x.value, request.country); })[0];
    if (c) { $('#hotelwsRegCountry').value = c.value; regCountryChanged(); }
    $('#hotelwsRegPhone').value = REG_FILTERS.phone.clean(request.phone).slice(0, REG_MAX.hotelwsRegPhone);
    $('#hotelwsRegEmail').value = REG_FILTERS.email.clean(request.email).slice(0, REG_MAX.hotelwsRegEmail);
  }
  function regSync() {
    var n = state.regStep, st = REG_STEPS[n - 1];
    $('#hotelwsRegEyebrow').textContent = st.eyebrow;
    $('#hotelwsRegHead').textContent = st.head;
    $('#hotelwsRegLead').textContent = st.lead;
    $('#hotelwsRegTitle').textContent = st.title;
    $('#hotelwsRegSub').textContent = st.sub;
    $$('[data-regitem]').forEach(function (li) {
      var i = Number(li.getAttribute('data-regitem')), done = i < n, cur = i === n, btn = $('.hotelws-reg-stepbtn', li);
      li.className = 'hotelws-reg-step' + (done ? ' is-done' : cur ? ' is-current' : '');
      if (cur) { li.setAttribute('aria-current', 'step'); } else { li.removeAttribute('aria-current'); }
      btn.disabled = !done; /* a finished step can be opened again to edit it */
      $('.hotelws-reg-num', li).innerHTML = done ? ic('check') : String(i);
      $('.hotelws-sr', btn).textContent = done ? ' Done. Open to edit.' : cur ? ' Current step.' : ' Not started.';
    });
    $$('[data-regstep]').forEach(function (sec) { sec.hidden = Number(sec.getAttribute('data-regstep')) !== n; });
    $('#hotelwsRegProgress').setAttribute('aria-valuenow', String(n));
    $$('#hotelwsRegProgress .hotelws-reg-seg').forEach(function (seg, i) { seg.className = 'hotelws-reg-seg' + (i < n - 1 ? ' is-done' : i === n - 1 ? ' is-now' : ''); });
    $('#hotelwsRegBack').hidden = n === 1;
    $('#hotelwsRegNextLabel').textContent = n === 3 ? 'Create Account' : 'Continue';
    if (n === 3) { $('#hotelwsRegNextIcon').setAttribute('hidden', ''); } else { $('#hotelwsRegNextIcon').removeAttribute('hidden'); }
  }
  function regClearError(t) {
    if (!t.closest('.hotelws-reg')) { return; }
    if (t.id && t.getAttribute('aria-invalid') === 'true') { setError(t.id, ''); }
    if (t.hasAttribute('data-regtax') || t.hasAttribute('data-regpct')) { t.setAttribute('aria-invalid', 'false'); $('#hotelwsRegTaxErr').hidden = true; }
  }
  /* Typing: removes what the existing page removes and says so (the line stays until the field is left),
     and warns when the field is nearly full. */
  function regTyped(t) {
    if (!t.closest('.hotelws-reg') || t.tagName !== 'INPUT' || t.type === 'checkbox' || t.type === 'file') { return; }
    var f = REG_FILTERS[t.getAttribute('data-regfilter')];
    if (f) {
      var clean = f.clean(t.value);
      if (clean !== t.value) { t.value = clean; t.setAttribute('data-regsaid', ''); }
    }
    regNote(t);
  }
  function regNote(t) {
    var note = t.hasAttribute('data-regpct') ? $('#hotelwsRegTaxNote') : document.getElementById(t.id + 'Note');
    if (!note) { return; }
    var max = REG_MAX[t.id], near = !!max && t.value.length >= Math.ceil(max * 0.8);
    note.textContent = t.hasAttribute('data-regsaid') ? REG_FILTERS[t.getAttribute('data-regfilter')].say
      : near ? t.value.length + ' of ' + max + ' characters' + (t.value.length === max ? ' \u2014 that is the limit.' : '.') : '';
    note.hidden = !note.textContent;
  }
  /* Leaving a field that has something in it checks it straight away; empty required fields wait for Continue. */
  function regCheckField(t) {
    if (!t.hasAttribute || !root.contains(t)) { return; } /* the form may be gone by the time a waiting check runs */
    if (t.hasAttribute('data-regsaid')) { t.removeAttribute('data-regsaid'); regNote(t); }
    if (!t.id || !REG_RULES[t.id] || !t.closest('.hotelws-reg') || !t.value) { return; }
    setError(t.id, REG_RULES[t.id]());
    if (t.id === 'hotelwsRegUser') { regUserStatus(''); }
  }
  function regStrength() {
    var score = passwordScore($('#hotelwsRegPass').value);
    $('#hotelwsRegStrength').className = 'hotelws-strength' + (score ? ' is-s' + score : '');
    $('#hotelwsRegStrengthText').textContent = score ? 'Password strength: ' + ['', 'weak', 'fair', 'strong'][score] + '.' : '';
  }
  function regRules() {
    var p = $('#hotelwsRegPass').value, p2 = $('#hotelwsRegPass2').value;
    var met = { len: p.length >= 8, letter: /[A-Za-z]/.test(p), number: /\d/.test(p), match: !!p && p === p2 };
    $$('#hotelwsRegRules [data-rule]').forEach(function (li) {
      var on = met[li.getAttribute('data-rule')];
      li.classList.toggle('is-ok', on);
      $('.hotelws-sr', li).textContent = on ? ' (met)' : ' (not met yet)';
    });
    $('#hotelwsRegCopyPass').hidden = !p;
  }
  /* ---- username: suggested from the property name (letters only, as the page allows) ---- */
  function suggestUser(name) { return name.toLowerCase().replace(/[^a-z]/g, '').slice(0, 24) || 'property'; }
  function regUserStatus(mode) {
    var help = $('#hotelwsRegUserHelp'), v = val('hotelwsRegUser');
    if (mode !== 'suggested' || !v || REG_RULES.hotelwsRegUser() || v !== state.regUserAuto) { help.hidden = true; return; }
    help.className = 'hotelws-help';
    help.textContent = 'Suggested from the property name. You can change it.';
    help.hidden = false;
  }
  function regSuggestUser() {
    var el = $('#hotelwsRegUser');
    if (el.value && el.value !== state.regUserAuto) { return; } /* typed by hand: leave it alone */
    el.value = state.regUserAuto = suggestUser(val('hotelwsRegName'));
    setError('hotelwsRegUser', '');
    regUserStatus('suggested');
  }
  /* ---- country drives the city list, the phone example, and a suggested time zone and currency ---- */
  function regCountryChanged() {
    var c = countryOf(val('hotelwsRegCountry')), city = $('#hotelwsRegCity'), mine = ++citySeq;
    var hint = (c && COUNTRY_HINTS[c.name.trim().toLowerCase()]) || {};
    var zone = hint.zone && zoneOf(hint.zone) ? hint.zone : '', currency = currencyValue(hint.currency);
    city.innerHTML = '<option value="">' + (c ? 'Loading cities\u2026' : '--Select City--') + '</option>';
    city.disabled = !!c;
    $('#hotelwsRegPhone').placeholder = hint.phone || DEFAULT_PHONE;
    regSuggest('hotelwsRegZone', 'regZoneAuto', zone);
    regSuggest('hotelwsRegCurrency', 'regCurAuto', currency);
    regZoneHelp(c && zone && val('hotelwsRegZone') === state.regZoneAuto ? c.name : '');
    var curHelp = $('#hotelwsRegCurrencyHelp'), suggested = !!c && !!currency && val('hotelwsRegCurrency') === state.regCurAuto;
    curHelp.textContent = suggested ? 'Suggested from ' + c.name + '. Change it if needed.' : '';
    curHelp.hidden = !suggested;
    if (!c) { return; }
    var body = new FormData();
    body.append('country', c.value);
    postForm(URLS.signup + '/Cities', body).then(function (r) { return r ? settleJson(r, null) : failed(); }).then(function (res) {
      var el = $('#hotelwsRegCity');
      if (mine !== citySeq || !el) { return; } /* another country was picked, or the form was left */
      el.disabled = false;
      el.innerHTML = '<option value="">--Select City--</option>' + (isOk(res) ? (pick(res, 'cities') || []).map(function (x) {
        var v = String(pick(x, 'value') || pick(x, 'text') || '');
        return v ? '<option value="' + esc(v) + '">' + esc(String(pick(x, 'text') || v)) + '</option>' : '';
      }).join('') : '');
      if (!isOk(res)) { setError('hotelwsRegCity', messageOf(res, 'Cities could not be loaded.')); }
    });
  }
  /* fills a select from the country unless the user already chose something else by hand */
  function regSuggest(id, autoKey, value) {
    var el = document.getElementById(id);
    if (!el || !value || (el.value && el.value !== state[autoKey])) { return; }
    el.value = state[autoKey] = value;
    setError(id, '');
  }
  function regZoneHelp(fromCountry) {
    var help = $('#hotelwsRegZoneHelp'), zone = val('hotelwsRegZone'), now = zone ? zoneNow(zone) : '';
    if (!help) { return; }
    help.textContent = !zone ? '' : (fromCountry ? 'Suggested from ' + fromCountry + '. ' : '') + (now ? 'Local time there now: ' + now + '.' : '');
    help.hidden = !help.textContent;
  }
  function regTaxSync(changed) {
    var view = $('#hotelwsNewView');
    if (changed && changed.checked) {
      var key = changed.getAttribute('data-regtax');
      (key === 'vat' ? ['gst', 'bed'] : ['vat']).forEach(function (k) { $('[data-regtax="' + k + '"]', view).checked = false; });
    }
    $$('[data-regtax]', view).forEach(function (b) {
      var pct = $('[data-regpct="' + b.getAttribute('data-regtax') + '"]', view);
      pct.disabled = !b.checked;
      if (!b.checked) { pct.value = ''; pct.setAttribute('aria-invalid', 'false'); }
    });
    if (changed && changed.checked) { $('[data-regpct="' + changed.getAttribute('data-regtax') + '"]', view).focus(); }
  }
  function regThumb(id, file) {
    var img = $('#' + id + 'Thumb');
    if (img.getAttribute('src')) { URL.revokeObjectURL(img.getAttribute('src')); img.removeAttribute('src'); }
    img.hidden = true;
    if (!file) { return; }
    img.onload = function () { img.hidden = false; };
    img.onerror = function () { img.hidden = true; }; /* a file that is not really an image simply shows no preview */
    img.src = URL.createObjectURL(file);
  }
  function regFileChange(input) {
    var id = input.id, file = input.files && input.files[0], box = $('#' + id + 'Box'), name = $('#' + id + 'Name'), clear = $('[data-act="reg-file-clear"][data-for="' + id + '"]');
    var msg = !file ? '' : FILE_TYPES.indexOf(file.type) === -1 ? 'Only PNG, JPG, GIF or WEBP images are accepted.' : file.size > 1048576 ? 'Image must be smaller than 1 MB.' : '';
    if (msg) { input.value = ''; file = null; }
    setError(id, msg);
    box.classList.toggle('is-chosen', !!file);
    name.textContent = file ? file.name + ' (' + Math.max(1, Math.round(file.size / 1024)) + ' KB)' : FILE_PROMPT;
    clear.hidden = !file;
    regThumb(id, file);
  }
  /* ---- password helpers for the super user who creates the login for a hotel ---- */
  function randomInt(n) { var a = new Uint32Array(1); window.crypto.getRandomValues(a); return a[0] % n; }
  function genPassword() {
    /* no look-alike characters (0/O, 1/l/I), so it can be read out or typed from a message */
    var sets = ['abcdefghijkmnpqrstuvwxyz', 'ABCDEFGHJKLMNPQRSTUVWXYZ', '23456789', '#@$%&*+!'], all = sets.join(''), i, j, t;
    var out = sets.map(function (s) { return s.charAt(randomInt(s.length)); });
    while (out.length < 14) { out.push(all.charAt(randomInt(all.length))); }
    for (i = out.length - 1; i > 0; i--) { j = randomInt(i + 1); t = out[i]; out[i] = out[j]; out[j] = t; }
    return out.join('');
  }
  function regReveal(id, show) {
    var field = document.getElementById(id), btn = $('[data-act="reg-eye"][data-for="' + id + '"]');
    field.type = show ? 'text' : 'password';
    btn.innerHTML = ic(show ? 'eyeoff' : 'eye');
    btn.setAttribute('aria-pressed', show ? 'true' : 'false');
    btn.setAttribute('aria-label', (show ? 'Hide ' : 'Show ') + (id === 'hotelwsRegPass' ? 'password' : 'confirm password'));
  }
  function regGeneratePassword() {
    var p = genPassword();
    $('#hotelwsRegPass').value = p; $('#hotelwsRegPass2').value = p;
    setError('hotelwsRegPass', ''); setError('hotelwsRegPass2', '');
    regReveal('hotelwsRegPass', true);
    regStrength(); regRules();
    $('#hotelwsRegPassNote').textContent = 'Filled in both boxes. Copy it now: it is not shown again after Create Account.';
    markDirty('register');
  }
  /* copies text; when the browser refuses, select() the field given (if any) so Ctrl+C works */
  function copyText(text, note, okMsg, field) {
    function done(ok) {
      if (!ok && field) { regReveal(field.id, true); field.focus(); field.select(); }
      note.textContent = ok ? okMsg : field ? 'Could not copy automatically. The password is selected: press Ctrl+C.' : 'Could not copy automatically. Select the details above and press Ctrl+C.';
    }
    try {
      if (navigator.clipboard && navigator.clipboard.writeText) { navigator.clipboard.writeText(text).then(function () { done(true); }, function () { done(false); }); return; }
    } catch (e) { /* fall through to the manual way */ }
    done(false);
  }
  /* Returns the first invalid control of a step, or null. */
  function regValidate(n) {
    var bad = null, view = $('#hotelwsNewView');
    REG_FIELDS[n - 1].forEach(function (id) { if (!setError(id, REG_RULES[id]()) && !bad) { bad = document.getElementById(id); } });
    if (n === 2) { regUserStatus(''); }
    if (n === 3) {
      var taxMsg = regTaxProblem(), err = $('#hotelwsRegTaxErr');
      $$('[data-regtax]', view).forEach(function (b) {
        var pct = $('[data-regpct="' + b.getAttribute('data-regtax') + '"]', view), wrong = b.checked && pct.value === '';
        pct.setAttribute('aria-invalid', wrong ? 'true' : 'false');
        if (wrong) { bad = bad || pct; }
      });
      err.textContent = taxMsg; err.hidden = !taxMsg;
      if (taxMsg && !bad) { bad = $('[data-regtax]', view); }
    }
    return bad;
  }
  function regGo(n) {
    state.regStep = n;
    if (n === 2) { regSuggestUser(); }
    regSync();
    document.getElementById(REG_STEPS[n - 1].first).focus();
  }
  function regNext() {
    var n = state.regStep, bad = regValidate(n), i;
    if (bad) { bad.focus(); return; }
    if (n < 3) { regGo(n + 1); return; }
    for (i = 1; i <= 2; i++) { bad = regValidate(i); if (bad) { state.regStep = i; regSync(); bad.focus(); return; } }
    createProperty();
  }


  /* ---- opening the form: the country and currency lists are asked for once, the first time ---- */
  function startNew(request, carry) {
    function open() { openNew(request); state.regCarry = carry || null; }
    if (COUNTRIES) { open(); return; }
    busy(true, 'Opening Property SignUp\u2026');
    getJson(URLS.lists).then(function (r) {
      busy(false);
      if (!isOk(r)) { toast(messageOf(r, 'The sign-up lists could not be loaded. Please try again.'), 'error'); return; }
      COUNTRIES = (pick(r, 'countries') || []).map(function (c) { var v = String(pick(c, 'value') || ''); return { value: v, name: String(pick(c, 'text') || v) }; }).filter(function (c) { return c.value; });
      CURRENCIES = (pick(r, 'currencies') || []).map(function (c) { var v = String(pick(c, 'value') || ''); return [v, String(pick(c, 'text') || v)]; }).filter(function (c) { return c[0]; });
      open();
    });
  }
  function regAlert(msg) {
    var el = $('#hotelwsRegAlert');
    if (!el) { return; }
    el.textContent = msg || '';
    el.hidden = !msg;
    if (msg) { el.focus(); }
  }
  /* the names HotelSignUpForm.Validate() answers with -> the field each one belongs to */
  var REG_ERROR_FIELD = { propertyName: 'hotelwsRegName', country: 'hotelwsRegCountry', city: 'hotelwsRegCity', ntn: 'hotelwsRegNtn', strn: 'hotelwsRegStrn', address: 'hotelwsRegAddr',
    phone: 'hotelwsRegPhone', email: 'hotelwsRegEmail', userName: 'hotelwsRegUser', password: 'hotelwsRegPass', confirmPassword: 'hotelwsRegPass2', currency: 'hotelwsRegCurrency',
    logo: 'hotelwsRegLogo', cover: 'hotelwsRegCover', timeZoneId: 'hotelwsRegZone' };
  function stepOfField(id) {
    for (var i = 0; i < REG_FIELDS.length; i++) { if (REG_FIELDS[i].indexOf(id) !== -1) { return i + 1; } }
    return 3; /* uploads and tax are on the last step */
  }
  var creating = false;
  /* Create Account: one multipart post to the existing /HotelSignUp/Create, with the field names
     its own form uses. Nothing is created in the browser - the reply says what happened. */
  function createProperty() {
    if (creating) { return; }
    var view = $('#hotelwsNewView'), form = new FormData(), carry = state.regCarry || {}, request = requestById(state.regRequest);
    var sent = { name: val('hotelwsRegName'), email: val('hotelwsRegEmail'), user: val('hotelwsRegUser'), zone: val('hotelwsRegZone') };
    function tax(key) { var box = $('[data-regtax="' + key + '"]', view); return box && box.checked; }
    form.append('PropertyName', sent.name);
    form.append('Country', val('hotelwsRegCountry'));
    form.append('City', val('hotelwsRegCity'));
    form.append('PostCode', val('hotelwsRegPost'));
    form.append('State', val('hotelwsRegState'));
    form.append('Ntn', val('hotelwsRegNtn'));
    form.append('Strn', val('hotelwsRegStrn'));
    form.append('Address', val('hotelwsRegAddr'));
    form.append('Phone', val('hotelwsRegPhone').replace(/\s/g, '')); /* the existing page sends it without spaces */
    form.append('Email', sent.email);
    form.append('UserName', sent.user);
    form.append('Password', $('#hotelwsRegPass').value);
    form.append('ConfirmPassword', $('#hotelwsRegPass2').value);
    form.append('Currency', val('hotelwsRegCurrency'));
    form.append('TimeZoneId', sent.zone);
    form.append('GstChecked', tax('gst') ? 'true' : 'false');
    form.append('GstValue', tax('gst') ? regTaxValue('gst') : '');
    form.append('BedTaxChecked', tax('bed') ? 'true' : 'false');
    form.append('BedTaxValue', tax('bed') ? regTaxValue('bed') : '');
    form.append('VatChecked', tax('vat') ? 'true' : 'false');
    form.append('VatValue', tax('vat') ? regTaxValue('vat') : '');
    form.append('IncludeVatInRate', $('#hotelwsRegVatIncl').checked ? 'true' : 'false');
    form.append('Website', ''); /* the page's own trap for bots: always empty for a person */
    ['Rl', 'Un', 'Ud', 'Hd', 'Hr', 'Hn', 'Ne'].forEach(function (k) { form.append(k, carry[k] || ''); });
    var logo = $('#hotelwsRegLogo').files[0], cover = $('#hotelwsRegCover').files[0];
    if (logo) { form.append('LogoFile', logo, logo.name); }
    if (cover) { form.append('CoverFile', cover, cover.name); }

    creating = true;
    regAlert('');
    $('#hotelwsRegNext').disabled = true;
    busy(true, 'Creating the account\u2026');
    postForm(URLS.signup + '/Create', form, 120000).then(function (r) {
      if (!r) { return { message: 'The server could not be reached. Check your connection and try again.' }; }
      if (r.redirected) { drain(r); return { message: EXPIRED }; }
      if (r.status === 400) { drain(r); return { message: 'This page has been open too long. Reload it and try again.' }; }
      if (!r.ok || (r.headers.get('content-type') || '').indexOf('json') === -1) { drain(r); return { message: GENERIC }; }
      return r.json();
    }).then(function (res) {
      creating = false;
      busy(false);
      var next = $('#hotelwsRegNext');
      if (next) { next.disabled = false; }
      if (state.mode !== 'new' || !$('#hotelwsRegName')) { return; }
      if (res && pick(res, 'success')) { showCreated(res, sent, request, carry); return; }
      var errors = (res && pick(res, 'fieldErrors')) || {}, firstId = '', taxMsg = '';
      Object.keys(errors).forEach(function (k) {
        if (k === 'tax') { taxMsg = errors[k]; return; }
        var id = REG_ERROR_FIELD[k];
        if (id) { setError(id, errors[k]); firstId = firstId || id; }
      });
      if (taxMsg) { var err = $('#hotelwsRegTaxErr'); err.textContent = taxMsg; err.hidden = false; }
      var msg = messageOf(res, firstId || taxMsg ? '' : GENERIC);
      /* "already an account with this email or username" belongs to step 2 */
      var step = firstId ? stepOfField(firstId) : taxMsg ? 3 : /email or username/i.test(msg) ? 2 : state.regStep;
      if (step !== state.regStep) { state.regStep = step; regSync(); }
      regAlert(msg && msg !== GENERIC || !(firstId || taxMsg) ? msg : '');
      if (firstId && document.getElementById(firstId)) { document.getElementById(firstId).focus(); }
    });
  }
  /* The existing page ends on "Account created successfully" with the username and the property
     id. Same panel here, with what a super user does next. */
  function showCreated(res, sent, request, carry) {
    var id = String(pick(res, 'hotelId') || ''), name = String(pick(res, 'propertyName') || sent.name), user = String(pick(res, 'userName') || sent.user);
    var handled = !!request && !!carry && !!(carry.Un && carry.Ud && carry.Hd && carry.Hn && carry.Ne && carry.Hr);
    $$('#hotelwsNewView .hotelws-file-thumb').forEach(function (img) { if (img.getAttribute('src')) { URL.revokeObjectURL(img.getAttribute('src')); } });
    delete state.dirty.register;
    state.pending = null;
    state.regRequest = '';
    state.regCarry = null;
    state.regDone = { id: id, name: name, user: user, email: sent.email, zone: sent.zone ? zoneName(sent.zone) : '' };
    hideGuard();
    if (handled) { REQUESTS.splice(REQUESTS.indexOf(request), 1); } /* SignUp marked the request as handled */
    if (id) {
      var h = { id: id, name: name, address: '', phone: '', user: user, email: sent.email, currency: '', reg: '', exp: '', propertyId: '', fee: '',
        subscription: 'trial', active: 'ACTIVE', checkIn: false, card: false, bucketName: 'trial', fresh: true };
      HOTELS.push(h);
      PLAIN.push({ id: id, name: name });
      setSetup(h, { settings: false, permissions: false, subscription: false, fiscal: false });
    }
    state.bucket = 'trial';
    state.q = ''; $('#hotelwsRailSearch').value = '';
    $('#hotelwsNewView').innerHTML =
      '<div class="hotelws-card hotelws-done" role="status">' +
        '<span class="hotelws-done-mark" aria-hidden="true">' + ic('check') + '</span>' +
        '<h2 class="hotelws-done-h" id="hotelwsDoneTitle" tabindex="-1">Account created successfully</h2>' +
        '<p class="hotelws-done-p"><b>' + esc(name) + '</b> is ready and its ' + TRIAL_DAYS + '-day trial has started.' + (handled ? ' The request of ' + esc(request.person) + ' has left the Requests list.' : '') + '</p>' +
        '<dl class="hotelws-done-box" id="hotelwsDoneBox"><div><dt>Username</dt><dd>' + esc(user) + '</dd></div><div><dt>Property id</dt><dd>' + esc(id) + '</dd></div>' +
          '<div><dt>Email</dt><dd>' + esc(sent.email) + '</dd></div>' + (state.regDone.zone ? '<div><dt>Time zone</dt><dd>' + esc(state.regDone.zone) + '</dd></div>' : '') + '</dl>' +
        '<p class="hotelws-actions is-center">' + (id ? '<button type="button" class="hotelws-btn is-primary is-large" data-act="done-continue">Continue setup<svg class="hotelws-ic is-right" aria-hidden="true"><use href="#hotelws-i-chev"/></svg></button>' : '') +
          '<button type="button" class="hotelws-btn is-large" data-act="done-copy">' + ic('copy') + 'Copy login details</button>' +
          '<button type="button" class="hotelws-btn is-large" data-act="done-another">' + ic('plus') + 'Register another property</button></p>' +
        '<p class="hotelws-help" id="hotelwsDoneNote" role="status"></p>' +
        '<p class="hotelws-done-foot">The password is not shown again. The default menu pages are already allowed for this property; Property Settings, Hotel Permissions, Subscription and Fiscal Integration can be checked next, and all four are optional.</p>' +
      '</div>';
    renderRail();
    $('#hotelwsDoneTitle').focus();
  }
  function copyLoginDetails() {
    var d = state.regDone;
    if (!d) { return; }
    copyText('Property: ' + d.name + '\nUsername: ' + d.user + '\nEmail: ' + d.email + '\nProperty id: ' + d.id, $('#hotelwsDoneNote'), 'Login details copied (the password is not included).', null);
  }

  /* ================= events ================= */
  /* Property Settings and Fiscal Integration bring their own scripts. A click or key inside them is
     theirs, never this file's. */
  function foreign(t) { return !!(t && t.closest && t.closest('.propsettings-root, .fiscalint-root')); }

  root.addEventListener('click', function (e) {
    var dlg = e.target.closest('[data-dialog]');
    if (dlg) { if (!dlg.disabled) { dialogChoose(dlg.getAttribute('data-dialog')); } return; }
    if (e.target.closest('#hotelwsDialogEye')) {
      var pwd = $('#hotelwsDialogPass'), eye = $('#hotelwsDialogEye'), show = pwd.type === 'password';
      pwd.type = show ? 'text' : 'password';
      eye.innerHTML = ic(show ? 'eyeoff' : 'eye');
      eye.setAttribute('aria-pressed', show ? 'true' : 'false');
      eye.setAttribute('aria-label', show ? 'Hide password' : 'Show password');
      return;
    }
    if (foreign(e.target)) { return; }

    var hotelBtn = e.target.closest('[data-hotel]');
    if (hotelBtn && hotelBtn.classList.contains('hotelws-hotel')) { requestHotel(hotelBtn.getAttribute('data-hotel')); return; }
    var requestBtn = e.target.closest('[data-request]');
    if (requestBtn) { requestRequest(requestBtn.getAttribute('data-request')); return; }
    var bucket = e.target.closest('[data-bucket]');
    if (bucket) { state.bucket = bucket.getAttribute('data-bucket'); renderRail(); $('#hotelwsRailList').scrollTop = 0; return; }
    var tab = e.target.closest('.hotelws-tab[data-tab]');
    if (tab) { setTab(tab.getAttribute('data-tab')); return; }

    var pop = $('#hotelwsScopePop');
    var actEl = e.target.closest('[data-act]');
    if (pop && !pop.hidden && !e.target.closest('.hotelws-popwrap')) { closeScope(); }
    if (!actEl || actEl.disabled) { return; }
    var h = current(), act = actEl.getAttribute('data-act'), g, p;
    if (act.indexOf('det-') === 0) { detailsAct(act); return; }
    if (act.indexOf('sub-') === 0) { subscriptionAct(act); return; }
    if (act.indexOf('req-') === 0) { requestAct(act); return; }
    switch (act) {
      case 'guard-stay': state.pending = null; hideGuard(); break;
      case 'guard-go': if (state.pending) { proceed(state.pending); } break;

      case 'new-open': requestNew(); break;
      case 'new-cancel': attempt(CANCEL); break;
      case 'done-continue': if (state.regDone && state.regDone.id) { attempt(HOTEL + state.regDone.id, 'settings'); } break;
      case 'done-copy': copyLoginDetails(); break;
      case 'done-another': startNew(null, null); break;
      case 'reg-next': regNext(); break;
      case 'reg-back': regAlert(''); regGo(state.regStep - 1); break;
      case 'reg-goto': if (Number(actEl.getAttribute('data-step')) < state.regStep) { regAlert(''); regGo(Number(actEl.getAttribute('data-step'))); } break;
      case 'reg-eye': regReveal(actEl.getAttribute('data-for'), document.getElementById(actEl.getAttribute('data-for')).type === 'password'); break;
      case 'reg-genpass': regGeneratePassword(); break;
      case 'reg-copypass': copyText($('#hotelwsRegPass').value, $('#hotelwsRegPassNote'), 'Password copied.', $('#hotelwsRegPass')); break;
      case 'reg-file-clear':
        var fileInput = document.getElementById(actEl.getAttribute('data-for'));
        fileInput.value = ''; regFileChange(fileInput); fileInput.focus();
        break;

      case 'setup-finish':
        if (h && setupOf(h)) { setSetup(h, null); renderRail(); renderSetup(); if (perm.loaded) { syncPermFooter(); } toast('Setup complete for ' + h.name + '.'); }
        break;
      case 'goto': setTab(actEl.getAttribute('data-goto')); break;

      case 'perm-reload': opened.permissions = true; loadPermissions(); break;
      case 'perm-mod': state.permModule = actEl.getAttribute('data-mod'); redrawPerm(); break;
      case 'perm-view':
        state.permView = actEl.getAttribute('data-view');
        $$('[data-act="perm-view"]').forEach(function (b) { var on = b === actEl; b.classList.toggle('is-active', on); b.setAttribute('aria-pressed', on ? 'true' : 'false'); });
        drawPerm();
        break;
      case 'perm-groupall':
      case 'perm-groupnone':
        g = GROUPS[Number(actEl.getAttribute('data-group'))];
        g.items.forEach(function (item) { setPage(item, act === 'perm-groupall'); });
        redrawPerm();
        break;
      case 'perm-shownall':
      case 'perm-shownnone':
        $$('#hotelwsPermPages input[data-page]').forEach(function (box) { setPage(PAGE_BY_KEY[box.getAttribute('data-page')], act === 'perm-shownall'); });
        redrawPerm();
        break;
      case 'perm-actall':
        p = PAGE_BY_KEY[actEl.getAttribute('data-pagekey')];
        var acts = actionsOf(p), allOn = acts.every(function (x) { return perm.draft.actions[actKey(p.id, x.a)]; });
        acts.forEach(function (x) { if (allOn) { delete perm.draft.actions[actKey(p.id, x.a)]; } else { perm.draft.actions[actKey(p.id, x.a)] = true; } });
        redrawPerm();
        break;
      case 'perm-discard': permDiscard(false); break;
      case 'perm-scope': if (pop.hidden) { pop.hidden = false; actEl.setAttribute('aria-expanded', 'true'); } else { closeScope(); } break;
      case 'perm-save': savePermissions(); break;

      case 'fiscal-reload': opened.fiscal = true; loadFiscal(); break;
    }
  });

  root.addEventListener('dblclick', function (e) {
    if (e.target.closest('[data-fee]') && !foreign(e.target)) { detailsAct('det-fee-edit'); }
  });

  root.addEventListener('change', function (e) {
    var t = e.target;
    if (foreign(t)) { return; }
    regClearError(t);
    if (t.id === 'hotelwsRegCountry') { regCountryChanged(); }
    if (t.id === 'hotelwsRegCurrency') { state.regCurAuto = ''; $('#hotelwsRegCurrencyHelp').hidden = true; }
    if (t.id === 'hotelwsRegZone') { state.regZoneAuto = ''; regZoneHelp(''); }
    if (t.hasAttribute('data-regtax')) { regTaxSync(t); }
    if (t.hasAttribute('data-regfile')) { regFileChange(t); }
    if (t.id === 'hotelwsSubMonths') { paintSubscription(); return; }
    if (t.hasAttribute('data-page')) { setPage(PAGE_BY_KEY[t.getAttribute('data-page')], t.checked); redrawPerm(); return; }
    if (t.hasAttribute('data-action')) {
      var bits = t.getAttribute('data-action').split(':'), page = PAGE_BY_KEY[bits[0]], k = actKey(page.id, Number(bits[1]));
      if (t.checked) { perm.draft.actions[k] = true; } else { delete perm.draft.actions[k]; }
      redrawPerm(); return;
    }
    if (t.hasAttribute('data-also')) {
      if (t.checked) { state.alsoApply[t.getAttribute('data-also')] = true; } else { delete state.alsoApply[t.getAttribute('data-also')]; }
      syncPermFooter(); return;
    }
    if (t.id === 'hotelwsAlsoAll') {
      state.alsoApply = {};
      $$('#hotelwsScopePop [data-also]').forEach(function (b) { b.checked = t.checked; if (t.checked) { state.alsoApply[b.getAttribute('data-also')] = true; } });
      syncPermFooter(); return;
    }
    if (t.id === 'hotelwsPermCopy') {
      var src = permOthers()[Number(t.value)];
      var picked = t.value !== '';
      t.value = '';
      if (picked && src) { permCopyFrom(src); }
      return;
    }
    var scope = t.closest('[data-dirty]');
    if (scope) { markDirty(scope.getAttribute('data-dirty')); }
  });

  /* the search box: true once the user has put text in it by hand */
  var searchTyped = false;
  ['keydown', 'paste', 'drop', 'compositionstart'].forEach(function (name) {
    root.addEventListener(name, function (e) {
      if (e.target.id !== 'hotelwsRailSearch' || e.isTrusted === false) { return; }
      /* a browser that fills a box announces it with a bare "keydown" that is not a real key press */
      if (name === 'keydown' && !(window.KeyboardEvent && e instanceof window.KeyboardEvent)) { return; }
      searchTyped = true;
    });
  });
  function emptySearch() {
    var box = $('#hotelwsRailSearch');
    if (!box) { return; }
    if (box.value !== state.q) { box.value = state.q; }
  }
  window.addEventListener('load', function () { emptySearch(); window.setTimeout(emptySearch, 600); });

  root.addEventListener('input', function (e) {
    var t = e.target;
    if (foreign(t)) { return; }
    if (t.id === 'hotelwsRailSearch') {
      /* Only text the user typed, pasted or dropped counts. A browser that fills this box by itself
         (a saved sign-in name, a value put back on reload) is undone. Clearing is always accepted. */
      if (t.value && !(searchTyped && document.activeElement === t)) { t.value = state.q; return; }
      state.q = t.value; renderRail(); return;
    }
    if (t.id === 'hotelwsPermSearch') { drawPerm(); return; }
    if (t.id === 'hotelwsSubMonths') { paintSubscription(); return; }
    if (t.id === 'hotelwsFee') { setError('hotelwsFee', ''); return; }
    if (t.id === 'hotelwsDialogPass') { dialogError(''); return; }
    regTyped(t);
    regClearError(t);
    if (t.id === 'hotelwsRegPass' || t.id === 'hotelwsRegPass2') {
      regStrength(); regRules();
      $('#hotelwsRegPassNote').textContent = '';
      if ($('#hotelwsRegPass2').value) { setError('hotelwsRegPass2', REG_RULES.hotelwsRegPass2()); } /* the "do not match" message follows what is typed */
    }
    if (t.id === 'hotelwsRegUser') { if (t.value) { setError(t.id, REG_RULES.hotelwsRegUser()); } regUserStatus(''); }
    if (t.type === 'checkbox') { return; }
    var scope = t.closest('[data-dirty]');
    if (scope) { markDirty(scope.getAttribute('data-dirty')); }
  });

  /* A message that appears or goes away when a field is left moves what is below it. Between mouse-down and
     mouse-up that would slide the button out from under the pointer and the click would be lost, so while a
     mouse button or finger is down the check waits until the click is over. */
  var pointerIsDown = false, leftFields = [];
  function checkLeftFields() { var list = leftFields; leftFields = []; list.forEach(regCheckField); }
  root.addEventListener('pointerdown', function () { pointerIsDown = true; }, true);
  ['pointerup', 'pointercancel'].forEach(function (type) {
    document.addEventListener(type, function () { pointerIsDown = false; setTimeout(checkLeftFields, 0); }, true);
  });
  root.addEventListener('focusout', function (e) {
    if (foreign(e.target)) { return; }
    if (pointerIsDown) { leftFields.push(e.target); } else { regCheckField(e.target); }
  });

  root.addEventListener('keydown', function (e) {
    var dialog = $('#hotelwsDialog');
    if (!dialog.hidden) {
      if (e.key === 'Escape') { e.preventDefault(); closeDialog(); return; }
      if (e.key === 'Enter' && e.target.id === 'hotelwsDialogPass') {
        var choices = $$('#hotelwsDialogBtns [data-dialog]:not([data-dialog="cancel"])');
        e.preventDefault();
        if (choices.length === 1 && !choices[0].disabled) { dialogChoose(choices[0].getAttribute('data-dialog')); }
        return;
      }
      if (e.key === 'Tab') { /* keep the keyboard inside the question until it is answered */
        var stops = $$('input:not([disabled]), button:not([disabled])', dialog).filter(function (el) { return el.offsetParent !== null; });
        if (!stops.length) { return; }
        var first = stops[0], last = stops[stops.length - 1];
        if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
        else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
      }
      return;
    }
    if (foreign(e.target)) { return; }
    if (e.key === 'Escape') { closeScope(); }
    if (e.key === 'Enter' && e.target.id === 'hotelwsFee') { e.preventDefault(); detailsAct('det-fee-save'); }
    if (e.key === 'Escape' && e.target.id === 'hotelwsFee') { detailsAct('det-fee-cancel'); }
    if (e.key === 'Enter' && e.target.tagName === 'INPUT' && e.target.type !== 'checkbox' && e.target.type !== 'file' && e.target.closest('.hotelws-reg')) { e.preventDefault(); regNext(); }
    var tab = e.target.closest('[role="tab"]');
    if (tab && (e.key === 'ArrowRight' || e.key === 'ArrowLeft')) {
      var i = TABS.indexOf(tab.getAttribute('data-tab')) + (e.key === 'ArrowRight' ? 1 : -1);
      var next = TABS[(i + TABS.length) % TABS.length];
      setTab(next);
      $('#hotelwsTab-' + next).focus();
      e.preventDefault();
    }
  });

  /* A page brought back by the Back button can come back exactly as it was left - with the
     "Opening the property..." cover still up. It is taken down here. */
  window.addEventListener('pageshow', function (e) {
    if (!e.persisted) { return; }
    busyCount = 0;
    var cover = $('#hotelwsBusy');
    if (cover) { cover.hidden = true; }
  });

  /* ---------- start ---------- */
  (function start() {
    var h = current(), tab = root.getAttribute('data-tab'), rail = readStore(RAIL_KEY);
    writeStore(RAIL_KEY, null); /* one use: it only bridges a click in the list and the page it opens */
    if (TABS.indexOf(tab) !== -1) { state.tab = tab; }
    emptySearch(); /* whatever the browser put back or filled in */
    if (h && IS_SUPER && !h.plain) { state.bucket = bucketOf(h); }
    else if (IS_SUPER) { state.bucket = ['approved', 'trial', 'expired'].filter(function (b) { return HOTELS.some(function (x) { return bucketOf(x) === b; }); })[0] || (REQUESTS.length ? 'requests' : 'approved'); }
    setMode(h ? 'hotel' : 'none');
    if (h) {
      renderHeader();
      renderDetails();
      renderSubscription();
      fillCopyList();
      watchSettings();
      syncTabs();
      openTab(state.tab);
    }
    var list = $('#hotelwsRailList'), activeRow = $('.hotelws-hotel.is-active', list);
    if (rail && rail.top) { list.scrollTop = rail.top; }
    if (activeRow && (activeRow.offsetTop < list.scrollTop || activeRow.offsetTop + activeRow.offsetHeight > list.scrollTop + list.clientHeight)) {
      list.scrollTop = Math.max(0, activeRow.offsetTop - list.clientHeight / 2);
    }
    /* a property opened from "Continue setup" starts on the tab the setup asks for */
    root.setAttribute('data-ready', 'true');
  })();
})();
