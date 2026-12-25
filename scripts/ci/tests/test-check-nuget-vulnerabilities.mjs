import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { escapeAnnotation, findVulnerabilities, parseExceptions } from '../check-nuget-vulnerabilities.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../../..');
const script = join(root, 'scripts/ci/check-nuget-vulnerabilities.mjs');
const today = '2027-01-10';
const newtonsoftAdvisory = 'https://github.com/advisories/GHSA-5crp-9r3c-p9vr';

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
        vulnerabilities: [{ severity: 'High', advisoryurl: newtonsoftAdvisory }],
      }],
      transitivePackages: [{
        id: 'System.Net.Http',
        resolvedVersion: '4.3.0',
        vulnerabilities: [{ severity: 'Low', advisoryurl: 'https://github.com/advisories/GHSA-7jgj-8wvc-jh57' }],
      }],
    }],
  }],
};

function waiver(overrides = {}) {
  return {
    package: 'Newtonsoft.Json',
    advisory: newtonsoftAdvisory,
    expires: '2027-02-01',
    issue: '#4407',
    reason: 'No patched version yet',
    ...overrides,
  };
}

function run(t, reports, exceptions) {
  const directory = mkdtempSync(join(tmpdir(), 'nuget-vuln-'));
  t.after(() => rmSync(directory, { recursive: true, force: true }));
  const args = [script, '--today', today];
  if (exceptions !== undefined) {
    const file = join(directory, 'exceptions.json');
    writeFileSync(file, JSON.stringify({ exceptions }));
    args.push('--exceptions', file);
  }
  reports.forEach((content, index) => {
    const file = join(directory, `report-${index}.json`);
    writeFileSync(file, typeof content === 'string' ? content : JSON.stringify(content));
    args.push(file);
  });
  return spawnSync(process.execPath, args, { encoding: 'utf8' });
}

test('clean reports pass and count every project', t => {
  assert.deepEqual(findVulnerabilities(clean), { errors: [], findings: [] });
  const result = run(t, [clean, clean], []);
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /4 project\(s\), no unwaived vulnerable packages/);
});

test('direct and transitive vulnerabilities of any severity fail with advisory details', t => {
  const { findings } = findVulnerabilities(vulnerable);
  assert.deepEqual(findings.map(f => [f.id, f.transitive, f.severity]), [
    ['Newtonsoft.Json', false, 'High'],
    ['System.Net.Http', true, 'Low'],
  ]);
  const result = run(t, [clean, vulnerable]);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /::error::High Newtonsoft\.Json 12\.0\.1 \(direct, net10\.0\).*GHSA-5crp-9r3c-p9vr/);
  assert.match(result.stderr, /::error::Low System\.Net\.Http 4\.3\.0 \(transitive/);
});

test('a current exception waives only its own package and advisory', t => {
  const result = run(t, [vulnerable], [waiver()]);
  assert.equal(result.status, 1, 'the unwaived transitive finding still fails');
  assert.match(result.stderr, /::warning::High Newtonsoft\.Json.*waived until 2027-02-01, #4407/);
  assert.doesNotMatch(result.stderr, /::error::High Newtonsoft/);
  assert.match(result.stderr, /::error::Low System\.Net\.Http/);
});

test('an unused exception warns without failing', t => {
  const result = run(t, [clean], [waiver()]);
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stderr, /::warning::exception for Newtonsoft\.Json .* matched nothing/);
});

for (const [name, entry, pattern] of [
  ['an expired exception', waiver({ expires: '2027-01-09' }), /expired on 2027-01-09/],
  ['an exception longer than 90 days', waiver({ expires: '2027-06-01' }), /more than 90 days/],
  ['an exception without a tracking issue', waiver({ issue: 'later' }), /tracking issue/],
  ['an exception with an invalid date', waiver({ expires: '2027-02-30' }), /YYYY-MM-DD/],
  ['an exception missing its reason', waiver({ reason: ' ' }), /missing reason/],
  ['an exception with a non-advisory URL', waiver({ advisory: 'https://example.com/x' }), /advisory must be/],
]) {
  test(`fails on ${name}, even when the finding would match`, t => {
    assert.match(parseExceptions({ exceptions: [entry] }, today).errors.join('\n'), pattern);
    assert.equal(run(t, [vulnerable], [entry]).status, 1);
  });
}

for (const [name, content] of [
  ['scan problems', { ...clean, problems: [{ level: 'error', text: 'Unable to load the service index for source' }] }],
  ['an empty project list', { ...clean, projects: [] }],
  ['a report without projects', { version: 1 }],
  ['an unexpected report version', { ...clean, version: 2 }],
  ['unparseable output', 'error: No assets file was found'],
]) {
  test(`fails closed on ${name}`, t => {
    assert.equal(run(t, [clean, content], []).status, 1);
  });
}

test('annotation text cannot break out of its workflow command', t => {
  assert.equal(escapeAnnotation('a%b\r\n::stop-commands::x'), 'a%25b%0D%0A::stop-commands::x');
  const result = run(t, [{ ...clean, problems: [{ level: 'error', text: 'line one\n::add-mask::secret' }] }], []);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /line one%0A::add-mask::secret/);
  assert.doesNotMatch(result.stderr, /^::add-mask::/m);
});

test('the committed exceptions file is valid', () => {
  const document = JSON.parse(readFileSync(join(root, 'scripts/ci/nuget-vulnerability-exceptions.json'), 'utf8'));
  assert.deepEqual(parseExceptions(document, new Date().toISOString().slice(0, 10)).errors, []);
});
