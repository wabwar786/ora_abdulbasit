// Keep the reservation/check-in form mounted while creating a company in a separate window.
(() => {
    'use strict';
    let current = null;
    const key = value => String(value ?? '').trim().toLowerCase();
    function open({hotelId, select, onError=()=>{}, canSelect=()=>true}) {
        hotelId=String(hotelId ?? '').trim();
        if(!hotelId || !select) { onError('Company accounts could not be opened for this hotel.'); return; }
        if(select.value==='__add_new__') select.value=select.dataset.previousCompany || '';
        if(current?.popup && !current.popup.closed) {
            try { current.popup.close(); } catch { /* open a fresh picker */ }
        }
        const url=new URL('/CompanyAccounts',window.location.origin);
        url.searchParams.set('picker','1');
        url.searchParams.set('expectedHotelId',hotelId);
        const popup=window.open(url.href,'_blank','popup,width=1100,height=850,resizable=yes,scrollbars=yes');
        if(!popup){ onError('Allow pop-ups to open Company Accounts. Your current form has not been changed.'); return; }
        current={popup,hotelId,select,onError,canSelect,seq:0};
        popup.focus();
    }
    window.addEventListener('message',async event=>{
        const request=current, msg=event.data;
        if(!request || event.origin!==window.location.origin || event.source!==request.popup ||
            msg?.type!=='ora-company-saved' || String(msg.hotelId)!==request.hotelId) return;
        const sequence=++request.seq;
        try {
            const response=await fetch('/CompanyAccounts/Lookup?expectedHotelId='+encodeURIComponent(request.hotelId),
                {credentials:'same-origin',cache:'no-store',headers:{Accept:'application/json'}});
            if(!response.ok) throw new Error('Could not refresh companies. Check your hotel or permissions and try again.');
            const data=await response.json();
            if(!data.success || !Array.isArray(data.companies)) throw new Error('Could not refresh the company list.');
            if(current!==request || sequence!==request.seq || !request.select.isConnected) return;
            const select=request.select, selected=select.value;
            const placeholder=[...select.options].find(o=>!o.value);
            const add=[...select.options].find(o=>o.value==='__add_new__');
            const active=new Map();
            for(const company of data.companies){
                const name=String(company.company||'').trim();
                if(name && !active.has(key(name))) active.set(key(name),company);
            }
            const options=[placeholder||new Option('--Select--','')];
            for(const c of active.values()) options.push(new Option(c.company,c.company));
            if(add) options.push(add);
            select.replaceChildren(...options);
            const saved=msg.selectNew && request.canSelect()
                ? [...active.values()].find(c=>String(c.id)===String(msg.companyId)) : null;
            select.value=saved?.company || active.get(key(selected))?.company || '';
            select.dataset.previousCompany=select.value;
            // Preserve an existing inactive association in Check-In when the dropdown
            // was already blank; its retained-company state lives in the check-in script.
            if(select.value!==selected || saved) select.dispatchEvent(new Event('change',{bubbles:true}));
        } catch(error) { if(current===request && sequence===request.seq) request.onError(error.message||'Unable to refresh companies.'); }
    });
    window.CompanyAccountPicker={open};
})();
