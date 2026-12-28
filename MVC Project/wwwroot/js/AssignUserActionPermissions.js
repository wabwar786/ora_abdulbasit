/* =========================================================================
   Assign User Action Permissions - page script.

   Everything here is scoped to [data-root]; nothing is attached to window and
   no global name is created, so this file cannot collide with another module's
   script when both are loaded by the same layout.

   Every piece of text that comes from the database is put on the page with
   textContent or by Razor. innerHTML is used in exactly one place - the card
   HTML the server itself rendered and encoded - and nowhere else.
   ========================================================================= */
(function () {
    'use strict';

    var root = document.querySelector('[data-root].assignuserperms-root');
    if (!root) return;

    var CARDS_URL = root.getAttribute('data-cards-url') || '';
    var SAVE_URL = root.getAttribute('data-save-url') || '';
    var MAX_USERS = parseInt(root.getAttribute('data-max-users'), 10) || 500;

    var cards = root.querySelector('[data-cards]');
    var filter = root.querySelector('[data-filter]');
    var filterWrap = root.querySelector('[data-filterwrap]');
    var toasts = document.querySelector('[data-toasts]');

    var selected = [];      // "userId|empId"
    var view = 'all';       // all | on | off | changed
    var busy = false;
    var loadSeq = 0;        // so a slow reply for an old selection is ignored

    // ------------------------------------------------------------- helpers
    function each(list, fn) { Array.prototype.forEach.call(list, fn); }

    function token() {
        var input = root.querySelector('[data-token] input[name="__RequestVerificationToken"]');
        return input ? input.value : '';
    }

    function svg(markup) {
        // The markup is this file's own constant text, never anything from the
        // database, so building the icon this way introduces nothing untrusted.
        var holder = document.createElement('span');
        holder.innerHTML = markup;
        return holder.firstChild;
    }

    var ICON_TICK = '<svg viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="3" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m20 6-11 11-5-5"/></svg>';
    var ICON_WARN = '<svg viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" aria-hidden="true"><path d="M12 9v4M12 17h.01"/><path d="M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0Z"/></svg>';

    // ------------------------------------------------------------- toast
    function toast(ok, title, text) {
        if (!toasts) return;

        var box = document.createElement('div');
        box.className = 'assignuserperms-toast' + (ok ? '' : ' assignuserperms-bad');
        box.appendChild(svg(ok ? ICON_TICK : ICON_WARN));

        var body = document.createElement('span');
        var strong = document.createElement('b');
        strong.textContent = title;                 // textContent, never markup
        body.appendChild(strong);
        if (text) {
            body.appendChild(document.createElement('br'));
            body.appendChild(document.createTextNode(text));
        }
        box.appendChild(body);

        var close = document.createElement('button');
        close.type = 'button';
        close.setAttribute('aria-label', 'Dismiss');
        close.textContent = '×';
        close.addEventListener('click', function () { box.remove(); });
        box.appendChild(close);

        toasts.appendChild(box);
        setTimeout(function () { box.remove(); }, 5000);
    }

    function badge(kind, text) {
        var el = root.querySelector('[data-badge]');
        if (!el) return;
        el.hidden = !text;
        el.className = 'assignuserperms-badge' + (kind ? ' assignuserperms-' + kind : '');
        var label = root.querySelector('[data-badgetext]');
        if (label) label.textContent = text || '';
    }

    function alertBox(message) {
        var box = root.querySelector('[data-alert]');
        if (!box) return;
        var text = root.querySelector('[data-alerttext]');
        if (text) text.textContent = message;       // textContent, never markup
        box.hidden = false;
    }

    var alertClose = root.querySelector('[data-alertclose]');
    if (alertClose) {
        alertClose.addEventListener('click', function () {
            var box = root.querySelector('[data-alert]');
            if (box) box.hidden = true;
        });
    }

    /// Three shapes mean "you are no longer signed in", and all three have been seen
    /// on this project:
    ///   a) the 302 to /LoginHMS that fetch FOLLOWS, arriving as 200 + sign-in HTML,
    ///   b) a bare 401 with no body,
    ///   c) the 401 + JSON this module's own session filter returns.
    function signedOut(response) {
        if (!response) return false;
        if (response.status === 401) return true;
        if (response.redirected) return true;
        return /\/LoginHMS/i.test(response.url || '');
    }

    function goSignIn() {
        // the skeleton must come off here too: the signed-out branch returns before
        // the success path that normally removes it, and if the navigation is held
        // up - the unsaved-changes prompt, say - it would shimmer for ever.
        root.classList.remove('assignuserperms-is-loading');
        toast(false, 'Your session has ended', 'Taking you to the sign-in screen.');
        setTimeout(function () { window.location.href = '/LoginHMS'; }, 1200);
    }

    /// paints text into an element, wrapping what the search matched.
    /// Everything goes in through textContent, so a page or permission named with
    /// markup stays markup-shaped text.
    function paint(el, term) {
        if (!el) return;
        var text = el.getAttribute('data-text') || '';
        el.textContent = '';
        if (!term) { el.appendChild(document.createTextNode(text)); return; }

        var low = text.toLowerCase(), i = 0, k;
        while ((k = low.indexOf(term, i)) > -1) {
            if (k > i) el.appendChild(document.createTextNode(text.slice(i, k)));
            var mark = document.createElement('mark');
            mark.className = 'assignuserperms-hit';
            mark.textContent = text.slice(k, k + term.length);
            el.appendChild(mark);
            i = k + term.length;
        }
        if (i < text.length) el.appendChild(document.createTextNode(text.slice(i)));
    }

    // ------------------------------------------------- the user picker
    var ms = root.querySelector('[data-ms]');
    var msField = root.querySelector('[data-msfield]');
    var msInput = root.querySelector('[data-msinput]');
    var msPop = root.querySelector('[data-mspop]');
    var msNone = root.querySelector('[data-msnone]');

    /// The options are rendered by Razor, so the list is read from the DOM rather
    /// than held twice. nameOf() reads the already-encoded text back out.
    function options() { return root.querySelectorAll('[data-mspop] .assignuserperms-ms-opt'); }

    function nameOf(value) {
        var hit = root.querySelector('[data-mspop] .assignuserperms-ms-opt[data-value="' +
            (window.CSS && CSS.escape ? CSS.escape(value) : value.replace(/"/g, '\\"')) + '"]');
        if (!hit) return value;
        var label = hit.querySelector('[data-optext]');
        return label ? label.textContent : value;
    }

    function drawChips() {
        each(msField.querySelectorAll('.assignuserperms-chip'), function (c) { c.remove(); });

        selected.forEach(function (value) {
            var chip = document.createElement('span');
            chip.className = 'assignuserperms-chip';

            var label = document.createElement('span');
            label.textContent = nameOf(value);      // textContent, never markup
            chip.appendChild(label);

            var x = document.createElement('button');
            x.type = 'button';
            x.textContent = '×';
            x.setAttribute('aria-label', 'Remove');
            x.addEventListener('click', function (e) {
                e.stopPropagation();
                selected = selected.filter(function (s) { return s !== value; });
                afterUsersChanged();
            });
            chip.appendChild(x);

            msField.insertBefore(chip, msInput);
        });

        msInput.placeholder = selected.length ? '' : 'Select user(s)';
    }

    function drawPop() {
        var term = (msInput.value || '').trim().toLowerCase();
        var shown = 0;

        each(options(), function (opt) {
            var label = opt.querySelector('[data-optext]');
            var text = (label ? label.textContent : '').toLowerCase();
            var hit = !term || text.indexOf(term) > -1;
            opt.hidden = !hit;
            if (hit) shown++;

            var on = selected.indexOf(opt.getAttribute('data-value')) > -1;
            opt.classList.toggle('assignuserperms-is-on', on);
            opt.setAttribute('aria-selected', on ? 'true' : 'false');
            var tick = opt.querySelector('.assignuserperms-tick');
            if (tick) tick.classList.toggle('assignuserperms-is-on', on);
        });

        if (msNone) msNone.hidden = shown > 0;
    }

    function openPop() {
        drawPop();
        msPop.hidden = false;
        ms.classList.add('assignuserperms-is-open');
        msInput.setAttribute('aria-expanded', 'true');
    }

    function closePop() {
        msPop.hidden = true;
        ms.classList.remove('assignuserperms-is-open');
        msInput.setAttribute('aria-expanded', 'false');
        msInput.value = '';
    }

    each(options(), function (opt) {
        opt.addEventListener('mousedown', function (e) {
            e.preventDefault();
            var value = opt.getAttribute('data-value') || '';
            if (!value) return;

            if (selected.indexOf(value) > -1) {
                selected = selected.filter(function (s) { return s !== value; });
            } else {
                if (selected.length >= MAX_USERS) {
                    toast(false, 'That is as many users as one save can carry',
                        'Save these first, then pick the rest.');
                    return;
                }
                selected = selected.concat([value]);
            }

            afterUsersChanged();
            drawPop();
        });
    });

    msField.addEventListener('click', function () { msInput.focus(); openPop(); });
    msInput.addEventListener('focus', openPop);
    msInput.addEventListener('input', drawPop);
    msInput.addEventListener('keydown', function (e) {
        if (e.key === 'Escape') { closePop(); return; }
        if (e.key === 'Backspace' && !msInput.value && selected.length) {
            selected = selected.slice(0, -1);
            afterUsersChanged();
            drawPop();
        }
    });

    /* Capture phase on purpose: the option's own handler repaints the list, and a
       bubbling handler would then see a detached target, decide the click was
       outside and shut the list after every single pick - on a multi-select that
       is the whole point gone. */
    document.addEventListener('mousedown', function (e) {
        if (!ms.contains(e.target)) closePop();
    }, true);

    root.querySelector('[data-selectall]').addEventListener('click', function () {
        var all = [];
        each(options(), function (opt) {
            if (all.length >= MAX_USERS) return;
            var value = opt.getAttribute('data-value');
            if (value) all.push(value);
        });
        selected = all;
        afterUsersChanged();
        drawPop();
    });

    root.querySelector('[data-clearall]').addEventListener('click', function () {
        selected = [];
        afterUsersChanged();
        drawPop();
    });

    // -------------------------------------------------- loading the cards
    function afterUsersChanged() {
        drawChips();

        var who = root.querySelector('[data-who]');
        if (who) {
            if (!selected.length) who.textContent = 'no one yet';
            else if (selected.length === 1) who.textContent = nameOf(selected[0]);
            else who.textContent = selected.length + ' users';
        }

        if (!selected.length) {
            cards.textContent = '';
            badge('', '');
            setView('all', true);
            paintState();
            return;
        }

        load();
    }

    function load() {
        var mine = ++loadSeq;

        root.classList.add('assignuserperms-is-loading');
        root.querySelector('[data-emptypick]').hidden = true;
        root.querySelector('[data-emptynone]').hidden = true;

        var body = new FormData();
        selected.forEach(function (value) { body.append('users', value); });
        body.append('__RequestVerificationToken', token());

        fetch(CARDS_URL, {
            method: 'POST',
            body: body,
            credentials: 'same-origin',
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        }).then(function (response) {
            if (signedOut(response)) { goSignIn(); return null; }
            if (!response.ok) {
                return response.text().then(function (text) {
                    throw new Error(text || 'The permissions could not be loaded.');
                });
            }
            return response.text();
        }).then(function (html) {
            if (html === null || html === undefined) return;      // signed out
            if (mine !== loadSeq) return;                         // a newer selection won

            root.classList.remove('assignuserperms-is-loading');

            // The ONE innerHTML in this file. The string is the partial view the
            // server rendered: every value in it went through Razor, which
            // HTML-encodes. Nothing the browser typed is in it.
            cards.innerHTML = html;

            wireCards();
            setView('all', true);
            paintState();

            var any = cards.querySelector('[data-cat]') !== null;
            badge(any ? 'ok' : 'off', any ? 'Permissions loaded' : 'No common pages');
        }).catch(function (err) {
            if (mine !== loadSeq) return;
            root.classList.remove('assignuserperms-is-loading');
            cards.textContent = '';
            paintState();
            badge('off', 'Could not load');
            alertBox(err && err.message ? err.message : 'The permissions could not be loaded.');
        });
    }

    // ------------------------------------------------------- the cards
    /// Attaches the behaviour to the markup the server just sent, and records each
    /// checkbox's starting state so "changed" and Reset have something to compare to.
    function wireCards() {
        each(cards.querySelectorAll('[data-perm]'), function (lab) {
            var box = lab.querySelector('input');
            if (!box) return;

            lab.setAttribute('data-was', box.checked ? '1' : '0');

            box.addEventListener('change', function () {
                lab.classList.toggle('assignuserperms-is-changed',
                    (box.checked ? '1' : '0') !== lab.getAttribute('data-was'));
                refreshCounts();
            });
        });

        each(cards.querySelectorAll('[data-cat]'), function (block) {
            var head = block.querySelector('.assignuserperms-cat-head');
            var all = block.querySelector('[data-catall]');
            var label = all ? all.closest('.assignuserperms-all') : null;

            if (label) {
                // The label sits inside the header, which toggles the card. Without
                // this, ticking Select all would also collapse the card under it.
                label.addEventListener('click', function (e) { e.stopPropagation(); });
            }

            if (all) {
                all.addEventListener('change', function () {
                    each(block.querySelectorAll('[data-perm] input'), function (box) {
                        box.checked = all.checked;
                    });
                    repaint();
                });
            }

            if (head) {
                head.addEventListener('click', function () {
                    var closed = block.classList.toggle('assignuserperms-is-closed');
                    var caret = block.querySelector('.assignuserperms-cat-caret');
                    if (caret) caret.setAttribute('aria-expanded', closed ? 'false' : 'true');
                });
            }
        });
    }

    /// Re-reads every checkbox and repaints the marks - used after a bulk toggle,
    /// a Reset or a save. Keeps the scroll position, because nothing is rebuilt.
    function repaint() {
        each(cards.querySelectorAll('[data-perm]'), function (lab) {
            var box = lab.querySelector('input');
            if (!box) return;
            lab.classList.toggle('assignuserperms-is-changed',
                (box.checked ? '1' : '0') !== lab.getAttribute('data-was'));
        });
        refreshCounts();
        if (view !== 'all') applyFilter();
    }

    function setCount(which, n) {
        var el = root.querySelector('[data-count-' + which + ']');
        if (el) el.textContent = n;
    }

    function refreshCounts() {
        var changed = 0, allOn = 0, allTotal = 0;

        each(cards.querySelectorAll('[data-cat]'), function (block) {
            var catOn = 0, catTotal = 0;

            each(block.querySelectorAll('[data-page]'), function (pb) {
                var on = 0, total = 0;

                each(pb.querySelectorAll('[data-perm]'), function (lab) {
                    var box = lab.querySelector('input');
                    if (!box) return;
                    total++;
                    if (box.checked) on++;
                    if ((box.checked ? '1' : '0') !== lab.getAttribute('data-was')) changed++;
                });

                catOn += on; catTotal += total;

                var counter = pb.querySelector('[data-oncount]');
                if (counter) counter.textContent = on + ' of ' + total;
            });

            allOn += catOn; allTotal += catTotal;

            var all = block.querySelector('[data-catall]');
            if (all) {
                all.checked = catOn === catTotal && catOn > 0;
                var tick = all.parentNode.querySelector('.assignuserperms-tick');
                if (tick) tick.classList.toggle('assignuserperms-is-some', catOn > 0 && catOn < catTotal);
            }

            var bar = block.querySelector('[data-prog] i');
            if (bar) bar.style.width = (catTotal ? Math.round(catOn / catTotal * 100) : 0) + '%';
            var barText = block.querySelector('[data-progn]');
            if (barText) barText.textContent = catOn + ' of ' + catTotal + ' allowed';
        });

        /* The view chips count everything loaded, not what is on screen, so the
           numbers do not move about while you are filtering. */
        setCount('all', allTotal);
        setCount('on', allOn);
        setCount('off', allTotal - allOn);
        setCount('changed', changed);

        var changedChip = root.querySelector('[data-view="changed"]');
        if (changedChip) changedChip.disabled = changed === 0;
        if (view === 'changed' && changed === 0) setView('all');

        var dirty = root.querySelector('[data-dirty]');
        if (dirty) {
            dirty.hidden = changed === 0;
            var text = root.querySelector('[data-dirtytext]');
            if (text) text.textContent = changed + ' unsaved change' + (changed === 1 ? '' : 's');
        }
    }

    /// Which blocks the page shows for the current selection: the pick-users panel,
    /// the nothing-in-common panel, the toolbar, the note and the save bar.
    function paintState() {
        var any = cards.querySelector('[data-cat]') !== null;
        var picked = selected.length > 0;

        root.querySelector('[data-emptypick]').hidden = picked;
        root.querySelector('[data-emptynone]').hidden = !(picked && !any);
        root.querySelector('[data-note]').hidden = !any;
        root.querySelector('[data-tools]').hidden = !any;
        root.querySelector('[data-savebar]').hidden = !any;

        filter.disabled = !any;
        if (!any) {
            filter.value = '';
            filterWrap.classList.remove('assignuserperms-has-value');
            root.classList.remove('assignuserperms-is-noresult');
            var counter = root.querySelector('[data-filtercount]');
            if (counter) counter.hidden = true;
        }

        var set = cards.querySelector('.assignuserperms-cardset');
        var pages = set ? (set.getAttribute('data-pages') || '0') : '0';
        var pageCount = root.querySelector('[data-pagecount]');
        if (pageCount) pageCount.hidden = !any;
        var pageCountN = root.querySelector('[data-pagecountn]');
        if (pageCountN) pageCountN.textContent = pages;

        refreshCounts();
        applyFilter();
    }

    // ------------------------------------------------- the view chips
    function setView(next, quiet) {
        view = next;
        each(root.querySelectorAll('[data-view]'), function (b) {
            var on = b.getAttribute('data-view') === next;
            b.classList.toggle('assignuserperms-is-sel', on);
            b.setAttribute('aria-pressed', on ? 'true' : 'false');
        });
        if (!quiet) applyFilter();
    }

    each(root.querySelectorAll('[data-view]'), function (b) {
        b.addEventListener('click', function () { setView(b.getAttribute('data-view')); });
    });

    root.querySelector('[data-dirty]').addEventListener('click', function () { setView('changed'); });

    root.querySelector('[data-expandall]').addEventListener('click', function () {
        each(cards.querySelectorAll('[data-cat]'), function (c) {
            c.classList.remove('assignuserperms-is-closed');
            var caret = c.querySelector('.assignuserperms-cat-caret');
            if (caret) caret.setAttribute('aria-expanded', 'true');
        });
    });

    root.querySelector('[data-collapseall]').addEventListener('click', function () {
        each(cards.querySelectorAll('[data-cat]'), function (c) {
            c.classList.add('assignuserperms-is-closed');
            var caret = c.querySelector('.assignuserperms-cat-caret');
            if (caret) caret.setAttribute('aria-expanded', 'false');
        });
    });

    // ---------------------------------------------------------- filter
    var debounce = null;

    filter.addEventListener('input', function () {
        filterWrap.classList.toggle('assignuserperms-has-value', filter.value.length > 0);
        clearTimeout(debounce);
        debounce = setTimeout(applyFilter, 250);
    });

    root.querySelector('[data-filterclear]').addEventListener('click', function () {
        filter.value = '';
        filterWrap.classList.remove('assignuserperms-has-value');
        applyFilter();
        filter.focus();
    });

    /// Two filters, one pass: the typed term narrows the pages, the view chip
    /// narrows the permissions inside them. A page survives only if it matches the
    /// term AND still has a permission left to show.
    function applyFilter() {
        var term = (filter.value || '').trim().toLowerCase();
        var shown = 0, total = 0;

        each(cards.querySelectorAll('[data-cat]'), function (block) {
            var left = 0;

            each(block.querySelectorAll('[data-page]'), function (pb) {
                total++;
                var visible = 0;

                each(pb.querySelectorAll('[data-perm]'), function (lab) {
                    var box = lab.querySelector('input');
                    if (!box) return;

                    var changed = (box.checked ? '1' : '0') !== lab.getAttribute('data-was');
                    var keep = view === 'all'
                        || (view === 'on' && box.checked)
                        || (view === 'off' && !box.checked)
                        || (view === 'changed' && changed);

                    lab.hidden = !keep;
                    if (keep) visible++;
                    paint(lab.querySelector('[data-ptext]'), term);
                });

                var textHit = !term || (pb.getAttribute('data-hay') || '').indexOf(term) > -1;
                var show = textHit && visible > 0;

                pb.hidden = !show;
                var none = pb.querySelector('[data-gridnone]');
                if (none) none.hidden = visible > 0;
                paint(pb.querySelector('[data-title]'), term);

                if (show) { shown++; left++; }
            });

            block.hidden = left === 0;
        });

        var empty = shown === 0 && total > 0;
        root.classList.toggle('assignuserperms-is-noresult', empty);

        if (empty) {
            var byView = view !== 'all';
            var title = root.querySelector('[data-noresulttitle]');
            var text = root.querySelector('[data-noresulttext]');
            if (title) {
                title.textContent = byView && !term
                    ? 'No permission is in that state right now.'
                    : 'No records found';
            }
            if (text) {
                text.textContent = byView
                    ? 'Switch back to All, or try a different word.'
                    : 'Nothing matches that search. Try a shorter word, or clear the box to see every page again.';
            }
        }

        var counter = root.querySelector('[data-filtercount]');
        if (counter) {
            var narrowed = term.length > 0 || view !== 'all';
            counter.hidden = !narrowed;
            counter.textContent = shown + ' of ' + total + ' page(s)';
        }
    }

    // ------------------------------------------------------------ reset
    root.querySelector('[data-reset]').addEventListener('click', function () {
        each(cards.querySelectorAll('[data-perm]'), function (lab) {
            var box = lab.querySelector('input');
            if (box) box.checked = lab.getAttribute('data-was') === '1';
        });
        repaint();
        toast(true, 'Reset', 'Back to what is saved.');
    });

    // ------------------------------------------------------------- save
    var saveButton = root.querySelector('[data-save]');

    saveButton.addEventListener('click', function () {
        if (busy) return;

        if (!selected.length) {
            toast(false, 'Please select at least one user');
            return;
        }

        var permissions = [];
        each(cards.querySelectorAll('[data-perm]'), function (lab) {
            var box = lab.querySelector('input');
            if (!box) return;
            var menuId = parseInt(lab.getAttribute('data-menu'), 10);
            var actionId = parseInt(lab.getAttribute('data-action'), 10);
            if (!menuId || !actionId) return;
            permissions.push({ menuId: menuId, actionId: actionId, allowed: box.checked });
        });

        if (!permissions.length) {
            toast(false, 'There is nothing to save');
            return;
        }

        var body = new FormData();
        body.append('payload', JSON.stringify({ users: selected, permissions: permissions }));
        body.append('__RequestVerificationToken', token());

        busy = true;
        saveButton.disabled = true;
        saveButton.classList.add('assignuserperms-is-busy');

        // Only the label's own text node is swapped. Writing textContent on the
        // button itself would delete the inline <svg> beside it, and it would
        // never come back.
        var labelEl = saveButton.querySelector('[data-savetext]') || saveButton;
        var keepLabel = labelEl.textContent;
        labelEl.textContent = 'Saving...';

        fetch(SAVE_URL, {
            method: 'POST',
            body: body,
            credentials: 'same-origin',
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        }).then(function (response) {
            if (signedOut(response)) { goSignIn(); return null; }
            return response.json().catch(function () { return null; });
        }).then(function (data) {
            done();
            if (data === null || data === undefined) return;

            if (data.ok) {
                // What is on screen is now what is stored, so the starting state moves.
                each(cards.querySelectorAll('[data-perm]'), function (lab) {
                    var box = lab.querySelector('input');
                    if (box) lab.setAttribute('data-was', box.checked ? '1' : '0');
                });
                repaint();
                badge('ok', 'Saved');

                var users = data.users || selected.length;
                var count = data.permissions || permissions.length;
                toast(true, data.message || 'User permissions saved successfully',
                    count + ' permission' + (count === 1 ? '' : 's') + ' written for ' +
                    users + ' user' + (users === 1 ? '' : 's') + '.');
            } else {
                badge('off', 'Not saved');
                toast(false, data.message || 'The permissions could not be saved.');
            }
        }).catch(function () {
            done();
            badge('off', 'Not saved');
            toast(false, 'The permissions could not be saved.', 'Check the connection and try again.');
        });

        function done() {
            busy = false;
            saveButton.disabled = false;
            saveButton.classList.remove('assignuserperms-is-busy');
            labelEl.textContent = keepLabel;
        }
    });

    // ------------------------------------------------- keyboard shortcuts
    document.addEventListener('keydown', function (e) {
        /* Ctrl+S / Cmd+S saves instead of asking the browser to save the page */
        if ((e.ctrlKey || e.metaKey) && (e.key === 's' || e.key === 'S')) {
            if (root.querySelector('[data-savebar]').hidden) return;
            e.preventDefault();
            saveButton.click();
            return;
        }
        /* "/" jumps to the search, the way every list on the web does */
        if (e.key === '/' && document.activeElement !== filter && !filter.disabled) {
            var active = document.activeElement;
            if (active && /^(INPUT|TEXTAREA|SELECT)$/.test(active.tagName)) return;
            e.preventDefault();
            filter.focus();
            return;
        }
        /* Escape clears the search box when the cursor is in it */
        if (e.key === 'Escape' && document.activeElement === filter && filter.value) {
            e.preventDefault();
            root.querySelector('[data-filterclear]').click();
        }
    });

    /* Leaving with unsaved ticks is almost always a mistake on this page. */
    window.addEventListener('beforeunload', function (e) {
        var dirty = root.querySelector('[data-dirty]');
        if (!dirty || dirty.hidden) return;
        e.preventDefault();
        e.returnValue = '';
    });

    // ------------------------------------------------------------ start
    drawChips();
    paintState();
})();
