import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import yaml from 'js-yaml';
import { coverageProblems, dedicatedSteps, inventory, prPaths, selectXCUI, swiftTestInventory, verifyHandoff } from '../select-ios-xcui.mjs';

const root = new URL('../../../', import.meta.url);
const workflow = yaml.load(readFileSync(new URL('.github/workflows/ios-pr-ci.yml', root), 'utf8'));
const manifest = JSON.parse(readFileSync(new URL('../ios-xcui-coverage.json', import.meta.url), 'utf8'));
const tests = inventory();
const select = (...paths) => selectXCUI({ event: 'pull_request', paths, tests });
const suiteNames = job => [
  ...job.selectors.split(' ').filter(arg => arg.startsWith('-only-testing:')).map(arg => arg.split('/')[1]),
  ...Object.entries(dedicatedSteps).filter(([, flag]) => job[flag]).map(([name]) => name),
].sort();

test('the checked-in manifest accounts for all view areas and direct or indirect XCTest classes', () => {
  assert.deepEqual(coverageProblems(tests), []);
  const { areas } = manifest;
  assert.ok(coverageProblems(tests, [...Object.keys(areas), 'NewArea']).includes('view area unmapped: NewArea'));
});

test('multiline, comment-separated and aliased subclasses beside a mapped class fail the drift check and run on both families', () => {
  const file = 'PrinterListUITests.swift';
  const parsed = swiftTestInventory([
    [file, `final class PrinterListUITests: XCTestCase {}
@MainActor final class NewMultilineSuite:
    PrintFarmerUITestCase {}
final class NewCommentedSuite: /* comment /* nested */ */ XCTest.XCTestCase {}
/* class NotACommentSuite: XCTestCase {} */
let example = #"class NotAStringSuite: XCTestCase {}"#
final class NewAliasedSuite: AliasBase {}`],
    ['Base.swift', 'typealias AliasBase = SecondaryAlias\ntypealias SecondaryAlias = PrintFarmerUITestCase\nclass PrintFarmerUITestCase: XCTestCase {}'],
  ]);
  assert.ok(!parsed.some(({ name }) => name.startsWith('NotA')));
  const additional = parsed.filter(({ name }) => name.startsWith('New'));
  const updated = [...tests, ...additional];
  for (const name of ['NewMultilineSuite', 'NewAliasedSuite', 'NewCommentedSuite']) {
    assert.ok(coverageProblems(updated).includes(`XCTest class unmapped: ${name}`));
    for (const event of ['pull_request', 'schedule']) {
      const selected = selectXCUI({ event, paths: [`mobile/PrintFarmerUITests/${file}`], tests: updated });
      assert.equal(selected.mode, 'full');
      assert.deepEqual(selected.include.filter(row => suiteNames(row).includes(name)).map(row => row.family), ['iPhone', 'iPad']);
    }
  }
});

test('capture method drift catches both stale exclusions and new hosted capture methods', () => {
  const name = 'Issue3259MockupNormalUITests';
  const [changed] = swiftTestInventory([
    ['PrinterDetailPanelsUITests.swift', `final class ${name}: XCTestCase {}`],
    ['Capture.swift', `extension ${name} { func testCaptureNewScreen() {} }`],
  ]);
  const updated = tests.map(suite => suite.name === name ? changed : suite);
  assert.ok(coverageProblems(updated).includes(`Capture exclusion not found: ${name}/testCaptureApprovedScreensAtNormalTextSize`));
  assert.ok(coverageProblems(updated).includes(`Hosted capture method not excluded: ${name}/testCaptureNewScreen`));
  assert.throws(() => selectXCUI({ event: 'schedule', tests: updated }), /Hosted capture method not excluded/);
  assert.throws(() => selectXCUI({
    event: 'pull_request', paths: ['mobile/PrintFarmerUITests/PrinterDetailPanelsUITests.swift'], tests: updated,
  }), /Hosted capture method not excluded/);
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

test('Unknown Barcode changes select contrast and accessibility regressions for both families', () => {
  const { mode, include } = select('mobile/PrintFarmer/Views/Filament/UnknownBarcodeView.swift');
  assert.equal(mode, 'affected');
  assert.ok(include.length < 8);
  for (const suite of ['ToolbarContrastUITests', 'ContentUnavailableDynamicTypeUITests']) {
    assert.deepEqual(include.filter(row => suiteNames(row).includes(suite)).map(row => row.family), ['iPhone', 'iPad']);
  }
});

test('feature-owned models and edited tests accumulate coverage without making unit fixtures run XCUI', () => {
  const servers = select('mobile/PrintFarmer/Views/Settings/ServerManagementViews.swift',
    'mobile/PrintFarmerUITests/OperatorShellUITests.swift');
  assert.deepEqual(servers.include.map(row => [row.family, suiteNames(row)]), [
    ['iPhone', ['OperatorShellUITests']], ['iPad', ['OperatorShellUITests']],
  ]);
  const detail = select('mobile/PrintFarmer/Models/PrinterFilamentPresentation.swift',
    'mobile/PrintFarmer/ViewModels/PrinterDetailViewModel.swift',
    'mobile/PrintFarmer/Views/Printers/PrinterDetailView.swift',
    'mobile/PrintFarmerTests/Views/PrinterDetailControlsSnapshotTests.swift');
  assert.equal(detail.mode, 'affected');
  assert.equal(detail.include.length, 4);
  for (const family of ['iPhone', 'iPad']) {
    const suites = detail.include.filter(row => row.family === family).flatMap(suiteNames);
    assert.ok(suites.includes('PrinterDetailPanelsUITests'));
    assert.ok(suites.includes('ContentUnavailableDynamicTypeUITests'));
    assert.ok(!suites.includes('ScanStationUITests'));
  }
});

test('diagnostic collector changes exercise the real XCUI setup and cleanup with smoke suites', () => {
  const plan = select('mobile/scripts/collect-ios-diagnostics.py');
  assert.deepEqual(plan.include.map(row => [row.family, suiteNames(row)]), [
    ['iPhone', ['OperatorShellUITests', 'UIWaitBudgetTests']],
    ['iPad', ['OperatorShellUITests', 'UIWaitBudgetTests']],
  ]);
});

test('resolver test changes allocate the iPhone job that runs the full resolver self-tests', () => {
  const resolver = workflow.jobs['xcui-shards'].steps.find(step =>
    step.run?.includes('scripts/ci/test-resolve-ios-simulator.sh'));
  const key = resolver?.if?.match(/matrix\.key == '([^']+)'/)?.[1];
  assert.ok(key);
  const plan = select('scripts/ci/test-resolve-ios-simulator.sh');
  assert.equal(plan.mode, 'affected');
  assert.ok(plan.include.some(row => row.key === key));
});

test('shared print-action types select both Printer Detail and Jobs regressions', () => {
  const plan = select('mobile/PrintFarmer/Models/PrinterRunActionPresentation.swift');
  assert.equal(plan.mode, 'affected');
  for (const family of ['iPhone', 'iPad']) {
    const suites = plan.include.filter(row => row.family === family).flatMap(suiteNames);
    assert.ok(suites.includes('PrinterDetailPanelsUITests'));
    assert.ok(suites.includes('QueueReorderUITests'));
    assert.equal(suites.includes('JobDetailIPadNavigationUITests'), family === 'iPad');
  }
});

test('farm-card and spool-picker changes retain cross-feature coverage on both families', () => {
  const cards = select('mobile/PrintFarmer/Views/Components/PrinterCardView.swift');
  const pickers = select('mobile/PrintFarmer/ViewModels/SpoolPickerViewModel.swift');
  for (const [plan, suite] of [[cards, 'Issue3259MockupNormalUITests'], [pickers, 'PrinterDetailPanelsUITests']]) {
    assert.equal(plan.mode, 'affected');
    assert.ok(plan.include.length < 8);
    const rows = plan.include.filter(row => suiteNames(row).includes(suite));
    assert.deepEqual(rows.map(row => row.family), ['iPhone', 'iPad']);
    if (plan === cards) {
      for (const row of rows) assert.match(row.selectors,
        /-skip-testing:PrintFarmerUITests\/Issue3259MockupNormalUITests\/testCaptureApprovedScreensAtNormalTextSize/);
    }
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
  const plan = selectXCUI({ event: 'schedule', paths: ['docs/CI.md'] });
  assert.equal(plan.mode, 'full');
  assert.deepEqual(selectXCUI({ event: 'workflow_dispatch', fullXCUI: true }).include, plan.include);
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
  for (const path of [
    'docs/CI.md', 'mobile/README.md', 'src/infra/Dtos/PrinterStatusDto.cs',
    'src/Web/ReactApp/src/App.tsx', 'grafana/provisioning/dashboards/printfarmer-overview.json',
    'deploy/kubernetes/api.yaml', 'scripts/ci/dotnet-test-manifest.json',
    'scripts/docker/compose-templates/x.yml', 'global.json', '.github/dependabot.yml',
    '.github/workflows/consolidated-release.yml', 'compliance/licensing-policy.json', '.squad/config.json',
    'mobile/PrintFarmerTests/Views/PrinterDetailControlsSnapshotTests.swift',
    'mobile/scripts/tests/test_run_tests.py',
    '.github/workflows/ci.yml', '.github/workflows/testflight-beta.yml',
  ]) {
    assert.deepEqual(select(path).include, [], path);
  }
  assert.deepEqual(selectXCUI({ event: 'workflow_dispatch', paths: null }).include, []);
  assert.deepEqual(selectXCUI({ event: 'push', paths: null }).include, []);
});

test('no-impact is explicit; missing, malformed, or unrunnable planner outputs fail the handoff', () => {
  verifyHandoff('false', '{"include":[]}');
  const { include } = select('mobile/PrintFarmer/Views/Scan/ScanFlowView.swift');
  verifyHandoff('true', JSON.stringify({ include }));
  const [dedicated] = select('mobile/PrintFarmerUITests/BarcodeIntakeMeasurementUITests.swift').include;
  assert.equal(dedicated.selectors, '');
  assert.equal(dedicated.barcode, true);
  const single = row => JSON.stringify({ include: [row] });
  verifyHandoff('true', single(dedicated));
  for (const [run, matrix] of [
    ['', ''], ['true', 'bad JSON'], ['true', '{"include":[]}'], ['false', JSON.stringify({ include })],
    ['true', JSON.stringify({ include: [{ key: 'iphone-1', family: 'iPhone', shard: 1 }] })],
    ['true', single({ ...dedicated, barcode: false, barocde: true })],
    ['true', single({ ...include[0], barocde: true })],
    ...[
      '   ', '-skip-testing:PrintFarmerUITests/ScanStationUITests',
      '-only-testing:OtherTarget/ScanStationUITests', '-only-testing:PrintFarmerUITests/ScanStationUITests\n',
      '-only-testing:PrintFarmerUITests/ScanStationUITests/',
      '-only-testing:PrintFarmerUITests/Issue3259MockupNormalUITests',
      '-only-testing:PrintFarmerUITests/AppStoreScreenshotUITests',
    ].map(selectors => ['true', single({ ...dedicated, selectors })]),
  ]) {
    assert.throws(() => verifyHandoff(run, matrix));
  }
  const handoff = workflow.jobs['select-xcui'].steps.find(step => step.run?.endsWith('--verify-handoff'));
  assert.deepEqual(handoff.env, {
    PLAN_RUN: '${{ steps.select.outputs.run }}', PLAN_MATRIX: '${{ steps.select.outputs.matrix }}',
  });
  assert.equal(handoff['continue-on-error'], undefined);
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
  for (const [suite, flag] of Object.entries(dedicatedSteps)) {
    const step = job.steps.find(step => step.run?.includes(`-only-testing:PrintFarmerUITests/${suite}`));
    assert.match(step?.if ?? '', new RegExp(`matrix\\.${flag}\\b`));
  }
  const main = job.steps.find(step => step.name === 'Run XCUI shard');
  assert.match(main.if, /matrix\.selectors != ''/);
  assert.equal(main.env.SELECTORS, '${{ matrix.selectors }}');
  assert.ok(main.run.includes('"${selectors[@]}"'));
});

test('emitted shards fit the job timeout and the wrapper can use the regular step budget', () => {
  const job = workflow.jobs['xcui-shards'];
  const specialSteps = Object.entries(dedicatedSteps).map(([suite, flag]) =>
    [job.steps.find(step => step.run?.includes(`-only-testing:PrintFarmerUITests/${suite}`)), flag]);
  const regular = job.steps.find(step => step.name === 'Run XCUI shard');
  const fixed = job.steps.filter(step => step !== regular && !specialSteps.some(([special]) => special === step));
  const sum = steps => steps.reduce((total, step) => total + (step['timeout-minutes'] ?? 0), 0);
  const invocationSeconds = Number(regular.run.match(/--invocation-timeout (\d+)/)?.[1]);
  assert.ok(invocationSeconds >= 24 * 60 && invocationSeconds < 60 * regular['timeout-minutes']);

  const plans = [selectXCUI({ event: 'schedule' }), select('mobile/PrintFarmer/Views/Scan/ScanFlowView.swift')];
  for (const row of plans.flatMap(plan => plan.include)) {
    const active = [...fixed, ...specialSteps.filter(([, flag]) => row[flag]).map(([step]) => step)];
    if (row.selectors) active.push(regular);
    assert.ok(job['timeout-minutes'] >= sum(active) + 20, `${row.key} leaves insufficient setup and cleanup headroom`);
  }
});
