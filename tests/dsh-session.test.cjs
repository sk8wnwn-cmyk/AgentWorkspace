'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const zlib = require('node:zlib');
const { spawnSync } = require('node:child_process');

test('desktop session reader links final public text to the prompted turn and workspace', () => {
    const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'aw-dsh-reader-'));
    const id = 'session-00000000-0000-4000-8000-000000000001';
    const marker = '[AW-00000000000000000000000000000001]';
    const folder = path.join(temp, 'workspace');
    const session = path.join(temp, 'sessions', 'encoded-workspace', id);
    const event = (type, data) => ({ type, data });
    const input = text => event('user/message', { content: [{ type: 'text', text }] });
    const reply = (turn, text) => event('assistant/message', { turn, message: { content: [{ type: 'reasoning', text: 'private' }, { type: 'text', text }] } });
    const end = turn => event('turn/end', { turn, reason: { kind: 'completed' } });
    const run = (...args) => spawnSync(process.execPath, [path.resolve(__dirname, '../src/AgentWorkspace.Worker/Bridges/dsh-session.cjs'), ...args],
        { env: { ...process.env, DSH_HOME: temp }, encoding: 'utf8', timeout: 5000 });
    try {
        for (const dir of [session, folder, path.join(temp, 'storages')]) fs.mkdirSync(dir, { recursive: true });
        fs.writeFileSync(path.join(temp, 'storages/workspace.json'), JSON.stringify({ global: {}, tables: { workspaces: {
            a: { title: 'English', path: folder, sessionIds: [id] } } } }));
        const rows = [
            { type: 'session', version: 4, cwd: folder, id }, event('session/title', { title: 'Review' }), event('permission/preset', { preset: 'read-only' }),
            event('turn/start', { turn: 1 }), input('other prompt'), reply(1, 'old'), end(1),
            event('turn/start', { turn: 2 }), input(marker + ' check'), event('request/context', { model: 'deepseek-flash' }),
            event('assistant/message', { ...reply(2, 'intermediate').data, step: 0, usage: { inputTokens: 5, outputTokens: 4, totalTokens: 9 } }),
            event('assistant/message', { ...reply(2, 'final\n[APPROVED]').data, step: 1, usage: { inputTokens: 10, cacheReadTokens: 6, outputTokens: 2, totalTokens: 18 } }), end(2),
            event('turn/start', { turn: 3 }), input('later manual prompt'), reply(3, 'other'), end(3)
        ];
        fs.writeFileSync(path.join(session, 'session.v4.jsonl.zstd'), Buffer.concat(rows.map(r => zlib.zstdCompressSync(JSON.stringify(r) + '\n'))));
        const list = run('list', folder);
        assert.equal(list.status, 0, list.stderr);
        assert.deepEqual(JSON.parse(list.stdout), [{ id, title: 'Review', workspaceTitle: 'English', permission: 'read-only', busy: false }]);
        const pending = [
            ...rows.slice(0, 9),
            event('tool/call', { turn: 2, callId: 'test-call', arguments: { path: 'preview.html' } }),
            event('approval/asked', { id: 'test-approval', callId: 'test-call', toolName: 'write', reason: '请求创建预览文件' })
        ];
        const log = path.join(session, 'session.v4.jsonl.zstd');
        const writeRows = records => fs.writeFileSync(log, Buffer.concat(records.map(r => zlib.zstdCompressSync(JSON.stringify(r) + '\n'))));
        writeRows(pending);
        const state = JSON.parse(run('status', folder, id, marker).stdout);
        assert.equal(state.markerSeen, true);
        assert.deepEqual(state.approvals.map(a => [a.id, a.canApprove]), [['test-approval', true]]);
        assert.deepEqual(JSON.parse(run('status', folder, id, '[AW-00000000000000000000000000000009]').stdout).approvals, []);
        writeRows([...pending, event('approval/decided', { id: 'test-approval', outcome: 'allowed-once' }), ...rows.slice(9)]);
        assert.deepEqual(JSON.parse(run('status', folder, id, marker).stdout).approvals, []);
        const observed = run('observe', folder, id, marker);
        assert.equal(observed.status, 0, observed.stderr);
        assert.deepEqual(JSON.parse(observed.stdout.trim()), { kind: 'done', text: 'final\n[APPROVED]' });
        const result = run('wait', folder, id, marker);
        assert.equal(result.status, 0, result.stderr);
        assert.equal(JSON.parse(result.stdout), 'final\n[APPROVED]');
        const backgroundId = id.slice('session-'.length);
        const backgroundSession = path.join(path.dirname(session), backgroundId);
        fs.mkdirSync(backgroundSession);
        const backgroundRows = [{ ...rows[0], id: backgroundId }, ...rows.slice(1)];
        fs.writeFileSync(path.join(backgroundSession, 'session.v4.jsonl.zstd'),
            Buffer.concat(backgroundRows.map(row => zlib.zstdCompressSync(JSON.stringify(row) + '\n'))));
        const recovered = run('recover', folder, backgroundId, marker);
        assert.equal(recovered.status, 0, recovered.stderr);
        assert.deepEqual(JSON.parse(recovered.stdout), { markerSeen: true, text: 'final\n[APPROVED]', ended: true, endReason: 'completed' });
        assert.deepEqual(JSON.parse(run('meter', folder, backgroundId, marker).stdout),
            { model: 'deepseek-flash', input: 21, output: 6, total: 27 });
        assert.deepEqual(JSON.parse(run('meter', folder, backgroundId, '[AW-00000000000000000000000000000009]').stdout), {});
        assert.deepEqual(JSON.parse(run('recover', folder, backgroundId, '[AW-00000000000000000000000000000009]').stdout),
            { markerSeen: false, text: null, ended: false, endReason: null });
        assert.equal(run('recover', temp, backgroundId, marker).status, 1);
        assert.equal(run('wait', folder, 'session-wrong', marker).status, 1);
        assert.equal(run('list', os.tmpdir()).status, 1);
    } finally {
        if (path.dirname(fs.realpathSync(temp)) === fs.realpathSync(os.tmpdir()) && path.basename(temp).startsWith('aw-dsh-reader-'))
            fs.rmSync(temp, { recursive: true, force: true });
    }
});

