/* ===================================================================================
   CreateUser  -  wwwroot/js/create-user.js
   Build 20261007a

   ES5 only, no framework, no library, no CDN. Every id and class starts with createuser.

   The grid travels with the page as JSON and is searched, sorted and filtered in the
   browser. Every write posts a small JSON body and the SERVER answers with the whole
   grid, so the page never guesses what the database holds.
   =================================================================================== */
(function () {
  "use strict";

  var root = document.getElementById("createuserRoot");
  if (!root) { return; }

  // ---------------------------------------------------------------- config

  var canEdit     = root.getAttribute("data-can-edit") === "1";
  var tokenHeader = root.getAttribute("data-token-header") || "";
  var tokenValue  = root.getAttribute("data-token") || "";
  var urlSave     = root.getAttribute("data-url-save") || "";
  var urlDelete   = root.getAttribute("data-url-delete") || "";
  var urlToggle   = root.getAttribute("data-url-toggle") || "";
  var urlAddRole  = root.getAttribute("data-url-addrole") || "";
  var urlEditRole = root.getAttribute("data-url-editrole") || "";

  function readJson(id) {
    var node = document.getElementById(id);
    if (!node) { return []; }
    try {
      var parsed = JSON.parse(node.textContent || node.innerText || "[]");
      return Object.prototype.toString.call(parsed) === "[object Array]" ? parsed : [];
    } catch (e) {
      return [];
    }
  }

  var USERS = readJson("createuserRowsData");
  var ROLES = readJson("createuserRolesData");
  var PAGES = readJson("createuserPagesData");

  // ---------------------------------------------------------------- elements

  function el(id) { return document.getElementById(id); }

  var body      = el("createuserBody");
  var empty     = el("createuserEmpty");
  var noneState = el("createuserNone");
  var termOut   = el("createuserTerm");
  var search    = el("createuserSearch");
  var clearBtn  = el("createuserClear");
  var countTx   = el("createuserCount");
  var countsTx  = el("createuserCounts");
  var footTx    = el("createuserFoot");
  var skeleton  = el("createuserSkeleton");
  var tableWrap = el("createuserTableWrap");
  var toasts    = el("createuserToasts");

  var sheet     = el("createuserSheet");
  var sheetVeil = el("createuserSheetVeil");
  var sheetTtl  = el("createuserSheetTitle");
  var sheetSub  = el("createuserSheetSub");
  var sheetHint = el("createuserSheetHint");
  var editPill  = el("createuserEditPill");
  var saveBtn   = el("createuserSave");
  var saveText  = el("createuserSaveText");
  var saveIcon  = el("createuserSaveIcon");
  var cancelBtn = el("createuserCancel");
  var allowChk  = el("createuserAllow");
  var addBtn    = el("createuserAdd");

  var fFull = el("createuserFullName"), fUser = el("createuserUserName"),
      fMail = el("createuserEmail"), fRole = el("createuserRole"),
      fPass = el("createuserPassword"), fConf = el("createuserConfirm");

  // the error view of the page renders none of these
  if (!body || !sheet || !fUser) { return; }

  // ---------------------------------------------------------------- state

  var term = "";
  var sortKey = "";
  var sortDir = 1;
  var editing = null;      // hid being edited, or null
  var allowOn = false;
  var modalOpen = false;
  var busy = false;
  var sheetOpener = null;

  // ---------------------------------------------------------------- helpers

  function esc(v) {
    return String(v === null || v === undefined ? "" : v)
      .replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;").replace(/'/g, "&#39;");
  }
  function trim(v) { return String(v === null || v === undefined ? "" : v).replace(/^\s+|\s+$/g, ""); }

  function initials(name) {
    var parts = String(name || "").replace(/[^A-Za-z ]/g, " ").replace(/\s+/g, " ");
    parts = trim(parts).split(" ");
    var out = "", i;
    for (i = 0; i < parts.length && out.length < 2; i++) {
      if (parts[i]) { out += parts[i].charAt(0).toUpperCase(); }
    }
    return out || "U";
  }

  function cssQuote(value) { return String(value).replace(/(["\\])/g, "\\$1"); }

  function closest(node, selector) {
    while (node && node.nodeType === 1) {
      if (node.matches && node.matches(selector)) { return node; }
      node = node.parentNode;
    }
    return null;
  }

  function find(hid) {
    var i;
    for (i = 0; i < USERS.length; i++) { if (USERS[i].hid === hid) { return USERS[i]; } }
    return null;
  }

  var EDIT_SVG = '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 20h9"/><path d="M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4z"/></svg>';
  var DEL_SVG  = '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 6h18"/><path d="M8 6V4h8v2"/><path d="M19 6l-1 14H6L5 6"/><path d="M10 11v6M14 11v6"/></svg>';
  var TICK_SVG = '<svg width="9" height="9" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="3.4" stroke-linecap="round" stroke-linejoin="round"><path d="M4 12.5l5.5 5.5L20 7"/></svg>';
  var PLUS_SVG = '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round"><path d="M12 5v14M5 12h14"/></svg>';
  var SAVE_SVG = '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round"><path d="M4 12.5l5.5 5.5L20 7"/></svg>';
  var CARET    = '<span class="createuser-caret" aria-hidden="true"><svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="M6 9l6 6 6-6"/></svg></span>';

  // ---------------------------------------------------------------- the grid

  function visible() {
    var rows = USERS.slice();

    if (term) {
      var t = term.toLowerCase();
      rows = rows.filter(function (u) {
        return (u.full + " " + u.user + " " + u.mail + " " + u.role).toLowerCase().indexOf(t) !== -1;
      });
    }

    if (sortKey) {
      rows.sort(function (a, b) {
        var x = a[sortKey], y = b[sortKey];
        if (sortKey === "allow") { return (x === y ? 0 : (x ? -1 : 1)) * sortDir; }
        return String(x).toLowerCase().localeCompare(String(y).toLowerCase()) * sortDir;
      });
    }

    return rows;
  }

  function paintSort() {
    var heads = document.querySelectorAll(".createuser-th[data-sort]"), i, head, on;
    for (i = 0; i < heads.length; i++) {
      head = heads[i];
      on = head.getAttribute("data-sort") === sortKey;
      head.className = "createuser-th" + (head.getAttribute("data-sort") === "allow" ? " is-mid" : "") + (on ? " is-sorted" : "");
      // aria-sort is only honoured on a columnheader, so it goes on the <th>
      if (head.parentNode && head.parentNode.setAttribute) {
        head.parentNode.setAttribute("aria-sort", on ? (sortDir === 1 ? "ascending" : "descending") : "none");
      }
      var arrow = head.querySelector(".createuser-arrow");
      if (arrow) { arrow.style.transform = (on && sortDir === -1) ? "rotate(180deg)" : ""; }
    }
  }

  /* ---------------- Assign Hotels (was Hotels to User) ---------------- */
  // [hotel_id, name]; empty when the hotels could not be read - the field then
  // stays hidden and a save never touches the user's hotels
  var HOTELS = readJson("createuserHotelsData").map(function (h) {
    return { id: String(h[0]), name: String(h[1] || h[0]) };
  });
  var picked = {};                       // hotel_id -> true
  var hotelsKnown = true;                // false when this user's hotels could not be read
  var hBox = el("createuserHotels"), hGrid = el("createuserHotelsGrid"), hCount = el("createuserHotelsCount");
  var hSearch = el("createuserHotelSearch"), hNoMatch = el("createuserHotelsNoMatch");
  var hPanel = el("createuserHotelsPanel"), hTrigger = el("createuserHotelsTrigger");
  var hSummary = el("createuserHotelsSummary");
  var hotelsOn = !!(hBox && HOTELS.length);
  if (hBox) { hBox.hidden = !hotelsOn; }

  function accessLink(u, text, extra) {
    if (!u.uid) { return extra ? '<span class="createuser-name">' + esc(text) + '</span>' : esc(text); }
    return '<button type="button" class="createuser-userlink' + extra + '" data-access="' + esc(u.uid) + '" ' +
           'title="Open ' + esc(u.user) + ' in User Access">' + esc(text) + '</button>';
  }
  function hotelCount(u) {
    if (!u.hotels) { return '<span class="createuser-hotelcount is-zero">&mdash;</span>'; }
    var n = u.hotels.length;
    return '<span class="createuser-hotelcount' + (n ? '' : ' is-zero') + '">' + (n ? n + (n === 1 ? ' hotel' : ' hotels') : 'None') + '</span>';
  }
  function pickedList() { return HOTELS.filter(function (h) { return picked[h.id]; }).map(function (h) { return h.id; }); }
  function paintHotels() {
    if (!hotelsOn) { return; }
    var q = trim(hSearch.value).toLowerCase(), shown = 0;
    hGrid.innerHTML = HOTELS.map(function (h) {
      var hide = q && h.name.toLowerCase().indexOf(q) === -1;
      if (!hide) { shown++; }
      var on = !!picked[h.id];
      return '<span class="createuser-check' + (on ? ' is-on' : '') + '" role="checkbox" tabindex="0" aria-checked="' + on + '" data-hotel="' + esc(h.id) + '"' + (hide ? ' hidden' : '') + ' title="' + esc(h.name) + '">' +
               '<span class="createuser-cb" aria-hidden="true"><svg width="10" height="10" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="3.4" stroke-linecap="round" stroke-linejoin="round"><path d="M4 12.5l5.5 5.5L20 7"/></svg></span>' +
               '<span>' + esc(h.name) + '</span></span>';
    }).join("");
    hNoMatch.hidden = shown !== 0;
    var n = pickedList().length;
    hCount.textContent = n + " of " + HOTELS.length + " selected";
    var names = HOTELS.filter(function (h) { return picked[h.id]; }).map(function (h) { return h.name; });
    hSummary.textContent = !hotelsKnown ? "This user's hotels could not be read"
      : n === 0 ? "Select hotels"
      : n === HOTELS.length ? "All hotels (" + n + ")"
      : n <= 2 ? names.join(", ")
      : names.slice(0, 2).join(", ") + " +" + (n - 2) + " more";
    setClass(hSummary, "createuser-hotels-ph", n === 0 || !hotelsKnown);
    hTrigger.disabled = !hotelsKnown || !canEdit;
  }
  function hotelsOpen(on) {
    if (!hotelsOn) { return; }
    hPanel.hidden = !on;
    hTrigger.setAttribute("aria-expanded", on ? "true" : "false");
    if (on) {
      // open upwards when the sheet has no room under the field
      setClass(hPanel, "is-up", false);
      var box = el("createuserSheet").getBoundingClientRect(), t = hTrigger.getBoundingClientRect();
      var below = box.bottom - t.bottom, above = t.top - box.top;
      setClass(hPanel, "is-up", below < hPanel.offsetHeight + 12 && above > below);
      hSearch.focus();
    } else {
      hSearch.value = "";
      paintHotels();
    }
  }
  function setHotels(ids) {
    picked = {};
    hotelsKnown = ids !== null && ids !== undefined;
    (ids || []).forEach(function (id) { picked[String(id)] = true; });
    if (hotelsOn) { hSearch.value = ""; hPanel.hidden = true; hTrigger.setAttribute("aria-expanded", "false"); }
    paintHotels();
  }
  function flipHotel(node) {
    if (busy || !node) { return; }
    var id = node.getAttribute("data-hotel");
    picked[id] = !picked[id];
    paintHotels();
    var again = hGrid.querySelector('[data-hotel="' + cssQuote(id) + '"]'); if (again) { again.focus(); }
    el("createuserHotelsErr").textContent = ""; setClass(hBox, "is-bad", false);
  }
  if (hotelsOn) {
    hGrid.addEventListener("click", function (e) { flipHotel(closest(e.target, "[data-hotel]")); });
    hGrid.addEventListener("keydown", function (e) {
      if (e.key === " " || e.key === "Enter") { e.preventDefault(); flipHotel(closest(e.target, "[data-hotel]")); }
    });
    hSearch.addEventListener("input", paintHotels);
    hSearch.addEventListener("keydown", function (e) { if (e.key === "Enter") { e.preventDefault(); } });
    el("createuserHotelsAll").addEventListener("click", function () {
      var q = trim(hSearch.value).toLowerCase();
      HOTELS.forEach(function (h) { if (!q || h.name.toLowerCase().indexOf(q) !== -1) { picked[h.id] = true; } });
      paintHotels();
      el("createuserHotelsErr").textContent = ""; setClass(hBox, "is-bad", false);
    });
    el("createuserHotelsNone").addEventListener("click", function () { picked = {}; paintHotels(); });
    hTrigger.addEventListener("click", function () { if (!busy) { hotelsOpen(hPanel.hidden); } });
    el("createuserHotelsDone").addEventListener("click", function () { hotelsOpen(false); hTrigger.focus(); });
    document.addEventListener("mousedown", function (e) {
      if (!hPanel.hidden && !hBox.contains(e.target)) { hotelsOpen(false); }
    });
    hPanel.addEventListener("keydown", function (e) {
      if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); hotelsOpen(false); hTrigger.focus(); }
    });
  }
  function sameHotels(a, b) {
    a = (a || []).slice().sort(); b = (b || []).slice().sort();
    return a.length === b.length && a.every(function (x, i) { return x === b[i]; });
  }

  // the name / username opens the User Access tab on this user
  el("createuserBody").addEventListener("click", function (e) {
    var b = closest(e.target, "[data-access]");
    if (!b) { return; }
    if (typeof window.createuserOpenAccess === "function") { window.createuserOpenAccess(b.getAttribute("data-access")); }
  });

  // The User Workspace (user-workspace.js) draws its user list from this: told after every
  // repaint, so it never guesses what the grid holds.
  function announce(name, detail) {
    try { document.dispatchEvent(new CustomEvent(name, { detail: detail })); } catch (e) { /* an old browser: the grid still works */ }
  }

  // ...and the workspace hands back the rows a save of its own returned (the user's hotels)
  document.addEventListener("createuser:apply", function (e) {
    if (e && e.detail && e.detail.rows) { applyResult({ rows: e.detail.rows }); }
  });

  function render() {
    announce("createuser:users", { users: USERS, editing: editing, canEdit: canEdit });
    var rows = visible();
    var allowed = 0, i;
    for (i = 0; i < USERS.length; i++) { if (USERS[i].allow) { allowed++; } }

    countTx.textContent = USERS.length + (USERS.length === 1 ? " user" : " users");
    countsTx.innerHTML =
      '<span class="createuser-dot is-allow"><i></i><b>' + allowed + '</b> allowed</span>' +
      '<span class="createuser-dot is-deny"><i></i><b>' + (USERS.length - allowed) + '</b> disallowed</span>';
    footTx.innerHTML = "<b>" + rows.length + "</b> of <b>" + USERS.length + "</b> users shown";

    if (USERS.length === 0) {
      body.innerHTML = "";
      empty.hidden = true;
      noneState.hidden = false;
      return;
    }
    noneState.hidden = true;

    if (rows.length === 0) {
      body.innerHTML = "";
      termOut.textContent = term;
      empty.hidden = false;
      return;
    }
    empty.hidden = true;

    body.innerHTML = rows.map(function (u, index) {
      return '<tr class="createuser-row' + (editing === u.hid ? ' is-editing' : '') + '" data-hid="' + esc(u.hid) + '">' +
               '<td class="createuser-sr">' + (index + 1) + '</td>' +
               '<td><span class="createuser-who">' +
                 accessLink(u, u.full, ' is-name') +
               '</span></td>' +
               '<td>' + accessLink(u, u.user, '') + '</td>' +
               '<td class="createuser-c-email createuser-dim">' + esc(u.mail) + '</td>' +
               '<td class="createuser-role">' + esc(u.role) + '</td>' +
               '<td>' + hotelCount(u) + '</td>' +
               '<td style="text-align:center">' +
                 '<button type="button" class="createuser-toggle ' + (u.allow ? "is-on" : "is-off") + '"' +
                 ' data-act="toggle" aria-pressed="' + (u.allow ? "true" : "false") + '"' +
                 (canEdit ? '' : ' disabled') + '>' +
                   (u.allow ? "Allowed" : "Disallowed") +
                 '</button>' +
               '</td>' +
               '<td>' +
                 '<div class="createuser-opts">' +
                   '<button type="button" class="createuser-ico is-edit" data-act="edit" title="Edit user" aria-label="Edit user"' + (canEdit ? '' : ' disabled') + '>' + EDIT_SVG + '</button>' +
                   '<button type="button" class="createuser-ico is-del" data-act="del" title="Delete user" aria-label="Delete user"' + (canEdit ? '' : ' disabled') + '>' + DEL_SVG + '</button>' +
                 '</div>' +
               '</td>' +
             '</tr>';
    }).join("");
  }

  // ---------------------------------------------------------------- search

  var timer = null;
  if (search) {
    search.addEventListener("input", function () {
      clearBtn.hidden = search.value.length === 0;
      if (timer) { clearTimeout(timer); }
      timer = setTimeout(function () { term = trim(search.value); render(); }, 250);
    });
    search.addEventListener("keydown", function (e) { if (e.key === "Escape") { clearSearch(); } });
  }
  function clearSearch() {
    if (!search) { return; }
    if (timer) { clearTimeout(timer); timer = null; }
    search.value = ""; term = ""; clearBtn.hidden = true; render(); search.focus();
  }
  if (clearBtn) { clearBtn.addEventListener("click", clearSearch); }
  if (el("createuserEmptyClear")) { el("createuserEmptyClear").addEventListener("click", clearSearch); }

  // ---------------------------------------------------------------- sort + column hover

  var head = document.querySelector(".createuser-table thead");
  if (head) {
    head.addEventListener("click", function (e) {
      var button = closest(e.target, "[data-sort]");
      if (!button) { return; }
      var key = button.getAttribute("data-sort");
      if (sortKey === key) { sortDir = -sortDir; } else { sortKey = key; sortDir = 1; }
      paintSort();
      render();
    });
  }

  /* Column hover was removed on request (build 20261007b). The row hover is enough -
     a second tint on the whole column made the grid look busy. The <colgroup> that
     carried it is gone from the view too; widths live on the header cells. */

  // ---------------------------------------------------------------- password rules

  /* These are the four parts of the SERVER's expression, shown one by one. The last one
     matters: the server pattern is an ALLOW-LIST, so "Pass_w0rd-" lights the first four
     rules and is still refused. Without it the page would promise a password the save
     then rejects. */
  var RULES = [
    { label: "8+ characters",  test: function (v) { return v.length >= 8; } },
    { label: "letter",         test: function (v) { return /[a-zA-Z]/.test(v); } },
    { label: "number",         test: function (v) { return /\d/.test(v); } },
    { label: "symbol",         test: function (v) { return /[@$!%*?&_]/.test(v); } },
    { label: "allowed characters only",
      test: function (v) { return /^[A-Za-z\d@$!%*?&_]*$/.test(v); } }
  ];

  function passOk() {
    var v = fPass.value, i;
    for (i = 0; i < RULES.length; i++) { if (!RULES[i].test(v)) { return false; } }
    return true;
  }

  function paintRules() {
    var v = fPass.value, ok = passOk();
    el("createuserRules").innerHTML = RULES.map(function (r) {
      var hit = v.length > 0 && r.test(v);
      return '<span class="createuser-rule' + (hit ? " is-ok" : "") + '"><i>' + TICK_SVG + '</i>' + r.label + '</span>';
    }).join("");

    setClass(fPass, "is-bad", v.length > 0 && !ok);
    setClass(fPass, "is-good", v.length > 0 && ok);
    paintConfirm();
  }

  function paintConfirm() {
    var a = fPass.value, b = fConf.value, err = el("createuserConfirmErr");
    if (b.length === 0) { err.textContent = ""; setClass(fConf, "is-bad", false); setClass(fConf, "is-good", false); return; }
    if (a === b) { err.textContent = ""; setClass(fConf, "is-bad", false); setClass(fConf, "is-good", true); }
    else { err.textContent = "Passwords do not match."; setClass(fConf, "is-bad", true); setClass(fConf, "is-good", false); }
  }

  function setClass(node, name, on) {
    if (!node) { return; }
    var has = (" " + node.className + " ").indexOf(" " + name + " ") !== -1;
    if (on && !has) { node.className += " " + name; }
    if (!on && has) { node.className = trim((" " + node.className + " ").split(" " + name + " ").join(" ")); }
  }

  fPass.addEventListener("input", paintRules);
  fConf.addEventListener("input", paintConfirm);

  function eye(buttonId, inputId) {
    var button = el(buttonId);
    if (!button) { return; }
    button.addEventListener("click", function () {
      var input = el(inputId);
      var show = input.type === "password";
      input.type = show ? "text" : "password";
      this.setAttribute("aria-label", show ? "Hide password" : "Show password");
      input.focus();
    });
  }
  eye("createuserEye1", "createuserPassword");
  eye("createuserEye2", "createuserConfirm");

  /* Caps Lock silently breaks a password that looks right on screen as dots */
  function caps(inputId, flagId) {
    var input = el(inputId), flag = el(flagId);
    if (!input || !flag) { return; }
    function check(e) {
      if (!e.getModifierState) { return; }
      flag.hidden = !e.getModifierState("CapsLock");
    }
    input.addEventListener("keydown", check);
    input.addEventListener("keyup", check);
    input.addEventListener("blur", function () { flag.hidden = true; });
  }
  caps("createuserPassword", "createuserCaps1");
  caps("createuserConfirm", "createuserCaps2");

  // ---------------------------------------------------------------- permission

  function paintAllow() {
    setClass(allowChk, "is-on", allowOn);
    allowChk.setAttribute("aria-checked", allowOn ? "true" : "false");
  }
  allowChk.addEventListener("click", function () { if (!busy) { allowOn = !allowOn; paintAllow(); } });
  allowChk.addEventListener("keydown", function (e) {
    if ((e.key === " " || e.key === "Enter") && !busy) { e.preventDefault(); allowOn = !allowOn; paintAllow(); }
  });

  // ---------------------------------------------------------------- the sheet

  function clearErrors() {
    ["FullName", "UserName", "Email", "Role", "Password", "Hotels"].forEach(function (k) {
      var err = el("createuser" + k + "Err");
      if (err) { err.textContent = ""; }
      setClass(el("createuser" + k), "is-bad", false);
    });
    el("createuserConfirmErr").textContent = "";
    setClass(fConf, "is-bad", false);
    setClass(fPass, "is-bad", false);
  }

  function resetForm() {
    editing = null;
    loaded = null;
    fFull.value = ""; fUser.value = ""; fMail.value = ""; fRole.value = "";
    fPass.value = ""; fConf.value = "";
    fPass.type = "password"; fConf.type = "password";
    fUser.readOnly = false; fMail.readOnly = false;
    allowOn = false;
    setHotels([]);
    paintAllow(); paintRules(); clearErrors();

    saveText.textContent = "Create";
    saveIcon.innerHTML = PLUS_SVG;
    editPill.hidden = true;
    sheetTtl.textContent = "Add user";
    sheetSub.textContent = "Create a login and give it a role.";
    sheetHint.textContent = "The username cannot be changed once the user exists.";
    render();
  }

  var loaded = null;   // the row as it was when the sheet opened

  function dirty() {
    if (editing !== null) {
      if (fPass.value.length > 0 || fConf.value.length > 0) { return true; }
      if (!loaded) { return false; }
      // Full Name, Role and the permission are editable too - the first version only
      // watched the password and silently threw the rest away on Cancel
      return fFull.value !== loaded.full || fMail.value !== loaded.mail || fRole.value !== loaded.role || allowOn !== (loaded.allow === true) ||
             (hotelsOn && hotelsKnown && !sameHotels(pickedList(), loaded.hotels));
    }
    return fFull.value !== "" || fUser.value !== "" || fMail.value !== "" ||
           fRole.value !== "" || fPass.value !== "" || fConf.value !== "" || allowOn ||
           (hotelsOn && pickedList().length > 0);
  }

  function openSheet() {
    sheetOpener = document.activeElement;
    sheetVeil.hidden = false;
    sheet.hidden = false;
    root.setAttribute("aria-hidden", "true");
    document.addEventListener("keydown", sheetKeys);
    (editing === null ? fFull : fPass).focus();
  }

  function closeSheet() {
    sheet.hidden = true;
    sheetVeil.hidden = true;
    root.removeAttribute("aria-hidden");
    document.removeEventListener("keydown", sheetKeys);
    var back = sheetOpener;
    var wasEditing = editing;
    resetForm();

    // the opener may have been destroyed by a repaint; fall back to the same row's pencil
    if (back && document.body.contains(back) && back.focus) { back.focus(); }
    else if (wasEditing) {
      var again = body.querySelector('[data-hid="' + cssQuote(wasEditing) + '"] [data-act="edit"]');
      if (again) { again.focus(); } else if (addBtn) { addBtn.focus(); }
    }
    else if (addBtn) { addBtn.focus(); }

    sheetOpener = null;
  }

  function askClose() {
    if (busy) { return; }
    if (!dirty()) { closeSheet(); return; }
    confirmBox({
      tone: "blue",
      title: "Discard this user?",
      lead: "The form has unsaved changes",
      bodyHtml: "Nothing has been saved yet. Close the form and lose what you typed?",
      ok: "Discard",
      okClass: "is-primary",
      run: closeSheet
    });
  }

  function sheetKeys(e) {
    // Escape closes the sheet, but only when no dialog is sitting on top of it
    if (e.key === "Escape" && !modalOpen) { e.preventDefault(); askClose(); return; }
    if (e.key !== "Tab" || modalOpen) { return; }

    var stops = sheet.querySelectorAll("button, input, select, [tabindex]");
    var live = [], i;
    for (i = 0; i < stops.length; i++) {
      if (stops[i].offsetParent !== null && !stops[i].disabled) { live.push(stops[i]); }
    }
    if (live.length === 0) { return; }

    var first = live[0], last = live[live.length - 1];
    if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
    else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
  }

  if (addBtn) {
    addBtn.addEventListener("click", function () {
      if (!canEdit) { return; }
      resetForm();
      openSheet();
    });
  }
  el("createuserSheetX").addEventListener("click", askClose);
  cancelBtn.addEventListener("click", askClose);
  sheetVeil.addEventListener("click", askClose);

  function loadUser(hid) {
    var u = find(hid);
    if (!u) { return; }

    editing = hid;
    loaded = u;
    setHotels(u.hotels);
    fFull.value = u.full; fUser.value = u.user; fMail.value = u.mail;
    fRole.value = u.role;
    // a role that was deleted since the page loaded leaves the select on the caption
    if (fRole.value !== u.role) { fRole.value = ""; }
    fPass.value = ""; fConf.value = "";
    fPass.type = "password"; fConf.type = "password";
    // v2.3: the email / phone can be changed on an edit; only the username is fixed
    fUser.readOnly = true; fMail.readOnly = false;
    allowOn = u.allow === true;
    paintAllow(); paintRules(); clearErrors();

    saveText.textContent = "Update";
    saveIcon.innerHTML = SAVE_SVG;
    editPill.hidden = false;
    sheetTtl.textContent = u.full || u.user;
    sheetSub.textContent = u.user + "  -  " + u.role;
    sheetHint.textContent = "Leave the password blank to keep the current one.";
    // openSheet() captures document.activeElement, and render() replaces the row that
    // holds it - so the capture has to happen first
    openSheet();
    render();
  }

  // Enter anywhere in the form does what the visible button says
  [fFull, fUser, fMail, fPass, fConf].forEach(function (input) {
    input.addEventListener("keydown", function (e) {
      if (e.key === "Enter") { e.preventDefault(); saveBtn.click(); }
    });
  });

  // ---------------------------------------------------------------- transport

  function request(url, payload, done) {
    var finished = false;
    function once(result) { if (!finished) { finished = true; done(result); } }

    var xhr = new XMLHttpRequest();
    xhr.open("POST", url, true);
    xhr.timeout = 60000;
    xhr.setRequestHeader("X-Requested-With", "XMLHttpRequest");
    xhr.setRequestHeader("Content-Type", "application/json; charset=UTF-8");
    if (tokenHeader && tokenValue) { xhr.setRequestHeader(tokenHeader, tokenValue); }

    xhr.onload = function () {
      var landed = xhr.responseURL || "";
      if (xhr.status >= 200 && xhr.status < 300) {
        try { once(JSON.parse(xhr.responseText || "{}")); return; }
        catch (e) { /* a login page served with 200 is not JSON */ }
      }
      // a sign-in redirect lands on a different URL; "try again later" there would send
      // the user round in circles
      var looksLikeLogin = landed && landed.indexOf(url) === -1;
      once({
        ok: false,
        message: looksLikeLogin
          ? "Your session expired. Please sign in again."
          : "Something went wrong. Please try again later."
      });
    };
    xhr.onerror = function () { once({ ok: false, message: "The server could not be reached. Check your connection." }); };
    xhr.ontimeout = function () { once({ ok: false, message: "The server took too long to answer. Nothing was changed." }); };

    xhr.send(JSON.stringify(payload));
  }

  /* render() replaces the tbody, so the button that was just pressed is detached and
     focus falls back to <body>. Put it back on the same row. */
  function refocus(hid, act) {
    var again = body.querySelector('[data-hid="' + cssQuote(hid) + '"] [data-act="' + act + '"]');
    if (again) { again.focus(); }
  }

  function refocusNear() {
    var first = body.querySelector("[data-act='edit']");
    if (first) { first.focus(); } else if (addBtn) { addBtn.focus(); }
  }

  function setBusy(on) {
    busy = on;
    saveBtn.disabled = on || !canEdit;
    cancelBtn.disabled = on;
    if (addBtn) { addBtn.disabled = on || !canEdit; }
  }

  /* every write answers with the whole grid, so this is the ONLY place USERS changes */
  function applyResult(result) {
    if (result.rows) { USERS = result.rows; }
    if (result.roles) {
      ROLES = result.roles;
      var keep = fRole.value;
      fRole.innerHTML = '<option value="">-- Select Role --</option>' +
        ROLES.map(function (r) { return '<option value="' + esc(r.role) + '">' + esc(r.role) + '</option>'; }).join("");
      fRole.value = keep;
    }
    render();
  }

  // ---------------------------------------------------------------- save

  function validate() {
    clearErrors();
    var bad = false;

    if (trim(fUser.value) === "") { fail("UserName", "Username is required."); bad = true; }
    if (trim(fMail.value) === "") { fail("Email", "Email or phone is required."); bad = true; }
    if (fRole.value === "") { fail("Role", "Choose a role."); bad = true; }
    if (hotelsOn && hotelsKnown && pickedList().length === 0) { fail("Hotels", "Pick at least one hotel."); bad = true; }

    var needsPassword = editing === null || fPass.value.length > 0 || fConf.value.length > 0;
    if (needsPassword) {
      if (!passOk()) { setClass(fPass, "is-bad", true); bad = true; }
      if (fPass.value !== fConf.value) {
        el("createuserConfirmErr").textContent = "Passwords do not match.";
        setClass(fConf, "is-bad", true);
        bad = true;
      }
    }
    return !bad;
  }

  /* The server answers with a field NAME; the view's ids do not match it one for one. */
  var FIELD_IDS = {
    "FullName": "FullName",
    "UserName": "UserName",
    "Email": "Email",
    "Role": "Role",
    "Password": "Password",
    "ConfirmPassword": "Confirm",
    "Hotels": "Hotels"
  };

  function fail(key, message) {
    var id = Object.prototype.hasOwnProperty.call(FIELD_IDS, key) ? FIELD_IDS[key] : key;
    var err = el("createuser" + id + "Err");
    if (err) { err.textContent = message; }
    setClass(el("createuser" + id), "is-bad", true);
  }

  saveBtn.addEventListener("click", function () {
    if (busy || !canEdit) { return; }
    if (!validate()) { toast("bad", "Not saved", "Check the fields marked in red."); return; }

    var isNew = editing === null;
    var label = trim(fUser.value);

    setBusy(true);
    request(urlSave, {
      hid: editing || "",
      fullName: fFull.value,
      userName: fUser.value,
      email: fMail.value,
      role: fRole.value,
      password: fPass.value,
      confirmPassword: fConf.value,
      allowHotelPages: allowOn,
      // null leaves the hotels alone (hotels not shown, or not readable for this user)
      hotels: hotelsOn && hotelsKnown ? pickedList() : null
    }, function (result) {
      setBusy(false);
      if (!result || !result.ok) {
        if (result && result.field) { fail(result.field, result.message); }
        toast("bad", "Not saved", (result && result.message) || "Nothing was changed.");
        return;
      }
      applyResult(result);
      closeSheet();
      toast("ok", isNew ? "User created" : "User updated",
            isNew ? (label + " can now sign in.") : (label + " was saved."));
      if (result.warning) { toast("bad", "Hotels not saved", result.warning); }
      // what a new user was given without being asked (Change Property)
      if (result.auto) {
        toast(result.autoOk ? "ok" : "bad", result.autoOk ? "Change Property allocated" : "Change Property not allocated", result.auto);
      }
      announce("createuser:saved", { isNew: isNew, user: label });
    });
  });

  // ---------------------------------------------------------------- row actions

  body.addEventListener("click", function (e) {
    var button = closest(e.target, "[data-act]");
    if (!button || button.disabled || busy) { return; }

    var row = closest(button, "tr");
    var hid = row.getAttribute("data-hid");
    var act = button.getAttribute("data-act");
    var u = find(hid);
    if (!u) { return; }

    if (act === "edit") { loadUser(hid); return; }

    if (act === "toggle") {
      setBusy(true);
      button.disabled = true;
      request(urlToggle, { hid: hid }, function (result) {
        setBusy(false);
        if (!result || !result.ok) {
          button.disabled = false;
          toast("bad", "Not saved", (result && result.message) || "Nothing was changed.");
          return;
        }
        applyResult(result);
        refocus(hid, "toggle");
        var now = find(hid);
        toast("ok", now && now.allow ? "Hotel pages allowed" : "Hotel pages disallowed", u.full + " updated.");
      });
      return;
    }

    if (act === "del") {
      confirmBox({
        tone: "red",
        title: "Delete this user?",
        lead: u.full + "  -  " + u.user,
        bodyHtml: "The login is removed and cannot sign in again. This cannot be undone.",
        ok: "Delete",
        okClass: "is-danger",
        run: function () {
          setBusy(true);
          request(urlDelete, { hid: hid }, function (result) {
            setBusy(false);
            if (!result || !result.ok) { toast("bad", "Not deleted", (result && result.message) || "Nothing was changed."); return; }
            applyResult(result);
            if (editing === hid) { closeSheet(); } else { refocusNear(); }
            toast("ok", "User deleted", u.full + " was removed.");
          });
        }
      });
    }
  });

  // ---------------------------------------------------------------- role dialogs

  function pageOptions() {
    return '<option value="">--Select--</option>' +
           PAGES.map(function (p) {
             return '<option value="' + esc(p.page) + '">' + esc(p.menu || p.page) + '</option>';
           }).join("");
  }
  function roleOptions() {
    return '<option value="">--Select--</option>' +
           ROLES.map(function (r) { return '<option value="' + esc(r.role) + '">' + esc(r.role) + '</option>'; }).join("");
  }

  el("createuserAddRole").addEventListener("click", function () {
    if (!canEdit || busy) { return; }
    confirmBox({
      tone: "blue",
      title: "Add role",
      lead: "Create a role and give it a home page",
      ok: "Add role",
      okClass: "is-primary",
      keepOpen: true,
      bodyHtml:
        '<div class="createuser-field">' +
          '<label class="createuser-label" for="createuserNewRole">Role <sup>*</sup></label>' +
          '<input class="createuser-input" id="createuserNewRole" maxlength="40" />' +
        '</div>' +
        '<div class="createuser-field">' +
          '<label class="createuser-label" for="createuserNewHome">Home Page <sup>*</sup></label>' +
          '<div class="createuser-wrap">' +
            '<select class="createuser-select" id="createuserNewHome">' + pageOptions() + '</select>' + CARET +
          '</div>' +
        '</div>' +
        '<div class="createuser-modal-note" id="createuserRoleNote"></div>',
      run: function (box, close, lock) {
        var name = trim(box.querySelector("#createuserNewRole").value);
        var home = box.querySelector("#createuserNewHome").value;
        var note = box.querySelector("#createuserRoleNote");

        if (name === "" || home === "") {
          note.className = "createuser-modal-note is-bad";
          note.textContent = "Enter a role and choose a home page.";
          return;
        }

        lock(true);
        request(urlAddRole, { role: name, homePage: home }, function (result) {
          lock(false);
          if (!result || !result.ok) {
            note.className = "createuser-modal-note is-bad";
            note.textContent = (result && result.message) || "Nothing was changed.";
            return;
          }
          applyResult(result);
          fRole.value = name;
          close();
          toast("ok", "Role added", name + " was created.");
        });
      }
    });
  });

  el("createuserEditRole").addEventListener("click", function () {
    if (!canEdit || busy) { return; }
    confirmBox({
      tone: "blue",
      title: "Edit role",
      lead: "Change which page a role opens on",
      ok: "Update",
      okClass: "is-primary",
      keepOpen: true,
      bodyHtml:
        '<div class="createuser-field">' +
          '<label class="createuser-label" for="createuserPickRole">Role <sup>*</sup></label>' +
          '<div class="createuser-wrap">' +
            '<select class="createuser-select" id="createuserPickRole">' + roleOptions() + '</select>' + CARET +
          '</div>' +
        '</div>' +
        '<div class="createuser-field">' +
          '<label class="createuser-label" for="createuserPickHome">Home Page <sup>*</sup></label>' +
          '<div class="createuser-wrap">' +
            '<select class="createuser-select" id="createuserPickHome">' + pageOptions() + '</select>' + CARET +
          '</div>' +
        '</div>' +
        '<div class="createuser-modal-note" id="createuserEditNote"></div>',
      run: function (box, close, lock) {
        var role = box.querySelector("#createuserPickRole").value;
        var home = box.querySelector("#createuserPickHome").value;
        var note = box.querySelector("#createuserEditNote");

        if (role === "" || home === "") {
          note.className = "createuser-modal-note is-bad";
          note.textContent = "Select a role and a home page.";
          return;
        }

        lock(true);
        request(urlEditRole, { role: role, homePage: home }, function (result) {
          lock(false);
          if (!result || !result.ok) {
            note.className = "createuser-modal-note is-bad";
            note.textContent = (result && result.message) || "Nothing was changed.";
            return;
          }
          applyResult(result);
          close();
          toast("ok", "Role updated", role + " was saved.");
        });
      }
    });
  });

  // ---------------------------------------------------------------- toasts

  var TIC = {
    ok:  '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M8 12.5l2.5 2.5L16 9.5"/></svg>',
    bad: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round"><circle cx="12" cy="12" r="9"/><path d="M12 7v6M12 16.5v.01"/></svg>'
  };

  function toast(kind, head2, text) {
    if (!toasts) { return; }
    var node = document.createElement("div");
    node.className = "createuser-toast is-" + kind;
    node.setAttribute("role", kind === "bad" ? "alert" : "status");

    // in the DOM first, filled on the next tick: a live region whose content is already
    // present when it is inserted is not announced by most screen readers
    toasts.appendChild(node);
    setTimeout(function () {
      node.innerHTML = '<span class="createuser-tic">' + TIC[kind] + '</span>' +
                       '<span><b>' + esc(head2) + '</b>' + esc(text) + '</span>';
    }, 0);

    setTimeout(function () { if (node.parentNode) { node.parentNode.removeChild(node); } }, 4200);
  }

  // ---------------------------------------------------------------- dialog

  /* options.bodyHtml is the ONE field inserted as markup; every caller must esc()
     anything that came from the server before it goes in. okClass is whitelisted so it
     can never carry an attribute. */
  var OK_CLASSES = { "is-primary": 1, "is-danger": 1, "is-ghost": 1 };

  function confirmBox(o) {
    if (modalOpen) { return; }
    modalOpen = true;

    var opener = document.activeElement;
    var okClass = OK_CLASSES[o.okClass] ? o.okClass : "is-primary";

    var veil = document.createElement("div");
    veil.className = "createuser-veil";

    var box = document.createElement("div");
    box.className = "createuser-modal";
    box.setAttribute("role", "dialog");
    box.setAttribute("aria-modal", "true");
    box.setAttribute("aria-labelledby", "createuserModalTitle");
    box.innerHTML =
      '<div class="createuser-modal-head">' +
        '<span class="createuser-warn' + (o.tone === "blue" ? " is-blue" : "") + '">' +
          '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3l9.5 17h-19L12 3z"/><path d="M12 9v5M12 17.2v.01"/></svg>' +
        '</span>' +
        '<div><h3 id="createuserModalTitle">' + esc(o.title) + '</h3><p>' + esc(o.lead) + '</p></div>' +
        '<span class="createuser-sp"></span>' +
        '<button type="button" class="createuser-close" data-x aria-label="Close">' +
          '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round"><path d="M6 6l12 12M18 6L6 18"/></svg>' +
        '</button>' +
      '</div>' +
      '<div class="createuser-modal-body">' + o.bodyHtml + '</div>' +
      '<div class="createuser-modal-foot">' +
        '<button type="button" class="createuser-btn is-ghost" data-x>Cancel</button>' +
        '<button type="button" class="createuser-btn ' + okClass + '" data-ok>' + esc(o.ok) + '</button>' +
      '</div>';

    document.body.appendChild(veil);
    document.body.appendChild(box);

    var locked = false;

    function lock(on) {
      locked = on;
      var controls = box.querySelectorAll("button, input, select"), i;
      for (i = 0; i < controls.length; i++) { controls[i].disabled = on; }
    }

    function close() {
      if (veil.parentNode) { veil.parentNode.removeChild(veil); }
      if (box.parentNode) { box.parentNode.removeChild(box); }
      document.removeEventListener("keydown", onKey);
      sheet.removeAttribute("aria-hidden");
      if (sheet.hidden) { root.removeAttribute("aria-hidden"); }
      modalOpen = false;
      if (opener && opener.focus) { opener.focus(); }
    }

    function onKey(e) {
      if (locked) { return; }
      if (e.key === "Escape") { close(); return; }
      if (e.key !== "Tab") { return; }

      var stops = box.querySelectorAll("button, input, select");
      if (stops.length === 0) { return; }
      var first = stops[0], last = stops[stops.length - 1];
      if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
      else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
    }

    root.setAttribute("aria-hidden", "true");
    if (!sheet.hidden) { sheet.setAttribute("aria-hidden", "true"); }
    document.addEventListener("keydown", onKey);
    veil.addEventListener("click", function () { if (!locked) { close(); } });

    var closers = box.querySelectorAll("[data-x]"), i;
    for (i = 0; i < closers.length; i++) {
      closers[i].addEventListener("click", function () { if (!locked) { close(); } });
    }

    var okButton = box.querySelector("[data-ok]");
    okButton.addEventListener("click", function () {
      if (locked) { return; }
      if (o.keepOpen) { o.run(box, close, lock); } else { close(); o.run(); }
    });

    var firstField = box.querySelector("input, select");
    (firstField || okButton).focus();
  }

  // ---------------------------------------------------------------- start

  if (!canEdit && addBtn) { addBtn.disabled = true; }
  resetForm();
  paintSort();
  render();

  if (skeleton && tableWrap) {
    skeleton.hidden = true;
    tableWrap.hidden = false;
  }
}());
