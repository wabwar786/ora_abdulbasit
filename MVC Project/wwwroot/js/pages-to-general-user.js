/* ===================================================================================
   PagesToGeneralUser  -  wwwroot/js/pages-to-general-user.js
   Build 20261006b

   ES5 only, no framework, no library, no CDN. Every id and class starts with
   pagestogeneraluser.

   The page rows and the users travel with the page as JSON, so searching, filtering and
   ticking never touch the server. The old page posted the whole form back on every
   dropdown change and re-rendered all 158 cards; here changing the preview user costs
   one small GET that returns page names only.
   =================================================================================== */
(function () {
  "use strict";

  var root = document.getElementById("pagestogeneraluserRoot");
  if (!root) { return; }

  // ---------------------------------------------------------------- config

  var canEdit    = root.getAttribute("data-can-edit") === "1";
  var tokenHeader = root.getAttribute("data-token-header") || "";
  var tokenValue  = root.getAttribute("data-token") || "";
  var urlAllocated = root.getAttribute("data-url-allocated") || "";
  var urlAllocate  = root.getAttribute("data-url-allocate") || "";
  var urlRemove    = root.getAttribute("data-url-remove") || "";

  function readJson(id) {
    var el = document.getElementById(id);
    if (!el) { return []; }
    try {
      var parsed = JSON.parse(el.textContent || el.innerText || "[]");
      return Object.prototype.toString.call(parsed) === "[object Array]" ? parsed : [];
    } catch (e) {
      return [];
    }
  }

  var PAGES = readJson("pagestogeneraluserPagesData");
  var USERS = readJson("pagestogeneraluserUsersData");

  // ---------------------------------------------------------------- elements

  function el(id) { return document.getElementById(id); }

  var host      = el("pagestogeneraluserHost");
  var noPages   = el("pagestogeneraluserNoPages");
  var termOut   = el("pagestogeneraluserTerm");
  var search    = el("pagestogeneraluserSearch");
  var clearBtn  = el("pagestogeneraluserClear");
  var shownTx   = el("pagestogeneraluserShown");
  var preview   = el("pagestogeneraluserPreview");
  var who       = el("pagestogeneraluserWho");
  var hint      = el("pagestogeneraluserHint");
  var initials  = el("pagestogeneraluserInitials");
  var whoName   = el("pagestogeneraluserWhoName");
  var whoSub    = el("pagestogeneraluserWhoSub");
  var hasPill   = el("pagestogeneraluserHasPill");
  var pagePill  = el("pagestogeneraluserPagePill");
  var pageFoot  = el("pagestogeneraluserPageFoot");
  var userHost  = el("pagestogeneraluserUsers");
  var userPill  = el("pagestogeneraluserUserPill");
  var summary   = el("pagestogeneraluserSummary");
  var delBtn    = el("pagestogeneraluserDel");
  var allocBtn  = el("pagestogeneraluserAllocSel");
  var allAllBtn = el("pagestogeneraluserAllocAll");
  var toasts    = el("pagestogeneraluserToasts");

  // the error view of the page renders none of these
  if (!host || !userHost || !preview) { return; }

  // ---------------------------------------------------------------- state

  /* Object.create(null), not {}: these are indexed by strings that come out of
     AddMenuTB and Hms_accounts. With a plain object a page named "toString" or
     "constructor" reads back the inherited function - truthy - so the row could never be
     ticked and every count was off by one. */
  function bag() { return Object.create(null); }

  var pagePicked = bag();   // page_name -> true
  var userPicked = bag();   // user id   -> true
  var allocated  = bag();   // page_name -> true, for the preview user
  var term = "";
  var busy = false;
  var modalOpen = false;
  var previewSeq = 0;

  // ---------------------------------------------------------------- helpers

  function esc(value) {
    return String(value === null || value === undefined ? "" : value)
      .replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;").replace(/'/g, "&#39;");
  }
  function count(map) { var n = 0, k; for (k in map) { if (map[k]) { n++; } } return n; }
  function keys(map) { var out = [], k; for (k in map) { if (map[k]) { out.push(k); } } return out; }
  function plural(n, word) { return n + " " + word + (n === 1 ? "" : "s"); }

  /* AddMenuTB can hold two menu entries that point at the same page_name, and
     PagesToGeneralUsersTB is keyed on (account_user_id, page_name) - so the two rows are
     ONE permission. Every count on screen is therefore a count of distinct page names,
     which is also what the server reports back after a save. */
  function distinct(rows, onlyPicked) {
    var seen = bag(), n = 0, i, key;
    for (i = 0; i < rows.length; i++) {
      key = rows[i].page;
      if (seen[key]) { continue; }
      if (onlyPicked && !pagePicked[key]) { continue; }
      seen[key] = true;
      n++;
    }
    return n;
  }

  function ini(name) {
    var parts = String(name || "").replace(/[^A-Za-z ]/g, " ").replace(/\s+/g, " ").trim().split(" ");
    var out = "", i;
    for (i = 0; i < parts.length && out.length < 2; i++) {
      if (parts[i]) { out += parts[i].charAt(0).toUpperCase(); }
    }
    return out || "U";
  }

  var TICK = '<svg width="10" height="10" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="3.4" stroke-linecap="round" stroke-linejoin="round"><path d="M4 12.5l5.5 5.5L20 7"/></svg>';
  var MINI = '<svg width="9" height="9" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="3.6" stroke-linecap="round" stroke-linejoin="round"><path d="M4 12.5l5.5 5.5L20 7"/></svg>';
  var DASH = '<svg width="10" height="10" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="3.6" stroke-linecap="round"><path d="M6 12h12"/></svg>';

  /* one inline icon per category, matched on the category name. A category that is not
     listed gets the folder, so adding one to AddMenuTB needs no code change. */
  var CAT_ICONS = {
    "dashboard":       '<path d="M3 3h7v8H3zM14 3h7v5h-7zM14 11h7v10h-7zM3 14h7v7H3z"/>',
    "front office":    '<path d="M4 18h16"/><path d="M5 18v-4a7 7 0 0 1 14 0v4"/><path d="M12 4v3"/><path d="M10 21h4"/>',
    "housekeeping":    '<path d="M3 18v-5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2v5"/><path d="M3 18v2M21 18v2"/><path d="M7 11V8a1 1 0 0 1 1-1h3a1 1 0 0 1 1 1v3"/>',
    "accounts":        '<rect x="2.5" y="5" width="19" height="14" rx="2.5"/><path d="M2.5 10h19"/><path d="M6 15h4"/>',
    "channel manager": '<circle cx="6" cy="12" r="2.6"/><circle cx="18" cy="6" r="2.6"/><circle cx="18" cy="18" r="2.6"/><path d="M8.3 10.8l7.4-3.6M8.3 13.2l7.4 3.6"/>',
    "council":         '<path d="M3 10l9-6 9 6"/><path d="M5 10v9M19 10v9M9.5 10v9M14.5 10v9"/><path d="M3 21h18"/>',
    "reports":         '<path d="M3 21h18"/><path d="M6 21V11M11 21V5M16 21v-7M21 21v-4"/>',
    "setup":           '<circle cx="12" cy="12" r="3.2"/><path d="M12 2.5v3M12 18.5v3M2.5 12h3M18.5 12h3M5.2 5.2l2.1 2.1M16.7 16.7l2.1 2.1M18.8 5.2l-2.1 2.1M7.3 16.7l-2.1 2.1"/>',
    "administration":  '<path d="M12 3l8 3.5v5c0 4.6-3.2 8.6-8 9.5-4.8-.9-8-4.9-8-9.5v-5z"/><path d="M9.2 12.2l2 2 3.6-3.9"/>'
  };
  var CAT_DEFAULT = '<path d="M3 7.5a2 2 0 0 1 2-2h4l2 2.5h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/>';

  function catIcon(name) {
    var key = String(name).replace(/^\s+|\s+$/g, "").toLowerCase();
    var body = Object.prototype.hasOwnProperty.call(CAT_ICONS, key) ? CAT_ICONS[key] : CAT_DEFAULT;
    return '<span class="pagestogeneraluser-catic" aria-hidden="true">' +
             '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" ' +
             'stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round">' + body + '</svg>' +
           '</span>';
  }

  /* only the two exceptions carry a dot. A normal page gets an empty slot of the same
     width, so every name still starts on the same x. */
  function markOf(page) {
    if (page.show === "0") {
      return '<i class="pagestogeneraluser-mark is-restricted" role="img" aria-label="Restricted" title="Restricted"></i>';
    }
    if (String(page.cat || "").toLowerCase() === "council") {
      return '<i class="pagestogeneraluser-mark is-council" role="img" aria-label="Council" title="Council"></i>';
    }
    return '<i class="pagestogeneraluser-mark is-none" aria-hidden="true"></i>';
  }

  function visible() {
    if (!term) { return PAGES.slice(); }
    var t = term.toLowerCase();
    var out = [], i, p;
    for (i = 0; i < PAGES.length; i++) {
      p = PAGES[i];
      if ((p.menu + " " + p.page + " " + p.cat + " " + p.loc).toLowerCase().indexOf(t) !== -1) { out.push(p); }
    }
    return out;
  }

  // ---------------------------------------------------------------- render

  function pageRow(p) {
    var on = pagePicked[p.page] === true;
    return '<div class="pagestogeneraluser-row' + (on ? " is-checked" : "") + '" role="checkbox" tabindex="0"' +
           ' aria-checked="' + (on ? "true" : "false") + '" data-page="' + esc(p.page) + '"' +
           ' title="' + esc(p.menu + "  -  " + p.page) + '">' +
             '<span class="pagestogeneraluser-cb" aria-hidden="true">' + TICK + '</span>' +
             markOf(p) +
             '<span class="pagestogeneraluser-rname">' + esc(p.menu) + '</span>' +
             '<span class="pagestogeneraluser-rfile">' + esc(p.page) + '</span>' +
             '<span class="pagestogeneraluser-sep">&middot;</span>' +
             '<span class="pagestogeneraluser-rloc">' + esc(p.loc) + '</span>' +
             (allocated[p.page]
               ? '<span class="pagestogeneraluser-has" title="Already allocated to the preview user">' + MINI + '</span>'
               : '') +
             '<span class="pagestogeneraluser-rsp"></span>' +
           '</div>';
  }

  function renderPages() {
    var rows = visible(), i, p, key;
    var shownPages = distinct(rows, false);
    if (shownTx) { shownTx.textContent = plural(shownPages, "page") + (term ? " found" : ""); }

    if (rows.length === 0) {
      host.innerHTML = "";
      host.hidden = true;
      if (termOut) { termOut.textContent = term; }
      if (noPages) { noPages.hidden = false; }
      paintPages(0);
      return;
    }
    host.hidden = false;
    if (noPages) { noPages.hidden = true; }

    var order = [], map = bag();
    for (i = 0; i < rows.length; i++) {
      p = rows[i];
      key = String(p.cat || "").replace(/^\s+|\s+$/g, "") || "Other";
      if (!map[key]) { map[key] = []; order.push(key); }
      map[key].push(p);
    }
    order.sort(function (a, b) { return a.localeCompare(b); });

    var html = "", k, list, hit, state, j;
    for (k = 0; k < order.length; k++) {
      list = map[order[k]];
      hit = distinct(list, true);
      var total = distinct(list, false);
      state = hit === 0 ? "" : (hit === total ? " is-all" : " is-some");

      html += '<section class="pagestogeneraluser-cat">' +
                '<div class="pagestogeneraluser-cathead" role="checkbox" tabindex="0" data-cat="' + esc(order[k]) + '"' +
                ' aria-checked="' + (hit === total ? "true" : (hit === 0 ? "false" : "mixed")) + '">' +
                  '<span class="pagestogeneraluser-cb' + state + '" aria-hidden="true">' +
                    (state === " is-some" ? DASH : TICK) +
                  '</span>' +
                  catIcon(order[k]) +
                  '<span class="pagestogeneraluser-catname">' + esc(order[k]) + '</span>' +
                  '<span class="pagestogeneraluser-catn' + (hit > 0 ? " is-some" : "") + '">' +
                    (hit > 0 ? hit + " / " + total : total) +
                  '</span>' +
                '</div>' +
                '<div class="pagestogeneraluser-rows">';
      for (j = 0; j < list.length; j++) { html += pageRow(list[j]); }
      html += '</div></section>';
    }

    var scroller = document.getElementById("pagestogeneraluserScroll");
    var top = scroller ? scroller.scrollTop : 0;
    host.innerHTML = html;
    if (scroller) { scroller.scrollTop = top; }
    paintPages(shownPages);
  }

  function paintPages(shown) {
    var n = count(pagePicked);
    if (pagePill) {
      pagePill.textContent = n + " selected";
      pagePill.className = "pagestogeneraluser-pill" + (n > 0 ? "" : " is-mute");
    }
    if (pageFoot) {
      pageFoot.innerHTML = "<b>" + n + "</b> of <b>" + shown + "</b> page" + (shown === 1 ? "" : "s") +
                           (term ? " shown" : "") + " selected";
    }
    if (delBtn) { delBtn.disabled = busy || !canEdit || preview.value === "0" || n === 0; }
    // the button only ever ticks what the filter shows, so it must not say "all"
    if (allPagesBtn) { allPagesBtn.textContent = term ? "Select all shown" : "Select all pages"; }
    paintSummary();
  }

  function renderUsers() {
    var html = "", i, u, on, isPrev;
    for (i = 0; i < USERS.length; i++) {
      u = USERS[i];
      on = userPicked[u.id] === true;
      isPrev = preview.value === u.id;
      html += '<span class="pagestogeneraluser-chip' + (on ? " is-checked" : "") + (isPrev ? " is-preview" : "") +
              '" role="checkbox" tabindex="0" aria-checked="' + (on ? "true" : "false") +
              '" data-user="' + esc(u.id) + '" title="' + esc(u.name + (u.sub ? "  -  " + u.sub : "")) +
              (isPrev ? "  (previewing)" : "") + '">' +
                '<span class="pagestogeneraluser-uav" aria-hidden="true">' + (on ? TICK : esc(ini(u.name))) + '</span>' +
                '<span class="pagestogeneraluser-chip-name">' + esc(u.name) + '</span>' +
              '</span>';
    }
    userHost.innerHTML = html;
    paintUsers();
  }

  function paintUsers() {
    var n = count(userPicked);
    if (userPill) {
      userPill.textContent = n + " selected";
      userPill.className = "pagestogeneraluser-pill" + (n > 0 ? "" : " is-mute");
    }
    paintSummary();
  }

  function paintSummary() {
    var p = count(pagePicked), u = count(userPicked);
    if (summary) {
      summary.innerHTML = "<b>" + p + "</b> page" + (p === 1 ? "" : "s") +
                          ' <span class="pagestogeneraluser-arrow">&rarr;</span> ' +
                          "<b>" + u + "</b> user" + (u === 1 ? "" : "s");
    }
    if (allocBtn)  { allocBtn.disabled  = busy || !canEdit || p === 0 || u === 0; }
    if (allAllBtn) { allAllBtn.disabled = busy || !canEdit || p === 0; }
  }

  // ---------------------------------------------------------------- search

  var timer = null;
  if (search) {
    search.addEventListener("input", function () {
      if (clearBtn) { clearBtn.hidden = search.value.length === 0; }
      if (timer) { clearTimeout(timer); }
      timer = setTimeout(function () { term = search.value.replace(/^\s+|\s+$/g, ""); renderPages(); }, 250);
    });
    search.addEventListener("keydown", function (e) { if (e.key === "Escape") { clearSearch(); } });
  }
  function clearSearch() {
    if (!search) { return; }
    if (timer) { clearTimeout(timer); timer = null; }
    search.value = ""; term = "";
    if (clearBtn) { clearBtn.hidden = true; }
    renderPages();
    search.focus();
  }
  if (clearBtn) { clearBtn.addEventListener("click", clearSearch); }
  if (el("pagestogeneraluserNoClear")) { el("pagestogeneraluserNoClear").addEventListener("click", clearSearch); }

  // ---------------------------------------------------------------- picking

  function flip(map, key) { if (map[key]) { delete map[key]; } else { map[key] = true; } }

  function closest(node, selector) {
    while (node && node.nodeType === 1) {
      if (node.matches ? node.matches(selector) : false) { return node; }
      node = node.parentNode;
    }
    return null;
  }

  function toggleCat(cat) {
    var list = visible(), i, mine = [], hit = 0;
    for (i = 0; i < list.length; i++) {
      if ((String(list[i].cat || "").replace(/^\s+|\s+$/g, "") || "Other") === cat) {
        mine.push(list[i]);
        if (pagePicked[list[i].page]) { hit++; }
      }
    }
    for (i = 0; i < mine.length; i++) {
      if (hit === 0) { pagePicked[mine[i].page] = true; } else { delete pagePicked[mine[i].page]; }
    }
    renderPages();
  }

  /* renderPages() replaces host.innerHTML, which destroys the focused row. Without this
     a keyboard user can tick exactly one row and then falls back to <body>. */
  function quote(value) { return String(value).replace(/(["\\])/g, "\\$1"); }

  function refocus(selector) {
    var node = host.querySelector(selector);
    if (node) { node.focus(); }
  }

  function hitRow(target) {
    var head = closest(target, ".pagestogeneraluser-cathead");
    if (head) {
      var cat = head.getAttribute("data-cat");
      toggleCat(cat);
      refocus('.pagestogeneraluser-cathead[data-cat="' + quote(cat) + '"]');
      return true;
    }
    var row = closest(target, ".pagestogeneraluser-row");
    if (row) {
      var name = row.getAttribute("data-page");
      flip(pagePicked, name);
      renderPages();
      refocus('.pagestogeneraluser-row[data-page="' + quote(name) + '"]');
      return true;
    }
    return false;
  }

  host.addEventListener("click", function (e) { hitRow(e.target); });
  host.addEventListener("keydown", function (e) {
    if (e.key !== " " && e.key !== "Enter") { return; }
    if (hitRow(e.target)) { e.preventDefault(); }
  });

  function hitChip(target) {
    var chip = closest(target, ".pagestogeneraluser-chip");
    if (!chip) { return false; }
    var id = chip.getAttribute("data-user");
    flip(userPicked, id);
    renderUsers();
    var again = userHost.querySelector('.pagestogeneraluser-chip[data-user="' + quote(id) + '"]');
    if (again) { again.focus(); }
    return true;
  }

  userHost.addEventListener("click", function (e) { hitChip(e.target); });
  userHost.addEventListener("keydown", function (e) {
    if (e.key !== " " && e.key !== "Enter") { return; }
    if (hitChip(e.target)) { e.preventDefault(); }
  });

  var allPagesBtn = el("pagestogeneraluserAllPages");
  if (allPagesBtn) {
    allPagesBtn.addEventListener("click", function () {
      var list = visible(), i;
      for (i = 0; i < list.length; i++) { pagePicked[list[i].page] = true; }
      renderPages();
    });
  }
  if (el("pagestogeneraluserNonePages")) {
    el("pagestogeneraluserNonePages").addEventListener("click", function () {
      var list = visible(), i;
      for (i = 0; i < list.length; i++) { delete pagePicked[list[i].page]; }
      renderPages();
    });
  }
  if (el("pagestogeneraluserAllUsers")) {
    el("pagestogeneraluserAllUsers").addEventListener("click", function () {
      var i;
      for (i = 0; i < USERS.length; i++) { userPicked[USERS[i].id] = true; }
      renderUsers();
    });
  }
  if (el("pagestogeneraluserNoneUsers")) {
    el("pagestogeneraluserNoneUsers").addEventListener("click", function () {
      userPicked = bag();
      renderUsers();
    });
  }

  // ---------------------------------------------------------------- transport

  function request(method, url, body, done) {
    var finished = false;
    function once(result) { if (!finished) { finished = true; done(result); } }

    var xhr = new XMLHttpRequest();
    xhr.open(method, url, true);
    xhr.timeout = 60000;
    xhr.setRequestHeader("X-Requested-With", "XMLHttpRequest");
    if (body !== null) { xhr.setRequestHeader("Content-Type", "application/json; charset=UTF-8"); }
    if (tokenHeader && tokenValue) { xhr.setRequestHeader(tokenHeader, tokenValue); }

    xhr.onload = function () {
      var landed = xhr.responseURL || "";
      if (xhr.status >= 200 && xhr.status < 300) {
        try { once(JSON.parse(xhr.responseText || "{}")); return; }
        catch (e) { /* fall through - a login page served with 200 is not JSON */ }
      }
      // a sign-in redirect lands on a different URL; saying "try again later" there sends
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

    xhr.send(body === null ? null : JSON.stringify(body));
  }

  function setBusy(value) {
    busy = value;
    paintPages(distinct(visible(), false));
    paintUsers();
  }

  // ---------------------------------------------------------------- step 1

  if (preview) {
    preview.addEventListener("change", function () {
      previewSeq++;             // any reply still in flight is now stale
      allocated = bag();
      pagePicked = bag();

      if (preview.value === "0") {
        if (who) { who.hidden = true; }
        if (hasPill) { hasPill.hidden = true; }
        if (hint) { hint.hidden = false; }
        renderPages(); renderUsers();
        return;
      }

      var label = preview.options[preview.selectedIndex].text;
      if (initials) { initials.textContent = ini(label); }
      if (whoName) { whoName.textContent = label; }
      if (whoSub) { whoSub.textContent = "general user  -  id " + preview.value; }
      if (who) { who.hidden = false; }
      if (hint) { hint.hidden = true; }
      if (hasPill) { hasPill.textContent = "loading…"; hasPill.hidden = false; }

      renderPages(); renderUsers();

      var mySeq = ++previewSeq;
      var myId = preview.value;

      request("GET", urlAllocated + "?userId=" + encodeURIComponent(myId), null, function (result) {
        // a reply for a user the operator has already moved away from is dropped
        if (mySeq !== previewSeq || preview.value !== myId) { return; }

        if (!result || !result.ok) {
          if (hasPill) { hasPill.hidden = true; }
          toast("bad", "Preview not loaded", (result && result.message) || "The allocated pages could not be read.");
          return;
        }

        var list = result.pages || [], i;
        allocated = bag(); pagePicked = bag();
        for (i = 0; i < list.length; i++) { allocated[list[i]] = true; pagePicked[list[i]] = true; }

        if (hasPill) { hasPill.textContent = plural(list.length, "page") + " allocated"; hasPill.hidden = false; }
        renderPages();
        toast("ok", "Preview loaded", plural(list.length, "allocated page") + " ticked for " + label + ".");
      });
    });
  }

  // ---------------------------------------------------------------- actions

  if (allocBtn) {
    allocBtn.addEventListener("click", function () {
      var pages = keys(pagePicked), users = keys(userPicked);
      if (pages.length === 0 || users.length === 0 || busy || modalOpen) { return; }

      setBusy(true);
      request("POST", urlAllocate, { pages: pages, users: users, allUsers: false }, function (result) {
        setBusy(false);
        if (!result || !result.ok) { toast("bad", "Not saved", (result && result.message) || "Nothing was changed."); return; }
        toast("ok", "Pages allocated",
          plural(result.pages, "page") + " written to " + plural(result.users, "user") + "." +
          (result.skipped > 0 ? " " + result.skipped + " skipped." : ""));
        refreshPreview();
      });
    });
  }

  if (allAllBtn) {
    allAllBtn.addEventListener("click", function () {
      var pages = keys(pagePicked);
      if (pages.length === 0 || busy || modalOpen) { return; }

      confirmBox({
        tone: "blue",
        title: "Allocate to every general user?",
        lead: "This ignores the Step 3 selection.",
        body: "<b>" + pages.length + "</b> page" + (pages.length === 1 ? "" : "s") +
              " will be written to all <b>" + USERS.length + "</b> general users.",
        ok: "Allocate to all",
        okClass: "is-primary",
        run: function () {
          setBusy(true);
          request("POST", urlAllocate, { pages: pages, users: [], allUsers: true }, function (result) {
            setBusy(false);
            if (!result || !result.ok) { toast("bad", "Not saved", (result && result.message) || "Nothing was changed."); return; }
            toast("ok", "Pages allocated", plural(result.pages, "page") + " written to " + plural(result.users, "user") + ".");
            refreshPreview();
          });
        }
      });
    });
  }

  if (delBtn) {
    delBtn.addEventListener("click", function () {
      var pages = keys(pagePicked);
      if (!preview || preview.value === "0" || pages.length === 0 || busy || modalOpen) { return; }

      var label = preview.options[preview.selectedIndex].text;
      confirmBox({
        tone: "red",
        title: "Remove these pages?",
        lead: label,
        body: "<b>" + pages.length + "</b> page" + (pages.length === 1 ? "" : "s") +
              " will be removed from <b>" + esc(label) + "</b>. The pages themselves are not deleted.",
        ok: "Remove",
        okClass: "is-solid-danger",
        run: function () {
          setBusy(true);
          request("POST", urlRemove, { userId: preview.value, pages: pages }, function (result) {
            setBusy(false);
            if (!result || !result.ok) { toast("bad", "Not removed", (result && result.message) || "Nothing was changed."); return; }

            toast("ok", "Pages removed", plural(result.pages, "page") + " removed from " + label + ".");

            if (result.allocated) {
              var i;
              previewSeq++;
              allocated = bag(); pagePicked = bag();
              for (i = 0; i < result.allocated.length; i++) {
                allocated[result.allocated[i]] = true;
                pagePicked[result.allocated[i]] = true;
              }
              if (hasPill) { hasPill.textContent = plural(result.allocated.length, "page") + " allocated"; hasPill.hidden = false; }
              renderPages();
            } else {
              refreshPreview();
            }
          });
        }
      });
    });
  }

  /* after a write, re-read what the preview user actually has, so the green ticks and
     the "n allocated" pill are the database's answer and not an optimistic guess */
  function refreshPreview() {
    if (!preview || preview.value === "0") { return; }

    var mySeq = ++previewSeq;
    var myId = preview.value;

    request("GET", urlAllocated + "?userId=" + encodeURIComponent(myId), null, function (result) {
      if (mySeq !== previewSeq || preview.value !== myId) { return; }
      if (!result || !result.ok) { return; }
      var list = result.pages || [], i;
      allocated = bag();
      for (i = 0; i < list.length; i++) { allocated[list[i]] = true; }
      if (hasPill) { hasPill.textContent = plural(list.length, "page") + " allocated"; hasPill.hidden = false; }
      renderPages();
    });
  }

  // ---------------------------------------------------------------- toasts

  var TIC = {
    ok:   '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M8 12.5l2.5 2.5L16 9.5"/></svg>',
    bad:  '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round"><circle cx="12" cy="12" r="9"/><path d="M12 7v6M12 16.5v.01"/></svg>'
  };

  function toast(kind, head, text) {
    if (!toasts) { return; }
    var node = document.createElement("div");
    node.className = "pagestogeneraluser-toast is-" + kind;
    node.setAttribute("role", kind === "bad" ? "alert" : "status");

    // in the DOM first, filled on the next tick: a live region whose content is already
    // present when it is inserted is not announced by most screen readers
    toasts.appendChild(node);
    setTimeout(function () {
      node.innerHTML = '<span class="pagestogeneraluser-tic">' + TIC[kind] + '</span>' +
                       '<span><b>' + esc(head) + '</b>' + esc(text) + '</span>';
    }, 0);

    setTimeout(function () { if (node.parentNode) { node.parentNode.removeChild(node); } }, 4200);
  }

  // ---------------------------------------------------------------- confirm

  /* options.body is the ONE field that is inserted as markup, because both callers need
     a <b> around a count. Every caller must esc() anything that came from the server
     before it goes in. okClass is whitelisted so it can never carry an attribute. */
  var OK_CLASSES = { "is-primary": 1, "is-solid-danger": 1, "is-ghost": 1 };

  function confirmBox(options) {
    if (modalOpen) { return; }
    modalOpen = true;

    var opener = document.activeElement;
    var okClass = OK_CLASSES[options.okClass] ? options.okClass : "is-primary";

    var veil = document.createElement("div");
    veil.className = "pagestogeneraluser-veil";

    var box = document.createElement("div");
    box.className = "pagestogeneraluser-modal";
    box.setAttribute("role", "dialog");
    box.setAttribute("aria-modal", "true");
    box.setAttribute("aria-labelledby", "pagestogeneraluserModalTitle");
    box.innerHTML =
      '<div class="pagestogeneraluser-modal-head">' +
        '<span class="pagestogeneraluser-warn' + (options.tone === "blue" ? " is-blue" : "") + '">' +
          '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3l9.5 17h-19L12 3z"/><path d="M12 9v5M12 17.2v.01"/></svg>' +
        '</span>' +
        '<div><h3 id="pagestogeneraluserModalTitle">' + esc(options.title) + '</h3>' +
        '<p>' + esc(options.lead) + '</p></div>' +
        '<span class="pagestogeneraluser-sp"></span>' +
        '<button type="button" class="pagestogeneraluser-close" data-x aria-label="Close">' +
          '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round"><path d="M6 6l12 12M18 6L6 18"/></svg>' +
        '</button>' +
      '</div>' +
      '<div class="pagestogeneraluser-modal-body">' + options.body + '</div>' +
      '<div class="pagestogeneraluser-modal-foot">' +
        '<button type="button" class="pagestogeneraluser-btn is-ghost" data-x>Cancel</button>' +
        '<button type="button" class="pagestogeneraluser-btn ' + okClass + '" data-ok>' + esc(options.ok) + '</button>' +
      '</div>';

    document.body.appendChild(veil);
    document.body.appendChild(box);

    function close() {
      if (veil.parentNode) { veil.parentNode.removeChild(veil); }
      if (box.parentNode) { box.parentNode.removeChild(box); }
      document.removeEventListener("keydown", onKey);
      if (root.removeAttribute) { root.removeAttribute("aria-hidden"); }
      modalOpen = false;
      // back to the button that opened it, not to <body>
      if (opener && opener.focus) { opener.focus(); }
    }

    function onKey(e) {
      if (e.key === "Escape") { close(); return; }
      if (e.key !== "Tab") { return; }

      // a two-button dialog: keep Tab inside it
      var stops = box.querySelectorAll("button");
      if (stops.length === 0) { return; }
      var first = stops[0], last = stops[stops.length - 1];
      if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
      else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
    }

    root.setAttribute("aria-hidden", "true");
    document.addEventListener("keydown", onKey);
    veil.addEventListener("click", close);

    var closers = box.querySelectorAll("[data-x]"), i;
    for (i = 0; i < closers.length; i++) { closers[i].addEventListener("click", close); }

    var okButton = box.querySelector("[data-ok]");
    okButton.addEventListener("click", function () { close(); options.run(); });
    okButton.focus();
  }

  // ---------------------------------------------------------------- start

  renderPages();
  renderUsers();
}());
