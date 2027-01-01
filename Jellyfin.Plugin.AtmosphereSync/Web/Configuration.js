// Admin page for Atmosphere Sync. Users connect on their own page (/AtmosphereSync/Connect);
// this page sets the server address and TMDb key and shows who is connected.

function api(path) {
    return ApiClient.getUrl('AtmosphereSync/' + path);
}

function call(method, path, body) {
    const opts = {
        method: method,
        headers: { 'Authorization': 'MediaBrowser Token="' + ApiClient.accessToken() + '"', 'Accept': 'application/json' }
    };
    if (body !== undefined) {
        opts.headers['Content-Type'] = 'application/json';
        opts.body = JSON.stringify(body);
    }
    return fetch(api(path), opts).then(function (r) {
        return r.text().then(function (t) {
            let data = null;
            try { data = t ? JSON.parse(t) : null; } catch (e) { /* not json */ }
            if (!r.ok) throw new Error((data && data.message) || ('Request failed (' + r.status + ')'));
            return data;
        });
    });
}

function message(page, text, kind) {
    const m = page.querySelector('#asMessage');
    m.classList.toggle('hide', !text);
    m.textContent = text || '';
    const colors = { ok: 'rgba(52,199,89,.15)', bad: 'rgba(255,69,58,.15)', warn: 'rgba(255,159,10,.15)' };
    m.style.background = colors[kind || 'ok'];
}

function el(tag, text, style) {
    const e = document.createElement(tag);
    if (text) e.textContent = text;
    if (style) e.style.cssText = style;
    return e;
}

function accountLine(a) {
    if (!a) return { text: 'Not connected', color: 'var(--theme-text-color, #999)', ok: false };
    if (a.needsReconnect) return { text: '@' + a.handle + ': connection ended, needs to connect again', color: '#ff9f0a', ok: false };
    let text = '@' + a.handle + ' on ' + a.server + (a.authMethod === 'app-password' ? ' (app password)' : '');
    if (!a.hasMovieLists || !a.hasTvLists) text += '. PopFeed lists not found yet';
    if (a.queued) text += '. ' + a.queued + ' waiting to retry';
    return { text: text, color: a.lastError ? '#ff9f0a' : '#34c759', ok: true };
}

function renderUsers(page, status) {
    const list = page.querySelector('#asUsers');
    list.innerHTML = '';
    status.users.forEach(function (u) {
        const item = el('div', null, 'display:flex;align-items:center;gap:1em;padding:0.8em 0;border-bottom:1px solid rgba(128,128,128,.2);');
        const body = el('div', null, 'flex:1;min-width:0;');
        body.appendChild(el('div', u.name + (u.isAdmin ? ' (admin)' : ''), 'font-weight:600;'));
        const line = accountLine(u.account);
        body.appendChild(el('div', line.text, 'font-size:0.9em;color:' + line.color + ';word-break:break-word;'));
        if (u.account && u.account.activity && u.account.activity.length) {
            const last = u.account.activity[0];
            body.appendChild(el('div', 'Last: ' + last.text + ', ' + new Date(last.at).toLocaleString(), 'font-size:0.85em;opacity:.7;'));
        }
        item.appendChild(body);
        if (u.account) {
            const b = el('button', 'Disconnect');
            b.setAttribute('is', 'emby-button');
            b.className = 'raised';
            b.type = 'button';
            b.addEventListener('click', function () {
                if (!confirm('Disconnect @' + u.account.handle + ' from ' + u.name + '? They can connect again from the link.')) return;
                call('POST', 'Admin/Users/' + u.id + '/Disconnect').then(function () { load(page); })
                    .catch(function (e) { message(page, e.message, 'bad'); });
            });
            item.appendChild(b);
        }
        list.appendChild(item);
    });
}

function load(page) {
    Dashboard.showLoadingMsg();
    const connectUrl = api('Connect');
    page.querySelector('#asOpenConnect').href = connectUrl;
    page.querySelector('#asShareLink').value = connectUrl;

    return Promise.all([call('GET', 'Admin/Status'), call('GET', 'Me')]).then(function (res) {
        const status = res[0];
        const me = res[1];

        const urlInput = page.querySelector('#asPublicUrl');
        urlInput.value = status.publicServerUrl || ApiClient.serverAddress() || '';
        const urlStatus = page.querySelector('#asUrlStatus');
        if (status.oauthReady) {
            urlStatus.textContent = 'Sign-in with an Atmosphere account is on.';
            urlStatus.style.color = '#34c759';
        } else if (status.publicServerUrlProblem) {
            urlStatus.textContent = status.publicServerUrlProblem;
            urlStatus.style.color = '#ff9f0a';
        } else {
            urlStatus.textContent = status.publicServerUrl ? '' : 'Not saved yet. Check the address above and press Save at the bottom of the page.';
            urlStatus.style.color = '#ff9f0a';
        }

        page.querySelector('#asShowStars').checked = status.showRatingStars;
        page.querySelector('#asShowScore').checked = status.showPopFeedScore;

        const tmdb = page.querySelector('#asTmdbKey');
        tmdb.value = '';
        tmdb.setAttribute('placeholder', status.hasTmdbKey ? 'Saved (type a new key to change it)' : '');

        const line = accountLine(me.account);
        const meDiv = page.querySelector('#asMe');
        meDiv.textContent = line.text;
        meDiv.style.color = line.color;
        page.querySelector('#asOpenConnectLabel').textContent = me.account ? 'Manage your account' : 'Connect your Atmosphere account';

        renderUsers(page, status);
    }).catch(function (e) {
        message(page, e.message, 'bad');
    }).then(function () {
        Dashboard.hideLoadingMsg();
    });
}

export default function (view) {
    view.querySelector('#asSettingsForm').addEventListener('submit', function (ev) {
        ev.preventDefault();
        Dashboard.showLoadingMsg();
        call('POST', 'Admin/Settings', {
            publicServerUrl: view.querySelector('#asPublicUrl').value,
            showRatingStars: view.querySelector('#asShowStars').checked,
            showPopFeedScore: view.querySelector('#asShowScore').checked,
            tmdbApiKey: view.querySelector('#asTmdbKey').value
        }).then(function (r) {
            message(view, r.message, r.reachable || !view.querySelector('#asPublicUrl').value ? 'ok' : 'warn');
            return load(view);
        }).catch(function (e) {
            message(view, e.message, 'bad');
            Dashboard.hideLoadingMsg();
        }).then(function () {
            // Save sits at the bottom; the result shows in the message box at the top.
            view.querySelector('#asMessage').scrollIntoView({ behavior: 'smooth', block: 'center' });
        });
        return false;
    });

    view.querySelector('#asCopyLink').addEventListener('click', function () {
        const input = view.querySelector('#asShareLink');
        (navigator.clipboard ? navigator.clipboard.writeText(input.value) : Promise.reject())
            .then(function () { message(view, 'Link copied.', 'ok'); })
            .catch(function () { input.select(); document.execCommand('copy'); });
    });

    view.addEventListener('viewshow', function () {
        message(view, '');
        load(view);
    });
}
