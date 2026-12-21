(() => {
  'use strict';

  const page = document.getElementById('frontDeskCalendarPage');
  if (!page) return;

  const $ = (id) => document.getElementById(id);

  function ensureDrawerHoldStyles(){
    if(document.getElementById('fdcHoldRuntimeStyles')) return;
    const style=document.createElement('style');
    style.id='fdcHoldRuntimeStyles';
    style.textContent=`
      .fdc-holds-panel{border-color:#c9d9ea!important;background:#fbfdff!important}
      .fdc-holds-help{margin:-1px 0 8px;color:#6b7d90;font-size:9px;line-height:1.35}
      .fdc-holds-list{display:grid;gap:7px}
      .fdc-hold-card{padding:8px;border:1px solid #d5e0eb;border-radius:8px;background:#fff}
      .fdc-hold-summary{display:flex;align-items:flex-start;justify-content:space-between;gap:8px}
      .fdc-hold-summary>div{min-width:0}.fdc-hold-summary b{display:block;color:#102a43;font-size:11px}
      .fdc-hold-summary small{display:block;margin-top:2px;color:#73859a;font-size:8.5px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
      .fdc-hold-status{flex:0 0 auto;padding:2px 6px;border-radius:999px;background:#fff4da;color:#8a5a00;font-size:7.5px;font-weight:900;letter-spacing:.06em}
      .fdc-hold-note{margin-top:6px;padding-top:5px;border-top:1px dashed #e0e7ef;color:#667a8f;font-size:8.5px;line-height:1.3;overflow-wrap:anywhere}
      .fdc-hold-capture{display:grid;grid-template-columns:auto minmax(95px,1fr);gap:7px;align-items:center;margin-top:7px}
      .fdc-hold-capture label{font-size:8.5px;font-weight:800;color:#536a80}
      .fdc-hold-capture-input{width:100%;height:30px;padding:0 8px;border:1px solid #cbd8e5;border-radius:7px;background:#fff;color:#172b40;font:inherit;font-size:9.5px;font-weight:750;outline:none}
      .fdc-hold-capture-input:focus{border-color:#2867e8;box-shadow:0 0 0 2px rgba(40,103,232,.10)}
      .fdc-hold-buttons{display:grid;grid-template-columns:1fr 1fr;gap:6px;margin-top:7px}
      .fdc-hold-btn{min-height:30px;border:1px solid #d6e0ea;border-radius:7px;background:#fff;color:#102a43;font:inherit;font-size:9px;font-weight:850;cursor:pointer}
      .fdc-hold-btn.capture{background:#117653;border-color:#117653;color:#fff}.fdc-hold-btn.release{background:#fff6f7;border-color:#e7b7bd;color:#b8333f}
      .fdc-hold-btn:disabled{opacity:.48;cursor:not-allowed}.fdc-hold-btn.fdc-button-loading{cursor:wait!important}
      .fdc-security-summary{display:flex;align-items:center;justify-content:space-between;gap:10px;margin:0 0 9px;padding:10px 11px;border:1px solid #bcd7cb;border-radius:8px;background:#f0faf5}
      .fdc-security-summary-copy{min-width:0}.fdc-security-summary-copy span{display:block;color:#547365;font-size:8px;font-weight:850;letter-spacing:.06em;text-transform:uppercase}.fdc-security-summary-copy strong{display:block;margin-top:1px;color:#0f6c4c;font-size:18px;line-height:1.1}.fdc-security-summary-copy small{display:block;margin-top:3px;color:#6d8178;font-size:8px;line-height:1.25}
      .fdc-security-summary button{flex:0 0 auto;min-height:30px;padding:5px 9px;border:1px solid #176d50;border-radius:6px;background:#176d50;color:#fff;font:inherit;font-size:8.5px;font-weight:850;cursor:pointer}
      @media(max-width:520px){.fdc-hold-capture{grid-template-columns:1fr}.fdc-hold-buttons{grid-template-columns:1fr 1fr}.fdc-security-summary{align-items:flex-start;flex-direction:column}.fdc-security-summary button{width:100%}}
    `;
    document.head.appendChild(style);
  }
  ensureDrawerHoldStyles();
  const calendar = $('fdcCalendar');
  const scroll = $('fdcScroll');
  const drawer = $('fdcDrawer');
  const drawerBody = $('fdcDrawerBody');
  const drawerPay = $('fdcDrawerPay');
  const drawerFoot = $('fdcDrawerFoot');
  const overlay = $('fdcOverlay');
  const modalTitle = $('fdcModalTitle');
  const modalBody = $('fdcModalBody');
  const modalFoot = $('fdcModalFoot');
  const context = $('fdcContext');
  const tip = $('fdcTip');
  const rangePicker = $('fdcRangePicker');
  const toast = $('fdcToast');

  const cfg = Object.fromEntries(Array.from(page.attributes)
    .filter(a => a.name.startsWith('data-'))
    .map(a => [a.name.substring(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase()), a.value]));

  const token = document.querySelector('#fdcAntiForgery input[name="__RequestVerificationToken"]')?.value || '';

  function calendarAllows(key, booking=null){
    let rights={}; try{rights=JSON.parse(cfg.calendarActions||'{}');}catch{}
    const has=name=>Object.entries(rights).some(([k,v])=>k.toLowerCase()===name.toLowerCase() && v===true);
    // The server returns the effective property + user permission, even for
    // legacy accounts. Check it BEFORE the legacy bypass for other actions.
    if((key==='unassign'||key==='assign') &&
       (String(booking?.statusCode||'').toUpperCase()==='CO' || isCheckedOutStatus(booking?.status)))
      return has('DragAfterCheckOut');
    if(cfg.staffOnly!=='1') return true;
    // The menu action is independent of the permissions for payment methods.
    if(key==='payment') return has('RecordPayment');
    if(key==='delete-room-segment') return isCheckedOutStatus(booking?.status||'')?has('DeleteAfterCheckOut'):isCheckedInStatus(booking?.status||'')?has('DeleteAfterCheckIn'):has('DeleteRoom');
    if(key==='edit') return isCheckedInStatus(booking?.status||'')?has('lbEditCheckin'):has('lbEditReservation');
    const names={
      'checkin':'lbCheckIn','checkin-now':'lbCheckIn','edit-unassigned':'lbEditReservation',
      'guest-name':'EditGuestName','guest-counts':'EditGuestCounts','undo':'lbUndoCheckin',
      'note':'lbNotebookReservation','security':'RoomSecurity','security-settle':'RoomSecurity',
      'history':'GuestHistory','invoice':'lbInvoiceReservation','detail-invoice':'lbViewPaymentInvoice',
      'confirm':'lbConfirmReservation','cancel':'cancelWrap','no-show':'NoShow',
      'registration-card':'RegistrationCard','sendpaylink':'payEmailWrap','restaurant':'btnResturentclick',
      'unassign':'ReservationDragDrop','assign':'ReservationDragDrop',
      'checkout':'CheckOut','new-reservation':'NewReservation','reserve':'NewReservation','block':'BlockRoom',
      'clean':'RoomClean','view':'ReservationViewDetails','past-payment':'AddPastPayment',
      'cardpayment':'vcPayment','pdqpayment':'pdqPayment','copy-reg':'ReservationViewDetails'
    };
    return !!names[key] && has(names[key]);
  }

  // Keep the display preference local to the current user/property on this browser.
  const calendarViewKey = `ora.fdc.view.v1:${encodeURIComponent(cfg.hotelId || '')}:${encodeURIComponent(cfg.userId || cfg.userName || '')}`;
  function readCalendarView(){
    try { return localStorage.getItem(calendarViewKey)==='number'?'number':'category'; }
    catch { return 'category'; }
  }
  const roomNumberCollator = new Intl.Collator('en-GB',{numeric:true,sensitivity:'base'});
  function compareRoomNumbers(a,b){
    const x=String(a.roomNo??'').trim(), y=String(b.roomNo??'').trim();
    // Numeric room identifiers precede named rooms (e.g. 01, 02, 10, Lodge).
    const xNumeric=/^\d+$/.test(x), yNumeric=/^\d+$/.test(y);
    if(xNumeric!==yNumeric) return xNumeric?-1:1;
    return roomNumberCollator.compare(x,y) || roomNumberCollator.compare(String(a.categoryId),String(b.categoryId));
  }

  const state = {
    roomView: readCalendarView(),
    start: dateOnly(cfg.start) || dateOnly(cfg.hotelToday) || todayLocal(),
    days: Math.max(7, Math.min(45, Number(cfg.viewDays || 20))),
    hotelToday: dateOnly(cfg.hotelToday) || todayLocal(),
    currency: cfg.currency || '£',
    payload: null,
    loading: false,
    request: null,
    collapsed: new Set(),
    selectedCell: null,
    currentDetails: null,
    currentHolds: [],
    drag: null,
    dragGrab: null,
    resize: null
  };

  function dateOnly(value) {
    if (!value) return null;
    if (value instanceof Date) return new Date(value.getFullYear(), value.getMonth(), value.getDate());
    const m = String(value).match(/^(\d{4})-(\d{2})-(\d{2})/);
    if (m) return new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]));
    const d = new Date(value);
    return Number.isNaN(d.valueOf()) ? null : new Date(d.getFullYear(), d.getMonth(), d.getDate());
  }
  function todayLocal() { const d = new Date(); return new Date(d.getFullYear(), d.getMonth(), d.getDate()); }
  function addDays(d, n) { const x = new Date(d); x.setDate(x.getDate() + n); return x; }
  function diffDays(a, b) { return Math.round((dateOnly(b) - dateOnly(a)) / 86400000); }
  function iso(d) { const x = dateOnly(d); return `${x.getFullYear()}-${String(x.getMonth()+1).padStart(2,'0')}-${String(x.getDate()).padStart(2,'0')}`; }
  function fmt(d, long = false) { const x = dateOnly(d); return x ? x.toLocaleDateString('en-GB', long ? {day:'2-digit',month:'short',year:'numeric'} : {day:'2-digit',month:'short'}) : ''; }
  // The API returns hotel-local ISO timestamps (no UTC conversion): show both
  // date and HH:mm so the selected provisional deadline remains unambiguous.
  function fmtDeadline(value) {
    const m = String(value || '').match(/^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})/);
    return m ? `${fmt(m[1]+'-'+m[2]+'-'+m[3],true)} ${m[4]}:${m[5]} (hotel time)` : fmt(value,true);
  }
  function esc(v) { return String(v ?? '').replace(/[&<>'"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;',"'":'&#39;','"':'&quot;'}[c])); }
  function money(v) { const n = Number(v || 0); return `${state.currency}${n.toLocaleString('en-GB',{minimumFractionDigits:2,maximumFractionDigits:2})}`; }
  const zeroDecimalCurrencies=new Set(['BIF','CLP','DJF','GNF','JPY','KMF','KRW','MGA','PYG','RWF','UGX','VND','VUV','XAF','XOF','XPF']);
  function holdMinorFactor(currency){return zeroDecimalCurrencies.has(String(currency||'').toUpperCase())?1:100;}
  function holdMajor(minor,currency){return Number(minor||0)/holdMinorFactor(currency);}
  function holdMinor(major,currency){return Math.round(Number(major||0)*holdMinorFactor(currency));}
  function initials(name) { return String(name || 'G').trim().split(/\s+/).slice(0,2).map(x=>x[0]||'').join('').toUpperCase() || 'G'; }
  function sameDate(a,b) { return iso(a) === iso(b); }
  function isWeekend(d) {
    const x = dateOnly(d).getDay();
    // The hotel permission, not the browser or logged-in user's role, selects the days.
    return state.payload?.fridaySaturdayWeekend === true
      ? x === 5 || x === 6
      : x === 6 || x === 0;
  }
  function normalizeStatus(v) { return String(v || '').trim().toLowerCase(); }
  function normalizeStatusKey(v) { return normalizeStatus(v).replace(/[^a-z0-9]+/g,''); }
  function isCheckedInStatus(v) {
    const s=normalizeStatusKey(v);
    return s==='checkin' || s==='checkedin' || s==='inhouse';
  }
  function isCheckedOutStatus(v) {
    const s=normalizeStatusKey(v);
    return s==='checkout' || s==='checkedout';
  }
  function base64(v) { try { return btoa(unescape(encodeURIComponent(v))); } catch { return v; } }
  function base64Url(v) {
    try { return btoa(unescape(encodeURIComponent(String(v ?? '')))).replace(/=+$/,'').replace(/\+/g,'-').replace(/\//g,'_'); }
    catch { return String(v ?? ''); }
  }

  function showToast(message, isError=false) {
    toast.textContent = message || (isError ? 'Action failed.' : 'Done.');
    toast.classList.toggle('error', isError);
    toast.classList.add('show');
    clearTimeout(showToast.t); showToast.t = setTimeout(()=>toast.classList.remove('show'), 2800);
  }
  function setButtonBusy(button, show, label='Working…') {
    if (!button || !(button instanceof HTMLElement)) return;
    if (show) {
      if (!button.dataset.fdcOriginalHtml) button.dataset.fdcOriginalHtml = button.innerHTML;
      button.disabled = true;
      button.classList.add('fdc-button-loading');
      button.innerHTML = `<span class="fdc-button-spinner" aria-hidden="true"></span><span>${esc(label)}</span>`;
      button.setAttribute('aria-busy','true');
    } else {
      const original = button.dataset.fdcOriginalHtml;
      if (original !== undefined) button.innerHTML = original;
      button.disabled = false;
      button.classList.remove('fdc-button-loading');
      button.removeAttribute('aria-busy');
      delete button.dataset.fdcOriginalHtml;
    }
  }
  function busy() { /* Button events use inline button loaders; no separate global loader. */ }
  function waitForPaint() {
    return new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
  }

  async function api(url, options={}) {
    const headers = new Headers(options.headers || {});
    headers.set('Accept','application/json');
    if (options.body && !(options.body instanceof FormData)) headers.set('Content-Type','application/json');
    if (options.method && options.method.toUpperCase() !== 'GET' && token) headers.set('RequestVerificationToken', token);
    const res = await fetch(url, {...options, headers, credentials:'same-origin'});
    if (res.status === 401) { location.href = '/LoginHMS'; throw new Error('Session expired.'); }
    let json = null;
    try { json = await res.json(); } catch { /* ignore */ }
    if (!res.ok) {
      const err = new Error(json?.message || `Request failed (${res.status}).`);
      err.status = res.status;
      err.url = String(url || '');
      throw err;
    }
    return json;
  }

  // Build calendar action URLs from the Data endpoint that is already known
  // to work in this application. This avoids conventional/attribute-route
  // differences causing a 404 for newer calendar actions.
  function calendarActionUrl(actionName) {
    try {
      const dataUrl = new URL(cfg.dataUrl || '/Calendar/Data', location.origin);
      let path = dataUrl.pathname.replace(/\/Data\/?$/i, '');
      if (!path || path === '/') path = '/Calendar';
      return `${path}/${actionName}`.replace(/\/{2,}/g, '/');
    } catch {
      return `/Calendar/${actionName}`;
    }
  }

  // Resolve legacy WebForms pages from the same application root as /Calendar/Data.
  // This keeps Guest History / Invoice working when the PMS is hosted in a virtual directory.
  function legacyPageUrl(pageName) {
    try {
      const dataUrl = new URL(cfg.dataUrl || '/Calendar/Data', location.origin);
      const path = dataUrl.pathname || '/Calendar/Data';
      const lower = path.toLowerCase();
      const marker = lower.lastIndexOf('/calendar/');
      const appRoot = marker >= 0 ? path.substring(0, marker + 1) : '/';
      return new URL(`${appRoot}${String(pageName || '').replace(/^\/+/, '')}`, location.origin);
    } catch {
      return new URL(`/${String(pageName || '').replace(/^\/+/, '')}`, location.origin);
    }
  }

  function queryOrB64(name, fallbackValue) {
    const existing = new URLSearchParams(location.search).get(name);
    return existing || base64(String(fallbackValue ?? ''));
  }

  async function loadCalendar(start=state.start, keepScroll=false) {
    if (state.request) state.request.abort();
    state.request = new AbortController();
    state.loading = true;
    closeTip();
    const oldLeft=scroll.scrollLeft, oldTop=scroll.scrollTop;
    calendar.style.setProperty('--view-days', state.days);
    calendar.innerHTML='<div class="fdc-loading"><span></span><b>Loading calendar…</b></div>';
    try {
      const url = new URL(cfg.dataUrl, location.origin);
      url.searchParams.set('start', iso(start));
      url.searchParams.set('days', state.days);
      const json = await api(url.toString(), {signal:state.request.signal,cache:'no-store'});
      state.payload = json.data;
      const fresh=state.payload?.permissions;
      if(fresh){
        cfg.staffOnly=fresh.staffOnly?'1':'0';
        cfg.calendarActions=JSON.stringify(fresh.actions||{});
        cfg.canManualPayment=fresh.canManualPayment?'1':'0';
        cfg.canRefund=fresh.canRefund?'1':'0'; cfg.canAddPastPayment=fresh.canAddPastPayment?'1':'0'; cfg.canAdjustPayment=fresh.canAdjustPayment?'1':'0';
        if(fresh.staffOnly){
          cfg.canOnlineCard=fresh.canOnlineCardPayment===true?'1':'0';
          cfg.canPdqPayment=fresh.canPdqPayment===true?'1':'0';
        }
      }
      // Room status can change after a calendar reload. Never reuse old choices.
      assignmentOptionsCache.clear();
      state.start = dateOnly(json.data.startDate) || start;
      state.hotelToday = dateOnly(json.data.hotelToday) || state.hotelToday;
      state.currency = json.data.currencySymbol || state.currency;
      render();
      if (keepScroll) { scroll.scrollLeft=oldLeft; scroll.scrollTop=oldTop; }
    } catch (e) {
      if (e.name !== 'AbortError') calendar.innerHTML=`<div class="fdc-empty"><b>Calendar could not be loaded.</b><br>${esc(e.message)}</div>`;
    } finally { state.loading=false; }
  }

  function render() {
    const p = state.payload;
    if (!p) return;
    calendar.style.setProperty('--view-days', p.viewDays || state.days);
    const dates = Array.from({length:p.viewDays || state.days}, (_,i)=>addDays(state.start,i));
    const cats = p.categories || [];
    const rooms = p.rooms || [];
    const bookings = p.bookings || [];
    const blocks = p.blocks || [];
    const roomGroups = new Map();
    for (const c of cats) roomGroups.set(String(c.id), []);
    for (const r of rooms) {
      if (!roomGroups.has(String(r.categoryId))) roomGroups.set(String(r.categoryId), []);
      roomGroups.get(String(r.categoryId)).push(r);
    }
    const slimByRow = new Map();
    const visibleDates = dates.map(iso);
    for(const b of bookings){
      if(!b.isSameDayCheckout || !visibleDates.includes(String(b.actualCheckoutDate||'').slice(0,10))) continue;
      const key=`${b.categoryId}|${String(b.roomNo||'UNASSIGNED').toUpperCase()}`;
      slimByRow.set(key,(slimByRow.get(key)||0)+1);
    }

    let html = `<div class="fdc-date-head"><div class="fdc-rooms-head">Rooms</div>`;
    for (const [dayIndex,d] of dates.entries()) html += `<div class="fdc-day ora-rates-date-trigger ${isWeekend(d)?'weekend':''} ${sameDate(d,state.hotelToday)?'today':''}" data-day="${dayIndex}" data-date="${iso(d)}" role="button" tabindex="0" aria-label="View rates for ${esc(fmt(d,true))}" title="View room rates for ${esc(fmt(d,true))}"><span>${esc(d.toLocaleDateString('en-GB',{weekday:'short'}))}</span><b>${d.getDate()}</b><small>${esc(d.toLocaleDateString('en-GB',{month:'short'}))}</small></div>`;
    html += '</div>';

    if(state.roomView==='number'){
      const categoryById=new Map(cats.map(c=>[String(c.id),c]));
      // Use only the server-supplied rooms and categories; never expand the user's scope.
      const sortedRooms=rooms.filter(r=>categoryById.has(String(r.categoryId))).slice().sort(compareRoomNumbers);
      for(const r of sortedRooms){
        const cid=String(r.categoryId), cat=categoryById.get(cid);
        html+=roomRow(r,cat,dates,false,slimByRow.get(`${cid}|${String(r.roomNo).toUpperCase()}`)||0);
      }
      // Preserve all category-specific assignment targets after the physical rooms.
      for(const cat of cats){
        const cid=String(cat.id);
        html+=`<div class="fdc-category fdc-unassigned-heading" data-category="${esc(cid)}"><div class="fdc-category-label" title="${esc(cat.name)}"><span>${esc(cat.name)}</span></div><div class="fdc-category-grid"></div></div>`;
        html+=roomRow({roomNo:'UNASSIGNED',categoryId:cid,categoryName:cat.name,condition:'Unassigned'},cat,dates,true,slimByRow.get(`${cid}|UNASSIGNED`)||0);
      }
    } else {
      for (const cat of cats) {
        const cid=String(cat.id), collapsed=state.collapsed.has(cid);
        const cr=roomGroups.get(cid) || [];
        html += `<div class="fdc-category" data-category="${esc(cid)}"><div class="fdc-category-label" data-collapse="${esc(cid)}"><span class="arrow">${collapsed?'▸':'▾'}</span><span title="${esc(cat.name)}">${esc(cat.name)}</span></div><div class="fdc-category-grid"></div></div>`;
        if (collapsed) continue;
        for (const r of cr) html += roomRow(r, cat, dates, false, slimByRow.get(`${cid}|${String(r.roomNo).toUpperCase()}`)||0);
        // Keep one Unassigned lane per category; this is also a drag/drop destination.
        html += roomRow({roomNo:'UNASSIGNED',categoryId:cid,categoryName:cat.name,condition:'Unassigned'}, cat, dates, true, slimByRow.get(`${cid}|UNASSIGNED`)||0);
      }
    }
    calendar.innerHTML=html;
    placeBars(bookings, blocks, dates);
    updateRangeButton();
  }

  const ROOM_STATUS_KEYS=Object.freeze({
    'Occupied':'occupied', 'Reserved':'reserved', 'Vacant':'vacant-clean', 'Vacant Dirty':'vacant-dirty',
    'Blocked':'blocked', 'Unknown':'unknown'
  });
  function currentRoomStatus(room){
    // Live property-local status is supplied by the server, independent of the visible dates.
    // Never infer it from the housekeeping condition or an obsolete status value.
    return Object.prototype.hasOwnProperty.call(ROOM_STATUS_KEYS,room?.roomStatus)?room.roomStatus:'Unknown';
  }
  function roomIsDirty(room,status=currentRoomStatus(room)){
    return status==='Vacant Dirty'||(status==='Reserved'&&room?.housekeepingStatus==='Vacant Dirty');
  }
  function roomLabelColorKey(room,status=currentRoomStatus(room)){
    // Dirty takes priority over the reserved colour, not over the underlying booking status.
    return roomIsDirty(room,status)?ROOM_STATUS_KEYS['Vacant Dirty']:ROOM_STATUS_KEYS[status];
  }
  function roomCanMarkClean(room,status=currentRoomStatus(room)){
    return roomIsDirty(room,status)&&calendarAllows('clean')&&!/^need maintenance/i.test(String(room?.roomStatusNote||'').trim());
  }
  function roomCurrentStayText(room,status){
    if(!['Occupied','Reserved'].includes(status)||!room?.currentStayArrival||!room?.currentStayDeparture)return '';
    return fmt(room.currentStayArrival,true)+' – '+fmt(room.currentStayDeparture,true);
  }
  function roomStatusFromElement(element){
    const row=element?.closest('.fdc-room-row');
    if(!row || row.classList.contains('unassigned-row'))return null;
    return (state.payload?.rooms||[]).find(room=>
      String(room.roomNo).toUpperCase()===String(row.dataset.room).toUpperCase() &&
      String(room.categoryId)===String(row.dataset.category))||null;
  }
  function roomRow(room, cat, dates, unassigned, slimCount=0) {
    const status=currentRoomStatus(room);
    const statusKey=roomLabelColorKey(room,status);
    const dirty=!unassigned&&roomIsDirty(room,status);
    const councilAssigned=!unassigned && (room.isAssignedToCouncil===true || String(room.isAssignedToCouncil).toLowerCase()==='true');
    const councilStart=dateOnly(room.councilAssignmentStartDate);
    const councilEnd=dateOnly(room.councilAssignmentEndDate);
    // Use the real Council room-assignment window from UserRoomAccess.
    // Both ends are inclusive, matching the Rooms Assignments screen.
    const isCouncilDate=(d)=>{
      if(!councilAssigned) return false;
      const day=dateOnly(d);
      if(!day) return false;
      if(councilStart && day<councilStart) return false;
      if(councilEnd && day>councilEnd) return false;
      return true;
    };
    const councilVisible=councilAssigned && dates.some(isCouncilDate);
    let html=`<div class="fdc-room-row ${unassigned?'unassigned-row':''}" style="--slim-count:${Math.max(0,slimCount)}" data-room="${esc(room.roomNo)}" data-category="${esc(room.categoryId)}" data-category-name="${esc(room.categoryName||cat.name)}">`;
    html += `<div class="fdc-room-label ${unassigned?'unassigned':''} ${councilVisible?'council-assigned':''}" data-room-label${!unassigned?` data-current-room-status="${statusKey}" role="button" tabindex="0" aria-label="${esc('Room '+room.roomNo+' · '+status+(dirty&&status==='Reserved'?' · Dirty':'')+' · '+(room.categoryName||cat.name)+' · View current status')}"`:''}><b>${unassigned?'Unassigned':esc(room.roomNo)}</b></div>`;
    dates.forEach((d,i)=>{
      const councilCell=isCouncilDate(d);
      const dirtyToday=dirty&&sameDate(d,state.hotelToday);
      html += `<div class="fdc-cell ${isWeekend(d)?'weekend':''} ${councilCell?'council-assigned':''} ${dirtyToday?'has-dirty':''}" data-day="${i}" data-date="${iso(d)}" data-room="${esc(room.roomNo)}" data-category="${esc(room.categoryId)}" data-category-name="${esc(room.categoryName||cat.name)}">${dirtyToday&&status==='Vacant Dirty'?'<span class="fdc-dirty-tag">Dirty</span>':''}</div>`;
    });
    return html+'</div>';
  }

  function placeBars(bookings, blocks, dates) {
    const rangeStart=state.start, rangeEnd=addDays(state.start,state.days);
    const rows=[...calendar.querySelectorAll('.fdc-room-row')];
    const index=new Map(rows.map(r=>[`${r.dataset.category}|${String(r.dataset.room).toUpperCase()}`,r]));

    const visualBounds=(a,d)=>{
      // WebForms draws arrival from the middle of the arrival date and
      // departure to the middle of the departure date.  When the booking
      // started/ends outside the current view, the clipped edge is full.
      if(!a||!d||d<rangeStart||a>=rangeEnd) return null;

      let leftUnits=a>=rangeStart ? diffDays(rangeStart,a)+0.5 : 0;
      let rightUnits=(d>=rangeStart&&d<rangeEnd) ? diffDays(rangeStart,d)+0.5 : state.days;

      leftUnits=Math.max(0,Math.min(state.days,leftUnits));
      rightUnits=Math.max(0,Math.min(state.days,rightUnits));
      if(rightUnits<=leftUnits) return null;
      return {leftUnits,rightUnits,widthUnits:rightUnits-leftUnits};
    };

    const rowSlotCounter = new Map();
    const addBar=(item,isBlock=false)=>{
      const room=(item.roomNo || 'UNASSIGNED').toUpperCase();
      const row=index.get(`${item.categoryId}|${room}`);
      if(!row) return;

      const a=dateOnly(isBlock?item.startDate:item.arrival);
      const actual=dateOnly(item.actualCheckoutDate);
      const isSlim=!isBlock && item.isSameDayCheckout && actual && a && sameDate(a,actual);
      // Same-day completed stays are short chips on their actual checkout date;
      // never draw their original longer scheduled bar underneath as a duplicate.
      const d=isBlock?dateOnly(item.endDate):
        (isSlim?addDays(actual,1):bookingOccupancyEnd(item));
      const bounds=isSlim
        ? (actual>=rangeStart&&actual<rangeEnd
           ? {leftUnits:diffDays(rangeStart,actual)+0.03,rightUnits:diffDays(rangeStart,actual)+0.97,widthUnits:0.94}
           : null)
        : visualBounds(a,d);
      if(!bounds) return;

      const left=`calc(var(--room) + (${bounds.leftUnits} * ((100% - var(--room)) / var(--view-days))) + 2px)`;
      const width=`calc(${bounds.widthUnits} * ((100% - var(--room)) / var(--view-days)) - 4px)`;

      if(isBlock){
        row.insertAdjacentHTML('beforeend',
          `<div class="fdc-bar b ${String(item.kind||'').toLowerCase().includes('maintenance')?'maintenance':''}" `+
          `style="left:${left};width:${width}" data-block-id="${item.blockId}" data-block='${esc(JSON.stringify(item))}'>`+
          `<span class="name">${esc(item.reason||'Blocked')}</span></div>`);
        return;
      }

      const cls=statusClass(item.statusCode||item.status);
      const payClass=paymentDotClass(item.paymentStatus);
      const roomClass=room==='UNASSIGNED'?' unassigned-booking':'';
      const missingClass=item.isMissingRoomRent?' fdc-missing-rent':'';
      const restaurantClass=item.hasRestaurantPendingBill?' fdc-restaurant-pending':'';
      const rowKey=`${item.categoryId}|${room}`;
      const slot=isSlim?(rowSlotCounter.get(rowKey)||0):0;
      if(isSlim) rowSlotCounter.set(rowKey,slot+1);
      row.insertAdjacentHTML('beforeend',
        `<div class="fdc-bar ${cls}${roomClass}${restaurantClass}${isSlim?' slim-checkout':''}${missingClass}" draggable="${item.canDrag && calendarAllows('assign',item)?'true':'false'}" `+
        `style="left:${left};width:${width};${isSlim?`--slim-slot:${slot};`:''}" data-booking='${esc(JSON.stringify(item))}' title="${esc(item.guestName)}${item.hasRestaurantPendingBill?' · Restaurant bill pending':''}">`+
        `<span class="name">${esc(item.guestName||item.regId)}</span>`+
        `<span class="pay-dot ${payClass}" title="${esc(item.paymentStatus||'')}"></span>`+
        `${item.hasNote?'<span class="fdc-note-indicator" title="Notebook note" aria-label="Notebook note">★</span>':''}`+
        `${item.hasRoomChange?'<span class="fdc-room-change-indicator" title="Room changed" aria-label="Room changed">★</span>':''}`+
        `${item.canResize?'<span class="fdc-handle right" data-resize="right"></span>':''}</div>`);
    };

    bookings.forEach(x=>addBar(x,false));
    blocks.forEach(x=>addBar(x,true));
  }

  function statusClass(status){
    const s=String(status||'').trim().toUpperCase();
    if(s==='CO'||normalizeStatus(status).includes('check out')) return 'co';
    if(s==='O'||normalizeStatus(status).includes('check in')||normalizeStatus(status).includes('in house')) return 'o';
    if(s==='P'||normalizeStatus(status).includes('provisional')) return 'p';
    if(s==='B'||normalizeStatus(status).includes('block')) return 'b';
    if(s==='D'||normalizeStatus(status).includes('dirty')) return 'd';
    return 'r';
  }

  function paymentDotClass(status){
    const s=normalizeStatus(status);
    if(s==='not paid') return 'not-paid';
    if(s==='partially paid'||s==='payment review required') return 'part-paid';
    if(s==='fully paid') return 'fully-paid';
    return 'payment-hidden';
  }

  function updateRangeButton(){
    const end=addDays(state.start,state.days-1);
    $('fdcRange').textContent=`${fmt(state.start,true)} – ${fmt(end,true)}`;
    $('fdcPrev').title=`Previous ${state.days} days`; $('fdcNext').title=`Next ${state.days} days`;
  }

  function closeContext(force=false){
    // Do not allow outside clicks, scroll events, or other document handlers to
    // remove the right-click menu while an action is still processing.  The
    // action itself closes the menu with force=true only after it has finished
    // or after the next modal/page has been opened.
    if(!force && context.classList.contains('fdc-context-processing')) return;
    context.classList.remove('open','booking-menu','fdc-context-processing');
    context.removeAttribute('data-processing');
    context.innerHTML='';
    delete context.dataset.booking;
  }
  function closeTip(){ tip.classList.remove('open'); }
  const modalModeClasses=['fdc-room-status-mode','fdc-cancel-mode','fdc-category-rate-mode','fdc-professional-mode','fdc-room-action-mode','fdc-block-form-mode','fdc-block-details-mode','fdc-resize-mode','fdc-extend-mode','fdc-assign-mode','fdc-occupancy-mode','fdc-move-date-mode'];
  function openModal(title, body, foot='', mode='') {
    overlay.classList.remove(...modalModeClasses);
    String(mode||'').split(/\s+/).filter(Boolean).forEach(x=>overlay.classList.add(x));
    modalTitle.textContent=title; modalBody.innerHTML=body; modalFoot.innerHTML=foot;
    overlay.classList.add('open'); overlay.setAttribute('aria-hidden','false');
    page.classList.add('fdc-modal-open');
  }
  function closeModal(){
    // A confirmed date move is already in progress; dismiss only after it finishes.
    if(overlay.classList.contains('fdc-move-date-mode') && modalFoot.querySelector('[aria-busy="true"]'))return;
    // Invalidates any pending availability response after the user cancels.
    if(overlay.classList.contains('fdc-assign-mode'))assignmentDialogToken++;
    overlay.classList.remove('open',...modalModeClasses);
    overlay.setAttribute('aria-hidden','true');
    page.classList.remove('fdc-modal-open');
  }
  function closeDrawer(){ drawer.classList.remove('open'); drawer.setAttribute('aria-hidden','true'); if(drawerPay)drawerPay.innerHTML=''; drawerFoot.innerHTML=''; state.currentDetails=null; }

  function openRoomStatusDetails(room){
    if(!room)return;
    closeTip();
    const status=currentRoomStatus(room);
    const note=String(room.roomStatusNote||'').trim();
    const stay=roomCurrentStayText(room,status);
    const dirty=roomIsDirty(room,status);
    const canClean=roomCanMarkClean(room,status);
    const body=`<div class="fdc-pro-summary compact">
      <div class="fdc-pro-summary-icon">⌂</div>
      <div><span>Live room status · ${esc(fmt(state.hotelToday,true))}</span><b>Room ${esc(room.roomNo)}</b><small>${esc(room.categoryName||'')}</small></div>
    </div><div class="fdc-room-status-detail">
      <div class="fdc-room-status-line"><span>Status</span><b class="fdc-room-status-pill" data-current-room-status="${ROOM_STATUS_KEYS[status]}">${esc(status)}</b></div>
      ${stay?`<div class="fdc-room-status-line"><span>Stay dates</span><b>${esc(stay)}</b></div>`:''}
      ${status==='Blocked'?`<div class="fdc-room-status-note"><b>Block reason</b><div>${esc(note||'No description recorded.')}</div></div>`:''}
      ${dirty&&status==='Reserved'?'<div class="fdc-room-status-line"><span>Room condition</span><b class="fdc-room-status-pill" data-current-room-status="vacant-dirty">Dirty</b></div>':''}
      ${dirty&&note?`<div class="fdc-room-status-note"><b>Housekeeping description</b><div>${esc(note)}</div></div>`:''}
      ${dirty&&!note?'<p>Room requires cleaning before use.</p>':''}
      ${status==='Unknown'?'<p>Live status could not be determined. Refresh the calendar.</p>':''}
    </div>`;
    const foot='<button type="button" class="fdc-btn fdc-btn-secondary" data-close-modal>Close</button>'+
      (canClean?'<button type="button" class="fdc-btn success" id="fdcActivateDirtyRoom">Mark Clean</button>':'');
    openModal('Room Status',body,foot,'fdc-professional-mode fdc-room-status-mode');
    $('fdcActivateDirtyRoom')?.addEventListener('click',e=>markClean(room.roomNo,e.currentTarget));
  }

  function openRoomAction(cell){
    const date=cell.dataset.date, room=cell.dataset.room, cid=cell.dataset.category, cname=cell.dataset.categoryName;
    const isUnassigned=String(room).toUpperCase()==='UNASSIGNED';
    const body=`<div class="fdc-pro-summary">
      <div class="fdc-pro-summary-icon">⌂</div>
      <div><span>Selected room</span><b>${isUnassigned?'Unassigned lane':`Room ${esc(room)}`}</b><small>${esc(cname)} · ${fmt(date,true)}</small></div>
    </div>
    <div class="fdc-actions-grid fdc-pro-actions">
      <button type="button" class="fdc-action-card fdc-room-action-reserve" data-action="new-reservation"><span class="fdc-action-card-icon">＋</span><span><b>New Reservation</b><small>Create a booking for this room and date.</small></span></button>
      <button type="button" class="fdc-action-card fdc-room-action-checkin" data-action="checkin"><span class="fdc-action-card-icon">→</span><span><b>Check-In</b><small>Open the check-in workspace.</small></span></button>
      ${!isUnassigned?'<button type="button" class="fdc-action-card fdc-room-action-block" data-action="block"><span class="fdc-action-card-icon">▣</span><span><b>Block Room</b><small>Block this room for a selected date range.</small></span></button>':''}
    </div>`;
    openModal('Room Action',body,'<button type="button" class="fdc-btn fdc-btn-secondary" data-close-modal>Close</button>','fdc-professional-mode fdc-room-action-mode');
    modalBody.querySelectorAll('[data-action]').forEach(el=>{if(!calendarAllows(el.dataset.action)) el.remove();});
    modalBody.querySelector('[data-action="new-reservation"]')?.addEventListener('click',e=>{
      setButtonBusy(e.currentTarget,true,'Opening…');
      const u=new URL(cfg.reservationUrl,location.origin); if(!isUnassigned)u.searchParams.set('RN',room);u.searchParams.set('BT',cname);u.searchParams.set('FD',date);u.searchParams.set('NT','1');location.href=u;
    });
    modalBody.querySelector('[data-action="checkin"]')?.addEventListener('click',e=>{setButtonBusy(e.currentTarget,true,'Opening…');location.href=cfg.checkinUrl;});
    modalBody.querySelector('[data-action="block"]')?.addEventListener('click',()=>openBlockForm({roomNo:room,categoryId:cid,categoryName:cname,startDate:date,endDate:date}));
  }

  function openBlockForm(x, existing=null){
    const body=`<div class="fdc-pro-summary compact">
      <div class="fdc-pro-summary-icon">▣</div>
      <div><span>${existing?'Editing room block':'Create room block'}</span><b>Room ${esc(x.roomNo)} · ${esc(x.categoryName)}</b><small>${existing?'Update the blocked dates, type or reason.':'Choose the date range and record why the room is unavailable.'}</small></div>
    </div>
    <div class="fdc-form fdc-pro-form">
      <div class="fdc-field"><label>Room</label><input value="${esc(x.roomNo)}" disabled></div>
      <div class="fdc-field"><label>Category</label><input value="${esc(x.categoryName)}" disabled></div>
      <div class="fdc-field"><label>Start date</label><input type="date" id="blockStart" value="${iso(x.startDate)}"></div>
      <div class="fdc-field"><label>End date</label><input type="date" id="blockEnd" value="${iso(existing?addDays(dateOnly(existing.endDate),-1):x.endDate)}"></div>
      <div class="fdc-field full"><label>Type</label><select id="blockKind"><option>Room Block</option><option>Maintenance</option></select></div>
      <div class="fdc-field full"><label>Reason <span class="fdc-required">*</span></label><textarea id="blockReason" placeholder="Enter the reason for blocking this room">${esc(existing?.reason||'')}</textarea></div>
    </div>`;
    openModal(existing?'Edit Room Block':'Block Room',body,`<button class="fdc-btn fdc-btn-secondary" data-close-modal>Cancel</button><button class="fdc-btn primary" id="saveBlock">${existing?'Update block':'Block room'}</button>`,'fdc-professional-mode fdc-block-form-mode');
    if(existing) $('blockKind').value=existing.kind||'Room Block';
    $('saveBlock').onclick=async e=>{
      const btn=e.currentTarget;
      const start=$('blockStart').value,end=$('blockEnd').value,reason=$('blockReason').value.trim();
      if(!reason||!start||!end){showToast('Start date, end date and reason are required.',true);return;}
      const req={roomNo:x.roomNo,categoryId:x.categoryId,categoryName:x.categoryName,startDate:start,endDate:end,reason,kind:$('blockKind').value};
      if(existing)req.blockId=existing.blockId;
      try{
        await mutate(existing?cfg.updateBlockUrl:cfg.blockUrl,req,existing?'Updating block…':'Blocking room…',btn);
        closeModal();
        await loadCalendar(state.start,true);
      }catch{}
    };
  }

  async function markClean(roomNo,button=null,resolveMaintenance=false){
    if(!calendarAllows('clean'))return showToast('Calendar permission is required.',true);
    try{ await mutate(cfg.cleanUrl,{roomNo,resolveMaintenance},'Updating room…',button); closeModal(); await loadCalendar(state.start,true); }catch{}
  }


  function paymentHoldUrls(){
    const rp=document.getElementById('orpRecordPayment');
    return {
      holds:rp?.dataset.holdsUrl||'/terminalcardpayment/Holds',
      capture:rp?.dataset.captureHoldUrl||'/terminalcardpayment/CaptureHold',
      release:rp?.dataset.releaseHoldUrl||'/terminalcardpayment/ReleaseHold'
    };
  }

  async function fetchReservationHolds(regId){
    if(!regId) return [];
    const urls=paymentHoldUrls();
    const u=new URL(urls.holds,location.origin);
    u.searchParams.set('regId',regId);
    const json=await api(u.toString());
    if(json?.ok===false) throw new Error(json.message||'Unable to load payment holds.');
    return Array.isArray(json?.holds)?json.holds:[];
  }

  async function fetchBookingDetails(item){
    if(!item?.regId) return null;
    const u=new URL(cfg.detailsUrl,location.origin);
    u.searchParams.set('regId',item.regId);
    u.searchParams.set('paymentId',item.paymentId||0);
    const json=await api(u);
    return json.data;
  }

  async function openDetails(item){
    if(!calendarAllows("view",item)) return showToast("View Reservation Details permission is required.",true);
    if(!item?.regId) return;
    closeContext();
    drawer.classList.add('open');
    drawer.setAttribute('aria-hidden','false');
    $('fdcAvatar').textContent=initials(item.guestName||item.regId);
    $('fdcDrawerTitle').textContent=item.guestName||'Guest';
    $('fdcDrawerSub').textContent=`Room ${item.roomNo||'Unassigned'} · Loading…`;
    drawerBody.innerHTML='<div class="fdc-drawer-loading"><span></span><b>Loading reservation…</b></div>';
    if(drawerPay) drawerPay.innerHTML='';
    drawerFoot.innerHTML='';
    try{
      const d=await fetchBookingDetails(item);
      if(!d) return;
      state.currentDetails=d;

      // A hold lookup must never stop reservation details from opening.
      // If it fails, keep the normal drawer working and show no hold panel.
      let holds=[];
      try{if(cfg.staffOnly!=="1" || cfg.canOnlineCard==="1" || cfg.canPdqPayment==="1") holds=await fetchReservationHolds(d.regId||item.regId);}catch(_){holds=[];}
      state.currentHolds=holds;

      $('fdcAvatar').textContent=initials(d.guestName);
      $('fdcDrawerTitle').textContent=d.guestName||'Guest';
      const rawStatus=normalizeStatus(d.status);
      const checked=isCheckedInStatus(rawStatus);
      const closed=isCheckedOutStatus(rawStatus);
      $('fdcDrawerSub').textContent=`Room ${d.roomNo||'Unassigned'} · ${checked?'CHECK IN':closed?'CHECKED OUT':'RESERVATION'}`;
      drawerBody.innerHTML=detailsHtml(d,holds);
      if(drawerPay){
        drawerPay.innerHTML=calendarAllows("payment",d) && Number(d.balance||0)>0.005
          ? `<button type="button" class="fdc-pay-now" data-drawer-action="payment">Pay Now · ${money(d.balance)}</button>`
          : '';
      }
      drawerFoot.innerHTML=detailsActions(d);
    }catch(e){
      drawerBody.innerHTML=`<div class="fdc-panel"><b>Unable to load reservation.</b><p>${esc(e.message)}</p></div>`;
      showToast(e.message,true);
    }
  }

  // Render only the deliberately restricted display DTO, never raw card data.
  function virtualCardHtml(card,compact=false){
    if(!card) return '';
    if(card.lookupFailed===true) return compact
      ? '<div class="fdc-vcc-tip fdc-vcc-empty">Unable to load VC details</div>'
      : '<section class="fdc-panel fdc-vcc-panel"><h4>Virtual credit card</h4><div class="fdc-vcc-unavailable">Unable to load VC details. Refresh and try again.</div></section>';
    if(card.available!==true) return compact
      ? '<div class="fdc-vcc-tip fdc-vcc-empty"><span>Virtual card:</span> <strong>VC not available</strong></div>'
      : '<section class="fdc-panel fdc-vcc-panel"><h4><span class="fdc-vcc-icon" aria-hidden="true">▤</span> Virtual credit card</h4><div class="fdc-vcc-unavailable"><span class="fdc-vcc-dot"></span> VC not available</div></section>';
    const last4=/^[0-9]{4}$/.test(String(card.last4||''))?String(card.last4):'';
    const brand=esc(card.brand||'Virtual card');
    const expiry=esc(card.expiry||'Not available');
    const holder=card.holder?esc(card.holder):'';
    const number=last4?'•••• •••• •••• '+last4:'Card number not available';
    const method=card.hasSavedPaymentMethod===true?'Saved payment method':'Card details on file';
    if(compact) return `<div class="fdc-vcc-tip"><div class="fdc-vcc-tip-head"><strong>Virtual credit card</strong><span>Available</span></div><strong class="fdc-vcc-tip-number">${brand} · ${number}</strong><div>Expiry: ${expiry}</div>${holder?`<div>Holder: ${holder}</div>`:''}</div>`;
    return `<section class="fdc-panel fdc-vcc-panel"><h4><span class="fdc-vcc-icon" aria-hidden="true">▤</span> Virtual credit card <span class="fdc-vcc-available">Available</span></h4><div class="fdc-vcc-card"><div class="fdc-vcc-card-top"><span>VIRTUAL CARD</span><strong>${brand}</strong></div><div class="fdc-vcc-number">${number}</div><div class="fdc-vcc-card-bottom"><div><span>CARDHOLDER</span><strong>${holder||'Not available'}</strong></div><div><span>EXPIRY</span><strong>${expiry}</strong></div></div></div><div class="fdc-vcc-meta"><span class="fdc-vcc-dot"></span>${method}<span>Masked for security</span></div></section>`;
  }

  function detailsHtml(d,holds=[]){
    const s=normalizeStatus(d.status);
    const checked=isCheckedInStatus(s);
    const closed=isCheckedOutStatus(s);
    const balance=Number(d.balance||0);
    const roomSecurity=Math.max(0,Number(d.roomSecurity||0));
    const stateClass=checked?'green':closed?'amber':balance>0.005?'red':'blue';
    const stateText=checked?'Checked In':closed?'Checked Out':(d.status||'Reservation');
    const row=(label,value)=>`<div class="fdc-kv"><span>${label}</span><b>${value}</b></div>`;
    const logs=(d.payments||[]).map(p=>{
      const refundable=Math.max(0,Number(p.remainingRefundable||0));
      const canRefund=cfg.canRefund==='1' && p.canRefund===true && refundable>0.005;
      const canAdjust=cfg.canAdjustPayment==='1' && p.canAdjust===true;
      const receipt=String(p.receiptUrl||'').trim();
      return `<div class="fdc-payment-log-entry" data-payment-log-id="${Number(p.id||0)}">
        <span class="fdc-payment-date" title="Payment date">${fmt(p.date,true)}</span>
        <span class="fdc-payment-method" title="${esc(p.method||'Payment')}">${esc(p.method||'Payment')}</span>
        <strong class="${Number(p.amount||0)<0?'fdc-payment-refund-amount':''}">${money(p.amount)}</strong>
        <div class="fdc-payment-log-tools">
          ${receipt?`<a class="fdc-payment-receipt" href="${esc(receipt)}" target="_blank" rel="noopener" aria-label="View payment receipt">Receipt</a>`:''}
          ${canRefund?`<button type="button" class="fdc-payment-refund" data-payment-refund="${Number(p.id||0)}" data-refundable="${refundable}" title="Refund this payment">Refund</button>`:''}
          ${canAdjust?`<button type="button" class="fdc-payment-adjust" data-payment-adjust="${Number(p.id||0)}" data-current-amount="${Number(p.currentAdjustedAmount||p.amount||0)}" data-payment-date="${esc(String(p.date||'').slice(0,10))}" title="Edit this manually recorded payment in place">Adjust</button>`:''}
        </div>
      </div>`;
    }).join('');
    const holdPanel=paymentHoldsHtml(holds);
    const securityPanel=roomSecurity>0.005?`<div class="fdc-security-summary">
      <div class="fdc-security-summary-copy"><span>Refundable Security</span><strong>${money(roomSecurity)}</strong><small>Room security is held separately from the stay balance.</small></div>
      ${calendarAllows("security-settle",d)?'<button type="button" data-drawer-action="security-settle">Manage Security</button>':''}
    </div>`:'';

    return `${securityPanel}<div class="fdc-panel"><h4>Booking information</h4>
        ${row('Reference #',esc(d.regId||'—') + ` <button type="button" data-copy-reg="${esc(d.regId||'')}" title="Copy reservation ID" aria-label="Copy reservation ID" style="border:1px solid #cbd5e1;background:#f8fafc;border-radius:5px;padding:3px 7px;cursor:pointer;font-size:11px">Copy</button>`)}
        ${row('Booking #',esc(d.bookingNo||'—'))}
        ${row('Contact #',esc(d.phone||'—'))}
        ${row('Email',esc(d.email||'—'))}
        ${d.createdAt?row('Created At',fmt(d.createdAt,true)):''}
      </div>
      <div class="fdc-panel"><h4>${checked?'Checked-in stay':'Reservation stay'}</h4>
        ${row('Status',`<i class="fdc-badge ${stateClass}">${esc(stateText)}</i>`)}
        ${d.provisionalExpiry && ['provisional','tentative'].includes(normalizeStatus(d.status)) ? row('Payment deadline',fmtDeadline(d.provisionalExpiry)) : ''}
        ${row('Arrival',fmt(d.arrival,true))}
        ${row('Departure',fmt(d.departure,true))}
        ${row('Total Nights',`${d.nights||Math.max(1,diffDays(d.arrival,d.departure))} Nights`)}
        ${row('Room',esc(d.roomNo||'Unassigned'))}
        ${row('Room Category',esc(d.categoryName||'—'))}
        ${row('Occupancy',`<span class="fdc-edit-counts" data-edit-occupancy title="Double-click to edit adults, children and infants">${Number(d.adults||0)} Adults · ${Number(d.children||0)} Children · ${Number(d.infants||0)} Infants</span>`)}
        ${row('Source',esc(d.source||'—'))}
      </div>
      <div class="fdc-panel"><h4>Charges & Payments</h4>
        ${row('Total',money(d.total))}
        ${row('Payable',money(d.total))}
        ${row('Deposits / Paid',d.paymentReviewRequired?'Review required':money(d.paid))}
        ${d.paymentReviewRequired?row('Balance','Review required'):row('Balance',`<span class="${balance>0.005?'fdc-amount-due':'fdc-amount-settled'}">${money(balance)}</span>`)}
        ${d.paymentReviewRequired?'<div class="fdc-payment-due-note">Review the company payment history before collecting another payment.</div>':balance>0.005?`<div class="fdc-payment-due-note">${money(balance)} remains to be collected.</div>`:'<div class="fdc-payment-settled-note">Payment received in full.</div>'}
        ${logs||cfg.canAddPastPayment==='1'?`<div class="fdc-payment-log"><div class="fdc-payment-history-head"><strong>Payment history</strong>${cfg.canAddPastPayment==='1' && balance>0.005?`<button type="button" class="fdc-payment-past" data-drawer-action="past-payment">+ Past Payment</button>`:''}</div>${logs||'<small>No payments recorded.</small>'}</div>`:''}
      </div>
      ${virtualCardHtml(d.virtualCard)}
      ${holdPanel}
      ${d.frontDeskNotes?`<div class="fdc-panel"><h4>Notebook</h4><p class="fdc-drawer-notes">${esc(d.frontDeskNotes)}</p></div>`:''}
      ${d.notes?`<div class="fdc-panel"><h4>Notes</h4><p class="fdc-drawer-notes">${esc(d.notes)}</p></div>`:''}`;
  }

  function paymentHoldsHtml(holds){
    if(!Array.isArray(holds)||!holds.length) return '';

    const rows=holds.map(h=>{
      const currency=String(h.currency||cfg.currencyCode||'GBP').toUpperCase();
      const factor=holdMinorFactor(currency);
      const amountMajor=holdMajor(h.amountMinor,currency);
      const card=[h.cardBrand,String(h.last4||'').trim()?`•••• ${h.last4}`:''].filter(Boolean).join(' · ');
      const source=String(h.source||'').toLowerCase();
      const sourceLabel=source==='checkout_hold'?'Online Card':(source==='pdq_terminal'?'PDQ Terminal':'Card Hold');
      const releaseAllowed=h.canRelease!==false;
      const releaseTitle=releaseAllowed?'Release this authorization':'Stripe Checkout authorization cannot be canceled after Checkout completes; capture it or allow it to expire.';

      return `<div class="fdc-hold-card" data-hold-pi="${esc(h.paymentIntentId||'')}" data-hold-minor="${Number(h.amountMinor||0)}" data-hold-currency="${esc(currency)}">
        <div class="fdc-hold-summary">
          <div><b>${money(amountMajor)} authorized</b><small>${esc(sourceLabel)}${card?` · ${esc(card)}`:''}</small></div>
          <span class="fdc-hold-status">HOLD</span>
        </div>
        ${h.description?`<div class="fdc-hold-note">${esc(h.description)}</div>`:''}
        <div class="fdc-hold-capture">
          <label>Capture amount</label>
          <input type="number" class="fdc-hold-capture-input" min="${factor===1?'1':'0.01'}" step="${factor===1?'1':'0.01'}" max="${amountMajor}" value="${amountMajor.toFixed(factor===1?0:2)}" inputmode="decimal" />
        </div>
        <div class="fdc-hold-buttons">
          <button type="button" class="fdc-hold-btn capture" data-drawer-hold-action="capture">Capture</button>
          <button type="button" class="fdc-hold-btn release" data-drawer-hold-action="release" ${releaseAllowed?'':`disabled title="${esc(releaseTitle)}"`}>Release</button>
        </div>
      </div>`;
    }).join('');

    return `<div class="fdc-panel fdc-holds-panel"><h4>Authorized Payment Holds</h4>
      <div class="fdc-holds-help">Capture the full amount or enter a smaller amount for partial capture. A final partial capture releases the unused authorization.</div>
      <div class="fdc-holds-list">${rows}</div>
    </div>`;
  }

  async function drawerHoldAction(button){
    const d=state.currentDetails;
    const row=button?.closest('.fdc-hold-card');
    if(!d||!row||button.disabled) return;

    const action=button.dataset.drawerHoldAction;
    const paymentIntentId=String(row.dataset.holdPi||'').trim();
    const currency=String(row.dataset.holdCurrency||cfg.currencyCode||'GBP').toUpperCase();
    const authorizedMinor=Number(row.dataset.holdMinor||0);
    if(!paymentIntentId||!action) return;

    let amountMinor=null;
    if(action==='capture'){
      const input=row.querySelector('.fdc-hold-capture-input');
      const major=Number(input?.value||0);
      amountMinor=holdMinor(major,currency);
      if(!(amountMinor>0)){showToast('Enter a valid capture amount.',true);input?.focus();return;}
      if(authorizedMinor>0&&amountMinor>authorizedMinor){showToast('Capture amount cannot exceed the authorized hold.',true);input?.focus();return;}
    }
    const confirmed=window.OrpHoldConfirm
      ? await window.OrpHoldConfirm({action,amount:action==='capture'?holdMajor(amountMinor,currency):holdMajor(authorizedMinor,currency),
          symbol:state.currency||'£',partial:action==='capture'&&authorizedMinor>amountMinor,currency})
      : window.confirm(action==='capture'?'Capture this card authorization?':'Release this card authorization?');
    if(!confirmed)return;

    const urls=paymentHoldUrls();
    const endpoint=action==='capture'?urls.capture:urls.release;
    setButtonBusy(button,true,action==='capture'?'Capturing…':'Releasing…');
    try{
      const body={regId:d.regId,paymentIntentId};
      if(action==='capture') body.amountMinor=amountMinor;
      const j=await api(endpoint,{method:'POST',body:JSON.stringify(body)});
      if(j?.ok===false) throw new Error(j.message||`Unable to ${action} hold.`);
      showToast(j?.message||`Hold ${action==='capture'?'captured':'released'}.`);
      await openDetails({regId:d.regId,paymentId:d.paymentId,guestName:d.guestName,roomNo:d.roomNo});
      await loadCalendar(state.start,true);
    }catch(e){
      showToast(e.message||`Unable to ${action} hold.`,true);
      setButtonBusy(button,false);
    }
  }

  function openReceivedPaymentRefund(button){
    const d=state.currentDetails;
    if(!d?.regId) return showToast('Reservation reference is missing.',true);
    if(cfg.canRefund!=='1') return showToast('Refund permission is required.',true);
    if(!window.RefundPayment || typeof window.RefundPayment.open!=='function')
      return showToast('Refund component is not loaded.',true);

    const logId=Number(button?.dataset.paymentRefund||0);
    const refundable=Math.max(0,Number(button?.dataset.refundable||0));
    if(!logId || refundable<=0.005)
      return showToast('This payment has no refundable balance.',true);

    window.RefundPayment.open({
      regId:d.regId,
      logId,
      refundableAmount:refundable,
      currencySymbol:state.currency||'£',
      notify:(text,isError)=>showToast(text,isError),
      onCompleted:async()=>{
        await openDetails({
          regId:d.regId,
          paymentId:d.paymentId,
          guestName:d.guestName,
          roomNo:d.roomNo
        });
        await loadCalendar(state.start,true);
      }
    });
  }

  function openRoomGuestNameEditor(d,button=null){
    if(!d?.regId || !d?.paymentId){showToast('Selected room row is missing.',true);return;}
    if(isCheckedOutStatus(d.status)){showToast('Checked-out room guest details are read-only.',true);return;}

    const current=String(d.guestName||'').trim();
    const body=`<div class="fdc-pro-summary compact">
      <div class="fdc-pro-summary-icon">✎</div>
      <div><span>Room guest</span><b>Room ${esc(d.roomNo||'Unassigned')}</b><small>${esc(d.regId||'')}</small></div>
    </div>
    <div class="fdc-form">
      <div class="fdc-field full">
        <label for="fdcRoomGuestName">Guest Name</label>
        <input id="fdcRoomGuestName" type="text" maxlength="100" value="${esc(current)}" autocomplete="off" placeholder="Enter the guest name for this room" />
        <small>This changes only this room. The main reservation guest remains unchanged.</small>
      </div>
    </div>`;
    const foot=`<button type="button" class="fdc-btn fdc-btn-secondary" data-close-modal>Cancel</button><button type="button" class="fdc-btn primary" id="fdcSaveRoomGuestName">Save Guest Name</button>`;
    openModal('Update Room Guest Name',body,foot,'fdc-professional-mode');

    const input=$('fdcRoomGuestName');
    const save=$('fdcSaveRoomGuestName');
    requestAnimationFrame(()=>{input?.focus();input?.select();});

    const submit=async()=>{
      const guestName=String(input?.value||'').trim();
      if(!guestName){showToast('Guest name cannot be empty.',true);input?.focus();return;}
      setButtonBusy(save,true,'Saving…');
      try{
        const endpoint=cfg.updateRoomGuestUrl||'/CheckIn/UpdateChargeGuestName';
        const result=await api(endpoint,{method:'POST',body:JSON.stringify({regId:d.regId,paymentId:Number(d.paymentId||0),guestName})});
        if(result?.ok===false) throw new Error(result.message||'Unable to update room guest name.');
        showToast(result?.message||'Room guest name updated.');
        closeModal();
        await loadCalendar(state.start,true);
        await openDetails({regId:d.regId,paymentId:d.paymentId,guestName,roomNo:d.roomNo});
      }catch(e){
        showToast(e.message||'Unable to update room guest name.',true);
        setButtonBusy(save,false);
      }
    };

    save?.addEventListener('click',submit);
    input?.addEventListener('keydown',e=>{if(e.key==='Enter'){e.preventDefault();void submit();}});
  }

  function openRoomOccupancyEditor(d){
    if(!d?.regId || !Number(d.paymentId||0))return showToast('Open a room segment to edit guest counts.',true);
    if(isCheckedOutStatus(d.status))return showToast('Checked-out room occupancy is read-only.',true);
    const value=(field)=>Math.max(0,Math.trunc(Number(d[field]||0)));
    const body=`<div class="fdc-pro-summary compact"><div class="fdc-pro-summary-icon">♙</div>
      <div><span>Room guest occupancy</span><b>Room ${esc(d.roomNo||'Unassigned')}</b><small>${esc(d.regId||'')}</small></div></div>
      <div class="fdc-counts-help">Update the guest counts for this specific room/date segment. Changes are recorded in Guest History.</div>
      <div class="fdc-counts-edit">
        <div class="fdc-field"><label for="fdcEditAdults">Adults</label><input id="fdcEditAdults" type="number" min="0" max="30" step="1" value="${value('adults')}"></div>
        <div class="fdc-field"><label for="fdcEditChildren">Children</label><input id="fdcEditChildren" type="number" min="0" max="30" step="1" value="${value('children')}"></div>
        <div class="fdc-field"><label for="fdcEditInfants">Infants</label><input id="fdcEditInfants" type="number" min="0" max="30" step="1" value="${value('infants')}"></div>
      </div>`;
    openModal('Edit Adults, Children & Infants',body,
      '<button type="button" class="fdc-btn fdc-btn-secondary" data-close-modal>Cancel</button><button id="fdcSaveOccupancy" type="button" class="fdc-btn primary">Save Guest Counts</button>',
      'fdc-professional-mode fdc-occupancy-mode');
    const save=$('fdcSaveOccupancy');
    save?.addEventListener('click',async()=>{
      const get=id=>Number($(id)?.value);
      const adults=get('fdcEditAdults'),children=get('fdcEditChildren'),infants=get('fdcEditInfants');
      if([adults,children,infants].some(x=>!Number.isInteger(x)||x<0||x>30)||adults+children+infants===0){
        showToast('Enter whole-number guest counts with at least one guest.',true);return;
      }
      try{
        await mutate(cfg.updateOccupancyUrl||'/Calendar/CalendarUpdateRoomOccupancy',{regId:d.regId,paymentId:Number(d.paymentId),adults,children,infants},'Saving guest counts…',save);
        closeModal();await loadCalendar(state.start,true);
        await openDetails({regId:d.regId,paymentId:d.paymentId,guestName:d.guestName,roomNo:d.roomNo});
      }catch{}
    });
  }

  function openCalendarPaymentCorrection(mode,button=null){
    const d=state.currentDetails;
    const adjusting=mode==='adjust';
    if(!d?.regId) return showToast('Reservation reference is missing.',true);
    if(adjusting && cfg.canAdjustPayment!=='1') return showToast('Adjust Payment permission is required.',true);
    if(!adjusting && cfg.canAddPastPayment!=='1') return showToast('Add Past Payment permission is required.',true);
    if(!window.PaymentCorrection?.open) return showToast('Payment correction form is unavailable.',true);
    const logId=Number(button?.dataset.paymentAdjust||0);
    const original=(d.payments||[]).find(x=>Number(x.id)===logId);
    if(adjusting && (!original||!original.canAdjust)) return showToast('This payment is not eligible for adjustment.',true);
    window.PaymentCorrection.open({
      mode:adjusting?'adjust':'past',
      regId:d.regId,
      logId:adjusting?logId:0,
      currentAmount:adjusting?Number(original.currentAdjustedAmount||original.amount||0):0,
      method:adjusting?String(original.method||''):'Cash',
      guestName:d.guestName||'',
      roomNo:d.roomNo||'',
      balance:Number(d.balance||0),
      date:adjusting?String(original.date||''):String(cfg.hotelToday||''),
      hotelToday:cfg.hotelToday,
      currency:state.currency||'£',
      onCompleted:async()=>{
        showToast(adjusting?'Payment adjustment saved.':'Past payment saved.');
        await openDetails({regId:d.regId,paymentId:d.paymentId,guestName:d.guestName,roomNo:d.roomNo});
        await loadCalendar(state.start,true);
      }
    });
  }

  function detailsActions(d){
    const s=normalizeStatus(d.status);
    const checked=isCheckedInStatus(s);
    const closed=isCheckedOutStatus(s);
    const provisional=s.includes('provisional') || s.includes('tentative');
    const arrival=dateOnly(d.arrival);
    const canNoShow=!checked && !closed && !provisional && arrival && arrival<state.hotelToday;
    const actions=[];
    const trailing=[];
    const action=(icon,label,key,tone='')=>!calendarAllows(key,d)?'':`<button class="fdc-drawer-action ${tone}" type="button" data-drawer-action="${key}"><span class="fdc-action-icon">${icon}</span><span class="fdc-action-text">${label}</span></button>`;
    if(checked){
      if(cfg.restaurantEnabled==='1' && !/council/i.test(cfg.role||'') && d.regId && d.roomNo && String(d.roomNo).toUpperCase()!=='UNASSIGNED') actions.push(action('▣','Restaurant','restaurant'));
      actions.push(action('✎','Edit','edit'));
      actions.push(action('Aa','Edit Guest Name','guest-name'));
      actions.push(action('♙','Edit Guest Counts','guest-counts'));
      actions.push(action('↶','Undo Check-in','undo'));
      actions.push(action('▤','Note Book','note'));
      actions.push(action('◆','Room Security','security'));
      actions.push(action('◷','Guest History','history'));
      actions.push(action('▧','Invoice','invoice'));
      actions.push(action('▤','Detail Invoice','detail-invoice'));
    }else if(closed){
      actions.push(action('◷','Guest History','history'));
      actions.push(action('▧','Invoice','invoice'));
      actions.push(action('▤','Detail Invoice','detail-invoice'));
    }else if(provisional){
      actions.push(action('✓','Confirm Reservation','confirm'));
      actions.push(action('Aa','Edit Guest Name','guest-name'));
      actions.push(action('♙','Edit Guest Counts','guest-counts'));
      actions.push(action('◆','Room Security','security'));
      actions.push(action('◷','Guest History','history'));
      actions.push(action('▤','Detail Invoice','detail-invoice'));
      actions.push(action('×','Cancel Reservation','cancel','danger-action'));
    }else{
      actions.push(action('➜','Check-In Now','checkin-now','primary-action'));
      actions.push(action('▣','Edit','edit'));
      actions.push(action('Aa','Edit Guest Name','guest-name'));
      actions.push(action('♙','Edit Guest Counts','guest-counts'));
      actions.push(action('▤','Note Book','note'));
      actions.push(action('◆','Room Security','security'));
      actions.push(action('◷','Guest History','history'));
      actions.push(action('▧','Invoice','invoice'));
      actions.push(action('▤','Detail Invoice','detail-invoice'));
      if(canNoShow) actions.push(action('⊘','No Show','no-show','danger-action'));
      else actions.push(action('×','Cancel Reservation','cancel','danger-action'));
    }
    if(d.canDeleteRoomSegment && !closed){
      actions.push(action('×','Delete Room Entry','delete-room-segment','danger-action'));
    }
    if(Number(d.balance||0)>0.005){
      actions.push(action('£','Record Payment','payment','payment-action'));
    }
    actions.push(action('▣','Registration Card','registration-card'));
    actions.push(action('⧉','Copy reservation ID','copy-reg'));
    actions.push(action('✉','Send Email','sendpaylink','payment-action'));

    // Room assignment and checkout are terminal actions and stay at the bottom.
    if(d.roomNo && String(d.roomNo).toUpperCase()!=='UNASSIGNED'){
      trailing.push(action('↧','Move to Unassigned','unassign','assignment-action'));
    }
    if(checked){
      trailing.push(action('⇥','Check-Out','checkout','checkout-action'));
    }
    return `<button type="button" class="fdc-drawer-actions-toggle" data-drawer-actions-toggle aria-expanded="false"><span>Actions</span><span class="chevron">⌄</span></button><div class="fdc-drawer-actions" data-drawer-actions-list hidden>${actions.join('')}${trailing.length?`<div class="fdc-drawer-actions-terminal">${trailing.join('')}</div>`:''}</div>`;
  }

  // Open a reservation's Registration Card in a separate tab. Build the URL
  // from the application root so this also works under a virtual directory.
  function openRegistrationCard(regId){
    const reference=String(regId??'').trim();
    if(!reference){showToast('Reservation reference is missing.',true);return;}
    const url=new URL(cfg.registrationCardUrl||legacyPageUrl('RegistrationCard').toString(),location.origin);
    url.searchParams.set('regId',reference);
    // Trigger a normal link navigation directly from the staff member's click.
    // This preserves the calendar and prevents the target tab accessing window.opener.
    const link=document.createElement('a');
    link.href=url.toString();
    link.target='_blank';
    link.rel='noopener noreferrer';
    link.style.display='none';
    document.body.appendChild(link);
    link.click();
    link.remove();
  }

  async function openRestaurantForGuest(d){
    if(cfg.restaurantEnabled!=='1' || /council/i.test(cfg.role||'') || !isCheckedInStatus(d?.status)) {
      showToast('Restaurant is available only for checked-in guests at enabled properties.',true);return;
    }
    if(!d.regId || !d.roomNo || String(d.roomNo).toUpperCase()==='UNASSIGNED')return;
    try {
      // Parameters travel in a protected short-lived token. No regId or roomNo in URL.
      const data=await api(cfg.restaurantLinkUrl||calendarActionUrl('RestaurantAccessUrl'),{
        method:'POST', body:JSON.stringify({regId:d.regId,roomNo:d.roomNo})
      });
      const url=new URL(data.url,location.origin);
      if(url.origin!==location.origin) throw new Error('Invalid Restaurant destination.');
      const tab=window.open(url.toString(),'_blank');
      // Window.open(..., 'noopener') returns null in some browsers even when the
      // tab opens successfully. Avoid navigating Calendar as an accidental fallback.
      if(tab) { try { tab.opener=null; } catch(_){} }
      else window.location.assign(url.toString());
    } catch(error) { showToast(error.message||'Unable to open Restaurant.',true); }
  }

  function openCheckInEditor(d,button=null){
    if(!d?.regId){showToast('Reservation reference is missing.',true);return;}
    setButtonBusy(button,true,'Opening…');
    const u=new URL(cfg.checkinUrl,location.origin);
    // RI keeps exact legacy/WebForms navigation compatibility; q is a safe raw fallback.
    u.searchParams.set('RI',base64(d.regId));
    u.searchParams.set('q',d.regId);
    location.href=u.toString();
  }

  async function drawerAction(action,button=null){
    const d=state.currentDetails;if(!d)return;
    if(!calendarAllows(action,d)) return showToast("Calendar permission is required.",true);
    if(action==='restaurant'){ openRestaurantForGuest(d); return; }
    if(action==='checkin-now'){ await directCheckIn(d,button); return; }
    if(action==='edit'){
      openCheckInEditor(d,button);
      return;
    }
    if(action==='registration-card'){openRegistrationCard(d.regId);return;}
    if(action==='copy-reg'){ navigator.clipboard.writeText(String(d.regId)).then(()=>showToast('Reservation ID copied: '+d.regId)).catch(()=>showToast('Cannot copy: '+d.regId,true));return;}
    if(action==='history'){openHistoryPage(d);return;}
    if(action==='payment'){openPayment(d,button);return;}
    if(action==='past-payment'){openCalendarPaymentCorrection('past');return;}
    if(action==='cardpayment' || action==='pdqpayment'){openPayment(d);return;}
    if(action==='sendpaylink'){openSendPaymentLink(d,button);return;}
    if(action==='delete-room-segment'){await deleteRoomSegment(d,button);return;}
    if(action==='unassign'){await moveToUnassigned(d,button);return;}
    if(action==='invoice'){openInvoice(d);return;}
    if(action==='detail-invoice'){await openDetailInvoice(d,button);return;}
    if(action==='guest-name'){openRoomGuestNameEditor(d,button);return;}
    if(action==='guest-counts'){openRoomOccupancyEditor(d);return;}
    if(action==='confirm'){
      try {
        await mutate(cfg.confirmReservationUrl||calendarActionUrl('ConfirmReservation'),
          {regId:d.regId,paymentId:d.paymentId||0},'Confirming…',button);
        closeDrawer();
        await loadCalendar(state.start,true);
      } catch (_) { /* mutate already displays the failure */ }
      return;
    }
    if(action==='note'){openNote(d);return;}
    if(action==='security'){openRoomSecurity(d);return;}
    if(action==='security-settle'){openRoomSecurity(d,{settleLatestCardHold:true});return;}
    if(action==='no-show'){await noShowReservation(d,button);return;}
    if(action==='cancel'){ openCancelReservation(d); return; }
    if(action==='undo'){
      if(!confirm(`Undo check-in for ${d.guestName}?`))return;
      await mutate(cfg.undoUrl,{regId:d.regId,paymentId:d.paymentId||0},'Undoing check-in…',button);closeDrawer();await loadCalendar(state.start,true);return;
    }
    if(action==='checkout'){openCheckout(d);return;}
  }

  async function deleteRoomSegment(d,button=null){
    if(!d?.regId || !Number(d?.paymentId)){showToast('Select the room date entry first.',true);return;}
    if(!d.canDeleteRoomSegment){showToast('This room does not have another date segment to retain.',true);return;}
    if(!confirm(`Delete room ${d.roomNo||''} for ${fmt(d.arrival,true)} – ${fmt(d.departure,true)}? Only this entry will be removed.`))return;
    try{
      await mutate('/Calendar/DeleteRoomSegment',{regId:d.regId,paymentId:Number(d.paymentId)},'Deleting room entry…',button);
      closeDrawer();
      await loadCalendar(state.start,true);
    }catch{}
  }

  async function moveToUnassigned(d,button=null){
    if(!d?.regId || !d?.paymentId){showToast('Reservation room row is missing.',true);return;}
    if(String(d.roomNo||'').toUpperCase()==='UNASSIGNED'){showToast('This room is already unassigned.');return;}
    if(!confirm(`Move room ${d.roomNo} for ${d.guestName||'this guest'} to Unassigned?`)) return;
    try{
      await mutate(cfg.moveUrl,{
        regId:d.regId,
        paymentId:d.paymentId,
        newRoomNo:'',
        targetCategoryId:d.categoryId||'',
        targetCategoryName:d.categoryName||'',
        newArrival:iso(d.arrival),
        nightlyRateOverride:null
      },'Moving room to Unassigned…',button);
      closeDrawer();
      await loadCalendar(state.start,true);
    }catch{}
  }

  function openCancelReservation(d){
    if(!d?.regId){ showToast('Reservation reference is missing.',true); return; }
    const guest=d.guestName||'this guest';
    const body=`
      <div class="fdc-cancel-subtitle">Please provide a reason. This action will remove the reservation from the system.</div>
      <div class="fdc-cancel-meta"><b>${esc(guest)}</b><span>${esc(d.regId)}</span></div>
      <div class="fdc-cancel-field">
        <label for="fdcCancelReason">Reason <span>(required)</span></label>
        <textarea id="fdcCancelReason" rows="4" maxlength="500" placeholder="e.g., Guest requested cancellation / No payment received / Duplicate booking..."></textarea>
        <small>Keep it short — this reason will be stored in the cancellation record.</small>
        <div id="fdcCancelReasonError" class="fdc-cancel-error" hidden>Please enter a cancellation reason.</div>
      </div>`;
    const foot=`<button type="button" class="fdc-btn" data-close-modal>Close</button><button type="button" class="fdc-btn danger" id="fdcConfirmCancel">Confirm Cancel</button>`;
    openModal('Cancel Reservation',body,foot,'fdc-cancel-mode');
    const ta=$('fdcCancelReason'),err=$('fdcCancelReasonError'),btn=$('fdcConfirmCancel');
    setTimeout(()=>ta?.focus(),40);
    btn.onclick=async()=>{
      const reason=(ta?.value||'').trim();
      if(!reason){ if(err)err.hidden=false; ta?.focus(); return; }
      if(err)err.hidden=true;
      try{
        await mutate(cfg.cancelUrl,{regId:d.regId,paymentId:d.paymentId||0,reason},'Cancelling…',btn);
        closeModal(); closeDrawer(); await loadCalendar(state.start,true);
      }catch{}
    };
    ta?.addEventListener('keydown',e=>{
      if(e.key==='Enter' && !e.shiftKey){ e.preventDefault(); btn.click(); }
    });
  }

  async function noShowReservation(d,button=null){
    if(!d?.regId){showToast('Reservation reference is missing.',true);return;}
    const arrival=dateOnly(d.arrival);
    if(!arrival || arrival>=state.hotelToday){
      showToast('No Show is available only after the arrival date has passed.',true);
      return;
    }
    if(!confirm(`Mark ${d.guestName||'this guest'} as No Show? This will remove the active reservation.`)) return;
    try{
      await mutate(cfg.noShowUrl,{regId:d.regId,paymentId:d.paymentId||0},'Marking No Show…',button);
      closeDrawer();
      await loadCalendar(state.start,true);
    }catch{}
  }

  async function directCheckIn(d,button=null){
    if(!confirm(`Check in ${d.guestName||'this guest'} now?`)) return;
    try{
      await mutate(cfg.directCheckinUrl,{regId:d.regId,paymentId:d.paymentId},'Checking in…',button);
      closeDrawer();
      await loadCalendar(state.start,true);
    }catch{}
  }

  function openHistoryPage(d){
    const regId=String(d?.regId ?? '').trim();
    if(!regId){showToast('Reservation reference is missing.',true);return;}

    // MVC reservation history expects the original reg_id in ?term=...
    // The Razor view supplies an application-root-aware URL for virtual directories.
    const u=new URL(cfg.reservationHistoryUrl || '/Reservation_History/Index',location.origin);
    u.searchParams.set('term',regId);

    // Keep Guest History in a separate reusable tab and do not leave the calendar.
    const w=window.open(u.toString(),'ReservationHistoryTab');
    if(!w){showToast('Please allow pop-ups for this website.',true);return;}
    try{w.opener=null;}catch(_){/* cross-origin navigations are not needed here */}
  }

  function openDetailInvoiceWindow(){
    const w=window.open('','_blank');
    if(!w){
      showToast('Please allow pop-ups for this website.',true);
      return null;
    }
    try{
      w.opener=null;
      w.document.title='Detail Invoice';
      w.document.body.innerHTML='<div style="font-family:Arial,sans-serif;padding:24px;color:#24364b">Opening Detail Invoice…</div>';
    }catch{}
    return w;
  }

  async function openDetailInvoice(d,button=null,targetWindow=null){
    if(!d?.regId){showToast('Reservation reference is missing.',true);return;}
    const invoiceWindow=targetWindow||openDetailInvoiceWindow();
    if(!invoiceWindow) return;

    setButtonBusy(button,true,'Opening…');
    try{
      // Use the Check-In reservation state so the query-string values are the
      // same ones used by the Check-In page Print button.
      const stateUrl=new URL(cfg.checkinUrl||'/CheckIn',location.origin);
      stateUrl.pathname=stateUrl.pathname.replace(/\/+$/,'').replace(/\/Index$/i,'')+'/ReservationState';
      stateUrl.search='';
      stateUrl.searchParams.set('regId',d.regId);

      const response=await fetch(stateUrl.toString(),{
        method:'GET',
        credentials:'same-origin',
        headers:{'X-Requested-With':'XMLHttpRequest'}
      });
      const html=await response.text();
      if(!response.ok) throw new Error('Unable to load the reservation invoice details.');

      const doc=new DOMParser().parseFromString(html,'text/html');
      const stateScript=doc.getElementById('reservationStateJson');
      if(!stateScript) throw new Error('Unable to load the reservation invoice details.');
      const invoiceState=JSON.parse(stateScript.textContent||'{}');
      const totals=invoiceState.totals||{};

      const current=new URL(window.location.href);
      const qs=new URLSearchParams();
      qs.set('reg_id',base64(invoiceState.reservationId||d.regId));
      qs.set('roomAmount',base64(String(Number(totals.roomSecurity??d.roomSecurity??0))));
      qs.set('visit',base64(String(invoiceState.visitId||d.visitId||'')));
      qs.set('paidAmount',base64(String(Number(totals.paidAmount??d.paid??0))));
      qs.set('payable',base64(String(Number(totals.payable??totals.grandTotal??d.total??0))));
      qs.set('paymethod',base64(String(totals.paymentMethod||'')));
      qs.set('hd',current.searchParams.get('hd')||base64(invoiceState.hotelId||cfg.hotelId||''));
      qs.set('UN',current.searchParams.get('UN')||base64(invoiceState.userName||cfg.userName||''));
      qs.set('UD',current.searchParams.get('UD')||base64(invoiceState.userId||cfg.userId||''));
      qs.set('PG',base64('CHECK-IN'));
      qs.set('FBR',base64(''));

      invoiceWindow.location.replace(`/BookingConfirmationInvoice.aspx?${qs.toString()}`);
    }catch(e){
      try{invoiceWindow.close();}catch{}
      showToast(e?.message||'Unable to open Detail Invoice.',true);
    }finally{
      setButtonBusy(button,false);
    }
  }

  function openInvoice(d){
    if(!d?.regId){showToast('Reservation reference is missing.',true);return;}

    // POST the reservation reference so it never appears in the browser URL.
    // The server creates a stateless protected token and redirects the new tab
    // to /InvoiceRecieving/i/{token}, which is safe to copy/send to a customer.
    const u=legacyPageUrl('InvoiceRecieving/OpenShare');
    const form=document.createElement('form');
    form.method='POST';
    form.action=u.toString();
    form.target='_blank';
    form.style.display='none';

    const addField=(name,value)=>{
      const input=document.createElement('input');
      input.type='hidden';
      input.name=name;
      input.value=String(value??'');
      form.appendChild(input);
    };

    addField('regId',d.regId);
    if(token) addField('__RequestVerificationToken',token);

    document.body.appendChild(form);
    form.submit();
    form.remove();
  }

  async function openSendPaymentLink(d,button=null){
    if(!d?.regId){showToast('Reservation reference is missing.',true);return;}
    setButtonBusy(button,true,'Preparing…');
    if(button) await waitForPaint();
    try{
      const prepareUrl = calendarActionUrl('PrepareEmail');
      const j=await api(prepareUrl,{method:'POST',body:JSON.stringify({regId:d.regId,paymentId:d.paymentId||0})});
      if(j.ok===false) throw new Error(j.message||'Unable to prepare the email.');
      openModal('Send Email','', '', 'fdc-professional-mode');
      renderEmailComposer(d,j.data||{});
    }catch(e){
      showToast(e.message||'Unable to prepare the email.',true);
    }finally{
      setButtonBusy(button,false);
    }
  }

  function renderEmailComposer(d,data){
    const genericMessage=data.genericMessage||`Hello ${data.guestName||d.guestName||'Guest'},\n\n`;
    const tabs=[
      {key:'GEN',label:'Email',badge:'MSG',url:'',message:genericMessage},
      {key:'CONF',label:'Confirmation Email',badge:'',url:'',message:''},
      {key:'PAY',label:'Payment Link',badge:'PAY',url:data.paymentUrl||'',message:data.paymentMessage||'',disabled:!data.paymentUrl},
      {key:'INV',label:'Invoice Link',badge:'INV',url:data.invoiceUrl||'',message:data.invoiceMessage||''},
      {key:'INVPDF',label:'Invoice PDF',badge:'PDF',url:data.invoicePdfUrl||'',message:data.invoicePdfMessage||''}
    ];
    let active='GEN';

    modalTitle.textContent='Send Email';
    modalBody.innerHTML=`<div class="fdc-email-composer">
      <div class="fdc-email-subtitle">Write a guest message or choose a confirmation, invoice or payment template.</div>
      <div class="fdc-email-tabs">
        ${tabs.map((t,i)=>`<button type="button" class="fdc-email-tab ${i===0?'fdc-is-active':''}" data-email-tab="${t.key}" ${t.disabled?'disabled aria-disabled="true"':''}>${esc(t.label)}${t.badge?` <span>${esc(t.badge)}</span>`:''}</button>`).join('')}
      </div>
      <div class="fdc-email-field">
        <label>To (Email)</label>
        <input id="fdcEmailTo" type="email" value="${esc(data.email||d.email||'')}" placeholder="guest@example.com">
      </div>
      <div class="fdc-email-field" id="fdcEmailMessageWrap">
        <label>Message</label>
        <textarea id="fdcEmailMessage" rows="10" maxlength="8000"></textarea>
      </div>
      <div id="fdcConfirmationEditor" hidden>
        <div class="fdc-email-field"><label for="fdcConfirmationSubject">Subject</label><input id="fdcConfirmationSubject" maxlength="500" value="${esc(data.confirmationSubject||'')}"></div>
        <div class="fdc-email-tip" id="fdcConfirmationError" role="status" hidden></div>
        <button type="button" class="fdc-btn" id="fdcConfirmationRetry" hidden>Retry loading confirmation</button>
        <div class="fdc-confirmation-toolbar"><span>Click any outlined text to edit the email, including booking details.</span><button type="button" class="fdc-btn" id="fdcConfirmationReset">Reset template</button></div>
        <iframe id="fdcConfirmationFrame" title="Editable booking confirmation email" sandbox="allow-same-origin" referrerpolicy="no-referrer" hidden></iframe>
      </div>
      <div class="fdc-email-tip" id="fdcEmailTip">Tip: You can edit the email address and message before sending.</div>
    </div>`;

    modalFoot.innerHTML=`<button class="fdc-btn" data-close-modal>Cancel</button>
      <button class="fdc-btn primary fdc-email-send" id="fdcSendEmail"><span>✉</span><span id="fdcSendEmailText">Send Email</span> →</button>`;

    const frame=$('fdcConfirmationFrame');
    const subject=$('fdcConfirmationSubject');
    const errorBox=$('fdcConfirmationError');
    const retryButton=$('fdcConfirmationRetry');
    const resetButton=$('fdcConfirmationReset');
    let confirmationReady=false, confirmationNodes=[], confirmationLoading=false;
    let confirmationError='';
    function updateConfirmationState(){
      errorBox.hidden=!confirmationError&&!confirmationLoading;
      errorBox.textContent=confirmationLoading?'Loading confirmation template…':confirmationError;
      retryButton.hidden=!confirmationError||confirmationLoading;
      resetButton.disabled=!!confirmationError||confirmationLoading||!confirmationReady;
      subject.disabled=!!confirmationError||confirmationLoading;
      frame.hidden=!!confirmationError||!data.confirmationHtml;
      $('fdcSendEmail').disabled=active==='CONF'&&(!confirmationReady||confirmationLoading||!!confirmationError);
    }
    function resetConfirmation(){
      confirmationReady=false; confirmationNodes=[];
      subject.value=data.confirmationSubject||'';
      confirmationError=data.confirmationError||(!data.confirmationHtml||!data.confirmationVersion?'Confirmation template is unavailable. Retry loading the confirmation.':'');
      confirmationLoading=!confirmationError;
      updateConfirmationState();
      if(confirmationError)return;
      frame.srcdoc=data.confirmationHtml;
    }
    frame.addEventListener('load',()=>{
      if(!confirmationLoading||!data.confirmationHtml||confirmationError)return;
      try{
        const doc=frame.contentDocument;
        // Ignore the iframe's initial about:blank load; wait for the actual srcdoc.
        if(!doc||doc.URL==='about:blank')return;
        confirmationNodes=Array.from(doc.querySelectorAll('[data-fdc-confirmation-field]'));
        if(!confirmationNodes.length)throw new Error('Empty confirmation template');
        confirmationNodes.forEach((node,i)=>{
          if(node.dataset.fdcConfirmationField!==String(i))throw new Error('Invalid confirmation template');
          node.addEventListener('paste',e=>{e.preventDefault();doc.execCommand('insertText',false,e.clipboardData?.getData('text/plain')||'');});
          node.addEventListener('drop',e=>e.preventDefault());
          node.addEventListener('input',()=>{node.dataset.edited='1';});
        });
        confirmationReady=true;
      }catch{
        confirmationReady=false;
        confirmationError='Unable to display the confirmation template. Retry loading the confirmation.';
      }
      confirmationLoading=false;
      updateConfirmationState();
    });
    retryButton.onclick=async()=>{
      if(confirmationLoading)return;
      confirmationLoading=true; confirmationError=''; confirmationReady=false;
      updateConfirmationState();
      try{
        const response=await api(calendarActionUrl('PrepareEmail'),{method:'POST',body:JSON.stringify({regId:d.regId,paymentId:d.paymentId||0})});
        if(!frame.isConnected)return;
        if(!response||response.ok===false||!response.data)throw new Error(response?.message||'Unable to load confirmation.');
        const fresh=response.data;
        data.confirmationHtml=fresh.confirmationHtml||'';
        data.confirmationSubject=fresh.confirmationSubject||'';
        data.confirmationVersion=fresh.confirmationVersion||'';
        data.confirmationError=fresh.confirmationError||'';
        data.confirmationSendStatus=fresh.confirmationSendStatus||'unavailable';
        data.confirmationSentBy=fresh.confirmationSentBy||'';
        data.confirmationSentAt=fresh.confirmationSentAt||'';
        resetConfirmation();
      }catch(e){
        if(!frame.isConnected)return;
        confirmationLoading=false;
        confirmationError=e.message||'Unable to load confirmation. Please retry.';
        updateConfirmationState();
      }
    };
    resetButton.onclick=resetConfirmation;
    resetConfirmation();
    const getTab=()=>tabs.find(x=>x.key===active)||tabs[0];
    const refresh=()=>{
      const t=getTab();
      $('fdcEmailMessage').value=t.message||'';
      $('fdcEmailMessageWrap').hidden=t.key==='CONF';
      $('fdcConfirmationEditor').hidden=t.key!=='CONF';
      $('fdcEmailTip').textContent=t.key==='CONF'?'Changes apply to this email only; the actual reservation and invoice are not changed.':'Tip: You can edit the email address and message before sending.';
      $('fdcSendEmailText').textContent=t.key==='CONF'?'Send Confirmation Email':'Send Email';
      modalBody.querySelectorAll('[data-email-tab]').forEach(btn=>btn.classList.toggle('fdc-is-active',btn.dataset.emailTab===active));
      updateConfirmationState();
    };

    modalBody.querySelectorAll('[data-email-tab]').forEach(btn=>{
      btn.onclick=()=>{
        if(btn.disabled) return;
        const current=getTab();
        current.message=$('fdcEmailMessage')?.value??current.message;
        active=btn.dataset.emailTab||'GEN';
        refresh();
      };
    });

    $('fdcSendEmail').onclick=async()=>{
      const tab=getTab();
      const email=$('fdcEmailTo').value.trim();
      const message=tab.key==='CONF'?'Confirmation email':$('fdcEmailMessage').value.trim();
      if(!email){showToast('Guest email is required.',true);return;}
      if(!message){showToast('Email message is required.',true);return;}
      let confirmationPayload={};
      if(tab.key==='CONF'){
        if(confirmationError||!confirmationReady){showToast(confirmationError||'Confirmation template is still loading. Please retry.',true);return;}
        const confirmationSubject=subject.value.trim();
        const confirmationFields=confirmationNodes.map(node=>node.dataset.edited==='1'?node.innerText:node.textContent);
        if(!confirmationSubject||confirmationSubject.length>500){showToast('Enter a valid email subject.',true);return;}
        if(confirmationFields.some(x=>x.length>8000)||confirmationFields.reduce((n,x)=>n+x.length,0)>32000||!confirmationFields.some(x=>x.trim())){showToast('Confirmation text is empty or too long.',true);return;}
        confirmationPayload={confirmationSubject,confirmationVersion:data.confirmationVersion,confirmationFields};
      }
      if(['PAY','INV','INVPDF'].includes(tab.key) && !tab.url){showToast('The selected email link is not available.',true);return;}

      const btn=$('fdcSendEmail');
      setButtonBusy(btn,true,'Sending…');
      try{
        const sendUrl = calendarActionUrl('SendEmail');
        const j=await api(sendUrl,{
          method:'POST',
          body:JSON.stringify({
            regId:d.regId,
            email,
            emailType:tab.key,
            message,
            url:tab.url||'',
            ...confirmationPayload
          })
        });
        if(j.ok===false) throw new Error(j.message||'Unable to send email.');
        showToast(j.message||'Email sent successfully.');
        closeModal();
      }catch(e){
        showToast(e.message||'Unable to send email.',true);
      }finally{
        setButtonBusy(btn,false);
      }
    };

    refresh();
  }

  function openNote(d){
    const quickTags=['VIP Guest','Payment Required in Advance','Late Arrival','Early Check-In Requested','Late Check-Out Requested','Quiet Room Preferred','Special Assistance','Follow-up Required'];
    openModal('Note Book',`<div class="fdc-note-shell">
      <div class="fdc-note-label">Notes for ${esc(d.guestName||'Guest')}</div>
      <div class="fdc-note-help">Quick tags · click to add to the notes</div>
      <div class="fdc-note-tags">${quickTags.map(x=>`<button type="button" data-note-tag="${esc(x)}">${esc(x)}</button>`).join('')}</div>
      <div class="fdc-field"><textarea id="fdcNote" rows="5">${esc(d.frontDeskNotes||'')}</textarea></div>
    </div>`,`<button class="fdc-btn" data-close-modal>Cancel</button><button class="fdc-btn primary" id="saveNote">Save notes</button>`,'fdc-professional-mode fdc-note-mode');
    modalBody.querySelectorAll('[data-note-tag]').forEach(btn=>btn.addEventListener('click',()=>{
      const ta=$('fdcNote');
      const tag=btn.dataset.noteTag||'';
      const current=(ta.value||'').trim();
      if(!current.toLowerCase().includes(tag.toLowerCase())) ta.value=current?`${current}
${tag}`:tag;
      ta.focus();
    }));
    $('saveNote').onclick=async e=>{const btn=e.currentTarget;await mutate(cfg.noteUrl,{regId:d.regId,notes:$('fdcNote').value},'Saving…',btn);d.frontDeskNotes=$('fdcNote').value;closeModal();await loadCalendar(state.start,true);await openDetails({regId:d.regId,paymentId:d.paymentId});};
  }
  async function openHistory(d){
    busy(true,'Loading guest history…');
    try{const u=new URL(cfg.historyUrl,location.origin);u.searchParams.set('regId',d.regId);const j=await api(u);const h=j.data;const rows=(h.stays||[]).map(x=>`<div class="fdc-kv"><span>${fmt(x.arrival,true)} – ${fmt(x.departure,true)} · ${esc(x.status)}</span><b>${esc(x.roomNo||'—')}</b></div>`).join('')||'<p>No previous stays found.</p>';openModal('Guest Stay History',`<div class="fdc-panel"><h4>${esc(h.guestName||d.guestName)}</h4>${rows}</div>`,'<button class="fdc-btn" data-close-modal>Close</button>');}catch(e){showToast(e.message,true);}finally{busy(false);}
  }
  function openRoomSecurity(d,options={}){
    if(!d?.regId){showToast('Reservation reference is missing.',true);return;}
    if(!window.RoomSecurity || typeof window.RoomSecurity.open!=='function'){
      showToast('Room Security component is not loaded.',true);
      return;
    }

    window.RoomSecurity.open({
      regId:d.regId,
      visitId:d.visitId||'',
      guestName:d.guestName||'Guest',
      securityBalance:Number(d.roomSecurity||0),
      currencySymbol:state.currency||'£',
      settleLatestCardHold:options.settleLatestCardHold===true,
      onChanged:async()=>{
        await openDetails({regId:d.regId,paymentId:d.paymentId,guestName:d.guestName,roomNo:d.roomNo});
        await loadCalendar(state.start,true);
      }
    }).catch(e=>showToast(e.message||'Unable to open Room Security.',true));
  }

  function openPayment(d,button=null,options={}){
    if(d.paymentReviewRequired) return showToast('Review the company payment history before collecting another payment.',true);
    if(!calendarAllows("payment",d)) return showToast("Payment permission is required.",true);
    if(cfg.staffOnly==='1' && cfg.canManualPayment!=='1' && cfg.canOnlineCard!=='1' && cfg.canPdqPayment!=='1')
      return showToast("No permitted payment method is available for this property.",true);
    if(!window.RecordPayment || typeof window.RecordPayment.open!=='function'){
      showToast('Record Payment component is not loaded.',true);
      return;
    }

    window.RecordPayment.open({
      regId:d.regId,
      visitId:d.visitId||'',
      paymentId:d.paymentId||0,
      roomNo:d.roomNo||'',
      guestName:d.guestName||'Guest',
      balance:Number(d.balance||0),
      currencySymbol:state.currency||'£',
      currencyCode:cfg.currencyCode||'GBP',
      hotelId:cfg.hotelId||'',
      userId:cfg.userId||'',
      arrival:d.arrival||'',
      departure:d.departure||'',
      source:d.source||'NR',
      status:d.status||'',
      showAutoPay:d.showAutoPay===true && (cfg.staffOnly!=="1" || cfg.canOnlineCard==="1"),
      showManualPayment:cfg.canManualPayment==="1",
      isVirtualCard:d.isVirtualCard===true,
      // Online Card / PDQ are property + permission specific, resolved server-side.
      showOnlineCard:cfg.canOnlineCard==='1',
      showPdqPayment:cfg.canPdqPayment==='1',
      channexBookingId:d.channexBookingId||'',
      focusHolds:options?.focusHolds===true,
      urls:{
        recordPaymentUrl:cfg.paymentUrl||(cfg.staffOnly==='1'?'/Calendar/RecordPayment':'/CheckIn/RecordPayment'),
        pdqUrl:cfg.pdqUrl||'/TerminalCardPayment.aspx',
      },
      onCompleted:()=>{
        const url=new URL(window.location.href);
        url.searchParams.set('start',iso(state.start));
        window.history.replaceState(window.history.state,'',url.toString());
        window.location.reload();
      }
    });
  }

  async function openCheckout(d){
    if(!d?.regId) return;
    try{
      const rooms=await api(`/CheckIn/CheckoutRooms?regId=${encodeURIComponent(d.regId)}`);
      if(!Array.isArray(rooms)||!rooms.length){showToast('No currently checked-in rooms in this reservation.',true);return;}
      // Credit eligibility is read from the shared Check-In service using the hotel date.
      // A denied/unavailable quote must not redirect a Council user or prevent normal checkout.
      let credit=null;
      try {
        const response=await fetch('/CheckIn/CompanyCredit?regId='+encodeURIComponent(d.regId)+'&expectedHotelId='+encodeURIComponent(cfg.hotelId||''),
          {credentials:'same-origin',headers:{Accept:'application/json'},cache:'no-store'});
        if(response.ok) credit=await response.json();
      } catch { /* normal checkout remains available */ }
      const balance=Number(d.balance||0);
      const list=rooms.map(r=>`<label class="fdc-checkout-room"><input type="checkbox" data-checkout-payment="${Number(r.paymentId)}" checked><span><b>Room ${esc(r.roomNo||'Unassigned')}</b> · ${esc(r.category||'')}<small>${esc(r.guestName||'Guest')} · ${esc(String(r.arrival||'').slice(0,10))} to ${esc(String(r.departure||'').slice(0,10))}</small></span></label>`).join('');
      openModal('Check-Out',
        `<p class="fdc-info">${balance>0.005?`Reservation balance: <b>${money(balance)}</b>. The final room requires settlement.`:'Select the checked-in rooms you want to check out.'} Only selected rooms will be processed.</p>`+
        `<label class="fdc-checkout-all"><input type="checkbox" id="fdcCheckoutAll" checked> Select all checked-in rooms</label>`+
        `<div class="fdc-checkout-room-list">${list}</div><div id="fdcCheckoutCount" class="fdc-checkout-count"></div>`+
        (credit?.eligible ? `<div id="fdcCompanyCredit" style="margin-top:10px;padding:10px 12px;border:1px solid #c7dce9;border-radius:7px;background:#f2f7fb;color:#254967">
          <label style="display:flex;gap:8px;align-items:center"><input type="checkbox" id="fdcBillCompany"> Bill to Company</label>
          <div style="font-size:12px;margin:5px 0 0 23px">${esc(credit.company)} · ${money(credit.remaining)}</div>
          <small style="display:block;margin-left:23px">Transfer the remaining balance to the company ledger; no guest payment is recorded.</small>
        </div>` : (credit?.reason ? `<p class="fdc-info">${esc(credit.reason)}</p>` : '')),
        `<button class="fdc-btn" data-close-modal>Cancel</button><button class="fdc-btn danger" id="confirmCheckout">Check-Out Selected</button>`);
      const boxes=()=>[...modalBody.querySelectorAll('[data-checkout-payment]')];
      const all=$('fdcCheckoutAll'),button=$('confirmCheckout');
      const creditBox=$('fdcCompanyCredit'),billCheck=$('fdcBillCompany');
      let submitting=false, previouslyEligible=false;
      const sync=()=>{
        const selected=boxes().filter(b=>b.checked).length;
        all.checked=selected===boxes().length;all.indeterminate=selected>0&&selected<boxes().length;
        $('fdcCheckoutCount').textContent=`${selected} of ${boxes().length} selected`;
        const canBill=!!credit?.eligible && selected===boxes().length && selected>0;
        if(creditBox) creditBox.hidden=!canBill;
        if(billCheck){
          if(!canBill) billCheck.checked=false;
          else if(!previouslyEligible) billCheck.checked=true;
        }
        previouslyEligible=canBill;
        button.disabled=submitting||selected===0;
      };
      all.onchange=()=>{boxes().forEach(b=>b.checked=all.checked);sync();};
      boxes().forEach(b=>b.onchange=sync);
      if(billCheck) billCheck.onchange=sync;
      button.onclick=async e=>{
        const ids=boxes().filter(b=>b.checked).map(b=>Number(b.dataset.checkoutPayment));
        if(!ids.length||submitting)return;
        const bill=!!billCheck?.checked;
        const controls=[all,...boxes(),billCheck].filter(Boolean);
        submitting=true;
        controls.forEach(el=>el.disabled=true);
        try{
          await mutate(cfg.checkoutUrl,{regId:d.regId,paymentIds:ids,paymentMethod:bill?'Bill to Company':'',force:false,
            ...(bill?{expectedHotelId:String(cfg.hotelId||''),expectedCompany:credit.company,expectedCompanyBalance:credit.remaining}:{})},'Checking out…',e.currentTarget);
          closeModal();closeDrawer();await loadCalendar(state.start,true);
        }catch{}finally{
          submitting=false;controls.forEach(el=>el.disabled=false);
          if(button.isConnected) sync();
        }
      };
      sync();
    }catch(e){showToast(e.message||'Unable to load checkout rooms.',true);}
  }

  async function mutate(url, body, label='Saving…', button=null){
    setButtonBusy(button,true,label);
    if(button) await waitForPaint();
    try{
      const j=await api(url,{method:'POST',body:JSON.stringify(body)});
      if(j.ok===false){ const err=new Error(j.message||'Action failed.');err.data=j.data;throw err; }
      showToast(j.message||'Saved.'); return j;
    }catch(e){
      showToast(e.message,true);
      throw e;
    }finally{
      setButtonBusy(button,false);
    }
  }

  function openBlockDetails(item){
    if(!calendarAllows("block")) return showToast("Block Room permission is required.",true);
    const endInclusive=addDays(dateOnly(item.endDate),-1);
    const body=`<div class="fdc-pro-summary">
      <div class="fdc-pro-summary-icon">▣</div>
      <div><span>Blocked room</span><b>Room ${esc(item.roomNo)}</b><small>${esc(item.categoryName)} · ${fmt(item.startDate,true)} – ${fmt(endInclusive,true)}</small></div>
    </div>
    <div class="fdc-block-detail-card">
      <div class="fdc-kv"><span>Room</span><b>${esc(item.roomNo)}</b></div>
      <div class="fdc-kv"><span>Category</span><b>${esc(item.categoryName)}</b></div>
      <div class="fdc-kv"><span>Dates</span><b>${fmt(item.startDate,true)} – ${fmt(endInclusive,true)}</b></div>
      <div class="fdc-kv"><span>Type</span><b>${esc(item.kind||'Room Block')}</b></div>
      <div class="fdc-kv"><span>Reason</span><b>${esc(item.reason||'—')}</b></div>
    </div>`;
    openModal('Room Block',body,`<button class="fdc-btn fdc-btn-secondary" data-close-modal>Close</button><button class="fdc-btn" id="editBlock">Edit</button><button class="fdc-btn success" id="activateBlock">Activate from today</button><button class="fdc-btn danger" id="removeBlock">Remove block</button>`,'fdc-professional-mode fdc-block-details-mode');
    $('editBlock').onclick=()=>openBlockForm(item,item);
    $('activateBlock').onclick=async e=>{const btn=e.currentTarget;try{await mutate(cfg.activateRoomUrl,{blockId:item.blockId,roomNo:item.roomNo,categoryId:item.categoryId,categoryName:item.categoryName},'Activating…',btn);closeModal();await loadCalendar(state.start,true);}catch{}};
    $('removeBlock').onclick=async e=>{if(!confirm('Remove this room block?'))return;const btn=e.currentTarget;try{await mutate(cfg.removeBlockUrl,{blockId:item.blockId,roomNo:item.roomNo,categoryId:item.categoryId,categoryName:item.categoryName},'Removing…',btn);closeModal();await loadCalendar(state.start,true);}catch{}};
  }


  function openCellContext(cell,x,y){
    closeContext(true);state.selectedCell?.classList.remove('selected');state.selectedCell=cell;cell.classList.add('selected');
    const room=cell.dataset.room, dirty=cell.classList.contains('has-dirty')&&roomCanMarkClean(roomStatusFromElement(cell));
    context.innerHTML=`<button data-ctx="reserve">New Reservation</button>${String(room).toUpperCase()!=='UNASSIGNED'?'<button data-ctx="block">Block Room</button>':''}${dirty?'<button data-ctx="clean">Mark Clean</button>':''}`;
    context.querySelectorAll('[data-ctx]').forEach(el=>{if(!calendarAllows(el.dataset.ctx)) el.remove();});
    context.style.left=`${Math.min(x,innerWidth-225)}px`;context.style.top=`${Math.min(y,innerHeight-150)}px`;context.classList.add('open');
  }

  function showContextAt(x,y){
    context.classList.add('open');
    requestAnimationFrame(()=>{
      const pad=8;
      const rect=context.getBoundingClientRect();
      context.style.left=`${Math.max(pad,Math.min(x,innerWidth-rect.width-pad))}px`;
      context.style.top=`${Math.max(pad,Math.min(y,innerHeight-rect.height-pad))}px`;
    });
  }

  function bookingMenuItem(icon,label,key,tone=''){
    return `<button type="button" class="fdc-booking-menu-action ${tone}" data-booking-ctx="${key}"><span class="menu-icon" aria-hidden="true">${icon}</span><span class="menu-label">${label}</span></button>`;
  }

  function openBookingContext(item,x,y){
    if(!item?.regId) return;
    const standalone=['assign','edit-unassigned','copy-reg','registration-card','history','checkin','confirm','no-show','undo','unassign'];
    const allowedMenuItem=(icon,label,key,tone='')=>calendarAllows(key,item)&&(standalone.includes(key)||calendarAllows('view',item))?bookingMenuItem(icon,label,key,tone):'';
    if(item.isMissingRoomRent){
      closeContext(true);
      context.classList.add('booking-menu');
      context.dataset.booking=JSON.stringify(item);
      context.innerHTML=`<div class="fdc-booking-menu-head"><div class="fdc-booking-menu-guest"><b>${esc(item.guestName||item.regId)}</b><small>${esc(item.categoryName||'Unknown')} · Unassigned</small></div></div>
        <div class="fdc-booking-menu-body"><div class="fdc-booking-menu-actions">
          ${item.canDrag?allowedMenuItem('⇥','Assign room / change category','assign','primary-action'):''}
          ${allowedMenuItem('✎','Edit Reservation','edit-unassigned')}
          ${allowedMenuItem('▣','Registration Card','registration-card')}
          ${allowedMenuItem('⧉','Copy reservation ID','copy-reg')}
        </div></div>`;
      showContextAt(x,y);
      return;
    }
    closeContext(true);
    const code=String(item.statusCode||'').toUpperCase();
    const checked=code==='O' || isCheckedInStatus(item.status);
    const closed=code==='CO' || isCheckedOutStatus(item.status);
    const provisional=code==='P' || ['provisional','tentative'].includes(normalizeStatusKey(item.status));
    const arrival=dateOnly(item.arrival);
    const canNoShow=!checked && !closed && !provisional && arrival && arrival<state.hotelToday;
    const guest=item.guestName||item.regId||'Guest';
    const room=item.roomNo||'Unassigned';
    const statusLabel=checked?'Checked in':closed?'Checked out':provisional?'Provisional':'Reservation';
    const actions=[];
    const terminal=[];

    if(checked){
      if(cfg.restaurantEnabled==='1' && !/council/i.test(cfg.role||'') && item.regId && item.roomNo && String(item.roomNo).toUpperCase()!=='UNASSIGNED') actions.push(allowedMenuItem('▣','Restaurant','restaurant'));
      actions.push(allowedMenuItem('✎','Edit','edit'));
      actions.push(allowedMenuItem('Aa','Edit Guest Name','guest-name'));
      actions.push(allowedMenuItem('♙','Edit Guest Counts','guest-counts'));
      actions.push(allowedMenuItem('↶','Undo Check-in','undo'));
      actions.push(allowedMenuItem('▤','Note Book','note'));
      actions.push(allowedMenuItem('◆','Room Security','security'));
      actions.push(allowedMenuItem('◷','Guest History','history'));
      actions.push(allowedMenuItem('▧','Invoice','invoice'));
      actions.push(allowedMenuItem('▤','Detail Invoice','detail-invoice'));
    }else if(closed){
      actions.push(allowedMenuItem('◷','Guest History','history'));
      actions.push(allowedMenuItem('▧','Invoice','invoice'));
      actions.push(allowedMenuItem('▤','Detail Invoice','detail-invoice'));
    }else if(provisional){
      actions.push(allowedMenuItem('✓','Confirm Reservation','confirm'));
      actions.push(allowedMenuItem('Aa','Edit Guest Name','guest-name'));
      actions.push(allowedMenuItem('♙','Edit Guest Counts','guest-counts'));
      actions.push(allowedMenuItem('◆','Room Security','security'));
      actions.push(allowedMenuItem('◷','Guest History','history'));
      actions.push(allowedMenuItem('▤','Detail Invoice','detail-invoice'));
      actions.push(allowedMenuItem('×','Cancel Reservation','cancel','danger-action'));
    }else{
      actions.push(allowedMenuItem('➜','Check-In Now','checkin','primary-action'));
      actions.push(allowedMenuItem('▣','Edit','edit'));
      actions.push(allowedMenuItem('Aa','Edit Guest Name','guest-name'));
      actions.push(allowedMenuItem('♙','Edit Guest Counts','guest-counts'));
      actions.push(allowedMenuItem('▤','Note Book','note'));
      actions.push(allowedMenuItem('◆','Room Security','security'));
      actions.push(allowedMenuItem('◷','Guest History','history'));
      actions.push(allowedMenuItem('▧','Invoice','invoice'));
      actions.push(allowedMenuItem('▤','Detail Invoice','detail-invoice'));
      if(canNoShow) actions.push(allowedMenuItem('⊘','No Show','no-show','danger-action'));
      else actions.push(allowedMenuItem('×','Cancel Reservation','cancel','danger-action'));
    }

    if(Number(item.balance||0)>0.005){
      actions.push(allowedMenuItem('£','Record Payment','payment','payment-action'));
    }
    actions.push(allowedMenuItem('▣','Registration Card','registration-card'));
    actions.push(allowedMenuItem('⧉','Copy reservation ID','copy-reg'));
    actions.push(allowedMenuItem('✉','Send Email','sendpaylink','payment-action'));
    const segments=(state.payload?.bookings||[]).filter(x=>
      String(x.regId||'')===String(item.regId||'') &&
      String(x.roomNo||'').trim()===String(item.roomNo||'').trim() &&
      Number(x.paymentId||0)!==Number(item.paymentId||0) &&
      (String(x.arrival||'')!==String(item.arrival||'') || String(x.departure||'')!==String(item.departure||'')));
    if(!closed && segments.length && item.roomNo && String(item.roomNo).toUpperCase()!=='UNASSIGNED'){
      actions.push(allowedMenuItem('×','Delete Room Entry','delete-room-segment','danger-action'));
    }


    if(item.roomNo && String(item.roomNo).toUpperCase()!=='UNASSIGNED'){
      terminal.push(allowedMenuItem('↧','Move to Unassigned','unassign','assignment-action'));
    }
    if(checked){
      terminal.push(allowedMenuItem('⇥','Check-Out','checkout','checkout-action'));
    }

    context.classList.add('booking-menu');
    context.dataset.booking=JSON.stringify(item);
    context.innerHTML=`
      <div class="fdc-booking-menu-head">
        <div class="fdc-booking-menu-avatar">${esc(initials(guest))}</div>
        <div class="fdc-booking-menu-guest"><b>${esc(guest)}</b><small>Room ${esc(room)} · ${esc(statusLabel)}</small></div>
      </div>
      <div class="fdc-booking-menu-body">
        <div class="fdc-booking-menu-section-title">Booking actions</div>
        <div class="fdc-booking-menu-actions">${actions.join('')}</div>
        ${terminal.length?`<div class="fdc-booking-menu-divider"></div><div class="fdc-booking-menu-actions fdc-booking-menu-terminal">${terminal.join('')}</div>`:''}
      </div>`;
    showContextAt(x,y);
  }

  async function bookingContextAction(action,item,button=null){
    if(!calendarAllows(action,item)) return showToast("Calendar permission is required.",true);
    if(!item?.regId) return;
    if(action==='copy-reg') {
      try { await navigator.clipboard.writeText(String(item.regId)); showToast('Reservation ID copied: ' + item.regId); }
      catch (_) { showToast('Could not copy automatically. Reservation ID: ' + item.regId,true); }
      closeContext(true); return;
    }

    if(action==='registration-card'){
      openRegistrationCard(item.regId);
      closeContext(true);
      return;
    }

    if(action==='assign' && item.isMissingRoomRent){
      closeContext(true);
      void openAssignMissingRoomDialog(item);
      return;
    }
    if(action==='edit-unassigned' && item.isMissingRoomRent){
      closeContext(true);
      openCheckInEditor(item);
      return;
    }
    if(action==='history'){
      openHistoryPage(item);
      closeContext(true);
      return;
    }

    // Detail Invoice must open a tab immediately from the user's click so popup
    // blockers do not stop it while the full Check-In reservation state loads.
    if(action==='detail-invoice'){
      const invoiceWindow=openDetailInvoiceWindow();
      if(!invoiceWindow) return;
      setButtonBusy(button,true,'Opening…');
      context.classList.add('fdc-context-processing');
      context.dataset.processing='1';
      try{
        const d=await fetchBookingDetails(item);
        if(!d) throw new Error('Unable to load reservation details.');
        state.currentDetails=d;
        await openDetailInvoice(d,null,invoiceWindow);
        closeContext(true);
      }catch(e){
        try{invoiceWindow.close();}catch{}
        showToast(e?.message||'Unable to open Detail Invoice.',true);
        setButtonBusy(button,false);
        context.classList.remove('fdc-context-processing');
        context.removeAttribute('data-processing');
      }
      return;
    }

    // Confirm destructive actions before switching the clicked item into loader mode.
    if(action==='undo' && !confirm(`Undo check-in for ${item.guestName||'this guest'}?`)) return;
    if(action==='no-show' && !confirm(`Mark ${item.guestName||'this guest'} as No Show? This will remove the active reservation.`)) return;

    const labels={
      checkin:'Checking in…', edit:'Opening…', cancel:'Opening…', 'no-show':'Marking No Show…', undo:'Undoing…',
      note:'Loading…', history:'Loading…', payment:'Loading…', security:'Loading security…', holds:'Loading holds…', sendpaylink:'Preparing…',
      autopay:'Opening…', invoice:'Opening…', 'detail-invoice':'Opening…', 'guest-name':'Loading…', confirm:'Confirming…', checkout:'Loading…',
      unassign:'Moving…'
    };
    const label=labels[action]||'Working…';
    const started=performance.now();
    // Keep the loading state on-screen long enough to be visually useful.
    // More importantly, lock the context menu before yielding so none of the
    // document/scroll close handlers can remove it while the request runs.
    const minBusyMs=700;
    let samePageNavigation=false;
    let closeAfter=false;
    let deferredAction=null;

    const waitMin=async()=>{
      const elapsed=performance.now()-started;
      if(elapsed<minBusyMs) await new Promise(resolve=>setTimeout(resolve,minBusyMs-elapsed));
    };

    setButtonBusy(button,true,label);
    context.classList.add('fdc-context-processing');
    context.dataset.processing='1';

    // Force layout + two animation frames.  This guarantees the spinner is
    // painted before fetch/navigation work starts, even on very fast requests.
    if(button){
      void button.offsetWidth;
      await waitForPaint();
      await new Promise(resolve=>setTimeout(resolve,80));
    }

    try{
      if(action==='unassign'){
        await moveToUnassigned(item,null);
        closeAfter=true;
      }
      else if(action==='delete-room-segment'){
        const d=await fetchBookingDetails(item);
        if(!d) return;
        closeAfter=true;
        deferredAction=()=>deleteRoomSegment(d,null);
      }
      else if(action==='checkin'){
        await mutate(cfg.directCheckinUrl,{regId:item.regId,paymentId:item.paymentId||0},'Checking in…',null);
        await loadCalendar(state.start,true);
        closeAfter=true;
      }
      else if(action==='confirm'){
        await mutate(cfg.confirmReservationUrl||calendarActionUrl('ConfirmReservation'),
          {regId:item.regId,paymentId:item.paymentId||0},'Confirming…',null);
        await loadCalendar(state.start,true);
        closeAfter=true;
      }
      else if(action==='restaurant'){
        const d=await fetchBookingDetails(item);
        if(!d) return;
        closeAfter=true;
        deferredAction=()=>openRestaurantForGuest(d);
      }
      else if(action==='edit'){
        const d=await fetchBookingDetails(item);
        if(!d) return;
        state.currentDetails=d;
        samePageNavigation=true;
        await waitMin();
        openCheckInEditor(d,null);
      }
      else if(action==='no-show'){
        await mutate(cfg.noShowUrl,{regId:item.regId,paymentId:item.paymentId||0},'Marking No Show…',null);
        await loadCalendar(state.start,true);
        closeAfter=true;
      }
      else if(action==='cancel'){
        const d=await fetchBookingDetails(item);
        if(!d) return;
        state.currentDetails=d;
        closeAfter=true;
        deferredAction=()=>openCancelReservation(d);
      }
      else if(action==='undo'){
        await mutate(cfg.undoUrl,{regId:item.regId,paymentId:item.paymentId||0},'Undoing…',null);
        await loadCalendar(state.start,true);
        closeAfter=true;
      }
      else{
        const d=await fetchBookingDetails(item);
        if(!d) return;
        state.currentDetails=d;

        if(action==='note'){closeAfter=true;deferredAction=()=>openNote(d);}
        else if(action==='security'){closeAfter=true;deferredAction=()=>openRoomSecurity(d);}
        else if(action==='history'){closeAfter=true;deferredAction=()=>openHistoryPage(d);}
        else if(action==='payment'){closeAfter=true;deferredAction=()=>openPayment(d);}
        else if(action==='sendpaylink'){closeAfter=true;deferredAction=()=>openSendPaymentLink(d,null);}
        else if(action==='invoice'){closeAfter=true;deferredAction=()=>openInvoice(d);}
        else if(action==='detail-invoice'){closeAfter=true;deferredAction=()=>openDetailInvoice(d,null);}
        else if(action==='guest-name'){closeAfter=true;deferredAction=()=>openRoomGuestNameEditor(d,null);}
        else if(action==='guest-counts'){closeAfter=true;deferredAction=()=>openRoomOccupancyEditor(d);}
        else if(action==='checkout'){closeAfter=true;deferredAction=()=>openCheckout(d);}
      }

      await waitMin();
      if(closeAfter){
        // Open the destination UI first where applicable, then remove the
        // context menu.  Until this point the user keeps seeing the spinner.
        if(deferredAction) deferredAction();
        closeContext(true);
      }
    }catch(e){
      showToast(e.message,true);
      await waitMin();
      setButtonBusy(button,false);
      context.classList.remove('fdc-context-processing');
      context.removeAttribute('data-processing');
    }finally{
      if(!samePageNavigation && !closeAfter && context.classList.contains('open')){
        await waitMin();
        setButtonBusy(button,false);
        context.classList.remove('fdc-context-processing');
        context.removeAttribute('data-processing');
      }
    }
  }

  function bookingFrom(el){try{return JSON.parse(el.dataset.booking||'{}');}catch{return null;}}
  function blockFrom(el){try{return JSON.parse(el.dataset.block||'{}');}catch{return null;}}

  // Prime the hotel-scoped full-stay lookup when dragging starts. Keep a
  // short-lived, bounded cache so drop and drag-start never repeat the same
  // expensive availability query. The final save always revalidates on SQL.
  const assignmentOptionsCache=new Map();
  let assignmentDialogToken=0;
  function getAssignmentOptions(item){
    const key=[String(item.regId||''),String(item.arrival||''),String(item.departure||'')].join('|');
    const now=Date.now();
    const cached=assignmentOptionsCache.get(key);
    if(cached && cached.expiresAt>now)return cached.promise;
    assignmentOptionsCache.delete(key);
    const optionsUrl=new URL(calendarActionUrl('UnassignedAssignmentOptions'),location.origin);
    optionsUrl.searchParams.set('regId',String(item.regId));
    const entry={promise:null,expiresAt:Infinity};
    const promise=api(optionsUrl.toString()).then(response=>{
      if(!response?.ok || !Array.isArray(response?.data?.rooms) || !Array.isArray(response?.data?.plans))
        throw new Error(response?.message||'Unable to load available rooms and rate plans.');
      entry.expiresAt=Date.now()+8000;
      return response.data;
    }).catch(error=>{
      if(assignmentOptionsCache.get(key)===entry)assignmentOptionsCache.delete(key);
      throw error;
    });
    entry.promise=promise;
    assignmentOptionsCache.set(key,entry);
    if(assignmentOptionsCache.size>12)assignmentOptionsCache.delete(assignmentOptionsCache.keys().next().value);
    return promise;
  }

  // Room Rent is absent, so the usual payment-ID move cannot be used. Staff
  // can create ALL missing room rows in one reviewed, atomic assignment.
  async function openAssignMissingRoomDialog(item, dropTarget=null){
    if(!item?.isMissingRoomRent)return;
    if(!item.canDrag){showToast('You do not have permission to assign rooms.',true);return;}
    // Open immediately on drop instead of blocking the modal behind SQL.
    // The options request may already be running from drag-start.
    const dialogToken=++assignmentDialogToken;
    openModal('Assign Room & Rate Plan',
      `<div class="fdc-assign-repair" data-assignment-loading="${dialogToken}">
        <div class="fdc-assign-meta"><span>Reservation <em>${esc(item.regId||'')}</em></span>
          <span>${esc(item.guestName||'—')}</span></div>
        <div class="fdc-missing-summary" role="status" aria-live="polite">
          <span class="fdc-button-spinner" aria-hidden="true"></span>
          Checking available rooms and rate plans…
        </div>
      </div>`,
      '<button type="button" class="fdc-btn fdc-btn-secondary" data-close-modal>Cancel</button>',
      'fdc-professional-mode fdc-assign-mode');
    let options;
    try{
      options=await getAssignmentOptions(item);
    }catch(err){
      if(dialogToken!==assignmentDialogToken || !overlay.classList.contains('open') ||
         modalTitle.textContent!=='Assign Room & Rate Plan')return;
      modalBody.innerHTML=`<div class="fdc-assign-repair">
        <div class="fdc-missing-summary" role="alert">${esc(err?.message||'Unable to check room availability.')}</div>
        <button type="button" class="fdc-btn primary" id="fdcRetryAssignmentOptions">Try again</button>
      </div>`;
      $('fdcRetryAssignmentOptions')?.addEventListener('click',()=>{void openAssignMissingRoomDialog(item,dropTarget);});
      return;
    }
    // A closed/replaced dialog must not reappear when an earlier request finishes.
    if(dialogToken!==assignmentDialogToken || !overlay.classList.contains('open') ||
       modalTitle.textContent!=='Assign Room & Rate Plan')return;
    // Refuse stale calendar data: the server is authoritative for the stay.
    if(String(options.arrival||'').slice(0,10)!==String(item.arrival||'').slice(0,10) ||
       String(options.departure||'').slice(0,10)!==String(item.departure||'').slice(0,10)){
      closeModal();showToast('Reservation dates changed. Refresh the calendar and retry.',true);
      return;
    }
    const choices=(options.rooms||[]).map(r=>({
      roomNo:String(r.roomNo),categoryId:String(r.categoryId),categoryName:String(r.categoryName),
      caption:`Room ${r.roomNo} — ${r.categoryName}`
    }));
    // Retain category-only moves when staff deliberately drags to an Unassigned
    // lane, but never show occupied rooms as physical assignment choices.
    if(dropTarget && (!dropTarget.roomNo || String(dropTarget.roomNo).toUpperCase()==='UNASSIGNED')){
      const targetCat=(state.payload?.categories||[]).find(c=>
        String(c.id)===String(dropTarget.categoryId));
      if(targetCat) choices.unshift({roomNo:'',categoryId:String(targetCat.id),
        categoryName:String(targetCat.name),caption:`Unassigned — ${targetCat.name}`});
    }
    if(dropTarget?.roomNo && String(dropTarget.roomNo).toUpperCase()!=='UNASSIGNED' && !choices.some(c=>c.roomNo===String(dropTarget.roomNo) &&
        c.categoryId===String(dropTarget.categoryId))){
      closeModal();showToast('That room is already booked or blocked for some of these nights.',true);
      return;
    }
    if(!choices.length){closeModal();showToast('No rooms available for the entire reservation stay.',true);return;}
    const planRecords=options.plans||[];
    const expected=Math.max(1,Math.trunc(Number(item.expectedRooms||1)));
    if(expected>20){closeModal();showToast('This group reservation exceeds 20 rooms. Use the existing reservation editor.',true);return;}
    const nights=Math.max(1,dragNightCount(item));
    const masterTotal=Number(item.masterTotalAmount??item.total??0);
    const currency=state.currency||'£';
    // New room assignment starts with one adult per room; staff can edit it.
    const defaultAdults=()=>1;
    let sequence=0;
    const evenlyAllocated=index=>{
      if(!Number.isFinite(masterTotal)||masterTotal<=0)return '';
      const base=Math.round(masterTotal/expected*100)/100;
      return (index===expected-1 ? Math.round((masterTotal-base*(expected-1))*100)/100 : base).toFixed(2);
    };
    const initialTarget=dropTarget?choices.findIndex(c=>
      String(c.roomNo||'').toUpperCase()===String(dropTarget.roomNo||'').toUpperCase()&&
      String(c.categoryId)===String(dropTarget.categoryId)):-1;
    const lines=[{id:++sequence,target:initialTarget,plan:'',amount:evenlyAllocated(0),
      adults:defaultAdults(0),children:Math.max(0,Number(item.children||0)),
      infants:Math.max(0,Number(item.infants||0)),load:0}];
    const body=`<div class="fdc-assign-repair">
      <div class="fdc-assign-meta">
        <span>Reservation <em>${esc(item.regId||'')}</em></span>
        <span>${esc(item.guestName||'—')}</span>
        <span>${fmt(item.arrival,true)} – ${fmt(item.departure,true)} · ${nights} night${nights===1?'':'s'}</span>
      </div>
      <div class="fdc-assign-toolbar"><div>Room assignments <small id="fdcAssignRoomCount"></small></div>
        <button id="fdcAddRoom" type="button" class="fdc-assign-add">+ Add Room</button></div>
      <div id="fdcAssignRoomLines" class="fdc-assign-lines"></div>
      <div class="fdc-assign-totals">
        <span>New room rent <b id="fdcAssignCombinedTotal">${money(0)}</b></span>
      </div>
      <label id="fdcAssignIncreaseWrap" class="fdc-assign-extra-confirm" hidden>
        <input type="checkbox" id="fdcAssignConfirmIncrease">
        <span>Confirm increasing this booking above ${expected} room${expected===1?'':'s'}</span>
      </label>
    </div>`;
    openModal('Assign Room & Rate Plan',body,
      '<button type="button" class="fdc-btn fdc-btn-secondary" data-close-modal>Cancel</button>'+ 
      '<button type="button" id="fdcSaveRoomAssignments" class="fdc-btn primary">Apply & Continue</button>',
      'fdc-professional-mode fdc-assign-mode');
    const list=$('fdcAssignRoomLines');
    if(!list)return;
    const updateTotals=()=>{
      const total=lines.reduce((sum,x)=>sum+(Number(x.amount)||0),0);
      const totalNode=$('fdcAssignCombinedTotal');
      if(totalNode)totalNode.textContent=money(total);
      const countNode=$('fdcAssignRoomCount');
      if(countNode)countNode.textContent=`${lines.length} / ${expected} booked`;
      const extra=$('fdcAssignIncreaseWrap');
      if(extra)extra.hidden=lines.length<=expected;
      const add=$('fdcAddRoom');
      if(add)add.disabled=lines.length>=20;
    };
    const getSelected=x=>Number.isInteger(x.target)&&x.target>=0?choices[x.target]:null;
    const showLines=()=>{
      list.innerHTML=lines.map((x,i)=>{
        const sel=getSelected(x);
        const isPhysical=!!sel?.roomNo;
        const opts=choices.map((c,j)=>`<option value="${j}" ${j===x.target?'selected':''}>${esc(c.caption)}</option>`).join('');
        return `<section class="fdc-assign-line" data-line="${x.id}">
          <div class="fdc-assign-linehead"><span>Room ${i+1}</span>
            ${lines.length>1?`<button type="button" class="fdc-assign-remove" data-remove="${x.id}">Remove</button>`:''}</div>
          <div class="fdc-assign-grid">
            <div class="fdc-assign-field"><label>Destination room / category</label>
              <select data-field="target"><option value="">Select room…</option>${opts}</select></div>
            <div class="fdc-assign-field" ${isPhysical?'':'hidden'} data-plan-wrap><label>Rate plan</label>
              <select data-field="plan"><option value="">Select plan…</option></select></div>
            <div class="fdc-assign-field" ${isPhysical?'':'hidden'} data-total-wrap><label>Room rent total (${esc(currency)})</label>
              <input type="number" data-field="amount" min="0.01" max="100000000" step="0.01" value="${esc(x.amount)}" inputmode="decimal"></div>
            <div class="fdc-assign-nightly" ${isPhysical?'':'hidden'} data-nightly-wrap>
              Nightly <span data-nightly>${Number(x.amount)>0?money(Number(x.amount)/nights):'—'}</span></div>
          </div>
          <div class="fdc-assign-counts" ${isPhysical?'':'hidden'} data-count-wrap>
            <label>Adults <input type="number" data-field="adults" min="0" max="30" step="1" value="${esc(x.adults)}"></label>
            <label>Children <input type="number" data-field="children" min="0" max="30" step="1" value="${esc(x.children)}"></label>
            <label>Infants <input type="number" data-field="infants" min="0" max="30" step="1" value="${esc(x.infants)}"></label>
          </div>
          ${!isPhysical?'<div class="fdc-assign-category-only">Category only — no room charge will be created.</div>':''}
        </section>`;
      }).join('');
      for(const x of lines){
        const card=list.querySelector(`[data-line="${x.id}"]`);
        if(!card)continue;
        card.querySelector('[data-field="target"]')?.addEventListener('change',ev=>{
          x.target=ev.target.value===''?-1:Number(ev.target.value);
          x.plan='';showLines();
        });
        for(const field of ['amount','adults','children','infants']){
          card.querySelector(`[data-field="${field}"]`)?.addEventListener('input',ev=>{
            x[field]=ev.target.value;
            if(field==='amount'){
              const nightly=card.querySelector('[data-nightly]');
              if(nightly)nightly.textContent=Number(x.amount)>0?money(Number(x.amount)/nights):'—';
            }
            updateTotals();
          });
        }
        card.querySelector('[data-remove]')?.addEventListener('click',()=>{
          if(lines.length<=1)return;
          lines.splice(lines.indexOf(x),1);showLines();
        });
        if(getSelected(x)?.roomNo)loadPlans(x,card);
      }
      updateTotals();
    };
    const loadPlans=(x,card)=>{
      const choice=getSelected(x);if(!choice?.roomNo)return;
      const selector=card.querySelector('[data-field="plan"]');
      if(!selector)return;
      const available=planRecords.filter(p=>
        String(p.categoryId||'')===String(choice.categoryId) ||
        String(p.categoryName||'').trim().toLowerCase()===choice.categoryName.trim().toLowerCase());
      selector.innerHTML=available.length
        ? '<option value="">Select plan…</option>'+available.map(p=>
            `<option value="${esc(p.value)}">${esc(p.text)}</option>`).join('')
        : '<option value="">No rate plan configured</option>';
      if(available.some(p=>String(p.value)===String(x.plan)))selector.value=String(x.plan);
      else if(available.length===1){selector.value=String(available[0].value);x.plan=selector.value;}
      selector.addEventListener('change',ev=>{x.plan=ev.target.value;});
      // Missing plan configuration is not a JSON parsing error. Save validation
      // still enforces a matching rate plan for each selected physical room.
    };
    $('fdcAddRoom')?.addEventListener('click',()=>{
      if(lines.length>=20){showToast('Use the reservation editor for more than 20 rooms.',true);return;}
      const index=lines.length;
      lines.push({id:++sequence,target:-1,plan:'',amount:index<expected?evenlyAllocated(index):'',
        adults:defaultAdults(index),children:0,infants:0,load:0});
      showLines();
    });
    $('fdcSaveRoomAssignments')?.addEventListener('click',async e=>{
      const selections=lines.map(getSelected);
      if(selections.some(x=>!x)){showToast('Choose a destination for every room.',true);return;}
      if(lines.length<expected){showToast(`Add all ${expected} booked rooms before saving.`,true);return;}
      if(lines.length>expected&&!$('fdcAssignConfirmIncrease')?.checked){
        showToast('Confirm the increased number of rooms first.',true);return;
      }
      if(lines.length>1&&selections.some(x=>!x.roomNo)){
        showToast('Every row must have a physical room for a multi-room assignment.',true);return;
      }
      const used=new Set();
      for(let i=0;i<lines.length;i++){
        const x=lines[i],choice=selections[i];
        if(!choice.roomNo)continue;
        if(used.has(choice.roomNo.toLowerCase())){showToast('A room is selected more than once.',true);return;}
        used.add(choice.roomNo.toLowerCase());
        if(!x.plan){showToast(`Select a rate plan for room ${i+1}.`,true);return;}
        const amount=Number(x.amount);
        if(!Number.isFinite(amount)||amount<=0||amount>100000000){showToast(`Enter the room rent for room ${i+1}.`,true);return;}
        for(const k of ['adults','children','infants']){
          const n=Number(x[k]);
          if(!Number.isInteger(n)||n<0||n>30){showToast(`Invalid ${k} for room ${i+1}.`,true);return;}
        }
      }
      const arrival=String(item.arrival||'').slice(0,10);
      const payload={regId:item.regId,paymentId:0,newArrival:arrival,
        newRoomNo:selections[0].roomNo,targetCategoryId:selections[0].categoryId,
        targetCategoryName:selections[0].categoryName};
      if(lines.length===1){
        payload.ratePlanId=selections[0].roomNo?lines[0].plan:'';
        payload.roomRentTotal=selections[0].roomNo?Number(lines[0].amount):null;
        // Only for physical missing-room assignment. Category-only moves remain unchanged.
        if(selections[0].roomNo){
          payload.roomAdults=Number(lines[0].adults);
          payload.roomChildren=Number(lines[0].children);
          payload.roomInfants=Number(lines[0].infants);
        }
      }else{
        payload.roomAssignments=lines.map((x,i)=>({roomNo:selections[i].roomNo,
          ratePlanId:x.plan,roomRentTotal:Number(x.amount),
          adults:Number(x.adults),children:Number(x.children),infants:Number(x.infants)}));
        payload.confirmRoomCountIncrease=lines.length>expected;
      }
      try{
        await mutate(cfg.moveUrl,payload,'Assigning rooms…',e.currentTarget);
        closeModal();await loadCalendar(state.start,true);
      }catch{}
    });
    showLines();
  }

  function ensureDragFocusLayer(){
    let layer=document.getElementById('fdcDragFocusLayer');
    if(layer) return layer;
    layer=document.createElement('div');
    layer.id='fdcDragFocusLayer';
    layer.setAttribute('aria-hidden','true');
    layer.innerHTML='<div class="fdc-drag-focus-backdrop"></div><div class="fdc-destination-preview"></div>';
    document.body.appendChild(layer);
    return layer;
  }

  function clearDestinationHighlights(){
    calendar.querySelectorAll('.fdc-dnd-room-active').forEach(x=>x.classList.remove('fdc-dnd-room-active'));
    calendar.querySelectorAll('.fdc-dnd-date-active').forEach(x=>x.classList.remove('fdc-dnd-date-active'));
    const preview=document.querySelector('#fdcDragFocusLayer .fdc-destination-preview');
    if(preview){
      preview.classList.remove('fdc-is-active','invalid');
      preview.style.transform='translate3d(-10000px,-10000px,0)';
      preview.style.width='1px';
      preview.style.height='1px';
    }
    if(state.dragFocus){
      state.dragFocus.roomLabel=null;
      state.dragFocus.dateHeaders=[];
      state.dragFocus.lastKey='';
    }
  }

  function beginDragFocus(bar){
    const layer=ensureDragFocusLayer();
    const preview=layer.querySelector('.fdc-destination-preview');
    const bg=window.getComputedStyle(bar).backgroundColor || '#2975db';
    state.dragFocus={layer,preview,roomLabel:null,dateHeaders:[],lastKey:'',previewColor:bg};
    preview.style.backgroundColor=bg;
    preview.style.transform='translate3d(-10000px,-10000px,0)';
    preview.style.width='1px';
    preview.style.height='1px';
    layer.classList.add('fdc-is-active');
    document.body.classList.add('fdc-dnd-focus-active');
    page.classList.add('is-dragging');
    closeTip();
  }

  function endDragFocus(){
    clearDestinationHighlights();
    const layer=document.getElementById('fdcDragFocusLayer');
    layer?.classList.remove('fdc-is-active');
    document.body.classList.remove('fdc-dnd-focus-active');
    page.classList.remove('is-dragging');
    state.dragFocus=null;
    closeTip();
  }

  function renderDragFocus(cell,valid,range){
    if(!state.drag||!cell) return;
    const row=cell.closest('.fdc-room-row');
    if(!row) return;

    const cells=[...row.querySelectorAll('.fdc-cell')];
    // Use the same adjusted arrival for preview, validation and the move request.
    // The true arrival can be before the visible calendar (a clipped booking).
    const startIndex=diffDays(state.start,range.start);
    const nights=range.nights;
    const endIndex=startIndex+nights;
    if(!Number.isFinite(startIndex)||!cells.length||startIndex>=cells.length||endIndex<0){
      clearDestinationHighlights();return;
    }
    const key=`${row.dataset.category}|${row.dataset.room}|${startIndex}|${nights}|${valid?'1':'0'}|${scroll.scrollLeft}|${scroll.scrollTop}`;
    const focus=state.dragFocus||{};
    if(focus.lastKey===key) return;

    clearDestinationHighlights();

    const roomLabel=row.querySelector('.fdc-room-label');
    roomLabel?.classList.add('fdc-dnd-room-active');

    const headers=[...calendar.querySelectorAll('.fdc-date-head .fdc-day')];
    // WebForms highlights arrival through departure, so the departure header is
    // included even though the stay nights end at that boundary.
    const endHeader=Math.min(headers.length-1,endIndex);
    const activeHeaders=[];
    for(let i=Math.max(0,startIndex);i<=endHeader;i++){
      if(headers[i]){headers[i].classList.add('fdc-dnd-date-active');activeHeaders.push(headers[i]);}
    }

    const startCell=cells[Math.max(0,startIndex)];
    const departureCell=cells[endIndex]||null;
    const lastCell=cells[cells.length-1];
    const rowRect=row.getBoundingClientRect();
    const startRect=startCell.getBoundingClientRect();
    const depRect=departureCell?.getBoundingClientRect();
    const lastRect=lastCell?.getBoundingClientRect();
    const scrollRect=scroll.getBoundingClientRect();
    const roomRect=roomLabel?.getBoundingClientRect();

    // Same half-arrival / half-departure geometry used by the WebForms bar.
    let left=startRect.left+(startIndex<0?0:startRect.width/2);
    let right=depRect ? depRect.left+(depRect.width/2) : (lastRect?.right||rowRect.right);
    const dateAreaLeft=Math.max(scrollRect.left,roomRect?.right||scrollRect.left);
    const dateAreaRight=scrollRect.right;
    left=Math.max(left,dateAreaLeft);
    right=Math.min(right,dateAreaRight);
    const top=Math.max(rowRect.top+3,scrollRect.top);
    const bottom=Math.min(rowRect.bottom-3,scrollRect.bottom);

    const preview=(state.dragFocus?.preview)||ensureDragFocusLayer().querySelector('.fdc-destination-preview');
    if(preview&&right>left&&bottom>top){
      preview.style.backgroundColor=state.dragFocus?.previewColor||window.getComputedStyle(state.drag.bar).backgroundColor||'#2975db';
      preview.style.transform=`translate3d(${Math.round(left)}px,${Math.round(top)}px,0)`;
      preview.style.width=`${Math.max(1,Math.round(right-left))}px`;
      preview.style.height=`${Math.max(1,Math.round(bottom-top))}px`;
      preview.classList.toggle('invalid',!valid);
      preview.classList.add('fdc-is-active');
    }

    if(state.dragFocus){
      state.dragFocus.roomLabel=roomLabel;
      state.dragFocus.dateHeaders=activeHeaders;
      state.dragFocus.lastKey=key;
    }
  }

  // Convert a pointer X into a fractional calendar day using real cell geometry.
  // Keeping the fractional position avoids date jumps at the middle of a bar.
  function dragPointerDay(row,x){
    if(!row||!Number.isFinite(x))return null;
    for(const cell of row.querySelectorAll('.fdc-cell')){
      const rect=cell.getBoundingClientRect();
      if(rect.width>0&&x>=rect.left&&x<rect.right){
        const day=Number(cell.dataset.day);
        return Number.isFinite(day)?day+(x-rect.left)/rect.width:null;
      }
    }
    return null;
  }

  function dragStart(e,bar){
    const grab=state.dragGrab;
    state.dragGrab=null;
    const item=bookingFrom(bar); if(!item?.canDrag || !calendarAllows('assign',item)){e.preventDefault();return;}
    if(state.resize||e.target.closest('[data-resize]')){e.preventDefault();return;}
    const row=bar.closest('.fdc-room-row');
    const grabbedDay=grab?.bar===bar?grab.day:dragPointerDay(row,e.clientX);
    if(grabbedDay===null){e.preventDefault();return;}
    closeTip();
    closeContext();
    state.selectedCell?.classList.remove('selected');
    state.selectedCell=null;
    state.drag={item,bar,grabbedDay};
    // Use the drag time to prepare choices, without delaying drag or login.
    if(item.isMissingRoomRent)void getAssignmentOptions(item).catch(()=>{});
    bar.classList.add('dragging');
    beginDragFocus(bar);
    e.dataTransfer.effectAllowed='move';
    e.dataTransfer.setData('text/plain',item.id||item.regId);
  }
  function dragNightCount(item){return Math.max(1,diffDays(item.arrival,item.departure));}
  function targetRange(item,cell,pointerDay=null){
    const checkoutMove=String(item.statusCode||'').toUpperCase()==='CO' || isCheckedOutStatus(item.status);
    let start;
    if(checkoutMove||item.isMissingRoomRent){
      start=dateOnly(item.isSameDayCheckout?item.actualCheckoutDate:item.arrival);
    }else if(state.drag?.item===item&&Number.isFinite(state.drag.grabbedDay)&&Number.isFinite(pointerDay)){
      // Snap the movement, not the pointer itself, to whole nights. This also
      // preserves arrival dates when a visible bar began before the calendar.
      const delta=Math.round(pointerDay-state.drag.grabbedDay);
      start=addDays(dateOnly(item.arrival),delta);
    }else{
      start=dateOnly(cell.dataset.date);
    }
    const nights=item.isSameDayCheckout?1:dragNightCount(item);
    return {start,end:addDays(start,nights),nights};
  }
  // A completed early checkout releases nights from its actual departure date.
  // Keep the booked dates on the DTO: billing and historical stay details must
  // not be changed by a calendar availability calculation.
  function bookingOccupancyEnd(booking){
    const scheduled=dateOnly(booking.departure);
    const arrival=dateOnly(booking.arrival);
    const checkedOut=String(booking.statusCode||'').toUpperCase()==='CO' || isCheckedOutStatus(booking.status);
    if(!checkedOut) return scheduled;
    const actual=dateOnly(booking.actualCheckoutDate);
    // Missing/invalid checkout date: retain the scheduled departure (fail safe).
    return actual && arrival && scheduled && actual>=arrival && actual<scheduled
      ? actual : scheduled;
  }

  function targetRangeIsFree(item,cell,range=targetRange(item,cell)){
    const {start,end}=range; const room=String(cell.dataset.room||'').toUpperCase();
    const cat=String(cell.dataset.category||'');
    if(room==='UNASSIGNED') return !item.isSameDayCheckout || String(item.categoryId)===cat;
    // A completed same-day stay may share its date with another checkout or an
    // incoming booking. The server still validates room category and blocks.
    if(item.isSameDayCheckout){
      if(String(item.categoryId)!==cat) return false;
      return !(state.payload?.blocks||[]).some(b=>String(b.categoryId)===cat&&String(b.roomNo||'').toUpperCase()===room&&dateOnly(b.startDate)<=start&&start<dateOnly(b.endDate));
    }
    const overlaps=(a,d)=>dateOnly(a)<end && start<dateOnly(d);
    for(const b of (state.payload?.bookings||[])){
      if(String(b.id||'')===String(item.id||'') || (b.paymentId&&b.paymentId===item.paymentId)) continue;
      if(String(b.categoryId)!==cat || String(b.roomNo||'UNASSIGNED').toUpperCase()!==room) continue;
      const occupiedFrom=dateOnly(b.arrival);
      const occupiedUntil=bookingOccupancyEnd(b);
      // Checkout date is exclusive. A same-day completed stay has no occupied
      // night; the historical chip can remain visible without blocking the room.
      if(occupiedFrom && occupiedUntil && occupiedFrom<occupiedUntil &&
         overlaps(occupiedFrom,occupiedUntil)) return false;
    }
    for(const b of (state.payload?.blocks||[])){
      if(String(b.categoryId)!==cat || String(b.roomNo||'').toUpperCase()!==room) continue;
      if(overlaps(b.startDate,b.endDate)) return false;
    }
    return true;
  }
  function markDropPreview(cell,range){
    if(!state.drag)return;
    const item=state.drag.item;
    // Do not paint visited cells. The WebForms calendar uses one exact landing
    // preview while separately highlighting the destination room and dates.
    const valid=targetRangeIsFree(item,cell,range);
    renderDragFocus(cell,valid,range);
  }

  function setMoveDropLoading(show){
    const preview=document.querySelector('#fdcDragFocusLayer .fdc-destination-preview');
    state.dropPending=!!show;
    document.body.classList.toggle('fdc-move-drop-pending',!!show);
    if(preview){
      preview.classList.toggle('loading',!!show);
      if(show) preview.classList.add('fdc-is-active');
    }
    if(show){
      closeTip();
      closeContext();
    }
  }

  function finishDragUi(){
    setMoveDropLoading(false);
    clearDropMarks();
    state.drag?.bar?.classList.remove('dragging');
    endDragFocus();
    state.drag=null;
    state.dragGrab=null;
    closeTip();
  }

  async function dropBooking(e,cell,range){
    if(!state.drag)return;
    e.preventDefault();
    const item=state.drag.item;
    if(item.isMissingRoomRent){
      if(!targetRangeIsFree(item,cell,range)){
        showToast('The selected room/date range is not available.',true);
        finishDragUi();
        return;
      }
      const destination={roomNo:String(cell.dataset.room).toUpperCase()==='UNASSIGNED'?'':cell.dataset.room,
        categoryId:cell.dataset.category,categoryName:cell.dataset.categoryName};
      finishDragUi();
      openAssignMissingRoomDialog(item,destination);
      return;
    }

    const req={
      regId:item.regId,
      paymentId:item.paymentId,
      newRoomNo:String(cell.dataset.room).toUpperCase()==='UNASSIGNED'?'':cell.dataset.room,
      targetCategoryId:cell.dataset.category,
      targetCategoryName:cell.dataset.categoryName,
      newArrival:(String(item.statusCode||'').toUpperCase()==='CO' || isCheckedOutStatus(item.status)) ? iso(item.arrival) : iso(range.start),
      nightlyRateOverride:null
    };

    const checkoutMove=String(item.statusCode||'').toUpperCase()==='CO' || isCheckedOutStatus(item.status);
    // The server preserves the number of nights on ordinary drag/drop moves.
    // Confirm the proposed stay before entering either the direct move or rate flow.
    if(!checkoutMove){
      const oldArrival=dateOnly(item.arrival), oldDeparture=dateOnly(item.departure);
      const newArrival=dateOnly(req.newArrival);
      if(!oldArrival||!oldDeparture||!newArrival){
        finishDragUi();
        showToast('Unable to verify the reservation dates. Refresh the calendar and try again.',true);
        return;
      }
      const newDeparture=addDays(newArrival,dragNightCount(item));
      if(iso(oldArrival)!==iso(newArrival)||iso(oldDeparture)!==iso(newDeparture)){
        // Test both stays independently. A drop on an unavailable new date
        // can still be a valid room-only move for the original stay.
        const newRange={start:newArrival,end:newDeparture};
        const oldRange={start:oldArrival,end:oldDeparture};
        const availability={change:targetRangeIsFree(item,cell,newRange),keep:targetRangeIsFree(item,cell,oldRange)};
        finishDragUi();
        if(!availability.change&&!availability.keep){
          showToast('The destination room is unavailable for both the current and new dates.',true);
          return;
        }
        openMoveDateConfirm(req,item,oldArrival,oldDeparture,newArrival,newDeparture,cell,availability);
        return;
      }
    }
    if(!targetRangeIsFree(item,cell,range)){
      showToast('The selected room/date range is not available.',true);
      finishDragUi();
      return;
    }
    await applyBookingMove(req,item);
  }

  function openMoveDateConfirm(req,item,oldArrival,oldDeparture,newArrival,newDeparture,cell,availability){
    const roomLabel=v=>!v||String(v).toUpperCase()==='UNASSIGNED'?'Unassigned':`Room ${v}`;
    const nights=dragNightCount(item);
    const body=`<div class="fdc-move-date-content">
      <div class="fdc-move-date-guest"><div><strong>${esc(item.guestName||'Guest')}</strong><small>Reservation #${esc(item.regId||'—')}</small></div><span>${nights} night${nights===1?'':'s'}</span></div>
      <div class="fdc-move-date-notice">Choose whether to keep the original stay dates or change to the new dates. Both options use the destination room.</div>
      <table class="fdc-move-date-table" aria-label="Compare current and new reservation dates">
        <thead><tr><th scope="col">Stay details</th><th scope="col">Current</th><th scope="col">Proposed</th></tr></thead>
        <tbody>
          <tr><th scope="row">Room</th><td>${esc(roomLabel(item.roomNo))}</td><td>${esc(roomLabel(req.newRoomNo))}</td></tr>
          <tr><th scope="row">Arrival</th><td>${fmt(oldArrival,true)}</td><td class="fdc-move-date-changed">${fmt(newArrival,true)}</td></tr>
          <tr><th scope="row">Departure</th><td>${fmt(oldDeparture,true)}</td><td class="fdc-move-date-changed">${fmt(newDeparture,true)}</td></tr>
        </tbody>
      </table>
    </div>`;
    const foot=`<button type="button" class="fdc-btn fdc-btn-secondary" data-close-modal>Cancel</button><button type="button" class="fdc-btn fdc-move-keep" id="fdcKeepMoveDates" ${availability.keep?'':'disabled title="Destination room is unavailable for the original dates"'}>Keep Dates</button><button type="button" class="fdc-btn primary" id="fdcConfirmMoveDates" ${availability.change?'':'disabled title="Destination room is unavailable for the new dates"'}>Change Dates</button>`;
    const availabilityNote=(!availability.keep||!availability.change)?`<div class="fdc-move-date-notice fdc-move-unavailable" role="status">Destination room is unavailable for the ${!availability.keep?'original':'new'} dates.</div>`:'';
    openModal('Confirm Reservation Move',body+availabilityNote,foot,'fdc-professional-mode fdc-move-date-mode');
    const changeBtn=$('fdcConfirmMoveDates'),keepBtn=$('fdcKeepMoveDates');
    const submit=async(keepDates,button)=>{
      if(button.disabled||!overlay.classList.contains('open')||!overlay.classList.contains('fdc-move-date-mode')||modalFoot.querySelector('[aria-busy="true"]'))return;
      const chosenRange=keepDates?{start:oldArrival,end:oldDeparture}:{start:newArrival,end:newDeparture};
      // Recheck the chosen range locally; the existing server move endpoint
      // performs authoritative validation, including dates outside the grid.
      if(!targetRangeIsFree(item,cell,chosenRange)){
        showToast('The destination room is not available for the selected dates.',true);
        return;
      }
      const chosenReq={...req,newArrival:iso(chosenRange.start)};
      const roomKey=v=>String(v||'UNASSIGNED').trim().toUpperCase();
      // Declining a date-only move in the same room is a no-op.
      if(keepDates&&roomKey(item.roomNo)===roomKey(req.newRoomNo)&&String(item.categoryId||'')===String(req.targetCategoryId||'')){
        closeModal();
        return;
      }
      const cancelBtn=modalFoot.querySelector('[data-close-modal]');
      const closeBtn=$('fdcModalClose');
      const otherBtn=keepDates?changeBtn:keepBtn;
      const otherWasDisabled=otherBtn.disabled;
      setButtonBusy(button,true,'Moving…');
      otherBtn.disabled=true;
      if(cancelBtn)cancelBtn.disabled=true;
      if(closeBtn)closeBtn.disabled=true;
      let moved=false;
      try{
        await waitForPaint();
        moved=await applyBookingMove(chosenReq,item);
      }catch(err){
        showToast(err.message||'Unable to move the reservation.',true);
      }finally{
        setButtonBusy(button,false);
        otherBtn.disabled=otherWasDisabled;
        if(cancelBtn)cancelBtn.disabled=false;
        if(closeBtn)closeBtn.disabled=false;
      }
      // Do not dismiss a category-change rate dialog that replaced this one.
      if(moved && overlay.classList.contains('fdc-move-date-mode') && $('fdcConfirmMoveDates')===changeBtn)closeModal();
    };
    keepBtn.onclick=()=>submit(true,keepBtn);
    changeBtn.onclick=()=>submit(false,changeBtn);
    modalFoot.querySelector('[data-close-modal]')?.focus();
  }

  async function applyBookingMove(req,item){
    const categoryChanged=String(item.categoryName||'').trim().toLowerCase()!==String(req.targetCategoryName||'').trim().toLowerCase();
    const checkoutMove=String(item.statusCode||'').toUpperCase()==='CO' || isCheckedOutStatus(item.status);
    if(categoryChanged && !checkoutMove){
      const nights=dragNightCount(item);
      const currentRate=nights>0 ? Math.max(0,Number(item.rate||0))/nights : 0;
      finishDragUi();
      askRateAndRetry(req,item,{oldCategory:item.categoryName,newCategory:req.targetCategoryName,suggestedRate:currentRate});
      return;
    }

    // Keep the WebForms-style destination spotlight visible after the native
    // drag ends. The spinner is rendered INSIDE the exact destination bar and
    // remains there until both the move request and calendar reload complete.
    setMoveDropLoading(true);
    state.drag?.bar?.classList.remove('dragging');

    let handOffToRatePopup=false;
    try{
      await mutate(cfg.moveUrl,req,`Moving ${item.guestName||'booking'}…`);
      await loadCalendar(state.start,true);
      return true;
    }catch(err){
      if(err.data?.requiresRate){
        handOffToRatePopup=true;
        setMoveDropLoading(false);
        finishDragUi();
        askRateAndRetry(req,item,err.data);
      }
    }finally{
      if(!handOffToRatePopup) finishDragUi();
    }
  }

  function askRateAndRetry(req,item,data){
    const oldCategory=data.oldCategory||item.categoryName||'Current category';
    const newCategory=data.newCategory||req.targetCategoryName||'New category';
    const suggested=Math.max(0,Number(data.suggestedRate||0));
    const body=`
      <div class="fdc-crm-note">
        <div class="fdc-crm-note-icon">i</div>
        <div><b>Tip</b><span>Use the same rate if you are only changing category, or adjust it to match the new category pricing.</span></div>
      </div>
      <div class="fdc-crm-form">
        <div class="fdc-crm-label"><span>Rate per night</span><em>Editable</em></div>
        <div class="fdc-crm-inputwrap"><span class="fdc-crm-prefix">${esc(state.currency)}</span><input id="moveRate" type="number" step="0.01" min="0.01" inputmode="decimal" value="${suggested>0?suggested.toFixed(2):''}"></div>
        <div class="fdc-crm-hint">Old: ${esc(oldCategory)} → New: ${esc(newCategory)}</div>
      </div>`;
    const foot=`<button type="button" class="fdc-btn" data-close-modal>Cancel</button><button type="button" class="fdc-btn primary fdc-crm-apply" id="confirmMoveRate">✓&nbsp;&nbsp;Apply &amp; Continue</button>`;
    openModal('Category Change Rate',body,foot,'fdc-category-rate-mode');
    const input=$('moveRate'),confirmBtn=$('confirmMoveRate');
    setTimeout(()=>{input?.focus();input?.select();},40);
    confirmBtn.onclick=async()=>{
      const rate=Number(input?.value||0);
      if(!(rate>0)){showToast('Please enter a valid rate.',true);input?.focus();return;}
      req.nightlyRateOverride=rate;
      try{
        await mutate(cfg.moveUrl,req,'Applying & moving…',confirmBtn);
        closeModal();
        await loadCalendar(state.start,true);
      }catch{}
    };
    input?.addEventListener('keydown',e=>{if(e.key==='Enter'){e.preventDefault();confirmBtn.click();}});
  }
  function clearDropMarks(){calendar.querySelectorAll('.fdc-drag-ghost').forEach(x=>x.remove());calendar.querySelectorAll('.drop-ok,.drop-no,.drag-preview,.first,.last').forEach(x=>x.classList.remove('drop-ok','drop-no','drag-preview','first','last'));}

  function resizeStart(e,handle){
    e.preventDefault();e.stopPropagation(); const bar=handle.closest('.fdc-bar'),item=bookingFrom(bar);if(!item?.canResize)return;
    closeTip();
    const row=bar.closest('.fdc-room-row'),rect=row.getBoundingClientRect(),dayWidth=(rect.width-112)/state.days;
    state.resize={item,startX:e.clientX,bar,dayWidth:Math.max(1,dayWidth),delta:0}; bar.classList.add('resizing');bar.setPointerCapture?.(e.pointerId);document.body.style.userSelect='none';
  }
  function resizeMove(e){
    const r=state.resize;if(!r)return; const delta=Math.round((e.clientX-r.startX)/r.dayWidth);r.delta=delta;
    const oldNights=Math.max(1,diffDays(r.item.arrival,r.item.departure)),newNights=Math.max(1,oldNights+delta); r.bar.style.width=`calc(${newNights} * ((100% - var(--room)) / var(--view-days)))`;
  }
  function openResizeConfirm(item,a,oldD,newD,delta){
    const isExtend=delta>0;
    const oldNights=Math.max(1,diffDays(a,oldD));
    const newNights=Math.max(1,diffDays(a,newD));
    const changedNights=Math.abs(newNights-oldNights);
    const currentPerNight=oldNights>0?Number(item.rate||0)/oldNights:0;
    const title=isExtend?'Confirm Extend Reservation':'Confirm Shrink Reservation';
    const hint=isExtend?'Review the added nights and rate before confirming.':'Review the reduced stay and new rate before confirming.';
    const rateLabel=isExtend?'New Rate / Night (Extended Nights)':'New Rate / Night';
    const totalLabel=isExtend?'Total Amount of Extended Days':'New Room Amount';
    // Use the selected Room Rent row, not the reservation-wide discount.
    const existingDiscount=Math.max(0,Number(item.rowDiscount||0));
    openModal(title,`<div class="fdc-resize-confirm">
      <div class="fdc-resize-sub">${hint}</div>
      <div class="fdc-resize-grid">
        <div><span>Guest Name</span><b>${esc(item.guestName||'—')}</b></div>
        <div><span>Reference</span><b>${esc(item.regId||'—')}</b></div>
        <div><span>Arrival</span><b>${fmt(a,true)}</b></div>
        <div><span>Old Departure</span><b>${fmt(oldD,true)}</b></div>
        <div><span>New Departure</span><b>${fmt(newD,true)}</b></div>
        <div class="highlight"><span>${isExtend?'Extended Days':'New Nights'}</span><b>${isExtend?changedNights:newNights} night(s)</b></div>
      </div>
      <div class="fdc-resize-ratebox">
        <div class="fdc-resize-plan"><strong>${esc(item.planName||'Room Rate')}</strong><small>${esc(item.categoryName||'')}</small></div>
        <div class="fdc-resize-ratefield">
          <div class="fdc-resize-rate-label">${rateLabel}</div>
          <div class="fdc-crm-inputwrap"><span class="fdc-crm-prefix">${esc(state.currency||'£')}</span><input id="resizeRate" type="number" min="0" step="0.01" value="${currentPerNight.toFixed(2)}"></div>
        </div>
        ${isExtend?'<label class="fdc-tax-check" for="resizeTax"><input id="resizeTax" type="checkbox"> Tax applicable on extended nights</label>':''}
      </div>
      <div class="fdc-resize-grid">
        <div style="grid-column:1 / -1"><span>Discount</span><b${isExtend?'':' id="resizeDiscount"'}>${esc(money(existingDiscount))}</b></div>
      </div>
      ${isExtend?'<div class="fdc-resize-sub">Discount is retained on the original stay.</div>':''}
      <div class="fdc-resize-total"><span>${totalLabel}</span><b id="resizeTotal"></b></div>
    </div>`,`${isExtend?'<label class="fdc-resize-split-footer" for="resizeSplit"><input id="resizeSplit" type="checkbox"> <span>Split reservation on extend</span></label>':''}<button class="fdc-btn fdc-btn-secondary" data-close-modal>Cancel</button><button class="fdc-btn primary" id="confirmResize">${isExtend?'Confirm Extend':'Confirm Shrink'}</button>`,isExtend?'fdc-professional-mode fdc-resize-mode fdc-extend-mode':'fdc-professional-mode fdc-resize-mode');

    const rateInput=$('resizeRate'),taxInput=$('resizeTax'),splitInput=$('resizeSplit'),totalEl=$('resizeTotal'),discountEl=$('resizeDiscount');
    if(splitInput) splitInput.checked=false;
    const updateTotal=()=>{
      const rate=Math.max(0,Number(rateInput?.value||0));
      let amount=isExtend?rate*changedNights:rate*newNights;
      let appliedDiscount=0;
      if(isExtend&&taxInput?.checked&&oldNights>0){
        amount += (Number(item.gst||0)/oldNights)*changedNights;
        amount += (Number(item.bed||0)/oldNights)*changedNights;
      }
      if(!isExtend){
        const roundMoney=n=>Math.round((n+Number.EPSILON)*100)/100;
        const base=roundMoney(amount);
        appliedDiscount=Math.min(existingDiscount,base);
        amount=base-appliedDiscount+roundMoney(Number(item.gst||0)/oldNights*newNights)+roundMoney(Number(item.bed||0)/oldNights*newNights);
      }
      if(discountEl) discountEl.textContent=money(appliedDiscount);
      totalEl.textContent=money(amount);
    };
    rateInput?.addEventListener('input',updateTotal);taxInput?.addEventListener('change',updateTotal);updateTotal();
    $('confirmResize').onclick=async e=>{
      const btn=e.currentTarget;
      const rate=Math.max(0,Number(rateInput?.value||0));
      try{
        await mutate(cfg.resizeUrl,{regId:item.regId,paymentId:item.paymentId,newArrival:iso(a),newDeparture:iso(newD),nightlyRateOverride:rate,includeTaxOnExtension:!!taxInput?.checked,splitReservationOnExtend:isExtend&&!!splitInput?.checked},isExtend?'Extending…':'Shrinking…',btn);
        closeModal();
        await loadCalendar(state.start,true);
      }catch{ render(); }
    };
  }

  async function resizeEnd(){
    const r=state.resize;if(!r)return;state.resize=null;document.body.style.userSelect='';r.bar.classList.remove('resizing');
    const delta=r.delta||0;if(!delta){render();return;} const a=dateOnly(r.item.arrival),oldD=dateOnly(r.item.departure),d=addDays(oldD,delta);
    if(d<=a){showToast('A stay must be at least one night.',true);render();return;}
    render();
    openResizeConfirm(r.item,a,oldD,d,delta);
  }

  function positionCalendarTip(e){
    const bounds=tip.getBoundingClientRect();
    tip.style.left=`${Math.max(12,Math.min(e.clientX+14,innerWidth-bounds.width-12))}px`;
    tip.style.top=`${Math.max(12,Math.min(e.clientY+14,innerHeight-bounds.height-12))}px`;
  }
  function showRoomStatusTip(room,e){
    if(!room||state.drag||state.resize||page.classList.contains('is-dragging')||overlay.classList.contains('open'))return;
    const status=currentRoomStatus(room);
    const note=String(room.roomStatusNote||'').trim();
    const stay=roomCurrentStayText(room,status);
    tip.innerHTML=`<b>Room ${esc(room.roomNo)} · ${esc(room.categoryName||'')}</b>
      <div><span>Hotel date:</span> ${esc(fmt(state.hotelToday,true))}</div>
      <div><span>Live status:</span> <strong>${esc(status)}</strong></div>
      ${stay?`<div><span>Stay:</span> ${esc(stay)}</div>`:''}
      ${roomIsDirty(room,status)&&status==='Reserved'?'<div><span>Room condition:</span> Dirty</div>':''}
      ${roomIsDirty(room,status)&&note?`<div class="fdc-status-tip-note"><span>Housekeeping description:</span> ${esc(note)}</div>`:''}
      ${status==='Blocked'?`<div class="fdc-status-tip-note"><span>Reason:</span> ${esc(note||'No description recorded.')}</div>`:''}`;
    tip.classList.add('open');
    positionCalendarTip(e);
  }

  function showBookingTip(bar,e){
    if(state.drag||state.resize||page.classList.contains('is-dragging')) return;
    const b=bookingFrom(bar);if(!b)return;
    const ref=b.regId||'—',book=b.bookId||'—',room=b.roomNo||'Unassigned';
    tip.innerHTML=`<b>${esc(b.guestName||ref)}</b>
      <div><span>Reference:</span> <strong>${esc(ref)}</strong></div>
      <div><span>Booking #:</span> <strong>${esc(book)}</strong></div>
      <div><span>Stay:</span> ${fmt(b.arrival,true)} – ${fmt(b.departure,true)}</div>
      ${b.provisionalExpiry && ['provisional','tentative'].includes(normalizeStatus(b.status)) ? `<div><span>Payment deadline:</span> <strong>${fmtDeadline(b.provisionalExpiry)}</strong></div>` : ''}
      <div><span>Room:</span> ${esc(room)} · ${esc(b.categoryName||'')}</div>
      ${b.isMissingRoomRent?'<div class="fdc-tip-missing">No Room Rent entry — assign a room to proceed.</div>':''}
      <div><span>Plan:</span> ${esc(b.planName||'—')}</div>
      <div><span>Source:</span> ${esc(b.source||'—')}</div>
      <div><span>Payment:</span> ${esc(b.paymentStatus||'—')}${Number(b.balance||0)>0?` · ${money(b.balance)} due`:''}</div>
      <div><span>Occupancy:</span> ${Math.max(0,Number(b.adults)||0)} Adults · ${Math.max(0,Number(b.children)||0)} Children · ${Math.max(0,Number(b.infants)||0)} Infants</div>
      <div><span>FDO Notes:</span> <span style="white-space:pre-wrap;overflow-wrap:anywhere">${esc(String(b.frontDeskNotes||'').trim()||'—')}</span></div>
      ${virtualCardHtml(b.virtualCard,true)}`;
    tip.classList.add('open');
    const tipBounds=tip.getBoundingClientRect();
    const x=Math.max(12,Math.min(e.clientX+14,innerWidth-tipBounds.width-12));
    const y=Math.max(12,Math.min(e.clientY+14,innerHeight-tipBounds.height-12));
    tip.style.left=`${x}px`;
    tip.style.top=`${y}px`;
  }

  function openRangePicker(){
    let month=new Date(state.start.getFullYear(),state.start.getMonth(),1);
    const draw=()=>{
      const first=new Date(month.getFullYear(),month.getMonth(),1);
      const lead=(first.getDay()+6)%7;
      const gridStart=addDays(first,-lead);
      let days='';
      for(let i=0;i<42;i++){
        const d=addDays(gridStart,i),out=d.getMonth()!==month.getMonth(),sel=sameDate(d,state.start);
        days+=`<button type="button" class="fdc-range-day ${out?'out':''} ${sel?'selected':''}" data-range-date="${iso(d)}">${d.getDate()}</button>`;
      }
      rangePicker.innerHTML=`<div class="fdc-range-head"><button type="button" class="fdc-month-arrow prev" data-month="-1" aria-label="Previous month">‹</button><b>${month.toLocaleDateString('en-GB',{month:'long',year:'numeric'})}</b><button type="button" class="fdc-month-arrow next" data-month="1" aria-label="Next month">›</button></div><div class="fdc-week"><span>Mo</span><span>Tu</span><span>We</span><span>Th</span><span>Fr</span><span>Sa</span><span>Su</span></div><div class="fdc-days">${days}</div><div class="fdc-range-actions"><button type="button" class="fdc-btn" data-range-close>Close</button></div>`;
    };

    rangePicker.onclick=e=>{
      const monthBtn=e.target.closest('[data-month]');
      if(monthBtn){
        e.preventDefault();e.stopPropagation();
        const delta=parseInt(monthBtn.dataset.month||'0',10);
        month=new Date(month.getFullYear(),month.getMonth()+delta,1);
        draw();
        return;
      }
      const dateBtn=e.target.closest('[data-range-date]');
      if(dateBtn){
        e.preventDefault();e.stopPropagation();
        rangePicker.classList.remove('open');
        loadCalendar(dateOnly(dateBtn.dataset.rangeDate));
        return;
      }
      if(e.target.closest('[data-range-close]')){
        e.preventDefault();e.stopPropagation();rangePicker.classList.remove('open');
      }
    };

    draw();
    const r=$('fdcRange').getBoundingClientRect();
    rangePicker.style.left=`${Math.min(r.left,innerWidth-345)}px`;
    rangePicker.style.top=`${r.bottom+6}px`;
    rangePicker.classList.add('open');
  }

  calendar.addEventListener('click',e=>{
    const collapse=e.target.closest('[data-collapse]');if(collapse){const id=collapse.dataset.collapse;state.collapsed.has(id)?state.collapsed.delete(id):state.collapsed.add(id);render();return;}
    const label=e.target.closest('[data-room-label][data-current-room-status]');
    if(label){openRoomStatusDetails(roomStatusFromElement(label));return;}
    const block=e.target.closest('.fdc-bar[data-block-id]');if(block){openBlockDetails(blockFrom(block));return;}
    const cell=e.target.closest('.fdc-cell');if(cell&&!e.target.closest('.fdc-bar')){state.selectedCell?.classList.remove('selected');state.selectedCell=cell;cell.classList.add('selected');}
  });
  calendar.addEventListener('dblclick',e=>{
    const label=e.target.closest('[data-room-label][data-current-room-status]');
    if(label){openRoomStatusDetails(roomStatusFromElement(label));return;}
    const bar=e.target.closest('.fdc-bar[data-booking]');if(bar){const booking=bookingFrom(bar);if(booking?.isMissingRoomRent)openAssignMissingRoomDialog(booking);else openDetails(booking);return;}
    const cell=e.target.closest('.fdc-cell');
    if(cell&&!e.target.closest('.fdc-bar'))openRoomAction(cell);
  });
  calendar.addEventListener('keydown',e=>{
    const label=e.target.closest('[data-room-label][data-current-room-status]');
    if(label&&(e.key==='Enter'||e.key===' ')){e.preventDefault();openRoomStatusDetails(roomStatusFromElement(label));}
  });
  calendar.addEventListener('contextmenu',e=>{
    const bookingBar=e.target.closest('.fdc-bar[data-booking]');
    if(bookingBar){
      e.preventDefault();
      e.stopPropagation();
      closeTip();
      openBookingContext(bookingFrom(bookingBar),e.clientX,e.clientY);
      return;
    }
    // Match the WebForms behaviour requested for this conversion:
    // right-click is for reservation/check-in bars, not empty grid cells.
    if(e.target.closest('.fdc-cell')){
      e.preventDefault();
      closeContext();
    }
  });
  calendar.addEventListener('mouseover',e=>{
    const bar=e.target.closest('.fdc-bar[data-booking]');
    if(bar){showBookingTip(bar,e);return;}
    const roomSource=e.target.closest('[data-room-label][data-current-room-status]');
    if(roomSource)showRoomStatusTip(roomStatusFromElement(roomSource),e);
  });
  calendar.addEventListener('mousemove',e=>{if(tip.classList.contains('open'))positionCalendarTip(e);});
  calendar.addEventListener('mouseout',e=>{
    const source=e.target.closest('.fdc-bar[data-booking], [data-room-label][data-current-room-status]');
    if(source && !(e.relatedTarget instanceof Node && source.contains(e.relatedTarget)))closeTip();
  });
  calendar.addEventListener('dragstart',e=>{const bar=e.target.closest('.fdc-bar[data-booking]');if(bar)dragStart(e,bar);});
  calendar.addEventListener('dragend',()=>{if(!state.dropPending)finishDragUi();});
  // Long reservation bars are absolutely positioned OVER their date cells. A forward
  // move by one or two nights often drops on the bar (a sibling of the cells), not
  // on a .fdc-cell. Resolve the covered date from the pointer's X coordinate.
  // The selected booking remains excluded by payment ID in the availability check.
  function bookingDropCell(e){
    const row=e.target.closest('.fdc-room-row');
    if(!row)return null;
    const cells=[...row.querySelectorAll('.fdc-cell')];
    if(!cells.length)return null;
    const x=e.clientX;
    const roomRect=row.querySelector('.fdc-room-label')?.getBoundingClientRect();
    const scrollRect=scroll.getBoundingClientRect();
    // Do not accept a drop on the sticky room label or outside the visible dates.
    if(x<Math.max(scrollRect.left,roomRect?.right??scrollRect.left)||x>=scrollRect.right)return null;
    return cells.find(cell=>{
      const rect=cell.getBoundingClientRect();
      return x>=rect.left&&x<rect.right;
    })||null;
  }
  function bookingDropTarget(e){
    if(!state.drag)return null;
    const cell=bookingDropCell(e);
    if(!cell)return null;
    const pointerDay=dragPointerDay(cell.closest('.fdc-room-row'),e.clientX);
    if(pointerDay===null)return null;
    return {cell,range:targetRange(state.drag.item,cell,pointerDay)};
  }
  calendar.addEventListener('dragover',e=>{
    const target=bookingDropTarget(e);
    if(target){e.preventDefault();markDropPreview(target.cell,target.range);}
    else if(state.drag&&!state.dropPending)clearDestinationHighlights();
  });
  calendar.addEventListener('drop',e=>{
    const target=bookingDropTarget(e);
    if(target)dropBooking(e,target.cell,target.range);
  });
  calendar.addEventListener('pointerdown',e=>{
    state.dragGrab=null;
    const h=e.target.closest('[data-resize]');
    if(h){resizeStart(e,h);return;}
    if(e.button!==0)return;
    const bar=e.target.closest('.fdc-bar[data-booking][draggable="true"]');
    if(!bar)return;
    const day=dragPointerDay(bar.closest('.fdc-room-row'),e.clientX);
    if(day!==null)state.dragGrab={bar,day};
  });
  document.addEventListener('pointermove',resizeMove);
  document.addEventListener('pointerup',resizeEnd);
  document.addEventListener('pointerup',()=>{state.dragGrab=null;});
  document.addEventListener('pointercancel',()=>{state.dragGrab=null;});

  drawerBody.addEventListener('click',e=>{
    const copy=e.target.closest('[data-copy-reg]');
    if(copy){
      e.preventDefault();
      const value=copy.getAttribute('data-copy-reg')||'';
      if(value) navigator.clipboard.writeText(value).then(()=>showToast('Reservation ID copied: '+value)).catch(()=>showToast('Copy this reservation ID: '+value,true));
      return;
    }
    const adjustButton=e.target.closest('[data-payment-adjust]');
    if(adjustButton){e.preventDefault();openCalendarPaymentCorrection('adjust',adjustButton);return;}
    const refundButton=e.target.closest('[data-payment-refund]');
    if(refundButton){
      e.preventDefault();
      openReceivedPaymentRefund(refundButton);
      return;
    }
    const editCounts=e.target.closest('[data-edit-occupancy]');
    if(editCounts){openRoomOccupancyEditor(state.currentDetails);return;}
    const holdButton=e.target.closest('[data-drawer-hold-action]');
    if(holdButton){
      e.preventDefault();
      void drawerHoldAction(holdButton);
      return;
    }
    const actionButton=e.target.closest('[data-drawer-action]');
    if(actionButton){
      e.preventDefault();
      drawerAction(actionButton.dataset.drawerAction,actionButton);
    }
  });

  drawerFoot.addEventListener('click',e=>{
    const toggle=e.target.closest('[data-drawer-actions-toggle]');
    if(toggle){
      const list=drawerFoot.querySelector('[data-drawer-actions-list]');
      const expanded=toggle.getAttribute('aria-expanded')==='true';
      toggle.setAttribute('aria-expanded',String(!expanded));
      if(list) list.hidden=expanded;
      return;
    }
    const b=e.target.closest('[data-drawer-action]');
    if(b)drawerAction(b.dataset.drawerAction,b);
  });
  drawerPay?.addEventListener('click',e=>{
    const b=e.target.closest('[data-drawer-action]');
    if(b)drawerAction(b.dataset.drawerAction,b);
  });
  $('fdcDrawerClose').onclick=closeDrawer;$('fdcModalClose').onclick=closeModal;
  document.addEventListener('click',e=>{
    if(e.target.closest('[data-close-modal]')) closeModal();
    if(!e.target.closest('#fdcContext')&&!e.target.closest('.fdc-cell')) closeContext();
    if(!e.target.closest('#fdcRangePicker')&&!e.target.closest('#fdcRange')) rangePicker.classList.remove('open');
  });
  window.addEventListener('scroll',closeContext,true);
  document.addEventListener('keydown',e=>{if(e.key==='Escape'){if(overlay.classList.contains('fdc-move-date-mode')||overlay.classList.contains('fdc-room-status-mode'))closeModal();closeContext();closeTip();}});

  context.addEventListener('click',e=>{
    const bookingButton=e.target.closest('[data-booking-ctx]');
    if(bookingButton){
      e.preventDefault();
      e.stopPropagation();
      if(bookingButton.disabled || context.classList.contains('fdc-context-processing')) return;
      let item=null;
      try{item=JSON.parse(context.dataset.booking||'{}');}catch{}
      void bookingContextAction(bookingButton.dataset.bookingCtx,item,bookingButton);
      return;
    }

    const b=e.target.closest('[data-ctx]'),cell=state.selectedCell;
    if(b && !calendarAllows(b.dataset.ctx)) return showToast('Calendar permission is required.',true);
    if(!b||!cell)return;
    closeContext();
    if(b.dataset.ctx==='reserve')openRoomAction(cell);
    if(b.dataset.ctx==='block')openBlockForm({roomNo:cell.dataset.room,categoryId:cell.dataset.category,categoryName:cell.dataset.categoryName,startDate:cell.dataset.date,endDate:cell.dataset.date});
    if(b.dataset.ctx==='clean')markClean(cell.dataset.room);
  });

  function updateCalendarViewButtons(){
    $('fdcViewCategory')?.setAttribute('aria-pressed',String(state.roomView==='category'));
    $('fdcViewRoomNumber')?.setAttribute('aria-pressed',String(state.roomView==='number'));
  }
  function switchCalendarView(view){
    if(state.roomView===view || state.loading || state.drag || state.resize || context.classList.contains('fdc-context-processing')) return;
    // Do not rerender stale data after a failed load.
    if(!state.payload || !calendar.querySelector('.fdc-date-head')) return;
    closeContext(); closeTip(); rangePicker.classList.remove('open');
    state.selectedCell=null;
    state.roomView=view;
    try { localStorage.setItem(calendarViewKey,view); } catch {}
    updateCalendarViewButtons();
    const left=scroll.scrollLeft;
    render();
    scroll.scrollLeft=left;
    scroll.scrollTop=0;
  }
  $('fdcViewCategory')?.addEventListener('click',()=>switchCalendarView('category'));
  $('fdcViewRoomNumber')?.addEventListener('click',()=>switchCalendarView('number'));
  updateCalendarViewButtons();

  $('fdcPrev').onclick=()=>{rangePicker.classList.remove('open');loadCalendar(addDays(state.start,-state.days));};
  $('fdcNext').onclick=()=>{rangePicker.classList.remove('open');loadCalendar(addDays(state.start,state.days));};
  // Move the visible window by one week without changing its length.
  function moveCalendarWeek(direction){
    if(state.loading) return;
    rangePicker.classList.remove('open');
    return loadCalendar(addDays(state.start,direction*7));
  }
  $('fdcPrev7')?.addEventListener('click',()=>moveCalendarWeek(-1));
  $('fdcNext7')?.addEventListener('click',()=>moveCalendarWeek(1));
  $('fdcToday').onclick=()=>loadCalendar(state.hotelToday);
  $('fdcRefresh').onclick=()=>loadCalendar(state.start,true);
  $('fdcRange').onclick=e=>{e.stopPropagation();openRangePicker();};
  $('fdcLegendToggle').onclick=()=>{const x=$('fdcLegend'),hidden=!x.hidden;x.hidden=hidden;$('fdcLegendToggle').setAttribute('aria-expanded',String(!hidden));};

  // Calendar page only: start with the master sidebar collapsed without editing the master layout.
  document.body.classList.add('sidebar-collapsed');
  document.body.classList.remove('mobile-sidebar-open');
  document.getElementById('sidebar')?.classList.remove('open');

  loadCalendar(state.start);
})();
