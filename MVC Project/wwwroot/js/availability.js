(function () {
    'use strict';

    const page = document.getElementById('availabilityPage');
    if (!page) return;

    const token = document.querySelector('#availabilityAntiForgery input[name="__RequestVerificationToken"]')?.value || '';
    const saveUrl = page.dataset.saveUrl || '';
    const gridUrl = page.dataset.gridUrl || '';
    const autoUpdateUrl = page.dataset.autoUpdateUrl || '';
    const logUrl = page.dataset.logUrl || '';
    const rateLogUrl = page.dataset.rateLogUrl || '';
    const restrictionLogUrl = page.dataset.restrictionLogUrl || ''; 
    const bulkPreviewUrl = page.dataset.bulkPreviewUrl || '';
    const bulkRateSaveUrl = page.dataset.bulkRateSaveUrl || '';
    const restrictionRangeUrl = page.dataset.restrictionRangeUrl || '';
    const bulkRestrictionSaveUrl = page.dataset.bulkRestrictionSaveUrl || '';
    const restrictionImpactUrl = page.dataset.restrictionImpactUrl || '';

    const saveButton = document.getElementById('saveChangesButton');
    const dirtyCount = document.getElementById('dirtyCount');
    const autoUpdateButton = document.getElementById('autoUpdateButton');
    const categorySelect = document.getElementById('categoryId');
    const initialCategory = categorySelect?.value || '';
    let selectedCategories = initialCategory ? new Set([initialCategory]) : null;
    let gridIncludesAllCategories = !initialCategory;
    const categoryOptions = Array.from(categorySelect?.options || []).filter(o => o.value).map(o => [o.value, o.textContent.trim()]);
    const ratePlanSelect = document.getElementById('inventoryRatePlanId');
    let selectedPlans = null;
    let planOptions = [];
    let categoryPicker, planPicker;
    const startInput = document.getElementById('start');
    const endInput = document.getElementById('end');
    const filterForm = document.getElementById('inventoryFilterForm');
    const toast = document.getElementById('availabilityToast');
    const gridHost = document.getElementById('inventoryGridHost');
    const hotelBaseRate = Number(page.dataset.hotelBaseRate || '0');
    const minBulkBaseRate = Number.isFinite(hotelBaseRate) && hotelBaseRate > 0 ? hotelBaseRate : 0.01;

    function bulkBaseRateValidationMessage(value) {
        if (!Number.isFinite(value) || value <= 0) return 'Enter a valid Base Rate.';
        if (value < minBulkBaseRate) {
            return `Base Rate cannot be less than the hotel base rate ${minBulkBaseRate.toFixed(2)}.`;
        }
        return '';
    }

    function checkBulkBaseRateInput() {
        const input = document.getElementById('bulkBaseRate');
        if (!input) return '';
        const message = bulkBaseRateValidationMessage(input.value.trim() === '' ? NaN : Number(input.value));
        input.setCustomValidity(message);
        if (message) input.setAttribute('aria-invalid', 'true');
        else input.removeAttribute('aria-invalid');
        return message;
    }
    let gridRequestController = null;
    const restrictionRangeCache = new Map();

    function showToast(message, type) {
        if (!toast) return;
        toast.textContent = message || '';
        toast.className = 'inventory-toast show ' + (type || 'success');
        window.clearTimeout(showToast.timer);
        showToast.timer = window.setTimeout(() => toast.classList.remove('show'), 3500);
    }

    function setLoading(button, loading, text) {
        if (!button) return;
        if (loading) {
            if (!button.dataset.originalHtml) button.dataset.originalHtml = button.innerHTML;
            button.disabled = true;
            button.innerHTML = '<i class="fa-solid fa-spinner fa-spin"></i><span>' + (text || 'Working') + '</span>';
        } else {
            if (button.dataset.originalHtml) button.innerHTML = button.dataset.originalHtml;
            button.disabled = false;
        }
    }

    async function postJson(url, body) {
        const response = await fetch(url, {
            method: 'POST',
            credentials: 'same-origin',
            headers: {
                'Content-Type': 'application/json',
                'RequestVerificationToken': token
            },
            body: JSON.stringify(body)
        });
        let data;
        try { data = await response.json(); }
        catch { throw new Error('The server returned an invalid response.'); }
        if (!response.ok || data?.ok === false) throw new Error(data?.message || 'The operation failed.');
        return data;
    }

    function restrictionCacheKey(categoryId, planId, startDate, endDate) {
        return [categoryId || '', planId || '', startDate || '', endDate || ''].join('||');
    }

    async function getRestrictionRangeData(categoryId, planId, startDate, endDate) {
        const key = restrictionCacheKey(categoryId, planId, startDate, endDate);
        if (restrictionRangeCache.has(key)) return await restrictionRangeCache.get(key);

        // Keep the cache bounded while retaining recently opened plans for instant reopen.
        if (restrictionRangeCache.size > 40) restrictionRangeCache.clear();

        const pending = postJson(restrictionRangeUrl, {
            categoryId: categoryId,
            planId: planId,
            startDate: startDate,
            endDate: endDate
        });
        restrictionRangeCache.set(key, pending);
        try {
            return await pending;
        } catch (error) {
            restrictionRangeCache.delete(key);
            throw error;
        }
    }

    function clearRestrictionRangeCache(categoryId, planId) {
        const prefix = (categoryId || '') + '||' + (planId || '') + '||';
        Array.from(restrictionRangeCache.keys()).forEach(key => {
            if (key.startsWith(prefix)) restrictionRangeCache.delete(key);
        });
    }

    // null means all available options; otherwise keep exact IDs, not display names.
    function includesSelection(selection, id) { return selection === null || selection.has(id); }
    function matchesFilters(categoryId, planId) {
        return includesSelection(selectedCategories, categoryId) && includesSelection(selectedPlans, planId);
    }
    function normalizeSelection(selection, options) {
        if (selection === null) return null;
        const available = new Set(options.map(([id]) => id));
        const retained = new Set([...selection].filter(id => available.has(id)));
        return !retained.size || retained.size === available.size ? null : retained;
    }
    function applyInventoryFilters() {
        if (!gridHost) return;
        const matchingCategories = new Set();
        gridHost.querySelectorAll('.inventory-rate-row').forEach(row => {
            const matches = matchesFilters(row.dataset.category, row.dataset.plan);
            row.classList.toggle('inventory-plan-filter-hidden', !matches);
            if (matches) matchingCategories.add(row.dataset.category);
        });
        let visibleCategories = 0;
        gridHost.querySelectorAll('.inventory-category-row').forEach(row => {
            const matches = includesSelection(selectedCategories, row.dataset.category) &&
                (selectedPlans === null || matchingCategories.has(row.dataset.category));
            row.classList.toggle('inventory-plan-filter-hidden', !matches);
            if (matches) visibleCategories++;
        });
        gridHost.querySelectorAll('.restriction-row').forEach(row => {
            row.classList.toggle('inventory-plan-filter-hidden', !matchesFilters(row.dataset.category, row.dataset.restrictionPlan));
        });
        const existing = gridHost.querySelector('.inventory-filter-empty');
        if (!visibleCategories && gridHost.querySelector('.inventory-category-row')) {
            if (!existing) {
                const message = document.createElement('div');
                message.className = 'inventory-filter-empty';
                message.textContent = 'No inventory matches the selected filters.';
                gridHost.appendChild(message);
            }
        } else existing?.remove();
    }
    function refreshRatePlanOptions() {
        if (!gridHost) return;
        const plans = new Map();
        gridHost.querySelectorAll('.inventory-rate-row[data-plan]').forEach(row => {
            if (!includesSelection(selectedCategories, row.dataset.category)) return;
            const id = row.dataset.plan;
            const name = row.querySelector('[data-planname]')?.dataset.planname || id;
            if (id && !plans.has(id)) plans.set(id, name);
        });
        const options = [...plans].sort((a, b) => a[1].localeCompare(b[1], undefined, { numeric: true, sensitivity: 'base' }) || a[0].localeCompare(b[0]));
        const counts = new Map();
        options.forEach(([, name]) => counts.set(name.toLowerCase(), (counts.get(name.toLowerCase()) || 0) + 1));
        planOptions = options.map(([id, name]) => [id, counts.get(name.toLowerCase()) > 1 ? `${name} (${id})` : name]);
        selectedPlans = normalizeSelection(selectedPlans, planOptions);
        planPicker?.sync();
        categoryPicker?.sync();
        if (autoUpdateButton) autoUpdateButton.title = selectedCategories && selectedCategories.size > 1
            ? 'Auto Update supports one category or all categories. Select one or all before running.' : '';
        applyInventoryFilters();
    }

    function createMultiPicker(select, label, allLabel, getOptions, getSelection, onApply) {
        if (!select) return null;
        const wrap = select.parentElement;
        wrap.classList.add('inventory-multi-wrap');
        const container = document.createElement('div');
        container.className = 'inventory-multi';
        container.innerHTML = `<button type="button" class="inventory-multi-trigger" aria-expanded="false"><span></span><i class="fa-solid fa-chevron-down" aria-hidden="true"></i></button>
            <div class="inventory-multi-panel" hidden role="group"><input class="inventory-multi-search" type="search" autocomplete="off" placeholder="Search...">
            <div class="inventory-multi-actions"><button type="button" data-multi-all>Select all</button><button type="button" data-multi-clear>Clear</button></div>
            <div class="inventory-multi-list"></div><div class="inventory-multi-footer"><span class="inventory-multi-count" aria-live="polite"></span><button type="button" class="inventory-multi-apply">Apply</button></div></div>`;
        select.hidden = true;
        select.disabled = true;
        wrap.appendChild(container);
        const trigger = container.querySelector('.inventory-multi-trigger');
        const text = trigger.querySelector('span');
        const panel = container.querySelector('.inventory-multi-panel');
        const search = container.querySelector('.inventory-multi-search');
        const list = container.querySelector('.inventory-multi-list');
        const count = container.querySelector('.inventory-multi-count');
        const apply = container.querySelector('.inventory-multi-apply');
        const triggerId = select.id + 'MultiTrigger';
        trigger.id = triggerId;
        panel.id = select.id + 'MultiPanel';
        trigger.setAttribute('aria-controls', panel.id);
        panel.setAttribute('aria-label', label + ' choices');
        search.setAttribute('aria-label', 'Search ' + label.toLowerCase());
        wrap.parentElement.querySelector('label')?.setAttribute('for', triggerId);
        let draft = new Set();
        function close() { panel.hidden = true; trigger.setAttribute('aria-expanded', 'false'); }
        function sync() {
            const options = getOptions(), selection = getSelection();
            const names = options.filter(([id]) => includesSelection(selection, id)).map(([,name]) => name);
            const summary = selection === null ? allLabel : names.length === 1 ? names[0] : `${names.length} selected`;
            text.textContent = summary;
            trigger.title = names.length ? names.join(', ') : allLabel;
            trigger.setAttribute('aria-label', label + ': ' + summary);
            trigger.disabled = options.length === 0 || !!gridRequestController;
            if (!panel.hidden) close();
        }
        function updateCount() {
            count.textContent = `${draft.size} selected`;
            apply.disabled = draft.size === 0;
        }
        function render() {
            const q = search.value.trim().toLowerCase();
            const options = getOptions().filter(([,name]) => name.toLowerCase().includes(q));
            list.replaceChildren();
            options.forEach(([id,name]) => {
                const row = document.createElement('label'); row.className = 'inventory-multi-option';
                const check = document.createElement('input'); check.type = 'checkbox'; check.checked = draft.has(id);
                const title = document.createElement('span'); title.textContent = name;
                check.addEventListener('change', () => { if (check.checked) draft.add(id); else draft.delete(id); updateCount(); });
                row.append(check,title); list.appendChild(row);
            });
            if (!options.length) { const empty = document.createElement('div'); empty.className = 'inventory-multi-no-options'; empty.textContent = 'No matching options'; list.appendChild(empty); }
            updateCount();
        }
        trigger.addEventListener('click', () => {
            if (!panel.hidden) { close(); return; }
            if (hasUnsavedRates()) { showToast('Save or cancel the changed rates before changing filters.', 'warning'); return; }
            if (gridRequestController) return;
            const selection = getSelection();
            draft = new Set(getOptions().filter(([id]) => includesSelection(selection,id)).map(([id]) => id));
            search.value = ''; panel.hidden = false; trigger.setAttribute('aria-expanded','true'); render(); search.focus();
        });
        search.addEventListener('input', render);
        search.addEventListener('keydown', e => { if (e.key === 'Enter') e.preventDefault(); });
        container.querySelector('[data-multi-all]').addEventListener('click', () => { draft = new Set(getOptions().map(([id]) => id)); render(); });
        container.querySelector('[data-multi-clear]').addEventListener('click', () => { draft.clear(); render(); });
        apply.addEventListener('click', async () => {
            if (!draft.size || gridRequestController || hasUnsavedRates()) { showToast('Save any rate changes before applying filters.', 'warning'); return; }
            const next = normalizeSelection(new Set(draft), getOptions());
            close();
            await onApply(next);
            sync();
            trigger.focus();
        });
        document.addEventListener('click', e => { if (!container.contains(e.target)) close(); });
        container.addEventListener('keydown', e => { if (e.key === 'Escape' && !panel.hidden) { e.preventDefault(); e.stopPropagation(); close(); trigger.focus(); } });
        sync();
        return { sync };
    }

    function currentGridScroll() {
        return document.getElementById('inventoryGridScroll');
    }

    function syncAddressBar() {
        try {
            const url = new URL(window.location.href);
            if (startInput?.value) url.searchParams.set('start', startInput.value);
            else url.searchParams.delete('start');
            if (endInput?.value) url.searchParams.set('end', endInput.value);
            else url.searchParams.delete('end');
            if (selectedCategories?.size === 1) url.searchParams.set('categoryId', [...selectedCategories][0]);
            else url.searchParams.delete('categoryId');
            window.history.replaceState({}, '', url.toString());
        } catch { }
    }

    function hasUnsavedRates() {
        return getDirtyInputs().length > 0;
    }

    async function refreshGrid(options) {
        options = options || {};
        if (!gridHost || !gridUrl) return false;

        if (!options.ignoreDirty && hasUnsavedRates()) {
            showToast('Save or cancel the changed rates before changing the inventory view.', 'warning');
            return false;
        }

        const oldGrid = currentGridScroll();
        const scrollLeft = options.preserveScroll !== false && oldGrid ? oldGrid.scrollLeft : 0;
        const scrollTop = options.preserveScroll !== false && oldGrid ? oldGrid.scrollTop : 0;

        if (gridRequestController) gridRequestController.abort();
        const controller = new AbortController();
        gridRequestController = controller;

        const params = new URLSearchParams();
        if (startInput?.value) params.set('start', startInput.value);
        if (endInput?.value) params.set('end', endInput.value);
        // Load the permitted full grid so both filters can be combined locally.


        categoryPicker?.sync(); planPicker?.sync();
        gridHost.classList.add('is-loading');
        gridHost.setAttribute('aria-busy', 'true');

        try {
            const response = await fetch(gridUrl + '?' + params.toString(), {
                method: 'GET',
                credentials: 'same-origin',
                cache: 'no-store',
                headers: { 'X-Requested-With': 'XMLHttpRequest' },
                signal: controller.signal
            });
            if (!response.ok) throw new Error('Unable to refresh inventory.');
            const html = await response.text();
            restrictionRangeCache.clear();
            if (controller.signal.aborted) return false;
            gridHost.innerHTML = html;
            gridIncludesAllCategories = true;
            refreshRatePlanOptions();
            refreshDirtyState();
            syncAddressBar();
            // Paint the new grid first; restore any expanded restriction groups just
            // after the frame so date/category navigation feels immediate.
            window.requestAnimationFrame(() => restoreRestrictionGroups());

            const newGrid = currentGridScroll();
            if (newGrid) {
                newGrid.scrollLeft = scrollLeft;
                newGrid.scrollTop = scrollTop;
            }
            return true;
        } catch (error) {
            if (error?.name !== 'AbortError') showToast(error.message || 'Unable to refresh inventory.', 'error');
            return false;
        } finally {
            if (gridRequestController === controller) {
                gridHost.classList.remove('is-loading');
                gridHost.removeAttribute('aria-busy');
                gridRequestController = null;
                categoryPicker?.sync(); planPicker?.sync();
            }
        }
    }

    // =============================================================
    // Manual rate editing + Save button count
    // =============================================================
    function sanitizeRateText(value) {
        let text = String(value ?? '').replace(/[^0-9.]/g, '');
        const firstDot = text.indexOf('.');
        if (firstDot >= 0) {
            text = text.slice(0, firstDot + 1) + text.slice(firstDot + 1).replace(/\./g, '');
            const parts = text.split('.');
            parts[1] = (parts[1] || '').slice(0, 2);
            text = parts.join('.');
        }
        return text;
    }

    function updateRoundedRateDisplay(input) {
        const display = input.closest('.rate-value-cell')?.querySelector('.rate-rounded-display');
        if (!display) return;
        const rate = Number(input.value);
        // The grid is re-rendered on date/category navigation; read the fresh property flag
        // from the current grid, not the original page, so both views stay consistent.
        const roundRates = input.closest('.inventory-grid-card')?.dataset.roundRates === '1';
        display.textContent = input.value.trim() && Number.isFinite(rate) && roundRates
            ? String(Math.round(rate))
            : input.value;
        const cell = input.closest('.rate-value-cell');
        if (cell) {
            const raw = input.value.trim();
            const blockedMessage = cell.dataset.effectiveStopSell === '1'
                ? ' · Blocked by Stop Sell or Booking Cutoff.' : '';
            cell.title = 'Actual rate: ' + raw + blockedMessage;
        }
    }

    function getDirtyInputs() {
        return Array.from(page.querySelectorAll('.rate-cell-input:not(:disabled)')).filter(input =>
            String(input.value ?? '').trim() !== String(input.dataset.original ?? '').trim());
    }

    function refreshDirtyState() {
        const dirty = getDirtyInputs();
        if (dirtyCount) dirtyCount.textContent = String(dirty.length);
        if (saveButton) {
            saveButton.disabled = dirty.length === 0;
            saveButton.classList.toggle('has-rate-changes', dirty.length > 0);
        }
        page.classList.toggle('has-unsaved-changes', dirty.length > 0);
    }

    page.addEventListener('input', function (event) {
        const input = event.target.closest?.('.rate-cell-input');
        if (!input || input.disabled) return;
        const clean = sanitizeRateText(input.value);
        if (input.value !== clean) input.value = clean;
        updateRoundedRateDisplay(input);
        const dirty = String(input.value).trim() !== String(input.dataset.original || '').trim();
        input.classList.toggle('rate-dirty', dirty);
        input.closest('.rate-value-cell')?.classList.toggle('rate-dirty-cell', dirty);
        refreshDirtyState();
    }, true);

    page.addEventListener('keydown', function (event) {
        const input = event.target.closest?.('.rate-cell-input');
        if (!input || input.disabled) return;
        if (event.key === 'Escape') {
            event.preventDefault();
            input.value = input.dataset.original || '';
            updateRoundedRateDisplay(input);
            input.classList.remove('rate-dirty');
            input.closest('.rate-value-cell')?.classList.remove('rate-dirty-cell');
            refreshDirtyState();
        } else if (event.key === 'Enter') {
            event.preventDefault();
            const row = input.closest('tr');
            const inputs = row ? Array.from(row.querySelectorAll('.rate-cell-input:not(:disabled)')) : [];
            const index = inputs.indexOf(input);
            if (index >= 0 && index + 1 < inputs.length) {
                inputs[index + 1].focus();
                inputs[index + 1].select();
            }
        }
    }, true);

    saveButton?.addEventListener('click', async function () {
        const dirty = getDirtyInputs();
        if (!dirty.length) return;

        const validInputs = [];
        const changes = [];
        const skippedBelowBase = [];

        // Match WebForms Save All: validate every changed date independently.
        // A below-base date is skipped, while every other valid date is saved.
        for (const input of dirty) {
            const value = String(input.value || '').trim();
            if (!/^\d+(?:\.\d{1,2})?$/.test(value) || Number(value) <= 0) {
                input.focus();
                showToast('Enter a valid rate with up to 2 decimal places.', 'warning');
                return;
            }

            const numericRate = Number(value);
            if (Number.isFinite(hotelBaseRate) && hotelBaseRate > 0 && numericRate < hotelBaseRate) {
                skippedBelowBase.push(input);
                input.setAttribute('aria-invalid', 'true');
                input.title = 'Rate cannot be less than the base rate ' + hotelBaseRate.toFixed(2) + '.';
                input.classList.add('rate-below-base');
                continue;
            }

            input.removeAttribute('aria-invalid');
            input.removeAttribute('title');
            input.classList.remove('rate-below-base');
            validInputs.push(input);
            changes.push({
                categoryId: input.dataset.category || '',
                planId: input.dataset.plan || '',
                rowType: 'rate',
                date: input.dataset.date || '',
                value: value
            });
        }

        if (!changes.length) {
            const message = skippedBelowBase.length === 1
                ? 'Rate cannot be less than the base rate ' + hotelBaseRate.toFixed(2) + '. The rate was not saved.'
                : skippedBelowBase.length + ' rates are below the base rate ' + hotelBaseRate.toFixed(2) + ' and were not saved.';
            skippedBelowBase[0]?.focus();
            showToast(message, 'warning');
            refreshDirtyState();
            return;
        }

        setLoading(saveButton, true, 'Saving');
        try {
            const data = await postJson(saveUrl, { changes });
            validInputs.forEach(input => {
                input.dataset.original = String(input.value || '');
                input.classList.remove('rate-dirty', 'rate-below-base');
                input.removeAttribute('aria-invalid');
                input.removeAttribute('title');
                input.closest('.rate-value-cell')?.classList.remove('rate-dirty-cell');
            });
            refreshDirtyState();

            const hasServerSkipped = /below the base rate/i.test(data.message || '');
            const hasSkipped = skippedBelowBase.length > 0 || hasServerSkipped;
            let saveMessage = data.message || 'Rates saved.';
            if (skippedBelowBase.length > 0 && !hasServerSkipped) {
                saveMessage += skippedBelowBase.length === 1
                    ? ' 1 rate below the base rate ' + hotelBaseRate.toFixed(2) + ' was not saved.'
                    : ' ' + skippedBelowBase.length + ' rates below the base rate ' + hotelBaseRate.toFixed(2) + ' were not saved.';
            }
            showToast(saveMessage, hasSkipped ? 'warning' : 'success');

            // Re-read only the grid. This updates derived rates and restores any
            // below-base date to its persisted database value without a full page refresh.
            await refreshGrid({ preserveScroll: true, ignoreDirty: true });
        } catch (error) {
            showToast(error.message || 'Unable to save changes.', 'error');
        } finally {
            setLoading(saveButton, false);
            refreshDirtyState();
        }
    });


    // =============================================================
    // Category + Auto Update
    // =============================================================
    categoryPicker = createMultiPicker(categorySelect, 'Category', 'All Categories', () => categoryOptions, () => selectedCategories, async next => {
        const previous = selectedCategories;
        selectedCategories = next;
        // An initial URL may have loaded only one category. Fetch the full grid once.
        if (!gridIncludesAllCategories && !await refreshGrid({ preserveScroll: false })) {
            selectedCategories = previous;
        }
        refreshRatePlanOptions();
        syncAddressBar();
    });
    planPicker = createMultiPicker(ratePlanSelect, 'Rate Plan', 'All Rate Plans', () => planOptions, () => selectedPlans, async next => {
        selectedPlans = next;
        applyInventoryFilters();
    });

    autoUpdateButton?.addEventListener('click', async function () {
        if (!startInput?.value || !endInput?.value) {
            showToast('Please select Start Date and End Date.', 'warning');
            return;
        }
        if (gridRequestController) return;
        if (selectedCategories && selectedCategories.size > 1) {
            showToast('Auto Update supports one category or all categories. Select one or all categories first.', 'warning');
            return;
        }
        setLoading(autoUpdateButton, true, 'Starting');
        try {
            const data = await postJson(autoUpdateUrl, {
                startDate: startInput.value,
                endDate: endInput.value,
                categoryId: selectedCategories?.size === 1 ? [...selectedCategories][0] : ''
            });
            showToast(data.message || 'Auto Update started in background.', 'success');
        } catch (error) {
            showToast(error.message || 'Unable to start Auto Update.', 'error');
        } finally {
            setLoading(autoUpdateButton, false);
        }
    });

    // =============================================================
    // Two-month date range calendar
    // =============================================================
    const rangeDisplay = document.getElementById('inventoryRangeDisplay');
    const rangePopover = document.getElementById('inventoryRangePopover');
    const rangeText = document.getElementById('inventoryRangeText');
    const leftMonthLabel = document.getElementById('leftMonthLabel');
    const rightMonthLabel = document.getElementById('rightMonthLabel');
    const leftCalendarGrid = document.getElementById('leftCalendarGrid');
    const rightCalendarGrid = document.getElementById('rightCalendarGrid');
    const selectedRangeText = document.getElementById('selectedRangeText');
    let calendarLeftMonth = null;
    let draftRangeStart = null;
    let draftRangeEnd = null;

    function parseIsoDate(value) {
        if (!value) return null;
        const p = value.split('-').map(Number);
        if (p.length !== 3 || p.some(Number.isNaN)) return null;
        const date = new Date(p[0], p[1] - 1, p[2]);
        return Number.isNaN(date.getTime()) ? null : date;
    }
    function toIsoDate(date) {
        return date.getFullYear() + '-' + String(date.getMonth() + 1).padStart(2, '0') + '-' + String(date.getDate()).padStart(2, '0');
    }
    function sameDay(a, b) { return a && b && a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate(); }
    function dayTime(date) { return new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime(); }
    function monthStart(date) { return new Date(date.getFullYear(), date.getMonth(), 1); }
    function addMonths(date, amount) { return new Date(date.getFullYear(), date.getMonth() + amount, 1); }
    function formatDisplayDate(date) { return date ? String(date.getDate()).padStart(2, '0') + '/' + String(date.getMonth() + 1).padStart(2, '0') + '/' + date.getFullYear() : ''; }
    function monthTitle(date) { return date.toLocaleString('en-GB', { month: 'short', year: 'numeric' }); }

    function updateRangeText() {
        if (rangeText) rangeText.textContent = formatDisplayDate(parseIsoDate(startInput?.value)) + ' - ' + formatDisplayDate(parseIsoDate(endInput?.value));
    }
    function updateDraftRangeText() {
        if (!selectedRangeText) return;
        if (!draftRangeStart) { selectedRangeText.textContent = 'Select date range'; return; }
        selectedRangeText.textContent = formatDisplayDate(draftRangeStart) + ' - ' + (draftRangeEnd ? formatDisplayDate(draftRangeEnd) : 'Select end date');
    }
    function selectCalendarDate(date) {
        const clicked = new Date(date.getFullYear(), date.getMonth(), date.getDate());
        if (!draftRangeStart || draftRangeEnd) { draftRangeStart = clicked; draftRangeEnd = null; }
        else if (dayTime(clicked) < dayTime(draftRangeStart)) { draftRangeEnd = draftRangeStart; draftRangeStart = clicked; }
        else draftRangeEnd = clicked;
        renderDateRangeCalendars();
    }
    function renderMonth(gridElement, monthDate) {
        if (!gridElement) return;
        gridElement.innerHTML = '';
        const first = monthStart(monthDate);
        const firstVisible = new Date(first.getFullYear(), first.getMonth(), 1 - first.getDay());
        const month = first.getMonth();
        const now = new Date();
        const today = new Date(now.getFullYear(), now.getMonth(), now.getDate());
        for (let i = 0; i < 42; i++) {
            const current = new Date(firstVisible.getFullYear(), firstVisible.getMonth(), firstVisible.getDate() + i);
            const button = document.createElement('button');
            button.type = 'button';
            button.className = 'inventory-calendar-day';
            button.textContent = String(current.getDate());
            button.dataset.date = toIsoDate(current);
            if (current.getMonth() !== month) button.classList.add('outside-month');
            if (sameDay(current, today)) button.classList.add('today');
            const currentTime = dayTime(current);
            const startTime = draftRangeStart ? dayTime(draftRangeStart) : null;
            const endTime = draftRangeEnd ? dayTime(draftRangeEnd) : null;
            if (startTime !== null && endTime !== null && currentTime >= startTime && currentTime <= endTime) button.classList.add('range-fill');
            if (startTime !== null && currentTime === startTime) button.classList.add('range-start');
            if (endTime !== null && currentTime === endTime) button.classList.add('range-end');
            button.addEventListener('click', e => { e.preventDefault(); e.stopPropagation(); selectCalendarDate(current); });
            gridElement.appendChild(button);
        }
    }
    function renderDateRangeCalendars() {
        if (!calendarLeftMonth) calendarLeftMonth = monthStart(draftRangeStart || parseIsoDate(startInput?.value) || new Date());
        const right = addMonths(calendarLeftMonth, 1);
        if (leftMonthLabel) leftMonthLabel.textContent = monthTitle(calendarLeftMonth);
        if (rightMonthLabel) rightMonthLabel.textContent = monthTitle(right);
        renderMonth(leftCalendarGrid, calendarLeftMonth);
        renderMonth(rightCalendarGrid, right);
        updateDraftRangeText();
    }
    function openRangePopover() {
        if (!rangePopover || !rangeDisplay) return;
        draftRangeStart = parseIsoDate(startInput?.value);
        draftRangeEnd = parseIsoDate(endInput?.value);
        calendarLeftMonth = monthStart(draftRangeStart || new Date());
        renderDateRangeCalendars();
        rangePopover.hidden = false;
        rangeDisplay.setAttribute('aria-expanded', 'true');
    }
    function closeRangePopover() {
        if (!rangePopover || !rangeDisplay) return;
        rangePopover.hidden = true;
        rangeDisplay.setAttribute('aria-expanded', 'false');
    }

    rangeDisplay?.addEventListener('click', e => { e.preventDefault(); e.stopPropagation(); rangePopover?.hidden === false ? closeRangePopover() : openRangePopover(); });
    document.querySelectorAll('[data-calendar-shift]').forEach(button => button.addEventListener('click', e => {
        e.preventDefault(); e.stopPropagation();
        calendarLeftMonth = addMonths(calendarLeftMonth || new Date(), Number(button.dataset.calendarShift || 0));
        renderDateRangeCalendars();
    }));
    document.getElementById('rangeCloseButton')?.addEventListener('click', e => { e.preventDefault(); closeRangePopover(); });
    document.getElementById('rangeClearButton')?.addEventListener('click', e => { e.preventDefault(); draftRangeStart = null; draftRangeEnd = null; renderDateRangeCalendars(); });
    document.getElementById('rangeApplyButton')?.addEventListener('click', async function (event) {
        event.preventDefault();
        if (hasUnsavedRates()) { showToast('Save or cancel the changed rates before changing dates.', 'warning'); return; }
        if (!draftRangeStart) { showToast('Please select a start date.', 'warning'); return; }
        if (!draftRangeEnd) draftRangeEnd = new Date(draftRangeStart);
        const oldStart = startInput?.value || '';
        const oldEnd = endInput?.value || '';
        if (startInput) startInput.value = toIsoDate(draftRangeStart);
        if (endInput) endInput.value = toIsoDate(draftRangeEnd);
        updateRangeText();
        closeRangePopover();
        const refreshed = await refreshGrid({ preserveScroll: false });
        if (!refreshed) {
            if (startInput) startInput.value = oldStart;
            if (endInput) endInput.value = oldEnd;
            updateRangeText();
        }
    });
    document.addEventListener('click', event => {
        if (!rangePopover || rangePopover.hidden) return;
        const picker = document.getElementById('inventoryRangePicker');
        if (picker && !picker.contains(event.target)) closeRangePopover();
    });


    document.getElementById('inventorySearchButton')?.addEventListener('click', function () {
        refreshGrid({ preserveScroll: false });
    });

    filterForm?.addEventListener('submit', function (event) {
        event.preventDefault();
        refreshGrid({ preserveScroll: false });
    });

    page.querySelectorAll('[data-shift-days]').forEach(button => button.addEventListener('click', async function () {
        if (hasUnsavedRates()) {
            showToast('Save or cancel the changed rates before changing dates.', 'warning');
            return;
        }
        const shift = Number(button.dataset.shiftDays || 0);
        const oldStart = startInput?.value || '';
        const oldEnd = endInput?.value || '';
        const startDate = parseIsoDate(oldStart);
        const endDate = parseIsoDate(oldEnd);
        if (!startDate || !endDate || !shift) return;
        startDate.setDate(startDate.getDate() + shift);
        endDate.setDate(endDate.getDate() + shift);
        if (startInput) startInput.value = toIsoDate(startDate);
        if (endInput) endInput.value = toIsoDate(endDate);
        updateRangeText();
        const refreshed = await refreshGrid({ preserveScroll: false });
        if (!refreshed) {
            if (startInput) startInput.value = oldStart;
            if (endInput) endInput.value = oldEnd;
            updateRangeText();
        }
    }));

    // =============================================================
    // Restriction expand/collapse, lazy-loaded on first open
    // =============================================================
    const openGroupsKey = 'Availability.OpenRestrictionGroups.' + (page.dataset.hotel || 'current');
    const restrictionDefinitions = {
        min_stay_arrival: { label: 'Min Stay Arrival', boolean: false, min: 1, max: 999, field: 'minStayArrival' },
        min_stay_through: { label: 'Min Stay Through', boolean: false, min: 1, max: 999, field: 'minStayThrough' },
        max_stay: { label: 'Max Stay', boolean: false, min: 0, max: 999, field: 'maxStay' },
        booking_cutoff: { label: 'Booking Cutoff', boolean: false, min: 0, max: 365, field: 'bookingCutoff' },
        closed_to_arrival: { label: 'Closed To Arrival', boolean: true, min: 0, max: 1, field: 'closedToArrival' },
        closed_to_departure: { label: 'Closed To Departure', boolean: true, min: 0, max: 1, field: 'closedToDeparture' },
        stop_sell: { label: 'Stop Sell', boolean: true, min: 0, max: 1, field: 'stopSell' }
    };

    function groupKey(category, plan) { return (category || '') + '||' + (plan || ''); }
    function readOpenGroups() { try { return JSON.parse(sessionStorage.getItem(openGroupsKey) || '[]'); } catch { return []; } }
    function writeOpenGroups(groups) { try { sessionStorage.setItem(openGroupsKey, JSON.stringify(Array.from(new Set(groups)))); } catch { } }

    function setRestrictionGroup(category, plan, open) {
        const key = groupKey(category, plan);
        page.querySelectorAll('.restriction-row').forEach(row => {
            const matches = groupKey(row.dataset.category, row.dataset.restrictionPlan) === key;
            if (matches) row.hidden = !open;
        });
        page.querySelectorAll('.restriction-toggle').forEach(button => {
            if (groupKey(button.dataset.category, button.dataset.plan) === key) {
                button.classList.toggle('open', open);
                button.setAttribute('aria-expanded', open ? 'true' : 'false');
            }
        });
        const groups = readOpenGroups().filter(x => x !== key);
        if (open) groups.push(key);
        writeOpenGroups(groups);
    }

    function restrictionApiDateToIso(value) {
        const parts = String(value || '').split('/');
        if (parts.length !== 3) return '';
        return parts[2] + '-' + parts[1].padStart(2, '0') + '-' + parts[0].padStart(2, '0');
    }

    function restrictionRawValue(definition, shown) {
        if (!definition?.boolean) return String(shown ?? '');
        return String(shown || '').toLowerCase() === 'closed' ? '1' : '0';
    }

    function restrictionLoadingSelector(categoryId, planId) {
        return '.restriction-loading-placeholder[data-category="' + CSS.escape(categoryId) + '"][data-restriction-plan="' + CSS.escape(planId) + '"]';
    }

    function removeRestrictionLoadingRow(categoryId, planId) {
        page.querySelectorAll(restrictionLoadingSelector(categoryId, planId)).forEach(row => row.remove());
    }

    function insertRestrictionLoadingRow(toggle) {
        if (!toggle) return;
        const categoryId = toggle.dataset.category || '';
        const planId = toggle.dataset.plan || '';
        if (!categoryId || !planId) return;
        if (page.querySelector(restrictionLoadingSelector(categoryId, planId))) return;

        const rateRow = toggle.closest('tr');
        if (!rateRow || !rateRow.parentNode) return;
        const dateCount = page.querySelectorAll('.inventory-date-heading[data-date]').length;
        const tr = document.createElement('tr');
        tr.className = 'restriction-row restriction-loading-placeholder';
        tr.classList.toggle('inventory-plan-filter-hidden', !matchesFilters(categoryId, planId));
        tr.dataset.category = categoryId;
        tr.dataset.restrictionPlan = planId;
        tr.dataset.restriction = '__loading__';

        const label = document.createElement('th');
        label.className = 'sticky-col restriction-label';
        label.innerHTML = '<span class="restriction-tree">↳</span><span>Restrictions</span>';
        tr.appendChild(label);

        const cell = document.createElement('td');
        cell.colSpan = Math.max(1, dateCount);
        cell.className = 'restriction-loading-cell';
        cell.textContent = 'Loading restriction details…';
        tr.appendChild(cell);

        rateRow.parentNode.insertBefore(tr, rateRow.nextSibling);
    }

    function prefetchRestrictionRange(toggle) {
        if (!toggle || toggle.dataset.restrictionsLoaded === '1') return;
        const categoryId = toggle.dataset.category || '';
        const planId = toggle.dataset.plan || '';
        if (!categoryId || !planId) return;
        getRestrictionRangeData(
            categoryId,
            planId,
            startInput?.value || '',
            endInput?.value || ''
        ).catch(function () { });
    }

    async function ensureRestrictionRows(toggle) {
        if (!toggle) return false;
        if (toggle.dataset.restrictionsLoaded === '1') return true;
        if (toggle.dataset.restrictionsLoading === '1') return false;

        const categoryId = toggle.dataset.category || '';
        const planId = toggle.dataset.plan || '';
        const keys = String(toggle.dataset.restrictions || '').split(',').map(x => x.trim()).filter(Boolean);
        if (!categoryId || !planId || !keys.length) return false;

        toggle.dataset.restrictionsLoading = '1';
        try {
            const data = await getRestrictionRangeData(
                categoryId,
                planId,
                startInput?.value || '',
                endInput?.value || '');

            const rowsByDate = new Map();
            (data.rows || []).forEach(row => {
                const iso = restrictionApiDateToIso(row.date);
                if (iso) rowsByDate.set(iso, row);
            });

            const headers = Array.from(page.querySelectorAll('.inventory-date-heading[data-date]'));
            const rateRow = toggle.closest('tr');
            if (!rateRow) return false;
            const fragment = document.createDocumentFragment();
            const hotelToday = page.dataset.hotelToday || '';
            const canEdit = toggle.dataset.canRestriction === '1';
            const categoryName = toggle.dataset.categoryname || '';
            const planName = toggle.dataset.planname || '';

            keys.forEach(key => {
                const definition = restrictionDefinitions[key];
                if (!definition) return;

                const tr = document.createElement('tr');
                tr.className = 'restriction-row';
                tr.classList.toggle('inventory-plan-filter-hidden', !matchesFilters(categoryId, planId));
                tr.hidden = true;
                tr.dataset.restrictionPlan = planId;
                tr.dataset.category = categoryId;
                tr.dataset.restriction = key;

                const label = document.createElement('th');
                label.className = 'sticky-col restriction-label';
                label.innerHTML = '<span class="restriction-tree">↳</span><span>' + escapeHtml(definition.label) + '</span>';
                tr.appendChild(label);

                headers.forEach(header => {
                    const iso = header.dataset.date || '';
                    const apiRow = rowsByDate.get(iso) || {};
                    const shown = apiRow[definition.field] ?? (definition.boolean ? 'Open' : '—');
                    const raw = restrictionRawValue(definition, shown);
                    const isPast = hotelToday && iso < hotelToday;
                    const editable = canEdit && !isPast;

                    const td = document.createElement('td');
                    td.className = 'restriction-cell inventory-drag-cell';
                    if (header.classList.contains('weekend')) td.classList.add('weekend');
                    if (header.classList.contains('today')) td.classList.add('today');
                    if (key === 'stop_sell' && String(shown).toLowerCase() === 'closed') td.classList.add('stop-sell');
                    td.dataset.rowtype = key;
                    td.dataset.category = categoryId;
                    td.dataset.categoryname = categoryName;
                    td.dataset.plan = planId;
                    td.dataset.planname = planName;
                    td.dataset.date = iso;
                    td.dataset.current = raw;
                    td.dataset.key = key;
                    td.dataset.label = definition.label;
                    td.dataset.boolean = definition.boolean ? '1' : '0';
                    td.dataset.min = String(definition.min);
                    td.dataset.max = String(definition.max);
                    td.dataset.canRestriction = editable ? '1' : '0';

                    const button = document.createElement('button');
                    button.type = 'button';
                    button.className = 'restriction-cell-button';
                    button.tabIndex = -1;
                    button.disabled = !editable;
                    const span = document.createElement('span');
                    span.textContent = String(shown || '—');
                    button.appendChild(span);
                    td.appendChild(button);
                    const historyButton = document.createElement('button');
                    historyButton.type = 'button';
                    historyButton.className = 'restriction-history-button';
                    historyButton.setAttribute('aria-label', 'View restriction change history');
                    historyButton.title = 'Restriction change history';
                    historyButton.textContent = '↺';
                    td.appendChild(historyButton);
                    tr.appendChild(td);
                });

                fragment.appendChild(tr);
            });

            // Insert all restriction rows in one DOM operation. This avoids a layout
            // recalculation for every restriction row/date and makes expansion much faster.
            rateRow.parentNode.insertBefore(fragment, rateRow.nextSibling);

            removeRestrictionLoadingRow(categoryId, planId);
            toggle.dataset.restrictionsLoaded = '1';
            return true;
        } catch (error) {
            removeRestrictionLoadingRow(categoryId, planId);
            showToast(error.message || 'Unable to load restrictions.', 'error');
            return false;
        } finally {
            toggle.dataset.restrictionsLoading = '0';
        }
    }

    page.addEventListener('click', async event => {
        const toggle = event.target.closest?.('.restriction-toggle');
        if (!toggle) return;
        event.preventDefault();
        event.stopPropagation();

        const categoryId = toggle.dataset.category || '';
        const planId = toggle.dataset.plan || '';
        const opening = !toggle.classList.contains('open');

        if (!opening) {
            setRestrictionGroup(categoryId, planId, false);
            return;
        }

        // Open immediately. If data is not already in the client/server hot cache, show
        // one lightweight row instead of spinning the chevron while the user waits.
        if (toggle.dataset.restrictionsLoaded !== '1') {
            insertRestrictionLoadingRow(toggle);
        }
        setRestrictionGroup(categoryId, planId, true);

        const loaded = await ensureRestrictionRows(toggle);
        if (!loaded) {
            setRestrictionGroup(categoryId, planId, false);
            return;
        }
        setRestrictionGroup(categoryId, planId, true);
    });

    // Start loading on hover/focus so a normal click is usually instant.
    page.addEventListener('pointerover', event => {
        const toggle = event.target.closest?.('.restriction-toggle');
        if (toggle) prefetchRestrictionRange(toggle);
    });
    page.addEventListener('focusin', event => {
        const toggle = event.target.closest?.('.restriction-toggle');
        if (toggle) prefetchRestrictionRange(toggle);
    });

    function restoreRestrictionGroups() {
        readOpenGroups().forEach(async key => {
            const [category, plan] = String(key).split('||');
            if (!category || !plan) return;
            const toggle = Array.from(page.querySelectorAll('.restriction-toggle')).find(button =>
                button.dataset.category === category && button.dataset.plan === plan);
            if (!toggle) return;
            const loaded = await ensureRestrictionRows(toggle);
            if (loaded) setRestrictionGroup(category, plan, true);
        });
    }
    restoreRestrictionGroups();

    // =============================================================
    // Availability change log drawer
    // =============================================================
    const logOverlay = document.getElementById('availabilityLogModal');
    let currentLogRequest = 0;
    function setText(id, value) { const el = document.getElementById(id); if (el) el.textContent = value == null || value === '' ? '—' : String(value); }
    function escapeHtml(value) { return String(value ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;'); }
    function openLogDrawer() { logOverlay?.classList.add('is-open'); logOverlay?.setAttribute('aria-hidden', 'false'); document.body.classList.add('availability-log-open'); }
    function closeLogDrawer() { logOverlay?.classList.remove('is-open', 'availability-log-show-rate'); logOverlay?.setAttribute('aria-hidden', 'true'); document.body.classList.remove('availability-log-open'); }
    function showLogState(state) {
        ['availabilityLogLoading', 'availabilityLogError', 'availabilityLogEmpty', 'availabilityLogTimeline'].forEach(id => {
            const el = document.getElementById(id); if (el) el.hidden = id !== state;
        });
    }
    // Availability, rate and restriction history share a compact three-row card.
    // Full data stays available in hover titles; all values are HTML-escaped.
    const monthNames = ['Jan','Feb','Mar','Apr','May','Jun','Jul','Aug','Sep','Oct','Nov','Dec'];
    function prettyStayDate(value) {
        const match = String(value || '').match(/^(\d{4})-(\d{2})-(\d{2})/);
        if (!match) return String(value || '—');
        return Number(match[3]) + ' ' + (monthNames[Number(match[2]) - 1] || match[2]) + ' ' + match[1];
    }
    function formatStayRange(from, to) {
        if (!from && !to) return '—';
        if (!to || from === to) return prettyStayDate(from || to);
        return prettyStayDate(from) + ' – ' + prettyStayDate(to);
    }
    function compactLogTime(value) {
        const input = String(value || '').trim();
        // Display exactly the server-provided time; do not convert it to a browser timezone.
        const match = input.match(/^(\d{4})-(\d{2})-(\d{2})[ T](\d{2}:\d{2}(?::\d{2})?)/);
        if (!match) return input || '—';
        return Number(match[3]) + ' ' + (monthNames[Number(match[2]) - 1] || match[2]) + ' ' + match[1] + ', ' + match[4];
    }
    function friendlyRateSource(source) {
        const parts = String(source || '').split('/').map(x => x.trim()).filter(Boolean);
        const moduleName = {
            RatePlans: 'Rate Plans', Availability: 'Availability', BulkRateUpdate: 'Bulk Rate Update',
            YieldManagement: 'Yield Management', ReservationAPI: 'Reservation API', NewReservation: 'New Reservation'
        }[parts[0]] || (parts[0] || 'Not recorded');
        const derived = parts.some(x => /DerivedDailyRate/i.test(x));
        let actionLabel = 'Rate update';
        if (parts[0] === 'BulkRateUpdate') actionLabel = 'Bulk update';
        else if (parts[0] === 'YieldManagement' && parts.includes('NewReservation')) actionLabel = 'New Reservation';
        else if (parts[0] === 'YieldManagement' && parts.includes('ReservationAPI')) actionLabel = 'Reservation API';
        else {
            const actions = {
                CellRateUpdate: 'Cell edit', BulkRateUpdate: 'Bulk update',
                SimplePlanChange: 'Plan rate change', DerivedPlanChange: 'Derived rule change',
                SimplePlanDefault: 'Plan default', BaseRateChange: 'Base rate change',
                YieldRuleApplied: 'Yield rule applied', YieldRuleDisabled: 'Yield rule disabled'
            };
            const action = parts.slice(1).find(x => actions[x]);
            if (action) actionLabel = actions[action];
        }
        return moduleName + ' · ' + actionLabel + (derived ? ' (derived)' : '');
    }
    function renderCompactLogItem({ createdAt, value, type, kind, user, source, stay, pc, ip, more }) {
        const username = String(user || 'System');
        const sourceText = String(source || 'Not recorded');
        const stayText = String(stay || '—');
        const pcText = String(pc || '').trim();
        const ipText = String(ip || '').trim();
        const pcLabel = pcText && !/^unknown web client$/i.test(pcText) ? pcText : 'Not provided';
        const ipLabel = ipText || 'Not recorded';
        const valueText = String(value ?? '—');
        const actionText = String(type || 'Change');
        const tooltip = [createdAt, actionText, valueText, sourceText,
            'By ' + username, 'PC: ' + pcLabel, 'IP: ' + ipLabel, stayText, more || '']
            .filter(Boolean).join(' | ');
        return '<article class="availability-log-item rate-history-card availability-history-' +
            escapeHtml(kind || 'change') + '" title="' + escapeHtml(tooltip) + '">' +
            '<div class="rate-history-line rate-history-line-top"><time>' +
                escapeHtml(compactLogTime(createdAt)) + '</time>' +
                '<span class="rate-history-inline-prices"><strong class="rate-history-price">' +
                escapeHtml(valueText) + '</strong></span></div>' +
            '<div class="rate-history-line rate-history-line-action"><strong>' +
                escapeHtml(actionText) + '</strong><span>· ' + escapeHtml(sourceText) + '</span></div>' +
            '<div class="rate-history-line rate-history-line-meta"><span>By ' +
                escapeHtml(username) + '</span><span>PC: ' + escapeHtml(pcLabel) +
                '</span><span>IP: ' + escapeHtml(ipLabel) + '</span><span>' +
                escapeHtml(stayText) + '</span></div>' +
            '</article>';
    }
    function showCompactEntries(rows, mapper) {
        rows = Array.isArray(rows) ? rows : [];
        setText('availabilityLogCount', rows.length);
        if (!rows.length) { showLogState('availabilityLogEmpty'); return; }
        const timeline = document.getElementById('availabilityLogTimeline');
        if (!timeline) return;
        timeline.innerHTML = rows.map(mapper).join('');
        showLogState('availabilityLogTimeline');
    }
    function renderLogRows(rows) {
        const stay = document.getElementById('availabilityLogDate')?.textContent || '—';
        showCompactEntries(rows, row => {
            const prev = String(row.previousAvailability ?? '').trim();
            const current = String(row.availability ?? '—');
            return renderCompactLogItem({
                kind: row.isSuccess ? 'availability' : 'failed',
                createdAt: row.createdOn || ((row.logDate || '') + ' ' + (row.logTime || '')).trim(),
                value: prev ? prev + ' → ' + current : 'Availability: ' + current,
                type: row.isSuccess ? 'Availability updated' : 'Availability update failed',
                user: row.username || row.userId || 'System',
                source: 'Availability · Inventory', stay,
                pc: row.systemName, ip: row.ipAddress,
                more: row.httpStatus ? 'HTTP: ' + row.httpStatus : ''
            });
        });
    }
    function renderRateLogRows(rows) {
        showCompactEntries(rows, row => {
            const source = String(row.source || '');
            const isBaseChange = /RatePlans\s*\/\s*BaseRateChange/i.test(source);
            const isBulk = /^(BulkRateUpdate|Availability\s*\/\s*BulkRateUpdate)/i.test(source);
            const isDaily = /^Availability/i.test(source);
            const currency = String(row.currency || 'GBP').trim();
            const amount = value => value == null || !Number.isFinite(Number(value))
                ? '—' : Number(value).toFixed(2);
            const rateLabel = isBaseChange ? 'Plan rate' : 'Saved rate';
            const action = isBaseChange ? 'Plan default updated'
                : isBulk ? 'Bulk dated rate override'
                : isDaily ? 'Daily rate updated' : 'Rate updated';
            const username = String(row.username || row.userId || 'System').trim();
            // Do not invent a Windows PC name: browsers cannot disclose it.
            const pc = String(row.pc || '').trim();
            const ip = String(row.ipAddress || '').trim();
            const pcLabel = pc && !/^unknown web client$/i.test(pc) ? pc : 'Not provided';
            const ipLabel = ip || 'Not recorded';
            const range = formatStayRange(row.dateFrom, row.dateTo);
            const sourceText = friendlyRateSource(source);
            const rateText = rateLabel + ': ' + currency + ' ' + amount(row.rate);
            const baseText = row.baseRate == null ? '' : 'Base: ' + currency + ' ' + amount(row.baseRate);
            const tooltip = [action, sourceText, rateText, baseText, 'By: ' + username,
                'PC: ' + pcLabel, 'IP: ' + ipLabel, range].filter(Boolean).join(' | ');
            return '<article class="availability-log-item rate-history-card" title="' + escapeHtml(tooltip) + '">' +
                // Row 1: timestamp, saved rate, and optional base rate
                '<div class="rate-history-line rate-history-line-top"><time>' +
                    escapeHtml(compactLogTime(row.createdAt)) + '</time>' +
                    '<span class="rate-history-inline-prices"><strong class="rate-history-price">' +
                    escapeHtml(rateText) + '</strong>' +
                    (baseText ? '<span class="rate-history-base">' + escapeHtml(baseText) + '</span>' : '') +
                    '</span></div>' +
                // Row 2: action and source
                '<div class="rate-history-line rate-history-line-action"><strong>' +
                    escapeHtml(action) + '</strong><span>· ' + escapeHtml(sourceText) + '</span></div>' +
                // Row 3: user, real/available workstation, IP and affected date(s)
                '<div class="rate-history-line rate-history-line-meta"><span>By ' + escapeHtml(username) +
                    '</span><span>PC: ' + escapeHtml(pcLabel) + '</span><span>IP: ' +
                    escapeHtml(ipLabel) + '</span><span>' + escapeHtml(range) + '</span></div>' +
                '</article>';
        });
    }
    function renderRestrictionLogRows(rows) {
        showCompactEntries(rows, row => {
            const value = row.value == null || String(row.value) === '' ? '—' : String(row.value);
            const restriction = String(row.restriction || 'Restriction');
            return renderCompactLogItem({
                kind: 'restriction', createdAt: row.createdAt,
                value: value,
                type: restriction + ' updated', user: row.username || 'System',
                source: 'Availability · Restriction',
                stay: formatStayRange(row.dateFrom, row.dateTo),
                pc: row.pc, ip: row.ipAddress,
                more: row.daysText ? 'Selected weekdays: ' + row.daysText : ''
            });
        });
    }
    async function openRestrictionLog(cell) {
        if (!restrictionLogUrl) return;
        const { category: categoryId, plan: planId, key: restrictionKey, date } = cell.dataset;
        if (!categoryId || !planId || !restrictionKey || !date) return;
        const requestId = ++currentLogRequest;
        logOverlay?.classList.add('availability-log-show-rate');
        setText('availabilityLogTitle', 'Restriction Change History');
        setText('availabilityLogCategoryLabel', 'Room / Rate Plan');
        setText('availabilityLogDate', prettyStayDate(date));
        setText('availabilityLogCategory', (cell.dataset.categoryname || 'Room') + ' / ' + (cell.dataset.planname || 'Plan'));
        setText('availabilityLogSubtitle', prettyStayDate(date) + ' · ' +
            (cell.dataset.categoryname || 'Room') + ' · ' +
            (cell.dataset.planname || 'Plan') + ' · ' +
            (cell.dataset.label || restrictionKey));
        showLogState('availabilityLogLoading');
        openLogDrawer();
        try {
            const params = new URLSearchParams({ categoryId, planId, restrictionKey, date });
            const response = await fetch(restrictionLogUrl + '?' + params.toString(), { credentials: 'same-origin' });
            const data = await response.json();
            if (!response.ok || data?.ok === false) throw new Error(data?.message || 'Unable to load restriction history.');
            if (requestId === currentLogRequest) renderRestrictionLogRows(data.rows || []);
        } catch (error) {
            if (requestId !== currentLogRequest) return;
            const box = document.getElementById('availabilityLogError');
            if (box) box.textContent = error.message || 'Unable to load restriction history.';
            showLogState('availabilityLogError');
        }
    }
    async function openRateLog(cell) {
        const categoryId = cell.dataset.category || '';
        const planId = cell.dataset.plan || '';
        const categoryName = cell.dataset.categoryname || 'Room';
        const planName = cell.dataset.planname || 'Rate Plan';
        const date = cell.dataset.date || '';
        if (!categoryId || !planId || !date || !rateLogUrl) return;
        const requestId = ++currentLogRequest;
        setText('availabilityLogTitle', 'Rate Change History');
        setText('availabilityLogCategoryLabel', 'Room / Rate Plan');
        setText('availabilityLogDate', prettyStayDate(date));
        setText('availabilityLogCategory', categoryName + ' / ' + planName);
        setText('availabilityLogSubtitle', prettyStayDate(date) + ' · ' + categoryName + ' · ' + planName);
        logOverlay?.classList.add('availability-log-show-rate');
        setText('availabilityLogCount', '—');
        showLogState('availabilityLogLoading');
        openLogDrawer();
        try {
            const params = new URLSearchParams({ categoryId, planId, date });
            const response = await fetch(rateLogUrl + '?' + params.toString(), { credentials: 'same-origin' });
            const data = await response.json();
            if (!response.ok || data?.ok === false) throw new Error(data?.message || 'Unable to load rate history.');
            if (requestId === currentLogRequest) renderRateLogRows(data.rows || []);
        } catch (error) {
            if (requestId !== currentLogRequest) return;
            const box = document.getElementById('availabilityLogError');
            if (box) box.textContent = error.message || 'Unable to load rate history.';
            showLogState('availabilityLogError');
        }
    }
    async function openAvailabilityLog(cell) {
        const categoryId = cell.dataset.category || '';
        const categoryName = cell.dataset.categoryname || 'Availability';
        const date = cell.dataset.date || '';
        if (!categoryId || !date || !logUrl) return;
        const requestId = ++currentLogRequest;
        logOverlay?.classList.add('availability-log-show-rate');
        setText('availabilityLogTitle', 'Availability Change Log');
        setText('availabilityLogCategoryLabel', 'Category');
        setText('availabilityLogDate', prettyStayDate(date)); setText('availabilityLogCategory', categoryName);
        setText('availabilityLogSubtitle', prettyStayDate(date) + ' · ' + categoryName); setText('availabilityLogCount', '—');
        showLogState('availabilityLogLoading'); openLogDrawer();
        try {
            const response = await fetch(logUrl + '?categoryId=' + encodeURIComponent(categoryId) + '&date=' + encodeURIComponent(date), { credentials: 'same-origin' });
            const data = await response.json();
            if (!response.ok || data?.ok === false) throw new Error(data?.message || 'Unable to load change log.');
            if (requestId === currentLogRequest) renderLogRows(data.rows || []);
        } catch (error) {
            if (requestId !== currentLogRequest) return;
            const box = document.getElementById('availabilityLogError'); if (box) box.textContent = error.message || 'Unable to load availability change log.';
            showLogState('availabilityLogError');
        }
    }
    page.addEventListener('click', event => {
        const cell = event.target.closest?.('.availability-log-cell');
        if (!cell) return;
        event.preventDefault(); event.stopPropagation(); openAvailabilityLog(cell);
    });
    page.addEventListener('click', event => {
        const button = event.target.closest?.('.restriction-history-button');
        if (!button) return;
        const cell = button.closest('.restriction-cell');
        if (!cell) return;
        event.preventDefault(); event.stopPropagation();
        openRestrictionLog(cell);
    });
    // A history icon is provided inside every rate cell so single-click
    // rate editing and drag-to-bulk-edit continue to work unchanged.
    page.addEventListener('click', event => {
        const button = event.target.closest?.('.rate-history-button');
        const cell = button?.closest('.rate-value-cell') ||
            (!event.target.closest?.('.rate-cell-input') ? event.target.closest?.('.rate-value-cell') : null);
        if (!cell || !rateLogUrl) return;
        event.preventDefault();
        event.stopPropagation();
        openRateLog(cell);
    });
    document.getElementById('availabilityLogClose')?.addEventListener('click', closeLogDrawer);
    logOverlay?.addEventListener('click', event => { if (event.target === logOverlay) closeLogDrawer(); });

    // =============================================================
    // WebForms-style drag editor for rates and restrictions
    // =============================================================
    const bulkModal = document.getElementById('bulkEditorModal');
    const bulkSaveButton = document.getElementById('bulkSaveButton');
    const applyDerivedRestrictions = document.getElementById('bulkApplyDerivedRestrictions');
    const drag = { active: false, moved: false, start: null, current: null, cells: [] };
    let suppressCellClickUntil = 0;
    let previewTimer = null;

    function clearBulkSelection() {
        page.querySelectorAll('.inventory-drag-cell.bulk-selected').forEach(cell => cell.classList.remove('bulk-selected'));
    }
    function rowType(cell) { return cell?.dataset.rowtype || ''; }
    function isRateCell(cell) { return rowType(cell) === 'rate'; }
    function isRestrictionCell(cell) { return !!cell && rowType(cell) !== 'rate' && rowType(cell) !== 'availability' && rowType(cell) !== 'net'; }
    function canDragCell(cell) { return isRateCell(cell) ? cell.dataset.canBulk === '1' : isRestrictionCell(cell) && cell.dataset.canRestriction === '1'; }
    function cellValue(cell) {
        if (isRateCell(cell)) return String(cell.querySelector('.rate-cell-input')?.value || '').trim();
        return String(cell.dataset.current ?? cell.textContent ?? '').trim();
    }
    function sameDragGroup(a, b) {
        return a && b && rowType(a) === rowType(b) && a.dataset.category === b.dataset.category && a.dataset.plan === b.dataset.plan && a.closest('tr') === b.closest('tr');
    }
    function selectRangeTo(cell) {
        if (!drag.start || !sameDragGroup(drag.start, cell)) return;
        const rowCells = Array.from(drag.start.closest('tr').querySelectorAll('.inventory-drag-cell')).filter(c => sameDragGroup(drag.start, c));
        const a = rowCells.indexOf(drag.start), b = rowCells.indexOf(cell);
        if (a < 0 || b < 0) return;
        clearBulkSelection();
        drag.cells = rowCells.slice(Math.min(a, b), Math.max(a, b) + 1);
        drag.cells.forEach(c => c.classList.add('bulk-selected'));
        if (cell !== drag.start) drag.moved = true;
        drag.current = cell;
    }
    function selectedSummary(cells) {
        const values = Array.from(new Set(cells.map(cellValue).filter(Boolean)));
        if (!values.length) return '—';
        return values.length === 1 ? values[0] : 'Mixed (' + values.length + ' values)';
    }
    function prettyDate(iso) {
        const d = parseIsoDate(iso); if (!d) return iso;
        return d.toLocaleDateString('en-GB', { day: 'numeric', month: 'short', year: 'numeric' });
    }
    function openModal(modal) { if (modal) { modal.hidden = false; document.body.classList.add('inventory-modal-open'); } }
    function closeModal(modal) { if (modal) { modal.hidden = true; document.body.classList.remove('inventory-modal-open'); } }
    page.querySelectorAll('[data-close-modal]').forEach(button => button.addEventListener('click', () => {
        const modal = document.getElementById(button.dataset.closeModal);
        closeModal(modal);
        if (modal === bulkModal) clearBulkSelection();
    }));

    function setBulkWeekdaysAll() { page.querySelectorAll('.bulk-day').forEach(x => { x.checked = true; }); }
    function getBulkDays() { return Array.from(page.querySelectorAll('.bulk-day:checked')).map(x => Number(x.value)); }
    function configureRestrictionEditor(type, summary) {
        document.getElementById('bulkRateEditor').hidden = true;
        document.getElementById('bulkRestrictionEditor').hidden = false;
        const boolWrap = document.getElementById('bulkRestrictionBooleanWrap');
        const numberWrap = document.getElementById('bulkRestrictionNumberWrap');
        const cutoffEditor = document.getElementById('bulkCutoffEditor');
        const boolTypes = ['closed_to_arrival', 'closed_to_departure', 'stop_sell'];
        const isBool = boolTypes.includes(type), isCutoff = type === 'booking_cutoff';
        boolWrap.hidden = !isBool; numberWrap.hidden = isBool || isCutoff; cutoffEditor.hidden = !isCutoff;
        const cutoffMeaning = document.getElementById('bookingCutoffMeaning');
        if (cutoffMeaning) cutoffMeaning.hidden = !isCutoff;
        setText('bulkRestrictionValueLabel', ({ min_stay_arrival: 'Min Stay Arrival', min_stay_through: 'Min Stay Through', max_stay: 'Max Stay' })[type] || 'Value');
        if (isBool) document.getElementById('bulkRestrictionBoolean').value = String(summary).toLowerCase() === 'closed' || summary === '1' ? 'true' : 'false';
        if (!isBool && !isCutoff) {
            const input = document.getElementById('bulkRestrictionNumber');
            input.min = type === 'max_stay' ? '0' : '1'; input.max = '999';
            input.value = /^\d+$/.test(String(summary)) ? summary : '';
        }
        if (isCutoff) setText('bulkRestrictionHint', 'Booking Cutoff controls last-minute arrivals. A custom 3-day cutoff set on 29 Oct covers 29–31 Oct for the selected rate plan. Following dates do not need their own cutoff value; each day is closed when it falls inside the hotel-date cutoff window. Default uses the rate plan setting; Disabled overrides it for these dates.');
        else if (isBool) setText('bulkRestrictionHint', 'Closed applies the manual restriction. Open removes it for the selected dates.');
        else setText('bulkRestrictionHint', type === 'max_stay' ? '0 removes the maximum stay restriction.' : 'Enter a whole number of nights.');
    }

    async function loadRestrictionDetails() {
        const categoryId = document.getElementById('bulkCategory')?.value || '';
        const planId = document.getElementById('bulkPlan')?.value || '';
        const startDate = document.getElementById('bulkStart')?.value || '';
        const endDate = document.getElementById('bulkEnd')?.value || '';
        const type = document.getElementById('bulkUpdateType')?.value || '';
        const loading = document.getElementById('bulkDetailsLoading');
        if (loading) loading.textContent = 'Loading selected dates...';
        try {
            const data = await getRestrictionRangeData(categoryId, planId, startDate, endDate);
            const rows = data.rows || [];
            if (loading) loading.textContent = rows.length + ' date(s) loaded.';
            const body = document.getElementById('bulkRestrictionDetailsBody');
            if (body) body.innerHTML = rows.length ? rows.map(r => '<tr><td>' + escapeHtml(r.date) + '</td><td>' + escapeHtml(r.minStayArrival) + '</td><td>' + escapeHtml(r.minStayThrough) + '</td><td>' + escapeHtml(r.maxStay) + '</td><td>' + escapeHtml(r.closedToArrival) + '</td><td>' + escapeHtml(r.closedToDeparture) + '</td><td>' + escapeHtml(r.stopSell) + '</td></tr>').join('') : '<tr><td colspan="7">No rows.</td></tr>';
            const summary = data.summary?.[type];
            if (summary) setText('bulkCurrentValue', summary);
            if (type === 'booking_cutoff' && summary) {
                const mode = document.getElementById('bulkCutoffMode');
                const days = document.getElementById('bulkCutoffDays');
                if (/^default/i.test(summary)) mode.value = 'default';
                else if (/disabled/i.test(summary)) mode.value = 'disabled';
                else { mode.value = 'custom'; const match = String(summary).match(/\d+/); days.value = match ? match[0] : ''; }
                updateCutoffEditor();
            }
        } catch (error) {
            if (loading) loading.textContent = error.message || 'Restriction details could not be loaded.';
        }
    }

    function updateCutoffEditor() {
        const help = document.getElementById('bookingCutoffMeaning');
        if (help) help.hidden = document.getElementById('bulkCutoffEditor')?.hidden !== false;
        const mode = document.getElementById('bulkCutoffMode')?.value || 'default';
        const wrap = document.getElementById('bulkCutoffDaysWrap');
        if (wrap) wrap.hidden = mode !== 'custom';
    }
    document.getElementById('bulkCutoffMode')?.addEventListener('change', updateCutoffEditor);

    async function previewBulkRate() {
        const baseRate = Number(document.getElementById('bulkBaseRate')?.value || 0);
        const body = document.getElementById('bulkPreviewTbody');
        if (!body) return;
        const input = document.getElementById('bulkBaseRate');
        if (!input || !input.value.trim()) {
            body.innerHTML = '<tr><td colspan="4">Enter Base Rate to preview.</td></tr>';
            return;
        }
        const validationMessage = checkBulkBaseRateInput();
        if (validationMessage) {
            body.innerHTML = '<tr><td colspan="4" class="bulk-error">' + escapeHtml(validationMessage) + '</td></tr>';
            return;
        }
        body.innerHTML = '<tr><td colspan="4">Loading preview...</td></tr>';
        try {
            const data = await postJson(bulkPreviewUrl, {
                categoryId: document.getElementById('bulkCategory')?.value || '',
                planId: document.getElementById('bulkPlan')?.value || '',
                startDate: document.getElementById('bulkStart')?.value || '',
                endDate: document.getElementById('bulkEnd')?.value || '',
                baseRate: baseRate,
                days: getBulkDays()
            });
            body.innerHTML = (data.rows || []).map(row => {
                const adj = Number(row.adjustment || 0);
                const adjText = String(row.changeType).toLowerCase() === 'percentage' ? (adj >= 0 ? '+' : '') + adj.toFixed(0) + '%' : (adj >= 0 ? '+' : '') + adj.toFixed(2);
                return '<tr><td><span class="bulk-plan-badge ' + (row.isParent ? '' : 'derived') + '">' + (row.isParent ? 'Parent' : 'Derived') + '</span> ' + escapeHtml(row.planName || row.planId) + '</td><td>' + escapeHtml(adjText) + '</td><td>' + escapeHtml(row.changeType || '—') + '</td><td class="bulk-rate-result">' + escapeHtml((row.currency ? row.currency + ' ' : '') + Number(row.newRate).toFixed(2)) + '</td></tr>';
            }).join('') || '<tr><td colspan="4">No preview rows.</td></tr>';
        } catch (error) { body.innerHTML = '<tr><td colspan="4" class="bulk-error">' + escapeHtml(error.message) + '</td></tr>'; }
    }
    document.getElementById('bulkBaseRate')?.addEventListener('input', function () {
        checkBulkBaseRateInput();
        window.clearTimeout(previewTimer);
        previewTimer = window.setTimeout(previewBulkRate, 250);
    });

    async function openBulkEditor(cells) {
        if (!cells?.length) return;
        const first = cells[0];
        const type = rowType(first);
        const dates = cells.map(c => c.dataset.date).filter(Boolean).sort();
        const startDate = dates[0], endDate = dates[dates.length - 1];
        document.getElementById('bulkCategory').value = first.dataset.category || '';
        document.getElementById('bulkPlan').value = first.dataset.plan || '';
        document.getElementById('bulkStart').value = startDate || '';
        document.getElementById('bulkEnd').value = endDate || '';
        document.getElementById('bulkUpdateType').value = type;
        setText('bulkCategoryPill', first.dataset.categoryname || 'Category');
        setText('bulkPlanPill', first.dataset.planname || 'Plan');
        setText('bulkDatesPretty', prettyDate(startDate) + (startDate === endDate ? '' : ' → ' + prettyDate(endDate)));
        const summary = selectedSummary(cells);
        setText('bulkCurrentValue', summary);
        setBulkWeekdaysAll();
        const title = document.getElementById('bulkEditorTitle');
        if (isRateCell(first)) {
            if (title) title.textContent = 'Bulk Rate Update';
            document.getElementById('bulkRateEditor').hidden = false;
            document.getElementById('bulkRestrictionEditor').hidden = true;
            const baseInput = document.getElementById('bulkBaseRate');
            baseInput.value = '';
            baseInput.min = minBulkBaseRate.toFixed(2);
            baseInput.setCustomValidity('');
            baseInput.removeAttribute('aria-invalid');
            document.getElementById('bulkPreviewTbody').innerHTML = '<tr><td colspan="4">Enter Base Rate to preview.</td></tr>';
            if (bulkSaveButton) bulkSaveButton.textContent = 'Save Rates';
        } else {
            if (title) title.textContent = 'Bulk Restriction Update';
            configureRestrictionEditor(type, summary);
            // The user must opt in on each new restriction edit.
            if (applyDerivedRestrictions) applyDerivedRestrictions.checked = false;
            if (bulkSaveButton) bulkSaveButton.textContent = 'Save Restriction';
        }
        openModal(bulkModal);
        if (!isRateCell(first)) await loadRestrictionDetails();
    }

    function finishDrag() {
        if (!drag.active) return;
        drag.active = false;
        const cells = drag.cells.slice();
        const wasMoved = drag.moved;
        const first = drag.start;
        drag.start = drag.current = null; drag.cells = []; drag.moved = false;
        if (!cells.length) { clearBulkSelection(); return; }
        if (!wasMoved && isRateCell(first)) {
            clearBulkSelection();
            const input = first.querySelector('.rate-cell-input:not(:disabled)');
            if (input) { input.focus(); try { input.select(); } catch { } }
            return;
        }
        suppressCellClickUntil = Date.now() + 350;
        openBulkEditor(cells);
    }

    page.addEventListener('mousedown', function (event) {
        if (event.button !== 0 || event.target.closest?.('.restriction-toggle') || event.target.closest?.('.rate-history-button') || event.target.closest?.('.restriction-history-button')) return;
        const cell = event.target.closest?.('.inventory-drag-cell');
        if (!cell || !canDragCell(cell)) return;
        drag.active = true; drag.moved = false; drag.start = cell; drag.current = cell; drag.cells = [cell];
        clearBulkSelection(); cell.classList.add('bulk-selected');
        event.preventDefault();
    }, true);
    page.addEventListener('mouseover', function (event) {
        if (!drag.active || !drag.start) return;
        const cell = event.target.closest?.('.inventory-drag-cell');
        if (cell && sameDragGroup(drag.start, cell)) selectRangeTo(cell);
    }, true);
    document.addEventListener('mouseup', finishDrag, true);
    page.addEventListener('click', function (event) {
        if (Date.now() < suppressCellClickUntil) { const cell = event.target.closest?.('.inventory-drag-cell'); if (cell) { event.preventDefault(); event.stopPropagation(); } }
    }, true);

    bulkSaveButton?.addEventListener('click', async function () {
        const type = document.getElementById('bulkUpdateType')?.value || '';
        const categoryId = document.getElementById('bulkCategory')?.value || '';
        const planId = document.getElementById('bulkPlan')?.value || '';
        const startDate = document.getElementById('bulkStart')?.value || '';
        const endDate = document.getElementById('bulkEnd')?.value || '';
        const days = getBulkDays();
        if (!days.length) { showToast('Select at least one weekday.', 'warning'); return; }
        if (type === 'rate') {
            const validationMessage = checkBulkBaseRateInput();
            const input = document.getElementById('bulkBaseRate');
            if (validationMessage || !input?.checkValidity()) {
                input?.focus();
                input?.reportValidity();
                showToast(validationMessage || 'Enter a valid Base Rate.', 'warning');
                return;
            }
        }
        try {
            let data;
            if (type === 'rate') {
                setLoading(bulkSaveButton, true, 'Saving');
                const baseRate = Number(document.getElementById('bulkBaseRate')?.value || 0);
                if (!(baseRate > 0)) throw new Error('Enter Base Rate.');
                data = await postJson(bulkRateSaveUrl, { categoryId, planId, startDate, endDate, baseRate, days });
            } else {
                let value;
                if (['closed_to_arrival', 'closed_to_departure', 'stop_sell'].includes(type)) {
                    value = document.getElementById('bulkRestrictionBoolean')?.value || 'false';
                } else if (type === 'booking_cutoff') {
                    const mode = document.getElementById('bulkCutoffMode')?.value || 'default';
                    if (mode === 'custom') {
                        const custom = String(document.getElementById('bulkCutoffDays')?.value || '').trim();
                        if (!/^\d+$/.test(custom) || Number(custom) < 1 || Number(custom) > 365) throw new Error('Enter Booking Cutoff days from 1 to 365.');
                        value = custom;
                    } else value = mode;
                } else {
                    value = String(document.getElementById('bulkRestrictionNumber')?.value || '').trim();
                    if (!/^\d+$/.test(value)) throw new Error('Enter a valid whole number.');
                }
                // Checkbox is the explicit opt-in; unchecked must NEVER propagate to derived plans.
                const confirmDerivedUpdate = !!applyDerivedRestrictions?.checked;
                setLoading(bulkSaveButton, true, 'Saving');
                data = await postJson(bulkRestrictionSaveUrl, { categoryId, planId, restrictionKey: type, startDate, endDate, value, days, confirmDerivedUpdate });
                restrictionRangeCache.clear();
                setRestrictionGroup(categoryId, planId, true);
            }
            showToast(data.message || 'Changes saved.', 'success');
            closeModal(bulkModal); clearBulkSelection();
            await refreshGrid({ preserveScroll: true, ignoreDirty: true });
        } catch (error) {
            showToast(error.message || 'Unable to save bulk changes.', 'error');
        } finally { setLoading(bulkSaveButton, false); }
    });

    document.addEventListener('keydown', event => {
        if (event.key === 'Escape') { closeLogDrawer(); if (bulkModal && !bulkModal.hidden) { closeModal(bulkModal); clearBulkSelection(); } closeRangePopover(); }
    });

    // A bulk restriction save in another tab must not leave the expanded grid stale.
    const restrictionChangeKey = 'Availability.RestrictionsChanged.' + (page.dataset.hotel || 'current');
    let restrictionRefreshPending = false;
    async function refreshAfterRestrictionChange() {
        if (!restrictionRefreshPending || document.visibilityState === 'hidden') return;
        if (hasUnsavedRates()) {
            showToast('Restrictions changed. Save or cancel your rate edits, then refresh Inventory.', 'warning');
            return;
        }
        restrictionRefreshPending = false;
        if (!await refreshGrid({ preserveScroll: true })) restrictionRefreshPending = true;
    }
    window.addEventListener('storage', event => {
        if (event.key !== restrictionChangeKey || !event.newValue) return;
        restrictionRangeCache.clear();
        restrictionRefreshPending = true;
        void refreshAfterRestrictionChange();
    });
    document.addEventListener('visibilitychange', () => { void refreshAfterRestrictionChange(); });
    window.addEventListener('pageshow', event => {
        if (!event.persisted) return;
        restrictionRefreshPending = true;
        void refreshAfterRestrictionChange();
    });

    window.addEventListener('beforeunload', function (event) {
        if (!getDirtyInputs().length) return;
        event.preventDefault(); event.returnValue = '';
    });

    refreshRatePlanOptions();
    refreshDirtyState();
    updateRangeText();
})();
