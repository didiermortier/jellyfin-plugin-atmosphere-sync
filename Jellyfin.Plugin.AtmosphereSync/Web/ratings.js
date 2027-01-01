// Stars and reviews on the movie and show pages of Jellyfin's web client (Atmosphere Sync).
// Served at /AtmosphereSync/ratings.js, added to the page by RatingScriptInjector. Uses nothing of Jellyfin's
// but the page markup, ApiClient and the theme colours; when one of those is missing it draws nothing.
(function () {
    'use strict';
    if (window.__atmosphereSyncRatings) return;
    window.__atmosphereSyncRatings = true;

    var STAR = 'M12 1.9l3.1 6.5 7.1.9-5.2 4.9 1.3 7-6.3-3.4-6.3 3.4 1.3-7L1.8 9.3l7.1-.9z';
    var CSS = [
        '.asr{display:flex;flex-wrap:wrap;align-items:center;column-gap:.9em;margin:.2em 0 1em;min-height:44px}',
        '.asr-label{min-width:6em}',
        '.asr-stars{display:inline-flex;position:relative;border-radius:8px;cursor:pointer;touch-action:pan-y;-webkit-tap-highlight-color:transparent;user-select:none;-webkit-user-select:none;outline:0}',
        '.asr-stars:focus-visible,.asr.asr-key .asr-stars:focus,.layout-tv .asr-stars:focus{box-shadow:0 0 0 2px var(--jf-palette-primary-main,#00a4dc)}',
        '.asr-stars.asr-edit{box-shadow:0 0 0 3px #f2b01e!important}',
        '.asr-star{width:44px;height:44px;padding:8px;box-sizing:border-box;display:block;pointer-events:none}',
        '.asr-star .e{fill:none;stroke:currentColor;stroke-width:1.5;opacity:.75}',
        '.asr-star .f{fill:#f2b01e}',
        '.asr-side{display:inline-flex;flex-wrap:wrap;align-items:center;column-gap:.9em}',
        '.asr-btn{background:none;border:0;padding:0 .1em;min-height:44px;font:inherit;color:inherit;cursor:pointer;text-decoration:underline;text-underline-offset:.2em;text-decoration-thickness:1px}',
        '.asr-btn:focus-visible,.layout-tv .asr-btn:focus{outline:2px solid var(--jf-palette-primary-main,#00a4dc);outline-offset:2px;border-radius:4px}',
        '.asr-all{display:flex;align-items:center}',
        '.asr-all svg{width:1.35em;height:1.35em;margin-inline-end:.25em;flex:none}',
        '.asr-all small{opacity:.75;margin-inline-start:.35em;font-size:.82em}',
        '.asr-note{opacity:.75;font-size:.92em}',
        '.asr [hidden],.asr-dlg [hidden]{display:none!important}',
        '.asr-dlg{width:min(34em,calc(100vw - 2em));max-height:calc(100vh - 2em);box-sizing:border-box;padding:1.4em;border:0;border-radius:12px;font:inherit;color:var(--jf-palette-text-primary,#fff);background:var(--jf-palette-background-paper,#202020)}',
        '.asr-dlg::backdrop{background:rgba(0,0,0,.65)}',
        '.asr-dlg h2{margin:0 0 .3em;font-size:1.3em;font-weight:600}',
        '.asr-dlg .asr-stars{margin:0 0 .5em -8px}',
        '.asr-dlg textarea{display:block;width:100%;box-sizing:border-box;min-height:9em;padding:.8em;border-radius:8px;border:1px solid rgba(128,128,128,.55);background:rgba(128,128,128,.12);color:inherit;font:inherit;font-size:max(16px,1em);line-height:1.45;resize:vertical}',
        '.asr-dlg textarea:focus{outline:2px solid var(--jf-palette-primary-main,#00a4dc);border-color:transparent}',
        '.asr-check{display:flex;align-items:center;gap:.6em;min-height:44px;cursor:pointer}',
        '.asr-check input{width:20px;height:20px;margin:0;accent-color:var(--jf-palette-primary-main,#00a4dc)}',
        '.asr-err{color:#ff8a80;margin:.3em 0}',
        '.asr-acts{display:flex;flex-wrap:wrap;align-items:center;gap:.7em;margin-top:.8em}',
        '.asr-acts button{min-height:44px;padding:0 1.2em;border-radius:8px;border:0;font:inherit;font-weight:600;cursor:pointer;color:inherit;background:rgba(128,128,128,.25)}',
        '.asr-acts .asr-go{background:var(--jf-palette-primary-main,#00a4dc);color:var(--jf-palette-primary-contrastText,#fff)}',
        '.asr-acts .asr-del{background:none;margin-left:auto;font-weight:400;padding:0 .2em;text-decoration:underline;text-underline-offset:.2em}',
        '.asr-acts button:disabled{opacity:.5;cursor:default}',
        '.asr-acts button:focus-visible{outline:2px solid currentColor;outline-offset:2px}'
    ].join('\n');

    function el(tag, cls, text) {
        var e = document.createElement(tag);
        if (cls) e.className = cls;
        if (text) e.textContent = text;
        return e;
    }

    function button(cls, text, onClick) {
        var b = el('button', cls, text);
        b.type = 'button';
        b.addEventListener('click', onClick);
        return b;
    }

    function words(r) { return r ? (r / 2) + (r === 2 ? ' star' : ' stars') : 'No stars'; }

    function call(method, path, body) {
        var api = window.ApiClient;
        var opts = { method: method, headers: { Authorization: 'MediaBrowser Token="' + api.accessToken() + '"', Accept: 'application/json' } };
        if (body !== undefined) { opts.headers['Content-Type'] = 'application/json'; opts.body = JSON.stringify(body); }
        return fetch(api.getUrl('AtmosphereSync/Ratings/' + path), opts).then(function (r) {
            return r.text().then(function (t) {
                var data = null;
                try { data = t ? JSON.parse(t) : null; } catch (e) { /* not json */ }
                if (!r.ok) throw new Error((data && data.message) || 'Jellyfin did not answer. Try again in a moment.');
                return data;
            });
        });
    }

    // ---- The stars -------------------------------------------------------------------------------------------
    // Mouse: point at the left or right half of a star. Finger: tap a star, tap it again for the half, or slide.
    // Keyboard: arrows. TV remote: OK to start, left and right to choose, OK to keep, Back to leave as it was.

    function isTv() { return document.documentElement.classList.contains('layout-tv'); }

    var ids = 0;
    function Stars(onPick, onEdit) {
        var root = el('div', 'asr-stars');
        var value = 0, shown = 0, editing = false, before = 0, drag = null;
        root.tabIndex = 0;
        root.classList.add('focusable'); // Jellyfin's remote-control navigation looks for this
        root.setAttribute('role', 'slider');
        root.setAttribute('aria-label', 'Your rating');
        root.setAttribute('aria-valuemin', '0');
        root.setAttribute('aria-valuemax', '5');
        var clips = [];
        for (var i = 0; i < 5; i++) {
            var id = 'asr-c' + (++ids);
            var holder = el('div');
            holder.innerHTML = '<svg class="asr-star" viewBox="0 0 24 24" aria-hidden="true"><clipPath id="' + id + '"><rect x="0" y="0" width="0" height="24"/></clipPath>' +
                '<path class="e" d="' + STAR + '"/><path class="f" d="' + STAR + '" clip-path="url(#' + id + ')"/></svg>';
            var svg = holder.firstChild;
            clips.push(svg.querySelector('rect'));
            root.appendChild(svg);
        }

        function paint(r) {
            shown = r;
            clips.forEach(function (c, n) { c.setAttribute('width', Math.max(0, Math.min(2, r - n * 2)) * 12); });
        }

        function set(r) {
            value = r || 0;
            root.setAttribute('aria-valuenow', value / 2);
            root.setAttribute('aria-valuetext', words(value));
            paint(value);
        }

        function pick(r) { if (r !== value) { set(r); onPick(r || null); } else paint(value); }

        function at(x) {
            var b = root.getBoundingClientRect();
            return Math.max(1, Math.min(10, Math.ceil((x - b.left) / b.width * 10)));
        }

        root.addEventListener('pointermove', function (e) {
            if (e.pointerType === 'mouse') { paint(at(e.clientX)); return; }
            if (!drag) return;
            if (Math.abs(e.clientX - drag.x) > 8) drag.moved = true;
            if (drag.moved) paint(at(e.clientX));
        });
        root.addEventListener('pointerleave', function (e) { if (e.pointerType === 'mouse') paint(value); });
        root.addEventListener('pointerdown', function (e) {
            if (e.pointerType === 'mouse') return;
            drag = { x: e.clientX, moved: false };
            try { root.setPointerCapture(e.pointerId); } catch (x) { /* older webviews */ }
        });
        root.addEventListener('pointercancel', function () { drag = null; paint(value); });
        root.addEventListener('pointerup', function (e) {
            if (e.pointerType === 'mouse') { if (e.button === 0) pick(at(e.clientX)); return; }
            if (!drag) return;
            var moved = drag.moved;
            drag = null;
            var whole = Math.ceil(at(e.clientX) / 2) * 2;
            pick(moved ? at(e.clientX) : value === whole ? whole - 1 : whole);
        });

        function stopEdit(keep) {
            editing = false;
            root.classList.remove('asr-edit');
            if (onEdit) onEdit(false);
            if (keep) pick(shown); else paint(before);
        }

        root.addEventListener('keydown', function (e) {
            var tv = isTv();
            var step = { ArrowRight: 1, ArrowLeft: -1 }[e.key];
            if (!tv && !step) step = { ArrowUp: 1, ArrowDown: -1 }[e.key];
            var ok = e.key === 'Enter' || e.key === ' ';
            var back = e.key === 'Escape' || e.key === 'Backspace' || e.key === 'GoBack' || e.key === 'BrowserBack' || e.keyCode === 461 || e.keyCode === 10009;
            var used = false;
            if (tv) {
                // Passing over the stars with the remote must never change them.
                if (!editing && ok) { editing = true; before = value; root.classList.add('asr-edit'); if (!value) paint(6); if (onEdit) onEdit(true); used = true; }
                else if (editing && ok) { stopEdit(true); used = true; }
                else if (editing && back) { stopEdit(false); used = true; }
                else if (editing && step) { paint(Math.max(1, Math.min(10, shown + step))); used = true; }
                else if (editing) used = true;
            } else if (step) { pick(Math.max(1, Math.min(10, value + step))); used = true; }
            if (used) { e.preventDefault(); e.stopPropagation(); }
        });
        root.addEventListener('blur', function () { if (editing) stopEdit(false); });

        set(0);
        return { root: root, set: set, get: function () { return value; } };
    }

    // ---- The row on the page ---------------------------------------------------------------------------------

    function Row(itemId) {
        var root = el('div', 'asr');
        var label = el('span', 'asr-label', 'Your rating');
        var side = el('span', 'asr-side');
        var clear = button('asr-btn', 'Clear', function () { rate(null); });
        var share = button('asr-btn', 'Put on PopFeed', function () { rate(state.rating); });
        var action = button('asr-btn', '', function () { if (onAction) onAction(); });
        var note = el('span', 'asr-note');
        note.setAttribute('role', 'status');
        var state = null, review = null, onAction = null, timer = null, turn = 0;
        var stars = Stars(rate, function (on) { if (on) say('Left and right to choose, OK to keep'); else render(); });
        clear.setAttribute('aria-label', 'Clear your rating');
        [clear, share, action, note].forEach(function (x) { x.hidden = true; side.appendChild(x); });
        [label, stars.root, side].forEach(function (x) { root.appendChild(x); });

        function say(text) { note.textContent = text || ''; note.hidden = !text; }

        // Typing a review or signing in with a remote is no fun: on a TV there are only the stars.
        function offer(text, fn) { if (isTv()) text = ''; action.textContent = text || ''; action.hidden = !text; onAction = fn; }

        function openConnect() { location.href = window.ApiClient.getUrl('AtmosphereSync/Connect', { item: itemId }); }

        function render() {
            stars.set(state.rating);
            label.textContent = state.played && !state.rating ? 'How was it?' : 'Your rating';
            clear.hidden = !state.rating;
            share.hidden = true;

            if (!state.sharing) {
                // Quiet until there is something to share.
                offer(state.rating ? 'Share on PopFeed' : '', openConnect);
                say(state.rating ? 'Saved in Jellyfin only' : '');
                return;
            }
            if (!state.known) { offer('', null); say(state.rating ? 'Saved in Jellyfin only. PopFeed cannot tell which title this is.' : ''); return; }
            if (state.needsReconnect) offer('Connect again to share', openConnect);
            else offer(review ? 'Edit your review' : 'Write a review', openReview);
            // Stars from before sharing was on, from a like or an import: theirs to share, never by itself.
            share.hidden = !state.rating || state.status !== 'none' || state.needsReconnect;
            say({ pending: 'Sending to PopFeed', waiting: state.needsReconnect ? 'Waiting until you connect again' : 'Saved. PopFeed gets it later', shared: 'On PopFeed', none: state.rating ? 'Saved in Jellyfin only' : '' }[state.status]);
        }

        function follow() {
            // The server waits a few seconds for a change of mind, then sends. Show how it went.
            clearTimeout(timer);
            var tries = 0, mine = turn;
            (function look() {
                timer = setTimeout(function () {
                    if (!root.isConnected || mine !== turn) return;
                    call('GET', itemId).then(function (s) {
                        if (mine !== turn) return;
                        state = s; render();
                        if (s.status === 'pending' && ++tries < 10) look();
                    }).catch(function () { /* the rating itself is saved */ });
                }, 3000);
            })();
        }

        function rate(r) {
            var old = state.rating, mine = ++turn;
            state.rating = r;
            render();
            share.hidden = true;
            say('');
            call('POST', itemId, { rating: r }).then(function (s) {
                if (mine !== turn) return;
                state = s; render();
                if (s.status === 'pending') follow();
            }).catch(function (e) {
                if (mine !== turn) return;
                state.rating = old; render(); say('Not saved. ' + e.message);
            });
        }

        function openReview() {
            ReviewDialog(itemId, state, review, function (s, r) { ++turn; state = s; review = r; render(); }, function () { action.focus(); });
        }

        function loadReview() {
            if (!state.sharing || !state.known || state.needsReconnect) return;
            call('GET', itemId + '/Review').then(function (r) { review = r.review; render(); }).catch(function () { /* the button stays "Write" */ });
        }

        return {
            root: root,
            load: function () {
                var mine = ++turn;
                return call('GET', itemId).then(function (s) {
                    if (mine !== turn) return s.supported;
                    state = s;
                    if (s.supported) { render(); loadReview(); if (s.status === 'pending') follow(); }
                    return s.supported;
                });
            }
        };
    }

    // ---- The review window -----------------------------------------------------------------------------------

    function ReviewDialog(itemId, state, review, onDone, onClose) {
        var dlg = el('dialog', 'asr-dlg');
        var title = el('h2', '', state.title);
        title.id = 'asr-title';
        dlg.setAttribute('aria-labelledby', 'asr-title');
        var stars = Stars(function () { });
        stars.set(state.rating);
        var text = el('textarea');
        text.setAttribute('aria-label', 'Your review');
        text.placeholder = 'What did you think?';
        text.maxLength = 20000;
        var check = el('label', 'asr-check');
        var spoil = el('input');
        spoil.type = 'checkbox';
        check.appendChild(spoil);
        check.appendChild(el('span', '', 'Contains spoilers'));
        var info = el('div', 'asr-note', 'Anyone can read this on PopFeed, as @' + state.handle + '.');
        var err = el('div', 'asr-err');
        err.setAttribute('role', 'alert');
        err.hidden = true;
        var go = button('asr-go', '', save);
        var cancel = button('', 'Cancel', leave);
        var del = button('asr-del', 'Delete review', remove);
        var acts = el('div', 'asr-acts');
        [go, cancel, del].forEach(function (b) { acts.appendChild(b); });
        [title, stars.root, text, check, info, err, acts].forEach(function (x) { dlg.appendChild(x); });

        var start = '', busy = false, sure = false;

        function fill(r) {
            review = r;
            text.value = start = r ? r.text : '';
            spoil.checked = !!(r && r.spoilers);
            go.textContent = r ? 'Save changes' : 'Post review';
            del.hidden = !r;
            ready();
        }

        function ready() { go.disabled = busy || !text.value.trim(); cancel.disabled = del.disabled = busy; }

        function fail(e) { busy = false; ready(); err.textContent = e.message; err.hidden = false; }

        function work() { busy = true; err.hidden = true; ready(); }

        function save() {
            work();
            go.textContent = 'Posting';
            var body = { rating: stars.get() || null, text: text.value.trim(), spoilers: spoil.checked };
            call('POST', itemId + '/Review', body).then(function (s) {
                onDone(s, { text: body.text, spoilers: body.spoilers, rating: body.rating || 0 });
                dlg.close();
            }).catch(function (e) { go.textContent = review ? 'Save changes' : 'Post review'; fail(e); });
        }

        function remove() {
            if (!sure) { sure = true; del.textContent = 'Delete it? Your stars stay'; return; }
            work();
            call('DELETE', itemId + '/Review').then(function (s) { onDone(s, null); dlg.close(); }).catch(fail);
        }

        // Typed words are not lost by a wrong tap: the first Cancel asks.
        function leave() {
            if (busy) return;
            if (text.value.trim() !== start.trim() && cancel.textContent === 'Cancel') { cancel.textContent = 'Discard what you wrote'; return; }
            dlg.close();
        }

        text.addEventListener('input', function () { cancel.textContent = 'Cancel'; ready(); });
        dlg.addEventListener('cancel', function (e) { e.preventDefault(); leave(); });
        dlg.addEventListener('keydown', function (e) { e.stopPropagation(); }); // Jellyfin's shortcuts stay out of the text
        dlg.addEventListener('close', function () { dlg.remove(); onClose(); });

        fill(review);
        document.body.appendChild(dlg);
        dlg.showModal();
        text.focus();

        // It may have been changed in the PopFeed app since the page was opened.
        call('GET', itemId + '/Review?fresh=true').then(function (r) {
            if (text.value === start && !busy) fill(r.review);
        }).catch(function () { /* saving says it if the server is away */ });
    }

    // ---- What everybody thinks ----------------------------------------------------------------------------------
    // One more score in Jellyfin's own line of scores, in its 0-10 scale.

    var PLANET = '<svg viewBox="0 0 24 24" aria-hidden="true"><g transform="rotate(-22 12 12)"><ellipse cx="12" cy="12" rx="11" ry="3.6" fill="none" stroke="#9ed3ff" stroke-width="1.6"/>' +
        '<circle cx="12" cy="12" r="6" fill="#f5825f"/><path d="M1 12a11 3.6 0 0 0 22 0" fill="none" stroke="#9ed3ff" stroke-width="1.6"/></g></svg>';

    function showScore(view, itemId) {
        if (view.asrWatch) { view.asrWatch.disconnect(); view.asrWatch = null; }
        Array.prototype.forEach.call(view.querySelectorAll('.asr-all'), function (x) { x.remove(); });
        var mine = view.asrTurn = (view.asrTurn || 0) + 1;
        call('GET', itemId + '/Everyone').then(function (s) {
            var line = view.querySelector('.itemMiscInfo-primary');
            if (!s || !s.average || !line || !view.isConnected || mine !== view.asrTurn) return;
            var text = s.average.toFixed(1) + ' out of 10 on PopFeed, from ' + s.total + (s.total === 1 ? ' rating' : ' ratings');
            var chip = el('div', 'mediaInfoItem asr-all');
            chip.title = text;
            chip.setAttribute('role', 'img');
            chip.setAttribute('aria-label', text);
            chip.innerHTML = PLANET;
            chip.appendChild(el('span', '', s.average.toFixed(1)));
            chip.appendChild(el('small', '', '(' + s.total + ')'));
            function place() {
                if (line.contains(chip)) return;
                var scores = line.querySelectorAll('.starRatingContainer,.mediaInfoCriticRating');
                line.insertBefore(chip, scores.length ? scores[scores.length - 1].nextSibling : null);
                line.classList.remove('hide'); // Jellyfin hides the line when it has nothing of its own
            }
            place();
            // Jellyfin draws this line again when something about the item changes.
            view.asrWatch = new MutationObserver(place);
            view.asrWatch.observe(line, { childList: true });
        }).catch(function () { /* no score */ });
    }

    // ---- Finding the page ------------------------------------------------------------------------------------

    function addStyle() {
        if (document.getElementById('asr-css')) return;
        var s = el('style', '', CSS);
        s.id = 'asr-css';
        document.head.appendChild(s);
    }

    function show(view) {
        var m = /[?&]id=([0-9a-f-]{32,36})/i.exec(location.hash);
        var ribbon = view.querySelector('.detailRibbon');
        var place = ribbon && ribbon.nextElementSibling;
        if (!m || !place || !window.ApiClient || !window.ApiClient.accessToken || !window.ApiClient.accessToken()) return;
        addStyle();
        Array.prototype.forEach.call(view.querySelectorAll('.asr'), function (x) { x.remove(); });
        showScore(view, m[1]);
        var row = Row(m[1]);
        row.load().then(function (supported) {
            if (supported && view.isConnected && !view.querySelector('.asr')) place.insertBefore(row.root, place.firstChild);
        }).catch(function () { /* no stars is better than a broken page */ });
    }

    document.addEventListener('viewshow', function (e) {
        if (e.target && e.target.classList && e.target.classList.contains('itemDetailPage')) show(e.target);
    }, true);

    // The script can arrive after the first page is up.
    var open = document.querySelector('.itemDetailPage:not(.hide)');
    if (open) show(open);
})();
