define([], function () {
    'use strict';

    // AudioRemover's settings page. The server sends the tabs, each setting's label, description, limits and when it shows
    // (GET AudioRemover/Page), so this script only draws them; saving sends every setting back as text (POST AudioRemover/Settings).

    function api() { return globalThis.ApiClient || window.ApiClient; }

    function getJson(path, query) { return api().getJSON(api().getUrl(path, query)); }

    function postJson(path, body) {
        return api().ajax({ type: 'POST', url: api().getUrl(path), data: JSON.stringify(body || {}), contentType: 'application/json', dataType: 'json' });
    }

    // Emby rejects with a fetch Response, an Error or a string; turn any of them into a message.
    function errorText(err) {
        if (err && typeof err.text === 'function') {
            return err.text().then(function (t) { return t || (err.status + ' ' + (err.statusText || '')); }, function () { return String(err.status || err); });
        }
        return Promise.resolve(err && err.message ? err.message : String(err));
    }

    function h(tag, attrs, children) {
        var e = document.createElement(tag);
        if (attrs) Object.keys(attrs).forEach(function (k) {
            var v = attrs[k];
            if (v == null || v === false) return;
            if (k === 'text') e.textContent = v;
            else if (k === 'class') e.className = v;
            else if (k === 'value') e.value = v;
            else if (k === 'checked') e.checked = !!v;
            else if (k.slice(0, 2) === 'on') e.addEventListener(k.slice(2), v);
            else e.setAttribute(k, v === true ? '' : v);
        });
        (children || []).forEach(function (c) { if (c != null) e.appendChild(typeof c === 'string' ? document.createTextNode(c) : c); });
        return e;
    }

    function splitList(text) {
        return (text || '').split(',').map(function (s) { return s.trim(); }).filter(function (s) { return s; });
    }

    var STATE_CLASS = { Succeeded: 'ok', Failed: 'err', Warning: 'warn', InProgress: 'busy', Unavailable: 'warn', Unknown: 'warn' };

    return function (view) {
        var page = null;        // what GET AudioRemover/Page returned
        var values = {};        // setting name -> value text, as it will be saved
        var fields = {};        // setting name -> FieldDto
        var rows = {};          // setting name -> the element to show or hide
        var redraw = {};        // setting name -> function that refreshes its control from values
        var loaded = false;
        var dirty = false;
        var recheckTouched = false;   // 'Re-check every video' was changed here since the page's values came
        var hidden = false;     // the page isn't showing: stop asking the server
        var pollTimer = null;
        var backupList = null;  // what GET AudioRemover/Backups returned, while the restore list is open

        function el(id) { return view.querySelector('#' + id); }

        function setSaveStatus(text) {
            el('srSaveStatus').textContent = text || '';
            el('srSaveStatusTop').textContent = text || '';
        }

        function markDirty() {
            dirty = true;
            setSaveStatus('Unsaved changes — click Save.');
        }

        function setValue(name, value) {
            values[name] = value;
            if (name === 'ReprocessAll') recheckTouched = true;
            markDirty();
            applyConditions();
            if (name === 'KeepLanguages' && redraw.DefaultLanguage) redraw.DefaultLanguage();
        }

        function showStatus(box, status) {
            box.className = 'sr-status ' + (STATE_CLASS[status && status.State] || '');
            box.textContent = '';
            if (!status || !status.Text) return;
            if (status.Caption) box.appendChild(h('b', { text: status.Caption }));
            box.appendChild(document.createTextNode(status.Text));
        }

        // ---------------------------------------------------------------- tabs

        function showTab(id) {
            view.querySelectorAll('.sr-tab').forEach(function (b) { b.setAttribute('aria-selected', b.getAttribute('data-tab') === id ? 'true' : 'false'); });
            view.querySelectorAll('.sr-panel').forEach(function (p) { p.classList.toggle('sr-active', p.getAttribute('data-panel') === id); });
            try { sessionStorage.setItem('audioRemoverTab', id); } catch (e) { }
            if (id === 'Logs') loadLog(null);
        }

        // ---------------------------------------------------------------- counts above the tabs

        // Like SubTools' boxes: a click opens the list of what the number counts.
        function countTile(kind, label, value, note, cls, tabName, open) {
            var parts = [
                h('span', { class: 'sr-count-num', text: value == null ? '–' : Number(value).toLocaleString() }),
                h('span', { class: 'sr-count-label', text: label }),
                note ? h('span', { class: 'sr-count-note', text: note }) : null
            ];
            var tile = h('button', { type: 'button', class: 'sr-count' + (cls ? ' ' + cls : ''), title: 'Show the list', onclick: function () {
                if (countList && countList.kind === kind) { closeCountList(); return; }
                countList = { kind: kind, label: label, tabName: tabName, open: open };
                drawCountList();
            } }, parts);
            tile.setAttribute('data-kind', kind);
            tile.setAttribute('aria-expanded', countList && countList.kind === kind ? 'true' : 'false');
            return tile;
        }

        // The list that is open under the boxes, or null.
        var countList = null;

        function markCountTile() {
            view.querySelectorAll('button.sr-count').forEach(function (b) {
                b.setAttribute('aria-expanded', countList && countList.kind === b.getAttribute('data-kind') ? 'true' : 'false');
            });
        }

        function closeCountList() {
            countList = null;
            markCountTile();
            var box = el('srCountList');
            if (box) { box.innerHTML = ''; box.style.display = 'none'; }
        }

        function drawCountList() {
            var box = el('srCountList');
            var shown = countList;
            if (!box || !shown) return;
            markCountTile();
            box.innerHTML = '';
            box.style.display = '';
            var note = h('div', { class: 'sr-muted', role: 'status', text: 'Loading…' });
            var rows = h('div', { class: 'sr-countlist-rows' });
            var find = h('input', { type: 'text', class: 'sr-input', placeholder: 'Search', 'aria-label': 'Search this list' });
            var asked = 0;
            function load() {
                var mine = ++asked;
                getJson('AudioRemover/CountList', { Kind: shown.kind, Find: find.value.trim() }).then(function (r) {
                    if (countList !== shown || mine !== asked) return;
                    note.textContent = r.Note || '';
                    rows.innerHTML = '';
                    var items = r.Items || [];
                    if (!items.length) return;
                    rows.appendChild(h('table', { class: 'sr-table' }, [
                        h('tr', {}, [h('th', { text: 'File' }), h('th', { text: r.DetailTitle }), h('th', { text: r.WhenTitle })])
                    ].concat(items.map(function (i) {
                        return h('tr', {}, [
                            h('td', {}, [h('div', { class: 'sr-file', text: i.File }), h('div', { class: 'sr-folder', text: i.Folder })]),
                            h('td', { text: i.Detail || '' }),
                            h('td', { text: i.When || '' })
                        ]);
                    }))));
                }, function (err) {
                    errorText(err).then(function (t) { if (countList === shown && mine === asked) note.textContent = 'Couldn\'t load the list: ' + t; });
                });
            }
            var typing = null;
            find.addEventListener('input', function () { clearTimeout(typing); typing = setTimeout(load, 300); });
            find.addEventListener('keydown', function (e) { if (e.key === 'Enter') e.preventDefault(); });
            box.appendChild(h('div', { class: 'sr-countlist-head' }, [
                h('strong', { text: shown.label }),
                find,
                shown.open ? h('button', { type: 'button', class: 'sr-btn', text: 'Open the ' + shown.tabName + ' tab', onclick: function () { var go = shown.open; closeCountList(); go(); } }) : null,
                h('button', { type: 'button', class: 'sr-btn', text: '✕ Close', onclick: closeCountList })
            ]));
            box.appendChild(note);
            box.appendChild(rows);
            load();
        }

        function showCounts(c) {
            var box = el('srCounts');
            if (!box || !c) return;
            box.innerHTML = '';
            if (c.Problem) { box.appendChild(h('div', { class: 'sr-count-note', text: c.Problem })); return; }
            var since = c.Since ? 'since ' + c.Since : null;
            var also = function (n, one, many) { return Number(n || 0).toLocaleString() + ' ' + (n === 1 ? one : many) + (since ? ', ' + since : ''); };
            var add = function (kind, label, value, note, tabName, open) { box.appendChild(countTile(kind, label, value, note, '', tabName, open)); };
            var backups = function () { showTab('Backups'); };
            add('movies', 'Movies changed', c.Movies, since, 'Backups', backups);
            add('episodes', 'TV episodes changed', c.Episodes, also(c.Shows, 'show', 'shows'), 'Backups', backups);
            add('tracks', 'Audio tracks removed', c.TracksRemoved, also(c.LanguagesRemoved, 'language', 'languages'), 'Backups', backups);
            add('checked', 'Videos checked', c.Checked, 'of ' + Number(c.Checked + c.Left).toLocaleString() + ' in your libraries');
            add('left', 'Left to check', c.Left, c.LeftFailed ? Number(c.LeftFailed).toLocaleString() + ' skipped after failures' : 'videos');
        }

        var countsAsked = 0;
        function refreshCounts() {
            countsAsked = Date.now();
            getJson('AudioRemover/Counts').then(showCounts, function () { });
        }

        // ---------------------------------------------------------------- settings

        function conditionMet(c) {
            if (!c) return true;
            var v = values[c.Field];
            switch (c.Is) {
                case 'IsTrue': return v === 'true';
                case 'IsFalse': return v !== 'true';
                case 'IsNotNullOrEmpty': return !!v;
                case 'IsNull': return !v;
                case 'IsEqual': return v === c.Value;
                case 'IsNotEqual': return v !== c.Value;
                default: return true;
            }
        }

        var conditional = [];   // [element, condition] for headings and the page's own parts

        function applyConditions() {
            Object.keys(rows).forEach(function (name) {
                rows[name].style.display = conditionMet(fields[name].VisibleIf) ? '' : 'none';
            });
            conditional.forEach(function (c) { c[0].style.display = conditionMet(c[1]) ? '' : 'none'; });
        }

        function choicesFor(field) {
            if (field.Options) return field.Options;
            if (field.Source === 'Libraries') return page.Libraries || [];
            if (field.Source === 'Languages') return page.Languages || [];
            if (field.Source === 'WhisperModels') return page.WhisperModels || [];
            if (field.Source === 'DefaultLanguage') {
                // Only the kept languages: the default can't go to an audio track that gets removed.
                var names = {};
                (page.Languages || []).forEach(function (l) { names[l.Value] = l.Name; });
                var kept = splitList(values.KeepLanguages).filter(function (c) { return c !== 'und'; })
                    .map(function (c) { return { Value: c, Name: names[c] || c }; })
                    .sort(function (a, b) { return a.Name.localeCompare(b.Name); });
                return [{ Value: '', Name: 'Automatic' }].concat(kept);
            }
            return [];
        }

        function description(field) {
            return field.Description ? h('div', { class: 'sr-help', text: field.Description }) : null;
        }

        function boolControl(field) {
            var box = h('input', { type: 'checkbox', checked: values[field.Name] === 'true',
                onchange: function () { setValue(field.Name, box.checked ? 'true' : 'false'); } });
            redraw[field.Name] = function () { box.checked = values[field.Name] === 'true'; };
            return h('label', { class: 'sr-check' }, [box, h('span', {}, [
                h('strong', { text: field.Label }),
                field.Description ? h('br') : null,
                field.Description ? h('span', { class: 'sr-muted', text: field.Description }) : null
            ])]);
        }

        function selectControl(field) {
            var select = h('select', { id: 'sr_' + field.Name, onchange: function () { setValue(field.Name, select.value); } });
            function fill() {
                var current = values[field.Name] || '';
                select.innerHTML = '';
                var choices = choicesFor(field);
                if (field.Source === 'DefaultLanguage' && choices.every(function (c) { return c.Value !== current; })) {
                    values[field.Name] = current = '';
                }
                choices.forEach(function (c) { select.appendChild(h('option', { value: c.Value, text: c.Name })); });
                select.value = current;
            }
            fill();
            redraw[field.Name] = fill;
            return h('div', { class: 'sr-field' }, [h('label', { for: 'sr_' + field.Name, text: field.Label }), select, description(field)]);
        }

        function multiSelectControl(field) {
            var choices = choicesFor(field);
            var long = choices.length > 20;
            var filter = long ? h('input', { type: 'text', class: 'sr-filter', placeholder: 'Type to find…', oninput: function () { draw(); } }) : null;
            var chips = h('div', { class: 'sr-chips' });
            var picked = h('div', { class: 'sr-picked sr-muted' });
            var names = {};
            choices.forEach(function (c) { names[c.Value] = c.Name; });

            function draw() {
                var selected = splitList(values[field.Name]);
                var q = filter ? filter.value.trim().toLowerCase() : '';
                chips.innerHTML = '';
                // Picked ones first, so they're easy to see in a long list.
                choices.slice().sort(function (a, b) {
                    return (selected.indexOf(b.Value) >= 0) - (selected.indexOf(a.Value) >= 0);
                }).forEach(function (c) {
                    var on = selected.indexOf(c.Value) >= 0;
                    if (q && !on && c.Name.toLowerCase().indexOf(q) < 0 && c.Value.toLowerCase().indexOf(q) < 0) return;
                    var box = h('input', { type: 'checkbox', checked: on, onchange: function () {
                        var now = splitList(values[field.Name]).filter(function (v) { return v !== c.Value; });
                        if (box.checked) now.push(c.Value);
                        setValue(field.Name, now.join(','));
                        draw();
                    } });
                    chips.appendChild(h('label', { class: 'sr-chip' + (on ? ' on' : '') }, [box, c.Name]));
                });
                picked.textContent = selected.length
                    ? 'Picked: ' + selected.map(function (v) { return names[v] || v; }).join(', ')
                    : 'Nothing picked.';
            }
            draw();
            redraw[field.Name] = draw;
            return h('div', { class: 'sr-field' }, [h('span', { class: 'sr-label', text: field.Label }), filter, chips, picked, description(field)]);
        }

        function textControl(field) {
            var input;
            if (field.Kind === 'multiline') {
                input = h('textarea', { id: 'sr_' + field.Name, rows: field.Lines || 6 });
            } else {
                input = h('input', { id: 'sr_' + field.Name, type: field.Kind === 'int' ? 'number' : 'text', min: field.Min, max: field.Max, step: field.Kind === 'int' ? 1 : null });
            }
            input.value = values[field.Name] || '';
            input.addEventListener('input', function () { setValue(field.Name, input.value); });
            redraw[field.Name] = function () { input.value = values[field.Name] || ''; };

            var control = input;
            if (field.Kind === 'folder') {
                var browse = h('button', { type: 'button', class: 'sr-btn', text: 'Browse…', onclick: function () {
                    require(['directorybrowser'], function (DirectoryBrowser) {
                        var picker = new DirectoryBrowser();
                        picker.show({
                            header: field.Label,
                            path: input.value,
                            includeFiles: false,
                            callback: function (path) {
                                if (path) { input.value = path; setValue(field.Name, path); }
                                picker.close();
                            }
                        });
                    });
                } });
                control = h('div', { class: 'sr-row' }, [input, browse]);
            }
            return h('div', { class: 'sr-field' }, [h('label', { for: 'sr_' + field.Name, text: field.Label }), control, description(field)]);
        }

        function fieldControl(field) {
            fields[field.Name] = field;
            var node = field.Kind === 'bool' ? boolControl(field)
                : field.Kind === 'multiselect' ? multiSelectControl(field)
                : field.Kind === 'select' ? selectControl(field)
                : textControl(field);
            // Settings that only show with another one on are set in a little.
            if (field.VisibleIf && field.VisibleIf.Is === 'IsTrue') node.classList.add('sr-indent');
            rows[field.Name] = node;
            return node;
        }

        // ---------------------------------------------------------------- the page's own parts

        function runWidget() {
            var box = h('div', { class: 'sr-status', id: 'srRunStatus', role: 'status' });
            showStatus(box, page.Status);
            return h('div', {}, [
                h('div', { class: 'sr-buttons' }, [
                    h('button', { type: 'button', class: 'sr-btn sr-primary', text: '▶ Run now', onclick: runNow }),
                    h('button', { type: 'button', class: 'sr-btn', text: '■ Stop', onclick: stopRun }),
                    h('span', { class: 'sr-muted', text: 'Saves your settings, then starts a run. Stop leaves the video being changed as it was. Scheduled runs: Scheduled Tasks → AudioRemover.' })
                ]),
                box,
                givenUpList()
            ]);
        }

        // The videos skipped after failures, with why; folded, as the list can be long.
        function givenUpList() {
            var lines = page.GivenUp || [];
            if (!lines.length) return null;
            return h('details', { class: 'sr-help' }, [
                h('summary', { text: 'Videos skipped after failures (tried again when the file or the settings change, or with \'Re-check every video\')' }),
                h('ul', {}, lines.map(function (l) { return h('li', { text: l }); }))
            ]);
        }

        function quickSetupWidget() {
            return h('div', { class: 'sr-buttons' }, [
                h('button', { type: 'button', class: 'sr-btn', text: 'Quick setup: English + no language', onclick: function () {
                    values.KeepLanguages = 'eng';
                    values.KeepUndefined = 'true';
                    Object.keys(redraw).forEach(function (k) { redraw[k](); });
                    applyConditions();
                    save();
                } }),
                h('span', { class: 'sr-muted', text: 'Keeps English and audio with no language, and saves.' })
            ]);
        }

        function restoreWidget() {
            var count = h('p', { class: 'sr-help', id: 'srBackupCount', text: page.BackupCount || '' });
            var status = h('div', { class: 'sr-status', id: 'srRestoreStatus', role: 'status' });
            var list = h('div', { id: 'srRestoreList' });
            // Filled with the reasons (and counts) the server finds once the list is shown.
            var why = h('select', { id: 'srRestoreWhy', title: 'Why the backup was made', onchange: function () {
                if (el('srRestoreList').childNodes.length) listBackups();
            } }, [h('option', { value: 'any', text: 'Any reason' })]);
            return h('div', {}, [
                count,
                h('div', { class: 'sr-buttons' }, [
                    h('label', { class: 'sr-muted', text: 'Why' }), why,
                    h('button', { type: 'button', class: 'sr-btn', text: '↺ Restore originals from backups…', onclick: listBackups }),
                    h('span', { class: 'sr-muted', text: 'Lists the videos with a backup to choose from. Nothing is restored until you confirm.' })
                ]),
                status,
                list,
                cleanupWidget()
            ]);
        }

        // Old backups are deleted by every run. This does it now, and also finds backup files in the libraries that
        // are on no list (left behind by versions before 1.0.2). The first click only counts, and lists the files.
        // The server does the looking off the request and keeps the count, so it is still here after this page is
        // drawn again or Emby restarts (up to 1.0.2 the count was lost then, and nothing showed).
        var cleanupTimer = null;
        function cleanupWidget() {
            var status = h('div', { class: 'sr-status', role: 'status' });
            var files = h('div', { class: 'sr-cleanup-files' });
            var confirmBtn = h('button', { type: 'button', class: 'sr-btn sr-danger', text: '🗑 Delete them', onclick: deleteThem });
            confirmBtn.style.display = 'none';
            var key = null;
            var findBtn = h('button', { type: 'button', class: 'sr-btn', text: '🧹 Clean up old backup files…', onclick: find });
            function failed(what) {
                return function (err) {
                    errorText(err).then(function (t) { showStatus(status, { Caption: 'Clean up', Text: what + ' failed: ' + t, State: 'Failed' }); });
                    findBtn.disabled = false;
                    confirmBtn.disabled = false;
                };
            }
            // Like the restore list: every file marked to delete has a tick box, ticked at first unless it may be the only copy. Only ticked files are deleted.
            var boxes = [];
            var all = h('input', { type: 'checkbox', title: 'Select all / none', onchange: function () {
                boxes.forEach(function (b) { b.checked = all.checked; });
                updateButton();
            } });
            function ticked() { return boxes.filter(function (b) { return b.checked; }); }
            function updateButton() {
                var n = ticked().length;
                confirmBtn.disabled = n === 0;
                confirmBtn.textContent = n === 0 ? '🗑 Delete selected' : n === 1 ? '🗑 Delete this file' : n === boxes.length ? '🗑 Delete all ' + n + ' files' : '🗑 Delete ' + n + ' files';
                all.checked = n > 0 && n === boxes.length;
                all.indeterminate = n > 0 && n < boxes.length;
            }
            function listFiles(list) {
                files.textContent = '';
                boxes = [];
                if (!list || !list.length) return;
                var rows = list.map(function (f) {
                    var box = null;
                    if (f.Delete) {
                        box = h('input', { type: 'checkbox', title: 'Delete this file', onchange: updateButton });
                        box.checked = !f.Unticked;
                        box.setAttribute('data-path', f.Path);
                        boxes.push(box);
                    }
                    return h('tr', { class: f.Delete ? '' : 'sr-muted' }, [
                        h('td', {}, box ? [box] : []), h('td', { class: 'sr-path', text: f.Path }), h('td', { text: f.Size || '' }), h('td', { text: f.Why || '' })
                    ]);
                });
                var table = h('table', { class: 'sr-table' }, [
                    h('thead', {}, [h('tr', {}, [h('th', {}, boxes.length ? [all] : []), h('th', { text: 'Backup file' }), h('th', { text: 'Size' }), h('th', { text: 'Why' })])]),
                    h('tbody', {}, rows)
                ]);
                // More than 10 rows: the table scrolls in a box 10 rows high, so the buttons stay in reach.
                var scroller = h('div', { class: 'sr-scroll' }, [table]);
                files.appendChild(scroller);
                if (rows.length > 10) {
                    var tenth = rows[9];
                    scroller.style.maxHeight = (tenth.offsetTop + tenth.offsetHeight + 40) + 'px';
                    scroller.style.overflowY = 'auto';
                }
                updateButton();
            }
            function show(r) {
                if (!r) return;
                key = r.Key || null;
                showStatus(status, r.Status);
                listFiles(r.Files);
                findBtn.disabled = !!r.Running;
                confirmBtn.style.display = r.CanDelete && !r.Running ? '' : 'none';
                confirmBtn.disabled = r.CanDelete && boxes.length > 0 && ticked().length === 0;
                if (r.Running) watch();
                return r;
            }
            // While the server is looking or deleting. Stops when this widget is no longer on the page.
            function watch() {
                clearTimeout(cleanupTimer);
                cleanupTimer = setTimeout(function () {
                    if (!status.isConnected) return;
                    getJson('AudioRemover/CleanBackups').then(function (r) {
                        show(r);
                        if (!r.Running && r.Deleted) countAgain();
                    }, watch);
                }, 3000);
            }
            function countAgain() {
                var list = el('srRestoreList');
                if (list) list.innerHTML = '';
                getJson('AudioRemover/Page').then(function (p) { var c = el('srBackupCount'); if (c && p.BackupCount) c.textContent = p.BackupCount; });
            }
            function find() {
                findBtn.disabled = true;
                confirmBtn.style.display = 'none';
                files.textContent = '';
                showStatus(status, { Caption: 'Clean up', Text: 'Looking through the libraries for old backup files…', State: 'InProgress' });
                postJson('AudioRemover/CleanBackups', {}).then(show, failed('Looking'));
            }
            function deleteThem() {
                var picked = ticked().map(function (b) { return b.getAttribute('data-path'); });
                if (boxes.length && !picked.length) return;
                var what = picked.length === 1 ? 'the ticked backup file' : 'the ' + picked.length + ' ticked backup files';
                var typed = window.prompt('Delete ' + what + ' for good? The videos stay as they are now, but can never be restored from these backups. Type Delete to confirm.', '');
                if (typed === null) return;
                if (typed.trim().toLowerCase() !== 'delete') {
                    showStatus(status, { Caption: 'Clean up', Text: 'Nothing deleted: type Delete to confirm.', State: 'Warning' });
                    return;
                }
                confirmBtn.disabled = true;
                findBtn.disabled = true;
                showStatus(status, { Caption: 'Clean up', Text: 'Deleting…', State: 'InProgress' });
                postJson('AudioRemover/CleanBackups', { Key: key, Confirm: typed, Paths: picked.join('\n') }).then(show, failed('Deleting'));
            }
            // A count from before this page was drawn, or a look that is still going.
            getJson('AudioRemover/CleanBackups').then(show, function () { });
            return h('div', {}, [
                h('div', { class: 'sr-buttons' }, [
                    findBtn, confirmBtn,
                    h('span', { class: 'sr-muted', text: 'Counts and lists the backups that are past their time, and backup files left behind in the libraries. Untick any you want to keep; nothing is deleted until you confirm. Backups past their time are still deleted by the next run.' })
                ]),
                status,
                files
            ]);
        }

        function listBackups() {
            var status = el('srRestoreStatus');
            var list = el('srRestoreList');
            var whySelect = el('srRestoreWhy');
            var why = whySelect.value || 'any';
            list.innerHTML = '';
            showStatus(status, { Text: 'Looking for backups…', State: 'InProgress' });
            getJson('AudioRemover/Backups', { Why: why }).then(function (r) {
                backupList = r;
                // The reasons, with counts; a reason that's gone falls back to "Any reason".
                whySelect.innerHTML = '';
                whySelect.appendChild(h('option', { value: 'any', text: 'Any reason' }));
                (r.Reasons || []).forEach(function (x) { whySelect.appendChild(h('option', { value: x.Value, text: x.Label + ' (' + x.Count + ')' })); });
                whySelect.value = [].some.call(whySelect.options, function (o) { return o.value === why; }) ? why : 'any';
                if (r.Refusal) { showStatus(status, { Caption: 'Restore', Text: r.Refusal, State: 'Warning' }); return; }
                showStatus(status, { Caption: 'Restore', State: 'Warning', Text:
                    'Tick the videos to restore, then click Restore selected. Each one is replaced by the original from its backup, ' +
                    'undoing everything AudioRemover changed in it.' +
                    (r.Total > r.Items.length ? ' Only the newest ' + r.Items.length + ' of ' + r.Total + ' are listed; restore older ones in another go.' : '') });

                var boxes = [];
                var restoreBtn = h('button', { type: 'button', class: 'sr-btn sr-danger', text: 'Restore selected', disabled: true, onclick: restoreSelected });
                var deleteBtn = h('button', { type: 'button', class: 'sr-btn', text: '🗑 Delete selected backups', disabled: true, onclick: deleteSelected });
                function updateButton() {
                    var n = boxes.filter(function (b) { return b.checked; }).length;
                    restoreBtn.disabled = n === 0;
                    deleteBtn.disabled = n === 0;
                    deleteBtn.textContent = n === 0 ? '🗑 Delete selected backups' : n === 1 ? '🗑 Delete this backup' : '🗑 Delete ' + n + ' backups';
                    restoreBtn.textContent = n === 0 ? 'Restore selected' : n === 1 ? 'Restore this video' : 'Restore ' + n + ' videos';
                    all.checked = n > 0 && n === boxes.length;
                }
                var all = h('input', { type: 'checkbox', title: 'Select all', onchange: function () {
                    boxes.forEach(function (b) { b.checked = all.checked; });
                    updateButton();
                } });
                var table = h('table', { class: 'sr-table' }, [h('tr', {}, [h('th', {}, [all]), h('th', { text: 'Video' }), h('th', { text: 'Backup made' })])]);
                r.Items.forEach(function (item, i) {
                    var box = h('input', { type: 'checkbox', 'data-index': String(i), onchange: updateButton });
                    boxes.push(box);
                    table.appendChild(h('tr', {}, [
                        h('td', {}, [box]),
                        h('td', {}, [h('div', { class: 'sr-file', text: item.File }), h('div', { class: 'sr-folder', text: item.Folder }),
                            item.Missing ? h('div', { class: 'sr-folder', text: 'Backup missing — will be skipped.' }) : null,
                            item.Newer ? h('div', { class: 'sr-folder', text: 'The file there now is a newer copy than the one AudioRemover changed. It is restored only when this line is the only one ticked, and the newer copy is then kept beside it (name ends in .audioremover-newer).' }) : null]
                            .concat((item.Changes || []).map(function (line) { return h('div', { class: 'sr-change', text: line }); }))
                            .concat(item.ChangesNote ? [h('div', { class: 'sr-change sr-unrecorded', text: item.ChangesNote })] : [])),
                        h('td', { text: item.Made })
                    ]));
                });

                function restoreSelected() {
                    var picked = boxes.filter(function (b) { return b.checked; }).map(function (b) { return b.getAttribute('data-index'); });
                    if (!picked.length) return;
                    var what = picked.length === 1 ? 'this video' : 'these ' + picked.length + ' videos';
                    if (!window.confirm('Restore ' + what + '? Each one is replaced by its original from the backup, undoing what AudioRemover changed.')) return;
                    restoreBtn.disabled = true;
                    postJson('AudioRemover/Restore', { Key: backupList.Key, Indexes: picked.join(','), Why: why }).then(function (s) {
                        showStatus(status, s);
                        list.innerHTML = '';
                    }, function (err) {
                        errorText(err).then(function (t) { showStatus(status, { Caption: 'Restore', Text: 'Restore failed: ' + t, State: 'Failed' }); });
                        restoreBtn.disabled = false;
                    });
                }

                // Deleting a backup can't be undone, so the word has to be typed (any capitals); the server checks it too.
                function deleteSelected() {
                    var picked = boxes.filter(function (b) { return b.checked; }).map(function (b) { return b.getAttribute('data-index'); });
                    if (!picked.length) return;
                    var what = picked.length === 1 ? 'this backup' : 'these ' + picked.length + ' backups';
                    var typed = window.prompt('Delete ' + what + ' for good? The ' + (picked.length === 1 ? 'video' : 'videos') +
                        ' stay as they are now, but can never be restored. Type Delete to confirm.', '');
                    if (typed === null) return;
                    if (typed.trim().toLowerCase() !== 'delete') {
                        showStatus(status, { Caption: 'Restore', Text: 'Nothing deleted: type Delete to confirm.', State: 'Warning' });
                        return;
                    }
                    deleteBtn.disabled = true;
                    postJson('AudioRemover/DeleteBackups', { Key: backupList.Key, Indexes: picked.join(','), Why: why, Confirm: typed }).then(function (s) {
                        showStatus(status, s);
                        list.innerHTML = '';
                        getJson('AudioRemover/Page').then(function (p) { var c = el('srBackupCount'); if (c && p.BackupCount) c.textContent = p.BackupCount; });
                    }, function (err) {
                        errorText(err).then(function (t) { showStatus(status, { Caption: 'Restore', Text: 'Delete failed: ' + t, State: 'Failed' }); });
                        deleteBtn.disabled = false;
                    });
                }

                // More than 10 rows: the table scrolls in a box 10 rows high, so the buttons stay in reach.
                var scroller = h('div', { class: 'sr-scroll' }, [table]);
                list.appendChild(h('div', { class: 'sr-card' }, [scroller, h('div', { class: 'sr-buttons' }, [restoreBtn, deleteBtn,
                    h('button', { type: 'button', class: 'sr-btn', text: 'Cancel', onclick: function () { list.innerHTML = ''; showStatus(status, null); } })])]));
                if (r.Items.length > 10) {
                    var tenth = table.rows[10];   // rows[0] is the header
                    scroller.style.maxHeight = (tenth.offsetTop + tenth.offsetHeight + 2) + 'px';
                    scroller.style.overflowY = 'auto';
                }
            }, function (err) {
                errorText(err).then(function (t) { showStatus(status, { Caption: 'Restore', Text: 'Couldn\'t list the backups: ' + t, State: 'Failed' }); });
            });
        }

        function logsWidget() {
            var select = h('select', { id: 'srLogPick', onchange: function () { loadLog(select.value); } });
            (page.Logs || []).forEach(function (n) { select.appendChild(h('option', { value: n, text: n })); });
            if (!(page.Logs || []).length) select.appendChild(h('option', { value: '', text: 'No runs yet' }));
            return h('div', {}, [
                h('div', { class: 'sr-field' }, [
                    h('label', { for: 'srLogPick', text: 'Logs' }),
                    select,
                    h('div', { class: 'sr-help', text: 'Pick an older run to see its log. ' + '"changes-history.txt" lists every video AudioRemover changed and the tracks it removed; it is kept when run logs are deleted.' })
                ]),
                h('div', { class: 'sr-buttons' }, [
                    h('a', { class: 'sr-btn', id: 'srLogOpen', target: '_blank', rel: 'noopener', text: 'Open in a new window ↗' }),
                    h('a', { class: 'sr-btn', id: 'srLogDownload', text: '⬇ Download' }),
                    h('button', { type: 'button', class: 'sr-btn', text: '⟳ Refresh', onclick: function () { loadLog(select.value); } })
                ]),
                h('textarea', { id: 'srLogText', rows: 24, readonly: true, spellcheck: 'false' })
            ]);
        }

        function loadLog(name) {
            var select = el('srLogPick');
            if (!select) return;
            getJson('AudioRemover/LogView', { Name: name || select.value || '' }).then(function (r) {
                el('srLogText').value = r.Text || '';
                var has = !!r.Name;
                [['srLogOpen', r.OpenUrl], ['srLogDownload', r.DownloadUrl]].forEach(function (x) {
                    var a = el(x[0]);
                    a.style.display = has ? '' : 'none';
                    if (has) a.href = x[1];
                });
                if (has) {
                    if (![].some.call(select.options, function (o) { return o.value === r.Name; })) {
                        select.insertBefore(h('option', { value: r.Name, text: r.Name }), select.firstChild);
                    }
                    select.value = r.Name;
                }
            }, function (err) {
                errorText(err).then(function (t) { el('srLogText').value = 'Couldn\'t read the log: ' + t; });
            });
        }

        function stopRun() {
            postJson('AudioRemover/Stop').then(function (s) {
                showStatus(el('srRunStatus'), s);
                pollIfRunning({ State: 'InProgress' });
            }, function (err) {
                errorText(err).then(function (t) { showStatus(el('srRunStatus'), { Caption: 'Status', Text: 'Couldn\'t stop: ' + t, State: 'Failed' }); });
            });
        }

        // ---------------------------------------------------------------- Whisper (Listen tab)

        var whisperTimer = null;

        function whisperWidget() {
            var box = h('div', { class: 'sr-status', id: 'srWhisperStatus', role: 'status' });
            showStatus(box, page.Whisper);
            return h('div', {}, [
                h('div', { class: 'sr-buttons' }, [
                    h('button', { type: 'button', class: 'sr-btn', text: '⬇ Download Whisper', onclick: function () {
                        save().then(function (ok) {
                            if (!ok) return;
                            postJson('AudioRemover/Whisper').then(function (s) { showStatus(box, s); pollWhisper(s); },
                                function (err) { errorText(err).then(function (t) { showStatus(box, { Caption: 'Whisper', Text: 'Couldn\'t start the download: ' + t, State: 'Failed' }); }); });
                        });
                    } }),
                    h('span', { class: 'sr-muted', text: page.WhisperNote || '' })
                ]),
                box
            ]);
        }

        function pollWhisper(status) {
            clearTimeout(whisperTimer);
            if (!status || status.State !== 'InProgress') return;
            whisperTimer = setTimeout(function () {
                getJson('AudioRemover/Whisper').then(function (s) {
                    var box = el('srWhisperStatus');
                    if (box) showStatus(box, s);
                    pollWhisper(s);
                }, function () { pollWhisper(status); });
            }, 3000);
        }

        // ---------------------------------------------------------------- Text to remove (Track names tab)

        function titleCheckWidget() {
            var sample = h('input', { type: 'text', id: 'srTitleSample', placeholder: 'e.g. English 5.1 - www.SomeSite.com' });
            var box = h('div', { class: 'sr-status', id: 'srTitleCheck', role: 'status' });
            showStatus(box, page.TitleAdsCheck);
            function check() {
                postJson('AudioRemover/TitleAds/Check', { List: values.TitleAds || '', Sample: sample.value }).then(function (s) { showStatus(box, s); },
                    function (err) { errorText(err).then(function (t) { showStatus(box, { Caption: 'Text to remove', Text: 'Couldn\'t check: ' + t, State: 'Failed' }); }); });
            }
            sample.addEventListener('keydown', function (e) { if (e.key === 'Enter') { e.preventDefault(); check(); } });
            return h('div', {}, [
                h('div', { class: 'sr-field' }, [
                    h('label', { for: 'srTitleSample', text: 'Try the list on a name' }),
                    sample,
                    h('div', { class: 'sr-help', text: 'Optional: paste a track name or title to see what\'s left of it when you click Check the list. Not saved.' })
                ]),
                h('div', { class: 'sr-buttons' }, [
                    h('button', { type: 'button', class: 'sr-btn', text: '✓ Check the list', onclick: check }),
                    h('button', { type: 'button', class: 'sr-btn', text: '↺ Reset to default', onclick: function () {
                        if (!window.confirm('Put back the list AudioRemover comes with? Your own entries in "Text to remove" are replaced.')) return;
                        values.TitleAds = page.DefaultTitleAds || '';
                        if (redraw.TitleAds) redraw.TitleAds();
                        save().then(check);
                    } }),
                    h('span', { class: 'sr-muted', text: 'Check: every entry, without a run — what\'s skipped and why.' })
                ]),
                box
            ]);
        }

        // ---------------------------------------------------------------- suggestions (Track names tab)

        var suggestedShown = null;   // the box as the page last showed it, so a save can tell what was taken out or typed
        var suggestTimer = null;

        function suggestionsWidget() {
            var status = h('div', { class: 'sr-status', id: 'srSuggestStatus', role: 'status' });
            var boxText = h('textarea', { id: 'srSuggested', rows: 6, spellcheck: 'false', oninput: markDirty });
            var places = h('div', { id: 'srPlaces' });
            var node = h('div', {}, [
                h('div', { class: 'sr-buttons' }, [
                    h('button', { type: 'button', class: 'sr-btn', text: '🔍 Find text to remove', onclick: function () {
                        save().then(function (ok) {
                            if (!ok) return;
                            postJson('AudioRemover/Suggestions/Find').then(function (r) { showSuggestions(r); pollSuggestions(r.Status); },
                                function (err) { errorText(err).then(function (t) { showStatus(status, { Caption: 'Find text to remove', Text: 'Couldn\'t start: ' + t, State: 'Failed' }); }); });
                        });
                    } }),
                    h('span', { class: 'sr-muted', text: 'Saves, then reads the track names Emby has for your libraries (no files are opened) and suggests text the list misses.' })
                ]),
                status,
                h('div', { class: 'sr-field' }, [
                    h('label', { for: 'srSuggested', text: 'Suggested text' }),
                    boxText,
                    h('div', { class: 'sr-help', text: 'Found in your track names, not on the list yet. Edit lines, delete them (they\'re not suggested again) or type your own, same format as "Text to remove". Then click Add to the list.' })
                ]),
                h('div', { class: 'sr-buttons' }, [
                    h('button', { type: 'button', class: 'sr-btn sr-primary', text: '＋ Add to the list', onclick: addSuggestions }),
                    h('span', { class: 'sr-muted', text: 'Adds every line to "Text to remove" (kept sorted) and saves. A line that fails the list\'s checks stays in the box.' })
                ]),
                places
            ]);
            setTimeout(function () { showSuggestions(page.Suggestions); }, 0);
            return node;
        }

        function showSuggestions(r) {
            if (!r) return;
            var status = el('srSuggestStatus');
            if (status && r.Status) showStatus(status, r.Status);
            var box = el('srSuggested');
            if (box && r.Text != null) { box.value = r.Text; suggestedShown = r.Text; }
            var places = el('srPlaces');
            if (places && r.Places) {
                places.innerHTML = '';
                if (r.Places.length) {
                    var list = h('ul', { class: 'sr-places' });
                    r.Places.forEach(function (p) { list.appendChild(h('li', {}, [h('code', { text: p.Entry }), ' — ', p.Where])); });
                    places.appendChild(h('span', { class: 'sr-label', text: 'Where they were found' }));
                    places.appendChild(list);
                }
            }
        }

        function addSuggestions() {
            // Taken before the save: that fills the box again from what is saved, which may leave out lines typed here.
            var typed = el('srSuggested').value;
            var shown = suggestedShown;
            save().then(function (ok) {
                if (!ok) return;
                postJson('AudioRemover/Suggestions/Add', { SuggestedText: typed, SuggestedTextShown: shown }).then(function (r) {
                    if (r.Values) {
                        values = Object.assign({}, r.Values);
                        Object.keys(redraw).forEach(function (k) { redraw[k](); });
                        applyConditions();
                    }
                    showSuggestions(r);
                }, function (err) {
                    errorText(err).then(function (t) { showStatus(el('srSuggestStatus'), { Caption: 'Find text to remove', Text: 'Couldn\'t add: ' + t, State: 'Failed' }); });
                });
            });
        }

        function pollSuggestions(status) {
            clearTimeout(suggestTimer);
            if (!status || status.State !== 'InProgress') return;
            suggestTimer = setTimeout(function () {
                getJson('AudioRemover/Suggestions').then(function (r) {
                    // While the search runs only the status changes; the box is refreshed once it's done.
                    if (r.Status && r.Status.State === 'InProgress') showStatus(el('srSuggestStatus'), r.Status);
                    else showSuggestions(r);
                    pollSuggestions(r.Status);
                }, function () { pollSuggestions(status); });
            }, 3000);
        }

        // ---- Updates: the status line, Check for updates now, and Install now when a newer release is out.

        function showUpdate(u) {
            var box = el('srUpdateStatus');
            if (!box || !u) return;
            showStatus(box, u.Status);
            var install = el('srUpdateInstall');
            install.style.display = u.Available ? '' : 'none';
            install.textContent = '⬇ Install v' + (u.Available || '') + ' now';
            var notes = el('srUpdateNotes');
            notes.style.display = u.ReleaseUrl ? '' : 'none';
            if (u.ReleaseUrl) notes.href = u.ReleaseUrl;
        }

        function startUpdate(install) {
            // Unsaved changes are saved first, so the check goes by "Install updates automatically" as the page shows it.
            (dirty ? save() : Promise.resolve(true)).then(function (ok) {
                if (!ok) return;
                postJson('AudioRemover/Update', { Install: install }).then(function (u) {
                    showUpdate(u);
                    pollUpdate(u.Status);
                }, function (err) {
                    errorText(err).then(function (t) { showStatus(el('srUpdateStatus'), { Caption: 'Updates', Text: 'Could not start: ' + t, State: 'Failed' }); });
                });
            });
        }

        var updateTimer;
        function pollUpdate(status) {
            clearTimeout(updateTimer);
            if (hidden || !status || status.State !== 'InProgress') return;
            updateTimer = setTimeout(function () {
                getJson('AudioRemover/Update/Status').then(function (u) {
                    showUpdate(u);
                    pollUpdate(u.Status);
                }, function () { pollUpdate(status); });
            }, 3000);
        }

        function updateWidget() {
            var node = h('div', {}, [
                h('div', { class: 'sr-buttons' }, [
                    h('button', { type: 'button', class: 'sr-btn', text: '🔄 Check for updates now', onclick: function () { startUpdate(false); } }),
                    h('button', { type: 'button', class: 'sr-btn sr-primary', id: 'srUpdateInstall', style: 'display:none', onclick: function () { startUpdate(true); } }),
                    h('a', { class: 'sr-btn', id: 'srUpdateNotes', target: '_blank', rel: 'noopener', style: 'display:none', text: 'Release notes ↗' })
                ]),
                h('div', { class: 'sr-status', id: 'srUpdateStatus', role: 'status' })
            ]);
            // Drawn once it's on the page, since showUpdate finds its parts by id.
            setTimeout(function () { showUpdate(page.UpdateStatus); }, 0);
            return node;
        }

        var WIDGETS = { run: runWidget, quickSetup: quickSetupWidget, restore: restoreWidget, logs: logsWidget,
            whisper: whisperWidget, titleCheck: titleCheckWidget, suggestions: suggestionsWidget, update: updateWidget };

        // ---------------------------------------------------------------- draw

        function draw() {
            el('srTitle').textContent = page.Title;
            el('srLead').textContent = page.Description;
            var tabs = el('srTabs');
            var panels = el('srPanels');
            tabs.innerHTML = '';
            panels.innerHTML = '';
            fields = {}; rows = {}; redraw = {}; conditional = [];

            page.Tabs.forEach(function (tab) {
                tabs.appendChild(h('button', { type: 'button', class: 'sr-tab', role: 'tab', 'data-tab': tab.Id, text: tab.Name,
                    onclick: function () { showTab(tab.Id); } }));
                var panel = h('section', { class: 'sr-panel', 'data-panel': tab.Id });
                tab.Entries.forEach(function (e) {
                    var node = null;
                    if (e.Kind === 'heading') node = h('h3', { text: e.Text });
                    else if (e.Kind === 'field') node = fieldControl(e.Field);
                    else if (WIDGETS[e.Text]) node = WIDGETS[e.Text]();
                    if (!node) return;
                    if (e.VisibleIf) conditional.push([node, e.VisibleIf]);
                    panel.appendChild(node);
                });
                if (tab.Help && tab.Help.length) {
                    var dl = h('dl');
                    tab.Help.forEach(function (x) { dl.appendChild(h('dt', { text: x.Setting })); dl.appendChild(h('dd', { text: x.Text })); });
                    panel.appendChild(h('div', { class: 'sr-helpbox' }, [h('h3', { text: 'Help' }), dl]));
                }
                panels.appendChild(panel);
            });
            applyConditions();

            var start = 'Run';
            try { start = sessionStorage.getItem('audioRemoverTab') || 'Run'; } catch (e) { }
            if (!page.Tabs.some(function (t) { return t.Id === start; })) start = 'Run';
            showTab(start);
        }

        // ---------------------------------------------------------------- load / save / run

        function load() {
            el('srLoadError').textContent = '';
            getJson('AudioRemover/Page').then(function (p) {
                page = p;
                values = Object.assign({}, p.Values);
                loaded = true;
                recheckTouched = false;
                el('srBanner').textContent = p.Banner || '';
                dirty = false;
                draw();
                setSaveStatus('');
                refreshCounts();
                pollIfRunning(p.Status);
                pollUpdate(p.UpdateStatus && p.UpdateStatus.Status);
                pollWhisper(p.Whisper);
                pollSuggestions(p.Suggestions && p.Suggestions.Status);
            }, function (err) {
                errorText(err).then(function (t) { el('srLoadError').textContent = 'Couldn\'t load the settings: ' + t; });
            });
        }

        function save() {
            if (!loaded) return Promise.resolve(false);
            setSaveStatus('Saving…');
            var box = el('srSuggested');
            var body = { Json: JSON.stringify(values), RecheckChanged: recheckTouched };
            if (box) { body.SuggestedText = box.value; body.SuggestedTextShown = suggestedShown; }
            return postJson('AudioRemover/Settings', body).then(function (r) {
                if (!r.Ok) {
                    setSaveStatus(r.Message);
                    return false;
                }
                values = Object.assign({}, r.Values);
                recheckTouched = false;
                el('srBanner').textContent = '';
                Object.keys(redraw).forEach(function (k) { redraw[k](); });
                applyConditions();
                if (r.Suggestions) showSuggestions(r.Suggestions);
                dirty = false;
                setSaveStatus('Saved.');
                refreshCounts();
                if (window.Dashboard && Dashboard.processPluginConfigurationUpdateResult) {
                    try { Dashboard.processPluginConfigurationUpdateResult(); } catch (e) { }
                }
                return true;
            }, function (err) {
                return errorText(err).then(function (t) { setSaveStatus('Not saved: ' + t); return false; });
            });
        }

        function runNow() {
            save().then(function (ok) {
                if (!ok) return;
                postJson('AudioRemover/Run').then(function (s) {
                    showStatus(el('srRunStatus'), s);
                    pollIfRunning({ State: 'InProgress' });
                }, function (err) {
                    errorText(err).then(function (t) { showStatus(el('srRunStatus'), { Caption: 'Status', Text: 'Couldn\'t start: ' + t, State: 'Failed' }); });
                });
            });
        }

        // A run turns "Re-check every video" off once it has acted on it: the tick here goes too.
        function showRecheck() {
            getJson('AudioRemover/Page').then(function (p) {
                if (recheckTouched || !p.Values || values.ReprocessAll === p.Values.ReprocessAll) return;
                values.ReprocessAll = p.Values.ReprocessAll;
                if (redraw.ReprocessAll) redraw.ReprocessAll();
            }, function () { });
        }

        // While a run is going, the status line follows it.
        function pollIfRunning(status) {
            clearTimeout(pollTimer);
            if (hidden || !status || status.State !== 'InProgress') return;
            pollTimer = setTimeout(function () {
                getJson('AudioRemover/Status').then(function (s) {
                    var box = el('srRunStatus');
                    if (box) showStatus(box, s);
                    // The boxes follow a run, but not at every look: working them out takes the server longer.
                    if (!s || s.State !== 'InProgress' || Date.now() - countsAsked > 30000) refreshCounts();
                    if (s && s.State !== 'InProgress') showRecheck();
                    pollIfRunning(s);
                }, function () { pollIfRunning(status); });
            }, 4000);
        }

        // The server only gives a log to a signed-in admin, and a new window has no login: the page fetches it and shows
        // or saves what came. Every link to a log goes through here.
        view.addEventListener('click', function (e) {
            var link = e.target && e.target.closest ? e.target.closest('a[href]') : null;
            var parts = link && /^(AudioRemover\/Log)\?Name=([^&]*)(&Download=true)?$/.exec(link.getAttribute('href') || '');
            if (!parts) return;
            e.preventDefault();
            e.stopPropagation();
            var name = decodeURIComponent(parts[2]);
            var download = !!parts[3];
            // Opened now, while the click still counts: a window opened after the answer would be blocked.
            var win = download ? null : window.open('about:blank', '_blank');
            if (win) win.opener = null;
            api().ajax({ type: 'GET', url: api().getUrl(parts[1], { Name: name }), dataType: 'text' }).then(function (r) {
                return r && typeof r.text === 'function' ? r.text() : r;
            }).then(function (text) {
                var url = URL.createObjectURL(new Blob([text || ''], { type: 'text/plain;charset=utf-8' }));
                if (win) win.location.replace(url);
                else {
                    var save = h('a', { href: url, download: name });
                    document.body.appendChild(save);
                    save.click();
                    document.body.removeChild(save);
                }
                setTimeout(function () { URL.revokeObjectURL(url); }, 10 * 60 * 1000);
            }).catch(function (err) {
                if (win) win.close();
                errorText(err).then(function (t) { window.alert('Couldn\'t open the log ' + name + ': ' + t); });
            });
        });

        el('srForm').addEventListener('submit', function (e) { e.preventDefault(); save(); return false; });
        el('srSaveTop').addEventListener('click', function () { save(); });
        el('srRunTop').addEventListener('click', function () { showTab('Run'); runNow(); });

        view.addEventListener('viewshow', function () { hidden = false; load(); });
        view.addEventListener('viewhide', function () { hidden = true; closeCountList(); clearTimeout(pollTimer); clearTimeout(whisperTimer); clearTimeout(suggestTimer); clearTimeout(updateTimer); });
    };
});
