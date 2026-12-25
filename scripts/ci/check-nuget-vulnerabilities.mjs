#!/usr/bin/env node
// Fails when `dotnet list package --vulnerable --include-transitive --format json
// --output-version 1` reports a vulnerable package of any severity (#4407). The
// command exits 0 even when it finds advisories, so CI must read its JSON.
//
// Fails closed: an unreadable report, an unexpected schema version, an empty
// project list or any reported problem (for example an unreachable vulnerability
// source) fails the scan, so a broken scan never reads as clean.
//
// Usage: check-nuget-vulnerabilities.mjs [--exceptions <file>] [--today YYYY-MM-DD] <report.json>...
//
// The exceptions file waives one advisory for one package until an expiry date:
// { "exceptions": [{ "package": "Id", "advisory": "https://github.com/advisories/GHSA-…",
//   "expires": "YYYY-MM-DD", "issue": "#123", "reason": "…" }] }
// An entry may last at most MAX_EXCEPTION_DAYS. Expired entries fail the scan.
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

export const MAX_EXCEPTION_DAYS = 90;
const DAY_MS = 24 * 60 * 60 * 1000;

// Workflow-command escaping, matching @actions/core, so report text containing
// newlines cannot end an annotation early or inject another command.
export function escapeAnnotation(value) {
  return String(value).replace(/%/g, '%25').replace(/\r/g, '%0D').replace(/\n/g, '%0A');
}

function parseDate(value) {
  if (typeof value !== 'string' || !/^\d{4}-\d{2}-\d{2}$/.test(value)) return null;
  const time = Date.parse(`${value}T00:00:00Z`);
  return Number.isNaN(time) || new Date(time).toISOString().slice(0, 10) !== value ? null : time;
}

export function parseExceptions(document, today) {
  const errors = [];
  const entries = [];
  if (!document || typeof document !== 'object' || !Array.isArray(document.exceptions)) {
    return { errors: ['exceptions file has no "exceptions" array'], entries };
  }
  const todayTime = parseDate(today);
  document.exceptions.forEach((entry, index) => {
    const label = `exception ${index + 1}`;
    const fields = ['package', 'advisory', 'expires', 'issue', 'reason'];
    const missing = fields.filter(field => typeof entry?.[field] !== 'string' || entry[field].trim() === '');
    if (missing.length > 0) {
      errors.push(`${label}: missing ${missing.join(', ')}`);
      return;
    }
    const expires = parseDate(entry.expires);
    if (expires === null) {
      errors.push(`${label} (${entry.package}): expires must be a YYYY-MM-DD date`);
      return;
    }
    if (!/^https:\/\/github\.com\/advisories\/GHSA(-[0-9a-z]{4}){3}$/.test(entry.advisory)) {
      errors.push(`${label} (${entry.package}): advisory must be a https://github.com/advisories/GHSA-… URL`);
      return;
    }
    if (!/^#\d+$/.test(entry.issue)) {
      errors.push(`${label} (${entry.package}): issue must be a tracking issue reference such as #123`);
      return;
    }
    if (expires < todayTime) {
      errors.push(`${label} (${entry.package} ${entry.advisory}) expired on ${entry.expires}; fix the package or renew the exception (${entry.issue})`);
      return;
    }
    if (expires - todayTime > MAX_EXCEPTION_DAYS * DAY_MS) {
      errors.push(`${label} (${entry.package}): expires more than ${MAX_EXCEPTION_DAYS} days from ${today}`);
      return;
    }
    entries.push({ ...entry, used: false });
  });
  return { errors, entries };
}

export function findVulnerabilities(report) {
  if (!report || typeof report !== 'object' || !Array.isArray(report.projects)) {
    return { errors: ['report has no "projects" array'], findings: [] };
  }
  const errors = [];
  if (report.version !== 1) errors.push(`unexpected report version ${JSON.stringify(report.version)}; expected 1`);
  if (report.projects.length === 0) errors.push('report lists no projects');
  for (const problem of report.problems ?? []) {
    errors.push(`${problem.project ?? 'scan'}: ${problem.level ?? 'problem'}: ${problem.text ?? JSON.stringify(problem)}`);
  }
  const findings = [];
  for (const project of report.projects) {
    for (const framework of project.frameworks ?? []) {
      for (const kind of ['topLevelPackages', 'transitivePackages']) {
        for (const pkg of framework[kind] ?? []) {
          for (const vulnerability of pkg.vulnerabilities ?? []) {
            findings.push({
              project: project.path,
              framework: framework.framework,
              transitive: kind === 'transitivePackages',
              id: pkg.id,
              version: pkg.resolvedVersion,
              severity: vulnerability.severity,
              advisory: vulnerability.advisoryurl,
            });
          }
        }
      }
    }
  }
  return { errors, findings };
}

function parseArgs(argv) {
  const options = { reports: [], exceptions: null, today: new Date().toISOString().slice(0, 10) };
  for (let index = 0; index < argv.length; index++) {
    const arg = argv[index];
    if (arg === '--exceptions' || arg === '--today') {
      const value = argv[++index];
      if (value === undefined) throw new Error(`${arg} needs a value`);
      options[arg.slice(2)] = value;
    } else if (arg.startsWith('--')) {
      throw new Error(`unknown option ${arg}`);
    } else {
      options.reports.push(arg);
    }
  }
  if (options.reports.length === 0) throw new Error('at least one report file is required');
  if (parseDate(options.today) === null) throw new Error('--today must be a YYYY-MM-DD date');
  return options;
}

function readJson(path, what) {
  try {
    return { value: JSON.parse(readFileSync(path, 'utf8')) };
  } catch (error) {
    return { error: `cannot read ${what} ${path}: ${error.message}` };
  }
}

export function main(argv) {
  let options;
  try {
    options = parseArgs(argv);
  } catch (error) {
    console.error(`usage: check-nuget-vulnerabilities.mjs [--exceptions <file>] <report.json>... (${error.message})`);
    return 2;
  }

  const errors = [];
  const warnings = [];
  let exceptions = [];
  if (options.exceptions) {
    const read = readJson(options.exceptions, 'exceptions file');
    if (read.error) {
      errors.push(read.error);
    } else {
      const parsed = parseExceptions(read.value, options.today);
      errors.push(...parsed.errors);
      exceptions = parsed.entries;
    }
  }

  let projectCount = 0;
  const findings = [];
  for (const path of options.reports) {
    const read = readJson(path, 'vulnerability report');
    if (read.error) {
      errors.push(read.error);
      continue;
    }
    const result = findVulnerabilities(read.value);
    errors.push(...result.errors.map(message => `${path}: ${message}`));
    findings.push(...result.findings);
    projectCount += Array.isArray(read.value?.projects) ? read.value.projects.length : 0;
  }

  let blocking = 0;
  for (const f of findings) {
    const scope = f.transitive ? 'transitive' : 'direct';
    const text = `${f.severity} ${f.id} ${f.version} (${scope}, ${f.framework}) in ${f.project}: ${f.advisory}`;
    const waiver = exceptions.find(entry => entry.package.toLowerCase() === String(f.id).toLowerCase() &&
      entry.advisory.toLowerCase() === String(f.advisory).toLowerCase());
    if (waiver) {
      waiver.used = true;
      warnings.push(`${text} (waived until ${waiver.expires}, ${waiver.issue})`);
    } else {
      blocking++;
      console.error(`::error::${escapeAnnotation(text)}`);
    }
  }
  for (const entry of exceptions.filter(item => !item.used)) {
    warnings.push(`exception for ${entry.package} ${entry.advisory} matched nothing; remove it (${entry.issue})`);
  }
  for (const message of warnings) console.error(`::warning::${escapeAnnotation(message)}`);
  for (const message of errors) console.error(`::error::${escapeAnnotation(`NuGet vulnerability scan: ${message}`)}`);

  if (blocking > 0 || errors.length > 0) {
    console.error(`NuGet vulnerability scan failed: ${blocking} vulnerable package reference(s), ${errors.length} scan error(s). See docs/CI.md#nuget-vulnerability-scan.`);
    return 1;
  }
  console.log(`NuGet vulnerability scan: ${projectCount} project(s), no unwaived vulnerable packages.`);
  return 0;
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  process.exitCode = main(process.argv.slice(2));
}
