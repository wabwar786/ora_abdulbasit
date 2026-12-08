(() => {
    "use strict";
    const page = document.getElementById("availabilityPage");
    const grid = document.getElementById("inventoryGridHost");
    const info = document.getElementById("inventoryYieldInfo");
    const legend = document.getElementById("inventoryYieldLegend");
    const body = document.getElementById("inventoryYieldLegendBody");
    const tooltip = document.getElementById("inventoryYieldTooltip");
    if (!page || !grid || !info || !legend || !body || !tooltip) return;
    // Fixed overlays avoid clipping inside the scrolling rate grid and do not affect row height.
    // Move to body to avoid clipping/positioning by transformed layout ancestors.
    document.body.append(legend, tooltip);
    // The existing availability variables are defined on the page; copy the legend swatch colours.
    const pageStyle = getComputedStyle(page);
    for (const name of ["--inv-block", "--inv-yield"]) {
        const value = pageStyle.getPropertyValue(name).trim();
        if (value) legend.style.setProperty(name, value);
    }
    let pinned = false, closeTimer = 0, selectedRule = "", activeCell = null;
    const validColour = value => /^#[0-9a-f]{6}$/i.test(value || "") ? value : "#D28B24";
    const node = (tag, cls, text) => {
        const n = document.createElement(tag);
        if (cls) n.className = cls;
        if (text != null) n.textContent = text;
        return n;
    };
    function position(panel, anchor, alignRight) {
        const r = anchor.getBoundingClientRect();
        const gap = 6, edge = 8;
        const width = panel.offsetWidth, height = panel.offsetHeight;
        let left = alignRight ? r.right - width : r.left + (r.width - width) / 2;
        left = Math.max(edge, Math.min(left, innerWidth - width - edge));
        let top = r.bottom + gap;
        if (top + height > innerHeight - edge && r.top - gap - height >= edge) top = r.top - gap - height;
        top = Math.max(edge, Math.min(top, innerHeight - height - edge));
        panel.style.left = left + "px"; panel.style.top = top + "px";
    }
    function markRule() {
        grid.querySelectorAll(".inv-yield-highlight").forEach(cell => cell.classList.remove("inv-yield-highlight"));
        if (selectedRule) grid.querySelectorAll("[data-applied-yield-id]").forEach(cell => {
            if (cell.dataset.appliedYieldId === selectedRule) cell.classList.add("inv-yield-highlight");
        });
        body.querySelectorAll("[data-legend-rule]").forEach(button => button.setAttribute("aria-pressed", String(button.dataset.legendRule === selectedRule)));
    }
    function renderLegend() {
        const template = grid.querySelector("#inventoryYieldLegendData");
        body.replaceChildren();
        if (template?.content) body.append(template.content.cloneNode(true));
        else body.append(node("p", "inv-yield-empty", "Rate colour details unavailable."));
        if (selectedRule && !Array.from(body.querySelectorAll("[data-legend-rule]")).some(b => b.dataset.legendRule === selectedRule)) selectedRule = "";
        markRule();
    }
    function showLegend() {
        clearTimeout(closeTimer); hideTooltip();
        if (legend.hidden) renderLegend();
        legend.hidden = false; info.setAttribute("aria-expanded", "true");
        position(legend, info, true);
    }
    function hideLegend() {
        clearTimeout(closeTimer); pinned = false;
        legend.hidden = true; info.setAttribute("aria-expanded", "false");
    }
    function leaveLegend() { clearTimeout(closeTimer); if (!pinned) closeTimer = setTimeout(hideLegend, 180); }
    info.addEventListener("mouseenter", showLegend);
    info.addEventListener("mouseleave", leaveLegend);
    info.addEventListener("click", () => { if (pinned && !legend.hidden) hideLegend(); else { pinned = true; showLegend(); } });
    legend.addEventListener("mouseenter", () => clearTimeout(closeTimer));
    legend.addEventListener("mouseleave", leaveLegend);
    document.getElementById("inventoryYieldLegendClose")?.addEventListener("click", hideLegend);
    body.addEventListener("click", event => {
        const button = event.target.closest("[data-legend-rule]");
        if (!button) return;
        selectedRule = selectedRule === button.dataset.legendRule ? "" : button.dataset.legendRule;
        markRule();
    });
    document.addEventListener("pointerdown", event => {
        if (!legend.hidden && !legend.contains(event.target) && !info.contains(event.target)) hideLegend();
        hideTooltip();
    });
    document.addEventListener("keydown", event => { if (event.key === "Escape") { hideLegend(); hideTooltip(); } });
    function hideTooltip() { tooltip.hidden = true; activeCell = null; }
    // baserate is the original pre-Yield baseline, not the input to the
    // latest rule. Compute the actual net change from the stored selling rate.
    function totalYieldAdjustment(baseValue, sellingValue, currency) {
        const cents = value => {
            if (value == null || String(value).trim() === "") return null;
            const number = Number(value);
            if (!Number.isFinite(number) || number < 0) return null;
            const result = Math.round(number * 100);
            return Number.isSafeInteger(result) ? result : null;
        };
        const base = cents(baseValue), selling = cents(sellingValue);
        if (base == null || base <= 0 || selling == null) return "Unavailable";
        const difference = selling - base;
        const sign = difference > 0 ? "+" : difference < 0 ? "-" : "";
        const amount = sign + (Math.abs(difference) / 100).toFixed(2);
        return [currency, amount].filter(Boolean).join(" ");
    }
    function showTooltip(cell) {
        if (!legend.hidden || cell.classList.contains("rate-dirty-cell") || cell.classList.contains("state-negative")) return;
        const d = cell.dataset;
        const money = value => value == null || value === "" ? "Unavailable" : [d.yieldCurrency, value].filter(Boolean).join(" ");
        const title = node("div", "inv-yield-tooltip-title");
        const swatch = node("span", "inv-yield-swatch"); swatch.style.backgroundColor = validColour(d.yieldColour);
        title.append(swatch, node("span", "", d.yieldName || "Applied yield rule"));
        tooltip.replaceChildren(title, node("div", "inv-yield-tooltip-trigger", d.yieldTrigger || "Trigger unavailable"));
        if (d.effectiveStopSell === "1") tooltip.append(node("div", "inv-yield-tooltip-blocked", "Stop Sell / Booking Cutoff"));
        function line(label, value) {
            const row = node("div", "inv-yield-tooltip-line");
            row.append(node("span", "", label), node("strong", "", value)); tooltip.append(row);
        }
        line("Original rate", money(d.yieldBase));
        line("Total Yield Adjustment", totalYieldAdjustment(d.yieldBase, d.yieldSelling, d.yieldCurrency));
        line("Selling rate", money(d.yieldSelling));
        activeCell = cell; tooltip.hidden = false; position(tooltip, cell, false);
    }
    grid.addEventListener("pointerover", event => {
        if (event.pointerType === "touch") return;
        const cell = event.target.closest(".rate-value-cell.has-applied-yield");
        if (!cell || !grid.contains(cell)) return;
        if (event.target.closest(".rate-history-button")) { hideTooltip(); return; }
        if (cell === activeCell) return;
        showTooltip(cell);
    });
    grid.addEventListener("pointerout", event => {
        if (activeCell && (!event.relatedTarget || !activeCell.contains(event.relatedTarget))) hideTooltip();
    });
    grid.addEventListener("input", hideTooltip, true);
    document.addEventListener("scroll", () => { hideTooltip(); if (!legend.hidden) position(legend, info, true); }, true);
    window.addEventListener("resize", () => { hideTooltip(); if (!legend.hidden) position(legend, info, true); });
    // The existing AJAX date/category refresh replaces only the grid host.
    // Read the fresh partial's metadata after replacement, not stale client data.
    new MutationObserver(() => { hideTooltip(); renderLegend(); if (!legend.hidden) position(legend, info, true); }).observe(grid, { childList:true });
    renderLegend();
})();
