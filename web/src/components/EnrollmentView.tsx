import { useEffect, useState } from 'react';
import {
  ArrowDownToLine,
  Check,
  Copy,
  Download,
  Monitor,
  Plus,
  ShieldCheck,
} from 'lucide-react';
import type { RequestFn, User } from '../types';
import { formatBytes, formatTimestamp } from '../uiUtils';
import { JoinRequests, type JoinRequest } from '../JoinRequests';
import { EmptyState } from './UiPrimitives';
import type { ConfirmDialogState } from './ConfirmDialog';

type AgentManifest = { version: string; runtime: string; sizeBytes: number; sha256: string; downloadUrl?: string };
const packageUrl = (item: AgentManifest) => item.downloadUrl || `/downloads/library-rmm-agent-${item.runtime}.zip`;
type InstallPlatform = 'windows' | 'linux';

const RUNTIME_LABEL: Record<string, string> = { 'win-x64': 'Windows x64', 'linux-x64': 'Linux x64', 'linux-arm64': 'Linux ARM64' };

/** Install instructions for both platforms. Each shows the one-line command, the package and its checksum. */
export function AgentInstaller({ request }: { request: RequestFn }) {
  const [platform, setPlatform] = useState<InstallPlatform>('windows');
  const [manifests, setManifests] = useState<Record<string, AgentManifest | null>>({});
  const [error, setError] = useState('');
  const [copied, setCopied] = useState(false);

  useEffect(() => {
    let active = true;
    for (const runtime of ['win-x64', 'linux-x64', 'linux-arm64']) {
      request<AgentManifest>(`/agent-download?runtime=${runtime}`)
        .then((value) => { if (active) setManifests((all) => ({ ...all, [runtime]: value })); })
        .catch((reason) => {
          if (!active) return;
          setManifests((all) => ({ ...all, [runtime]: null }));
          if (runtime === 'win-x64') setError(reason instanceof Error ? reason.message : String(reason));
        });
    }
    return () => { active = false; };
  }, [request]);

  const origin = window.location.origin;
  const windowsCommand = `$ProgressPreference = 'SilentlyContinue'\n[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12\n$installer = Join-Path $env:TEMP 'Install-LibraryRmm.ps1'\nInvoke-WebRequest -UseBasicParsing '${origin}/install.ps1' -OutFile $installer\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer\nif ($LASTEXITCODE -ne 0) { throw "Library RMM install failed with exit code $LASTEXITCODE" }`;
  const linuxCommand = `curl -fsSL --proto '=https' '${origin}/install.sh' -o /tmp/library-rmm-install.sh && sudo bash /tmp/library-rmm-install.sh`;
  const command = platform === 'linux' ? linuxCommand : windowsCommand;
  const linuxPackages = (['linux-x64', 'linux-arm64'] as const).filter((runtime) => manifests[runtime]);
  const shown = platform === 'linux' ? linuxPackages.map((runtime) => manifests[runtime]!) : manifests['win-x64'] ? [manifests['win-x64']] : [];
  const ready = shown.length > 0;
  const checking = platform === 'linux' ? !('linux-x64' in manifests) : !('win-x64' in manifests);

  return (
    <section className="panel agent-installer">
      <div className="panel-heading">
        <div>
          <h2>Install the agent</h2>
          <p>
            {platform === 'linux'
              ? 'Run in a terminal on the Linux computer (Ubuntu, Mint, Debian, Fedora, openSUSE or Arch, x64 or ARM64). It needs sudo.'
              : 'Run in an elevated PowerShell window or via your deployment tool as SYSTEM.'}
          </p>
        </div>
        <Download size={18} className="muted-icon" />
      </div>

      <div className="segmented-tabs installer-platforms" role="tablist" aria-label="Endpoint operating system">
        {(['windows', 'linux'] as const).map((value) => (
          <button key={value} type="button" role="tab" aria-selected={platform === value}
            className={platform === value ? 'active' : ''} onClick={() => { setPlatform(value); setCopied(false); }}>
            {value === 'linux' ? 'Linux' : 'Windows'}
          </button>
        ))}
      </div>

      <div className="agent-installer-body">
        <div className="agent-download-actions">
          <a
            className={`button primary ${!ready ? 'download-unavailable' : ''}`}
            href={platform === 'linux' ? '/install.sh' : '/install.ps1'}
            download
            aria-disabled={!ready}
            onClick={(event) => { if (!ready) event.preventDefault(); }}
          >
            <Download size={15} /> Download {platform === 'linux' ? 'install.sh' : 'install.ps1'}
          </a>
          {shown.map((item) => (
            <a key={item.runtime} className="button secondary" href={packageUrl(item)} download>
              <ArrowDownToLine size={15} /> {platform === 'linux' ? `${RUNTIME_LABEL[item.runtime]} package` : 'Download agent ZIP'}
            </a>
          ))}
          <span className="muted tabular">
            {ready
              ? shown.map((item) => `v${item.version} · ${RUNTIME_LABEL[item.runtime] || item.runtime} · ${formatBytes(item.sizeBytes)}`).join('  ·  ')
              : checking
                ? 'Checking package availability…'
                : platform === 'linux'
                  ? 'No Linux agent package has been published on this server yet (run npm run package:agent with the .NET SDK).'
                  : error || 'No Windows agent package is available.'}
          </span>
        </div>

        <div className="agent-command-heading">
          <strong>{platform === 'linux' ? 'Linux install command' : 'PowerShell install command'}</strong>
          <button
            type="button"
            className="button small secondary"
            disabled={!ready}
            onClick={async () => {
              try {
                await navigator.clipboard.writeText(command);
                setCopied(true);
                window.setTimeout(() => setCopied(false), 2500);
              } catch {
                setError('Clipboard unavailable. Select and copy the command below.');
              }
            }}
          >
            {copied ? <Check size={14} /> : <Copy size={14} />}{' '}
            {copied ? 'Copied' : 'Copy command'}
          </button>
        </div>
        <pre className="agent-install-command">
          <code>{command}</code>
        </pre>

        <p className="installer-note">
          {platform === 'linux'
            ? 'The installer picks the x64 or ARM64 package, installs any missing system libraries with the distribution\'s package manager, verifies the SHA-256 checksum and starts the library-rmm-agent systemd service. The agent is self-contained, so .NET is not needed. New computers request approval above; re-running updates the agent and keeps its identity. Unattended rollouts: save a token in a root-only file and add --enrollment-token-file FILE. Remote support needs an X11 desktop session (not Wayland).'
            : 'The installer verifies the SHA-256 package checksum and installs the agent without requiring a reboot. New endpoints request approval above; re-running on an existing endpoint updates the agent while keeping its identity.'}
        </p>

        {shown.map((item) => (
          <details key={item.runtime} className="agent-package-integrity">
            <summary>{RUNTIME_LABEL[item.runtime] || item.runtime} package SHA-256 checksum</summary>
            <code className="mono">{item.sha256}</code>
            <a className="text-button" href={`${packageUrl(item)}.sha256`} download>
              Download .sha256
            </a>
          </details>
        ))}
        {ready && error && platform === 'windows' && (
          <p role="alert" className="danger-text">
            {error}
          </p>
        )}
      </div>
    </section>
  );
}

export function EnrollmentView({
  joinRequests,
  tokens,
  user,
  request,
  refresh,
  onConfirm,
  onCreateToken,
}: {
  joinRequests: JoinRequest[];
  tokens: Record<string, unknown>[];
  user: User;
  request: RequestFn;
  refresh: () => Promise<void>;
  onConfirm: (dialog: ConfirmDialogState) => void;
  onCreateToken: () => void;
}) {
  return (
    <div className="view-stack">
      <div className="enrollment-steps">
        <section className="panel step-card">
          <div className="step-head">
            <span className="step-number">01</span>
            <Download size={18} />
          </div>
          <h2>Install the agent</h2>
          <p>Run the install command below: elevated PowerShell on Windows, or the Linux command with sudo. No enrollment token is required.</p>
        </section>
        <section className="panel step-card">
          <div className="step-head">
            <span className="step-number">02</span>
            <ShieldCheck size={18} />
          </div>
          <h2>Approve enrollment</h2>
          <p>Computers check in under Waiting for approval. Verify the hostname and IP first.</p>
        </section>
        <section className="panel step-card">
          <div className="step-head">
            <span className="step-number">03</span>
            <Monitor size={18} />
          </div>
          <h2>Manage endpoint</h2>
          <p>The agent connects outbound over HTTPS, reports inventory, and joins your fleet.</p>
        </section>
      </div>

      <JoinRequests
        requests={joinRequests}
        request={request}
        canDecide={user.role !== 'viewer'}
        onChanged={() => void refresh()}
        onConfirm={onConfirm}
      />

      <AgentInstaller request={request} />

      <section className="panel">
        <div className="panel-heading">
          <div>
            <h2>Enrollment tokens (optional)</h2>
            <p>
              Use tokens only for unattended rollouts that skip approval (pass{' '}
              <code>-EnrollmentToken</code> on Windows or <code>--enrollment-token-file</code> on Linux). Secrets are displayed once.
            </p>
          </div>
          {user.role !== 'viewer' && (
            <button
              type="button"
              className="button secondary small"
              onClick={onCreateToken}
            >
              <Plus size={14} /> Create token
            </button>
          )}
        </div>
        {tokens.length ? (
          <div className="table-scroll">
            <table>
              <thead>
                <tr>
                  <th>Label</th>
                  <th>Uses</th>
                  <th>Expires</th>
                  <th>Created</th>
                </tr>
              </thead>
              <tbody>
                {tokens.map((token, i) => (
                  <tr key={String(token.id || i)}>
                    <td>
                      <strong>{String(token.label || 'Enrollment token')}</strong>
                    </td>
                    <td className="tabular">
                      {String(token.uses ?? token.usedCount ?? 0)} / {String(token.maxUses ?? '—')}
                    </td>
                    <td className="tabular">{formatTimestamp(String(token.expiresAt || ''))}</td>
                    <td className="tabular">{formatTimestamp(String(token.createdAt || ''))}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ) : (
          <EmptyState
            icon={ShieldCheck}
            title="No enrollment tokens"
            description="Tokens are optional. Standard installations appear in Waiting for approval above."
          />
        )}
      </section>

      <div className="info-note">
        <ShieldCheck size={16} />
        <p>
          Packages are served directly from this server (<code>{window.location.origin}</code>). No
          credentials or secrets are embedded in public download URLs.
        </p>
      </div>
    </div>
  );
}
