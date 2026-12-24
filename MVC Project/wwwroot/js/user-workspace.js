/* ===========================================================================
   user-workspace.js                                       route: /createuser

   Platform Users as a User Workspace: the user list on the left, the selected
   user's Details and User Access on the right, "New user" in the heading and
   "Hotel users" (the All Users list) under the list.

   This script saves NOTHING itself. Create, edit, allow / disallow and delete
   are the existing buttons of create-user.js, pressed from here; pages and
   permissions are user-access.js; Hotel users is UserList.js. So every write
   goes through the same code and the same addresses as before.
   =========================================================================== */
(function () {
  'use strict';

  var root = document.getElementById('userwsRoot');
  if (!root) { return; }

  function $(id) { return document.getElementById(id); }
  function esc(s) {
    return String(s == null ? '' : s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }
  function ic(name) { return '<svg class="userws-ic" aria-hidden="true"><use href="#userws-i-' + name + '"/></svg>'; }
  function island(id, fallback) {
    var el = $(id);
    if (!el) { return fallback; }
    try { var v = JSON.parse(el.textContent || ''); return v == null ? fallback : v; } catch (e) { return fallback; }
  }
  function cssQuote(v) { return String(v).replace(/(["\\])/g, '\\$1'); }

  var CAN_EDIT = root.getAttribute('data-can-edit') === '1';
  var HOTELS = [];           // every hotel that can be assigned: { id, name }
  (island('userwsHotelsData', []) || []).forEach(function (h) { if (h && h[0]) { HOTELS.push({ id: String(h[0]), name: String(h[1] || h[0]) }); } });
  var URL_HOTELS = root.getAttribute('data-url-hotels') || '';
  var URL_PERMISSIONS = root.getAttribute('data-url-permissions') || '';
  var engineRoot = $('createuserRoot');
  var TOKEN_HEADER = engineRoot ? (engineRoot.getAttribute('data-token-header') || '') : '';
  var TOKEN = engineRoot ? (engineRoot.getAttribute('data-token') || '') : '';

  var panelUser = $('userwsUser'), panelDetails = $('userwsPanel-details'), panelAccess = $('createusertabsPanelAccess'),
      panelAll = $('createusertabsPanelAll'), none = $('userwsNone'), modeBar = $('userwsModeBar'),
      listEl = $('userwsList'), searchBox = $('userwsSearch'), engineBody = $('createuserBody');

  var state = {
    users: island('createuserRowsData', []) || [],
    q: '', filter: 'all',
    hid: '',                 // the selected user (Hms_accounts hid)
    tab: 'details',          // details | access
    mode: 'user',            // user | hotelusers
    shownAccessFor: null,    // the user id User Access was last opened on
    pick: null,              // the Details tab's hotel ticks: { hid, on: { hotelId: true }, was: { ... } }
    savingHotels: false
  };

  /* the same toast the existing form shows (its markup and its styles) */
  function say(kind, head, text) {
    var box = $('createuserToasts');
    if (!box) { return; }
    var node = document.createElement('div');
    node.className = 'createuser-toast is-' + (kind === 'ok' ? 'ok' : 'bad');
    node.setAttribute('role', kind === 'ok' ? 'status' : 'alert');
    box.appendChild(node);
    window.setTimeout(function () { node.innerHTML = '<span><b>' + esc(head) + '</b>' + esc(text) + '</span>'; }, 0);
    window.setTimeout(function () { if (node.parentNode) { node.parentNode.removeChild(node); } }, 4200);
  }

  function find(hid) { for (var i = 0; i < state.users.length; i++) { if (String(state.users[i].hid) === String(hid)) { return state.users[i]; } } return null; }
  function findByUid(uid) { uid = String(uid || '').trim(); for (var i = 0; i < state.users.length; i++) { if (uid && String(state.users[i].uid).trim() === uid) { return state.users[i]; } } return null; }
  function current() { return find(state.hid); }
  function label(u) { return u.full || u.user || u.mail || 'User'; }
  function initials(u) {
    var parts = label(u).replace(/[^A-Za-z0-9\s]/g, ' ').trim().split(/\s+/).filter(Boolean);
    if (!parts.length) { return '?'; }
    return (parts[0].charAt(0) + (parts.length > 1 ? parts[parts.length - 1].charAt(0) : parts[0].charAt(1) || '')).toUpperCase();
  }
  function hotelsOf(u) { return Array.isArray(u.hotels) ? u.hotels : null; }

  /* ------------------------------------------------------------------ the list */
  function matches(u) {
    if (state.filter === 'allowed' && !u.allow) { return false; }
    if (state.filter === 'denied' && u.allow) { return false; }
    var q = state.q.trim().toLowerCase();
    return !q || (u.full + ' ' + u.user + ' ' + u.mail + ' ' + u.role).toLowerCase().indexOf(q) !== -1;
  }
  function renderList() {
    var allowed = state.users.filter(function (u) { return u.allow; }).length;
    var counts = { all: state.users.length, allowed: allowed, denied: state.users.length - allowed };
    Array.prototype.forEach.call(root.querySelectorAll('.userws-filter'), function (b) {
      var key = b.getAttribute('data-filter');
      b.classList.toggle('is-active', key === state.filter);
      b.setAttribute('aria-pressed', key === state.filter ? 'true' : 'false');
      b.querySelector('b').textContent = counts[key];
    });
    var rows = state.users.filter(matches);
    $('userwsCount').textContent = rows.length;
    if (!rows.length) {
      listEl.innerHTML = '<p class="userws-listnote">' + (state.users.length === 0 ? 'No users yet.' : state.q.trim() ? 'No user matches this search.' : 'No user in this list.') + '</p>';
      return;
    }
    listEl.innerHTML = rows.map(function (u) {
      var on = state.mode === 'user' && String(u.hid) === String(state.hid);
      return '<button type="button" role="listitem" class="userws-user' + (on ? ' is-active' : '') + '" data-hid="' + esc(u.hid) + '"' + (on ? ' aria-current="true"' : '') + '>' +
        '<span class="userws-dot ' + (u.allow ? 'is-on' : 'is-off') + '" title="' + (u.allow ? 'Hotel pages allowed' : 'Hotel pages disallowed') + '"></span>' +
        '<span><span class="userws-user-name">' + esc(label(u)) + '</span>' +
        '<span class="userws-user-meta"><span class="userws-sr">' + (u.allow ? 'Allowed. ' : 'Disallowed. ') + '</span>' + esc(u.user) + (u.role ? ' \u00b7 ' + esc(u.role) : '') + '</span></span></button>';
    }).join('');
  }

  /* ------------------------------------------------------------------ the selected user */
  function engineButton(hid, act) {
    return engineBody ? engineBody.querySelector('tr[data-hid="' + cssQuote(hid) + '"] [data-act="' + act + '"]') : null;
  }
  function press(act) {
    var u = current();
    var b = u && engineButton(u.hid, act);
    if (b && !b.disabled) { b.click(); }
  }
  function renderHead() {
    var u = current();
    if (!u) { return; }
    var hotels = hotelsOf(u);
    $('userwsAvatar').textContent = initials(u);
    $('userwsName').textContent = label(u);
    $('userwsSub').textContent = u.user + (u.mail ? '  \u00b7  ' + u.mail : '');
    var chip = $('userwsChip');
    chip.className = 'userws-chip' + (u.allow ? '' : ' is-off');
    chip.innerHTML = '<i class="userws-dot ' + (u.allow ? 'is-on' : 'is-off') + '"></i>' + (u.allow ? 'Hotel pages allowed' : 'Hotel pages disallowed');
    $('userwsMeta').innerHTML =
      '<div><dt>Role</dt><dd>' + (u.role ? esc(u.role) : '<span class="userws-none">None</span>') + '</dd></div>' +
      '<div><dt>Hotels</dt><dd>' + (hotels ? hotels.length : '<span class="userws-none">?</span>') + '</dd></div>';
  }
  function renderDetails() {
    var u = current();
    if (!u) { panelDetails.innerHTML = ''; return; }
    var hotels = hotelsOf(u);
    var dash = '<span class="userws-none">Not set</span>';
    var hotelsHtml;
    if (hotels === null) {
      state.pick = null;
      hotelsHtml = '<p class="userws-note">This user\u2019s hotels could not be read right now, so they cannot be changed here.</p>';
    } else if (!HOTELS.length) {
      state.pick = null;
      hotelsHtml = '<p class="userws-note">The hotel list could not be read, so hotels cannot be changed right now.</p>';
    } else {
      /* the ticks survive a repaint of the same user; another user starts from what is saved */
      if (!state.pick || state.pick.hid !== String(u.hid)) {
        state.pick = { hid: String(u.hid), on: {}, was: {} };
        hotels.forEach(function (id) { state.pick.on[String(id)] = true; state.pick.was[String(id)] = true; });
      }
      hotelsHtml =
        '<div class="userws-hoteltools">' +
          '<label class="userws-search"><svg class="userws-ic" aria-hidden="true"><use href="#userws-i-search"/></svg>' +
            '<input class="userws-input" type="search" id="userwsHotelSearch" placeholder="Search hotels" aria-label="Search hotels" autocomplete="off" maxlength="100"></label>' +
          '<button type="button" class="userws-btn is-small" data-userws="hotels-all"' + (CAN_EDIT ? '' : ' disabled') + '>Select all</button>' +
          '<button type="button" class="userws-btn is-small" data-userws="hotels-none"' + (CAN_EDIT ? '' : ' disabled') + '>Clear</button>' +
        '</div>' +
        '<div class="userws-hotelgrid" id="userwsHotelGrid" role="group" aria-label="Hotels of this user">' +
          HOTELS.map(function (h) {
            return '<label class="userws-check" data-name="' + esc(h.name.toLowerCase()) + '"><input type="checkbox" data-hotel="' + esc(h.id) + '"' +
              (state.pick.on[h.id] ? ' checked' : '') + (CAN_EDIT ? '' : ' disabled') + '><span>' + esc(h.name) + '</span></label>';
          }).join('') +
        '</div>' +
        '<p class="userws-listnote" id="userwsHotelNoMatch" hidden>No hotel matches this search.</p>' +
        '<div class="userws-hotelbar"><span id="userwsHotelChanges" role="status"></span>' +
          '<button type="button" class="userws-btn is-small" data-userws="hotels-reset" id="userwsHotelReset">Reset</button>' +
          '<button type="button" class="userws-btn is-small is-primary" data-userws="hotels-save" id="userwsHotelSave">' + ic('save') + 'Save hotels</button></div>';
    }
    var off = CAN_EDIT ? '' : ' disabled';
    panelDetails.innerHTML =
      '<div class="userws-detgrid">' +
        '<div class="userws-card userws-box"><h3>Account</h3><dl class="userws-dl">' +
          '<dt>Full name</dt><dd>' + (u.full ? esc(u.full) : dash) + '</dd>' +
          '<dt>Username</dt><dd>' + esc(u.user) + '</dd>' +
          '<dt>Email / phone</dt><dd>' + (u.mail ? esc(u.mail) : dash) + '</dd>' +
          '<dt>Role</dt><dd>' + (u.role ? esc(u.role) : dash) + '</dd>' +
          '<dt>Hotel pages</dt><dd>' + (u.allow ? 'Allowed' : 'Disallowed') + '</dd>' +
        '</dl></div>' +
        '<div class="userws-card userws-box"><h3>Assign hotels<span id="userwsHotelCount"></span></h3>' + hotelsHtml +
          '<p class="userws-note">Tick to assign, untick to unassign, then Save hotels. Change Property lists these hotels for the user.</p></div>' +
      '</div>' +
      '<div class="userws-card userws-actions">' +
        '<button type="button" class="userws-btn is-primary" data-userws="edit"' + off + '>' + ic('edit') + 'Edit user</button>' +
        '<button type="button" class="userws-btn" data-userws="toggle"' + off + '>' + ic(u.allow ? 'ban' : 'check') + (u.allow ? 'Disallow hotel pages' : 'Allow hotel pages') + '</button>' +
        '<button type="button" class="userws-btn" data-userws="access">' + ic('lock') + 'Pages and permissions</button>' +
        '<button type="button" class="userws-btn is-danger" data-userws="delete"' + off + '>' + ic('trash') + 'Delete user</button>' +
      '</div>';
    syncHotels();
  }

  /* ------------------------------------------------------------------ the hotels of the selected user */
  function pickChanges() {
    var p = state.pick, add = 0, drop = 0;
    if (!p) { return { add: 0, drop: 0, count: 0 }; }
    HOTELS.forEach(function (h) { if (p.on[h.id] && !p.was[h.id]) { add++; } if (!p.on[h.id] && p.was[h.id]) { drop++; } });
    return { add: add, drop: drop, count: HOTELS.filter(function (h) { return p.on[h.id]; }).length };
  }
  function hotelsDirty() { var c = pickChanges(); return c.add + c.drop > 0; }
  /* counts, the two buttons and the ticks - without redrawing the card, so the cursor stays put */
  function syncHotels() {
    var p = state.pick, grid = $('userwsHotelGrid');
    if (!p || !grid) { return; }
    var c = pickChanges(), dirty = c.add + c.drop > 0;
    Array.prototype.forEach.call(grid.querySelectorAll('input[data-hotel]'), function (box) {
      var on = !!p.on[box.getAttribute('data-hotel')];
      if (box.checked !== on) { box.checked = on; }
      box.disabled = !CAN_EDIT || state.savingHotels;
    });
    $('userwsHotelCount').textContent = c.count + ' of ' + HOTELS.length + ' assigned';
    $('userwsHotelChanges').textContent = !dirty ? 'No unsaved changes.'
      : [c.add ? c.add + ' to assign' : '', c.drop ? c.drop + ' to unassign' : ''].filter(Boolean).join(', ') + '. Not saved yet.';
    $('userwsHotelSave').disabled = !CAN_EDIT || !dirty || state.savingHotels;
    $('userwsHotelReset').disabled = !dirty || state.savingHotels;
  }
  function filterHotels() {
    var box = $('userwsHotelSearch'), grid = $('userwsHotelGrid');
    if (!box || !grid) { return; }
    var q = box.value.trim().toLowerCase(), shown = 0;
    Array.prototype.forEach.call(grid.children, function (l) {
      var hit = !q || (l.getAttribute('data-name') || '').indexOf(q) !== -1;
      l.hidden = !hit;
      if (hit) { shown++; }
    });
    $('userwsHotelNoMatch').hidden = shown !== 0;
  }
  function setShownHotels(on) {
    var grid = $('userwsHotelGrid');
    if (!state.pick || !grid) { return; }
    /* Select all / Clear act on the hotels the search is showing */
    Array.prototype.forEach.call(grid.children, function (l) {
      if (l.hidden) { return; }
      var id = l.querySelector('input').getAttribute('data-hotel');
      if (on) { state.pick.on[id] = true; } else { delete state.pick.on[id]; }
    });
    syncHotels();
  }
  function saveHotels() {
    var u = current(), p = state.pick;
    if (!u || !p || p.hid !== String(u.hid) || !hotelsDirty() || state.savingHotels || !CAN_EDIT || !URL_HOTELS) { return; }
    var list = HOTELS.filter(function (h) { return p.on[h.id]; }).map(function (h) { return h.id; });
    var headers = { 'Content-Type': 'application/json', 'X-Requested-With': 'XMLHttpRequest' };
    if (TOKEN_HEADER) { headers[TOKEN_HEADER] = TOKEN; }
    state.savingHotels = true;
    syncHotels();
    function done(result) {
      state.savingHotels = false;
      if (!result || !result.ok) {
        syncHotels();
        say('bad', 'Hotels not saved', (result && result.message) || 'Nothing was changed. Please try again.');
        return;
      }
      state.pick = null; /* the saved list is the new starting point */
      if (result.rows) { document.dispatchEvent(new CustomEvent('createuser:apply', { detail: { rows: result.rows } })); }
      else { paint(); }
      say('ok', 'Hotels saved', label(u) + ': ' + (result.message || 'saved.'));
    }
    fetch(URL_HOTELS, { method: 'POST', credentials: 'same-origin', cache: 'no-store', headers: headers, body: JSON.stringify({ hid: u.hid, hotels: list }) })
      .then(function (r) { return r.text().then(function (t) { var j = null; try { j = JSON.parse(t); } catch (e) { j = null; } return j || { ok: false, message: r.status === 401 || r.status === 403 ? 'Your session has ended. Sign in again.' : '' }; }); })
      .then(done, function () { done(null); });
  }

  /* ------------------------------------------------------------------ a hotel user's permissions (read only) */
  var permOpener = null, permSeq = 0;
  function closePermissions() {
    permSeq++;
    $('userwsPermDialog').hidden = true; $('userwsPermVeil').hidden = true;
    if (permOpener && document.body.contains(permOpener) && permOpener.focus) { permOpener.focus(); }
    permOpener = null;
  }
  function openPermissions(d) {
    var mine = ++permSeq, body = $('userwsPermBody');
    permOpener = document.activeElement;
    $('userwsPermTitle').textContent = 'Permissions of ' + (d.name || d.username || 'this user');
    $('userwsPermSub').textContent = (d.username || '') + (d.hotel ? '  \u00b7  ' + d.hotel : '');
    body.innerHTML = '<p class="userws-listnote">Loading\u2026</p>';
    $('userwsPermVeil').hidden = false; $('userwsPermDialog').hidden = false;
    $('userwsPermClose').focus();
    function show(r) {
      if (mine !== permSeq) { return; }
      if (!r || !r.ok) { body.innerHTML = '<p class="userws-alert" role="alert">' + esc((r && r.message) || 'The permissions could not be loaded. Please try again.') + '</p>'; return; }
      var cats = r.categories || [], total = 0, on = 0;
      var html = cats.map(function (c) {
        return '<section class="userws-permcat"><h3>' + esc(c.name || 'Other') + '</h3>' + (c.pages || []).map(function (p) {
          return '<div class="userws-permpage"><div class="userws-permpage-name">' + esc(p.menu) + '</div><div class="userws-permacts">' + (p.actions || []).map(function (a) {
            total++; if (a.allowed) { on++; }
            return '<span class="userws-perm' + (a.allowed ? ' is-on' : '') + '">' + ic(a.allowed ? 'check' : 'ban') + esc(a.text) + '<span class="userws-sr">' + (a.allowed ? ' (allowed)' : ' (not allowed)') + '</span></span>';
          }).join('') + '</div></div>';
        }).join('') + '</section>';
      }).join('');
      body.innerHTML = total
        ? '<p class="userws-permsum"><b>' + on + '</b> of <b>' + total + '</b> permissions allowed</p>' + html
        : '<p class="userws-listnote">This user has no page with permissions yet.</p>';
    }
    fetch(URL_PERMISSIONS + '?h=' + encodeURIComponent(d.hid) + '&hotel=' + encodeURIComponent(d.hotelId), { credentials: 'same-origin', cache: 'no-store', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
      .then(function (r) { return r.text().then(function (t) { var j = null; try { j = JSON.parse(t); } catch (e) { j = null; } return j || { ok: false, message: r.status === 401 ? 'Your session has ended. Sign in again.' : r.status === 403 ? 'Your account is not allowed to see this.' : '' }; }); })
      .then(show, function () { show(null); });
  }
  /* the Permissions button of the Hotel users list (UserList.js says which row) */
  document.addEventListener('userlist:permissions', function (e) {
    var d = e.detail || {};
    if (!d.hid) { return; }
    if (String(d.hotelId) === '-1') {
      /* a main user is a platform user: their permissions are the User Access tab */
      var name = String(d.username || '').toLowerCase();
      for (var i = 0; i < state.users.length; i++) {
        if (String(state.users[i].user).toLowerCase() === name) { select(state.users[i].hid, 'access'); window.scrollTo(0, 0); return; }
      }
      say('bad', 'Not found', (d.name || d.username) + ' is not in the Users list. Reload the page.');
      return;
    }
    openPermissions(d);
  });
  $('userwsPermClose').addEventListener('click', closePermissions);
  $('userwsPermDone').addEventListener('click', closePermissions);
  $('userwsPermVeil').addEventListener('click', closePermissions);
  document.addEventListener('keydown', function (e) { if (e.key === 'Escape' && !$('userwsPermDialog').hidden) { closePermissions(); } });

  /* ------------------------------------------------------------------ what is on screen */
  function writeAddress() {
    try {
      var url = new URL(window.location.href);
      var u = current();
      url.searchParams.delete('userId');
      if (state.mode === 'hotelusers') { url.searchParams.set('tab', 'all'); }
      else {
        url.searchParams.set('tab', state.tab === 'access' ? 'access' : 'users');
        if (u && u.uid) { url.searchParams.set('userId', u.uid); }
      }
      window.history.replaceState(null, '', url.toString());
    } catch (e) { /* an old browser keeps the address as it is */ }
  }
  function showAccessFor(u) {
    if (!u || !u.uid || typeof window.useraccessShow !== 'function') { return; }
    if (state.shownAccessFor === u.uid) { return; }
    state.shownAccessFor = u.uid;
    accessNote('');
    if (window.useraccessShow(u.uid)) { return; }
    /* User Access lists the users the page was loaded with. A user created since then is opened
       by loading the page on that user - once; if they are still not listed, the page says so. */
    if (String(root.getAttribute('data-focus') || '').trim() === String(u.uid).trim()) {
      accessNote(label(u) + ' is not in the list of general users, so pages cannot be allocated here.');
      return;
    }
    try {
      var url = new URL(window.location.href);
      url.searchParams.set('tab', 'access');
      url.searchParams.set('userId', u.uid);
      window.location.href = url.toString();
    } catch (e) { accessNote('Reload the page to open User Access for ' + label(u) + '.'); }
  }
  function accessNote(text) {
    var note = $('userwsAccessNote');
    if (!note) { return; }
    note.textContent = text;
    note.hidden = !text;
  }
  function paint() {
    var u = current();
    var hotelUsers = state.mode === 'hotelusers';
    var onAccess = !hotelUsers && !!u && state.tab === 'access';

    $('userwsHotelUsersBtn').setAttribute('aria-pressed', hotelUsers ? 'true' : 'false');
    modeBar.hidden = !hotelUsers;
    panelAll.hidden = !hotelUsers;
    none.hidden = hotelUsers || !!u;
    if (!u) { $('userwsNoneText').textContent = state.users.length ? 'Select a user from the list.' : 'No users yet. Use New user to create the first one.'; }
    panelUser.hidden = hotelUsers || !u;
    panelDetails.hidden = onAccess;
    panelAccess.hidden = !onAccess;

    Array.prototype.forEach.call(root.querySelectorAll('.userws-tab'), function (t) {
      var on = t.getAttribute('data-tab') === state.tab;
      t.classList.toggle('is-active', on);
      t.setAttribute('aria-selected', on ? 'true' : 'false');
      t.tabIndex = on ? 0 : -1;
    });

    renderList();
    if (u && !hotelUsers) { renderHead(); if (!onAccess) { renderDetails(); } else { showAccessFor(u); } }
    writeAddress();
  }
  function select(hid, tab) {
    if (!find(hid)) { return; }
    /* hotel ticks that were not saved do not follow to another user - and the page says so */
    if (String(hid) !== String(state.hid) && hotelsDirty()) {
      var left = current();
      say('bad', 'Hotel changes not saved', 'The changes for ' + (left ? label(left) : 'the previous user') + ' were left unsaved.');
    }
    state.mode = 'user';
    state.hid = String(hid);
    if (tab) { state.tab = tab; }
    paint();
  }
  function setTab(tab) {
    if (tab !== 'details' && tab !== 'access') { return; }
    state.mode = 'user';
    state.tab = tab;
    paint();
  }

  /* ------------------------------------------------------------------ events */
  listEl.addEventListener('click', function (e) {
    var b = e.target.closest ? e.target.closest('.userws-user') : null;
    if (b) { select(b.getAttribute('data-hid')); }
  });
  root.addEventListener('click', function (e) {
    var t = e.target.closest ? e.target.closest('[data-filter], [data-userws], .userws-tab, #userwsNewBtn, #userwsHotelUsersBtn, #userwsBackBtn') : null;
    if (!t) { return; }
    if (t.hasAttribute('data-filter')) { state.filter = t.getAttribute('data-filter'); renderList(); return; }
    if (t.classList.contains('userws-tab')) { setTab(t.getAttribute('data-tab')); return; }
    if (t.id === 'userwsNewBtn') { var add = $('createuserAdd'); if (add) { add.click(); } return; }
    if (t.id === 'userwsHotelUsersBtn') { state.mode = state.mode === 'hotelusers' ? 'user' : 'hotelusers'; paint(); return; }
    if (t.id === 'userwsBackBtn') { state.mode = 'user'; paint(); return; }
    var act = t.getAttribute('data-userws');
    if (act === 'edit') { press('edit'); }
    else if (act === 'toggle') { press('toggle'); }
    else if (act === 'delete') { press('del'); }
    else if (act === 'access') { setTab('access'); $('userwsTab-access').focus(); }
    else if (act === 'hotels-all') { setShownHotels(true); }
    else if (act === 'hotels-none') { setShownHotels(false); }
    else if (act === 'hotels-reset') { state.pick = null; renderDetails(); }
    else if (act === 'hotels-save') { saveHotels(); }
  });
  root.addEventListener('change', function (e) {
    var t = e.target;
    if (!t || !t.getAttribute || !t.hasAttribute('data-hotel') || !state.pick) { return; }
    if (t.checked) { state.pick.on[t.getAttribute('data-hotel')] = true; } else { delete state.pick.on[t.getAttribute('data-hotel')]; }
    syncHotels();
  });
  root.addEventListener('input', function (e) { if (e.target && e.target.id === 'userwsHotelSearch') { filterHotels(); } });
  root.addEventListener('keydown', function (e) {
    var t = e.target.closest ? e.target.closest('.userws-tab') : null;
    if (!t || (e.key !== 'ArrowRight' && e.key !== 'ArrowLeft')) { return; }
    e.preventDefault();
    var next = state.tab === 'details' ? 'access' : 'details';
    setTab(next);
    $('userwsTab-' + next).focus();
  });

  /* The search box: only text the user typed, pasted or dropped counts. A browser that fills this
     box by itself (a saved sign-in name, a value put back on reload) is undone. */
  var searchTyped = false;
  ['keydown', 'paste', 'drop', 'compositionstart'].forEach(function (name) {
    searchBox.addEventListener(name, function (e) {
      if (e.isTrusted === false) { return; }
      if (name === 'keydown' && !(window.KeyboardEvent && e instanceof window.KeyboardEvent)) { return; }
      searchTyped = true;
    });
  });
  searchBox.addEventListener('input', function () {
    if (searchBox.value && !(searchTyped && document.activeElement === searchBox)) { searchBox.value = state.q; return; }
    state.q = searchBox.value;
    renderList();
  });
  function emptySearch() { if (searchBox.value !== state.q) { searchBox.value = state.q; } }
  window.addEventListener('load', function () { emptySearch(); window.setTimeout(emptySearch, 600); });

  /* create-user.js says what its grid holds after every repaint */
  document.addEventListener('createuser:users', function (e) {
    var d = e.detail || {};
    if (!Array.isArray(d.users)) { return; }
    state.users = d.users;
    if (!current()) { state.hid = state.users.length ? String(state.users[0].hid) : ''; state.tab = 'details'; state.shownAccessFor = null; }
    paint();
  });
  /* a user that was just created is the one shown */
  document.addEventListener('createuser:saved', function (e) {
    var d = e.detail || {};
    if (!d.isNew) { return; }
    var name = String(d.user || '').toLowerCase();
    for (var i = 0; i < state.users.length; i++) {
      if (String(state.users[i].user).toLowerCase() === name) { state.tab = 'details'; select(state.users[i].hid); return; }
    }
  });
  /* choosing another user inside User Access selects that user here too */
  var preview = $('uaxPreview');
  if (preview) {
    preview.addEventListener('change', function () {
      var u = findByUid(preview.value);
      if (!u || state.mode !== 'user' || state.tab !== 'access') { return; }
      /* ...and User Access is put on that user alone, so the user in the header is always the
         one Allocate and Remove act on */
      if (String(u.hid) !== String(state.hid)) { state.hid = String(u.hid); state.shownAccessFor = null; paint(); }
    });
  }

  /* what the existing grid calls for a name / username; kept for any link that still uses it */
  window.createuserOpenAccess = function (userId) {
    var u = findByUid(userId);
    if (u) { select(u.hid, 'access'); window.scrollTo(0, 0); }
  };

  /* ------------------------------------------------------------------ start */
  (function start() {
    var tab = (root.getAttribute('data-tab') || '').toLowerCase();
    var focus = findByUid(root.getAttribute('data-focus'));
    if (tab === 'all') { state.mode = 'hotelusers'; }
    if (tab === 'access') { state.tab = 'access'; }
    state.hid = focus ? String(focus.hid) : (state.users.length ? String(state.users[0].hid) : '');
    /* the server opened User Access on ?userId= by itself (user-access.js does that on load) */
    if (focus && state.tab === 'access') { state.shownAccessFor = focus.uid; }
    paint();
    root.setAttribute('data-ready', 'true');
  })();
})();
