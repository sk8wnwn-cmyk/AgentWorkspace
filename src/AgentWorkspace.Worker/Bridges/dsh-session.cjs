'use strict';
// Run inside the installed Harness runtime. Only public reply text and session metadata cross stdout.
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const zlib = require('node:zlib');
const [mode, folder, id, marker] = process.argv.slice(2);
const home = process.env.DSH_HOME || path.join(os.homedir(), '.dsh');
const sessionRoot = path.join(home, 'sessions');
const equalPath = (a, b) => path.resolve(a).toLowerCase() === path.resolve(b).toLowerCase();
const validId = value => /^(?:session-)?[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(value);
function fail(message) { throw new Error(message); }
function output(value) { process.stdout.write(JSON.stringify(value)); }
function openSession(sessionId, directories, allowMissing = false) {
    if (!validId(sessionId)) fail('会话 ID 无效。');
    const files = directories.map(dir => path.join(sessionRoot, dir, sessionId, 'session.v4.jsonl.zstd')).filter(file => fs.existsSync(file));
    if (!files.length && allowMissing) return null;
    if (files.length !== 1) fail('DSH 会话文件不存在或有重名。');
    const file = fs.realpathSync(files[0]);
    if (!equalPath(file, files[0])) fail('不支持重定向的会话文件。');
    return { file, id: sessionId, offset: 0, header: false, title: '', permission: '', busy: false, started: false, markerSeen: false, approvals: new Map(), calls: new Map(), turn: null, mine: null, answer: '', done: false, endReason: null };
}
function hasMarker(content) {
    return Array.isArray(content) && content.some(p => p.type === 'text' && p.text?.startsWith(marker + ' '));
}
function consume(s, row) {
    const d = row.data || {};
    if (!s.header) {
        if (row.type !== 'session' || row.version !== 4 || row.id !== s.id || !equalPath(row.cwd, folder)) fail('DSH 会话和选定工作目录不符。');
        s.header = true; return;
    }
    switch (row.type) {
        case 'session/title': s.title = String(d.title || ''); break;
        case 'permission/preset': s.permission = String(d.preset || ''); break;
        case 'agent/inbox/spliced':
            if (d.inserted?.length) s.started = true;
            if (marker && d.inserted?.some(inbox => hasMarker(inbox.content))) s.markerSeen = true;
            break;
        case 'turn/start': s.started = true; s.turn = d.turn; s.busy = true; break;
        case 'user/message':
            if (marker && hasMarker(d.content)) {
                s.mine = s.turn;
                s.markerSeen = true;
            }
            break;
        case 'tool/call':
            if (s.mine !== null && d.turn === s.mine && d.arguments !== undefined) {
                const args = typeof d.arguments === 'string' ? d.arguments : JSON.stringify(d.arguments, null, 2);
                s.calls.set(d.callId, args.length <= 8000 ? args : null);
            }
            break;
        case 'approval/asked':
            if (s.mine !== null && s.turn === s.mine && typeof d.id === 'string' && d.id.length > 0 && d.id.length <= 160) {
                const reason = typeof d.reason === 'string' ? d.reason : '';
                const details = s.calls.get(d.callId);
                s.approvals.set(d.id, { id: d.id, toolName: String(d.toolName || '').slice(0,128),
                    reason: reason.slice(0,2000), details: details || '',
                    canApprove: reason.length <= 2000 && typeof details === 'string' && details.length > 0 });
            }
            break;
        case 'approval/decided': s.approvals.delete(d.id); break;
        case 'request/context':
            if (mode === 'meter' && s.mine !== null && s.turn === s.mine && typeof d.model === 'string')
                s.model = d.model.slice(0, 160);
            break;
        case 'assistant/message':
            if (s.mine !== null && d.turn === s.mine && Array.isArray(d.message?.content)) {
                const text = d.message.content.filter(p => p.type === 'text').map(p => p.text).join('');
                s.answer = text;
                if (mode === 'meter' && Number.isSafeInteger(d.step) && d.usage) {
                    const { inputTokens, outputTokens, cacheReadTokens = 0, cacheWriteTokens = 0, totalTokens } = d.usage;
                    if ([inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens, totalTokens]
                        .every(n => Number.isSafeInteger(n) && n >= 0 && n <= 1e12)) {
                        s.steps.set(d.step, { input: inputTokens + cacheReadTokens + cacheWriteTokens, output: outputTokens, total: totalTokens });
                    }
                }
            }
            break;
        case 'turn/end':
            if (d.turn === s.turn) s.busy = false;
            if (s.mine !== null && d.turn === s.mine) {
                s.endReason = d.reason?.kind || 'ended';
                if (mode === 'recover') {
                    if (d.reason?.kind === 'completed' && s.answer.trim()) {
                        if (s.answer.length > 64000) fail('DSH 单轮回复超过 64000 字。');
                        s.done = true;
                    }
                    break;
                }
                if (d.reason?.kind !== 'completed' || !s.answer.trim()) fail('DSH 已结束本轮，但没有可交付的完整回复。请在原会话查看。');
                if (s.answer.length > 64000) fail('DSH 单轮回复超过 64000 字。');
                s.done = true;
            }
            break;
    }
}
function update(s) {
    const length = fs.statSync(s.file).size;
    if (length < s.offset || length > 128 * 1024 * 1024) fail('会话日志已更换或超过 128 MiB，请使用新对话。');
    if (length === s.offset) return;
    const bytes = Buffer.alloc(length - s.offset);
    const fd = fs.openSync(s.file, 'r');
    try { if (fs.readSync(fd, bytes, 0, bytes.length, s.offset) !== bytes.length) fail('会话正在变化，请重试。'); }
    finally { fs.closeSync(fd); }
    let at = 0;
    while (at < bytes.length) {
        const rest = bytes.subarray(at);
        let frame;
        try { frame = zlib.zstdDecompressSync(rest, { info: true, maxOutputLength: 32 * 1024 * 1024 }); }
        catch (err) { if (['wait', 'observe', 'status'].includes(mode) && /incomplete|unexpected end|truncated/i.test(err.message)) return; throw err; }
        const consumed = frame.engine.bytesWritten;
        if (!consumed) fail('无法解码 DSH 会话记录。');
        for (const line of frame.buffer.toString('utf8').split('\n')) if (line.trim()) consume(s, JSON.parse(line));
        at += consumed; s.offset += consumed;
    }
}
async function main() {
    const directories = (fs.existsSync(sessionRoot) ? fs.readdirSync(sessionRoot, { withFileTypes: true }) : []).filter(d => d.isDirectory()).map(d => d.name);
    if (mode === 'meter') {
        if (!/^\[AW-[a-f0-9]{32}\]$/.test(marker || '')) fail('投递标识无效。');
        const s = openSession(id, directories, true);
        if (!s) return output({});
        s.steps = new Map();
        update(s);
        if (!s.done || !s.steps.size) return output({});
        const sum = key => Array.from(s.steps.values()).reduce((total, step) => total + step[key], 0);
        return output({ model: s.model, input: sum('input'), output: sum('output'), total: sum('total') });
    }
    if (mode === 'recover') {
        if (!/^\[AW-[a-f0-9]{32}\]$/.test(marker || '')) fail('投递标识无效。');
        const s = openSession(id, directories, true);
        if (s) update(s);
        output({ markerSeen: !!s?.markerSeen, text: s?.done ? s.answer : null, ended: (s?.endReason ?? null) !== null, endReason: s?.endReason ?? null }); return;
    }
    const workspaceFile = path.join(home, 'storages/workspace.json');
    if (mode === 'workspace' && !fs.existsSync(workspaceFile)) {
        output({ registered: false, title: '', sessions: [] }); return;
    }
    const config = JSON.parse(fs.readFileSync(workspaceFile, 'utf8'));
    const workspaces = Object.entries(config.tables.workspaces);
    const entry = workspaces.find(([, v]) => equalPath(v.path, folder));
    const w = entry?.[1];
    if (!w && mode === 'workspace') {
        output({ registered: false, title: '', sessions: [] }); return;
    }
    if (!w) fail('DSH 中还没有这个工作目录。首次派发会自动添加。');
    const groupTitle = ([key, value]) => key === config.global.defaultWorkspaceId && value.title === 'default-workspace'
        ? '默认工作区' : value.title || path.basename(value.path);
    const title = groupTitle(entry);
    if (workspaces.filter(item => groupTitle(item) === title).length !== 1) fail('DSH 有同名工作区，请先在 DSH 中区分工作区名称。');
    const visible = w.sessionIds.filter(v => !(config.global.archivedSessionIds || []).includes(v));
    if (mode === 'list' || mode === 'workspace') {
        const result = [];
        for (const candidate of visible) {
            const s = openSession(candidate, directories, true);
            if (!s) continue;
            update(s);
            if (!s.header || (!s.title && mode === 'list')) continue;
            const option = { id: s.id, title: s.title || (s.started ? '未命名' : '新会话'),
                workspaceTitle: title, permission: s.permission, busy: s.busy };
            if (mode === 'workspace') option.isBlank = !s.started;
            result.push(option);
        }
        output(mode === 'workspace' ? { registered: true, title, sessions: result } : result); return;
    }
    if (!['wait', 'observe', 'status'].includes(mode) || !visible.includes(id) || !/^\[AW-[a-f0-9]{32}\]$/.test(marker || '')) fail('指定会话不属于当前工作区或投递标识无效。');
    const s = openSession(id, directories);
    let lastApproval = null;
    for (;;) {
        update(s);
        if (mode === 'status') {
            output({ markerSeen: s.markerSeen, approvals: [...s.approvals.values()] });
            return;
        }
        if (s.done) {
            if (mode === 'wait') output(s.answer);
            else process.stdout.write(JSON.stringify({ kind: 'done', text: s.answer }) + '\n');
            return;
        }
        if (mode === 'observe') {
            // The native composer displays one outstanding action at a time.
            const approval = s.approvals.size === 1 ? s.approvals.values().next().value : null;
            if ((approval?.id ?? null) !== lastApproval) {
                process.stdout.write(JSON.stringify({ kind: 'approval', approval }) + '\n');
                lastApproval = approval?.id ?? null;
            }
        }
        await new Promise(resolve => setTimeout(resolve, 450));
    }
}
main().catch(err => {
    const message = /[\u4e00-\u9fff]/.test(err.message) ? err.message : '无法读取 DSH v4 会话记录。请确认 DSH 已启动、会话已保存且版本受支持。';
    process.stderr.write(message); process.exitCode = 1;
});
