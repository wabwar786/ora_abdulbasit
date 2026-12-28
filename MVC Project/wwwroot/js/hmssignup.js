/* =============================================================
   User Management (hmssignup) — page behaviour. No inline handlers.
   GET  /hmssignup/Rows            grid rows (partial)
   POST /hmssignup/Create          add user          (JSON + anti-forgery header)
   POST /hmssignup/UpdatePassword  edit user          (JSON + anti-forgery header)
   POST /hmssignup/Delete          delete by record id (JSON + anti-forgery header)
   POST /hmssignup/AddRole, /hmssignup/EditRole
   ============================================================= */
(function () {
    'use strict';

    var root = document.getElementById('sgRoot');
    if (!root) return;

    function q(sel, ctx) { return (ctx || root).querySelector(sel); }
    function qa(sel, ctx) { return Array.prototype.slice.call((ctx || root).querySelectorAll(sel)); }
    function val(id) { var el = document.getElementById(id); return el ? el.value : ''; }
    function token() { var t = q('#sgToken input[name="__RequestVerificationToken"]'); return t ? t.value : ''; }
    var CAN_EDIT = root.getAttribute('data-can-edit') === '1';
    var HOTEL = root.getAttribute('data-hotel') || '';
    var PASS_MAX = parseInt(root.getAttribute('data-pass-max'), 10) || 15;

    /* ---------------- toasts ---------------- */
    function toast(message, isError) {
        var box = document.getElementById('sgToasts'); if (!box) return;
        box.innerHTML = '';                     // one message at a time: a new one replaces the old
        var t = document.createElement('div');
        t.className = 'sg-toast' + (isError ? ' is-error' : '');
        t.setAttribute('role', isError ? 'alert' : 'status');
        t.innerHTML = '<svg class="ic" aria-hidden="true"><use href="#' + (isError ? 'i-warn' : 'i-check') + '"></use></svg><span><b></b><i class="sg-toast-msg"></i></span>' +
                      '<button type="button" aria-label="Dismiss"><svg class="ic ic-sm"><use href="#i-x"></use></svg></button>';
        t.querySelector('b').textContent = isError ? 'Something needs attention' : 'Done';
        t.querySelector('.sg-toast-msg').textContent = message || '';
        t.querySelector('button').addEventListener('click', function () { t.remove(); });
        box.appendChild(t);
        setTimeout(function () { if (t.parentNode) t.remove(); }, isError ? 7000 : 4500);
    }

    /* ---------------- ONE dialog system (.pms-dialog-overlay) ---------------- */
    var overlay = document.getElementById('sgOverlay');
    var stack = [], lastFocus = [];
    function openDialog(id, focusEl) {
        var d = document.getElementById(id); if (!d) return;
        if (stack.indexOf(d) > -1) return;
        lastFocus.push(document.activeElement);
        stack.push(d);
        d.style.display = 'block';
        d.style.zIndex = String(1001 + stack.length);       // a role dialog opened from Add User sits on top of it
        overlay.classList.add('is-visible');
        var f = focusEl || d.querySelector('input:not([type=hidden]):not([readonly]), select, .popup-footer button:last-child');
        if (f) setTimeout(function () { try { f.focus(); } catch (e) { } }, 30);
    }
    function closeDialog() {
        var d = stack.pop(); if (!d) return;
        d.style.display = 'none'; d.style.zIndex = '';
        if (!stack.length) overlay.classList.remove('is-visible');
        var f = lastFocus.pop(); if (f && document.body.contains(f)) { try { f.focus(); } catch (e) { } }
    }
    document.addEventListener('keydown', function (e) {
        if (!stack.length) return;
        var d = stack[stack.length - 1];
        if (e.key === 'Escape') { e.preventDefault(); closeDialog(); return; }
        if (e.key === 'Tab') {                                    // keep focus inside the open dialog
            var f = qa('button:not([disabled]), input:not([type=hidden]):not([disabled]), select:not([disabled])', d)
                .filter(function (x) { return x.offsetParent !== null; });
            if (!f.length) return;
            if (e.shiftKey && document.activeElement === f[0]) { e.preventDefault(); f[f.length - 1].focus(); }
            else if (!e.shiftKey && document.activeElement === f[f.length - 1]) { e.preventDefault(); f[0].focus(); }
        }
    });
    overlay.addEventListener('click', closeDialog);

    /* ---------------- JSON helpers ---------------- */
    function post(url, payload) {
        return fetch(url, {
            method: 'POST', credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json', 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest', 'RequestVerificationToken': token() },
            body: JSON.stringify(payload)
        }).then(function (r) {
            if (r.status === 401) { location.reload(); throw new Error('session'); }
            if (r.status === 400) throw new Error('Your security token has expired. Please reload the page and try again.');
            if (r.status === 429) throw new Error('Too many requests. Please wait a moment and try again.');
            if (!r.ok) throw new Error('Something went wrong. Please try again later.');
            return r.json();
        });
    }
    function busy(btn, on, text) {
        if (!btn) return;
        if (on) { btn.setAttribute('data-text', btn.textContent); btn.textContent = text || 'Please wait...'; btn.classList.add('is-busy'); btn.disabled = true; }
        else { btn.textContent = btn.getAttribute('data-text') || btn.textContent; btn.classList.remove('is-busy'); btn.disabled = false; }
    }
    /* A "please wait" line inside the open dialog, so it is clear the page is working. */
    function waiting(sel, msg) {
        var s = q(sel); if (!s) return;
        if (!msg) { s.className = 'popup-status'; s.textContent = ''; return; }
        s.className = 'popup-status is-wait';
        s.innerHTML = '<span class="sg-spin" aria-hidden="true"></span><span></span>';
        s.lastChild.textContent = msg;
    }
    function status(sel, ok, msg) {
        var s = q(sel); if (!s) return;
        s.textContent = msg || '';
        s.className = 'popup-status' + (msg ? (ok ? ' is-ok' : ' is-err') : '');
    }

    /* ---------------- grid: search, sort, role colours ---------------- */
    var body = q('[data-user-rows]'), search = q('[data-user-search]'), wrap = q('[data-search-wrap]');
    var sortCol = null, sortDir = 1;

    function tone(role) {                        // same role -> same colour, every time
        var h = 0, s = (role || '').toLowerCase();
        for (var i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) >>> 0;
        return (h % 5) + 1;
    }
    function decorate() {
        Array.prototype.forEach.call(body.rows, function (tr) {
            var chip = tr.querySelector('.role-chip'); if (chip) chip.setAttribute('data-tone', tone(tr.getAttribute('data-role')));
        });
    }
    function filter() {
        var term = (search.value || '').trim().toLowerCase(), shown = 0;
        Array.prototype.forEach.call(body.rows, function (tr) {
            var hay = [tr.getAttribute('data-fullname'), tr.getAttribute('data-username'), tr.getAttribute('data-email'),
                       tr.getAttribute('data-role'), tr.getAttribute('data-userid'), tr.getAttribute('data-status')].join(' ').toLowerCase();
            var hit = !term || hay.indexOf(term) > -1;
            tr.style.display = hit ? '' : 'none';
            if (hit) shown++;
        });
        if (wrap) wrap.classList.toggle('has-value', (search.value || '').length > 0);
        var empty = q('[data-empty-state]'), txt = q('[data-empty-text]');
        if (empty) empty.classList.toggle('is-on', shown === 0);
        if (txt) txt.textContent = body.rows.length ? 'No user matches that search.' : 'No staff users yet. Use “Add User” to create the first one.';
    }
    function renumber() { Array.prototype.forEach.call(body.rows, function (tr, i) { tr.cells[0].textContent = i + 1; }); }
    function applySort() {
        if (sortCol !== null) {
            Array.prototype.slice.call(body.rows).sort(function (a, b) {
                var x = a.cells[sortCol].textContent.trim().toLowerCase(), y = b.cells[sortCol].textContent.trim().toLowerCase();
                return x < y ? -sortDir : x > y ? sortDir : 0;
            }).forEach(function (tr) { body.appendChild(tr); });
        }
        renumber();
    }
    qa('.users-table thead th.is-sortable').forEach(function (th) {
        th.tabIndex = 0;
        var go = function () {
            var col = Number(th.getAttribute('data-sort'));
            sortDir = (sortCol === col) ? -sortDir : 1; sortCol = col;
            qa('.users-table thead th').forEach(function (o) { o.classList.remove('sort-asc', 'sort-desc'); });
            th.classList.add(sortDir === 1 ? 'sort-asc' : 'sort-desc');
            applySort();
        };
        th.addEventListener('click', go);
        th.addEventListener('keydown', function (e) { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); go(); } });
    });
    if (search) search.addEventListener('input', filter);
    var clear = q('[data-search-clear]');
    if (clear) clear.addEventListener('click', function () { search.value = ''; filter(); search.focus(); });

    /* Reload rows from the server; the search text and sort order stay as they are. */
    function refreshRows() {
        var box = document.getElementById('sgTableBox'); if (box) box.classList.add('is-loading');
        return fetch('/hmssignup/Rows', { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { if (r.status === 401) { location.reload(); throw new Error('session'); } if (!r.ok) throw new Error('rows'); return r.text(); })
            .then(function (html) { body.innerHTML = html; decorate(); applySort(); filter(); })
            .catch(function (e) { if (e && e.message !== 'session') toast('The list could not be refreshed. Please reload the page.', true); })
            .then(function () { if (box) box.classList.remove('is-loading'); });
    }

    /* ---------------- add / edit user ---------------- */
    var dlg = document.getElementById('adduserpopup');
    var saveBtn = q('[data-save-user]', dlg);
    var FIELDS = { FullName: 'sgFullName', UserName: 'sgUserName', Email: 'sgEmail', Role: 'sgRole', Password: 'sgPassword', ConfirmPassword: 'sgConfirm' };
    function clearErrors() {
        qa('[data-err]', dlg).forEach(function (e) { e.textContent = ''; e.classList.remove('is-on'); });
        qa('.signup-input', dlg).forEach(function (i) { i.classList.remove('is-invalid'); i.removeAttribute('aria-invalid'); });
        status('[data-user-status]', true, '');
    }
    function fieldError(field, msg) {
        var e = q('[data-err="' + field + '"]', dlg), input = document.getElementById(FIELDS[field]);
        if (e) { e.textContent = msg; e.classList.add('is-on'); } else { status('[data-user-status]', false, msg); }
        if (input) { input.classList.add('is-invalid'); input.setAttribute('aria-invalid', 'true'); try { input.focus(); } catch (x) { } }
        return false;
    }
    function setMode(edit, row) {
        dlg.classList.toggle('is-edit', !!edit);
        q('[data-modal-title]', dlg).textContent = edit ? 'Edit User' : 'Add User';
        q('[data-modal-sub]', dlg).textContent = edit ? 'Update this account (new password and role)' : 'Create a new staff account';
        q('[data-password-label]', dlg).textContent = edit ? 'New Password' : 'Password';
        saveBtn.textContent = edit ? 'Update' : 'Create User';
        saveBtn.className = edit ? 'btn-update' : 'btn-save';
        document.getElementById('sgEditId').value = edit ? row.getAttribute('data-id') : '';
        ['sgFullName', 'sgUserName', 'sgEmail'].forEach(function (id) { document.getElementById(id).readOnly = !!edit; });
        document.getElementById('sgFullName').value = edit ? row.getAttribute('data-fullname') : '';
        document.getElementById('sgUserName').value = edit ? row.getAttribute('data-username') : '';
        document.getElementById('sgEmail').value = edit ? row.getAttribute('data-email') : '';
        document.getElementById('sgRole').value = edit ? row.getAttribute('data-role') : '';
        document.getElementById('sgPassword').value = ''; document.getElementById('sgConfirm').value = '';
        checkPasswordStrength(); clearErrors();
    }
    qa('[data-open-adduser]').forEach(function (b) {
        b.addEventListener('click', function () { setMode(false); openDialog('adduserpopup', document.getElementById('sgFullName')); });
    });

    function existsInGrid(attr, value) {
        value = (value || '').trim().toLowerCase(); if (!value) return false;
        return Array.prototype.some.call(body.rows, function (tr) { return (tr.getAttribute(attr) || '').trim().toLowerCase() === value; });
    }
    function validateUser(edit) {
        clearErrors();
        var u = val('sgUserName').trim(), e = val('sgEmail').trim(), r = val('sgRole'), p = val('sgPassword'), c = val('sgConfirm');
        if (!edit) {
            if (!u) return fieldError('UserName', 'Please fill all fields.');
            if (existsInGrid('data-username', u)) return fieldError('UserName', 'This username is already in use.');
            if (!e) return fieldError('Email', 'Please fill all fields.');
            /* build 20261119a: the same email / phone may be used by more than one user - only the username must be unique */
        }
        if (!r) return fieldError('Role', edit ? 'Fill required fields.' : 'Please fill all fields.');
        if (!p) return fieldError('Password', edit ? 'Fill required fields.' : 'Please fill all fields.');
        if (p.length < 8) return fieldError('Password', 'Password must be at least 8 characters long.');
        if (p.length > PASS_MAX) return fieldError('Password', 'Password can be at most ' + PASS_MAX + ' characters.');
        if (p !== c) return fieldError('ConfirmPassword', 'Password must be same.');
        return true;
    }
    saveBtn.addEventListener('click', function () {
        var edit = dlg.classList.contains('is-edit');
        if (!validateUser(edit)) return;
        var payload = edit
            ? { id: val('sgEditId'), role: val('sgRole'), password: val('sgPassword'), confirmPassword: val('sgConfirm') }
            : { fullName: val('sgFullName').trim(), userName: val('sgUserName').trim(), email: val('sgEmail').trim(), role: val('sgRole'), password: val('sgPassword'), confirmPassword: val('sgConfirm') };
        busy(saveBtn, true, edit ? 'Updating...' : 'Creating...');
        waiting('[data-user-status]', edit ? 'Please wait, the user is being updated...' : 'Please wait, the user is being added...');
        post(edit ? '/hmssignup/UpdatePassword' : '/hmssignup/Create', payload)
            .then(function (d) {
                // Close and show the message straight away; the grid refreshes behind it.
                if (d && d.ok) {
                    waiting('[data-user-status]', '');
                    closeDialog(); busy(saveBtn, false);
                    toast(edit ? 'User updated successfully' : (d.message || 'User created successfully'), false);
                    refreshRows();
                    return;
                }
                var msg = (d && d.message) || 'Something went wrong. Please try again later.';
                if (d && d.field && FIELDS[d.field]) fieldError(d.field, msg); else status('[data-user-status]', false, msg);
            })
            .catch(function (err) { if (err && err.message !== 'session') status('[data-user-status]', false, err.message); })
            .then(function () { busy(saveBtn, false); });
    });

    /* ---------------- delete (by record id, with the exact account shown) ---------------- */
    function niceStatus(st) { st = (st || '').trim(); return st ? st.charAt(0).toUpperCase() + st.slice(1).toLowerCase() : '—'; }
    var delDlg = document.getElementById('popup'), delRow = null, delBtn = q('[data-confirm-delete]', delDlg);
    body.addEventListener('click', function (e) {
        var row = e.target.closest('tr'); if (!row) return;
        if (e.target.closest('[data-delete]')) {
            delRow = row;
            var g = function (k) { return row.getAttribute('data-' + k) || ''; };
            q('[data-delete-name]', delDlg).textContent = g('fullname') || g('username');
            var map = { userid: g('userid') || '—', id: g('id'), fullname: g('fullname') || '—', username: g('username'), email: g('email'),
                        role: g('role'), status: niceStatus(g('status')), hotel: HOTEL || '—' };
            Object.keys(map).forEach(function (k) { var dd = q('[data-del="' + k + '"]', delDlg); if (dd) dd.textContent = map[k]; });
            q('[data-del-dup]', delDlg).hidden = g('dup') !== '1';
            status('[data-delete-status]', true, '');
            openDialog('popup', q('.popupno', delDlg));
            return;
        }
        if (e.target.closest('[data-edit]') && CAN_EDIT) {
            setMode(true, row);
            openDialog('adduserpopup', document.getElementById('sgRole'));
        }
    });
    delBtn.addEventListener('click', function () {
        if (!delRow) return;
        var row = delRow;
        busy(delBtn, true, 'Deleting...');
        waiting('[data-delete-status]', 'Please wait, the user is being deleted...');
        row.classList.add('is-removing');
        post('/hmssignup/Delete', { id: row.getAttribute('data-id') })
            .then(function (d) {
                // Close and show the message straight away; the grid refreshes behind it.
                if (d && d.ok) {
                    waiting('[data-delete-status]', '');
                    closeDialog(); delRow = null; busy(delBtn, false);
                    toast(d.message, false); row.remove(); refreshRows();
                    return;
                }
                row.classList.remove('is-removing');
                status('[data-delete-status]', false, (d && d.message) || 'Something went wrong. Please try again later.');
                if (d && /no longer exists/i.test(d.message || '')) refreshRows();
            })
            .catch(function (err) { row.classList.remove('is-removing'); if (err && err.message !== 'session') status('[data-delete-status]', false, err.message); })
            .then(function () { busy(delBtn, false); });
    });

    /* ---------------- roles ---------------- */
    function refreshRoles(roles) {
        if (!roles) return;
        qa('select[data-role-select]').forEach(function (sel) {
            var cur = sel.value, first = sel.options[0] ? sel.options[0].outerHTML : '';
            sel.innerHTML = first + roles.map(function (r) { var o = document.createElement('option'); o.value = r; o.textContent = r; return o.outerHTML; }).join('');
            sel.value = cur;
        });
    }
    var addRoleBtn = q('[data-add-role]');
    addRoleBtn.addEventListener('click', function () {
        var role = val('sgNewRole').trim(), home = val('sgNewRoleHome');
        if (!role || home === '0') { status('[data-role-add-status]', false, 'Enter Role and Homepage and try Again'); return; }
        busy(addRoleBtn, true, 'Adding...');
        waiting('[data-role-add-status]', 'Please wait, the role is being added...');
        post('/hmssignup/AddRole', { role: role, homePage: home })
            .then(function (d) {
                status('[data-role-add-status]', d && d.ok, (d && d.message) || 'Something went wrong.');
                if (d && d.ok) { document.getElementById('sgNewRole').value = ''; refreshRoles(d.roles); toast(d.message, false); }
            })
            .catch(function (err) { if (err && err.message !== 'session') status('[data-role-add-status]', false, err.message); })
            .then(function () { busy(addRoleBtn, false); });
    });
    var editRoleBtn = q('[data-edit-role]');
    editRoleBtn.addEventListener('click', function () {
        var role = val('sgEditRole'), home = val('sgEditRoleHome');
        if (!role || home === '0') { status('[data-role-edit-status]', false, 'Select Role and Homepage and try Again'); return; }
        busy(editRoleBtn, true, 'Updating...');
        waiting('[data-role-edit-status]', 'Please wait, the role is being updated...');
        post('/hmssignup/EditRole', { role: role, homePage: home })
            .then(function (d) { status('[data-role-edit-status]', d && d.ok, (d && d.message) || 'Something went wrong.'); if (d && d.ok) toast(d.message, false); })
            .catch(function (err) { if (err && err.message !== 'session') status('[data-role-edit-status]', false, err.message); })
            .then(function () { busy(editRoleBtn, false); });
    });

    /* ---------------- generic data-attribute wiring ---------------- */
    root.addEventListener('click', function (e) {
        var t = e.target;
        if (t.closest('[data-close-dialog]')) { e.preventDefault(); closeDialog(); return; }
        var open = t.closest('[data-open-dialog]');
        if (open) {
            var id = open.getAttribute('data-open-dialog');
            status(id === 'EditRole' ? '[data-role-edit-status]' : '[data-role-add-status]', true, '');
            openDialog(id);
            return;
        }
        var eye = t.closest('[data-eye]');
        if (eye) {
            var field = document.getElementById(eye.getAttribute('data-eye')); if (!field) return;
            var show = field.type === 'password'; field.type = show ? 'text' : 'password';
            eye.classList.toggle('is-on', show);
            eye.innerHTML = '<svg class="ic ic-sm"><use href="#' + (show ? 'i-eye-off' : 'i-eye') + '"></use></svg>';
            eye.setAttribute('aria-label', show ? 'Hide password' : 'Show password');
        }
    });
    qa('[data-caps]').forEach(function (warn) {
        var f = document.getElementById(warn.getAttribute('data-caps')); if (!f) return;
        f.addEventListener('keyup', function (e) { warn.classList.toggle('is-on', !!(e.getModifierState && e.getModifierState('CapsLock'))); });
        f.addEventListener('blur', function () { warn.classList.remove('is-on'); });
    });
    var newRole = document.getElementById('sgNewRole');
    if (newRole) newRole.addEventListener('keydown', function (e) { if (e.key === 'Enter') { e.preventDefault(); addRoleBtn.click(); } });
    qa('input.signup-input', dlg).forEach(function (i) {
        i.addEventListener('keydown', function (e) { if (e.key === 'Enter') { e.preventDefault(); saveBtn.click(); } });
        i.addEventListener('input', function () {
            i.classList.remove('is-invalid'); i.removeAttribute('aria-invalid');
            var f = i.closest('.popup-field'), err = f ? f.querySelector('[data-err]') : null;
            if (err) { err.textContent = ''; err.classList.remove('is-on'); }
        });
    });

    /* Password strength (same rules as the design) */
    function checkPasswordStrength() {
        var field = document.getElementById('sgPassword'), label = document.getElementById('passwordStrength'), meter = q('[data-password-meter]');
        if (!field || !label || !meter) return;
        var v = field.value, score = 0;
        if (v.length >= 8) score++;
        if (/[a-z]/.test(v) && /[A-Z]/.test(v)) score++;
        if (/[0-9]/.test(v)) score++;
        if (/[^A-Za-z0-9]/.test(v)) score++;
        meter.classList.toggle('is-on', !!v); label.classList.toggle('is-on', !!v);
        var colours = ['#E7ECF4', '#D63B3B', '#A16207', '#15803D', '#12704F'];
        for (var i = 0; i < meter.children.length; i++) meter.children[i].style.background = v && i < score ? colours[score] : '#E7ECF4';
        if (!v) { label.textContent = ''; label.className = 'password-strength'; return; }
        var word = score <= 1 ? 'Weak' : score <= 3 ? 'Medium' : 'Strong';
        label.textContent = word; label.className = 'password-strength is-on ' + word.toLowerCase();
    }
    document.getElementById('sgPassword').addEventListener('input', checkPasswordStrength);

    decorate();
    filter();
})();
