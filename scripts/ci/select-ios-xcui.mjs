import { execFileSync } from 'node:child_process';
import { appendFileSync, readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const readJson = path => JSON.parse(readFileSync(join(root, path), 'utf8'));
const coverage = readJson('scripts/ci/ios-xcui-coverage.json');
const buildInputs = new RegExp(readFileSync(join(root, 'scripts/ci/ios-build-inputs.regex'), 'utf8').trim());
const xcuiInputs = new Set([
  'scripts/ci/select-ios-xcui.mjs',
  'scripts/ci/ios-xcui-coverage.json',
  'scripts/ci/tests/test-select-ios-xcui.mjs',
]);
const viewRoot = 'mobile/PrintFarmer/Views/';
const testRoot = 'mobile/PrintFarmerUITests/';
const target = 'PrintFarmerUITests';
const testCase = 'XCTestCase';
const families = {
  iPhone: 'iPhone 15,iPhone 16,iPhone 17,iPhone 17 Pro,iPhone 17e',
  iPad: 'iPad Pro 13-inch (M5),iPad Pro 11-inch (M5),iPad Air 13-inch (M4),iPad Air 11-inch (M4),iPad (A16),iPad mini (A17 Pro)',
};
const qualifiedName = /^[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*$/;
const hosted = new Set(coverage.shards.flat());

export function swiftTestInventory(sources) {
  const declarations = [];
  const aliases = [];
  const typeName = /[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*/.source;
  const types = new RegExp(
    String.raw`^[ \t]*(?:@\w+(?:\([^)\n]*\))?[ \t]+)*(?:(?:final|private|fileprivate|internal|open|public|nonisolated)\s+)*(class|typealias)\s+(\w+)\s*([:=])\s*(${typeName})`, 'gm');
  for (const [file, source] of sources) {
    // Drop line comments before matching so a comment between the colon and
    // superclass does not hide a declaration.
    for (const [, kind, name, delimiter, qualifiedBase] of source.replace(/\/\/[^\n]*/g, '').matchAll(types)) {
      const base = qualifiedBase.split('.').at(-1).trim();
      if (kind === 'class' && delimiter === ':') declarations.push({ name, base, file });
      if (kind === 'typealias' && delimiter === '=') aliases.push({ name, base });
    }
  }
  const testNames = new Set([testCase]);
  // Resolve indirect XCTest inheritance across source files as well as nested bases.
  for (let size = 0; size !== testNames.size;) {
    size = testNames.size;
    for (const { name, base } of [...declarations, ...aliases]) {
      if (testNames.has(base)) testNames.add(name);
    }
  }
  return declarations.filter(({ name }) => testNames.has(name));
}

export function inventory() {
  const sources = readdirSync(join(root, testRoot), { recursive: true })
    .filter(path => path.endsWith('.swift'))
    .map(path => [path, readFileSync(join(root, testRoot, path), 'utf8')]);
  return swiftTestInventory(sources);
}

export function coverageProblems(tests = inventory(), areas = readdirSync(join(root, viewRoot), { withFileTypes: true })
  .filter(entry => entry.isDirectory()).map(entry => entry.name)) {
  const problems = [];
  function compare(label, actual, expected) {
    for (const name of new Set(actual)) if (!expected.includes(name)) problems.push(`${label} unmapped: ${name}`);
    for (const name of new Set(expected)) if (!actual.includes(name)) problems.push(`${label} not found: ${name}`);
    if (new Set(expected).size !== expected.length) problems.push(`${label} has duplicate mappings`);
    if (new Set(actual).size !== actual.length) problems.push(`${label} has ambiguous declarations`);
  }
  compare('view area', areas, Object.keys(coverage.areas));
  compare('XCTest class', tests.map(test => test.name),
    [...coverage.shards.flat(), ...Object.keys(coverage.notHosted), ...coverage.testBases]);

  problems.push(...planProblems());
  for (const [area, classes] of Object.entries(coverage.areas)) {
    if (classes !== 'full' && (!classes.length || classes.some(name => !hosted.has(name)))) {
      problems.push(`Invalid hosted coverage for ${area}`);
    }
  }
  for (const name of [...coverage.iPadOnly, ...Object.keys(coverage.separateSteps), ...Object.keys(coverage.notHostedMethods)]) {
    if (!hosted.has(name)) problems.push(`Invalid hosted class: ${name}`);
  }
  return problems;
}

function planProblems() {
  const plan = readJson('mobile/PrintFarmer.xctestplan').testTargets.find(entry => entry.target.name === target);
  return !plan || plan.selectedTests || plan.skippedTests?.some(name => !Object.hasOwn(coverage.notHosted, name))
    ? ['Default XCTest plan must not silently filter hosted XCUI suites'] : [];
}

function isIOSInput(path) {
  if (path.startsWith('mobile/docs/') || /\.(?:md|markdown|rst|adoc)$/i.test(path)) return false;
  return path.startsWith('mobile/') || buildInputs.test(path) || xcuiInputs.has(path);
}

export function verifyHandoff(run, matrix) {
  const include = JSON.parse(matrix).include;
  if (!Array.isArray(include) || run !== String(include.length > 0) ||
      new Set(include.map(row => row.key)).size !== include.length ||
      include.some(row => !Object.hasOwn(families, row.family) ||
        row.key !== `${row.family.toLowerCase()}-${row.shard}` ||
        typeof row.selectors !== 'string' ||
        Object.values(coverage.separateSteps).some(flag => typeof row[flag] !== 'boolean') ||
        (!row.selectors && !Object.values(coverage.separateSteps).some(flag => row[flag])))) {
    throw new Error('XCUI planner did not publish a consistent runnable matrix');
  }
}

function classify(paths, tests) {
  if (paths === null) return { mode: 'full', reason: 'Change set unavailable' };
  const selected = new Set();
  for (const path of paths) {
    if (!isIOSInput(path)) continue;
    if (path.startsWith(viewRoot)) {
      const area = path.slice(viewRoot.length).split('/')[0];
      const classes = coverage.areas[area];
      if (!Array.isArray(classes)) return { mode: 'full', reason: 'Shared or unmapped view' };
      for (const name of classes) selected.add(name);
    } else if (path.startsWith(testRoot)) {
      const file = path.slice(testRoot.length);
      const classes = tests.filter(test => test.file === file);
      if (coverage.sharedTestFiles.includes(file) || !classes.length ||
          classes.some(test => coverage.testBases.includes(test.name))) {
        return { mode: 'full', reason: 'Shared, removed, or unmapped XCUI test source' };
      }
      if (classes.some(({ name }) => !hosted.has(name) && !Object.hasOwn(coverage.notHosted, name))) {
        return { mode: 'full', reason: 'Unmapped XCUI class' };
      }
      for (const { name } of classes) if (hosted.has(name)) selected.add(name);
    } else {
      return { mode: 'full', reason: 'Shared iOS, tooling, or unclassified input' };
    }
  }
  if (!selected.size) return { mode: 'none', reason: 'No hosted XCUI impact' };
  return { mode: 'affected', reason: 'Mapped view or changed XCUI test source', selected };
}

function job(family, shard, classes) {
  const flags = {};
  const args = [];
  for (const name of classes) {
    if (!qualifiedName.test(name)) throw new Error(`Invalid XCUI identifier: ${name}`);
    const step = coverage.separateSteps[name];
    if (step) {
      flags[step] = true;
    } else {
      args.push(`-only-testing:${target}/${name}`);
      for (const method of coverage.notHostedMethods[name] ?? []) {
        if (!qualifiedName.test(method)) throw new Error(`Invalid XCUI method identifier: ${method}`);
        args.push(`-skip-testing:${target}/${name}/${method}`);
      }
    }
  }
  return {
    key: `${family.toLowerCase()}-${shard}`, family, shard,
    device_preference: families[family], selectors: args.join(' '),
    login: false, barcode: false, scanLifecycle: false, contentUnavailable: false,
    ...flags,
  };
}

export function selectXCUI({ event, paths, tests = inventory() }) {
  if (event === 'workflow_dispatch') return { mode: 'none', reason: 'Manual archive qualification', include: [] };
  const selection = event === 'push' ? { mode: 'full', reason: 'Development push' } : classify(paths, tests);
  if (selection.mode === 'none') return { ...selection, include: [] };
  const problems = planProblems();
  if (problems.length) throw new Error(problems.join('\n'));

  const existing = new Set(tests.map(({ name }) => name));
  const unmapped = [...existing].filter(name => !hosted.has(name) &&
    !Object.hasOwn(coverage.notHosted, name) && !coverage.testBases.includes(name));
  if (unmapped.length) console.warn('XCUI inventory changed; update the coverage manifest to pass CI tooling.');
  const include = [];
  for (const family of Object.keys(families)) {
    const supported = name => existing.has(name) && (family === 'iPad' || !coverage.iPadOnly.includes(name));
    if (selection.mode === 'full' || unmapped.length) {
      coverage.shards.forEach((shard, index) => {
        const classes = shard.filter(supported);
        if (index === coverage.shards.length - 1) classes.push(...unmapped);
        if (classes.length) include.push(job(family, index + 1, classes));
      });
    } else {
      const selected = [...hosted].filter(name => selection.selected.has(name) && supported(name));
      const dedicated = selected.filter(name => coverage.separateSteps[name]);
      const standard = selected.filter(name => !coverage.separateSteps[name]);
      // One runner can handle up to six short suites plus two separately
      // budgeted slow suites. Reuse it instead of tying PRs to legacy shards.
      const jobCount = Math.max(Math.ceil(standard.length / 6), Math.ceil(dedicated.length / 2));
      for (let index = 0; index < jobCount; index++) {
        include.push(job(family, index + 1,
          [...dedicated.slice(index * 2, index * 2 + 2), ...standard.slice(index * 6, index * 6 + 6)]));
      }
    }
  }
  return unmapped.length ? { mode: 'full', reason: 'Unmapped XCUI class', include }
    : { mode: selection.mode, reason: selection.reason, include };
}

export function prPaths(base, head, cwd = root) {
  if (![base, head].every(sha => /^[0-9a-f]{40,64}$/.test(sha ?? ''))) {
    console.error('XCUI selection: missing or invalid base/head SHA; running full coverage.');
    return null;
  }
  try {
    const git = (...args) => execFileSync('git', args, { cwd, encoding: 'utf8', maxBuffer: 32 * 1024 * 1024 });
    const bases = git('merge-base', '--all', base, head).trim().split('\n');
    if (bases.length !== 1 || !bases[0]) throw new Error('Expected exactly one merge base');
    const paths = git('diff', '--name-only', '--no-renames', '-z', bases[0], head, '--');
    if (paths && !paths.endsWith('\0')) throw new Error('Incomplete changed path stream');
    return paths ? paths.slice(0, -1).split('\0') : [];
  } catch (error) {
    console.error(`XCUI selection: ${error.message}; running full coverage.`);
    return null;
  }
}

function main() {
  if (process.argv[2] === '--verify-handoff') {
    verifyHandoff(process.env.PLAN_RUN, process.env.PLAN_MATRIX);
    return;
  }
  const event = process.env.EVENT_NAME ?? 'pull_request';
  const paths = process.argv[2] === '--paths' ? process.argv.slice(3) :
    event === 'pull_request' ? prPaths(process.env.PR_BASE_SHA, process.env.PR_HEAD_SHA) : null;
  const { mode, reason, include } = selectXCUI({ event, paths });
  if (process.env.GITHUB_OUTPUT) {
    appendFileSync(process.env.GITHUB_OUTPUT, `run=${include.length > 0}\nmatrix=${JSON.stringify({ include })}\n`);
  }
  if (process.env.GITHUB_STEP_SUMMARY) {
    const rows = include.map(({ key, selectors, ...flags }) => {
      const dedicated = Object.entries(coverage.separateSteps).filter(([, step]) => flags[step]).map(([name]) => name);
      const standard = selectors.split(' ').filter(arg => arg.startsWith('-only-testing:')).map(arg => arg.split('/')[1]);
      return `- ${key}: ${[...dedicated, ...standard].map(name => `\`${name}\``).join(', ')}`;
    });
    appendFileSync(process.env.GITHUB_STEP_SUMMARY,
      `## XCUI: ${mode}\n\n${reason}. ${include.length} runner jobs selected.\n\n${rows.join('\n')}\n`);
  }
  console.log(JSON.stringify({ mode, reason, include }, null, 2));
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) main();
