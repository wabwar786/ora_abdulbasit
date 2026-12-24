/* =========================================================
   Super Action Permissions - page script. No libraries.

   Same behaviour as the approved design: the page opens empty, picking hotels loads the
   users of those hotels, picking users loads the pages and actions they share. What is
   different from the design preview is only where the data comes from - the users and the
   cards are fetched from the server instead of being in the page, so changing the
   selection no longer reloads the whole page the way the legacy postback did. Saving is
   one POST with the antiforgery token.
   ========================================================= */
(function () {
    'use strict';

    var root = document.getElementById('superActionPermsRoot');
    if (!root) return;

    var TICK_ON = 'superactionperms-is-on';
    var TICK_SOME = 'superactionperms-is-some';

    var USERS_URL = root.getAttribute('data-users-url') || '';
    var CARDS_URL = root.getAttribute('data-cards-url') || '';
    var SAVE_URL = root.getAttribute('data-save-url') || '';
    var MAX_HOTELS = parseInt(root.getAttribute('data-max-hotels'), 10) || 500;
    var MAX_USERS = parseInt(root.getAttribute('data-max-users'), 10) || 2000;

    var cardsHost = document.getElementById('superActionPermsCards');
    var emptyCard = document.getElementById('superActionPermsEmpty');

    var MSG_HOTELS = '<svg viewBox="0 0 24 24" width="30" height="30" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><path d="M3 21h8"/><path d="M5 21V5a2 2 0 0 1 2-2h5a2 2 0 0 1 2 2v5"/><path d="M8 7h3M8 11h3"/><path d="M17.5 14v6M14.5 17h6"/></svg>' +
        '<b>Select hotel(s) to load users and permissions.</b>' +
        '<span>Pick one hotel, or several to work on the users they have between them.<br />Main Users are the accounts that do not belong to any one hotel.</span>';
    var MSG_USERS = '<svg viewBox="0 0 24 24" width="30" height="30" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="8" r="3.5"/><path d="M4.5 20a7.5 7.5 0 0 1 15 0"/></svg>' +
        '<b>Select user(s) to load common pages and permissions.</b>' +
        '<span>Only the pages every selected user already has are shown,<br />and only the actions allowed on all of the selected hotels.</span>';
    var MSG_NONE = '<svg viewBox="0 0 24 24" width="30" height="30" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9.5"/><path d="M8.5 12h7"/></svg>' +
        '<b>No common pages / permissions found for the selected hotels and users.</b>' +
        '<span>Remove a user from the selection, or assign the pages to all of them first.</span>';
    var MSG_REJECTED = '<svg viewBox="0 0 24 24" width="30" height="30" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9.5"/><path d="M12 8v5M12 16.5v.01"/></svg>' +
        '<b>That selection could not be loaded.</b>' +
        '<span>None of the chosen hotels or users is one this account may work on.<br />Reload the page and pick again.</span>';

    function token() {
        var field = root.querySelector('input[name="__RequestVerificationToken"]');
        return field ? field.value : '';
    }

    /* ---------------- toasts ---------------- */
    var toasts = document.getElementById('superActionPermsToasts');
    function toast(title, text, bad) {
        if (!toasts) return;
        var t = document.createElement('div');
        t.className = 'superactionperms-toast' + (bad ? ' superactionperms-bad' : '');
        t.setAttribute('role', 'status');
        t.innerHTML = '<svg viewBox="0 0 24 24" width="15" height="15" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="12" cy="12" r="10"/><path d="' +
            (bad ? 'M12 8v5M12 16.5v.01' : 'm8 12 3 3 5-6') + '"/></svg><span><b></b></span><button type="button" aria-label="Dismiss">&times;</button>';
        t.querySelector('b').textContent = title;
        if (text) t.querySelector('span').appendChild(document.createTextNode(text));
        t.querySelector('button').addEventListener('click', function () { t.remove(); });
        toasts.appendChild(t);
        setTimeout(function () { if (t.parentNode) t.remove(); }, 3500);
    }

    /* ---------------- the red strip ---------------- */
    var alertBox = document.getElementById('superActionPermsErr');
    var alertText = document.getElementById('superActionPermsErrText');
    function showError(message) {
        if (!alertBox) { toast('Something went wrong.', ' ' + message, true); return; }
        if (alertText) alertText.textContent = message;
        alertBox.hidden = false;
    }
    function hideError() { if (alertBox) alertBox.hidden = true; }

    Array.prototype.forEach.call(root.querySelectorAll('.superactionperms-alert button'), function (b) {
        b.addEventListener('click', function () {
            var box = b.closest('.superactionperms-alert');
            if (box) box.hidden = true;
        });
    });

    /* ---------------- the permission boxes ---------------- */
    var hasSelection = false;
    var loading = false;

    var perms = [];
    var pages = [];
    var cats = [];
    var memo = null;

    function setSaveEnabled(on) {
        ['superActionPermsSaveTop', 'superActionPermsSaveBottom'].forEach(function (id) {
            var b = document.getElementById(id);
            if (b) b.disabled = !on;
        });
    }

    /* Reads whatever the server just wrote into the cards host and remembers, for every
       box, what it arrived as - so "changed" is real and Reset has something to go back to. */
    function index() {
        var scope = cardsHost || root;
        memo = null;   /* the folded-state memory belongs to the cards that have just gone */

        perms = Array.prototype.slice.call(scope.querySelectorAll('[data-perm]'));
        pages = Array.prototype.slice.call(scope.querySelectorAll('[data-page]'));
        cats = Array.prototype.slice.call(scope.querySelectorAll('[data-cat]'));

        perms.forEach(function (p) {
            var box = p.querySelector('input');
            p._box = box;
            p._was = box ? box.checked : false;
            p._text = (p.textContent || '').trim().toLowerCase();
            p._menu = parseInt(p.getAttribute('data-menu'), 10) || 0;
            p._action = parseInt(p.getAttribute('data-action'), 10) || 0;
        });
        pages.forEach(function (pg) {
            pg._perms = Array.prototype.slice.call(pg.querySelectorAll('[data-perm]'));
            var cat = pg.closest('[data-cat]');
            /* the page name, its menu id and the category it sits in - so searching for
               "807", "payments" or "accounts" all find this block */
            pg._text = [
                (pg.querySelector('.superactionperms-page-title') || {}).textContent || '',
                (pg.querySelector('.superactionperms-menuid') || {}).textContent || '',
                (cat && cat.querySelector('.superactionperms-cat-title') || {}).textContent || ''
            ].join(' ').toLowerCase();
        });
        cats.forEach(function (c) {
            c._pages = Array.prototype.slice.call(c.querySelectorAll('[data-page]'));
            c._text = ((c.querySelector('.superactionperms-cat-title') || {}).textContent || '').toLowerCase();
        });
    }

    function paintTick(label, state) {
        if (!label) return;
        var tick = label.querySelector('.superactionperms-tick');
        if (!tick) return;
        tick.classList.toggle(TICK_ON, state === 'all');
        tick.classList.toggle(TICK_SOME, state === 'some');
    }

    /* ---------------- counts and roll-up ticks ---------------- */
    function refresh() {
        var changed = 0;
        var grandOn = 0;
        var dirty = document.getElementById('superActionPermsDirty');
        var dirtyText = document.getElementById('superActionPermsDirtyText');

        if (!hasSelection) { if (dirty) dirty.hidden = true; return; }

        pages.forEach(function (pg) {
            var visible = pg._perms.filter(function (p) { return !p.hidden; });
            var on = 0;
            visible.forEach(function (p) {
                if (!p._box) return;
                if (p._box.checked) on++;
                var isChanged = p._box.checked !== p._was;
                p.classList.toggle('superactionperms-is-changed', isChanged);
                if (isChanged) changed++;
            });
            var label = pg.querySelector('[data-page-on]');
            if (label) label.textContent = on + ' of ' + visible.length + ' on';
            grandOn += on;
        });

        cats.forEach(function (c) {
            var visible = [];
            c._pages.forEach(function (pg) {
                if (pg.hidden) return;
                pg._perms.forEach(function (p) { if (!p.hidden) visible.push(p); });
            });
            var on = visible.filter(function (p) { return p._box && p._box.checked; }).length;
            var label = c.querySelector('[data-cat-on]');
            if (label) label.textContent = on + ' of ' + visible.length + ' on';
            var all = c.querySelector('[data-cat-all]');
            if (all) {
                all.checked = visible.length > 0 && on === visible.length;
                paintTick(all.closest('.superactionperms-all'),
                    visible.length === 0 ? 'none' : on === visible.length ? 'all' : on > 0 ? 'some' : 'none');
            }
        });

        var onCount = document.getElementById('superActionPermsOnCount');
        if (onCount) onCount.textContent = grandOn;
        if (dirty) dirty.hidden = changed === 0;
        if (dirtyText) dirtyText.textContent = changed + ' changed';
    }

    /* one listener for every box, now and for every set of cards loaded later */
    root.addEventListener('change', function (e) {
        var box = e.target;
        if (!box || box.type !== 'checkbox') return;

        if (box.hasAttribute('data-cat-all')) {
            var c = box.closest('[data-cat]');
            if (c && c._pages) {
                c._pages.forEach(function (pg) {
                    if (pg.hidden) return;
                    pg._perms.forEach(function (p) { if (!p.hidden && p._box) p._box.checked = box.checked; });
                });
            }
        }
        refresh();
    });

    /* ---------------- collapse a category ---------------- */
    root.addEventListener('click', function (e) {
        if (e.target.closest('[data-stop]')) return;
        var head = e.target.closest('.superactionperms-cat-head');
        if (!head || !root.contains(head)) return;

        var c = head.closest('[data-cat]');
        if (!c) return;

        var closed = c.classList.toggle('superactionperms-is-closed');
        var caret = c.querySelector('.superactionperms-cat-caret');
        if (caret) {
            caret.setAttribute('aria-expanded', closed ? 'false' : 'true');
            caret.setAttribute('aria-label', closed ? 'Expand category' : 'Collapse category');
        }
    });

    /* ---------------- search ---------------- */
    var search = document.getElementById('superActionPermsSearch');
    var searchWrap = document.getElementById('superActionPermsFilterWrap');
    var searchClear = document.getElementById('superActionPermsSearchClear');
    var searchCount = document.getElementById('superActionPermsSearchCount');
    var noResultText = document.getElementById('superActionPermsNoResultText');
    var timer = 0;

    function applySearch() {
        var q = search ? search.value.trim().toLowerCase() : '';
        var found = 0;

        if (!hasSelection) {
            cats.forEach(function (c) { c.hidden = true; });
            root.classList.remove('superactionperms-is-noresult');
            if (searchWrap) searchWrap.classList.remove('superactionperms-has-value');
            if (searchCount) searchCount.hidden = true;
            return;
        }

        pages.forEach(function (pg) {
            var pageHit = q !== '' && pg._text.indexOf(q) !== -1;
            var any = false;
            pg._perms.forEach(function (p) {
                var ok = q === '' || pageHit || p._text.indexOf(q) !== -1;
                p.hidden = !ok;
                if (ok) { any = true; found++; }
            });
            pg.hidden = q !== '' && !any;
        });

        cats.forEach(function (c) {
            var catHit = q !== '' && c._text.indexOf(q) !== -1;
            if (catHit) {
                c._pages.forEach(function (pg) {
                    pg.hidden = false;
                    pg._perms.forEach(function (p) { if (p.hidden) { p.hidden = false; found++; } });
                });
            }
            c.hidden = q !== '' && !c._pages.some(function (pg) { return !pg.hidden; });
        });

        /* a match must never sit inside a folded category */
        if (q !== '') {
            if (!memo) memo = cats.map(function (c) { return c.classList.contains('superactionperms-is-closed'); });
            cats.forEach(function (c) { c.classList.remove('superactionperms-is-closed'); });
        } else if (memo) {
            cats.forEach(function (c, i) { c.classList.toggle('superactionperms-is-closed', !!memo[i]); });
            memo = null;
        }

        if (searchWrap) searchWrap.classList.toggle('superactionperms-has-value', !!(search && search.value));
        root.classList.toggle('superactionperms-is-noresult', q !== '' && found === 0);
        if (searchCount) {
            searchCount.hidden = q === '';
            searchCount.textContent = found + (found === 1 ? ' permission matches' : ' permissions match');
        }
        if (noResultText) {
            noResultText.textContent = q ? 'No permission matches “' + q + '”.' : 'Nothing matches your search.';
        }
        refresh();
    }

    if (search) {
        search.addEventListener('input', function () {
            if (searchWrap) searchWrap.classList.toggle('superactionperms-has-value', !!search.value);
            clearTimeout(timer);
            timer = setTimeout(applySearch, 250);
        });
        search.addEventListener('keydown', function (e) {
            if (e.key === 'Escape' && search.value) { e.stopPropagation(); search.value = ''; applySearch(); }
        });
    }
    if (searchClear && search) {
        searchClear.addEventListener('click', function () { search.value = ''; applySearch(); search.focus(); });
    }

    /* =========================================================
       the two multi-selects
       ========================================================= */
    function cssEscape(v) {
        if (window.CSS && typeof window.CSS.escape === 'function') return window.CSS.escape(v);
        return String(v).replace(/["\\\]\[]/g, '\\$&');
    }

    function buildSelect(name, placeholder, cap, onChange) {
        var ms = document.getElementById('superActionPerms' + name + 'Ms');
        var field = document.getElementById('superActionPerms' + name + 'MsField');
        var input = document.getElementById('superActionPerms' + name + 'MsInput');
        var pop = document.getElementById('superActionPerms' + name + 'MsPop');
        var none = document.getElementById('superActionPerms' + name + 'MsNone');
        if (!ms || !field || !input || !pop) return null;

        var api = {};
        var options = [];
        var capped = false;

        function indexOptions() {
            options = Array.prototype.slice.call(pop.querySelectorAll('.superactionperms-ms-opt'));
            options.forEach(function (o) {
                o._text = (o.textContent || '').trim().toLowerCase();
                var spans = o.querySelectorAll('span');
                /* the first span is the tick, the label is the last one */
                o._label = spans.length ? (spans[spans.length - 1].textContent || '').trim() : o.getAttribute('data-value');
                o._system = o.classList.contains('superactionperms-is-system');
                if (!o._bound) {
                    o._bound = true;
                    o.addEventListener('click', function () {
                        api.set(o.getAttribute('data-value'), !o.classList.contains('superactionperms-is-on'));
                        input.value = '';
                        filter();
                        closePop();      /* close straight after a pick */
                    });
                }
            });
        }

        function filter() {
            var q = input.value.trim().toLowerCase();
            var any = false;
            options.forEach(function (o) {
                var ok = q === '' || o._text.indexOf(q) !== -1;
                o.hidden = !ok;
                if (ok) any = true;
            });
            if (none) none.hidden = any;
        }

        function openPop() {
            if (ms.classList.contains('superactionperms-is-off')) return;
            pop.hidden = false; ms.classList.add('superactionperms-is-open');
            input.setAttribute('aria-expanded', 'true');
        }
        function closePop() {
            pop.hidden = true; ms.classList.remove('superactionperms-is-open');
            input.setAttribute('aria-expanded', 'false');
        }

        api.chosen = function () {
            return Array.prototype.slice.call(field.querySelectorAll('.superactionperms-chip'))
                .map(function (c) { return c.getAttribute('data-value'); });
        };

        function addChip(value, text, system) {
            var chip = document.createElement('span');
            chip.className = 'superactionperms-chip' + (system ? ' superactionperms-is-system' : '');
            chip.setAttribute('data-value', value);
            chip.innerHTML = '<span></span><button type="button" aria-label="Remove">&times;</button>';
            chip.querySelector('span').textContent = text;
            chip.querySelector('button').addEventListener('click', function (e) {
                e.stopPropagation();
                api.set(value, false);
            });
            field.insertBefore(chip, input);
        }

        api.set = function (value, on, quiet) {
            var existing = field.querySelector('.superactionperms-chip[data-value="' + cssEscape(value) + '"]');

            if (on && !existing && api.chosen().length >= cap) {
                /* only once, not once per option when Select all runs past the cap */
                if (!quiet) {
                    toast('That is as many as one save can carry.', ' The limit is ' + cap + '.', true);
                    onChange();
                }
                capped = true;
                return;
            }

            var opt = options.filter(function (o) { return o.getAttribute('data-value') === value; })[0];
            if (opt) {
                opt.classList.toggle('superactionperms-is-on', on);
                opt.setAttribute('aria-selected', on ? 'true' : 'false');
                paintTick(opt, on ? 'all' : 'none');
            }
            if (on && !existing && opt) addChip(value, opt._label || value, opt._system);
            if (!on && existing) existing.remove();

            input.placeholder = api.chosen().length === 0 ? placeholder : '';
            if (!quiet) onChange();
        };

        api.setAll = function (on) {
            capped = false;
            options.forEach(function (o, i) { api.set(o.getAttribute('data-value'), on, i < options.length - 1); });
            if (capped) toast('That is as many as one save can carry.', ' The limit is ' + cap + '.', true);
            if (options.length === 0 || capped) onChange();
        };

        api.replaceOptions = function (list) {
            api.setAll(false);
            Array.prototype.forEach.call(pop.querySelectorAll('.superactionperms-ms-opt'), function (o) { o.remove(); });
            list.forEach(function (item) {
                var d = document.createElement('div');
                d.className = 'superactionperms-ms-opt';
                d.setAttribute('data-value', item.value);
                d.setAttribute('role', 'option');
                d.setAttribute('aria-selected', 'false');
                d.innerHTML = '<span class="superactionperms-tick"><svg viewBox="0 0 24 24" width="11" height="11" fill="none" stroke="currentColor" stroke-width="3.4" stroke-linecap="round" stroke-linejoin="round"><path d="m5 12 5 5 9-10"/></svg></span><span></span>';
                /* textContent, never innerHTML - the name comes from the database */
                d.querySelectorAll('span')[1].textContent = item.text;
                if (none) pop.insertBefore(d, none); else pop.appendChild(d);
            });
            indexOptions();
            filter();
        };

        api.enable = function (on) {
            ms.classList.toggle('superactionperms-is-off', !on);
            var a = document.getElementById('superActionPerms' + name + 'SelectAll');
            var c = document.getElementById('superActionPerms' + name + 'Clear');
            if (a) a.disabled = !on;
            if (c) c.disabled = !on;
            if (!on) closePop();
        };

        field.addEventListener('click', function () { openPop(); input.focus(); });
        input.addEventListener('input', function () { openPop(); filter(); });
        input.addEventListener('keydown', function (e) {
            if (e.key === 'Escape') closePop();
            if (e.key === 'Backspace' && input.value === '') {
                var all = api.chosen();
                if (all.length) api.set(all[all.length - 1], false);
            }
        });
        document.addEventListener('click', function (e) { if (!ms.contains(e.target)) closePop(); });

        var btnAll = document.getElementById('superActionPerms' + name + 'SelectAll');
        var btnClear = document.getElementById('superActionPerms' + name + 'Clear');
        if (btnAll) btnAll.addEventListener('click', function () { api.setAll(true); });
        if (btnClear) btnClear.addEventListener('click', function () { api.setAll(false); });

        indexOptions();
        return api;
    }

    var hotelsSel = buildSelect('Hotels', 'Select hotel(s)', MAX_HOTELS, hotelsChanged);
    var usersSel = buildSelect('Users', 'Select user(s)', MAX_USERS, usersChanged);
    if (!hotelsSel || !usersSel) return;

    function showEmpty(html) { if (emptyCard) { emptyCard.innerHTML = html; emptyCard.hidden = false; } }

    function counts() {
        var h = hotelsSel.chosen().length, u = usersSel.chosen().length;
        var hc = document.getElementById('superActionPermsHotelCount');
        var hw = document.getElementById('superActionPermsHotelWord');
        var uc = document.getElementById('superActionPermsUserCount');
        var uw = document.getElementById('superActionPermsUserWord');
        if (hc) hc.textContent = h;
        if (hw) hw.textContent = h === 1 ? 'hotel' : 'hotels';
        if (uc) uc.textContent = u;
        if (uw) uw.textContent = u === 1 ? 'user' : 'users';
    }

    function clearCards() {
        hasSelection = false;
        if (cardsHost) cardsHost.innerHTML = '';
        index();
        var foot = document.getElementById('superActionPermsBarFoot');
        var bar = document.getElementById('superActionPermsSaveBar');
        if (foot) foot.hidden = true;
        if (bar) bar.hidden = true;
        setSaveEnabled(false);
        if (search) { search.value = ''; search.disabled = true; }
        root.classList.remove('superactionperms-is-loading');
        applySearch();
    }

    function post(url, build) {
        var body = new FormData();
        body.append('__RequestVerificationToken', token());
        build(body);
        return fetch(url, {
            method: 'POST',
            body: body,
            credentials: 'same-origin',
            cache: 'no-store',
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        });
    }

    function fail(response, fallback) {
        if (response.status === 401 || response.status === 403) {
            return Promise.reject(new Error('Your session has ended. Sign in again, then reload this page.'));
        }
        return response.text().then(function (body) {
            throw new Error((body || '').trim() || fallback);
        });
    }

    /* ---------------- hotels -> users ---------------- */
    var userRequest = 0;
    var hotelTimer = 0;

    function hotelsChanged() {
        counts();
        clearTimeout(hotelTimer);
        hotelTimer = setTimeout(function () {
            var picked = hotelsSel.chosen();
            var mine = ++userRequest;

            /* a cards fetch for the OLD hotels must not land after this */
            cardRequest++;
            if (inFlight) { inFlight.abort(); inFlight = null; }
            loading = false;

            if (picked.length === 0) {
                usersSel.replaceOptions([]);
                usersSel.enable(false);
                clearCards();
                showEmpty(MSG_HOTELS);
                counts();
                hideError();
                return;
            }

            post(USERS_URL, function (b) { picked.forEach(function (k) { b.append('hotels', k); }); })
                .then(function (r) {
                    if (!r.ok) return fail(r, 'The user list could not be loaded. Please try again.');
                    return r.json();
                })
                .then(function (list) {
                    if (mine !== userRequest) return;      /* a newer hotel selection won */
                    usersSel.replaceOptions(Array.isArray(list) ? list : []);
                    usersSel.enable(true);
                    clearCards();
                    showEmpty(MSG_USERS);
                    counts();
                    hideError();
                })
                .catch(function (error) {
                    if (mine !== userRequest) return;
                    usersSel.replaceOptions([]);
                    usersSel.enable(false);
                    clearCards();
                    showEmpty(MSG_HOTELS);
                    counts();
                    showError(error && error.message ? error.message
                        : 'The user list could not be loaded. Please try again.');
                });
        }, 60);
    }

    /* ---------------- users -> cards ---------------- */
    var cardRequest = 0;
    var userTimer = 0;
    var inFlight = null;

    function usersChanged() {
        counts();
        clearTimeout(userTimer);
        userTimer = setTimeout(load, 60);
    }

    function load() {
        var hotels = hotelsSel.chosen();
        var users = usersSel.chosen();
        var foot = document.getElementById('superActionPermsBarFoot');
        var bar = document.getElementById('superActionPermsSaveBar');
        var status = document.getElementById('superActionPermsStatus');

        if (inFlight) { inFlight.abort(); inFlight = null; }

        if (users.length === 0) {
            cardRequest++;
            loading = false;
            clearCards();
            showEmpty(hotels.length === 0 ? MSG_HOTELS : MSG_USERS);
            /* The strip is NOT cleared here. Emptying the user list calls this, so a
               hideError() would wipe the message the hotel load just put on screen. It is
               cleared where it should be: when a new fetch starts, and when one succeeds. */
            return;
        }

        if (emptyCard) emptyCard.hidden = true;
        root.classList.add('superactionperms-is-loading');
        loading = true;
        setSaveEnabled(false);
        hideError();

        var mine = ++cardRequest;
        var controller = ('AbortController' in window) ? new AbortController() : null;
        inFlight = controller;

        var body = new FormData();
        body.append('__RequestVerificationToken', token());
        hotels.forEach(function (k) { body.append('hotels', k); });
        users.forEach(function (k) { body.append('users', k); });

        fetch(CARDS_URL, {
            method: 'POST',
            body: body,
            credentials: 'same-origin',
            cache: 'no-store',
            headers: { 'X-Requested-With': 'XMLHttpRequest' },
            signal: controller ? controller.signal : undefined
        })
            .then(function (r) {
                if (!r.ok) return fail(r, 'The permissions could not be loaded. Please try again.');
                return r.text();
            })
            .then(function (html) {
                if (mine !== cardRequest) return;
                inFlight = null;
                loading = false;
                root.classList.remove('superactionperms-is-loading');

                if (cardsHost) cardsHost.innerHTML = html;
                index();

                var wrap = cardsHost ? cardsHost.querySelector('.superactionperms-cards') : null;
                var accepted = wrap ? (wrap.getAttribute('data-users') || '0') : '0';

                if (cats.length === 0) {
                    hasSelection = false;
                    if (foot) foot.hidden = true;
                    if (bar) bar.hidden = true;
                    setSaveEnabled(false);
                    if (search) { search.value = ''; search.disabled = true; }
                    showEmpty(accepted === '0' ? MSG_REJECTED : MSG_NONE);
                    if (status) {
                        status.className = 'superactionperms-badge superactionperms-off';
                        status.innerHTML = '<i></i>No common pages / permissions found';
                    }
                    applySearch();
                    return;
                }

                if (emptyCard) emptyCard.hidden = true;
                hasSelection = true;

                var pageEl = document.getElementById('superActionPermsPageCount');
                var permEl = document.getElementById('superActionPermsPermCount');
                if (pageEl) pageEl.textContent = wrap ? (wrap.getAttribute('data-pages') || '0') : '0';
                if (permEl) permEl.textContent = wrap ? (wrap.getAttribute('data-perms') || '0') : '0';

                if (foot) foot.hidden = false;
                if (bar) bar.hidden = false;
                setSaveEnabled(true);
                if (search) search.disabled = false;
                if (status) {
                    status.className = 'superactionperms-badge superactionperms-ok';
                    status.innerHTML = '<i></i>Permissions loaded successfully';
                }

                applySearch();
            })
            .catch(function (error) {
                if (error && error.name === 'AbortError') return;
                if (mine !== cardRequest) return;
                inFlight = null;
                loading = false;
                root.classList.remove('superactionperms-is-loading');
                clearCards();
                showEmpty(MSG_USERS);
                showError(error && error.message ? error.message
                    : 'The permissions could not be loaded. Please try again.');
                if (status) {
                    status.className = 'superactionperms-badge superactionperms-off';
                    status.innerHTML = '<i></i>Permissions could not be loaded';
                }
                applySearch();
            });
    }

    /* ---------------- save ---------------- */
    var saving = false;

    function save() {
        if (saving) return;
        if (loading) { toast('Still loading.', ' The permissions are still loading.', true); return; }
        if (!hasSelection || perms.length === 0) {
            toast('Nothing to save.', ' Select hotels and users first.', true);
            return;
        }

        var changed = perms.filter(function (p) { return p._box && p._box.checked !== p._was; });
        if (changed.length === 0) { toast('Nothing to save.', ' No permission was changed.', true); return; }

        /* one entry per (page, action) - the server counts them that way, so sending a
           duplicate would make the two counts disagree and trigger a pointless reload */
        var seenPair = {};
        var pairs = [];
        perms.forEach(function (p) {
            var key = p._menu + ':' + p._action;
            if (seenPair[key]) return;
            seenPair[key] = 1;
            pairs.push({ menuId: p._menu, actionId: p._action, allowed: !!(p._box && p._box.checked) });
        });

        var payload = {
            hotels: hotelsSel.chosen(),
            users: usersSel.chosen(),
            permissions: pairs
        };

        setSaveEnabled(false);
        saving = true;
        hideError();

        post(SAVE_URL, function (b) { b.append('payload', JSON.stringify(payload)); })
            .then(function (r) {
                if (!r.ok) return fail(r, 'The permissions could not be saved. Please try again.');
                return r.json();
            })
            .then(function (result) {
                saving = false;
                setSaveEnabled(true);

                if (!result || !result.ok) {
                    var message = (result && result.message) ? result.message
                        : 'The permissions could not be saved. Please try again.';
                    showError(message);
                    toast('Not saved.', ' ' + message, true);
                    return;
                }

                /* what is on screen is now what is stored, so that is the new baseline */
                perms.forEach(function (p) { if (p._box) p._was = p._box.checked; });
                refresh();
                toast('Permissions saved.', ' Applied to ' + (result.userCount || payload.users.length) + ' user(s).');

                /* If the server wrote fewer pairs than were sent, something changed in the
                   database since the cards were drawn - reload them so what is on screen
                   is what is really stored. */
                if (typeof result.permissionCount === 'number' &&
                    result.permissionCount !== pairs.length) {
                    toast('Some pages changed meanwhile.', ' The permissions were reloaded.', true);
                    load();
                }
            })
            .catch(function (error) {
                saving = false;
                setSaveEnabled(true);
                var message = error && error.message ? error.message
                    : 'The permissions could not be saved. Please try again.';
                showError(message);
                toast('Not saved.', ' ' + message, true);
            });
    }

    ['superActionPermsSaveTop', 'superActionPermsSaveBottom'].forEach(function (id) {
        var b = document.getElementById(id);
        if (b) b.addEventListener('click', save);
    });

    var reset = document.getElementById('superActionPermsReset');
    if (reset) {
        reset.addEventListener('click', function () {
            perms.forEach(function (p) { if (p._box) p._box.checked = p._was; });
            refresh();
            toast('Changes reset.');
        });
    }

    /* nothing is selected on first paint, so the page opens on the first empty card */
    usersSel.enable(false);
    showEmpty(MSG_HOTELS);
    counts();
    index();
    applySearch();
})();
