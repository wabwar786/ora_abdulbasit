/* =============================================================
   ActivateProperties - the page's own behaviour.

   No library: every icon is inline SVG and the toggles, slider and
   modals are the module's own.

   The rows arrive once, as JSON, and every action is one POST that
   answers with the row's new values - so nothing here guesses what
   the database did, and nothing reloads the page.
   ============================================================= */
(function () {
    'use strict';

    var root = document.querySelector('.activateprops-root');
    if (!root) { return; }

    function $(sel) { return root.querySelector(sel); }
    function esc(s) {
        return String(s == null ? '' : s)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }

    /* ---------------------------------------------------- the toast */

    var ICON_INFO = '<circle cx="12" cy="12" r="9"/><path d="M12 11v5M12 8h0"/>';
    var ICON_TICK = '<circle cx="12" cy="12" r="9"/><path d="m8 12.5 2.5 2.5L16 9.5"/>';
    var ICON_WARN = '<path d="M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z"/><path d="M12 9v4M12 17h0"/>';

    var toast = $('#actpToast');
    var toastTimer = null;

    function say(message, kind) {
        $('#actpToastText').textContent = message;

        // innerHTML here takes one of the three literal paths above and
        // nothing else; the message itself goes in as text, never as markup
        $('#actpToastIcon').innerHTML =
            kind === 'error' ? ICON_WARN : (kind === 'success' ? ICON_TICK : ICON_INFO);

        toast.className = 'activateprops-toast' +
            (kind === 'error' ? ' activateprops-toast-error' : '') +
            (kind === 'success' ? ' activateprops-toast-success' : '');
        toast.hidden = false;

        window.clearTimeout(toastTimer);
        toastTimer = window.setTimeout(function () { toast.hidden = true; }, 4200);
    }

    $('#actpToastX').addEventListener('click', function () {
        window.clearTimeout(toastTimer);
        toast.hidden = true;
    });

    /* ------------------------------------------- the help popover */

    var helpBtn = $('#actpHelpBtn');
    var helpPop = $('#actpHelpPop');

    helpBtn.addEventListener('click', function (e) {
        e.stopPropagation();
        helpPop.hidden = !helpPop.hidden;
        helpBtn.setAttribute('aria-expanded', String(!helpPop.hidden));
    });

    document.addEventListener('click', function () {
        helpPop.hidden = true;
        helpBtn.setAttribute('aria-expanded', 'false');
    });

    /* ------------------------------------------------- the modals */

    var openOverlay = null;

    function open(overlay) {
        close();
        overlay.hidden = false;
        openOverlay = overlay;

        var first = overlay.querySelector('input:not([type=hidden]), button:not([data-close])');
        if (first) { first.focus(); }
    }

    function close() {
        if (!openOverlay) { return; }
        openOverlay.hidden = true;
        openOverlay = null;
    }

    root.addEventListener('click', function (e) {
        if (e.target.closest('[data-close]')) { close(); return; }

        // a click on the backdrop itself, not on the dialog
        if (e.target.classList && e.target.classList.contains('activateprops-overlay')) { close(); }
    });

    document.addEventListener('keydown', function (e) {
        if (e.key === 'Escape') { close(); }
    });

    // the eye on every password field
    root.addEventListener('click', function (e) {
        var eye = e.target.closest('[data-eye]');
        if (!eye) { return; }

        var field = $('#' + eye.getAttribute('data-eye'));
        if (!field) { return; }

        field.type = field.type === 'password' ? 'text' : 'password';
        eye.setAttribute('aria-label', field.type === 'password' ? 'Show password' : 'Hide password');
    });


    /* ------------------------------------------------- the server data */

    /* The rows arrive as JSON in a <script type="application/json"> block the
       browser never executes. JSON.parse, not eval and not innerHTML, so a
       property name is only ever a string. */
    var PROPERTIES = [];
    var TRIALS = [];

    (function () {
        var node = document.getElementById('actpData');
        if (!node) { return; }

        try {
            var data = JSON.parse(node.textContent || '{}');
            PROPERTIES = data.properties || [];
            TRIALS = data.trials || [];
        } catch (e) {
            PROPERTIES = [];
            TRIALS = [];
        }
    })();

    /* ---------------------------------------------------- the server */

    var TOKEN = (function () {
        var input = document.querySelector('#actpAntiForgery input[name="__RequestVerificationToken"]');
        return input ? input.value : '';
    })();

    var BASE = (function () {
        var form = document.getElementById('actpAntiForgery');
        var action = form ? (form.getAttribute('action') || '') : '';
        return action.replace(/\/+$/, '') || '/ActivateProperties';
    })();

    /** "hn" - the one value of the signup URL the browser still supplies. */
    function carried() {
        var form = document.getElementById('actpAntiForgery');
        var input = form ? form.querySelector('input[name="hn"]') : null;

        return { hn: input ? input.value : '' };
    }

    /** One POST. The token rides in the header, so no action can be replayed
        from another origin, and nothing here is ever built into markup. */
    function post(path, body) {
        return fetch(BASE + '/' + path, {
            method: 'POST',
            credentials: 'same-origin',
            cache: 'no-store',
            headers: {
                'Content-Type': 'application/json',
                'RequestVerificationToken': TOKEN,
                'X-Requested-With': 'XMLHttpRequest'
            },
            body: JSON.stringify(body || {})
        }).then(function (response) {
            if (!response.ok) {
                // a 401 means the session went; sending the user round again is
                // kinder than a dialog that silently does nothing
                if (response.status === 401 || response.status === 403) {
                    return { ok: false, message: 'Your session has expired. Please sign in again.' };
                }
                return { ok: false, message: 'Something went wrong. Please try again later.' };
            }
            return response.json();
        }).catch(function () {
            return { ok: false, message: 'Something went wrong. Please try again later.' };
        });
    }

    function byId(hotelId) {
        for (var i = 0; i < PROPERTIES.length; i++) {
            if (PROPERTIES[i].hotelId === hotelId) { return PROPERTIES[i]; }
        }
        return null;
    }

    function trialById(id) {
        for (var i = 0; i < TRIALS.length; i++) {
            if (TRIALS[i].id === id) { return TRIALS[i]; }
        }
        return null;
    }

    /* ------------------------------------------ the properties grid */

    /* Which tab a property belongs to. Expired wins over the other two, so
       the three views never show the same row twice.
       Expired = the expiry date has passed AND the property is inactive. */
    function expiryDate(p) {
        var bits = String(p.expiry).split('-');          // MM-dd-yyyy
        if (bits.length !== 3) { return null; }
        var d = new Date(+bits[2], +bits[0] - 1, +bits[1]);
        return isNaN(d.getTime()) ? null : d;
    }

    function bucket(p) {
        var d = expiryDate(p);
        var today = new Date();
        today.setHours(0, 0, 0, 0);
        if (d && d < today && String(p.status || '').trim().toUpperCase() !== 'ACTIVE') { return 'expired'; }
        return String(p.subscription || '').trim().toLowerCase() === 'trial' ? 'trial' : 'approved';
    }

    function rowClass(p) {
        if (String(p.subscription || '').trim().toLowerCase() === 'trial' && String(p.status || '').trim().toUpperCase() === 'ACTIVE') { return 'activateprops-row-ta'; }
        if (String(p.subscription || '').trim().toLowerCase() === 'trial') { return 'activateprops-row-ti'; }
        if (String(p.status || '').trim().toUpperCase() === 'ACTIVE') { return 'activateprops-row-sa'; }
        return 'activateprops-row-si';
    }

    var propView = PROPERTIES.slice();

    function renderProperties() {
        var rowsEl = $('#actpPropRows');
        var stateEl = $('#actpPropState');

        $('#actpPropCount').textContent = String(propView.length);

        if (!propView.length) {
            rowsEl.innerHTML = '';
            stateEl.textContent = $('#actpPropSearch').value.trim()
                ? 'No records match "' + $('#actpPropSearch').value.trim() + '".'
                : 'No properties found.';
            stateEl.hidden = false;
            return;
        }

        stateEl.hidden = true;

        // one pass, one innerHTML - a few hundred rows appended one at a time
        // is what makes a grid feel slow
        var html = '';

        for (var i = 0; i < propView.length; i++) {
            var p = propView[i];

            html += '<tr class="' + rowClass(p) + '" data-hotel="' + esc(p.hotelId) + '">' +
                '<td class="activateprops-sr" data-label="Sr #">' + (i + 1) + '</td>' +
                '<td data-label="Property Name" class="activateprops-name">' +
                    '<button type="button" class="activateprops-namebtn" data-menu="' + esc(p.hotelId) + '" aria-haspopup="menu" aria-expanded="false">' + esc(p.name) + '</button>' +
                '</td>' +
                '<td data-label="Address" class="activateprops-col-off"><span class="activateprops-ellipsis" title="' + esc(p.address) + '">' + esc(p.address) + '</span></td>' +
                '<td data-label="Contact" class="activateprops-mono">' + esc(p.phone) + '</td>' +
                '<td data-label="Username">' + esc(p.username) + '</td>' +
                '<td data-label="Email"><span class="activateprops-ellipsis" title="' + esc(p.email) + '">' + esc(p.email) + '</span></td>' +
                '<td data-label="Password" class="activateprops-col-off">' +
                    '<button type="button" class="activateprops-show" data-show="' + esc(p.hotelId) + '">' +
                        '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M2 12s3.8-7 10-7 10 7 10 7-3.8 7-10 7-10-7-10-7z"/><circle cx="12" cy="12" r="3"/></svg>Show' +
                    '</button>' +
                '</td>' +
                '<td data-label="Currency" class="activateprops-col-off">' + esc(p.currency) + '</td>' +
                '<td data-label="Registration Date"><span class="activateprops-date">' + esc(p.registration || '') + '</span></td>' +
                '<td data-label="Expiry"><span class="activateprops-date">' + esc(p.expiry) + '</span></td>' +
                '<td data-label="Property ID" class="activateprops-col-off">' + (p.propertyId
                    ? '<span class="activateprops-pid" title="' + esc(p.propertyId) + '">' + esc(p.propertyId) + '</span>'
                    : '<span class="activateprops-dim">&mdash;</span>') + '</td>' +
                '<td data-label="Stripe Fee" class="activateprops-col-off">' +
                    '<span class="activateprops-fee" data-fee="' + esc(p.hotelId) + '" title="Double click to edit">' + esc(p.stripeFee) + '</span>' +
                '</td>' +
                '<td data-label="Check-In Policy" class="activateprops-col-off" style="text-align:center">' +
                    toggleHtml('policy', p.hotelId, p.checkInPolicy) +
                '</td>' +
                '<td data-label="Card Payment" class="activateprops-col-off" style="text-align:center">' +
                    toggleHtml('card', p.hotelId, p.cardPayment) +
                '</td>' +
            '</tr>';
        }

        rowsEl.innerHTML = html;
    }

    function toggleHtml(kind, hotelId, on) {
        return '<label class="activateprops-toggle">' +
                   '<input type="checkbox" data-toggle="' + kind + '" data-hotel="' + esc(hotelId) + '"' +
                   (on ? ' checked' : '') + ' />' +
                   '<span class="activateprops-track"></span>' +
               '</label>';
    }

    /* ----------------------------------- the row's Actions menu
       Every option of the row now sits in one "Actions" menu. Each item keeps
       the same data-op / data-hotel the old buttons had, so the click handler
       further down runs them exactly as before. Property Settings and Hotel
       Permissions open those tabs for this property. */

    var ICON = {
        settings: '<circle cx="12" cy="12" r="3"/><path d="M12 2v3M12 19v3M4.2 4.2l2.1 2.1M17.7 17.7l2.1 2.1M2 12h3M19 12h3M4.2 19.8l2.1-2.1M17.7 6.3l2.1-2.1"/>',
        permissions: '<rect x="5" y="11" width="14" height="10" rx="2"/><path d="M8 11V7a4 4 0 0 1 8 0v4"/>',
        subscription: '<rect x="3" y="5" width="18" height="16" rx="2"/><path d="M16 3v4M8 3v4M3 10h18"/>',
        link: '<path d="M10 13a5 5 0 0 0 7.5.5l3-3a5 5 0 0 0-7-7l-1.7 1.7"/><path d="M14 11a5 5 0 0 0-7.5-.5l-3 3a5 5 0 0 0 7 7l1.7-1.7"/>',
        unlink: '<path d="M10 13a5 5 0 0 0 7.5.5l3-3a5 5 0 0 0-7-7l-1.7 1.7"/><path d="M14 11a5 5 0 0 0-7.5-.5l-3 3a5 5 0 0 0 7 7l1.7-1.7"/><path d="M3 3l18 18"/>',
        active: '<circle cx="12" cy="12" r="9"/><path d="m8 12 3 3 5-6"/>',
        inactive: '<circle cx="12" cy="12" r="9"/><path d="M8 12h8"/>',
        remove: '<path d="M3 6h18M8 6V4h8v2M6 6l1 14h10l1-14"/>',
        details: '<circle cx="12" cy="12" r="9"/><path d="M12 11v5M12 8h.01"/>'
    };

    function menuItem(attrs, icon, title, sub, danger) {
        return '<button type="button" class="activateprops-menu-item' + (danger ? ' activateprops-menu-danger' : '') + '" role="menuitem" ' + attrs + '>' +
                   '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' + ICON[icon] + '</svg>' +
                   '<span><b>' + title + '</b><small>' + sub + '</small></span>' +
               '</button>';
    }

    function menuHtml(p) {
        var h = ' data-hotel="' + esc(p.hotelId) + '"';
        var html = '<div class="activateprops-menu-head"><small>Property</small><b>' + esc(p.name) + '</b>' +
                   '<span class="activateprops-menu-id">ID: ' + esc(p.hotelId) + '</span></div>';

        html += menuItem('data-info="1"' + h, 'details', 'View Details', 'Address, password, currency and fee');
        html += menuItem('data-goto="settings"' + h, 'settings', 'Property Settings', 'Profile, tax, branding and plan');
        html += menuItem('data-goto="permissions"' + h, 'permissions', 'Hotel Permissions', 'Allow actions for this property');
        html += '<div class="activateprops-menu-sep" role="separator"></div>';

        html += menuItem('data-op="subscription"' + h, 'subscription', 'Subscription', 'Extend or change the plan');

        // the page showed exactly one of these two, by whether property_id was set
        html += p.propertyId
            ? menuItem('data-op="unlink"' + h, 'unlink', 'Unlink From Channel Manager', 'Disconnect the channel manager')
            : menuItem('data-op="link"' + h, 'link', 'Link To Channel Manager', 'Connect the channel manager');

        // and exactly one of these two, by status
        html += String(p.status || '').trim().toUpperCase() === 'ACTIVE'
            ? menuItem('data-op="inactive"' + h, 'inactive', 'Inactive', 'Make this property inactive')
            : menuItem('data-op="active"' + h, 'active', 'Active', 'Make this property active');

        // Delete only once the property is inactive - make it inactive first
        // (the server refuses it otherwise, with the same rule)
        if (String(p.status || '').trim().toUpperCase() === 'INACTIVE') {
            html += '<div class="activateprops-menu-sep" role="separator"></div>';
            html += menuItem('data-op="delete"' + h, 'remove', 'Delete', 'Remove this property', true);
        }
        return html;
    }


    // One menu for the whole grid, inside the page root so the root's click
    // handler still sees its items. position: fixed, so the table's scroll box
    // cannot clip it.
    var rowMenu = document.createElement('div');
    rowMenu.className = 'activateprops-menu';
    rowMenu.id = 'actpRowMenu';
    rowMenu.setAttribute('role', 'menu');
    rowMenu.hidden = true;
    root.appendChild(rowMenu);
    var menuButton = null;

    function closeMenu() {
        if (rowMenu.hidden) {
            if (menuButton) { menuButton.setAttribute('aria-expanded', 'false'); menuButton.classList.remove('is-open'); }
            menuButton = null;
            return;
        }
        rowMenu.hidden = true;
        rowMenu.innerHTML = '';
        if (menuButton) {
            menuButton.setAttribute('aria-expanded', 'false');
            menuButton.classList.remove('is-open');
        }
        menuButton = null;
    }

    function openMenu(btn) {
        var p = byId(btn.getAttribute('data-menu'));
        if (!p) { return; }

        rowMenu.innerHTML = menuHtml(p);
        rowMenu.hidden = false;
        menuButton = btn;
        btn.setAttribute('aria-expanded', 'true');
        btn.classList.add('is-open');
        placeMenu();

        var first = rowMenu.querySelector('.activateprops-menu-item');
        if (first) { first.focus({ preventScroll: true }); }
    }

    // under the button, right edges lined up; above it when there is no room below
    function placeMenu() {
        if (!menuButton) { return; }
        var r = menuButton.getBoundingClientRect();
        var w = rowMenu.offsetWidth;
        // never taller than the screen - a long menu scrolls inside itself
        rowMenu.style.maxHeight = (window.innerHeight - 16) + 'px';
        var hgt = rowMenu.offsetHeight;
        var from = menuButton.classList.contains('activateprops-namebtn') ? r.left : r.right - w;
        var left = Math.max(8, Math.min(from, window.innerWidth - w - 8));
        var top = r.bottom + 6;
        if (top + hgt > window.innerHeight - 8) {
            // no room below: above the button if it fits there, otherwise
            // pushed up just enough that the whole menu is on screen
            top = r.top - hgt - 6 > 8 ? r.top - hgt - 6 : window.innerHeight - hgt - 8;
        }
        rowMenu.style.left = left + 'px';
        rowMenu.style.top = Math.max(8, top) + 'px';
    }

    // Property Settings opens that page for this hotel (its own hotel picker
    // uses the same ?hotelId=). Hotel Permissions opens its page with
    // ?hotelId= too; where it sits on the Property Settings page, that hotel
    // is picked for you.
    function goTo(where, hotelId) {
        var id = encodeURIComponent(hotelId);
        if (where === 'permissions') {
            var p = (root.getAttribute('data-permissions-url') || '/AssignHotelActionPermissions').replace(/\/+$/, '');
            window.location.href = p + '?tab=permissions&hotelId=' + id;
            return;
        }
        var s = (root.getAttribute('data-settings-url') || '/PropertySettings').replace(/\/+$/, '');
        window.location.href = s + '?tab=settings&hotelId=' + id;
    }

    // View Details: the columns that left the grid, in one popup. The
    // Show button and the Stripe Fee (double click) work exactly as they did
    // in the grid - same data-show / data-fee, same handlers.
    // Property ID is shown as the reservation API link for this property.
    // An empty id (or the word "blank" some rows hold) has no link.
    var RESERVATION_LINK = 'http://www.smartpmspro.com:443/smartapi/api/Reservation/GetReservation?id=';
    function reservationLink(propertyId) {
        var id = String(propertyId || '').trim();
        if (!id || id.toLowerCase() === 'blank') { return ''; }
        return RESERVATION_LINK + encodeURIComponent(id);
    }

    function copyText(text) {
        if (navigator.clipboard && window.isSecureContext) {
            return navigator.clipboard.writeText(text);
        }
        // http pages have no clipboard API: fall back to a hidden textarea
        return new Promise(function (resolve, reject) {
            var ta = document.createElement('textarea');
            ta.value = text;
            ta.setAttribute('readonly', '');
            ta.style.position = 'fixed';
            ta.style.top = '-1000px';
            document.body.appendChild(ta);
            ta.select();
            var ok = false;
            try { ok = document.execCommand('copy'); } catch (err) { ok = false; }
            document.body.removeChild(ta);
            if (ok) { resolve(); } else { reject(new Error('copy failed')); }
        });
    }

    function showInfo(hotelId) {
        var p = byId(hotelId);
        if (!p) { return; }
        function row(label, value) {
            return '<div class="activateprops-sub-row"><span>' + label + '</span><b>' + value + '</b></div>';
        }
        var dash = '<span class="activateprops-dim">&mdash;</span>';
        $('#actpInfoRows').innerHTML =
            row('Property Name', esc(p.name)) +
            row('Address', p.address ? esc(p.address) : dash) +
            row('Password',
                '<button type="button" class="activateprops-show" data-show="' + esc(p.hotelId) + '">' +
                    '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M2 12s3.8-7 10-7 10 7 10 7-3.8 7-10 7-10-7-10-7z"/><circle cx="12" cy="12" r="3"/></svg>Show' +
                '</button>') +
            row('Currency', p.currency ? esc(p.currency) : dash) +
            row('Property ID', reservationLink(p.propertyId)
                ? '<span class="activateprops-linkbox">' +
                      '<span class="activateprops-linktext">' + esc(reservationLink(p.propertyId)) + '</span>' +
                      '<button type="button" class="activateprops-copy" data-copy="' + esc(reservationLink(p.propertyId)) + '" title="Copy link" aria-label="Copy link">' +
                          '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="9" y="9" width="12" height="12" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></svg>' +
                      '</button>' +
                  '</span>'
                : dash) +
            row('Stripe Fee', '<span class="activateprops-fee" data-fee="' + esc(p.hotelId) + '" title="Double click to edit">' + esc(p.stripeFee) + '</span>');
        open($('#actpInfoOverlay'));
    }

    // runs before the root's own click handler (capture), so a menu item is
    // closed and handled in one click, and the Actions button only toggles
    root.addEventListener('click', function (e) {
        var btn = e.target.closest('[data-menu]');
        if (btn) {
            // "again" only while its menu is really open: if the menu was
            // closed some other way, the next click must open it, not toggle
            var again = btn === menuButton && !rowMenu.hidden;
            closeMenu();
            if (!again) { openMenu(btn); }
            e.stopPropagation();
            return;
        }

        var copyBtn = e.target.closest('[data-copy]');
        if (copyBtn) {
            e.stopPropagation();
            copyText(copyBtn.getAttribute('data-copy')).then(function () {
                say('Link copied.', 'success');
            }, function () {
                say('Could not copy the link. Select it and press Ctrl+C.', 'error');
            });
            return;
        }

        var info = e.target.closest('[data-info]');
        if (info) {
            closeMenu();
            e.stopPropagation();
            showInfo(info.getAttribute('data-hotel'));
            return;
        }

        var go = e.target.closest('[data-goto]');
        if (go) {
            closeMenu();
            e.stopPropagation();
            goTo(go.getAttribute('data-goto'), go.getAttribute('data-hotel'));
            return;
        }

        if (e.target.closest('.activateprops-menu-item')) {
            // a normal op: let the click reach the handler below, then close
            setTimeout(closeMenu, 0);
        }
    }, true);

    document.addEventListener('click', function (e) {
        if (!rowMenu.hidden && !rowMenu.contains(e.target) && !e.target.closest('[data-menu]')) { closeMenu(); }
    });
    document.addEventListener('keydown', function (e) {
        if (rowMenu.hidden) { return; }
        if (e.key === 'Escape') {
            var back = menuButton;
            closeMenu();
            if (back) { back.focus(); }
            return;
        }
        if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
            var items = Array.prototype.slice.call(rowMenu.querySelectorAll('.activateprops-menu-item'));
            var i = items.indexOf(document.activeElement);
            var n = items[(i + (e.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length];
            if (n) { n.focus(); e.preventDefault(); }
        }
    });
    // the menu is fixed to the screen, so when the page or the table scrolls
    // it follows its button, and closes once the button has scrolled out of
    // sight (a fixed menu must not float away from its row)
    window.addEventListener('scroll', function (e) {
        if (rowMenu.hidden || !menuButton || rowMenu.contains(e.target)) { return; }
        var r = menuButton.getBoundingClientRect();
        var pane = menuButton.closest('.activateprops-scroll');
        var box = pane ? pane.getBoundingClientRect() : { left: 0, top: 0, right: window.innerWidth, bottom: window.innerHeight };
        if (r.bottom < box.top || r.top > box.bottom || r.right < box.left || r.left > box.right) { closeMenu(); return; }
        placeMenu();
    }, true);
    window.addEventListener('resize', closeMenu);

    /* --------------------------------------------- the trial grid */

    var trialView = TRIALS.slice();

    function renderTrials() {
        var rowsEl = $('#actpTrialRows');
        var stateEl = $('#actpTrialState');

        $('#actpTrialCount').textContent = String(trialView.length);

        if (!trialView.length) {
            rowsEl.innerHTML = '';
            stateEl.textContent = $('#actpTrialSearch').value.trim()
                ? 'No records match "' + $('#actpTrialSearch').value.trim() + '".'
                : 'No trial requests found.';
            stateEl.hidden = false;
            return;
        }

        stateEl.hidden = true;

        var html = '';
        for (var i = 0; i < trialView.length; i++) {
            var t = trialView[i];
            html += '<tr data-trial="' + esc(t.id) + '">' +
                '<td class="activateprops-sr" data-label="Sr #">' + (i + 1) + '</td>' +
                '<td data-label="Name" class="activateprops-name">' + esc(t.name) + '</td>' +
                '<td data-label="Email">' + esc(t.email) + '</td>' +
                '<td data-label="Contact" class="activateprops-mono">' + esc(t.phone) + '</td>' +
                '<td data-label="Property Name">' + esc(t.property) + '</td>' +
                '<td data-label="Country">' + esc(t.country) + '</td>' +
                '<td data-label="Option">' +
                    '<span class="activateprops-ops">' +
                        '<button type="button" class="activateprops-op activateprops-op-primary" data-op="accept" data-trial="' + esc(t.id) + '">Accept</button>' +
                        '<button type="button" class="activateprops-op activateprops-op-danger" data-op="reject" data-trial="' + esc(t.id) + '">Delete</button>' +
                    '</span>' +
                '</td>' +
            '</tr>';
        }

        rowsEl.innerHTML = html;
    }

    /* ------------------------------------------- instant search */

    /** The searchable text is built once per row, not once per keystroke. */
    function haystack(o) {
        var s = '';
        for (var k in o) { if (o[k] != null && k !== 'password') { s += o[k] + ' '; } }
        return s.toLowerCase();
    }

    PROPERTIES.forEach(function (p) { p.find = haystack(p); });
    TRIALS.forEach(function (t) { t.find = haystack(t); });

    /* Someone who is not a super user gets the shell and no grid at all, so
       every lookup below would return null. One guard, here, instead of a
       null check on each of forty lines. */
    if (!$('#actpPropRows') || !$('#actpTabs')) { return; }

    var appliedSearch = { actpPropSearch: "", actpTrialSearch: "" };
    var cancelSearch = {};
    function wire(inputId, clearId, searchBtnId, showAllId, source, setView, render) {
        var input = $('#' + inputId);
        if (!input) { return function () {}; }
        var clear = $('#' + clearId);
        var box = input.closest('.activateprops-search');
        var debounce = null;

        cancelSearch[inputId] = function () { window.clearTimeout(debounce); };

        // readonly until the user focuses it, so the browser's saved
        // username/password autofill cannot type into the search box
        input.addEventListener('focus', function () { input.removeAttribute('readonly'); });
        input.addEventListener('blur', function () { input.setAttribute('readonly', ''); });
        function apply() {
            var term = input.value.trim().toLowerCase();
            appliedSearch[inputId] = input.value;

            // the component shows its clear button through a class on the
            // WRAPPER, not the hidden attribute - display:none would win
            box.classList.toggle('activateprops-has-value', !!input.value);

            // a function, not a fixed array - the properties box must search
            // whatever the active tab is showing, not all 38 rows
            var rows = typeof source === 'function' ? source() : source.slice();

            setView(term
                ? rows.filter(function (r) { return r.find.indexOf(term) !== -1; })
                : rows);

            render();
        }

        input.addEventListener('input', function () {
            if (document.activeElement !== input || input.readOnly) { input.value = appliedSearch[inputId]; return; }
            window.clearTimeout(debounce);
            debounce = window.setTimeout(apply, 250);
        });

        input.addEventListener('blur', function () { window.clearTimeout(debounce); if (input.value !== appliedSearch[inputId]) { apply(); } });
        input.addEventListener('keydown', function (e) {
            if (e.key === 'Enter') { e.preventDefault(); window.clearTimeout(debounce); apply(); input.blur(); }
        });

        clear.addEventListener('click', function () { input.value = ''; apply(); input.focus(); });

        // the page's own two buttons still work: Search applies, Show All clears
        $('#' + searchBtnId).addEventListener('click', function () {
            window.clearTimeout(debounce);
            apply();
            input.blur();
        });

        $('#' + showAllId).addEventListener('click', function () {
            window.clearTimeout(debounce);
            if (inputId === 'actpPropSearch') { retainedRows.clear(); }
            input.value = '';
            apply();
        });

        return apply;
    }

    wire('actpPropSearch', 'actpPropSearchClear', 'actpPropSearchBtn', 'actpPropShowAll',
         function () { return tabSource(); }, function (v) { propView = v; }, renderProperties);

    wire('actpTrialSearch', 'actpTrialSearchClear', 'actpTrialSearchBtn', 'actpTrialShowAll',
         TRIALS, function (v) { trialView = v; }, renderTrials);

    /* --------------------------------- drag to scroll the wide table */

    [$('#actpPropScroll'), $('#actpTrialScroll')].forEach(function (pane) {
        var down = false, startX = 0, startLeft = 0;

        pane.addEventListener('mousedown', function (e) {
            // never steal a click meant for a control inside the row
            if (e.target.closest('button, input, label, a')) { return; }
            down = true;
            startX = e.pageX - pane.offsetLeft;
            startLeft = pane.scrollLeft;
            pane.classList.add('activateprops-dragging');
            e.preventDefault();
        });

        ['mouseleave', 'mouseup'].forEach(function (ev) {
            pane.addEventListener(ev, function () {
                down = false;
                pane.classList.remove('activateprops-dragging');
            });
        });

        pane.addEventListener('mousemove', function (e) {
            if (!down) { return; }
            pane.scrollLeft = startLeft - ((e.pageX - pane.offsetLeft) - startX) * 1.5;
        });
    });


    /* ------------------------------------------- the stripe fee cell */

    root.addEventListener('dblclick', function (e) {
        var cell = e.target.closest('[data-fee]');
        if (!cell) { return; }

        var hotelId = cell.getAttribute('data-fee');
        var current = cell.textContent.trim();

        var input = document.createElement('input');
        input.type = 'text';
        input.className = 'activateprops-fee-input';
        input.value = current;
        input.setAttribute('inputmode', 'decimal');

        cell.replaceWith(input);
        input.focus();
        input.select();

        var closed = false;

        // the editor is put back once when the box closes and again when the
        // server answers, so this has to replace whatever is in the cell NOW -
        // `input` is already out of the document by the second call
        var current_node = input;

        function restore(value) {
            var span = document.createElement('span');
            span.className = 'activateprops-fee';
            span.setAttribute('data-fee', hotelId);
            span.setAttribute('title', 'Double click to edit');
            span.textContent = value;

            if (current_node && current_node.parentNode) {
                current_node.replaceWith(span);
                current_node = span;
            }
        }

        function done(save) {
            // Enter closes the editor, which then fires blur - only the first
            // call may put the cell back
            if (closed) { return; }
            closed = true;

            var value = save ? input.value.trim() : current;

            // decimal.TryParse is what the page used, so anything it would
            // have taken is taken here: 1000, 1.005, a blank box (which stored
            // 0). Only text that is not a number at all is refused.
            if (save && value !== '' && !/^\d+(\.\d+)?$/.test(value)) {
                say('Stripe fee must be a number, e.g. 1.50', 'error');
                restore(current);
                return;
            }

            restore(value);

            if (!save || value === current) { return; }

            post('Field', { hotelId: hotelId, field: 'stripefee', value: value })
                .then(function (result) {
                    if (!result.ok) {
                        restore(current);
                        say(result.message || 'Something went wrong. Please try again later.', 'error');
                        return;
                    }

                    // the server echoes the value the column now holds - an
                    // empty box parses to 0 and STORES 0, so leaving the cell
                    // blank would show something the row does not contain
                    var stored = (typeof result.value === 'string' && result.value !== '')
                        ? result.value
                        : value;

                    restore(stored);

                    var p = byId(hotelId);
                    if (p) { p.stripeFee = stored; p.find = haystack(p); }

                    say('Stripe fee updated.', 'success');
                });
        }

        input.addEventListener('keydown', function (ev) {
            if (ev.key === 'Enter') { ev.preventDefault(); done(true); }
            if (ev.key === 'Escape') { ev.preventDefault(); done(false); }
        });

        input.addEventListener('blur', function () { done(true); });
    });

    /* ----------------------------------------------- the two toggles */

    root.addEventListener('change', function (e) {
        var box = e.target.closest('[data-toggle]');
        if (!box) { return; }

        var hotelId = box.getAttribute('data-hotel');
        var p = byId(hotelId);
        if (!p) { return; }

        var kind = box.getAttribute('data-toggle');
        var field = kind === 'policy' ? 'checkin' : 'cardpayment';
        var wanted = box.checked;

        box.disabled = true;

        post('Field', { hotelId: hotelId, field: field, value: wanted ? '1' : '0' })
            .then(function (result) {
                box.disabled = false;

                if (!result.ok) {
                    // put the switch back where it was - a toggle that stays
                    // where the user left it after a failed save is a lie
                    box.checked = !wanted;
                    say(result.message || 'Something went wrong. Please try again later.', 'error');
                    return;
                }

                if (kind === 'policy') { p.checkInPolicy = wanted; }
                else { p.cardPayment = wanted; }

                say((kind === 'policy' ? 'Check-in policy' : 'Card payment') +
                    ' turned ' + (wanted ? 'on' : 'off') + ' for ' + p.name + '.', 'success');
            });
    });

    /* ------------------------------------------------ the row actions */

    var pending = null;    // { op, hotelId, trialId }

    var ASK = {
        link: 'Link <b>{name}</b> to the channel manager?',
        unlink: 'Unlink <b>{name}</b> from the channel manager?',
        'delete': 'Are you sure you want to delete <b>{name}</b>? This cannot be undone.',
        subscription: 'Update the subscription for <b>{name}</b>?',
        inactive: 'Set <b>{name}</b> to inactive?',
        active: 'Set <b>{name}</b> to active?',
        accept: 'Accept the trial request from <b>{name}</b>?',
        reject: 'Are you sure you want to delete the trial request from <b>{name}</b>?',
        reveal: 'Show the stored password for <b>{name}</b>?'
    };

    function askFor(op, label) {
        // `pending` is set by the caller before it gets here - never clear it
        $('#actpConfirmErr').hidden = true;
        $('#actpConfirmPwd').value = '';
        $('#actpConfirmPwd').type = 'password';

        // the ask text is assembled from a literal template and one escaped
        // value, so the property name can never arrive as markup
        // a function replacement, because a plain string replacement treats
        // $&, $` and $' in the VALUE as substitution patterns - a property
        // named A$'B would come out garbled
        $('#actpConfirmAsk').innerHTML = ASK[op].replace('{name}', function () { return esc(label); });
        open($('#actpConfirmOverlay'));
    }

    root.addEventListener('click', function (e) {
        var btn = e.target.closest('[data-op], [data-show]');
        if (!btn) { return; }

        if (btn.hasAttribute('data-show')) {
            var sp = byId(btn.getAttribute('data-show'));
            if (!sp) { return; }
            pending = { op: 'reveal', hotelId: sp.hotelId };
            askFor('reveal', sp.name);
            return;
        }

        var op = btn.getAttribute('data-op');

        if (op === 'accept' || op === 'reject') {
            var t = trialById(btn.getAttribute('data-trial'));
            if (!t) { return; }
            pending = { op: op, trialId: t.id };
            askFor(op, t.name);
            return;
        }

        var p = byId(btn.getAttribute('data-hotel'));
        if (!p) { return; }

        pending = { op: op, hotelId: p.hotelId, propertyId: p.propertyId || '' };
        askFor(op, p.name);
    });

    $('#actpConfirmGo').addEventListener('click', function () {
        if (!pending) { return; }

        var pwd = $('#actpConfirmPwd').value;

        if (!pwd) {
            $('#actpConfirmErr').textContent = 'Enter your password to continue.';
            $('#actpConfirmErr').hidden = false;
            $('#actpConfirmPwd').focus();
            return;
        }

        var job = pending;
        var op = job.op;

        // the panel never keeps the password once it has been sent
        $('#actpConfirmPwd').value = '';
        close();

        if (op === 'reveal') { return reveal(job, pwd); }

        // "Where do you want to link the property?" - the page asked after the
        // password, and so does this
        if (op === 'link') {
            job.password = pwd;
            open($('#actpCmOverlay'));
            return;
        }

        if (op === 'subscription') { return openSubscription(job, pwd); }

        busy(function () {
            if (op === 'delete') {
                return post('Delete', {
                    hotelId: job.hotelId, propertyId: job.propertyId, password: pwd
                }).then(function (r) { return applyRemoval(r, job.hotelId); });
            }

            if (op === 'unlink') {
                return post('Unlink', {
                    hotelId: job.hotelId, propertyId: job.propertyId, password: pwd
                }).then(function (r) { return applyRow(r); });
            }

            if (op === 'inactive' || op === 'active') {
                return post('Status', {
                    hotelId: job.hotelId,
                    status: op === 'active' ? 'ACTIVE' : 'INACTIVE',
                    password: pwd
                }).then(function (r) { return applyRow(r, false, true); });
            }

            if (op === 'reject') {
                return post('DeleteTrial', { id: job.trialId, password: pwd })
                    .then(function (r) { return applyTrialRemoval(r, job.trialId); });
            }

            if (op === 'accept') {
                var body = carried();     // { hn }
                body.id = job.trialId;
                body.password = pwd;

                return post('AcceptTrial', body)
                    .then(function (r) {
                        if (!r.ok) {
                            say(r.message || 'Something went wrong. Please try again later.', 'error');
                            return;
                        }
                        // opensignuppage did Response.Redirect to HotelSignUp.
                        // BASE is the controller's own route, so its parent is
                        // the application root - resolving the relative URL
                        // against the current path would give
                        // /ActivateProperties/HotelSignUp.aspx on /Index.
                        if (r.redirectUrl) {
                            var root = BASE.replace(/\/[^\/]*$/, '/');
                            window.location.href = root + r.redirectUrl.replace(/^\/+/, '');
                        }
                    });
            }

            return Promise.resolve();
        });
    });

    /* the two channel-manager choices */

    root.addEventListener('click', function (e) {
        var choice = e.target.closest('[data-cm]');
        if (!choice || !pending || !pending.password) { return; }

        var job = pending;
        var where = choice.getAttribute('data-cm') === 'live' ? 'app' : 'staging';
        close();

        busy(function () {
            return post('Link', {
                hotelId: job.hotelId, channel: where, password: job.password
            }).then(function (r) {
                job.password = '';
                return applyRow(r);
            });
        });
    });

    /* --------------------------------------------------- the reveal */

    function reveal(job, password) {
        busy(function () {
            return post('Reveal', { hotelId: job.hotelId, password: password })
                .then(function (r) {
                    if (!r.ok) {
                        say(r.message || 'Something went wrong. Please try again later.', 'error');
                        return;
                    }

                    // textContent, never innerHTML - a stored password is data
                    $('#actpPwdName').textContent = r.revealedName || '';
                    $('#actpPwdValue').textContent = r.revealedPassword || '';
                    open($('#actpPwdOverlay'));
                });
        });
    }

    /* ------------------------------------------ the subscription modal */

    var subFor = null;
    var subPassword = '';
    var subFrom = '';

    function openSubscription(job, password) {
        busy(function () {
            return post('Subscription', { hotelId: job.hotelId, password: password })
                .then(function (r) {
                    if (!r.ok) {
                        say(r.message || 'You can not update subscription of this property', 'error');
                        return;
                    }

                    subFor = byId(job.hotelId);
                    subPassword = password;

                    // the date the server will add the months to - its own
                    // today when the stored expiry has passed. Counting from
                    // the BROWSER's today instead puts the preview a day out
                    // whenever the two clocks or timezones disagree.
                    subFrom = r.fromDate || r.expiryDate || '';

                    $('#actpSubName').textContent = r.name || '';
                    $('#actpSubOld').textContent = r.expiryDate || '';
                    $('#actpSubMonths').value = '1';

                    // the server's own expiry + 1 month, so the preview and the
                    // save agree even when the browser's clock does not
                    $('#actpSubNew').textContent = r.newExpiryDate || '—';
                    $('#actpSubMonthsText').textContent = '1';

                    open($('#actpSubOverlay'));
                });
        });
    }

    /** The page's own arithmetic: add N months to MM-dd-yyyy. */
    function paintNewExpiry() {
        var months = parseInt($('#actpSubMonths').value, 10) || 1;
        $('#actpSubMonthsText').textContent = String(months);

        // subFrom is the server's own starting date, so there is no clock or
        // timezone of this browser's in the answer at all
        var parts = String(subFrom || $('#actpSubOld').textContent).split('-');
        var month = parseInt(parts[0], 10);
        var day = parseInt(parts[1], 10);
        var year = parseInt(parts[2], 10);

        if (isNaN(month) || isNaN(day) || isNaN(year)) {
            $('#actpSubNew').textContent = '\u2014';
            return;
        }

        // DateTime.AddMonths, exactly: carry the months, then clamp the day to
        // the length of the month it lands in. The old arithmetic special-cased
        // only total === 12, so December + 12 previewed two years out, and it
        // never clamped - 01-31 + 1 month previewed 2-31 while the server saved
        // 2-28.
        var zero = (month - 1) + months;
        var newYear = year + Math.floor(zero / 12);
        var newMonth = (zero % 12) + 1;

        var lastDay = new Date(newYear, newMonth, 0).getDate();
        var newDay = Math.min(day, lastDay);

        // MM-dd-yyyy, padded, because that is the shape the column stores and
        // the grid lists
        function pad(n) { return (n < 10 ? '0' : '') + n; }

        $('#actpSubNew').textContent = pad(newMonth) + '-' + pad(newDay) + '-' + newYear;
    }

    $('#actpSubMonths').addEventListener('input', paintNewExpiry);

    $('#actpSubGo').addEventListener('click', function () {
        if (!subFor) { return; }

        var months = parseInt($('#actpSubMonths').value, 10) || 1;
        var hotelId = subFor.hotelId;
        var password = subPassword;

        subPassword = '';
        close();

        busy(function () {
            return post('UpdateSubscription', {
                hotelId: hotelId, months: months, password: password
            }).then(function (r) {
                if (r.ok) { say('Subscription updated to ' + (r.expiryDate || '') + '.', 'success'); }
                return applyRow(r, true);
            });
        });
    });

    /* ------------------------------------------- applying the answer */

    /** The server sends back the row's new values; nothing is guessed here. */
    function applyRow(result, quiet, keepRow) {
        if (!result.ok) {
            say(result.message || 'Something went wrong. Please try again later.', 'error');
            return;
        }

        var p = byId(result.hotelId);

        if (p) {
            if (keepRow && propView.indexOf(p) !== -1) { retainedRows.set(p.hotelId, activeTab); }
            if (result.expiryDate) { p.expiry = result.expiryDate; }
            if (result.subscriptionType) { p.subscription = result.subscriptionType; }
            if (result.activeStatus) { p.status = result.activeStatus; }
            if (result.bucket) { p.bucket = result.bucket; }

            // propertyId is cleared by Unlink and set by Link, so an empty
            // string is a real value here and must not be treated as "absent"
            if (typeof result.propertyId === 'string') { p.propertyId = result.propertyId; }

            p.find = haystack(p);
        }

        if (!quiet && result.message) {
            say(result.message, result.isWarning ? 'error' : 'success');
        }

        if (keepRow) {
            if (cancelSearch.actpPropSearch) { cancelSearch.actpPropSearch(); }
            var search = $('#actpPropSearch');
            search.value = appliedSearch.actpPropSearch;
            search.closest('.activateprops-search').classList.toggle('activateprops-has-value', !!search.value);
            search.blur();
            paintCounts();
            // Keep the exact current result set and its order after status updates.
            renderProperties();
            return;
        }
        refresh();
    }

    function applyRemoval(result, hotelId) {
        if (!result.ok) {
            say(result.message || 'Something went wrong. Please try again later.', 'error');
            return;
        }

        var p = byId(hotelId);
        if (p) { PROPERTIES.splice(PROPERTIES.indexOf(p), 1); }

        // a delete the channel manager did not confirm still removed the rows,
        // but it is not something to show as a green tick and forget
        say(result.message || 'Property deleted.', result.isWarning ? 'error' : 'success');
        refresh();
    }

    function applyTrialRemoval(result, id) {
        if (!result.ok) {
            say(result.message || 'Something went wrong. Please try again later.', 'error');
            return;
        }

        var t = trialById(id);
        if (t) { TRIALS.splice(TRIALS.indexOf(t), 1); }

        say(result.message || 'Request deleted successfully', 'success');
        refresh();
    }

    /* ---------------------------------------------------- the rest */

    /** Shows the page's own spinner while a promise is in flight. */
    function busy(work) {
        var loading = $('#actpLoading');
        loading.hidden = false;

        var done = function () { loading.hidden = true; };

        try {
            var result = work();

            if (result && typeof result.then === 'function') {
                result.then(done, function () {
                    done();
                    say('Something went wrong. Please try again later.', 'error');
                });
                return;
            }
        } catch (e) {
            done();
            say('Something went wrong. Please try again later.', 'error');
            return;
        }

        done();
    }

    function refresh() {
        PROPERTIES.forEach(function (p) { p.find = haystack(p); });
        TRIALS.forEach(function (t) { t.find = haystack(t); });

        paintCounts();

        propView = tabSource().filter(function (p) {
            var t = appliedSearch.actpPropSearch.trim().toLowerCase();
            return retainedRows.get(p.hotelId) === activeTab || !t || p.find.indexOf(t) !== -1;
        });

        trialView = TRIALS.filter(function (t) {
            var q = appliedSearch.actpTrialSearch.trim().toLowerCase();
            return !q || t.find.indexOf(q) !== -1;
        });

        renderProperties();
        renderTrials();
    }

    /* ------------------------------------------------ the view tabs */

    var TAB_TITLE = {
        trial: 'Trial Properties',
        approved: 'Approved Properties',
        expired: 'Expired Properties'
    };

    var activeTab = 'trial';
    var retainedRows = new Map();

    /* The server decided which tab each row belongs to, so the browser's clock
       cannot move a property between Approved and Expired. bucket() is only
       the fallback for a row that arrived without one. */
    function bucketOf(p) {
        return p.bucket || bucket(p);
    }

    function tabSource() {
        return PROPERTIES.filter(function (p) { return bucketOf(p) === activeTab || retainedRows.get(p.hotelId) === activeTab; });
    }

    function paintCounts() {
        var n = { trial: 0, approved: 0, expired: 0 };

        PROPERTIES.forEach(function (p) {
            var b = bucketOf(p);
            if (n[b] === undefined) { b = 'trial'; }
            n[b] += 1;
        });

        $('#actpCountTrial').textContent = String(n.trial);
        $('#actpCountApproved').textContent = String(n.approved);
        $('#actpCountExpired').textContent = String(n.expired);
        $('#actpCountRequests').textContent = String(TRIALS.length);
    }

    function showTab(tab) {
        if (tab !== activeTab) {
            retainedRows.clear();
            ['actpPropSearch', 'actpTrialSearch'].forEach(function (id) {
                var input = $('#' + id);
                if (cancelSearch[id]) { cancelSearch[id](); }
                appliedSearch[id] = '';
                input.value = '';
                input.closest('.activateprops-search').classList.remove('activateprops-has-value');
            });
        }
        activeTab = tab;

        [].forEach.call($('#actpTabs').querySelectorAll('[data-tab]'), function (b) {
            b.setAttribute('aria-selected', String(b.getAttribute('data-tab') === tab));
        });

        var requests = tab === 'requests';
        $('#actpPropCard').hidden = requests;
        $('#actpTrialCard').hidden = !requests;

        if (!requests) {
            $('#actpPropCardTitle').textContent = TAB_TITLE[tab] || 'Properties List';

            // a different tab starts with an empty search
            propView = tabSource().filter(function (p) {
                var t = appliedSearch.actpPropSearch.trim().toLowerCase();
                return !t || p.find.indexOf(t) !== -1;
            });

            renderProperties();
        } else {
            renderTrials();
        }
    }

    $('#actpTabs').addEventListener('click', function (e) {
        var b = e.target.closest('[data-tab]');
        if (!b) { return; }
        showTab(b.getAttribute('data-tab'));
    });

    paintCounts();
    showTab('trial');
})();
