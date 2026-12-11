import { useCallback, useEffect, useState, type FormEvent } from 'react';
import { Check, CheckCircle2, KeyRound, Loader2, ShieldCheck, Sparkles, Trash2 } from 'lucide-react';
import type { RequestFn } from './types';
import type { AiModelOption } from './aiModel';
import { formatTimestamp } from './uiUtils';
import type { ConfirmDialogState } from './components/ConfirmDialog';

export type AiSettingsState = {
  configured: boolean;
  source: 'database' | 'environment' | 'injected' | 'none';
  hasStoredKey: boolean;
  hasEnvKey: boolean;
  keyHint: string | null;
  defaultModel: string;
  allowedModels: AiModelOption[];
  updatedAt: string | null;
  updatedBy: string | null;
};

/** Admin-only Gemini API key & default model configuration stored encrypted in SQLite. */
export function AiSettings({
  request,
  onError,
  onNotify,
  onConfirm,
}: {
  request: RequestFn;
  onError: (err: unknown) => void;
  onNotify: (msg: string) => void;
  onConfirm: (dialog: ConfirmDialogState) => void;
}) {
  const [state, setState] = useState<AiSettingsState | null>(null);
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const [apiKey, setApiKey] = useState('');
  const [defaultModel, setDefaultModel] = useState('gemini-4-hydrogen');
  const [currentPassword, setCurrentPassword] = useState('');

  const load = useCallback(async () => {
    setLoading(true);
    setError('');
    try {
      const data = await request<AiSettingsState>('/settings/ai');
      setState(data);
      setDefaultModel(data.defaultModel);
    } catch (err) {
      setError((err as Error).message);
      onError(err);
    } finally {
      setLoading(false);
    }
  }, [onError, request]);

  useEffect(() => {
    void load();
  }, [load]);

  const trimmedKey = apiKey.trim();
  const modelChanged = Boolean(state && defaultModel !== state.defaultModel);
  const needsPassword = trimmedKey.length > 0;
  const canSave =
    !saving &&
    (trimmedKey.length > 0 || modelChanged) &&
    (!needsPassword || currentPassword.length > 0);

  const save = async (e: FormEvent) => {
    e.preventDefault();
    if (!canSave) return;
    setSaving(true);
    setError('');
    try {
      const body: Record<string, unknown> = {};
      if (trimmedKey) {
        body.apiKey = trimmedKey;
        body.currentPassword = currentPassword;
      }
      if (modelChanged) body.defaultModel = defaultModel;
      const updated = await request<AiSettingsState>('/settings/ai', 'PATCH', body);
      setState(updated);
      setDefaultModel(updated.defaultModel);
      setApiKey('');
      setCurrentPassword('');
      onNotify(trimmedKey ? 'Gemini API key saved.' : 'Default Gemini model updated.');
    } catch (err) {
      setError((err as Error).message);
    } finally {
      setSaving(false);
    }
  };

  const clearKey = () => {
    if (!currentPassword) {
      setError('Enter your current administrator password to remove the saved API key.');
      return;
    }
    onConfirm({
      title: 'Remove saved Gemini API key?',
      description: state?.hasEnvKey
        ? 'The key saved in Settings will be deleted and the server will fall back to its environment GEMINI_API_KEY.'
        : 'The saved API key will be permanently removed and AI Assistant turns will pause until a new key is saved.',
      confirmLabel: 'Remove saved key',
      tone: 'danger',
      onConfirm: async () => {
        setSaving(true);
        setError('');
        try {
          const updated = await request<AiSettingsState>('/settings/ai', 'PATCH', {
            clearApiKey: true,
            currentPassword,
          });
          setState(updated);
          setApiKey('');
          setCurrentPassword('');
          onNotify('Saved Gemini API key removed.');
        } catch (err) {
          setError((err as Error).message);
        } finally {
          setSaving(false);
        }
      },
    });
  };

  const sourceLabel = !state
    ? 'Checking…'
    : state.source === 'database'
      ? 'Saved in Settings'
      : state.source === 'environment'
        ? 'Server environment'
        : 'Not configured';

  return (
    <section className="panel settings-card" aria-label="Gemini AI settings">
      <div className="settings-card-heading">
        <span className="settings-icon">
          <Sparkles size={18} />
        </span>
        <div>
          <h2>Gemini AI Operations</h2>
          <p>
            Configure the Gemini API key and default model directly in the console—no server file
            edits needed.
          </p>
        </div>
      </div>

      {loading ? (
        <div style={{ display: 'flex', alignItems: 'center', gap: 8, padding: '8px 0' }}>
          <Loader2 size={16} className="spin" />
          <span>Loading Gemini settings…</span>
        </div>
      ) : (
        <>
          <div className="key-values">
            <div>
              <span>Status</span>
              <span className={`status ${state?.configured ? 'status-online' : 'status-offline'}`}>
                <i aria-hidden="true" />
                {state?.configured ? 'Configured' : 'Not configured'}
              </span>
            </div>
            <div>
              <span>Key source</span>
              <strong>{sourceLabel}</strong>
            </div>
            <div>
              <span>Active key</span>
              <strong className="mono">{state?.keyHint || 'None'}</strong>
            </div>
            {state?.updatedAt && (
              <div>
                <span>Last updated</span>
                <strong className="tabular">
                  {state.updatedBy ? `${state.updatedBy} · ` : ''}
                  {formatTimestamp(state.updatedAt)}
                </strong>
              </div>
            )}
          </div>

          <div className="info-note compact">
            <ShieldCheck size={16} />
            <p>
              Keys saved here are encrypted at rest (AES-256-GCM) in persistent storage, never
              shown again or exposed to browsers, and persist across container updates. Create a
              free-tier or billed key in{' '}
              <a href="https://aistudio.google.com/apikey" target="_blank" rel="noreferrer">
                Google AI Studio
              </a>
              .
            </p>
          </div>

          {error && (
            <div className="form-error" role="alert">
              {error}
            </div>
          )}

          <form onSubmit={(e) => void save(e)} className="stack-sm">
            <label>
              <span>
                <KeyRound size={13} style={{ verticalAlign: '-2px', marginRight: 4 }} />
                {state?.hasStoredKey ? 'Replace Gemini API key' : 'Gemini API key'}
              </span>
              <input
                type="password"
                autoComplete="off"
                spellCheck={false}
                value={apiKey}
                onChange={(e) => setApiKey(e.target.value)}
                placeholder={
                  state?.hasStoredKey
                    ? 'Leave blank to keep current saved key, or paste a new key…'
                    : 'Paste Gemini API key (e.g. AIza…)'
                }
                disabled={saving}
              />
            </label>

            <label>
              <span>Default model for new conversations</span>
              <select
                value={defaultModel}
                onChange={(e) => setDefaultModel(e.target.value)}
                disabled={saving || !state}
              >
                {(state?.allowedModels || []).map((m) => (
                  <option key={m.id} value={m.id}>
                    {m.label} — {m.description}
                  </option>
                ))}
              </select>
            </label>

            <label>
              <span>
                Current administrator password{' '}
                <small className="muted">(required when saving or removing an API key)</small>
              </span>
              <input
                type="password"
                autoComplete="current-password"
                value={currentPassword}
                onChange={(e) => setCurrentPassword(e.target.value)}
                placeholder="Enter your RMM admin password"
                disabled={saving}
              />
            </label>

            <div className="settings-actions">
              <button type="submit" className="button primary" disabled={!canSave}>
                {saving ? <Loader2 size={15} className="spin" /> : <Check size={15} />}
                Save Gemini settings
              </button>
              {state?.hasStoredKey && (
                <button
                  type="button"
                  className="button secondary danger-outline"
                  disabled={saving}
                  onClick={clearKey}
                >
                  <Trash2 size={14} /> Remove saved key
                </button>
              )}
              {state?.configured && !trimmedKey && !modelChanged && (
                <span className="muted" style={{ display: 'inline-flex', alignItems: 'center', gap: 5, fontSize: 'var(--text-xs)' }}>
                  <CheckCircle2 size={14} color="var(--ok)" /> Ready for Automation → AI Assistant
                </span>
              )}
            </div>
          </form>
        </>
      )}
    </section>
  );
}
