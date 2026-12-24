/* =========================================================
   Property Settings - page script. No libraries.
   Search (instant, 250ms debounce), password show/hide, the
   tax checkbox rules, the two-calendar date range, unsaved
   marker, upload name + validation, toasts.
   ========================================================= */
(function () {
    'use strict';

    var root = document.getElementById('propSettingsRoot');
    if (!root) return;

    /* ---------------- toasts ---------------- */
    var toasts = document.getElementById('propSettingsToasts');
    function toast(title, text, bad) {
        if (!toasts) return;
        var t = document.createElement('div');
        t.className = 'propsettings-toast' + (bad ? ' propsettings-bad' : '');
        t.setAttribute('role', 'status');
        t.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="12" cy="12" r="10"/><path d="' +
            (bad ? 'M12 8v5M12 16.5v.01' : 'm8 12 3 3 5-6') + '"/></svg><span><b></b></span><button type="button" aria-label="Dismiss">&times;</button>';
        t.querySelector('b').textContent = title;
        if (text) t.querySelector('span').appendChild(document.createTextNode(text));
        t.querySelector('button').addEventListener('click', function () { t.remove(); });
        toasts.appendChild(t);
        setTimeout(function () { if (t.parentNode) t.remove(); }, 3500);
    }

    /* ---------------- alerts ---------------- */
    Array.prototype.forEach.call(root.querySelectorAll('.propsettings-alert button'), function (b) {
        b.addEventListener('click', function () { b.closest('.propsettings-alert').hidden = true; });
    });

    /* ---------------- search: jump to a setting ---------------- */
    var search = document.getElementById('propSettingsSearch');
    var searchWrap = document.getElementById('propSettingsFilterWrap');
    var searchClear = document.getElementById('propSettingsSearchClear');
    var noResultText = document.getElementById('propSettingsNoResultText');
    var searchCount = document.getElementById('propSettingsSearchCount');
    var timer = 0;

    var fields = Array.prototype.slice.call(root.querySelectorAll('[data-field]'));
    var sects = Array.prototype.slice.call(root.querySelectorAll('[data-sect]'));
    var cards = Array.prototype.slice.call(root.querySelectorAll('[data-card]'));

    /* text per field, lower-cased once; card + section title counts too */
    fields.forEach(function (f) {
        var card = f.closest('[data-card]');
        var sect = f.closest('[data-sect]');
        var bits = [
            f.getAttribute('data-keywords') || '',
            (f.querySelector('.propsettings-label, .propsettings-opt-name, .propsettings-tax-name') || {}).textContent || '',
            f.textContent || '',
            sect ? ((sect.querySelector('.propsettings-group-label') || {}).textContent || '') : '',
            card ? ((card.querySelector('.propsettings-card-title') || {}).textContent || '') : ''
        ];
        f._text = bits.join(' ').replace(/\s+/g, ' ').toLowerCase();
        f._hiddenByDefault = f.hidden;
    });
    sects.forEach(function (s) { s._hiddenByDefault = s.hidden; });
    cards.forEach(function (c) { c._hiddenByDefault = c.hidden; });

    function applySearch() {
        var q = search ? search.value.trim().toLowerCase() : '';
        var found = 0;

        fields.forEach(function (f) {
            if (f._hiddenByDefault) return;            /* stays hidden, exactly as today */
            var ok = q === '' || f._text.indexOf(q) !== -1;
            f.hidden = !ok;
            if (ok) found++;
        });

        /* a section with nothing left in it goes away, then its card */
        sects.forEach(function (s) {
            if (s._hiddenByDefault) return;
            s.hidden = q !== '' && !s.querySelector('[data-field]:not([hidden])');
        });
        cards.forEach(function (c) {
            if (c._hiddenByDefault) return;
            c.hidden = q !== '' && !c.querySelector('[data-sect]:not([hidden]), [data-field]:not([hidden])');
        });

        /* a match must never sit inside a closed section */
        if (q !== '') {
            if (!applySearch._memo) {
                applySearch._memo = cards.map(function (c) { return c.classList.contains('propsettings-is-closed'); });
            }
            cards.forEach(function (c) { c.classList.remove('propsettings-is-closed'); });
        } else if (applySearch._memo) {
            cards.forEach(function (c, i) { c.classList.toggle('propsettings-is-closed', !!applySearch._memo[i]); });
            applySearch._memo = null;
        }
        cards.forEach(function (c) {
            var caret = c.querySelector('.propsettings-card-caret');
            if (caret) caret.setAttribute('aria-expanded', c.classList.contains('propsettings-is-closed') ? 'false' : 'true');
        });

        if (searchWrap) searchWrap.classList.toggle('propsettings-has-value', !!(search && search.value));
        root.classList.toggle('propsettings-is-noresult', q !== '' && found === 0);
        if (noResultText) {
            noResultText.textContent = q ? 'No setting matches “' + q + '”.' : 'Nothing matches your search.';
        }
        if (searchCount) {
            searchCount.hidden = q === '';
            searchCount.textContent = found + (found === 1 ? ' setting matches' : ' settings match');
        }

        /* take the eye straight to the first match */
        Array.prototype.forEach.call(root.querySelectorAll('.propsettings-is-hit'), function (e) { e.classList.remove('propsettings-is-hit'); });
        if (q !== '' && found > 0) {
            var first = fields.filter(function (f) { return !f.hidden; })[0];
            if (first) {
                void first.offsetWidth;
                first.classList.add('propsettings-is-hit');
                first.scrollIntoView({ block: 'center', behavior: 'smooth' });
            }
        }
    }

    if (search) {
        search.addEventListener('input', function () {
            if (searchWrap) searchWrap.classList.toggle('propsettings-has-value', !!search.value);
            clearTimeout(timer);
            timer = setTimeout(applySearch, 250);
        });
        search.addEventListener('keydown', function (e) {
            if (e.key === 'Escape' && search.value) { e.stopPropagation(); search.value = ''; applySearch(); }
        });
    }
    if (searchClear && search) {
        searchClear.addEventListener('click', function () {
            search.value = ''; applySearch(); search.focus();
        });
    }

    /* ---------------- password show / hide ---------------- */
    var pwd = document.getElementById('propSettingsPassword');
    var pwdBtn = document.getElementById('propSettingsPwdToggle');
    if (pwd && pwdBtn) {
        pwdBtn.addEventListener('click', function () {
            var show = pwd.type === 'password';
            pwd.type = show ? 'text' : 'password';
            pwdBtn.setAttribute('aria-pressed', show ? 'true' : 'false');
            pwdBtn.textContent = show ? 'Hide' : 'Show';
            pwd.focus();
        });
    }

    /* ---------------- tax rules (no postback) ----------------
       GST on  -> VAT off + cleared
       VAT on  -> GST off, Bed Tax off + cleared
       Bed on  -> VAT off + cleared
       Bank transfer tax is independent.
       Unchecking clears its own box; a box is editable only
       while its own checkbox is ticked. Same rules as today,
       just without the page reload. */
    var taxBoxes = {};
    Array.prototype.forEach.call(root.querySelectorAll('[data-taxbox]'), function (i) {
        taxBoxes[i.getAttribute('data-taxbox')] = i;
    });
    var taxChecks = {};
    Array.prototype.forEach.call(root.querySelectorAll('[data-tax]'), function (c) {
        taxChecks[c.getAttribute('data-tax')] = c;
    });

    function syncTaxBox(key) {
        var c = taxChecks[key], b = taxBoxes[key];
        if (!c || !b) return;
        b.readOnly = !c.checked;
        if (!c.checked) b.value = '';
    }
    function turnOff(key) {
        var c = taxChecks[key];
        if (c && c.checked) { c.checked = false; }
        syncTaxBox(key);
    }
    Object.keys(taxChecks).forEach(function (key) {
        taxChecks[key].addEventListener('change', function () {
            if (taxChecks[key].checked) {
                if (key === 'gst') { turnOff('vat'); }
                if (key === 'vat') { turnOff('gst'); turnOff('bedtax'); }
                if (key === 'bedtax') { turnOff('vat'); }
            }
            syncTaxBox(key);
            if (taxChecks[key].checked && taxBoxes[key]) taxBoxes[key].focus();
            markDirty();
        });
        syncTaxBox(key);
    });

    /* digits + one dot only, 0-100 */
    Array.prototype.forEach.call(root.querySelectorAll('[data-taxbox], #propSettingsStripeFee'), function (b) {
        b.addEventListener('keypress', function (e) {
            var ch = e.key;
            if (ch === '.') { if (b.value.indexOf('.') !== -1) e.preventDefault(); return; }
            if (ch.length === 1 && (ch < '0' || ch > '9')) e.preventDefault();
        });
        b.addEventListener('blur', function () {
            var f = b.closest('[data-field]');
            var v = b.value.trim();
            var bad = v !== '' && (isNaN(parseFloat(v)) || parseFloat(v) < 0 || parseFloat(v) > 100);
            if (f) f.classList.toggle('propsettings-is-bad', bad);
        });
    });

    /* ---------------- date range: one input, two calendars ---------------- */
    var dr = document.getElementById('propSettingsDr');
    var drBtn = document.getElementById('propSettingsDrBtn');
    var drPop = document.getElementById('propSettingsDrPop');
    var drClose = document.getElementById('propSettingsDrClose');

    if (dr && drBtn && drPop) {
        var MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
        /* yyyy-MM-dd written by the server; blank means the row has no date */
        function isoDate(value) {
            var m = /^(\d{4})-(\d{2})-(\d{2})$/.exec((value || '').trim());
            return m ? new Date(+m[1], +m[2] - 1, +m[3]) : null;
        }
        var today = new Date();
        var from = isoDate(dr.getAttribute('data-from')) || today;
        var to = isoDate(dr.getAttribute('data-to')) || from;
        var view = {
            from: new Date(from.getFullYear(), from.getMonth(), 1),
            to: new Date(to.getFullYear(), to.getMonth(), 1)
        };

        function sameDay(a, b) {
            return a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate();
        }
        function draw(which) {
            var pane = drPop.querySelector('[data-cal="' + which + '"]');
            var v = view[which];
            pane.querySelector('[data-month]').textContent = MONTHS[v.getMonth()] + ' ' + v.getFullYear();

            var first = new Date(v.getFullYear(), v.getMonth(), 1);
            var lead = (first.getDay() + 6) % 7;                 /* Monday first */
            var start = new Date(v.getFullYear(), v.getMonth(), 1 - lead);
            var today = new Date();
            var html = '';
            for (var w = 0; w < 6; w++) {
                html += '<tr>';
                for (var d = 0; d < 7; d++) {
                    var day = new Date(start.getFullYear(), start.getMonth(), start.getDate() + w * 7 + d);
                    var cls = [];
                    if (day.getMonth() !== v.getMonth()) cls.push('propsettings-mute');
                    if (day > from && day < to) cls.push('propsettings-in');
                    if (sameDay(day, from) || sameDay(day, to)) cls.push('propsettings-pick');
                    if (sameDay(day, today)) cls.push('propsettings-today');
                    html += '<td class="' + cls.join(' ') + '"><span>' + day.getDate() + '</span></td>';
                }
                html += '</tr>';
            }
            pane.querySelector('[data-days]').innerHTML = html;
        }
        function drawBoth() { draw('from'); draw('to'); }

        Array.prototype.forEach.call(drPop.querySelectorAll('[data-nav]'), function (b) {
            b.addEventListener('click', function () {
                var which = b.closest('[data-cal]').getAttribute('data-cal');
                view[which].setMonth(view[which].getMonth() + parseInt(b.getAttribute('data-nav'), 10));
                draw(which);
            });
        });

        function openPop() {
            drawBoth();
            drPop.hidden = false;
            dr.classList.add('propsettings-is-open');
            drBtn.setAttribute('aria-expanded', 'true');
        }
        function closePop() {
            drPop.hidden = true;
            dr.classList.remove('propsettings-is-open');
            drBtn.setAttribute('aria-expanded', 'false');
        }
        drBtn.addEventListener('click', function (e) {
            e.stopPropagation();
            if (drPop.hidden) openPop(); else closePop();
        });
        if (drClose) drClose.addEventListener('click', function () { closePop(); drBtn.focus(); });
        document.addEventListener('click', function (e) {
            if (!drPop.hidden && !dr.contains(e.target)) closePop();
        });
        document.addEventListener('keydown', function (e) {
            if (e.key === 'Escape' && !drPop.hidden) { closePop(); drBtn.focus(); }
        });
    }

    /* ---------------- uploads: name + client check ---------------- */
    var OK_EXT = ['jpg', 'jpeg', 'png', 'webp'];

    /* clicking the logo opens the picker too */
    var logoBtn = document.getElementById('propSettingsLogoBtn');
    var logoFile = document.getElementById('propSettingsLogoFile');
    if (logoBtn && logoFile) logoBtn.addEventListener('click', function () { logoFile.click(); });

    /* show the picked image straight away, before saving */
    function preview(inp, imgId) {
        var img = document.getElementById(imgId);
        var f = inp.files && inp.files[0];
        if (!img || !f) return;
        var url = URL.createObjectURL(f);
        img.src = url;
        var mark = document.getElementById('propSettingsBarLogo');
        if (mark && imgId === 'propSettingsLogo') mark.src = url;
        /* both images read the same url, so it is released once they have had it */
        setTimeout(function () { URL.revokeObjectURL(url); }, 20000);
    }
    Array.prototype.forEach.call(root.querySelectorAll('.propsettings-file input[type=file]'), function (inp) {
        var box = inp.closest('.propsettings-file').querySelector('[data-filename]');
        var field = inp.closest('[data-field]');
        inp.addEventListener('change', function () {
            var f = inp.files && inp.files[0];
            if (!f) { if (box) box.textContent = 'Choose a file…'; if (field) field.classList.remove('propsettings-is-bad'); return; }
            var ext = (f.name.split('.').pop() || '').toLowerCase();
            var bad = OK_EXT.indexOf(ext) === -1 || f.size > 2 * 1024 * 1024;
            if (box) box.textContent = f.name + '  ·  ' + Math.max(1, Math.round(f.size / 1024)) + ' KB';
            if (field) field.classList.toggle('propsettings-is-bad', bad);
            if (bad) { inp.value = ''; if (box) box.textContent = 'Choose a file…'; toast('File not accepted.', ' Choose a JPG, PNG or WEBP under 2 MB.', true); return; }
            preview(inp, inp.id === 'propSettingsLogoFile' ? 'propSettingsLogo' : 'propSettingsImage');
            markDirty();
        });
    });

    /* ---------------- unsaved marker ---------------- */
    var dirtyEl = document.getElementById('propSettingsDirty');
    var dirty = false;
    function markDirty() {
        if (dirty) return;
        dirty = true;
        if (dirtyEl) dirtyEl.hidden = false;
    }
    root.addEventListener('input', function (e) {
        if (e.target.closest('#propSettingsFilterWrap')) return;
        markDirty();
    });
    root.addEventListener('change', function (e) {
        if (e.target.id === 'propSettingsHotels') return;
        markDirty();
    });

    /* ---------------- status badge follows Property Active ---------------- */
    var active = document.getElementById('propSettingsActive');
    var badges = [document.getElementById('propSettingsStatusBadge'), document.getElementById('propSettingsStatusText')];
    if (active) {
        active.addEventListener('change', function () {
            badges.forEach(function (b) {
                if (!b) return;
                b.className = 'propsettings-badge ' + (active.checked ? 'propsettings-ok' : 'propsettings-off');
                b.innerHTML = '<i></i>' + (active.checked ? 'Active' : 'Inactive');
            });
        });
    }

    /* ---------------- validate + save (design preview) ---------------- */
    function validate() {
        var bad = 0;
        function check(id, test, on) {
            var el = document.getElementById(id);
            if (!el) return;
            // a field hidden on this page (propsettings-hide) is never flagged:
            // the user could not see it to correct it
            if (el.closest('.propsettings-hide')) return;
            var f = el.closest('[data-field]');
            var fail = (on === undefined || on) && !test(el.value.trim());
            if (f) f.classList.toggle('propsettings-is-bad', fail);
            if (fail) bad++;
        }
        check('propSettingsName', function (v) { return v.length > 0; });
        check('propSettingsEmail', function (v) { return v === '' || /^[^@\s]+@[^@\s.]+\.[^@\s]+$/.test(v); });
        check('propSettingsWebsite', function (v) { return v === '' || /^https?:\/\//i.test(v); });
        check('propSettingsMonthlyCharges', function (v) { return v === '' || !isNaN(parseFloat(v)); });
        check('propSettingsStripeFee', function (v) { return v === '' || (!isNaN(parseFloat(v)) && parseFloat(v) >= 0 && parseFloat(v) <= 100); });

        var fbr = document.getElementById('propSettingsFbrEnabled');
        var fbrOn = !!(fbr && fbr.checked);
        check('propSettingsFbrPosId', function (v) { return /^\d+$/.test(v) && parseInt(v, 10) > 0; }, fbrOn);
        check('propSettingsFbrApiUrl', function (v) { return /^https?:\/\//i.test(v); }, fbrOn);

        Object.keys(taxChecks).forEach(function (k) {
            if (!taxChecks[k].checked) return;
            var b = taxBoxes[k];
            if (!b) return;
            var v = b.value.trim();
            var fail = v === '' || isNaN(parseFloat(v)) || parseFloat(v) < 0 || parseFloat(v) > 100;
            b.closest('[data-field]').classList.toggle('propsettings-is-bad', fail);
            if (fail) bad++;
        });
        return bad;
    }

    function save(btn) {
        var bad = validate();
        var err = document.getElementById('propSettingsErr');
        if (bad > 0) {
            if (err) {
                err.hidden = false;
                document.getElementById('propSettingsErrText').textContent =
                    bad === 1 ? 'Correct the highlighted field, then save again.'
                              : 'Correct the ' + bad + ' highlighted fields, then save again.';
            }
            Array.prototype.forEach.call(root.querySelectorAll('[data-field].propsettings-is-bad'), function (f) {
                var c = f.closest('.propsettings-card');
                if (c) c.classList.remove('propsettings-is-closed');
            });
            var firstBad = root.querySelector('[data-field].propsettings-is-bad');
            if (firstBad) {
                firstBad.scrollIntoView({ block: 'center', behavior: 'smooth' });
                var inp = firstBad.querySelector('input, select, textarea');
                if (inp && !inp.readOnly) inp.focus();
            }
            toast('Not saved.', ' Check the highlighted fields.', true);
            return;
        }
        if (err) err.hidden = true;

        /* the server defaults these when FBR posting is on - show the same thing */
        var fbrOn = document.getElementById('propSettingsFbrEnabled');
        if (fbrOn && fbrOn.checked) {
            var itemCode = document.getElementById('propSettingsFbrItemCode');
            var pctCode = document.getElementById('propSettingsFbrPctCode');
            if (itemCode && itemCode.value.trim() === '') itemCode.value = 'ROOM-RENT';
            if (pctCode && pctCode.value.trim() === '') pctCode.value = '99130000';
        }

        var form = document.getElementById('propSettingsForm');
        if (!form) return;

        var buttons = [document.getElementById('propSettingsSaveTop'), document.getElementById('propSettingsSaveBottom')];
        buttons.forEach(function (b) { if (b) b.disabled = true; });

        fetch(form.getAttribute('action'), {
            method: 'POST',
            body: new FormData(form),
            credentials: 'same-origin',
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        })
        .then(function (r) {
            if (!r.ok) throw new Error('HTTP ' + r.status);
            return r.json();
        })
        .then(function (data) {
            buttons.forEach(function (b) { if (b) b.disabled = false; });

            if (!data || !data.ok) {
                var message = (data && data.message) ? data.message : 'The property could not be saved.';
                if (err) {
                    err.hidden = false;
                    document.getElementById('propSettingsErrText').textContent = message;
                }
                if (data && data.field) {
                    var el = document.getElementById(data.field);
                    if (el) {
                        var field = el.closest('[data-field]');
                        if (field) {
                            field.classList.add('propsettings-is-bad');
                            var card = field.closest('.propsettings-card');
                            if (card) card.classList.remove('propsettings-is-closed');
                            field.scrollIntoView({ block: 'center', behavior: 'smooth' });
                        }
                        if (!el.readOnly && !el.disabled) el.focus();
                    }
                }
                toast('Not saved.', ' ' + message, true);
                return;
            }

            dirty = false;
            if (dirtyEl) dirtyEl.hidden = true;

            /* Hotel Workspace: tells the page around this form that the save went through, so its
               list and header can show the new name and status. Nothing here depends on it. */
            try { root.dispatchEvent(new CustomEvent('propsettings:saved', { bubbles: true })); } catch (ignore) { /* an old browser simply does not announce it */ }

            /* the password is never echoed back, so clear the box after a save */
            if (pwd) { pwd.value = ''; }

            if (data.logoUrl) {
                var logo = document.getElementById('propSettingsLogo');
                if (logo) logo.src = data.logoUrl;
                var barLogoEl = document.getElementById('propSettingsBarLogo');
                if (barLogoEl) barLogoEl.src = data.logoUrl;
            }
            Array.prototype.forEach.call(root.querySelectorAll('.propsettings-file input[type=file]'), function (i) {
                i.value = '';
                var box = i.closest('.propsettings-file').querySelector('[data-filename]');
                if (box) box.textContent = 'No file chosen';
            });

            /* only the toast - no green strip on the page */
            toast(data.message || 'Property settings updated successfully.');
        })
        .catch(function () {
            buttons.forEach(function (b) { if (b) b.disabled = false; });
            if (err) {
                err.hidden = false;
                document.getElementById('propSettingsErrText').textContent =
                    'The server could not be reached. Check your connection and try again.';
            }
            toast('Not saved.', ' The server could not be reached.', true);
        });
    }

    ['propSettingsSaveTop', 'propSettingsSaveBottom'].forEach(function (id) {
        var b = document.getElementById(id);
        if (b) b.addEventListener('click', function () { save(b); });
    });

    /* pressing Enter in a field must go through the same path, never a native post
       that would leave the browser sitting on the JSON reply */
    var formEl = document.getElementById('propSettingsForm');
    if (formEl) {
        formEl.addEventListener('submit', function (e) {
            e.preventDefault();
            var b = document.getElementById('propSettingsSaveTop') || document.getElementById('propSettingsSaveBottom');
            if (b) save(b);
        });
    }
    function goToHotel(hotelId) {
        var url = root.getAttribute('data-url') || window.location.pathname;
        window.location.href = url + '?tab=settings&hotelId=' + encodeURIComponent(hotelId || '');
    }

    var hotels = document.getElementById('propSettingsHotels');

    ['propSettingsReloadTop', 'propSettingsReloadBottom'].forEach(function (id) {
        var b = document.getElementById(id);
        if (!b) return;
        b.addEventListener('click', function () {
            goToHotel(hotels ? hotels.value : root.getAttribute('data-hotel'));
        });
    });

    if (hotels) {
        hotels.addEventListener('change', function () {
            // "-- Select property --" goes nowhere
            if (!hotels.value) return;
            goToHotel(hotels.value);
        });
    }

    /* ---------------- open / close a section ---------------- */
    var sections = Array.prototype.slice.call(root.querySelectorAll('.propsettings-card'));
    function setOpen(card, open) {
        card.classList.toggle('propsettings-is-closed', !open);
        var caret = card.querySelector('.propsettings-card-caret');
        if (caret) {
            caret.setAttribute('aria-expanded', open ? 'true' : 'false');
            caret.setAttribute('aria-label', open ? 'Collapse section' : 'Expand section');
        }
    }
    sections.forEach(function (card) {
        var head = card.querySelector('.propsettings-card-head');
        if (!head) return;
        head.addEventListener('click', function () {
            setOpen(card, card.classList.contains('propsettings-is-closed'));
        });
        head.setAttribute('tabindex', '-1');
    });

    /* an <img> can fail while the page is still parsing, so the state is checked
       as well as listened for */
    Array.prototype.forEach.call(root.querySelectorAll('img[data-fallback]'), function (img) {
        function swap() {
            var fallback = img.getAttribute('data-fallback');
            if (fallback && img.src !== fallback) img.src = fallback;
        }
        img.addEventListener('error', swap);
        if (img.complete && img.naturalWidth === 0) swap();
    });

    /* the small property mark next to the selector mirrors the logo */
    var barLogo = document.getElementById('propSettingsBarLogo');
    var logoImg = document.getElementById('propSettingsLogo');
    if (barLogo && logoImg) {
        barLogo.src = logoImg.src;
        logoImg.addEventListener('load', function () { barLogo.src = logoImg.src; });
    }

    applySearch();
})();
