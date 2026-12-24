/* =========================================================================
   HotelSignUp  -  /HotelSignUp
   Create your property account.

   Everything here is page behaviour. No library, no CDN, nothing downloaded.
   Every name lives inside this one closure, so nothing can collide with
   another module's script when the files sit side by side.

   The Web Forms page did all of this with postbacks: changing the country
   reloaded the page, ticking a tax box reloaded the page, and pressing Create
   Account reloaded the page. Here nothing reloads at all.
   ========================================================================= */
(function () {
    'use strict';

    var root = document.querySelector('.hsignup-root');
    if (!root) return;

    var form = document.getElementById('hsignupForm');
    if (!form) return;                      // the page is showing its error card

    var CITIES_URL = root.getAttribute('data-cities-url') || '/HotelSignUp/Cities';
    var CREATE_URL = root.getAttribute('data-create-url') || '/HotelSignUp/Create';
    var LOGIN_URL = root.getAttribute('data-login-url') || '/LoginHMS';
    var TOKEN = root.getAttribute('data-token') || '';

    var MAX_UPLOAD = 1048576;               // 1 MB, the same limit the server applies

    // ------------------------------------------------------------------
    // small helpers
    // ------------------------------------------------------------------

    function $(sel, scope) { return (scope || form).querySelector(sel); }
    function $$(sel, scope) { return Array.prototype.slice.call((scope || form).querySelectorAll(sel)); }

    function fieldOf(name) { return $('[data-for="' + name + '"]'); }

    function markBad(name, message) {
        var wrap = fieldOf(name);
        if (!wrap) return;
        wrap.classList.add('hsignup-is-bad');
        var slot = wrap.querySelector('[data-err]');
        if (slot) slot.textContent = message || '';
    }

    function clearBad(wrap) {
        if (!wrap) return;
        wrap.classList.remove('hsignup-is-bad');
        var slot = wrap.querySelector('[data-err]');
        if (slot) slot.textContent = '';
    }

    function clearAll() {
        $$('[data-for]').forEach(clearBad);
        var taxErr = $('[data-tax-err]');
        if (taxErr) { taxErr.textContent = ''; taxErr.style.display = 'none'; }
        hideAlert();
    }

    var alertBox = $('[data-alert]');
    var alertText = $('[data-alert-text]');

    function showAlert(message) {
        if (!alertBox) return;
        alertText.textContent = message;     // textContent, never innerHTML
        alertBox.hidden = false;
    }
    function hideAlert() { if (alertBox) alertBox.hidden = true; }

    /* Which step a field lives on, so a server message can take you there. */
    function stepOf(name) {
        var wrap = fieldOf(name);
        if (!wrap) return 0;
        var panel = wrap.closest('[data-step]');
        return panel ? +panel.getAttribute('data-step') : 0;
    }

    // ------------------------------------------------------------------
    // 1. the three steps, in one card
    // ------------------------------------------------------------------

    var COPY = {
        1: { head: 'Property details',
             sub: 'Step 1 of 3 — where the property is and how to reach it.',
             eye: 'Start your 7-day trial',
             h: 'Set up your property in three short steps.',
             p: 'Nothing is saved until the last step, so you can go back any time.' },
        2: { head: 'Account login',
             sub: 'Step 2 of 3 — what you will sign in with.',
             eye: 'Halfway there',
             h: 'Choose how you will sign in.',
             p: 'Use an email you check — it is how we reach you about the account.' },
        3: { head: 'Currency & tax',
             sub: 'Step 3 of 3 — how your rates and invoices are calculated.',
             eye: 'Almost there',
             h: 'One last step and your property is live.',
             p: 'You can change any of this later from Property Settings.' }
    };
    var IDLE = { 1: 'Name, address, contact', 2: 'Email, username, password', 3: 'Logo, currency, tax rates' };

    var step = 1;
    var panels = $$('[data-step]');
    var tracks = $$('[data-trk]');
    var body = $('.hsignup-steady');
    var backBtn = $('[data-back]');
    var nextBtn = $('[data-next]');
    var createBtn = $('[data-create]');

    function doneText(n) {
        if (n === 1) return $('#hsignupName').value.trim() || IDLE[1];
        if (n === 2) return $('#hsignupEmail').value.trim() || IDLE[2];
        return IDLE[3];
    }

    function show(n) {
        var from = body.offsetHeight;
        step = n;

        panels.forEach(function (el) {
            var mine = +el.getAttribute('data-step') === n;
            el.hidden = !mine;
            el.classList.toggle('hsignup-fade', mine);
        });

        tracks.forEach(function (t) {
            var i = +t.getAttribute('data-trk');
            t.classList.toggle('hsignup-is-on', i === n);
            t.classList.toggle('hsignup-is-done', i < n);
            var s = t.querySelector('[data-trk-s]');
            if (s) s.textContent = i < n ? doneText(i) : IDLE[i];
        });

        var c = COPY[n];
        $('[data-head]').textContent = c.head;
        $('[data-sub]').textContent = c.sub;
        $('[data-rail-eyebrow]').textContent = c.eye;
        $('[data-rail-h]').textContent = c.h;
        $('[data-rail-p]').textContent = c.p;

        backBtn.hidden = n === 1;
        nextBtn.hidden = n === 3;
        createBtn.hidden = n !== 3;

        /* morph to the new height, then hand height back to the content so a
           long message can never be clipped */
        body.style.height = from + 'px';
        var to = body.scrollHeight;
        window.requestAnimationFrame(function () { body.style.height = to + 'px'; });
        window.setTimeout(function () { body.style.height = ''; }, 300);

        var first = panels[n - 1].querySelector('input:not([type=hidden]):not([disabled]), select');
        if (first) { try { first.focus({ preventScroll: true }); } catch (e) { first.focus(); } }
    }

    nextBtn.addEventListener('click', function () {
        if (!validateStep(step)) return;
        if (step < 3) show(step + 1);
    });
    backBtn.addEventListener('click', function () { if (step > 1) show(step - 1); });

    // ------------------------------------------------------------------
    // 2. country -> city, without a page reload
    // ------------------------------------------------------------------

    var countrySel = $('[data-country]');
    var citySel = $('[data-city]');
    var cityTrip = 0;

    countrySel.addEventListener('change', function () { loadCities(countrySel.value); });

    function loadCities(country) {
        var mine = ++cityTrip;

        citySel.disabled = true;
        citySel.innerHTML = '';
        citySel.appendChild(new Option(country ? 'Loading…' : '--Select City--', ''));

        if (!country) { citySel.disabled = false; return; }

        var data = new FormData();
        data.append('country', country);
        data.append('__RequestVerificationToken', TOKEN);

        fetch(CITIES_URL, {
            method: 'POST', body: data, cache: 'no-store',
            credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' }
        })
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (j) {
                if (mine !== cityTrip) return;       // a newer change already won

                citySel.innerHTML = '';
                citySel.appendChild(new Option('--Select City--', ''));

                if (j && j.ok && j.cities) {
                    j.cities.forEach(function (c) {
                        /* new Option() sets text, it does not parse markup */
                        citySel.appendChild(new Option(c.text, c.value));
                    });
                }
                citySel.disabled = false;
            })
            .catch(function () {
                if (mine !== cityTrip) return;
                citySel.innerHTML = '';
                citySel.appendChild(new Option('--Select City--', ''));
                citySel.disabled = false;
                showAlert('Cities could not be loaded. Please pick the country again.');
            });
    }

    // ------------------------------------------------------------------
    // 3. what each field will accept, as you type
    // ------------------------------------------------------------------

    function lettersOnly(el) {
        el.addEventListener('input', function () {
            var cleaned = el.value.replace(/[^a-zA-Z\s]/g, '');
            if (cleaned !== el.value) el.value = cleaned;
        });
    }
    lettersOnly($('#hsignupName'));
    lettersOnly($('#hsignupUser'));

    $('#hsignupAddress').addEventListener('input', function () {
        var cleaned = this.value.replace(/[^a-zA-Z0-9\s.,#'/-]/g, '');
        if (cleaned !== this.value) this.value = cleaned;
    });

    $('#hsignupEmail').addEventListener('input', function () {
        var cleaned = this.value.replace(/[^a-zA-Z0-9@._-]/g, '');
        if (cleaned !== this.value) this.value = cleaned;
    });

    /* digits, and a leading + only once - the legacy isNumberKeyandplus() */
    $('#hsignupPhone').addEventListener('input', function () {
        var plus = this.value.charAt(0) === '+';
        var digits = this.value.replace(/[^0-9]/g, '');
        this.value = (plus ? '+' : '') + digits;
    });

    /* digits with at most one hyphen, never leading - isNumberKeyandhyphen() */
    $$('[data-regnumber]').forEach(function (el) {
        el.addEventListener('input', function () {
            var v = el.value.replace(/[^0-9-]/g, '');
            while (v.charAt(0) === '-') v = v.substring(1);
            var first = v.indexOf('-');
            if (first !== -1) v = v.substring(0, first + 1) + v.substring(first + 1).replace(/-/g, '');
            if (v !== el.value) el.value = v;
        });
    });

    $$('[data-tax-val]').forEach(function (el) {
        el.addEventListener('input', function () {
            var digits = el.value.replace(/[^0-9]/g, '');
            if (digits !== el.value) el.value = digits;
        });
    });

    /* Clear a field's error the moment it is touched.
       A file input is the exception: choosing a file is what RAISES its error
       ("not an image", "over 1 MB"), and that change event bubbles up to here
       straight afterwards - so without this guard the message appeared and
       vanished in the same tick. */
    $$('[data-for]').forEach(function (wrap) {
        function maybeClear(e) {
            if (e.target && e.target.type === 'file') return;
            clearBad(wrap);
        }
        wrap.addEventListener('input', maybeClear);
        wrap.addEventListener('change', maybeClear);
    });

    // ------------------------------------------------------------------
    // 4. password: show/hide and strength
    // ------------------------------------------------------------------

    $$('[data-eye]').forEach(function (btn) {
        btn.addEventListener('click', function () {
            var input = btn.parentNode.querySelector('input');
            var hidden = input.type === 'password';
            input.type = hidden ? 'text' : 'password';
            btn.setAttribute('aria-label', hidden ? 'Hide password' : 'Show password');
            btn.querySelector('use').setAttribute('href', hidden ? '#hsignup-eye-off' : '#hsignup-eye');
            try { input.focus({ preventScroll: true }); } catch (e) { }
        });
    });

    var meter = $('[data-meter]');
    $('#hsignupPw').addEventListener('input', function () {
        var v = this.value;
        var score = 0;
        if (v.length >= 8) score++;
        if (/[a-zA-Z]/.test(v) && /\d/.test(v)) score++;
        if (v.length >= 12 || /[^a-zA-Z0-9]/.test(v)) score++;
        meter.className = 'hsignup-meter' + (v.length ? ' hsignup-is-' + score : '');
    });

    // ------------------------------------------------------------------
    // 5. the tax boxes - the legacy rules, with no postback
    // ------------------------------------------------------------------

    var taxes = {};
    $$('[data-tax]').forEach(function (box) {
        taxes[box.getAttribute('data-tax')] = {
            card: box,
            check: box.querySelector('[data-tax-box]'),
            value: box.querySelector('[data-tax-val]')
        };
    });

    function setTax(key, on) {
        var t = taxes[key];
        t.check.checked = on;
        t.value.disabled = !on;
        t.card.classList.toggle('hsignup-is-on', on);
        if (!on) t.value.value = '';
    }

    Object.keys(taxes).forEach(function (key) {
        taxes[key].check.addEventListener('change', function () {
            var on = taxes[key].check.checked;

            /* CheckVAT: VAT clears GST and Bed Tax.
               CheckGST / CheckBedTax: either one clears VAT. */
            if (on && key === 'vat') { setTax('gst', false); setTax('bedtax', false); }
            if (on && (key === 'gst' || key === 'bedtax')) setTax('vat', false);

            setTax(key, on);

            var slot = $('[data-tax-err]');
            if (slot) { slot.textContent = ''; slot.style.display = 'none'; }
            if (on) { try { taxes[key].value.focus({ preventScroll: true }); } catch (e) { } }
        });
    });

    // ------------------------------------------------------------------
    // 6. the two uploads
    // ------------------------------------------------------------------

    var OK_EXT = ['png', 'jpg', 'jpeg', 'gif', 'webp'];

    $$('[data-drop]').forEach(function (drop) {
        var input = drop.querySelector('[data-file]');
        var label = drop.querySelector('[data-drop-t]');
        var kill = drop.querySelector('[data-drop-x]');
        var idle = label.textContent;
        var wrap = drop.closest('[data-for]');

        function reset() {
            input.value = '';
            label.textContent = idle;
            drop.classList.remove('hsignup-is-set');
            kill.hidden = true;
            drop.querySelector('use').setAttribute('href', '#hsignup-up');
            clearBad(wrap);
        }

        input.addEventListener('change', function () {
            clearBad(wrap);
            var file = input.files && input.files[0];
            if (!file) { reset(); return; }

            var ext = (file.name.split('.').pop() || '').toLowerCase();
            if (OK_EXT.indexOf(ext) === -1) {
                reset();
                markBad(wrap.getAttribute('data-for'), 'Only PNG, JPG, GIF or WEBP images are accepted.');
                return;
            }
            if (file.size > MAX_UPLOAD) {
                reset();
                markBad(wrap.getAttribute('data-for'), 'Image must be smaller than 1 MB.');
                return;
            }

            /* textContent, so a file called <img onerror=...>.png is only text */
            label.textContent = file.name + '  —  ' + Math.max(1, Math.round(file.size / 1024)) + ' KB';
            drop.classList.add('hsignup-is-set');
            kill.hidden = false;
            drop.querySelector('use').setAttribute('href', '#hsignup-check');
        });

        kill.addEventListener('click', function (e) {
            e.preventDefault();
            e.stopPropagation();
            reset();
        });
    });

    // ------------------------------------------------------------------
    // 7. validation - the same rules the server will apply
    // ------------------------------------------------------------------

    var RE = {
        letters: /^[a-zA-Z\s]+$/,
        address: /^[a-zA-Z0-9\s.,#'/-]+$/,
        emailShape: /^[^@\s]+@[^@\s.]+(\.[^@\s.]+)+$/,
        phone: /^\+?[0-9]+$/,
        reg: /^[0-9]+(-[0-9]+)?$/,
        password: /^(?=.*[a-zA-Z])(?=.*\d).{8,}$/
    };

    function val(id) { return $(id).value.trim(); }

    function validateStep(n) {
        clearAll();
        var bad = null;

        function fail(field, message) {
            markBad(field, message);
            if (!bad) bad = field;
        }

        if (n === 1) {
            if (!val('#hsignupName')) fail('propertyName', 'Property name is required.');
            else if (!RE.letters.test(val('#hsignupName'))) fail('propertyName', 'Letters and spaces only.');

            if (!countrySel.value) fail('country', 'Please select a country.');
            if (!citySel.value) fail('city', 'Please select a city.');

            if (val('#hsignupNtn') && !RE.reg.test(val('#hsignupNtn'))) fail('ntn', 'Digits, with one hyphen allowed.');
            if (val('#hsignupStrn') && !RE.reg.test(val('#hsignupStrn'))) fail('strn', 'Digits, with one hyphen allowed.');

            if (!val('#hsignupAddress')) fail('address', 'Address is required.');
            else if (!RE.address.test(val('#hsignupAddress'))) fail('address', 'That address contains characters we cannot store.');

            if (!val('#hsignupPhone')) fail('phone', 'Phone number is required.');
            else if (!RE.phone.test(val('#hsignupPhone').replace(/\s/g, ''))) fail('phone', 'Digits only, with an optional leading +.');
        }

        if (n === 2) {
            if (!val('#hsignupEmail')) fail('email', 'Email is required.');
            else if (!RE.emailShape.test(val('#hsignupEmail'))) fail('email', 'That does not look like an email address.');

            if (!val('#hsignupUser')) fail('userName', 'Username is required.');
            else if (!RE.letters.test(val('#hsignupUser'))) fail('userName', 'Letters and spaces only.');

            if (!$('#hsignupPw').value) fail('password', 'Password is required.');
            else if (!RE.password.test($('#hsignupPw').value))
                fail('password', 'At least 8 characters, with one letter and one number.');

            if (!$('#hsignupPw2').value) fail('confirmPassword', 'Please type the password again.');
            else if ($('#hsignupPw').value !== $('#hsignupPw2').value)
                fail('confirmPassword', 'The two passwords do not match.');
        }

        if (n === 3) {
            if (!$('#hsignupCurrency').value) fail('currency', 'Please choose a currency.');

            var any = false, missing = false;
            Object.keys(taxes).forEach(function (key) {
                if (!taxes[key].check.checked) return;
                any = true;
                if (!taxes[key].value.value.trim()) missing = true;
            });

            if (!any) taxFail('Tick at least one tax and give it a value.');
            else if (missing) taxFail('Enter a value for every tax you ticked.');

            if (!any || missing) bad = bad || 'tax';
        }

        if (bad) {
            var wrap = fieldOf(bad);
            var focusable = wrap && wrap.querySelector('input:not([disabled]), select');
            if (focusable) { try { focusable.focus({ preventScroll: true }); } catch (e) { focusable.focus(); } }
        }
        return !bad;
    }

    function taxFail(message) {
        var slot = $('[data-tax-err]');
        if (!slot) return;
        slot.textContent = message;
        slot.style.display = 'block';
    }

    // ------------------------------------------------------------------
    // 8. create the account
    // ------------------------------------------------------------------

    var sending = false;

    form.addEventListener('submit', function (e) {
        e.preventDefault();
        if (sending) return;
        if (!validateStep(3)) return;

        sending = true;
        var label = createBtn.innerHTML;
        createBtn.disabled = true;
        createBtn.innerHTML = '<span class="hsignup-spin" aria-hidden="true"></span> Creating…';

        var data = new FormData(form);

        /* ASP.NET Core's form tag helper already puts a hidden
           __RequestVerificationToken inside any method="post" form. Appending
           a second one makes the server read "tokenA,tokenB", which is not a
           valid token, and every sign-up comes back 400. Only add it if the
           form does not already carry one. */
        if (!data.has('__RequestVerificationToken')) {
            data.append('__RequestVerificationToken', TOKEN);
        }

        fetch(CREATE_URL, {
            method: 'POST', body: data, cache: 'no-store',
            credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' }
        })
            .then(function (r) {
                if (r.status === 400) throw new Error('token');
                if (!r.ok) throw new Error('http ' + r.status);
                return r.json();
            })
            .then(function (j) {
                if (j && j.success) { succeed(j); return; }

                sending = false;
                createBtn.disabled = false;
                createBtn.innerHTML = label;

                var first = null;
                if (j && j.fieldErrors) {
                    Object.keys(j.fieldErrors).forEach(function (k) {
                        if (k === 'tax') { taxFail(j.fieldErrors[k]); first = first || 'tax'; return; }
                        markBad(k, j.fieldErrors[k]);
                        first = first || k;
                    });
                }

                if (j && j.message) showAlert(j.message);

                /* the failing field may be on an earlier step - go there */
                if (first) {
                    var where = stepOf(first) || 3;
                    if (where !== step) show(where);
                    var wrap = fieldOf(first);
                    var focusable = wrap && wrap.querySelector('input:not([disabled]), select');
                    if (focusable) { try { focusable.focus({ preventScroll: true }); } catch (e2) { } }
                }
            })
            .catch(function (err) {
                sending = false;
                createBtn.disabled = false;
                createBtn.innerHTML = label;
                showAlert(err && err.message === 'token'
                    ? 'This page has been open a long time. Please refresh and try again.'
                    : 'The account could not be created just now. Please try again.');
            });
    });

    // ------------------------------------------------------------------
    // 9. "Account created successfully"
    // ------------------------------------------------------------------

    function succeed(result) {
        /* the legacy super-user path went straight back where it came from */
        if (result.redirect) { window.location.assign(result.redirect); return; }

        var card = document.querySelector('[data-done-card]');
        if (!card) { window.location.assign(LOGIN_URL); return; }

        document.querySelector('[data-done-name]').textContent = result.propertyName || 'Your property';
        document.querySelector('[data-done-user]').textContent = result.userName || '';
        document.querySelector('[data-done-id]').textContent = result.hotelId || '';

        var go = document.querySelector('[data-done-go]');
        go.setAttribute('href', LOGIN_URL);

        form.hidden = true;
        card.hidden = false;
        window.scrollTo(0, 0);

        /* nothing is lost if the visitor ignores it - the link is right there */
        var left = 8;
        var note = document.querySelector('[data-done-note]');
        note.textContent = 'Taking you to the sign-in page in ' + left + ' seconds…';

        var tick = window.setInterval(function () {
            left -= 1;
            if (left <= 0) {
                window.clearInterval(tick);
                window.location.assign(LOGIN_URL);
                return;
            }
            note.textContent = 'Taking you to the sign-in page in ' + left + ' second' + (left === 1 ? '' : 's') + '…';
        }, 1000);

        go.addEventListener('click', function () { window.clearInterval(tick); });
    }

    // ------------------------------------------------------------------
    // start
    // ------------------------------------------------------------------

    /* a browser that restored the form on a back-navigation may already have a
       country picked, so load its cities straight away */
    if (countrySel.value) loadCities(countrySel.value);

    show(1);
})();
