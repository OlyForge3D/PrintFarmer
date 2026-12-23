import { execFileSync } from 'node:child_process';
import { appendFileSync, existsSync, readdirSync, readFileSync } from 'node:fs';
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
export const dedicatedSteps = {
  LoginFlowUITests: 'login',
  BarcodeIntakeMeasurementUITests: 'barcode',
  ScanSpoolLifecycleUITests: 'scanLifecycle',
  ContentUnavailableDynamicTypeUITests: 'contentUnavailable',
};
const dedicatedFlags = Object.values(dedicatedSteps);
const matrixKeys = new Set(['key', 'family', 'shard', 'device_preference', 'selectors', ...dedicatedFlags]);
const families = {
  iPhone: 'iPhone 15,iPhone 16,iPhone 17,iPhone 17 Pro,iPhone 17e',
  iPad: 'iPad Pro 13-inch (M5),iPad Pro 11-inch (M5),iPad Air 13-inch (M4),iPad Air 11-inch (M4),iPad (A16),iPad mini (A17 Pro)',
};
const qualifiedName = /^[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*$/;
const filter = /^-(only|skip)-testing:PrintFarmerUITests\/([A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)(?:\/([A-Za-z_]\w*))?$/;
const hosted = new Set(coverage.shards.flat());

function withoutSwiftTrivia(source) {
  const trivia = /\/\/[^\n]*|\/\*|(#*)("""|")/g;
  const block = /\/\*|\*\//g;
  let result = '';
  let end = 0;
  for (let match; (match = trivia.exec(source));) {
    result += source.slice(end, match.index);
    if (match[0] === '/*') {
      block.lastIndex = trivia.lastIndex;
      let depth = 1;
      while (depth) {
        const delimiter = block.exec(source);
        if (!delimiter) throw new Error('Unclosed Swift block comment in XCUI sources');
        depth += delimiter[0] === '/*' ? 1 : -1;
      }
      trivia.lastIndex = block.lastIndex;
    } else if (match[2]) {
      const closing = match[2] + match[1];
      const escape = '\\' + match[1];
      let index = trivia.lastIndex;
      while (index < source.length && !source.startsWith(closing, index)) {
        index += source.startsWith(escape, index) ? escape.length + 1 : 1;
      }
      trivia.lastIndex = Math.min(index + closing.length, source.length);
    }
    end = trivia.lastIndex;
    result += source.slice(match.index, end).replace(/[^\n]/g, ' ');
  }
  return result + source.slice(end);
}

export function swiftTestInventory(sources) {
  const declarations = [];
  const aliases = new Map();
  const extensions = new Map();
  const typeName = /[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*/.source;
  const types = new RegExp(
    String.raw`\b(class|typealias)\s+(\w+)(?:\s*<[^>{}]*>)?\s*([:=])\s*(${typeName})`, 'g');
  const extension = new RegExp(String.raw`\bextension\s+(${typeName})\s*(?=[:{]|where\b)`, 'g');
  const unqualify = name => name.split('.').at(-1).trim();
  for (const [file, source] of sources) {
    const code = withoutSwiftTrivia(source);
    for (const match of code.matchAll(types)) {
      const [, kind, name, delimiter, qualifiedBase] = match;
      const base = unqualify(qualifiedBase);
      if (kind === 'class' && delimiter === ':') {
        declarations.push({ name, base, file, methods: testMethods(code, match) });
      }
      if (kind === 'typealias' && delimiter === '=') aliases.set(name, base);
    }
    for (const match of code.matchAll(extension)) {
      const name = unqualify(match[1]);
      extensions.set(name, [...(extensions.get(name) ?? []), ...testMethods(code, match)]);
    }
  }
  for (const type of declarations) {
    const visited = new Set();
    while (aliases.has(type.base) && !visited.has(type.base)) {
      visited.add(type.base);
      type.base = aliases.get(type.base);
    }
    type.methods.push(...(extensions.get(type.name) ?? []));
  }
  const testNames = new Set([testCase]);
  // Resolve indirect XCTest inheritance across source files as well as nested bases.
  for (let size = 0; size !== testNames.size;) {
    size = testNames.size;
    for (const { name, base } of declarations) {
      if (testNames.has(base)) testNames.add(name);
    }
  }
  return declarations.filter(({ name }) => testNames.has(name));
}

function testMethods(code, declaration) {
  const start = code.indexOf('{', declaration.index + declaration[0].length);
  if (start < 0) return [];
  const token = /[{}]|\bfunc\s+(test\w+)\s*\(/g;
  token.lastIndex = start;
  const methods = [];
  let depth = 0;
  for (let match; (match = token.exec(code));) {
    if (match[0] === '{') depth++;
    else if (match[0] === '}') {
      if (--depth === 0) break;
    } else if (depth === 1) methods.push(match[1]);
  }
  return methods;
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
  for (const [area, classes] of Object.entries({ ...coverage.areas, ...coverage.features })) {
    if (classes !== 'full' && (!classes.length || classes.some(name => !hosted.has(name)))) {
      problems.push(`Invalid hosted coverage for ${area}`);
    }
  }
  for (const [path, owner] of Object.entries(coverage.paths)) {
    const classes = ownedSuites(owner);
    if (!existsSync(join(root, path)) || !Array.isArray(classes) || classes.some(name => !hosted.has(name))) {
      problems.push(`Invalid path ownership: ${path}`);
    }
  }
  for (const name of [...coverage.iPadOnly, ...Object.keys(dedicatedSteps), ...Object.keys(coverage.notHostedMethods)]) {
    if (!hosted.has(name)) problems.push(`Invalid hosted class: ${name}`);
  }
  problems.push(...captureProblems(tests));
  return problems;
}

function captureProblems(tests) {
  const problems = [];
  const byName = new Map(tests.map(test => [test.name, test]));
  for (const { name } of tests) {
    if (Object.hasOwn(coverage.notHosted, name) || coverage.testBases.includes(name)) continue;
    const methods = new Set();
    const visited = new Set();
    for (let type = byName.get(name); type && !visited.has(type.name); type = byName.get(type.base)) {
      visited.add(type.name);
      for (const method of type.methods ?? []) methods.add(method);
    }
    const excluded = coverage.notHostedMethods[name] ?? [];
    if (excluded.length && Object.hasOwn(dedicatedSteps, name)) {
      problems.push(`Capture exclusions cannot be applied to a dedicated step: ${name}`);
    }
    for (const method of excluded) {
      if (!methods.has(method)) problems.push(`Capture exclusion not found: ${name}/${method}`);
    }
    for (const method of methods) {
      if (/^testCapture[A-Z]/.test(method) && !excluded.includes(method)) {
        problems.push(`Hosted capture method not excluded: ${name}/${method}`);
      }
    }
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
  // These targets and tooling tests never run in the hosted XCUI plan.
  if (/^mobile\/(?:PrintFarmerTests|scripts\/tests|ui-coverage)\//.test(path)) return false;
  return path.startsWith('mobile/') || buildInputs.test(path) || xcuiInputs.has(path);
}

export function verifyHandoff(run, matrix) {
  const include = JSON.parse(matrix).include;
  if (!Array.isArray(include) || run !== String(include.length > 0) ||
      new Set(include.map(row => row.key)).size !== include.length ||
      include.some(row => !hasRunnableFilters(row))) {
    throw new Error('XCUI planner did not publish a consistent runnable matrix');
  }
}

function hasRunnableFilters(row) {
  if (!row || Object.keys(row).some(key => !matrixKeys.has(key)) ||
      !Object.hasOwn(families, row.family) || !Number.isInteger(row.shard) || row.shard < 1 ||
      row.key !== `${row.family.toLowerCase()}-${row.shard}` || row.device_preference !== families[row.family] ||
      typeof row.selectors !== 'string' || dedicatedFlags.some(flag => typeof row[flag] !== 'boolean')) return false;
  if (!row.selectors) return dedicatedFlags.some(flag => row[flag]);
  const parsed = row.selectors.split(' ').map(arg => {
    const match = filter.exec(arg);
    return match?.[0] === arg ? match : null;
  });
  if (parsed.some(arg => !arg)) return false;
  const included = new Set(parsed.filter(arg => arg[1] === 'only' && !arg[3] && !dedicatedSteps[arg[2]]).map(arg => arg[2]));
  return included.size > 0 && parsed.every(([, operation, name, method]) =>
    included.has(name) && !Object.hasOwn(coverage.notHosted, name) &&
    (row.family === 'iPad' || !coverage.iPadOnly.includes(name)) &&
    (operation === 'only' ? !method : coverage.notHostedMethods[name]?.includes(method))) &&
    [...included].every(name => (coverage.notHostedMethods[name] ?? []).every(method =>
      parsed.some(([, operation, suite, excluded]) => operation === 'skip' && suite === name && excluded === method)));
}

function ownedSuites(owner) {
  const owners = Array.isArray(owner) ? owner : [owner];
  const resolved = [];
  for (const name of owners) {
    const suites = Object.hasOwn(coverage.features, name) ? coverage.features[name] : coverage.areas[name];
    if (suites === 'full') return 'full';
    resolved.push(...(suites ?? [name]));
  }
  return resolved;
}

function classify(paths, tests) {
  if (paths === null) return { mode: 'full', reason: 'Change set unavailable' };
  const selected = new Set();
  for (const path of paths) {
    if (!isIOSInput(path)) continue;
    if (Object.hasOwn(coverage.paths, path)) {
      const classes = ownedSuites(coverage.paths[path]);
      if (!Array.isArray(classes) || classes.some(name => !hosted.has(name))) {
        return { mode: 'full', reason: 'Shared or unresolved path ownership' };
      }
      for (const name of classes) selected.add(name);
    } else if (path.startsWith(viewRoot)) {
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
  return { mode: 'affected', reason: 'Mapped iOS input or changed XCUI test source', selected };
}

function job(family, shard, classes) {
  const flags = {};
  const args = [];
  for (const name of classes) {
    if (!qualifiedName.test(name)) throw new Error(`Invalid XCUI identifier: ${name}`);
    const step = dedicatedSteps[name];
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

export function selectXCUI({ event, paths, fullXCUI = false, tests = inventory() }) {
  if (event === 'workflow_dispatch' && !fullXCUI) {
    return { mode: 'none', reason: 'Manual archive qualification', include: [] };
  }
  if (event !== 'pull_request' && event !== 'schedule' && event !== 'workflow_dispatch') {
    return { mode: 'none', reason: 'Event does not run XCUI', include: [] };
  }
  const selection = event === 'pull_request' ? classify(paths, tests) : {
    mode: 'full', reason: event === 'schedule' ? 'Nightly development coverage' : 'Manual full XCUI run',
  };
  if (selection.mode === 'none') return { ...selection, include: [] };
  const problems = [...planProblems(), ...captureProblems(tests)];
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
      const dedicated = selected.filter(name => dedicatedSteps[name]);
      const standard = selected.filter(name => !dedicatedSteps[name]);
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
  const { mode, reason, include } = selectXCUI({ event, paths, fullXCUI: process.env.FULL_XCUI === 'true' });
  if (process.env.GITHUB_OUTPUT) {
    appendFileSync(process.env.GITHUB_OUTPUT, `run=${include.length > 0}\nmatrix=${JSON.stringify({ include })}\n`);
  }
  if (process.env.GITHUB_STEP_SUMMARY) {
    const rows = include.map(({ key, selectors, ...flags }) => {
      const dedicated = Object.entries(dedicatedSteps).filter(([, step]) => flags[step]).map(([name]) => name);
      const standard = selectors.split(' ').filter(arg => arg.startsWith('-only-testing:')).map(arg => arg.split('/')[1]);
      return `- ${key}: ${[...dedicated, ...standard].map(name => `\`${name}\``).join(', ')}`;
    });
    appendFileSync(process.env.GITHUB_STEP_SUMMARY,
      `## XCUI: ${mode}\n\n${reason}. ${include.length} runner jobs selected.\n\n${rows.join('\n')}\n`);
  }
  console.log(JSON.stringify({ mode, reason, include }, null, 2));
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) main();
