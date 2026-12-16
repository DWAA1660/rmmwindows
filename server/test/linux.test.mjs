// Linux endpoint support on the server: per-runtime packages and /install.sh, inventory platform, POSIX file paths,
// per-platform update and scan scripts. Synthetic only: no real agent, endpoint or shell is involved.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, writeFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createHash } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { createApp, agentUpdateScript, linuxAgentUpdateScript, endpointPlatform } from '../src/app.mjs';
import { requestedRuntime } from '../src/downloads.mjs';
import { validateFilesPayload, isPosixPath } from '../src/files.mjs';
import { scanConfig, scanScript, linuxScanScript } from '../src/netscan.mjs';
import { listen } from './listen.mjs';

async function fixture(t) {
  const password = 'synthetic-linux-test-password';
  const directory = mkdtempSync(join(tmpdir(), 'rmm-linux-test-'));
  t.after(() => { assert.ok(directory.startsWith(join(tmpdir(), 'rmm-linux-test-'))); rmSync(directory, { recursive: true, force: true }); });
  const packages = {};
  for (const [runtime, archive, manifest] of [['win-x64', 'library-rmm-agent-win-x64.zip', 'manifest.json'],
    ['linux-x64', 'library-rmm-agent-linux-x64.tar.gz', 'manifest-linux-x64.json']]) {
    const bytes = Buffer.from(`synthetic ${runtime} package`);
    writeFileSync(join(directory, archive), bytes);
    const sha256 = createHash('sha256').update(bytes).digest('hex');
    writeFileSync(join(directory, manifest), JSON.stringify({ version: runtime === 'win-x64' ? '0.1.20' : '0.2.0', runtime, sha256 }));
    packages[runtime] = { bytes, sha256 };
  }
  const service = createApp({ databasePath: ':memory:', downloadDirectory: directory, env: {
    ADMIN_USERNAME: 'admin', ADMIN_PASSWORD: password, PUBLIC_ORIGIN: 'https://rmm.parkcountylibrary.org' } });
  const server = await listen(service.app); const origin = `http://127.0.0.1:${server.address().port}`;
  t.after(async () => { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); service.close(); });
  const raw = path => fetch(origin + path, { headers: { Host: 'attacker.invalid', Connection: 'close' }, signal: AbortSignal.timeout(10000) });
  const request = async (path, method = 'GET', body, auth = {}) => {
    const response = await fetch(origin + '/api' + path, { method, signal: AbortSignal.timeout(10000),
      headers: { Connection: 'close', Origin: 'https://rmm.parkcountylibrary.org', 'Content-Type': 'application/json', ...auth }, ...(body === undefined ? {} : { body: JSON.stringify(body) }) });
    return { status: response.status, data: await response.json() };
  };
  const response = await fetch(origin + '/api/auth/login', { method: 'POST', headers: { Origin: 'https://rmm.parkcountylibrary.org', 'Content-Type': 'application/json' }, body: JSON.stringify({ username: 'admin', password }) });
  const login = await response.json();
  const admin = { Cookie: response.headers.get('set-cookie').split(';')[0], 'X-CSRF-Token': login.csrfToken };
  const enroll = async hostname => {
    const token = await request('/enrollment-tokens', 'POST', { label: hostname, maxUses: 1, expiresInHours: 1 }, admin);
    const enrolled = await request('/agent/enroll', 'POST', { enrollmentToken: token.data.token, hostname, deviceId: `device-${hostname}` });
    assert.equal(enrolled.status, 201);
    return { id: enrolled.data.endpointId, auth: { Authorization: `Bearer ${enrolled.data.agentToken}` } };
  };
  return { ...service, raw, request, admin, enroll, packages };
}

test('each runtime has its own checksum-verified package; /install.sh is the fixed Linux bootstrap', async t => {
  const f = await fixture(t);
  assert.equal(requestedRuntime({}), 'win-x64');
  assert.equal(requestedRuntime({ runtime: 'linux-arm64' }), 'linux-arm64');
  assert.equal(requestedRuntime({ runtime: '../etc' }), null);
  const windows = await (await f.raw('/api/agent-download')).json();
  assert.equal(windows.runtime, 'win-x64');
  const linux = await (await f.raw('/api/agent-download?runtime=linux-x64')).json();
  assert.equal(linux.runtime, 'linux-x64'); assert.equal(linux.version, '0.2.0');
  assert.equal(linux.downloadUrl, '/downloads/library-rmm-agent-linux-x64.tar.gz');
  assert.equal(linux.sha256, f.packages['linux-x64'].sha256);
  assert.deepEqual(Buffer.from(await (await f.raw(linux.downloadUrl)).arrayBuffer()), f.packages['linux-x64'].bytes);
  assert.match(await (await f.raw(linux.downloadUrl + '.sha256')).text(), new RegExp(`^${linux.sha256}  library-rmm-agent-linux-x64.tar.gz`));
  assert.equal((await f.raw('/api/agent-download?runtime=linux-arm64')).status, 503, 'a runtime without a package is unavailable, not substituted');
  assert.equal((await f.raw('/api/agent-download?runtime=bogus')).status, 400);

  const script = await f.raw('/install.sh');
  assert.equal(script.status, 200); assert.equal(script.headers.get('cache-control'), 'no-store');
  const text = await script.text();
  assert.ok(text.startsWith('#!/bin/bash'));
  assert.ok(text.includes("SERVER_URL='https://rmm.parkcountylibrary.org'"), 'uses the configured origin, never the Host header');
  assert.ok(!text.includes('attacker.invalid') && !text.includes('__SERVER_ORIGIN__') && !text.includes('synthetic-linux-test-password'));
  assert.ok(text.includes('sha256sum') && text.includes('/api/agent-download?runtime=$RUNTIME'));
  execFileSync('bash', ['-n'], { input: text });
});

test('inventory reports the platform; endpoints default to Windows for older agents', async t => {
  const f = await fixture(t);
  const linux = await f.enroll('mint-desk');
  const windows = await f.enroll('WIN-DESK');
  const checkin = (endpoint, inventory) => f.request('/agent/checkin', 'POST', { bootId: 'b', inventory }, endpoint.auth);
  assert.equal((await checkin(linux, { platform: 'linux', hostname: 'mint-desk', osName: 'Linux Mint 22' })).status, 200);
  assert.equal((await checkin(windows, { hostname: 'WIN-DESK', osName: 'Windows 11 Pro' })).status, 200);
  assert.equal((await checkin(windows, { platform: 'macos', hostname: 'WIN-DESK' })).status, 400, 'unknown platforms are rejected');
  const list = (await f.request('/endpoints', 'GET', undefined, f.admin)).data;
  const rows = Array.isArray(list) ? list : list.endpoints;
  assert.equal(rows.find(row => row.id === linux.id).platform, 'linux');
  assert.equal(rows.find(row => row.id === windows.id).platform, 'windows');
  assert.equal(endpointPlatform({ inventory: null }), 'windows');
  assert.equal(endpointPlatform({ inventory: JSON.stringify({ platform: 'linux' }) }), 'linux');

  // Agent updates are written for each endpoint's own platform.
  const update = await f.request(`/endpoints/${linux.id}/update-agent`, 'POST', { idempotencyKey: 'linux-1' }, f.admin);
  assert.equal(update.status, 201);
  const stored = JSON.parse(f.db.prepare('SELECT payload FROM jobs WHERE id=?').get(update.data.job.id).payload);
  assert.equal(stored.script, linuxAgentUpdateScript('https://rmm.parkcountylibrary.org'));
  assert.equal(stored.script, agentUpdateScript('https://rmm.parkcountylibrary.org', 'linux'));
  assert.match(stored.script, /^set -euo pipefail/);
  assert.match(stored.script, /https:\/\/rmm\.parkcountylibrary\.org\/install\.sh/);
  execFileSync('bash', ['-n'], { input: stored.script });
  const windowsUpdate = await f.request(`/endpoints/${windows.id}/update-agent`, 'POST', { idempotencyKey: 'win-1' }, f.admin);
  const windowsScript = JSON.parse(f.db.prepare('SELECT payload FROM jobs WHERE id=?').get(windowsUpdate.data.job.id).payload).script;
  assert.equal(windowsScript, agentUpdateScript('https://rmm.parkcountylibrary.org'));
});

test('file and storage payloads accept POSIX absolute paths with Linux name rules', async t => {
  const fail = (status, message) => { throw Object.assign(new Error(message), { status }); };
  const str = (value, label, { min = 0, max = 4096, fallback } = {}) => {
    if (value === undefined && fallback !== undefined) return fallback;
    if (typeof value !== 'string' || value.length < min || value.length > max) fail(400, label); return value;
  };
  const check = payload => validateFilesPayload(payload, { fail, str, resolveUpload: () => null });
  assert.ok(isPosixPath('/home/david/file.txt') && !isPosixPath('relative/x') && !isPosixPath('C:\\x'));
  assert.deepEqual(check({ action: 'list', path: '/var/log' }), { action: 'list', path: '/var/log' });
  assert.deepEqual(check({ action: 'delete', paths: ['/srv/a', '/srv/A'] }).paths, ['/srv/a', '/srv/A'], 'POSIX paths are case-sensitive');
  assert.equal(check({ action: 'rename', path: '/srv/a', newName: 'CON' }).newName, 'CON', 'Windows device names are fine on Linux');
  for (const payload of [{ action: 'list', path: '/var/../etc' }, { action: 'list', path: '/a\nb' }, { action: 'rename', path: '/srv/a', newName: 'x/y' },
    { action: 'delete', paths: ['/srv/a', '/srv/a'] }]) assert.throws(() => check(payload), JSON.stringify(payload));

  const f = await fixture(t);
  const linux = await f.enroll('mint-storage');
  assert.equal((await f.request('/jobs', 'POST', { endpointIds: [linux.id], kind: 'storage', payload: { path: '/home' } }, f.admin)).status, 201);
  assert.equal((await f.request('/jobs', 'POST', { endpointIds: [linux.id], kind: 'storage', payload: { path: 'home' } }, f.admin)).status, 400);
});

test('network scans send PowerShell to Windows sources and the Python scanner to Linux sources', async t => {
  const config = scanConfig({ targets: ['192.0.2.1-192.0.2.4'], ports: [22, 443], speed: 'normal' });
  const linuxScript = linuxScanScript(config);
  assert.match(linuxScript, /^#!\/bin\/bash/);
  assert.ok(linuxScript.includes("exec python3 - <<'LIBRARY_RMM_SCAN'"));
  assert.ok(linuxScript.includes('RMMSCAN '));
  execFileSync('bash', ['-n'], { input: linuxScript });
  const f = await fixture(t);
  const linux = await f.enroll('mint-scan');
  const windows = await f.enroll('WIN-SCAN');
  await f.request('/agent/checkin', 'POST', { bootId: 'b', inventory: { platform: 'linux', hostname: 'mint-scan' } }, linux.auth);
  const queued = await f.request('/netscans', 'POST', { endpointIds: [linux.id, windows.id], targets: ['192.0.2.1-192.0.2.4'], ports: [22, 443], speed: 'normal', idempotencyKey: 'linux-scan' }, f.admin);
  assert.equal(queued.status, 201, JSON.stringify(queued.data));
  const payloads = Object.fromEntries(f.db.prepare("SELECT endpoint_id, payload FROM jobs WHERE kind='powershell'").all().map(row => [row.endpoint_id, JSON.parse(row.payload).script]));
  assert.ok(payloads[linux.id].startsWith('#!/bin/bash'));
  assert.equal(payloads[windows.id], scanScript(scanConfig({ targets: ['192.0.2.1-192.0.2.4'], ports: [22, 443], speed: 'normal' })));
});
