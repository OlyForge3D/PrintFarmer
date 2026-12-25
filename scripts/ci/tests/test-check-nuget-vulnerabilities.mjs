import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { findVulnerabilities } from '../check-nuget-vulnerabilities.mjs';

const script = resolve(dirname(fileURLToPath(import.meta.url)), '../check-nuget-vulnerabilities.mjs');

// Shape captured from `dotnet list package --vulnerable --include-transitive
// --format json --output-version 1` (SDK 10.0.405), which exits 0 for both.
const clean = {
  version: 1,
  parameters: '--vulnerable --include-transitive',
  sources: ['https://api.nuget.org/v3/index.json'],
  projects: [{ path: '/repo/src/api/Farm.Web.Api.csproj' }, { path: '/repo/src/infra/Farm.Infrastructure.csproj' }],
};
const vulnerable = {
  ...clean,
  projects: [{
    path: '/repo/src/api/Farm.Web.Api.csproj',
    frameworks: [{
      framework: 'net10.0',
      topLevelPackages: [{
        id: 'Newtonsoft.Json',
        requestedVersion: '12.0.1',
        resolvedVersion: '12.0.1',
        vulnerabilities: [{ severity: 'High', advisoryurl: 'https://github.com/advisories/GHSA-5crp-9r3c-p9vr' }],
      }],
      transitivePackages: [{
        id: 'System.Net.Http',
        resolvedVersion: '4.3.0',
        vulnerabilities: [{ severity: 'High', advisoryurl: 'https://github.com/advisories/GHSA-7jgj-8wvc-jh57' }],
      }],
    }],
  }],
};

function run(t, content) {
  const directory = mkdtempSync(join(tmpdir(), 'nuget-vuln-'));
  t.after(() => rmSync(directory, { recursive: true, force: true }));
  const file = join(directory, 'report.json');
  writeFileSync(file, typeof content === 'string' ? content : JSON.stringify(content));
  return spawnSync(process.execPath, [script, file], { encoding: 'utf8' });
}

test('clean report passes', t => {
  assert.deepEqual(findVulnerabilities(clean), { errors: [], findings: [] });
  const result = run(t, clean);
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /2 project\(s\), no vulnerable packages/);
});

test('direct and transitive vulnerabilities fail with advisory details', t => {
  const { findings } = findVulnerabilities(vulnerable);
  assert.deepEqual(findings.map(f => [f.id, f.transitive]), [['Newtonsoft.Json', false], ['System.Net.Http', true]]);
  const result = run(t, vulnerable);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /::error::High Newtonsoft\.Json 12\.0\.1 \(direct, net10\.0\).*GHSA-5crp-9r3c-p9vr/);
  assert.match(result.stderr, /System\.Net\.Http 4\.3\.0 \(transitive/);
});

for (const [name, content] of [
  ['scan problems', { ...clean, problems: [{ level: 'error', text: 'Unable to load the service index for source' }] }],
  ['an empty project list', { ...clean, projects: [] }],
  ['a report without projects', { version: 1 }],
  ['unparseable output', 'error: No assets file was found'],
]) {
  test(`fails closed on ${name}`, t => {
    assert.equal(run(t, content).status, 1);
  });
}
