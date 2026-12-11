import { DatabaseSync } from 'node:sqlite';
import { mkdirSync } from 'node:fs';
import { dirname } from 'node:path';

export function openDatabase(filename) {
  if (filename !== ':memory:') mkdirSync(dirname(filename), { recursive: true });
  const db = new DatabaseSync(filename);
  db.exec(`PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;
    CREATE TABLE IF NOT EXISTS users (id TEXT PRIMARY KEY, username TEXT UNIQUE NOT NULL, password_hash TEXT NOT NULL, created_at TEXT NOT NULL);
    CREATE TABLE IF NOT EXISTS sessions (token_hash TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES users(id), csrf_token TEXT NOT NULL, expires_at TEXT NOT NULL);
    CREATE TABLE IF NOT EXISTS endpoints (id TEXT PRIMARY KEY, device_id TEXT UNIQUE NOT NULL, hostname TEXT NOT NULL, display_name TEXT NOT NULL, token_hash TEXT UNIQUE NOT NULL, tags TEXT NOT NULL DEFAULT '[]', inventory TEXT NOT NULL DEFAULT '{}', boot_id TEXT, last_seen TEXT NOT NULL, created_at TEXT NOT NULL, revoked INTEGER NOT NULL DEFAULT 0);
    CREATE TABLE IF NOT EXISTS enrollment_tokens (id TEXT PRIMARY KEY, label TEXT NOT NULL, token_hash TEXT UNIQUE NOT NULL, max_uses INTEGER NOT NULL, uses INTEGER NOT NULL DEFAULT 0, expires_at TEXT NOT NULL, created_at TEXT NOT NULL);
    CREATE TABLE IF NOT EXISTS scripts (id TEXT PRIMARY KEY, name TEXT NOT NULL, description TEXT NOT NULL, body TEXT NOT NULL, updated_at TEXT NOT NULL);
    CREATE TABLE IF NOT EXISTS schedules (id TEXT PRIMARY KEY, name TEXT NOT NULL, script_id TEXT NOT NULL REFERENCES scripts(id), endpoint_ids TEXT NOT NULL, interval_minutes INTEGER NOT NULL, next_run_at TEXT NOT NULL, enabled INTEGER NOT NULL, created_at TEXT NOT NULL);
    CREATE TABLE IF NOT EXISTS schedule_occurrences (schedule_id TEXT NOT NULL, due_at TEXT NOT NULL, created_at TEXT NOT NULL, PRIMARY KEY(schedule_id,due_at));
    CREATE TABLE IF NOT EXISTS jobs (id TEXT PRIMARY KEY, endpoint_id TEXT NOT NULL REFERENCES endpoints(id), kind TEXT NOT NULL, payload TEXT NOT NULL, timeout_seconds INTEGER NOT NULL, status TEXT NOT NULL, created_at TEXT NOT NULL, dispatched_at TEXT, dispatch_hash TEXT, started_at TEXT, completed_at TEXT, exit_code INTEGER, summary TEXT, created_by TEXT NOT NULL, occurrence_key TEXT);
    CREATE INDEX IF NOT EXISTS jobs_queued ON jobs(endpoint_id,status,created_at);
    CREATE INDEX IF NOT EXISTS jobs_created ON jobs(created_at);
    CREATE UNIQUE INDEX IF NOT EXISTS jobs_occurrence ON jobs(endpoint_id,occurrence_key) WHERE occurrence_key IS NOT NULL;
    CREATE TABLE IF NOT EXISTS output_chunks (job_id TEXT NOT NULL REFERENCES jobs(id), sequence INTEGER NOT NULL, stream TEXT NOT NULL, text TEXT NOT NULL, created_at TEXT NOT NULL, PRIMARY KEY(job_id,sequence));
    CREATE TABLE IF NOT EXISTS job_requests (idempotency_key TEXT PRIMARY KEY, request_hash TEXT NOT NULL, job_ids TEXT NOT NULL, created_at TEXT NOT NULL);
    CREATE TABLE IF NOT EXISTS audit (id TEXT PRIMARY KEY, actor TEXT NOT NULL, action TEXT NOT NULL, target TEXT, details TEXT NOT NULL, created_at TEXT NOT NULL);
    CREATE INDEX IF NOT EXISTS audit_created ON audit(created_at);
  `);
  // Additive v2 migration preserves existing accounts, sessions and consumed jobs.
  const userColumns = new Set(db.prepare('PRAGMA table_info(users)').all().map(column => column.name));
  transaction(db, () => {
    if (!userColumns.has('email')) db.exec("ALTER TABLE users ADD COLUMN email TEXT NOT NULL DEFAULT ''");
    if (!userColumns.has('role')) db.exec("ALTER TABLE users ADD COLUMN role TEXT NOT NULL DEFAULT 'admin'");
    if (!userColumns.has('disabled')) db.exec('ALTER TABLE users ADD COLUMN disabled INTEGER NOT NULL DEFAULT 0');
    db.exec('CREATE UNIQUE INDEX IF NOT EXISTS users_username_nocase ON users(lower(username)); PRAGMA user_version=2;');
  });
  // Additive v3: tokenless "request to join" enrollment. Only the hash of each device's
  // join secret is stored; an agent credential is issued only after operator approval.
  db.exec(`CREATE TABLE IF NOT EXISTS join_requests (id TEXT PRIMARY KEY, device_id TEXT UNIQUE NOT NULL, secret_hash TEXT NOT NULL,
      hostname TEXT NOT NULL, details TEXT NOT NULL DEFAULT '{}', remote_ip TEXT, status TEXT NOT NULL, endpoint_id TEXT,
      created_at TEXT NOT NULL, last_poll_at TEXT NOT NULL, decided_by TEXT, decided_at TEXT);
    CREATE INDEX IF NOT EXISTS join_requests_status ON join_requests(status, created_at);
    PRAGMA user_version=3;`);
  // Additive v4: remote file explorer downloads. Bytes live on disk next to the database (never in
  // the web root); these rows track progress, integrity and expiry so disk use stays bounded.
  db.exec(`CREATE TABLE IF NOT EXISTS file_transfers (job_id TEXT PRIMARY KEY REFERENCES jobs(id), endpoint_id TEXT NOT NULL,
      path TEXT NOT NULL, name TEXT, status TEXT NOT NULL, size_bytes INTEGER, sha256 TEXT, received_bytes INTEGER NOT NULL DEFAULT 0,
      next_sequence INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, completed_at TEXT);
    CREATE INDEX IF NOT EXISTS file_transfers_status ON file_transfers(status, created_at);
    CREATE TABLE IF NOT EXISTS file_transfer_chunks (job_id TEXT NOT NULL REFERENCES file_transfers(job_id), sequence INTEGER NOT NULL,
      byte_offset INTEGER NOT NULL, length INTEGER NOT NULL, sha256 TEXT NOT NULL, PRIMARY KEY(job_id, sequence));
    PRAGMA user_version=4;`);
  // v5: every enrolled endpoint belongs to one organizational group.
  transaction(db, () => {
    db.exec(`CREATE TABLE IF NOT EXISTS endpoint_groups (id TEXT PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE UNIQUE, description TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL);
      INSERT OR IGNORE INTO endpoint_groups(id,name,created_at) VALUES ('new-endpoints','New endpoints',strftime('%Y-%m-%dT%H:%M:%fZ','now'));`);
    if (!db.prepare('PRAGMA table_info(endpoints)').all().some(column => column.name === 'group_id'))
      db.exec("ALTER TABLE endpoints ADD COLUMN group_id TEXT NOT NULL DEFAULT 'new-endpoints'");
    db.exec('CREATE INDEX IF NOT EXISTS endpoints_group ON endpoints(group_id); PRAGMA user_version=5;');
    db.exec('CREATE TABLE IF NOT EXISTS job_runs (id TEXT PRIMARY KEY,name TEXT NOT NULL,endpoint_ids TEXT NOT NULL,created_at TEXT NOT NULL);');
    if (!db.prepare('PRAGMA table_info(jobs)').all().some(column => column.name === 'run_id')) db.exec('ALTER TABLE jobs ADD COLUMN run_id TEXT');
    db.exec('CREATE INDEX IF NOT EXISTS jobs_run ON jobs(run_id);');
  });
  // v6: attended remote support. Credentials/tickets are hashes; no screen or input data is stored.
  db.exec(`CREATE TABLE IF NOT EXISTS support_sessions (id TEXT PRIMARY KEY, endpoint_id TEXT NOT NULL REFERENCES endpoints(id),
      operator_id TEXT NOT NULL REFERENCES users(id), operator_session_hash TEXT NOT NULL, operator_name TEXT NOT NULL,
      status TEXT NOT NULL, requested_control INTEGER NOT NULL, control_approved INTEGER NOT NULL DEFAULT 0,
      created_at TEXT NOT NULL, expires_at TEXT NOT NULL, ended_at TEXT, end_reason TEXT,
      job_id TEXT REFERENCES jobs(id), credential_hash TEXT, device_connected INTEGER NOT NULL DEFAULT 0,
      consent_user TEXT, idempotency_key TEXT NOT NULL, request_hash TEXT NOT NULL, UNIQUE(operator_id,idempotency_key));
    CREATE UNIQUE INDEX IF NOT EXISTS support_endpoint_active ON support_sessions(endpoint_id)
      WHERE status IN ('requested','awaiting_consent','active');
    CREATE TABLE IF NOT EXISTS support_tickets (token_hash TEXT PRIMARY KEY, support_id TEXT NOT NULL REFERENCES support_sessions(id),
      operator_session_hash TEXT NOT NULL, expires_at TEXT NOT NULL);
    PRAGMA user_version=6;`);
  // v7: administrator support notification policy is durable and snapshotted per session.
  transaction(db, () => {
    db.exec(`CREATE TABLE IF NOT EXISTS support_settings (id INTEGER PRIMARY KEY CHECK(id=1),
      approval_required INTEGER NOT NULL DEFAULT 1 CHECK(approval_required IN (0,1)),
      approval_seconds INTEGER NOT NULL DEFAULT 15 CHECK(approval_seconds BETWEEN 1 AND 300));
      INSERT OR IGNORE INTO support_settings(id) VALUES (1);`);
    const supportColumns = new Set(db.prepare('PRAGMA table_info(support_sessions)').all().map(column => column.name));
    if (!supportColumns.has('approval_required')) db.exec('ALTER TABLE support_sessions ADD COLUMN approval_required INTEGER NOT NULL DEFAULT 1');
    if (!supportColumns.has('approval_seconds')) db.exec('ALTER TABLE support_sessions ADD COLUMN approval_seconds INTEGER NOT NULL DEFAULT 15');
    db.exec('PRAGMA user_version=7;');
  });
  // v8: persistent PowerShell terminal sessions. Session/process lifetime is
  // separate from immutable per-command jobs; authorization is consumed once.
  transaction(db, () => {
    db.exec(`CREATE TABLE IF NOT EXISTS terminal_sessions (
        id TEXT PRIMARY KEY, endpoint_id TEXT NOT NULL REFERENCES endpoints(id),
        operator_id TEXT NOT NULL REFERENCES users(id), operator_session_hash TEXT NOT NULL,
        operator_name TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('open','closed')),
        instance_id TEXT, working_directory TEXT, created_at TEXT NOT NULL, expires_at TEXT NOT NULL,
        closed_at TEXT, close_reason TEXT, idempotency_key TEXT NOT NULL, request_hash TEXT NOT NULL,
        UNIQUE(operator_session_hash,idempotency_key));
      CREATE INDEX IF NOT EXISTS terminal_endpoint_status ON terminal_sessions(endpoint_id,status);
      CREATE TABLE IF NOT EXISTS terminal_commands (
        terminal_id TEXT NOT NULL REFERENCES terminal_sessions(id), job_id TEXT PRIMARY KEY REFERENCES jobs(id),
        idempotency_key TEXT NOT NULL, request_hash TEXT NOT NULL, authorized_at TEXT,
        UNIQUE(terminal_id,idempotency_key));`);
    const settingColumns = new Set(db.prepare('PRAGMA table_info(support_settings)').all().map(column => column.name));
    const supportColumns = new Set(db.prepare('PRAGMA table_info(support_sessions)').all().map(column => column.name));
    if (!settingColumns.has('show_session_details')) db.exec('ALTER TABLE support_settings ADD COLUMN show_session_details INTEGER NOT NULL DEFAULT 1');
    if (!supportColumns.has('show_session_details')) db.exec('ALTER TABLE support_sessions ADD COLUMN show_session_details INTEGER NOT NULL DEFAULT 1');
    db.exec('PRAGMA user_version=8;');
  });
  // v9: structured agent updater evidence is separate from inventory and jobs.
  // Only bounded safe reports are stored; history retention never touches output.
  transaction(db, () => {
    db.exec(`CREATE TABLE IF NOT EXISTS endpoint_update_status (
        endpoint_id TEXT PRIMARY KEY REFERENCES endpoints(id), report_json TEXT NOT NULL,
        transition_hash TEXT NOT NULL, received_at TEXT NOT NULL);
      CREATE TABLE IF NOT EXISTS endpoint_update_history (
        id INTEGER PRIMARY KEY AUTOINCREMENT, endpoint_id TEXT NOT NULL REFERENCES endpoints(id),
        report_json TEXT NOT NULL, transition_hash TEXT NOT NULL, received_at TEXT NOT NULL);
      CREATE INDEX IF NOT EXISTS endpoint_update_history_endpoint ON endpoint_update_history(endpoint_id,id DESC);
      PRAGMA user_version=9;`);
  });
  // v10: per-group automatic agent updates (default on). Restore-protected computers can be
  // placed in a group with updates off so they don't download a package on every boot.
  transaction(db, () => {
    const groupColumns = new Set(db.prepare('PRAGMA table_info(endpoint_groups)').all().map(column => column.name));
    if (!groupColumns.has('auto_update')) db.exec('ALTER TABLE endpoint_groups ADD COLUMN auto_update INTEGER NOT NULL DEFAULT 1');
    db.exec('PRAGMA user_version=10;');
  });
  // v11: files uploaded from the console to send to endpoints. Bytes live on disk under
  // <files>/uploads keyed by UUID (never by the uploaded name); rows bound size, owner and expiry.
  // file_upload_jobs links an upload to the jobs that deliver it so it can be freed once they finish.
  transaction(db, () => {
    db.exec(`CREATE TABLE IF NOT EXISTS file_uploads (id TEXT PRIMARY KEY, user_id TEXT NOT NULL, created_by TEXT NOT NULL,
        name TEXT NOT NULL, size_bytes INTEGER NOT NULL, received_bytes INTEGER NOT NULL DEFAULT 0, next_sequence INTEGER NOT NULL DEFAULT 0,
        sha256 TEXT, status TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, completed_at TEXT);
      CREATE INDEX IF NOT EXISTS file_uploads_status ON file_uploads(status, created_at);
      CREATE TABLE IF NOT EXISTS file_upload_chunks (upload_id TEXT NOT NULL REFERENCES file_uploads(id), sequence INTEGER NOT NULL,
        length INTEGER NOT NULL, sha256 TEXT NOT NULL, PRIMARY KEY(upload_id, sequence));
      CREATE TABLE IF NOT EXISTS file_upload_jobs (upload_id TEXT NOT NULL REFERENCES file_uploads(id), job_id TEXT NOT NULL REFERENCES jobs(id),
        PRIMARY KEY(upload_id, job_id));
      PRAGMA user_version=11;`);
  });
  // v12: network scanner. Saved target lists / port lists / reachability tests, and scans that link
  // to ordinary at-most-once powershell jobs (one per source computer). Results stay in job output.
  transaction(db, () => {
    db.exec(`CREATE TABLE IF NOT EXISTS netscan_presets (id TEXT PRIMARY KEY, kind TEXT NOT NULL CHECK(kind IN ('targets','ports','test')),
        name TEXT NOT NULL, description TEXT NOT NULL DEFAULT '', data TEXT NOT NULL, created_by TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
      CREATE UNIQUE INDEX IF NOT EXISTS netscan_presets_name ON netscan_presets(kind, lower(name));
      CREATE TABLE IF NOT EXISTS netscans (id TEXT PRIMARY KEY, name TEXT NOT NULL, test_id TEXT, config TEXT NOT NULL,
        endpoint_ids TEXT NOT NULL, run_id TEXT, created_by TEXT NOT NULL, created_at TEXT NOT NULL);
      CREATE INDEX IF NOT EXISTS netscans_created ON netscans(created_at);
      CREATE TABLE IF NOT EXISTS netscan_jobs (job_id TEXT PRIMARY KEY REFERENCES jobs(id), scan_id TEXT NOT NULL REFERENCES netscans(id), endpoint_id TEXT NOT NULL);
      CREATE INDEX IF NOT EXISTS netscan_jobs_scan ON netscan_jobs(scan_id);
      PRAGMA user_version=12;`);
  });
  // v13: bounded WatchGuard traffic history, independent of endpoint job output.
  transaction(db, () => {
    db.exec(`CREATE TABLE IF NOT EXISTS firewall_sources (
        address TEXT PRIMARY KEY, name TEXT NOT NULL, enabled INTEGER NOT NULL, last_received_at TEXT);
      CREATE TABLE IF NOT EXISTS firewall_events (
        id INTEGER PRIMARY KEY AUTOINCREMENT, sender TEXT NOT NULL REFERENCES firewall_sources(address),
        received_at TEXT NOT NULL, action TEXT, src_ip TEXT, dst_ip TEXT, protocol TEXT,
        src_port INTEGER, dst_port INTEGER, policy TEXT, raw TEXT NOT NULL);
      CREATE INDEX IF NOT EXISTS firewall_events_received ON firewall_events(received_at);
      CREATE INDEX IF NOT EXISTS firewall_events_sender ON firewall_events(sender,id DESC);
      PRAGMA user_version=13;`);
  });
  transaction(db, () => {
    const columns = db.prepare('PRAGMA table_info(firewall_sources)').all();
    if (!columns.some(column => column.name === 'relay_key_hash'))
      db.exec('ALTER TABLE firewall_sources ADD COLUMN relay_key_hash TEXT');
    const eventColumns = db.prepare('PRAGMA table_info(firewall_events)').all();
    if (!eventColumns.some(column => column.name === 'relay_id'))
      db.exec('ALTER TABLE firewall_events ADD COLUMN relay_id TEXT');
    db.exec(`CREATE UNIQUE INDEX IF NOT EXISTS firewall_events_relay ON firewall_events(sender,relay_id) WHERE relay_id IS NOT NULL;
      PRAGMA user_version=14;`);
  });
  transaction(db, () => {
    const eventColumns = new Set(db.prepare('PRAGMA table_info(firewall_events)').all().map(column => column.name));
    for (const [column, definition] of [
      ['application', 'TEXT'], ['host', 'TEXT'], ['sent_bytes', 'INTEGER'], ['received_bytes', 'INTEGER'],
      ['message_id', 'TEXT'], ['parse_version', 'INTEGER NOT NULL DEFAULT 0']
    ]) {
      if (!eventColumns.has(column)) db.exec('ALTER TABLE firewall_events ADD COLUMN ' + column + ' ' + definition);
    }
    db.exec(`CREATE INDEX IF NOT EXISTS firewall_events_reparse ON firewall_events(id) WHERE parse_version=0;
      CREATE TABLE IF NOT EXISTS firewall_alert_rules (
        id TEXT PRIMARY KEY, name TEXT NOT NULL, enabled INTEGER NOT NULL,
        kind TEXT NOT NULL, window_minutes INTEGER NOT NULL, threshold INTEGER NOT NULL, cooldown_minutes INTEGER NOT NULL,
        filters TEXT NOT NULL, updated_at TEXT NOT NULL, last_notified_at TEXT
      );
      CREATE TABLE IF NOT EXISTS firewall_alerts (
        id INTEGER PRIMARY KEY AUTOINCREMENT, rule_id TEXT NOT NULL, rule_name TEXT NOT NULL, kind TEXT NOT NULL,
        fired_at TEXT NOT NULL, observed INTEGER NOT NULL, window_minutes INTEGER NOT NULL,
        threshold INTEGER NOT NULL, filters TEXT NOT NULL, acknowledged_at TEXT, acknowledged_by TEXT
      );
      CREATE INDEX IF NOT EXISTS firewall_alerts_fired ON firewall_alerts(fired_at);
      PRAGMA user_version=15;`);
  });
  // v16: Gemini AI Operations Assistant — per-operator chat sessions, timeline messages,
  // and durable human-in-the-loop approval records for endpoint control actions.
  transaction(db, () => {
    db.exec(`CREATE TABLE IF NOT EXISTS ai_sessions (
        id TEXT PRIMARY KEY,
        user_id TEXT NOT NULL REFERENCES users(id),
        operator_name TEXT NOT NULL,
        title TEXT NOT NULL,
        model TEXT NOT NULL,
        auto_approve_diagnostics INTEGER NOT NULL DEFAULT 0 CHECK(auto_approve_diagnostics IN (0,1)),
        previous_interaction_id TEXT,
        created_at TEXT NOT NULL,
        updated_at TEXT NOT NULL
      );
      CREATE INDEX IF NOT EXISTS ai_sessions_user ON ai_sessions(user_id, updated_at DESC);
      CREATE TABLE IF NOT EXISTS ai_messages (
        id TEXT PRIMARY KEY,
        session_id TEXT NOT NULL REFERENCES ai_sessions(id) ON DELETE CASCADE,
        role TEXT NOT NULL CHECK(role IN ('user','assistant','tool','system')),
        content TEXT NOT NULL,
        meta TEXT NOT NULL DEFAULT '{}',
        created_at TEXT NOT NULL
      );
      CREATE INDEX IF NOT EXISTS ai_messages_session ON ai_messages(session_id, created_at, id);
      CREATE TABLE IF NOT EXISTS ai_actions (
        id TEXT PRIMARY KEY,
        session_id TEXT NOT NULL REFERENCES ai_sessions(id) ON DELETE CASCADE,
        interaction_id TEXT NOT NULL,
        call_id TEXT NOT NULL,
        tool_name TEXT NOT NULL,
        arguments TEXT NOT NULL,
        summary TEXT NOT NULL,
        risk_level TEXT NOT NULL CHECK(risk_level IN ('low','medium','high')),
        target_endpoint_ids TEXT NOT NULL DEFAULT '[]',
        status TEXT NOT NULL CHECK(status IN ('pending','executed','rejected','failed')),
        decision_by TEXT,
        decision_note TEXT,
        result TEXT,
        created_at TEXT NOT NULL,
        resolved_at TEXT,
        UNIQUE(session_id, interaction_id, call_id)
      );
      CREATE INDEX IF NOT EXISTS ai_actions_session ON ai_actions(session_id, created_at, id);
      CREATE INDEX IF NOT EXISTS ai_actions_batch ON ai_actions(session_id, interaction_id, status);
      PRAGMA user_version=16;`);
  });
  // v17: admin-managed Gemini API settings persisted encrypted at rest so operators
  // do not need SSH/host file access to configure or rotate the API key.
  transaction(db, () => {
    db.exec(`CREATE TABLE IF NOT EXISTS ai_settings (
        id INTEGER PRIMARY KEY CHECK(id=1),
        api_key_enc TEXT,
        api_key_hint TEXT,
        default_model TEXT,
        updated_at TEXT,
        updated_by TEXT
      );
      INSERT OR IGNORE INTO ai_settings(id) VALUES (1);
      PRAGMA user_version=17;`);
  });
  return db;
}

// Synchronous SQLite operations run on one Node thread. BEGIN IMMEDIATE also serializes
// claims against another server process using the same DB. Never hold this across await.
export function transaction(db, fn) {
  db.exec('BEGIN IMMEDIATE');
  try { const result = fn(); db.exec('COMMIT'); return result; }
  catch (error) { db.exec('ROLLBACK'); throw error; }
}
