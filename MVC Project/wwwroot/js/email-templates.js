/* ORA PMS - Email Templates (EmailTemplates page).
   Draws the page from the data island in the view and talks to EmailTemplatesController:
   Preview (the email as the server builds it), Save, Restore, SaveHeader, SavePolicies, SendTest, Activate.
   The message box is rebuilt here from a short list of safe pieces before it is sent; the server does the
   same again and is the one that counts. Nothing from the server is trusted as markup except the email
   the server itself built for the preview.
   Icons: Lucide (https://lucide.dev), ISC License, Copyright (c) Lucide Contributors. */
(function () {
  'use strict';
  var root = document.getElementById('emailtplRoot');
  if (!root) { return; }
  var ICONS = {"BellRing":"<path d=\"M10.268 21a2 2 0 0 0 3.464 0\"/><path d=\"M22 8c0-2.3-.8-4.3-2-6\"/><path d=\"M3.262 15.326A1 1 0 0 0 4 17h16a1 1 0 0 0 .74-1.673C19.41 13.956 18 12.499 18 8A6 6 0 0 0 6 8c0 4.499-1.411 5.956-2.738 7.326\"/><path d=\"M4 2C2.8 3.7 2 5.7 2 8\"/>","Bold":"<path d=\"M6 12h9a4 4 0 0 1 0 8H7a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1h7a4 4 0 0 1 0 8\"/>","Braces":"<path d=\"M8 3H7a2 2 0 0 0-2 2v5a2 2 0 0 1-2 2 2 2 0 0 1 2 2v5c0 1.1.9 2 2 2h1\"/><path d=\"M16 21h1a2 2 0 0 0 2-2v-5c0-1.1.9-2 2-2a2 2 0 0 1-2-2V5a2 2 0 0 0-2-2h-1\"/>","CalendarCheck":"<path d=\"M8 2v4\"/><path d=\"M16 2v4\"/><rect width=\"18\" height=\"18\" x=\"3\" y=\"4\" rx=\"2\"/><path d=\"M3 10h18\"/><path d=\"m9 16 2 2 4-4\"/>","CalendarClock":"<path d=\"M16 14v2.2l1.6 1\"/><path d=\"M16 2v4\"/><path d=\"M21 7.5V6a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h3.5\"/><path d=\"M3 10h5\"/><path d=\"M8 2v4\"/><circle cx=\"16\" cy=\"16\" r=\"6\"/>","Check":"<path d=\"M20 6 9 17l-5-5\"/>","CircleHelp":"<circle cx=\"12\" cy=\"12\" r=\"10\"/><path d=\"M9.09 9a3 3 0 0 1 5.83 1c0 2-3 3-3 3\"/><path d=\"M12 17h.01\"/>","CreditCard":"<rect width=\"20\" height=\"14\" x=\"2\" y=\"5\" rx=\"2\"/><line x1=\"2\" x2=\"22\" y1=\"10\" y2=\"10\"/>","DoorOpen":"<path d=\"M11 20H2\"/><path d=\"M11 4.562v16.157a1 1 0 0 0 1.242.97L19 20V5.562a2 2 0 0 0-1.515-1.94l-4-1A2 2 0 0 0 11 4.561z\"/><path d=\"M11 4H8a2 2 0 0 0-2 2v14\"/><path d=\"M14 12h.01\"/><path d=\"M22 20h-3\"/>","Download":"<path d=\"M12 15V3\"/><path d=\"M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4\"/><path d=\"m7 10 5 5 5-5\"/>","Eye":"<path d=\"M2.062 12.348a1 1 0 0 1 0-.696 10.75 10.75 0 0 1 19.876 0 1 1 0 0 1 0 .696 10.75 10.75 0 0 1-19.876 0\"/><circle cx=\"12\" cy=\"12\" r=\"3\"/>","Globe":"<circle cx=\"12\" cy=\"12\" r=\"10\"/><path d=\"M12 2a14.5 14.5 0 0 0 0 20 14.5 14.5 0 0 0 0-20\"/><path d=\"M2 12h20\"/>","Heart":"<path d=\"M2 9.5a5.5 5.5 0 0 1 9.591-3.676.56.56 0 0 0 .818 0A5.49 5.49 0 0 1 22 9.5c0 2.29-1.5 4-3 5.5l-5.492 5.313a2 2 0 0 1-3 .019L5 15c-1.5-1.5-3-3.2-3-5.5\"/>","Inbox":"<polyline points=\"22 12 16 12 14 15 10 15 8 12 2 12\"/><path d=\"M5.45 5.11 2 12v6a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-6l-3.45-6.89A2 2 0 0 0 16.76 4H7.24a2 2 0 0 0-1.79 1.11z\"/>","Info":"<circle cx=\"12\" cy=\"12\" r=\"10\"/><path d=\"M12 16v-4\"/><path d=\"M12 8h.01\"/>","Italic":"<line x1=\"19\" x2=\"10\" y1=\"4\" y2=\"4\"/><line x1=\"14\" x2=\"5\" y1=\"20\" y2=\"20\"/><line x1=\"15\" x2=\"9\" y1=\"4\" y2=\"20\"/>","Link":"<path d=\"M10 13a5 5 0 0 0 7.54.54l3-3a5 5 0 0 0-7.07-7.07l-1.72 1.71\"/><path d=\"M14 11a5 5 0 0 0-7.54-.54l-3 3a5 5 0 0 0 7.07 7.07l1.71-1.71\"/>","List":"<path d=\"M3 5h.01\"/><path d=\"M3 12h.01\"/><path d=\"M3 19h.01\"/><path d=\"M8 5h13\"/><path d=\"M8 12h13\"/><path d=\"M8 19h13\"/>","ListOrdered":"<path d=\"M11 5h10\"/><path d=\"M11 12h10\"/><path d=\"M11 19h10\"/><path d=\"M4 4h1v5\"/><path d=\"M4 9h2\"/><path d=\"M6.5 20H3.4c0-1 2.6-1.925 2.6-3.5a1.5 1.5 0 0 0-2.6-1.02\"/>","Mail":"<path d=\"m22 7-8.991 5.727a2 2 0 0 1-2.009 0L2 7\"/><rect x=\"2\" y=\"4\" width=\"20\" height=\"16\" rx=\"2\"/>","Monitor":"<rect width=\"20\" height=\"14\" x=\"2\" y=\"3\" rx=\"2\"/><line x1=\"8\" x2=\"16\" y1=\"21\" y2=\"21\"/><line x1=\"12\" x2=\"12\" y1=\"17\" y2=\"21\"/>","Palette":"<path d=\"M12 22a1 1 0 0 1 0-20 10 9 0 0 1 10 9 5 5 0 0 1-5 5h-2.25a1.75 1.75 0 0 0-1.4 2.8l.3.4a1.75 1.75 0 0 1-1.4 2.8z\"/><circle cx=\"13.5\" cy=\"6.5\" r=\".5\" fill=\"currentColor\"/><circle cx=\"17.5\" cy=\"10.5\" r=\".5\" fill=\"currentColor\"/><circle cx=\"6.5\" cy=\"12.5\" r=\".5\" fill=\"currentColor\"/><circle cx=\"8.5\" cy=\"7.5\" r=\".5\" fill=\"currentColor\"/>","PenLine":"<path d=\"M13 21h8\"/><path d=\"M21.174 6.812a1 1 0 0 0-3.986-3.987L3.842 16.174a2 2 0 0 0-.5.83l-1.321 4.352a.5.5 0 0 0 .623.622l4.353-1.32a2 2 0 0 0 .83-.497z\"/>","Phone":"<path d=\"M13.832 16.568a1 1 0 0 0 1.213-.303l.355-.465A2 2 0 0 1 17 15h3a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2A18 18 0 0 1 2 4a2 2 0 0 1 2-2h3a2 2 0 0 1 2 2v3a2 2 0 0 1-.8 1.6l-.468.351a1 1 0 0 0-.292 1.233 14 14 0 0 0 6.392 6.384\"/>","Redo":"<path d=\"M21 7v6h-6\"/><path d=\"M3 17a9 9 0 0 1 9-9 9 9 0 0 1 6 2.3l3 2.7\"/>","Redo2":"<path d=\"m15 14 5-5-5-5\"/><path d=\"M20 9H9.5A5.5 5.5 0 0 0 4 14.5A5.5 5.5 0 0 0 9.5 20H13\"/>","RemoveFormatting":"<path d=\"M4 7V4h16v3\"/><path d=\"M5 20h6\"/><path d=\"M13 4 8 20\"/><path d=\"m15 15 5 5\"/><path d=\"m20 15-5 5\"/>","RotateCcw":"<path d=\"M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8\"/><path d=\"M3 3v5h5\"/>","Save":"<path d=\"M15.2 3a2 2 0 0 1 1.4.6l3.8 3.8a2 2 0 0 1 .6 1.4V19a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z\"/><path d=\"M17 21v-7a1 1 0 0 0-1-1H8a1 1 0 0 0-1 1v7\"/><path d=\"M7 3v4a1 1 0 0 0 1 1h7\"/>","ScrollText":"<path d=\"M15 12h-5\"/><path d=\"M15 8h-5\"/><path d=\"M19 17V5a2 2 0 0 0-2-2H4\"/><path d=\"M8 21h12a2 2 0 0 0 2-2v-1a1 1 0 0 0-1-1H11a1 1 0 0 0-1 1v1a2 2 0 1 1-4 0V5a2 2 0 1 0-4 0v2a1 1 0 0 0 1 1h3\"/>","Send":"<path d=\"M14.536 21.686a.5.5 0 0 0 .937-.024l6.5-19a.496.496 0 0 0-.635-.635l-19 6.5a.5.5 0 0 0-.024.937l7.93 3.18a2 2 0 0 1 1.112 1.11z\"/><path d=\"m21.854 2.147-10.94 10.939\"/>","Smartphone":"<rect width=\"14\" height=\"20\" x=\"5\" y=\"2\" rx=\"2\" ry=\"2\"/><path d=\"M12 18h.01\"/>","Underline":"<path d=\"M6 4v6a6 6 0 0 0 12 0V4\"/><line x1=\"4\" x2=\"20\" y1=\"20\" y2=\"20\"/>","Undo":"<path d=\"M3 7v6h6\"/><path d=\"M21 17a9 9 0 0 0-9-9 9 9 0 0 0-6 2.3L3 13\"/>","Undo2":"<path d=\"M9 14 4 9l5-5\"/><path d=\"M4 9h10.5a5.5 5.5 0 0 1 5.5 5.5a5.5 5.5 0 0 1-5.5 5.5H11\"/>","Upload":"<path d=\"M12 3v12\"/><path d=\"m17 8-5-5-5 5\"/><path d=\"M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4\"/>","X":"<path d=\"M18 6 6 18\"/><path d=\"m6 6 12 12\"/>"};
  function $(id) { return document.getElementById(id); }
  function esc(s) { return String(s === undefined || s === null ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
  function ic(k, n) { n = n || 16; return '<svg class="emailtpl-ic" width="' + n + '" height="' + n + '" viewBox="0 0 24 24" aria-hidden="true">' + (ICONS[k] || ICONS.Mail) + '</svg>'; }
  function copy(o) { return JSON.parse(JSON.stringify(o)); }
  function each(list, fn) { Array.prototype.forEach.call(list, fn); }

  /* the page fills what is left of the window under the ORA PMS top bar, and its layout goes by its own width
     (the side bar takes part of the window; see the note in the stylesheet) */
  function fitHeight() { root.style.setProperty('--emailtpl-top', Math.max(0, Math.round(root.getBoundingClientRect().top + (window.pageYOffset || 0))) + 'px'); }
  function fitWidth() {
    var w = root.clientWidth;
    root.classList.toggle('is-mid', w <= 1289); root.classList.toggle('is-narrow', w <= 899); root.classList.toggle('is-phone', w <= 575);
  }
  fitWidth(); fitHeight();

  /* ---------------------------------------------------------------- what the server sent with the page */
  var DATA = null;
  try { DATA = JSON.parse(($('emailtplData') || {}).textContent || 'null'); } catch (x) { DATA = null; }
  if (!DATA || !$('emailtplEditor') || !DATA.emails || !DATA.emails.length) { root.setAttribute('data-ready', '0'); return; }

  var BASE = root.getAttribute('data-base') || '/EmailTemplates', SITE = root.getAttribute('data-site') || '/';
  var HOTEL = DATA.hotel || {}, EMAILS = DATA.emails, SAMPLES = DATA.samples && DATA.samples.length ? DATA.samples : [{ name: 'Sample guest', about: '', values: {} }];
  /* false = this build keeps and previews templates, but the emails ORA PMS really sends are still the built-in ones */
  var CONNECTED = DATA.connected === true;
  var POLICY_MAX = DATA.policyMax || 1200, PROPERTY_LOGO = DATA.propertyLogo || { found: false, url: '', warning: '' };

  /* header and colours: one set for every email of the hotel */
  var STYLES = [['skyline', 'Skyline'], ['band', 'Plain band'], ['classic', 'ORA classic'], ['banner', 'Banner picture'], ['none', 'No header']];
  var PALETTE = { skyline: ['#174847', '#cdb07b'], band: ['#174847', '#cdb07b'], classic: ['#10273E', '#2FAA8F'], banner: ['#174847', '#cdb07b'], none: ['#174847', '#cdb07b'] };
  var COLORS = ['#174847', '#10273E', '#233b5d', '#512d40', '#685033', '#23282e'];
  var ACCENTS = ['#cdb07b', '#2FAA8F', '#d98b5f', '#8fb3d9', '#c9ccd1'];

  /* ---------------------------------------------------------------- talking to the server */
  function token() { var t = root.querySelector('#emailtplToken input[name="__RequestVerificationToken"]'); return t ? t.value : ''; }
  function send(path, body, isForm) {
    var headers = { 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest', 'RequestVerificationToken': token() };
    if (!isForm) { headers['Content-Type'] = 'application/json'; }
    return fetch(BASE + path, { method: 'POST', credentials: 'same-origin', headers: headers, body: isForm ? body : JSON.stringify(body) }).then(function (r) {
      var type = r.headers.get('content-type') || '';
      if (r.status === 401 || r.status === 403 || r.redirected) { throw { kind: 'gone' }; }
      if (r.status === 429) { throw { kind: 'busy' }; }
      if (r.status === 400) { throw { kind: 'stale' }; }
      if (r.status === 413) { throw { kind: 'big' }; }
      if (!r.ok || type.indexOf('json') === -1) { throw { kind: 'server' }; }
      return r.json();
    });
  }
  function problem(e) {
    var k = e && e.kind;
    return k === 'gone' ? 'You are signed out. Sign in again in another tab, then try once more.'
      : k === 'busy' ? 'Too many requests. Wait a moment, then try again.'
      : k === 'stale' ? 'This page is out of date. Reload it, then try again.'
      : k === 'big' ? 'That picture is too large to send. Choose a smaller one.'
      : k === 'server' ? 'The server could not do that. Try again in a moment.'
      : 'The server could not be reached. Check your connection, then try again.';
  }
  /* ---------------------------------------------------------------- the message: a small, safe set of formatting
     Whatever the editor holds is rebuilt from scratch out of: paragraphs, line breaks, bold, italic, underline,
     bulleted and numbered lists, and links that start with https://, mailto: or tel:. Everything else is dropped. */
  var TOKEN = /\{\{\s*([A-Za-z0-9_]+)\s*\}\}/g;
  var INLINE = { B: 'b', STRONG: 'b', I: 'i', EM: 'i', U: 'u' };
  var DROP = /^(SCRIPT|STYLE|IFRAME|OBJECT|EMBED|TEMPLATE|SVG|MATH|FORM|HEAD|LINK|META|IMG|PICTURE|VIDEO|AUDIO|TABLE|INPUT|BUTTON|TEXTAREA|SELECT|TITLE)$/;
  var BLOCK = /^(P|DIV|H[1-6]|BLOCKQUOTE|PRE|CENTER|SECTION|ARTICLE|LI)$/;
  function dropped(n) { return n.namespaceURI !== 'http://www.w3.org/1999/xhtml' || DROP.test(n.nodeName.toUpperCase()); }
  function validUrl(s) { try { var u = new URL(s); return u.protocol === 'https:' && !!u.hostname && !u.username && !u.password; } catch (x) { return false; } }
  function safeHref(h) {
    h = String(h || '').trim();
    if (/^mailto:[^\s@<>"']+@[^\s@<>"']+\.[^\s@<>"']+$/i.test(h) || /^tel:\+?[0-9][0-9 ()-]{3,24}$/i.test(h)) { return h; }
    return validUrl(h) ? h : '';
  }
  function joinText(c) { var out = []; c.forEach(function (x) { var p = out[out.length - 1]; if (x.t === 'text' && p && p.t === 'text') { p.v += x.v; } else { out.push(x.t === 'text' ? { t: 'text', v: x.v } : x); } }); return out; }
  function inlineNodes(node) {
    var out = [];
    each(node.childNodes, function (n) {
      var name, kids, href, st;
      if (n.nodeType === 3) { if (n.data) { out.push({ t: 'text', v: n.data.replace(/\u00a0/g, ' ') }); } return; }
      if (n.nodeType !== 1 || dropped(n)) { return; }
      name = n.nodeName.toUpperCase();
      if (name === 'BR') { out.push({ t: 'br' }); return; }
      kids = inlineNodes(n);
      if (!kids.length) { return; }
      if (INLINE[name]) { out.push({ t: INLINE[name], c: kids }); return; }
      if (name === 'A') { href = safeHref(n.getAttribute('href')); if (href) { out.push({ t: 'a', href: href, c: kids }); } else { out = out.concat(kids); } return; }
      st = n.style;
      if (st && /^(bold|bolder|[6-9]00)$/.test(st.fontWeight)) { kids = [{ t: 'b', c: kids }]; }
      if (st && st.fontStyle === 'italic') { kids = [{ t: 'i', c: kids }]; }
      if (st && /underline/.test(st.textDecorationLine || st.textDecoration || '')) { kids = [{ t: 'u', c: kids }]; }
      out = out.concat(kids);
    });
    return joinText(out);
  }
  function hasText(c) { return c.some(function (x) { return x.t === 'text' ? /\S/.test(x.v) : x.c ? hasText(x.c) : false; }); }
  function trimBr(c) { c = joinText(c); while (c.length && c[0].t === 'br') { c.shift(); } while (c.length && c[c.length - 1].t === 'br') { c.pop(); } return c; }
  function parseBody(html) {
    var tpl = document.createElement('template'), blocks = [], open = [];
    function flush() { if (hasText(open)) { blocks.push({ type: 'p', c: trimBr(open) }); } open = []; }
    function items(list, out) {
      each(list.children, function (li) {
        var own, c;
        if (li.nodeName === 'UL' || li.nodeName === 'OL') { items(li, out); return; }
        own = li.cloneNode(true);
        each(own.querySelectorAll('ul,ol'), function (x) { if (x.parentNode) { x.parentNode.removeChild(x); } });
        c = inlineNodes(own);
        if (hasText(c)) { out.push(trimBr(c)); }
        each(li.children, function (x) { if (x.nodeName === 'UL' || x.nodeName === 'OL') { items(x, out); } });
      });
    }
    function walk(node) {
      each(node.childNodes, function (n) {
        var name = n.nodeType === 1 ? n.nodeName.toUpperCase() : '', out, holder;
        if (name && dropped(n)) { return; }
        if (name === 'UL' || name === 'OL') { flush(); out = []; items(n, out); if (out.length) { blocks.push({ type: name.toLowerCase(), items: out }); } return; }
        if (name && BLOCK.test(name)) { flush(); walk(n); flush(); return; }
        holder = document.createElement('div'); holder.appendChild(n.cloneNode(true));
        open = open.concat(inlineNodes(holder));
      });
    }
    tpl.innerHTML = String(html || '');
    tpl.content.normalize();
    walk(tpl.content); flush();
    return blocks;
  }
  function inlineHtml(c, f) { return c.map(function (x) { return x.t === 'text' ? f.text(x.v) : x.t === 'br' ? '<br>' : x.t === 'a' ? f.a(x.href, inlineHtml(x.c, f)) : '<' + x.t + '>' + inlineHtml(x.c, f) + '</' + x.t + '>'; }).join(''); }
  function bodyHtml(blocks, f) {
    return blocks.map(function (b, i) {
      var last = i === blocks.length - 1;
      return b.type === 'p' ? f.p(inlineHtml(b.c, f), last) : f.list(b.type, b.items.map(function (it) { return f.li(inlineHtml(it, f)); }).join(''), last);
    }).join('');
  }
  var MODEL = { text: esc, a: function (h, s) { return '<a href="' + esc(h) + '">' + s + '</a>'; }, p: function (s) { return '<p>' + s + '</p>'; }, list: function (t, s) { return '<' + t + '>' + s + '</' + t + '>'; }, li: function (s) { return '<li>' + s + '</li>'; } };
  function cleanHtml(html) { return bodyHtml(parseBody(html), MODEL); }
  function bodyTexts(html) {
    var out = [];
    function run(c) { c.forEach(function (x) { if (x.t === 'text') { out.push(x.v); } else if (x.c) { run(x.c); } }); }
    parseBody(html).forEach(function (b) { if (b.type === 'p') { run(b.c); } else { b.items.forEach(run); } });
    return out;
  }
  /* the hotel's policies: paragraphs with bold, italic and underline only; anything else is reduced to its words */
  function cleanPolicy(html) {
    return bodyHtml(parseBody(html), { text: esc, a: function (h, x) { return x; }, p: function (x) { return '<p>' + x + '</p>'; }, list: function (t, x) { return x; }, li: function (x) { return '<p>' + x + '</p>'; } });
  }
  function textOn(hex) {
    var p = hex.slice(1).match(/../g).map(function (x) { var n = parseInt(x, 16) / 255; return n <= .04045 ? n / 12.92 : Math.pow((n + .055) / 1.055, 2.4); });
    return p[0] * .2126 + p[1] * .7152 + p[2] * .0722 > .18 ? '#152230' : '#ffffff';
  }

  /* ---------------------------------------------------------------- state: one template for each email; nothing else */
  function tidy(t) { t = copy(t || {}); t.body = cleanHtml(t.body); return t; }
  var DEFAULTS = {}, SAVED = {};
  EMAILS.forEach(function (e) { DEFAULTS[e.key] = tidy((DATA.defaults || {})[e.key]); if (DATA.saved && DATA.saved[e.key]) { SAVED[e.key] = tidy(DATA.saved[e.key]); } });
  var state = { email: EMAILS[0].key, device: 'desk', sample: 0, saved: SAVED, draft: null, base: '', tried: false, serverErrs: {}, caret: {}, saving: false,
    brand: DATA.brand || copy(DATA.brandDefault), head: null, uploadFor: '', pol: null, policy: cleanPolicy(DATA.policies || ''), active: !!DATA.active, full: false, subject: '' };
  var range = null;
  function emailOf(k) { var i; for (i = 0; i < EMAILS.length; i++) { if (EMAILS[i].key === k) { return EMAILS[i]; } } return EMAILS[0]; }
  function fieldKeys(e) { return e.fields.map(function (f) { return f.key; }); }
  function def(k) { return copy(DEFAULTS[emailOf(k).key]); }
  function load(k) { state.email = k; state.draft = state.saved[k] ? copy(state.saved[k]) : def(k); state.base = JSON.stringify(state.draft); state.tried = false; state.serverErrs = {}; state.caret = {}; range = null; }
  function dirty() { return JSON.stringify(state.draft) !== state.base; }
  function wordsOf(t) { return JSON.stringify([t.subject, t.title, t.body, t.details, t.contact, t.policies, t.cta, t.url]); }
  function ownWords(k) { return !!state.saved[k] && wordsOf(state.saved[k]) !== wordsOf(def(k)); }
  function isOff(k) { return !emailOf(k).fixed && !!state.saved[k] && state.saved[k].on === false; }
  function okEmail(x) { return /^[^\s@,;<>]+@[^\s@,;<>]+\.[^\s@,;<>]+$/.test(String(x).trim()); }

  /* the same checks the server makes before it saves; here they only save a round trip */
  function unknownTokens(text, e) { var keys = fieldKeys(e), bad = []; String(text).replace(TOKEN, function (m, name) { if (keys.indexOf(name) === -1 && bad.indexOf(m) === -1) { bad.push(m); } return m; }); return bad; }
  function tokenError(texts, e) {
    var bad = [], loose = false;
    texts.forEach(function (t) { unknownTokens(t, e).forEach(function (m) { if (bad.indexOf(m) === -1) { bad.push(m); } }); if (/[{}]/.test(t.replace(TOKEN, ''))) { loose = true; } });
    if (bad.length) { return bad.join(', ') + (bad.length > 1 ? ' are not fields' : ' is not a field') + ' of this email. Use Insert field.'; }
    return loose ? 'A field looks like {{GuestName}}. Use Insert field, or remove the loose brackets.' : '';
  }
  function errors() {
    var d = state.draft, e = emailOf(state.email), out = {}, cta = d.cta.trim(), url = d.url.trim(), texts = bodyTexts(d.body), msg;
    if (e.hotel && d.on && d.extra.trim()) {
      if (!okEmail(d.extra)) { out.extra = 'Enter one email address, or leave this box empty.'; }
      else if (HOTEL.email && d.extra.trim().toLowerCase() === HOTEL.email.toLowerCase()) { out.extra = 'This is the hotel\u2019s own address. It already gets this email.'; }
    }
    [['subject', 'subject line'], ['title', 'heading']].forEach(function (x) {
      if (!d[x[0]].trim()) { out[x[0]] = 'Enter a ' + x[1] + '.'; return; }
      msg = tokenError([d[x[0]]], e); if (msg) { out[x[0]] = msg; }
    });
    if (!/\S/.test(texts.join(''))) { out.body = 'Write the message.'; }
    else { msg = tokenError(texts, e); if (msg) { out.body = msg; } else if (texts.join('').length > 6000) { out.body = 'The message is too long. Keep it under 6,000 characters.'; } }
    if (cta || url) {
      if (!cta) { out.cta = 'Enter the text on the button, or clear the address.'; }
      if (!validUrl(url)) { out.url = 'Enter a full address that starts with https://, or clear the button text.'; }
    }
    return out;
  }
  /* ---------------------------------------------------------------- small builders */
  function btn(icon, label, act, cls, extra) { return '<button type="button" class="emailtpl-btn' + (cls ? ' ' + cls : '') + '" data-act="' + act + '"' + (extra || '') + '>' + (icon ? ic(icon) : '') + '<span>' + esc(label) + '</span></button>'; }
  function ibtn(icon, label, act, cls, extra) { return '<button type="button" class="emailtpl-iconbtn' + (cls ? ' ' + cls : '') + '" data-act="' + act + '" aria-label="' + esc(label) + '" title="' + esc(label) + '"' + (extra || '') + '>' + ic(icon, 17) + '</button>'; }
  function opt(v, n, cur) { return '<option value="' + esc(v) + '"' + (String(v) === String(cur) ? ' selected' : '') + '>' + esc(n) + '</option>'; }
  function insertBtn(f, label) { return '<button type="button" class="emailtpl-btn is-link is-small" data-act="field-pop" data-f="' + f + '" aria-expanded="false" aria-label="Insert a field into the ' + label + '">' + ic('Braces', 14) + '<span>Insert field</span></button>'; }
  function devices(act) {
    var phone = state.device === 'phone';
    return '<div class="emailtpl-tabs" role="group" aria-label="Preview size">' + ibtn('Monitor', 'Computer', act, phone ? '' : 'is-active', ' data-v="desk" aria-pressed="' + !phone + '"') + ibtn('Smartphone', 'Phone', act, phone ? 'is-active' : '', ' data-v="phone" aria-pressed="' + phone + '"') + '</div>';
  }

  /* ---------------------------------------------------------------- the title, and one line when something needs saying */
  function renderTitle() {
    $('emailtplTitle').innerHTML = '<div><h1>Email templates</h1><p>The emails ORA PMS sends for ' + esc(HOTEL.name) + '. Choose one, change its words, check the preview, then save.</p></div>' + btn('CircleHelp', 'How it works', 'help', 'is-bare', ' title="How email templates work"');
  }
  function paintStrip() {
    var s = $('emailtplStrip');
    if (DATA.tablesExist === false) {
      s.className = 'emailtpl-strip is-warn';
      s.innerHTML = ic('Info', 15) + '<span>Setup is not finished: the Email Templates tables are not in the database yet, so nothing can be saved. Your administrator needs to run the EmailTemplates.sql script.</span>';
      s.hidden = false;
    } else if (!CONNECTED) {
      s.className = 'emailtpl-strip is-warn';
      s.innerHTML = ic('Info', 15) + '<span>Not connected to the emails yet: ' + esc(HOTEL.name) + ' still sends the built-in ORA emails, whatever is saved or switched off here. The preview and Send test show how these templates look.</span>';
      s.hidden = false;
    } else if (!state.active) {
      s.className = 'emailtpl-strip';
      s.innerHTML = ic('Info', 15) + '<span>Not in use yet: ' + esc(HOTEL.name) + ' still sends the built-in ORA emails. They change to these templates when you save something here, or straight away with this button.</span>' + btn('Check', 'Start using these templates', 'activate', 'is-small', ' id="emailtplActivate"');
      s.hidden = false;
    } else { s.hidden = true; s.innerHTML = ''; }
    fitHeight();
  }
  function activate() {
    var b = $('emailtplActivate');
    if (b) { b.disabled = true; b.classList.add('is-busy'); }
    send('/Activate', {}).then(function (res) {
      if (res && res.ok) { state.active = true; paintStrip(); toast(res.message || 'Email templates are now in use.'); }
      else { if (b) { b.disabled = false; b.classList.remove('is-busy'); } toast((res && res.message) || 'That could not be done. Try again.'); }
    }).catch(function (e) { if (b) { b.disabled = false; b.classList.remove('is-busy'); } toast(problem(e)); });
  }
  /* ---------------------------------------------------------------- 1. the list */
  function renderList() {
    var out = '<div class="emailtpl-listhead"><h2>Emails</h2><span class="emailtpl-pill">' + EMAILS.length + '</span></div><div class="emailtpl-scroll emailtpl-items" id="emailtplItems">', group = '';
    EMAILS.forEach(function (e) {
      var sel = e.key === state.email, own = ownWords(e.key), off = isOff(e.key), un = sel && dirty();
      if (e.group !== group) { group = e.group; out += '<h3 class="emailtpl-group">' + esc(group) + '</h3>'; }
      out += '<button type="button" class="emailtpl-item' + (sel ? ' is-selected' : '') + '" data-act="pick-email" data-key="' + e.key + '"' + (sel ? ' aria-current="true"' : '') + '><span class="emailtpl-symbol">' + ic(e.icon, 17) + '</span>' +
        '<span class="emailtpl-item-text">' + esc(e.name) + '<small class="' + (un ? 'is-unsaved' : off ? 'is-off' : own ? 'is-own' : '') + '">' + (un ? 'Unsaved changes' : off ? 'Switched off' : own ? 'Your version' : 'ORA default') + '</small></span></button>';
    });
    $('emailtplList').innerHTML = out + '</div>';
  }
  /* ---------------------------------------------------------------- 2. the editor */
  var TOOLS = [['bold', 'Bold', 'Bold'], ['italic', 'Italic', 'Italic'], ['underline', 'Underline', 'Underline'], 0, ['insertUnorderedList', 'List', 'Bulleted list'], ['insertOrderedList', 'ListOrdered', 'Numbered list'], 0,
    ['link', 'Link', 'Add a link'], ['removeFormat', 'RemoveFormatting', 'Clear formatting'], 0, ['undo', 'Undo2', 'Undo'], ['redo', 'Redo2', 'Redo']];
  function inputField(f, label, max, ph, insert) {
    return '<div class="emailtpl-field" data-wrap="' + f + '"><div class="emailtpl-labelrow"><label class="emailtpl-label" for="emailtpl_f_' + f + '">' + label + '</label>' + (insert ? insertBtn(f, label.toLowerCase()) : '') + '</div>' +
      '<input class="emailtpl-input" id="emailtpl_f_' + f + '" data-f="' + f + '" maxlength="' + max + '" placeholder="' + esc(ph) + '" value="' + esc(state.draft[f]) + '" autocomplete="off"><p class="emailtpl-err" data-err="' + f + '" role="alert"></p></div>';
  }
  function renderEditor(focusSel) {
    var e = emailOf(state.email), d = state.draft, el;
    $('emailtplEditor').innerHTML = '<div class="emailtpl-edhead"><span class="emailtpl-symbol is-big">' + ic(e.icon, 20) + '</span><div class="emailtpl-edhead-text"><div class="emailtpl-row"><h2>' + esc(e.name) + '</h2><span class="emailtpl-badge" id="emailtplBadge"></span></div><p>' + esc(e.when) + ', to ' + esc(e.to) + '.</p></div></div>' +
      '<div class="emailtpl-scroll emailtpl-form">' +
      sendBlock(e, d) + inputField('subject', 'Subject line', 200, 'The line shown in the inbox', true) +
      inputField('title', 'Heading', 140, 'The large line at the top of the email', true) +
      '<div class="emailtpl-field is-rich" data-wrap="body"><div class="emailtpl-labelrow"><span class="emailtpl-label" id="emailtplBodyLabel">Message</span></div><div class="emailtpl-rich">' +
        '<div class="emailtpl-tools" id="emailtplTools" data-for="emailtplBody" role="toolbar" aria-label="Message formatting">' + TOOLS.map(function (x) { return x ? ibtn(x[1], x[2], 'fmt', '', ' data-cmd="' + x[0] + '" aria-pressed="false"') : '<span class="emailtpl-sep"></span>'; }).join('') + insertBtn('body', 'message') + '</div>' +
        '<div class="emailtpl-body" id="emailtplBody" contenteditable="true" role="textbox" aria-multiline="true" aria-labelledby="emailtplBodyLabel" data-placeholder="Write your message\u2026">' + d.body + '</div></div>' +
        '<p class="emailtpl-hint">Enter starts a new paragraph. Insert field adds the guest name, dates and other booking details.</p><p class="emailtpl-err" data-err="body" role="alert"></p></div>' +
      '<fieldset class="emailtpl-also"><legend class="emailtpl-label">Also show in this email</legend>' +
        (e.blockOptional ? '<label class="emailtpl-choice"><input type="checkbox" data-f="details"' + (d.details ? ' checked' : '') + '><span>' + esc(e.blockName) + '</span></label>' : '') +
        '<div class="emailtpl-choicerow"><label class="emailtpl-choice"><input type="checkbox" id="emailtpl_f_policies" data-f="policies"' + (d.policies ? ' checked' : '') + '><span>Hotel policies<small class="is-below" id="emailtplPolNote"></small></span></label>' + btn('PenLine', 'Edit policies', 'policies', 'is-link is-small') + '</div>' +
        '<label class="emailtpl-choice"><input type="checkbox" data-f="contact"' + (d.contact ? ' checked' : '') + '><span>Hotel address, phone and email</span></label>' +
        '<p class="emailtpl-auto">' + ic('Info', 14) + '<span>' + (e.blockOptional ? 'The box is filled in by ORA PMS from the booking: ' : 'Always added by ORA PMS: ') + esc(e.blockAuto) + '.</span></p></fieldset>' +
      '<details class="emailtpl-more" id="emailtplCall"' + (d.cta || d.url ? ' open' : '') + '><summary>Add a button</summary>' + inputField('cta', 'Button text', 48, 'e.g. View directions') + inputField('url', 'Opens this address', 900, 'https://\u2026') + '</details></div>' +
      '<div class="emailtpl-edfoot">' + btn('RotateCcw', 'Restore default', 'restore', 'is-bare', ' id="emailtplRestore"') + '<span class="emailtpl-spacer"></span>' + btn('', 'Discard', 'discard', '', ' id="emailtplDiscard"') + btn('Save', 'Save changes', 'save', 'is-primary', ' id="emailtplSave"') + '</div>';
    paintState(); paintErrors(); paintTools(); paintSend(); paintPolNote();
    el = focusSel ? root.querySelector(focusSel) : null;
    if (el) { el.focus(); }
  }
  function sendBlock(e, d) {
    return '<div class="emailtpl-send" id="emailtplSend" role="group" aria-labelledby="emailtplSendTitle"><span class="emailtpl-label emailtpl-sendtitle" id="emailtplSendTitle">Sending</span>' +
      (e.fixed ? '<p class="emailtpl-auto">' + ic('Info', 14) + '<span>Always on: staff send it with the Send payment link button.</span></p>'
        : '<label class="emailtpl-sendrow"><input type="checkbox" role="switch" class="emailtpl-switch" id="emailtpl_f_on" data-f="on"' + (d.on ? ' checked' : '') + '><span><b>Send this email</b><small id="emailtplSendState"></small></span></label>') +
      '<div class="emailtpl-sendmore" id="emailtplSendMore">' +
      (e.hotel ? '<div class="emailtpl-field" data-wrap="extra"><div class="emailtpl-labelrow"><label class="emailtpl-label" for="emailtpl_f_extra">Also send to</label></div>' +
          '<input class="emailtpl-input" id="emailtpl_f_extra" data-f="extra" type="email" inputmode="email" maxlength="120" placeholder="Another email address (optional)" value="' + esc(d.extra) + '" autocomplete="off">' +
          '<p class="emailtpl-hint">' + (HOTEL.email ? esc(HOTEL.email) + ' always gets it.' : 'The hotel has no email address in Property Settings yet.') + '</p><p class="emailtpl-err" data-err="extra" role="alert"></p></div>'
        : '<label class="emailtpl-choice"><input type="checkbox" id="emailtpl_f_copy" data-f="copy"' + (d.copy ? ' checked' : '') + '><span>Also send a copy to the hotel <small>' + (HOTEL.email ? esc(HOTEL.email) : '(no address in Property Settings yet)') + '</small></span></label>') +
      '</div></div>';
  }
  function paintSend() {
    var e = emailOf(state.email), on = e.fixed || state.draft.on, st = $('emailtplSendState'), more = $('emailtplSendMore');
    if (st) { st.textContent = on ? 'On. ' + e.when + '.' : CONNECTED ? 'Off. Nobody gets this email.' : 'Off here. It is still sent: this page is not connected to the emails yet.'; }
    if (more) { more.classList.toggle('is-off', !on); each(more.querySelectorAll('input'), function (i) { i.disabled = !on; }); }
  }
  function paintPolNote() {
    var n = $('emailtplPolNote'), text = bodyTexts(state.policy).join(' ').replace(/\s+/g, ' ').trim();
    if (n) { n.textContent = text ? (text.length > 72 ? text.slice(0, 70).trim() + '\u2026' : text) : 'None yet. Add them with Edit policies.'; }
  }
  function paintState() {
    var d = dirty(), own = ownWords(state.email), off = isOff(state.email), badge = $('emailtplBadge'), small = root.querySelector('.emailtpl-item.is-selected small'), text = d ? 'Unsaved changes' : own ? 'Your version' : 'ORA default';
    if (!badge) { return; }
    badge.textContent = text; badge.className = 'emailtpl-badge' + (d ? ' is-warn' : own ? ' is-on' : '');
    if (small) { small.textContent = !d && off ? 'Switched off' : text; small.className = d ? 'is-unsaved' : off ? 'is-off' : own ? 'is-own' : ''; }
    $('emailtplSave').disabled = !d || state.saving; $('emailtplDiscard').disabled = !d || state.saving; $('emailtplRestore').disabled = (!own && !d) || state.saving;
  }
  function paintErrors() {
    var errs = state.tried ? errors() : {}, k;
    for (k in state.serverErrs) { if (!errs[k]) { errs[k] = state.serverErrs[k]; } }
    each(root.querySelectorAll('.emailtpl-form [data-wrap]'), function (w) {
      var f = w.getAttribute('data-wrap'), msg = w.querySelector('[data-err]'), text = errs[f] || '';
      w.classList.toggle('is-bad', !!text);
      if (msg && msg.textContent !== text) { msg.textContent = text; }
    });
  }
  function afterInput() { state.serverErrs = {}; paintPreview(); paintState(); paintErrors(); paintSend(); }
  /* the message box */
  function inBody(node) { var b = $('emailtplBody'); return !!b && !!node && b.contains(node); }
  function keepRange() { var s = window.getSelection(); if (s.rangeCount && inBody(s.getRangeAt(0).commonAncestorContainer)) { range = s.getRangeAt(0).cloneRange(); } }
  function restoreRange() {
    var b = $('emailtplBody'), s = window.getSelection();
    if (document.activeElement === b && s.rangeCount && inBody(s.getRangeAt(0).commonAncestorContainer)) { return; }
    b.focus(); s.removeAllRanges();
    if (range && inBody(range.commonAncestorContainer)) { s.addRange(range); } else { s.selectAllChildren(b); s.collapseToEnd(); }
  }
  function paintTools() {
    var s = window.getSelection(), node = s.rangeCount ? s.getRangeAt(0).commonAncestorContainer : null;
    each(root.querySelectorAll('.emailtpl-tools'), function (tools) {
      var box = $(tools.getAttribute('data-for')), live = !!box && !!node && box.contains(node);
      each(tools.querySelectorAll('[data-cmd]'), function (b) {
        var cmd = b.getAttribute('data-cmd'), on = false;
        if (live && /^(bold|italic|underline|insertUnorderedList|insertOrderedList)$/.test(cmd)) { try { on = document.queryCommandState(cmd); } catch (x) { on = false; } }
        b.classList.toggle('is-active', on); b.setAttribute('aria-pressed', String(on));
      });
    });
  }
  function syncBody() {
    var b = $('emailtplBody');
    state.draft.body = cleanHtml(b.innerHTML);
    if (!state.draft.body && b.innerHTML) { b.innerHTML = ''; }
    keepRange(); afterInput(); paintTools();
  }
  function textBefore(node, offset) { var r = document.createRange(); r.selectNodeContents($('emailtplBody')); r.setEnd(node, offset); return r.toString().length; }
  function textPoint(count, atStart) {
    var it = document.createTreeWalker($('emailtplBody'), NodeFilter.SHOW_TEXT), n, last = null, seen = 0;
    while ((n = it.nextNode())) {
      if (atStart ? seen + n.data.length > count : seen + n.data.length >= count) { return [n, count - seen]; }
      seen += n.data.length; last = n;
    }
    return last ? [last, last.data.length] : null;
  }
  function exec(cmd, val) {
    var s = window.getSelection(), keep = null, r, a, b;
    restoreRange();
    if (/^insert(Un)?orderedList$/.test(cmd) && s.rangeCount) { r = s.getRangeAt(0); keep = [textBefore(r.startContainer, r.startOffset), textBefore(r.endContainer, r.endOffset), r.startOffset === 0]; }
    document.execCommand(cmd, false, val === undefined ? null : val);
    if (keep) { a = textPoint(keep[0], keep[2]); b = keep[1] === keep[0] ? a : textPoint(keep[1], false); if (a && b) { s.setBaseAndExtent(a[0], a[1], b[0], b[1]); } }
    syncBody();
  }
  function askLink() {
    var picked = range ? range.toString() : '';
    openDlg('Add a link', '<div class="emailtpl-field"><div class="emailtpl-labelrow"><label class="emailtpl-label" for="emailtplLinkText">Words to show</label></div><input class="emailtpl-input" id="emailtplLinkText" maxlength="120" value="' + esc(picked) + '" placeholder="e.g. How to find us" autocomplete="off"' + (picked ? '' : ' data-focus') + '></div>' +
      '<div class="emailtpl-field" id="emailtplLinkWrap"><div class="emailtpl-labelrow"><label class="emailtpl-label" for="emailtplLinkUrl">Opens this address</label></div><input class="emailtpl-input" id="emailtplLinkUrl" maxlength="900" placeholder="https://\u2026" autocomplete="off"' + (picked ? ' data-focus' : '') + '>' +
      '<p class="emailtpl-hint">A web address that starts with https://, or mailto: or tel: for an email address or phone number.</p><p class="emailtpl-err" id="emailtplLinkErr" role="alert"></p></div>', { yes: 'Add link', icon: 'Link' }, function () {
      var url = safeHref($('emailtplLinkUrl').value), text = $('emailtplLinkText').value.trim() || $('emailtplLinkUrl').value.trim();
      if (!url) { $('emailtplLinkErr').textContent = 'Enter an address that starts with https://, mailto: or tel:'; $('emailtplLinkWrap').classList.add('is-bad'); $('emailtplLinkUrl').focus(); return false; }
      closeDlg(); exec('insertHTML', '<a href="' + esc(url) + '">' + esc(text) + '</a> '); return false;
    });
  }
  /* insert a field: one small panel under the box it belongs to */
  function closePop(refocus) {
    var p = $('emailtplPop'), b;
    if (!p) { return; }
    b = root.querySelector('[data-act="field-pop"][data-f="' + p.getAttribute('data-for') + '"]');
    p.parentNode.removeChild(p);
    if (b) { b.setAttribute('aria-expanded', 'false'); if (refocus) { b.focus(); } }
  }
  function openPop(f) {
    var was = $('emailtplPop'), same = was && was.getAttribute('data-for') === f, e, v, wrap, p, anchor;
    closePop(false);
    if (same) { return; }
    e = emailOf(state.email); v = SAMPLES[state.sample].values || {}; wrap = root.querySelector('[data-wrap="' + f + '"]'); p = document.createElement('div');
    p.className = 'emailtpl-pop'; p.id = 'emailtplPop'; p.setAttribute('data-for', f); p.setAttribute('role', 'group'); p.setAttribute('aria-label', 'Fields of this email');
    p.innerHTML = '<p>Pick a field. It goes where your cursor was, and becomes that booking\u2019s value in the real email.</p><div class="emailtpl-tokens">' +
      e.fields.map(function (f) { return '<button type="button" class="emailtpl-token" data-act="field-ins" data-k="' + esc(f.key) + '"><b>' + esc(f.label) + '</b><small>' + esc(v[f.key] || '{{' + f.key + '}}') + '</small></button>'; }).join('') + '</div>';
    wrap.appendChild(p);
    anchor = f === 'body' ? $('emailtplTools') : $('emailtpl_f_' + f);
    p.style.top = (anchor.offsetTop + anchor.offsetHeight + 4) + 'px';
    wrap.querySelector('[data-act="field-pop"]').setAttribute('aria-expanded', 'true');
    p.querySelector('button').focus({ preventScroll: true });
    p.scrollIntoView({ block: 'nearest' });
  }
  function insertField(k) {
    var p = $('emailtplPop'), f = p.getAttribute('data-for'), el, c, token = '{{' + k + '}}';
    closePop(false);
    if (f === 'body') { exec('insertText', token); return; }
    el = $('emailtpl_f_' + f); c = state.caret[f] || [el.value.length, el.value.length];
    el.focus();
    if (el.value.length - (c[1] - c[0]) + token.length > el.maxLength) { toast('This box is full. Remove some text first.'); return; }
    el.setRangeText(token, c[0], c[1], 'end');
    state.caret[f] = [el.selectionStart, el.selectionEnd];
    state.draft[f] = el.value;
    afterInput();
  }

  /* ---------------------------------------------------------------- 3. the preview
     The email is built by the server, by the same code that builds the real emails: what is shown here is
     what is sent. The page asks again a moment after the last change and never has two requests running. */
  function renderPreview() {
    $('emailtplPreview').innerHTML = '<div class="emailtpl-phead"><h2>Live preview</h2><label class="emailtpl-sampler"><span>Sample:</span><select class="emailtpl-select is-bare" id="emailtplSample" aria-label="Sample booking shown in the preview">' + SAMPLES.map(function (b, i) { return opt(i, b.name + (b.about ? ', ' + b.about : ''), state.sample); }).join('') + '</select></label>' +
      '<span class="emailtpl-spacer"></span><span id="emailtplDevices">' + devices('device') + '</span>' + btn('Eye', 'Full preview', 'full', 'is-small') + '</div>' +
      '<div class="emailtpl-meta"><div class="emailtpl-meta-lines"><div><span>Subject</span><b id="emailtplSubject"></b></div><div><span>From</span><span id="emailtplFrom"></span></div><div><span>To</span><span id="emailtplTo"></span></div><div id="emailtplCopyRow" hidden><span>Copy</span><span id="emailtplCopy"></span></div></div>' + btn('Send', 'Send test', 'test', 'is-small', ' title="Send a test email to yourself"') + '</div>' +
      '<div class="emailtpl-offnote" id="emailtplOffNote" role="status" hidden>' + ic('Info', 15) + '<span>' + (CONNECTED ? 'Switched off. This email is not sent until you switch it on under Sending.' : 'Switched off here. It is still sent: this page is not connected to the emails yet.') + '</span></div>' +
      '<div class="emailtpl-scroll emailtpl-stage" id="emailtplStage"><div class="emailtpl-headbar"><span>' + ic('Palette', 14) + 'Same for every email:</span><div class="emailtpl-row">' + btn('ScrollText', 'Edit policies', 'policies', 'is-small') + btn('PenLine', 'Edit header', 'head', 'is-small') + '</div></div><div class="emailtpl-paper is-empty" id="emailtplPaper">Loading the preview\u2026</div></div>';
    paintPreview(true);
  }
  function fit(paper, holder, pad) {
    var w = state.device === 'phone' ? 360 : 620;
    paper.style.width = w + 'px';
    paper.style.zoom = String(Math.max(.3, Math.min(1, (holder.clientWidth - pad) / w)).toFixed(3));
  }
  var pv = { timer: 0, running: false, again: false, late: 0 };
  function paintPreview(now) {
    var paper = $('emailtplPaper'), stage = $('emailtplStage'), e = emailOf(state.email), t = state.draft;
    if (!paper) { return; }
    $('emailtplOffNote').hidden = e.fixed || t.on;
    fit(paper, stage, stage.clientWidth > 500 ? 36 : 16);
    window.clearTimeout(pv.timer);
    pv.timer = window.setTimeout(askPreview, now ? 0 : 220);
  }
  function previewRequest(mark) { return { key: state.email, content: state.draft, sample: state.sample, compact: state.device === 'phone', part: 'mail', mark: !!mark }; }
  function showMail(res, e) {
    var paper = $('emailtplPaper'), stage = $('emailtplStage'), top;
    if (!paper) { return; }
    top = stage.scrollTop;
    state.subject = res.subject || '';
    if (res.subject) { $('emailtplSubject').textContent = res.subject; } else { $('emailtplSubject').innerHTML = '<i>No subject yet</i>'; }
    if (res.from) { $('emailtplFrom').textContent = res.from; } else { $('emailtplFrom').innerHTML = '<i>No sender is set up for this hotel yet</i>'; }
    $('emailtplTo').textContent = (res.to || '') + (e.hotel ? (res.to ? ' (the hotel\u2019s own address)' : 'The hotel has no email address yet') : '');
    $('emailtplCopyRow').hidden = !res.copy; $('emailtplCopy').textContent = res.copy || '';
    paper.classList.remove('is-empty');
    paper.innerHTML = res.html || '';          /* built and made safe by the server */
    stage.scrollTop = top;
  }
  function askPreview() {
    var req, e, paper = $('emailtplPaper');
    if (!paper) { return; }
    if (pv.running) { pv.again = true; return; }
    pv.running = true; pv.again = false;
    req = previewRequest(true); e = emailOf(req.key);
    pv.late = window.setTimeout(function () { paper.classList.add('is-late'); }, 700);
    send('/Preview', req).then(function (res) {
      if (state.email !== req.key) { return; }                /* the answer of an email that is no longer open */
      if (res && res.ok !== false) { showMail(res, e); }
      else if (paper.classList.contains('is-empty')) { paper.textContent = (res && res.message) || 'The preview could not be built. Try again.'; }
    }).catch(function (x) {
      if (paper.classList.contains('is-empty')) { paper.textContent = 'The preview could not be loaded. ' + problem(x); }
    }).then(function () {
      pv.running = false; window.clearTimeout(pv.late); paper.classList.remove('is-late');
      if (pv.again) { askPreview(); } else { root.setAttribute('data-preview', String((+root.getAttribute('data-preview') || 0) + 1)); }
    });
  }
  /* ---------------------------------------------------------------- dialogs and toast */
  var dlg = $('emailtplDlg'), onYes = null, toastTimer = 0;
  function toast(text) { var t = $('emailtplToast'); t.textContent = text; t.hidden = false; window.clearTimeout(toastTimer); toastTimer = window.setTimeout(function () { t.hidden = true; }, 4500); }
  function openDlg(title, body, foot, yes, cls) {
    var first;
    onYes = yes || null;
    dlg.className = 'emailtpl-dialog' + (cls ? ' ' + cls : '');
    dlg.innerHTML = '<div class="emailtpl-dh"><h2 id="emailtplDlgTitle">' + esc(title) + '</h2>' + ibtn('X', 'Close', 'dlg-close') + '</div><div class="emailtpl-db" id="emailtplDlgBody">' + body + '</div>' +
      (foot ? '<div class="emailtpl-df">' + (foot.left || '') + (foot.left ? '<span class="emailtpl-spacer"></span>' : '') + btn('', foot.no || 'Cancel', 'dlg-close') + btn(foot.icon || '', foot.yes, 'dlg-yes', foot.cls || 'is-primary') + '</div>' : '');
    if (!dlg.open) { dlg.showModal(); }
    first = dlg.querySelector('[data-focus]') || dlg.querySelector('[data-act="dlg-yes"]') || dlg.querySelector('[data-act="dlg-close"]');
    first.focus();
  }
  /* the button of a dialog while the server is asked: no second click */
  function busyYes(on) { var b = dlg.querySelector('[data-act="dlg-yes"]'); if (b) { b.disabled = !!on; b.classList.toggle('is-busy', !!on); } }
  function dropHead() { var h = state.head; if (h) { if (h.logoUrl) { URL.revokeObjectURL(h.logoUrl); } if (h.bannerUrl) { URL.revokeObjectURL(h.bannerUrl); } } state.head = null; }
  function closeDlg() { onYes = null; dropHead(); state.pol = null; state.full = false; if (dlg.open) { dlg.close(); } }
  dlg.addEventListener('close', function () { if (!dlg.open) { onYes = null; dropHead(); state.pol = null; state.full = false; } });
  dlg.addEventListener('click', function (ev) { if (ev.target === dlg) { closeDlg(); } });
  function leave(go) {
    if (!dirty()) { go(); return; }
    openDlg('Leave without saving?', '<p>Your changes to \u201c' + esc(emailOf(state.email).name) + '\u201d have not been saved.</p>', { yes: 'Discard changes', no: 'Keep editing', cls: 'is-warn' }, function () { closeDlg(); go(); return false; });
  }
  /* ---------------------------------------------------------------- header and colours (one for every email) */
  function thumb(s, b) {
    var c = b.color, a = b.accent, on = textOn(c), lines = '<rect x="10" y="42" width="76" height="2.4" rx="1.2" fill="#d5dde6"/><rect x="10" y="48" width="56" height="2.4" rx="1.2" fill="#d5dde6"/>', head = '<rect x="10" y="33" width="40" height="4.4" rx="2" fill="' + (on === '#ffffff' ? c : '#25394c') + '"/>';
    if (s === 'classic') { return '<svg class="emailtpl-thumb" viewBox="0 0 96 58" aria-hidden="true"><rect width="96" height="2.5" fill="' + a + '"/><rect y="2.5" width="96" height="31" fill="' + c + '"/><rect x="9" y="8" width="22" height="3" rx="1.5" fill="' + on + '" opacity=".75"/><rect x="9" y="20" width="46" height="5.5" rx="2" fill="' + on + '"/>' + lines + '</svg>'; }
    if (s === 'none') { return '<svg class="emailtpl-thumb" viewBox="0 0 96 58" aria-hidden="true"><rect x="10" y="12" width="44" height="5" rx="2" fill="' + (on === '#ffffff' ? c : '#25394c') + '"/><rect x="10" y="24" width="76" height="2.4" rx="1.2" fill="#d5dde6"/><rect x="10" y="30" width="68" height="2.4" rx="1.2" fill="#d5dde6"/><rect x="10" y="36" width="72" height="2.4" rx="1.2" fill="#d5dde6"/>' + lines + '</svg>'; }
    if (s === 'banner') { return '<svg class="emailtpl-thumb" viewBox="0 0 96 58" aria-hidden="true"><rect width="96" height="27" fill="#c9d8e6"/><circle cx="74" cy="9" r="4" fill="#f4f8fb"/><path d="M0 27l22-15 15 10 12-7 20 12z" fill="#8fa9c1"/><path d="M40 27l24-13 32 13z" fill="#aabfd3"/>' + head + lines + '</svg>'; }
    return '<svg class="emailtpl-thumb" viewBox="0 0 96 58" aria-hidden="true"><rect width="96" height="25" fill="' + c + '"/><rect y="25" width="96" height="2" fill="' + a + '"/><rect x="33" y="9" width="30" height="3.4" rx="1.7" fill="' + on + '"/><rect x="41" y="15.5" width="14" height="2" rx="1" fill="' + on + '" opacity=".6"/>' +
      (s === 'skyline' ? '<g fill="none" stroke="' + on + '" stroke-width=".9" opacity=".55"><path d="M4 25V13l5-3.5 5 3.5v12M16 25v-8l4-2.5 4 2.5v8M7 16v3M11 16v3M19.5 19v3"/><path d="M92 25V13l-5-3.5-5 3.5v12M80 25v-8l-4-2.5-4 2.5v8M89 16v3M85 16v3M76.5 19v3"/></g>' : '') + head + lines + '</svg>';
  }
  /* the header being tried out: the saved one plus, while the dialog is open, a picture that is chosen but not sent yet */
  function ownUpload(path) { return /^uploads\/email-templates\//.test(String(path || '')); }
  function assetUrl(path) {
    path = String(path || '');
    if (!path) { return ''; }
    return /^https?:\/\//i.test(path) ? path : SITE.replace(/\/+$/, '') + '/' + path.replace(/^[~.\/]+/, '').split('/').map(encodeURIComponent).join('/');
  }
  function logoSrc(h) { return h.logo === 'upload' ? (h.logoUrl || (ownUpload(h.logoPath) ? assetUrl(h.logoPath) : '')) : PROPERTY_LOGO.url; }
  function hasBanner(h) { return !!h.bannerBlob || !!h.bannerPath; }
  function headBody() {
    var h = state.head, band = h.style === 'skyline' || h.style === 'band' || h.style === 'classic', hasLogo = h.logo !== 'name', uploaded = h.logo === 'upload', src = logoSrc(h);
    function sw(list, cur, name, word) {
      return '<div class="emailtpl-palette">' + list.map(function (c) { var on = c.toLowerCase() === cur.toLowerCase(); return '<button type="button" class="emailtpl-swatch' + (on ? ' is-active' : '') + '" style="background:' + c + '" data-act="swatch" data-b="' + name + '" data-v="' + c + '" aria-label="' + word + ' ' + c + '" aria-pressed="' + on + '"></button>'; }).join('') +
        '<input type="color" class="emailtpl-color" data-b="' + name + '" value="' + esc(cur) + '" aria-label="Choose another ' + word.toLowerCase() + '"><small class="emailtpl-hex" data-hex="' + name + '">' + esc(cur) + '</small></div>';
    }
    function seg(v, label, on) { return '<button type="button" data-act="logo-mode" data-v="' + v + '" class="' + (on ? 'is-active' : '') + '" aria-pressed="' + on + '">' + label + '</button>'; }
    return '<div class="emailtpl-headpreview" id="emailtplHeadPreview"></div>' +
      '<div class="emailtpl-field"><div class="emailtpl-labelrow"><span class="emailtpl-label">Style</span></div><div class="emailtpl-styles">' +
      STYLES.map(function (s) { var on = s[0] === h.style; return '<button type="button" class="emailtpl-style' + (on ? ' is-active' : '') + '" data-act="style" data-v="' + s[0] + '" aria-pressed="' + on + '"><span data-thumb="' + s[0] + '">' + thumb(s[0], h) + '</span>' + s[1] + '</button>'; }).join('') + '</div></div>' +
      (band ? '<div class="emailtpl-field"><div class="emailtpl-labelrow"><span class="emailtpl-label">Show</span></div><div class="emailtpl-seg" role="group" aria-label="Show at the top of the email">' + seg('name', 'Hotel name', !hasLogo) + seg('logo', 'Logo', hasLogo) + '</div>' +
          (hasLogo ? '<div class="emailtpl-logoarea">' + (src ? '<img src="' + esc(src) + '" alt="Logo used in the emails">' : '') + '<div class="emailtpl-logoinfo"><b>' + (uploaded ? 'Your uploaded logo' : PROPERTY_LOGO.found ? 'Property logo' : 'No property logo yet') + '</b><small>' + (uploaded ? 'Used in emails only.' : PROPERTY_LOGO.found ? 'From Property Settings.' : 'Upload a logo here, or add one in Property Settings.') + '</small></div>' +
            btn('Upload', uploaded ? 'Replace' : PROPERTY_LOGO.found ? 'Upload another' : 'Upload a logo', 'pick-file', 'is-small', ' data-v="logo"') + (uploaded && PROPERTY_LOGO.found ? btn('', 'Use property logo', 'logo-property', 'is-bare is-small') : '') + '</div>' +
            '<p class="emailtpl-hint">' + (!uploaded && PROPERTY_LOGO.warning ? esc(PROPERTY_LOGO.warning) : 'PNG or JPG. A large picture is made smaller for you.') + '</p>'
          : '<div class="emailtpl-two"><div class="emailtpl-field"><div class="emailtpl-labelrow"><label class="emailtpl-label" for="emailtplHeadName">Hotel name</label></div><input class="emailtpl-input" id="emailtplHeadName" data-b="name" maxlength="60" value="' + esc(h.name) + '" autocomplete="off"></div>' +
            (h.style === 'classic' ? '' : '<div class="emailtpl-field"><div class="emailtpl-labelrow"><label class="emailtpl-label" for="emailtplHeadSecond">Second line</label></div><input class="emailtpl-input" id="emailtplHeadSecond" data-b="second" maxlength="70" placeholder="Optional" value="' + esc(h.second) + '" autocomplete="off"></div>') + '</div>') + '</div>'
        : h.style === 'banner' ? '<div class="emailtpl-field"><div class="emailtpl-labelrow"><span class="emailtpl-label">Banner picture</span></div><div class="emailtpl-logoarea"><div class="emailtpl-logoinfo"><b>' + (hasBanner(h) ? 'Your banner is in place' : 'No banner yet') + '</b><small>A wide picture, ideally 1240 \u00d7 280. It takes the place of the hotel name and logo.</small></div>' +
            btn('Upload', hasBanner(h) ? 'Replace banner' : 'Upload banner', 'pick-file', 'is-small', ' data-v="banner"') + '</div><p class="emailtpl-hint">PNG or JPG. A large picture is made smaller for you.</p></div>'
        : '<p class="emailtpl-hint">The email starts with your heading and message.</p>') +
      '<div class="emailtpl-field"><div class="emailtpl-labelrow"><span class="emailtpl-label">Brand colour</span><small class="emailtpl-hex">' + (band ? 'Header band, heading and buttons' : 'Heading and buttons') + '</small></div>' + sw(COLORS, h.color, 'color', 'Brand colour') + '</div>' +
      (band ? '<div class="emailtpl-field"><div class="emailtpl-labelrow"><span class="emailtpl-label">Accent line</span></div>' + sw(ACCENTS, h.accent, 'accent', 'Accent colour') + '</div>' : '') +
      '<p class="emailtpl-err" id="emailtplHeadErr" role="alert"></p>';
  }
  function brandOut(h) { return { style: h.style, name: h.name, second: h.second, logo: h.logo, color: h.color, accent: h.accent }; }
  var hp = { timer: 0, seq: 0 };
  function paintHead() {
    var h = state.head, box = $('emailtplHeadPreview'), seq;
    if (!h || !box) { return; }
    ['color', 'accent'].forEach(function (n) {
      var hex = dlg.querySelector('[data-hex="' + n + '"]'), inp = dlg.querySelector('input.emailtpl-color[data-b="' + n + '"]');
      if (hex) { hex.textContent = h[n]; }
      if (inp && inp.value.toLowerCase() !== h[n].toLowerCase()) { inp.value = h[n]; }
      each(dlg.querySelectorAll('.emailtpl-swatch[data-b="' + n + '"]'), function (s) { var on = s.getAttribute('data-v').toLowerCase() === h[n].toLowerCase(); s.classList.toggle('is-active', on); s.setAttribute('aria-pressed', String(on)); });
    });
    each(dlg.querySelectorAll('[data-thumb]'), function (t) { t.innerHTML = thumb(t.getAttribute('data-thumb'), h); });
    seq = ++hp.seq;
    window.clearTimeout(hp.timer);
    if (h.style === 'none') { box.textContent = 'No header: the email starts with the heading.'; return; }
    if (h.style === 'banner' && !hasBanner(h)) { box.textContent = 'Your banner picture will appear here.'; return; }
    hp.timer = window.setTimeout(function () {
      var req = previewRequest(true);
      if (!state.head) { return; }
      req.part = 'head'; req.compact = false; req.brand = brandOut(h);
      req.pendingLogo = h.logo === 'upload' && !!h.logoBlob; req.pendingLogoWidth = h.logoW || 0; req.pendingLogoHeight = h.logoH || 0; req.pendingBanner = !!h.bannerBlob;
      send('/Preview', req).then(function (res) {
        var live = $('emailtplHeadPreview');
        if (seq !== hp.seq || !state.head || !live) { return; }
        if (!res || res.ok === false || !res.html) { live.textContent = 'The header could not be shown. It can still be saved.'; return; }
        live.innerHTML = res.html;             /* built and made safe by the server */
        each(live.querySelectorAll('[data-head]'), function (n) { n.removeAttribute('data-head'); n.removeAttribute('title'); });
        each(live.querySelectorAll('img[data-et-img]'), function (img) {
          var kind = img.getAttribute('data-et-img');
          if (kind === 'logo' && req.pendingLogo && state.head.logoUrl) { img.src = state.head.logoUrl; }
          if (kind === 'banner' && req.pendingBanner && state.head.bannerUrl) { img.src = state.head.bannerUrl; }
        });
      }).catch(function () { var live = $('emailtplHeadPreview'); if (seq === hp.seq && live) { live.textContent = 'The header could not be shown just now.'; } });
    }, 140);
  }
  function drawHead(focusSel) { var el; $('emailtplDlgBody').innerHTML = headBody(); paintHead(); el = focusSel ? dlg.querySelector(focusSel) : null; if (el) { el.focus(); } }
  function headError(msg) { var el = $('emailtplHeadErr'); if (el) { el.textContent = msg; el.scrollIntoView({ block: 'nearest' }); } }
  function saveHead() {
    var hd = state.head, band = hd.style === 'skyline' || hd.style === 'band' || hd.style === 'classic', fd;
    if (hd.style === 'banner' && !hasBanner(hd)) { headError('Upload a banner picture, or choose another style.'); return false; }
    if (band && hd.logo === 'name' && !hd.name.trim()) { headError('Enter the hotel name, or show the logo.'); return false; }
    if (band && hd.logo === 'property' && !PROPERTY_LOGO.found) { headError('No logo was found in Property Settings. Upload one here, or show the hotel name.'); return false; }
    if (band && hd.logo === 'upload' && !hd.logoBlob && !ownUpload(hd.logoPath)) { headError('Upload a logo, or show the hotel name.'); return false; }
    fd = new FormData();
    fd.append('style', hd.style); fd.append('name', hd.name); fd.append('second', hd.second); fd.append('logo', hd.logo); fd.append('color', hd.color); fd.append('accent', hd.accent);
    if (band && hd.logo === 'upload' && hd.logoBlob) { fd.append('logoFile', hd.logoBlob, 'logo.png'); }
    if (hd.style === 'banner' && hd.bannerBlob) { fd.append('bannerFile', hd.bannerBlob, 'banner.jpg'); }
    busyYes(true); headError('');
    send('/SaveHeader', fd, true).then(function (res) {
      if (res && res.ok && res.brand) {
        /* saved on the server, whether or not the dialog is still open */
        state.brand = res.brand; state.active = true;
        if (state.head === hd) { closeDlg(); }
        paintStrip(); paintPreview(true); toast(res.message || 'Header saved.');
      } else if (state.head === hd) { busyYes(false); headError((res && res.errors && res.errors.head) || (res && res.message) || 'The header could not be saved. Try again.'); }
    }).catch(function (e) { if (state.head === hd) { busyYes(false); headError(problem(e)); } });
    return false;
  }
  function openHead() {
    var h = copy(state.brand);
    openDlg('Email header and colours', '', { yes: 'Save header', icon: 'Check', left: btn('RotateCcw', 'ORA default', 'head-reset', 'is-bare is-small', ' title="Back to the ORA default header"') }, saveHead, 'is-wide');
    state.head = h;
    drawHead('.emailtpl-style.is-active');
  }
  function resetHead() {
    var d = copy(DATA.brandDefault || {}), was = state.brand;
    dropHead();
    /* the pictures already saved stay on file on the server, so they stay within reach here too */
    d.bannerPath = was.bannerPath || ''; if (ownUpload(was.logoPath)) { d.logoPath = was.logoPath; d.logoWidth = was.logoWidth; d.logoHeight = was.logoHeight; }
    state.head = d; drawHead('.emailtpl-style.is-active');
  }
  function takeFile(input) {
    var f = input.files[0], what = state.uploadFor, url, img;
    input.value = '';
    if (!f || !state.head) { return; }
    if (!/^image\/(png|jpeg)$/.test(f.type) || f.size > 8 * 1024 * 1024) { headError('Choose a PNG or JPG picture of up to 8 MB.'); return; }
    url = URL.createObjectURL(f); img = new Image();
    img.onload = function () {
      var scale, c;
      URL.revokeObjectURL(url);
      if (!state.head) { return; }
      if (what === 'banner' && img.width < img.height * 1.6) { headError('Choose a wide picture: at least 1.6 times as wide as it is tall.'); return; }
      scale = Math.min(1, (what === 'logo' ? 420 : 1240) / img.width, (what === 'logo' ? 160 : 700) / img.height);
      c = document.createElement('canvas'); c.width = Math.max(1, Math.round(img.width * scale)); c.height = Math.max(1, Math.round(img.height * scale));
      c.getContext('2d').drawImage(img, 0, 0, c.width, c.height);
      c.toBlob(function (blob) {
        var h = state.head;
        if (!h) { return; }
        if (!blob) { headError('This picture could not be opened. Choose another one.'); return; }
        if (what === 'logo') {
          if (h.logoUrl) { URL.revokeObjectURL(h.logoUrl); }
          h.logo = 'upload'; h.logoBlob = blob; h.logoUrl = URL.createObjectURL(blob); h.logoW = c.width; h.logoH = c.height;
        } else {
          if (h.bannerUrl) { URL.revokeObjectURL(h.bannerUrl); }
          h.bannerBlob = blob; h.bannerUrl = URL.createObjectURL(blob);
        }
        drawHead('[data-act="pick-file"]');
      }, what === 'logo' ? 'image/png' : 'image/jpeg', .86);
    };
    img.onerror = function () { URL.revokeObjectURL(url); headError('This picture could not be opened. Choose another one.'); };
    img.src = url;
  }
  function setStyle(s) {
    var h = state.head, old = PALETTE[h.style], next = PALETTE[s];
    if (h.color.toLowerCase() === old[0].toLowerCase() && h.accent.toLowerCase() === old[1].toLowerCase()) { h.color = next[0]; h.accent = next[1]; }
    h.style = s; drawHead('[data-act="style"][data-v="' + s + '"]');
  }

  /* ---------------------------------------------------------------- hotel policies (one text for every email) */
  function polCount() { return bodyTexts(state.pol).join('').length; }
  var pp = { timer: 0, seq: 0 };
  function paintPol() {
    var n = polCount(), c = $('emailtplPolCount'), seq = ++pp.seq, req;
    c.textContent = n + ' of ' + POLICY_MAX + ' characters'; c.classList.toggle('is-over', n > POLICY_MAX);
    window.clearTimeout(pp.timer);
    pp.timer = window.setTimeout(function () {
      if (state.pol === null) { return; }
      req = previewRequest(false); req.part = 'policies'; req.compact = false; req.policies = state.pol;
      send('/Preview', req).then(function (res) {
        var box = $('emailtplPolPreview');
        if (seq !== pp.seq || state.pol === null || !box) { return; }
        if (res && res.ok !== false && res.html) { box.innerHTML = res.html; }      /* built and made safe by the server */
        else { box.textContent = 'This part could not be shown just now. It can still be saved.'; }
      }).catch(function () { var box = $('emailtplPolPreview'); if (seq === pp.seq && box) { box.textContent = 'This part could not be shown just now.'; } });
    }, 160);
  }
  function syncPol() {
    var box = $('emailtplPolBody');
    state.pol = cleanPolicy(box.innerHTML);
    if (!state.pol && box.innerHTML) { box.innerHTML = ''; }
    if (polCount() <= POLICY_MAX) { box.closest('.emailtpl-field').classList.remove('is-bad'); $('emailtplPolErr').textContent = ''; }
    paintPol(); paintTools();
  }
  function polError(msg) { var box = $('emailtplPolBody'); if (!box) { return; } $('emailtplPolErr').textContent = msg; box.closest('.emailtpl-field').classList.toggle('is-bad', !!msg); }
  function savePolicies() {
    var text = state.pol;
    if (polCount() > POLICY_MAX) { polError('This is too long for an email. Shorten it to ' + POLICY_MAX + ' characters or fewer.'); $('emailtplPolBody').focus(); return false; }
    busyYes(true); polError('');
    send('/SavePolicies', { html: text }).then(function (res) {
      var open = state.pol !== null && !!$('emailtplPolBody');
      if (res && res.ok) {
        /* saved on the server, whether or not the dialog is still open */
        state.policy = cleanPolicy(res.policies || ''); state.active = true;
        if (open) { closeDlg(); }
        paintStrip(); paintPreview(true); paintPolNote(); toast(res.message || 'Policies saved.');
      } else if (open) { busyYes(false); polError((res && res.errors && res.errors.policies) || (res && res.message) || 'The policies could not be saved. Try again.'); }
    }).catch(function (e) { if (state.pol !== null && $('emailtplPolBody')) { busyYes(false); polError(problem(e)); } });
    return false;
  }
  function openPolicies() {
    var bar = [['bold', 'Bold', 'Bold'], ['italic', 'Italic', 'Italic'], ['underline', 'Underline', 'Underline'], 0, ['undo', 'Undo2', 'Undo'], ['redo', 'Redo2', 'Redo']], box, sel;
    openDlg('Hotel policies', '<p>Write your check-in and check-out times, cancellation terms and house rules as a short text. It is written once for ' + esc(HOTEL.name) + ' and shown at the bottom of every email that has Hotel policies ticked.</p>' +
      '<div class="emailtpl-field is-rich"><div class="emailtpl-labelrow"><span class="emailtpl-label" id="emailtplPolLabel">Policies</span></div><div class="emailtpl-rich emailtpl-polbox">' +
        '<div class="emailtpl-tools" id="emailtplPolTools" data-for="emailtplPolBody" role="toolbar" aria-label="Policies formatting">' + bar.map(function (x) { return x ? ibtn(x[1], x[2], 'pfmt', '', ' data-cmd="' + x[0] + '" aria-pressed="false"') : '<span class="emailtpl-sep"></span>'; }).join('') + '</div>' +
        '<div class="emailtpl-body" id="emailtplPolBody" contenteditable="true" role="textbox" aria-multiline="true" aria-labelledby="emailtplPolLabel" data-placeholder="e.g. Check-in is from 3:00 pm and check-out is by 11:00 am. Free cancellation up to 48 hours before arrival.">' + state.policy + '</div></div>' +
        '<div class="emailtpl-polmeta"><span>Enter starts a new paragraph.</span><span class="emailtpl-count" id="emailtplPolCount"></span></div><p class="emailtpl-err" id="emailtplPolErr" role="alert"></p></div>' +
      '<div class="emailtpl-field"><div class="emailtpl-labelrow"><span class="emailtpl-label">At the bottom of the email</span></div><div class="emailtpl-polpreview" id="emailtplPolPreview"></div></div>',
      { yes: 'Save policies', icon: 'Check' }, savePolicies, 'is-wide');
    state.pol = state.policy;
    box = $('emailtplPolBody'); box.focus(); sel = window.getSelection(); sel.selectAllChildren(box); sel.collapseToEnd();
    paintPol(); paintTools();
  }

  /* ---------------------------------------------------------------- what the buttons do */
  function goEmail(k) { load(k); renderList(); renderEditor(); paintPreview(true); root.querySelector('.emailtpl-item.is-selected').focus(); }
  function showFirstError(errs) {
    var first = Object.keys(errs)[0], el;
    if (!first) { return; }
    if (first === 'cta' || first === 'url') { $('emailtplCall').open = true; }
    el = first === 'body' ? $('emailtplBody') : $('emailtpl_f_' + first);
    if (el) { el.focus(); el.scrollIntoView({ block: 'nearest' }); }
  }
  function valid(doing) {
    var errs;
    state.tried = true; errs = errors();
    if (!Object.keys(errs).length) { return true; }
    paintErrors(); showFirstError(errs);
    toast(doing + ' Check the box marked in red.'); return false;
  }
  /* the editor after the server has answered: its copy of the template is the saved one */
  function adopt(k, saved) {
    var d, body = $('emailtplBody');
    if (saved) { state.saved[k] = tidy(saved); } else { delete state.saved[k]; }
    if (state.email !== k) { renderList(); return; }
    d = state.saved[k] ? copy(state.saved[k]) : def(k);
    state.draft = d; state.base = JSON.stringify(d); state.tried = false; state.serverErrs = {};
    if (!body || cleanHtml(body.innerHTML) !== d.body) { renderEditor(); }
    else {
      ['subject', 'title', 'cta', 'url', 'extra'].forEach(function (f) { var el = $('emailtpl_f_' + f); if (el && el.value !== d[f]) { el.value = d[f]; } });
      each(root.querySelectorAll('.emailtpl-form input[type="checkbox"][data-f]'), function (c) { c.checked = !!d[c.getAttribute('data-f')]; });
    }
    renderList(); paintState(); paintErrors(); paintSend(); paintPreview(true);
  }
  function setSaving(on) { state.saving = !!on; var b = $('emailtplSave'); if (b) { b.classList.toggle('is-busy', !!on); } paintState(); }
  function save() {
    var k = state.email;
    if (state.saving || !valid('Not saved.')) { return; }
    setSaving(true);
    send('/Save', { key: k, content: state.draft }).then(function (res) {
      setSaving(false);
      if (res && res.ok) { state.active = true; paintStrip(); adopt(k, res.saved); toast(res.message || 'Saved.'); return; }
      if (res && res.errors && Object.keys(res.errors).length && state.email === k) {
        state.serverErrs = res.errors; paintErrors(); showFirstError(res.errors); toast('Not saved. Check the box marked in red.'); return;
      }
      toast((res && res.message) || 'Not saved. Try again.');
    }).catch(function (e) { setSaving(false); toast('Not saved. ' + problem(e)); });
  }
  function askRestore() {
    var k = state.email, e = emailOf(k);
    openDlg('Go back to the ORA default?', '<p>Your own words for <b>' + esc(e.name) + '</b> are removed and the ORA default is used again. The header, colours and Sending settings stay as they are.</p><p class="emailtpl-err" id="emailtplAskErr" role="alert"></p>', { yes: 'Restore default', icon: 'RotateCcw', cls: 'is-warn' }, function () {
      if (!state.saved[k]) { closeDlg(); goEmail(k); toast('\u201c' + e.name + '\u201d is back on the ORA default.'); return false; }      /* nothing is saved yet: only the unsaved words go */
      busyYes(true);
      send('/Restore', { key: k }).then(function (res) {
        var err = $('emailtplAskErr');
        if (res && res.ok) { if (err) { closeDlg(); } adopt(k, res.saved); if (state.email === k) { renderEditor(); } toast(res.message || 'Restored.'); }
        else if (err) { busyYes(false); err.textContent = (res && res.message) || 'That could not be done. Try again.'; }
      }).catch(function (x) { var err = $('emailtplAskErr'); if (err) { busyYes(false); err.textContent = problem(x); } });
      return false;
    });
  }
  function askTest() {
    var e = emailOf(state.email), k = state.email;
    if (!valid('No test sent.')) { return; }
    openDlg('Send a test email', '<p>\u201c' + esc(e.name) + '\u201d exactly as in the preview' + (dirty() ? ', with your unsaved changes,' : '') + ' is sent to this address only. It uses the sample booking of ' + esc(SAMPLES[state.sample].name) + '.</p>' +
      '<div class="emailtpl-field" id="emailtplTestWrap"><div class="emailtpl-labelrow"><label class="emailtpl-label" for="emailtplTestTo">Send to</label></div><input class="emailtpl-input" id="emailtplTestTo" type="email" maxlength="120" value="' + esc(DATA.testTo || '') + '" autocomplete="off" data-focus><p class="emailtpl-err" id="emailtplTestErr" role="alert"></p></div>' +
      (DATA.picturesReachable === false ? '<p class="emailtpl-fine" id="emailtplTestNote">This copy of ORA PMS is open on an address that mail programs cannot reach (such as localhost), so the email goes out with the plain header, without its pictures. Opened from the site\u2019s real address, it goes out as in the preview.</p>' : ''), { yes: 'Send test', icon: 'Send' }, function () {
      var to = $('emailtplTestTo').value.trim();
      function fail(msg) { var el = $('emailtplTestErr'); if (!el) { return; } busyYes(false); el.textContent = msg; $('emailtplTestWrap').classList.add('is-bad'); $('emailtplTestTo').focus(); }
      if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(to)) { fail('Enter one email address.'); return false; }
      busyYes(true); $('emailtplTestErr').textContent = ''; $('emailtplTestWrap').classList.remove('is-bad');
      send('/SendTest', { key: k, content: state.draft, sample: state.sample, to: to }).then(function (res) {
        var here = !!$('emailtplTestErr');
        if (res && res.ok) { if (here) { closeDlg(); } toast(res.message || 'Test sent to ' + to + '.'); return; }
        if (res && res.errors && res.errors.to) { fail(res.errors.to); return; }
        if (res && res.errors && Object.keys(res.errors).length) { if (here) { closeDlg(); } if (state.email === k) { state.tried = true; state.serverErrs = res.errors; paintErrors(); showFirstError(res.errors); } toast('No test sent. Check the box marked in red.'); return; }
        fail((res && res.message) || 'The test could not be sent. Try again.');
      }).catch(function (x) { fail(problem(x)); });
      return false;
    });
  }
  function fullBody() {
    return '<div class="emailtpl-fullbar">' + devices('full-device') + '<span>Sample booking: ' + esc(SAMPLES[state.sample].name) + '</span><span class="emailtpl-spacer"></span>' + btn('Download', 'Download HTML', 'download', 'is-small', ' title="Download this email as an HTML file"') + '</div>' +
      '<div class="emailtpl-fullstage" id="emailtplFullStage"><div class="emailtpl-paper is-empty" id="emailtplFullPaper">Loading the preview\u2026</div></div>';
  }
  var fp = { seq: 0 };
  function drawFull(focusSel) {
    var el, seq = ++fp.seq, k = state.email;
    $('emailtplDlgBody').innerHTML = fullBody();
    fit($('emailtplFullPaper'), $('emailtplFullStage'), 24);
    send('/Preview', previewRequest(false)).then(function (res) {
      var paper = $('emailtplFullPaper'), title = $('emailtplDlgTitle');
      if (seq !== fp.seq || !paper || state.email !== k) { return; }
      if (!res || res.ok === false) { paper.textContent = (res && res.message) || 'The preview could not be built. Try again.'; return; }
      paper.classList.remove('is-empty'); paper.innerHTML = res.html || '';          /* built and made safe by the server */
      if (title) { title.textContent = res.subject || 'No subject yet'; }
    }).catch(function (x) { var paper = $('emailtplFullPaper'); if (seq === fp.seq && paper) { paper.textContent = 'The preview could not be loaded. ' + problem(x); } });
    el = focusSel ? dlg.querySelector(focusSel) : null; if (el) { el.focus(); }
  }
  function openFull() {
    openDlg(state.subject || 'Full preview', '', null, null, 'is-full');
    state.full = true;
    drawFull('[data-act="full-device"].is-active');
  }
  function download() {
    var req, b = dlg.querySelector('[data-act="download"]');
    if (!valid('Nothing downloaded.')) { closeDlg(); return; }
    req = previewRequest(false); req.raw = true; req.compact = false;
    if (b) { b.disabled = true; }
    send('/Preview', req).then(function (res) {
      var a, url;
      if (b) { b.disabled = false; }
      if (!res || res.ok === false || !res.html) { toast((res && res.message) || 'Nothing downloaded. Try again.'); return; }
      url = URL.createObjectURL(new Blob([res.html], { type: 'text/html;charset=utf-8' }));
      a = document.createElement('a'); a.href = url; a.download = res.fileName || 'email.html';
      document.body.appendChild(a); a.click(); a.parentNode.removeChild(a);
      window.setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
      toast('Downloaded with the {{fields}} left in place.');
    }).catch(function (x) { if (b) { b.disabled = false; } toast('Nothing downloaded. ' + problem(x)); });
  }
  function showHelp() {
    openDlg('How email templates work', '<h3>1. Choose an email</h3><p>ORA PMS sends these ' + EMAILS.length + ' emails for your hotel. The list shows which ones still use the ORA default and which have your own words.</p>' +
      '<h3>2. Change the words</h3><p>Edit the subject, heading and message. Insert field adds things like the guest name or the booking reference, and the real email shows that booking\u2019s value.</p>' +
      '<h3>3. Check the preview</h3><p>The preview changes as you type and uses a sample booking. Send test sends it to your own address.</p>' +
      '<h3>4. Save</h3><p>' + (CONNECTED ? 'Save changes makes it the email guests receive.' : 'Save changes keeps your wording. Guests still get the built-in ORA emails until this page is connected to the emails.') + ' Restore default brings the ORA wording back at any time.</p>' +
      '<p class="emailtpl-fine">Sending, at the top of each email, switches that email on or off and sends a copy to the hotel. Edit policies changes the policies text at the bottom of every email in one go, and Edit header does the same for the logo, colours and top. Emails are sent from the address in the hotel\u2019s email settings.' + (CONNECTED ? ' Until the hotel starts using these templates (its first save here, or the Start button), guests keep getting the built-in ORA emails.' : '') + '</p>');
  }

  /* ---------------------------------------------------------------- events */
  root.addEventListener('mousedown', function (ev) { if (ev.target.closest('.emailtpl-tools button')) { ev.preventDefault(); } });
  root.addEventListener('click', function (ev) {
    var t = ev.target.closest('[data-act]'), act, a, fn, r, pop = $('emailtplPop'), h = state.head;
    if (pop && !(ev.target.closest('.emailtpl-pop') || (t && t.getAttribute('data-act') === 'field-pop'))) { closePop(false); }
    if (!t && ev.target.closest('#emailtplPaper [data-head]')) { openHead(); return; }
    if (!t && ev.target.closest('#emailtplPaper [data-pol]')) { openPolicies(); return; }
    if (!t || !root.contains(t) || t.disabled) { return; }
    act = t.getAttribute('data-act'); a = function (n) { return t.getAttribute(n); };
    if (act === 'dlg-close') { closeDlg(); }
    else if (act === 'dlg-yes') { fn = onYes; r = fn ? fn() : null; if (r !== false) { closeDlg(); } }
    else if (act === 'pick-email') { r = a('data-key'); if (r !== state.email && !state.saving) { leave(function () { goEmail(r); }); } }
    else if (act === 'device') { state.device = a('data-v'); $('emailtplDevices').innerHTML = devices('device'); paintPreview(true); $('emailtplDevices').querySelector('.is-active').focus(); }
    else if (act === 'full-device') { state.device = a('data-v'); drawFull('[data-act="full-device"].is-active'); $('emailtplDevices').innerHTML = devices('device'); paintPreview(true); }
    else if (act === 'full') { openFull(); }
    else if (act === 'help') { showHelp(); }
    else if (act === 'test') { askTest(); }
    else if (act === 'download') { download(); }
    else if (act === 'activate') { activate(); }
    else if (act === 'head') { openHead(); }
    else if (act === 'save') { save(); }
    else if (act === 'discard') { load(state.email); renderEditor('#emailtpl_f_subject'); paintPreview(true); toast('Changes discarded.'); }
    else if (act === 'restore') { askRestore(); }
    else if (act === 'field-pop') { openPop(a('data-f')); }
    else if (act === 'field-ins') { insertField(a('data-k')); }
    else if (act === 'fmt') { r = a('data-cmd'); if (r === 'link') { keepRange(); askLink(); } else if (r === 'removeFormat') { exec('removeFormat'); exec('unlink'); } else { exec(r); } }
    else if (act === 'policies') { openPolicies(); }
    else if (act === 'pfmt') { r = $('emailtplPolBody'); if (document.activeElement !== r) { r.focus(); } document.execCommand(a('data-cmd'), false, null); syncPol(); }
    else if (!h) { return; }
    else if (act === 'style') { setStyle(a('data-v')); }
    else if (act === 'swatch') { h[a('data-b')] = a('data-v'); paintHead(); }
    else if (act === 'logo-mode') { h.logo = a('data-v') === 'name' ? 'name' : (h.logoBlob || ownUpload(h.logoPath)) ? 'upload' : 'property'; drawHead('[data-act="logo-mode"][data-v="' + a('data-v') + '"]'); }
    else if (act === 'logo-property') { if (h.logoUrl) { URL.revokeObjectURL(h.logoUrl); } h.logo = 'property'; h.logoBlob = null; h.logoUrl = ''; drawHead('[data-act="pick-file"]'); }
    else if (act === 'pick-file') { state.uploadFor = a('data-v'); $('emailtplUpload').click(); }
    else if (act === 'head-reset') { resetHead(); }
  });
  root.addEventListener('input', function (ev) {
    var t = ev.target, f = t.getAttribute('data-f'), b = t.getAttribute('data-b');
    if (t.id === 'emailtplBody') { syncBody(); }
    else if (t.id === 'emailtplPolBody') { syncPol(); }
    else if (f && state.draft) { state.draft[f] = t.type === 'checkbox' ? t.checked : t.value; afterInput(); }
    else if (b && state.head) { state.head[b] = t.value; paintHead(); }
  });
  root.addEventListener('change', function (ev) {
    var t = ev.target;
    if (t.id === 'emailtplSample') { state.sample = +t.value || 0; paintPreview(true); }
    else if (t.id === 'emailtplUpload') { takeFile(t); }
  });
  root.addEventListener('paste', function (ev) {
    if (ev.target.closest && ev.target.closest('#emailtplBody, #emailtplPolBody')) { ev.preventDefault(); document.execCommand('insertText', false, (ev.clipboardData || window.clipboardData).getData('text/plain')); }
  });
  root.addEventListener('drop', function (ev) { if (ev.target.closest && ev.target.closest('#emailtplBody, #emailtplPolBody')) { ev.preventDefault(); } });
  function keepCaret(ev) { var t = ev.target, f = t.getAttribute && t.getAttribute('data-f'); if (f && typeof t.selectionStart === 'number') { state.caret[f] = [t.selectionStart, t.selectionEnd]; } }
  ['focusout', 'keyup', 'mouseup', 'select'].forEach(function (n) { root.addEventListener(n, keepCaret); });
  document.addEventListener('selectionchange', function () { keepRange(); paintTools(); });
  document.addEventListener('keydown', function (ev) { if (ev.key === 'Escape' && $('emailtplPop')) { ev.preventDefault(); closePop(true); } });
  var sizeTimer = 0;
  function onSize() {
    window.clearTimeout(sizeTimer);
    sizeTimer = window.setTimeout(function () {
      var paper = $('emailtplPaper'), stage = $('emailtplStage');
      fitWidth(); fitHeight();
      if (paper && stage) { fit(paper, stage, stage.clientWidth > 500 ? 36 : 16); }
      if ($('emailtplFullPaper')) { fit($('emailtplFullPaper'), $('emailtplFullStage'), 24); }
    }, 80);
  }
  window.addEventListener('resize', onSize);
  window.addEventListener('beforeunload', function (ev) { if (dirty()) { ev.preventDefault(); ev.returnValue = ''; } });

  try { document.execCommand('defaultParagraphSeparator', false, 'p'); } catch (x) { /* older browsers keep their own paragraph tag; the message is rebuilt either way */ }
  if (root.clientWidth < 576) { state.device = 'phone'; }
  load(EMAILS[0].key); renderTitle(); paintStrip(); renderList(); renderEditor(); renderPreview();
  window.addEventListener('load', function () { fitWidth(); fitHeight(); });
  /* the side bar can open or close without the window changing size */
  if (window.ResizeObserver) { new window.ResizeObserver(onSize).observe(root); }
  root.setAttribute('data-ready', '1');
})();
