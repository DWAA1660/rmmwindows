import { createCipheriv, createDecipheriv, createHash, randomBytes, randomUUID } from 'node:crypto';
import { chmodSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { GoogleGenAI } from '@google/genai';
import { transaction } from './db.mjs';
import { rateLimiter, verifyPassword } from './security.mjs';

const nowIso = () => new Date().toISOString();
const parse = (text, fallback = {}) => { try { return JSON.parse(text); } catch { return fallback; } };

export const ALLOWED_MODELS = Object.freeze([
  { id: 'gemini-4-hydrogen', label: 'Gemini 4 Hydrogen', description: 'Fast, balanced agentic reasoning (recommended)' },
  { id: 'gemini-4-neon', label: 'Gemini 4 Neon', description: 'Frontier intelligence with fast completion' },
  { id: 'gemini-4-carbon', label: 'Gemini 4 Carbon', description: 'Deepest reasoning for complex scripting & triage' },
]);
const ALLOWED_MODEL_IDS = new Set(ALLOWED_MODELS.map(m => m.id));

const MAX_TOOL_ROUNDS = 8;
const MAX_MESSAGE_CHARS = 8000;
const MAX_OUTPUT_CHARS_PER_CALL = 24000;

const READ_ONLY_TOOLS = new Set([
  'get_fleet_overview',
  'list_endpoints',
  'get_endpoint_details',
  'list_groups',
  'list_scripts',
  'list_jobs',
  'get_job_output',
]);

const SYSTEM_INSTRUCTION = [
  'You are the AI Operations Assistant inside Park County Library RMM, a self-hosted endpoint management console for Windows and Linux computers.',
  'You help authorized IT operators and administrators inspect Windows and Linux endpoints, troubleshoot issues, and dispatch safe at-most-once management actions.',
  '',
  'Operational rules:',
  '1. Always inspect real fleet state with read-only tools (list_endpoints, get_endpoint_details, list_groups, list_scripts, list_jobs, get_job_output) before assuming endpoint IDs, hostnames, installed software, or job results.',
  '2. Never invent endpoint IDs, script IDs, job IDs, or outputs. Use exact UUIDs returned by tools.',
  '3. All endpoint jobs are server-authoritative AT-MOST-ONCE (never automatically retried) and run noninteractively as LocalSystem in Windows PowerShell 5.1 on Windows endpoints, and as root in bash on Linux endpoints (inventory.platform / the endpoint platform field says which). Never send PowerShell to a Linux endpoint or bash to a Windows one; when a selection mixes platforms, queue separate jobs per platform.',
  '4. When writing scripts (PowerShell for Windows, bash for Linux), keep them noninteractive (never use Read-Host, pause, or GUI dialogs), prefer explicit readable output (Format-List, Select-Object, ConvertTo-Json), and avoid destructive operations unless explicitly requested.',
  '5. Remember many library workstations use restore-on-reboot (Deep Freeze). Warn the operator when suggesting reboots or persistent changes on workstations that may roll back.',
  '6. Endpoint-control actions (PowerShell, reboots, file mutations, agent updates, group moves, job cancellations) require explicit operator approval before execution. Clearly explain what each proposed action will do and why.',
  '7. Queued jobs run asynchronously on endpoints once claimed. Do not claim a queued job has already finished until list_jobs or get_job_output confirms its terminal status.',
  '8. If the operator rejects a proposed action, respect their decision and ask how they want to proceed or propose a safer alternative rather than re-submitting the identical rejected call.',
].join('\n');

export const AI_TOOLS = Object.freeze([
  {
    type: 'function',
    name: 'get_fleet_overview',
    description: 'Get fleet-wide summary metrics: online/offline/domain-joined endpoint counts, disk utilization, low-disk count, active jobs, scripts, and schedules.',
    parameters: { type: 'object', properties: {}, required: [] },
  },
  {
    type: 'function',
    name: 'list_endpoints',
    description: 'List non-revoked endpoints (Windows and Linux, see platform) with summary health, IP, group, logged-on user, agent version, disk usage, and pending reboot flags.',
    parameters: {
      type: 'object',
      properties: {
        status: { type: 'string', enum: ['all', 'online', 'offline'], description: 'Filter by online status (default all).' },
        group: { type: 'string', description: 'Optional group name or group ID filter.' },
        query: { type: 'string', description: 'Optional case-insensitive text search across display name, hostname, IP, logged-on user, OS, or tags.' },
        limit: { type: 'integer', description: 'Maximum endpoints to return (1-250, default 50).' },
      },
      required: [],
    },
  },
  {
    type: 'function',
    name: 'get_endpoint_details',
    description: 'Get detailed inventory, disks, hardware, Active Directory OU, network adapters, agent update status, recent jobs, and optional installed software search for one endpoint.',
    parameters: {
      type: 'object',
      properties: {
        endpointId: { type: 'string', description: 'Exact endpoint UUID.' },
        name: { type: 'string', description: 'Display name or hostname if endpointId is not yet known.' },
        softwareQuery: { type: 'string', description: 'Optional substring filter to search installed software names/publishers on this endpoint.' },
      },
      required: [],
    },
  },
  {
    type: 'function',
    name: 'list_groups',
    description: 'List all organizational endpoint groups with member counts, online counts, and autoUpdate policy.',
    parameters: { type: 'object', properties: {}, required: [] },
  },
  {
    type: 'function',
    name: 'list_scripts',
    description: 'List saved PowerShell scripts in the Script Library so approved routines can be reused.',
    parameters: {
      type: 'object',
      properties: {
        query: { type: 'string', description: 'Optional substring filter on script name or description.' },
        includeBody: { type: 'boolean', description: 'Set true to include full PowerShell bodies (default false returns previews).' },
      },
      required: [],
    },
  },
  {
    type: 'function',
    name: 'list_jobs',
    description: 'List recent RMM jobs across the fleet or for a specific endpoint, including status, exit code, and summary.',
    parameters: {
      type: 'object',
      properties: {
        endpointId: { type: 'string', description: 'Optional endpoint UUID to filter jobs.' },
        status: { type: 'string', enum: ['queued', 'dispatched', 'running', 'succeeded', 'failed', 'interrupted', 'cancelled'], description: 'Optional job status filter.' },
        limit: { type: 'integer', description: 'Maximum jobs to return (1-50, default 20).' },
      },
      required: [],
    },
  },
  {
    type: 'function',
    name: 'get_job_output',
    description: 'Read durable stdout/stderr/system output chunks for a specific job ID with pagination.',
    parameters: {
      type: 'object',
      properties: {
        jobId: { type: 'string', description: 'Exact job UUID.' },
        after: { type: 'integer', description: 'Sequence cursor to read after (default -1 reads from sequence 0).' },
        limit: { type: 'integer', description: 'Maximum chunks to read (1-200, default 50).' },
      },
      required: ['jobId'],
    },
  },
  {
    type: 'function',
    name: 'run_powershell',
    description: 'Queue an at-most-once noninteractive script on 1 to 250 endpoints: Windows PowerShell 5.1 as LocalSystem on Windows endpoints, bash as root on Linux endpoints (a #! line picks another interpreter). All selected endpoints must share one platform. Requires operator approval.',
    parameters: {
      type: 'object',
      properties: {
        endpointIds: { type: 'array', items: { type: 'string' }, description: 'Target endpoint UUIDs (1-250).' },
        script: { type: 'string', description: 'Noninteractive script to run: PowerShell for Windows endpoints, bash for Linux endpoints.' },
        timeoutSeconds: { type: 'integer', description: 'Timeout in seconds (10-86400, default 900).' },
        runName: { type: 'string', description: 'Short label for this run in Activity (max 150 chars).' },
        reason: { type: 'string', description: 'Brief explanation shown to the operator on the approval card.' },
      },
      required: ['endpointIds', 'script', 'reason'],
    },
  },
  {
    type: 'function',
    name: 'run_saved_script',
    description: 'Queue an existing Script Library PowerShell script on 1 to 250 endpoints. Requires operator approval.',
    parameters: {
      type: 'object',
      properties: {
        scriptId: { type: 'string', description: 'Exact script UUID from list_scripts.' },
        endpointIds: { type: 'array', items: { type: 'string' }, description: 'Target endpoint UUIDs (1-250).' },
        timeoutSeconds: { type: 'integer', description: 'Timeout in seconds (10-86400, default 900).' },
        reason: { type: 'string', description: 'Brief explanation shown to the operator.' },
      },
      required: ['scriptId', 'endpointIds', 'reason'],
    },
  },
  {
    type: 'function',
    name: 'refresh_inventory',
    description: 'Queue an inventory refresh job on 1 to 250 endpoints to update disks, software, IP, and system metrics.',
    parameters: {
      type: 'object',
      properties: {
        endpointIds: { type: 'array', items: { type: 'string' }, description: 'Target endpoint UUIDs (1-250).' },
        reason: { type: 'string', description: 'Brief explanation shown to the operator.' },
      },
      required: ['endpointIds', 'reason'],
    },
  },
  {
    type: 'function',
    name: 'explore_storage',
    description: 'Queue a read-only storage size scan on a local path (e.g. C:\\Users on Windows, /home on Linux) for one endpoint.',
    parameters: {
      type: 'object',
      properties: {
        endpointId: { type: 'string', description: 'Target endpoint UUID.' },
        path: { type: 'string', description: 'Absolute local path such as C:\\Users (Windows) or /home (Linux).' },
        reason: { type: 'string', description: 'Brief explanation shown to the operator.' },
      },
      required: ['endpointId', 'path', 'reason'],
    },
  },
  {
    type: 'function',
    name: 'manage_files',
    description: 'Queue a single validated remote file explorer operation (list, mkdir, rename, copy, move, delete) on one endpoint. Follows agent safety rules.',
    parameters: {
      type: 'object',
      properties: {
        endpointId: { type: 'string', description: 'Target endpoint UUID.' },
        action: { type: 'string', enum: ['list', 'mkdir', 'rename', 'copy', 'move', 'delete'], description: 'File operation to perform.' },
        path: { type: 'string', description: 'Target local path, C:\\... on Windows or /... on Linux (for list, mkdir, rename; empty string "" lists drives or Linux mount points).' },
        newName: { type: 'string', description: 'New file/folder name (for rename).' },
        paths: { type: 'array', items: { type: 'string' }, description: 'Paths to delete (for delete, 1-500).' },
        recursive: { type: 'boolean', description: 'Recursive deletion flag (for delete).' },
        sources: { type: 'array', items: { type: 'string' }, description: 'Source paths (for copy/move, 1-500).' },
        destinationDirectory: { type: 'string', description: 'Destination directory (for copy/move).' },
        overwrite: { type: 'boolean', description: 'Whether to overwrite existing files (for copy/move).' },
        reason: { type: 'string', description: 'Brief explanation shown to the operator.' },
      },
      required: ['endpointId', 'action', 'reason'],
    },
  },
  {
    type: 'function',
    name: 'reboot_endpoints',
    description: 'Queue an at-most-once reboot job (Windows or Linux) on 1 to 250 endpoints. Always requires explicit operator approval.',
    parameters: {
      type: 'object',
      properties: {
        endpointIds: { type: 'array', items: { type: 'string' }, description: 'Target endpoint UUIDs (1-250).' },
        delaySeconds: { type: 'integer', description: 'Delay before reboot in seconds (30-3600, default 30).' },
        reason: { type: 'string', description: 'Reboot reason shown in the Windows event log or Linux wall message and in the approval card (max 200 chars).' },
      },
      required: ['endpointIds', 'reason'],
    },
  },
  {
    type: 'function',
    name: 'update_agents',
    description: 'Queue the fixed server-written Library RMM agent update job on 1 to 250 endpoints. Always requires operator approval.',
    parameters: {
      type: 'object',
      properties: {
        endpointIds: { type: 'array', items: { type: 'string' }, description: 'Target endpoint UUIDs (1-250).' },
        reason: { type: 'string', description: 'Brief explanation shown to the operator.' },
      },
      required: ['endpointIds', 'reason'],
    },
  },
  {
    type: 'function',
    name: 'cancel_job',
    description: 'Cancel a job that is still in queued status (dispatched or running jobs cannot be cancelled). Requires operator approval.',
    parameters: {
      type: 'object',
      properties: {
        jobId: { type: 'string', description: 'Exact job UUID to cancel.' },
        reason: { type: 'string', description: 'Brief explanation shown to the operator.' },
      },
      required: ['jobId', 'reason'],
    },
  },
  {
    type: 'function',
    name: 'move_endpoints_to_group',
    description: 'Move 1 to 250 active endpoints into an existing organizational group. Requires operator approval.',
    parameters: {
      type: 'object',
      properties: {
        endpointIds: { type: 'array', items: { type: 'string' }, description: 'Target endpoint UUIDs (1-250).' },
        groupId: { type: 'string', description: 'Destination group ID from list_groups.' },
        reason: { type: 'string', description: 'Brief explanation shown to the operator.' },
      },
      required: ['endpointIds', 'groupId', 'reason'],
    },
  },
]);

function extractAssistantText(interaction) {
  if (typeof interaction?.output_text === 'string' && interaction.output_text.trim()) {
    return interaction.output_text.trim();
  }
  const parts = [];
  for (const step of Array.isArray(interaction?.steps) ? interaction.steps : []) {
    if (step?.type === 'model_output' && Array.isArray(step.content)) {
      for (const item of step.content) {
        if (item?.type === 'text' && typeof item.text === 'string') parts.push(item.text);
      }
    }
  }
  return parts.join('').trim();
}

function extractFunctionCalls(interaction) {
  const calls = [];
  for (const step of Array.isArray(interaction?.steps) ? interaction.steps : []) {
    if (step?.type === 'function_call' && typeof step.name === 'string') {
      calls.push({
        id: typeof step.id === 'string' && step.id ? step.id : randomUUID(),
        name: step.name,
        arguments: step.arguments && typeof step.arguments === 'object' && !Array.isArray(step.arguments) ? step.arguments : {},
      });
    }
  }
  return calls;
}

function lowestDiskFreePercent(disks) {
  let lowest = null;
  for (const disk of Array.isArray(disks) ? disks : []) {
    if (Number.isFinite(disk.totalBytes) && Number.isFinite(disk.freeBytes) && disk.totalBytes > 0) {
      const pct = Math.round((disk.freeBytes / disk.totalBytes) * 1000) / 10;
      if (lowest === null || pct < lowest) lowest = pct;
    }
  }
  return lowest;
}

function summarizeEndpoint(ep) {
  const inv = ep.inventory || {};
  const memPct = Number.isFinite(inv.memoryTotalBytes) && Number.isFinite(inv.memoryUsedBytes) && inv.memoryTotalBytes > 0
    ? Math.round((inv.memoryUsedBytes / inv.memoryTotalBytes) * 1000) / 10
    : null;
  return {
    id: ep.id,
    displayName: ep.displayName,
    hostname: ep.hostname,
    groupId: ep.groupId,
    groupName: ep.groupName,
    online: ep.online,
    lastSeen: ep.lastSeen,
    tags: ep.tags,
    platform: ep.platform || 'windows',
    osName: inv.osName || null,
    osVersion: inv.osVersion || null,
    ipv4: Array.isArray(inv.ipv4) ? inv.ipv4 : [],
    loggedOnUser: inv.loggedOnUser || null,
    agentVersion: inv.agentVersion || null,
    cpuPercent: inv.cpuPercent ?? null,
    memoryUsedPercent: memPct,
    lowestDiskFreePercent: lowestDiskFreePercent(inv.disks),
    pendingReboot: inv.pendingReboot ?? null,
    uptimeSeconds: inv.uptimeSeconds ?? null,
  };
}

function buildFilesPayloadFromArgs(args) {
  const action = args.action;
  if (action === 'list') return { action: 'list', path: typeof args.path === 'string' ? args.path : '' };
  if (action === 'mkdir') return { action: 'mkdir', path: args.path };
  if (action === 'rename') return { action: 'rename', path: args.path, newName: args.newName };
  if (action === 'delete') return { action: 'delete', paths: args.paths, recursive: Boolean(args.recursive) };
  if (action === 'copy' || action === 'move') {
    return {
      action,
      sources: args.sources,
      destinationDirectory: args.destinationDirectory,
      overwrite: Boolean(args.overwrite),
    };
  }
  return { action };
}

export function classifyAction(toolName, args) {
  if (toolName === 'refresh_inventory' || toolName === 'explore_storage' || toolName === 'move_endpoints_to_group') {
    return { riskLevel: 'low', diagnostic: toolName !== 'move_endpoints_to_group' };
  }
  if (toolName === 'manage_files') {
    if (args?.action === 'list') return { riskLevel: 'low', diagnostic: true };
    if (args?.action === 'delete') return { riskLevel: 'high', diagnostic: false };
    return { riskLevel: 'medium', diagnostic: false };
  }
  if (toolName === 'run_saved_script' || toolName === 'update_agents' || toolName === 'cancel_job') {
    return { riskLevel: 'medium', diagnostic: false };
  }
  return { riskLevel: 'high', diagnostic: false };
}

function loadOrCreateMasterKey(databasePath, env) {
  if (typeof env.AI_SETTINGS_SECRET === 'string' && env.AI_SETTINGS_SECRET.trim()) {
    return createHash('sha256').update(env.AI_SETTINGS_SECRET.trim(), 'utf8').digest();
  }
  if (!databasePath || databasePath === ':memory:') {
    return randomBytes(32);
  }
  const dir = dirname(resolve(databasePath));
  mkdirSync(dir, { recursive: true });
  const keyFile = resolve(dir, '.ai-secret.key');
  try {
    const existing = readFileSync(keyFile);
    if (existing.length === 32) return existing;
  } catch (err) {
    if (err?.code !== 'ENOENT') throw err;
  }
  const generated = randomBytes(32);
  try {
    writeFileSync(keyFile, generated, { mode: 0o600, flag: 'wx' });
    try { chmodSync(keyFile, 0o600); } catch { /* Windows ACLs ignore POSIX mode */ }
    return generated;
  } catch (err) {
    if (err?.code === 'EEXIST') {
      const existing = readFileSync(keyFile);
      if (existing.length === 32) return existing;
    }
    throw err;
  }
}

function encryptSecret(plaintext, masterKey) {
  const iv = randomBytes(12);
  const cipher = createCipheriv('aes-256-gcm', masterKey, iv);
  const encrypted = Buffer.concat([cipher.update(plaintext, 'utf8'), cipher.final()]);
  const tag = cipher.getAuthTag();
  return `v1:${iv.toString('base64')}:${tag.toString('base64')}:${encrypted.toString('base64')}`;
}

function decryptSecret(encoded, masterKey) {
  if (typeof encoded !== 'string' || !encoded.startsWith('v1:')) return '';
  const parts = encoded.split(':');
  if (parts.length !== 4) return '';
  try {
    const iv = Buffer.from(parts[1], 'base64');
    const tag = Buffer.from(parts[2], 'base64');
    const data = Buffer.from(parts[3], 'base64');
    const decipher = createDecipheriv('aes-256-gcm', masterKey, iv);
    decipher.setAuthTag(tag);
    return Buffer.concat([decipher.update(data), decipher.final()]).toString('utf8');
  } catch {
    return '';
  }
}

export function maskApiKey(key) {
  if (typeof key !== 'string' || !key) return null;
  if (key.length < 12) return '••••••••';
  return `${key.slice(0, 4)}…${key.slice(-4)}`;
}

export function mountAi(admin, deps) {
  const {
    db, env, audit, fail, str, integer, bool,
    databasePath,
    endpointView, jobView, getJob, endpointIds, validatePayload, insertJob,
    agentUpdatePayload, agentUpdatePending,
  } = deps;

  const masterKey = loadOrCreateMasterKey(databasePath, env);
  const envDefaultModel = ALLOWED_MODEL_IDS.has(env.GEMINI_MODEL) ? env.GEMINI_MODEL : 'gemini-4-hydrogen';
  const envApiKey = () => {
    const raw = env.GEMINI_API_KEY || env.GOOGLE_API_KEY || '';
    return typeof raw === 'string' ? raw.trim() : '';
  };
  const readSettingsRow = () => db.prepare('SELECT * FROM ai_settings WHERE id=1').get() || {};
  const resolveDefaultModel = () => {
    const row = readSettingsRow();
    return ALLOWED_MODEL_IDS.has(row.default_model) ? row.default_model : envDefaultModel;
  };
  const resolveApiKey = () => {
    const row = readSettingsRow();
    if (row.api_key_enc) {
      const decrypted = decryptSecret(row.api_key_enc, masterKey);
      if (decrypted) return { key: decrypted, source: 'database' };
    }
    const fromEnv = envApiKey();
    if (fromEnv) return { key: fromEnv, source: 'environment' };
    return { key: '', source: 'none' };
  };
  const isConfigured = () => Boolean(deps.aiClient || resolveApiKey().key);
  const getClient = () => {
    if (deps.aiClient) return deps.aiClient;
    const { key } = resolveApiKey();
    if (!key) fail(503, 'Gemini API is not configured. An administrator can add a Gemini API key in Settings.');
    return new GoogleGenAI({ apiKey: key });
  };
  const settingsView = () => {
    const row = readSettingsRow();
    const resolved = resolveApiKey();
    const hasEnvKey = Boolean(envApiKey());
    const hasStoredKey = Boolean(row.api_key_enc && decryptSecret(row.api_key_enc, masterKey));
    return {
      configured: Boolean(deps.aiClient || resolved.key),
      source: deps.aiClient ? 'injected' : resolved.source,
      hasStoredKey,
      hasEnvKey,
      keyHint: hasStoredKey ? row.api_key_hint || '••••••••' : hasEnvKey ? maskApiKey(envApiKey()) : null,
      defaultModel: resolveDefaultModel(),
      allowedModels: ALLOWED_MODELS,
      updatedAt: row.updated_at || null,
      updatedBy: row.updated_by || null,
    };
  };

  // Prevent concurrent turns/approvals on the same session from racing interaction state.
  const inFlightSessions = new Set();

  function requireAiRole(req, res, next) {
    if (!['admin', 'operator'].includes(req.operator.role)) {
      return res.status(403).json({ error: 'AI Operations Assistant requires an operator or administrator account.' });
    }
    next();
  }

  function requireAdminRole(req, res, next) {
    if (req.operator.role !== 'admin') {
      return res.status(403).json({ error: 'Administrator access required to view or change Gemini API settings.' });
    }
    next();
  }

  function ownedSession(sessionId, userId) {
    const row = db.prepare('SELECT * FROM ai_sessions WHERE id=? AND user_id=?').get(sessionId, userId);
    if (!row) fail(404, 'AI conversation not found.');
    return row;
  }

  function resolveEndpointSummaryList(ids) {
    const out = [];
    for (const id of Array.isArray(ids) ? ids : []) {
      const row = db.prepare('SELECT * FROM endpoints WHERE id=?').get(id);
      if (row) {
        const view = endpointView(row);
        out.push({ id: view.id, displayName: view.displayName, hostname: view.hostname, online: view.online, revoked: view.revoked });
      }
    }
    return out;
  }

  function sessionView(row) {
    const pendingCount = db.prepare("SELECT COUNT(*) n FROM ai_actions WHERE session_id=? AND status='pending'").get(row.id).n;
    const messageCount = db.prepare('SELECT COUNT(*) n FROM ai_messages WHERE session_id=?').get(row.id).n;
    return {
      id: row.id,
      title: row.title,
      model: row.model,
      autoApproveDiagnostics: Boolean(row.auto_approve_diagnostics),
      hasPendingActions: pendingCount > 0,
      pendingActionCount: pendingCount,
      messageCount,
      createdAt: row.created_at,
      updatedAt: row.updated_at,
    };
  }

  function actionView(row) {
    const targetIds = parse(row.target_endpoint_ids, []);
    return {
      id: row.id,
      sessionId: row.session_id,
      interactionId: row.interaction_id,
      callId: row.call_id,
      toolName: row.tool_name,
      arguments: parse(row.arguments, {}),
      summary: row.summary,
      riskLevel: row.risk_level,
      targetEndpointIds: targetIds,
      targetEndpoints: resolveEndpointSummaryList(targetIds),
      status: row.status,
      decisionBy: row.decision_by,
      decisionNote: row.decision_note,
      result: row.result ? parse(row.result, null) : null,
      createdAt: row.created_at,
      resolvedAt: row.resolved_at,
    };
  }

  function messageView(row) {
    return {
      id: row.id,
      sessionId: row.session_id,
      role: row.role,
      content: row.content,
      meta: parse(row.meta, {}),
      createdAt: row.created_at,
    };
  }

  function sessionSnapshot(sessionId, userId) {
    const session = ownedSession(sessionId, userId);
    const messages = db.prepare('SELECT * FROM ai_messages WHERE session_id=? ORDER BY created_at, rowid').all(session.id).map(messageView);
    const actions = db.prepare('SELECT * FROM ai_actions WHERE session_id=? ORDER BY created_at, rowid').all(session.id).map(actionView);
    return {
      session: sessionView(session),
      messages,
      actions,
      pendingActions: actions.filter(a => a.status === 'pending'),
    };
  }

  function recordMessage(sessionId, role, content, meta = {}) {
    const now = nowIso();
    db.prepare('INSERT INTO ai_messages(id,session_id,role,content,meta,created_at) VALUES (?,?,?,?,?,?)')
      .run(randomUUID(), sessionId, role, content, JSON.stringify(meta), now);
    db.prepare('UPDATE ai_sessions SET updated_at=? WHERE id=?').run(now, sessionId);
  }

  // ---- Read-only fleet inspection tool execution ----
  function executeReadOnlyTool(name, args) {
    if (name === 'get_fleet_overview') {
      const endpoints = db.prepare('SELECT * FROM endpoints WHERE revoked=0').all().map(endpointView);
      const online = endpoints.filter(e => e.online).length;
      let diskTotalBytes = 0; let diskUsedBytes = 0; let lowDiskCount = 0; let pendingRebootCount = 0;
      for (const ep of endpoints) {
        if (ep.inventory?.pendingReboot) pendingRebootCount++;
        for (const disk of Array.isArray(ep.inventory?.disks) ? ep.inventory.disks : []) {
          if (Number.isFinite(disk.totalBytes) && Number.isFinite(disk.freeBytes) && disk.totalBytes > 0) {
            diskTotalBytes += disk.totalBytes;
            diskUsedBytes += Math.max(0, disk.totalBytes - disk.freeBytes);
            if (disk.freeBytes / disk.totalBytes < 0.1) lowDiskCount++;
          }
        }
      }
      const counts = Object.fromEntries(db.prepare('SELECT status,COUNT(*) count FROM jobs GROUP BY status').all().map(r => [r.status, r.count]));
      return {
        totalEndpoints: endpoints.length,
        onlineEndpoints: online,
        offlineEndpoints: endpoints.length - online,
        domainJoinedEndpoints: endpoints.filter(e => e.inventory?.domainJoined).length,
        lowDiskCount,
        pendingRebootCount,
        diskTotalBytes,
        diskUsedBytes,
        activeJobs: (counts.queued || 0) + (counts.dispatched || 0) + (counts.running || 0),
        jobsByStatus: counts,
        scriptCount: db.prepare('SELECT COUNT(*) n FROM scripts').get().n,
        enabledScheduleCount: db.prepare('SELECT COUNT(*) n FROM schedules WHERE enabled=1').get().n,
      };
    }

    if (name === 'list_endpoints') {
      const status = typeof args.status === 'string' ? args.status : 'all';
      const groupFilter = typeof args.group === 'string' ? args.group.trim().toLowerCase() : '';
      const query = typeof args.query === 'string' ? args.query.trim().toLowerCase() : '';
      const limit = Math.min(250, Math.max(1, Number.isSafeInteger(args.limit) ? args.limit : 50));
      let rows = db.prepare('SELECT * FROM endpoints WHERE revoked=0 ORDER BY display_name COLLATE NOCASE').all().map(endpointView);
      if (status === 'online') rows = rows.filter(e => e.online);
      else if (status === 'offline') rows = rows.filter(e => !e.online);
      if (groupFilter) rows = rows.filter(e => e.groupId.toLowerCase() === groupFilter || e.groupName.toLowerCase().includes(groupFilter));
      if (query) {
        const words = query.split(/\s+/).filter(Boolean);
        rows = rows.filter(e => {
          const haystack = [
            e.displayName, e.hostname, e.groupName, e.inventory?.osName, e.inventory?.loggedOnUser,
            ...(Array.isArray(e.inventory?.ipv4) ? e.inventory.ipv4 : []),
            ...(Array.isArray(e.tags) ? e.tags : []),
          ].filter(Boolean).join(' ').toLowerCase();
          return words.every(w => haystack.includes(w));
        });
      }
      return {
        totalMatched: rows.length,
        returned: Math.min(rows.length, limit),
        endpoints: rows.slice(0, limit).map(summarizeEndpoint),
      };
    }

    if (name === 'get_endpoint_details') {
      let row = null;
      if (typeof args.endpointId === 'string' && args.endpointId.trim()) {
        row = db.prepare('SELECT * FROM endpoints WHERE id=?').get(args.endpointId.trim());
      } else if (typeof args.name === 'string' && args.name.trim()) {
        const needle = args.name.trim();
        row = db.prepare('SELECT * FROM endpoints WHERE revoked=0 AND (lower(display_name)=lower(?) OR lower(hostname)=lower(?)) LIMIT 1').get(needle, needle);
      }
      if (!row) return { error: 'Endpoint not found. Call list_endpoints to inspect available endpoint IDs.' };
      const ep = endpointView(row);
      const inv = ep.inventory || {};
      const allSoftware = Array.isArray(inv.software) ? inv.software : [];
      const swQuery = typeof args.softwareQuery === 'string' ? args.softwareQuery.trim().toLowerCase() : '';
      const matchedSoftware = swQuery
        ? allSoftware.filter(s => `${s.name || ''} ${s.publisher || ''} ${s.version || ''}`.toLowerCase().includes(swQuery)).slice(0, 60)
        : allSoftware.slice(0, 25);
      const recentJobs = db.prepare('SELECT j.*, e.display_name endpoint_name FROM jobs j JOIN endpoints e ON e.id=j.endpoint_id WHERE j.endpoint_id=? ORDER BY j.created_at DESC, j.id DESC LIMIT 10')
        .all(ep.id)
        .map(jobView);
      return {
        ...summarizeEndpoint(ep),
        revoked: ep.revoked,
        bootId: ep.bootId,
        createdAt: ep.createdAt,
        disks: Array.isArray(inv.disks) ? inv.disks : [],
        hardware: inv.hardware || null,
        directory: inv.directory || null,
        networkAdapters: Array.isArray(inv.networkAdapters) ? inv.networkAdapters : [],
        pendingRebootReasons: Array.isArray(inv.pendingRebootReasons) ? inv.pendingRebootReasons : [],
        updateStatus: ep.updateStatus || null,
        softwareTotalCount: allSoftware.length,
        softwareMatches: matchedSoftware,
        recentJobs,
      };
    }

    if (name === 'list_groups') {
      const rows = db.prepare('SELECT * FROM endpoint_groups ORDER BY CASE WHEN id=\'new-endpoints\' THEN 0 ELSE 1 END, name COLLATE NOCASE').all();
      const endpoints = db.prepare('SELECT id, group_id, last_seen, revoked FROM endpoints WHERE revoked=0').all();
      const now = Date.now();
      return {
        groups: rows.map(g => {
          const members = endpoints.filter(e => e.group_id === g.id);
          return {
            id: g.id,
            name: g.name,
            description: g.description,
            autoUpdate: g.auto_update !== 0,
            endpointCount: members.length,
            onlineCount: members.filter(e => now - Date.parse(e.last_seen) < 120000).length,
          };
        }),
      };
    }

    if (name === 'list_scripts') {
      const query = typeof args.query === 'string' ? args.query.trim().toLowerCase() : '';
      const includeBody = Boolean(args.includeBody);
      let rows = db.prepare('SELECT * FROM scripts ORDER BY name COLLATE NOCASE').all();
      if (query) rows = rows.filter(s => `${s.name} ${s.description}`.toLowerCase().includes(query));
      return {
        scripts: rows.slice(0, 100).map(s => ({
          id: s.id,
          name: s.name,
          description: s.description,
          updatedAt: s.updated_at,
          ...(includeBody ? { body: s.body } : { bodyPreview: s.body.slice(0, 300) }),
        })),
      };
    }

    if (name === 'list_jobs') {
      const limit = Math.min(50, Math.max(1, Number.isSafeInteger(args.limit) ? args.limit : 20));
      const clauses = [];
      const params = [];
      if (typeof args.endpointId === 'string' && args.endpointId.trim()) {
        clauses.push('j.endpoint_id=?');
        params.push(args.endpointId.trim());
      }
      if (typeof args.status === 'string' && args.status.trim()) {
        clauses.push('j.status=?');
        params.push(args.status.trim());
      }
      const where = clauses.length ? `WHERE ${clauses.join(' AND ')}` : '';
      const rows = db.prepare(`SELECT j.*, e.display_name endpoint_name FROM jobs j JOIN endpoints e ON e.id=j.endpoint_id ${where} ORDER BY j.created_at DESC, j.id DESC LIMIT ?`).all(...params, limit);
      return { jobs: rows.map(jobView) };
    }

    if (name === 'get_job_output') {
      const jobId = typeof args.jobId === 'string' ? args.jobId.trim() : '';
      const job = jobId ? getJob(jobId) : null;
      if (!job) return { error: 'Job not found.' };
      const after = Number.isSafeInteger(args.after) && args.after >= -1 ? args.after : -1;
      const limit = Math.min(200, Math.max(1, Number.isSafeInteger(args.limit) ? args.limit : 50));
      const rows = db.prepare('SELECT sequence, stream, text, created_at FROM output_chunks WHERE job_id=? AND sequence>? ORDER BY sequence LIMIT ?').all(job.id, after, limit + 1);
      let hasMore = rows.length > limit;
      const slice = rows.slice(0, limit);
      const chunks = [];
      let totalChars = 0;
      let nextCursor = after;
      for (const row of slice) {
        if (chunks.length > 0 && totalChars + row.text.length > MAX_OUTPUT_CHARS_PER_CALL) {
          hasMore = true;
          break;
        }
        chunks.push({ sequence: row.sequence, stream: row.stream, text: row.text });
        totalChars += row.text.length;
        nextCursor = row.sequence;
      }
      return {
        job: jobView(job),
        chunks,
        nextCursor,
        hasMore,
        note: hasMore ? 'More durable output chunks remain; call get_job_output with after=nextCursor to read further.' : 'End of currently stored output.',
      };
    }

    return { error: `Unknown tool "${name}".` };
  }

  // ---- Validate & prepare an endpoint-control action before queueing/proposing ----
  function prepareAction(toolName, rawArgs, operatorSession) {
    const args = rawArgs && typeof rawArgs === 'object' && !Array.isArray(rawArgs) ? rawArgs : {};
    const { riskLevel, diagnostic } = classifyAction(toolName, args);

    if (toolName === 'run_powershell') {
      const ids = endpointIds(args.endpointIds);
      const payload = validatePayload('powershell', { script: args.script }, operatorSession);
      const timeoutSeconds = integer(args.timeoutSeconds, 'timeoutSeconds', 10, 86400, 900);
      const runName = str(args.runName, 'runName', { max: 150, fallback: `AI · PowerShell (${ids.length})` });
      const reason = str(args.reason, 'reason', { min: 1, max: 400, fallback: 'Run PowerShell script via AI Assistant' });
      return {
        normalizedArgs: { endpointIds: ids, script: payload.script, timeoutSeconds, runName, reason },
        targetEndpointIds: ids,
        riskLevel,
        diagnostic,
        summary: `Run PowerShell on ${ids.length} endpoint${ids.length === 1 ? '' : 's'}: ${reason}`,
      };
    }

    if (toolName === 'run_saved_script') {
      const scriptId = str(args.scriptId, 'scriptId', { max: 100 });
      const script = db.prepare('SELECT * FROM scripts WHERE id=?').get(scriptId);
      if (!script) fail(400, `Saved script ${scriptId} was not found.`);
      const ids = endpointIds(args.endpointIds);
      const timeoutSeconds = integer(args.timeoutSeconds, 'timeoutSeconds', 10, 86400, 900);
      const reason = str(args.reason, 'reason', { min: 1, max: 400, fallback: `Run saved script "${script.name}"` });
      return {
        normalizedArgs: { scriptId: script.id, scriptName: script.name, script: script.body, endpointIds: ids, timeoutSeconds, reason },
        targetEndpointIds: ids,
        riskLevel,
        diagnostic,
        summary: `Run script “${script.name}” on ${ids.length} endpoint${ids.length === 1 ? '' : 's'}: ${reason}`,
      };
    }

    if (toolName === 'refresh_inventory') {
      const ids = endpointIds(args.endpointIds);
      const reason = str(args.reason, 'reason', { min: 1, max: 400, fallback: 'Refresh endpoint inventory' });
      return {
        normalizedArgs: { endpointIds: ids, reason },
        targetEndpointIds: ids,
        riskLevel,
        diagnostic,
        summary: `Refresh inventory on ${ids.length} endpoint${ids.length === 1 ? '' : 's'}: ${reason}`,
      };
    }

    if (toolName === 'explore_storage') {
      const ids = endpointIds([args.endpointId]);
      const payload = validatePayload('storage', { path: args.path }, operatorSession);
      const reason = str(args.reason, 'reason', { min: 1, max: 400, fallback: `Scan storage at ${payload.path}` });
      return {
        normalizedArgs: { endpointId: ids[0], path: payload.path, reason },
        targetEndpointIds: ids,
        riskLevel,
        diagnostic,
        summary: `Scan storage ${payload.path}: ${reason}`,
      };
    }

    if (toolName === 'manage_files') {
      const ids = endpointIds([args.endpointId]);
      const filePayload = buildFilesPayloadFromArgs(args);
      if (!['list', 'mkdir', 'rename', 'copy', 'move', 'delete'].includes(filePayload.action)) {
        fail(400, 'AI file operations support only list, mkdir, rename, copy, move, or delete.');
      }
      const validated = validatePayload('files', filePayload, operatorSession);
      const reason = str(args.reason, 'reason', { min: 1, max: 400, fallback: `File ${validated.action}` });
      return {
        normalizedArgs: { endpointId: ids[0], ...validated, reason },
        targetEndpointIds: ids,
        riskLevel,
        diagnostic,
        summary: `Files (${validated.action}) on endpoint: ${reason}`,
      };
    }

    if (toolName === 'reboot_endpoints') {
      const ids = endpointIds(args.endpointIds);
      const payload = validatePayload('reboot', { delaySeconds: args.delaySeconds, reason: args.reason }, operatorSession);
      return {
        normalizedArgs: { endpointIds: ids, delaySeconds: payload.delaySeconds, reason: payload.reason },
        targetEndpointIds: ids,
        riskLevel,
        diagnostic,
        summary: `Reboot ${ids.length} endpoint${ids.length === 1 ? '' : 's'} (delay ${payload.delaySeconds}s): ${payload.reason}`,
      };
    }

    if (toolName === 'update_agents') {
      const ids = endpointIds(args.endpointIds);
      const reason = str(args.reason, 'reason', { min: 1, max: 400, fallback: 'Update Library RMM agent' });
      return {
        normalizedArgs: { endpointIds: ids, reason },
        targetEndpointIds: ids,
        riskLevel,
        diagnostic,
        summary: `Update RMM agent on ${ids.length} endpoint${ids.length === 1 ? '' : 's'}: ${reason}`,
      };
    }

    if (toolName === 'cancel_job') {
      const jobId = str(args.jobId, 'jobId', { max: 100 });
      const job = getJob(jobId);
      if (!job) fail(400, `Job ${jobId} not found.`);
      if (job.status !== 'queued') fail(400, `Job ${jobId} is ${job.status}; only queued jobs can be cancelled.`);
      const reason = str(args.reason, 'reason', { min: 1, max: 400, fallback: 'Cancel queued job' });
      return {
        normalizedArgs: { jobId: job.id, reason },
        targetEndpointIds: [job.endpoint_id],
        riskLevel,
        diagnostic,
        summary: `Cancel queued ${job.kind} job on ${job.endpoint_name}: ${reason}`,
      };
    }

    if (toolName === 'move_endpoints_to_group') {
      const ids = endpointIds(args.endpointIds);
      const groupId = str(args.groupId, 'groupId', { max: 100 });
      const group = db.prepare('SELECT * FROM endpoint_groups WHERE id=?').get(groupId);
      if (!group) fail(400, `Group ${groupId} not found.`);
      const reason = str(args.reason, 'reason', { min: 1, max: 400, fallback: `Move to group ${group.name}` });
      return {
        normalizedArgs: { endpointIds: ids, groupId: group.id, groupName: group.name, reason },
        targetEndpointIds: ids,
        riskLevel,
        diagnostic,
        summary: `Move ${ids.length} endpoint${ids.length === 1 ? '' : 's'} to “${group.name}”: ${reason}`,
      };
    }

    fail(400, `Unsupported action tool "${toolName}".`);
  }

  // ---- Execute a validated action atomically inside the caller's SQLite transaction ----
  function executeActionInTx(toolName, args, operatorSession, actionId) {
    const actor = operatorSession.username;
    const createRunAndJobs = (ids, kind, payload, timeoutSeconds, runName) => {
      const jobs = ids.map(id => insertJob(id, kind, payload, timeoutSeconds, actor));
      const runId = randomUUID();
      db.prepare('INSERT INTO job_runs VALUES (?,?,?,?)').run(runId, runName.slice(0, 150), JSON.stringify(ids), nowIso());
      for (const job of jobs) db.prepare('UPDATE jobs SET run_id=? WHERE id=?').run(runId, job.id);
      audit(actor, 'jobs.created', null, { jobIds: jobs.map(j => j.id), kind, endpointIds: ids, viaAiActionId: actionId });
      if (kind === 'files') {
        audit(actor, `files.${payload.action}`, jobs.length === 1 ? jobs[0].id : null, {
          jobIds: jobs.map(j => j.id), endpointIds: ids, ...payload, viaAiActionId: actionId,
        });
      }
      return { ok: true, runId, jobs: jobs.map(j => ({ id: j.id, endpointId: j.endpointId, endpointName: j.endpointName, kind: j.kind, status: j.status })) };
    };

    if (toolName === 'run_powershell') {
      const ids = endpointIds(args.endpointIds);
      const payload = validatePayload('powershell', { script: args.script }, operatorSession);
      return createRunAndJobs(ids, 'powershell', payload, args.timeoutSeconds || 900, args.runName || `AI · PowerShell (${ids.length})`);
    }

    if (toolName === 'run_saved_script') {
      const script = db.prepare('SELECT * FROM scripts WHERE id=?').get(args.scriptId);
      if (!script) fail(404, 'Saved script no longer exists.');
      const ids = endpointIds(args.endpointIds);
      return createRunAndJobs(ids, 'powershell', { script: script.body }, args.timeoutSeconds || 900, `AI · ${script.name}`);
    }

    if (toolName === 'refresh_inventory') {
      const ids = endpointIds(args.endpointIds);
      return createRunAndJobs(ids, 'inventory', {}, 300, `AI · Inventory (${ids.length})`);
    }

    if (toolName === 'explore_storage') {
      const ids = endpointIds([args.endpointId]);
      const payload = validatePayload('storage', { path: args.path }, operatorSession);
      return createRunAndJobs(ids, 'storage', payload, 900, `AI · Storage ${payload.path}`);
    }

    if (toolName === 'manage_files') {
      const ids = endpointIds([args.endpointId]);
      const payload = validatePayload('files', buildFilesPayloadFromArgs(args), operatorSession);
      return createRunAndJobs(ids, 'files', payload, 900, `AI · Files ${payload.action}`);
    }

    if (toolName === 'reboot_endpoints') {
      const ids = endpointIds(args.endpointIds);
      const payload = validatePayload('reboot', { delaySeconds: args.delaySeconds, reason: args.reason }, operatorSession);
      return createRunAndJobs(ids, 'reboot', payload, 300, `AI · Reboot (${ids.length})`);
    }

    if (toolName === 'update_agents') {
      const ids = endpointIds(args.endpointIds);
      const results = [];
      for (const id of ids) {
        const ep = db.prepare('SELECT * FROM endpoints WHERE id=?').get(id);
        const payload = agentUpdatePayload(id);
        if (!ep || ep.revoked) results.push({ endpointId: id, status: 'skipped', reason: 'Endpoint unavailable or revoked.' });
        else if (agentUpdatePending(id, payload)) results.push({ endpointId: id, endpointName: ep.display_name, status: 'skipped', reason: 'An agent update is already queued or running.' });
        else results.push({ endpointId: id, endpointName: ep.display_name, status: 'queued', job: insertJob(id, 'powershell', payload, 900, actor) });
      }
      const queued = results.filter(r => r.status === 'queued');
      let runId = null;
      if (queued.length) {
        runId = randomUUID();
        db.prepare('INSERT INTO job_runs VALUES (?,?,?,?)').run(runId, `AI · Agent update (${queued.length})`, JSON.stringify(queued.map(r => r.endpointId)), nowIso());
        for (const r of queued) {
          db.prepare('UPDATE jobs SET run_id=? WHERE id=?').run(runId, r.job.id);
          audit(actor, 'agent.update.requested', r.job.id, { endpointId: r.endpointId, viaAiActionId: actionId });
        }
      }
      return {
        ok: true,
        runId,
        jobs: queued.map(r => ({ id: r.job.id, endpointId: r.endpointId, endpointName: r.endpointName, kind: 'powershell', status: 'queued' })),
        skipped: results.filter(r => r.status === 'skipped'),
      };
    }

    if (toolName === 'cancel_job') {
      const job = getJob(args.jobId);
      if (!job) fail(404, 'Job not found.');
      if (job.status !== 'queued') fail(409, `Job is already ${job.status} and cannot be cancelled.`);
      db.prepare("UPDATE jobs SET status='cancelled',completed_at=?,summary='Cancelled via AI Assistant before dispatch' WHERE id=? AND status='queued'").run(nowIso(), job.id);
      audit(actor, 'job.cancelled', job.id, { viaAiActionId: actionId });
      return { ok: true, job: jobView(getJob(job.id)) };
    }

    if (toolName === 'move_endpoints_to_group') {
      const ids = endpointIds(args.endpointIds);
      const group = db.prepare('SELECT * FROM endpoint_groups WHERE id=?').get(args.groupId);
      if (!group) fail(404, 'Target group not found.');
      const stmt = db.prepare('UPDATE endpoints SET group_id=? WHERE id=? AND revoked=0');
      for (const id of ids) stmt.run(group.id, id);
      audit(actor, 'group.members.moved', group.id, { groupName: group.name, endpointIds: ids, viaAiActionId: actionId });
      return { ok: true, groupId: group.id, groupName: group.name, movedCount: ids.length };
    }

    fail(400, `Unsupported action "${toolName}".`);
  }

  // ---- Core Gemini Interactions API agent loop ----
  async function runGeminiTurn({ session, initialInput, previousInteractionId, operatorSession }) {
    const client = getClient();
    let input = initialInput;
    let prevId = previousInteractionId || null;

    for (let round = 0; round < MAX_TOOL_ROUNDS; round++) {
      let interaction;
      try {
        interaction = await client.interactions.create({
          model: session.model,
          system_instruction: SYSTEM_INSTRUCTION,
          input,
          tools: AI_TOOLS,
          ...(prevId ? { previous_interaction_id: prevId } : {}),
        });
      } catch (error) {
        const message = error?.message ? String(error.message).slice(0, 400) : 'Gemini API request failed.';
        fail(502, `Gemini API error: ${message}`);
      }

      const interactionId = interaction?.id || randomUUID();
      db.prepare('UPDATE ai_sessions SET previous_interaction_id=?, updated_at=? WHERE id=?')
        .run(interactionId, nowIso(), session.id);

      const text = extractAssistantText(interaction);
      const calls = extractFunctionCalls(interaction);

      if (text) {
        recordMessage(session.id, 'assistant', text, { interactionId, model: session.model });
      }

      if (calls.length === 0) {
        return;
      }

      // Partition calls into immediately auto-executable vs approval-required.
      const prepared = calls.map(call => {
        if (READ_ONLY_TOOLS.has(call.name)) {
          return { call, mode: 'read_only' };
        }
        try {
          const plan = prepareAction(call.name, call.arguments, operatorSession);
          const autoRun = Boolean(session.auto_approve_diagnostics) && plan.diagnostic;
          return { call, mode: autoRun ? 'auto_action' : 'approval_required', plan };
        } catch (err) {
          return { call, mode: 'validation_error', error: err.message || 'Invalid tool arguments.' };
        }
      });

      const needsApproval = prepared.some(item => item.mode === 'approval_required');

      if (!needsApproval) {
        // Execute every tool in this batch immediately and loop back to Gemini.
        const functionResults = [];
        for (const item of prepared) {
          const { call } = item;
          let result;
          let isError = false;
          if (item.mode === 'read_only') {
            result = executeReadOnlyTool(call.name, call.arguments);
            isError = Boolean(result?.error);
            recordMessage(session.id, 'tool', `Checked ${call.name}`, {
              interactionId, callId: call.id, toolName: call.name, readOnly: true, isError,
            });
          } else if (item.mode === 'validation_error') {
            result = { ok: false, error: item.error };
            isError = true;
            recordMessage(session.id, 'tool', `Rejected invalid ${call.name}: ${item.error}`, {
              interactionId, callId: call.id, toolName: call.name, isError: true,
            });
          } else {
            // Auto-approved low-risk diagnostic job.
            const actionId = randomUUID();
            const now = nowIso();
            try {
              result = transaction(db, () => {
                const execResult = executeActionInTx(call.name, item.plan.normalizedArgs, operatorSession, actionId);
                db.prepare(`INSERT INTO ai_actions(id,session_id,interaction_id,call_id,tool_name,arguments,summary,risk_level,target_endpoint_ids,status,decision_by,decision_note,result,created_at,resolved_at)
                  VALUES (?,?,?,?,?,?,?,?,?,'executed',?,?,?,?,?)`)
                  .run(
                    actionId, session.id, interactionId, call.id, call.name,
                    JSON.stringify(item.plan.normalizedArgs), item.plan.summary, item.plan.riskLevel,
                    JSON.stringify(item.plan.targetEndpointIds), operatorSession.username,
                    'Auto-approved low-risk diagnostic', JSON.stringify(execResult), now, now,
                  );
                audit(operatorSession.username, 'ai.action.auto_executed', actionId, {
                  sessionId: session.id, toolName: call.name, targetEndpointIds: item.plan.targetEndpointIds,
                });
                return execResult;
              });
              recordMessage(session.id, 'tool', `Auto-ran ${item.plan.summary}`, {
                interactionId, callId: call.id, actionId, toolName: call.name, result,
              });
            } catch (err) {
              result = { ok: false, error: err.message || 'Action execution failed.' };
              isError = true;
            }
          }
          functionResults.push({
            type: 'function_result',
            name: call.name,
            call_id: call.id,
            ...(isError ? { is_error: true } : {}),
            result: [{ type: 'text', text: JSON.stringify(result) }],
          });
        }
        input = functionResults;
        prevId = interactionId;
        continue;
      }

      // At least one call requires human approval. Persist EVERY call in this batch into ai_actions
      // (auto-executing any sibling read-only / validation-error calls now and storing their results)
      // so we can send the complete matched set of function_results once every pending item is decided.
      const now = nowIso();
      transaction(db, () => {
        for (const item of prepared) {
          const { call } = item;
          const actionId = randomUUID();
          if (item.mode === 'read_only') {
            const res = executeReadOnlyTool(call.name, call.arguments);
            db.prepare(`INSERT INTO ai_actions(id,session_id,interaction_id,call_id,tool_name,arguments,summary,risk_level,target_endpoint_ids,status,decision_by,result,created_at,resolved_at)
              VALUES (?,?,?,?,?,?,?,?,?,'executed',?,?,?,?)`)
              .run(
                actionId, session.id, interactionId, call.id, call.name,
                JSON.stringify(call.arguments), `Read ${call.name}`, 'low', '[]',
                'system', JSON.stringify(res), now, now,
              );
          } else if (item.mode === 'validation_error') {
            db.prepare(`INSERT INTO ai_actions(id,session_id,interaction_id,call_id,tool_name,arguments,summary,risk_level,target_endpoint_ids,status,decision_by,result,created_at,resolved_at)
              VALUES (?,?,?,?,?,?,?,?,?,'failed',?,?,?,?)`)
              .run(
                actionId, session.id, interactionId, call.id, call.name,
                JSON.stringify(call.arguments), `Invalid ${call.name}`, 'low', '[]',
                'system', JSON.stringify({ ok: false, error: item.error }), now, now,
              );
          } else {
            db.prepare(`INSERT INTO ai_actions(id,session_id,interaction_id,call_id,tool_name,arguments,summary,risk_level,target_endpoint_ids,status,created_at)
              VALUES (?,?,?,?,?,?,?,?,?,'pending',?)`)
              .run(
                actionId, session.id, interactionId, call.id, call.name,
                JSON.stringify(item.plan.normalizedArgs), item.plan.summary, item.plan.riskLevel,
                JSON.stringify(item.plan.targetEndpointIds), now,
              );
            audit(operatorSession.username, 'ai.action.proposed', actionId, {
              sessionId: session.id, toolName: call.name, riskLevel: item.plan.riskLevel,
              targetEndpointIds: item.plan.targetEndpointIds,
            });
          }
        }
      });
      // Pause here until the operator approves or rejects the pending action(s).
      return;
    }

    recordMessage(session.id, 'system', 'Reached the maximum tool inspection depth for this turn. Ask a follow-up question to continue.');
  }

  async function resumeIfBatchResolved(session, interactionId, operatorSession) {
    const remaining = db.prepare("SELECT COUNT(*) n FROM ai_actions WHERE session_id=? AND interaction_id=? AND status='pending'")
      .get(session.id, interactionId).n;
    if (remaining > 0) return;

    const batch = db.prepare('SELECT * FROM ai_actions WHERE session_id=? AND interaction_id=? ORDER BY rowid')
      .all(session.id, interactionId);
    if (!batch.length) return;

    const functionResults = batch.map(row => ({
      type: 'function_result',
      name: row.tool_name,
      call_id: row.call_id,
      ...(row.status === 'failed' ? { is_error: true } : {}),
      result: [{ type: 'text', text: row.result || JSON.stringify({ ok: false, status: row.status }) }],
    }));

    const freshSession = db.prepare('SELECT * FROM ai_sessions WHERE id=?').get(session.id);
    try {
      await runGeminiTurn({
        session: freshSession,
        initialInput: functionResults,
        previousInteractionId: interactionId,
        operatorSession,
      });
    } catch (error) {
      recordMessage(
        session.id,
        'system',
        `Action decision was applied, but Gemini could not generate a follow-up summary: ${error?.message || 'API error'}`
      );
    }
  }

  function resolveOneAction(actionRow, decision, note, operatorSession) {
    const now = nowIso();
    return transaction(db, () => {
      // Atomic guard: only a pending action can transition (strict at-most-once).
      const current = db.prepare('SELECT * FROM ai_actions WHERE id=? AND session_id=?').get(actionRow.id, actionRow.session_id);
      if (!current) fail(404, 'Action not found.');
      if (current.status !== 'pending') fail(409, `This action was already ${current.status} and cannot be replayed.`);

      if (decision === 'reject') {
        const result = { ok: false, rejected: true, reason: note || 'Operator declined this action.' };
        db.prepare("UPDATE ai_actions SET status='rejected', decision_by=?, decision_note=?, result=?, resolved_at=? WHERE id=? AND status='pending'")
          .run(operatorSession.username, note || '', JSON.stringify(result), now, current.id);
        audit(operatorSession.username, 'ai.action.rejected', current.id, {
          sessionId: current.session_id, toolName: current.tool_name, note: note || null,
        });
        recordMessage(current.session_id, 'tool', `Declined: ${current.summary}${note ? ` (${note})` : ''}`, {
          actionId: current.id, toolName: current.tool_name, status: 'rejected',
        });
        return { status: 'rejected', result };
      }

      const args = parse(current.arguments, {});
      try {
        const execResult = executeActionInTx(current.tool_name, args, operatorSession, current.id);
        db.prepare("UPDATE ai_actions SET status='executed', decision_by=?, decision_note=?, result=?, resolved_at=? WHERE id=? AND status='pending'")
          .run(operatorSession.username, note || '', JSON.stringify(execResult), now, current.id);
        audit(operatorSession.username, 'ai.action.approved', current.id, {
          sessionId: current.session_id, toolName: current.tool_name, targetEndpointIds: parse(current.target_endpoint_ids, []),
        });
        recordMessage(current.session_id, 'tool', `Executed: ${current.summary}`, {
          actionId: current.id, toolName: current.tool_name, status: 'executed', result: execResult,
        });
        return { status: 'executed', result: execResult };
      } catch (err) {
        const result = { ok: false, error: err.message || 'Execution failed.' };
        db.prepare("UPDATE ai_actions SET status='failed', decision_by=?, decision_note=?, result=?, resolved_at=? WHERE id=? AND status='pending'")
          .run(operatorSession.username, note || '', JSON.stringify(result), now, current.id);
        audit(operatorSession.username, 'ai.action.failed', current.id, {
          sessionId: current.session_id, toolName: current.tool_name, error: result.error,
        });
        recordMessage(current.session_id, 'tool', `Failed: ${current.summary} — ${result.error}`, {
          actionId: current.id, toolName: current.tool_name, status: 'failed', result,
        });
        return { status: 'failed', result };
      }
    });
  }

  // ---- Routes ----
  const router = admin;

  router.get('/settings/ai', requireAdminRole, (req, res) => {
    res.json(settingsView());
  });

  router.patch('/settings/ai', requireAdminRole, rateLimiter({
    limit: 20, intervalMs: 15 * 60_000, key: req => `ai-settings:${req.operator.user_id}`,
  }), (req, res) => {
    const allowedFields = new Set(['apiKey', 'clearApiKey', 'defaultModel', 'currentPassword']);
    if (Object.keys(req.body).some(k => !allowedFields.has(k))) fail(400, 'Unexpected field in Gemini AI settings.');
    const hasApiKey = req.body.apiKey !== undefined && req.body.apiKey !== '';
    const clearApiKey = req.body.clearApiKey === undefined ? false : bool(req.body.clearApiKey, 'clearApiKey');
    if (hasApiKey && clearApiKey) fail(400, 'Cannot set and clear the API key in the same request.');

    let nextModel = null;
    if (req.body.defaultModel !== undefined) {
      const m = str(req.body.defaultModel, 'defaultModel', { min: 1, max: 80 });
      if (!ALLOWED_MODEL_IDS.has(m)) fail(400, `Model must be one of: ${[...ALLOWED_MODEL_IDS].join(', ')}.`);
      nextModel = m;
    }

    let nextKey = null;
    if (hasApiKey) {
      const rawKey = str(req.body.apiKey, 'apiKey', { min: 10, max: 512 }).trim();
      if (rawKey.length < 10 || /[\s\0-\x1f\x7f]/.test(rawKey)) {
        fail(400, 'API key must be at least 10 characters and contain no spaces or control characters.');
      }
      nextKey = rawKey;
    }

    if (!hasApiKey && !clearApiKey && !nextModel) {
      fail(400, 'Provide a new API key, clearApiKey, or defaultModel to update.');
    }

    // Require administrator password confirmation whenever modifying or clearing the stored API key.
    if (hasApiKey || clearApiKey) {
      const currentPassword = str(req.body.currentPassword, 'currentPassword', { min: 1, max: 1024 });
      const user = db.prepare('SELECT password_hash FROM users WHERE id=?').get(req.operator.user_id);
      if (!user || !verifyPassword(currentPassword, user.password_hash)) {
        fail(403, 'Current password is incorrect.');
      }
    }

    const now = nowIso();
    transaction(db, () => {
      const current = readSettingsRow();
      const enc = hasApiKey ? encryptSecret(nextKey, masterKey) : clearApiKey ? null : current.api_key_enc ?? null;
      const hint = hasApiKey ? maskApiKey(nextKey) : clearApiKey ? null : current.api_key_hint ?? null;
      const model = nextModel ?? current.default_model ?? null;
      db.prepare('UPDATE ai_settings SET api_key_enc=?, api_key_hint=?, default_model=?, updated_at=?, updated_by=? WHERE id=1')
        .run(enc, hint, model, now, req.operator.username);
      audit(req.operator.username, 'ai.settings.updated', 'ai_settings', {
        keyUpdated: hasApiKey,
        keyCleared: clearApiKey,
        defaultModel: model || envDefaultModel,
      });
    });

    res.json(settingsView());
  });

  router.get('/ai/status', requireAiRole, (req, res) => {
    const resolved = resolveApiKey();
    res.json({
      configured: isConfigured(),
      source: deps.aiClient ? 'injected' : resolved.source,
      defaultModel: resolveDefaultModel(),
      allowedModels: ALLOWED_MODELS,
      executionPolicy: 'human-in-the-loop-at-most-once',
    });
  });

  router.get('/ai/sessions', requireAiRole, (req, res) => {
    const rows = db.prepare('SELECT * FROM ai_sessions WHERE user_id=? ORDER BY updated_at DESC, id DESC LIMIT 50')
      .all(req.operator.user_id);
    res.json({ sessions: rows.map(sessionView) });
  });

  router.post('/ai/sessions', requireAiRole, (req, res) => {
    const title = str(req.body.title, 'title', { min: 1, max: 120, fallback: 'New conversation' });
    const model = str(req.body.model, 'model', { min: 1, max: 80, fallback: resolveDefaultModel() });
    if (!ALLOWED_MODEL_IDS.has(model)) fail(400, `Model must be one of: ${[...ALLOWED_MODEL_IDS].join(', ')}.`);
    const autoApproveDiagnostics = bool(req.body.autoApproveDiagnostics, 'autoApproveDiagnostics', false);
    const id = randomUUID();
    const now = nowIso();
    db.prepare(`INSERT INTO ai_sessions(id,user_id,operator_name,title,model,auto_approve_diagnostics,previous_interaction_id,created_at,updated_at)
      VALUES (?,?,?,?,?,?,NULL,?,?)`)
      .run(id, req.operator.user_id, req.operator.username, title, model, autoApproveDiagnostics ? 1 : 0, now, now);
    audit(req.operator.username, 'ai.session.created', id, { model, autoApproveDiagnostics });
    res.status(201).json(sessionSnapshot(id, req.operator.user_id));
  });

  router.get('/ai/sessions/:id', requireAiRole, (req, res) => {
    res.json(sessionSnapshot(req.params.id, req.operator.user_id));
  });

  router.patch('/ai/sessions/:id', requireAiRole, (req, res) => {
    const session = ownedSession(req.params.id, req.operator.user_id);
    const title = req.body.title === undefined ? session.title : str(req.body.title, 'title', { min: 1, max: 120 });
    const model = req.body.model === undefined ? session.model : str(req.body.model, 'model', { min: 1, max: 80 });
    if (!ALLOWED_MODEL_IDS.has(model)) fail(400, `Model must be one of: ${[...ALLOWED_MODEL_IDS].join(', ')}.`);
    const autoApprove = req.body.autoApproveDiagnostics === undefined
      ? Boolean(session.auto_approve_diagnostics)
      : bool(req.body.autoApproveDiagnostics, 'autoApproveDiagnostics');
    db.prepare('UPDATE ai_sessions SET title=?, model=?, auto_approve_diagnostics=?, updated_at=? WHERE id=?')
      .run(title, model, autoApprove ? 1 : 0, nowIso(), session.id);
    res.json(sessionSnapshot(session.id, req.operator.user_id));
  });

  router.delete('/ai/sessions/:id', requireAiRole, (req, res) => {
    const session = ownedSession(req.params.id, req.operator.user_id);
    if (inFlightSessions.has(session.id)) fail(409, 'This conversation is currently running a request.');
    db.prepare('DELETE FROM ai_sessions WHERE id=? AND user_id=?').run(session.id, req.operator.user_id);
    audit(req.operator.username, 'ai.session.deleted', session.id);
    res.json({ ok: true });
  });

  router.post('/ai/sessions/:id/messages', requireAiRole, rateLimiter({
    limit: 30, intervalMs: 60_000, key: req => `ai:${req.operator.user_id}`,
  }), async (req, res) => {
    const session = ownedSession(req.params.id, req.operator.user_id);
    if (!isConfigured()) fail(503, 'Gemini API is not configured. An administrator can add a Gemini API key in Settings.');
    if (inFlightSessions.has(session.id)) fail(409, 'Another AI turn is already in progress for this conversation.');
    const pending = db.prepare("SELECT COUNT(*) n FROM ai_actions WHERE session_id=? AND status='pending'").get(session.id).n;
    if (pending > 0) fail(409, 'Approve or decline pending endpoint actions before sending a new message.');

    const message = str(req.body.message, 'message', { min: 1, max: MAX_MESSAGE_CHARS }).trim();
    if (!message) fail(400, 'Enter a message for the AI Assistant.');
    const focusIds = req.body.endpointIds === undefined ? [] : endpointIds(req.body.endpointIds);

    inFlightSessions.add(session.id);
    try {
      if (session.title === 'New conversation') {
        const autoTitle = message.replace(/\s+/g, ' ').slice(0, 72);
        db.prepare('UPDATE ai_sessions SET title=? WHERE id=?').run(autoTitle, session.id);
      }
      recordMessage(session.id, 'user', message, { focusEndpointIds: focusIds });
      audit(req.operator.username, 'ai.chat.turn', session.id, { model: session.model, focusCount: focusIds.length });

      let promptInput = message;
      if (focusIds.length > 0) {
        const focused = resolveEndpointSummaryList(focusIds)
          .map(e => `- ${e.displayName} (hostname: ${e.hostname}, id: ${e.id}, ${e.online ? 'online' : 'offline'})`)
          .join('\n');
        promptInput = `Operator-selected focus endpoints:\n${focused}\n\nOperator request:\n${message}`;
      }

      const freshSession = db.prepare('SELECT * FROM ai_sessions WHERE id=?').get(session.id);
      await runGeminiTurn({
        session: freshSession,
        initialInput: promptInput,
        previousInteractionId: freshSession.previous_interaction_id,
        operatorSession: req.operator,
      });
      res.json(sessionSnapshot(session.id, req.operator.user_id));
    } finally {
      inFlightSessions.delete(session.id);
    }
  });

  async function handleActionDecision(req, res, decision) {
    const session = ownedSession(req.params.id, req.operator.user_id);
    if (inFlightSessions.has(session.id)) fail(409, 'Another AI operation is already in progress for this conversation.');
    const action = db.prepare('SELECT * FROM ai_actions WHERE id=? AND session_id=?').get(req.params.actionId, session.id);
    if (!action) fail(404, 'Action not found.');
    const note = str(req.body.note ?? req.body.reason, 'note', { min: 0, max: 400, fallback: '' }).trim();

    inFlightSessions.add(session.id);
    try {
      resolveOneAction(action, decision, note, req.operator);
      await resumeIfBatchResolved(session, action.interaction_id, req.operator);
      res.json(sessionSnapshot(session.id, req.operator.user_id));
    } finally {
      inFlightSessions.delete(session.id);
    }
  }

  router.post('/ai/sessions/:id/actions/:actionId/approve', requireAiRole, (req, res) => handleActionDecision(req, res, 'approve'));
  router.post('/ai/sessions/:id/actions/:actionId/reject', requireAiRole, (req, res) => handleActionDecision(req, res, 'reject'));

  router.post('/ai/sessions/:id/actions/resolve-all', requireAiRole, async (req, res) => {
    const session = ownedSession(req.params.id, req.operator.user_id);
    if (inFlightSessions.has(session.id)) fail(409, 'Another AI operation is already in progress for this conversation.');
    const decision = req.body.decision;
    if (decision !== 'approve' && decision !== 'reject') fail(400, 'decision must be "approve" or "reject".');
    const note = str(req.body.note, 'note', { min: 0, max: 400, fallback: '' }).trim();
    const pending = db.prepare("SELECT * FROM ai_actions WHERE session_id=? AND status='pending' ORDER BY rowid").all(session.id);
    if (!pending.length) fail(409, 'There are no pending actions to resolve.');

    inFlightSessions.add(session.id);
    try {
      const interactionIds = new Set();
      for (const action of pending) {
        resolveOneAction(action, decision, note, req.operator);
        interactionIds.add(action.interaction_id);
      }
      for (const interactionId of interactionIds) {
        await resumeIfBatchResolved(session, interactionId, req.operator);
      }
      res.json(sessionSnapshot(session.id, req.operator.user_id));
    } finally {
      inFlightSessions.delete(session.id);
    }
  });
}
