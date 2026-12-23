import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import yaml from 'js-yaml';
import { coverageProblems, inventory, prPaths, selectXCUI, swiftTestInventory } from '../select-ios-xcui.mjs';

const root = new URL('../../../', import.meta.url);
const workflow = yaml.load(readFileSync(new URL('.github/workflows/ios-pr-ci.yml', root), 'utf8'));
const manifest = JSON.parse(readFileSync(new URL('../ios-xcui-coverage.json', import.meta.url), 'utf8'));
const tests = inventory();
const select = (...paths) => selectXCUI({ event: 'pull_request', paths, tests });
const suiteNames = job => [
  ...job.selectors.split(' ').filter(arg => arg.startsWith('-only-testing:')).map(arg => arg.split('/')[1]),
  ...Object.entries(manifest.separateSteps).filter(([, flag]) => job[flag]).map(([name]) => name),
].sort();

test('the checked-in manifest accounts for all view areas and direct or indirect XCTest classes', () => {
  assert.deepEqual(coverageProblems(tests), []);
  const added = swiftTestInventory([
    ['New.swift', '@MainActor final class NewSuite: ScanInteractionTestCase {}'],
    ['Base.swift', 'class ScanInteractionTestCase: PrintFarmerUITestCase {}\nclass PrintFarmerUITestCase: XCTestCase {}'],
  ]).find(({ name }) => name === 'NewSuite');
  assert.ok(added);
  assert.ok(coverageProblems([...tests, added]).includes('XCTest class unmapped: NewSuite'));
  const { areas } = manifest;
  assert.ok(coverageProblems(tests, [...Object.keys(areas), 'NewArea']).includes('view area unmapped: NewArea'));
});

test('a Scan view change packs affected suites into one job per family and leaves unrelated suites out', () => {
  const plan = select('mobile/PrintFarmer/Views/Scan/ScanFlowView.swift');
  assert.equal(plan.mode, 'affected');
  assert.deepEqual(plan.include.map(row => row.family), ['iPhone', 'iPad']);
  for (const row of plan.include) {
    assert.deepEqual(suiteNames(row), [
      'BarcodeIntakeMeasurementUITests', 'OperatorShellUITests', 'ScanSpoolLifecycleUITests',
      'ScanStationUITests', 'SheetLifecycleInteractionUITests', 'ToolbarContrastUITests',
    ]);
  }
});

test('every class in a changed UI test file runs on its supported families, including secondary classes', () => {
  const printers = select('mobile/PrintFarmerUITests/PrinterListUITests.swift');
  for (const row of printers.include) assert.deepEqual(suiteNames(row), ['PrinterCardFailureUITests', 'PrinterListUITests']);
  const tablet = select('mobile/PrintFarmerUITests/JobDetailIPadNavigationUITests.swift');
  assert.deepEqual(tablet.include.map(row => row.family), ['iPad']);
  assert.deepEqual(suiteNames(tablet.include[0]), ['JobDetailIPadNavigationUITests']);
  const added = selectXCUI({
    event: 'pull_request', paths: ['mobile/PrintFarmerUITests/New.swift'],
    tests: [...tests, { name: 'NewSuite', file: 'New.swift' }],
  });
  assert.equal(added.mode, 'full');
  assert.deepEqual(added.include.filter(row => suiteNames(row).includes('NewSuite')).map(row => row.family),
    ['iPhone', 'iPad']);
});

test('shared, toolchain, unknown and harness changes retain four full shards per family', () => {
  for (const path of [
    'mobile/PrintFarmer/Views/Components/RootNavigationChrome.swift',
    'mobile/PrintFarmer/Views/ContentView.swift', 'mobile/PrintFarmer/Views/NewArea/View.swift',
    'mobile/PrintFarmer/Services/APIClient.swift', 'mobile/PrintFarmer/Theme/Theme.swift',
    'mobile/PrintFarmer/Models/FarmShape.swift', 'mobile/PrintFarmerUITests/PrintFarmerUITests.swift',
    'mobile/PrintFarmerUITests/Removed.swift', 'mobile/PrintFarmer.xcodeproj/project.pbxproj',
    'mobile/PrintFarmer.xctestplan', '.github/workflows/ios-pr-ci.yml', 'scripts/ci/resolve-ios-simulator.sh',
    'mobile/scripts/run-tests.py', 'fixtures/wire-contracts/api/example.json',
  ]) {
    const plan = select(path);
    assert.equal(plan.mode, 'full', path);
    assert.equal(plan.include.length, 8, path);
  }
  const plan = selectXCUI({ event: 'push', paths: ['docs/CI.md'] });
  for (const family of ['iPhone', 'iPad']) {
    const rows = plan.include.filter(job => job.family === family);
    const classes = rows.flatMap(suiteNames).sort();
    assert.equal(rows.length, 4);
    assert.deepEqual(classes, manifest.shards.flat().filter(name => family === 'iPad' || name !== 'JobDetailIPadNavigationUITests').sort());
    const args = rows.map(job => job.selectors).join(' ');
    assert.match(args, /-skip-testing:PrintFarmerUITests\/Issue3259MockupNormalUITests\/testCaptureApprovedScreensAtNormalTextSize/);
    for (const name of Object.keys(manifest.notHosted)) assert.ok(!classes.includes(name), name);
  }
});

test('non-iOS changes and manual archive qualification allocate no XCUI runners', () => {
  assert.deepEqual(select('docs/CI.md', 'mobile/README.md', 'src/infra/Dtos/PrinterStatusDto.cs',
    'src/Web/ReactApp/src/App.tsx').include, []);
  assert.deepEqual(selectXCUI({ event: 'workflow_dispatch', paths: null }).include, []);
});

test('git paths use the PR merge base, retain rename sources and fail closed on missing revisions', () => {
  const dir = mkdtempSync(join(tmpdir(), 'pf-xcui-'));
  const git = (...args) => execFileSync('git', args, { cwd: dir, encoding: 'utf8' }).trim();
  try {
    git('init', '-q', '-b', 'base');
    git('config', 'user.email', 'selector@example.invalid');
    git('config', 'user.name', 'Selector Test');
    writeFileSync(join(dir, 'original.swift'), 'original\n');
    git('add', '.');
    git('commit', '-qm', 'common');
    git('checkout', '-qb', 'pr');
    git('mv', 'original.swift', 'renamed ü\nfile.swift');
    git('commit', '-qm', 'rename');
    const head = git('rev-parse', 'HEAD');
    git('checkout', '-q', 'base');
    writeFileSync(join(dir, 'unrelated.swift'), 'base-only\n');
    git('add', '.');
    git('commit', '-qm', 'base advance');
    assert.deepEqual(prPaths(git('rev-parse', 'HEAD'), head, dir), ['original.swift', 'renamed ü\nfile.swift']);
    assert.equal(prPaths(undefined, head, dir), null);
    assert.equal(selectXCUI({ event: 'pull_request', paths: null }).include.length, 8);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('Actions expands only the emitted jobs and consumes dedicated and regular selectors separately', () => {
  const job = workflow.jobs['xcui-shards'];
  assert.deepEqual(job.strategy.matrix, '${{ fromJSON(needs.select-xcui.outputs.matrix) }}');
  assert.match(job.if, /needs\.select-xcui\.outputs\.run == 'true'/);
  for (const [suite, flag] of Object.entries(manifest.separateSteps)) {
    const step = job.steps.find(step => step.run?.includes(`-only-testing:PrintFarmerUITests/${suite}`));
    assert.match(step?.if ?? '', new RegExp(`matrix\\.${flag}\\b`));
  }
  const main = job.steps.find(step => step.name === 'Run XCUI shard');
  assert.match(main.if, /matrix\.selectors != ''/);
  assert.equal(main.env.SELECTORS, '${{ matrix.selectors }}');
  assert.ok(main.run.includes('"${selectors[@]}"'));
});
