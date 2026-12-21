(() => {
    "use strict";
    const root = document.getElementById("ca-page");
    if (!root) return;
    const get = id => document.getElementById(id);
    const form = get("ca-form"), dialog = get("ca-dialog");
    const token = form.querySelector('input[name="__RequestVerificationToken"]');
    let rows = JSON.parse(get("ca-initial-data").textContent || "[]");
    let filter = "all", page = 1, pageSize = 10, ascending = true;
    let canSave = root.dataset.canSave === "true";
    let busy = false, editorBusy = false, dirty = false, highlight = "", toastTimer;
    let pending = null;
    let needsRefresh = false;

    function node(tag, className, value) {
        const element = document.createElement(tag);
        if (className) element.className = className;
        if (value !== undefined && value !== null) element.textContent = String(value);
        return element;
    }
    function icon(name) {
        const i = node("i", name);
        i.setAttribute("aria-hidden", "true");
        return i;
    }
    function normalize(value) {
        return String(value ?? "").trim().toLocaleLowerCase();
    }
    const companyMatches = row => {
        const q = normalize(get("ca-search").value);
        return (filter === "all" || (filter === "active" ? row.isActive : !row.isActive)) &&
            (!q || [row.company, row.contactPerson, row.email, row.phoneNo, row.username, row.country]
                .some(value => normalize(value).includes(q)));
    };
    function filteredRows() {
        const collator = new Intl.Collator(undefined, { sensitivity: "base", numeric: true });
        return rows.filter(companyMatches).sort((a, b) =>
            (ascending ? 1 : -1) * collator.compare(a.company, b.company) ||
            String(a.id).localeCompare(String(b.id)));
    }
    function stateBadge(text, color, symbol) {
        const b = node("span", "ca-state " + color);
        if (symbol) b.append(icon(symbol));
        b.append(document.createTextNode(text));
        return b;
    }
    function renderRow(row) {
        const tr = node("tr", String(row.id) === highlight ? "ca-highlight" : "");
        tr.dataset.companyId = String(row.id);
        tr.dataset.inactive = String(!row.isActive);
        const companyTd = node("td");
        const companyCell = node("div", "ca-company-cell");
        const companyIcon = node("div", "ca-company-icon");
        companyIcon.append(icon("fa-regular fa-building"));
        const companyInfo = node("div", "ca-company-info");
        companyInfo.append(node("div", "ca-company-name", row.company));
        if (row.email || row.country) companyInfo.append(node("div", "ca-line2", row.email || row.country));
        companyCell.append(companyIcon, companyInfo);
        companyTd.append(companyCell);
        const contactTd = node("td");
        contactTd.append(node("div", row.contactPerson ? "ca-contact-name" : "ca-dash", row.contactPerson || "—"));
        if (row.phoneNo) contactTd.append(node("div", "ca-line2", row.phoneNo));
        const creditTd = node("td");
        if (row.allowCredit && !row.isActive) {
            const paused = stateBadge("Paused", "ca-state-amber", "fa-solid fa-pause");
            paused.title = "Credit is configured, but this company is inactive.";
            creditTd.append(paused);
        } else {
            creditTd.append(row.allowCredit
                ? stateBadge("Enabled", "ca-state-green", "fa-solid fa-check")
                : stateBadge("No credit", "ca-state-muted"));
        }
        const loginTd = node("td");
        loginTd.append(row.hasLogin ? stateBadge("Created", "ca-state-blue", "fa-regular fa-user")
            : stateBadge("No login", "ca-state-muted"));
        const statusTd = node("td");
        const status = node("button", "ca-status");
        status.type = "button";
        status.dataset.action = "status";
        status.dataset.id = String(row.id);
        status.setAttribute("role", "switch");
        status.setAttribute("aria-checked", String(row.isActive));
        status.setAttribute("aria-label", row.company + " active status");
        status.title = row.isActive ? "Set company inactive" : "Set company active";
        status.disabled = busy || !canSave || needsRefresh;
        const track = node("span", "ca-switch");
        track.setAttribute("aria-hidden", "true");
        status.append(track, node("span", "", row.isActive ? "Active" : "Inactive"));
        if (pending?.action === "status" && pending.id === String(row.id)) {
            status.setAttribute("aria-busy", "true");
            status.append(icon("fa-solid fa-spinner ca-spin"));
        }
        statusTd.append(status);
        const actionTd = node("td");
        const edit = node("button", "ca-btn ca-edit");
        edit.type = "button";
        edit.dataset.action = "edit";
        edit.dataset.id = String(row.id);
        edit.setAttribute("aria-label", "Edit " + row.company);
        edit.disabled = busy || !canSave || needsRefresh;
        const opening = pending?.action === "edit" && pending.id === String(row.id);
        edit.append(icon(opening ? "fa-solid fa-spinner ca-spin" : "fa-solid fa-pen"),
            document.createTextNode(opening ? "Opening" : "Edit"));
        if (opening) edit.setAttribute("aria-busy", "true");
        actionTd.append(edit);
        tr.append(companyTd, contactTd, creditTd, loginTd, statusTd, actionTd);
        return tr;
    }
    function render() {
        const active = rows.filter(row => row.isActive).length;
        get("ca-total").textContent = rows.length;
        get("ca-all-count").textContent = rows.length;
        get("ca-active-count").textContent = active;
        get("ca-inactive-count").textContent = rows.length - active;
        root.querySelectorAll("[data-status-filter]").forEach(button => {
            button.setAttribute("aria-pressed", String(button.dataset.statusFilter === filter));
        });
        const list = filteredRows();
        const pages = Math.max(1, Math.ceil(list.length / pageSize));
        page = Math.min(Math.max(1, page), pages);
        const start = (page - 1) * pageSize, end = Math.min(start + pageSize, list.length);
        const body = get("ca-rows");
        body.replaceChildren();
        if (list.length) {
            for (const row of list.slice(start, end)) body.append(renderRow(row));
        } else {
            const tr = node("tr"), td = node("td", "ca-empty");
            td.colSpan = 6;
            td.append(icon("fa-regular fa-folder-open"),
                node("div", "ca-empty-title", rows.length ? "No matching companies" : "No registered companies"),
                node("div", "", rows.length ? "Try a different search or status filter." : "Use Add company to create your first company."));
            tr.append(td); body.append(tr);
        }
        get("ca-range").textContent = list.length
            ? "Showing " + (start + 1) + "–" + end + " of " + list.length + (list.length === 1 ? " company" : " companies")
            : "0 companies";
        get("ca-page-number").textContent = page + " / " + pages;
        get("ca-prev").disabled = page <= 1;
        get("ca-next").disabled = page >= pages;
        get("ca-add").disabled = busy || !canSave || needsRefresh;
        get("ca-refresh").disabled = busy;
    }
    function upsert(row) {
        const index = rows.findIndex(item => String(item.id) === String(row.id));
        if (index === -1) rows.push(row); else rows[index] = row;
    }
    function highlightRow(row, revealNew) {
        highlight = String(row.id);
        if (revealNew && !companyMatches(row)) {
            filter = "all"; get("ca-search").value = "";
        }
        const position = filteredRows().findIndex(item => String(item.id) === highlight);
        if (position >= 0 && revealNew) page = Math.floor(position / pageSize) + 1;
        render();
    }
    function toast(message, error = false) {
        clearTimeout(toastTimer);
        const box = get("ca-toast"), i = get("ca-toast-icon");
        box.classList.toggle("ca-toast-error", error);
        i.className = error ? "fa-solid fa-circle-exclamation" : "fa-solid fa-circle-check";
        get("ca-toast-text").textContent = message;
        box.hidden = false;
        toastTimer = setTimeout(() => { box.hidden = true; }, error ? 10000 : 4200);
    }
    function formError(message = "") {
        const box = get("ca-form-error");
        box.textContent = message;
        box.hidden = !message;
        if (message) box.scrollIntoView({block:"nearest", behavior:"smooth"});
    }
    function lock(value) {
        busy = value;
        render();
    }
    function lockEditor(value) {
        editorBusy = value;
        get("ca-save").disabled = value;
        get("ca-close").disabled = value;
        get("ca-save").querySelector("span").textContent = value ? "Saving…" : "Save company";
        const i = get("ca-save").querySelector("i");
        i.className = value ? "fa-solid fa-spinner ca-spin" : "fa-regular fa-floppy-disk";
        // FormData must be captured before fields are disabled.
        if (value) {
            form.querySelectorAll('input:not([type="hidden"]), select').forEach(input => {
                input.dataset.caWasDisabled = String(input.disabled);
                input.disabled = true;
            });
        } else {
            form.querySelectorAll("[data-ca-was-disabled]").forEach(input => {
                input.disabled = input.dataset.caWasDisabled === "true";
                delete input.dataset.caWasDisabled;
            });
        }
    }
    function endpoint(base, params) {
        const url = new URL(base, window.location.href);
        url.searchParams.set("expectedHotelId", root.dataset.hotelId);
        if (params) for (const [key, value] of Object.entries(params)) url.searchParams.set(key, String(value));
        return url.toString();
    }
    async function request(url, options = {}) {
        let res;
        try {
            res = await fetch(url, { credentials: "same-origin", cache: "no-store",
                ...options, headers: { "Accept": "application/json", "X-Requested-With": "XMLHttpRequest", ...(options.headers || {}) } });
        } catch {
            const err = new Error("Connection interrupted. Refresh the company list before retrying.");
            err.uncertain = true;
            throw err;
        }
        const type = res.headers.get("content-type") || "";
        if (res.redirected || !type.includes("application/json")) {
            const err = new Error(res.status === 403 ? "You do not have permission to manage companies." :
                "The session or request has expired. Reopen Company Accounts and try again.");
            err.uncertain = res.status >= 500 || res.ok;
            err.reopen = true;
            throw err;
        }
        let data;
        try { data = await res.json(); }
        catch {
            const err = new Error("Could not read the response. Refresh the list before retrying.");
            err.uncertain = true; throw err;
        }
        if (!res.ok || data.success !== true) {
            const err = new Error(data.message || "The request could not be completed.");
            err.uncertain = res.status >= 500;
            err.reopen = res.status === 409 || res.status === 403;
            throw err;
        }
        return data;
    }
    function post(url, body) {
        return request(url, {method:"POST",body});
    }
    function emptyPassword() {
        get("Input_Password").value = "";
        get("Input_ConfirmPassword").value = "";
        get("Input_ConfirmPassword").setCustomValidity("");
        get("ca-password-message").textContent = "";
    }
    function comparePasswords() {
        const enabled = get("Input_CreateLogin").checked && !get("Input_CreateLogin").disabled;
        const p = get("Input_Password"), c = get("Input_ConfirmPassword");
        const mismatch = enabled && c.value.length > 0 && p.value !== c.value;
        c.setCustomValidity(mismatch ? "Passwords do not match." : "");
        get("ca-password-message").textContent = mismatch ? "Passwords do not match." : "";
    }
    function loginFields() {
        const enabled = get("Input_CreateLogin").checked && !get("Input_CreateLogin").disabled;
        get("ca-login-fields").hidden = !enabled;
        get("ca-login-fields").querySelectorAll("input").forEach(input => {
            input.disabled = !enabled; input.required = enabled;
        });
        if (!enabled) emptyPassword();
        comparePasswords();
    }
    function notifyPicker(saved,selectNew) {
        const picker = new URLSearchParams(window.location.search);
        if (picker.get("picker") === "1" && picker.get("expectedHotelId") === String(root.dataset.hotelId) && window.opener) {
            window.opener.postMessage({type:"ora-company-saved",hotelId:String(root.dataset.hotelId),companyId:String(saved.id),selectNew},window.location.origin);
        }
    }
    let editorActive = true;
    function populate(row) {
        form.reset(); emptyPassword(); formError();
        get("Input_Id").value = row ? String(row.id) : "";
        const fieldMap = { Company:"company", ContactPerson:"contactPerson", Email:"email",
            PhoneNo:"phoneNo", Address:"address", Country:"country", RegistrationNo:"registrationNo", VatNo:"vatNo", ContractStartDate:"contractStartDate", ContractEndDate:"contractEndDate" };
        Object.entries(fieldMap).forEach(([field,key]) => { get("Input_" + field).value = row?.[key] || ""; });
        get("Input_TaxIncludedInRate").value = row?.taxIncludedInRate == null ? "" : String(row.taxIncludedInRate);
        get("Input_Company").readOnly = !!row;
        editorActive = row ? row.isActive : true;
        get("Input_AllowCredit").checked = row ? row.allowCredit : false;
        const linked = !!row?.hasLogin;
        get("Input_CreateLogin").disabled = linked;
        get("Input_CreateLogin").checked = false;
        get("ca-optional-login").hidden = linked;
        get("ca-linked").hidden = !linked;
        get("ca-linked-name").textContent = linked ? row.fullName || "Company user" : "";
        get("ca-linked-username").textContent = linked ? row.username || "—" : "";
        get("ca-linked-email").textContent = linked ? row.loginEmail || "—" : "";
        get("ca-dialog-title").textContent = row ? "Edit company" : "New company";
        get("ca-save-note").textContent = "";
        get("ca-save").disabled = false;
        loginFields(); dirty = false;
    }
    function openEditor(row) {
        if (busy || editorBusy || !canSave || needsRefresh) return;
        populate(row);
        dialog.showModal();
        get("Input_" + (row ? "ContactPerson" : "Company")).focus();
    }
    function closeEditor(force = false) {
        if (editorBusy) return;
        if (!force && dirty && !window.confirm("Discard unsaved company changes?")) return;
        emptyPassword();
        form.reset();
        dirty = false;
        dialog.close();
    }
    async function editCompany(id) {
        if (busy || !canSave || needsRefresh) return;
        pending = {action:"edit",id:String(id)};
        lock(true);
        let row = null;
        try {
            const data = await request(endpoint(root.dataset.detailsUrl, {id}));
            row = data.company;
            upsert(row);
        } catch (error) { toast(error.message, true); }
        finally { pending = null; lock(false); }
        if (row) openEditor(row);
    }
    async function refreshCompanies() {
        if (busy || editorBusy) return;
        lock(true);
        const spinner = get("ca-refresh").querySelector("i");
        spinner.classList.add("ca-spin");
        try {
            const data = await request(endpoint(root.dataset.dataUrl));
            rows = data.companies;
            needsRefresh = false; canSave = true;
            root.dataset.canSave = "true";
            get("ca-setup-error")?.setAttribute("hidden", "");
            toast("Company list updated.");
        } catch (error) { toast(error.message, true); }
        finally { spinner.classList.remove("ca-spin"); lock(false); }
    }
    async function changeStatus(id) {
        if (busy || !canSave || needsRefresh) return;
        const row = rows.find(item => String(item.id) === String(id));
        if (!row) return;
        const target = !row.isActive;
        // Do not change the displayed flag until SQL confirms the new value.
        pending = {action:"status",id:String(id)};
        lock(true);
        const body = new FormData();
        body.append("__RequestVerificationToken", token.value);
        body.append("expectedHotelId", root.dataset.hotelId);
        body.append("id", String(id));
        body.append("isActive", String(target));
        try {
            const data = await post(root.dataset.statusUrl, body);
            upsert(data.company);
            highlight = String(data.company.id);
            toast(data.message);
            notifyPicker(data.company,false);
        } catch (error) {
            if (error.uncertain || error.reopen) needsRefresh = true;
            toast(error.message, true);
        } finally { pending = null; lock(false); }
        // Re-render replaces the clicked button; restore keyboard focus if it is still visible.
        const visibleRow = [...get("ca-rows").children].find(tr => tr.dataset.companyId === String(id));
        visibleRow?.querySelector('[data-action="status"]')?.focus();
    }
    form.addEventListener("submit", async event => {
        event.preventDefault();
        if (editorBusy || busy || !canSave || needsRefresh) return;
        comparePasswords();
        if (!form.checkValidity()) { form.reportValidity(); return; }
        if (get("Input_CreateLogin").checked && !editorActive) {
            formError("Activate the company before creating its login."); return;
        }
        const start = get("Input_ContractStartDate").value, end = get("Input_ContractEndDate").value;
        if (get("Input_AllowCredit").checked && (!start || !end)) {
            formError("Enter both contract dates before enabling credit."); return;
        }
        if (start && end && start > end) {
            formError("Contract end date cannot be before the start date."); return;
        }
        formError();
        const body = new FormData(form), isNew = !get("Input_Id").value;
        lock(true); lockEditor(true);
        let saved = null;
        try {
            const data = await post(form.action, body);
            saved = data.company;
            upsert(saved);
            toast(data.message);
        } catch (error) {
            if (error.uncertain || error.reopen) {
                needsRefresh = true;
                get("ca-save-note").textContent = "Close the form and refresh the list before retrying.";
            }
            formError(error.message);
        } finally {
            // Never retain credentials after a request completes; other typed details remain.
            emptyPassword();
            lockEditor(false); lock(false);
            get("ca-save").disabled = needsRefresh;
        }
        if (saved) {
            closeEditor(true);
            highlightRow(saved, isNew);
            notifyPicker(saved,isNew);
            get("ca-add").focus();
        }
    });
    get("ca-add").addEventListener("click", () => openEditor(null));
    get("ca-close").addEventListener("click", () => closeEditor());
    dialog.addEventListener("cancel", event => { event.preventDefault(); closeEditor(); });
    form.addEventListener("input", () => { if (dialog.open) dirty = true; });
    form.addEventListener("change", () => { if (dialog.open) dirty = true; });
    get("Input_CreateLogin").addEventListener("change", () => {
        loginFields();
        if (get("Input_CreateLogin").checked) requestAnimationFrame(() => {
            get("ca-login-fields").scrollIntoView({behavior:"smooth",block:"start"});
            get("Input_FullName").focus({preventScroll:true});
        });
    });
    get("Input_Password").addEventListener("input", comparePasswords);
    get("Input_ConfirmPassword").addEventListener("input", comparePasswords);
    get("ca-refresh").addEventListener("click", refreshCompanies);
    get("ca-toast-close").addEventListener("click", () => { get("ca-toast").hidden = true; });
    get("ca-search").addEventListener("input", () => { page = 1; highlight = ""; render(); });
    root.querySelectorAll("[data-status-filter]").forEach(button => button.addEventListener("click", () => {
        filter = button.dataset.statusFilter; page = 1; highlight = ""; render();
    }));
    get("ca-sort").addEventListener("click", () => {
        ascending = !ascending; page = 1;
        get("ca-sort").querySelector("i").className = ascending ? "fa-solid fa-arrow-down-a-z" : "fa-solid fa-arrow-up-z-a";
        get("ca-sort").closest("th").setAttribute("aria-sort", ascending ? "ascending" : "descending");
        render();
    });
    get("ca-sort").closest("th").setAttribute("aria-sort", "ascending");
    get("ca-page-size").addEventListener("change", () => { pageSize = Number(get("ca-page-size").value); page = 1; render(); });
    get("ca-prev").addEventListener("click", () => { page--; render(); });
    get("ca-next").addEventListener("click", () => { page++; render(); });
    get("ca-rows").addEventListener("click", event => {
        const button = event.target.closest("button[data-action]");
        if (!button || button.disabled) return;
        if (button.dataset.action === "edit") editCompany(button.dataset.id);
        if (button.dataset.action === "status") changeStatus(button.dataset.id);
    });
    render();
    if (root.dataset.initialId && canSave) editCompany(root.dataset.initialId);
    else if (canSave && new URLSearchParams(window.location.search).get("picker") === "1") openEditor(null);
})();
