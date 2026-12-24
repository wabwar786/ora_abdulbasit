/* =========================================================
   Assign Hotel Action Permissions - page script. No libraries.

   Same behaviour as the approved design: the page opens empty, picking a hotel loads the
   pages those hotels have in common, and the categories, counts, status badge and save bar
   appear underneath. What is different from the design preview is only where the cards come
   from - they are rendered by the server (POST .../Cards) instead of being in the page, so
   changing the hotel selection no longer reloads the whole page the way the legacy postback
   did. Saving is one POST with the antiforgery token.
   ========================================================= */
(function () {
    'use strict';

    var root = document.getElementById('assignHotelPermsRoot');
    if (!root) return;

    var TICK_ON = 'assignhotelperms-is-on';
    var TICK_SOME = 'assignhotelperms-is-some';

    var CARDS_URL = root.getAttribute('data-cards-url') || '';
    var SAVE_URL = root.getAttribute('data-save-url') || '';
    var MAX_HOTELS = parseInt(root.getAttribute('data-max-hotels'), 10) || 1000;

    var cardsHost = document.getElementById('assignHotelPermsCards');
    var emptyCard = document.getElementById('assignHotelPermsEmpty');
    var emptyDefault = emptyCard ? emptyCard.innerHTML : '';

    function token() {
        var field = root.querySelector('input[name="__RequestVerificationToken"]');
        return field ? field.value : '';
    }

    /* ---------------- toasts ---------------- */
    var toasts = document.getElementById('assignHotelPermsToasts');
    function toast(title, text, bad) {
        if (!toasts) return;
        var t = document.createElement('div');
        t.className = 'assignhotelperms-toast' + (bad ? ' assignhotelperms-bad' : '');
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
    var alertBox = document.getElementById('assignHotelPermsErr');
    var alertText = document.getElementById('assignHotelPermsErrText');
    function showError(message) {
        if (!alertBox) { toast('Something went wrong.', ' ' + message, true); return; }
        if (alertText) alertText.textContent = message;
        alertBox.hidden = false;
    }
    function hideError() { if (alertBox) alertBox.hidden = true; }

    Array.prototype.forEach.call(root.querySelectorAll('.assignhotelperms-alert button'), function (b) {
        b.addEventListener('click', function () {
            var box = b.closest('.assignhotelperms-alert');
            if (box) box.hidden = true;
        });
    });

    /* ---------------- the permission boxes ---------------- */
    /* true once a hotel is picked and its common pages are on screen */
    var hasSelection = false;

    var perms = [];
    var pages = [];
    var cats = [];

    /* true from the moment a load starts until the new cards are indexed */
    var loading = false;

    function setSaveEnabled(on) {
        ['assignHotelPermsSaveTop', 'assignHotelPermsSaveBottom'].forEach(function (id) {
            var b = document.getElementById(id);
            if (b) b.disabled = !on;
        });
    }

    /* Reads whatever the server just wrote into the cards host and remembers, for every
       box, what it arrived as - so "changed" is real and Reset has something to go back to. */
    function index() {
        var scope = cardsHost || root;

        /* the folded-state memory belongs to the cards that have just gone */
        memo = null;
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
            pg._text = ((pg.querySelector('.assignhotelperms-page-title') || {}).textContent || '') + ' ' +
                       ((pg.querySelector('.assignhotelperms-page-sub') || {}).textContent || '');
            pg._text = pg._text.toLowerCase();
        });
        cats.forEach(function (c) {
            c._pages = Array.prototype.slice.call(c.querySelectorAll('[data-page]'));
            c._text = ((c.querySelector('.assignhotelperms-cat-title') || {}).textContent || '').toLowerCase();
        });
    }

    function paintTick(label, state) {
        if (!label) return;
        var tick = label.querySelector('.assignhotelperms-tick');
        if (!tick) return;
        tick.classList.toggle(TICK_ON, state === 'all');
        tick.classList.toggle(TICK_SOME, state === 'some');
    }

    /* ---------------- counts and roll-up ticks ---------------- */
    function refresh() {
        var changed = 0;
        var grandOn = 0;
        var dirty = document.getElementById('assignHotelPermsDirty');
        var dirtyText = document.getElementById('assignHotelPermsDirtyText');

        if (!hasSelection) {
            if (dirty) dirty.hidden = true;
            return;
        }

        pages.forEach(function (pg) {
            var visible = pg._perms.filter(function (p) { return !p.hidden; });
            var on = 0;
            visible.forEach(function (p) {
                if (!p._box) return;
                if (p._box.checked) on++;
                var isChanged = p._box.checked !== p._was;
                p.classList.toggle('assignhotelperms-is-changed', isChanged);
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
                paintTick(all.closest('.assignhotelperms-all'),
                    visible.length === 0 ? 'none' : on === visible.length ? 'all' : on > 0 ? 'some' : 'none');
            }
        });

        var onCount = document.getElementById('assignHotelPermsOnCount');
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
        var head = e.target.closest('.assignhotelperms-cat-head');
        if (!head || !root.contains(head)) return;

        var c = head.closest('[data-cat]');
        if (!c) return;

        var closed = c.classList.toggle('assignhotelperms-is-closed');
        var caret = c.querySelector('.assignhotelperms-cat-caret');
        if (caret) {
            caret.setAttribute('aria-expanded', closed ? 'false' : 'true');
            caret.setAttribute('aria-label', closed ? 'Expand category' : 'Collapse category');
        }
    });

    /* ---------------- search ---------------- */
    var search = document.getElementById('assignHotelPermsSearch');
    var searchWrap = document.getElementById('assignHotelPermsFilterWrap');
    var searchClear = document.getElementById('assignHotelPermsSearchClear');
    var searchCount = document.getElementById('assignHotelPermsSearchCount');
    var noResultText = document.getElementById('assignHotelPermsNoResultText');
    var timer = 0;
    var memo = null;

    function applySearch() {
        var q = search ? search.value.trim().toLowerCase() : '';
        var found = 0;

        /* no hotel picked: the page is only the header and the hotels bar */
        if (!hasSelection) {
            cats.forEach(function (c) { c.hidden = true; });
            root.classList.remove('assignhotelperms-is-noresult');
            if (searchWrap) searchWrap.classList.remove('assignhotelperms-has-value');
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
            if (!memo) memo = cats.map(function (c) { return c.classList.contains('assignhotelperms-is-closed'); });
            cats.forEach(function (c) { c.classList.remove('assignhotelperms-is-closed'); });
        } else if (memo) {
            cats.forEach(function (c, i) { c.classList.toggle('assignhotelperms-is-closed', !!memo[i]); });
            memo = null;
        }

        if (searchWrap) searchWrap.classList.toggle('assignhotelperms-has-value', !!(search && search.value));
        root.classList.toggle('assignhotelperms-is-noresult', q !== '' && found === 0);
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
            if (searchWrap) searchWrap.classList.toggle('assignhotelperms-has-value', !!search.value);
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

    /* ---------------- hotel multi-select ---------------- */
    var ms = document.getElementById('assignHotelPermsMs');
    var msField = document.getElementById('assignHotelPermsMsField');
    var msInput = document.getElementById('assignHotelPermsMsInput');
    var msPop = document.getElementById('assignHotelPermsMsPop');
    var msNone = document.getElementById('assignHotelPermsMsNone');
    var hotelCount = document.getElementById('assignHotelPermsHotelCount');

    var chosenKeys = [];

    if (ms && msField && msInput && msPop) {
        var options = Array.prototype.slice.call(msPop.querySelectorAll('.assignhotelperms-ms-opt'));
        options.forEach(function (o) {
            o._text = (o.textContent || '').trim().toLowerCase();
            /* the first span is the tick, the label is the last one */
            var spans = o.querySelectorAll('span');
            o._label = spans.length ? (spans[spans.length - 1].textContent || '').trim() : o.getAttribute('data-value');
        });

        function chosen() {
            return Array.prototype.slice.call(msField.querySelectorAll('.assignhotelperms-chip'))
                .map(function (c) { return c.getAttribute('data-value'); });
        }
        function countHotels() {
            var n = chosen().length;
            if (hotelCount) hotelCount.textContent = n;
            var word = document.getElementById('assignHotelPermsHotelWord');
            if (word) word.textContent = n === 1 ? 'hotel' : 'hotels';
            msInput.placeholder = n === 0 ? 'Select hotel(s)' : '';
            return n;
        }
        function addChip(value, text) {
            var chip = document.createElement('span');
            chip.className = 'assignhotelperms-chip';
            chip.setAttribute('data-value', value);
            chip.innerHTML = '<span></span><button type="button" aria-label="Remove">&times;</button>';
            chip.querySelector('span').textContent = text;
            chip.querySelector('button').addEventListener('click', function (e) {
                e.stopPropagation();
                setOption(value, false);
            });
            msField.insertBefore(chip, msInput);
        }
        function setOption(value, on, quiet) {
            var opt = options.filter(function (o) { return o.getAttribute('data-value') === value; })[0];
            if (on && chosen().length >= MAX_HOTELS &&
                !msField.querySelector('.assignhotelperms-chip[data-value="' + cssEscape(value) + '"]')) {
                toast('That is as many hotels as one save can carry.',
                      ' The limit is ' + MAX_HOTELS + '.', true);
                countHotels();
                if (!quiet) hotelsChanged();
                return;
            }
            if (opt) {
                opt.classList.toggle('assignhotelperms-is-on', on);
                opt.setAttribute('aria-selected', on ? 'true' : 'false');
                paintTick(opt, on ? 'all' : 'none');
            }
            var chip = msField.querySelector('.assignhotelperms-chip[data-value="' + cssEscape(value) + '"]');
            if (on && !chip && opt) addChip(value, opt._label || value);
            if (!on && chip) chip.remove();
            countHotels();
            if (!quiet) hotelsChanged();
        }

        /* hotel ids come from the database, so the attribute selector above is escaped */
        function cssEscape(value) {
            if (window.CSS && typeof window.CSS.escape === 'function') return window.CSS.escape(value);
            return String(value).replace(/["\\\]\[]/g, '\\$&');
        }

        function openPop() { msPop.hidden = false; ms.classList.add('assignhotelperms-is-open'); msInput.setAttribute('aria-expanded', 'true'); }
        function closePop() { msPop.hidden = true; ms.classList.remove('assignhotelperms-is-open'); msInput.setAttribute('aria-expanded', 'false'); }

        msField.addEventListener('click', function () { openPop(); msInput.focus(); });
        options.forEach(function (o) {
            o.addEventListener('click', function () {
                setOption(o.getAttribute('data-value'), !o.classList.contains('assignhotelperms-is-on'));
                msInput.value = '';
                filterOptions();
                /* close straight after a pick - reopen the field to add another hotel */
                closePop();
            });
        });
        function filterOptions() {
            var q = msInput.value.trim().toLowerCase();
            var any = false;
            options.forEach(function (o) {
                var ok = q === '' || o._text.indexOf(q) !== -1;
                o.hidden = !ok;
                if (ok) any = true;
            });
            if (msNone) msNone.hidden = any;
        }
        msInput.addEventListener('input', function () { openPop(); filterOptions(); });
        msInput.addEventListener('keydown', function (e) {
            if (e.key === 'Escape') { closePop(); }
            if (e.key === 'Backspace' && msInput.value === '') {
                var all = chosen();
                if (all.length) setOption(all[all.length - 1], false);
            }
        });
        document.addEventListener('click', function (e) { if (!ms.contains(e.target)) closePop(); });

        var btnAll = document.getElementById('assignHotelPermsSelectAllHotels');
        var btnClear = document.getElementById('assignHotelPermsClearHotels');
        if (btnAll) btnAll.addEventListener('click', function () {
            /* one load for the whole batch, not one per hotel */
            options.forEach(function (o, i) {
                setOption(o.getAttribute('data-value'), true, i < options.length - 1);
            });
            if (options.length === 0) return;
            var taken = chosen().length;
            if (taken < options.length) toast(taken + ' of ' + options.length + ' hotels selected.');
            else toast('All hotels selected.');
        });
        if (btnClear) btnClear.addEventListener('click', function () {
            options.forEach(function (o, i) {
                setOption(o.getAttribute('data-value'), false, i < options.length - 1);
            });
            if (options.length === 0) hotelsChanged();
        });

        /* ---------------- loading the cards ---------------- */
        var loadTimer = 0;
        var inFlight = null;
        var requestNo = 0;

        function showEmpty(html) {
            if (!emptyCard) return;
            emptyCard.innerHTML = html;
            emptyCard.hidden = false;
        }

        function clearCards() {
            if (cardsHost) cardsHost.innerHTML = '';
            index();
        }

        function hotelsChanged() {
            clearTimeout(loadTimer);
            loadTimer = setTimeout(load, 60);
        }

        function load() {
            var keys = chosen();
            chosenKeys = keys;

            var foot = document.getElementById('assignHotelPermsBarFoot');
            var saveBar = document.getElementById('assignHotelPermsSaveBar');
            var status = document.getElementById('assignHotelPermsStatus');

            if (inFlight) { inFlight.abort(); inFlight = null; }

            if (keys.length === 0) {
                requestNo++;
                loading = false;
                hasSelection = false;
                root.classList.remove('assignhotelperms-is-loading');
                clearCards();
                showEmpty(emptyDefault);
                if (foot) foot.hidden = true;
                if (saveBar) saveBar.hidden = true;
                setSaveEnabled(false);
                if (search) { search.value = ''; search.disabled = true; }
                hideError();
                applySearch();
                return;
            }

            if (emptyCard) emptyCard.hidden = true;
            root.classList.add('assignhotelperms-is-loading');
            /* nothing may be saved while the boxes on screen belong to the old selection */
            loading = true;
            setSaveEnabled(false);
            hideError();

            var mine = ++requestNo;
            var body = new FormData();
            body.append('__RequestVerificationToken', token());
            keys.forEach(function (k) { body.append('hotels', k); });

            var controller = ('AbortController' in window) ? new AbortController() : null;
            inFlight = controller;

            fetch(CARDS_URL, {
                method: 'POST',
                body: body,
                credentials: 'same-origin',
                cache: 'no-store',
                headers: { 'X-Requested-With': 'XMLHttpRequest' },
                signal: controller ? controller.signal : undefined
            })
                .then(function (response) {
                    if (response.status === 401 || response.status === 403) {
                        throw new Error('Your session has ended. Sign in again, then reload this page.');
                    }
                    if (!response.ok) {
                        /* the server's own sentence, which carries the real cause when the
                           app is running locally */
                        return response.text().then(function (body) {
                            throw new Error((body || '').trim() ||
                                'The permissions could not be loaded. Please try again.');
                        });
                    }
                    return response.text();
                })
                .then(function (html) {
                    if (mine !== requestNo) return;          /* a newer selection won */
                    inFlight = null;
                    loading = false;
                    root.classList.remove('assignhotelperms-is-loading');

                    if (cardsHost) cardsHost.innerHTML = html;
                    index();

                    if (cats.length === 0) {
                        var wrap0 = cardsHost ? cardsHost.querySelector('.assignhotelperms-cards') : null;
                        var accepted = wrap0 ? (wrap0.getAttribute('data-hotels') || '0') : '0';
                        hasSelection = false;
                        if (foot) foot.hidden = true;
                        if (saveBar) saveBar.hidden = true;
                        setSaveEnabled(false);
                        if (search) { search.value = ''; search.disabled = true; }
                        if (accepted === '0') {
                            showEmpty('<svg viewBox="0 0 24 24" width="30" height="30" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9.5"/><path d="M12 8v5M12 16.5v.01"/></svg>' +
                                '<b>That selection could not be loaded.</b>' +
                                '<span>None of the chosen hotels is one this account may work on.<br />Reload the page and pick a hotel from the list.</span>');
                        } else {
                            showEmpty('<svg viewBox="0 0 24 24" width="30" height="30" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9.5"/><path d="M8.5 12h7"/></svg>' +
                                '<b>These hotels have no pages in common.</b>' +
                                '<span>Only the pages every selected hotel has are shown here.<br />Remove a hotel from the selection, or assign the pages to all of them first.</span>');
                        }
                        applySearch();
                        return;
                    }

                    if (emptyCard) emptyCard.hidden = true;
                    hasSelection = true;

                    var wrap = cardsHost ? cardsHost.querySelector('.assignhotelperms-cards') : null;
                    var pageTotal = wrap ? (wrap.getAttribute('data-pages') || '0') : '0';
                    var permTotal = wrap ? (wrap.getAttribute('data-perms') || '0') : '0';
                    var pageEl = document.getElementById('assignHotelPermsPageCount');
                    var permEl = document.getElementById('assignHotelPermsPermCount');
                    if (pageEl) pageEl.textContent = pageTotal;
                    if (permEl) permEl.textContent = permTotal;

                    if (foot) foot.hidden = false;
                    if (saveBar) saveBar.hidden = false;
                    setSaveEnabled(true);
                    if (search) search.disabled = false;
                    if (status) {
                        status.className = 'assignhotelperms-badge assignhotelperms-ok';
                        status.innerHTML = '<i></i>Permissions loaded successfully';
                    }

                    applySearch();
                })
                .catch(function (error) {
                    if (error && error.name === 'AbortError') return;
                    if (mine !== requestNo) return;
                    inFlight = null;
                    loading = false;
                    root.classList.remove('assignhotelperms-is-loading');
                    hasSelection = false;
                    clearCards();
                    if (foot) foot.hidden = true;
                    if (saveBar) saveBar.hidden = true;
                    setSaveEnabled(false);
                    if (search) { search.value = ''; search.disabled = true; }
                    showEmpty(emptyDefault);
                    showError(error && error.message ? error.message : 'The permissions could not be loaded. Please try again.');
                    if (status) {
                        status.className = 'assignhotelperms-badge assignhotelperms-off';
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
                toast('Nothing to save.', ' Select a hotel first.', true);
                return;
            }

            var changed = perms.filter(function (p) { return p._box && p._box.checked !== p._was; });
            if (changed.length === 0) { toast('Nothing to save.', ' No permission was changed.', true); return; }

            var payload = {
                hotels: chosenKeys.slice(0),
                permissions: perms.map(function (p) {
                    return { menuId: p._menu, actionId: p._action, allowed: !!(p._box && p._box.checked) };
                })
            };

            setSaveEnabled(false);
            saving = true;
            hideError();

            var body = new FormData();
            body.append('__RequestVerificationToken', token());
            body.append('payload', JSON.stringify(payload));

            fetch(SAVE_URL, {
                method: 'POST',
                body: body,
                credentials: 'same-origin',
                cache: 'no-store',
                headers: { 'X-Requested-With': 'XMLHttpRequest' }
            })
                .then(function (response) {
                    if (response.status === 401 || response.status === 403) {
                        throw new Error('Your session has ended. Sign in again, then save once more.');
                    }
                    if (!response.ok) throw new Error('The permissions could not be saved. Please try again.');
                    return response.json();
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
                    toast('Hotel permissions saved.', ' Applied to every user of the selected hotel(s).');

                    /* If the server wrote fewer rows than were sent, something changed in
                       the database since the cards were drawn - reload them so what is on
                       screen is what is really stored. */
                    if (typeof result.permissionCount === 'number' &&
                        result.permissionCount !== payload.permissions.length) {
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

        ['assignHotelPermsSaveTop', 'assignHotelPermsSaveBottom'].forEach(function (id) {
            var b = document.getElementById(id);
            if (b) b.addEventListener('click', save);
        });

        var reset = document.getElementById('assignHotelPermsReset');
        if (reset) {
            reset.addEventListener('click', function () {
                perms.forEach(function (p) { if (p._box) p._box.checked = p._was; });
                refresh();
                toast('Changes reset.');
            });
        }

        /* nothing is selected on first paint, so the page opens on the empty card */
        countHotels();
        index();
        load();
    }
})();
