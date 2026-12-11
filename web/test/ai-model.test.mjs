import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  toolLabel,
  riskLabel,
  actionStatusLabel,
  extractActionJobs,
  actionCodePreview,
  parseMessageBlocks,
  STARTER_PROMPTS,
} from '../src/aiModel.ts';

test('tool, risk, and status labels map cleanly with fallbacks', () => {
  assert.equal(toolLabel('run_powershell'), 'Run PowerShell');
  assert.equal(toolLabel('reboot_endpoints'), 'Reboot endpoints');
  assert.equal(toolLabel('custom_check'), 'custom check');
  assert.equal(riskLabel('high'), 'High impact');
  assert.equal(riskLabel('medium'), 'Medium impact');
  assert.equal(riskLabel('low'), 'Low impact');
  assert.equal(actionStatusLabel('pending'), 'Awaiting approval');
  assert.equal(actionStatusLabel('executed'), 'Executed');
  assert.equal(actionStatusLabel('rejected'), 'Declined');
  assert.equal(actionStatusLabel('failed'), 'Failed');
});

test('extractActionJobs extracts both multi-job arrays and single job objects', () => {
  const base = {
    id: 'a1', sessionId: 's1', interactionId: 'i1', callId: 'c1',
    toolName: 'run_powershell', arguments: {}, summary: 'Run',
    riskLevel: 'high', targetEndpointIds: ['e1'], targetEndpoints: [],
    status: 'executed', decisionBy: 'admin', decisionNote: null,
    createdAt: '2026-12-11T00:00:00Z', resolvedAt: '2026-12-11T00:00:05Z',
  };
  const many = extractActionJobs({
    ...base,
    result: { ok: true, jobs: [{ id: 'j1', endpointId: 'e1', endpointName: 'PC-1', kind: 'powershell', status: 'queued' }] },
  });
  assert.equal(many.length, 1);
  assert.equal(many[0].id, 'j1');
  assert.equal(many[0].endpointName, 'PC-1');

  const single = extractActionJobs({
    ...base,
    toolName: 'cancel_job',
    result: { ok: true, job: { id: 'j2', endpointId: 'e1', kind: 'powershell', status: 'cancelled' } },
  });
  assert.equal(single.length, 1);
  assert.equal(single[0].status, 'cancelled');
});

test('actionCodePreview renders PowerShell, files, and reboot details cleanly', () => {
  const base = {
    id: 'a1', sessionId: 's1', interactionId: 'i1', callId: 'c1',
    summary: 'Run', riskLevel: 'high', targetEndpointIds: [], targetEndpoints: [],
    status: 'pending', decisionBy: null, decisionNote: null, result: null,
    createdAt: '2026-12-11T00:00:00Z', resolvedAt: null,
  };
  const ps = actionCodePreview({ ...base, toolName: 'run_powershell', arguments: { script: 'Get-Service Spooler' } });
  assert.equal(ps?.text, 'Get-Service Spooler');
  const rb = actionCodePreview({ ...base, toolName: 'reboot_endpoints', arguments: { delaySeconds: 60, reason: 'Patches' } });
  assert.match(rb?.text || '', /60s/);
  assert.match(rb?.text || '', /Patches/);
});

test('parseMessageBlocks separates fenced code blocks safely and starter prompts are non-empty', () => {
  const blocks = parseMessageBlocks('Intro line.\n```powershell\nGet-Process\n```\nOutro line.');
  assert.equal(blocks.length, 3);
  assert.deepEqual(blocks[0], { kind: 'text', text: 'Intro line.' });
  assert.deepEqual(blocks[1], { kind: 'code', lang: 'powershell', text: 'Get-Process' });
  assert.deepEqual(blocks[2], { kind: 'text', text: 'Outro line.' });
  assert.ok(STARTER_PROMPTS.length >= 3);
});
