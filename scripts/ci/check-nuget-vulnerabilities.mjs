#!/usr/bin/env node
// Fails when `dotnet list package --vulnerable --include-transitive --format json`
// reports a vulnerable package (#4407). The command itself exits 0 even when it
// finds High or Critical advisories, so CI must read its JSON output instead.
// Unreadable output, an empty project list and reported problems (for example an
// unreachable vulnerability source) also fail, so a broken scan never reads as clean.
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

export function findVulnerabilities(report) {
  if (!report || typeof report !== 'object' || !Array.isArray(report.projects)) {
    return { errors: ['report has no "projects" array'], findings: [] };
  }
  const errors = [];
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

function main(path) {
  if (!path) {
    console.error('usage: check-nuget-vulnerabilities.mjs <dotnet-list-package.json>');
    return 2;
  }
  let report;
  try {
    report = JSON.parse(readFileSync(path, 'utf8'));
  } catch (error) {
    console.error(`::error::Cannot read vulnerability report ${path}: ${error.message}`);
    return 1;
  }
  const { errors, findings } = findVulnerabilities(report);
  for (const message of errors) console.error(`::error::NuGet vulnerability scan: ${message}`);
  for (const f of findings) {
    const scope = f.transitive ? 'transitive' : 'direct';
    console.error(`::error::${f.severity} ${f.id} ${f.version} (${scope}, ${f.framework}) in ${f.project}: ${f.advisory}`);
  }
  if (errors.length > 0 || findings.length > 0) {
    console.error(`NuGet vulnerability scan failed: ${findings.length} vulnerable package reference(s), ${errors.length} scan error(s).`);
    return 1;
  }
  console.log(`NuGet vulnerability scan: ${report.projects.length} project(s), no vulnerable packages.`);
  return 0;
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  process.exitCode = main(process.argv[2]);
}
