/* ==========================================================================
   HOTELS TO USER  -  /hotelstouser   (was HotelsToUser.aspx)

   Plain ES5, no library. The old page loaded the whole form again on every
   dropdown change (AutoPostBack="true"); here the hotels arrive once with the
   page and changing the user costs nothing - no request, no reflow of
   anything but the grid.

   Nothing in this file decides who may allocate. The server decides that, on
   the page and again on the post; the disabled button is only a courtesy.
   ========================================================================== */
(function () {
    "use strict";

    var root = document.getElementById("hotelstouserRoot");
    if (!root) { return; }

    // ---------------------------------------------------------------- nodes
    var sel = document.getElementById("hotelstouserUser");
    var grid = document.getElementById("hotelstouserGrid");
    var idle = document.getElementById("hotelstouserIdle");
    var empty = document.getElementById("hotelstouserEmpty");
    var pill = document.getElementById("hotelstouserCount");
    var dirtyPill = document.getElementById("hotelstouserDirty");
    var foot = document.getElementById("hotelstouserFoot");
    var footNote = document.getElementById("hotelstouserFootNote");
    var btnAll = document.getElementById("hotelstouserAll");
    var btnNone = document.getElementById("hotelstouserNone");
    var btnAlloc = document.getElementById("hotelstouserAllocate");
    var allocIc = document.getElementById("hotelstouserAllocIc");
    var allocTx = document.getElementById("hotelstouserAllocTx");
    var who = document.getElementById("hotelstouserWho");
    var whoDiv = document.getElementById("hotelstouserDiv");
    var whoName = document.getElementById("hotelstouserWhoName");
    var whoSub = document.getElementById("hotelstouserWhoSub");
    var initials = document.getElementById("hotelstouserInitials");
    var toasts = document.getElementById("hotelstouserToasts");
    var veil = document.getElementById("hotelstouserVeil");
    var modal = document.getElementById("hotelstouserModal");
    var modalBody = document.getElementById("hotelstouserModalBody");
    var modalTitle = document.getElementById("hotelstouserModalTitle");
    var btnNo = document.getElementById("hotelstouserNo");
    var btnYes = document.getElementById("hotelstouserYes");

    // the error view renders none of the above - leave quietly
    if (!sel || !grid) { return; }

    var allocateUrl = root.getAttribute("data-allocate-url") || "";
    var canAllocate = root.getAttribute("data-can-allocate") === "1";
    var tokenHeader = root.getAttribute("data-token-header") || "RequestVerificationToken";
    var tokenField = root.getAttribute("data-token-field") || "__RequestVerificationToken";

    // ----------------------------------------------------------------- data
    var HOTELS = [];

    try {
        var holder = document.getElementById("hotelstouserData");
        if (holder && holder.textContent) {
            var parsed = JSON.parse(holder.textContent);
            if (parsed && parsed.length) { HOTELS = parsed; }
        }
    } catch (e) {
        HOTELS = [];
    }

    var TICK = '<svg width="11" height="11" viewBox="0 0 24 24" fill="none" stroke="currentColor"' +
        ' stroke-width="3.2" stroke-linecap="round" stroke-linejoin="round">' +
        '<path d="M20 6 9 17l-5-5"/></svg>';

    var saved = [];          // what is on the server for the user on screen
    var current = "0";       // the user the grid belongs to
    var dirty = false;
    var pendingUser = null;
    var busy = false;
    var confirmed = false;   // set only by the replace dialog, consumed by the next allocate
    var modalSubject = null; // the user the replace dialog is asking about
    var modalOpener = null;  // what had focus before the dialog opened
    var allocated = {};      // userId -> how many hotels this session allocated

    // ---------------------------------------------------------------- toast
    function toast(kind, title, text) {
        if (!toasts) { return; }

        var path = kind === "ok"
            ? '<path d="M20 6 9 17l-5-5"/>'
            : kind === "bad"
                ? '<circle cx="12" cy="12" r="9"/><path d="M12 8v5M12 16h.01"/>'
                : '<path d="M12 9v4M12 17h.01M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0Z"/>';

        var box = document.createElement("div");
        box.className = "hotelstouser-toast is-" + kind;

        box.innerHTML =
            '<span class="hotelstouser-toast-ic"><svg width="16" height="16" viewBox="0 0 24 24"' +
            ' fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"' +
            ' stroke-linejoin="round">' + path + '</svg></span>' +
            '<div><b></b><span class="hotelstouser-toast-tx"></span></div>';

        // textContent, never innerHTML: a hotel or user name is data, not markup
        box.querySelector("b").textContent = title;
        box.querySelector(".hotelstouser-toast-tx").textContent = text;

        toasts.appendChild(box);

        window.setTimeout(function () {
            if (box.parentNode) { box.parentNode.removeChild(box); }
        }, 4000);
    }

    // ----------------------------------------------------------------- view
    function show(el) {
        var all = [idle, grid, empty];

        for (var i = 0; i < all.length; i++) {
            if (all[i]) { all[i].hidden = all[i] !== el; }
        }
    }

    function picked() {
        var boxes = grid.querySelectorAll("input[type=checkbox]");
        var out = [];

        for (var i = 0; i < boxes.length; i++) {
            if (boxes[i].checked) { out.push(boxes[i].value); }
        }

        return out;
    }

    function same(a, b) {
        if (a.length !== b.length) { return false; }

        var x = a.slice().sort();
        var y = b.slice().sort();

        for (var i = 0; i < x.length; i++) {
            if (x[i] !== y[i]) { return false; }
        }

        return true;
    }

    function sync() {
        var on = picked();
        var total = HOTELS.length;

        if (pill) {
            pill.textContent = on.length + " selected";

            if (on.length === 0) { pill.className = "hotelstouser-pill is-mute"; }
            else { pill.className = "hotelstouser-pill"; }
        }

        if (footNote) {
            footNote.textContent = "";

            var strong = document.createElement("b");
            strong.textContent = String(on.length);

            footNote.appendChild(strong);
            footNote.appendChild(document.createTextNode(" of " + total + " hotels selected"));
        }

        var locked = busy || !canAllocate;

        if (btnAll) { btnAll.disabled = locked || total === 0 || on.length === total; }
        if (btnNone) { btnNone.disabled = locked || on.length === 0; }

        // the cards too, not only the buttons: a read-only operator must not be able to
        // build up an "Unsaved" state and then be stopped by a leave-site prompt, and a
        // tick landing mid-request must not contradict the success toast
        var boxes = grid.querySelectorAll("input[type=checkbox]");

        for (var b = 0; b < boxes.length; b++) { boxes[b].disabled = locked; }

        dirty = !same(on, saved);
        if (dirtyPill) { dirtyPill.hidden = !dirty; }

        if (btnAlloc) { btnAlloc.disabled = busy || !canAllocate; }
    }

    function render() {
        var frag = document.createDocumentFragment();

        for (var i = 0; i < HOTELS.length; i++) {
            var hotel = HOTELS[i] || {};
            var id = hotel.id === undefined || hotel.id === null ? "" : String(hotel.id);
            if (!id) { continue; }

            var name = hotel.name === undefined || hotel.name === null ? "" : String(hotel.name);

            var label = document.createElement("label");
            label.className = "hotelstouser-item";

            var cb = document.createElement("input");
            cb.type = "checkbox";
            cb.value = id;
            cb.name = "HotelIds";
            cb.checked = false;

            var box = document.createElement("span");
            box.className = "hotelstouser-box";
            box.setAttribute("aria-hidden", "true");
            box.innerHTML = TICK;                 // a fixed literal, never data

            var text = document.createElement("span");
            text.className = "hotelstouser-item-name";
            text.textContent = name;              // data goes through textContent
            text.title = name;

            cb.addEventListener("change", onToggle);

            label.appendChild(cb);
            label.appendChild(box);
            label.appendChild(text);
            frag.appendChild(label);
        }

        while (grid.firstChild) { grid.removeChild(grid.firstChild); }
        grid.appendChild(frag);
    }

    function onToggle(ev) {
        var cb = ev.currentTarget;
        var label = cb.parentNode;

        if (label && label.classList) {
            if (cb.checked) { label.classList.add("is-on"); }
            else { label.classList.remove("is-on"); }
        }

        sync();
    }

    function setAll(on) {
        var boxes = grid.querySelectorAll("input[type=checkbox]");

        for (var i = 0; i < boxes.length; i++) {
            boxes[i].checked = on;

            var label = boxes[i].parentNode;
            if (label && label.classList) {
                if (on) { label.classList.add("is-on"); }
                else { label.classList.remove("is-on"); }
            }
        }

        sync();
    }

    // ----------------------------------------------------------- user chip
    function setWho(userId) {
        if (!who || !whoDiv) { return; }

        if (!userId || userId === "0") {
            who.hidden = true;
            whoDiv.hidden = true;
            return;
        }

        var option = sel.options[sel.selectedIndex];
        var name = option ? option.text : "";
        var email = option ? (option.getAttribute("data-email") || "") : "";

        var parts = name.split(/[.\s_-]+/);
        var a = parts.length > 0 && parts[0] ? parts[0].charAt(0) : "";
        var b = parts.length > 1 && parts[1] ? parts[1].charAt(0) : "";

        if (initials) { initials.textContent = (a + b).toUpperCase() || "?"; }
        if (whoName) { whoName.textContent = name; }

        if (whoSub) {
            var n = allocated[userId];
            whoSub.textContent = n === undefined
                ? email
                : email + "  ·  " + n + (n === 1 ? " hotel allocated" : " hotels allocated");
        }

        who.hidden = false;
        whoDiv.hidden = false;
    }

    // ------------------------------------------------------------- loading
    function load(userId) {
        // a dialog that was asking about the previous user must not survive the switch:
        // its Yes would otherwise confirm one sentence and act on another account
        closeModal();
        confirmed = false;

        current = userId;
        saved = [];
        setWho(userId);

        if (!userId || userId === "0") {
            show(idle);
            if (foot) { foot.hidden = true; }
            setAll(false);
            sync();
            return;
        }

        if (HOTELS.length === 0) {
            show(empty);
            if (foot) { foot.hidden = true; }
            sync();
            return;
        }

        // every box starts clear; the user ticks what this account should have
        setAll(false);
        show(grid);
        if (foot) { foot.hidden = false; }
        sync();
    }

    // --------------------------------------------------------------- modal
    // One dialog, two jobs: leaving a user with unticked changes, and confirming an
    // Allocate that is about to replace hotels the account already has.
    var modalJob = "";

    function optionFor(value) {
        for (var i = 0; i < sel.options.length; i++) {
            if (sel.options[i].value === value) { return sel.options[i]; }
        }

        return null;
    }

    // 0 = the account holds nothing, n > 0 = it holds n, -1 = the server could not say.
    // -1 must NOT collapse to 0: that would switch the replace warning off exactly when
    // the page knows least.
    function have(value) {
        var option = optionFor(value);
        var n = option ? parseInt(option.getAttribute("data-have"), 10) : -1;
        return isNaN(n) ? -1 : n;
    }

    function fillModal(title, lead, name, tail, yesText) {
        modalOpener = document.activeElement;

        if (modalTitle) { modalTitle.textContent = title; }

        if (modalBody) {
            while (modalBody.firstChild) { modalBody.removeChild(modalBody.firstChild); }

            modalBody.appendChild(document.createTextNode(lead));

            var strong = document.createElement("b");
            strong.id = "hotelstouserModalUser";
            strong.textContent = name;          // textContent: a username is data
            modalBody.appendChild(strong);

            modalBody.appendChild(document.createTextNode(tail));
        }

        if (btnYes) { btnYes.textContent = yesText; }
        if (veil) { veil.hidden = false; }
        if (modal) { modal.hidden = false; }
        if (btnNo) { btnNo.focus(); }
    }

    function openSwitchModal(nextValue) {
        modalJob = "switch";
        pendingUser = nextValue;
        modalSubject = null;

        var option = optionFor(nextValue);

        fillModal(
            "Unsaved changes",
            "The hotel selection was changed but not allocated. Switch to ",
            option ? option.text : "another user",
            " and discard it?",
            "Discard & switch");
    }

    function openReplaceModal(userId, count) {
        modalJob = "replace";
        pendingUser = null;
        modalSubject = userId;

        var option = optionFor(userId);
        var had = have(userId);

        var lead = had < 0
            ? " may already have hotels allocated - the current list could not be read."
            : " already has " + had + (had === 1 ? " hotel" : " hotels") + ".";

        fillModal(
            "Replace hotel access",
            "",
            option ? option.text : "this user",
            lead + " Allocate replaces that list with the " + count +
            (count === 1 ? " hotel" : " hotels") + " ticked here. Continue?",
            "Yes, replace");
    }

    function closeModal() {
        modalJob = "";
        pendingUser = null;
        modalSubject = null;

        if (veil) { veil.hidden = true; }
        if (modal) { modal.hidden = true; }

        // the focused button has just become display:none, so focus would fall to <body>
        // and the next Tab would restart at the top of the page
        if (modalOpener && typeof modalOpener.focus === "function") {
            try { modalOpener.focus(); } catch (e) { /* the node may be gone */ }
        }

        modalOpener = null;
    }

    // ------------------------------------------------------------- the post
    function token() {
        // the field name comes from the server: @Html.AntiForgeryToken() names the input
        // after AntiforgeryOptions.FormFieldName, which a host is free to have renamed
        var field = null;

        try {
            field = root.querySelector('input[name="' + tokenField + '"]');
        } catch (e) {
            // a configured field name with a quote in it would make that an invalid
            // selector, and the throw would land after setBusy(true)
            field = null;
        }

        if (!field) { field = root.querySelector('input[name^="__RequestVerification"]'); }

        return field ? field.value : "";
    }

    function setBusy(on) {
        busy = on;

        if (allocIc) {
            allocIc.innerHTML = on
                ? '<svg class="hotelstouser-spin" width="14" height="14" viewBox="0 0 24 24"' +
                  ' fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round">' +
                  '<path d="M21 12a9 9 0 1 1-6.2-8.6"/></svg>'
                : '<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor"' +
                  ' stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round">' +
                  '<path d="M20 6 9 17l-5-5"/></svg>';
        }

        if (allocTx) { allocTx.textContent = on ? "Allocating" : "Allocate"; }

        sync();
    }

    function allocate() {
        if (busy) { return; }

        // consumed here, whatever happens below. Left set past an early return it would
        // silently wave the NEXT allocate through without the replace confirmation.
        var wasConfirmed = confirmed;
        confirmed = false;

        if (!canAllocate) {
            toast("warn", "Not allowed", "Your account is not allowed to allocate hotels.");
            return;
        }

        var userId = sel.value;

        if (!userId || userId === "0") {
            toast("warn", "No user selected", "Please choose a user first.");
            sel.focus();
            return;
        }

        var ids = picked();

        if (ids.length === 0) {
            toast("warn", "No hotel selected", "Tick at least one hotel to allocate.");
            return;
        }

        // Allocate is a replace, not an add: the server deletes every row this account
        // has and writes the ticked list. Nothing is pre-ticked, so an operator who ticks
        // one hotel would quietly revoke the rest. Say so before it happens.
        if (have(userId) !== 0 && !wasConfirmed) {
            openReplaceModal(userId, ids.length);
            return;
        }

        setBusy(true);

        var done = false;        // XHR fires readystatechange AND error on a dead socket

        var request = new XMLHttpRequest();
        request.open("POST", allocateUrl, true);
        request.timeout = 30000;
        request.setRequestHeader("Content-Type", "application/json; charset=utf-8");
        request.setRequestHeader(tokenHeader, token());
        request.setRequestHeader("X-Requested-With", "XMLHttpRequest");

        request.onreadystatechange = function () {
            if (request.readyState !== 4) { return; }
            if (done) { return; }

            // status 0 means the transfer never completed; let onerror say so, once
            if (request.status === 0) { return; }

            done = true;
            setBusy(false);

            if (request.status === 401 || request.status === 403) {
                toast("bad", "Session expired", "Please sign in again and retry.");
                return;
            }

            if (request.status < 200 || request.status >= 300) {
                toast("bad", "Something went wrong", "Please try again later.");
                return;
            }

            var answer = null;

            try {
                answer = JSON.parse(request.responseText);
            } catch (e) {
                answer = null;
            }

            if (!answer || !answer.ok) {
                toast("bad", "Not allocated",
                    (answer && answer.message) ? answer.message : "Please try again later.");
                return;
            }

            // only now does the server's list match the screen
            saved = ids.slice();
            allocated[userId] = answer.count;

            var option = optionFor(userId);
            if (option) { option.setAttribute("data-have", String(answer.count)); }

            setWho(userId);
            sync();

            toast("ok", "Hotels allocated",
                answer.count + (answer.count === 1 ? " hotel" : " hotels") +
                " allocated to " + (sel.options[sel.selectedIndex] ? sel.options[sel.selectedIndex].text : ""));
        };

        request.onerror = function () {
            if (done) { return; }

            done = true;
            setBusy(false);
            toast("bad", "No connection", "The allocate could not be sent. Please try again.");
        };

        request.ontimeout = function () {
            if (done) { return; }

            done = true;
            setBusy(false);
            toast("bad", "Timed out",
                "The allocate did not finish. Reload the page and check before trying again.");
        };

        request.send(JSON.stringify({ userId: userId, hotelIds: ids }));
    }

    // -------------------------------------------------------------- wiring
    sel.addEventListener("change", function () {
        if (busy) { sel.value = current; return; }

        if (dirty) {
            var next = sel.value;
            sel.value = current;
            openSwitchModal(next);
            return;
        }

        load(sel.value);
    });

    if (btnNo) { btnNo.addEventListener("click", closeModal); }
    if (veil) { veil.addEventListener("click", closeModal); }

    if (btnYes) {
        btnYes.addEventListener("click", function () {
            var job = modalJob;
            var next = pendingUser;
            var subject = modalSubject;

            closeModal();

            if (job === "replace") {
                // the dropdown can be reached with the keyboard while the dialog is open.
                // If it moved, the sentence they read was about a different account.
                if (subject !== sel.value) {
                    toast("warn", "User changed",
                        "The selected user changed, so nothing was allocated. Press Allocate again.");
                    return;
                }

                confirmed = true;
                allocate();
                return;
            }

            dirty = false;
            if (next !== null) { sel.value = next; load(next); }
        });
    }

    document.addEventListener("keydown", function (ev) {
        if (!modal || modal.hidden) { return; }

        if (ev.key === "Escape") { closeModal(); return; }

        // the dialog is the last element on the page, so without this a single Shift+Tab
        // walks straight back onto the live controls behind the backdrop
        if (ev.key === "Tab") {
            ev.preventDefault();

            var next = document.activeElement === btnYes ? btnNo : btnYes;
            if (next) { next.focus(); }
        }
    });

    if (btnAll) { btnAll.addEventListener("click", function () { setAll(true); }); }
    if (btnNone) { btnNone.addEventListener("click", function () { setAll(false); }); }
    if (btnAlloc) { btnAlloc.addEventListener("click", allocate); }

    window.addEventListener("beforeunload", function (ev) {
        if (!dirty) { return undefined; }

        ev.preventDefault();
        ev.returnValue = "";
        return "";
    });

    // ---------------------------------------------------------------- start
    render();
    load(sel.value);
})();
