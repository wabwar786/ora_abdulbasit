/* =====================================================================
   User List - page script.

   Everything here is presentation: the grid is drawn from the JSON the
   server put in #userListData, search / sorting / filtering run in the
   browser over that same array, and the only calls to the server are the
   three POSTs - Users, Password and Status - each carrying the antiforgery
   token. No password ever comes back from the server, and none is kept
   here once it has been sent.

   Every id and class it touches carries the userlist- / userList
   prefix. It defines no global.
   ===================================================================== */
(function () {
    "use strict";

    var page = document.getElementById("userListPage");
    if (!page) { return; }

    var dataTag = document.getElementById("userListData");
    var bodyTag = document.getElementById("userListBody");

    /* the error view and the 403 view render neither, and the script must do
       nothing at all there rather than throw */
    if (!dataTag || !bodyTag) { return; }

    /* the server's own rule, so the browser and the server never disagree */
    var MIN_PASSWORD = parseInt(page.getAttribute("data-ul-min"), 10) || 6;

    /* Session column + Logs link: the server renders data-ul-sessions="1" only for a
       SuperUser, and only then sends the last-active data */
    var SESSIONS = page.getAttribute("data-ul-sessions") === "1";
    var LOGS_URL = page.getAttribute("data-ul-logs") || "/UserList/Logs";
    if (SESSIONS) { page.classList.add("userlist-has-sessions"); }

    var WINDOW_STEP = 100;    /* rows rendered at a time; grows on scroll */

    var rows = [];             /* what the chosen hotel returned */
    var term = "";
    var filter = "all";        /* all | active | inactive */
    var sortKey = "sr";
    var sortDir = 1;
    var shown = WINDOW_STEP;
    var busy = {};
    var done = {};
    var hotel = "-1";

    var $ = function (id) { return document.getElementById(id); };

    /* the server may send PascalCase or camelCase depending on the host's JSON
       policy; normalise once so the rest of the file reads the same either way */
    function adopt(list) {
        return (list || []).map(function (r) {
            return {
                hid: String(r.hid !== undefined ? r.hid : r.Hid),
                hotelId: String((r.hotelId !== undefined ? r.hotelId : r.HotelId) || ""),
                hotel: String((r.hotelName !== undefined ? r.hotelName : r.HotelName) || ""),
                name: String((r.fullName !== undefined ? r.fullName : r.FullName) || ""),
                username: String((r.username !== undefined ? r.username : r.Username) || ""),
                active: !!(r.active !== undefined ? r.active : r.Active),
                lastActive: String((r.lastActive !== undefined ? r.lastActive : r.LastActive) || ""),
                lastActivity: String((r.lastActivity !== undefined ? r.lastActivity : r.LastActivity) || "")
            };
        });
    }

    var bodyEl   = $("userListBody");
    var tableWrap= $("userListTableWrap");
    var skel     = $("userListSkel");
    var search   = $("userListSearch");
    var wrap     = $("userListSearchWrap");
    var clearBtn = $("userListClear");
    var hotelSel = $("userListHotel");
    var showAll  = $("userListShowAll");
    var noHits   = $("userListNoHits");
    var emptyBox = $("userListEmpty");
    var loadError= $("userListLoadError");
    var mask     = $("userListMask");
    var srLive   = $("userListSr");

    /* initials for the monogram - first letter of the first two real words */
    function initials(name) {
        var parts = String(name || "").replace(/^(mr|mrs|ms|dr|malik)\.?\s+/i, "").trim().split(/\s+/);
        var a = (parts[0] || "").charAt(0);
        var b = (parts.length > 1 ? parts[parts.length - 1] : "").charAt(0);
        return (a + b).toUpperCase() || "?";
    }

    /* a stable colour per person, so the same user always looks the same */
    function avatarTone(key) {
        var n = 0;
        for (var i = 0; i < key.length; i++) { n = (n * 31 + key.charCodeAt(i)) >>> 0; }
        return "userlist-av" + ((n % 5) + 1);
    }

    /* 0 = too short, 1 weak, 2 fair, 3 strong */
    function strength(v) {
        if (!v || v.length < MIN_PASSWORD) { return 0; }
        var score = 0;
        if (/[a-z]/.test(v) && /[A-Z]/.test(v)) { score++; }
        if (/\d/.test(v)) { score++; }
        if (/[^A-Za-z0-9]/.test(v)) { score++; }
        if (v.length >= 12) { score++; }
        return Math.min(3, Math.max(1, score));
    }
    var STRENGTH_TEXT = ["Too short", "Weak", "Fair", "Strong"];

    /* hid is a database value and the model says the column is not an int
       everywhere, so it is escaped like any other value - both when it goes into
       an attribute and when it is used to look that attribute up again. */
    function sel(value) {
        if (window.CSS && typeof window.CSS.escape === "function") { return window.CSS.escape(value); }
        return String(value).replace(/["'\\\]\[]/g, "\\$&");
    }

    function pick(attr, id) {
        return bodyEl.querySelector("[" + attr + "=\"" + sel(id) + "\"]");
    }

    function esc(s) {
        return String(s === null || s === undefined ? "" : s)
            .replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;")
            .replace(/"/g, "&quot;").replace(/'/g, "&#39;");
    }

    /* ---------------------------------------------------------- the posts */
    function token() {
        var form = document.getElementById("userListTokenForm");
        var field = form ? form.querySelector('input[name="__RequestVerificationToken"]') : null;
        return field ? field.value : "";
    }

    function endpoint(action) {
        var form = document.getElementById("userListTokenForm");
        var base = (form && form.getAttribute("action")) || "/UserList/Users";
        return base.replace(/\/Users$/i, "/" + action);
    }

    function post(action, fields) {
        var body = new FormData();
        body.append("__RequestVerificationToken", token());
        Object.keys(fields).forEach(function (k) { body.append(k, fields[k]); });

        return fetch(endpoint(action), {
            method: "POST",
            body: body,
            credentials: "same-origin",
            headers: { "X-Requested-With": "XMLHttpRequest" }
        }).then(function (response) {
            if (response.status === 401) { throw new Error("Your session has ended. Sign in again."); }
            if (response.status === 403) { throw new Error("This account is not allowed to do that."); }
            if (!response.ok) { throw new Error("Something went wrong. Please try again later."); }
            return response.json();
        });
    }

    /* ---------------------------------------------------------- data load */
    function load(hotelId, after) {
        hotel = hotelId;
        busy = {}; done = {};
        skel.classList.add("userlist-is-on");
        tableWrap.style.display = "none";
        noHits.classList.remove("userlist-is-on");
        emptyBox.classList.remove("userlist-is-on");
        hotelSel.disabled = true;

        loadError.classList.remove("userlist-is-on");

        post("Users", { hotelId: hotelId }).then(function (data) {
            rows = adopt(data);
            shown = WINDOW_STEP;
            skel.classList.remove("userlist-is-on");
            hotelSel.disabled = false;
            draw();
            if (after) { after(); }
        }).catch(function (err) {
            rows = [];
            shown = WINDOW_STEP;
            skel.classList.remove("userlist-is-on");
            hotelSel.disabled = false;
            draw();

            /* NOT the empty state: "No users found." would claim the hotel has no
               accounts when in fact the list could not be read at all. */
            emptyBox.classList.remove("userlist-is-on");
            noHits.classList.remove("userlist-is-on");
            tableWrap.style.display = "none";
            loadError.classList.add("userlist-is-on");

            toast("bad", (err && err.message) || "Something went wrong. Please try again later.", 6000);
        });
    }

    /* ------------------------------------------------------------ filters */
    function haystack(r) {
        return (r.hotel + " " + r.name + " " + r.username + " " +
                (r.active ? "active" : "inactive")).toLowerCase();
    }

    function passes(r) {
        if (filter === "active" && !r.active) { return false; }
        if (filter === "inactive" && r.active) { return false; }
        return !term || haystack(r).indexOf(term) !== -1;
    }

    function sortVal(r) {
        switch (sortKey) {
            case "hotel":    return (r.hotel || "~").toLowerCase();
            case "name":     return r.name.toLowerCase();
            case "username": return r.username.toLowerCase();
            case "status":   return r.active ? 1 : 0;
            default:         return 0;   /* Sr # keeps the server's hid DESC order */
        }
    }

    function visible() {
        var list = rows.filter(passes);
        list.sort(function (a, b) {
            var x = sortVal(a), y = sortVal(b);
            if (x < y) { return -1 * sortDir; }
            if (x > y) { return 1 * sortDir; }
            return 0;      /* the server already ordered by hid DESC */
        });
        return list;
    }

    /* ---------------------------------------------------------------- draw */
    var ICON_HOTEL =
        '<svg class="userlist-hotelicon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">' +
        '<path d="M4 21V5a1 1 0 0 1 1-1h9a1 1 0 0 1 1 1v16"></path><path d="M15 10h4a1 1 0 0 1 1 1v10"></path>' +
        '<path d="M3 21h18"></path><path d="M8 8h3"></path><path d="M8 12h3"></path><path d="M8 16h3"></path></svg>';
    var ICON_MAIN =
        '<svg class="userlist-hotelicon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">' +
        '<circle cx="12" cy="8" r="3.2"></circle><path d="M5.5 20v-1a4 4 0 0 1 4-4h5a4 4 0 0 1 4 4v1"></path></svg>';

    var ICON_LOCK =
        '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/></svg>';
    var ICON_TRASH =
        '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' +
        '<path d="M3 6h18"></path><path d="M8 6V4h8v2"></path><path d="M19 6l-1 14H6L5 6"></path><path d="M10 11v6"></path><path d="M14 11v6"></path></svg>';
    /* "12/1/2026 9:27:41 AM" exactly as the server formatted it - the date on top,
       the time under it, so the column stays narrow and the grid keeps its widths */
    function whenHtml(text) {
        var at = text.indexOf(" ");
        if (at < 0) { return esc(text); }
        return esc(text.slice(0, at)) + '<small>' + esc(text.slice(at + 1)) + '</small>';
    }

    function sessionCell(r) {
        var link = '<a class="userlist-loglink" href="' + esc(LOGS_URL + "?h=" + encodeURIComponent(r.hid)) +
            '" target="_blank" rel="noopener" title="All actions of ' + esc(r.username) + '">Logs</a>';
        if (!r.lastActive) {
            return '<span class="userlist-session"><span class="userlist-session-none">No activity yet</span>' + link + '</span>';
        }
        return '<span class="userlist-session">' +
                 '<span class="userlist-session-when" title="' + esc(r.lastActive + (r.lastActivity ? " - " + r.lastActivity : "")) + '">' + whenHtml(r.lastActive) + '</span>' +
                 link +
               '</span>';
    }

    var ICON_EYE =
        '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round">' +
        '<path d="M2 12s3.6-6.5 10-6.5S22 12 22 12s-3.6 6.5-10 6.5S2 12 2 12Z"></path><circle cx="12" cy="12" r="2.6"></circle></svg>';
    var ICON_EYE_OFF =
        '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round">' +
        '<path d="M3 3l18 18"></path><path d="M10.6 6.2A9.7 9.7 0 0 1 12 6.1c6.4 0 10 5.9 10 5.9a17 17 0 0 1-3.2 3.9"></path>' +
        '<path d="M6.3 7.9A17 17 0 0 0 2 12s3.6 5.9 10 5.9a10 10 0 0 0 3.6-.6"></path><path d="M9.8 9.9a2.6 2.6 0 0 0 3.5 3.6"></path></svg>';

    var ICON_WAND =
        '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">' +
        '<path d="m11 3 1.7 4.3L17 9l-4.3 1.7L11 15l-1.7-4.3L5 9l4.3-1.7Z"></path>' +
        '<path d="M18 14v3"></path><path d="M16.5 15.5h3"></path></svg>';

    function passCell(r) {
        /* hid goes into eleven attributes below - escaped once, here. It is a
           database value, and the column is not an int everywhere. */
        var rid = esc(r.hid);

        if (busy[r.hid] === "pass") {
            return '<div class="userlist-passwrap">' +
                     '<span class="userlist-rowspin"><i></i>Updating&hellip;</span>' +
                   '</div><div class="userlist-passhint"></div>';
        }

        var hintOpen = done[r.hid] === "pass" ? " userlist-is-on" : "";
        var hint = done[r.hid] === "pass"
            ? '<span class="userlist-passhint-ok">' +
                '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="3" stroke-linecap="round" stroke-linejoin="round"><path d="M20 6 9 17l-5-5"></path></svg>' +
                ' Password updated</span>'
            : '<span data-ul-default="' + rid + '"></span>';

        return '<div class="userlist-passwrap">' +
                 '<span class="userlist-passfield" data-ul-field="' + rid + '">' +
                   '<input type="password" class="userlist-passinput" data-ul-pass="' + rid + '" ' +
                          'placeholder="New password" autocomplete="new-password" ' +
                          'spellcheck="false" maxlength="64" ' +
                          'aria-label="New password for ' + esc(r.username) + '" />' +
                   '<span class="userlist-passtools">' +
                     '<button type="button" class="userlist-iconbtn userlist-wipe" ' +
                             'data-ul-wipe="' + rid + '" title="Clear" aria-label="Clear password">&times;</button>' +
                     '<button type="button" class="userlist-iconbtn" data-ul-eye="' + rid + '" ' +
                             'title="Show password" aria-label="Show password">' + ICON_EYE + '</button>' +
                   '</span>' +
                 '</span>' +
                 '<button type="button" class="userlist-gen" data-ul-gen="' + rid + '" ' +
                         'title="Generate a strong password" aria-label="Generate a strong password">' + ICON_WAND + '</button>' +
                 '<button type="button" class="userlist-btn userlist-btn-primary userlist-btn-sm" ' +
                         'data-ul-update="' + rid + '" disabled ' +
                         'title="Set a new password for ' + esc(r.username) + '">Update</button>' +
               '</div>' +
               '<div class="userlist-passhint' + hintOpen + '" data-ul-hint="' + rid + '">' +
                 '<span class="userlist-meter" data-ul-meter="' + rid + '"><i></i><i></i><i></i><b></b></span>' +
                 hint +
               '</div>';
    }

    /* What is typed in the table must survive a redraw. draw() replaces the whole
       tbody, and it is called by the scroll window, by the 4-second success timer,
       by sorting, filtering and searching - so without this, typing a password and
       then scrolling would silently empty the box. */
    function keepTyping() {
        var held = { values: {}, shown: {}, focus: null, start: 0, end: 0 };

        Array.prototype.forEach.call(bodyEl.querySelectorAll("[data-ul-pass]"), function (box) {
            var id = box.getAttribute("data-ul-pass");
            if (box.value) { held.values[id] = box.value; }
            if (box.type === "text") { held.shown[id] = true; }
            if (box === document.activeElement) {
                held.focus = id;
                held.start = box.selectionStart;
                held.end = box.selectionEnd;
            }
        });

        return held;
    }

    function restoreTyping(held) {
        Object.keys(held.values).forEach(function (id) {
            var box = pick("data-ul-pass", id);
            if (!box) { return; }
            box.value = held.values[id];
            if (held.shown[id]) {
                box.type = "text";
                var eye = pick("data-ul-eye", id);
                if (eye) {
                    eye.innerHTML = ICON_EYE_OFF;
                    eye.setAttribute("title", "Hide password");
                    eye.setAttribute("aria-label", "Hide password");
                }
            }
            refreshField(id);
        });

        if (held.focus) {
            var box = pick("data-ul-pass", held.focus);
            if (box) {
                box.focus();
                try { box.setSelectionRange(held.start, held.end); } catch (ignore) { /* type=text only */ }
            }
        }
    }

    function draw() {
        var held = keepTyping();

        if (!rows.length) {
            tableWrap.style.display = "none";
            noHits.classList.remove("userlist-is-on");
            emptyBox.classList.add("userlist-is-on");
            counts();
            return;
        }
        emptyBox.classList.remove("userlist-is-on");

        var list = visible();

        if (!list.length) {
            tableWrap.style.display = "none";
            $("userListNoHitsText").textContent =
                term ? "Nothing matches “" + search.value + "”" + (filter !== "all" ? " in this filter." : ".")
                     : "This filter has no users right now.";
            noHits.classList.add("userlist-is-on");
            counts();
            return;
        }
        noHits.classList.remove("userlist-is-on");
        tableWrap.style.display = "";

        var slice = list.slice(0, shown);
        var html = "";
        slice.forEach(function (r, i) {
            /* Every attribute that carries the row key is encoded. hid is a varchar
               in some databases, so it must never be written raw into markup. */
            var rid = esc(r.hid);

            html +=
              '<tr class="' + (i % 2 === 0 ? "userlist-roweven" : "userlist-rowodd") +
                  (r.active ? "" : " userlist-is-off") +
                  (busy[r.hid] ? " userlist-is-busy" : "") + '" data-ul-row="' + rid + '">' +
                '<td><span class="userlist-sr">' + (i + 1) + '</span></td>' +
                '<td><span class="userlist-hotelcell">' +
                    (r.hotel ? ICON_HOTEL : ICON_MAIN) +
                    '<span class="userlist-hoteltext">' + esc(r.hotel || "Main Users") + '</span>' +
                  '</span></td>' +
                '<td><span class="userlist-person">' +
                    '<span class="userlist-avatar ' + avatarTone(r.username) + '" aria-hidden="true">' +
                      esc(initials(r.name)) + '</span>' +
                    '<span class="userlist-name">' + esc(r.name) + '</span>' +
                  '</span></td>' +
                '<td><span class="userlist-mono">' + esc(r.username) + '</span></td>' +
                '<td class="userlist-cell-pass">' + passCell(r) + '</td>' +
                '<td>' + (r.active
                      ? '<span class="userlist-pill userlist-pill-on"><i class="userlist-pilldot"></i>ACTIVE</span>'
                      : '<span class="userlist-pill userlist-pill-off"><i class="userlist-pilldot"></i>INACTIVE</span>') + '</td>' +
                '<td>' + (busy[r.hid] === "status"
                      ? '<span class="userlist-rowspin"><i></i>Saving&hellip;</span>'
                      : busy[r.hid] === "delete"
                      ? '<span class="userlist-rowspin"><i></i>Deleting&hellip;</span>'
                      : '<button type="button" class="userlist-btn userlist-btn-sm ' +
                        (r.active ? "userlist-btn-danger" : "userlist-btn-success") + '" ' +
                        'data-ul-toggle="' + rid + '" title="' +
                        (r.active ? "Stop " + esc(r.username) + " signing in" : "Let " + esc(r.username) + " sign in again") +
                        '">' + (r.active ? "Inactive" : "Active") + '</button>' +
                        /* delete: only an inactive user can be deleted */
                        '<button type="button" class="userlist-delbtn" data-ul-del="' + rid + '"' +
                        (r.active ? ' disabled title="Make the user inactive first, then delete"'
                                  : ' title="Delete ' + esc(r.username) + '"') +
                        ' aria-label="Delete ' + esc(r.username) + '">' + ICON_TRASH + '</button>' +
                        /* what this user may do - shown by the page that holds the list */
                        '<button type="button" class="userlist-permbtn" data-ul-perm="' + rid + '"' +
                        ' title="Permissions of ' + esc(r.username) + '" aria-label="Permissions of ' + esc(r.username) + '">' + ICON_LOCK + '</button>') +
                '</td>' +
                (SESSIONS ? '<td class="userlist-cell-session">' + sessionCell(r) + '</td>' : '') +
              '</tr>';
        });
        bodyEl.innerHTML = html;

        counts();
        syncSort();
        restoreTyping(held);
    }

    function counts() {
        /* The legacy lblCount said "Total Users: N" normally and "Search Result: N"
           while searching. The Total chip does the same: with a search or a filter
           on, it shows how many matched, not how many exist. */
        var searching = term.length > 0 || filter !== "all";
        var matched = rows.filter(passes).length;

        $("userListChipTotal").textContent = searching ? matched : rows.length;
        $("userListChipLabel").textContent = searching ? "Search Result" : "Total Users";
        $("userListChipActive").textContent = rows.filter(function (r) { return r.active; }).length;
        $("userListChipInactive").textContent = rows.filter(function (r) { return !r.active; }).length;
    }

    function syncSort() {
        Array.prototype.forEach.call(document.querySelectorAll("[data-ul-sort]"), function (b) {
            var on = b.getAttribute("data-ul-sort") === sortKey;
            b.classList.toggle("userlist-is-sorted", on);
            b.classList.toggle("userlist-is-desc", on && sortDir === -1);
            var th = b.closest("th");
            if (th) { th.setAttribute("aria-sort", on ? (sortDir === 1 ? "ascending" : "descending") : "none"); }
        });
    }

    /* grow the window as the table is scrolled - keeps a long list smooth */
    tableWrap.addEventListener("scroll", function () {
        if (tableWrap.scrollTop + tableWrap.clientHeight < tableWrap.scrollHeight - 220) { return; }
        var total = visible().length;
        if (shown >= total) { return; }
        shown += WINDOW_STEP;
        draw();
    });

    /* --------------------------------------------------------------- toast */
    function toast(kind, text, hold) {
        var box = document.createElement("div");
        box.className = "userlist-toast userlist-toast-" + kind;
        box.innerHTML =
            '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round">' +
            (kind === "bad" ? '<circle cx="12" cy="12" r="9"></circle><path d="M12 8v5"></path><path d="M12 16h.01"></path>'
                            : '<path d="M20 6 9 17l-5-5"></path>') +
            '</svg><span>' + esc(text) + '</span>' +
            '<button type="button" class="userlist-toast-x" title="Dismiss" aria-label="Dismiss">&times;</button>';
        box.querySelector(".userlist-toast-x").addEventListener("click", function () { box.remove(); });
        $("userListToasts").appendChild(box);
        srLive.textContent = text;
        window.setTimeout(function () { box.remove(); }, hold || 3600);
    }

    /* -------------------------------------------------------------- search */
    var timer = null;
    search.addEventListener("input", function () {
        wrap.classList.toggle("userlist-has-text", search.value.length > 0);
        window.clearTimeout(timer);
        timer = window.setTimeout(function () {
            term = search.value.trim().toLowerCase();
            shown = WINDOW_STEP;
            draw();
        }, 250);
    });
    function clearSearch(alsoFilter) {
        search.value = ""; term = "";
        wrap.classList.remove("userlist-has-text");
        if (alsoFilter) { filter = "all"; paintChips(); }
        shown = WINDOW_STEP;
        draw();
        search.focus();
    }
    clearBtn.addEventListener("click", function () { clearSearch(false); });
    $("userListNoHitsClear").addEventListener("click", function () { clearSearch(true); });
    search.addEventListener("keydown", function (e) { if (e.key === "Escape") { clearSearch(false); } });
    document.addEventListener("keydown", function (e) {
        if (e.key === "/" && document.activeElement !== search &&
            !/^(INPUT|TEXTAREA|SELECT)$/.test((document.activeElement || {}).tagName || "")) {
            e.preventDefault(); search.focus(); search.select();
        }
    });

    /* --------------------------------------------------------- chip filter */
    function paintChips() {
        Array.prototype.forEach.call(document.querySelectorAll("[data-ul-filter]"), function (c) {
            var on = c.getAttribute("data-ul-filter") === filter;
            c.classList.toggle("userlist-is-active", on);
            c.setAttribute("aria-pressed", on ? "true" : "false");
        });
    }
    Array.prototype.forEach.call(document.querySelectorAll("[data-ul-filter]"), function (c) {
        c.addEventListener("click", function () {
            var f = c.getAttribute("data-ul-filter");
            filter = (filter === f && f !== "all") ? "all" : f;
            shown = WINDOW_STEP;
            paintChips(); draw();
        });
    });

    /* ------------------------------------------------------------- sorting */
    Array.prototype.forEach.call(document.querySelectorAll("[data-ul-sort]"), function (b) {
        b.addEventListener("click", function () {
            var k = b.getAttribute("data-ul-sort");
            if (sortKey === k) { sortDir = -sortDir; } else { sortKey = k; sortDir = 1; }
            shown = WINDOW_STEP;
            draw();
        });
    });

    /* ------------------------------------------------------ hotel / showall */
    hotelSel.addEventListener("change", function () {
        load(hotelSel.value);
    });
    showAll.addEventListener("click", function () {
        hotelSel.value = "0";
        filter = "all"; paintChips();
        search.value = ""; term = "";
        wrap.classList.remove("userlist-has-text");
        sortKey = "sr"; sortDir = 1;
        load("0");
    });

    /* ------------------------------------------------------------- confirm */
    var pending = null, lastFocus = null;
    function confirmBox(title, text, note, yesLabel, danger, go) {
        lastFocus = document.activeElement;
        $("userListModalTitle").textContent = title;
        $("userListModalText").textContent = text;
        $("userListModalNote").textContent = note;
        var yes = $("userListModalYes");
        yes.textContent = yesLabel;
        yes.className = "userlist-btn " + (danger ? "userlist-btn-danger" : "userlist-btn-primary");
        pending = go;
        mask.classList.add("userlist-is-on");
        yes.focus();
    }
    function closeBox() {
        mask.classList.remove("userlist-is-on");
        pending = null;
        if (lastFocus && lastFocus.focus) { lastFocus.focus(); }
    }
    $("userListModalNo").addEventListener("click", closeBox);
    mask.addEventListener("click", function (e) { if (e.target === mask) { closeBox(); } });
    $("userListModalYes").addEventListener("click", function () {
        var go = pending; closeBox(); if (go) { go(); }
    });
    document.addEventListener("keydown", function (e) {
        if (e.key === "Escape" && mask.classList.contains("userlist-is-on")) { closeBox(); }
    });

    /* --------------------------------------------------------- row actions */
    bodyEl.addEventListener("click", function (e) {
        var t = e.target;
        if (!t.closest) { return; }

        var eye = t.closest("[data-ul-eye]");
        if (eye) {
            var fid = eye.getAttribute("data-ul-eye");
            var inp = pick("data-ul-pass", fid);
            if (!inp) { return; }
            var hide = inp.type === "password";
            inp.type = hide ? "text" : "password";
            eye.innerHTML = hide ? ICON_EYE_OFF : ICON_EYE;
            eye.setAttribute("title", hide ? "Hide password" : "Show password");
            eye.setAttribute("aria-label", hide ? "Hide password" : "Show password");
            return;
        }

        var wipe = t.closest("[data-ul-wipe]");
        if (wipe) {
            var wid = wipe.getAttribute("data-ul-wipe");
            var wbox = pick("data-ul-pass", wid);
            if (wbox) { wbox.value = ""; wbox.focus(); refreshField(wid); }
            return;
        }

        var gen = t.closest("[data-ul-gen]");
        if (gen) {
            var gid = gen.getAttribute("data-ul-gen");
            var gbox = pick("data-ul-pass", gid);
            var geye = pick("data-ul-eye", gid);
            if (!gbox) { return; }
            gbox.value = makePassword();
            gbox.type = "text";                       /* shown, so it can be read out */
            if (geye) {
                geye.innerHTML = ICON_EYE_OFF;
                geye.setAttribute("title", "Hide password");
                geye.setAttribute("aria-label", "Hide password");
            }
            refreshField(gid);
            gbox.focus();
            gbox.select();
            return;
        }

        var up = t.closest("[data-ul-update]");
        if (up) {
            var id = up.getAttribute("data-ul-update");
            var row = rows.filter(function (r) { return r.hid === id; })[0];
            var box = pick("data-ul-pass", id);
            var field = pick("data-ul-field", id);
            var val = box ? box.value : "";

            if (!val.trim()) {
                field.classList.add("userlist-is-bad");
                setHint(id, "bad", "Please enter new password.");
                box.focus();
                return;
            }
            if (val.trim().length < MIN_PASSWORD) {
                field.classList.add("userlist-is-bad");
                setHint(id, "bad", "At least " + MIN_PASSWORD + " characters.");
                box.focus();
                return;
            }
            field.classList.remove("userlist-is-bad");

            confirmBox("Change password",
                "Change the password for " + row.name + " (" + row.username + ")?",
                "They will have to sign in again with the new password.",
                "Yes, change it", false,
                function () { runPassword(id, val); });
            return;
        }

        var perm = t.closest("[data-ul-perm]");
        if (perm) {
            var pid = perm.getAttribute("data-ul-perm");
            var prow = null;
            rows.forEach(function (r) { if (String(r.hid) === pid) { prow = r; } });
            if (prow) {
                try {
                    document.dispatchEvent(new CustomEvent("userlist:permissions", {
                        detail: { hid: prow.hid, hotelId: prow.hotelId, hotel: prow.hotel, name: prow.name, username: prow.username }
                    }));
                } catch (err) { /* an old browser: the button does nothing */ }
            }
            return;
        }

        var del = t.closest("[data-ul-del]");
        if (del) {
            if (del.disabled) { return; }
            var did = del.getAttribute("data-ul-del");
            var dr = rows.filter(function (r) { return r.hid === did; })[0];
            if (!dr || dr.active) { return; }
            confirmBox("Delete this user",
                "Are you sure you want to delete " + dr.name + " (" + dr.username + ")?",
                "This cannot be undone. The user will be removed permanently.",
                "Yes, delete",
                true,
                function () { runDelete(did); });
            return;
        }

        var tg = t.closest("[data-ul-toggle]");
        if (tg) {
            var tid = tg.getAttribute("data-ul-toggle");
            var tr = rows.filter(function (r) { return r.hid === tid; })[0];
            confirmBox(tr.active ? "Make this user inactive" : "Make this user active",
                (tr.active ? "Set " : "Set ") + tr.name + " (" + tr.username + ") to " +
                    (tr.active ? "INACTIVE" : "ACTIVE") + "?",
                tr.active
                    ? "They will not be able to sign in until the account is made active again."
                    : "They will be able to sign in again straight away.",
                tr.active ? "Yes, make inactive" : "Yes, make active",
                tr.active,
                function () { runToggle(tid); });
        }
    });

    /* ------------------------------------------------- the password field
       One hint line does all the talking - strength, Caps Lock, the error and
       the success note all land in the same 15px row, so the table never jumps. */
    function hintBits(id) {
        var wrapEl = pick("data-ul-hint", id);
        return {
            hint: wrapEl,
            meter: wrapEl ? wrapEl.querySelector("[data-ul-meter]") : null,
            box: pick("data-ul-pass", id),
            field: pick("data-ul-field", id),
            update: pick("data-ul-update", id)
        };
    }

    function setHint(id, kind, text) {
        var b = hintBits(id);
        if (!b.hint) { return; }
        /* open the strip only when there is something to say */
        var meterOn = b.meter && b.meter.className.indexOf("userlist-is-on") !== -1;
        b.hint.classList.toggle("userlist-is-on", !!(text && text.length) || meterOn);
        var tail = b.hint.querySelector("[data-ul-tail]");
        if (!tail) {
            tail = document.createElement("span");
            tail.setAttribute("data-ul-tail", "1");
            b.hint.appendChild(tail);
        }
        /* remove whatever the server-rendered default was */
        var def = b.hint.querySelector("[data-ul-default]");
        if (def) { def.remove(); }
        tail.className = kind ? "userlist-passhint-" + kind : "";
        tail.textContent = text || "";
    }

    function refreshField(id) {
        var b = hintBits(id);
        if (!b.box) { return; }
        var val = b.box.value;

        b.field.classList.toggle("userlist-has-text", val.length > 0);
        b.field.classList.remove("userlist-is-bad");
        if (b.update) { b.update.disabled = val.trim().length < MIN_PASSWORD; }

        if (!val.length) {
            if (b.meter) { b.meter.className = "userlist-meter"; }
            /* the rule is only spelled out while the field is in use, so eleven
               identical sentences do not sit under eleven empty boxes */
            setHint(id, "", b.box === document.activeElement ? "Minimum " + MIN_PASSWORD + " characters" : "");
            return;
        }

        var level = strength(val);
        if (b.meter) {
            b.meter.className = "userlist-meter userlist-is-on userlist-s" + level;
            b.meter.querySelector("b").textContent = STRENGTH_TEXT[level];
        }
        if (b.hint) { b.hint.classList.add("userlist-is-on"); }
        setHint(id, "", "");
    }

    bodyEl.addEventListener("input", function (e) {
        var box = e.target.closest ? e.target.closest("[data-ul-pass]") : null;
        if (box) { refreshField(box.getAttribute("data-ul-pass")); }
    });

    bodyEl.addEventListener("focusin", function (e) {
        var box = e.target.closest ? e.target.closest("[data-ul-pass]") : null;
        if (box) { refreshField(box.getAttribute("data-ul-pass")); }
    });
    bodyEl.addEventListener("focusout", function (e) {
        var box = e.target.closest ? e.target.closest("[data-ul-pass]") : null;
        if (!box) { return; }
        var id = box.getAttribute("data-ul-pass");
        window.setTimeout(function () {
            var live = pick("data-ul-pass", id);
            if (live && live !== document.activeElement) { refreshField(id); }
        }, 120);
    });

    /* Caps Lock warning - the classic reason an admin sets the "wrong" password */
    bodyEl.addEventListener("keyup", function (e) {
        var box = e.target.closest ? e.target.closest("[data-ul-pass]") : null;
        if (!box || typeof e.getModifierState !== "function") { return; }
        var id = box.getAttribute("data-ul-pass");
        if (e.getModifierState("CapsLock")) {
            setHint(id, "warn", "Caps Lock is on");
        } else if (box.value.length) {
            setHint(id, "", "");
        }
    });

    bodyEl.addEventListener("keydown", function (e) {
        if (e.key !== "Enter") { return; }
        var box = e.target.closest ? e.target.closest("[data-ul-pass]") : null;
        if (!box) { return; }
        e.preventDefault();
        var btn = pick("data-ul-update", box.getAttribute("data-ul-pass"));
        if (btn && !btn.disabled) { btn.click(); }
    });

    /* a strong password the admin can read out or copy, built in the browser */
    function makePassword() {
        var sets = ["ABCDEFGHJKLMNPQRSTUVWXYZ", "abcdefghijkmnopqrstuvwxyz", "23456789", "!@#$%&*?"];
        var all = sets.join("");
        var out = [];
        var rnd = function (n) {
            if (window.crypto && window.crypto.getRandomValues) {
                var a = new Uint32Array(1); window.crypto.getRandomValues(a);
                return a[0] % n;
            }
            return Math.floor(Math.random() * n);
        };
        sets.forEach(function (set) { out.push(set.charAt(rnd(set.length))); });
        while (out.length < 14) { out.push(all.charAt(rnd(all.length))); }
        for (var i = out.length - 1; i > 0; i--) {
            var j = rnd(i + 1); var t = out[i]; out[i] = out[j]; out[j] = t;
        }
        return out.join("");
    }

    /* ------------------------------------------------------ the two writes */
    function runPassword(id, value) {
        busy[id] = "pass"; draw();

        post("Password", { hid: id, password: value }).then(function (data) {
            delete busy[id];
            var ok = !!(data && (data.ok !== undefined ? data.ok : data.Ok));
            var message = (data && (data.message || data.Message)) || "";

            if (ok) {
                done[id] = "pass";
                draw();
                toast("ok", message || "Password updated successfully.");
                window.setTimeout(function () { delete done[id]; draw(); }, 4000);
            } else {
                draw();
                toast("bad", message || "No record updated.", 6000);
            }
        }).catch(function (err) {
            delete busy[id];
            draw();
            toast("bad", (err && err.message) || "Something went wrong. Please try again later.", 6000);
        });
    }

    function runDelete(id) {
        busy[id] = "delete"; draw();

        post("Delete", { hid: id }).then(function (data) {
            delete busy[id];
            var ok = !!(data && (data.ok !== undefined ? data.ok : data.Ok));
            var message = (data && (data.message || data.Message)) || "";

            if (ok) {
                /* the server deleted it - drop the row here, no reload */
                rows = rows.filter(function (x) { return x.hid !== id; });
                draw();
                toast("ok", message || "User deleted successfully.");
            } else {
                draw();
                toast("bad", message || "No record deleted.", 6000);
            }
        }).catch(function (err) {
            delete busy[id];
            draw();
            toast("bad", (err && err.message) || "Something went wrong. Please try again later.", 6000);
        });
    }

    function runToggle(id) {
        busy[id] = "status"; draw();

        post("Status", { hid: id }).then(function (data) {
            delete busy[id];
            var ok = !!(data && (data.ok !== undefined ? data.ok : data.Ok));
            var message = (data && (data.message || data.Message)) || "";
            var status = (data && (data.status || data.Status)) || "";

            if (ok) {
                var row = rows.filter(function (x) { return x.hid === id; })[0];
                /* the server says what the row now is - the browser does not guess */
                if (row) { row.active = status.toUpperCase() === "ACTIVE"; }
                draw();
                toast("ok", message || "User status updated successfully.");
            } else {
                draw();
                toast("bad", message || "No record updated.", 6000);
            }
        }).catch(function (err) {
            delete busy[id];
            draw();
            toast("bad", (err && err.message) || "Something went wrong. Please try again later.", 6000);
        });
    }

    /* First paint comes from the JSON the server already put in the page - no
       extra round trip just to show what it has already sent. */
    try {
        rows = adopt(JSON.parse(dataTag.textContent || "[]") || []);
    } catch (e) {
        rows = [];
    }
    hotel = hotelSel.value;
    paintChips();
    skel.classList.remove("userlist-is-on");
    draw();
}());