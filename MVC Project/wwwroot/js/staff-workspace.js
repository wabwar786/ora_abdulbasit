/* =============================================================================
   staff-workspace.js                                         route: /hmssignup

   User Management as one workspace: the hotel's users on the left, the selected
   user's Details and Pages & Permissions on the right. No inline handlers.

   Every change goes to the address it always went to:
     POST /hmssignup/Create, /UpdatePassword, /Delete, /AddRole, /EditRole   (JSON)
     GET  /PagesToUsers/UserPages?ws=1            the pages a user has (ws=1 = from the database)
     POST /AssignUserActionPermissions/Save       the permission ticks
   New for this screen (same services and rules behind them):
     GET  /hmssignup/Users                        the list as JSON
     POST /hmssignup/SetStatus                    active / inactive
     POST /hmssignup/UpdateDetails                Edit user: full name and email / phone
     GET  /PagesToUsers/Catalog                   the hotel's pages + page counts
     POST /PagesToUsers/AllocateJson              Allocate, answered as JSON
     POST /AssignUserActionPermissions/Access     one user's permissions as JSON
   Every POST carries the anti-forgery token in the RequestVerificationToken header.
   ============================================================================= */
(function () {
  'use strict';

  var root = document.getElementById('staffwsRoot');
  if (!root) { return; }

  var $ = function (id) { return document.getElementById(id); };
  var esc = function (s) {
    return String(s == null ? '' : s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  };
  var ic = function (n) { return '<svg class="staffws-ic" aria-hidden="true"><use href="#staffws-i-' + n + '"></use></svg>'; };
  var norm = function (s) { return String(s == null ? '' : s).trim().toLowerCase(); };
  var plural = function (n, one, many) { return n + ' ' + (n === 1 ? one : (many || one + 's')); };

  var DATA = {};
  try { DATA = JSON.parse($('staffwsData').textContent || '{}'); } catch (x) { DATA = {}; }

  var URLS = {
    users: root.getAttribute('data-url-users'), create: root.getAttribute('data-url-create'), update: root.getAttribute('data-url-update'),
    del: root.getAttribute('data-url-delete'), status: root.getAttribute('data-url-status'), details: root.getAttribute('data-url-details'), addRole: root.getAttribute('data-url-addrole'),
    editRole: root.getAttribute('data-url-editrole'), catalog: root.getAttribute('data-url-catalog'), userPages: root.getAttribute('data-url-userpages'),
    allocate: root.getAttribute('data-url-allocate'), access: root.getAttribute('data-url-access'), savePerms: root.getAttribute('data-url-saveperms')
  };
  var ME = String(DATA.me || ''), HOTEL = String(DATA.hotel || ''), CAN_EDIT = !!DATA.canEdit;
  var PASS_MAX = parseInt(DATA.passMax, 10) || 15;
  var LIMITS = { name: 40, user: 40, mail: 50, role: 100 };
  /* which form field a server message belongs to (HmssignupResult.Field) */
  var FIELDS = { FullName: 'name', UserName: 'user', Email: 'mail', Role: 'role', Password: 'pass', ConfirmPassword: 'conf' };

  /* ---------------------------------------------------------------- data */
  var USERS = [];
  var ROLES = (DATA.roles || []).slice();
  var HOME = {};                                   // role (lower case) -> the stored home page name
  Object.keys(DATA.homes || {}).forEach(function (r) { HOME[norm(r)] = DATA.homes[r]; });
  var HOMEPAGES = (DATA.homePages || []).map(function (p) { return { pageName: p.pageName || '', menu: p.menu || p.pageName || '' }; });

  var MODULES = [], ALL_PAGES = [], PAGE_BY_ID = {};
  var ACTS = {};                                   // "category|menu" -> the actions of that page
  var COUNTS = null;                               // user_id -> pages, or null when not known
  var catalog = { state: 'loading', message: '' }; // loading | ready | error
  var permsDenied = '';                            // the refusal text when the caller may not see permissions

  function pageKey(category, menu) { return norm(category) + '\u0001' + norm(menu); }
  function actKey(menuId, actionId) { return menuId + ':' + actionId; }

  function toUser(o, old) {
    var u = {
      id: String(o.id), uid: String(o.userId || ''), full: String(o.fullName || ''), user: String(o.userName || ''), mail: String(o.email || ''),
      role: String(o.role || ''), active: !!o.active, created: String(o.created || '\u2014'), by: String(o.createdBy || ''), dup: !!o.dup
    };
    u.name = u.full || u.user;
    u.you = !!ME && u.uid === ME;
    u.acc = old ? old.acc : null;                  // { pages: {pageName: true}, acts: {"menu:action": true} } once loaded
    u.accState = old ? old.accState : '';          // '' | loading | error
    u.accMsg = old ? old.accMsg : '';
    u.permMsg = old ? old.permMsg : '';            // why this user's permissions could not be read, if so
    u.pages = old ? old.pages : (COUNTS ? (COUNTS[u.uid] || 0) : null);
    return u;
  }
  function setUsers(list) {
    var byId = {};
    USERS.forEach(function (u) { byId[u.id] = u; });
    USERS = (list || []).map(function (o) { return toUser(o, byId[String(o.id)]); });
  }
  setUsers(DATA.users);

  var state = {
    q: '', filter: 'all', role: '', group: '',
    id: '', tab: DATA.tab === 'access' ? 'access' : 'details', mode: 'user',
    draft: null, mod: -1, view: 'all', pq: '', closed: {}, review: false, saving: false, also: '',
    newRole: '', edit: null, roleBox: '', roleForm: null, show: {}, tried: false, busy: '', serverErr: null,
    form: { name: '', user: '', mail: '', pass: '', conf: '' }
  };

  function byId(id) { for (var i = 0; i < USERS.length; i++) { if (USERS[i].id === String(id)) { return USERS[i]; } } return null; }
  function cur() { return byId(state.id); }
  function initials(u) { var p = (u.name || '?').trim().split(/\s+/); return ((p[0] ? p[0][0] : '?') + (p[1] ? p[1][0] : '')).toUpperCase(); }
  function clone(a) { return JSON.parse(JSON.stringify(a)); }
  function countPages(a) { var n = 0; ALL_PAGES.forEach(function (p) { if (a.pages[p.id]) { n++; } }); return n; }
  /* pages a user has: from the loaded access when there is one, else the count the list came with */
  function pagesOf(u) { return u.acc && catalog.state === 'ready' ? countPages(u.acc) : (typeof u.pages === 'number' ? u.pages : null); }
  function pagesText(n) { return n === null ? '' : (n ? plural(n, 'page') : 'no pages'); }
  function homeLabel(role) {
    var stored = HOME[norm(role)] || '';
    if (!stored) { return ''; }
    for (var i = 0; i < HOMEPAGES.length; i++) {
      if (HOMEPAGES[i].pageName === stored || 'Respos/' + HOMEPAGES[i].pageName === stored) { return HOMEPAGES[i].menu; }
    }
    return stored;
  }
  function homeValue(role) {
    var stored = HOME[norm(role)] || '';
    for (var i = 0; i < HOMEPAGES.length; i++) {
      if (HOMEPAGES[i].pageName === stored || 'Respos/' + HOMEPAGES[i].pageName === stored) { return HOMEPAGES[i].pageName; }
    }
    return '';
  }

  /* ---------------------------------------------------------------- toast */
  function toast(text, isError) {
    var el = $('staffwsToast');
    el.textContent = text || '';
    el.className = 'staffws-toast' + (isError ? ' is-error' : '');
    el.setAttribute('role', isError ? 'alert' : 'status');
    el.hidden = false;
    window.clearTimeout(toast.t);
    toast.t = window.setTimeout(function () { el.hidden = true; }, isError ? 7000 : 3600);
  }

  /* ---------------------------------------------------------------- requests */
  var pending = 0;
  function track(p) {
    pending++; root.setAttribute('data-pending', String(pending));
    var done = function () { pending--; root.setAttribute('data-pending', String(pending)); };
    p.then(done, done);
    return p;
  }
  function token() { var t = root.querySelector('#staffwsToken input[name="__RequestVerificationToken"]'); return t ? t.value : ''; }
  var sessionOver = false;
  function sessionEnded() {
    if (sessionOver) { return; }
    sessionOver = true;
    toast('Your session has ended. Please sign in again.', true);
    window.setTimeout(function () { window.location.reload(); }, 1200);
  }
  function read(r) {
    if (r.status === 401 || (r.redirected && /loginhms/i.test(r.url || ''))) { sessionEnded(); throw new Error('session'); }
    if (r.status === 400) { throw new Error('Your security token has expired. Please reload the page and try again.'); }
    if (r.status === 429) { throw new Error('Too many requests. Please wait a moment and try again.'); }
    if (!r.ok) { throw new Error('Something went wrong. Please try again later.'); }
    if ((r.headers.get('content-type') || '').indexOf('json') === -1) { sessionEnded(); throw new Error('session'); }
    return r.json();
  }
  function offline(e) { if (e && e.name === 'TypeError') { throw new Error('The server could not be reached. Check the connection and try again.'); } throw e; }
  function getJson(url) {
    return track(fetch(url, { credentials: 'same-origin', headers: { 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest' } }).then(read, offline));
  }
  function postJson(url, payload) {
    return track(fetch(url, {
      method: 'POST', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest', 'RequestVerificationToken': token() },
      body: JSON.stringify(payload)
    }).then(read, offline));
  }
  function postForm(url, pairs) {
    var body = new URLSearchParams();
    pairs.forEach(function (p) { body.append(p[0], p[1]); });
    return track(fetch(url, {
      method: 'POST', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded;charset=UTF-8', 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest', 'RequestVerificationToken': token() },
      body: body.toString()
    }).then(read, offline));
  }
  function notSession(err) { return !(err && err.message === 'session'); }

  /* ---------------------------------------------------------------- the hotel's pages */
  function linkActs() { ALL_PAGES.forEach(function (p) { p.acts = ACTS[p.key] || []; }); }
  function setActions(pages) {
    var map = {};
    (pages || []).forEach(function (p) {
      var k = pageKey(p.category, p.menu);
      map[k] = (map[k] || []).concat((p.actions || []).map(function (a) {
        return { k: actKey(p.menuId, a.id), menuId: p.menuId, actionId: a.id, text: String(a.text || '') };
      }));
    });
    ACTS = map;
    linkActs();
  }
  var catalogLoad = null;
  function loadCatalog() {
    catalog.state = 'loading'; catalog.message = '';
    catalogLoad = getJson(URLS.catalog).then(function (d) {
      if (!d || !d.ok) { throw new Error((d && d.message) || 'The pages could not be loaded.'); }
      MODULES = []; ALL_PAGES = []; PAGE_BY_ID = {};
      (d.categories || []).forEach(function (c) {
        var m = { name: String(c.name || ''), pages: [] };
        (c.pages || []).forEach(function (p) {
          var id = String(p.pageName || '');
          if (!id || PAGE_BY_ID[id]) { return; }
          var page = { id: id, name: String(p.menu || p.pageName || ''), module: m.name, key: pageKey(p.category, p.menu), acts: [] };
          PAGE_BY_ID[id] = page; m.pages.push(page); ALL_PAGES.push(page);
        });
        if (m.pages.length) { MODULES.push(m); }
      });
      linkActs();
      COUNTS = d.countsKnown ? (d.counts || {}) : null;
      USERS.forEach(function (u) { if (!u.acc) { u.pages = COUNTS ? (COUNTS[u.uid] || 0) : null; } });
      catalog.state = 'ready';
    }).catch(function (err) {
      catalog.state = 'error'; catalog.message = notSession(err) ? err.message : '';
      throw err;
    });
    return catalogLoad;
  }

  /* ---------------------------------------------------------------- one user's pages and permissions */
  function loadAccess(u, force) {
    if (u.acc && !force) { return Promise.resolve(u.acc); }
    if (u.loading) { return u.loading; }
    u.accState = 'loading'; u.accMsg = '';
    var load = (catalogLoad || loadCatalog()).then(function () {
      // ws=1: answered from the database, never from the classic page's sample data (local runs)
      var pagesReq = getJson(URLS.userPages + '?ws=1&user=' + encodeURIComponent(u.user));
      var permReq = permsDenied || !u.uid ? Promise.resolve(null)
        : postForm(URLS.access, [['user', u.uid]]).catch(function (e) { if (!notSession(e)) { throw e; } return { ok: false, message: e.message }; });
      return Promise.all([pagesReq, permReq]);
    }).then(function (res) {
      var pg = res[0], pm = res[1];
      if (!pg || !pg.ok) { throw new Error((pg && pg.message) || 'The pages of this user could not be loaded.'); }
      var acc = { pages: {}, acts: {} };
      (pg.pages || []).forEach(function (name) { if (PAGE_BY_ID[name]) { acc.pages[name] = true; } });
      u.permMsg = '';
      if (pm) {
        if (pm.ok) {
          setActions(pm.pages);
          (pm.pages || []).forEach(function (p) { (p.actions || []).forEach(function (a) { if (a.on) { acc.acts[actKey(p.menuId, a.id)] = true; } }); });
        } else if (pm.denied) { permsDenied = pm.message || 'You do not have permission to change user permissions.'; }
        else { u.permMsg = pm.message || 'The permissions could not be loaded. Please try again.'; }
      }
      u.acc = acc; u.accState = ''; u.pages = countPages(acc); u.loading = null;
      return acc;
    }).catch(function (err) {                      // also what the step above throws for a refused read
      u.loading = null; u.accState = 'error'; u.accMsg = notSession(err) ? err.message : '';
      throw err;
    });
    u.loading = load;
    return load;
  }
  /* loads the selected user and repaints when it arrives (only if that user is still the one on screen) */
  function open(u, force) {
    if (!u) { return; }
    loadAccess(u, force).then(function () { if (state.id === u.id) { render(); } }, function () { if (state.id === u.id) { render(); } });
  }
  function permsOff(u) { return !!permsDenied || !!u.permMsg; }

  /* ---------------------------------------------------------------- the draft */
  function draft() {
    var u = cur();
    if (!state.draft || state.draft.id !== u.id) { state.draft = { id: u.id, acc: clone(u.acc) }; }
    return state.draft.acc;
  }
  function pageChanged(u, d, p) {
    var on = !!d.pages[p.id];
    if (on !== !!u.acc.pages[p.id]) { return true; }
    return on && !permsOff(u) && p.acts.some(function (a) { return !!d.acts[a.k] !== !!u.acc.acts[a.k]; });
  }
  function changeList() {
    var u = cur(), out = [];
    if (!u || !u.acc || !state.draft || state.draft.id !== u.id) { return out; }
    var d = state.draft.acc, off = permsOff(u);
    ALL_PAGES.forEach(function (p) {
      var was = !!u.acc.pages[p.id], now = !!d.pages[p.id];
      if (was !== now) { out.push({ kind: now ? 'add' : 'drop', text: 'Page: ' + (p.module || 'No Category') + ' \u203a ' + p.name, page: p.id }); }
      if (now && !off) {
        p.acts.forEach(function (a) {
          if (!!d.acts[a.k] !== !!u.acc.acts[a.k]) { out.push({ kind: d.acts[a.k] ? 'add' : 'drop', text: 'Permission: ' + p.name + ' \u203a ' + a.text, act: a.k }); }
        });
      }
    });
    return out;
  }
  function changes() { return changeList().length; }
  function dropDraft() { state.draft = null; state.review = false; if (state.view === 'changed') { state.view = 'all'; } }

  /* ---------------------------------------------------------------- the list */
  function renderList() {
    var on = USERS.filter(function (u) { return u.active; }).length;
    var counts = { all: USERS.length, active: on, inactive: USERS.length - on };
    $('staffwsFilters').innerHTML = [['all', 'All'], ['active', 'Active'], ['inactive', 'Inactive']].map(function (f) {
      return '<button type="button" data-filter="' + f[0] + '" aria-pressed="' + (state.filter === f[0]) + '" class="' + (state.filter === f[0] ? 'is-active' : '') + '">' + f[1] + '<b>' + counts[f[0]] + '</b></button>';
    }).join('');
    var roles = USERS.map(function (u) { return u.role; }).filter(function (r, i, a) { return r && a.indexOf(r) === i; }).sort(function (a, b) { return a.localeCompare(b); });
    if (state.role && roles.indexOf(state.role) === -1) { state.role = ''; }
    $('staffwsRoleFilter').innerHTML = '<option value="">All roles</option>' + roles.map(function (r) {
      return '<option value="' + esc(r) + '"' + (state.role === r ? ' selected' : '') + '>' + esc(r) + '</option>';
    }).join('');
    var q = norm(state.q);
    var rows = USERS.filter(function (u) {
      if (state.role && u.role !== state.role) { return false; }
      if (state.filter === 'active' && !u.active) { return false; }
      if (state.filter === 'inactive' && u.active) { return false; }
      return !q || (u.full + ' ' + u.user + ' ' + u.mail + ' ' + u.role).toLowerCase().indexOf(q) !== -1;
    });
    $('staffwsCount').textContent = rows.length;
    rows.sort(function (a, b) { return (state.group ? a.role.localeCompare(b.role) : 0) || a.name.localeCompare(b.name) || a.user.localeCompare(b.user); });
    var lastRole = null;
    $('staffwsList').innerHTML = rows.length ? rows.map(function (u) {
      var headRow = '';
      if (state.group && u.role !== lastRole) { lastRole = u.role; headRow = '<p class="staffws-rolehead">' + esc(u.role || 'No role') + '</p>'; }
      return headRow + '<div class="staffws-userrow"><button type="button" class="staffws-user' + (u.id === state.id ? ' is-active' : '') + '" data-user="' + esc(u.id) + '"' + (u.id === state.id ? ' aria-current="true"' : '') + '>' +
        '<span class="staffws-dot' + (u.active ? '' : ' is-off') + '" title="' + (u.active ? 'Active' : 'Inactive') + '"></span>' +
        '<span><span class="staffws-user-name">' + esc(u.name) + (u.you ? ' <span class="staffws-you">you</span>' : '') + '</span><span class="staffws-user-meta">' + esc(u.user) + ' \u00b7 ' + esc(u.role) + '</span></span>' +
        '<span class="staffws-user-pages">' + pagesText(pagesOf(u)) + '</span></button>' +
        (CAN_EDIT ? '<button type="button" class="staffws-rowedit" data-editrow="' + esc(u.id) + '" title="Edit ' + esc(u.name) + '" aria-label="Edit ' + esc(u.name) + ' (' + esc(u.user) + ')">' + ic('edit') + '</button>' : '') + '</div>';
    }).join('') : '<p class="staffws-note">' + (USERS.length ? 'No user matches.' : 'No staff user yet. Press Add user to create the first one.') + '</p>';
  }

  /* ---------------------------------------------------------------- the selected user */
  function head(u) {
    var n = pagesOf(u), badge = u.acc && catalog.state === 'ready' ? countPages(state.draft && state.draft.id === u.id ? state.draft.acc : u.acc) : n;
    return '<div class="staffws-card staffws-head"><div class="staffws-hhead"><span class="staffws-avatar">' + esc(initials(u)) + '</span>' +
      '<div class="staffws-hwho"><h2 class="staffws-hname">' + esc(u.name) + '</h2><p class="staffws-hsub">' + esc(u.user) + ' \u00b7 ' + esc(u.mail) + '</p></div>' +
      '<span class="staffws-chip' + (u.active ? '' : ' is-off') + '"><i class="staffws-dot' + (u.active ? '' : ' is-off') + '"></i>' + (u.active ? 'Active' : 'Inactive') + '</span>' +
      '<dl class="staffws-hmeta"><div><dt>Role</dt><dd>' + esc(u.role) + '</dd></div><div><dt>Pages</dt><dd>' + (n === null ? '\u2014' : n + (catalog.state === 'ready' ? ' of ' + ALL_PAGES.length : '')) + '</dd></div></dl></div>' +
      '<nav class="staffws-tabs" role="tablist" aria-label="User">' +
      '<button type="button" role="tab" id="staffwsTab-details" aria-selected="' + (state.tab === 'details') + '" class="staffws-tab' + (state.tab === 'details' ? ' is-active' : '') + '" data-tab="details">' + ic('info') + 'Details</button>' +
      '<button type="button" role="tab" id="staffwsTab-access" aria-selected="' + (state.tab === 'access') + '" class="staffws-tab' + (state.tab === 'access' ? ' is-active' : '') + '" data-tab="access">' + ic('lock') + 'Pages &amp; Permissions' + (badge === null ? '' : '<b>' + badge + '</b>') + '</button></nav></div>';
  }
  function loadingCard(u) {
    if (catalog.state === 'error') {
      return '<div class="staffws-card staffws-box"><p class="staffws-warn is-error" role="alert">' + ic('warn') + '<span>' + esc(catalog.message || 'The pages could not be loaded.') + '</span></p><button type="button" class="staffws-btn" data-do="retry">Try again</button></div>';
    }
    if (u.accState === 'error') {
      return '<div class="staffws-card staffws-box"><p class="staffws-warn is-error" role="alert">' + ic('warn') + '<span>' + esc(u.accMsg || 'The pages of this user could not be loaded.') + '</span></p><button type="button" class="staffws-btn" data-do="retry">Try again</button></div>';
    }
    return '<div class="staffws-card staffws-box"><p class="staffws-note"><span class="staffws-spin" aria-hidden="true"></span>Loading pages and permissions\u2026</p></div>';
  }
  function details(u) {
    var ready = !!u.acc && catalog.state === 'ready';
    var pct = function (a, b) { return b ? Math.round(a * 100 / b) : 0; };
    var glance, canOpen = '';
    if (ready) {
      var pages = countPages(u.acc), acts = 0, actsOn = 0, off = permsOff(u);
      ALL_PAGES.forEach(function (p) { if (u.acc.pages[p.id]) { p.acts.forEach(function (a) { acts++; if (u.acc.acts[a.k]) { actsOn++; } }); } });
      glance = '<div class="staffws-sum"><div class="staffws-sumrow"><span>Pages</span><div class="staffws-bar"><i style="width:' + pct(pages, ALL_PAGES.length) + '%"></i></div><b>' + pages + ' of ' + ALL_PAGES.length + '</b></div>' +
        (off ? '' : '<div class="staffws-sumrow"><span>Permissions</span><div class="staffws-bar"><i style="width:' + pct(actsOn, acts) + '%"></i></div><b>' + actsOn + ' of ' + acts + '</b></div>') + '</div>' +
        '<p class="staffws-hint">' + (off ? esc(permsDenied || u.permMsg) : pages ? 'Permissions are counted on the pages this user has.' : 'This user has no page yet, so they cannot open anything. Give pages on the next tab.') + '</p>';
      if (pages) {
        canOpen = '<div class="staffws-card staffws-box staffws-gap"><h3>What ' + esc(u.name) + ' can open' + (off ? '' : '<span>number = permissions allowed on that page</span>') + '</h3><div class="staffws-canopen">' +
          MODULES.filter(function (m) { return m.pages.some(function (p) { return u.acc.pages[p.id]; }); }).map(function (m) {
            return '<div class="staffws-canrow"><span>' + esc(m.name || 'No Category') + '</span><div class="staffws-pills">' + m.pages.filter(function (p) { return u.acc.pages[p.id]; }).map(function (p) {
              var on = p.acts.filter(function (a) { return u.acc.acts[a.k]; }).length;
              return '<span class="staffws-pill">' + esc(p.name) + (p.acts.length && !off ? ' <b>' + on + '/' + p.acts.length + '</b>' : '') + '</span>';
            }).join('') + '</div></div>';
          }).join('') + '</div></div>';
      }
    } else if (catalog.state === 'error' || u.accState === 'error') {
      glance = '<p class="staffws-hint">' + esc(catalog.message || u.accMsg || 'The pages could not be loaded.') + '</p><button type="button" class="staffws-btn is-small" data-do="retry">Try again</button>';
    } else {
      glance = '<p class="staffws-hint"><span class="staffws-spin" aria-hidden="true"></span>Loading\u2026</p>';
    }
    return (u.dup ? '<p class="staffws-warn">' + ic('info') + '<span>Another user has the same full name (<b>' + esc(u.name) + '</b>). Check the username before changing access.</span></p>' : '') +
      '<div class="staffws-grid2"><div class="staffws-card staffws-box"><h3>Account</h3><dl class="staffws-dl">' +
      '<dt>Full name</dt><dd>' + (u.full ? esc(u.full) : '\u2014') + '</dd><dt>Username</dt><dd>' + esc(u.user) + '</dd><dt>Email / phone</dt><dd>' + esc(u.mail) + '</dd><dt>Role</dt><dd>' + esc(u.role) + '</dd>' +
      '<dt>Status</dt><dd>' + (u.active ? 'Active' : 'Inactive') + '</dd><dt>Created</dt><dd>' + esc(u.created) + '</dd><dt>Created by</dt><dd>' + (u.by ? esc(u.by) : '\u2014') + '</dd></dl></div>' +
      '<div class="staffws-card staffws-box"><h3>Access at a glance<button type="button" class="staffws-link" data-tab="access">Open Pages &amp; Permissions</button></h3>' + glance + '</div></div>' + canOpen +
      '<div class="staffws-card staffws-actions">' +
      (CAN_EDIT ? '<button type="button" class="staffws-btn is-primary" data-do="edit">' + ic('edit') + 'Edit user</button>' : '') +
      '<button type="button" class="staffws-btn" data-tab="access">' + ic('lock') + 'Pages and permissions</button>' +
      (u.you || !CAN_EDIT ? '' : '<button type="button" class="staffws-btn" data-do="status"' + (state.busy === 'status' ? ' disabled' : '') + '>' + ic(u.active ? 'ban' : 'check') + (u.active ? 'Make inactive' : 'Make active') + '</button>') +
      (u.you ? '<span class="staffws-why staffws-push">Your own account cannot be deleted.</span>' : '') +
      '<button type="button" class="staffws-btn is-danger' + (u.you ? '' : ' staffws-push') + '" data-do="delete"' + (u.you ? ' disabled' : '') + '>' + ic('trash') + 'Delete user</button></div>';
  }

  /* ---------------------------------------------------------------- add / edit popup */
  /* on the Role label's own line: the home page of the chosen role (click = change it) and New role,
     so nothing hangs under the Role box and it stays level with the box beside it */
  function roleLabel(selected, id) {
    var home = selected ? homeLabel(selected) : '';
    return '<div class="staffws-labelrow"><label for="' + id + '">Role <i>*</i></label><span class="staffws-roletools">' +
      (selected ? '<button type="button" class="staffws-link staffws-homelink" data-rolebox="edit" title="Change the home page of ' + esc(selected) + ' users" aria-label="Opens on ' + esc(home || 'no home page yet') + '. Change the home page of ' + esc(selected) + ' users"><span>Opens on <b>' + esc(home || 'no home page yet') + '</b></span>' + ic('edit') + '</button>' : '') +
      '<button type="button" class="staffws-link" data-rolebox="add">' + ic('plus') + 'New role</button></span></div>';
  }
  function roleRow(selected, id, scope) {
    return '<div class="staffws-inwrap">' + ic('shield') + '<select class="staffws-select" id="' + id + '" data-f="role" data-scope="' + scope + '"><option value="">Select a role</option>' +
      ROLES.map(function (r) { return '<option value="' + esc(r) + '"' + (selected === r ? ' selected' : '') + '>' + esc(r) + '</option>'; }).join('') +
      (selected && ROLES.indexOf(selected) === -1 ? '<option value="' + esc(selected) + '" selected>' + esc(selected) + '</option>' : '') + '</select></div>' +
      '<p class="staffws-msg" data-msg="role"></p>';
  }
  function field(scope, key, label, value, icon, extra, locked) {
    var id = 'staffws_' + scope + '_' + key;
    return '<div class="staffws-field"' + (locked ? '' : ' data-field="' + key + '"') + '><label for="' + id + '">' + label + (locked ? '' : ' <i>*</i>') + '</label><div class="staffws-inwrap">' + ic(icon) +
      '<input class="staffws-input" id="' + id + '" data-f="' + key + '" data-scope="' + scope + '" value="' + esc(value) + '" ' + extra + (locked ? ' disabled title="Set when the user was created"' : '') + '>' +
      (locked ? '<span class="staffws-lockmark">' + ic('lock') + '</span>' : '') + '</div>' + (locked ? '' : '<p class="staffws-msg" data-msg="' + key + '"></p>') + '</div>';
  }
  function pwField(scope, key, label, value, hint, optional) {
    var shown = !!state.show[scope], id = 'staffws_' + scope + '_' + key;
    return '<div class="staffws-field" data-field="' + key + '"><label for="' + id + '">' + label + (optional ? '' : ' <i>*</i>') + '</label><div class="staffws-inwrap staffws-pw">' + ic('key') +
      '<input class="staffws-input" id="' + id + '" data-f="' + key + '" data-scope="' + scope + '" type="' + (shown ? 'text' : 'password') + '" maxlength="' + PASS_MAX + '" autocomplete="new-password" value="' + esc(value) + '" placeholder="' + hint + '">' +
      '<button type="button" class="staffws-eye" data-eye="' + scope + '" aria-pressed="' + shown + '" aria-label="' + (shown ? 'Hide' : 'Show') + ' passwords" title="' + (shown ? 'Hide' : 'Show') + ' passwords">' + ic(shown ? 'eyeoff' : 'eye') + '</button></div>' +
      '<p class="staffws-caps" data-caps="' + key + '" hidden>' + ic('warn') + 'Caps Lock is on</p><p class="staffws-msg" data-msg="' + key + '"></p></div>';
  }
  function pwBlock(scope, f, first, optional) {
    return pwField(scope, 'pass', first, f.pass, optional ? 'Empty = keep the current one' : '8 to ' + PASS_MAX + ' characters', optional) + pwField(scope, 'conf', 'Confirm password', f.conf, 'Type it again', optional) +
      '<ul class="staffws-checks" data-checks="' + scope + '"><li data-c="len">' + ic('check') + '8 to ' + PASS_MAX + ' characters</li><li data-c="match">' + ic('check') + 'Both passwords match</li></ul>';
  }
  /* the same checks the server makes, so a wrong field is shown before anything is sent */
  function errors(scope) {
    var f = scope === 'create' ? state.form : state.edit, role = scope === 'create' ? state.newRole : f.role, e = {};
    if (scope === 'create') {
      if (!f.name.trim()) { e.name = 'Enter the full name.'; }
      if (!f.user.trim()) { e.user = 'Enter a username.'; }
      else if (USERS.some(function (x) { return norm(x.user) === norm(f.user); })) { e.user = 'This username is already in use.'; }
      if (!f.mail.trim()) { e.mail = 'Enter an email or a phone number.'; }
    }
    var needPass = true;
    if (scope === 'edit') {
      /* Edit user: full name and email / phone can be changed. A value that was there cannot be emptied. */
      var u = cur() || {};
      if (!f.name.trim() && u.full) { e.name = 'Enter the full name.'; }
      if (!f.mail.trim() && u.mail) { e.mail = 'Enter an email or a phone number.'; }
      /* a new password is only needed to set a new password or a new role (the Update rule of the page) */
      needPass = !!(f.pass || f.conf) || (!!role && role !== u.role);
    }
    if (!role) { e.role = 'Choose a role.'; }
    if (needPass) {
      if (!f.pass) { e.pass = scope === 'edit' && !f.conf ? 'Enter a new password to change the role.' : 'Enter a password.'; }
      else if (f.pass.length < 8) { e.pass = 'Password must be at least 8 characters long.'; }
      else if (f.pass.length > PASS_MAX) { e.pass = 'Password can be at most ' + PASS_MAX + ' characters.'; }
      if (!f.conf) { e.conf = 'Type the password again.'; } else if (f.conf !== f.pass) { e.conf = 'The two passwords are not the same.'; }
    }
    return e;
  }
  /* the live parts of a form: messages (after the first try), the two password checks */
  function paint(scope) {
    var box = root.querySelector('[data-form="' + scope + '"]');
    if (!box) { return; }
    var f = scope === 'create' ? state.form : state.edit, e = errors(scope), tried = scope === 'create' ? state.tried : f.tried, srv = state.serverErr;
    Array.prototype.forEach.call(box.querySelectorAll('[data-field]'), function (el) {
      var k = el.getAttribute('data-field'), msg = el.querySelector('[data-msg]'), text = tried && e[k] ? e[k] : '';
      if (!text && srv && srv.field === k) { text = srv.message; }
      msg.className = 'staffws-msg';
      el.classList.toggle('is-bad', !!text);
      if (!text && k === 'name' && f.name.trim() && USERS.some(function (x) { return norm(x.full) === norm(f.name) && (scope === 'create' || x.id !== state.id); })) {
        text = 'Another user already has this name. Allowed, but the list will show two.'; msg.className = 'staffws-msg is-note';
      }
      msg.textContent = text;
      var input = el.querySelector('.staffws-input, .staffws-select');
      if (input) { if (el.classList.contains('is-bad')) { input.setAttribute('aria-invalid', 'true'); } else { input.removeAttribute('aria-invalid'); } }
    });
    var ck = { len: f.pass.length >= 8 && f.pass.length <= PASS_MAX, match: !!f.pass && f.pass === f.conf };
    Array.prototype.forEach.call(box.querySelectorAll('[data-c]'), function (li) { li.className = ck[li.getAttribute('data-c')] ? 'is-ok' : ''; });
    var line = box.querySelector('[data-dlgstatus]');
    if (line) {
      var general = srv && !srv.field ? srv.message : '';
      line.className = 'staffws-dlgstatus' + (state.busy ? ' is-wait' : general ? ' is-error' : '');
      line.innerHTML = state.busy ? '<span class="staffws-spin" aria-hidden="true"></span>' + esc(state.busy) : general ? esc(general) : line.getAttribute('data-idle');
    }
  }
  /* Add a role or change a role's home page: a small popup ON TOP of the user popup, which is blurred
     behind it and cannot be clicked. Saved through the same /hmssignup/AddRole and /EditRole. */
  function rolePop() {
    if (!state.roleBox) { return ''; }
    var rf = state.roleForm, add = state.roleBox === 'add', dis = rf.busy ? ' disabled' : '';
    return '<div class="staffws-scrim is-blur"></div><div class="staffws-rolepop" role="dialog" aria-modal="true" aria-labelledby="staffwsRoleTitle" data-form="role">' +
      '<div class="staffws-dialog-head"><span class="staffws-tile">' + ic(add ? 'plus' : 'home') + '</span><div><h2 id="staffwsRoleTitle">' + (add ? 'New role' : 'Change home page') + '</h2><p>' + (add ? 'Role name and the first page after sign-in' : 'First page after sign-in for ' + esc(rf.role) + ' users') + '</p></div>' +
      '<button type="button" class="staffws-x" data-close="role" aria-label="Close"' + dis + '>' + ic('x') + '</button></div>' +
      '<div class="staffws-dialog-body"><div class="staffws-fields">' +
      (add ? '<div class="staffws-field' + (rf.err ? ' is-bad' : '') + '"><label for="staffwsRoleName">Role name <i>*</i></label><div class="staffws-inwrap">' + ic('shield') + '<input class="staffws-input" id="staffwsRoleName" maxlength="' + LIMITS.role + '" value="' + esc(rf.role) + '" placeholder="e.g. Night Auditor" autocomplete="off"></div><p class="staffws-msg">' + esc(rf.err || '') + '</p></div>'
           : '<div class="staffws-field"><label for="staffwsRoleFixed">Role</label><div class="staffws-inwrap">' + ic('shield') + '<input class="staffws-input" id="staffwsRoleFixed" value="' + esc(rf.role) + '" disabled><span class="staffws-lockmark">' + ic('lock') + '</span></div></div>') +
      '<div class="staffws-field' + (rf.errHome ? ' is-bad' : '') + '"><label for="staffwsRoleHome">Home page <i>*</i></label><div class="staffws-inwrap">' + ic('home') + '<select class="staffws-select" id="staffwsRoleHome"><option value="">Select a page</option>' +
      HOMEPAGES.map(function (p) { return '<option value="' + esc(p.pageName) + '"' + (rf.home === p.pageName ? ' selected' : '') + '>' + esc(p.menu) + '</option>'; }).join('') + '</select></div><p class="staffws-msg">' + esc(rf.errHome || '') + '</p></div></div></div>' +
      '<div class="staffws-dialog-foot"><span class="staffws-dlgstatus' + (rf.busy ? ' is-wait' : '') + '">' + (rf.busy ? '<span class="staffws-spin" aria-hidden="true"></span>Saving\u2026' : '<i>*</i> required') + '</span>' +
      '<button type="button" class="staffws-btn" data-close="role"' + dis + '>Cancel</button><button type="button" class="staffws-btn is-primary" data-do="rolesave"' + dis + '>' + ic('save') + (add ? 'Add role' : 'Save home page') + '</button></div></div>';
  }
  /* ONE popup for both: Add user and Edit user have the same fields in the same places */
  function userDialog(kind) {
    var add = kind === 'create', u = cur(), f = add ? state.form : state.edit, role = add ? state.newRole : f.role, busy = !!state.busy;
    var roleId = add ? 'staffwsNewRole' : 'staffwsEditRole';
    var idle = '<i>*</i> required' + (add ? '' : '. Leave the password empty to keep the current one.');
    return '<div class="staffws-scrim"></div><div class="staffws-dialog" role="dialog" aria-modal="true" aria-labelledby="staffwsDlgTitle" data-form="' + kind + '">' +
      '<div class="staffws-dialog-head"><span class="staffws-tile">' + (add ? ic('plus') : esc(initials(u))) + '</span><div><h2 id="staffwsDlgTitle">' + (add ? 'Add user' : 'Edit user') + '</h2><p>' + (add ? 'New staff login. Pages and permissions are given after it is created.' : esc(u.name) + ' \u00b7 name, email, role and password') + '</p></div>' +
      '<button type="button" class="staffws-x" data-close="' + (add ? 'add' : 'edit') + '" aria-label="Close">' + ic('x') + '</button></div>' +
      '<div class="staffws-dialog-body"><div class="staffws-fields">' +
        (add ? field(kind, 'name', 'Full name', f.name, 'user', 'maxlength="' + LIMITS.name + '" placeholder="Enter full name" autocomplete="off"') +
               field(kind, 'user', 'Username', f.user, 'at', 'maxlength="' + LIMITS.user + '" placeholder="Enter username" autocomplete="off" autocapitalize="none" spellcheck="false"') +
               field(kind, 'mail', 'Email / phone', f.mail, 'mail', 'maxlength="' + LIMITS.mail + '" placeholder="Enter email or phone" autocomplete="off"')
             /* Edit user: full name and email / phone can be changed; the username never changes */
             : field(kind, 'name', 'Full name', f.name, 'user', 'maxlength="' + LIMITS.name + '" placeholder="Enter full name" autocomplete="off"') +
               field(kind, 'user', 'Username', u.user, 'at', '', true) +
               field(kind, 'mail', 'Email / phone', f.mail, 'mail', 'maxlength="' + LIMITS.mail + '" placeholder="Enter email or phone" autocomplete="off"')) +
        '<div class="staffws-field" data-field="role">' + roleLabel(role, roleId) + roleRow(role, roleId, kind) + '</div>' +
        '<div class="staffws-sep"></div>' +
        pwBlock(kind, f, add ? 'Password' : 'New password', !add) +
        /* Status is on Edit user only: a new user is created active, and gets pages and permissions next */
        (add ? '' : '<div class="staffws-sep"></div><div class="staffws-field"><label id="staffwsStatusLbl">Status</label>' +
          (u.you ? '<div class="staffws-status is-locked" role="group" aria-labelledby="staffwsStatusLbl"><button type="button" class="is-on" data-status="1" aria-pressed="true" disabled>Active</button><button type="button" data-status="0" aria-pressed="false" disabled>Inactive</button></div><p class="staffws-statusnote">Your own account stays active.</p>'
            : '<div class="staffws-status" role="group" aria-labelledby="staffwsStatusLbl"><button type="button" data-status="1" aria-pressed="' + (f.active ? 'true' : 'false') + '" class="' + (f.active ? 'is-on' : '') + '">Active</button><button type="button" data-status="0" aria-pressed="' + (f.active ? 'false' : 'true') + '" class="' + (f.active ? '' : 'is-on') + '">Inactive</button></div><p class="staffws-statusnote">' + (f.active ? 'Can sign in.' : 'Cannot sign in. Pages and permissions are kept.') + '</p>') + '</div>') +
      '</div></div>' +
      '<div class="staffws-dialog-foot"><span class="staffws-dlgstatus" data-dlgstatus data-idle="' + esc(idle) + '" role="status">' + idle + '</span>' +
      '<button type="button" class="staffws-btn" data-close="' + (add ? 'add' : 'edit') + '"' + (busy ? ' disabled' : '') + '>Cancel</button>' +
      '<button type="button" class="staffws-btn is-primary" data-do="' + (add ? 'create' : 'update') + '"' + (busy ? ' disabled' : '') + '>' + ic(add ? 'plus' : 'save') + (add ? 'Create user' : 'Update user') + '</button></div></div>';
  }

  /* ---------------------------------------------------------------- Pages & Permissions */
  function accessTab(u) {
    if (!u.acc || catalog.state !== 'ready') { return loadingCard(u); }
    if (!ALL_PAGES.length) { return '<div class="staffws-card staffws-box"><p class="staffws-note">This hotel has no page to give yet.</p></div>'; }
    var locked = !u.active, off = permsOff(u), dis = locked || state.saving ? ' disabled' : '';
    var d = draft(), q = norm(state.pq), total = countPages(d), list = changeList(), n = list.length;
    var lockNote = locked ? '<p class="staffws-warn">' + ic('info') + '<span><b>' + esc(u.name) + ' is inactive.</b> Pages and permissions can be changed once the user is active again.' +
      (CAN_EDIT && !u.you ? ' <button type="button" class="staffws-link" data-do="status">Make active</button>' : '') + '</span></p>' : '';
    var others = USERS.filter(function (x) { return x.id !== u.id; }).sort(function (a, b) { return a.name.localeCompare(b.name); });
    var mods = [{ name: 'All modules', pages: ALL_PAGES, index: -1 }].concat(MODULES.map(function (m, i) { return { name: m.name || 'No Category', pages: m.pages, index: i }; }));
    var modHtml = mods.map(function (m) {
      var on = m.pages.filter(function (p) { return d.pages[p.id]; }).length;
      return '<button type="button" class="staffws-mod' + (state.mod === m.index ? ' is-active' : '') + '" data-mod="' + m.index + '" aria-pressed="' + (state.mod === m.index) + '"><span class="staffws-mod-top"><span>' + esc(m.name) + '</span><span>' + on + ' of ' + m.pages.length + '</span></span><span class="staffws-bar"><i style="width:' + (m.pages.length ? on * 100 / m.pages.length : 0) + '%"></i></span></button>';
    }).join('');
    var body = MODULES.map(function (m, mi) {
      if (state.mod !== -1 && state.mod !== mi) { return ''; }
      var lines = m.pages.filter(function (p) {
        var on = !!d.pages[p.id];
        if (state.view === 'on' && !on) { return false; }
        if (state.view === 'off' && on) { return false; }
        if (state.view === 'changed' && !pageChanged(u, d, p)) { return false; }
        return !q || (p.name + ' ' + m.name + ' ' + (off ? '' : p.acts.map(function (a) { return a.text; }).join(' '))).toLowerCase().indexOf(q) !== -1;
      }).map(function (p) {
        var on = !!d.pages[p.id], acts = off ? [] : p.acts, actsOn = acts.filter(function (a) { return d.acts[a.k]; }).length;
        return '<div class="staffws-pageline' + (on ? '' : ' is-off') + '"><div class="staffws-pagerow"><label class="staffws-switch"><input type="checkbox" data-page="' + esc(p.id) + '"' + (on ? ' checked' : '') + dis + ' aria-label="' + esc(p.name) + '"><span></span></label>' +
          '<span class="staffws-pname">' + esc(p.name) + '</span>' + (pageChanged(u, d, p) ? '<span class="staffws-changed">changed</span>' : '') +
          '<span class="staffws-pcount">' + (off ? '' : !acts.length ? 'no permissions on this page' : on ? actsOn + ' of ' + plural(acts.length, 'permission') : plural(acts.length, 'permission')) + '</span></div>' +
          (on && acts.length ? '<div class="staffws-acts">' + acts.map(function (a) { return '<label class="staffws-act"><input type="checkbox" data-act="' + esc(a.k) + '"' + (d.acts[a.k] ? ' checked' : '') + dis + '>' + esc(a.text) + '</label>'; }).join('') +
            (locked ? '' : '<button type="button" class="staffws-bulk ' + (actsOn === acts.length ? 'is-remove' : 'is-allow') + '" data-allacts="' + esc(p.id) + '"' + dis + '>' + ic(actsOn === acts.length ? 'x' : 'check') + (actsOn === acts.length ? 'Remove all' : 'Allow all') + '</button>') + '</div>' : '') + '</div>';
      }).join('');
      if (!lines) { return ''; }
      var on = m.pages.filter(function (p) { return d.pages[p.id]; }).length;
      var shut = !!state.closed[mi] && !q && state.view !== 'changed';
      return '<div class="staffws-group' + (shut ? ' is-closed' : '') + '" data-toggle="' + mi + '">' +
        '<button type="button" class="staffws-grouptoggle" data-toggle="' + mi + '" aria-expanded="' + (!shut) + '"><svg class="staffws-ic staffws-caret" aria-hidden="true"><use href="#staffws-i-down"></use></svg>' + esc(m.name || 'No Category') + '</button><span>' + on + ' of ' + plural(m.pages.length, 'page') + '</span>' +
        (locked ? '' : '<button type="button" class="staffws-bulk is-allow" data-modall="' + mi + '"' + dis + '>' + ic('check') + 'Allow all</button><button type="button" class="staffws-bulk is-remove" data-modnone="' + mi + '"' + dis + '>' + ic('x') + 'Remove all</button>') + '</div>' + (shut ? '' : lines);
    }).join('');
    var anyPage = total > 0, anyAct = !off && ALL_PAGES.some(function (p) { return d.pages[p.id] && p.acts.some(function (a) { return d.acts[a.k]; }); });
    var anyClosed = Object.keys(state.closed).length > 0;
    var steps = '<div class="staffws-steps">' + (locked ? '<span>What this user had when it was made inactive</span>' :
        '<span class="' + (anyPage ? 'is-done' : '') + '"><b>1</b>Switch a page on</span>' + (off ? '' : '<span class="' + (anyAct ? 'is-done' : '') + '"><b>2</b>Tick what they may do on it</span>') + '<span class="' + (!n && anyPage ? 'is-done' : '') + '"><b>' + (off ? 2 : 3) + '</b>Save access</span>') +
      (locked ? '' : '<button type="button" class="staffws-link staffws-push" data-do="allpages"' + dis + '>Select all pages</button>') + '<button type="button" class="staffws-link' + (locked ? ' staffws-push' : '') + '" data-do="' + (anyClosed ? 'expand' : 'collapse') + '">' + (anyClosed ? 'Expand all' : 'Collapse all') + '</button></div>' +
      '<p class="staffws-why staffws-rule">' + (off ? 'Saving replaces this user\u2019s pages with the pages switched on here.' : 'Only the permissions this property is itself allowed are listed. Saving replaces this user\u2019s pages with the pages switched on here.') + '</p>' +
      (off ? '<p class="staffws-warn">' + ic('info') + '<span>' + esc(permsDenied || u.permMsg) + (permsDenied ? '' : ' <button type="button" class="staffws-link" data-do="retry">Try again</button>') + ' Pages can still be given.</span></p>' : '');
    var also = others.filter(function (x) { return x.active; }), roleMates = also.filter(function (x) { return x.role === u.role; });
    return lockNote + steps + '<div class="staffws-card staffws-tools"><div class="staffws-progress"><b>' + total + ' of ' + ALL_PAGES.length + '</b> pages<div class="staffws-bar"><i style="width:' + (total * 100 / ALL_PAGES.length) + '%"></i></div></div>' +
      '<label class="staffws-search">' + ic('search') + '<input class="staffws-input" type="search" id="staffwsPageSearch" placeholder="' + (off ? 'Search page' : 'Search page or permission') + '" value="' + esc(state.pq) + '" autocomplete="off" aria-label="Search pages"></label>' +
      '<div class="staffws-seg staffws-views">' + [['all', 'All'], ['on', 'Allowed'], ['off', 'Not allowed'], ['changed', 'Changed']].map(function (v) {
        return '<button type="button" data-view="' + v[0] + '" aria-pressed="' + (state.view === v[0]) + '" class="' + (state.view === v[0] ? 'is-active' : '') + '">' + v[1] + (v[0] === 'changed' ? '<b>' + n + '</b>' : '') + '</button>';
      }).join('') + '</div>' +
      (locked ? '' : '<select class="staffws-select" id="staffwsCopy" aria-label="Copy access from another user"' + dis + '><option value="">Copy access from\u2026</option>' + others.map(function (x) { return '<option value="' + esc(x.id) + '">' + esc(x.name) + ' (' + esc(x.role) + ')</option>'; }).join('') + '</select>') + '</div>' +
      '<div class="staffws-accgrid"><div class="staffws-card staffws-mods" id="staffwsMods">' + modHtml + '</div><div class="staffws-card staffws-pages">' + (body || '<p class="staffws-note">Nothing matches.</p>') + '</div></div>' +
      (state.review && n ? '<div class="staffws-card staffws-review"><h3>Review before saving<button type="button" class="staffws-link" data-do="review">Hide</button></h3><ul id="staffwsReview">' + list.map(function (c) {
        return '<li><span class="staffws-tag is-' + c.kind + '">' + (c.kind === 'add' ? 'GIVE' : 'REMOVE') + '</span><span>' + esc(c.text) + '</span><button type="button" class="staffws-link staffws-push" data-undo="' + esc(c.page ? 'p:' + c.page : 'a:' + c.act) + '"' + dis + '>Undo</button></li>';
      }).join('') + '</ul></div>' : '') +
      (locked ? '' : '<div class="staffws-card staffws-savebar"><span>' + (state.saving ? '<span class="staffws-spin" aria-hidden="true"></span>Saving access for ' + esc(u.name) + '\u2026' : n ? plural(n, 'unsaved change') + ' for ' + esc(u.name) + '.' : 'No unsaved changes. Switch a page on, tick its permissions, then save.') + '</span>' +
      '<button type="button" class="staffws-btn" data-do="review"' + (n && !state.saving ? '' : ' disabled') + '>' + (state.review ? 'Hide review' : n ? 'Review ' + plural(n, 'change') : 'Review changes') + '</button>' +
      '<button type="button" class="staffws-btn" data-do="discard"' + (n && !state.saving ? '' : ' disabled') + '>Discard</button>' +
      '<select class="staffws-select" id="staffwsAlso" aria-label="Also apply to"' + dis + '><option value="">Also apply to: no other user</option>' + also.map(function (x) { return '<option value="' + esc(x.id) + '"' + (state.also === x.id ? ' selected' : '') + '>Also apply to: ' + esc(x.name) + '</option>'; }).join('') +
      (roleMates.length ? '<option value="role"' + (state.also === 'role' ? ' selected' : '') + '>Also apply to: every ' + esc(u.role) + ' (' + roleMates.length + ')</option>' : '') + '</select>' +
      '<button type="button" class="staffws-btn is-primary" data-do="save"' + ((n || state.also) && !state.saving ? '' : ' disabled') + '>' + ic('save') + 'Save access</button></div>');
  }

  /* ---------------------------------------------------------------- render */
  function focusMark() {
    var a = document.activeElement;
    if (!a || !root.contains(a) || a === document.body) { return null; }
    if (a.id) { return { id: a.id, pos: a.setSelectionRange && a.type !== 'select-one' && typeof a.value === 'string' && /^(text|search|password)$/.test(a.type) ? a.selectionStart : -1 }; }
    var names = ['data-page', 'data-act', 'data-mod', 'data-view', 'data-allacts', 'data-modall', 'data-modnone', 'data-undo', 'data-status', 'data-eye', 'data-rolebox', 'data-tab', 'data-do', 'data-toggle'];
    for (var i = 0; i < names.length; i++) { if (a.hasAttribute(names[i])) { return { attr: names[i], value: a.getAttribute(names[i]), tag: a.tagName }; } }
    return null;
  }
  function refocus(mark) {
    if (!mark) { return; }
    var el = null;
    if (mark.id) { el = $(mark.id); }
    else {
      var all = $('staffwsMain').querySelectorAll('[' + mark.attr + ']');
      for (var i = 0; i < all.length; i++) { if (all[i].getAttribute(mark.attr) === mark.value && all[i].tagName === mark.tag) { el = all[i]; break; } }
    }
    if (!el || el.disabled) { return; }
    try { el.focus({ preventScroll: true }); if (mark.pos >= 0 && el.setSelectionRange) { el.setSelectionRange(mark.pos, mark.pos); } } catch (x) { /* not a text box */ }
  }
  function render() {
    renderList();
    var main = $('staffwsMain'), u = cur(), mark = focusMark();
    var keep = {};
    ['.staffws-dialog-body', '#staffwsMods', '#staffwsReview'].forEach(function (sel) { var el = main.querySelector(sel); if (el) { keep[sel] = el.scrollTop; } });
    $('staffwsAdd').setAttribute('aria-pressed', state.mode === 'add' ? 'true' : 'false');
    var html;
    if (!u) {
      html = '<div class="staffws-card staffws-box"><p class="staffws-note">' + (USERS.length ? 'Select a user from the list.' : 'No staff user yet. Press Add user to create the first one.') + '</p></div>';
    } else {
      html = head(u) + (state.tab === 'details' ? details(u) : accessTab(u));
    }
    html += state.mode === 'add' ? userDialog('create') : (state.edit && u ? userDialog('edit') : '');
    html += rolePop();
    main.innerHTML = html;
    if (state.mode === 'add') { paint('create'); }
    if (state.edit && u) { paint('edit'); }
    Object.keys(keep).forEach(function (sel) { var el = main.querySelector(sel); if (el) { el.scrollTop = keep[sel]; } });
    refocus(mark);
  }
  function firstBad(scope) {
    var el = root.querySelector('[data-form="' + scope + '"] .is-bad .staffws-input, [data-form="' + scope + '"] .is-bad .staffws-select');
    if (el) { el.focus(); }
  }
  function resetAdd() { state.form = { name: '', user: '', mail: '', pass: '', conf: '' }; state.newRole = ''; state.tried = false; state.show = {}; state.serverErr = null; }
  function closeDialogs() { state.mode = 'user'; state.edit = null; state.roleBox = ''; state.roleForm = null; state.busy = ''; state.serverErr = null; state.show = {}; }
  function select(id) {
    closeDialogs(); state.id = String(id); state.draft = null; state.mod = -1; state.view = 'all'; state.review = false; state.pq = ''; state.also = '';
    render();
    open(cur());
  }

  /* ---------------------------------------------------------------- the small dialog: delete, leave without saving */
  var askState = null;
  function ask(opts) {
    return new Promise(function (resolve) {
      askState = { opts: opts, resolve: resolve, back: document.activeElement, busy: false, error: '' };
      paintAsk();
      var first = $('staffwsAsk').querySelector('.staffws-dialog-foot [data-ask="no"]');   // the safe answer
      if (first) { first.focus(); }
    });
  }
  function paintAsk() {
    var box = $('staffwsAsk');
    if (!askState) { box.innerHTML = ''; return; }
    var o = askState.opts;
    box.innerHTML = '<div class="staffws-scrim is-top"></div><div class="staffws-dialog is-small is-top" role="alertdialog" aria-modal="true" aria-labelledby="staffwsAskTitle" aria-describedby="staffwsAskBody">' +
      '<div class="staffws-dialog-head' + (o.danger ? ' is-danger' : '') + '"><span class="staffws-tile">' + ic(o.icon || 'info') + '</span><div><h2 id="staffwsAskTitle">' + esc(o.title) + '</h2>' + (o.sub ? '<p>' + esc(o.sub) + '</p>' : '') + '</div>' +
      '<button type="button" class="staffws-x" data-ask="no" aria-label="Close"' + (askState.busy ? ' disabled' : '') + '>' + ic('x') + '</button></div>' +
      '<div class="staffws-dialog-body" id="staffwsAskBody">' + o.html + (askState.error ? '<p class="staffws-warn is-error" role="alert">' + ic('warn') + '<span>' + esc(askState.error) + '</span></p>' : '') + '</div>' +
      '<div class="staffws-dialog-foot"><span class="staffws-dlgstatus' + (askState.busy ? ' is-wait' : '') + '">' + (askState.busy ? '<span class="staffws-spin" aria-hidden="true"></span>' + esc(o.wait || 'Please wait\u2026') : '') + '</span>' +
      '<button type="button" class="staffws-btn" data-ask="no"' + (askState.busy ? ' disabled' : '') + '>' + esc(o.no || 'Cancel') + '</button>' +
      '<button type="button" class="staffws-btn ' + (o.danger ? 'is-dangerfill' : 'is-primary') + '" data-ask="yes"' + (askState.busy ? ' disabled' : '') + '>' + esc(o.yes || 'OK') + '</button></div></div>';
  }
  function closeAsk(answer) {
    if (!askState) { return; }
    var s = askState;
    askState = null; paintAsk();
    if (s.back && document.body.contains(s.back)) { try { s.back.focus(); } catch (x) { /* gone */ } }
    s.resolve(answer);
  }
  $('staffwsAsk').addEventListener('click', function (e) {
    var t = e.target.closest('[data-ask]');
    if (!t || !askState || askState.busy) { return; }
    if (t.getAttribute('data-ask') === 'no') { closeAsk(false); return; }
    var work = askState.opts.work;
    if (!work) { closeAsk(true); return; }
    askState.busy = true; askState.error = ''; paintAsk();
    work().then(function () { closeAsk(true); }, function (err) {
      if (!askState) { return; }
      askState.busy = false; askState.error = notSession(err) ? err.message : ''; paintAsk();
    });
  });
  /* asks first when the Pages & Permissions tab holds changes that are not saved */
  function leave(next) {
    if (state.saving) { return; }
    if (!cur() || !changes()) { next(); return; }
    ask({ title: 'Leave without saving?', icon: 'warn', html: '<p class="staffws-askline">' + plural(changes(), 'change') + ' for <b>' + esc(cur().name) + '</b> ' + (changes() === 1 ? 'is' : 'are') + ' not saved yet.</p>', yes: 'Leave without saving', no: 'Stay' })
      .then(function (yes) { if (yes) { next(); } });
  }

  /* ---------------------------------------------------------------- saving pages and permissions */
  /* For every target: Allocate (replaces the user's pages), then ONE permission save for the users
     whose pages were saved. Returns what happened; nothing here throws for a refused save. */
  function applyAccess(targets, acc, skipPerms) {
    var pages = ALL_PAGES.filter(function (p) { return acc.pages[p.id]; });
    var saved = [], failed = [], i = 0;
    function next() {
      if (i >= targets.length) { return Promise.resolve(); }
      var t = targets[i++];
      return postForm(URLS.allocate, [['user', t.user]].concat(pages.map(function (p) { return ['pages', p.id]; }))).then(function (d) {
        if (d && d.ok) { saved.push(t); } else { failed.push({ user: t, message: (d && d.message) || 'Something went wrong. Please try again later.' }); }
      }, function (err) {
        if (!notSession(err)) { throw err; }
        failed.push({ user: t, message: err.message });
      }).then(next);
    }
    return next().then(function () {
      var items = [];
      if (!skipPerms) {
        pages.forEach(function (p) { p.acts.forEach(function (a) { items.push({ menuId: a.menuId, actionId: a.actionId, allowed: !!acc.acts[a.k] }); }); });
      }
      var withIds = saved.filter(function (t) { return !!t.uid; });
      if (!items.length || !withIds.length) { return { saved: saved, failed: failed, permError: '' }; }
      var payload = JSON.stringify({ users: withIds.map(function (t) { return t.uid + '|' + t.uid; }), permissions: items });
      return postForm(URLS.savePerms, [['payload', payload]]).then(function (d) {
        return { saved: saved, failed: failed, permError: d && d.ok ? '' : ((d && d.message) || 'The permissions could not be saved. Please try again.') };
      }, function (err) {
        if (!notSession(err)) { throw err; }
        return { saved: saved, failed: failed, permError: err.message };
      });
    });
  }
  /* what the user has on the server after a save: the pages of the draft, its ticks on those pages,
     and the ticks the user already had on every other page (those rows are not touched) */
  function mergedAccess(base, d, permsSaved) {
    var out = { pages: {}, acts: {} };
    ALL_PAGES.forEach(function (p) {
      var on = !!d.pages[p.id];
      if (on) { out.pages[p.id] = true; }
      p.acts.forEach(function (a) { if (on && permsSaved ? d.acts[a.k] : base.acts[a.k]) { out.acts[a.k] = true; } });
    });
    return out;
  }
  function saveAccess() {
    var u = cur();
    if (!u || !u.acc || state.saving || !u.active) { return; }
    var d = clone(draft()), also = state.also, off = permsOff(u);
    var extra = also === 'role' ? USERS.filter(function (x) { return x.id !== u.id && x.active && x.role === u.role; }) : also ? USERS.filter(function (x) { return x.id === also && x.active; }) : [];
    state.saving = true; render();
    applyAccess([u].concat(extra), d, off).then(function (res) {
      state.saving = false;
      var meSaved = res.saved.indexOf(u) !== -1, permsSaved = meSaved && !off && !res.permError;
      if (meSaved) { u.acc = mergedAccess(u.acc, d, permsSaved); u.pages = countPages(u.acc); }
      res.saved.forEach(function (t) { if (t !== u) { t.acc = null; t.pages = countPages(d); } });
      if (meSaved && !res.permError) { dropDraft(); state.also = ''; }
      render();
      var others = res.saved.filter(function (t) { return t !== u; }).length;
      if (res.failed.length) {
        toast((meSaved ? 'Saved for ' + plural(res.saved.length, 'user') + '. ' : '') + 'Pages could not be saved for ' + res.failed.map(function (f) { return f.user.name; }).join(', ') + ': ' + res.failed[0].message, true);
      } else if (res.permError) {
        toast('Pages saved. Permissions were not saved: ' + res.permError, true);
      } else {
        toast('Access saved for ' + u.name + (others ? ' and applied to ' + plural(others, 'other user') : '') + '.');
      }
    }, function (err) {
      state.saving = false; render();
      if (notSession(err)) { toast(err.message, true); }
    });
  }
  function copyFrom(id) {
    var u = cur(), from = byId(id);
    if (!u || !from || !u.acc) { return; }
    loadAccess(from).then(function (acc) {
      if (state.id !== u.id) { return; }
      state.draft = { id: u.id, acc: clone(acc) };
      render();
      toast('Copied from ' + from.name + '. Check it, then Save access.');
    }, function (err) { if (notSession(err)) { toast('Could not read the access of ' + from.name + ': ' + err.message, true); } });
  }

  /* ---------------------------------------------------------------- users: refresh, create, update, status, delete */
  function refreshUsers() {
    return getJson(URLS.users).then(function (d) {
      if (!d || !d.ok) { throw new Error((d && d.message) || 'Something went wrong. Please try again later.'); }
      setUsers(d.users);
      if (!cur()) { state.id = USERS.length ? USERS.slice().sort(function (a, b) { return a.name.localeCompare(b.name); })[0].id : ''; state.draft = null; }
    });
  }
  function serverError(d, fallback) {
    var field = d && d.field && FIELDS[d.field] ? FIELDS[d.field] : '';
    state.serverErr = { field: field, message: (d && d.message) || fallback || 'Something went wrong. Please try again later.' };
  }
  function createUser() {
    state.tried = true; state.serverErr = null;
    if (Object.keys(errors('create')).length) { paint('create'); firstBad('create'); return; }
    var f = state.form, userName = f.user.trim();
    state.busy = 'Please wait, the user is being added\u2026'; render();
    postJson(URLS.create, { fullName: f.name.trim(), userName: userName, email: f.mail.trim(), role: state.newRole, password: f.pass, confirmPassword: f.conf }).then(function (d) {
      if (!d || !d.ok) { serverError(d); throw new Error('refused'); }
      return refreshUsers();
    }).then(function () {
      var made = USERS.filter(function (x) { return norm(x.user) === norm(userName); })[0] || null;
      closeDialogs(); resetAdd();
      if (made) { state.id = made.id; state.tab = 'access'; state.draft = null; state.mod = -1; state.view = 'all'; state.pq = ''; state.also = ''; }
      render();
      if (made) { open(made, true); }
      toast('User created. Now give pages and permissions.');
    }).catch(function (err) {
      state.busy = '';
      if (err && err.message === 'refused') { render(); firstBad('create'); return; }
      if (notSession(err)) { state.serverErr = { field: '', message: err.message }; }
      render();
    });
  }
  /* Edit user. Only what was changed is sent, each part to its own address:
       full name / email  -> UpdateDetails
       role / new password -> UpdatePassword (as before: a role change needs a new password)
       status             -> SetStatus */
  function updateUser() {
    var u = cur(), f = state.edit;
    if (!u || !f) { return; }
    f.tried = true; state.serverErr = null;
    if (Object.keys(errors('edit')).length) { paint('edit'); firstBad('edit'); return; }
    var name = f.name.trim(), mail = f.mail.trim();
    var detailsChange = name !== u.full.trim() || mail !== u.mail.trim();
    var loginChange = f.role !== u.role || !!f.pass;
    var statusChange = !u.you && f.active !== u.active, note = '', detailsSaved = false;
    if (!detailsChange && !loginChange && !statusChange) { closeDialogs(); render(); toast('Nothing was changed.'); return; }
    state.busy = 'Please wait, the user is being updated\u2026'; render();
    var work = Promise.resolve();
    if (detailsChange) {
      work = work.then(function () { return postJson(URLS.details, { id: u.id, fullName: name, email: mail }); }).then(function (d) {
        if (!d || !d.ok) { serverError(d); throw new Error('refused'); }
        u.full = name; u.mail = mail; u.name = name || u.user; detailsSaved = true;
      });
    }
    if (loginChange) {
      work = work.then(function () { return postJson(URLS.update, { id: u.id, role: f.role, password: f.pass, confirmPassword: f.conf }); }).then(function (d) {
        if (!d || !d.ok) { serverError(d); throw new Error('refused'); }
        u.role = f.role;
      });
    }
    if (statusChange) {
      work = work.then(function () {
        return postJson(URLS.status, { id: u.id, active: f.active }).then(function (s) {
          if (s && s.ok) { u.active = f.active; } else { note = 'The status was not changed: ' + ((s && s.message) || 'it could not be saved.'); }
        }, function (err) { if (!notSession(err)) { throw err; } note = 'The status was not changed: ' + err.message; });
      });
    }
    work.then(function () {
      closeDialogs(); render();
      if (note) { toast((detailsChange || loginChange ? 'User updated. ' : '') + note, true); } else { toast('User updated successfully'); }
      refreshUsers().then(render, function () { /* the list on screen is already right */ });
    }).catch(function (err) {
      state.busy = '';
      /* the name and email went through before the part that failed: say so, and show them in the list */
      var done = detailsSaved ? 'Full name and email were saved. ' : '';
      if (err && err.message === 'refused') {
        if (done) { state.serverErr.message = done + state.serverErr.message; renderList(); }
        render(); firstBad('edit');
        if (/no longer exists/i.test(state.serverErr.message)) { refreshUsers().then(function () { closeDialogs(); render(); open(cur()); }, function () { /* keep the message */ }); }
        return;
      }
      if (notSession(err)) { state.serverErr = { field: '', message: done + err.message }; if (done) { renderList(); } }
      render();
    });
  }
  function setStatus(u, active) {
    if (!u || state.busy) { return; }
    state.busy = 'status'; render();
    postJson(URLS.status, { id: u.id, active: active }).then(function (d) {
      state.busy = '';
      if (d && d.ok) { u.active = active; if (!active && state.draft && state.draft.id === u.id) { dropDraft(); } render(); toast(u.name + ' is now ' + (active ? 'active' : 'inactive') + '.'); return; }
      render(); toast((d && d.message) || 'Something went wrong. Please try again later.', true);
      if (d && /no longer exists/i.test(d.message || '')) { refreshUsers().then(function () { render(); open(cur()); }, function () { /* keep */ }); }
    }, function (err) { state.busy = ''; render(); if (notSession(err)) { toast(err.message, true); } });
  }
  function deleteUser(u) {
    var row = function (k, v) { return '<dt>' + k + '</dt><dd>' + esc(v || '\u2014') + '</dd>'; };
    ask({
      title: 'Confirmation', sub: 'Delete user record', icon: 'trash', danger: true, yes: 'Yes, Delete', wait: 'Please wait, the user is being deleted\u2026',
      html: '<p class="staffws-askline">Are you sure? You want to delete this user?</p><p class="staffws-askname">' + esc(u.name) + '</p><dl class="staffws-dl staffws-askdl">' +
        row('User ID', u.uid) + row('Record #', u.id) + row('Full name', u.full) + row('Username', u.user) + row('Email / Phone', u.mail) + row('Role', u.role) + row('Status', u.active ? 'Active' : 'Inactive') + row('Hotel', HOTEL) + '</dl>' +
        (u.dup ? '<p class="staffws-warn">' + ic('info') + '<span>Another user has the same full name. Check the username, email and user ID above before you delete.</span></p>' : '') +
        '<p class="staffws-warn">' + ic('warn') + '<span>This removes the account and its access. It cannot be undone.</span></p>',
      work: function () {
        return postJson(URLS.del, { id: u.id }).then(function (d) {
          if (d && d.ok) { deleteUser.message = d.message; return; }
          if (d && /no longer exists/i.test(d.message || '')) { refreshUsers().then(function () { render(); open(cur()); }, function () { /* keep */ }); }
          throw new Error((d && d.message) || 'Something went wrong. Please try again later.');
        });
      }
    }).then(function (yes) {
      if (!yes) { return; }
      USERS = USERS.filter(function (x) { return x.id !== u.id; });
      state.draft = null;
      if (state.id === u.id) { state.id = USERS.length ? USERS.slice().sort(function (a, b) { return a.name.localeCompare(b.name); })[0].id : ''; state.tab = 'details'; }
      render(); open(cur());
      toast(deleteUser.message || 'User deleted successfully');
      refreshUsers().then(render, function () { /* the list on screen is already right */ });
    });
  }
  function saveRole() {
    var rf = state.roleForm, add = state.roleBox === 'add', name = (rf.role || '').trim();
    rf.err = ''; rf.errHome = rf.home ? '' : 'Choose the home page.';
    if (add) {
      rf.err = !name ? 'Enter the role name.' : norm(name) === 'hotel' ? 'This role name is reserved.' : ROLES.some(function (r) { return norm(r) === norm(name); }) ? 'Role Already Exist' : '';
    }
    if (rf.err || rf.errHome) { render(); var bad = root.querySelector('.staffws-rolepop .is-bad .staffws-input, .staffws-rolepop .is-bad .staffws-select'); if (bad) { bad.focus(); } return; }
    rf.busy = true; render();
    postJson(add ? URLS.addRole : URLS.editRole, { role: name, homePage: rf.home }).then(function (d) {
      rf.busy = false;
      if (!d || !d.ok) { rf[add ? 'err' : 'errHome'] = (d && d.message) || 'Something went wrong. Please try again later.'; render(); return; }
      if (add) {
        ROLES = Array.isArray(d.roles) && d.roles.length ? d.roles.slice() : ROLES.concat([name]);
        if (rf.scope === 'edit' && state.edit) { state.edit.role = name; } else { state.newRole = name; }
      }
      HOME[norm(name)] = rf.home;
      closeRole();
      toast(d.message || (add ? 'Role Added Successfully!' : 'Role Homepage Updated Successfully'));
    }, function (err) {
      rf.busy = false;
      if (notSession(err)) { rf[add ? 'err' : 'errHome'] = err.message; }
      render();
    });
  }
  function closeRole() {
    state.roleBox = ''; state.roleForm = null; render();
    var box = $('staffwsNewRole') || $('staffwsEditRole');
    if (box) { box.focus(); }
  }
  function openEdit(u) {
    state.mode = 'user'; state.roleBox = ''; state.roleForm = null; state.serverErr = null; state.show = {};
    state.edit = { name: u.full, mail: u.mail, role: u.role, pass: '', conf: '', tried: false, active: u.active };
    render();
    var el = $('staffws_edit_name');
    if (el) { el.focus(); }
  }

  /* ---------------------------------------------------------------- events */
  root.addEventListener('click', function (e) {
    var t = e.target.closest('[data-editrow],[data-user],[data-filter],[data-tab],[data-mod],[data-view],[data-do],[data-allacts],[data-modall],[data-modnone],[data-copyfrom],[data-undo],[data-rolebox],[data-eye],[data-close],[data-status],#staffwsAdd') || e.target.closest('[data-toggle]');
    if (!t || t.disabled || t.closest('#staffwsAsk')) { return; }
    var d, u = cur(), a = function (n) { return t.getAttribute('data-' + n); };

    if (t.id === 'staffwsAdd') {
      if (state.busy) { return; }
      /* a new user is opened after it is created, so unsaved page changes are asked about first */
      leave(function () {
        dropDraft(); closeDialogs(); resetAdd(); state.mode = 'add'; render();
        var first = $('staffws_create_name'); if (first) { first.focus(); }
      });
    }
    else if (a('editrow') !== null) {
      var target = byId(a('editrow'));
      if (!target || state.busy) { return; }
      if (target.id === state.id) { openEdit(target); }
      else { leave(function () { select(target.id); openEdit(target); }); }
    }
    else if (a('status') !== null) {
      if (!state.edit) { return; }
      state.edit.active = a('status') === '1';
      render();
      var onBtn = root.querySelector('.staffws-status .is-on'); if (onBtn) { onBtn.focus(); }
    }
    else if (a('eye') !== null) { state.show[a('eye')] = !state.show[a('eye')]; render(); }
    else if (a('close') === 'role') { closeRole(); }
    else if (a('close') === 'add') { closeDialogs(); resetAdd(); render(); $('staffwsAdd').focus(); }
    else if (a('close') === 'edit') { closeDialogs(); render(); }
    else if (t.hasAttribute('data-rolebox')) {
      var sc = state.edit ? 'edit' : 'create', rnow = sc === 'edit' ? state.edit.role : state.newRole, kind = a('rolebox');
      state.roleBox = kind;
      state.roleForm = { scope: sc, role: kind === 'add' ? '' : rnow, home: kind === 'add' ? '' : homeValue(rnow), err: '', errHome: '', busy: false };
      render();
      var box = $(kind === 'add' ? 'staffwsRoleName' : 'staffwsRoleHome'); if (box) { box.focus(); }
    }
    else if (a('user') !== null) { if (a('user') !== state.id || state.mode === 'add' || state.edit) { leave(function () { select(a('user')); }); } }
    else if (a('copyfrom') !== null) { copyFrom(a('copyfrom')); }
    else if (a('undo') !== null) {
      d = draft();
      var key = a('undo').slice(2), isPage = a('undo').charAt(0) === 'p', was = isPage ? u.acc.pages[key] : u.acc.acts[key], bag = isPage ? d.pages : d.acts;
      if (was) { bag[key] = true; } else { delete bag[key]; }
      render();
    }
    else if (a('filter') !== null) { state.filter = a('filter'); renderList(); }
    else if (a('tab') !== null) { state.tab = a('tab'); render(); if (u && !u.acc && u.accState !== 'loading') { open(u); } }
    else if (a('mod') !== null) { state.mod = parseInt(a('mod'), 10); render(); }
    else if (a('view') !== null) { state.view = a('view'); render(); }
    else if (a('allacts') !== null) {
      d = draft();
      var p = PAGE_BY_ID[a('allacts')];
      if (!p) { return; }
      var all = p.acts.every(function (x) { return d.acts[x.k]; });
      p.acts.forEach(function (x) { if (all) { delete d.acts[x.k]; } else { d.acts[x.k] = true; } });
      render();
    }
    else if (a('modall') !== null || a('modnone') !== null) {
      var m = MODULES[parseInt(a('modall') !== null ? a('modall') : a('modnone'), 10)];
      if (!m || !u || !u.acc) { return; }
      d = draft();
      m.pages.forEach(function (pg) { if (a('modall') !== null) { d.pages[pg.id] = true; } else { delete d.pages[pg.id]; } });
      render();
    }
    else if (a('toggle') !== null) { var ti = a('toggle'); if (state.closed[ti]) { delete state.closed[ti]; } else { state.closed[ti] = true; } render(); }
    else if (a('do') === 'save') { saveAccess(); }
    else if (a('do') === 'discard') { dropDraft(); state.also = ''; render(); }
    else if (a('do') === 'review') {
      state.review = !state.review; render();
      var card = state.review ? root.querySelector('.staffws-review') : null;
      if (card && card.scrollIntoView) { card.scrollIntoView({ block: 'nearest' }); }
    }
    else if (a('do') === 'collapse') { MODULES.forEach(function (x, i) { state.closed[i] = true; }); render(); }
    else if (a('do') === 'expand') { state.closed = {}; render(); }
    else if (a('do') === 'allpages') { d = draft(); ALL_PAGES.forEach(function (pg) { d.pages[pg.id] = true; }); render(); }
    else if (a('do') === 'retry') { if (catalog.state === 'error') { loadCatalog().then(function () { render(); open(cur(), true); }, render); render(); } else if (u) { u.accState = 'loading'; render(); open(u, true); } }
    else if (a('do') === 'edit') { if (u) { openEdit(u); } }
    else if (a('do') === 'update') { updateUser(); }
    else if (a('do') === 'create') { createUser(); }
    else if (a('do') === 'rolesave') { saveRole(); }
    else if (a('do') === 'status') { if (u) { setStatus(u, !u.active); } }
    else if (a('do') === 'delete') { if (u && !u.you) { deleteUser(u); } }
  });

  root.addEventListener('change', function (e) {
    var t = e.target, d;
    if (t.hasAttribute('data-page')) { d = draft(); if (t.checked) { d.pages[t.getAttribute('data-page')] = true; } else { delete d.pages[t.getAttribute('data-page')]; } render(); }
    else if (t.hasAttribute('data-act')) { d = draft(); if (t.checked) { d.acts[t.getAttribute('data-act')] = true; } else { delete d.acts[t.getAttribute('data-act')]; } render(); }
    else if (t.id === 'staffwsRoleFilter') { state.role = t.value; renderList(); }
    else if (t.id === 'staffwsGroupBy') { state.group = t.value; renderList(); }
    else if (t.id === 'staffwsNewRole') { state.newRole = t.value; if (state.serverErr && state.serverErr.field === 'role') { state.serverErr = null; } render(); }
    else if (t.id === 'staffwsEditRole') { state.edit.role = t.value; if (state.serverErr && state.serverErr.field === 'role') { state.serverErr = null; } render(); }
    else if (t.id === 'staffwsAlso') { state.also = t.value; render(); }
    else if (t.id === 'staffwsRoleHome') {
      state.roleForm.home = t.value; state.roleForm.errHome = '';
      var hw = t.closest('.staffws-field'); hw.classList.remove('is-bad'); hw.querySelector('.staffws-msg').textContent = '';
    }
    else if (t.id === 'staffwsCopy' && t.value) { copyFrom(t.value); }
  });

  /* The user search: only text the person typed, pasted or dropped counts. A browser that fills this
     box by itself (a saved sign-in name, a value put back on reload) is undone. */
  var searchBox = $('staffwsSearch'), searchTyped = false;
  ['keydown', 'paste', 'drop', 'compositionstart'].forEach(function (name) {
    searchBox.addEventListener(name, function (e) {
      if (e.isTrusted === false) { return; }
      if (name === 'keydown' && !(window.KeyboardEvent && e instanceof window.KeyboardEvent)) { return; }
      searchTyped = true;
    });
  });
  function emptySearch() { if (searchBox.value !== state.q) { searchBox.value = state.q; } }
  window.addEventListener('load', function () { emptySearch(); window.setTimeout(emptySearch, 600); });

  root.addEventListener('input', function (e) {
    var t = e.target;
    if (t === searchBox) {
      if (searchBox.value && !(searchTyped && document.activeElement === searchBox)) { searchBox.value = state.q; return; }
      state.q = searchBox.value; renderList();
    }
    else if (t.id === 'staffwsPageSearch') { state.pq = t.value; render(); }
    else if (t.id === 'staffwsRoleName') {
      state.roleForm.role = t.value; state.roleForm.err = '';
      var fw = t.closest('.staffws-field'); fw.classList.remove('is-bad'); fw.querySelector('.staffws-msg').textContent = '';
    }
    else if (t.hasAttribute('data-f') && t.getAttribute('data-f') !== 'role') {
      var scope = t.getAttribute('data-scope'), key = t.getAttribute('data-f');
      (scope === 'create' ? state.form : state.edit)[key] = t.value;
      if (state.serverErr && (!state.serverErr.field || state.serverErr.field === key)) { state.serverErr = null; }
      paint(scope);
    }
  });

  /* Caps Lock warning under the password boxes, as the page had before */
  function caps(e) {
    var t = e.target;
    if (!t || !t.getAttribute || !/^(pass|conf)$/.test(t.getAttribute('data-f') || '') || !e.getModifierState) { return; }
    var note = t.closest('.staffws-field').querySelector('[data-caps]');
    if (note) { note.hidden = !e.getModifierState('CapsLock'); }
  }
  root.addEventListener('keyup', caps);
  root.addEventListener('keydown', caps);

  $('staffwsList').addEventListener('keydown', function (e) {
    if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') { return; }
    var all = Array.prototype.slice.call(this.querySelectorAll('.staffws-user')), i = all.indexOf(document.activeElement);
    if (i === -1) { return; }
    var next = all[Math.max(0, Math.min(all.length - 1, i + (e.key === 'ArrowDown' ? 1 : -1)))];
    if (next) { e.preventDefault(); next.focus(); }
  });

  document.addEventListener('keydown', function (e) {
    var open = askState ? $('staffwsAsk').querySelector('.staffws-dialog') : ($('staffwsMain').querySelector('.staffws-rolepop') || $('staffwsMain').querySelector('.staffws-dialog'));
    if (!open) { return; }
    if (e.key === 'Escape') {
      e.preventDefault();
      if (askState) { if (!askState.busy) { closeAsk(false); } return; }
      if (state.busy) { return; }
      if (state.roleBox) { if (!state.roleForm.busy) { closeRole(); } return; }
      var wasAdd = state.mode === 'add';
      closeDialogs(); if (wasAdd) { resetAdd(); } render();
      if (wasAdd) { $('staffwsAdd').focus(); }
      return;
    }
    if (e.key === 'Tab') {                                   // keep the focus inside the open popup
      var f = Array.prototype.filter.call(open.querySelectorAll('button:not([disabled]), input:not([disabled]), select:not([disabled])'), function (x) { return x.offsetParent !== null; });
      if (!f.length) { return; }
      if (!open.contains(document.activeElement)) { e.preventDefault(); f[0].focus(); }
      else if (e.shiftKey && document.activeElement === f[0]) { e.preventDefault(); f[f.length - 1].focus(); }
      else if (!e.shiftKey && document.activeElement === f[f.length - 1]) { e.preventDefault(); f[0].focus(); }
    }
  });

  window.addEventListener('beforeunload', function (e) {
    if (sessionOver || !cur() || !changes()) { return; }
    e.preventDefault(); e.returnValue = '';
  });

  /* ---------------------------------------------------------------- start */
  (function start() {
    var focus = norm(DATA.focus), first = null;
    if (focus) { first = USERS.filter(function (u) { return norm(u.user) === focus; })[0] || null; }
    if (!first && USERS.length) { first = USERS.slice().sort(function (a, b) { return a.name.localeCompare(b.name) || a.user.localeCompare(b.user); })[0]; }
    state.id = first ? first.id : '';
    render();
    loadCatalog().then(function () { render(); }, function () { render(); });
    open(cur());
    root.setAttribute('data-ready', 'true');
  })();
})();
