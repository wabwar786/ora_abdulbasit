/* =============================================================
   Hotels Permissions  (build 20261125c)

   Part 1 is the Assign Module (PagesToHotel) script, unchanged
   except for three "announce" lines marked HOTELS PERMISSIONS.
   Part 2, at the end, adds each page's actions under the page.

   The Web Forms page posted the whole form back for every click
   and carried the ticked state in view state. The catalogue is
   rendered into the page here and each action sends only what it
   needs.

   No library: every icon is inline SVG, and the modal, the toast
   and the instant search are the module's own.
   ============================================================= */
(function () {
    'use strict';

    var root = document.querySelector('.pagestohotel-root');
    if (!root) { return; }

    function $(sel) { return root.querySelector(sel); }
    function $$(sel) { return Array.prototype.slice.call(root.querySelectorAll(sel)); }

    function esc(s) {
        return String(s == null ? '' : s)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }

    /* ---------------------------------------------------- the toast */

    var ICON_INFO = '<circle cx="12" cy="12" r="9"/><path d="M12 11v5M12 8h0"/>';
    var ICON_TICK = '<circle cx="12" cy="12" r="9"/><path d="m8 12.5 2.5 2.5L16 9.5"/>';
    var ICON_WARN = '<path d="M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z"/><path d="M12 9v4M12 17h0"/>';

    var toast = $('#pthToast');
    var toastTimer = null;

    function say(message, kind) {
        $('#pthToastText').textContent = message;

        $('#pthToastIcon').innerHTML =
            kind === 'error' ? ICON_WARN : (kind === 'success' ? ICON_TICK : ICON_INFO);

        toast.className = 'pagestohotel-toast' +
            (kind === 'error' ? ' pagestohotel-toast-error' : '') +
            (kind === 'success' ? ' pagestohotel-toast-success' : '');
        toast.hidden = false;

        window.clearTimeout(toastTimer);
        toastTimer = window.setTimeout(function () { toast.hidden = true; }, 4200);

        setStatus(message, kind);
    }

    $('#pthToastX').addEventListener('click', function () {
        window.clearTimeout(toastTimer);
        toast.hidden = true;
    });

    /* HOTELS PERMISSIONS: tells part 2 (below) what just happened, and
       lets it use this page's toast and busy overlay. */
    function announce(name, detail) {
        try { root.dispatchEvent(new CustomEvent('pagestohotel:' + name, { detail: detail || {} })); }
        catch (e) { /* very old browser: the actions simply are not saved */ }
    }
    root.addEventListener('hotelsperms:say', function (e) {
        if (e.detail && e.detail.message) { say(e.detail.message, e.detail.kind || 'info'); }
    });

    function setStatus(message, kind) {
        var pill = $('#pthStatus');

        pill.hidden = !message;
        if (!message) { return; }

        $('#pthStatusText').textContent = message;
        $('#pthStatusIcon').innerHTML =
            kind === 'error' ? ICON_WARN : (kind === 'success' ? ICON_TICK : '<circle cx="12" cy="12" r="9"/>');

        pill.className = 'pagestohotel-status ' +
            (kind === 'error' ? 'pagestohotel-status-err'
                : (kind === 'success' ? 'pagestohotel-status-ok' : 'pagestohotel-status-idle'));
    }

    /* ------------------------------------------------- the modal */

    var openOverlay = null;
    var confirmWork = null;

    function openModal(overlay) {
        closeModal();
        overlay.hidden = false;
        openOverlay = overlay;

        var cancel = overlay.querySelector('[data-close]:not(.pagestohotel-modal-x)');
        if (cancel) { cancel.focus(); }
    }

    function closeModal() {
        if (!openOverlay) { return; }
        openOverlay.hidden = true;
        openOverlay = null;
    }

    root.addEventListener('click', function (e) {
        if (e.target.closest('[data-close]')) { closeModal(); return; }
        if (e.target.classList && e.target.classList.contains('pagestohotel-overlay')) { closeModal(); }
    });

    document.addEventListener('keydown', function (e) {
        if (e.key === 'Escape') { closeModal(); }
    });

    var MARK_WARN = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z"/><path d="M12 9v4M12 17h0"/></svg>';
    var MARK_BIN = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 6h18M8 6V4h8v2M19 6l-1 14H6L5 6"/><path d="M10 11v6M14 11v6"/></svg>';

    function ask(options) {
        $('#pthConfirmTitle').textContent = options.title;
        $('#pthConfirmHead').textContent = options.head;
        $('#pthConfirmSub').textContent = options.sub;
        $('#pthConfirmTarget').textContent = options.target || '';
        $('#pthConfirmMark').innerHTML = options.danger ? MARK_BIN : MARK_WARN;

        $('#pthConfirmWarn').className =
            'pagestohotel-warn' + (options.danger ? '' : ' pagestohotel-warn-plain');

        var go = $('#pthConfirmGo');
        go.textContent = options.go;
        go.className = 'pagestohotel-btn ' +
            (options.danger ? 'pagestohotel-btn-danger' : 'pagestohotel-btn-primary');

        confirmWork = options.then;
        openModal($('#pthConfirmOverlay'));
    }

    $('#pthConfirmGo').addEventListener('click', function () {
        var work = confirmWork;
        confirmWork = null;
        closeModal();
        if (work) { work(); }
    });

    /* ---------------------------------------------------------------------
       The JSON casing.

       ASP.NET Core serialises camelCase by DEFAULT, but a project can set
       PropertyNamingPolicy = null in Program.cs and get PascalCase instead -
       and this module may not touch Program.cs to find out which. Read under
       the wrong casing, result.ok is undefined, every answer looks like a
       failure and the page sits there with no clue why. So every value off
       the wire goes through this, which accepts either.
       --------------------------------------------------------------------- */

    function val(o, name) {
        if (o === null || typeof o !== 'object') { return undefined; }
        if (o[name] !== undefined) { return o[name]; }

        return o[name.charAt(0).toUpperCase() + name.slice(1)];
    }

    /* ---------------------------------------------------------------------
       Where to send the requests.

       data-base is written by the view so the module works under a virtual
       directory. It is CHECKED rather than trusted: if a Razor expression
       ever lands in it as literal text, every fetch would 404 and the page
       would look broken with nothing in any log to say why. The fallback is
       the address of the page we are already on, which IS the route.
       --------------------------------------------------------------------- */

    function baseFrom(attr) {
        var v = (attr || '').trim();

        if (/^\/[A-Za-z0-9._~\-]*(\/[A-Za-z0-9._~\-]+)*$/.test(v) && v.indexOf('(') === -1) {
            return v.replace(/\/+$/, '');
        }

        var here = String(window.location.pathname || '/PagesToHotel');

        return here.replace(/\/Index\/*$/i, '').replace(/\/+$/, '') || '/PagesToHotel';
    }

    var BASE = baseFrom(root.getAttribute('data-base'));

    var tokenField = document.querySelector('#propertyPermissionsToken input[name="__RequestVerificationToken"]');
    var TOKEN = tokenField ? tokenField.value : '';

    /* ------------------------------------------------- the server */

    var working = false;

    /** Asked BEFORE a caller changes anything, never after. */
    function canAct() {
        if (!working) { return true; }

        say('One moment - the last change is still saving.', 'error');
        return false;
    }

    root.addEventListener('hotelsperms:busy', function (e) { setBusy(!!(e.detail && e.detail.on)); });

    function setBusy(on) {
        working = !!on;

        $('#pthLoading').hidden = !on;

        $$('[data-act], #pthAllocate, #pthAllocateAll, #pthDelete, #pthPreview, #pthHotels')
            .forEach(function (el) { if (el) { el.disabled = !!on; } });
    }

    var EXPIRED = 'Your session has expired. Please reload the page and sign in again.';
    var GENERIC = 'Something went wrong. Please try again later.';

    function settle(response, timer) {
        window.clearTimeout(timer);

        // Cookie authentication does not answer 401: it REDIRECTS to the
        // login page, and fetch follows that, so the status is 200 with an
        // HTML body. An expired anti-forgery token is a 400, not a 403.
        if (response.redirected) { return { ok: false, message: EXPIRED }; }

        if (!response.ok) {
            if (response.status === 401) { return { ok: false, message: EXPIRED }; }

            if (response.status === 403) {
                return { ok: false, message: 'You are not ELIGIBLE to do this!' };
            }

            if (response.status === 400) {
                // 400 is an expired anti-forgery token - but it is also model
                // binding, which answers with problem+json. Telling someone to
                // sign in again over a malformed body is a loop with no end.
                var kind = response.headers.get('content-type') || '';

                return kind.indexOf('problem+json') !== -1
                    ? { ok: false, message: GENERIC }
                    : { ok: false, message: EXPIRED };
            }

            return { ok: false, message: GENERIC };
        }

        var type = response.headers.get('content-type') || '';

        // a login page came back with a 200
        if (type.indexOf('json') === -1) { return { ok: false, message: EXPIRED }; }

        return response.json();
    }

    /* Allocating to every property is the longest thing this page does, so
       the timeout is generous - but it IS there: a request that never settles
       would leave the page under its spinner until someone reloaded. */
    function timed(ms) {
        var abort = null;
        var timer = null;

        if (typeof AbortController === 'function') {
            abort = new AbortController();
            timer = window.setTimeout(function () { abort.abort(); }, ms || 75000);
        }

        return { signal: abort ? abort.signal : undefined, timer: timer };
    }

    function get(path) {
        var t = timed();

        return fetch(BASE + '/' + path, {
            method: 'GET',
            credentials: 'same-origin',
            cache: 'no-store',
            signal: t.signal,
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        }).then(function (r) {
            return settle(r, t.timer);
        }).catch(function () {
            window.clearTimeout(t.timer);
            return { ok: false, message: GENERIC };
        });
    }

    function post(path, body, ms) {
        var t = timed(ms);

        return fetch(BASE + '/' + path, {
            method: 'POST',
            credentials: 'same-origin',
            cache: 'no-store',
            signal: t.signal,
            headers: {
                'Content-Type': 'application/json',
                'RequestVerificationToken': TOKEN,
                'X-Requested-With': 'XMLHttpRequest'
            },
            body: JSON.stringify(body || {})
        }).then(function (r) {
            return settle(r, t.timer);
        }).catch(function () {
            window.clearTimeout(t.timer);
            return { ok: false, message: GENERIC };
        });
    }

    /* --------------------------------------------- the catalogue */

    /** A data island, or null when it did not render. */
    function island(id) {
        var el = document.getElementById(id);

        if (!el) { return null; }

        try {
            var parsed = JSON.parse(el.textContent || '[]');

            return (Object.prototype.toString.call(parsed) === '[object Array]' && parsed.length)
                ? parsed
                : null;
        } catch (e) {
            return null;
        }
    }

    /* [page_name, menu, category, location, show] - a fixed-order array, not
       an object: a few hundred rows repeating the property names is
       kilobytes of the page spent on nothing. */
    var PAGES = (island('pthPagesData') || []).map(function (r, n) {
        return {
            /* key is the ROW's own index, not the page_name. AddMenuTB has no
               unique index on page_name, so the same page can appear twice
               under different menus - and keying on the name gave both rows
               the same data-pick, so ticking either toggled both and one of
               them could never be reached. The server still writes BY NAME;
               this is only how the browser tells two rows apart. */
            key: 'r' + n,
            pageName: String(r[0]),
            menu: String(r[1] || ''),
            category: String(r[2] || '') || 'Other',
            location: String(r[3] || ''),
            show: Number(r[4]),
            picked: false,
            support: false
        };
    });

    /* [email, name] */
    var HOTELS = (island('pthHotelsData') || []).map(function (r) {
        return { email: String(r[0]), name: String(r[1] || r[0]) };
    });

    /* ------------------------------------------------ the dropdowns */

    var previewBox = $('#pthPreview');
    var hotelsBox = $('#pthHotels');

    /* ddl_hotels and lbHotels - both were bound to the same query, and the
       value was the EMAIL. That is kept: the server resolves it to a
       hotel_id the same way the page did. */
    (function fillHotels() {
        var opts = '<option value="0">--Select hotel--</option>';
        var list = '';

        HOTELS.forEach(function (h) {
            var o = '<option value="' + esc(h.email) + '">' + esc(h.name) + '</option>';
            opts += o;
            list += o;
        });

        previewBox.innerHTML = opts;
        hotelsBox.innerHTML = list;
    })();

    /* The lists carry the EMAIL as their value, because that is what the
       page used and what the server resolves. People read NAMES, so anything
       shown on screen goes through this. */
    var HOTEL_NAME = {};

    HOTELS.forEach(function (h) { HOTEL_NAME[h.email] = h.name; });

    function hotelName(email) { return HOTEL_NAME[email] || email; }

    function hotelNames(emails) { return emails.map(hotelName); }

    function selectedHotels() {
        return $$('#pthHotels option').filter(function (o) { return o.selected; })
            .map(function (o) { return o.value; });
    }

    function syncHotelCount() {
        var chosen = selectedHotels();
        var n = chosen.length;

        $('#pthHotelCount').textContent =
            n + ' selected' + (n ? '' : ' \u2014 pick at least one');
        $('#pthClearHotels').disabled = !n;

        // the chips, so what was picked stays readable after the list scrolls
        var chips = $('#pthChips');
        chips.hidden = !n;

        chips.innerHTML = chosen.map(function (h) {
            return '<span class="pagestohotel-chip">' +
                       '<span>' + esc(hotelName(h)) + '</span>' +
                       '<button type="button" data-drop="' + esc(h) + '" ' +
                               'aria-label="Remove ' + esc(hotelName(h)) + '">&times;</button>' +
                   '</span>';
        }).join('');

        // the sticky bar names where the actions will land
        render();
    }

    $('#pthChips').addEventListener('click', function (e) {
        var drop = e.target.getAttribute && e.target.getAttribute('data-drop');
        if (!drop) { return; }

        $$('#pthHotels option').forEach(function (o) {
            if (o.value === drop) { o.selected = false; }
        });

        syncHotelCount();
    });

    hotelsBox.addEventListener('change', syncHotelCount);

    $('#pthClearHotels').addEventListener('click', function () {
        $$('#pthHotels option').forEach(function (o) { o.selected = false; });
        syncHotelCount();
    });

    /* ddl_hotels - CheckedPages: tick what this property already has */
    /* ddl_hotels / CheckedPages - ask the server what this property has. */
    previewBox.addEventListener('change', function () {
        if (!canAct()) { return; }

        var hotel = previewBox.value;
        var on = hotel && hotel !== '0';
        var name = on && previewBox.selectedIndex > -1
            ? String(previewBox.options[previewBox.selectedIndex].text).trim()
            : '';

        $('#pthPreviewing').hidden = !on;
        $('#pthPreviewName').textContent = name;

        if (!on) {
            baseline = null;
            PAGES.forEach(function (p) { p.picked = false; p.support = false; });
            render();
            say('Preview cleared.', 'info');
            announce('preview', { email: '' });   // HOTELS PERMISSIONS
            return;
        }

        var mine = ++previewSeq;

        setBusy(true);

        get('Allocated?email=' + encodeURIComponent(hotel)).then(function (result) {
            setBusy(false);

            // a newer property has been chosen since this went out
            if (mine !== previewSeq) { return; }

            if (!result || !val(result, 'ok')) {
                say(val(result, 'message') || 'That property could not be read.', 'error');
                return;
            }

            var has = {};

            (val(result, 'rows') || []).forEach(function (r) {
                has[String(val(r, 'pageName'))] = !!val(r, 'support');
            });

            // what this property has RIGHT NOW - everything after is a change
            baseline = has;

            PAGES.forEach(function (p) {
                var had = Object.prototype.hasOwnProperty.call(has, p.pageName);
                p.picked = had;
                p.support = had ? has[p.pageName] : false;
            });

            render();
            say('Showing what ' + name + ' already has.', 'success');
            announce('preview', { email: hotel });   // HOTELS PERMISSIONS
        });
    });

    /* ------------------------------------------------- the pages */

    var term = '';
    var onlyPicked = false;          // the Show: All / Selected toggle
    var shut = {};                   // which categories are collapsed
    var kinds = {};                  // legend filter: restricted / council / normal
    var previewSeq = 0;              // only the newest preview may write

    /* What the previewed property ALREADY has, captured the moment Preview
       loads. Everything ticked or unticked after that is a CHANGE, and the
       page can finally say which. Null when nothing is being previewed. */
    var baseline = null;

    function matches(p) {
        if (onlyPicked && !p.picked) { return false; }
        if (anyKind() && !kinds[kindOf(p)]) { return false; }
        if (!term) { return true; }

        return (p.menu + ' ' + p.pageName + ' ' + p.category + ' ' + p.location)
            .toLowerCase().indexOf(term) !== -1;
    }

    /* The page's own rule for the left strip, named so the legend can filter
       on exactly the same thing it colours. */
    function kindOf(p) {
        if (p.show === 0) { return 'restricted'; }
        if (p.category.toLowerCase() === 'council') { return 'council'; }
        return 'normal';
    }

    function anyKind() {
        return kinds.restricted || kinds.council || kinds.normal;
    }

    /** '' when the page matches what the property has, 'add' or 'drop' when
        it does not. Only meaningful while a property is being previewed. */
    function deltaOf(p) {
        if (!baseline) { return ''; }

        // baseline comes from the server, which knows pages by NAME
        var had = Object.prototype.hasOwnProperty.call(baseline, p.pageName);

        if (p.picked && !had) { return 'add'; }
        if (!p.picked && had) { return 'drop'; }

        return '';
    }

    function render() {
        var host = $('#pthPages');
        var stateEl = $('#pthState');

        var visible = PAGES.filter(matches);
        var picked = PAGES.filter(function (p) { return p.picked; }).length;

        $('#pthCount').textContent = String(visible.length);

        var note = $('#pthFiltered');

        note.hidden = !term && !onlyPicked;
        note.textContent = (term || onlyPicked) ? 'of ' + PAGES.length + ' total' : '';

        $('#pthPicked').textContent = picked + ' selected';

        // the sticky bar, and what it says about where the actions will land
        var bar = $('#pthBar');
        bar.hidden = !picked;

        if (picked) {
            $('#pthBarCount').textContent = String(picked);
        }

        // what is about to change on the previewed property
        var adds = 0, drops = 0;

        if (baseline) {
            PAGES.forEach(function (p) {
                var d = deltaOf(p);
                if (d === 'add') { adds++; }
                else if (d === 'drop') { drops++; }
            });
        }

        var deltas = $('#pthDeltas');
        deltas.hidden = !baseline || (!adds && !drops);

        if (!deltas.hidden) {
            var addEl = $('#pthDeltaAdd');
            var dropEl = $('#pthDeltaDrop');

            addEl.hidden = !adds;
            addEl.textContent = '+' + adds + ' add';

            dropEl.hidden = !drops;
            dropEl.textContent = '\u2212' + drops + ' remove';
        }

        if (picked) {

            var hotels = selectedHotels().length;
            var preview = previewBox.value && previewBox.value !== '0'
                ? hotelName(previewBox.value) : '';

            $('#pthBarNote').textContent =
                (hotels ? hotels + ' propert' + (hotels === 1 ? 'y' : 'ies') + ' selected'
                        : 'No properties selected yet') +
                (preview ? ' \u00b7 preview: ' + preview : '');
        }

        if (!visible.length) {
            host.innerHTML = '';

            var head, sub;

            if (onlyPicked && !picked) {
                head = 'Nothing selected yet.';
                sub = 'Tick the pages you want, then come back to this view.';
            } else if (term) {
                head = 'No pages match \u201c' + esc(term) + '\u201d.';
                sub = 'Try a different word, or clear the search.';
            } else {
                head = 'No pages to show.';
                sub = 'AddMenuTB returned nothing for this view.';
            }

            stateEl.innerHTML =
                '<div class="pagestohotel-empty">' +
                    '<span class="pagestohotel-empty-mark">' +
                        '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">' +
                        '<circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/></svg>' +
                    '</span>' +
                    '<b>' + head + '</b>' +
                    '<span>' + sub + '</span>' +
                '</div>';

            stateEl.hidden = false;
            return;
        }

        stateEl.hidden = true;

        // group the visible pages back into their categories, in order
        var order = [];
        var byCat = {};

        visible.forEach(function (p) {
            if (!byCat[p.category]) { byCat[p.category] = []; order.push(p.category); }
            byCat[p.category].push(p);
        });

        var html = '';

        order.forEach(function (category) {
            var list = byCat[category];
            var on = list.filter(function (p) { return p.picked; }).length;
            var closed = !!shut[category];

            // the category, as a row INSIDE the list. Its tick cell lines up
            // with the page ticks below it, and it selects the whole group.
            var allOn = list.length > 0 && on === list.length;

            html += '<tr class="pagestohotel-catrow" data-cat="' + esc(category) + '">' +
                '<td class="pagestohotel-tickcell">' +
                    '<input type="checkbox" class="pagestohotel-check" data-catpick="' + esc(category) + '" ' +
                           (allOn ? 'checked ' : '') +
                           'aria-label="Select all pages in ' + esc(category) + '" />' +
                '</td>' +
                '<td colspan="3">' +
                    '<span class="pagestohotel-catline">' +
                        '<span class="pagestohotel-catname">' +
                            '<svg class="pagestohotel-caret' + (closed ? ' pagestohotel-caret-shut' : '') +
                                 '" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round">' +
                            '<path d="m6 9 6 6 6-6"/></svg>' +
                            esc(category) +
                        '</span>' +
                        '<span class="pagestohotel-catright">' +
                            '<span class="pagestohotel-catpicked"' + (on ? '' : ' hidden') + '>' + on + ' selected</span>' +
                            '<span class="pagestohotel-catcount">' + list.length + ' pages</span>' +
                        '</span>' +
                    '</span>' +
                '</td>' +
            '</tr>';

            if (closed) { return; }

            list.forEach(function (p) {
                var d = deltaOf(p);

                html += '<tr class="pagestohotel-prow pagestohotel-kind-' + kindOf(p) +
                        (p.picked ? ' pagestohotel-prow-on' : '') +
                        '" data-key="' + esc(p.key) + '">' +

                    '<td class="pagestohotel-tickcell" data-label="Select">' +
                        '<input type="checkbox" class="pagestohotel-check" data-pick="' + esc(p.key) + '" ' +
                               (p.picked ? 'checked ' : '') +
                               'aria-label="' + esc(p.menu) + '" />' +
                    '</td>' +

                    '<td class="pagestohotel-menucell" data-label="Menu">' +
                        '<span class="pagestohotel-menuline">' +
                            esc(p.menu) +
                            (d ? '<span class="pagestohotel-delta pagestohotel-delta-' +
                                     (d === 'add' ? 'add">New' : 'drop">Remove') + '</span>' : '') +
                        '</span>' +
                    '</td>' +

                    '<td class="pagestohotel-namecell" data-label="Page Name">' + esc(p.pageName) + '</td>' +

                    '<td class="pagestohotel-supcell pagestohotel-col-off" data-label="Support">' +
                        '<label class="pagestohotel-support ' +
                            (!p.picked ? 'pagestohotel-support-off'
                                : (p.support ? 'pagestohotel-support-on' : '')) +
                            '" title="Support - available once the page is selected">' +
                            '<input type="checkbox" class="pagestohotel-check" data-support="' + esc(p.key) + '" ' +
                                   (p.support ? 'checked ' : '') + (p.picked ? '' : 'disabled ') + '/>' +
                            'Support' +
                        '</label>' +
                    '</td>' +
                '</tr>';
            });
        });

        host.innerHTML = html;

        // the master box reflects what is on screen
        var all = visible.length && visible.every(function (p) { return p.picked; });
        var some = visible.some(function (p) { return p.picked; });

        $('#pthAll').checked = !!all;
        $('#pthAll').indeterminate = !all && some;

        /* indeterminate is a property, not an attribute, so it cannot be
           written into the html above - it is set here, once the rows exist. */
        $$('#pthPages [data-catpick]').forEach(function (box) {
            var mine = byCat[box.getAttribute('data-catpick')] || [];
            var ticked = mine.filter(function (p) { return p.picked; }).length;

            box.indeterminate = ticked > 0 && ticked < mine.length;
        });
    }

    function find(key) {
        for (var i = 0; i < PAGES.length; i++) {
            if (PAGES[i].key === key) { return PAGES[i]; }
        }
        return null;
    }

    /* one listener for the whole grid, however many cards there are */
    $('#pthPages').addEventListener('change', function (e) {
        // A write snapshots what is ticked, so changing it mid-flight would
        // leave the grid describing something the server was never sent.
        if (!canAct()) { render(); return; }

        var pick = e.target.getAttribute && e.target.getAttribute('data-pick');
        var sup = e.target.getAttribute && e.target.getAttribute('data-support');
        var cat = e.target.getAttribute && e.target.getAttribute('data-catpick');

        /* A category tick selects every page of that category THAT IS ON
           SCREEN - so with a search or a filter running it does what it
           appears to do, rather than quietly ticking rows nobody can see. */
        if (cat) {
            var on = e.target.checked;

            PAGES.forEach(function (p) {
                if (p.category !== cat || !matches(p)) { return; }

                p.picked = on;
                if (!on) { p.support = false; }
            });

            render();
            return;
        }

        if (pick) {
            var p = find(pick);
            if (!p) { return; }

            p.picked = e.target.checked;

            // Support follows its page, exactly as the page behaved
            if (!p.picked) { p.support = false; }

            render();
            return;
        }

        if (sup) {
            var s = find(sup);
            if (s && s.picked) { s.support = e.target.checked; render(); }
        }
    });

    /* a category head opens and shuts its own block - 73 cards is a long
       scroll, and this lets you shut the ones you are not working in */
    $('#pthPages').addEventListener('click', function (e) {
        // the group tick lives in this row too - it selects, it does not
        // collapse, so it gets out before the row's own handler runs
        if (e.target.getAttribute && e.target.getAttribute('data-catpick')) { return; }

        var head = e.target.closest ? e.target.closest('[data-cat]') : null;
        if (!head) { return; }

        var category = head.getAttribute('data-cat');
        shut[category] = !shut[category];
        render();
    });

    /* Show: All / Selected. Across 73 pages, "what have I actually ticked"
       was the question the page could not answer. */
    function setShow(picked) {
        onlyPicked = !!picked;

        $('#pthShowAll').setAttribute('aria-pressed', String(!onlyPicked));
        $('#pthShowPicked').setAttribute('aria-pressed', String(onlyPicked));

        render();
    }

    $('#pthShowAll').addEventListener('click', function () { setShow(false); });
    $('#pthShowPicked').addEventListener('click', function () { setShow(true); });

    /* the legend filters - press a key to see only that kind */
    $$('.pagestohotel-key').forEach(function (key) {
        key.addEventListener('click', function () {
            var kind = key.getAttribute('data-kind');

            kinds[kind] = !kinds[kind];
            key.setAttribute('aria-pressed', String(!!kinds[kind]));

            render();
        });
    });

    /* Support, in bulk, for the pages that are ticked. Support only means
       anything on a ticked page, so an unticked one is left alone. */
    function setSupportAll(on) {
        if (!canAct()) { return; }

        var picked = PAGES.filter(function (p) { return p.picked && matches(p); });

        if (!picked.length) { say('Tick some pages first.', 'error'); return; }

        picked.forEach(function (p) { p.support = on; });

        render();
        say('Support ' + (on ? 'set on' : 'cleared for') + ' ' + picked.length + ' pages.', 'info');
    }

    $('#pthSupAll').addEventListener('click', function () { setSupportAll(true); });
    $('#pthSupNone').addEventListener('click', function () { setSupportAll(false); });

    /* Keyboard. "/" is the search, Ctrl+A selects what is on screen - a
       73-card list is a lot of mousework otherwise. */
    /* On the ROOT, not the document: a listener on the document would steal
       "/" and Ctrl+A from the whole application wherever this view renders. */
    root.addEventListener('keydown', function (e) {
        var el = e.target;
        var typing = el && (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA' ||
                            el.tagName === 'SELECT' || el.isContentEditable);

        if (e.key === '/' && !typing) {
            e.preventDefault();
            $('#pthSearch').focus();
            $('#pthSearch').select();
            return;
        }

        if ((e.ctrlKey || e.metaKey) && (e.key === 'a' || e.key === 'A') && !typing) {
            e.preventDefault();

            if (!canAct()) { return; }

            PAGES.filter(matches).forEach(function (p) { p.picked = true; });
            render();
        }
    });

    /* the ONE select-all - every page currently on screen */
    $('#pthAll').addEventListener('change', function () {
        if (!canAct()) { render(); return; }

        var on = $('#pthAll').checked;

        PAGES.filter(matches).forEach(function (p) {
            p.picked = on;
            if (!on) { p.support = false; }
        });

        render();
    });

    /* ------------------------------------------- instant search */

    var debounce = null;
    var searchBox = $('#pthSearch').closest('.pagestohotel-search');

    function refresh() {
        term = $('#pthSearch').value.trim().toLowerCase();
        searchBox.classList.toggle('pagestohotel-has-value', !!$('#pthSearch').value);
        render();
    }

    $('#pthSearch').addEventListener('input', function () {
        window.clearTimeout(debounce);
        debounce = window.setTimeout(refresh, 250);
    });

    $('#pthSearch').addEventListener('keydown', function (e) {
        if (e.key === 'Enter') { e.preventDefault(); window.clearTimeout(debounce); refresh(); }
        if (e.key === 'Escape') { e.preventDefault(); $('#pthSearch').value = ''; refresh(); }
    });

    $('#pthSearchClear').addEventListener('click', function () {
        $('#pthSearch').value = '';
        refresh();
        $('#pthSearch').focus();
    });

    /* --------------------------------------------- the three actions */

    function pickedPages() {
        return PAGES.filter(function (p) { return p.picked; });
    }

    /** What every write sends: the ticked pages, and which of them carry Support. */
    function payload() {
        var picked = pickedPages();

        return {
            pageNames: picked.map(function (p) { return p.pageName; }),
            supportNames: picked.filter(function (p) { return p.support; })
                                .map(function (p) { return p.pageName; })
        };
    }

    /**
     * After a write, re-ask the server what the previewed property has.
     *
     * The earlier version rebuilt the baseline from whatever was ticked on
     * screen, which is NOT what happened: Allocate adds and updates and
     * removes nothing, so a page the user un-ticked is still on the property
     * - but the guessed baseline dropped it, and the "-N remove" delta said
     * it had gone. Only the server knows, so the server is asked.
     */
    function reprime() {
        var hotel = previewBox.value;

        if (!hotel || hotel === '0') { baseline = null; render(); return; }

        var mine = ++previewSeq;

        get('Allocated?email=' + encodeURIComponent(hotel)).then(function (result) {
            if (mine !== previewSeq) { return; }

            if (!result || !val(result, 'ok')) {
                // the write succeeded; only the re-read failed, so the delta
                // marks are retired rather than left showing something stale
                baseline = null;
                render();
                return;
            }

            var has = {};

            (val(result, 'rows') || []).forEach(function (r) {
                has[String(val(r, 'pageName'))] = !!val(r, 'support');
            });

            baseline = has;
            render();
        });
    }

    function done(result, good) {
        setBusy(false);

        if (!result || !val(result, 'ok')) {
            say(val(result, 'message') || GENERIC, 'error');
            return;
        }

        var hotels = Number(val(result, 'hotels') || 0);
        var rows = Number(val(result, 'rows') || 0);

        say((val(result, 'message') || good) +
            (hotels ? '  ' + rows + ' page rows across ' +
                      hotels + ' propert' + (hotels === 1 ? 'y' : 'ies') + '.' : ''),
            'success');

        // reprime renders; this keeps the grid honest until it answers
        render();
        reprime();
    }

    function doAllocate() {
        if (!canAct()) { return; }

        var pages = pickedPages();
        var hotels = selectedHotels();

        if (!pages.length) { say('Tick at least one page first.', 'error'); return; }

        // the page's own words
        if (!hotels.length) {
            say('Please select at least one property from the multi-select list.', 'error');
            hotelsBox.focus();
            return;
        }

        ask({
            title: 'Allocate pages',
            head: 'Allocate ' + pages.length + ' page' + (pages.length === 1 ? '' : 's') +
                  ' to ' + hotels.length + ' propert' + (hotels.length === 1 ? 'y' : 'ies') + '?',
            sub: 'Pages already allocated will be updated. Nothing else is removed.',
            target: hotelNames(hotels).join(', '),
            go: 'Allocate',
            then: function () {
                setBusy(true);

                var body = payload();
                body.allHotels = false;
                body.emails = hotels;

                post('Allocate', body).then(function (r) {
                    done(r, 'Allocate Successfully!');
                    // HOTELS PERMISSIONS: now save the actions for the same properties
                    if (r && val(r, 'ok')) { announce('allocated', { emails: hotels.slice(), allHotels: false, pageNames: body.pageNames }); }
                });
            }
        });
    }

    function doAllocateAll() {
        if (!canAct()) { return; }

        var pages = pickedPages();

        if (!pages.length) { say('Tick at least one page first.', 'error'); return; }

        ask({
            title: 'Allocate to every property',
            danger: true,
            head: 'Allocate ' + pages.length + ' page' + (pages.length === 1 ? '' : 's') +
                  ' to ALL ' + HOTELS.length + ' properties?',
            sub: 'This reaches every property in the system, not only the ones selected on the right.',
            go: 'Allocate to all',
            then: function () {
                setBusy(true);

                var body = payload();
                body.allHotels = true;

                // every property at once is the longest thing this page does
                post('Allocate', body, 180000)
                    .then(function (r) {
                        done(r, 'Allocate Successfully!');
                        // HOTELS PERMISSIONS: now save the actions for every property
                        if (r && val(r, 'ok')) { announce('allocated', { emails: null, allHotels: true, pageNames: body.pageNames }); }
                    });
            }
        });
    }

    function doDelete() {
        if (!canAct()) { return; }

        var pages = pickedPages();
        var hotel = previewBox.value;

        // the page's own words
        if (!hotel || hotel === '0') {
            say('Select hotel and try again!', 'error');
            previewBox.focus();
            return;
        }

        if (!pages.length) { say('Tick at least one page first.', 'error'); return; }

        var name = previewBox.selectedIndex > -1
            ? String(previewBox.options[previewBox.selectedIndex].text).trim() : hotel;

        ask({
            title: 'Remove pages',
            danger: true,
            head: 'Remove ' + pages.length + ' page' + (pages.length === 1 ? '' : 's') +
                  ' from ' + name + '?',
            sub: 'Only this property is affected. The properties selected on the right are not touched.',
            target: pages.slice(0, 8).map(function (p) { return p.menu; }).join(', ') +
                    (pages.length > 8 ? ' and ' + (pages.length - 8) + ' more' : ''),
            go: 'Remove',
            then: function () {
                setBusy(true);

                post('Remove', {
                    email: hotel,
                    pageNames: pages.map(function (p) { return p.pageName; })
                }).then(function (r) {
                    // The removed pages are gone, so they come back unticked
                    // from the re-read reprime() does - guessing here is what
                    // made the delta marks lie before.
                    if (r && val(r, 'ok')) {
                        var gone = {};

                        pages.forEach(function (p) { gone[p.pageName] = true; });

                        PAGES.forEach(function (p) {
                            if (gone[p.pageName]) { p.picked = false; p.support = false; }
                        });
                    }

                    done(r, 'Delete Successfully!');
                });
            }
        });
    }

    /* The toolbar at the top and the sticky bar at the foot are the SAME
       three actions - one set of handlers, two places to press them. */
    $('#pthAllocate').addEventListener('click', doAllocate);
    $('#pthAllocateAll').addEventListener('click', doAllocateAll);
    $('#pthDelete').addEventListener('click', doDelete);

    $('#pthBar').addEventListener('click', function (e) {
        var btn = e.target.closest ? e.target.closest('[data-act]') : null;
        if (!btn) { return; }

        var act = btn.getAttribute('data-act');

        if (act === 'allocate') { doAllocate(); }
        else if (act === 'all') { doAllocateAll(); }
        else if (act === 'delete') { doDelete(); }
    });

    /* ---------------------------------------------------- start */

    syncHotelCount();
    refresh();
})();


/* =============================================================
   Part 2 - each page's actions, right under the page.

   * The actions come from the page (data island hotelsPermsActions).
   * Ticking an action, or "Select all", ticks its page too; unticking a
     page clears its actions on screen.
   * Choosing a property in Preview loads what it is allowed, through
     Hotel Permissions' own /Cards read.
   * After Allocate succeeds, ONLY the actions the user changed are saved,
     through Hotel Permissions' own /Save, for the same properties. An
     action nobody touched is never sent, so nothing a property already has
     is switched off by accident.
   ============================================================= */
(function () {
    'use strict';

    var root = document.querySelector('.pagestohotel-root');
    var host = root && root.querySelector('#pthPages');
    if (!root || !host) { return; }

    function island(id, fallback) {
        var el = document.getElementById(id);
        try { return el ? JSON.parse(el.textContent || '') : fallback; } catch (e) { return fallback; }
    }

    var ACTIONS = {};                                   // pageName (lower) -> [{m, a, n}]
    var rawActions = island('hotelsPermsActions', {}) || {};
    Object.keys(rawActions).forEach(function (page) {
        ACTIONS[page.toLowerCase()] = (rawActions[page] || []).map(function (x) {
            return { m: Number(x[0]), a: Number(x[1]), n: String(x[2] || '') };
        });
    });

    var KEY_BY_EMAIL = {};                              // email (lower) -> "hotelId|userId"
    var ALL_KEYS = [];
    (island('hotelsPermsKeys', []) || []).forEach(function (k) {
        if (!k || !k[0] || !k[1]) { return; }
        KEY_BY_EMAIL[String(k[0]).trim().toLowerCase()] = String(k[1]);
        ALL_KEYS.push(String(k[1]));
    });

    var ASSIGN = (root.getAttribute('data-assign-base') || '/AssignHotelActionPermissions').replace(/\/+$/, '');
    var tokenField = document.querySelector('#propertyPermissionsToken input[name="__RequestVerificationToken"]');
    var TOKEN = tokenField ? tokenField.value : '';

    var state = {};                                     // page -> { actionId: true/false }
    var touched = {};                                   // page -> { actionId: true }
    Object.keys(ACTIONS).forEach(function (p) { state[p] = {}; touched[p] = {}; });

    function esc(s) {
        return String(s == null ? '' : s)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }
    function say(message, kind) {
        root.dispatchEvent(new CustomEvent('hotelsperms:say', { detail: { message: message, kind: kind } }));
    }
    function busy(on) {
        root.dispatchEvent(new CustomEvent('hotelsperms:busy', { detail: { on: on } }));
    }

    function pageOf(tr) {
        var cell = tr.querySelector('.pagestohotel-namecell');
        return cell ? cell.textContent.trim().toLowerCase() : '';
    }
    function rowOf(page) {
        var rows = host.querySelectorAll('tr.pagestohotel-prow');
        for (var i = 0; i < rows.length; i++) { if (pageOf(rows[i]) === page) { return rows[i]; } }
        return null;
    }
    function isPicked(page) {
        var tr = rowOf(page);
        return !!(tr && tr.classList.contains('pagestohotel-prow-on'));
    }
    function pick(page) {
        var tr = rowOf(page);
        var box = tr && tr.querySelector('input[data-pick]');
        if (box && !box.checked) { box.click(); }       // the page's own tick, so part 1 runs
    }

    var TICK = '<span class="hotelsperms-tick"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="3.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m5 12 5 5 9-10"/></svg></span>';

    function actionsRow(tr) {
        var page = pageOf(tr);
        var list = ACTIONS[page];
        if (!list || !list.length) { return ''; }

        var all = list.every(function (x) { return state[page][x.a]; });
        var html = '<tr class="hotelsperms-actrow"><td colspan="4"><div class="hotelsperms-acts">';
        list.forEach(function (x) {
            var on = !!state[page][x.a];
            html += '<label class="hotelsperms-chip' + (on ? ' is-on' : '') + '">' +
                        '<input type="checkbox" data-hp-page="' + esc(page) + '" data-hp-action="' + x.a + '"' + (on ? ' checked' : '') + ' />' +
                        TICK + '<span>' + esc(x.n) + '</span>' +
                    '</label>';
        });
        html += '<button type="button" class="hotelsperms-all" data-hp-all="' + esc(page) + '">' + (all ? 'Clear all' : 'Select all') + '</button>';
        return html + '</div></td></tr>';
    }

    var drawing = false;
    function draw() {
        if (drawing) { return; }
        drawing = true;
        Array.prototype.forEach.call(host.querySelectorAll('tr.hotelsperms-actrow'), function (r) { r.parentNode.removeChild(r); });
        Array.prototype.forEach.call(host.querySelectorAll('tr.pagestohotel-prow'), function (tr) {
            var html = actionsRow(tr);
            tr.classList.toggle('hotelsperms-has', html !== '');
            if (html) { tr.insertAdjacentHTML('afterend', html); }
        });
        drawing = false;
    }
    function missing() {
        return Array.prototype.some.call(host.querySelectorAll('tr.pagestohotel-prow'), function (tr) {
            var list = ACTIONS[pageOf(tr)];
            if (!list || !list.length) { return false; }
            var next = tr.nextElementSibling;
            return !next || !next.classList.contains('hotelsperms-actrow');
        });
    }
    // part 1 redraws the whole list on every tick, search and filter
    new MutationObserver(function () { if (!drawing && missing()) { draw(); } }).observe(host, { childList: true });

    function set(page, actionId, on) {
        state[page][actionId] = on;
        touched[page][actionId] = true;
    }

    host.addEventListener('change', function (e) {
        var t = e.target;
        var page = t.getAttribute('data-hp-page');
        if (page) {
            e.stopPropagation();                        // part 1 must not see it
            set(page, Number(t.getAttribute('data-hp-action')), t.checked);
            if (t.checked && !isPicked(page)) { pick(page); }
            draw();
            return;
        }
        // a page unticked: its actions are cleared on screen (nothing is sent
        // for a page that is not ticked)
        if (t.hasAttribute('data-pick') && !t.checked) {
            var tr = t.closest('tr');
            var p = tr ? pageOf(tr) : '';
            if (state[p]) { state[p] = {}; touched[p] = {}; }
        }
    }, true);

    host.addEventListener('click', function (e) {
        var btn = e.target.closest('[data-hp-all]');
        if (!btn) { return; }
        var page = btn.getAttribute('data-hp-all');
        var list = ACTIONS[page] || [];
        var all = list.every(function (x) { return state[page][x.a]; });
        list.forEach(function (x) { set(page, x.a, !all); });
        if (!all && !isPicked(page)) { pick(page); }
        draw();
    });

    /* ---------------------------------- Preview: what a property is allowed */

    var previewSeq = 0;

    function clearAll() {
        Object.keys(ACTIONS).forEach(function (p) { state[p] = {}; touched[p] = {}; });
    }

    root.addEventListener('pagestohotel:preview', function (e) {
        var email = String((e.detail && e.detail.email) || '').trim().toLowerCase();
        var mine = ++previewSeq;
        clearAll();
        draw();
        if (!email) { return; }

        var key = KEY_BY_EMAIL[email];
        if (!key) { return; }                           // no hotel account for this e-mail: nothing to show

        var body = new FormData();
        body.append('__RequestVerificationToken', TOKEN);
        body.append('hotels', key);

        fetch(ASSIGN + '/Cards', {
            method: 'POST', credentials: 'same-origin', cache: 'no-store', body: body,
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        }).then(function (r) { return r.ok ? r.text() : ''; })
          .then(function (html) {
              if (mine !== previewSeq || !html) { return; }
              var doc = new DOMParser().parseFromString(html, 'text/html');
              var byMenu = {};
              Object.keys(ACTIONS).forEach(function (p) {
                  ACTIONS[p].forEach(function (x) { byMenu[x.m] = p; });
              });
              Array.prototype.forEach.call(doc.querySelectorAll('[data-perm]'), function (label) {
                  var page = byMenu[Number(label.getAttribute('data-menu'))];
                  var input = label.querySelector('input');
                  if (page && input && input.checked) { state[page][Number(label.getAttribute('data-action'))] = true; }
              });
              draw();
          })
          .catch(function () { /* the pages still show; only the action ticks are missing */ });
    });

    /* ------------------------------- after Allocate: save the changed actions */

    root.addEventListener('pagestohotel:allocated', function (e) {
        var d = e.detail || {};
        var picked = {};
        (d.pageNames || []).forEach(function (p) { picked[String(p).toLowerCase()] = true; });

        var permissions = [];
        Object.keys(touched).forEach(function (page) {
            if (!picked[page]) { return; }
            (ACTIONS[page] || []).forEach(function (x) {
                if (touched[page][x.a]) { permissions.push({ menuId: x.m, actionId: x.a, allowed: !!state[page][x.a] }); }
            });
        });
        if (!permissions.length) { return; }            // no action was changed: Allocate alone was the job

        var keys = [];
        var missingCount = 0;
        if (d.allHotels) {
            keys = ALL_KEYS.slice();
        } else {
            (d.emails || []).forEach(function (email) {
                var k = KEY_BY_EMAIL[String(email).trim().toLowerCase()];
                if (k) { keys.push(k); } else { missingCount++; }
            });
        }
        if (!keys.length) {
            say('Pages allocated, but the actions could not be saved: no hotel account was found for the selected properties.', 'error');
            return;
        }

        var body = new FormData();
        body.append('__RequestVerificationToken', TOKEN);
        body.append('payload', JSON.stringify({ hotels: keys, permissions: permissions }));

        busy(true);
        fetch(ASSIGN + '/Save', {
            method: 'POST', credentials: 'same-origin', cache: 'no-store', body: body,
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        }).then(function (r) { return r.json(); })
          .then(function (r) {
              busy(false);
              var ok = r && (r.ok === true || r.Ok === true);
              if (!ok) {
                  say('Pages allocated, but the actions were not saved: ' + ((r && (r.message || r.Message)) || 'please try again.'), 'error');
                  return;
              }
              clearTouched();
              say('Allocate Successfully! ' + permissions.length + ' action' + (permissions.length === 1 ? '' : 's') +
                  ' saved for ' + keys.length + ' propert' + (keys.length === 1 ? 'y' : 'ies') + '.' +
                  (missingCount ? ' ' + missingCount + ' propert' + (missingCount === 1 ? 'y has' : 'ies have') + ' no hotel account, so not saved there.' : ''),
                  'success');
          })
          .catch(function () {
              busy(false);
              say('Pages allocated, but the actions were not saved. Please try again.', 'error');
          });
    });

    function clearTouched() { Object.keys(touched).forEach(function (p) { touched[p] = {}; }); }

    /* ?hotelId=X (from Property Control's "Hotel Permissions"): preview it */
    window.addEventListener('load', function () {
        var id = '', tab = '';
        try {
            var q = new URL(window.location.href).searchParams;
            id = q.get('hotelId') || '';
            tab = q.get('tab') || '';
        } catch (e) { return; }
        if (!id) { return; }
        // on the Property Settings page ?hotelId= also opens other tabs; only
        // the Hotel Permissions tab previews it here
        if (tab && !/^(permissions|pages|actions)$/i.test(tab)) { return; }
        var box = root.querySelector('#pthPreview');
        if (!box) { return; }
        var email = '';
        Object.keys(KEY_BY_EMAIL).forEach(function (k) { if (!email && KEY_BY_EMAIL[k].split('|')[0] === id) { email = k; } });
        if (!email) { return; }
        for (var i = 0; i < box.options.length; i++) {
            if (String(box.options[i].value).trim().toLowerCase() === email) {
                box.selectedIndex = i;
                box.dispatchEvent(new Event('change', { bubbles: true }));
                return;
            }
        }
    });

    draw();
})();
