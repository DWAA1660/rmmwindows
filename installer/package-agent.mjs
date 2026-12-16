// Packages a self-contained agent publish for the server's downloads folder (used by the Dockerfile and by hand).
//   node package-agent.mjs STAGE OUTPUT agent.csproj [win-x64|linux-x64|linux-arm64]
// Windows: STAGE holds agent/LibraryRmm.Agent.exe (+ agent/companion) and the .ps1 installers; zipped as-is.
// Linux: STAGE must be a folder named library-rmm-agent holding agent/LibraryRmm.Agent, install.sh and uninstall.sh;
// it becomes the single top-level folder of a .tar.gz (root-owned entries, no links).
import { readFileSync, writeFileSync, mkdirSync, chmodSync, rmSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { resolve, join, basename, dirname } from 'node:path';
import { execFileSync } from 'node:child_process';
const [stageArg, outputArg, projectArg, runtime = 'win-x64'] = process.argv.slice(2);
if (!stageArg || !outputArg || !projectArg) throw new Error('Expected stage, output, and project paths.');
if (!['win-x64', 'linux-x64', 'linux-arm64'].includes(runtime)) throw new Error(`Unsupported runtime ${runtime}.`);
const stage = resolve(stageArg), output = resolve(outputArg);
const version = readFileSync(projectArg, 'utf8').match(/<Version>([^<]+)<\/Version>/)?.[1];
if (!version || !/^\d+\.\d+\.\d+(?:[-.][A-Za-z0-9.-]+)?$/.test(version)) throw new Error('Invalid agent version.');
const digest = path => createHash('sha256').update(readFileSync(path)).digest('hex');
mkdirSync(output, { recursive: true });
const linux = runtime.startsWith('linux-');
let archiveName, manifestName;
if (linux) {
  if (basename(stage) !== 'library-rmm-agent') throw new Error('The Linux stage folder must be named library-rmm-agent.');
  for (const file of ['agent/LibraryRmm.Agent', 'install.sh', 'uninstall.sh']) chmodSync(join(stage, file), 0o755);
  // Debug symbols are not needed on endpoints.
  for (const file of ['agent/LibraryRmm.Agent.dbg', 'agent/LibraryRmm.Agent.pdb']) rmSync(join(stage, file), { force: true });
  writeFileSync(join(stage, 'package-manifest.json'), JSON.stringify({ version, runtime,
    agentSha256: digest(join(stage, 'agent/LibraryRmm.Agent')), builtAtUtc: new Date().toISOString() }));
  archiveName = `library-rmm-agent-${runtime}.tar.gz`;
  manifestName = `manifest-${runtime}.json`;
  const archive = join(output, archiveName);
  execFileSync('tar', ['--create', '--gzip', '--file', archive, '--owner=0', '--group=0', '--numeric-owner', '--format=pax',
    '--sort=name', '-C', dirname(stage), 'library-rmm-agent']);
} else {
  writeFileSync(join(stage, 'package-manifest.json'), JSON.stringify({ version, runtime: 'win-x64',
    agentSha256: digest(join(stage, 'agent/LibraryRmm.Agent.exe')),
    companionSha256: digest(join(stage, 'agent/companion/LibraryRmm.Support.exe')), builtAtUtc: new Date().toISOString() }));
  archiveName = 'library-rmm-agent-win-x64.zip';
  manifestName = 'manifest.json';
  execFileSync('zip', ['-q', '-r', join(output, archiveName), '.'], { cwd: stage });
}
const archive = join(output, archiveName);
const manifest = { version, runtime, sha256: digest(archive) };
writeFileSync(join(output, manifestName), JSON.stringify(manifest));
writeFileSync(archive + '.sha256', `${manifest.sha256}  ${archiveName}\n`);
console.log(`Packaged agent ${version} for ${runtime}; SHA256 ${manifest.sha256}`);
