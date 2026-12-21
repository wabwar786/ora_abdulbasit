(() => {
    'use strict';

    const app = document.getElementById('checkinApp');
    if (!app) return;

    const $ = (selector, root = document) => root.querySelector(selector);
    const $$ = (selector, root = document) => Array.from(root.querySelectorAll(selector));
    const byId = id => document.getElementById(id);
    const token = $('#antiForgeryForm input[name="__RequestVerificationToken"]')?.value || '';

    const state = (() => {
        try { return JSON.parse(byId('checkinInitialState')?.textContent || '{}'); }
        catch { return {}; }
    })();

    const urls = {
        search: '/CheckIn/Search',
        reservationState: '/CheckIn/ReservationState',
        guestSuggestions: '/CheckIn/GuestSuggestions',
        guestByContact: '/CheckIn/GuestByContact',
        cities: '/CheckIn/Cities',
        chargeTypes: '/CheckIn/ChargeTypes',
        rooms: '/CheckIn/Rooms',
        ratePlans: '/CheckIn/RatePlans',
        rateQuote: '/CheckIn/RateQuote',
        saveGuest: '/CheckIn/SaveGuest',
        updateGuest: '/CheckIn/UpdateGuest',
        updateGuestNameQuick: '/CheckIn/UpdateGuestName',
        addCharge: '/CheckIn/AddCharge',
        deleteCharge: '/CheckIn/DeleteCharge',
        updateRate: '/CheckIn/UpdateChargeRate',
        updateDiscount: '/CheckIn/UpdateChargeDiscount',
        updateGuestName: '/CheckIn/UpdateChargeGuestName',
        roomChangeOptions: '/CheckIn/RoomChangeOptions',
        changeRoom: '/CheckIn/ChangeRoom',
        recordPayment: '/CheckIn/RecordPayment',
        refundPayment: '/CheckIn/RefundPayment',
        completeCheckIn: '/CheckIn/CompleteCheckIn',
        undoCheckIn: '/CheckIn/UndoCheckIn',
        undoCheckoutRooms: '/CheckIn/UndoCheckoutRooms',
        undoCheckout: '/CheckIn/UndoCheckout',
        checkOut: '/CheckIn/CheckOut',
        checkoutRooms: '/CheckIn/CheckoutRooms',
        companyCredit: '/CheckIn/CompanyCredit',
        extend: '/CheckIn/Extend',
        applyDiscount: '/CheckIn/ApplyDiscount',
        laundryCategories: '/CheckIn/LaundryCategories',
        laundryItems: '/CheckIn/LaundryItems',
        addLaundry: '/CheckIn/AddLaundry',
        deleteLaundry: '/CheckIn/DeleteLaundry',
        securityMovement: '/CheckIn/SecurityMovement',
        addCompany: '/CheckIn/AddCompany',
        deleteCompany: '/CheckIn/DeleteCompany',
        addSource: '/CheckIn/AddSource',
        deleteSource: '/CheckIn/DeleteSource',
        paymentAudit: '/CheckIn/PaymentAudit',
        stripeCreate: '/CheckIn/Stripe/Create',
        stripeProcess: '/CheckIn/Stripe/Process',
        stripeStatus: '/CheckIn/Stripe/Status',
        stripeCancel: '/CheckIn/Stripe/Cancel',
        stripeCheckout: '/CheckIn/Stripe/Checkout',
        stripeCheckoutStatus: '/CheckIn/Stripe/CheckoutStatus',
        cloverPay: '/CheckIn/Clover/Pay',
        fbrApplyTaxMode: '/CheckIn/Fbr/ApplyTaxMode',
        fbrPost: '/CheckIn/Fbr/Post'
    };

    let currency = app.dataset.currency || state.currency || '£';
    let currencyCode = (app.dataset.currencyCode || state.currencyCode || 'GBP').toLowerCase();
    let regId = (app.dataset.regId || state.reservationId || '').trim();
    let visitId = (app.dataset.visitId || state.visitId || '').trim();
    let currentPaymentIntentId = '';
    let terminalHandoffReady = false;
    let cardSecurityMode = false;
    let pendingSecurityId = 0;
    let pendingSecurityMethod = '';
    let pendingSecurityPaymentIntentId = '';
    let pendingSecurityChargeId = '';
    let currentCardProvider = app.dataset.stripe === '1' ? 'stripe' : 'clover';
    let currentCardMode = 'terminal';
    let manualCheckoutWindow = null;
    let manualCheckoutPoll = 0;
    let manualCheckoutContext = null;
    let searchTimer = 0;
    let searchAbortController = null;
    const searchCache = new Map();
    const cityCache = new Map();
    // Do not submit an incomplete city while reservation/country options load.
    let pendingCityLoadPromise = Promise.resolve();
    let updatingGuestInfo = false;

    // Rate plans are loaded once when the page starts, then served from memory when
    // the user changes room category. This removes the visible category-change delay.
    const ratePlanCache = new Map();
    let allRatePlansPromise = null;

    let reservationStateAbortController = null;
    let roomLookupAbortController = null;
    let roomDateRefreshTimer = 0;
    let roomAvailabilityRefreshVersion = 0;
    let calendarView = null;
    let calendarStage = 0;
    let calendarHoverDate = null;
    let confirmResolver = null;
    let inputResolver = null;
    let quickNameSaving = false;
    let quickNameQueued = false;
    let lastQuickNameSnapshot = '';
    let dateTaxResolver = null;

    // User-selected payment method must survive an AJAX reservation refresh.
    // The stored value in PaymentsUpdateTB can be empty ("Select") until paid.
    let pendingPaymentMethod = null;
    let pendingPaymentMethodRegId = '';
    let creditLookupVersion = 0;
    let creditPreferenceContext = '';
    let creditOptedOut = false;
    let previousReceiptMethod = '';
    let fbrTaxMethodVersion = 0;
    let fbrTaxMethodQueue = Promise.resolve();

    const money = value => `${currency}${Number(value || 0).toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;
    const amountOnly = value => Number(value || 0).toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const toNumber = value => {
        const n = Number(value);
        return Number.isFinite(n) ? n : 0;
    };
    const esc = value => String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

    function base64Url(value) {
        const bytes = new TextEncoder().encode(String(value ?? ''));
        let binary = '';
        for (const b of bytes) binary += String.fromCharCode(b);
        return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '');
    }

    function openSharedRecordPayment(preferredMethod = '') {
        if (!window.RecordPayment || typeof window.RecordPayment.open !== 'function') {
            message('Record Payment component is not loaded.', 'error');
            return;
        }
        const currentRegId = String(regId || '').trim();
        if (!currentRegId) {
            message('Select or save the reservation before taking payment.', 'error');
            return;
        }

        const guest = state.guest || {};
        const guestName = [byId('firstName')?.value || guest.firstName, byId('lastName')?.value || guest.lastName]
            .filter(Boolean).join(' ').trim() || 'Guest';
        const roomNo = String(guest.roomNo || state.charges?.find?.(x => String(x.description || '').toLowerCase() === 'room rent')?.roomNo || '').trim();
        const balance = toNumber(byId('balance')?.textContent || state.totals?.remaining || 0);
        const arrival = String(byId('checkIn')?.value || guest.arrivalDate || '').slice(0, 10);
        const departure = String(byId('checkOut')?.value || guest.departureDate || '').slice(0, 10);
        const cardAllowed = app.dataset.cardPermission === '1';
        const stripeConfigured = app.dataset.stripe === '1';
        const pdqConfigured = app.dataset.stripe === '1' || app.dataset.clover === '1';

        window.RecordPayment.open({
            regId: currentRegId,
            visitId: visitId || '',
            roomNo,
            guestName,
            balance,
            currencySymbol: currency || '£',
            currencyCode: String(currencyCode || 'GBP').toUpperCase(),
            hotelId: String(state.hotelId || '').trim(),
            userId: String(state.userId || '').trim(),
            arrival,
            departure,
            source: visitId ? 'GI' : 'NR',
            status: String(state.reservationStatus || ''),
            showOnlineCard: cardAllowed && stripeConfigured,
            showPdqPayment: cardAllowed && pdqConfigured,
            preferredMethod,
            defaultMethod: preferredMethod === 'online' ? 'Card' : (receiptPaymentMethod() || 'Cash'),
            urls: {
                recordPaymentUrl: urls.recordPayment,
                pdqUrl: app.dataset.terminalUrl || '/TerminalCardPayment.aspx'
            },
            onCompleted: () => {
                // Keep the currently selected guest when refreshing after a payment.
                const url = new URL(window.location.href);
                url.searchParams.delete('RI');
                url.searchParams.set('q', currentRegId);
                window.history.replaceState(window.history.state, '', url.toString());
                window.location.reload();
            }
        });
    }

    function openPdqPaymentLikeWebForms() {
        const hotelId = String(state.hotelId || '').trim();
        const currentRegId = String(regId || '').trim();
        if (!hotelId || !currentRegId) {
            message('Missing hotel or reservation ID.', 'error');
            return false;
        }

        const paidEl = byId('paidAmount');
        const major = toNumber(paidEl?.value || 0);
        if (major <= 0) {
            message('Paid Amount must be greater than 0.', 'error');
            paidEl?.focus();
            return false;
        }

        const minor = Math.round(major * 100);
        const fullName = [byId('firstName')?.value || '', byId('lastName')?.value || '']
            .map(x => x.trim()).filter(Boolean).join(' ');
        const arrival = byId('checkIn')?.value || '';
        const departure = byId('checkOut')?.value || '';
        const ccy = String(currencyCode || state.currencyCode || 'GBP').toUpperCase();
        const userId = String(state.userId || '').trim();
        const returnUrl = window.location.href;
        const majorStr = (minor / 100).toFixed(2);

        // Same WebForms behavior: once the PDQ amount has been handed to the
        // TerminalCardPayment popup, reset the page Paid Amount field to zero.
        if (paidEl) paidEl.value = '0';

        const query = [
            ['hotelId', hotelId],
            ['regId', currentRegId],
            ['visitId', visitId || ''],
            ['fullName', fullName],
            ['amount', String(minor)],
            ['currency', ccy],
            ['arrival', arrival],
            ['departure', departure],
            ['grandTotal', majorStr],
            ['payable', majorStr],
            ['advancePaid', '0'],
            ['status', 'check in'],
            ['src', 'NR'],
            ['userid', userId],
            ['returnUrl', returnUrl]
        ].map(([k, v]) => `${k}=${encodeURIComponent(base64Url(v))}`).join('&');

        const terminalUrl = String(app.dataset.terminalUrl || 'TerminalCardPayment.aspx').trim();
        const popup = window.open(`${terminalUrl}?${query}`, 'pdq', 'width=500,height=720');
        if (!popup) message('Please allow pop-ups to open the PDQ payment window.', 'error');
        return false;
    }
    const iso = value => {
        if (!value) return '';
        const d = value instanceof Date ? value : new Date(value);
        if (Number.isNaN(d.getTime())) return '';
        return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
    };
    const parseIso = value => {
        if (!value) return null;
        const parts = String(value).split('-').map(Number);
        if (parts.length !== 3 || parts.some(Number.isNaN)) return null;
        return new Date(parts[0], parts[1] - 1, parts[2]);
    };
    const formatDate = value => {
        const d = parseIso(value);
        return d ? d.toLocaleDateString('en-GB', { day: '2-digit', month: 'short', year: 'numeric' }) : '';
    };

    const formatDateTime = value => {
        if (!value) return '—';
        const d = new Date(value);
        if (Number.isNaN(d.getTime())) return String(value);
        return d.toLocaleString('en-GB', {
            day: '2-digit', month: 'short', year: 'numeric',
            hour: '2-digit', minute: '2-digit', hour12: false
        }).replace(',', '');
    };

    const isGroup = () => (byId('reservationType')?.value || '').toLowerCase() === 'group';
    const dateMode = () => isGroup() ? (byId('reservationDateMode')?.value || 'groupSame') : 'single';
    const normalizedStayStatus = String(state.reservationStatus || '').trim().toLowerCase().replace(/[_-]+/g, ' ').replace(/\s+/g, ' ');
    const activeStayAllowsDateEdit = ['reservation', 'reserved', 'provisional', 'check in', 'checkin', 'checked in'].includes(normalizedStayStatus);
    // Active reservations and checked-in stays can always open the main Stay Dates picker.
    // This intentionally overrides older server-side type/shape locks that were preventing
    // multi-room active stays from being extended or shortened from this page.
    let canEditDates = (state.canEditDates !== false || activeStayAllowsDateEdit) && state.hasMixedRoomDates !== true;
    let loadedStayArrival = byId('checkIn')?.value || '';
    let loadedStayDeparture = byId('checkOut')?.value || '';

    function statusKey(value) {
        return String(value || '').trim().toLowerCase().replace(/[^a-z0-9]+/g, '');
    }

    function isCheckedOutReadOnly(value = state.reservationStatus) {
        const key = statusKey(value);
        return key === 'checkout' || key === 'checkedout';
    }

    function applyCheckedOutReadOnlyUi(statusValue = state.reservationStatus) {
        const checkedOut = isCheckedOutReadOnly(statusValue);
        const allowGuestEdit = checkedOut && state.canEditCheckedOutGuest === true && state.canUpdateGuest === true;
        const allowServiceAdjustment = checkedOut && state.canAddCheckedOutService === true;
        app.dataset.checkedOutReadonly = checkedOut ? '1' : '0';
        // Never make a checked-out reservation eligible for new room assignments.
        byId('chargeCategory')?.querySelectorAll('option').forEach(option => {
            if (option.value && option.value !== 'Services') option.disabled = checkedOut;
        });
        if (checkedOut && allowServiceAdjustment && byId('chargeCategory')?.value !== 'Services') {
            byId('chargeCategory').value = 'Services';
            updateChargeMode();
        }

        // Checked-out guests: Edit Details After Checkout + Update Guest Info.
        // The server repeats this permission check on every update request.
        const editableGuestFields = new Set([
            'firstName', 'lastName', 'phone', 'email', 'passportNo', 'vatNo',
            'country', 'city', 'address', 'source', 'company'
        ]);
        const guestGrid = byId('guestRegistrationGrid');
        guestGrid?.querySelectorAll('input,select,textarea,button').forEach(el => {
            if (el.id === 'guestSearch' || el.id === 'guestSearchButton') return;
            const block = checkedOut && !(allowGuestEdit &&
                (editableGuestFields.has(el.id) || el.id === 'updateGuest' ||
                 (el.id === 'stayDateDisplay' && !isGroup() && state.hasMixedRoomDates !== true)));
            if (block) {
                if (el.dataset.checkedOutPrevDisabled === undefined)
                    el.dataset.checkedOutPrevDisabled = el.disabled ? '1' : '0';
                el.disabled = true;
            } else if (el.dataset.checkedOutPrevDisabled !== undefined) {
                el.disabled = el.dataset.checkedOutPrevDisabled === '1';
                delete el.dataset.checkedOutPrevDisabled;
            }
        });

        byId('updateGuest')?.classList.toggle('hidden', state.canUpdateGuest !== true || (checkedOut && !allowGuestEdit));
        // Notes are outside guestRegistrationGrid; the rest of the checkout UI
        // still obeys its existing read-only controls and financial permissions.
        if (byId('notes')) byId('notes').disabled = checkedOut && !allowGuestEdit;
        byId('chargeEntry')?.classList.toggle('hidden', checkedOut && !allowServiceAdjustment);
        byId('addCharge')?.toggleAttribute('disabled', checkedOut && !allowServiceAdjustment);

        byId('chargeRows')?.querySelectorAll('tr[data-charge-id]').forEach(row => {
            const rowKey = statusKey(row.dataset.status || statusValue);
            const rowCheckedOut = rowKey === 'checkout' || rowKey === 'checkedout';
            if (!rowCheckedOut) return;
            row.querySelectorAll('[data-room-change], [data-action="delete"]').forEach(el => el.remove());
            const guestCell = row.querySelector('.guest-cell');
            const rateCell = row.querySelector('.rate-cell');
            if (guestCell) {
                guestCell.dataset.canEditGuest = '0';
                guestCell.title = 'Checked-out room details are read-only';
            }
            if (rateCell) {
                rateCell.dataset.canEditRate = '0';
                rateCell.title = 'Checked-out stay is read-only';
            }
            const discountCell = row.querySelector('.discount-cell');
            if (discountCell) {
                discountCell.dataset.canEditDiscount = '0';
                discountCell.title = 'Checked-out stay is read-only';
            }
        });

        if (checkedOut) {
            // Single reservations: departure-only correction, never arrival or room stays.
            canEditDates = allowGuestEdit && !isGroup() && state.hasMixedRoomDates !== true;
            const stayDisplay = byId('stayDateDisplay');
            stayDisplay?.classList.toggle('is-disabled', !canEditDates);
            if (canEditDates) {
                stayDisplay?.removeAttribute('aria-disabled');
                stayDisplay?.setAttribute('title', 'Edit departure date only (arrival remains locked)');
            } else stayDisplay?.setAttribute('aria-disabled', 'true');
        }
    }

    async function api(url, options = {}) {
        const opts = { credentials: 'same-origin', ...options };
        opts.headers = { Accept: 'application/json', ...(opts.headers || {}) };
        if ((opts.method || 'GET').toUpperCase() !== 'GET') {
            opts.headers.RequestVerificationToken = token;
            if (opts.body && typeof opts.body !== 'string') {
                opts.headers['Content-Type'] = 'application/json';
                opts.body = JSON.stringify(opts.body);
            } else if (typeof opts.body === 'string' && !opts.headers['Content-Type']) {
                opts.headers['Content-Type'] = 'application/json';
            }
        }
        const response = await fetch(url, opts);
        const contentType = response.headers.get('content-type') || '';
        const data = contentType.includes('application/json')
            ? await response.json().catch(() => ({}))
            : { ok: false, message: await response.text().catch(() => '') };
        if (!response.ok) throw new Error(data.message || `Request failed (${response.status}).`);
        return data;
    }

    function showBusy(text = 'Processing…') {
        const overlay = byId('busyOverlay');
        const label = byId('busyText');
        if (label) label.textContent = text;
        overlay?.classList.remove('hidden');
    }
    function hideBusy() { byId('busyOverlay')?.classList.add('hidden'); }

    function message(text, type = 'info') {
        const box = byId('message');
        if (box) {
            box.textContent = text || '';
            box.className = `message ${text ? `is-${type}` : ''}`;
        }
        if (text) toast(text, type);
    }

    function toast(text, type = 'info') {
        const host = byId('toastHost');
        if (!host || !text) return;
        const div = document.createElement('div');
        div.className = `toast toast-${type}`;
        div.setAttribute('role', type === 'error' ? 'alert' : 'status');
        div.innerHTML = `<i class="fa-solid ${type === 'success' ? 'fa-circle-check' : type === 'error' ? 'fa-circle-exclamation' : 'fa-circle-info'}"></i><div class="toast-text"></div><button type="button" class="toast-close" aria-label="Dismiss">×</button>`;
        $('.toast-text', div).textContent = text;
        $('.toast-close', div)?.addEventListener('click', () => div.remove());
        host.appendChild(div);
        setTimeout(() => div.remove(), type === 'error' ? 6000 : 4000);
    }

    function openModal(id) {
        byId(id)?.classList.remove('hidden');
        document.body.style.overflow = 'hidden';
    }
    function closeModal(id) {
        byId(id)?.classList.add('hidden');
        if (!$$('.modal-backdrop:not(.hidden)').length) document.body.style.overflow = '';
    }

    function askConfirm(title, text, okText = 'Confirm') {
        const modal = byId('confirmDialog');
        if (!modal) {
            message(text || title, 'info');
            return Promise.resolve(false);
        }
        byId('confirmTitle').textContent = title;
        byId('confirmMessage').textContent = text;
        byId('confirmOk').textContent = okText;
        if (byId('confirmCancel')) byId('confirmCancel').textContent = 'No';
        openModal('confirmDialog');
        return new Promise(resolve => { confirmResolver = resolve; });
    }
    function resolveConfirm(value) {
        closeModal('confirmDialog');
        if (confirmResolver) confirmResolver(value);
        confirmResolver = null;
    }

    function hasConfiguredDateChangeTax() {
        const gstAvailable = state.hasGst === true && state.hasGstPermission !== false;
        const bedAvailable = state.hasBedTax === true && state.hasBedTaxPermission !== false &&
            String(state.taxLabel || '').toLowerCase() !== 'vat';
        return gstAvailable || bedAvailable;
    }

    function askDateChangeTaxSelection() {
        const gstAvailable = state.hasGst === true && state.hasGstPermission !== false;
        const bedAvailable = state.hasBedTax === true && state.hasBedTaxPermission !== false &&
            String(state.taxLabel || '').toLowerCase() !== 'vat';

        // Nothing is configured for the property, so there is nothing to ask.
        if (!gstAvailable && !bedAvailable) {
            return Promise.resolve({ confirmed: true, applyGst: false, applyBedTax: false });
        }

        const gst = byId('dateTaxGst');
        const bed = byId('dateTaxBed');
        const existingCharges = Array.isArray(state.charges) ? state.charges : [];

        // Keep the most useful default: if the current stay is already taxed, preselect
        // the same configured tax for the added nights. The user can still untick it.
        if (gst) gst.checked = gstAvailable && existingCharges.some(x => toNumber(x?.gst) > 0);
        if (bed) bed.checked = bedAvailable && existingCharges.some(x => toNumber(x?.bedTax) > 0);

        openModal('dateTaxModal');
        return new Promise(resolve => { dateTaxResolver = resolve; });
    }

    function resolveDateChangeTaxSelection(confirm) {
        const result = confirm ? {
            confirmed: true,
            applyGst: !!byId('dateTaxGst')?.checked,
            applyBedTax: !!byId('dateTaxBed')?.checked
        } : null;
        closeModal('dateTaxModal');
        if (dateTaxResolver) dateTaxResolver(result);
        dateTaxResolver = null;
    }

    function askInput(title, label, value = '', options = {}) {
        const modal = byId('inputDialog');
        const input = byId('inputDialogValue');
        if (!modal || !input) return Promise.resolve(null);
        byId('inputDialogTitle').textContent = title || 'Enter Value';
        byId('inputDialogLabel').textContent = label || 'Value';
        input.type = options.type || 'text';
        input.value = value == null ? '' : String(value);
        input.min = options.min != null ? String(options.min) : '';
        input.max = options.max != null ? String(options.max) : '';
        input.step = options.step != null ? String(options.step) : '';
        input.placeholder = options.placeholder || '';
        const hint = byId('inputDialogHint');
        if (hint) {
            hint.textContent = options.hint || '';
            hint.classList.toggle('hidden', !options.hint);
        }
        byId('inputDialogOk').textContent = options.okText || 'OK';
        openModal('inputDialog');
        setTimeout(() => { input.focus(); input.select(); }, 0);
        return new Promise(resolve => { inputResolver = resolve; });
    }
    function resolveInput(value) {
        const input = byId('inputDialogValue');
        const resolved = value ? (input?.value ?? '') : null;
        closeModal('inputDialog');
        if (inputResolver) inputResolver(resolved);
        inputResolver = null;
    }

    let retainedCompany = '';
    byId('company')?.addEventListener('change', () => {
        retainedCompany='';
        byId('existingCompanyNote')?.classList.add('hidden');
        void refreshCompanyCredit();
    });
    const isCompanyCredit = value => ['credit','bill to company','credit / bill to company','credit/bill to company'].includes(String(value||'').trim().toLowerCase());
    // Bill to Company is a checkout instruction, never a receipt method.
    const companyKey = value => String(value || '').trim().toLowerCase();
    function selectedCompanyName() {
        return byId('company')?.value || retainedCompany || '';
    }
    function companyCreditContext() {
        return JSON.stringify([String(state.hotelId || ''), regId, companyKey(selectedCompanyName())]);
    }
    function receiptPaymentMethod() {
        const selected = byId('paymentMethod')?.value || '';
        return !isCompanyCredit(selected) ? selected : (isCompanyCredit(previousReceiptMethod) ? '' : previousReceiptMethod);
    }
    function syncCreditPaymentUi() {
        const billing = isCompanyCredit(byId('paymentMethod')?.value);
        byId('companyCreditPaymentNote')?.classList.toggle('hidden', !billing);
        const amount = byId('paidAmount');
        if (amount) {
            if (billing) {
                amount.value = '0';
                // Do not override an existing disabled state owned by another UI feature.
                if (amount.dataset.creditPrevDisabled === undefined)
                    amount.dataset.creditPrevDisabled = amount.disabled ? '1' : '0';
                amount.disabled = true;
                const balance = byId('balance');
                if (balance) balance.textContent = amountOnly(toNumber(state.totals?.remaining));
            } else if (amount.dataset.creditPrevDisabled !== undefined) {
                amount.disabled = amount.dataset.creditPrevDisabled === '1';
                delete amount.dataset.creditPrevDisabled;
            }
        }
    }
    function syncCreditPreferenceContext() {
        const context = companyCreditContext();
        if (creditPreferenceContext !== context) {
            creditPreferenceContext = context;
            creditOptedOut = false;
            const method = byId('paymentMethod')?.value || '';
            previousReceiptMethod = !isCompanyCredit(method) ? method : (isCompanyCredit(state.totals?.paymentMethod) ? '' : (state.totals?.paymentMethod || ''));
        }
    }
    function applyCompanyCreditQuote(quote, autoSelect = true) {
        const select = byId('paymentMethod');
        if (!select) return false;
        syncCreditPreferenceContext();
        const company = companyKey(selectedCompanyName());
        const eligible = !!(quote?.eligible && company && company === companyKey(quote.company));
        const selected = select.value;
        if (!isCompanyCredit(selected)) previousReceiptMethod = selected;
        // Server payment method lists intentionally omit credit aliases. Add at most one
        // canonical option locally, using the authenticated per-reservation quote.
        [...select.options].filter(o => isCompanyCredit(o.value)).forEach(o => o.remove());
        if (eligible) {
            const opt = document.createElement('option');
            opt.value = 'Bill to Company';
            opt.textContent = 'Bill to Company';
            select.appendChild(opt);
            const mayDefault = autoSelect && !creditOptedOut && toNumber(byId('paidAmount')?.value) <= 0;
            select.value = isCompanyCredit(selected) || mayDefault ? opt.value : selected;
        } else {
            select.value = isCompanyCredit(selected) ? previousReceiptMethod : selected;
        }
        syncCreditPaymentUi();
        return eligible;
    }
    async function refreshCompanyCredit() {
        const request = ++creditLookupVersion;
        const context = companyCreditContext();
        const company = companyKey(selectedCompanyName());
        if (creditPreferenceContext !== context) applyCompanyCreditQuote(null);
        if (!regId || state.showCheckOutAction !== true || isCheckedOutReadOnly() ||
            !company || company !== companyKey(state.guest?.company)) {
            applyCompanyCreditQuote(null);
            return;
        }
        const query = `${urls.companyCredit}?regId=${encodeURIComponent(regId)}&expectedHotelId=${encodeURIComponent(state.hotelId || '')}`;
        const quote = await api(query).catch(() => null);
        if (request !== creditLookupVersion || context !== companyCreditContext()) return;
        applyCompanyCreditQuote(quote);
    }
    function onPaymentMethodChanged() {
        syncCreditPreferenceContext();
        const method = byId('paymentMethod')?.value || '';
        creditOptedOut = !isCompanyCredit(method);
        if (creditOptedOut) previousReceiptMethod = method;
        syncCreditPaymentUi();
        // Retain the existing FBR behaviour for real payment methods only.
        if (!isCompanyCredit(method)) applyFbrTaxModeFromPaymentMethod();
        else {
            pendingPaymentMethod = null;
            pendingPaymentMethodRegId = '';
            ++fbrTaxMethodVersion;
        }
    }
    function setSelectValue(id, value, keepExisting = false) {
        const el = byId(id);
        if (!el || value == null) return;
        const v = String(value);
        if (id === 'company') {
            const option = [...el.options].find(o => o.value.toLowerCase() === v.toLowerCase());
            retainedCompany = !option && keepExisting ? v : '';
            el.value = option?.value || '';
            const note = byId('existingCompanyNote');
            if (note) { note.textContent=retainedCompany ? 'Existing company (inactive or unavailable): '+retainedCompany : ''; note.classList.toggle('hidden',!retainedCompany); }
            return;
        }
        if (id === 'paymentMethod' && isCompanyCredit(v)) { el.value=''; return; }
        if (![...el.options].some(o => o.value === v)) {
            const opt = document.createElement('option');
            opt.value = v; opt.textContent = v; el.appendChild(opt);
        }
        el.value = v;
    }

    function masterGuestCountsFromRooms() {
        const rows = Array.isArray(state.charges) ? state.charges : [];
        const byRoom = new Map();
        rows.forEach(row => {
            if (String(row?.description || '').trim().toLowerCase() !== 'room rent') return;
            const roomNo = String(row?.roomNo || '').trim();
            const key = roomNo || `payment-${row?.id || byRoom.size}`;
            const current = byRoom.get(key) || { adults: 0, children: 0, infants: 0 };
            current.adults = Math.max(current.adults, Math.max(0, Number(row?.roomAdults || 0)));
            current.children = Math.max(current.children, Math.max(0, Number(row?.roomChildren || 0)));
            current.infants = Math.max(current.infants, Math.max(0, Number(row?.roomInfants || 0)));
            byRoom.set(key, current);
        });

        let adults = 0, children = 0, infants = 0;
        byRoom.forEach(x => { adults += x.adults; children += x.children; infants += x.infants; });

        // Older reservations may not yet have room occupancy stored. Preserve their
        // existing compatibility totals until a room is added with occupancy values.
        if (adults + children + infants === 0) {
            adults = Math.max(0, Number(state.guest?.adults || 0));
            children = Math.max(0, Number(state.guest?.children || 0));
            infants = 0;
        }
        return { adults, minors: children + infants };
    }

    function guestPayload() {
        const compatibilityCounts = masterGuestCountsFromRooms();
        return {
            regId,
            visitId,
            firstName: byId('firstName')?.value.trim() || '',
            lastName: byId('lastName')?.value.trim() || '',
            phone: byId('phone')?.value.trim() || '',
            email: byId('email')?.value.trim() || '',
            idType: 'Passport',
            idNumber: byId('passportNo')?.value.trim() || '',
            passportNo: byId('passportNo')?.value.trim() || '',
            vatNo: byId('vatNo')?.value.trim() || '',
            address: byId('address')?.value.trim() || '',
            country: byId('country')?.value || '',
            city: byId('city')?.value || '',
            arrivalDate: byId('checkIn')?.value || '',
            departureDate: byId('checkOut')?.value || '',
            arrivalTime: byId('arrivalTime')?.value || '',
            departureTime: byId('departureTime')?.value || '',
            adults: compatibilityCounts.adults,
            children: compatibilityCounts.minors,
            company: byId('company')?.value || retainedCompany || '',
            source: byId('source')?.value || '',
            notes: byId('notes')?.value.trim() || '',
            reservationType: byId('reservationType')?.value || 'Individual',
            bookingId: byId('bookingId')?.value.trim() || '',
            groupName: byId('groupName')?.value.trim() || '',
            complementary: !!byId('complementary')?.checked
        };
    }

    function validateGuest() {
        const name = byId('firstName');
        name?.classList.remove('invalid');
        if (!name?.value.trim()) {
            name?.classList.add('invalid');
            name?.focus();
            message('Guest first name is required.', 'error');
            return false;
        }
        const a = parseIso(byId('checkIn')?.value);
        const d = parseIso(byId('checkOut')?.value);
        if (!a || !d || d <= a) {
            message('Departure date must be after arrival date.', 'error');
            return false;
        }
        return true;
    }

    function monthCount(a, d) {
        if (!a || !d || d <= a) return 0;
        let count = (d.getFullYear() - a.getFullYear()) * 12 + (d.getMonth() - a.getMonth());
        if (d.getDate() > a.getDate()) count += 1;
        return Math.max(1, count || 1);
    }

    function updateStayCount() {
        const a = parseIso(byId('checkIn')?.value);
        const d = parseIso(byId('checkOut')?.value);
        let count = 0;
        if (a && d && d > a) {
            count = app.dataset.monthWise === '1' ? monthCount(a, d) : Math.round((d - a) / 86400000);
        }
        if (byId('stayCount')) byId('stayCount').value = count;
        syncChargeDatesFromMain();
        updateChargeStayCount();
        updateDateDisplay();
        return count;
    }

    function updateDateDisplay() {
        const a = byId('checkIn')?.value || '';
        const d = byId('checkOut')?.value || '';
        const input = byId('stayDateDisplay');
        if (!input) return;
        input.value = a ? (d ? `${formatDate(a)} → ${formatDate(d)}` : `${formatDate(a)} → Select departure`) : 'Select arrival and departure dates';
    }

    function syncChargeDatesFromMain() {
        if (dateMode() === 'groupDifferent' || state.hasMixedRoomDates === true) return;
        if (byId('chargeArrival')) byId('chargeArrival').value = byId('checkIn')?.value || '';
        if (byId('chargeDeparture')) byId('chargeDeparture').value = byId('checkOut')?.value || '';
    }

    function updateChargeStayCount() {
        const a = parseIso(byId('chargeArrival')?.value);
        const d = parseIso(byId('chargeDeparture')?.value);
        let count = 0;
        if (a && d && d > a) count = app.dataset.monthWise === '1' ? monthCount(a, d) : Math.round((d - a) / 86400000);
        if (byId('chargeNights')) byId('chargeNights').value = count;
        return count;
    }

    function applyReservationMode() {
        const group = isGroup();
        $$('.group-only').forEach(x => x.classList.toggle('hidden', !group));

        // Individual reservations can have 2+ rooms with DIFFERENT dates.
        // In that case, use the same room-led date presentation as Group.
        const roomLedDates = group || state.hasMixedRoomDates === true;
        byId('guestStayDatesField')?.classList.toggle('hidden', roomLedDates);
        byId('guestStayCountField')?.classList.toggle('hidden', roomLedDates);
        byId('guestRegistrationGrid')?.classList.toggle('group-reservation-mode', roomLedDates);
        if (roomLedDates) setCalendarOpen(false);

        const different = (group && dateMode() === 'groupDifferent' || state.hasMixedRoomDates === true) && isRoomChargeMode();
        $$('.room-date-col').forEach(x => x.classList.toggle('hidden', !different));
        byId('chargeRoomDatesRow')?.classList.toggle('room-different-mode', different);
        if (!different) syncChargeDatesFromMain();
    }

    function syncCounter(input) {
        if (!input) return;
        const min = Number(input.min || 0);
        const max = input.max ? Number(input.max) : Infinity;
        const value = Math.min(max, Math.max(min, Number(input.value || min)));
        input.value = value;
        const box = input.closest('.counter');
        if (!box) return;
        const minus = $('[data-delta="-1"]', box);
        const plus = $('[data-delta="1"]', box);
        if (minus) minus.disabled = value <= min;
        if (plus) plus.disabled = value >= max;
    }

    function renderCalendar() {
        const host = byId('calendarDays');
        if (!host) return;
        const a = parseIso(byId('checkIn')?.value);
        const d = parseIso(byId('checkOut')?.value);
        const hover = calendarStage === 1 ? parseIso(calendarHoverDate) : null;
        if (!calendarView) calendarView = new Date((a || new Date()).getFullYear(), (a || new Date()).getMonth(), 1);
        byId('calendarMonth').textContent = calendarView.toLocaleDateString('en-GB', { month: 'long', year: 'numeric' });
        host.innerHTML = '';
        const first = new Date(calendarView.getFullYear(), calendarView.getMonth(), 1);
        const last = new Date(calendarView.getFullYear(), calendarView.getMonth() + 1, 0);
        for (let i = 0; i < first.getDay(); i++) host.insertAdjacentHTML('beforeend', '<span class="calendar-blank"></span>');
        const today = iso(new Date());
        for (let day = 1; day <= last.getDate(); day++) {
            const date = new Date(calendarView.getFullYear(), calendarView.getMonth(), day);
            const value = iso(date);
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'calendar-day';
            btn.dataset.calendarDate = value;
            btn.textContent = String(day);
            if (value === today) btn.classList.add('today');
            if (a && value === iso(a)) btn.classList.add('selected', 'range-start');
            if (d && value === iso(d)) btn.classList.add('selected', 'range-end');
            if (a && d && date > a && date < d) btn.classList.add('in-range');
            if (a && !d && hover && hover > a && date > a && date < hover) btn.classList.add('range-preview');
            if (a && !d && hover && value === iso(hover) && hover > a) btn.classList.add('preview-end');
            host.appendChild(btn);
        }
        const hint = byId('calendarHint');
        if (hint) {
            hint.textContent = isCheckedOutReadOnly()
                ? 'Departure only — arrival date is locked after checkout'
                : (calendarStage === 0 ? 'Choose arrival date' : 'Now choose a departure date');
            hint.classList.toggle('is-selecting-end', calendarStage === 1);
        }
    }

    function setCalendarOpen(open) {
        if (!canEditDates && open) {
            message('Dates are locked for this reservation type/status.', 'info');
            return;
        }
        const panel = byId('dateCalendar');
        panel?.classList.toggle('hidden', !open);
        byId('stayDateDisplay')?.setAttribute('aria-expanded', open ? 'true' : 'false');
        if (open) {
            const a = parseIso(byId('checkIn')?.value);
            const d = parseIso(byId('checkOut')?.value);
            const anchor = a || new Date();
            calendarView = new Date(anchor.getFullYear(), anchor.getMonth(), 1);
            // Existing reservations/check-ins keep their current arrival and immediately
            // select a new departure date. New walk-ins continue to use range selection.
            calendarStage = a && (regId || !d) ? 1 : 0;
            calendarHoverDate = null;
            renderCalendar();
        } else {
            calendarHoverDate = null;
        }
    }

    function selectCalendarDate(value) {
        const selected = parseIso(value);
        if (!selected) return;

        if (isCheckedOutReadOnly()) {
            // Always force departure selection for a completed stay.
            calendarStage = 1;
        }
        if (calendarStage === 0) {
            // A range selection always starts cleanly: first click = arrival,
            // second click = departure. Do not auto-create a departure date.
            byId('checkIn').value = value;
            byId('checkOut').value = '';
            calendarStage = 1;
            calendarHoverDate = null;
            updateStayCount();
            renderCalendar();
            return;
        }

        const arr = parseIso(byId('checkIn')?.value);
        if (!arr) {
            byId('checkIn').value = value;
            byId('checkOut').value = '';
            calendarStage = 1;
            updateStayCount();
            renderCalendar();
            return;
        }

        // Existing reservations/check-ins change only the departure edge here.
        // Keep the original arrival date and require departure > arrival.
        if (selected <= arr) {
            if (regId) {
                message('Departure date must be after the arrival date.', 'info');
                return;
            }
            byId('checkIn').value = value;
            byId('checkOut').value = '';
            calendarStage = 1;
            calendarHoverDate = null;
            updateStayCount();
            renderCalendar();
            return;
        }

        byId('checkOut').value = value;
        calendarStage = 0;
        calendarHoverDate = null;
        updateStayCount();
        setCalendarOpen(false);
        if (!isCheckedOutReadOnly()) loadRoomsAndPlans().catch(() => { });
    }

    async function loadCities(preferredCity = '') {
        const country = (byId('country')?.value || '').trim();
        const city = byId('city');
        if (!city) return;

        const selected = (preferredCity || city.value || '').trim();
        city.disabled = true;
        city.innerHTML = country
            ? '<option value="">Loading cities...</option>'
            : '<option value="">--Select--</option>';

        if (!country) {
            city.disabled = false;
            return;
        }

        try {
            const cacheKey = country.toLowerCase();
            let items = cityCache.get(cacheKey);
            if (!items) {
                const response = await api(`${urls.cities}?country=${encodeURIComponent(country)}`);
                items = Array.isArray(response)
                    ? response
                    : (Array.isArray(response?.data) ? response.data : []);
                cityCache.set(cacheKey, items);
                if (cityCache.size > 30) cityCache.delete(cityCache.keys().next().value);
            }

            city.innerHTML = '<option value="">--Select--</option>';
            items.forEach(x => {
                const value = String(x?.value ?? x?.Value ?? x?.text ?? x?.Text ?? '').trim();
                const text = String(x?.text ?? x?.Text ?? value).trim();
                if (!value) return;
                const option = document.createElement('option');
                option.value = value;
                option.textContent = text;
                city.appendChild(option);
            });

            if (selected) {
                const match = [...city.options].find(o =>
                    o.value.localeCompare(selected, undefined, { sensitivity: 'accent' }) === 0 ||
                    o.textContent.trim().localeCompare(selected, undefined, { sensitivity: 'accent' }) === 0);
                if (match) city.value = match.value;
                else {
                    // Saved free-text/legacy cities may not be in the current
                    // country lookup. Retain them instead of blanking guest data.
                    const original = document.createElement('option');
                    original.value = selected;
                    original.textContent = selected;
                    city.appendChild(original);
                    city.value = selected;
                }
            }
        } finally {
            city.disabled = false;
        }
    }

    async function tryAutofillGuest(value) {
        value = (value || '').trim();
        if (value.length < 5 || regId) return;
        const guest = await api(`${urls.guestByContact}?value=${encodeURIComponent(value)}`);
        if (!guest || typeof guest !== 'object' || !guest.firstName) return;
        if (!byId('firstName').value) byId('firstName').value = guest.firstName || '';
        if (!byId('lastName').value) byId('lastName').value = guest.lastName || '';
        if (!byId('phone').value) byId('phone').value = guest.phone || '';
        if (!byId('email').value) byId('email').value = guest.email || '';
        if (!byId('address').value) byId('address').value = guest.address || '';
        if (guest.country) { setSelectValue('country', guest.country); await loadCities(guest.city || ''); }
        else if (guest.city) setSelectValue('city', guest.city);
        if (!byId('passportNo').value) byId('passportNo').value = guest.passportNo || '';
        if (!byId('vatNo').value) byId('vatNo').value = guest.vatNo || '';
        if (guest.company) setSelectValue('company', guest.company);
        if (guest.source) setSelectValue('source', guest.source);
    }

    function searchStatusInfo(value) {
        const raw = String(value || '').trim();
        const key = raw.toLowerCase().replace(/[_-]+/g, ' ').replace(/\s+/g, ' ');
        if (['check in', 'checkin', 'checked in', 'in house', 'inhouse'].includes(key))
            return { label: 'Check-In', css: 'is-checkin' };
        if (['check out', 'checkout', 'checked out'].includes(key))
            return { label: 'Check-Out', css: 'is-checkout' };
        if (['reservation', 'reserved', 'provisional'].includes(key))
            return { label: 'Reservation', css: 'is-reservation' };
        if (['cancelled', 'canceled'].includes(key))
            return { label: 'Cancelled', css: 'is-cancelled' };
        return { label: raw || 'Reservation', css: 'is-other' };
    }

    function renderSearchSuggestion(x) {
        const fullName = `${x?.guestName || ''} ${x?.lastName || ''}`.trim() || 'Unnamed guest';
        const reg = String(x?.regId || '').trim();
        const phone = String(x?.phone || '').trim() || '—';
        const status = searchStatusInfo(x?.status);

        return `
          <button type="button" class="search-result search-result-card" data-reg="${esc(reg)}">
            <span class="search-result-top">
              <span class="search-result-name">${esc(fullName)}</span>
              <span class="search-status-badge ${status.css}">${esc(status.label)}</span>
            </span>
            <span class="search-result-meta">
              <span class="search-meta-item"><span class="search-meta-label">Reservation ID</span><span class="search-meta-value">${esc(reg || '—')}</span></span>
              <span class="search-meta-item"><span class="search-meta-label">Contact</span><span class="search-meta-value">${esc(phone)}</span></span>
            </span>
          </button>`;
    }

    async function searchGuests() {
        const term = byId('guestSearch')?.value.trim() || '';
        const results = byId('searchResults');
        if (!results) return;
        if (term.length < 2) {
            searchAbortController?.abort();
            results.classList.add('hidden');
            results.innerHTML = '';
            return;
        }

        // Cancel the previous keystroke request so a slow response can never overwrite
        // a newer search result.
        searchAbortController?.abort();
        searchAbortController = new AbortController();
        const searchWrap = document.querySelector('.search-wrap');
        searchWrap?.classList.add('is-loading');
        try {
            const cacheKey = term.toLowerCase();
            let items = searchCache.get(cacheKey);
            if (!items) {
                items = await api(`${urls.search}?term=${encodeURIComponent(term)}`, { signal: searchAbortController.signal });
                searchCache.set(cacheKey, Array.isArray(items) ? items : []);
                if (searchCache.size > 30) searchCache.delete(searchCache.keys().next().value);
            }
            results.innerHTML = (Array.isArray(items) && items.length)
                ? items.map(renderSearchSuggestion).join('')
                : '<div class="search-result-empty">No matching guest or reservation found.</div>';
            results.classList.remove('hidden');
        } catch (e) {
            if (e?.name !== 'AbortError') throw e;
        } finally {
            searchWrap?.classList.remove('is-loading');
        }
    }

    function currentNameSnapshot() {
        return `${(byId('firstName')?.value || '').trim()}\u0000${(byId('lastName')?.value || '').trim()}`;
    }


    async function reloadReservation(targetRegId = regId) {
        const target = String(targetRegId || '').trim();
        if (!target) return;
        // An explicitly chosen different reservation must not inherit the last
        // reservation's unsaved payment-method selection.
        pendingPaymentMethod = null;
        pendingPaymentMethodRegId = '';
        ++creditLookupVersion;
        creditPreferenceContext = '';
        creditOptedOut = false;
        previousReceiptMethod = '';
        ++fbrTaxMethodVersion;
        byId('searchResults')?.classList.add('hidden');
        document.querySelector('.search-wrap')?.classList.add('is-loading');
        showBusy('Loading reservation details…');
        const started = performance.now();
        try {
            await refreshReservationUi(target, '', 'success', true);
        } finally {
            hideBusy();
            document.querySelector('.search-wrap')?.classList.remove('is-loading');
            if (window.console?.debug) console.debug(`Check-In reservation loaded in ${Math.round(performance.now() - started)} ms`);
        }
    }

    function syncChargeOptionalColumns() {
        ['discount', 'gst', 'bedtax'].forEach(name => {
            const cells = $$(`[data-charge-col="${name}"]`);
            if (!cells.length) return;
            const hasValue = cells.some(cell => cell.tagName === 'TD' && (Math.abs(toNumber(cell.dataset.value)) > 0.000001 || (name === 'discount' && cell.dataset.canEditDiscount === '1')));
            cells.forEach(cell => cell.classList.toggle('is-column-hidden', !hasValue));
        });
    }

    function applyTotalsSnapshot(totals) {
        if (!totals || typeof totals !== 'object') return;
        state.totals = { ...(state.totals || {}), ...totals };
        const setText = (id, value) => { const el = byId(id); if (el) el.textContent = money(value); };
        const setAmountText = (id, value) => { const el = byId(id); if (el) el.textContent = amountOnly(value); };
        const setValue = (id, value) => { const el = byId(id); if (el) el.value = money(value); };
        const setAmountValue = (id, value) => { const el = byId(id); if (el) el.value = amountOnly(value); };
        setText('subTotal', totals.subTotal);
        setText('taxTotal', totals.taxTotal);
        setText('grandTotal', totals.grandTotal);
        setAmountText('balance', totals.remaining);
        setAmountValue('paymentTotal', totals.grandTotal);
        setAmountValue('alreadyPaid', totals.paidAmount);
        setAmountValue('companyTransferred',totals.companyTransferred || 0);
        byId('companyTransferredRow')?.classList.toggle('hidden', !(Number(totals.companyTransferred)>0));
        setValue('payableAmount', totals.payable);
        if (byId('advancePaid')) byId('advancePaid').value = Number(totals.advancePaid || 0).toFixed(2);
        if (byId('roomSecurity')) byId('roomSecurity').value = Number(totals.roomSecurity || 0).toFixed(2);
        if (totals.roomSecurity != null) {
            setText('depositDisplay', totals.roomSecurity);
        }
        void refreshCompanyCredit();
    }

    function applyInlineRateResult(row, data) {
        if (!row || !data) return;
        const rateCell = row.querySelector('.rate-cell');
        if (rateCell && data.rate != null) {
            rateCell.dataset.value = String(data.rate ?? 0);
            rateCell.textContent = money(data.rate);
        }
        const gstCell = row.querySelector('[data-charge-col="gst"]');
        if (gstCell) {
            gstCell.dataset.value = String(data.gst ?? 0);
            gstCell.textContent = money(data.gst);
        }
        const bedCell = row.querySelector('[data-charge-col="bedtax"]');
        if (bedCell) {
            bedCell.dataset.value = String(data.bedTax ?? 0);
            bedCell.textContent = money(data.bedTax);
        }
        const discountCell = row.querySelector('[data-charge-col="discount"]');
        if (discountCell && data.discount != null) {
            discountCell.dataset.value = String(data.discount);
            discountCell.textContent = money(data.discount);
        }
        const totalCell = row.querySelector('.charge-total-cell');
        if (totalCell) {
            totalCell.dataset.value = String(data.total ?? 0);
            totalCell.innerHTML = `<b>${money(data.total)}</b>`;
        }
        applyTotalsSnapshot(data.totals);
        syncChargeOptionalColumns();
    }

    function bindClickOnce(id, handler) {
        const el = byId(id);
        if (!el || el.dataset.checkinBound === '1') return;
        el.dataset.checkinBound = '1';
        el.addEventListener('click', handler);
    }

    function bindGuestActionButtons() {
        bindClickOnce('updateGuest', () => updateGuest());
        bindClickOnce('guestProceedCheckIn', () => proceedFromGuestInfo().catch(e => message(e.message, 'error')));
    }

    function bindFixedActionButtons() {
        bindClickOnce('complete', () => completeCheckIn(false));
        bindClickOnce('undoCheckIn', undoCheckIn);
        bindClickOnce('undoCheckOut', undoCheckOut);
        bindClickOnce('checkOutAction', checkOut);
        bindClickOnce('printInvoice', () => openLegacyInvoice('CHECK-IN'));
    }

    function queueReloadToast(text, type = 'success') {
        if (!text) return;
        try { sessionStorage.setItem('oraCheckInReloadToast', JSON.stringify({ text, type })); } catch { }
    }

    function setFieldValue(id, value) {
        const el = byId(id);
        if (el) el.value = value == null ? '' : String(value);
    }

    function setVisible(id, visible) {
        byId(id)?.classList.toggle('hidden', !visible);
    }

    function replaceFromTemplate(root, targetId, templateId) {
        const target = byId(targetId);
        const template = root.querySelector(`#${templateId}`);
        if (!target || !template) return;
        target.innerHTML = template.innerHTML;
    }

    async function applyReservationState(root, fresh) {
        if (!fresh || typeof fresh !== 'object') throw new Error('Reservation data is invalid.');
        const regIdBeforeRefresh = regId;

        Object.keys(state).forEach(key => delete state[key]);
        Object.assign(state, fresh);

        regId = String(fresh.reservationId || fresh.guest?.regId || '').trim();
        visitId = String(fresh.visitId || fresh.guest?.visitId || '').trim();
        currency = fresh.currency || currency;
        currencyCode = String(fresh.currencyCode || currencyCode || 'GBP').toLowerCase();
        app.dataset.regId = regId;
        app.dataset.visitId = visitId;
        app.dataset.currency = currency;
        app.dataset.currencyCode = currencyCode;
        app.dataset.monthWise = fresh.isMonthWise ? '1' : '0';

        const g = fresh.guest || {};
        setFieldValue('firstName', g.firstName);
        setFieldValue('lastName', g.lastName);
        setFieldValue('phone', g.phone);
        setFieldValue('email', g.email);
        setFieldValue('passportNo', g.passportNo);
        setFieldValue('vatNo', g.vatNo);
        setFieldValue('address', g.address);
        setFieldValue('arrivalTime', g.arrivalTime || '');
        setFieldValue('departureTime', g.departureTime || '');
        setFieldValue('bookingId', g.bookingId || fresh.bookingId || '');
        setFieldValue('groupName', g.groupName || fresh.groupName || '');
        if (byId('complementary')) byId('complementary').checked = !!g.complementary;

        const arrival = String(g.arrivalDate || '').slice(0, 10);
        const departure = String(g.departureDate || '').slice(0, 10);
        setFieldValue('checkIn', arrival);
        setFieldValue('checkOut', departure);
        setFieldValue('chargeArrival', arrival);
        setFieldValue('chargeDeparture', departure);
        loadedStayArrival = arrival;
        loadedStayDeparture = departure;

        setSelectValue('reservationType', fresh.reservationType || g.reservationType || 'Individual');
        setSelectValue('reservationDateMode', fresh.reservationDateMode || 'single');
        setSelectValue('source', g.source || '');
        setSelectValue('company', g.company || '', true);
        setSelectValue('country', g.country || '');

        // Do not block the rest of the reservation UI on a secondary city lookup.
        // Paint guest, room, payment and action data immediately; city options finish in parallel.
        const cityLoadPromise = loadCities(g.city || '').catch(() => {
            const city = byId('city');
            if (city && g.city) {
                city.innerHTML = `<option value="${esc(g.city)}">${esc(g.city)}</option>`;
                city.value = g.city;
                city.disabled = false;
            }
        });
        pendingCityLoadPromise = cityLoadPromise;

        applyTotalsSnapshot(fresh.totals || {});
        const freshRegId = String(fresh.reservationId || fresh.guest?.regId || '').trim();
        const samePaymentSelection = pendingPaymentMethod !== null &&
            (pendingPaymentMethodRegId === freshRegId ||
             (!regIdBeforeRefresh && !pendingPaymentMethodRegId));
        if (samePaymentSelection) {
            pendingPaymentMethodRegId = freshRegId;
        } else {
            pendingPaymentMethod = null;
            pendingPaymentMethodRegId = '';
        }
        setSelectValue('paymentMethod', samePaymentSelection
            ? pendingPaymentMethod : (fresh.totals?.paymentMethod || ''));
        setFieldValue('paidAmount', '0');

        replaceFromTemplate(root, 'chargeRows', 'reservationChargeRowsTemplate');
        replaceFromTemplate(root, 'paymentLogRows', 'reservationPaymentRowsTemplate');
        replaceFromTemplate(root, 'securityRows', 'reservationSecurityRowsTemplate');
        replaceFromTemplate(root, 'laundryRows', 'reservationLaundryRowsTemplate');
        replaceFromTemplate(root, 'discountList', 'reservationDiscountTemplate');

        const status = String(fresh.reservationStatus || '').trim().toLowerCase().replace(/[_-]+/g, ' ').replace(/\s+/g, ' ');
        const active = ['reservation', 'reserved', 'provisional', 'check in', 'checkin', 'checked in'].includes(status);
        canEditDates = (fresh.canEditDates !== false || active) && fresh.hasMixedRoomDates !== true;
        const stayDisplay = byId('stayDateDisplay');
        stayDisplay?.classList.toggle('is-disabled', !canEditDates);
        if (canEditDates) stayDisplay?.removeAttribute('aria-disabled');
        else stayDisplay?.setAttribute('aria-disabled', 'true');

        setVisible('guestProceedCheckIn', !regId);
        setVisible('updateGuest', !!regId && fresh.canUpdateGuest !== false);
        setVisible('complete', !!fresh.showCheckInAction);
        setVisible('undoCheckIn', !!fresh.showUndoCheckInAction);
        setVisible('undoCheckOut', !!fresh.showUndoCheckOutAction);
        if (byId('undoCheckOut')) {
            const blocked = !!fresh.undoCheckoutBlockedByFiscal;
            byId('undoCheckOut').disabled = blocked;
            byId('undoCheckOut').title = blocked
                ? 'Fiscal invoice already issued. Reconcile FBR/PRA before undoing checkout.'
                : 'Select checked-out rooms to reopen';
        }
        setVisible('checkOutAction', !!fresh.showCheckOutAction);
        setVisible('printInvoice', !!regId);
        applyCheckedOutReadOnlyUi(fresh.reservationStatus);

        if (byId('guestSearch')) byId('guestSearch').value = regId;
        applyReservationMode();
        updateStayCount();
        updateChargeStayCount();
        syncChargeOptionalColumns();
        setCalendarOpen(false);
        lastQuickNameSnapshot = currentNameSnapshot();
        syncFixedActionBar();

        // City is secondary data. Do not keep the global reservation loader open while the
        // country/city lookup finishes; the selected city is applied in the background.
        // The promise already has an error fallback above, so this is safe to leave un-awaited.
        void cityLoadPromise;
    }

    async function refreshReservationUi(targetRegId = regId, toastText = '', toastType = 'success', updateHistory = false) {
        const target = String(targetRegId || '').trim();
        if (!target) return false;

        reservationStateAbortController?.abort();
        reservationStateAbortController = new AbortController();
        const response = await fetch(`${urls.reservationState}?regId=${encodeURIComponent(target)}&_=${Date.now()}`, {
            credentials: 'same-origin',
            headers: { Accept: 'text/html' },
            signal: reservationStateAbortController.signal,
            cache: 'no-store'
        });
        if (!response.ok) {
            const raw = await response.text().catch(() => '');
            let msg = raw;
            try { msg = JSON.parse(raw)?.message || raw; } catch { }
            throw new Error(msg || `Unable to refresh reservation (${response.status}).`);
        }

        const html = await response.text();
        const host = document.createElement('div');
        host.innerHTML = html;
        const jsonNode = host.querySelector('#reservationStateJson');
        if (!jsonNode) throw new Error('Reservation refresh response is incomplete.');
        const fresh = JSON.parse(jsonNode.textContent || '{}');
        await applyReservationState(host, fresh);

        if (updateHistory || target !== new URL(window.location.href).searchParams.get('q')) {
            const url = new URL(window.location.href);
            url.searchParams.delete('RI');
            url.searchParams.set('q', target);
            window.history.replaceState({}, '', url.toString());
        }

        if (!toastText) {
            const box = byId('message');
            toastText = box?.textContent?.trim() || '';
            if (box?.classList.contains('is-error')) toastType = 'error';
            else if (box?.classList.contains('is-info')) toastType = 'info';
            else if (box?.classList.contains('is-success')) toastType = 'success';
        }
        if (toastText) message(toastText, toastType);
        return true;
    }

    function showQueuedReloadToast() {
        try {
            const raw = sessionStorage.getItem('oraCheckInReloadToast');
            if (!raw) return;
            sessionStorage.removeItem('oraCheckInReloadToast');
            const item = JSON.parse(raw);
            if (item?.text) setTimeout(() => message(item.text, item.type || 'success'), 0);
        } catch { }
    }

    async function quickSaveGuestName() {
        if (!regId || state.canUpdateGuest === false ||
            (isCheckedOutReadOnly() && state.canEditCheckedOutGuest !== true)) return true;
        const firstName = (byId('firstName')?.value || '').trim();
        const lastName = (byId('lastName')?.value || '').trim();
        if (!firstName) {
            byId('firstName')?.focus();
            message('Guest first name is required.', 'error');
            return false;
        }

        const snapshot = `${firstName}\u0000${lastName}`;
        if (snapshot === lastQuickNameSnapshot && !quickNameSaving) return true;
        if (quickNameSaving) {
            quickNameQueued = true;
            return true;
        }

        quickNameSaving = true;
        try {
            const result = await api(urls.updateGuestNameQuick, {
                method: 'POST',
                body: { regId, firstName, lastName }
            });
            if (!result.ok) {
                message(result.message || 'Unable to update guest name.', 'error');
                return false;
            }
            lastQuickNameSnapshot = snapshot;
            if (state.guest) {
                state.guest.firstName = firstName;
                state.guest.lastName = lastName;
            }
            return true;
        } catch (e) {
            message(e.message, 'error');
            return false;
        } finally {
            quickNameSaving = false;
            if (quickNameQueued) {
                quickNameQueued = false;
                if (currentNameSnapshot() !== lastQuickNameSnapshot) quickSaveGuestName();
            }
        }
    }

    function bindGuestKeyboardSaves() {
        ['firstName', 'lastName'].forEach((id, index) => {
            const input = byId(id);
            if (!input || input.dataset.quickNameBound === '1') return;
            input.dataset.quickNameBound = '1';
            input.addEventListener('change', () => quickSaveGuestName());
            input.addEventListener('keydown', async e => {
                if (e.key !== 'Enter') return;
                e.preventDefault();
                const ok = await quickSaveGuestName();
                if (ok) byId(index === 0 ? 'lastName' : 'phone')?.focus();
            });
        });

        // WebForms saved the remaining guest fields from Update Guest Info. Keep that
        // rule, but make Enter a fast keyboard shortcut to the same update action.
        ['phone', 'email', 'passportNo', 'vatNo', 'address'].forEach(id => {
            const input = byId(id);
            if (!input || input.dataset.guestEnterBound === '1') return;
            input.dataset.guestEnterBound = '1';
            input.addEventListener('keydown', e => {
                if (e.key !== 'Enter') return;
                e.preventDefault();
                updateGuest();
            });
        });
    }

    async function ensureGuestSaved() {
        if (regId) return true;
        if (!validateGuest()) return false;
        showBusy('Saving guest…');
        try {
            const result = await api(urls.saveGuest, { method: 'POST', body: { guest: guestPayload(), legacyReservationId: '' } });
            if (!result.ok) { message(result.message || 'Unable to save guest.', 'error'); return false; }
            regId = result.regId || regId;
            if (pendingPaymentMethod !== null && !pendingPaymentMethodRegId)
                pendingPaymentMethodRegId = regId;
            app.dataset.regId = regId;
            if (byId('guestSearch')) byId('guestSearch').value = regId;
            if (result.id) visitId = String(result.id);
            message(result.message || 'Guest saved.', 'success');
            return true;
        } finally { hideBusy(); }
    }

    async function saveGuest() {
        if (!validateGuest()) return;
        showBusy(regId ? 'Saving guest…' : 'Creating guest…');
        try {
            const endpoint = regId ? urls.updateGuest : urls.saveGuest;
            const body = regId ? { guest: guestPayload() } : { guest: guestPayload(), legacyReservationId: '' };
            const result = await api(endpoint, { method: 'POST', body });
            if (!result.ok) return message(result.message || 'Guest could not be saved.', 'error');
            regId = result.regId || regId;
            if (pendingPaymentMethod !== null && !pendingPaymentMethodRegId)
                pendingPaymentMethodRegId = regId;
            app.dataset.regId = regId;
            if (byId('guestSearch')) byId('guestSearch').value = regId;
            message(result.message || 'Guest saved successfully.', 'success');
            await refreshReservationUi(regId);
        } catch (e) { message(e.message, 'error'); }
        finally { hideBusy(); }
    }

    async function updateGuest() {
        if (isCheckedOutReadOnly() && state.canEditCheckedOutGuest !== true)
            return message('Edit Details After Checkout and Update Guest Info permissions are required after checkout.', 'error');
        if (!regId || updatingGuestInfo) return;
        // The city options are fetched separately when a guest is loaded or the
        // country changes. Wait until those options are ready before capturing
        // the form, otherwise an untouched city can be silently cleared.
        await pendingCityLoadPromise;
        if (!validateGuest()) return;

        const guest = guestPayload();
        const newArrival = byId('checkIn')?.value || '';
        const newDeparture = byId('checkOut')?.value || '';
        const datesChanged = newArrival !== loadedStayArrival || newDeparture !== loadedStayDeparture;
        const oldDep = parseIso(loadedStayDeparture);
        const nextDep = parseIso(newDeparture);
        const isExtension = datesChanged && oldDep && nextDep && nextDep > oldDep;

        let dateTaxSelection = { confirmed: false, applyGst: false, applyBedTax: false };
        if (!isCheckedOutReadOnly() && isExtension && hasConfiguredDateChangeTax()) {
            const selected = await askDateChangeTaxSelection();
            if (!selected) return;
            dateTaxSelection = selected;
        }

        if (state.hasMixedRoomDates === true && datesChanged)
            return message('Rooms have different stay dates; use room-level dates, not the master Guest Details dates.', 'error');

        if (isCheckedOutReadOnly() && datesChanged) {
            if (newArrival !== loadedStayArrival)
                return message('Arrival date is locked after checkout. Only departure may be corrected.', 'error');
            if (!window.confirm('Correct this completed stay departure date? Only Room Rent dates and nights will be corrected. Charged amounts, payment transactions and any issued fiscal invoice remain unchanged.')) return;
        }
        updatingGuestInfo = true;
        const updateButton = byId('updateGuest');
        if (updateButton) updateButton.disabled = true;
        showBusy('Updating guest…');
        try {
            const result = await api(urls.updateGuest, {
                method: 'POST',
                body: {
                    guest,
                    dateTaxSelectionConfirmed: !!dateTaxSelection.confirmed,
                    applyGstToDateChange: !!dateTaxSelection.applyGst,
                    applyBedTaxToDateChange: !!dateTaxSelection.applyBedTax
                }
            });
            if (!result.ok) return message(result.message || 'Guest information was not saved.', 'error');
            lastQuickNameSnapshot = currentNameSnapshot();
            try {
                await refreshReservationUi(regId, result.message || 'Guest details updated successfully.', 'success');
            } catch (refreshError) {
                message('Guest details were saved, but the screen could not reload the updated record. Refresh this page to verify. ' + refreshError.message, 'error');
            }
        } catch (e) { message(e.message, 'error'); }
        finally {
            updatingGuestInfo = false;
            if (updateButton) updateButton.disabled = false;
            hideBusy();
        }
    }

    async function proceedFromGuestInfo() {
        if (!(await ensureGuestSaved())) return;
        const roomCard = byId('roomsHeading')?.closest('.card');
        (roomCard || byId('chargeCategory'))?.scrollIntoView({ behavior: 'smooth', block: 'start' });
        setTimeout(() => byId('chargeCategory')?.focus(), 250);
    }

    function isServiceChargeMode() {
        return (byId('chargeCategory')?.value || '') === 'Services';
    }

    function isRoomChargeMode() {
        const value = byId('chargeCategory')?.value || '';
        return !!value && value !== 'Services';
    }

    function selectedRoomCategoryId() {
        const option = byId('chargeCategory')?.selectedOptions?.[0];
        return option?.dataset.categoryId || option?.value || '';
    }

    function selectedRoomOccupancyLimits() {
        const option = byId('chargeCategory')?.selectedOptions?.[0];
        return {
            configured: option?.dataset.occupancyConfigured === '1',
            adults: Math.max(0, Number(option?.dataset.adultLimit || 0)),
            children: Math.max(0, Number(option?.dataset.childLimit || 0)),
            infants: Math.max(0, Number(option?.dataset.infantLimit || 0))
        };
    }

    function setOccupancyInput(inputId, limitId, max, value) {
        const input = byId(inputId);
        const label = byId(limitId);
        if (!input) return;
        const safeMax = Math.max(0, Number(max || 0));
        input.min = '0';
        input.max = String(safeMax);
        input.value = String(Math.min(safeMax, Math.max(0, Number(value || 0))));
        input.disabled = !isRoomChargeMode();
        if (label) label.textContent = `(Max ${safeMax})`;
    }

    function applyRoomOccupancyLimits({ preserveValues = false } = {}) {
        const limits = selectedRoomOccupancyLimits();
        const currentAdults = preserveValues ? Number(byId('roomAdults')?.value || 0) : (limits.adults > 0 ? 1 : 0);
        const currentChildren = preserveValues ? Number(byId('roomChildren')?.value || 0) : 0;
        const currentInfants = preserveValues ? Number(byId('roomInfants')?.value || 0) : 0;
        setOccupancyInput('roomAdults', 'roomAdultsLimit', limits.adults, currentAdults);
        setOccupancyInput('roomChildren', 'roomChildrenLimit', limits.children, currentChildren);
        setOccupancyInput('roomInfants', 'roomInfantsLimit', limits.infants, currentInfants);
        return limits;
    }

    function clampRoomOccupancyInput(input) {
        if (!input) return;
        const min = Number(input.min || 0);
        const max = Number(input.max || 0);
        const value = Math.max(min, Math.min(max, Math.floor(Number(input.value || 0))));
        input.value = String(Number.isFinite(value) ? value : min);
    }

    function roomOccupancyPayload() {
        return {
            adults: Math.max(0, parseInt(byId('roomAdults')?.value || '0', 10) || 0),
            children: Math.max(0, parseInt(byId('roomChildren')?.value || '0', 10) || 0),
            infants: Math.max(0, parseInt(byId('roomInfants')?.value || '0', 10) || 0)
        };
    }

    function validateRoomOccupancy() {
        const limits = selectedRoomOccupancyLimits();
        const occ = roomOccupancyPayload();
        if (!limits.configured) {
            message('Room occupancy settings are not configured for this room category.', 'error');
            return false;
        }
        if (occ.adults > limits.adults || occ.children > limits.children || occ.infants > limits.infants) {
            message(`Room capacity exceeded. Maximum per room: Adults ${limits.adults}, Children ${limits.children}, Infants ${limits.infants}.`, 'error');
            return false;
        }
        return true;
    }

    function currentChargeDescription() {
        return isRoomChargeMode() ? 'Room Rent' : 'Extras';
    }

    function currentChargeType() {
        return isRoomChargeMode() ? (byId('chargeCategory')?.value || '') : 'Others';
    }

    function clearRoomPlan() {
        if (byId('chargeRoom')) byId('chargeRoom').innerHTML = '<option value="">--Select--</option>';
        if (byId('ratePlan')) byId('ratePlan').innerHTML = '<option value="">--Select--</option>';
        if (byId('chargeTotal')) byId('chargeTotal').value = '';
    }

    function updateChargeMode() {
        const category = byId('chargeCategory')?.value || '';
        const serviceMode = category === 'Services';
        const roomMode = !!category && !serviceMode;
        const entry = byId('chargeEntry');

        entry?.classList.toggle('service-mode', serviceMode);
        byId('chargeDetailWrap')?.classList.toggle('hidden', !serviceMode);
        byId('chargeOptionsRow')?.classList.toggle('service-mode-options', serviceMode);
        byId('chargeRoomWrap')?.classList.toggle('hidden', !roomMode);
        byId('roomAdultsWrap')?.classList.toggle('hidden', !roomMode);
        byId('roomChildrenWrap')?.classList.toggle('hidden', !roomMode);
        byId('roomInfantsWrap')?.classList.toggle('hidden', !roomMode);
        byId('ratePlanWrap')?.classList.toggle('hidden', !roomMode || app.dataset.monthWise === '1');
        byId('promoCodeWrap')?.classList.add('hidden');
        if (byId('promoCode')) byId('promoCode').value = '';
        byId('monthlyRateWrap')?.classList.toggle('hidden', !roomMode || app.dataset.monthWise !== '1');

        if (!serviceMode && byId('chargeDetail')) byId('chargeDetail').value = '';

        if (!roomMode) {
            clearRoomPlan();
            setOccupancyInput('roomAdults', 'roomAdultsLimit', 0, 0);
            setOccupancyInput('roomChildren', 'roomChildrenLimit', 0, 0);
            setOccupancyInput('roomInfants', 'roomInfantsLimit', 0, 0);
        } else {
            applyRoomOccupancyLimits({ preserveValues: true });
        }
        applyReservationMode();
    }

    async function loadChargeTypes() {
        const description = byId('chargeDescription')?.value || '';
        const type = byId('chargeType');
        if (!type) return;
        type.innerHTML = '<option value="">--Select--</option>';
        if (!isServiceChargeMode() || !description) return;

        const items = await api(`${urls.chargeTypes}?description=${encodeURIComponent(description)}`);
        (Array.isArray(items) ? items : []).forEach(x => {
            type.insertAdjacentHTML('beforeend', `<option value="${esc(x.text || x.value)}" data-category-id="${esc(x.meta2 || x.value)}" data-extra="${esc(x.meta || '')}">${esc(x.text || x.value)}</option>`);
        });
    }

    function setRoomAvailabilityBusy(isBusy) {
        const room = byId('chargeRoom');
        const add = byId('addCharge');
        if (room) {
            room.classList.toggle('is-refreshing', !!isBusy);
            room.setAttribute('aria-busy', isBusy ? 'true' : 'false');
        }
        if (add && isRoomChargeMode()) add.disabled = !!isBusy;
    }

    async function loadAvailableRooms({ preserveSelection = false, quietUnavailable = false } = {}) {
        if (!isRoomChargeMode()) return { kept: false, selectedRoom: '' };

        const category = byId('chargeCategory')?.value || '';
        const categoryId = selectedRoomCategoryId();
        if (!category) return { kept: false, selectedRoom: '' };

        const arrival = byId('chargeArrival')?.value || byId('checkIn')?.value || '';
        const departure = byId('chargeDeparture')?.value || byId('checkOut')?.value || '';
        const room = byId('chargeRoom');
        if (!room) return { kept: false, selectedRoom: '' };

        if (!arrival || !departure) {
            if (!preserveSelection) room.innerHTML = '<option value="">Select stay dates first</option>';
            return { kept: false, selectedRoom: '' };
        }

        const arrivalDate = parseIso(arrival);
        const departureDate = parseIso(departure);
        if (!arrivalDate || !departureDate || departureDate <= arrivalDate) {
            return { kept: false, selectedRoom: room.value || '' };
        }

        const previousRoom = preserveSelection ? String(room.value || '') : '';
        const previousText = previousRoom ? (room.selectedOptions?.[0]?.text || previousRoom) : '';
        const lookupKeys = [...new Set([categoryId, category].filter(Boolean))];
        const version = ++roomAvailabilityRefreshVersion;

        roomLookupAbortController?.abort();
        roomLookupAbortController = new AbortController();
        setRoomAvailabilityBusy(true);

        // Keep the user's current choice visible while availability is re-checked.
        // Replacing the dropdown with "Loading..." made date editing feel like a reset.
        if (!preserveSelection) room.innerHTML = '<option value="">Loading rooms…</option>';

        try {
            let list = [];
            for (const key of lookupKeys) {
                const rooms = await api(`${urls.rooms}?category=${encodeURIComponent(key)}&arrival=${encodeURIComponent(arrival)}&departure=${encodeURIComponent(departure)}&regId=${encodeURIComponent(regId)}`, {
                    signal: roomLookupAbortController.signal
                });
                list = Array.isArray(rooms) ? rooms : [];
                if (list.length) break;
            }

            if (version !== roomAvailabilityRefreshVersion) return { kept: false, selectedRoom: previousRoom };

            room.innerHTML = '<option value="">--Select--</option>';
            list.forEach(x => room.insertAdjacentHTML('beforeend', `<option value="${esc(x.value)}" data-category-id="${esc(x.meta2 || categoryId)}" data-room-status="${esc(x.meta || '')}">${esc(x.text || x.value)}</option>`));
            if (!list.length) room.insertAdjacentHTML('beforeend', '<option value="" disabled>No available rooms</option>');

            const canKeep = previousRoom && list.some(x => String(x.value || '') === previousRoom);
            if (canKeep) {
                room.value = previousRoom;
            } else if (previousRoom && !quietUnavailable) {
                message(`Room ${previousText} is not available for the new dates. Please select another room.`, 'info');
            } else if (previousRoom && quietUnavailable) {
                message(`Room ${previousText} is not available for the new dates. Please select another room.`, 'info');
            }

            return { kept: !!canKeep, selectedRoom: canKeep ? previousRoom : '' };
        } catch (e) {
            if (e?.name === 'AbortError') return { kept: false, selectedRoom: previousRoom };
            if (!preserveSelection) room.innerHTML = '<option value="">Unable to load rooms</option>';
            message(e.message || 'Unable to load room numbers.', 'error');
            return { kept: false, selectedRoom: previousRoom };
        } finally {
            if (version === roomAvailabilityRefreshVersion) setRoomAvailabilityBusy(false);
        }
    }

    function cacheRatePlanList(items) {
        const list = Array.isArray(items) ? items : [];
        for (const item of list) {
            const categoryId = String(item?.meta || '').trim();
            const categoryName = String(item?.meta2 || '').trim();

            if (categoryId) {
                const key = categoryId.toLowerCase();
                const bucket = ratePlanCache.get(key) || [];
                if (!bucket.some(x => String(x?.value || '') === String(item?.value || ''))) bucket.push(item);
                ratePlanCache.set(key, bucket);
            }

            if (categoryName) {
                const key = categoryName.toLowerCase();
                const bucket = ratePlanCache.get(key) || [];
                if (!bucket.some(x => String(x?.value || '') === String(item?.value || ''))) bucket.push(item);
                ratePlanCache.set(key, bucket);
            }
        }
        return list;
    }

    function preloadRatePlans() {
        if (app.dataset.monthWise === '1') return Promise.resolve([]);
        if (allRatePlansPromise) return allRatePlansPromise;

        allRatePlansPromise = api(`${urls.ratePlans}?category=${encodeURIComponent('*')}`)
            .then(items => cacheRatePlanList(items))
            .catch(() => []);

        return allRatePlansPromise;
    }

    async function loadRatePlans({ preserveSelection = false } = {}) {
        if (!isRoomChargeMode() || app.dataset.monthWise === '1') return;

        const category = byId('chargeCategory')?.value || '';
        const categoryId = selectedRoomCategoryId();
        const plan = byId('ratePlan');
        if (!category || !plan) return;

        const previousPlan = preserveSelection ? String(plan.value || '') : '';
        const lookupKeys = [...new Set([categoryId, category].filter(Boolean).map(x => String(x).trim()))];
        if (!preserveSelection) plan.innerHTML = '<option value="">Loading rate plans…</option>';

        try {
            // The page starts this request in the background. If it is still running,
            // wait for the same promise instead of starting another API/SQL call.
            await preloadRatePlans();

            let list = [];
            for (const key of lookupKeys) {
                list = ratePlanCache.get(key.toLowerCase()) || [];
                if (list.length) break;
            }

            // Compatibility fallback for older data where category/category_id metadata
            // differs from the category dropdown.
            if (!list.length) {
                for (const key of lookupKeys) {
                    const plans = await api(`${urls.ratePlans}?category=${encodeURIComponent(key)}`);
                    list = Array.isArray(plans) ? plans : [];
                    cacheRatePlanList(list);
                    if (list.length) break;
                }
            }

            plan.innerHTML = '<option value="">--Select--</option>';
            list.forEach(x => plan.insertAdjacentHTML('beforeend', `<option value="${esc(x.value)}" data-rate="${Number(x.amount || 0)}" data-category-id="${esc(x.meta || categoryId)}">${esc(x.text || x.value)}</option>`));

            if (previousPlan && list.some(x => String(x.value || '') === previousPlan)) {
                plan.value = previousPlan;
            } else if (list.length === 1) {
                plan.selectedIndex = 1;
            }
        } catch (e) {
            if (!preserveSelection) plan.innerHTML = '<option value="">Unable to load rate plans</option>';
        }
    }

    async function loadRoomsAndPlans() {
        if (!isRoomChargeMode()) { clearRoomPlan(); return; }
        await Promise.all([
            loadAvailableRooms({ preserveSelection: false }),
            loadRatePlans({ preserveSelection: false })
        ]);
        if (app.dataset.monthWise === '1' || byId('ratePlan')?.value) await quoteRate();
    }

    function scheduleRoomDateRefresh() {
        updateChargeStayCount();
        clearTimeout(roomDateRefreshTimer);
        roomDateRefreshTimer = window.setTimeout(async () => {
            if (!isRoomChargeMode()) return;

            const arrival = byId('chargeArrival')?.value || byId('checkIn')?.value || '';
            const departure = byId('chargeDeparture')?.value || byId('checkOut')?.value || '';
            const a = parseIso(arrival);
            const d = parseIso(departure);

            // While the user is still choosing the second date, keep all current selections
            // untouched. Refresh only after there is a complete, valid date range.
            if (!a || !d || d <= a) return;

            const selectedPlan = String(byId('ratePlan')?.value || '');
            await Promise.all([
                loadAvailableRooms({ preserveSelection: true, quietUnavailable: true }),
                selectedPlan || app.dataset.monthWise === '1' ? quoteRate().catch(() => { }) : Promise.resolve()
            ]);
        }, 160);
    }

    async function quoteRate({ usePlanFallback = false } = {}) {
        if (!isRoomChargeMode()) return;
        const plan = byId('ratePlan');
        const selectedPlanOption = plan?.selectedOptions?.[0];

        // category_plan.category_id belongs to the selected rate plan and is the most
        // accurate key for rate lookup. Fall back to the room category id when older
        // data does not provide it.
        const categoryId = selectedPlanOption?.dataset.categoryId || selectedRoomCategoryId();
        const planId = app.dataset.monthWise === '1' ? 'Monthly' : (plan?.value || '');
        if (!categoryId || (app.dataset.monthWise !== '1' && !planId)) return;

        const arrival = byId('chargeArrival')?.value || byId('checkIn')?.value || '';
        const departure = byId('chargeDeparture')?.value || byId('checkOut')?.value || '';
        if (!arrival || !departure) return;

        // Give immediate feedback when a rate plan is selected. The server quote below
        // then replaces this fallback with the exact date-wise rate (datesrates / snapshot).
        if (usePlanFallback && app.dataset.monthWise !== '1') {
            const fallbackRate = toNumber(selectedPlanOption?.dataset.rate);
            const stayCount = updateChargeStayCount();
            if (fallbackRate > 0 && stayCount > 0 && byId('chargeTotal')) {
                byId('chargeTotal').value = (fallbackRate * stayCount).toFixed(2);
            }
        }

        const result = await api(urls.rateQuote, {
            method: 'POST',
            body: {
                regId,
                categoryId,
                planId,
                arrivalDate: arrival,
                departureDate: departure,
                monthWise: app.dataset.monthWise === '1',
                monthlyRate: toNumber(byId('monthlyRate')?.value)
            }
        });
        if (byId('chargeTotal')) byId('chargeTotal').value = toNumber(result.total).toFixed(2);
        if (byId('chargeNights')) byId('chargeNights').value = result.stayCount || updateChargeStayCount();
    }

    async function addCharge() {
        if (isCheckedOutReadOnly()) {
            if (state.canAddCheckedOutService !== true)
                return message('This checked-out reservation cannot accept service adjustments. Check Edit Details After Checkout permission and fiscal invoice status.', 'error');
            if (!isServiceChargeMode())
                return message('Rooms cannot be added after checkout. Select Services / Charges.', 'error');
        }
        if (!(await ensureGuestSaved())) return;

        const isRoom = isRoomChargeMode();
        const isService = isServiceChargeMode();
        if (!isRoom && !isService) return message('Select a category.', 'error');

        const description = currentChargeDescription();
        const category = currentChargeType();
        const detail = byId('chargeDetail')?.value.trim() || '';
        if (isService && !detail) return message('Enter service / charge details.', 'error');
        if (isRoom && !byId('chargeRoom')?.value) return message('Select a room number.', 'error');
        if (isRoom && app.dataset.monthWise !== '1' && !byId('ratePlan')?.value) return message('Select a rate plan.', 'error');
        if (isRoom && !validateRoomOccupancy()) return;

        const amount = toNumber(byId('chargeTotal')?.value);
        if (amount === 0 && !['Complementary'].includes(byId('paymentMethod')?.value || '')) {
            const proceed = await askConfirm('Zero Amount', 'The selected charge total is 0. Continue?', 'Continue');
            if (!proceed) return;
        }

        if (isCheckedOutReadOnly()) {
            const approved = await askConfirm(
                'Post-checkout service adjustment',
                'This will change the final reservation balance. Previously issued fiscal invoices cannot be changed here. Continue?',
                'Add Adjustment');
            if (!approved) return;
        }

        const addButton = byId('addCharge');
        const addButtonHtml = addButton?.innerHTML || '';
        if (addButton) {
            addButton.disabled = true;
            addButton.innerHTML = `<i class="fa-solid fa-circle-notch fa-spin"></i>${isRoom ? 'Adding…' : 'Adding…'}`;
        }
        try {
            const plan = byId('ratePlan');
            const occupancy = roomOccupancyPayload();
            const arrival = byId('chargeArrival')?.value || byId('checkIn')?.value;
            const departure = byId('chargeDeparture')?.value || byId('checkOut')?.value;
            const result = await api(urls.addCharge, {
                method: 'POST',
                body: {
                    regId,
                    visitId,
                    description,
                    category,
                    categoryId: isRoom ? selectedRoomCategoryId() : '',
                    typeValue: category,
                    deductionInfo: detail,
                    roomNo: isRoom ? (byId('chargeRoom')?.value || '') : '',
                    roomAdults: isRoom ? occupancy.adults : 0,
                    roomChildren: isRoom ? occupancy.children : 0,
                    roomInfants: isRoom ? occupancy.infants : 0,
                    ratePlanId: isRoom && app.dataset.monthWise !== '1' ? (plan?.value || '') : (isRoom ? 'Monthly' : ''),
                    ratePlanName: isRoom && app.dataset.monthWise !== '1' ? (plan?.selectedOptions?.[0]?.text || '') : (isRoom ? 'Monthly' : ''),
                    promoCode: '',
                    arrivalDate: arrival,
                    departureDate: departure,
                    rate: amount,
                    numberOfRooms: 1,
                    discount: toNumber(byId('discount')?.value),
                    applyGst: !!byId('gst')?.checked,
                    applyBedTax: !!byId('bedTax')?.checked,
                    reservationDateMode: dateMode(),
                    monthlyRate: toNumber(byId('monthlyRate')?.value)
                }
            });
            if (!result.ok) return message(result.message, 'error');
            const addedCharge = result.data?.charge || null;
            const added = addedCharge ? appendChargeRow(addedCharge) : null;
            if (result.data?.totals) applyTotalsSnapshot(result.data.totals);
            if (addedCharge) {
                state.charges = [...(Array.isArray(state.charges) ? state.charges : []), addedCharge];
            }
            message(result.message, 'success');

            // Keep the entry controls ready for the next room/service without reloading the page.
            if (isRoom) {
                const roomSelect = byId('chargeRoom');
                const usedRoom = String(addedCharge?.roomNo || roomSelect?.value || '');
                if (roomSelect && usedRoom) {
                    const usedOption = [...roomSelect.options].find(o => o.value === usedRoom);
                    usedOption?.remove();
                    roomSelect.value = '';
                }
                applyRoomOccupancyLimits({ preserveValues: false });
            } else if (byId('chargeDetail')) {
                byId('chargeDetail').value = '';
            }
            if (byId('discount')) byId('discount').value = '0';
            if (byId('chargeTotal')) byId('chargeTotal').value = '';

            if (added) {
                added.classList.add('row-attention');
                added.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
                const pending = added.querySelector('.room-check');
                if (pending) {
                    pending.checked = true;
                    setTimeout(() => pending.focus({ preventScroll: true }), 80);
                }
                setTimeout(() => added.classList.remove('row-attention'), 1400);
            }
        } catch (e) { message(e.message, 'error'); }
        finally {
            if (addButton) { addButton.disabled = false; addButton.innerHTML = addButtonHtml; }
        }
    }

    function chargeDateValue(value) {
        return String(value || '').slice(0, 10);
    }

    function syncCheckInActionFromRows() {
        const status = String(state.reservationStatus || '').trim().toLowerCase().replace(/[_-]+/g, ' ').replace(/\s+/g, ' ');
        const hasPendingRoom = !!byId('chargeRows')?.querySelector('.room-check');
        setVisible('complete', !status || status === 'reservation' || hasPendingRoom);
    }

    function renumberChargeRows() {
        // The visual sequence-number column was intentionally removed. Keep this
        // helper for existing callers; it now only restores the empty-row state.
        const rows = $$('#chargeRows tr[data-charge-id]');
        if (!rows.length && byId('chargeRows')) {
            byId('chargeRows').innerHTML = '<tr class="table-empty"><td colspan="16">No charges added yet. Save the guest, then add a room or service.</td></tr>';
        }
    }

    function appendChargeRow(charge) {
        if (!charge || !byId('chargeRows')) return null;
        const tbody = byId('chargeRows');
        tbody.querySelector('.table-empty')?.remove();

        const id = Number(charge.id || 0);
        if (!id) return null;
        const description = String(charge.description || '');
        const category = String(charge.category || charge.typeValue || '');
        const roomNo = String(charge.roomNo || '');
        const status = String(charge.reservationStatus || '');
        const arrival = chargeDateValue(charge.arrivalDate);
        const departure = chargeDateValue(charge.departureDate);
        const nights = toNumber(charge.nights);
        const rate = toNumber(charge.rate);
        const baseCharge = toNumber(charge.charge);
        const isRoom = description.toLowerCase() === 'room rent';
        // Use the whole-stay base when it exists; preserve the old MVC nightly-rate layout.
        const units = Math.max(1, nights);
        const legacyBase = baseCharge > 0 ? baseCharge :
            (toNumber(charge.totalAmount) - toNumber(charge.gst) - toNumber(charge.bedTax) + toNumber(charge.discount) > 0
                ? toNumber(charge.totalAmount) - toNumber(charge.gst) - toNumber(charge.bedTax) + toNumber(charge.discount) : rate);
        const oldMvcNightly = isRoom && baseCharge > 0 && rate > 0 && Math.abs(rate * units - baseCharge) <= 0.05;
        const ratePerNight = isRoom ? (oldMvcNightly ? rate : Math.round(legacyBase / units * 100) / 100) : rate;
        const detailText = isRoom ? description : (String(charge.deductionInfo || '').trim() || description);
        const guestName = String(charge.guestName || '').trim();
        const planName = String(charge.ratePlanName || charge.ratePlanId || '');
        const canSelect = charge.canSelectForCheckIn === true;
        const selected = charge.selectedForCheckIn !== false;
        const canChangeRoom = charge.canChangeRoom === true;
        const canDelete = charge.canDelete === true;
        const deleteLockTitle = String(charge.deleteLockTitle || '');
        const canEditRate = charge.canEditRate === true && isRoom;
        const canEditDiscount = charge.canEditDiscount === true && isRoom;

        const row = document.createElement('tr');
        row.dataset.chargeId = String(id);
        row.dataset.room = roomNo;
        row.dataset.category = category;
        row.dataset.status = status;
        row.dataset.arrival = arrival;
        row.dataset.departure = departure;
        const statusKey = status.toLowerCase().replace(/[\s_-]+/g, '');
        if (isRoom && (statusKey === 'checkout' || statusKey === 'checkedout')) {
            row.classList.add('charge-row-checkedout');
        }

        // Only Room Rent rows carry room-specific context in the visible grid.
        // Services/other charges keep their financial columns but Type, Room, Guest
        // and Stay remain intentionally blank.
        const visibleType = isRoom ? esc(category) : '';
        const visibleRoom = isRoom
            ? `<span class="room-number-text">${esc(roomNo || '—')}</span>${canChangeRoom ? `<button type="button" class="reservation-room-edit-btn" data-room-change="${id}" title="Change this room" aria-label="Change room ${esc(roomNo)}"><i class="fa-solid fa-pen"></i></button>` : ''}`
            : '';
        const visibleGuest = isRoom ? esc(guestName || '—') : '';
        const visibleStay = isRoom
            ? `${esc(formatDate(arrival) || '—')} → ${esc(formatDate(departure) || '—')}<br /><small>${nights.toLocaleString(undefined, { maximumFractionDigits: 2 })} ${app.dataset.monthWise === '1' ? 'month(s)' : 'night(s)'}</small>`
            : '';

        row.innerHTML = `
            <td>${canSelect
                ? `<input class="room-check" type="checkbox" value="${id}" data-room="${esc(roomNo)}" ${selected ? 'checked' : ''} title="Select this pending room for check-in" />`
                : '<i class="fa-solid fa-lock table-lock" title="This row is not available for check-in selection."></i>'}</td>
            <td>${esc(detailText)}</td>
            <td>${visibleType}</td>
            <td class="room-cell reservation-room-number-cell">${visibleRoom}</td>
            <td class="num occupancy-cell" data-occupancy-field="adults" title="Double-click to edit guest counts">${isRoom ? esc(charge.roomAdults ?? 0) : ''}</td>
            <td class="num occupancy-cell" data-occupancy-field="children" title="Double-click to edit guest counts">${isRoom ? esc(charge.roomChildren ?? 0) : ''}</td>
            <td class="num occupancy-cell" data-occupancy-field="infants" title="Double-click to edit guest counts">${isRoom ? esc(charge.roomInfants ?? 0) : ''}</td>
            <td class="guest-cell inline-editable-cell" data-value="${isRoom ? esc(guestName) : ''}" data-can-edit-guest="${isRoom && statusKey !== 'checkout' && statusKey !== 'checkedout' ? '1' : '0'}" title="${isRoom && statusKey !== 'checkout' && statusKey !== 'checkedout' ? 'Double-click to edit guest name' : (isRoom ? 'Checked-out stay is read-only' : '')}">${visibleGuest}</td>
            <td>${visibleStay}</td>
            <td>${esc(planName)}</td>
            <td class="num rate-cell inline-editable-cell" data-value="${ratePerNight}" data-can-edit-rate="${canEditRate ? '1' : '0'}" title="${canEditRate ? 'Double-click to edit rate per night' : 'Rate update not permitted'}">${money(ratePerNight)}</td>
            <td data-charge-col="discount" data-value="${toNumber(charge.discount)}" data-can-edit-discount="${canEditDiscount ? '1' : '0'}" title="${canEditDiscount ? 'Double-click to edit total room discount' : 'Discount update not permitted'}" class="num discount-cell ${canEditDiscount ? 'inline-editable-cell' : ''}">${money(charge.discount)}</td>
            <td data-charge-col="gst" data-value="${toNumber(charge.gst)}" class="num">${money(charge.gst)}</td>
            <td data-charge-col="bedtax" data-value="${toNumber(charge.bedTax)}" class="num">${money(charge.bedTax)}</td>
            <td class="num charge-total-cell" data-value="${toNumber(charge.totalAmount)}"><b>${money(charge.totalAmount)}</b></td>
            <td class="row-actions">
                ${canDelete
                    ? '<button type="button" class="icon-action danger" data-action="delete" title="Delete"><i class="fa-solid fa-trash"></i></button>'
                    : (deleteLockTitle ? `<span class="icon-action is-disabled" title="${esc(deleteLockTitle)}"><i class="fa-solid fa-lock"></i></span>` : '')}
            </td>`;
        tbody.appendChild(row);
        renumberChargeRows();
        syncChargeOptionalColumns();
        syncCheckInActionFromRows();
        return row;
    }

    function openChargeOccupancyEditor(row) {
        const paymentId = Number(row?.dataset.chargeId || 0);
        if (!paymentId || !regId) return;
        if (isCheckedOutReadOnly(row.dataset.status || state.reservationStatus)) return;
        const cells = [...row.querySelectorAll('td.occupancy-cell')];
        if (cells.length !== 3) return;
        const old = cells.map(x => Math.max(0, Number(x.textContent.trim()) || 0));
        const shade = document.createElement('div');
        shade.className = 'mvc-counts-shade';
        shade.innerHTML = `<div class="mvc-counts-dialog" role="dialog" aria-modal="true" aria-labelledby="mvcCountsTitle">
          <header><b id="mvcCountsTitle">Edit Room Guests</b><button type="button" data-counts-close title="Close">×</button></header>
          <p>Room ${esc(row.dataset.room || '—')} · Change counts for this specific stay segment.</p>
          <div class="mvc-counts-grid">
            <label>Adults<input type="number" data-guest-count="adults" min="0" max="30" step="1" value="${old[0]}"></label>
            <label>Children<input type="number" data-guest-count="children" min="0" max="30" step="1" value="${old[1]}"></label>
            <label>Infants<input type="number" data-guest-count="infants" min="0" max="30" step="1" value="${old[2]}"></label></div>
          <footer><button type="button" data-counts-close>Cancel</button><button type="button" data-counts-save>Save Guests</button></footer></div>`;
        document.body.appendChild(shade);
        const close = () => shade.remove();
        shade.querySelectorAll('[data-counts-close]').forEach(b => b.onclick = close);
        shade.addEventListener('click', e => { if (e.target === shade) close(); });
        shade.addEventListener('keydown', e => { if (e.key === 'Escape') close(); });
        const save = shade.querySelector('[data-counts-save]');
        save.onclick = async () => {
            const numbers = ['adults','children','infants'].map(key => Number(shade.querySelector(`[data-guest-count="${key}"]`).value));
            if (numbers.some(x => !Number.isInteger(x) || x < 0 || x > 30) || numbers.reduce((a,b)=>a+b,0)===0)
                return message('Enter valid whole-number guest counts with at least one guest.', 'error');
            save.disabled = true;
            try {
                const response = await api('/Calendar/UpdateRoomOccupancy', {method:'POST',body:{regId,paymentId,adults:numbers[0],children:numbers[1],infants:numbers[2]}});
                if (!response.ok) return message(response.message || 'Unable to update room guest counts.', 'error');
                cells.forEach((cell,i)=>cell.textContent=String(numbers[i]));
                if (Array.isArray(state.charges)) {
                    const target=state.charges.find(x=>Number(x?.id||0)===paymentId);
                    if (target){target.roomAdults=numbers[0];target.roomChildren=numbers[1];target.roomInfants=numbers[2];}
                }
                close();message('Room guest counts updated and logged.', 'success');
                try { await refreshReservationUi(regId); } catch(_) { /* server commit already succeeded */ }
            } catch(e){message(e.message || 'Unable to update room guests.', 'error');}
            finally {save.disabled=false;}
        };
        shade.querySelector('input')?.focus();
    }

    function startInlineChargeEdit(row, mode) {
        if (!row) return;
        const paymentId = Number(row.dataset.chargeId || 0);
        if (!paymentId) return;
        const numeric = mode === 'rate' || mode === 'discount';
        const cell = mode === 'rate' ? row.querySelector('.rate-cell') : mode === 'discount' ? row.querySelector('.discount-cell') : row.querySelector('.guest-cell');
        if (!cell || cell.querySelector('.inline-cell-editor')) return;

        const originalHtml = cell.innerHTML;
        const originalValue = cell.dataset.value || (numeric ? '0' : (cell.textContent.trim() === '—' ? '' : cell.textContent.trim()));
        const editor = document.createElement('div');
        editor.className = 'inline-cell-editor';
        editor.innerHTML = `<input class="inline-cell-input" ${numeric ? 'type="number" min="0" step="0.01"' : 'type="text" maxlength="100"'}><button type="button" class="inline-cell-save" title="Save"><i class="fa-solid fa-check"></i></button><button type="button" class="inline-cell-cancel" title="Cancel"><i class="fa-solid fa-xmark"></i></button>`;
        cell.innerHTML = '';
        cell.appendChild(editor);
        const input = editor.querySelector('input');
        input.value = originalValue;
        input.focus();
        input.select();

        const cancel = () => { cell.innerHTML = originalHtml; };
        const save = async () => {
            const value = input.value.trim();
            if (numeric && (!value || !input.validity.valid || !Number.isFinite(Number(value)) || Number(value) < 0)) return message(`Enter a valid ${mode}.`, 'error');
            if (mode === 'guest-name' && !value) return message('Guest name cannot be empty.', 'error');
            showBusy(mode === 'rate' ? 'Updating rate…' : mode === 'discount' ? 'Updating discount…' : 'Updating room guest…');
            try {
                const result = mode === 'rate'
                    ? await api(urls.updateRate, { method: 'POST', body: { regId, paymentId, rate: toNumber(value) } })
                    : mode === 'discount' ? await api(urls.updateDiscount, { method: 'POST', body: { regId, paymentId, discount: Number(value) } })
                    : await api(urls.updateGuestName, { method: 'POST', body: { regId, paymentId, guestName: value } });
                if (!result.ok) return message(result.message, 'error');
                if (numeric) {
                    applyInlineRateResult(row, result.data);
                } else {
                    cell.dataset.value = value;
                    cell.textContent = value || '—';
                }
                message(result.message || 'Updated successfully.', 'success');
            } catch (e) { message(e.message, 'error'); }
            finally { hideBusy(); }
        };
        editor.querySelector('.inline-cell-save')?.addEventListener('click', save);
        editor.querySelector('.inline-cell-cancel')?.addEventListener('click', cancel);
        input.addEventListener('keydown', e => {
            if (e.key === 'Enter') { e.preventDefault(); save(); }
            if (e.key === 'Escape') { e.preventDefault(); cancel(); }
        });
    }

    function selectRoomChangeChoice(button) {
        const value = button?.dataset.room || '';
        if (!value) return;
        $$('.reservation-room-option', byId('roomChangeChoices')).forEach(x => {
            const selected = x === button;
            x.classList.toggle('is-selected', selected);
            x.setAttribute('aria-pressed', selected ? 'true' : 'false');
        });
        if (byId('roomChangeSelected')) byId('roomChangeSelected').value = value;
        const save = byId('roomChangeSave');
        if (save) {
            save.disabled = false;
            save.classList.remove('is-disabled');
        }
    }

    async function openRoomChangeForRow(row, paymentId) {
        if (!row || !paymentId) return;
        showBusy('Loading available rooms…');
        try {
            const items = await api(`${urls.roomChangeOptions}?paymentId=${paymentId}`);
            const choices = byId('roomChangeChoices');
            const empty = byId('roomChangeEmpty');
            const save = byId('roomChangeSave');
            if (choices) choices.innerHTML = '';
            if (byId('roomChangePaymentId')) byId('roomChangePaymentId').value = String(paymentId);
            if (byId('roomChangeSelected')) byId('roomChangeSelected').value = '';
            if (byId('roomChangeCurrent')) byId('roomChangeCurrent').textContent = `Room ${row.dataset.room || '—'}`;
            if (save) { save.disabled = true; save.classList.add('is-disabled'); }

            const rooms = Array.isArray(items) ? items : [];
            if (empty) empty.classList.toggle('hidden', rooms.length > 0);

            rooms.forEach(x => {
                const room = String(x.value || x.text || '').trim();
                if (!room || !choices) return;
                choices.insertAdjacentHTML('beforeend', `
          <button type="button" class="reservation-room-option" data-room="${esc(room)}" aria-pressed="false">
            <span class="reservation-room-option-icon"><i class="fa-solid fa-bed"></i></span>
            <span class="reservation-room-option-main">
              <span class="reservation-room-option-number">Room ${esc(room)}</span>
              <span class="reservation-room-option-status">Available</span>
            </span>
          </button>`);
            });
            choices?.querySelectorAll('.reservation-room-option').forEach(btn =>
                btn.addEventListener('click', () => selectRoomChangeChoice(btn)));

            openModal('roomChangeModal');
        } catch (e) {
            message(e.message || 'Unable to load available rooms.', 'error');
        } finally {
            hideBusy();
        }
    }

    async function chargeRowAction(button, row) {
        const id = Number(row.dataset.chargeId || 0);
        const action = button.dataset.action;
        if (!id || !action) return;
        if (isCheckedOutReadOnly(row.dataset.status || state.reservationStatus))
            return message('Checked-out stays are read-only.', 'error');
        if (action === 'delete') {
            const description = row.children?.[1]?.textContent?.trim() || 'this room / charge';
            const room = row.dataset.room ? ` (Room ${row.dataset.room})` : '';
            const confirmed = await askConfirm('Delete Room / Charge', `Are you sure you want to delete ${description}${room}?`, 'Yes, Delete');
            if (!confirmed) return;

            button.disabled = true;
            const oldDeleteHtml = button.innerHTML;
            button.innerHTML = '<i class="fa-solid fa-circle-notch fa-spin"></i>';
            row.classList.add('row-is-busy');
            try {
                const r = await api(urls.deleteCharge, { method: 'POST', body: { regId, paymentId: id } });
                if (!r.ok) return message(r.message, 'error');
                row.remove();
                if (r.data?.totals) applyTotalsSnapshot(r.data.totals);
                if (Array.isArray(state.charges)) state.charges = state.charges.filter(x => Number(x?.id || 0) !== id);

                // If the user is still working in the same room category, make the just-freed
                // room immediately selectable again without another server round-trip.
                const freedRoom = String(r.data?.roomNo || '').trim();
                const freedCategory = String(r.data?.category || '').trim();
                const roomSelect = byId('chargeRoom');
                const currentCategory = String(byId('chargeCategory')?.value || '').trim();
                if (app.dataset.council === '1' && freedRoom && roomSelect && currentCategory === freedCategory) {
                    // Council room access must be rechecked by the server, never locally inferred.
                    await loadAvailableRooms({ preserveSelection: true });
                } else if (freedRoom && roomSelect && currentCategory === freedCategory && ![...roomSelect.options].some(o => o.value === freedRoom)) {
                    const option = document.createElement('option');
                    option.value = freedRoom;
                    option.textContent = freedRoom;
                    roomSelect.appendChild(option);
                }

                renumberChargeRows();
                syncChargeOptionalColumns();
                syncCheckInActionFromRows();
                message(r.message || 'Charge deleted.', 'success');
            } catch (e) {
                row.classList.remove('row-is-busy');
                button.disabled = false;
                message(e.message, 'error');
            } finally {
                if (button.isConnected) { button.innerHTML = oldDeleteHtml; button.disabled = false; }
            }
            return;
        }
        if (action === 'rate') {
            startInlineChargeEdit(row, 'rate');
            return;
        }
        if (action === 'guest-name') {
            startInlineChargeEdit(row, 'guest-name');
            return;
        }
        if (action === 'change-room') {
            await openRoomChangeForRow(row, id);
        }
    }

    async function saveRoomChange() {
        const paymentId = Number(byId('roomChangePaymentId')?.value || 0);
        const newRoomNo = byId('roomChangeSelected')?.value || '';
        if (!paymentId || !newRoomNo) return message('Please select an available room.', 'error');

        const save = byId('roomChangeSave');
        if (save) save.disabled = true;
        showBusy('Changing room…');
        try {
            const r = await api(urls.changeRoom, { method: 'POST', body: { regId, paymentId, newRoomNo } });
            if (!r.ok) {
                if (save) save.disabled = false;
                return message(r.message || 'The room could not be changed.', 'error');
            }

            const changedRow = document.querySelector(`tr[data-charge-id="${paymentId}"]`);
            if (changedRow) {
                changedRow.dataset.room = r.data?.newRoom || newRoomNo;
                const roomText = changedRow.querySelector('.room-number-text');
                if (roomText) roomText.textContent = r.data?.newRoom || newRoomNo;
            }

            closeModal('roomChangeModal');
            message(r.message || 'Room changed successfully.', 'success');
            // Room assignment does not change rates/totals, so avoid a full page reload.
            // This mirrors the WebForms UpdatePanel feel and makes the action immediate.
        } catch (e) {
            if (save) save.disabled = false;
            message(e.message || 'The room could not be changed.', 'error');
        } finally {
            hideBusy();
        }
    }

    function selectedCheckInRows() {
        const checks = $$('.room-check:checked');
        return {
            ids: checks.map(x => Number(x.value)).filter(Boolean),
            rooms: checks.map(x => x.dataset.room || '').filter(Boolean)
        };
    }

    async function completeCheckIn(saveAndPrint = false) {
        if (!(await ensureGuestSaved()) || !validateGuest()) return;
        const selected = selectedCheckInRows();
        if (!selected.ids.length && !selected.rooms.length) return message('Select at least one Room Rent row to check in.', 'error');
        let method = byId('paymentMethod')?.value || '';
        if (byId('complementary')?.checked) method = 'Complementary';
        const paid = toNumber(byId('paidAmount')?.value);
        if (isCompanyCredit(method)) {
            if (paid > 0) return message('Choose a receipt payment method before recording payment.', 'error');
            method = '';
        }
        if (paid > 0 && !method) return message('Select a payment method.', 'error');
        showBusy(saveAndPrint ? 'Checking in and preparing invoice…' : 'Completing check-in…');
        try {
            const r = await api(urls.completeCheckIn, {
                method: 'POST',
                body: {
                    guest: guestPayload(),
                    selectedChargeIds: selected.ids,
                    selectedRoomNos: selected.rooms,
                    paymentMethod: method,
                    paidAmount: paid,
                    roomSecurity: 0,
                    securityNote: '',
                    completeCheckIn: true,
                    saveAndPrint,
                    postAndPrint: false,
                    postPrintPaymentMethod: ''
                }
            });
            if (!r.ok) return message(r.message, 'error');
            regId = r.regId || regId;
            message(r.message || 'Check-in completed.', 'success');
            if (saveAndPrint && r.redirectUrl) window.open(r.redirectUrl, '_blank', 'noopener');
            await refreshReservationUi(regId);
        } catch (e) { message(e.message, 'error'); } finally { hideBusy(); }
    }

    function renumberPaymentLogRows() {
        const tbody = byId('paymentLogRows');
        if (!tbody) return;
        const rows = [...tbody.querySelectorAll('tr[data-payment-log-id]')];
        rows.forEach((row, index) => {
            const cell = row.cells?.[0];
            if (cell) cell.textContent = String(index + 1);
        });
        if (!rows.length) tbody.innerHTML = '<tr><td colspan="6" class="payment-log-empty">No payment recorded yet.</td></tr>';
    }

    function appendPaymentLogRow(payment) {
        const tbody = byId('paymentLogRows');
        if (!tbody || !payment) return null;

        const id = Number(payment.id || 0);
        if (!id) return null;

        tbody.querySelector('.payment-log-empty')?.closest('tr')?.remove();

        const amount = toNumber(payment.amount);
        const refundable = toNumber(payment.remainingRefundable ?? payment.refundableAmount ?? (payment.canRefund ? Math.abs(amount) : 0));
        const method = String(payment.method || '');
        const receipt = String(payment.receipt || '');
        const dateText = payment.date ? formatDateTime(payment.date) : '—';
        const canRefund = payment.canRefund === true && refundable > 0.005;

        const row = document.createElement('tr');
        row.dataset.paymentLogId = String(id);
        row.dataset.amount = String(amount);
        row.dataset.refundable = String(refundable);
        row.innerHTML = `
          <td></td>
          <td>${esc(dateText)}</td>
          <td class="num">${money(amount)}</td>
          <td>${esc(method || '—')}</td>
          <td>${receipt ? `<a href="${esc(receipt)}" target="_blank" rel="noopener">Receipt</a>` : '<span>—</span>'}</td>
          <td class="payment-option-cell">
            ${canRefund ? `<button type="button" class="btn btn-ghost" data-payment-refund="${id}"><i class="fa-solid fa-rotate-left"></i> Refund</button>` : ''}
            <button type="button" class="btn btn-ghost btn-icon payment-log-audit-btn" data-payment-audit="${id}" title="View audit log" aria-label="View audit log"><svg class="payment-audit-svg" viewBox="0 0 24 24" aria-hidden="true" focusable="false"><rect x="4.5" y="3.5" width="15" height="17" rx="2"></rect><circle cx="8" cy="8" r="0.9"></circle><path d="M11 8h5"></path><circle cx="8" cy="12" r="0.9"></circle><path d="M11 12h5"></path><circle cx="8" cy="16" r="0.9"></circle><path d="M11 16h5"></path></svg></button>
          </td>`;
        tbody.prepend(row);
        renumberPaymentLogRows();
        return row;
    }

    function applyPaymentMutationResult(result) {
        const data = result?.data || {};
        if (data.totals) applyTotalsSnapshot(data.totals);
        if (data.payment) appendPaymentLogRow(data.payment);
    }

    async function recordPayment() {
        if (!regId) return message('Save or load a guest first.', 'error');

        const amountInput = byId('paidAmount');
        const button = byId('recordPayment');
        const amount = toNumber(amountInput?.value);
        const method = (byId('paymentMethod')?.value || '').trim();
        const isComplementary = method.toLowerCase() === 'complementary';

        if (isCompanyCredit(method)) return message('Bill to Company is applied at final checkout. Choose a receipt method to record payment.', 'info');
        if (!method) return message('Select a payment method.', 'error');
        if (!isComplementary && amount <= 0) {
            amountInput?.focus();
            return message('Enter a paid amount greater than 0.', 'error');
        }

        if (button) button.disabled = true;
        showBusy('Recording payment…');
        try {
            const r = await api(urls.recordPayment, {
                method: 'POST',
                body: {
                    regId,
                    visitId,
                    amount: isComplementary ? 0 : amount,
                    method,
                    roomSecurity: 0,
                    note: ''
                }
            });
            if (!r?.ok) return message(r?.message || 'Unable to record payment.', 'error');

            if (amountInput) amountInput.value = '0';
            applyPaymentMutationResult(r);
            message(r.message || 'Payment recorded successfully.', 'success');
        } catch (e) {
            message(e.message || 'Unable to record payment.', 'error');
        } finally {
            hideBusy();
            if (button) button.disabled = false;
        }
    }

    function openRefundPaymentModal(logId, refundableAmount) {
        const amount = Math.max(0, toNumber(refundableAmount));
        if (!logId || amount <= 0) return message('This payment has no refundable balance.', 'error');
        if (!window.RefundPayment || typeof window.RefundPayment.open !== 'function')
            return message('Refund component is not loaded.', 'error');

        window.RefundPayment.open({
            regId,
            logId,
            refundableAmount: amount,
            currencySymbol: currency || '£',
            notify: (text, isError) => message(text, isError ? 'error' : 'success'),
            onCompleted: async () => {
                await refreshReservationUi(regId);
            }
        });
    }

    async function showPaymentAudit(id) {
        const content = byId('auditContent');
        if (!content || !id) return;

        content.className = 'payment-audit-loading';
        content.textContent = 'Loading...';
        openModal('auditModal');

        try {
            const data = await api(`${urls.paymentAudit}?id=${id}`);
            if (!data || !data.ok) {
                content.className = 'payment-audit-loading';
                content.textContent = data && data.message ? data.message : 'Payment log not found.';
                return;
            }

            const row = (label, value) => {
                const wrapper = document.createElement('div');
                wrapper.className = 'payment-audit-row';

                const key = document.createElement('div');
                key.className = 'payment-audit-label';
                key.textContent = label;

                const val = document.createElement('div');
                val.className = 'payment-audit-value';
                val.textContent = value || '—';

                wrapper.append(key, val);
                return wrapper;
            };

            content.className = 'payment-audit-box';
            content.replaceChildren(
                row('Created Date', data.createdDateTime),
                row('Username', data.username),
                row('IP Address', data.ipAddress)
            );
        } catch (e) {
            content.className = 'payment-audit-loading';
            content.textContent = 'Unable to load payment log.';
            message(e.message, 'error');
        }
    }

    async function undoCheckIn() {
        if (!regId) return;
        if (!(await askConfirm('Undo Check-In', 'Return this checked-in guest to Reservation status? Amounts and payment history are not removed.', 'Undo Check-In'))) return;
        showBusy('Undoing check-in…');
        try {
            const r = await api(urls.undoCheckIn, { method: 'POST', body: { regId } });
            if (!r.ok) return message(r.message, 'error');
            message(r.message, 'success'); await refreshReservationUi(regId);
        } catch (e) { message(e.message, 'error'); } finally { hideBusy(); }
    }

    async function checkOut() {
        if (!regId) return;
        const targetRegId = regId;
        const targetHotelId = String(state.hotelId || '');
        const targetContext = companyCreditContext();
        const lookupVersion = ++creditLookupVersion;
        const isCurrent = () => targetRegId === regId && targetHotelId === String(state.hotelId || '') && targetContext === companyCreditContext();
        try {
            const rooms = await api(`${urls.checkoutRooms}?regId=${encodeURIComponent(regId)}`);
            if (!Array.isArray(rooms) || !rooms.length) return message('No currently checked-in rooms for this reservation.', 'error');
            if (!isCurrent()) return;
            const credit = await api(`${urls.companyCredit}?regId=${encodeURIComponent(targetRegId)}&expectedHotelId=${encodeURIComponent(targetHotelId)}`).catch(()=>null);
            if (!isCurrent() || lookupVersion !== creditLookupVersion) return;
            const creditBox=byId('checkoutCompanyCredit'), billCheck=byId('billCompanyCheck'), paymentMethod=byId('paymentMethod');
            const eligible = applyCompanyCreditQuote(credit);
            // Selecting the existing method and the confirmation checkbox represent
            // the same intention; partial checkout temporarily suppresses credit.
            let wantsCredit = eligible && isCompanyCredit(paymentMethod?.value);
            if(billCheck) billCheck.checked=wantsCredit;
            if(byId('companyCreditText')) byId('companyCreditText').textContent=credit?.eligible ? credit.company+' · '+money(credit.remaining) : '';
            const list = byId('checkoutRoomList');
            list.innerHTML = rooms.map(r => `
                <label class="mvc-checkout-room">
                    <input type="checkbox" class="mvc-checkout-room-check" value="${Number(r.paymentId)}" checked />
                    <span><b>Room ${esc(r.roomNo || 'Unassigned')}</b> · ${esc(r.category || '')}
                    <small>${esc(r.guestName || 'Guest')} · Arrival ${esc(String(r.arrival || '').slice(0,10))} · Scheduled departure ${esc(String(r.departure || '').slice(0,10))}</small></span>
                </label>`).join('');
            const selectAll = byId('checkoutSelectAll');
            selectAll.checked = true;
            selectAll.indeterminate = false;
            const confirmButton = byId('checkoutConfirmSelected');
            let checkoutSubmitting = false;
            let checkoutCompleted = false;
            const syncAll = () => {
                const checks = $$('.mvc-checkout-room-check', list);
                const chosen = checks.filter(c => c.checked).length;
                selectAll.checked = chosen === checks.length;
                selectAll.indeterminate = chosen > 0 && chosen < checks.length;
                byId('checkoutSelectedCount').textContent = `${chosen} of ${checks.length} rooms selected`;
                const savedMatches=String(byId('company')?.value || retainedCompany || '').trim().toLowerCase() === String(credit?.company||'').trim().toLowerCase();
                const canBill=!!credit?.eligible && savedMatches && eligible && isCurrent() && chosen > 0 && chosen===checks.length;
                if(byId('checkoutCreditNote')) {
                    const note=credit?.reason || (credit?.eligible && !savedMatches ? 'Save the selected company in Guest Info before using Bill to Company.' : '');
                    byId('checkoutCreditNote').textContent=note;
                    byId('checkoutCreditNote').classList.toggle('hidden',!note);
                }
                creditBox?.classList.toggle('hidden',!canBill);
                if(billCheck) billCheck.checked = canBill && wantsCredit;
                if(paymentMethod) paymentMethod.value = canBill && wantsCredit ? 'Bill to Company' : previousReceiptMethod;
                syncCreditPaymentUi();
                confirmButton.disabled = checkoutSubmitting || chosen === 0;
            };
            selectAll.onchange = () => { if (checkoutSubmitting) return; $$('.mvc-checkout-room-check', list).forEach(c => { c.checked = selectAll.checked; }); syncAll(); };
            list.onchange = syncAll;
            if(billCheck) billCheck.onchange=()=>{
                wantsCredit = !!billCheck.checked;
                creditOptedOut = !wantsCredit;
                syncAll();
            };
            confirmButton.onclick = async () => {
                if (checkoutSubmitting || checkoutCompleted) return; // Prevent duplicate checkout requests.
                if (!isCurrent()) return message('Reservation changed. Close checkout and try again.', 'error');
                syncAll();
                const ids = $$('.mvc-checkout-room-check:checked', list).map(c => Number(c.value));
                if (!ids.length) return;
                const billSelected = !!billCheck?.checked;
                const selectedMethod=paymentMethod?.value || '';
                const method = billSelected ? 'Bill to Company' : (isCompanyCredit(selectedMethod) ? '' : selectedMethod);
                checkoutSubmitting = true;
                confirmButton.disabled = true;
                confirmButton.setAttribute('aria-busy', 'true');
                const originalLabel = confirmButton.innerHTML;
                confirmButton.innerHTML = '<i class="fa-solid fa-spinner fa-spin" aria-hidden="true"></i> Processing Checkout…';
                const modalControls = [selectAll, ...(billCheck ? [billCheck] : []), ...$$('.mvc-checkout-room-check', list),
                    ...$$('[data-close-modal="checkoutRoomsModal"]')];
                modalControls.forEach(el => { el.disabled = true; });
                try {
                    const r = await api(urls.checkOut, { method:'POST', body:{regId:targetRegId,paymentIds:ids,paymentMethod:method,force:false,...(billSelected ? {expectedHotelId:targetHotelId,expectedCompany:credit.company,expectedCompanyBalance:credit.remaining} : {})} });
                    if (!r.ok) return message(r.message, 'error');
                    checkoutCompleted = true;
                    ++creditLookupVersion;
                    // Do not let the old modal restore its credit choice after a successful checkout.
                    applyCompanyCreditQuote(null);
                    closeModal('checkoutRoomsModal');
                    message(r.message, 'success');
                    if (r.redirectUrl) window.open(r.redirectUrl, '_blank', 'noopener');
                    if (isCurrent()) await refreshReservationUi(targetRegId);
                } catch(e) {
                    message(e.message || 'Checkout could not be completed.', 'error');
                } finally {
                    checkoutSubmitting = false;
                    confirmButton.innerHTML = originalLabel;
                    confirmButton.removeAttribute('aria-busy');
                    modalControls.forEach(el => { el.disabled = false; });
                    if (!checkoutCompleted && isCurrent()) syncAll();
                }
            };
            syncAll();
            openModal('checkoutRoomsModal');
        } catch (e) { message(e.message || 'Unable to load checked-in rooms.', 'error'); }
    }

    async function undoCheckOut() {
        if (!regId) return message('Open a reservation first.', 'error');
        try {
            const rooms = await api(`${urls.undoCheckoutRooms}?regId=${encodeURIComponent(regId)}`);
            const list = byId('undoCheckoutRoomList');
            if (!Array.isArray(rooms) || !rooms.length)
                return message('No checked-out rooms are available, or Undo Checkout permission is not assigned.', 'error');
            const escapeHtml = v => String(v == null ? '' : v).replace(/[&<>"']/g, x => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[x]));
            // Show each selected room's ORIGINAL stay dates so staff can tell
            // a historical checkout from a different guest's later booking.
            list.innerHTML = rooms.map(r=>{
                const arrival = formatDate(String(r.arrival || '').slice(0, 10)) || 'Unknown';
                const departure = formatDate(String(r.departure || '').slice(0, 10)) || 'Unknown';
                return `<label class="mvc-checkout-room-option">
                    <input type="checkbox" class="mvc-undo-checkout-room-check" value="${Number(r.paymentId)}" />
                    <span><b>Room ${escapeHtml(r.roomNo||'Unassigned')}</b>
                    <small>${escapeHtml(r.category||'')} · ${escapeHtml(r.guestName||'Guest')}</small>
                    <small>Stay: ${escapeHtml(arrival)} – ${escapeHtml(departure)}</small></span>
                </label>`;
            }).join('');
            const all=byId('undoCheckoutSelectAll'), confirmButton=byId('undoCheckoutConfirm');
            let pending=false;
            const sync=()=>{
                const boxes=$$('.mvc-undo-checkout-room-check',list), count=boxes.filter(x=>x.checked).length;
                all.checked=count===boxes.length;
                all.indeterminate=count>0 && count<boxes.length;
                byId('undoCheckoutSelectedCount').textContent=`${count} of ${boxes.length} rooms selected`;
                confirmButton.disabled=pending || !count;
            };
            all.checked=false;
            all.onchange=()=>{$$('.mvc-undo-checkout-room-check',list).forEach(x=>x.checked=all.checked);sync();};
            list.onchange=sync;
            confirmButton.onclick=async()=>{
                if(pending) return;
                const ids=$$('.mvc-undo-checkout-room-check:checked',list).map(x=>Number(x.value));
                if(!ids.length || !confirm(`Undo checkout for ${ids.length} selected room(s)? This does not reverse payments or fiscal invoices.`)) return;
                pending=true; const saved=confirmButton.innerHTML;
                confirmButton.disabled=true;
                confirmButton.innerHTML='<i class="fa-solid fa-spinner fa-spin"></i> Reopening rooms…';
                try {
                    const response=await api(urls.undoCheckout,{method:'POST',body:{regId,paymentIds:ids}});
                    if(!response.ok) return message(response.message||'Undo Checkout failed.','error');
                    closeModal('undoCheckoutRoomsModal');
                    await refreshReservationUi(regId);
                    message(response.message,'success');
                }catch(e){message(e.message||'Undo Checkout failed.','error');}
                finally{pending=false;confirmButton.innerHTML=saved;sync();}
            };
            sync(); openModal('undoCheckoutRoomsModal');
        }catch(e){message(e.message||'Unable to load checked-out rooms.','error');}
    }

    async function extendReservation() {
        const date = byId('newDeparture')?.value || '';
        if (!date) return message('Select a new departure date.', 'error');
        showBusy('Updating stay dates…');
        try {
            const r = await api(urls.extend, { method: 'POST', body: { regId, newDepartureDate: date, recalculateRates: false } });
            if (!r.ok) return message(r.message, 'error');
            closeModal('extendModal'); message(r.message, 'success'); await refreshReservationUi(regId);
        } catch (e) { message(e.message, 'error'); } finally { hideBusy(); }
    }

    async function loadLaundryCategories() {
        const items = await api(urls.laundryCategories);
        const select = byId('laundryCategory');
        select.innerHTML = '<option value="">--Select--</option>';
        (Array.isArray(items) ? items : []).forEach(x => select.insertAdjacentHTML('beforeend', `<option value="${esc(x.value)}">${esc(x.text)}</option>`));
    }

    async function loadLaundryItems() {
        const category = byId('laundryCategory')?.value || '';
        const select = byId('laundryItem');
        select.innerHTML = '<option value="">--Select--</option>';
        byId('laundrySubCategory').value = '';
        byId('laundryRate').value = '';
        byId('laundryAmount').value = '';
        if (!category) return;
        const items = await api(`${urls.laundryItems}?category=${encodeURIComponent(category)}`);
        (Array.isArray(items) ? items : []).forEach(x => select.insertAdjacentHTML('beforeend', `<option value="${esc(x.value)}" data-rate="${Number(x.amount || 0)}" data-meta="${esc(x.meta || '')}">${esc(x.text)}</option>`));
    }

    function updateLaundryAmount() {
        const opt = byId('laundryItem')?.selectedOptions?.[0];
        const rate = Number(opt?.dataset.rate || 0);
        const qty = Math.max(1, parseInt(byId('laundryQty')?.value || '1', 10) || 1);
        byId('laundryRate').value = rate.toFixed(2);
        byId('laundrySubCategory').value = opt?.dataset.meta || '';
        byId('laundryAmount').value = (rate * qty).toFixed(2);
    }

    async function addLaundry() {
        if (!regId) return message('Save or load a guest first.', 'error');
        const category = byId('laundryCategory')?.value || '';
        const item = byId('laundryItem')?.value || '';
        if (!category || !item) return message('Select laundry category and item.', 'error');
        showBusy('Adding laundry…');
        try {
            const r = await api(urls.addLaundry, { method: 'POST', body: { regId, visitId, category, item, quantity: Math.max(1, Number(byId('laundryQty')?.value || 1)), rate: toNumber(byId('laundryRate')?.value) } });
            if (!r.ok) return message(r.message, 'error');
            message(r.message, 'success'); await refreshReservationUi(regId);
        } catch (e) { message(e.message, 'error'); } finally { hideBusy(); }
    }

    async function deleteLaundry(id) {
        if (!(await askConfirm('Delete Laundry', 'Delete this laundry item?', 'Delete'))) return;
        showBusy('Deleting laundry…');
        try {
            const r = await api(urls.deleteLaundry, { method: 'POST', body: { regId, id } });
            if (!r.ok) return message(r.message, 'error');
            message(r.message, 'success'); await refreshReservationUi(regId);
        } catch (e) { message(e.message, 'error'); } finally { hideBusy(); }
    }

    async function applyDiscount() {
        if (!regId) return message('Save or load a guest first.', 'error');
        const code = byId('discountCode')?.value.trim() || '';
        if (!code) return message('Enter a discount code.', 'error');
        showBusy('Applying discount…');
        try {
            const r = await api(urls.applyDiscount, { method: 'POST', body: { regId, code } });
            if (!r.ok) return message(r.message, 'error');
            message(r.message, 'success'); await refreshReservationUi(regId);
        } catch (e) { message(e.message, 'error'); } finally { hideBusy(); }
    }

    function setSecurityPaymentMethod(method) {
        method = String(method || '').toLowerCase();
        if (!['card', 'manualcard', 'cash'].includes(method)) method = app.dataset.stripe === '1' ? 'card' : 'cash';
        const locked = String(byId('securityLockedMethod')?.value || '').toLowerCase();
        if ((byId('securityMovement')?.value || '') === 'refund' && locked) method = locked;

        if (byId('securityMethod')) byId('securityMethod').value = method;
        $$('[data-security-method]').forEach(btn => {
            btn.classList.toggle('active', btn.dataset.securityMethod === method);
            btn.disabled = !!locked && btn.dataset.securityMethod !== method;
        });
        byId('securityReaderWrap')?.classList.toggle('hidden', method !== 'card' || (byId('securityMovement')?.value || '') === 'refund');

        const msg = byId('securityActionStatusMsg');
        if (msg && (byId('securityMovement')?.value || '') !== 'refund') {
            msg.textContent = method === 'cash'
                ? 'Enter deposit amount and press Charge Now.'
                : (method === 'manualcard'
                    ? 'Enter deposit amount and continue to Stripe secure card pre-authorization.'
                    : 'Select reader, enter deposit amount and press Charge Now.');
        }
    }

    function setSecurityMode(mode, row = null) {
        const settle = mode === 'settle';
        if (settle && !pendingSecurityId && !row) {
            message('Select Refund / Deduct from a security deposit row first.', 'info');
            mode = 'deposit';
        }
        const isSettle = mode === 'settle';
        if (byId('securityMovement')) byId('securityMovement').value = isSettle ? 'refund' : 'deposit';
        byId('securityDepositFields')?.classList.toggle('hidden', isSettle);
        byId('securitySettleFields')?.classList.toggle('hidden', !isSettle);
        byId('securityPaymentMethodArea')?.classList.toggle('hidden', isSettle);
        byId('securityDepositTab')?.classList.toggle('active', !isSettle);
        byId('securitySettleTab')?.classList.toggle('active', isSettle);
        if (byId('securityModalTitle')) byId('securityModalTitle').textContent = isSettle ? 'Security Refund / Deduct' : 'Room Security';
        if (byId('saveSecurity')) byId('saveSecurity').textContent = isSettle ? 'Settle Now' : 'Charge Now';
        if (byId('securityActionStatusTitle')) byId('securityActionStatusTitle').textContent = 'Ready';
        if (byId('securityActionStatusMsg')) byId('securityActionStatusMsg').textContent =
            isSettle ? 'Enter refund amount. Remaining amount will be deducted.' : 'Select method and press Charge Now.';

        if (!isSettle) {
            if (byId('securityLockedMethod')) byId('securityLockedMethod').value = '';
            setSecurityPaymentMethod(byId('securityMethod')?.value || (app.dataset.stripe === '1' ? 'card' : 'cash'));
        }
        updateSecurityDeductionPreview();
    }

    function updateSecurityDeductionPreview() {
        const preview = byId('securityDeductionPreview');
        if (!preview) return;
        const settle = (byId('securityMovement')?.value || '') === 'refund' && pendingSecurityId > 0;
        preview.classList.toggle('hidden', !settle);
        if (!settle) { preview.textContent = ''; return; }
        const current = Math.max(0, toNumber(byId('securityCurrentAmount')?.value));
        const refund = Math.max(0, Math.min(current, toNumber(byId('securityRefundAmount')?.value)));
        preview.textContent = `Refund: ${money(refund)} · Security Deduction: ${money(Math.max(0, current - refund))}`;
    }

    async function saveSecurity() {
        if (!regId) return message('Save or load a guest first.', 'error');

        const movement = byId('securityMovement')?.value || 'deposit';
        const isSettlement = movement === 'refund' && pendingSecurityId > 0;

        if (isSettlement) {
            const current = Math.max(0, toNumber(byId('securityCurrentAmount')?.value));
            const refundAmount = Math.max(0, toNumber(byId('securityRefundAmount')?.value));
            const note = byId('securitySettleNote')?.value.trim() || '';
            if (!note) return message('Additional info is required.', 'error');
            if (current <= 0) return message('The selected security deposit is not available for settlement.', 'error');
            if (refundAmount > current + 0.00001) return message('Refund cannot exceed current room security.', 'error');

            showBusy('Settling room security…');
            try {
                const r = await api(urls.securityMovement, {
                    method: 'POST',
                    body: {
                        regId, visitId, amount: refundAmount, note,
                        method: pendingSecurityMethod,
                        movement: 'refund',
                        securityId: pendingSecurityId,
                        paymentIntentId: pendingSecurityPaymentIntentId,
                        chargeId: pendingSecurityChargeId
                    }
                });
                if (!r.ok) return message(r.message || 'Unable to settle room security.', 'error');
                pendingSecurityId = 0;
                pendingSecurityMethod = '';
                pendingSecurityPaymentIntentId = '';
                pendingSecurityChargeId = '';
                closeModal('securityModal');
                await refreshReservationUi(regId, r.message || 'Room security settled successfully.', 'success');
            } catch (e) {
                message(e.message || 'Unable to settle room security.', 'error');
            } finally {
                hideBusy();
            }
            return;
        }

        const amount = toNumber(byId('securityAmount')?.value);
        const note = byId('securityNote')?.value.trim() || '';
        const method = String(byId('securityMethod')?.value || 'cash').toLowerCase();

        if (!note) return message('Additional info is required.', 'error');
        if (amount <= 0) return message('Enter a security amount greater than 0.', 'error');

        if (method === 'manualcard') {
            if (app.dataset.stripe !== '1') return message('Stripe is not configured for this hotel.', 'error');
            showBusy('Opening Stripe pre-authorization…');
            try {
                await startManualStripeCheckout(amount, note, true);
                closeModal('securityModal');
            } catch (e) {
                message(e.message || 'Unable to start card pre-authorization.', 'error');
            } finally {
                hideBusy();
            }
            return;
        }

        if (method === 'card') {
            if (app.dataset.stripe !== '1') return message('Stripe Terminal is not configured for this hotel.', 'error');
            const reader = byId('securityReader')?.value || '';
            if (!reader) return message('Select a reader.', 'error');
            if (byId('cardAmount')) byId('cardAmount').value = amount.toFixed(2);
            if (byId('cardNote')) byId('cardNote').value = note;
            if (byId('cardReader')) byId('cardReader').value = reader;
            currentCardProvider = 'stripe';
            currentCardMode = 'terminal';
            cardSecurityMode = true;
            currentPaymentIntentId = '';
            setSimulationHandoffReady(false);
            if (byId('cardSimulate')) byId('cardSimulate').checked = false;
            if (byId('cardSimulationResult')) byId('cardSimulationResult').value = 'success';
            closeModal('securityModal');
            openModal('cardModal');
            return;
        }

        showBusy('Posting cash security deposit…');
        try {
            const r = await api(urls.securityMovement, {
                method: 'POST',
                body: {
                    regId, visitId, amount, note,
                    method: 'Cash', movement: 'deposit', securityId: 0,
                    paymentIntentId: '', chargeId: ''
                }
            });
            if (!r.ok) return message(r.message || 'Unable to save room security.', 'error');
            closeModal('securityModal');
            await refreshReservationUi(regId, r.message || 'Room security updated.', 'success');
        } catch (e) {
            message(e.message || 'Unable to save room security.', 'error');
        } finally {
            hideBusy();
        }
    }

    async function settleSecurity(id) {
        const row = document.querySelector(`tr[data-security-id="${id}"]`);
        const amount = Math.max(0, toNumber(row?.dataset.securityAmount));
        if (!row || amount <= 0) return message('This security deposit is not available for settlement.', 'error');

        pendingSecurityId = id;
        pendingSecurityPaymentIntentId = row.dataset.securityPi || '';
        pendingSecurityChargeId = row.dataset.securityCharge || '';
        pendingSecurityMethod = row.dataset.securityMethod || '';

        const isCard = !!pendingSecurityPaymentIntentId || !!pendingSecurityChargeId ||
            /card|pdq|stripe/i.test(pendingSecurityMethod);
        if (byId('securityLockedMethod')) byId('securityLockedMethod').value = isCard ? 'card' : 'cash';
        if (byId('securityCurrentAmount')) byId('securityCurrentAmount').value = amount.toFixed(2);
        if (byId('securityRefundAmount')) byId('securityRefundAmount').value = amount.toFixed(2);
        if (byId('securitySettleNote')) byId('securitySettleNote').value = '';

        setSecurityMode('settle', row);
        openModal('securityModal');
        setTimeout(() => byId('securityRefundAmount')?.focus(), 0);
    }

    function openSecurityDeposit() {
        pendingSecurityId = 0;
        pendingSecurityMethod = '';
        pendingSecurityPaymentIntentId = '';
        pendingSecurityChargeId = '';
        if (byId('securityAmount')) byId('securityAmount').value = '';
        if (byId('securityCurrentAmount')) byId('securityCurrentAmount').value = '';
        if (byId('securityRefundAmount')) byId('securityRefundAmount').value = '';
        if (byId('securityNote')) byId('securityNote').value = '';
        if (byId('securitySettleNote')) byId('securitySettleNote').value = '';
        setSecurityMode('deposit');
        openModal('securityModal');
    }

    function setTerminalStatus(text, detail = '') {
        const box = byId('cardTerminalStatus');
        if (!box) return;
        const b = $('b', box), s = $('span', box);
        if (b) b.textContent = text;
        if (s) s.textContent = detail;
    }

    function setSimulationHandoffReady(ready) {
        terminalHandoffReady = !!ready;
        const button = byId('simulateCardNow');
        if (!button) return;
        const enabledByUser = !!byId('cardSimulate')?.checked;
        button.disabled = !(terminalHandoffReady && enabledByUser && currentCardProvider === 'stripe' && currentCardMode === 'terminal' && !!currentPaymentIntentId);
    }

    async function simulateCardPresent() {
        if (!terminalHandoffReady || !currentPaymentIntentId)
            return message('Press Charge Now first and wait until the payment is handed off to the reader.', 'info');

        const readerId = byId('cardReader')?.value || '';
        if (!readerId) return message('Select a Stripe reader.', 'error');
        if (byId('cardSimulate') && !byId('cardSimulate').checked)
            return message('Enable Use simulated card first.', 'info');

        const button = byId('simulateCardNow');
        if (button) button.disabled = true;
        setTerminalStatus('Simulating card', 'Presenting the selected test card to the Stripe test reader…');

        try {
            const result = await api(urls.stripeProcess, {
                method: 'POST',
                body: {
                    regId,
                    visitId,
                    readerId,
                    amount: toNumber(byId('cardAmount')?.value),
                    currency: currencyCode,
                    note: byId('cardNote')?.value.trim() || '',
                    paymentIntentId: currentPaymentIntentId,
                    securityHold: cardSecurityMode,
                    simulate: true,
                    simulationResult: byId('cardSimulationResult')?.value || 'success'
                }
            });
            if (!result.success) return message(result.message || 'Unable to simulate the card presentation.', 'error');
            setTerminalStatus('Simulated card presented', 'Waiting for Stripe to complete the reader action…');
        } catch (e) {
            message(e.message || 'Unable to simulate the card presentation.', 'error');
        } finally {
            if (button) button.disabled = !terminalHandoffReady || !byId('cardSimulate')?.checked;
        }
    }


    function setCardMode(mode) {
        currentCardMode = mode === 'manual' ? 'manual' : 'terminal';
        setSimulationHandoffReady(false);
        $$('[data-card-mode]').forEach(x => x.classList.toggle('active', x.dataset.cardMode === currentCardMode));
        byId('terminalCardArea')?.classList.toggle('hidden', currentCardMode !== 'terminal');
        byId('manualCardArea')?.classList.toggle('hidden', currentCardMode !== 'manual');
        byId('cardSimulationWrap')?.classList.toggle('hidden', currentCardMode === 'manual');

        const chargeButton = byId('chargeCardNow');
        if (chargeButton) {
            chargeButton.innerHTML = currentCardMode === 'manual'
                ? '<i class="fa-brands fa-stripe"></i> Open Stripe Checkout'
                : '<i class="fa-solid fa-credit-card"></i> Charge Now';
        }

        if (currentCardMode === 'manual') {
            setTerminalStatus('Ready', 'Enter the amount and continue to secure Stripe Checkout.');
        } else {
            setTerminalStatus('Ready', currentCardProvider === 'clover'
                ? 'Enter amount and send it to the Clover PDQ device.'
                : 'Select a reader, enter amount and send it to the Stripe terminal.');
        }
    }

    function stopManualCheckoutPoll() {
        if (manualCheckoutPoll) {
            clearInterval(manualCheckoutPoll);
            manualCheckoutPoll = 0;
        }
    }

    async function completeManualStripePayment(result, amount, note, securityHold = false) {
        stopManualCheckoutPoll();
        try {
            if (manualCheckoutWindow && !manualCheckoutWindow.closed) manualCheckoutWindow.close();
        } catch (_) { }
        manualCheckoutWindow = null;
        manualCheckoutContext = null;

        const actualAmount = toNumber(result?.amount) > 0 ? toNumber(result.amount) : amount;

        if (securityHold) {
            const hold = await api(urls.securityMovement, {
                method: 'POST',
                body: {
                    regId, visitId, amount: actualAmount,
                    note: note || 'Card security pre-authorization',
                    method: 'Card Pre-Authorization',
                    movement: 'deposit',
                    securityId: 0,
                    paymentIntentId: result.paymentIntentId || '',
                    chargeId: result.chargeId || ''
                }
            });
            if (!hold.ok) {
                setTerminalStatus('Authorized', 'Stripe authorization succeeded, but the PMS security row could not be saved.');
                return message(hold.message || 'Security pre-authorization succeeded but could not be recorded in PMS.', 'error');
            }
            setTerminalStatus('Authorized', 'Security deposit pre-authorization completed and recorded.');
            message('Security deposit pre-authorization recorded successfully.', 'success');
            closeModal('securityModal');
            closeModal('cardModal');
            await refreshReservationUi(regId);
            return;
        }

        const save = await api(urls.recordPayment, {
            method: 'POST',
            body: {
                regId, visitId, amount: actualAmount,
                method: 'Card Payment',
                roomSecurity: 0,
                note: note || 'Stripe Checkout card payment',
                paymentId: result.paymentIntentId || '',
                chargeId: result.chargeId || '',
                receiptUrl: result.receiptUrl || '',
                paymentStatus: result.status || 'succeeded',
                payMessage: result.message || 'Stripe Checkout payment completed.'
            }
        });

        if (!save.ok) {
            setTerminalStatus('Payment received', 'Stripe succeeded, but the PMS payment log could not be saved.');
            return message(save.message || 'Stripe payment succeeded but could not be recorded in PMS.', 'error');
        }

        applyPaymentMutationResult(save);
        setTerminalStatus('Approved', 'Stripe Checkout payment completed and recorded.');
        message('Card payment recorded successfully.', 'success');
        closeModal('cardModal');
    }

    async function startManualStripeCheckout(amount, note, securityHold = false) {
        if (app.dataset.stripe !== '1') return message('Stripe is not configured for this hotel.', 'error');

        // Open synchronously from the user click so browser popup blockers allow it.
        manualCheckoutWindow = window.open(
            '',
            'ORA_Stripe_Checkout',
            'width=760,height=850,resizable=yes,scrollbars=yes'
        );
        if (!manualCheckoutWindow) {
            return message('Please allow popups for ORA PMS so secure Stripe Checkout can open.', 'error');
        }

        try {
            manualCheckoutWindow.document.open();
            manualCheckoutWindow.document.write(
                '<!doctype html><html><head><title>Stripe Checkout</title></head>' +
                '<body style="font-family:Arial,sans-serif;background:#f6f9fc;color:#17375e;' +
                'display:flex;align-items:center;justify-content:center;min-height:100vh;margin:0">' +
                '<div style="text-align:center;padding:30px"><h3>Preparing secure Stripe Checkout...</h3>' +
                '<p style="font-size:13px;color:#64748b">Please wait.</p></div></body></html>'
            );
            manualCheckoutWindow.document.close();
        } catch (_) { }

        setTerminalStatus('Preparing', 'Creating secure Stripe Checkout session…');

        let created;
        try {
            created = await api(urls.stripeCheckout, {
                method: 'POST',
                body: { regId, visitId, amount, currency: currencyCode, note, securityHold }
            });
        } catch (e) {
            try { manualCheckoutWindow.close(); } catch (_) { }
            manualCheckoutWindow = null;
            throw e;
        }

        if (!created.success || !created.checkoutUrl || !created.sessionId) {
            try { manualCheckoutWindow.close(); } catch (_) { }
            manualCheckoutWindow = null;
            return message(created.message || 'Unable to create Stripe Checkout session.', 'error');
        }

        manualCheckoutContext = { sessionId: created.sessionId, amount, note, securityHold };

        try {
            manualCheckoutWindow.location.replace(created.checkoutUrl);
        } catch (_) {
            manualCheckoutWindow.location.href = created.checkoutUrl;
        }

        setTerminalStatus('Enter card details', 'Complete the secure Stripe Checkout window.');

        stopManualCheckoutPoll();
        let attempts = 0;
        manualCheckoutPoll = setInterval(async () => {
            attempts++;

            if (!manualCheckoutWindow || manualCheckoutWindow.closed) {
                stopManualCheckoutPoll();
                manualCheckoutWindow = null;
                setTerminalStatus('Checkout closed', 'The Stripe Checkout window was closed before confirmation.');
                return;
            }

            try {
                const result = await api(`${urls.stripeCheckoutStatus}?sessionId=${encodeURIComponent(created.sessionId)}`);
                const status = String(result?.status || '').toLowerCase();
                if (result?.success && (status === 'succeeded' || status === 'paid' || status === 'complete')) {
                    await completeManualStripePayment(result, amount, note, securityHold);
                    return;
                }

                if (['expired', 'canceled', 'cancelled'].includes(status)) {
                    stopManualCheckoutPoll();
                    try { manualCheckoutWindow.close(); } catch (_) { }
                    manualCheckoutWindow = null;
                    setTerminalStatus('Cancelled', result.message || 'Stripe Checkout was cancelled.');
                    return;
                }
            } catch (_) {
                // Keep polling; a transient request failure must not make the user retry a card charge.
            }

            if (attempts >= 120) {
                stopManualCheckoutPoll();
                setTerminalStatus('Pending', 'Payment confirmation is taking longer than expected. Check the Payment Log before retrying.');
            }
        }, 1500);
    }

    async function openStripeCheckoutPayment() {
        if (!regId) return message('Save or load a guest first.', 'error');
        if (app.dataset.stripe !== '1') return message('Stripe is not configured for this hotel.', 'error');

        // WebForms Card Payment uses the current remaining/outstanding amount.
        const amount = Math.max(0, toNumber(state.totals?.remaining));
        if (amount <= 0) return message('There is no outstanding balance to pay.', 'info');

        showBusy('Opening Stripe Checkout…');
        try {
            await startManualStripeCheckout(amount, `Reservation ${regId} card payment`, false);
        } catch (e) {
            message(e.message || 'Unable to start Stripe Checkout.', 'error');
        } finally {
            hideBusy();
        }
    }

    async function chargeCard() {
        if (!regId) return message('Save or load a guest first.', 'error');
        const amount = toNumber(byId('cardAmount')?.value);
        if (amount <= 0) return message('Enter a card amount greater than 0.', 'error');
        const note = byId('cardNote')?.value.trim() || '';

        if (currentCardMode === 'manual') {
            showBusy('Opening Stripe Checkout…');
            try {
                await startManualStripeCheckout(amount, note);
            } catch (e) {
                message(e.message || 'Unable to start Stripe Checkout.', 'error');
            } finally {
                hideBusy();
            }
            return;
        }

        const request = {
            regId,
            visitId,
            readerId: byId('cardReader')?.value || '',
            amount,
            currency: currencyCode,
            note,
            paymentIntentId: currentPaymentIntentId,
            securityHold: cardSecurityMode,
            simulate: false,
            simulationResult: ''
        };
        showBusy('Processing card payment…');
        try {
            if (currentCardProvider === 'clover') {
                setTerminalStatus('Processing', 'Sending payment to Clover…');
                const r = await api(urls.cloverPay, { method: 'POST', body: request });
                if (!r.success) return message(r.message || 'Clover payment failed.', 'error');
                setTerminalStatus('Approved', r.message || 'Payment approved.');
                message(r.message || 'Card payment successful.', 'success');
                await refreshReservationUi(regId);
                return;
            }

            if (!request.readerId) return message('Select a Stripe reader.', 'error');
            setTerminalStatus('Creating', 'Creating Stripe PaymentIntent…');
            const created = await api(urls.stripeCreate, { method: 'POST', body: request });
            if (!created.success) return message(created.message || 'Unable to create Stripe payment.', 'error');
            currentPaymentIntentId = created.paymentIntentId || '';
            request.paymentIntentId = currentPaymentIntentId;
            setTerminalStatus('Waiting for reader', 'Present the card on the terminal.');
            const processed = await api(urls.stripeProcess, { method: 'POST', body: request });
            if (!processed.success) return message(processed.message || 'Unable to start reader payment.', 'error');

            // Match WebForms: Charge Now only hands the PaymentIntent to the reader.
            // Test card presentation is a separate action/button and can be used after handoff.
            setSimulationHandoffReady(true);
            hideBusy();
            setTerminalStatus('Waiting for reader', 'Present the card on the terminal. For a Stripe test reader, use the separate Simulate button below.');

            // process_payment_intent returns the READER action state (normally in_progress),
            // not the final PaymentIntent state. Always poll the PaymentIntent before saving
            // a payment/security row. A security hold is complete only at requires_capture;
            // a normal terminal payment is complete only at succeeded.
            let final = null;
            let completed = false;
            const expectedFinalStatus = cardSecurityMode ? 'requires_capture' : 'succeeded';

            for (let i = 0; i < 30; i++) {
                await new Promise(resolve => setTimeout(resolve, i === 0 ? 500 : 1000));
                final = await api(`${urls.stripeStatus}?paymentIntentId=${encodeURIComponent(currentPaymentIntentId)}`);

                const piStatus = String(final?.status || '').toLowerCase();
                if (piStatus === expectedFinalStatus) {
                    completed = true;
                    break;
                }

                if (['canceled', 'cancelled'].includes(piStatus)) {
                    break;
                }

                setTerminalStatus(
                    cardSecurityMode ? 'Authorizing' : 'Processing',
                    cardSecurityMode ? 'Waiting for the card authorization from the terminal…' : 'Waiting for the terminal payment to complete…'
                );
            }

            if (!completed) {
                setSimulationHandoffReady(false);
                const status = String(final?.status || '').trim();
                const detail = final?.message || (status ? `Stripe status: ${status}.` : 'The terminal did not complete the payment in time.');
                setTerminalStatus('Not completed', detail);
                return message(detail, 'error');
            }

            setSimulationHandoffReady(false);
            setTerminalStatus(
                cardSecurityMode ? 'Authorized' : 'Approved',
                final?.message || (cardSecurityMode ? 'Security hold authorized.' : 'Payment approved.')
            );

            if (cardSecurityMode) {
                // WebForms production holds are persisted by Stripe webhook. MVC keeps
                // an idempotent page-side fallback after authorization so simulated readers
                // and local/test environments do not depend on a publicly reachable webhook.
                const hold = await api(urls.securityMovement, {
                    method: 'POST',
                    body: {
                        regId, visitId, amount,
                        note: request.note || 'Card security pre-authorization',
                        method: 'Card Pre-Authorization',
                        movement: 'deposit', securityId: 0,
                        paymentIntentId: currentPaymentIntentId,
                        chargeId: final?.chargeId || ''
                    }
                });
                if (!hold.ok) return message(hold.message || 'The card was authorized but the security hold could not be saved.', 'error');
                cardSecurityMode = false;
                currentPaymentIntentId = '';
                message('Security deposit authorized and saved.', 'success');
                // Successful room-security deposits should return the user to the
                // Check-In screen immediately. Close both dialogs defensively because
                // Card Terminal uses cardModal while Cash/Pre-Auth starts from securityModal.
                closeModal('cardModal');
                closeModal('securityModal');
                await refreshReservationUi(regId);
                return;
            }

            const save = await api(urls.recordPayment, {
                method: 'POST',
                body: {
                    regId, visitId, amount,
                    method: 'Card', roomSecurity: 0, note: request.note,
                    paymentId: currentPaymentIntentId,
                    chargeId: final.chargeId || '',
                    receiptUrl: final.receiptUrl || '',
                    paymentStatus: final.status || 'succeeded',
                    payMessage: final.message || ''
                }
            });
            if (!save.ok) return message(save.message, 'error');
            applyPaymentMutationResult(save);
            message('Card payment recorded successfully.', 'success');
        } catch (e) { message(e.message, 'error'); }
        finally { hideBusy(); }
    }

    async function cancelTerminal() {
        if (currentCardMode === 'manual') {
            stopManualCheckoutPoll();
            try { if (manualCheckoutWindow && !manualCheckoutWindow.closed) manualCheckoutWindow.close(); } catch (_) { }
            manualCheckoutWindow = null;
            manualCheckoutContext = null;
            setTerminalStatus('Cancelled', 'Manual card checkout closed.');
            closeModal('cardModal');
            return;
        }
        if (!currentPaymentIntentId) { setSimulationHandoffReady(false); closeModal('cardModal'); return; }
        setSimulationHandoffReady(false);
        showBusy('Cancelling terminal request…');
        try {
            const r = await api(urls.stripeCancel, { method: 'POST', body: { regId, visitId, readerId: byId('cardReader')?.value || '', amount: toNumber(byId('cardAmount')?.value), currency: currencyCode, paymentIntentId: currentPaymentIntentId } });
            setTerminalStatus(r.success ? 'Cancelled' : 'Cancel failed', r.message || '');
            if (!r.success) message(r.message, 'error');
            else { currentPaymentIntentId = ''; cardSecurityMode = false; message(r.message || 'Terminal request cancelled.', 'success'); }
        } catch (e) { message(e.message, 'error'); } finally { hideBusy(); }
    }

    function applyFbrTaxModeFromPaymentMethod() {
        const method = byId('paymentMethod')?.value?.trim() || '';
        pendingPaymentMethod = method;
        pendingPaymentMethodRegId = regId;
        const selectedRegId = regId;
        const selectedVisitId = visitId;
        const version = ++fbrTaxMethodVersion;

        if (app.dataset.fbr !== '1' || !selectedRegId || !method) return;

        // Serialize FBR tax recalculations so quick consecutive changes cannot
        // finish out of order and overwrite newer tax settings.
        fbrTaxMethodQueue = fbrTaxMethodQueue.catch(() => {}).then(async () => {
            if (selectedRegId !== regId || version !== fbrTaxMethodVersion) return;
            try {
                const r = await api(urls.fbrApplyTaxMode, {
                    method: 'POST',
                    body: { regId: selectedRegId, visitId: selectedVisitId, paymentMethod: method }
                });
                if (selectedRegId !== regId || version !== fbrTaxMethodVersion) return;
                if (!r.ok) return message(r.message || 'Unable to apply payment-method tax mode.', 'error');
                await refreshReservationUi(selectedRegId);
            } catch (e) {
                if (selectedRegId === regId && version === fbrTaxMethodVersion && e?.name !== 'AbortError')
                    message(e.message || 'Unable to apply payment-method tax mode.', 'error');
            }
        });
        return fbrTaxMethodQueue;
    }

    async function postFbr() {
        if (!regId) return;
        const method = await askInput('Post & Print FBR', 'Payment method (Cash or Bank Transfer)', 'Cash', { okText: 'Continue' });
        if (method == null) return;
        if (!['cash', 'bank transfer'].includes(method.trim().toLowerCase())) return message('Select Cash or Bank Transfer for FBR posting.', 'error');
        showBusy('Posting invoice to FBR…');
        try {
            const r = await api(urls.fbrPost, { method: 'POST', body: { regId, visitId, paymentMethod: method.trim() } });
            if (!r.ok) return message(r.message, 'error');
            message(r.message, 'success');
            if (r.redirectUrl) window.open(r.redirectUrl, '_blank', 'noopener');
            else openLegacyInvoice('CHECK-IN');
            await refreshReservationUi(regId);
        } catch (e) { message(e.message, 'error'); } finally { hideBusy(); }
    }

    async function manageSource(add) {
        const value = byId('sourceValue')?.value.trim() || '';
        if (!value) return message('Enter a source.', 'error');
        showBusy(add ? 'Adding source…' : 'Deleting source…');
        try {
            const r = await api(add ? urls.addSource : urls.deleteSource, { method: 'POST', body: { value } });
            if (!r.ok) return message(r.message, 'error');
            const select = byId('source');
            if (select) {
                const existing = [...select.options].find(o => o.value.toLowerCase() === value.toLowerCase());
                if (add) {
                    const option = existing || new Option(value, value);
                    if (!existing) select.add(option);
                    select.value = option.value;
                } else if (existing) {
                    const wasSelected = select.value === existing.value;
                    existing.remove();
                    if (wasSelected) select.value = '';
                }
            }
            closeModal('sourceModal');
            message(r.message, 'success');
        } catch (e) { message(e.message, 'error'); } finally { hideBusy(); }
    }

    function utf8Base64(value) {
        const bytes = new TextEncoder().encode(String(value ?? ''));
        let bin = '';
        bytes.forEach(b => { bin += String.fromCharCode(b); });
        return btoa(bin);
    }

    function openLegacyInvoice(pg = 'CHECK-IN') {
        if (!regId) return;
        const current = new URL(window.location.href);
        const qs = new URLSearchParams();
        qs.set('reg_id', utf8Base64(regId));
        qs.set('roomAmount', utf8Base64(String(toNumber(byId('roomSecurity')?.value))));
        qs.set('visit', utf8Base64(visitId));
        qs.set('paidAmount', utf8Base64(String(toNumber(byId('paidAmount')?.value))));
        qs.set('payable', utf8Base64(String(state.totals?.payable ?? state.totals?.grandTotal ?? 0)));
        qs.set('paymethod', utf8Base64(receiptPaymentMethod()));
        qs.set('hd', current.searchParams.get('hd') || utf8Base64(state.hotelId || ''));
        qs.set('UN', current.searchParams.get('UN') || utf8Base64(state.userName || ''));
        qs.set('UD', current.searchParams.get('UD') || utf8Base64(state.userId || ''));
        qs.set('PG', utf8Base64(pg));
        qs.set('FBR', utf8Base64(''));
        window.open(`/BookingConfirmationInvoice.aspx?${qs.toString()}`, '_blank', 'noopener');
    }

    function openLaundryInvoice() {
        if (!regId) return;
        const total = (state.laundry || []).reduce((n, x) => n + toNumber(x.amount), 0);
        const current = new URL(window.location.href);
        const qs = new URLSearchParams();
        qs.set('reg_id', utf8Base64(regId));
        qs.set('total', utf8Base64(String(total)));
        qs.set('hd', current.searchParams.get('hd') || utf8Base64(state.hotelId || ''));
        qs.set('UN', current.searchParams.get('UN') || utf8Base64(state.userName || ''));
        qs.set('UD', current.searchParams.get('UD') || utf8Base64(state.userId || ''));
        window.open(`/invoiceLaundry.aspx?${qs.toString()}`, '_blank', 'noopener');
    }

    function initializeFromState() {
        const g = state.guest || {};
        setSelectValue('country', g.country || '');
        setSelectValue('city', g.city || '');
        setSelectValue('source', g.source || '');
        setSelectValue('company', g.company || '', true);
        setSelectValue('paymentMethod', state.totals?.paymentMethod || '');
        setSelectValue('reservationType', state.reservationType || g.reservationType || 'Individual');
        if ((state.reservationType || g.reservationType || '').toLowerCase() === 'group') {
            setSelectValue('reservationDateMode', (state.reservationDateMode || 'groupSame') === 'groupDifferent' ? 'groupDifferent' : 'groupSame');
        }
        if (!canEditDates) {
            byId('stayDateDisplay')?.setAttribute('aria-disabled', 'true');
            byId('stayDateDisplay')?.classList.add('is-disabled');
        }
        applyReservationMode();
        updateStayCount();
        updateChargeMode();
        syncChargeOptionalColumns();

        // Only actual in-house, credit-eligible reservations get the checkout method.
        void refreshCompanyCredit();
        // Load the full rate-plan list in the background as the page opens.
        void preloadRatePlans();
    }

    function syncFixedActionBar() {
        const bar = byId('checkinFixedActions');
        if (!bar || !app) return;
        const rect = app.getBoundingClientRect();
        bar.style.left = `${Math.max(0, Math.round(rect.left))}px`;
    }

    window.addEventListener('resize', syncFixedActionBar);
    window.addEventListener('orientationchange', syncFixedActionBar);
    setTimeout(syncFixedActionBar, 0);
    setTimeout(syncFixedActionBar, 350);

    // ---------- Event wiring ----------
    byId('checkinForm')?.addEventListener('submit', e => e.preventDefault());
    bindGuestKeyboardSaves();
    byId('guestSearchButton')?.addEventListener('click', () => searchGuests().catch(e => message(e.message, 'error')));
    byId('guestSearch')?.addEventListener('input', () => {
        // Restore type-ahead suggestions without returning to the old "query on every
        // keystroke" behaviour. Wait until typing pauses, cancel stale requests, and
        // reuse the in-memory search cache. Search button / Enter still work instantly.
        clearTimeout(searchTimer);
        searchAbortController?.abort();
        const term = byId('guestSearch')?.value.trim() || '';
        if (term.length < 2) {
            byId('searchResults')?.classList.add('hidden');
            byId('searchResults').innerHTML = '';
            return;
        }
        searchTimer = window.setTimeout(() => {
            searchGuests().catch(err => {
                if (err?.name !== 'AbortError') message(err.message, 'error');
            });
        }, 350);
    });
    byId('guestSearch')?.addEventListener('keydown', e => {
        if (e.key !== 'Enter') return;
        e.preventDefault();
        searchGuests().catch(err => { if (err?.name !== 'AbortError') message(err.message, 'error'); });
    });
    byId('searchResults')?.addEventListener('click', e => {
        const hit = e.target.closest('[data-reg]');
        if (hit) reloadReservation(hit.dataset.reg || '').catch(e => { if (e?.name !== 'AbortError') message(e.message, 'error'); });
    });
    document.addEventListener('click', e => {
        const path = typeof e.composedPath === 'function' ? e.composedPath() : [];
        const searchWrap = document.querySelector('.search-wrap');
        const stayPicker = byId('stayDatePicker');
        const insideSearch = path.length ? path.includes(searchWrap) : !!e.target.closest?.('.search-wrap');
        const insideStayPicker = path.length ? path.includes(stayPicker) : !!e.target.closest?.('#stayDatePicker');

        if (!insideSearch) byId('searchResults')?.classList.add('hidden');
        // Do not close after the first date click. renderCalendar() replaces the clicked
        // day element, so composedPath is required to preserve the original click path.
        if (!insideStayPicker) setCalendarOpen(false);
    });

    byId('phone')?.addEventListener('blur', e => tryAutofillGuest(e.target.value).catch(() => { }));
    byId('email')?.addEventListener('blur', e => tryAutofillGuest(e.target.value).catch(() => { }));
    byId('country')?.addEventListener('change', () => {
        // Do not reuse the previous country's city as the new default.
        if (byId('city')) byId('city').value = '';
        pendingCityLoadPromise = loadCities('').catch(e => message(e.message, 'error'));
    });

    byId('stayDateDisplay')?.addEventListener('click', () => setCalendarOpen(byId('dateCalendar')?.classList.contains('hidden')));
    byId('dateCalendar')?.addEventListener('click', e => e.stopPropagation());
    byId('calendarDays')?.addEventListener('click', e => {
        e.preventDefault();
        e.stopPropagation();
        const day = e.target.closest('[data-calendar-date]');
        if (day) selectCalendarDate(day.dataset.calendarDate);
    });
    byId('calendarDays')?.addEventListener('mouseover', e => {
        if (calendarStage !== 1) return;
        const day = e.target.closest('[data-calendar-date]');
        if (!day || calendarHoverDate === day.dataset.calendarDate) return;
        calendarHoverDate = day.dataset.calendarDate || null;
        renderCalendar();
    });
    byId('calendarDays')?.addEventListener('mouseleave', () => {
        if (calendarStage !== 1 || !calendarHoverDate) return;
        calendarHoverDate = null;
        renderCalendar();
    });
    byId('previousMonth')?.addEventListener('click', () => { calendarView = new Date(calendarView.getFullYear(), calendarView.getMonth() - 1, 1); renderCalendar(); });
    byId('nextMonth')?.addEventListener('click', () => { calendarView = new Date(calendarView.getFullYear(), calendarView.getMonth() + 1, 1); renderCalendar(); });

    $$('[data-target][data-delta]').forEach(button => button.addEventListener('click', () => {
        const input = byId(button.dataset.target);
        if (!input) return;
        input.value = String(toNumber(input.value) + toNumber(button.dataset.delta));
        syncCounter(input);
    }));
    $$('.counter input').forEach(input => input.addEventListener('input', () => syncCounter(input)));

    byId('reservationType')?.addEventListener('change', applyReservationMode);
    byId('reservationDateMode')?.addEventListener('change', applyReservationMode);
    byId('chargeArrival')?.addEventListener('change', scheduleRoomDateRefresh);
    byId('chargeDeparture')?.addEventListener('change', scheduleRoomDateRefresh);

    byId('saveGuest')?.addEventListener('click', () => saveGuest());
    bindGuestActionButtons();

    byId('chargeCategory')?.addEventListener('change', () => {
        updateChargeMode();
        if (isRoomChargeMode()) {
            applyRoomOccupancyLimits({ preserveValues: false });
            loadRoomsAndPlans().catch(e => message(e.message, 'error'));
        }
    });
    byId('ratePlan')?.addEventListener('change', () => {
        const plan = byId('ratePlan');
        if (!plan?.value) {
            if (byId('chargeTotal')) byId('chargeTotal').value = '';
            return;
        }
        quoteRate({ usePlanFallback: true }).catch(e => message(e.message, 'error'));
    });
    byId('monthlyRate')?.addEventListener('input', () => quoteRate().catch(() => { }));
    ['roomAdults', 'roomChildren', 'roomInfants'].forEach(id => byId(id)?.addEventListener('input', e => clampRoomOccupancyInput(e.target)));
    byId('addCharge')?.addEventListener('click', addCharge);
    byId('chargeRows')?.addEventListener('click', e => {
        const roomChange = e.target.closest('[data-room-change]');
        if (roomChange) {
            const row = roomChange.closest('tr[data-charge-id]');
            if (row) openRoomChangeForRow(row, Number(roomChange.dataset.roomChange || row.dataset.chargeId || 0));
            return;
        }
        const button = e.target.closest('[data-action]');
        const row = button?.closest('tr[data-charge-id]');
        if (button && row) chargeRowAction(button, row);
    });
    // Match the WebForms grid interaction: room guest name and rate are editable
    // directly from their cells. Enter saves; Escape cancels (handled by editor).
    byId('chargeRows')?.addEventListener('dblclick', e => {
        const row = e.target.closest('tr[data-charge-id]');
        if (!row) return;
        if (isCheckedOutReadOnly(row.dataset.status || state.reservationStatus)) return;
        const countsCell = e.target.closest('.occupancy-cell');
        if (countsCell) { openChargeOccupancyEditor(row); return; }
        const guestCell = e.target.closest('.guest-cell');
        if (guestCell && guestCell.dataset.canEditGuest === '1') { startInlineChargeEdit(row, 'guest-name'); return; }
        const rateCell = e.target.closest('.rate-cell');
        if (rateCell && rateCell.dataset.canEditRate === '1') { startInlineChargeEdit(row, 'rate'); return; }
        const discountCell = e.target.closest('.discount-cell');
        if (discountCell && discountCell.dataset.canEditDiscount === '1') startInlineChargeEdit(row, 'discount');
    });
    byId('roomChangeSave')?.addEventListener('click', saveRoomChange);

    byId('recordPayment')?.addEventListener('click', recordPayment);
    byId('paymentMethod')?.addEventListener('change', onPaymentMethodChanged);
    byId('paidAmount')?.addEventListener('input', () => {
        const total = toNumber(state.totals?.grandTotal);
        const already = toNumber(state.totals?.paidAmount);
        const due = toNumber(state.totals?.companyTransferred)>0 ? toNumber(state.totals?.remaining) : total - already;
        byId('balance').textContent = amountOnly(Math.max(0, due - toNumber(byId('paidAmount').value)));
    });
    bindFixedActionButtons();

    $$('.utility-tab').forEach(tab => tab.addEventListener('click', () => {
        $$('.utility-tab').forEach(x => x.classList.toggle('active', x === tab));
        $$('.utility-panel').forEach(x => x.classList.toggle('hidden', x.id !== tab.dataset.panel));
        byId(tab.dataset.panel)?.classList.add('active');
        if (tab.dataset.panel === 'laundryPanel' && !byId('laundryCategory')?.dataset.loaded) {
            loadLaundryCategories().then(() => { byId('laundryCategory').dataset.loaded = '1'; }).catch(e => message(e.message, 'error'));
        }
    }));
    byId('laundryCategory')?.addEventListener('change', () => loadLaundryItems().catch(e => message(e.message, 'error')));
    byId('laundryItem')?.addEventListener('change', updateLaundryAmount);
    byId('laundryQty')?.addEventListener('input', updateLaundryAmount);
    byId('addLaundry')?.addEventListener('click', addLaundry);
    byId('laundryPanel')?.addEventListener('click', e => {
        const b = e.target.closest('[data-laundry-delete]');
        if (b) deleteLaundry(Number(b.dataset.laundryDelete || 0));
    });
    byId('applyDiscount')?.addEventListener('click', applyDiscount);

    byId('paymentLogRows')?.addEventListener('click', e => {
        const refund = e.target.closest('[data-payment-refund]');
        if (refund) {
            const row = refund.closest('tr');
            openRefundPaymentModal(Number(refund.dataset.paymentRefund || 0), toNumber(row?.dataset.refundable || row?.dataset.amount));
            return;
        }
        const audit = e.target.closest('[data-payment-audit]');
        if (audit) showPaymentAudit(Number(audit.dataset.paymentAudit || 0));
    });

    window.addEventListener('message', async event => {
        if (event.origin !== window.location.origin) return;
        if (event.data?.type !== 'ora-stripe-checkout' || !manualCheckoutContext) return;
        const ctx = manualCheckoutContext;
        const sessionId = event.data.sessionId || ctx.sessionId;
        if (!sessionId) return;
        try {
            const result = await api(`${urls.stripeCheckoutStatus}?sessionId=${encodeURIComponent(sessionId)}`);
            const status = String(result?.status || '').toLowerCase();
            if (result?.success && ['succeeded', 'paid', 'complete', 'requires_capture'].includes(status)) {
                await completeManualStripePayment(result, ctx.amount, ctx.note, ctx.securityHold);
            } else if (['expired', 'canceled', 'cancelled'].includes(status)) {
                stopManualCheckoutPoll();
                manualCheckoutContext = null;
                message(result?.message || 'Stripe Checkout was cancelled.', 'info');
            }
        } catch (e) {
            message(e.message || 'Unable to confirm Stripe Checkout payment.', 'error');
        }
    });

    async function openSharedRoomSecurity(securityId = 0) {
        if (!regId) return message('Save or load a guest first.', 'error');
        if (!window.RoomSecurity || typeof window.RoomSecurity.open !== 'function')
            return message('Room Security component is not loaded.', 'error');

        const guestName = [byId('firstName')?.value, byId('lastName')?.value]
            .filter(Boolean).join(' ').trim();

        try {
            await window.RoomSecurity.open({
                regId,
                visitId,
                guestName,
                securityId,
                securityBalance: toNumber(byId('roomSecurity')?.value),
                currencySymbol: currency || '£',
                onChanged: async () => {
                    await refreshReservationUi(regId);
                }
            });
        } catch (e) {
            message(e.message || 'Unable to open Room Security.', 'error');
        }
    }

    byId('openRoomSecurity')?.addEventListener('click', () => openSharedRoomSecurity());
    document.addEventListener('click', e => {
        const b = e.target.closest('[data-security-settle]');
        if (!b) return;
        e.preventDefault();
        openSharedRoomSecurity(Number(b.dataset.securitySettle || 0));
    });

    byId('openPdqPayment')?.addEventListener('click', () => openSharedRecordPayment('pdq'));
    byId('openStripeCardPayment')?.addEventListener('click', () => openSharedRecordPayment('online'));
    $$('[data-card-mode]').forEach(tab => tab.addEventListener('click', () => setCardMode(tab.dataset.cardMode || 'terminal')));
    $$('[data-card-provider]').forEach(tab => tab.addEventListener('click', () => {
        currentCardProvider = tab.dataset.cardProvider || 'stripe';
        $$('[data-card-provider]').forEach(x => x.classList.toggle('active', x === tab));
        byId('cardReaderWrap')?.classList.toggle('hidden', currentCardProvider !== 'stripe');
        if (currentCardMode === 'terminal') {
            setTerminalStatus('Ready', currentCardProvider === 'clover'
                ? 'Enter amount and send it to the Clover PDQ device.'
                : 'Select a reader, enter amount and send it to the Stripe terminal.');
        }
    }));
    byId('chargeCardNow')?.addEventListener('click', chargeCard);
    byId('simulateCardNow')?.addEventListener('click', simulateCardPresent);
    byId('cardSimulate')?.addEventListener('change', () => setSimulationHandoffReady(terminalHandoffReady));
    byId('cancelTerminal')?.addEventListener('click', cancelTerminal);

    byId('manageSource')?.addEventListener('click', () => openModal('sourceModal'));
    byId('addSource')?.addEventListener('click', () => manageSource(true));
    byId('deleteSource')?.addEventListener('click', () => manageSource(false));
    byId('manageCompany')?.addEventListener('click', () => {
        const openedReg = regId;
        window.CompanyAccountPicker.open({hotelId:state.hotelId, select:byId('company'),
            canSelect:()=>regId===openedReg, onError:e=>message(e,'error')});
    });

    byId('dateTaxContinue')?.addEventListener('click', () => resolveDateChangeTaxSelection(true));
    byId('dateTaxCancel')?.addEventListener('click', () => resolveDateChangeTaxSelection(false));
    byId('dateTaxClose')?.addEventListener('click', () => resolveDateChangeTaxSelection(false));

    $$('[data-close-modal]').forEach(button => button.addEventListener('click', () => closeModal(button.dataset.closeModal)));
    $$('.modal-backdrop').forEach(modal => modal.addEventListener('click', e => {
        if (e.target !== modal || modal.id === 'confirmDialog') return;
        if (modal.id === 'dateTaxModal') resolveDateChangeTaxSelection(false);
        else closeModal(modal.id);
    }));
    byId('confirmCancel')?.addEventListener('click', () => resolveConfirm(false));
    byId('confirmOk')?.addEventListener('click', () => resolveConfirm(true));
    byId('inputDialogCancel')?.addEventListener('click', () => resolveInput(false));
    byId('inputDialogClose')?.addEventListener('click', () => resolveInput(false));
    byId('inputDialogOk')?.addEventListener('click', () => resolveInput(true));
    byId('inputDialogValue')?.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); resolveInput(true); } });
    document.addEventListener('keydown', e => {
        if (e.key === 'Escape') {
            if (!byId('confirmDialog')?.classList.contains('hidden')) resolveConfirm(false);
            else if (!byId('inputDialog')?.classList.contains('hidden')) resolveInput(false);
            else if (!byId('dateTaxModal')?.classList.contains('hidden')) resolveDateChangeTaxSelection(false);
            else $$('.modal-backdrop:not(.hidden)').forEach(x => closeModal(x.id));
            setCalendarOpen(false);
        }
    });

    initializeFromState();
    applyCheckedOutReadOnlyUi(state.reservationStatus);
    lastQuickNameSnapshot = currentNameSnapshot();
    showQueuedReloadToast();
})();
