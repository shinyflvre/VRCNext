const AST_SCOPES = [
    ['all', 'autostarts.scope.all', 'Desktop and VR'],
    ['desktop', 'autostarts.scope.desktop', 'Desktop'],
    ['vr', 'autostarts.scope.vr', 'VR'],
];
const AST_RUN_POLICIES = [
    ['always', 'autostarts.run.always', 'Launch every time'],
    ['skipIfRunning', 'autostarts.run.skip_if_running', 'Only if not running'],
];
const AST_STOP_POLICIES = [
    ['keepRunning', 'autostarts.stop.keep_running', 'Keep running'],
    ['close', 'autostarts.stop.close', 'Close app'],
];
const AST_MAX_DELAY = 3600;

let _astApps = [];
let _astStopTools = false;
let _astSelectedId = '';
let _astLoaded = false;

function openAutostartsModal() {
    const overlay = document.getElementById('modalAutostarts');
    if (!overlay) return;
    overlay.style.display = 'flex';
    astRender();
    sendToCS({ action: 'autoStartAppsGet' });
}

function closeAutostartsModal() {
    const overlay = document.getElementById('modalAutostarts');
    if (overlay) overlay.style.display = 'none';
}

function astOnState(payload) {
    _astApps = Array.isArray(payload?.apps) ? payload.apps.map(a => ({ ...a })) : [];
    _astStopTools = !!payload?.stopTools;
    _astLoaded = true;
    if (!_astApps.some(a => a.id === _astSelectedId)) _astSelectedId = _astApps[0]?.id || '';
    astRender();
}

function _astSave() {
    sendToCS({ action: 'autoStartAppsSave', apps: _astApps, stopTools: _astStopTools });
}

function _astSelected() {
    return _astApps.find(a => a.id === _astSelectedId) || null;
}

function _astDefaultName(path) {
    const file = String(path || '').split(/[\\/]/).pop() || '';
    return file.replace(/\.[^.]+$/, '') || 'App';
}

function _astFileName(path) {
    return String(path || '').split(/[\\/]/).pop() || '';
}

function _astNewId() {
    return Date.now().toString(36) + Math.random().toString(36).slice(2, 10);
}

function _astOptionLabel(list, value) {
    const hit = list.find(o => o[0] === value) || list[0];
    return t(hit[1], hit[2]);
}

function astRender() {
    const toggle = document.getElementById('astStopTools');
    if (toggle) toggle.checked = _astStopTools;
    _astRenderList();
    _astRenderEditor();
}

function _astRenderList() {
    const list = document.getElementById('astList');
    if (!list) return;
    if (!_astLoaded) {
        list.innerHTML = `<div class="mt-empty">${esc(t('common.loading', 'Loading...'))}</div>`;
        return;
    }
    const addCard = `<div class="fd-group-card ast-add-card" style="margin-bottom:0;" onclick="astAddApp()">
            <div class="fd-group-icon fd-group-icon-empty" style="display:flex;align-items:center;justify-content:center;"><span class="msi" style="font-size:18px;">add</span></div>
            <div class="fd-group-card-info">
                <div class="fd-group-card-name">${esc(t('settings.launch.add_app', 'Add App'))}</div>
                <div class="fd-group-card-meta">${esc(t('autostarts.add_sub', 'New autostart app'))}</div>
            </div>
        </div>`;
    list.innerHTML = _astApps.map(app => {
        const sel = app.id === _astSelectedId;
        const meta = [_astOptionLabel(AST_SCOPES, app.scope), _astFileName(app.target)].filter(Boolean).join(' · ');
        return `<div class="fd-group-card${sel ? ' ci-group-selected' : ''}" style="margin-bottom:0;" data-ast-id="${esc(app.id)}" onclick="astSelect('${jsq(app.id)}')">
            <div class="fd-group-icon fd-group-icon-empty" style="display:flex;align-items:center;justify-content:center;"><span class="msi" style="font-size:18px;">apps</span></div>
            <div class="fd-group-card-info"${app.enabled ? '' : ' style="opacity:.45;"'}>
                <div class="fd-group-card-name" style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">${esc(app.name || _astDefaultName(app.target))}</div>
                <div class="fd-group-card-meta">${esc(meta)}</div>
            </div>
            <label class="toggle" onclick="event.stopPropagation()" title="${esc(t('autostarts.enabled', 'Enabled'))}"><input type="checkbox"${app.enabled ? ' checked' : ''} onchange="astToggle('${jsq(app.id)}', this.checked)"><div class="toggle-track"><div class="toggle-knob"></div></div></label>
        </div>`;
    }).join('') + addCard;
}

function _astSelectHtml(id, field, list, value) {
    const options = list.map(([v, key, fallback]) =>
        `<option value="${esc(v)}"${v === value ? ' selected' : ''}>${esc(t(key, fallback))}</option>`).join('');
    return `<select id="${id}" class="wd-create-select" style="width:100%;" onchange="astSetField('${field}', this.value)">${options}</select>`;
}

function _astRenderEditor() {
    const editor = document.getElementById('astEditor');
    if (!editor) return;
    const app = _astSelected();
    if (!app) {
        editor.innerHTML = `<div class="mt-empty">${esc(_astApps.length
            ? t('autostarts.select_hint', 'Select an app on the left.')
            : t('autostarts.add_hint', 'Add an app to start it with VRChat.'))}</div>`;
        return;
    }
    const label = (key, fallback, first) => `<div class="sf-section-label"${first ? ' style="margin-top:0;"' : ''}>${esc(t(key, fallback))}</div>`;
    editor.innerHTML = `
        ${label('autostarts.field.name', 'Name', true)}
        <input type="text" id="astFieldName" class="vrcn-edit-field" style="width:100%;" maxlength="64" value="${esc(app.name || '')}" onchange="astSetField('name', this.value)">
        ${label('autostarts.field.target', 'Target')}
        <div style="display:flex;align-items:center;gap:8px;">
            <input type="text" class="vrcn-edit-field" style="flex:1;min-width:0;" value="${esc(app.target || '')}" title="${esc(app.target || '')}" readonly>
            <button class="vrcn-button" onclick="astBrowseTarget()"><span class="msi" style="font-size:16px;">folder_open</span> <span>${esc(t('common.browse', 'Browse'))}</span></button>
        </div>
        ${label('autostarts.field.scope', 'Scope')}
        ${_astSelectHtml('astFieldScope', 'scope', AST_SCOPES, app.scope)}
        ${label('autostarts.field.run', 'When VRChat starts')}
        ${_astSelectHtml('astFieldRun', 'runPolicy', AST_RUN_POLICIES, app.runPolicy)}
        ${label('autostarts.field.stop', 'When VRChat closes')}
        ${_astSelectHtml('astFieldStop', 'stopPolicy', AST_STOP_POLICIES, app.stopPolicy)}
        ${label('autostarts.field.delay', 'Launch delay (seconds)')}
        <input type="number" id="astFieldDelay" class="vrcn-edit-field" style="width:120px;" min="0" max="${AST_MAX_DELAY}" step="1" value="${Number(app.delaySeconds) || 0}" onchange="astSetField('delaySeconds', this.value)">
        <div style="display:flex;justify-content:flex-end;margin-top:16px;">
            <button class="vrcn-button vrcn-btn-danger" onclick="astRemoveSelected()"><span class="msi" style="font-size:16px;">delete</span> <span>${esc(t('autostarts.remove', 'Remove App'))}</span></button>
        </div>`;
    if (typeof initVnSelect === 'function') {
        ['astFieldScope', 'astFieldRun', 'astFieldStop'].forEach(id => initVnSelect(document.getElementById(id)));
    }
}

function astSelect(id) {
    if (_astSelectedId === id) return;
    _astSelectedId = id;
    astRender();
}

function astToggle(id, enabled) {
    const app = _astApps.find(a => a.id === id);
    if (!app) return;
    app.enabled = !!enabled;
    _astSave();
    const row = [...document.querySelectorAll('#astList [data-ast-id]')].find(el => el.dataset.astId === id);
    const info = row?.querySelector('.fd-group-card-info');
    if (info) info.style.opacity = app.enabled ? '' : '.45';
}

function astSetStopTools(on) {
    _astStopTools = !!on;
    _astSave();
}

function astSetField(field, value) {
    const app = _astSelected();
    if (!app) return;
    if (field === 'name') {
        value = String(value || '').trim().slice(0, 64) || _astDefaultName(app.target);
    } else if (field === 'delaySeconds') {
        value = Math.max(0, Math.min(AST_MAX_DELAY, parseInt(value, 10) || 0));
    }
    if (app[field] !== value) {
        app[field] = value;
        _astSave();
    }
    astRender();
}

function astAddApp() {
    sendToCS({ action: 'browseExe', target: 'autostart-add' });
}

function astBrowseTarget() {
    if (!_astSelected()) return;
    sendToCS({ action: 'browseExe', target: 'autostart-target' });
}

function astOnPicked(target, path) {
    if (!path) return;
    if (target === 'autostart-add') {
        const app = {
            id: _astNewId(),
            enabled: true,
            name: _astDefaultName(path),
            target: path,
            scope: 'all',
            runPolicy: 'always',
            stopPolicy: 'keepRunning',
            delaySeconds: 0,
        };
        _astApps.push(app);
        _astSelectedId = app.id;
    } else {
        const app = _astSelected();
        if (!app) return;
        if (!app.name || app.name === _astDefaultName(app.target)) app.name = _astDefaultName(path);
        app.target = path;
    }
    _astSave();
    astRender();
}

function astRemoveSelected() {
    const app = _astSelected();
    if (!app) return;
    vrcnConfirmDelete({
        id: 'astRemoveModal',
        title: t('autostarts.remove', 'Remove App'),
        icon: 'delete',
        message: tf('autostarts.remove_confirm', { name: app.name || _astDefaultName(app.target) }, 'Remove "{name}" from Autostarts?'),
        confirmLabel: t('common.remove', 'Remove'),
        onConfirm: () => {
            const idx = _astApps.findIndex(a => a.id === app.id);
            if (idx < 0) return;
            _astApps.splice(idx, 1);
            _astSelectedId = (_astApps[idx] || _astApps[idx - 1])?.id || '';
            _astSave();
            astRender();
        },
    });
}
