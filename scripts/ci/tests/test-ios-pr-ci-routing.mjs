// Evaluates the real ios-pr-ci.yml job/step expressions to prove that a
// web-only PR posts the required `Build (iOS)` check without requesting the
// xcode-27 pool, while every other selector outcome still runs the real build
// and propagates its failures (#4225).
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import yaml from 'js-yaml';
import { selectXCUI } from '../select-ios-xcui.mjs';

const root = new URL('../../../', import.meta.url);
const pr = yaml.load(readFileSync(new URL('.github/workflows/ios-pr-ci.yml', root), 'utf8'));
const build = pr.jobs.build;
const XCODE_ONLY_STEPS = ['Checkout', 'Select distribution Xcode 27.2', 'Archive future marketing version'];

// Minimal evaluator for the GitHub Actions expression subset used here:
// literals, context paths, status functions, !, ==, !=, &&, || and parentheses.
// Like Actions, string comparison is case-insensitive and a missing property
// (an output the selector never wrote) evaluates to ''.
function evaluate(source, context) {
  const tokens = source.replace(/^\s*\$\{\{|\}\}\s*$/g, '')
    .match(/'(?:[^']|'')*'|&&|\|\||==|!=|[!()]|[A-Za-z_][\w.-]*(?:\(\))?/g);
  let position = 0;
  const peek = () => tokens[position];
  const next = () => tokens[position++];
  const truthy = value => !(value === '' || value === false || value === null || value === undefined || value === 0);
  const equals = (a, b) => typeof a === 'string' && typeof b === 'string'
    ? a.toLowerCase() === b.toLowerCase() : a === b;

  function primary() {
    const token = next();
    if (token === '!') return !truthy(primary());
    if (token === '(') {
      const value = or();
      assert.equal(next(), ')');
      return value;
    }
    if (token.startsWith("'")) return token.slice(1, -1).replaceAll("''", "'");
    if (token === 'true' || token === 'false') return token === 'true';
    if (token.endsWith('()')) {
      const fn = context.functions[token.slice(0, -2)];
      assert.ok(fn, `Unsupported function ${token}`);
      return fn();
    }
    const value = token.split('.').reduce((object, key) => object?.[key], context);
    return value ?? '';
  }
  function comparison() {
    let value = primary();
    while (peek() === '==' || peek() === '!=') {
      const operator = next();
      const right = primary();
      value = operator === '==' ? equals(value, right) : !equals(value, right);
    }
    return value;
  }
  function and() {
    let value = comparison();
    while (peek() === '&&') {
      next();
      const right = comparison();
      value = truthy(value) ? right : value;
    }
    return value;
  }
  function or() {
    let value = and();
    while (peek() === '||') {
      next();
      const right = and();
      value = truthy(value) ? value : right;
    }
    return value;
  }
  const value = or();
  assert.equal(position, tokens.length, `Unparsed expression: ${source}`);
  return value;
}

const hasStatusFunction = expression => /\b(always|success|failure|cancelled)\(\)/.test(expression);

// Simulates the build job for one selector outcome. `failStep` makes that step
// exit non-zero, so the walk follows Actions' implicit success() step gating.
function simulate({ event = 'pull_request', fullXCUI = false, ref = 'refs/heads/development',
  selectResult, shouldRun, reason = '', failStep, cancelled = false, paths = null }) {
  const outputs = {};
  if (shouldRun !== undefined) outputs.should_run = shouldRun;
  if (reason) outputs.reason = reason;
  let failed = false;
  const context = {
    github: { event_name: event, ref },
    inputs: { full_xcui: fullXCUI },
    matrix: {},
    needs: {
      select: { result: selectResult, outputs },
      'select-xcui': { result: 'success', outputs: { run: String(selectXCUI({ event, paths, fullXCUI }).include.length > 0) } },
    },
    functions: {
      always: () => true,
      cancelled: () => cancelled,
      success: () => !failed && !cancelled,
      failure: () => failed,
    },
  };
  const name = evaluate(build.name, context);
  if (!evaluate(build.if, context)) {
    return { name, conclusion: 'skipped', steps: [], context };
  }
  const runsOn = evaluate(build['runs-on'], context);
  const steps = [];
  for (const step of build.steps) {
    const condition = step.if ?? 'success()';
    const gate = hasStatusFunction(condition) ? condition : `success() && (${condition})`;
    if (!evaluate(gate, context)) continue;
    steps.push(step.name);
    if (step.name === failStep) failed = true;
  }
  return { name, runsOn, steps, conclusion: failed ? 'failure' : 'success', context };
}

// The downstream simulator jobs gate on the build result and selector output.
function downstream(result, buildResult) {
  const context = { ...result.context, needs: { ...result.context.needs, build: { result: buildResult } } };
  const testRuns = Boolean(evaluate(pr.jobs.test.if, context));
  const xcuiRuns = Boolean(evaluate(pr.jobs['xcui-shards'].if, {
    ...context, needs: { ...context.needs, test: { result: testRuns ? 'success' : 'skipped' } },
  }));
  return { testRuns, xcuiRuns };
}

const realBuildSteps = build.steps.map(step => step.name).filter(name => name !== 'Report skip reason');

test('trigger and required context are unchanged: every PR still posts Build (iOS)', () => {
  assert.deepEqual(pr.on.pull_request, { types: ['opened', 'synchronize', 'reopened'] });
  assert.equal(build.needs, 'select');
  assert.equal(pr.on.push, undefined);
  assert.equal(pr.jobs.select['runs-on'], 'ubuntu-latest');
  for (const job of ['test', 'xcui-shards']) assert.equal(pr.jobs[job]['runs-on'], 'xcode-27');
  assert.doesNotMatch(JSON.stringify(build), /continue-on-error/);
});

test('web-only PR such as #4170 reports Build (iOS) from ubuntu without any Xcode work', () => {
  const result = simulate({
    selectResult: 'success', shouldRun: 'false', reason: 'no iOS-relevant paths changed',
    paths: ['src/Web/ReactApp/src/App.tsx'],
  });
  assert.equal(result.name, 'Build (iOS)');
  assert.equal(result.runsOn, 'ubuntu-latest');
  assert.deepEqual(result.steps, ['Report skip reason']);
  assert.equal(result.conclusion, 'success');
  assert.deepEqual(downstream(result, 'success'), { testRuns: false, xcuiRuns: false });
  const skip = build.steps.find(step => step.name === 'Report skip reason');
  assert.equal(skip['working-directory'], '.', 'mobile/ is not checked out on the skip path');
  assert.doesNotMatch(skip.run, /\$\{\{/, 'selector reason must reach the shell via env');
});

test('a failing skip-path step still fails the required check', () => {
  const result = simulate({ selectResult: 'success', shouldRun: 'false', failStep: 'Report skip reason' });
  assert.equal(result.runsOn, 'ubuntu-latest');
  assert.equal(result.conclusion, 'failure');
});

test('native, shared-contract and CI-config selections run the full archive on xcode-27', () => {
  const result = simulate({ selectResult: 'success', shouldRun: 'true', reason: 'iOS-relevant paths changed' });
  assert.equal(result.name, 'Build (iOS)');
  assert.equal(result.runsOn, 'xcode-27');
  assert.deepEqual(result.steps, realBuildSteps);
  assert.equal(result.conclusion, 'success');
  assert.deepEqual(downstream(result, 'success'), { testRuns: true, xcuiRuns: true });
});

test('uncertain selector outcomes fail closed to the real Xcode build and simulator tests', () => {
  const outcomes = [
    { selectResult: 'failure' },
    { selectResult: 'failure', shouldRun: 'false' },
    { selectResult: 'skipped' },
    { selectResult: 'success' },
    { selectResult: 'success', shouldRun: '' },
    { selectResult: 'success', shouldRun: 'no' },
    { selectResult: 'success', shouldRun: 'false ' },
  ];
  for (const outcome of outcomes) {
    const result = simulate(outcome);
    const label = JSON.stringify(outcome);
    assert.equal(result.name, 'Build (iOS)', label);
    assert.equal(result.runsOn, 'xcode-27', label);
    assert.deepEqual(result.steps, realBuildSteps, label);
    for (const step of XCODE_ONLY_STEPS) assert.ok(result.steps.includes(step), label);
    // A failed selector's stale `false` must not skip the simulator jobs either.
    assert.deepEqual(downstream(result, 'success'), { testRuns: true, xcuiRuns: true }, label);
  }
});

test('real archive and SDK failures still fail Build (iOS) and keep evidence upload', () => {
  for (const failStep of ['Select distribution Xcode 27.2', 'Archive future marketing version',
    'Verify archived distribution SDK']) {
    const result = simulate({ selectResult: 'success', shouldRun: 'true', failStep });
    assert.equal(result.runsOn, 'xcode-27');
    assert.equal(result.conclusion, 'failure', failStep);
    assert.equal(result.steps.at(-1), 'Retain unsigned distribution evidence', failStep);
    const afterFailure = result.steps.slice(result.steps.indexOf(failStep) + 1);
    assert.deepEqual(afterFailure, ['Retain unsigned distribution evidence'], failStep);
    assert.deepEqual(downstream(result, 'failure'), { testRuns: false, xcuiRuns: false });
  }
});

test('manual distribution qualification still archives on xcode-27 without simulators', () => {
  const result = simulate({ event: 'workflow_dispatch', selectResult: 'success', shouldRun: 'true' });
  assert.equal(result.name, 'iOS distribution archive qualification');
  assert.equal(result.runsOn, 'xcode-27');
  assert.deepEqual(result.steps, realBuildSteps);
  assert.equal(evaluate(pr.jobs['select-xcui'].if, result.context), false);
  assert.deepEqual(downstream(result, 'success'), { testRuns: false, xcuiRuns: false });
});

test('a cancelled run does not start the build job on any runner', () => {
  // Cancelling the selector cancels the run, so cancelled() is true for build.
  const result = simulate({ selectResult: 'cancelled', shouldRun: 'false', cancelled: true });
  assert.equal(result.conclusion, 'skipped');
  assert.equal(result.runsOn, undefined);
});

test('only the nightly development schedule and opt-in dispatch run full XCUI without archive or unit jobs', () => {
  assert.deepEqual(pr.on.schedule, [{ cron: '37 10 * * *' }]);
  assert.deepEqual(pr.on.workflow_dispatch.inputs.full_xcui,
    { description: 'Run the full XCUI matrix instead of archive qualification', type: 'boolean', default: false });
  assert.equal(pr.jobs['select-xcui'].steps.find(step => step.id === 'select').env.FULL_XCUI, '${{ inputs.full_xcui }}');
  for (const [options, runs] of [
    [{ event: 'schedule' }, true],
    [{ event: 'schedule', ref: 'refs/heads/other' }, false],
    [{ event: 'workflow_dispatch', fullXCUI: true }, true],
    [{ event: 'push' }, false],
  ]) {
    const result = simulate(options);
    assert.equal(result.conclusion, 'skipped');
    assert.equal(evaluate(pr.jobs.select.if, result.context), false);
    assert.equal(evaluate(pr.jobs['select-xcui'].if, result.context), runs);
    assert.deepEqual(downstream(result, 'skipped'), { testRuns: false, xcuiRuns: runs });
  }
});

test('manual XCUI deduplicates separately from archive qualification and preserves PR concurrency', () => {
  const group = context => pr.concurrency.group.replace(/\$\{\{[^}]+\}\}/g,
    expression => evaluate(expression, context));
  const ref = 'refs/heads/development';
  const manual = full_xcui => group({ github: { event_name: 'workflow_dispatch', ref }, inputs: { full_xcui } });
  assert.equal(pr.concurrency['cancel-in-progress'], true);
  assert.equal(manual(false), `ios-pr-workflow_dispatch-${ref}`);
  assert.equal(manual(true), `ios-pr-workflow_dispatch-xcui-${ref}`);
  assert.equal(group({ github: { event_name: 'pull_request', head_ref: 'feature', ref: 'refs/pull/42/merge' } }),
    'ios-pr-pull_request-feature');
});

test('an XCUI-specific full trigger still runs when unchanged build routing skips unit tests', () => {
  const result = simulate({
    selectResult: 'success', shouldRun: 'false', paths: ['scripts/ci/select-ios-xcui.mjs'],
  });
  assert.deepEqual(downstream(result, 'success'), { testRuns: false, xcuiRuns: true });
});

test('planner failure cannot launch stale simulator work or suppress the archive and unit checks', () => {
  const result = simulate({ selectResult: 'success', shouldRun: 'true' });
  result.context.needs['select-xcui'].result = 'failure';
  assert.equal(result.runsOn, 'xcode-27');
  assert.deepEqual(downstream(result, 'success'), { testRuns: true, xcuiRuns: false });
});
