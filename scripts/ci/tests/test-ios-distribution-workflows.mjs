import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import test from 'node:test';
import yaml from 'js-yaml';

const root = new URL('../../../', import.meta.url);
const load = name => yaml.load(readFileSync(new URL(`.github/workflows/${name}`, root), 'utf8'));
const ci = load('ci.yml');
const beta = load('testflight-beta.yml');
const pr = load('ios-pr-ci.yml');

function stepIndex(job, command) {
  const index = job.steps.findIndex(step => step.run?.includes(command));
  assert.ok(index >= 0, `Missing workflow command: ${command}`);
  return index;
}

test('both distribution paths select pinned Xcode and validate device SDK before building', () => {
  for (const job of [ci.jobs['canonical-ios-build'], beta.jobs['build-and-upload'], pr.jobs.build]) {
    // The PR build falls back to xcode-27 unless its selector explicitly said
    // `false`; test-ios-pr-ci-routing.mjs evaluates that expression.
    assert.match(job['runs-on'], job === pr.jobs.build ? /\|\| 'xcode-27' \}\}$/ : /^xcode-27$/);
    const selection = job.steps.find(step => step.run?.includes('sudo xcode-select'));
    assert.match(selection.run, /\/Applications\/Xcode_27\.2\.app/);
    assert.match(selection.run, /!= "Xcode 27\.2"/);
    assert.match(selection.run, /!= "27B52"/);
    const preflight = stepIndex(job, 'verify-distribution-sdk.py selected');
    const archive = stepIndex(job, '-configuration Release');
    const verify = stepIndex(job, 'verify-distribution-sdk.py archive');
    assert.ok(job.steps.indexOf(selection) < preflight && preflight < archive && archive < verify);
    for (const index of [preflight, archive, verify]) {
      assert.equal(job.steps[index].if, job.steps[archive].if, 'Guard and archive must share selection');
      assert.equal(job.steps[index]['continue-on-error'], undefined);
    }
    assert.match(job.steps[archive].run, /-destination "generic\/platform=iOS"/);
    const archivePath = job.steps[archive].run.match(/-archivePath "?([^"\s]+)/)[1];
    assert.ok(job.steps[verify].run.includes(archivePath), 'Validate the archive actually built');
  }
});

test('TestFlight fails closed before export/upload while preserving publication policy', () => {
  const job = beta.jobs['build-and-upload'];
  assert.ok(stepIndex(job, 'verify-distribution-sdk.py selected') < stepIndex(job, 'git tag -a'));
  assert.ok(stepIndex(job, 'verify-distribution-sdk.py archive') < stepIndex(job, '-exportArchive'));
  assert.ok(stepIndex(job, '-exportArchive') < stepIndex(job, 'fastlane pilot upload'));
  assert.match(job.steps[stepIndex(job, '-configuration Release')].run, /CODE_SIGN_STYLE=Manual/);
  assert.match(job.steps[stepIndex(job, '-configuration Release')].run, /DEVELOPMENT_TEAM=ZPKA84F3TY/);
  assert.match(job.steps[stepIndex(job, 'fastlane match appstore')].run,
    /com\.olyforge3d\.printfarmer\.ios,com\.olyforge3d\.printfarmer\.ios\.scan-widgets/);
  assert.deepEqual(beta.on.push.tags, ['ios/v*-alpha*', 'ios/v*-beta*', 'ios/v*-rc*']);
  assert.deepEqual(Object.keys(beta.on.workflow_dispatch.inputs),
    ['environment', 'marketing_version', 'beta_number']);
});

test('unsigned qualification cannot sign, export, tag or upload and retains evidence', () => {
  const job = ci.jobs['canonical-ios-build'];
  const commands = job.steps.map(step => step.run ?? '').join('\n');
  assert.match(commands, /CODE_SIGNING_ALLOWED=NO/);
  assert.match(commands, /MARKETING_VERSION=1\.1/);
  assert.doesNotMatch(JSON.stringify(job), /secrets\.|fastlane|git tag|git push|-exportArchive|pilot upload/);
  const evidence = job.steps.find(step => step.uses?.startsWith('actions/upload-artifact@'));
  assert.equal(evidence.if, 'always()');
  assert.equal(evidence.with.name, 'ios-distribution-qualification');
  assert.match(evidence.with.path, /PrintFarmerScanWidgets\.appex\/Info\.plist/);
  assert.match(commands, /git rev-parse HEAD/);
  const toolCheckout = job.steps.find(step => step.name === 'Checkout distribution qualification tools');
  assert.equal(toolCheckout.with.ref, '${{ github.workflow_sha }}');
  assert.equal(toolCheckout.with.path, '.ios-distribution-tools');
  assert.equal(toolCheckout.with['persist-credentials'], false);
  for (const step of job.steps.filter(step => step.run?.includes('verify-distribution-sdk.py'))) {
    assert.match(step.run, /python3 \.\.\/\.ios-distribution-tools\/mobile\/scripts\/verify-distribution-sdk\.py/);
  }
  assert.match(commands, /git -C \.\.\/\.ios-distribution-tools rev-parse HEAD/);
  assert.match(commands, /tee build\/distribution-evidence\/archive-sdk\.txt/);
  assert.match(commands, /2>&1 \| tee build\/distribution-evidence\/archive-sdk\.txt/);
});

test('manual PR archive qualification cannot shadow protected checks or launch simulators', () => {
  assert.ok(Object.hasOwn(pr.on, 'workflow_dispatch'));
  assert.equal(ci.on.workflow_dispatch?.inputs, undefined);
  assert.match(pr.concurrency.group, /github\.event_name/);
  const protectedNames = ['Build (iOS)', 'Select iOS build', 'Unit Tests (iOS)',
    'Filament accessibility (iPad)', 'Select affected tests', 'CI tooling tests', 'CI summary'];
  for (const job of Object.values(pr.jobs)) {
    const name = !job.name.startsWith('${{') ? job.name : runInNewContext(job.name.replace(/^\$\{\{\s*|\s*\}\}$/g, ''), {
      github: { event_name: 'workflow_dispatch' },
      matrix: {},
    });
    assert.ok(!protectedNames.includes(name), `Manual qualification shadows ${name}`);
    assert.doesNotMatch(name, /^XCUI /);
  }
  assert.match(pr.jobs.test.if, /github\.event_name == 'pull_request'/);
  assert.match(pr.jobs['select-xcui'].if, /github\.event_name != 'workflow_dispatch'/);
  assert.match(pr.jobs['xcui-shards'].if, /github\.event_name != 'workflow_dispatch'/);
  for (const name of ['test', 'xcui-shards']) {
    assert.equal(pr.jobs[name]['runs-on'], 'xcode-27');
    assert.ok(stepIndex(pr.jobs[name], 'resolve-ios-simulator.sh --verify-toolchain') <
      stepIndex(pr.jobs[name], '.buildversion == "24B8117"'));
    assert.doesNotMatch(JSON.stringify(pr.jobs[name]), /-downloadPlatform|23F77|iOS-26-5/);
  }
  const manual = pr.jobs.select.steps.find(step => step.id === 'manual');
  assert.equal(manual.if, "github.event_name == 'workflow_dispatch'");
  assert.match(manual.run, /echo "should_run=true" >> "\$GITHUB_OUTPUT"/);
  assert.match(pr.jobs.select.outputs.should_run, /steps\.manual\.outputs\.should_run/);
  for (const step of pr.jobs.build.steps.filter(step => step.run?.includes('verify-distribution-sdk.py') ||
    step.run?.includes('-configuration Release') || step.run?.includes('sudo xcode-select'))) {
    assert.equal(step.if, "needs.select.result != 'success' || needs.select.outputs.should_run != 'false'");
  }
  const commands = pr.jobs.build.steps.map(step => step.run ?? '').join('\n');
  assert.match(commands, /CODE_SIGNING_ALLOWED=NO/);
  assert.doesNotMatch(JSON.stringify(pr.jobs.build), /secrets\.|fastlane|git tag|git push|-exportArchive|pilot upload/);
});

test('main CI foundation and historical release qualification remain unchanged', () => {
  for (const name of ['select', 'ci-tools']) {
    assert.equal(ci.jobs[name].if, undefined);
  }
  assert.equal(ci.jobs['ci-tools'].name, 'CI tooling tests');
  const foundation = JSON.stringify(ci.jobs['ci-tools']);
  assert.doesNotMatch(foundation, /verify-distribution-sdk|test_verify_distribution_sdk|test-ios-distribution-workflows/);
  const requireFull = ci.jobs.summary.steps.find(step => step.name === 'Require all release qualification checks');
  assert.match(requireFull.if, /inputs\.release_qualification.*workflow_dispatch/s);
  assert.equal(ci.jobs.summary.name, 'CI summary');
});

test('shipping target compatibility is retained and guards run in ordinary CI', () => {
  const project = readFileSync(new URL('mobile/PrintFarmer.xcodeproj/project.pbxproj', root), 'utf8');
  const targets = [...project.matchAll(/IPHONEOS_DEPLOYMENT_TARGET = ([^;]+);/g)];
  assert.ok(targets.length > 0);
  assert.ok(targets.every(match => match[1] === '17.0'));
  assert.match(project, /SDKROOT = iphoneos;/);
  const commands = pr.jobs.build.steps.map(step => step.run ?? '').join('\n');
  assert.match(commands, /python3 -B -m unittest discover -s mobile\/scripts\/tests -p test_verify_distribution_sdk\.py/);
  assert.match(commands, /node --test scripts\/ci\/tests\/test-ios-distribution-workflows\.mjs/);
  const setup = pr.jobs.build.steps.find(step => step.name === 'Set up distribution verification Node');
  assert.equal(setup.uses, 'actions/setup-node@8fccf151e3ba8038c300f83b40c8fd1e94f9c5ce');
  assert.equal(setup.with['node-version-file'], '.nvmrc');
  assert.equal(setup.with['package-manager-cache'], false);
  const testIndex = stepIndex(pr.jobs.build, 'node --test scripts/ci/tests/test-ios-distribution-workflows.mjs');
  assert.ok(pr.jobs.build.steps.indexOf(setup) < testIndex);
  assert.equal(setup.if, pr.jobs.build.steps[testIndex].if);
});
