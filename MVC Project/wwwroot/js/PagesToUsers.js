/* =========================================================
   PagesToUsers (MVC) - page behaviour.
   GET /PagesToUsers, GET /PagesToUsers/UserPages (JSON), POST /PagesToUsers/Allocate.
   Same functions as the approved Web Forms redesign; wired without inline handlers.
   ========================================================= */
function toggleAllPages(source) {
    var checkboxes = document.querySelectorAll('.ptu-page-check input[type="checkbox"]');
    for (var i = 0; i < checkboxes.length; i++) {
        checkboxes[i].checked = source.checked;
    }

    var catChecks = document.querySelectorAll('.ptu-cat-check input[type="checkbox"]');
    for (var j = 0; j < catChecks.length; j++) {
        catChecks[j].checked = source.checked;
    }

    refreshCardStates();
}

function toggleCategoryPages(source) {
    var category = source.closest('.ptu-category');
    if (!category) return;

    var checkboxes = category.querySelectorAll('.ptu-page-check input[type="checkbox"]');
    for (var i = 0; i < checkboxes.length; i++) {
        checkboxes[i].checked = source.checked;
    }

    updateMainSelectAll();
}

function updateMainSelectAll() {
    var all = document.querySelectorAll('.ptu-page-check input[type="checkbox"]');
    var checked = document.querySelectorAll('.ptu-page-check input[type="checkbox"]:checked');
    var main = document.querySelector('.ptu-main-check input[type="checkbox"]');

    if (main) {
        main.checked = all.length > 0 && all.length === checked.length;
    }

    syncCategoryChecks();
    refreshCardStates();
}

function togglePageCard(card) {
    var cb = card.querySelector('.ptu-page-check input[type="checkbox"]');
    if (!cb) return;

    cb.checked = !cb.checked;
    updateMainSelectAll();
}

/* ---- UI-only helpers (no server-side effect) ---- */

// Stops an empty submit and double-clicks (double inserts). Server still re-validates.
function ptuBeforeAllocate(btn) {
    var ddl = document.querySelector('.ptu-ddl');
    if (ddl && ddl.selectedIndex <= 0) {
        ptuShowMessage('Select User and try again!', true);
        ddl.focus();
        return false;
    }
    if (btn.getAttribute('data-busy') === '1') return false;
    btn.setAttribute('data-busy', '1');
    btn.textContent = 'Allocating...';
    setTimeout(function () { btn.disabled = true; }, 0);
    return true;
}

// Keeps each "Select Category" box in step with its pages (also after postback).
function syncCategoryChecks() {
    var categories = document.querySelectorAll('.ptu-category');
    for (var c = 0; c < categories.length; c++) {
        var pages = categories[c].querySelectorAll('.ptu-page-check input[type="checkbox"]');
        var ticked = categories[c].querySelectorAll('.ptu-page-check input[type="checkbox"]:checked');
        var catBox = categories[c].querySelector('.ptu-cat-check input[type="checkbox"]');
        if (catBox && pages.length > 0) {
            catBox.checked = pages.length === ticked.length;
        }
    }
}

// Fallback highlight for browsers without :has()
function refreshCardStates() {
    var cards = document.querySelectorAll('.ptu-page-card');
    for (var i = 0; i < cards.length; i++) {
        var cb = cards[i].querySelector('.ptu-page-check input[type="checkbox"]');
        if (cb && cb.checked) cards[i].classList.add('is-checked');
        else cards[i].classList.remove('is-checked');
    }
}

function toggleCategoryCollapse(btn) {
    var category = btn.closest('.ptu-category');
    if (!category) return;
    var collapsed = category.classList.toggle('is-collapsed');
    btn.setAttribute('aria-expanded', collapsed ? 'false' : 'true');
    btn.setAttribute('aria-label', collapsed ? 'Expand category' : 'Collapse category');
}

// Category icons - static map, matched on the category name (plain icon, no colour tile)
var PTU_CAT_ICONS = {
    'accounts':         { svg: '<path d="M12 2 2 7l10 5 10-5-10-5z"/><path d="m2 17 10 5 10-5"/><path d="m2 12 10 5 10-5"/>' },
    'front desk':       { svg: '<path d="M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M22 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/>' },
    'house keeping':    { svg: '<path d="m9.06 11.9 8.07-8.06a2.85 2.85 0 1 1 4.03 4.03l-8.06 8.08"/><path d="M7.07 14.94c-1.66 0-3 1.35-3 3.02 0 1.33-2.5 1.52-2 2.02 1.08 1.1 2.49 2.02 4 2.02 2.2 0 4-1.8 4-4.04a3.01 3.01 0 0 0-3-3.02z"/>' },
    'housekeeping':     { svg: '<path d="m9.06 11.9 8.07-8.06a2.85 2.85 0 1 1 4.03 4.03l-8.06 8.08"/><path d="M7.07 14.94c-1.66 0-3 1.35-3 3.02 0 1.33-2.5 1.52-2 2.02 1.08 1.1 2.49 2.02 4 2.02 2.2 0 4-1.8 4-4.04a3.01 3.01 0 0 0-3-3.02z"/>' },
    'inventory':        { svg: '<path d="M21 8 12 3 3 8v8l9 5 9-5V8z"/><path d="m3 8 9 5 9-5"/><path d="M12 13v8"/>' },
    'property':         { svg: '<rect x="4" y="2" width="16" height="20" rx="2"/><path d="M9 22v-4h6v4"/><path d="M8 6h.01M12 6h.01M16 6h.01M8 10h.01M12 10h.01M16 10h.01M8 14h.01M12 14h.01M16 14h.01"/>' },
    'rates management': { svg: '<path d="M12.59 2.59A2 2 0 0 0 11.17 2H4a2 2 0 0 0-2 2v7.17a2 2 0 0 0 .59 1.41l8.83 8.83a2 2 0 0 0 2.83 0l7.17-7.17a2 2 0 0 0 0-2.83z"/><circle cx="7.5" cy="7.5" r="1.5"/>' },
    'reports':          { svg: '<path d="M3 3v18h18"/><path d="m7 14 4-4 3 3 5-6"/>' },
    'restaurant':       { svg: '<path d="M3 2v7c0 1.1.9 2 2 2h4a2 2 0 0 0 2-2V2"/><path d="M7 2v20"/><path d="M21 15V2a5 5 0 0 0-5 5v6c0 1.1.9 2 2 2h3zm0 0v7"/>' },
    'room setting':     { svg: '<path d="M2 4v16"/><path d="M2 8h18a2 2 0 0 1 2 2v10"/><path d="M2 17h20"/><path d="M6 8v9"/>' },
    'setting':          { svg: '<circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 1 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06A1.65 1.65 0 0 0 4.68 15a1.65 1.65 0 0 0-1.51-1H3a2 2 0 1 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06A1.65 1.65 0 0 0 9 4.68a1.65 1.65 0 0 0 1-1.51V3a2 2 0 1 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06A1.65 1.65 0 0 0 19.4 9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 1 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z"/>' },
    'settings':         { svg: '<circle cx="12" cy="12" r="3"/><path d="M12 1v4M12 19v4M4.2 4.2l2.8 2.8M17 17l2.8 2.8M1 12h4M19 12h4M4.2 19.8 7 17M17 7l2.8-2.8"/>' },
    'user profile':     { svg: '<circle cx="12" cy="8" r="4"/><path d="M4 21v-1a6 6 0 0 1 6-6h4a6 6 0 0 1 6 6v1"/>' }
};
var PTU_DEFAULT_ICON = { svg: '<rect x="3" y="3" width="7" height="7" rx="1"/><rect x="14" y="3" width="7" height="7" rx="1"/><rect x="3" y="14" width="7" height="7" rx="1"/><rect x="14" y="14" width="7" height="7" rx="1"/>' };

function paintCategoryIcons() {
    var categories = document.querySelectorAll('.ptu-category');
    for (var c = 0; c < categories.length; c++) {
        var nameEl = categories[c].querySelector('.ptu-cat-name');
        var iconEl = categories[c].querySelector('.ptu-cat-icon');
        if (!nameEl || !iconEl) continue;

        var key = (nameEl.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
        var def = PTU_CAT_ICONS[key] || PTU_DEFAULT_ICON;

        iconEl.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" focusable="false">' + def.svg + '</svg>';
    }
}

/* ---- MVC wiring (the Web Forms page used inline onclick / AutoPostBack) ---- */
function ptuShowMessage(text, isError) {
    var box = document.getElementById('ptuAlert');
    if (!box) {
        box = document.createElement('div'); box.id = 'ptuAlert';
        box.innerHTML = '<span></span><button type="button" aria-label="Dismiss" data-ptu-dismiss>&times;</button>';
        var head = document.querySelector('.ptu-header'); head.parentNode.insertBefore(box, head.nextSibling);
    }
    box.className = 'ptu-alert ' + (isError ? 'err' : 'ok');
    box.setAttribute('role', isError ? 'alert' : 'status');
    box.querySelector('span').textContent = text;
}

// Choosing a user ticks the pages that user already has (was: AutoPostBack -> CheckedPages)
var ptuFetchSeq = 0;
function ptuLoadUserPages(user) {
    var boxes = document.querySelectorAll('.ptu-page-check input[type="checkbox"]');
    if (!user || user === '0') {
        for (var i = 0; i < boxes.length; i++) boxes[i].checked = false;
        updateMainSelectAll();
        try { history.replaceState(null, '', location.pathname); } catch (e) { }
        return;
    }
    var seq = ++ptuFetchSeq, body = document.getElementById('ptuBody');
    if (body) body.classList.add('ptu-loading');
    fetch('/PagesToUsers/UserPages?user=' + encodeURIComponent(user), { credentials: 'same-origin', headers: { 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest' } })
        .then(function (r) { if (r.status === 401) { location.reload(); throw new Error('session'); } return r.json(); })
        .then(function (d) {
            if (seq !== ptuFetchSeq) return;
            if (!d || !d.ok) { ptuShowMessage((d && d.message) || 'Something went wrong. Please try again later.', true); return; }
            var set = {}; (d.pages || []).forEach(function (p) { set[p] = 1; });
            for (var i = 0; i < boxes.length; i++) boxes[i].checked = !!set[boxes[i].value];
            updateMainSelectAll();
            try { history.replaceState(null, '', location.pathname + '?user=' + encodeURIComponent(user)); } catch (e) { }
        })
        .catch(function (e) { if (e && e.message !== 'session') ptuShowMessage('Something went wrong. Please try again later.', true); })
        .then(function () { if (seq === ptuFetchSeq && body) body.classList.remove('ptu-loading'); });
}

document.addEventListener('DOMContentLoaded', function () {
    paintCategoryIcons();
    syncCategoryChecks();
    updateMainSelectAll();

    var main = document.getElementById('chkSelectAll');
    if (main) main.addEventListener('click', function () { toggleAllPages(main); });

    document.addEventListener('click', function (e) {
        var t = e.target;
        if (t.closest('[data-ptu-dismiss]')) { var a = document.getElementById('ptuAlert'); if (a) a.remove(); return; }
        var tgl = t.closest('.ptu-cat-toggle'); if (tgl) { toggleCategoryCollapse(tgl); return; }
        var cat = t.closest('.ptu-cat-check input[type="checkbox"]'); if (cat) { toggleCategoryPages(cat); return; }
        var pageBox = t.closest('.ptu-page-check input[type="checkbox"]'); if (pageBox) { e.stopPropagation(); updateMainSelectAll(); return; }
        var card = t.closest('.ptu-page-card'); if (card) { togglePageCard(card); }
    });

    var search = document.getElementById('txtMenuSearch');
    if (search) {
        search.addEventListener('input', searchMenuPages);
        search.addEventListener('keydown', function (e) { if (e.key === 'Enter') e.preventDefault(); });
    }

    var ddl = document.getElementById('ddl_users');
    if (ddl) ddl.addEventListener('change', function () {
        var old = document.getElementById('ptuAlert'); if (old) old.remove();      // clear the previous message
        ptuLoadUserPages(ddl.value);
    });

    var form = document.getElementById('ptuForm'), btn = document.getElementById('ptuAllocate');
    if (form && btn) form.addEventListener('submit', function (e) { if (!ptuBeforeAllocate(btn)) e.preventDefault(); });

    var ok = document.querySelector('#ptuAlert.ok'); if (ok) setTimeout(function () { if (ok.parentNode) ok.remove(); }, 6000);
});

function searchMenuPages() {
    var input = document.getElementById('txtMenuSearch');
    var filter = input.value.toLowerCase().trim();

    var categories = document.querySelectorAll('.ptu-category');
    var totalVisible = 0;

    for (var c = 0; c < categories.length; c++) {
        var category = categories[c];
        var cards = category.querySelectorAll('.ptu-page-card');
        var visibleCount = 0;

        for (var i = 0; i < cards.length; i++) {
            var menuName = cards[i].querySelector('.ptu-page-name');
            var text = menuName ? (menuName.textContent || '').toLowerCase() : '';

            if (text.indexOf(filter) > -1) {
                cards[i].style.display = 'flex';
                visibleCount++;
            } else {
                cards[i].style.display = 'none';
            }
        }

        category.style.display = visibleCount > 0 ? 'block' : 'none';

        // While searching, open any collapsed category that has matches
        if (filter.length > 0 && visibleCount > 0 && category.classList.contains('is-collapsed')) {
            var tgl = category.querySelector('.ptu-cat-toggle');
            if (tgl) toggleCategoryCollapse(tgl);
        }

        totalVisible += visibleCount;
    }

    var noResult = document.getElementById('ptuNoResult');
    if (noResult) {
        noResult.style.display = (categories.length > 0 && totalVisible === 0) ? 'block' : 'none';
    }
}
