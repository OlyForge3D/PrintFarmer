import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import yaml from 'js-yaml';

const root = new URL('../../../', import.meta.url);
const load = name => yaml.load(readFileSync(new URL(`.github/workflows/${name}`, root), 'utf8'));
const ci = load('ci.yml');
const beta = load('testflight-beta.yml');

function stepIndex(job, command) {
  const index = job.steps.findIndex(step => step.run?.includes(command));
  assert.ok(index >= 0, `Missing workflow command: ${command}`);
  return index;
}

test('both distribution paths select pinned Xcode and validate device SDK before building', () => {
  for (const job of [ci.jobs['canonical-ios-build'], beta.jobs['build-and-upload']]) {
    assert.equal(job['runs-on'], 'xcode-27');
    const selection = job.steps.find(step => step.run?.includes('sudo xcode-select'));
    assert.match(selection.run, /\/Applications\/Xcode_27\.2\.app/);
    assert.match(selection.run, /!= "Xcode 27\.2"/);
    assert.match(selection.run, /!= "27B52"/);
    const preflight = stepIndex(job, 'verify-distribution-sdk.py selected');
    const archive = stepIndex(job, '-configuration Release');
    const verify = stepIndex(job, 'verify-distribution-sdk.py archive');
    assert.ok(job.steps.indexOf(selection) < preflight && preflight < archive && archive < verify);
    for (const index of [preflight, archive, verify]) {
      assert.equal(job.steps[index].if, undefined, 'Distribution guard/build cannot be bypassed');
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

test('archive-only dispatch is opt-in and cannot replace full canonical checks', () => {
  assert.equal(ci.on.workflow_dispatch.inputs.ios_archive_only.default, false);
  assert.equal(ci.on.workflow_call.inputs.ios_archive_only, undefined);
  assert.match(ci.jobs['canonical-ios-build'].name, /qualification only/);
  assert.match(ci.jobs.summary.name, /iOS distribution qualification summary/);
  assert.match(ci.concurrency.group, /inputs\.ios_archive_only && '-ios-archive-only'/);
  for (const name of ['select', 'ci-tools']) {
    assert.equal(ci.jobs[name].if, "github.event_name != 'workflow_dispatch' || !inputs.ios_archive_only");
  }
  for (const name of ['canonical-path-casing', 'canonical-contract-drift']) {
    assert.match(ci.jobs[name].if, /!inputs\.ios_archive_only/);
    assert.match(ci.jobs[name].name, /!inputs\.ios_archive_only/);
  }
  const requireArchive = ci.jobs.summary.steps.find(step => step.name === 'Require unsigned distribution qualification');
  assert.match(requireArchive.run, /test "\$IOS_BUILD_RESULT" = success/);
  assert.equal(requireArchive.env.IOS_BUILD_RESULT, '${{ needs.canonical-ios-build.result }}');
  assert.match(requireArchive.if, /workflow_dispatch.*inputs\.ios_archive_only/);
  const requireFull = ci.jobs.summary.steps.find(step => step.name === 'Require all release qualification checks');
  assert.match(requireFull.if, /inputs\.release_qualification.*workflow_dispatch.*!inputs\.ios_archive_only/s);
});

test('shipping target compatibility is retained and guards run in ordinary CI', () => {
  const project = readFileSync(new URL('mobile/PrintFarmer.xcodeproj/project.pbxproj', root), 'utf8');
  const targets = [...project.matchAll(/IPHONEOS_DEPLOYMENT_TARGET = ([^;]+);/g)];
  assert.ok(targets.length > 0);
  assert.ok(targets.every(match => match[1] === '17.0'));
  assert.match(project, /SDKROOT = iphoneos;/);
  const commands = ci.jobs['ci-tools'].steps.map(step => step.run ?? '').join('\n');
  assert.match(commands, /python3 -B -m unittest discover -s mobile\/scripts\/tests -p test_verify_distribution_sdk\.py/);
  assert.ok(commands.includes(fileURLToPath(import.meta.url).split('/').at(-1)));
});
