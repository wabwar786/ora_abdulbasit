(() => {
  'use strict';
  const root=document.getElementById('company-ledger'); if(!root)return;
  const $=id=>document.getElementById(id), currency=root.dataset.currency||'';
  const money=n=>currency+' '+Number(n||0).toLocaleString(undefined,{minimumFractionDigits:2,maximumFractionDigits:2});
  // Data stays in the hotel's receivables perspective; only the statement
  // presentation is mirrored for the authenticated company's payable account.
  const payable=root.dataset.perspective==='payable'||(!root.dataset.perspective&&root.dataset.readonly==='true');
  const accountLabel=payable?'Accounts payable':'Accounts receivable';
  const debit=r=>payable?r.credit:r.debit, credit=r=>payable?r.debit:r.credit;
  const balanceMoney=n=>{
    const value=Number(n||0);
    if(Math.abs(value)<0.005)return money(0);
    return money(Math.abs(value))+' '+((value>0)===payable?'Cr':'Dr');
  };
  function entryDescription(r,printing=false){
    if(payable){
      if(r.type==='Invoice')return 'Hotel invoice';
      if(r.type==='Receipt'||r.type==='Payment')return 'Payment made';
      if(r.type==='PaymentRefund')return 'Payment refund received';
    }
    return printing?(r.description||(r.type==='Invoice'?'Bill to Company':'Company payment')):
      (r.type==='Invoice'?'Bill to Company':r.description||'Company payment');
  }
  const amount=n=>n==null?'—':money(n);
  const date=v=>{const p=String(v||'').slice(0,10).split('-');return p.length===3?p.reverse().join('/'):'—';};
  const el=(tag,text='',cls='')=>{const x=document.createElement(tag);x.textContent=text;if(cls)x.className=cls;return x;};
  const cell=(tr,text,cls='')=>{const td=el('td',text,cls);tr.append(td);return td;};
  const ref=r=>String(r.id).startsWith('PL-')?r.id:(r.type==='Invoice'?'CI-':'CR-')+r.id;
  const invoiceLink=(label,i)=>{
    const a=el('a',label,'cl-button cl-small cl-outline');
    a.href=i.invoiceUrl;a.target='_blank';a.rel='noopener noreferrer';
    a.setAttribute('aria-label','Open booking confirmation invoice in a new tab');
    return a;
  };
  let state=null, token=0, bookingPage=1;
  const message=(text,error=false)=>{const m=$('cl-message');m.textContent=text;m.classList.toggle('error',error);m.hidden=!text;};
  const clear=()=>{state=null;$('cl-print').disabled=true;for(const id of ['debit','credit','closing'])$('cl-'+id).textContent='—';$('cl-statement-totals').hidden=true;$('cl-booking-count').textContent='0';$('cl-booking-visible').textContent='0 bookings';$('cl-booking-pagination').hidden=true;$('cl-booking-rows').replaceChildren();$('cl-booking-warning').hidden=true;$('cl-statement-rows').replaceChildren();$('cl-reconciliation-warning').hidden=true;$('cl-period').textContent='';};
  const empty=(body,n,text)=>{const row=el('tr');const td=cell(row,text,'cl-muted');td.colSpan=n;body.append(row);};
  async function json(url,options={}){
    const response=await fetch(url,{credentials:'same-origin',...options});
    let data;try{data=await response.json();}catch{throw Error('Unable to complete the request. Check your session or permissions.');}
    if(!response.ok||!data.success)throw Error(data.message||'Unable to complete the request.');return data;
  }
  async function load(keepMessage=false){
    const seq=++token, company=$('cl-company').value;
    if(!keepMessage)message('');clear();
    if(!company){$('cl-refresh').disabled=false;empty($('cl-statement-rows'),7,'No companies available.');empty($('cl-booking-rows'),8,'No companies available.');return;}
    const from=$('cl-from').value,to=$('cl-to').value;
    if(!from||!to||from>to){$('cl-refresh').disabled=false;message('Choose a valid date range.',true);return;}
    $('cl-refresh').disabled=true;
    empty($('cl-statement-rows'),7,'Loading statement…');empty($('cl-booking-rows'),8,'Loading bookings…');
    try{
      const p=new URLSearchParams({expectedHotelId:root.dataset.hotel,companyId:company,from,to});
      const result=await json(root.dataset.url+'?'+p);
      if(seq!==token)return;
      state=result;state.company=company;state.from=from;state.to=to;
      $('cl-debit').textContent=money(debit(state));
      $('cl-credit').textContent=money(credit(state));
      $('cl-closing').textContent=balanceMoney(state.closing);
      $('cl-statement-totals').hidden=false;
      $('cl-period').textContent=date(from)+' – '+date(to);
      const warning=$('cl-reconciliation-warning');
      warning.textContent=state.reconciliationWarning||'';warning.hidden=!state.reconciliationWarning;
      renderBookings();renderStatement();
    }catch(e){if(seq===token){message(e.message,true);$('cl-statement-rows').replaceChildren();$('cl-booking-rows').replaceChildren();empty($('cl-statement-rows'),7,'Unable to load statement.');empty($('cl-booking-rows'),8,'Unable to load bookings.');}}
    finally{if(seq===token)$('cl-refresh').disabled=false;}
  }
  function bookingStatus(value){
    const key=String(value||'').toLowerCase().replace(/[\s_-]/g,'');
    if(['checkin','checkedin','occupied','inhouse','stayover'].includes(key))return ['In house','inhouse'];
    if(['checkout','checkedout','departed','completed'].includes(key))return ['Checked out','checkedout'];
    if(['provisional','tentative'].includes(key))return ['Provisional','provisional'];
    if(['reservation','reserved','confirmed','booked','arrivals','arrival'].includes(key))return ['Reserved','reserved'];
    return [value||'Unknown','unbilled'];
  }
  const stay=b=>date(b.arrival)+' – '+date(b.departure);
  // Calendar arithmetic uses the hotel's date supplied by the server, not
  // the browser timezone or the independent statement filter.
  const isoDay=v=>{const s=String(v||'').slice(0,10);return /^\d{4}-\d{2}-\d{2}$/.test(s)&&!Number.isNaN(Date.parse(s))?s:'';};
  const isoUtc=d=>d.toISOString().slice(0,10);
  const hotelToday=root.dataset.hotelToday;
  function presetDates(key){
    const [y,m,d]=hotelToday.split('-').map(Number);
    switch(key){
      case 'last-month':return [isoUtc(new Date(Date.UTC(y,m-2,1))),isoUtc(new Date(Date.UTC(y,m-1,0)))];
      case '90':return [isoUtc(new Date(Date.UTC(y,m-1,d-89))),hotelToday];
      default:return [isoUtc(new Date(Date.UTC(y,m-1,1))),isoUtc(new Date(Date.UTC(y,m,0)))];
    }
  }
  function bookingRange(){
    const all=$('cl-booking-range').value==='all';
    const from=isoDay($('cl-booking-from').value),to=isoDay($('cl-booking-to').value);
    return {all,from,to,valid:all||!!(from&&to&&from<=to)};
  }
  function rangeLabel(){
    const r=bookingRange();
    return r.all?'All arrival dates':r.valid?date(r.from)+' – '+date(r.to):'Invalid arrival date range';
  }
  function updatePrint(){ $('cl-print').disabled=!state||(activeTab==='bookings'&&!bookingRange().valid); }
  function filteredBookings(){
    if(!state)return [];
    const r=bookingRange();if(!r.valid)return [];
    const filter=$('cl-booking-filter').value,term=$('cl-booking-search').value.trim().toLowerCase();
    return (state.bookings||[]).filter(b=>{
      const arrival=isoDay(b.arrival);
      if(!r.all&&(!arrival||arrival<r.from||arrival>r.to))return false;
      const kind=bookingStatus(b.status)[1];
      return (filter==='all'||(filter==='billed'?!!b.invoiceId:filter==='reserved'?['reserved','provisional'].includes(kind):
        filter==='outstanding'?b.guestBalance!=null&&Number(b.guestBalance)>0.005:
        filter==='paid'?b.guestBalance!=null&&Number(b.guestBalance)<=0.005&&!b.needsReview:filter===kind))
        && [b.regId,b.guest,b.status,b.invoiceId?'CI-'+b.invoiceId:'',stay(b)].join(' ').toLowerCase().includes(term);
    }).sort((a,b)=>isoDay(b.created).localeCompare(isoDay(a.created))
      ||isoDay(b.arrival).localeCompare(isoDay(a.arrival))
      ||String(b.regId||'').localeCompare(String(a.regId||''),undefined,{numeric:true}));
  }
  function renderBookings(){
    const body=$('cl-booking-rows'),range=bookingRange(),error=$('cl-booking-date-error');
    error.hidden=range.valid;error.textContent=range.valid?'':'Select both arrival dates, with the start date on or before the end date.';
    updatePrint();
    if(!state)return;
    body.replaceChildren();
    const bookings=state.bookings||[],warning=$('cl-booking-warning'),rows=filteredBookings();
    warning.textContent=state.bookingsWarning||'';warning.hidden=!state.bookingsWarning;
    $('cl-booking-count').textContent=String(rows.length);
    const unknown=range.valid&&!range.all?bookings.filter(b=>!isoDay(b.arrival)).length:0;
    $('cl-booking-visible').textContent=rows.length+' of '+bookings.length+' bookings'+(unknown?' · '+unknown+' without arrival date (see All dates)':'');
    const size=Number($('cl-booking-page-size').value)||25,pages=Math.max(1,Math.ceil(rows.length/size));
    bookingPage=Math.max(1,Math.min(bookingPage,pages));
    const offset=(bookingPage-1)*size;
    $('cl-booking-pagination').hidden=!range.valid;
    $('cl-booking-page-info').textContent=rows.length?'Showing '+(offset+1)+'–'+Math.min(offset+size,rows.length)+' of '+rows.length:'Showing 0 bookings';
    $('cl-booking-page-number').textContent=rows.length?bookingPage+' / '+pages:'0 / 0';
    $('cl-booking-prev').disabled=bookingPage<=1;
    $('cl-booking-next').disabled=bookingPage>=pages;
    if(!rows.length)empty(body,8,!range.valid?'Choose a valid arrival date range.':state.bookingsWarning?'No matching bookings in the available records.':'No bookings match the selected filters.');
    rows.slice(offset,offset+size).forEach((b,index)=>{
      const tr=el('tr'),status=bookingStatus(b.status);
      cell(tr,String(offset+index+1),'cl-serial');
      const refcell=cell(tr,b.regId||'—','cl-reference');
      if(b.invoiceId)refcell.append(el('small','CI-'+b.invoiceId));
      const guest=cell(tr,b.guest||'—');
      guest.append(el('small',status[0],'cl-status cl-'+status[1]));
      cell(tr,stay(b),'cl-stay');cell(tr,amount(b.total),'num');cell(tr,amount(b.guestPaid),'num');
      const balance=cell(tr,amount(b.guestBalance),'num '+(b.guestBalance>0.005?'cl-due':'cl-settled'));
      if(b.needsReview)balance.append(el('small','Review required'));
      const action=cell(tr,'','cl-action-cell');
      if(b.invoiceUrl)action.append(invoiceLink('View',b));
      if(root.dataset.canPay==='true'&&!b.needsReview&&b.payable!==false&&b.guestBalance!=null&&Number(b.guestBalance)>0.005){
        const pay=el('button','Pay Now','cl-button cl-small');pay.type='button';
        pay.onclick=()=>openPayment(b,pay);action.append(pay);
      }
      body.append(tr);
    });
  }
  function bookingFiltersChanged(){bookingPage=1;renderBookings();}
  function applyBookingPreset(){
    const key=$('cl-booking-range').value,from=$('cl-booking-from'),to=$('cl-booking-to');
    from.disabled=to.disabled=key==='all';
    if(key==='all')from.value=to.value='';
    else if(key!=='custom'||(!from.value&&!to.value)) [from.value,to.value]=presetDates(key);
    bookingFiltersChanged();
  }
  async function openPayment(b,button){
    if(!state||!window.RecordPayment?.open)return;
    const selected=state.company, seq=token;
    button.disabled=true;message('');
    try{
      const q=new URLSearchParams({expectedHotelId:root.dataset.hotel,companyId:selected,regId:b.regId});
      const r=await json(root.dataset.paymentContext+'?'+q);
      if(seq!==token||state?.company!==selected)return;
      const c=r.context,o=r.options;
      const online=new URLSearchParams({expectedHotelId:root.dataset.hotel,companyId:selected});
      await window.RecordPayment.open({...c,hotelId:root.dataset.hotel,userId:r.userId,currencySymbol:currency,currencyCode:o.currencyCode,
        showAutoPay:false,showManualPayment:o.manual,showOnlineCard:o.online,showPdqPayment:o.pdq,
        disableHoldManagement:true,chargeOnly:true,preferredMethod:!o.manual&&o.online?'online':'',
        urls:{recordPaymentUrl:root.dataset.manualUrl+'?'+online,payNowLinkUrl:root.dataset.onlineUrl+'?'+online},
        onCompleted:()=>{if(state?.company===selected) return load();}});
    }catch(e){if(seq===token)message(e.message,true);}
    finally{button.disabled=false;}
  }
  function renderStatement(){
    const body=$('cl-statement-rows');body.replaceChildren();if(!state)return;
    const term=$('cl-search').value.trim().toLowerCase();
    const filtered=state.statement.filter(o=>[ref(o.entry),o.entry.guest,o.entry.regId,o.entry.method,o.entry.reference,o.entry.description,entryDescription(o.entry)].join(' ').toLowerCase().includes(term));
    if(!term&&Number(state.opening)!==0){
      const tr=el('tr','','cl-opening-row');cell(tr,date(state.from));cell(tr,'—');
      cell(tr,'Balance brought forward');cell(tr,'—');cell(tr,money(0),'num');cell(tr,money(0),'num');cell(tr,balanceMoney(state.opening),'num');body.append(tr);
    }
    if(!filtered.length)empty(body,7,'No matching transactions in this period.');
    filtered.forEach(o=>{
      const r=o.entry,tr=el('tr');cell(tr,date(r.date));
      const td=cell(tr,ref(r));if(r.type!=='Invoice'&&r.invoiceId)td.append(el('small','CI-'+r.invoiceId));
      const detail=cell(tr,entryDescription(r));
      const details=[r.guest,r.regId?'Booking '+r.regId:''].filter(Boolean).join(' · ');
      if(details)detail.append(el('small',details,'cl-entry-details'));
      const method=cell(tr,r.method||'—');if(r.reference)method.append(el('small',r.reference));
      cell(tr,money(debit(r)),'num');cell(tr,money(credit(r)),'num');cell(tr,balanceMoney(o.balance),'num');body.append(tr);
    });
  }
  function printContent(node){
    // Put the document directly under body, outside the PMS shell. Any
    // previous print node is removed before another print is requested.
    document.querySelectorAll('.cl-print-only').forEach(x=>x.remove());
    const holder=el('div','','cl-print-only');
    holder.append(node);document.body.append(holder);
    document.body.classList.add('cl-printing');
    const cleanup=()=>{
      holder.remove();
      if(!document.querySelector('.cl-print-only'))document.body.classList.remove('cl-printing');
      window.removeEventListener('afterprint',cleanup);
    };
    window.addEventListener('afterprint',cleanup,{once:true});
    try{window.print();}catch(e){cleanup();throw e;}
  }
  function buildPrintStatement(){
    const page=el('section','','cl-print-statement');
    const header=el('header','','cl-print-header');
    const hotel=el('div','','cl-print-hotel');
    hotel.append(el('span',payable?'Hotel':'Issued by','cl-print-label'),el('div',root.dataset.hotelname||'Hotel','cl-print-hotelname'));
    const title=el('div','','cl-print-heading');
    title.append(el('h1','Company Statement'),el('p',accountLabel));
    header.append(hotel,title);page.append(header);

    const meta=el('div','','cl-print-meta');
    const recipient=el('div','','cl-print-recipient');
    const selected=$('cl-company').selectedOptions[0];
    recipient.append(el('span',payable?'Company account':'Statement for','cl-print-label'),el('h2',selected?.textContent||'Company'));
    const period=el('div','','cl-print-period');
    period.append(el('span','Statement period','cl-print-label'),el('div',date(state.from)+' – '+date(state.to)));
    meta.append(recipient,period);page.append(meta);

    // Preserve a reconciliation warning in the copy sent to a customer.
    if(state.reconciliationWarning)page.append(el('p',state.reconciliationWarning,'cl-print-warning'));

    const transactions=el('div','','cl-print-transactions');
    transactions.append(el('h2','Account transactions'));
    // Print the entire selected statement, not merely the on-screen search results.
    const table=el('table','','cl-print-table'),head=el('thead'),row=el('tr'),tbody=el('tbody');
    ['Date','Reference','Description','Debit','Credit','Balance'].forEach((t,i)=>row.append(el('th',t,i>=3?'cl-print-num':'')));
    head.append(row);table.append(head,tbody);
    if(Number(state.opening)!==0){
      const tr=el('tr');cell(tr,date(state.from));cell(tr,'—');cell(tr,'Balance brought forward');cell(tr,money(0),'cl-print-num');cell(tr,money(0),'cl-print-num');cell(tr,balanceMoney(state.opening),'cl-print-num');tbody.append(tr);
    }
    state.statement.forEach(o=>{
      const r=o.entry,tr=el('tr');
      cell(tr,date(r.date),'cl-print-date');
      const reference=cell(tr,ref(r),'cl-print-reference');
      if(r.type!=='Invoice'&&r.invoiceId)reference.append(el('small','CI-'+r.invoiceId));
      const description=cell(tr,entryDescription(r,true),'cl-print-description');
      if(r.guest)description.append(el('small',r.guest));
      const detail=[r.regId?'Booking '+r.regId:'',r.method,r.reference?'Ref: '+r.reference:''].filter(Boolean).join(' · ');
      if(detail)description.append(el('small',detail));
      cell(tr,money(debit(r)),'cl-print-num');
      cell(tr,money(credit(r)),'cl-print-num');
      cell(tr,balanceMoney(o.balance),'cl-print-num cl-print-running-balance');
      tbody.append(tr);
    });
    if(!state.statement.length){
      const tr=el('tr'),td=cell(tr,'No transactions in this period.','cl-print-empty');
      td.colSpan=6;tbody.append(tr);
    }
    // Intentionally in tbody: totals appear once, on the last page.
    const totals=el('tr','','cl-print-totals');
    const label=cell(totals,'Period totals / closing balance');label.colSpan=3;
    cell(totals,money(debit(state)),'cl-print-num');
    cell(totals,money(credit(state)),'cl-print-num');
    cell(totals,balanceMoney(state.closing),'cl-print-num');
    tbody.append(totals);
    transactions.append(table);page.append(transactions);
    const footer=el('footer','','cl-print-footer');
    footer.append(el('span','Generated by ORA PMS'),el('span',state.statement.length+' transaction'+(state.statement.length===1?'':'s')));
    page.append(footer);
    return page;
  }
  function buildPrintBookings(){
    const page=el('section','','cl-print-statement'),header=el('header','','cl-print-header'),hotel=el('div','','cl-print-hotel'),heading=el('div','','cl-print-heading');
    hotel.append(el('span','Issued by','cl-print-label'),el('div',root.dataset.hotelname||'Hotel','cl-print-hotelname'));
    heading.append(el('h1','Company Bookings'),el('p','Reservation register'));header.append(hotel,heading);page.append(header);
    const meta=el('div','','cl-print-meta'),company=el('div','','cl-print-recipient'),filter=el('div','','cl-print-period');
    company.append(el('span','Company','cl-print-label'),el('h2',$('cl-company').selectedOptions[0]?.textContent||'Company'));
    filter.append(el('span','Arrival dates','cl-print-label'),el('div',rangeLabel()),el('div',$('cl-booking-filter').selectedOptions[0]?.textContent||'All bookings'));
    if($('cl-booking-search').value.trim())filter.append(el('div','Search: '+$('cl-booking-search').value.trim()));meta.append(company,filter);page.append(meta);
    if(state.bookingsWarning)page.append(el('p',state.bookingsWarning,'cl-print-warning'));
    const table=el('table','','cl-print-table cl-print-bookings-table'),head=el('thead'),hr=el('tr'),body=el('tbody');
    ['Sr #','Reservation #','Guest name','Stay dates','Total','Paid','Balance'].forEach((x,i)=>hr.append(el('th',x,i>=4?'cl-print-num':'')));head.append(hr);table.append(head,body);
    const rows=filteredBookings();
    rows.forEach((b,i)=>{
      const tr=el('tr');cell(tr,String(i+1));const reg=cell(tr,b.regId||'—');if(b.invoiceId)reg.append(el('small','CI-'+b.invoiceId));
      const guest=cell(tr,b.guest||'—');guest.append(el('small',bookingStatus(b.status)[0]));
      cell(tr,stay(b));cell(tr,amount(b.total),'cl-print-num');cell(tr,amount(b.guestPaid),'cl-print-num');
      const balance=cell(tr,amount(b.guestBalance),'cl-print-num');if(b.needsReview)balance.append(el('small','Review required'));body.append(tr);
    });
    if(!rows.length)empty(body,7,'No matching company bookings.');
    page.append(table);const footer=el('footer','','cl-print-footer');footer.append(el('span','Generated by ORA PMS'),el('span',rows.length+' bookings'));page.append(footer);
    return page;
  }
  let activeTab='statement';
  $('cl-print').onclick=()=>{if(state&&!$('cl-print').disabled)printContent(activeTab==='bookings'?buildPrintBookings():buildPrintStatement());};
  function tab(which){
    activeTab=which;
    for(const key of ['statement','bookings']){$('cl-'+key).hidden=key!==which;$('cl-'+key+'-tab').setAttribute('aria-selected',String(key===which));}
    $('cl-print-label').textContent=which==='bookings'?'Print bookings':'Print statement';updatePrint();
  }
  $('cl-bookings-tab').onclick=()=>tab('bookings');$('cl-statement-tab').onclick=()=>tab('statement');
  $('cl-booking-search').oninput=bookingFiltersChanged;$('cl-booking-filter').onchange=bookingFiltersChanged;
  $('cl-booking-range').onchange=applyBookingPreset;
  ['cl-booking-from','cl-booking-to'].forEach(id=>$(id).onchange=()=>{$('cl-booking-range').value='custom';bookingFiltersChanged();});
  $('cl-booking-page-size').onchange=bookingFiltersChanged;
  $('cl-booking-prev').onclick=()=>{bookingPage--;renderBookings();};
  $('cl-booking-next').onclick=()=>{bookingPage++;renderBookings();};
  $('cl-search').oninput=renderStatement;
  const search=$('cl-company-search'),select=$('cl-company');
  if(search){
    const all=[...select.options].map(o=>({value:o.value,label:o.textContent}));
    search.oninput=()=>{
      const selected=select.value,term=search.value.trim().toLowerCase();
      const matches=all.filter(o=>o.value===selected||o.label.toLowerCase().includes(term));
      select.replaceChildren(...matches.map(o=>{const x=el('option',o.label);x.value=o.value;return x;}));
      if(term&&!all.some(o=>o.label.toLowerCase().includes(term))){const no=el('option','No matching companies');no.disabled=true;no.value='';select.append(no);}
      select.value=selected;
    };
    search.onkeydown=e=>{
      if(e.key!=='Enter')return;e.preventDefault();
      const term=search.value.trim().toLowerCase(),matches=all.filter(o=>o.label.toLowerCase().includes(term));
      if(term&&matches.length===1&&select.value!==matches[0].value){select.value=matches[0].value;bookingPage=1;load();}
      else select.focus();
    };
  }
  tab('statement');
  $('cl-company').onchange=()=>{bookingPage=1;load();};
  ['cl-from','cl-to'].forEach(id=>$(id).onchange=()=>load());
  $('cl-refresh').onclick=()=>load();
  load();
})();
