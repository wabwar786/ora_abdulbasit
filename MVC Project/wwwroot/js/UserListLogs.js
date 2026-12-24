/* User Logs page (SuperUser only) - search over the rows the server rendered. */
(function () {
    "use strict";

    var body = document.getElementById("userListLogsBody");
    var search = document.getElementById("userListLogsSearch");
    if (!body || !search) { return; }

    var noHits = document.getElementById("userListLogsNoHits");
    var rows = Array.prototype.slice.call(body.querySelectorAll("tr"));

    function apply() {
        var term = search.value.trim().toLowerCase();
        var shown = 0;
        rows.forEach(function (tr) {
            var ok = !term || tr.textContent.toLowerCase().indexOf(term) !== -1;
            tr.style.display = ok ? "" : "none";
            if (ok) { shown++; }
        });
        if (noHits) { noHits.classList.toggle("userlist-is-on", shown === 0); }
    }

    var timer = 0;
    search.addEventListener("input", function () {
        window.clearTimeout(timer);
        timer = window.setTimeout(apply, 120);
    });
})();
