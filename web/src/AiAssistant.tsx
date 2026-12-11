import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  AlertTriangle,
  Bot,
  Check,
  CheckCircle2,
  ExternalLink,
  Loader2,
  Monitor,
  Plus,
  Send,
  ShieldAlert,
  ShieldCheck,
  Sparkles,
  Trash2,
  Wrench,
  X,
  XCircle,
} from 'lucide-react';
import type { Endpoint, Job, RequestFn } from './types';
import { endpointDisplayName, formatRelativeTime } from './uiUtils';
import { EndpointPicker } from './EndpointPicker';
import { Modal } from './components/Modal';
import {
  STARTER_PROMPTS,
  actionCodePreview,
  actionStatusLabel,
  extractActionJobs,
  parseMessageBlocks,
  riskLabel,
  toolLabel,
  type AiAction,
  type AiSessionDetail,
  type AiSessionSummary,
  type AiStatus,
} from './aiModel';
import './AiAssistant.css';

export function AiAssistant({
  endpoints,
  request,
  isAdmin,
  initialFocusIds,
  onClearInitialFocus,
  onOpenJob,
  onOpenSettings,
  onRefreshFleet,
  onNotify,
}: {
  endpoints: Endpoint[];
  request: RequestFn;
  isAdmin: boolean;
  initialFocusIds?: string[];
  onClearInitialFocus?: () => void;
  onOpenJob: (job: Job) => void;
  onOpenSettings: () => void;
  onRefreshFleet: () => Promise<void>;
  onNotify: (msg: string) => void;
}) {
  const [status, setStatus] = useState<AiStatus | null>(null);
  const [sessions, setSessions] = useState<AiSessionSummary[]>([]);
  const [activeId, setActiveId] = useState<string | null>(null);
  const [detail, setDetail] = useState<AiSessionDetail | null>(null);
  const [loading, setLoading] = useState(true);
  const [sending, setSending] = useState(false);
  const [resolvingId, setResolvingId] = useState<string | null>(null);
  const [error, setError] = useState('');
  const [draft, setDraft] = useState('');
  const [focusIds, setFocusIds] = useState<string[]>(initialFocusIds || []);
  const [pickerOpen, setPickerOpen] = useState(false);
  const [actionNotes, setActionNotes] = useState<Record<string, string>>({});
  const timelineRef = useRef<HTMLDivElement>(null);

  const activeEndpoints = useMemo(() => endpoints.filter((e) => !e.revoked), [endpoints]);

  useEffect(() => {
    if (initialFocusIds && initialFocusIds.length > 0) {
      setFocusIds(initialFocusIds);
      onClearInitialFocus?.();
    }
  }, [initialFocusIds, onClearInitialFocus]);

  const loadSession = useCallback(
    async (id: string) => {
      const data = await request<AiSessionDetail>(`/ai/sessions/${id}`);
      setDetail(data);
      setActiveId(id);
    },
    [request],
  );

  const loadWorkspace = useCallback(
    async (preferredId?: string | null) => {
      setLoading(true);
      setError('');
      try {
        const [st, list] = await Promise.all([
          request<AiStatus>('/ai/status'),
          request<{ sessions: AiSessionSummary[] }>('/ai/sessions'),
        ]);
        setStatus(st);
        setSessions(list.sessions);
        const targetId = preferredId ?? activeId ?? list.sessions[0]?.id ?? null;
        if (targetId && list.sessions.some((s) => s.id === targetId)) {
          await loadSession(targetId);
        } else {
          setActiveId(null);
          setDetail(null);
        }
      } catch (err) {
        setError((err as Error).message);
      } finally {
        setLoading(false);
      }
    },
    [activeId, loadSession, request],
  );

  useEffect(() => {
    void loadWorkspace();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    const el = timelineRef.current;
    if (el) el.scrollTop = el.scrollHeight;
  }, [detail?.messages.length, detail?.pendingActions.length, sending]);

  const syncSessionInList = (updated: AiSessionSummary) => {
    setSessions((prev) => {
      const rest = prev.filter((s) => s.id !== updated.id);
      return [updated, ...rest];
    });
  };

  const createSession = async (opts?: { model?: string; autoApproveDiagnostics?: boolean }) => {
    setError('');
    const created = await request<AiSessionDetail>('/ai/sessions', 'POST', opts || {});
    setDetail(created);
    setActiveId(created.session.id);
    syncSessionInList(created.session);
    return created;
  };

  const deleteSession = async (id: string) => {
    setError('');
    try {
      await request(`/ai/sessions/${id}`, 'DELETE');
      const remaining = sessions.filter((s) => s.id !== id);
      setSessions(remaining);
      if (activeId === id) {
        if (remaining[0]) await loadSession(remaining[0].id);
        else {
          setActiveId(null);
          setDetail(null);
        }
      }
      onNotify('Conversation deleted.');
    } catch (err) {
      setError((err as Error).message);
    }
  };

  const updateSessionSetting = async (patch: { model?: string; autoApproveDiagnostics?: boolean }) => {
    if (!detail) return;
    setError('');
    try {
      const updated = await request<AiSessionDetail>(`/ai/sessions/${detail.session.id}`, 'PATCH', patch);
      setDetail(updated);
      syncSessionInList(updated.session);
    } catch (err) {
      setError((err as Error).message);
    }
  };

  const sendPrompt = async (textOverride?: string) => {
    const message = (textOverride ?? draft).trim();
    if (!message || sending) return;
    setSending(true);
    setError('');
    try {
      let currentId = activeId;
      if (!currentId) {
        const created = await createSession();
        currentId = created.session.id;
      }
      if (!textOverride) setDraft('');
      const updated = await request<AiSessionDetail>(`/ai/sessions/${currentId}/messages`, 'POST', {
        message,
        ...(focusIds.length ? { endpointIds: focusIds } : {}),
      });
      setDetail(updated);
      syncSessionInList(updated.session);
      if (updated.actions.some((a) => a.status === 'executed')) {
        void onRefreshFleet();
      }
    } catch (err) {
      setError((err as Error).message);
    } finally {
      setSending(false);
    }
  };

  const decideAction = async (actionId: string, decision: 'approve' | 'reject') => {
    if (!detail || resolvingId) return;
    setResolvingId(actionId);
    setError('');
    try {
      const note = (actionNotes[actionId] || '').trim();
      const updated = await request<AiSessionDetail>(
        `/ai/sessions/${detail.session.id}/actions/${actionId}/${decision}`,
        'POST',
        note ? { note } : {},
      );
      setDetail(updated);
      syncSessionInList(updated.session);
      setActionNotes((prev) => {
        const next = { ...prev };
        delete next[actionId];
        return next;
      });
      if (decision === 'approve') {
        onNotify('Endpoint action approved and queued.');
        void onRefreshFleet();
      } else {
        onNotify('Proposed action declined.');
      }
    } catch (err) {
      setError((err as Error).message);
    } finally {
      setResolvingId(null);
    }
  };

  const resolveAll = async (decision: 'approve' | 'reject') => {
    if (!detail || resolvingId) return;
    setResolvingId('all');
    setError('');
    try {
      const updated = await request<AiSessionDetail>(
        `/ai/sessions/${detail.session.id}/actions/resolve-all`,
        'POST',
        { decision },
      );
      setDetail(updated);
      syncSessionInList(updated.session);
      if (decision === 'approve') {
        onNotify('All pending actions approved and queued.');
        void onRefreshFleet();
      } else {
        onNotify('All pending actions declined.');
      }
    } catch (err) {
      setError((err as Error).message);
    } finally {
      setResolvingId(null);
    }
  };

  const openJobById = async (jobId: string) => {
    try {
      const job = await request<Job>(`/jobs/${jobId}`);
      onOpenJob(job);
    } catch (err) {
      setError((err as Error).message);
    }
  };

  const pendingActions = detail?.pendingActions || [];
  const resolvedActions = useMemo(
    () => (detail?.actions || []).filter((a) => a.status !== 'pending' && a.decisionBy !== 'system'),
    [detail?.actions],
  );
  const focusedEndpoints = useMemo(
    () => activeEndpoints.filter((e) => focusIds.includes(e.id)),
    [activeEndpoints, focusIds],
  );

  const renderActionCard = (action: AiAction) => {
    const code = actionCodePreview(action);
    const jobs = extractActionJobs(action);
    const isPending = action.status === 'pending';
    const isBusy = resolvingId === action.id || resolvingId === 'all';
    const errorText =
      action.result && typeof action.result.error === 'string' ? action.result.error : '';

    return (
      <div className={`ai-action-card ${action.status}`} key={action.id}>
        <div className="ai-action-top">
          <div className="ai-action-badges">
            <span className="ai-badge">
              <Wrench size={12} /> {toolLabel(action.toolName)}
            </span>
            <span className={`ai-badge risk-${action.riskLevel}`}>{riskLabel(action.riskLevel)}</span>
            <span className={`ai-badge status-${action.status}`}>{actionStatusLabel(action.status)}</span>
          </div>
          <span className="muted" style={{ fontSize: 'var(--text-xs)' }}>
            {action.resolvedAt
              ? `${action.decisionBy || 'operator'} · ${formatRelativeTime(action.resolvedAt)}`
              : formatRelativeTime(action.createdAt)}
          </span>
        </div>

        <p className="ai-action-summary">{action.summary}</p>

        {action.targetEndpoints.length > 0 && (
          <div className="ai-target-chips">
            {action.targetEndpoints.map((ep) => (
              <span className="ai-target-chip" key={ep.id}>
                <span className={`ai-dot ${ep.online ? 'online' : ''}`} />
                {ep.displayName || ep.hostname}
              </span>
            ))}
          </div>
        )}

        {code && (
          <div className="ai-msg-code">
            <div className="ai-msg-code-head">
              <span>{code.label}</span>
            </div>
            <pre>{code.text}</pre>
          </div>
        )}

        {errorText && (
          <div className="form-error" role="alert">
            {errorText}
          </div>
        )}

        {jobs.length > 0 && (
          <div className="ai-job-links">
            {jobs.map((job) => (
              <button
                key={job.id}
                type="button"
                className="button small secondary"
                onClick={() => void openJobById(job.id)}
              >
                <ExternalLink size={13} />
                {job.endpointName || job.kind} ({job.status})
              </button>
            ))}
          </div>
        )}

        {isPending && (
          <div className="ai-action-controls">
            <input
              className="ai-action-note"
              type="text"
              placeholder="Optional note or decline reason…"
              value={actionNotes[action.id] || ''}
              onChange={(e) =>
                setActionNotes((prev) => ({ ...prev, [action.id]: e.target.value }))
              }
              disabled={isBusy}
            />
            <button
              type="button"
              className="button small secondary"
              disabled={isBusy}
              onClick={() => void decideAction(action.id, 'reject')}
            >
              <X size={14} /> Decline
            </button>
            <button
              type="button"
              className={`button small ${action.riskLevel === 'high' ? 'danger' : 'primary'}`}
              disabled={isBusy}
              onClick={() => void decideAction(action.id, 'approve')}
            >
              {isBusy ? <Loader2 size={14} className="spin" /> : <Check size={14} />}
              Approve &amp; Execute
            </button>
          </div>
        )}
      </div>
    );
  };

  if (loading) {
    return (
      <div className="panel" style={{ display: 'flex', alignItems: 'center', gap: 10, padding: 24 }}>
        <Loader2 size={18} className="spin" />
        <span>Loading AI Operations Assistant…</span>
      </div>
    );
  }

  return (
    <div className="ai-workspace">
      <aside className="ai-sessions-pane" aria-label="AI conversations">
        <div className="ai-sessions-head">
          <h2>Conversations</h2>
          <button
            type="button"
            className="button small primary"
            onClick={() => void createSession()}
            disabled={sending}
          >
            <Plus size={14} /> New
          </button>
        </div>
        <div className="ai-session-list">
          {sessions.length === 0 ? (
            <div style={{ padding: '16px 10px', fontSize: 'var(--text-xs)', color: 'var(--muted)' }}>
              No conversations yet. Start a new chat or pick a starter prompt to inspect and control endpoints.
            </div>
          ) : (
            sessions.map((s) => (
              <div
                key={s.id}
                className={`ai-session-item ${activeId === s.id ? 'active' : ''}`}
              >
                <button
                  type="button"
                  className="ai-session-select"
                  onClick={() => void loadSession(s.id)}
                >
                  <span className="ai-session-title">{s.title}</span>
                  <span className="ai-session-meta">
                    <span>{formatRelativeTime(s.updatedAt)}</span>
                    {s.pendingActionCount > 0 && (
                      <span className="ai-pending-dot">{s.pendingActionCount} pending</span>
                    )}
                  </span>
                </button>
                <button
                  type="button"
                  className="icon-button ai-session-delete"
                  aria-label={`Delete ${s.title}`}
                  title="Delete conversation"
                  onClick={() => void deleteSession(s.id)}
                >
                  <Trash2 size={14} />
                </button>
              </div>
            ))
          )}
        </div>
      </aside>

      <section className="ai-chat-pane" aria-label="AI Assistant workspace">
        <div className="ai-toolbar">
          <div className="ai-toolbar-left">
            <span className="ai-badge" title="Powered by Gemini Interactions API">
              <Sparkles size={12} /> Gemini API
            </span>
            {status && (
              <label className="ai-model-select">
                <span>Model</span>
                <select
                  value={detail?.session.model || status.defaultModel}
                  disabled={!detail || sending}
                  onChange={(e) => void updateSessionSetting({ model: e.target.value })}
                >
                  {status.allowedModels.map((m) => (
                    <option key={m.id} value={m.id}>
                      {m.label}
                    </option>
                  ))}
                </select>
              </label>
            )}
          </div>
          <div className="ai-toolbar-right">
            <label
              className="ai-toggle"
              title="Automatically execute read-only endpoint jobs (inventory refresh, storage scan, directory listing) without pausing for approval. PowerShell, reboots, file edits, and updates always require approval."
            >
              <input
                type="checkbox"
                checked={Boolean(detail?.session.autoApproveDiagnostics)}
                disabled={!detail || sending}
                onChange={(e) =>
                  void updateSessionSetting({ autoApproveDiagnostics: e.target.checked })
                }
              />
              <span>Auto-run read-only diagnostics</span>
            </label>
          </div>
        </div>

        {status && !status.configured && (
          <div className="ai-config-banner" role="status">
            <AlertTriangle size={18} />
            <div style={{ flex: 1 }}>
              <strong>Gemini API key not configured.</strong>{' '}
              {isAdmin
                ? 'Add your Gemini API key in Settings → Gemini AI Operations to enable live AI endpoint control (no server file edits required).'
                : 'Ask an administrator to add a Gemini API key in Settings → Gemini AI Operations.'}
            </div>
            {isAdmin && (
              <button
                type="button"
                className="button small primary"
                onClick={onOpenSettings}
              >
                Open Settings
              </button>
            )}
          </div>
        )}

        {error && (
          <div className="error-banner" role="alert" style={{ margin: '12px 16px 0' }}>
            <XCircle size={16} />
            <span>{error}</span>
            <button
              type="button"
              className="icon-button"
              aria-label="Dismiss error"
              onClick={() => setError('')}
            >
              <X size={14} />
            </button>
          </div>
        )}

        <div className="ai-timeline" ref={timelineRef}>
          {!detail || detail.messages.length === 0 ? (
            <div className="ai-empty">
              <div className="ai-empty-icon">
                <Bot size={22} />
              </div>
              <h3>AI Endpoint Operations</h3>
              <p>
                Ask Gemini to inspect fleet inventory, read job output, write PowerShell diagnostics,
                or control Windows endpoints. Read-only lookups run automatically; endpoint commands
                always pause for your explicit at-most-once approval.
              </p>
              <div className="ai-starter-grid">
                {STARTER_PROMPTS.map((item) => (
                  <button
                    key={item.title}
                    type="button"
                    className="ai-starter-card"
                    disabled={!status?.configured || sending}
                    onClick={() => void sendPrompt(item.prompt)}
                  >
                    <strong>{item.title}</strong>
                    <span>{item.prompt}</span>
                  </button>
                ))}
              </div>
            </div>
          ) : (
            <>
              {detail.messages.map((msg) => {
                if (msg.role === 'tool') {
                  const isErr = Boolean(msg.meta?.isError) || msg.meta?.status === 'failed';
                  return (
                    <div key={msg.id} className={`ai-tool-pill ${isErr ? 'error' : ''}`}>
                      <Wrench size={12} />
                      <span>{msg.content}</span>
                    </div>
                  );
                }
                const blocks = parseMessageBlocks(msg.content);
                return (
                  <div key={msg.id} className={`ai-msg ${msg.role}`}>
                    <div className="ai-msg-bubble">
                      {msg.role === 'user' ? (
                        msg.content
                      ) : (
                        blocks.map((block, i) =>
                          block.kind === 'code' ? (
                            <div className="ai-msg-code" key={i}>
                              <div className="ai-msg-code-head">
                                <span>{block.lang}</span>
                              </div>
                              <pre>{block.text}</pre>
                            </div>
                          ) : (
                            <p className="ai-msg-text" key={i}>
                              {block.text}
                            </p>
                          ),
                        )
                      )}
                    </div>
                  </div>
                );
              })}

              {resolvedActions.length > 0 && (
                <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
                  {resolvedActions.map(renderActionCard)}
                </div>
              )}

              {sending && (
                <div className="ai-tool-pill">
                  <Loader2 size={13} className="spin" />
                  <span>Gemini is inspecting fleet state…</span>
                </div>
              )}
            </>
          )}
        </div>

        {pendingActions.length > 0 && (
          <div className="ai-actions-section" role="region" aria-label="Pending endpoint approvals">
            <div className="ai-actions-head">
              <h3>
                <ShieldAlert size={16} color="var(--warn)" />
                {pendingActions.length} endpoint action{pendingActions.length === 1 ? '' : 's'}{' '}
                awaiting your approval
              </h3>
              {pendingActions.length > 1 && (
                <div style={{ display: 'flex', gap: 8 }}>
                  <button
                    type="button"
                    className="button small secondary"
                    disabled={Boolean(resolvingId)}
                    onClick={() => void resolveAll('reject')}
                  >
                    <X size={13} /> Decline all
                  </button>
                  <button
                    type="button"
                    className="button small primary"
                    disabled={Boolean(resolvingId)}
                    onClick={() => void resolveAll('approve')}
                  >
                    {resolvingId === 'all' ? (
                      <Loader2 size={13} className="spin" />
                    ) : (
                      <CheckCircle2 size={13} />
                    )}
                    Approve all ({pendingActions.length})
                  </button>
                </div>
              )}
            </div>
            {pendingActions.map(renderActionCard)}
          </div>
        )}

        <form
          className="ai-composer"
          onSubmit={(e) => {
            e.preventDefault();
            void sendPrompt();
          }}
        >
          <div className="ai-focus-bar">
            <button
              type="button"
              className="button small secondary"
              onClick={() => setPickerOpen(true)}
              disabled={!activeEndpoints.length}
            >
              <Monitor size={13} />
              {focusedEndpoints.length
                ? `${focusedEndpoints.length} focus endpoint${focusedEndpoints.length === 1 ? '' : 's'}`
                : 'Focus endpoints'}
            </button>
            {focusedEndpoints.slice(0, 4).map((ep) => (
              <span className="ai-target-chip" key={ep.id}>
                <span className={`ai-dot ${ep.online ? 'online' : ''}`} />
                {endpointDisplayName(ep)}
                <button
                  type="button"
                  className="icon-button"
                  style={{ padding: 0, width: 16, height: 16 }}
                  aria-label={`Remove ${endpointDisplayName(ep)}`}
                  onClick={() => setFocusIds((prev) => prev.filter((id) => id !== ep.id))}
                >
                  <X size={11} />
                </button>
              </span>
            ))}
            {focusedEndpoints.length > 4 && (
              <span>+{focusedEndpoints.length - 4} more</span>
            )}
            {focusedEndpoints.length > 0 && (
              <button
                type="button"
                className="button small secondary"
                onClick={() => setFocusIds([])}
              >
                Clear
              </button>
            )}
          </div>

          <div className="ai-composer-row">
            <textarea
              value={draft}
              onChange={(e) => setDraft(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === 'Enter' && !e.shiftKey) {
                  e.preventDefault();
                  void sendPrompt();
                }
              }}
              placeholder={
                pendingActions.length > 0
                  ? 'Approve or decline the pending endpoint action(s) above before continuing…'
                  : 'Ask Gemini to inspect endpoints, diagnose issues, or run PowerShell / maintenance…'
              }
              disabled={!status?.configured || sending || pendingActions.length > 0}
            />
            <button
              type="submit"
              className="button primary"
              disabled={!status?.configured || sending || pendingActions.length > 0 || !draft.trim()}
            >
              {sending ? <Loader2 size={15} className="spin" /> : <Send size={15} />}
              Send
            </button>
          </div>

          <div className="ai-composer-hint">
            <span>
              <ShieldCheck size={12} style={{ verticalAlign: '-2px', marginRight: 4 }} />
              All endpoint mutations require explicit approval and execute at-most-once.
            </span>
            <span>Enter to send · Shift+Enter for new line</span>
          </div>
        </form>
      </section>

      {pickerOpen && (
        <Modal
          title="Focus endpoints for AI Assistant"
          subtitle="Optionally tell Gemini which specific computers you are asking about."
          wide
          onClose={() => setPickerOpen(false)}
        >
          <EndpointPicker
            endpoints={activeEndpoints}
            value={focusIds}
            onChange={setFocusIds}
          />
          <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 8, marginTop: 14 }}>
            <button
              type="button"
              className="button primary"
              onClick={() => setPickerOpen(false)}
            >
              Done ({focusIds.length} selected)
            </button>
          </div>
        </Modal>
      )}
    </div>
  );
}
