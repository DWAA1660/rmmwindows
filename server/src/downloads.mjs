import { readFileSync, existsSync, statSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

// Agent packages this server can host. Windows keeps its original file names (manifest.json) so
// older agents and bootstrap scripts are unaffected; Linux packages are self-contained .tar.gz files.
export const RUNTIMES = Object.freeze({
  'win-x64': { archive: 'library-rmm-agent-win-x64.zip', manifest: 'manifest.json', label: 'Windows x64' },
  'linux-x64': { archive: 'library-rmm-agent-linux-x64.tar.gz', manifest: 'manifest-linux-x64.json', label: 'Linux x64' },
  'linux-arm64': { archive: 'library-rmm-agent-linux-arm64.tar.gz', manifest: 'manifest-linux-arm64.json', label: 'Linux ARM64' },
});
const VERSION = /^\d+\.\d+\.\d+(?:[-.][A-Za-z0-9.-]+)?$/;

/** The runtime named by ?runtime=, or Windows x64 when absent (what every agent before 0.2.0 expects). */
export function requestedRuntime(query) {
  const value = query?.runtime;
  if (value === undefined || value === '') return 'win-x64';
  return typeof value === 'string' && Object.hasOwn(RUNTIMES, value) ? value : null;
}

// Public distribution contains no enrollment credentials. The bearer enrollment
// token remains separately created by an authenticated operator and entered locally.
export function mountAgentDownloads(app, { env, directory, bootstrapPath, linuxBootstrapPath } = {}) {
  const here = dirname(fileURLToPath(import.meta.url));
  const root = resolve(directory || env.AGENT_DOWNLOAD_DIRECTORY || resolve(here, '../../downloads'));
  const template = bootstrapPath || resolve(here, '../../installer/Bootstrap-Agent.ps1');
  const linuxTemplate = linuxBootstrapPath || resolve(here, '../../installer/linux/bootstrap.sh');
  const manifests = new Map();
  for (const [runtime, files] of Object.entries(RUNTIMES)) {
    const archive = resolve(root, files.archive);
    const manifestPath = resolve(root, files.manifest);
    if (!existsSync(manifestPath) || !existsSync(archive)) continue;
    const candidate = JSON.parse(readFileSync(manifestPath, 'utf8'));
    const actual = createHash('sha256').update(readFileSync(archive)).digest('hex');
    if (candidate.runtime !== runtime || !VERSION.test(candidate.version) || candidate.sha256 !== actual) {
      throw new Error(`Bundled agent package manifest/integrity is invalid (${runtime}).`);
    }
    manifests.set(runtime, {
      version: candidate.version, runtime, sha256: actual, sizeBytes: statSync(archive).size, downloadUrl: `/downloads/${files.archive}`,
      installScriptUrl: runtime === 'win-x64' ? '/install.ps1' : '/install.sh',
    });
  }
  const manifestFor = runtime => manifests.get(runtime) || null;
  const httpsOrigin = () => {
    // Never derive executable script content from untrusted Host/forwarded headers.
    const origin = new URL(env.PUBLIC_ORIGIN || 'https://rmm.parkcountylibrary.org');
    return origin.protocol !== 'https:' || origin.username || origin.password || origin.pathname !== '/' || origin.search || origin.hash ? null : origin.origin;
  };
  const unavailable = res => res.status(503).json({ error: 'Agent download is not included in this server build.' });

  app.get('/api/agent-download', (req, res) => {
    const runtime = requestedRuntime(req.query);
    if (!runtime) return res.status(400).json({ error: `runtime must be one of ${Object.keys(RUNTIMES).join(', ')}.` });
    const manifest = manifestFor(runtime);
    return manifest ? res.json(manifest) : unavailable(res);
  });
  for (const [runtime, files] of Object.entries(RUNTIMES)) {
    app.get(`/downloads/${files.archive}`, (req, res) => {
      const manifest = manifestFor(runtime);
      if (!manifest) return unavailable(res);
      res.set('Cache-Control', 'no-cache');
      res.download(resolve(root, files.archive), files.archive.replace('library-rmm-agent-', `library-rmm-agent-${manifest.version}-`));
    });
    app.get(`/downloads/${files.archive}.sha256`, (req, res) => {
      const manifest = manifestFor(runtime);
      if (!manifest) return unavailable(res);
      res.set('Cache-Control', 'no-cache').type('text/plain').send(`${manifest.sha256}  ${files.archive}\n`);
    });
  }
  app.get('/install.ps1', (req, res) => {
    if (!manifestFor('win-x64')) return unavailable(res);
    const origin = httpsOrigin();
    if (!origin) return res.status(503).json({ error: 'An HTTPS PUBLIC_ORIGIN is required for agent installation.' });
    const script = readFileSync(template, 'utf8').replaceAll('__SERVER_ORIGIN__', origin.replaceAll("'", "''"));
    res.set({ 'Cache-Control': 'no-store', 'Content-Disposition': 'attachment; filename="Install-LibraryRmm.ps1"' }).type('text/plain').send(script);
  });
  app.get('/install.sh', (req, res) => {
    if (!manifestFor('linux-x64') && !manifestFor('linux-arm64')) return unavailable(res);
    const origin = httpsOrigin();
    if (!origin) return res.status(503).json({ error: 'An HTTPS PUBLIC_ORIGIN is required for agent installation.' });
    // The origin is a validated URL origin (scheme, host, port only), so it contains no quote characters.
    const script = readFileSync(linuxTemplate, 'utf8').replaceAll('__SERVER_ORIGIN__', origin);
    res.set({ 'Cache-Control': 'no-store', 'Content-Disposition': 'inline; filename="install-library-rmm.sh"' }).type('text/plain').send(script);
  });
  return { manifest: (runtime = 'win-x64') => manifestFor(runtime), runtimes: () => [...manifests.keys()] };
}
