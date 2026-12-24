/* ===========================================================================
   FiscalIntegrationSettings.js        route: /FiscalIntegrationSettings

   Everything is inside one IIFE and nothing is attached to window, so this
   file cannot collide with any other script on the page however the merge
   concatenates them. Every helper name is local.

   WHAT IT DOES NOT DO, on purpose:

     * It never builds a row of HTML out of a value. The grid, the hotel
       list and the error states are all rendered by Razor, which encodes
       them. The only thing written into the DOM by this file is
       textContent, which cannot become markup. The legacy page concatenated
       its grid rows in JavaScript.

     * It never sends a URL to the server. Test posts a hotel id and a row
       id; the server reads the address back out of the database. If the
       browser could name the address, the server would fetch whatever it
       was told to.

   Every post carries the antiforgery token and X-Requested-With, and every
   reply is checked for the session having ended before it is read.
   =========================================================================== */

(function () {
    'use strict';

    var root = document.querySelector('[data-fiscalint-root]');
    if (!root) return;

    // ------------------------------------------------------------- wiring
    var URL_DATA = root.getAttribute('data-url-data') || '/FiscalIntegrationSettings/Data';
    var URL_SAVENET = root.getAttribute('data-url-savenet') || '/FiscalIntegrationSettings/SaveNetwork';
    var URL_SAVEINT = root.getAttribute('data-url-saveint') || '/FiscalIntegrationSettings/SaveIntegration';
    var URL_DELETE = root.getAttribute('data-url-delete') || '/FiscalIntegrationSettings/Delete';
    var URL_TEST = root.getAttribute('data-url-test') || '/FiscalIntegrationSettings/Test';
    var URL_LOGIN = root.getAttribute('data-url-login') || '/LoginHMS';

    var screen = root.querySelector('[data-screen]');
    var toasts = root.querySelector('[data-toasts]');
    var backdrop = root.querySelector('[data-backdrop]');
    var dialog = backdrop ? backdrop.querySelector('.fiscalint-dialog') : null;

    var pick = root.querySelector('[data-pick]');
    var pickIn = root.querySelector('[data-pick-in]');
    var pickList = root.querySelector('[data-pick-list]');
    var pickNone = root.querySelector('[data-pick-none]');

    /* The defaults the legacy ClearEditor() filled in. Same six values. */
    var DEFAULTS = {
        auth: 'FBR',
        port: '8524',
        pos: '',
        inv: '/api/IMSFiscal/GetInvoiceNumberByModel',
        hea: '/api/IMSFiscal/Get',
        item: 'ROOM-RENT',
        pct: '99130000',
        notes: '',
        on: true
    };

    var editingId = 0;        // 0 = adding
    var opener = null;        // what to give focus back to when the popup closes
    var busy = false;         // one write at a time

    // ====================================================================
    //  posting
    // ====================================================================

    function token() {
        var field = root.querySelector('input[name="__RequestVerificationToken"]');
        return field ? field.value : '';
    }

    function hotelId() {
        return root.getAttribute('data-hotel') || '';
    }

    /**
     * One place that posts, so one place that gets the session check right.
     *
     * THE BARE-401 CASE IS REAL. When the sign-in cookie itself has gone,
     * the cookie handler answers a request carrying X-Requested-With with a
     * 401 and NO BODY at all - not a redirect, and not the JSON the
     * controller would have sent. So a 401 with nothing in it is treated as
     * a sign-out too, and the page falls back to its own login URL.
     */
    function post(url, data, asText) {
        var body = new URLSearchParams();
        body.append('__RequestVerificationToken', token());

        Object.keys(data).forEach(function (k) {
            body.append(k, data[k] === null || data[k] === undefined ? '' : String(data[k]));
        });

        return fetch(url, {
            method: 'POST',
            credentials: 'same-origin',
            cache: 'no-store',
            headers: {
                'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
                'X-Requested-With': 'XMLHttpRequest'
            },
            body: body.toString()
        }).then(function (response) {
            // THE CASE THAT IS EASY TO MISS. [Authorize] is enforced BEFORE
            // any action filter, so when the sign-in COOKIE has expired - not
            // just the session - the cookie handler answers with a 302 to
            // /LoginHMS and this module's filter never sees it. fetch follows
            // that redirect, so what comes back is the sign-in page's HTML
            // with status 200: response.ok is true, the JSON parse then blows
            // up, and the operator is told the save failed when it was never
            // attempted. On a page that saves an IP and a port, being told the
            // wrong thing about whether a save landed is the worst outcome
            // there is - so a followed redirect is treated as a sign-out.
            if (response.redirected || /\/LoginHMS/i.test(response.url || '')) {
                signOut('Your session has ended. Please sign in again.', '');
                return Promise.reject(new Error('session'));
            }

            if (response.status === 401 || response.headers.get('X-Session-Expired') === '1') {
                return response.text().then(function (text) {
                    var where = '';
                    var message = 'Your session has ended. Please sign in again.';

                    try {
                        var parsed = JSON.parse(text);
                        if (parsed && parsed.redirect) where = parsed.redirect;
                        if (parsed && parsed.message) message = parsed.message;
                    } catch (e) {
                        // a bare 401 - no body to read, which is the case above
                    }

                    signOut(message, where);
                    return Promise.reject(new Error('session'));
                });
            }

            if (response.status === 403) {
                return Promise.reject(new Error('This account is not allowed to change fiscal settings.'));
            }

            if (!response.ok) {
                return Promise.reject(new Error('The server answered ' + response.status + '.'));
            }

            return asText ? response.text() : response.json();
        });
    }

    function signOut(message, where) {
        var target = where || (URL_LOGIN + '?returnUrl=' +
            encodeURIComponent(location.pathname + location.search));

        toast(false, 'Signed out', message);
        setTimeout(function () { location.href = target; }, 1400);
    }

    // ====================================================================
    //  toasts
    // ====================================================================

    function toast(ok, title, message) {
        if (!toasts) return;

        var box = document.createElement('div');
        box.className = 'fiscalint-toast ' + (ok ? 'fiscalint-toast-ok' : 'fiscalint-toast-bad');

        var icon = document.createElement('span');
        icon.className = 'fiscalint-toast-ic';
        icon.innerHTML = '<svg class="fiscalint-ic" aria-hidden="true"><use href="#' +
            (ok ? 'fiscalint-check' : 'fiscalint-warn') + '"></use></svg>';

        var text = document.createElement('span');
        text.className = 'fiscalint-toast-txt';

        var t = document.createElement('b');
        t.className = 'fiscalint-toast-t';
        t.textContent = title;                       // textContent, never innerHTML
        text.appendChild(t);

        if (message) {
            var m = document.createElement('span');
            m.className = 'fiscalint-toast-m';
            m.textContent = message;                 // the fiscal box's own words - never markup
            text.appendChild(m);
        }

        var x = document.createElement('button');
        x.type = 'button';
        x.className = 'fiscalint-toast-x';
        x.setAttribute('aria-label', 'Dismiss');
        x.innerHTML = '&times;';

        var bar = document.createElement('span');
        bar.className = 'fiscalint-toast-bar';
        bar.appendChild(document.createElement('span'));

        box.appendChild(icon);
        box.appendChild(text);
        box.appendChild(x);
        box.appendChild(bar);
        toasts.appendChild(box);

        var timer = setTimeout(close, 5000);

        function close() {
            clearTimeout(timer);
            if (box.parentNode) box.parentNode.removeChild(box);
        }

        x.addEventListener('click', close);

        // hovering holds it open, so a long message can actually be read
        box.addEventListener('mouseenter', function () { clearTimeout(timer); });
        box.addEventListener('mouseleave', function () { timer = setTimeout(close, 2200); });
    }

    // ====================================================================
    //  the screen
    // ====================================================================

    function reload(id) {
        var wanted = id || hotelId();
        if (!wanted) return Promise.resolve();

        return post(URL_DATA, { hotelId: wanted }, true).then(function (html) {
            if (!screen) return;
            screen.innerHTML = html;                 // server-rendered, Razor-encoded
            root.setAttribute('data-hotel', wanted);
            bindScreen();
        }).catch(function (error) {
            if (error && error.message === 'session') return;
            toast(false, 'Could not load', error.message);
        });
    }

    /**
     * The pill, the only control that needs anything after a render: a
     * checkbox cannot colour its own label in CSS alone when the label is
     * the thing being coloured.
     */
    function bindScreen() {
        root.querySelectorAll('[data-pill]').forEach(function (pill) {
            var box = pill.querySelector('input[type=checkbox]');
            if (!box || pill.getAttribute('data-pill-bound') === '1') return;

            pill.setAttribute('data-pill-bound', '1');
            box.addEventListener('change', function () {
                pill.classList.toggle('fiscalint-is-on', box.checked);
            });
        });
    }

    function clearError(field) {
        if (field) field.classList.remove('fiscalint-is-bad');
    }

    function markError(scope, name, message) {
        var field = scope.querySelector('[data-field="' + name + '"]');
        if (!field) return false;

        field.classList.add('fiscalint-is-bad');

        if (message) {
            var err = field.querySelector('[data-err]');
            if (err) err.textContent = message;      // textContent, never markup
        }

        var input = field.querySelector('input, select, textarea');
        if (input) { try { input.focus(); } catch (e) { /* not focusable */ } }

        return true;
    }

    // ====================================================================
    //  the property picker
    // ====================================================================

    function options() {
        return pickList ? Array.prototype.slice.call(pickList.querySelectorAll('[data-pick-opt]')) : [];
    }

    function openList() {
        if (!pickList) return;
        filterList();
        pickList.hidden = false;
        if (pickIn) pickIn.setAttribute('aria-expanded', 'true');
    }

    function closeList() {
        if (!pickList) return;
        pickList.hidden = true;
        if (pickIn) pickIn.setAttribute('aria-expanded', 'false');
    }

    function filterList() {
        var term = (pickIn ? pickIn.value : '').trim().toLowerCase();
        var shown = 0;

        options().forEach(function (option) {
            var hit = term.length === 0 ||
                (option.textContent || '').toLowerCase().indexOf(term) > -1;
            option.hidden = !hit;
            if (hit) shown++;
        });

        if (pickNone) pickNone.hidden = shown > 0;
    }

    if (pickIn) {
        pickIn.addEventListener('focus', openList);
        pickIn.addEventListener('input', function () { openList(); });

        pickIn.addEventListener('keydown', function (e) {
            if (e.key === 'Escape') { closeList(); return; }

            if (e.key === 'Enter') {
                e.preventDefault();
                var first = options().filter(function (o) { return !o.hidden; })[0];
                if (first) first.click();
            }
        });
    }

    if (pickList) {
        pickList.addEventListener('click', function (e) {
            var option = e.target.closest('[data-pick-opt]');
            if (!option) return;

            var id = option.getAttribute('data-id') || '';
            if (!id) return;

            if (pickIn) pickIn.value = option.textContent || '';
            options().forEach(function (o) { o.classList.remove('fiscalint-is-cur'); });
            option.classList.add('fiscalint-is-cur');

            closeList();
            reload(id);
        });
    }

    var pickX = root.querySelector('[data-pick-x]');
    if (pickX) {
        pickX.addEventListener('click', function () {
            if (!pickIn) return;
            pickIn.value = '';
            pickIn.focus();
            openList();
        });
    }

    document.addEventListener('mousedown', function (e) {
        if (pick && !pick.contains(e.target)) closeList();
    });

    // ====================================================================
    //  Save Hotel Network
    // ====================================================================

    root.addEventListener('click', function (e) {
        var save = e.target.closest('[data-net-save]');
        if (!save || busy) return;

        var ip = root.querySelector('[data-net-ip]');
        var proto = root.querySelector('[data-net-proto]');
        var on = root.querySelector('[data-net-on]');
        var notes = root.querySelector('[data-net-notes]');

        var field = ip ? ip.closest('[data-field]') : null;
        clearError(field);

        if (!ip || ip.value.trim().length === 0) {
            markError(root, 'ip', 'Public Static IP / Host is required.');
            return;
        }

        var id = hotelId();
        if (!id) { toast(false, 'No property', 'Choose a property first.'); return; }

        working(save, true);

        post(URL_SAVENET, {
            hotelId: id,
            protocol: proto ? proto.value : 'http',
            staticIp: ip.value.trim(),
            enabled: on ? on.checked : false,
            notes: notes ? notes.value : ''
        }).then(function (result) {
            working(save, false);

            if (!result.ok) {
                toast(false, 'Not saved', result.message);
                if (result.field) markError(root, result.field, result.message);
                return;
            }

            toast(true, result.message, '');
            // Re-read, because the URL column is built from the IP just saved.
            return reload(id);
        }).catch(function (error) {
            working(save, false);
            if (error && error.message === 'session') return;
            toast(false, 'Not saved', error.message);
        });
    });

    /**
     * Puts a button into its working state and back.
     *
     * The markup is kept in a JS map, not in textContent. Restoring from
     * textContent drops the button's <svg> icon for good, and the dialog's
     * Save button is never re-rendered, so from the first save onward it
     * would have sat there as bare text.
     */
    var keptMarkup = new WeakMap();

    function working(button, isBusy) {
        busy = isBusy;
        if (!button) return;

        button.disabled = isBusy;

        if (isBusy) {
            if (!keptMarkup.has(button)) keptMarkup.set(button, button.innerHTML);
            button.innerHTML = '<span class="fiscalint-spin"></span>';
            button.appendChild(document.createTextNode('Working...'));
        } else if (keptMarkup.has(button)) {
            button.innerHTML = keptMarkup.get(button);
            keptMarkup.delete(button);
        }
    }

    // ====================================================================
    //  the editor popup
    // ====================================================================

    var F = {
        auth: root.querySelector('[data-f-auth]'),
        port: root.querySelector('[data-f-port]'),
        pos: root.querySelector('[data-f-pos]'),
        inv: root.querySelector('[data-f-inv]'),
        hea: root.querySelector('[data-f-hea]'),
        item: root.querySelector('[data-f-item]'),
        pct: root.querySelector('[data-f-pct]'),
        notes: root.querySelector('[data-f-notes]'),
        on: root.querySelector('[data-f-on]')
    };

    function fill(values) {
        if (F.auth) F.auth.value = values.auth;
        if (F.port) F.port.value = values.port;
        if (F.pos) F.pos.value = values.pos;
        if (F.inv) F.inv.value = values.inv;
        if (F.hea) F.hea.value = values.hea;
        if (F.item) F.item.value = values.item;
        if (F.pct) F.pct.value = values.pct;
        if (F.notes) F.notes.value = values.notes;

        if (F.on) {
            F.on.checked = !!values.on;
            var pill = F.on.closest('.fiscalint-pill');
            if (pill) pill.classList.toggle('fiscalint-is-on', F.on.checked);
        }

        if (backdrop) {
            backdrop.querySelectorAll('[data-field]').forEach(function (f) {
                f.classList.remove('fiscalint-is-bad');
            });
        }
    }

    function openDialog(title, values, id, badge) {
        if (!backdrop) return;

        editingId = id || 0;
        opener = document.activeElement;

        var heading = root.querySelector('[data-formtitle]');
        if (heading) heading.textContent = title;

        var editing = root.querySelector('[data-editing]');
        var editingText = root.querySelector('[data-editingtext]');

        if (editing) editing.hidden = !badge;
        if (editingText && badge) editingText.textContent = badge;

        fill(values);

        backdrop.hidden = false;
        document.body.classList.add('fiscalint-noscroll');

        setTimeout(function () { if (F.auth) F.auth.focus(); }, 30);
    }

    function closeDialog() {
        if (!backdrop) return;

        backdrop.hidden = true;
        document.body.classList.remove('fiscalint-noscroll');
        editingId = 0;

        if (opener && document.body.contains(opener)) {
            try { opener.focus(); } catch (e) { /* gone */ }
        }
        opener = null;
    }

    var addButton = root.querySelector('[data-new]');
    if (addButton) {
        addButton.addEventListener('click', function () {
            if (!hotelId()) { toast(false, 'No property', 'Choose a property first.'); return; }
            openDialog('Add Integration', DEFAULTS, 0, '');
        });
    }

    var cancel = root.querySelector('[data-cancel]');
    if (cancel) cancel.addEventListener('click', closeDialog);

    if (backdrop) {
        backdrop.addEventListener('mousedown', function (e) {
            if (e.target === backdrop) closeDialog();
        });
    }

    document.addEventListener('keydown', function (e) {
        if (!backdrop || backdrop.hidden) return;

        if (e.key === 'Escape') { e.preventDefault(); closeDialog(); return; }

        // Focus stays inside the dialog while it is open.
        if (e.key !== 'Tab' || !dialog) return;

        var stops = dialog.querySelectorAll(
            'button:not([disabled]),input:not([disabled]),select:not([disabled]),textarea:not([disabled])');
        if (!stops.length) return;

        var first = stops[0];
        var last = stops[stops.length - 1];

        // Clicking a part of the dialog that cannot take focus - a heading, a
        // gap - leaves focus on <body>. Tab would then walk into the page
        // BEHIND the backdrop, starting with the property picker.
        if (!dialog.contains(document.activeElement)) {
            e.preventDefault();
            first.focus();
            return;
        }

        if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
        else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
    });

    // --------------------------------------------------------- Save Integration

    var saveButton = root.querySelector('[data-save]');
    if (saveButton) {
        saveButton.addEventListener('click', function () {
            if (busy || !backdrop) return;

            backdrop.querySelectorAll('[data-field]').forEach(function (f) {
                f.classList.remove('fiscalint-is-bad');
            });

            var port = parseInt((F.port ? F.port.value : '').trim(), 10);
            if (!(port >= 1 && port <= 65535)) {
                markError(backdrop, 'port', 'Must be between 1 and 65535.');
                return;
            }

            if (!F.pos || F.pos.value.trim().length === 0) {
                markError(backdrop, 'pos', 'POS ID is required.');
                return;
            }

            if (!pathOk(F.inv ? F.inv.value : '')) {
                markError(backdrop, 'invoice', 'Invoice Path must start with / and cannot contain a host name.');
                return;
            }

            if (!pathOk(F.hea ? F.hea.value : '')) {
                markError(backdrop, 'health', 'Health Path must start with / and cannot contain a host name.');
                return;
            }

            var id = hotelId();
            if (!id) { toast(false, 'No property', 'Choose a property first.'); return; }

            working(saveButton, true);

            post(URL_SAVEINT, {
                hotelId: id,
                integrationId: editingId,
                // Whatever is in the box, never a silent fall back to FBR - a
                // legacy row with some other authority would otherwise be
                // converted into an FBR by opening and saving it. The server
                // refuses anything that is not FBR or PRA and says so.
                authority: F.auth ? F.auth.value : '',
                externalPort: port,
                posId: F.pos.value.trim(),
                invoicePath: F.inv.value.trim(),
                healthPath: F.hea.value.trim(),
                enabled: F.on ? F.on.checked : false,
                defaultItemCode: F.item ? F.item.value.trim() : '',
                defaultPctCode: F.pct ? F.pct.value.trim() : '',
                notes: F.notes ? F.notes.value : ''
            }).then(function (result) {
                working(saveButton, false);

                if (!result.ok) {
                    toast(false, 'Not saved', result.message);
                    if (result.field) markError(backdrop, result.field, result.message);
                    return;
                }

                closeDialog();
                toast(true, result.message, '');
                return reload(id);
            }).catch(function (error) {
                working(saveButton, false);
                if (error && error.message === 'session') return;
                toast(false, 'Not saved', error.message);
            });
        });
    }

    /**
     * The same rule the server applies, so the operator is told before the
     * round trip rather than after it. The server still checks - this is a
     * convenience, never the guard.
     */
    function pathOk(value) {
        var path = (value || '').trim();

        if (path.length === 0 || path.length > 400) return false;
        if (path.charAt(0) !== '/') return false;
        if (path.charAt(1) === '/') return false;
        if (path.indexOf('://') > -1) return false;
        if (path.indexOf('\\') > -1) return false;
        if (path.indexOf(' ') > -1) return false;

        return true;
    }

    // ====================================================================
    //  the row actions - Test, Edit, Delete
    // ====================================================================

    root.addEventListener('click', function (e) {
        var button = e.target.closest('button');
        if (!button) return;

        var row = button.closest('[data-row]');
        if (!row) return;

        var id = parseInt(row.getAttribute('data-id') || '0', 10);
        var authority = row.getAttribute('data-auth') || '';

        // ------------------------------------------------------------ edit
        if (button.hasAttribute('data-edit')) {
            openDialog('Edit Integration', {
                auth: authority,
                port: row.getAttribute('data-port') || '',
                pos: row.getAttribute('data-pos') || '',
                inv: row.getAttribute('data-inv') || '',
                hea: row.getAttribute('data-hea') || '',
                item: row.getAttribute('data-item') || '',
                pct: row.getAttribute('data-pct') || '',
                notes: row.getAttribute('data-notes') || '',
                on: row.getAttribute('data-on') === '1'
            }, id, 'Editing ' + authority);
            return;
        }

        // ---------------------------------------------- delete, in two steps
        var acts = row.querySelector('[data-acts]');
        var confirm = row.querySelector('[data-confirm]');

        if (button.hasAttribute('data-del')) {
            if (acts) acts.hidden = true;
            if (confirm) {
                confirm.hidden = false;
                var yes = confirm.querySelector('[data-yes]');
                if (yes) yes.focus();
            }
            return;
        }

        if (button.hasAttribute('data-no')) {
            if (confirm) confirm.hidden = true;
            if (acts) acts.hidden = false;
            return;
        }

        if (button.hasAttribute('data-yes')) {
            if (busy) return;

            working(button, true);

            post(URL_DELETE, { hotelId: hotelId(), integrationId: id })
                .then(function (result) {
                    working(button, false);

                    if (!result.ok) { toast(false, 'Not deleted', result.message); return; }

                    toast(true, result.message, '');
                    return reload(hotelId());
                })
                .catch(function (error) {
                    working(button, false);
                    if (error && error.message === 'session') return;
                    toast(false, 'Not deleted', error.message);
                });
            return;
        }

        // ------------------------------------------------------------ test
        if (button.hasAttribute('data-test')) {
            if (busy) return;

            button.disabled = true;
            var keep = button.innerHTML;
            button.innerHTML = '<span class="fiscalint-spin" style="border-color:rgba(47,92,143,.3);border-top-color:#2f5c8f"></span>';

            // Only a hotel id and a row id leave the browser. The address is
            // read back out of the database on the server.
            post(URL_TEST, { hotelId: hotelId(), integrationId: id })
                .then(function (result) {
                    button.disabled = false;
                    button.innerHTML = keep;
                    toast(result.ok, result.message, result.detail || '');
                })
                .catch(function (error) {
                    button.disabled = false;
                    button.innerHTML = keep;
                    if (error && error.message === 'session') return;
                    toast(false, 'Test failed', error.message);
                });
        }
    });

    // clearing a field's red state as soon as it is touched. Both events,
    // because a <select> is changed rather than typed into.
    function touched(e) {
        var field = e.target && e.target.closest ? e.target.closest('[data-field]') : null;
        clearError(field);
    }

    root.addEventListener('input', touched);
    root.addEventListener('change', touched);

    bindScreen();
})();
