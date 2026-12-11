import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createApp } from '../src/app.mjs';
import { listen } from './listen.mjs';

function makeClient(handlers) {
  const calls = [];
  let index = 0;
  return {
    calls,
    interactions: {
      async create(request) {
        calls.push(request);
        const handler = handlers[index++];
        if (!handler) throw new Error(`Unexpected Gemini interaction #${index}`);
        return typeof handler === 'function' ? handler(request, index) : handler;
      },
    },
  };
}

async function setupServer(t, { aiClient, env = {} } = {}) {
  const password = 'isolated-admin-password';
  const service = createApp({
    databasePath: ':memory:',
    env: { ADMIN_USERNAME: 'admin', ADMIN_PASSWORD: password, ...env },
    aiClient,
  });
  const server = await listen(service.app);
  t.after(async () => {
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
    service.close();
  });
  const base = `http://127.0.0.1:${server.address().port}/api`;
  const origin = base.slice(0, -4);
  const req = async (path, method = 'GET', body, session, bearer) => {
    const response = await fetch(base + path, {
      method,
      headers: {
        Origin: origin,
        'Content-Type': 'application/json',
        ...(session ? { Cookie: session.cookie, 'X-CSRF-Token': session.csrf } : {}),
        ...(bearer ? { Authorization: `Bearer ${bearer}` } : {}),
      },
      ...(body === undefined ? {} : { body: JSON.stringify(body) }),
    });
    return {
      status: response.status,
      data: await response.json(),
      cookie: response.headers.get('set-cookie')?.split(';')[0],
    };
  };
  const login = async (username, pass = password) => {
    const res = await req('/auth/login', 'POST', { username, password: pass });
    assert.equal(res.status, 200);
    return { ...res, csrf: res.data.csrfToken };
  };
  const admin = await login('admin');
  const enroll = async (hostname, inventory = {}) => {
    const tok = await req('/enrollment-tokens', 'POST', { label: hostname, maxUses: 1, expiresInHours: 1 }, admin);
    const enrolled = await req('/agent/enroll', 'POST', {
      enrollmentToken: tok.data.token,
      deviceId: `dev-${hostname}`,
      hostname,
    });
    assert.equal(enrolled.status, 201);
    const checkin = await req('/agent/checkin', 'POST', {
      bootId: 'boot-1',
      inventory: {
        hostname,
        osName: 'Windows 11 Pro',
        ipv4: ['10.20.30.40'],
        agentVersion: '0.1.15',
        disks: [{ name: 'C:\\', label: 'OS', totalBytes: 256000000000, freeBytes: 12000000000 }],
        software: [{ name: 'Google Chrome', version: '130.0', publisher: 'Google', installDate: '20261101' }],
        pendingReboot: true,
        ...inventory,
      },
    }, undefined, enrolled.data.agentToken);
    assert.equal(checkin.status, 200);
    return enrolled.data;
  };
  return { service, req, login, admin, enroll, password };
}

test('AI status reports unconfigured cleanly, enforces roles and isolates sessions per user', async t => {
  const { req, login, admin, password } = await setupServer(t);

  const st = await req('/ai/status', 'GET', undefined, admin);
  assert.equal(st.status, 200);
  assert.equal(st.data.configured, false);
  assert.equal(st.data.defaultModel, 'gemini-4-hydrogen');
  assert.ok(st.data.allowedModels.some(m => m.id === 'gemini-4-carbon'));

  // Create viewer and operator accounts.
  assert.equal((await req('/users', 'POST', { username: 'viewer1', email: '', role: 'viewer', password: 'viewer-password-1', currentPassword: password }, admin)).status, 201);
  assert.equal((await req('/users', 'POST', { username: 'op1', email: '', role: 'operator', password: 'operator-password-1', currentPassword: password }, admin)).status, 201);
  const viewer = await login('viewer1', 'viewer-password-1');
  const op = await login('op1', 'operator-password-1');

  // Viewer is refused on all AI routes.
  assert.equal((await req('/ai/status', 'GET', undefined, viewer)).status, 403);
  assert.equal((await req('/ai/sessions', 'GET', undefined, viewer)).status, 403);
  assert.equal((await req('/ai/sessions', 'POST', {}, viewer)).status, 403);

  // Admin creates a session; operator cannot read or delete admin's session.
  const created = await req('/ai/sessions', 'POST', { title: 'Admin triage' }, admin);
  assert.equal(created.status, 201);
  assert.equal((await req(`/ai/sessions/${created.data.session.id}`, 'GET', undefined, op)).status, 404);
  assert.equal((await req(`/ai/sessions/${created.data.session.id}`, 'DELETE', undefined, op)).status, 404);

  // Sending a prompt while unconfigured fails cleanly with 503.
  const send = await req(`/ai/sessions/${created.data.session.id}/messages`, 'POST', { message: 'Check fleet' }, admin);
  assert.equal(send.status, 503);
});

test('AI multi-step read-only inspection runs automatically and proposes approval-gated PowerShell action', async t => {
  let targetId = '';
  const aiClient = makeClient([
    // Turn 1: Gemini inspects the fleet first.
    {
      id: 'int_1',
      status: 'requires_action',
      steps: [
        { type: 'function_call', id: 'fc_list', name: 'list_endpoints', arguments: { status: 'online' } },
      ],
    },
    // Turn 2: After receiving endpoint list, Gemini proposes a PowerShell command.
    req => {
      assert.equal(req.previous_interaction_id, 'int_1');
      assert.equal(req.model, 'gemini-4-hydrogen');
      assert.ok(Array.isArray(req.tools) && req.tools.length >= 10);
      assert.equal(req.input[0].type, 'function_result');
      assert.equal(req.input[0].call_id, 'fc_list');
      const payload = JSON.parse(req.input[0].result[0].text);
      assert.equal(payload.endpoints.length, 1);
      assert.equal(payload.endpoints[0].id, targetId);
      return {
        id: 'int_2',
        status: 'requires_action',
        steps: [
          {
            type: 'model_output',
            content: [{ type: 'text', text: 'I found CODY-PC01 with low disk space. Approve to inspect temp folders.' }],
          },
          {
            type: 'function_call',
            id: 'fc_ps',
            name: 'run_powershell',
            arguments: {
              endpointIds: [targetId],
              script: 'Get-ChildItem C:\\Windows\\Temp | Measure-Object -Property Length -Sum',
              reason: 'Check temporary folder size on CODY-PC01',
            },
          },
        ],
      };
    },
    // Turn 3: After operator approves, Gemini receives the queued job result and replies.
    req => {
      assert.equal(req.previous_interaction_id, 'int_2');
      assert.equal(req.input[0].type, 'function_result');
      assert.equal(req.input[0].call_id, 'fc_ps');
      const result = JSON.parse(req.input[0].result[0].text);
      assert.equal(result.ok, true);
      assert.equal(result.jobs.length, 1);
      assert.equal(result.jobs[0].kind, 'powershell');
      return {
        id: 'int_3',
        status: 'completed',
        output_text: `Queued PowerShell job ${result.jobs[0].id} on CODY-PC01.`,
        steps: [],
      };
    },
  ]);

  const { service, req, admin, enroll } = await setupServer(t, { aiClient });
  const ep = await enroll('CODY-PC01');
  targetId = ep.endpointId;

  const created = await req('/ai/sessions', 'POST', {}, admin);
  const sessionId = created.data.session.id;

  const turn = await req(`/ai/sessions/${sessionId}/messages`, 'POST', {
    message: 'Check which computers are low on disk and inspect their Temp folder size',
  }, admin);
  assert.equal(turn.status, 200);
  assert.equal(turn.data.pendingActions.length, 1);
  const action = turn.data.pendingActions[0];
  assert.equal(action.toolName, 'run_powershell');
  assert.equal(action.riskLevel, 'high');
  assert.equal(action.status, 'pending');
  assert.equal(action.targetEndpoints[0].hostname, 'CODY-PC01');

  // No job was created yet before explicit approval!
  assert.equal((await req('/jobs', 'GET', undefined, admin)).data.length, 0);

  // Sending another message while pending actions exist is blocked with 409.
  assert.equal((await req(`/ai/sessions/${sessionId}/messages`, 'POST', { message: 'Wait' }, admin)).status, 409);

  // Approve the action -> creates exactly one at-most-once job and resumes Gemini.
  const approved = await req(`/ai/sessions/${sessionId}/actions/${action.id}/approve`, 'POST', { note: 'Looks safe' }, admin);
  assert.equal(approved.status, 200);
  assert.equal(approved.data.pendingActions.length, 0);
  assert.equal(approved.data.actions[0].status, 'executed');
  const jobs = (await req('/jobs', 'GET', undefined, admin)).data;
  assert.equal(jobs.length, 1);
  assert.equal(jobs[0].kind, 'powershell');
  assert.equal(jobs[0].status, 'queued');
  assert.ok(approved.data.messages.some(m => m.role === 'assistant' && m.content.includes(jobs[0].id)));

  // Double-approving is refused with 409 (at-most-once guarantee).
  assert.equal((await req(`/ai/sessions/${sessionId}/actions/${action.id}/approve`, 'POST', {}, admin)).status, 409);
  assert.equal((await req('/jobs', 'GET', undefined, admin)).data.length, 1);

  // Audit records proposal and approval.
  const auditRows = service.db.prepare('SELECT action FROM audit').all().map(r => r.action);
  assert.ok(auditRows.includes('ai.action.proposed'));
  assert.ok(auditRows.includes('ai.action.approved'));
  assert.ok(auditRows.includes('jobs.created'));
});

test('declined endpoint actions execute nothing and notify Gemini cleanly', async t => {
  let targetId = '';
  const aiClient = makeClient([
    {
      id: 'int_r1',
      status: 'requires_action',
      steps: [
        {
          type: 'function_call',
          id: 'fc_reboot',
          name: 'reboot_endpoints',
          arguments: { endpointIds: ['PLACEHOLDER'], delaySeconds: 60, reason: 'Apply updates' },
        },
      ],
    },
    req => {
      assert.equal(req.previous_interaction_id, 'int_r1');
      const result = JSON.parse(req.input[0].result[0].text);
      assert.equal(result.rejected, true);
      assert.equal(result.reason, 'Patrons are using this workstation');
      return {
        id: 'int_r2',
        status: 'completed',
        output_text: 'Understood — reboot cancelled. Let me know when the workstation is idle.',
        steps: [],
      };
    },
  ]);

  const { req, admin, enroll } = await setupServer(t, { aiClient });
  const ep = await enroll('POWELL-DESK1');
  targetId = ep.endpointId;
  // Patch the queued mock response with the real enrolled endpoint ID.
  aiClient.interactions.create = (orig => async reqObj => {
    const res = await orig(reqObj);
    if (res.steps?.[0]?.arguments?.endpointIds?.[0] === 'PLACEHOLDER') {
      res.steps[0].arguments.endpointIds = [targetId];
    }
    return res;
  })(aiClient.interactions.create);

  const created = await req('/ai/sessions', 'POST', {}, admin);
  const sessionId = created.data.session.id;
  const turn = await req(`/ai/sessions/${sessionId}/messages`, 'POST', { message: 'Reboot POWELL-DESK1' }, admin);
  assert.equal(turn.status, 200);
  const actionId = turn.data.pendingActions[0].id;

  const rejected = await req(`/ai/sessions/${sessionId}/actions/${actionId}/reject`, 'POST', {
    reason: 'Patrons are using this workstation',
  }, admin);
  assert.equal(rejected.status, 200);
  assert.equal(rejected.data.pendingActions.length, 0);
  assert.equal(rejected.data.actions[0].status, 'rejected');
  assert.equal((await req('/jobs', 'GET', undefined, admin)).data.length, 0);
  assert.ok(rejected.data.messages.some(m => m.role === 'assistant' && m.content.includes('reboot cancelled')));
});

test('autoApproveDiagnostics runs low-risk inventory automatically while holding high-risk actions for approval', async t => {
  let targetId = '';
  const aiClient = makeClient([
    () => ({
      id: 'int_a1',
      status: 'requires_action',
      steps: [
        { type: 'function_call', id: 'fc_inv', name: 'refresh_inventory', arguments: { endpointIds: [targetId], reason: 'Refresh stale metrics' } },
      ],
    }),
    req => {
      const result = JSON.parse(req.input[0].result[0].text);
      assert.equal(result.ok, true);
      assert.equal(result.jobs[0].kind, 'inventory');
      return {
        id: 'int_a2',
        status: 'requires_action',
        steps: [
          { type: 'function_call', id: 'fc_del', name: 'manage_files', arguments: { endpointId: targetId, action: 'delete', paths: ['C:\\Temp\\old.log'], recursive: false, reason: 'Delete old log' } },
        ],
      };
    },
  ]);

  const { req, admin, enroll } = await setupServer(t, { aiClient });
  const ep = await enroll('MEETEETSE-01');
  targetId = ep.endpointId;

  const created = await req('/ai/sessions', 'POST', { autoApproveDiagnostics: true }, admin);
  const sessionId = created.data.session.id;
  const turn = await req(`/ai/sessions/${sessionId}/messages`, 'POST', { message: 'Refresh inventory and delete C:\\Temp\\old.log' }, admin);
  assert.equal(turn.status, 200);

  // Inventory ran automatically; file delete is still held for approval!
  const jobs = (await req('/jobs', 'GET', undefined, admin)).data;
  assert.equal(jobs.length, 1);
  assert.equal(jobs[0].kind, 'inventory');
  assert.equal(turn.data.pendingActions.length, 1);
  assert.equal(turn.data.pendingActions[0].toolName, 'manage_files');
  assert.equal(turn.data.pendingActions[0].riskLevel, 'high');
});

test('GEMINI_API_KEY is never leaked in API responses or audit log', async t => {
  const secretKey = 'AIzaSy-TEST-NEVER-LEAK-SECRET-KEY-98765';
  const { service, req, admin } = await setupServer(t, { env: { GEMINI_API_KEY: secretKey } });
  const st = await req('/ai/status', 'GET', undefined, admin);
  assert.equal(st.status, 200);
  assert.equal(st.data.configured, true);
  assert.ok(!JSON.stringify(st.data).includes(secretKey));

  const created = await req('/ai/sessions', 'POST', {}, admin);
  assert.ok(!JSON.stringify(created.data).includes(secretKey));
  const auditText = JSON.stringify(service.db.prepare('SELECT * FROM audit').all());
  assert.ok(!auditText.includes(secretKey));
});

test('admin can save, persist across restart, and clear encrypted Gemini API key in Settings without leaking it', async t => {
  const folder = mkdtempSync(join(tmpdir(), 'rmm-ai-settings-'));
  const databasePath = join(folder, 'rmm.db');
  const password = 'isolated-admin-password';
  const dbSecret = 'AIzaSy-SETTINGS-ENCRYPTED-KEY-2026-XYZ9';
  const envSecret = 'AIzaSy-ENV-FALLBACK-KEY-1234';
  t.after(() => {
    assert.ok(folder.startsWith(join(tmpdir(), 'rmm-ai-settings-')));
    rmSync(folder, { recursive: true, force: true });
  });

  const openSession = async (envExtra = {}) => {
    const service = createApp({
      databasePath,
      env: { ADMIN_USERNAME: 'admin', ADMIN_PASSWORD: password, ...envExtra },
    });
    const server = await listen(service.app);
    const base = `http://127.0.0.1:${server.address().port}/api`;
    const origin = base.slice(0, -4);
    const req = async (path, method = 'GET', body, session) => {
      const response = await fetch(base + path, {
        method,
        headers: {
          Origin: origin,
          'Content-Type': 'application/json',
          ...(session ? { Cookie: session.cookie, 'X-CSRF-Token': session.csrf } : {}),
        },
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      });
      return {
        status: response.status,
        data: await response.json(),
        cookie: response.headers.get('set-cookie')?.split(';')[0],
      };
    };
    const login = async (u, p = password) => {
      const r = await req('/auth/login', 'POST', { username: u, password: p });
      assert.equal(r.status, 200);
      return { ...r, csrf: r.data.csrfToken };
    };
    const close = async () => {
      server.closeAllConnections();
      await new Promise(resolve => server.close(resolve));
      service.close();
    };
    return { service, req, login, close };
  };

  // Phase 1: Save key + default model, verify RBAC, password check, encryption at rest.
  const first = await openSession();
  try {
    const admin = await first.login('admin');
    assert.equal((await first.req('/users', 'POST', { username: 'op2', email: '', role: 'operator', password: 'operator-password-2', currentPassword: password }, admin)).status, 201);
    const op = await first.login('op2', 'operator-password-2');

    // Operator cannot read or edit /settings/ai.
    assert.equal((await first.req('/settings/ai', 'GET', undefined, op)).status, 403);
    assert.equal((await first.req('/settings/ai', 'PATCH', { defaultModel: 'gemini-4-neon' }, op)).status, 403);

    // Wrong admin password is rejected when saving an API key.
    assert.equal((await first.req('/settings/ai', 'PATCH', { apiKey: dbSecret, currentPassword: 'wrong-password' }, admin)).status, 403);

    // Save API key + default model with correct admin password.
    const saved = await first.req('/settings/ai', 'PATCH', {
      apiKey: dbSecret,
      defaultModel: 'gemini-4-neon',
      currentPassword: password,
    }, admin);
    assert.equal(saved.status, 200);
    assert.equal(saved.data.configured, true);
    assert.equal(saved.data.source, 'database');
    assert.equal(saved.data.hasStoredKey, true);
    assert.equal(saved.data.keyHint, 'AIza…XYZ9');
    assert.equal(saved.data.defaultModel, 'gemini-4-neon');
    assert.ok(!JSON.stringify(saved.data).includes(dbSecret));

    // Stored SQLite row is encrypted (does not contain raw key) and audit never contains key or password.
    const rawRow = first.service.db.prepare('SELECT * FROM ai_settings WHERE id=1').get();
    assert.ok(rawRow.api_key_enc.startsWith('v1:'));
    assert.ok(!rawRow.api_key_enc.includes(dbSecret));
    const auditText = JSON.stringify(first.service.db.prepare('SELECT * FROM audit').all());
    assert.ok(!auditText.includes(dbSecret));
    assert.ok(!auditText.includes(password));
  } finally {
    await first.close();
  }

  // Phase 2: Reopen database after simulated container restart; key persists and falls back to env when cleared.
  const second = await openSession({ GEMINI_API_KEY: envSecret });
  try {
    const admin = await second.login('admin');
    const loaded = await second.req('/settings/ai', 'GET', undefined, admin);
    assert.equal(loaded.status, 200);
    assert.equal(loaded.data.configured, true);
    assert.equal(loaded.data.source, 'database');
    assert.equal(loaded.data.hasStoredKey, true);
    assert.equal(loaded.data.hasEnvKey, true);
    assert.equal(loaded.data.keyHint, 'AIza…XYZ9');
    assert.equal(loaded.data.defaultModel, 'gemini-4-neon');

    // New AI session picks up the saved default model automatically.
    const session = await second.req('/ai/sessions', 'POST', {}, admin);
    assert.equal(session.data.session.model, 'gemini-4-neon');

    // Clearing the stored key requires admin password and falls back to environment key.
    assert.equal((await second.req('/settings/ai', 'PATCH', { clearApiKey: true, currentPassword: 'bad' }, admin)).status, 403);
    const cleared = await second.req('/settings/ai', 'PATCH', { clearApiKey: true, currentPassword: password }, admin);
    assert.equal(cleared.status, 200);
    assert.equal(cleared.data.hasStoredKey, false);
    assert.equal(cleared.data.configured, true);
    assert.equal(cleared.data.source, 'environment');
    assert.equal(cleared.data.keyHint, 'AIza…1234');
  } finally {
    await second.close();
  }
});
