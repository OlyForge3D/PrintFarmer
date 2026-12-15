import assert from 'node:assert/strict';
import { readdir, readFile } from 'node:fs/promises';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import yaml from 'js-yaml';
import './test-reviewer-dispatch.mjs';
import { gitMergeFile } from '../git-merge-file.mjs';
import * as gateModule from '../squad-verdict-gate.mjs';
import {
  canAutoScope,
  changedPathsFromFiles,
  classifyChangeScope,
  collectVerdicts,
  designReviewer,
  diffFingerprint,
  evaluateGate,
  fullGateFiles,
  fullGatePrefixes,
  hasAdminAccess,
  hasSquadScopeLabel,
  hasWriteAccess,
  isCarriedAcrossSync,
  isCleanThreeWayMerge,
  maxContentVerifiedPathsPerMerge,
  mergePathsNeedingContentProof,
  normalizeMember,
  parseVerdictComment,
  resolveAuthorMembers,
  rosterFromLabels,
} from '../squad-verdict-gate.mjs';

const repositoryRoot = path.resolve(
  path.dirname(fileURLToPath(import.meta.url)),
  '..', '..', '..',
);
const headSha = 'a'.repeat(40);
const staleSha = 'b'.repeat(40);
const roster = rosterFromLabels([
  'squad:🔍 bishop', 'squad:🔍 hicks', 'squad:🔍 vasquez',
  'squad:⚙️ parker', 'squad:🏗️ dallas', 'priority:p1',
]);
const designRoster = new Set([...roster, designReviewer]);
const uiPath = 'src/Web/ReactApp/src/components/PrinterCard.tsx';

function comment(reviewer, verdict, sha = headSha, overrides = {}) {
  return {
    id: Math.floor(Math.random() * 1e6),
    body: [
      '<!-- squad-verdict -->',
      `Squad-Reviewer: ${reviewer}`,
      `Squad-Verdict: ${verdict}`,
      `Squad-Head-SHA: ${sha}`,
    ].join('\n'),
    user: { login: 'jpapiez' },
    author_association: 'OWNER',
    squadWriteAccess: true,
    created_at: '2026-08-08T01:00:00Z',
    updated_at: '2026-08-08T01:00:00Z',
    ...overrides,
  };
}

function gate(overrides = {}) {
  return evaluateGate({
    headSha,
    changedPaths: ['src/Web/ReactApp/e2e/emulator/cameras.spec.ts'],
    comments: [],
    reviews: [],
    roster,
    authorMembers: new Set(['parker']),
    authorSource: 'squad: label on linked issue',
    // Scope defaults to in-scope here so each test exercises the review logic;
    // the out-of-scope path has its own dedicated tests below.
    squadLabeled: true,
    ...overrides,
  });
}

function uiGate(overrides = {}) {
  return gate({ changedPaths: [uiPath], roster: designRoster, ...overrides });
}

test('UI review is additive: code alone, design alone, and neither cannot pass', () => {
  for (const comments of [
    [],
    [comment('bishop', 'APPROVE')],
    [comment(designReviewer, 'APPROVE')],
  ]) {
    const result = uiGate({ comments });
    assert.equal(result.passed, false);
    assert.equal(result.requiredCount, 2);
    assert.match(result.description, /^BLOCKED/);
  }
  const result = uiGate({
    comments: [comment('bishop', 'APPROVE'), comment(designReviewer, 'APPROVE')],
  });
  assert.equal(result.passed, true);
  assert.equal(result.designRequired, true);
  assert.deepEqual(result.approvals, ['bishop', designReviewer]);
});

test('high-risk UI requires two code approvals plus dedicated design evidence', () => {
  const input = {
    changedPaths: ['src/Web/ReactApp/src/features/admin/NewSettings.tsx'],
    comments: [comment('bishop', 'APPROVE'), comment(designReviewer, 'APPROVE')],
  };
  assert.equal(uiGate(input).passed, false);
  const result = uiGate({ ...input, comments: [...input.comments, comment('hicks', 'APPROVE')] });
  assert.equal(result.passed, true);
  assert.equal(result.requiredCount, 3);
  assert.deepEqual(result.requiredMembers, ['bishop', 'hicks', 'vasquez', designReviewer]);
});

test('design artifacts and shared path policy require design evidence rather than bypassing UI scope', () => {
  for (const changedPath of [
    'DESIGN.md', '.impeccable/config.json', 'scripts/design/ui-paths.mjs',
    'scripts/ci/squad-verdict-gate.mjs', 'scripts/ci/verify-squad-verdict.mjs',
    '.github/workflows/squad-review-verdict.yml', '.github/copilot-instructions.md',
  ]) {
    const input = {
      changedPaths: [changedPath],
      comments: [comment('bishop', 'APPROVE'), comment('hicks', 'APPROVE')],
    };
    assert.match(uiGate(input).description, /missing exact-head design-reviewer/, changedPath);
    assert.equal(uiGate({
      ...input, comments: [...input.comments, comment(designReviewer, 'APPROVE')],
    }).passed, true, changedPath);
  }
});

test('missing, stale, rejected and unauthenticated UI design reviews are explicit blockers', () => {
  const code = [comment('bishop', 'APPROVE')];
  for (const [design, expected] of [
    [undefined, /missing exact-head design-reviewer/],
    [comment(designReviewer, 'APPROVE', staleSha), /design-reviewer stale/],
    [comment(designReviewer, 'REQUEST_CHANGES'), /REQUEST_CHANGES.*design-reviewer/],
    [comment(designReviewer, 'APPROVE', headSha, { squadWriteAccess: false }),
      /design-reviewer has no authenticated/],
  ]) {
    const result = uiGate({ comments: [...code, ...(design ? [design] : [])] });
    assert.equal(result.passed, false);
    assert.match(result.description, expected);
    assert.ok(result.description.length <= 140);
  }
});

test('design reviews never carry, but code sync evidence can combine with fresh design evidence', () => {
  for (const verdict of ['APPROVE', 'REQUEST_CHANGES']) {
    const staleDesign = comment(designReviewer, verdict, staleSha);
    const input = {
      carriedShas: new Set([staleSha]),
      comments: [comment('bishop', 'APPROVE', staleSha), staleDesign],
    };
    assert.equal(uiGate(input).passed, false);
    assert.equal(collectVerdicts([staleDesign], headSha, input).current.size, 0);
    const result = uiGate({
      ...input, comments: [...input.comments, comment(designReviewer, 'APPROVE')],
    });
    assert.equal(result.passed, true);
    assert.deepEqual(result.carried, ['bishop']);
    assert.match(result.description, /carried across sync/);
    assert.ok(result.description.length <= 140);
  }
});

test('stale design comments never erase live design rejection', () => {
  const result = uiGate({
    carriedShas: new Set([staleSha]),
    comments: [
      comment('bishop', 'APPROVE'),
      comment(designReviewer, 'REQUEST_CHANGES'),
      comment(designReviewer, 'APPROVE', staleSha, { updated_at: '2026-08-09T01:00:00Z' }),
    ],
  });
  assert.equal(result.passed, false);
  assert.match(result.description, /REQUEST_CHANGES.*design-reviewer/);
});

test('design evidence requires a rostered identity and cannot self-review', () => {
  assert.equal(uiGate({
    roster,
    comments: [comment('bishop', 'APPROVE'), comment(designReviewer, 'APPROVE')],
  }).passed, false);
  assert.match(uiGate({
    authorMembers: new Set([designReviewer]),
    comments: [comment('bishop', 'APPROVE')],
  }).description, /design-reviewer is the PR author/);
  assert.deepEqual([...resolveAuthorMembers({
    branchName: 'squad/3704-design-reviewer-ui', roster: designRoster,
  }).members], [designReviewer]);
});

test('owner overrides preserve design dissent and dedicated shortfall, even with extra code approvals', () => {
  const owner = comment('jpapiez', 'APPROVE', headSha, { squadAdminOverride: true });
  for (const design of [undefined, comment(designReviewer, 'REQUEST_CHANGES')]) {
    const result = uiGate({
      changedPaths: ['src/Web/ReactApp/src/features/admin/NewSettings.tsx'],
      comments: [
        owner, ...['bishop', 'hicks', 'vasquez'].map((member) => comment(member, 'APPROVE')),
        ...(design ? [design] : []),
      ],
    });
    assert.equal(result.passed, true);
    assert.equal(result.missingApprovals, 1);
    assert.deepEqual(result.dissent, design ? [designReviewer] : []);
    assert.match(result.description, /short=1/);
    assert.ok(result.description.length <= 140);
  }
  assert.equal(uiGate({
    authorMembers: new Set([designReviewer]), comments: [owner],
  }).passed, true);
});

test('non-UI and non-squad behavior is unchanged by the additional design requirement', () => {
  const result = gate({
    changedPaths: ['docs/ARCHITECTURE.md'],
    roster: designRoster,
    comments: [comment('bishop', 'APPROVE')],
  });
  assert.equal(result.passed, true);
  assert.equal(result.designRequired, false);
  assert.equal(result.requiredCount, 1);
  assert.equal(uiGate({ squadLabeled: false }).scope, 'out-of-scope');
});

test('rename scope includes old UI paths and unavailable or truncated file lists fail closed', () => {
  const files = [{ filename: 'archive/PrinterCard.txt', previous_filename: uiPath, status: 'renamed' }];
  const changedPaths = changedPathsFromFiles(files, 1);
  assert.equal(uiGate({ changedPaths, comments: [comment('bishop', 'APPROVE')] }).passed, false);
  assert.equal(uiGate({ changedPaths, comments: [
    comment('bishop', 'APPROVE'), comment('hicks', 'APPROVE'), comment(designReviewer, 'APPROVE'),
  ] }).passed, true);
  for (const [data, count] of [
    [files, 2], [files, undefined], [[], 0], [undefined, 1],
    [[{ filename: 'archive/PrinterCard.txt', status: 'renamed' }], 1],
    [[{ filename: undefined }], 1],
    [[{ filename: 'README.md' }, { filename: 'README.md' }], 2],
    [Array.from({ length: 3000 }, () => ({ filename: 'README.md' })), 3000],
  ]) {
    assert.throws(() => changedPathsFromFiles(data, count), /unavailable or incomplete/);
  }
});

test('privileged workflow posts a blocking status on failed or incomplete PR file lookup', async () => {
  const workflow = yaml.load(await readFile(
    path.join(repositoryRoot, '.github', 'workflows', 'squad-review-verdict.yml'), 'utf8',
  ));
  const source = workflow.jobs.record.steps.find((step) => step.with?.script)?.with.script;
  const script = source.slice(source.indexOf('const prNumberInput ='))
    .replace("String(process.env.PR_NUMBER ?? '')", "'3704'");
  const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
  const execute = new AsyncFunction('github', 'core', 'context', 'gate', script);
  for (const mode of ['api-failure', 'truncated', 'malformed-rename']) {
    const statuses = [];
    const pull = {
      state: 'open', labels: [{ name: 'squad' }], changed_files: 2,
      head: { sha: headSha, ref: 'squad/3704-ui', repo: { full_name: 'OlyForge3D/PrintFarmer' } },
    };
    const labels = () => {};
    const comments = () => {};
    const files = () => {};
    const github = {
      rest: {
        pulls: { get: async () => ({ data: pull }), listFiles: files },
        issues: { listLabelsForRepo: labels, listComments: comments },
        repos: { createCommitStatus: async (status) => statuses.push(status) },
      },
      graphql: async () => ({ repository: { pullRequest: { closingIssuesReferences: { nodes: [] } } } }),
      paginate: async (method) => {
        if (method === labels) return [];
        if (method === comments) return [];
        if (method === files) {
          if (mode === 'api-failure') throw new Error('rate limited');
          if (mode === 'malformed-rename') {
            pull.changed_files = 1;
            return [{ filename: 'archive/UI.txt', status: 'renamed' }];
          }
          return [{ filename: 'README.md', status: 'modified' }];
        }
        throw new Error('Unexpected API access');
      },
    };
    await execute(github, {
      warning: () => {}, notice: () => {}, setFailed: (message) => assert.fail(message),
    }, {
      repo: { owner: 'OlyForge3D', repo: 'PrintFarmer' }, serverUrl: 'https://github.com', runId: 1,
    }, gateModule);
    assert.equal(statuses.length, 1, mode);
    assert.equal(statuses[0].state, 'failure', mode);
    assert.equal(statuses[0].sha, headSha, mode);
    assert.match(statuses[0].description, /BLOCKED.*scope or review evidence unavailable\/incomplete/, mode);
    assert.ok(statuses[0].description.length <= 140);
  }
});

test('new privileged workflow with old trusted gate enforces conservative exact-head bootstrap evidence', async () => {
  const workflow = yaml.load(await readFile(
    path.join(repositoryRoot, '.github', 'workflows', 'squad-review-verdict.yml'), 'utf8',
  ));
  const source = workflow.jobs.record.steps.find((step) => step.with?.script)?.with.script;
  const script = source.slice(source.indexOf('const prNumberInput ='))
    .replace("String(process.env.PR_NUMBER ?? '')", "'3705'");
  const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
  const execute = new AsyncFunction('github', 'core', 'context', 'gate', script);
  const legacyGate = {
    ...gateModule,
    changedPathsFromFiles: undefined,
    designEvidenceVersion: undefined,
    designReviewer: undefined,
    evaluateGate: (input) => gateModule.evaluateGate({
      ...input, changedPaths: ['scripts/ci/gh-api.mjs'],
    }),
  };
  const code = ['bishop', 'hicks'].map((member) => comment(member, 'APPROVE'));
  const owner = comment('jpapiez', 'APPROVE', headSha);
  for (const scenario of [
    { name: 'code only', comments: code, state: 'failure', pattern: /trusted UI policy not deployed/ },
    { name: 'design only', comments: [comment(designReviewer, 'APPROVE')], state: 'failure', pattern: /no review recorded/ },
    { name: 'combined', comments: [...code, comment(designReviewer, 'APPROVE')], state: 'success', pattern: /REVIEWED.*design-reviewer/ },
    { name: 'stale design', comments: [...code, comment(designReviewer, 'APPROVE', staleSha)], state: 'failure', pattern: /exact-head design-reviewer approval required/ },
    { name: 'design dissent', comments: [...code, comment(designReviewer, 'REQUEST_CHANGES')], state: 'failure', pattern: /REQUEST_CHANGES.*design-reviewer/ },
    { name: 'unresolved design permission', comments: [...code, comment(designReviewer, 'APPROVE', headSha, { user: { login: 'unresolved' } })], state: 'failure', pattern: /exact-head design-reviewer approval required/ },
    { name: 'owner missing design', comments: [...code, owner], state: 'success', pattern: /APPROVE \(owner\).*dissent=0; short=1/ },
    { name: 'owner design dissent', comments: [...code, owner, comment(designReviewer, 'REQUEST_CHANGES')], state: 'success', pattern: /APPROVE \(owner\).*dissent=1; short=1/ },
    { name: 'design author', author: designReviewer, comments: [...code, comment(designReviewer, 'APPROVE')], state: 'failure', pattern: /design-reviewer is the PR author/ },
    { name: 'truncated files', changedFiles: 2, comments: [...code, owner], state: 'failure', pattern: /scope or review evidence unavailable\/incomplete/ },
  ]) {
    const statuses = [];
    const warnings = [];
    const listLabels = () => {};
    const listComments = () => {};
    const listFiles = () => {};
    const listReviews = () => {};
    const github = {
      rest: {
        pulls: {
          get: async () => ({ data: {
            state: 'open', labels: [{ name: 'squad' }], changed_files: scenario.changedFiles ?? 1,
            body: `Squad-Author: ${scenario.author ?? 'parker'}`,
            head: { sha: headSha, ref: 'squad/3705-ui', repo: { full_name: 'OlyForge3D/PrintFarmer' } },
          } }),
          listFiles, listReviews,
        },
        issues: { listLabelsForRepo: listLabels, listComments },
        repos: {
          createCommitStatus: async (status) => statuses.push(status),
          getCollaboratorPermissionLevel: async ({ username }) => {
            if (username === 'unresolved') throw new Error('permission unavailable');
            return { data: { permission: 'admin' } };
          },
        },
      },
      graphql: async () => ({ repository: { pullRequest: { closingIssuesReferences: { nodes: [] } } } }),
      paginate: async (method) => {
        if (method === listLabels) return [...designRoster].map((member) => ({ name: `squad:${member}` }));
        if (method === listComments) return scenario.comments;
        if (method === listFiles) return [{ filename: uiPath, status: 'modified' }];
        if (method === listReviews) return [];
        throw new Error('Unexpected API access');
      },
    };
    await execute(github, {
      warning: (message) => warnings.push(message), notice: () => {},
      setFailed: (message) => assert.fail(message),
    }, {
      repo: { owner: 'OlyForge3D', repo: 'PrintFarmer' }, serverUrl: 'https://github.com', runId: 1,
    }, legacyGate);
    assert.equal(statuses.length, 1, scenario.name);
    assert.equal(statuses[0].state, scenario.state, scenario.name);
    assert.match(statuses[0].description, scenario.pattern, scenario.name);
    assert.ok(statuses[0].description.length <= 140, scenario.name);
    if (!scenario.changedFiles) {
      assert.ok(warnings.some((message) => /no sync carry.*source-review evidence/.test(message)), scenario.name);
    }
  }
});

test('normalizes emoji-decorated squad identities', () => {
  assert.equal(normalizeMember('squad:🔍 Bishop'), 'bishop');
  assert.equal(normalizeMember('Bishop'), 'bishop');
  assert.equal(normalizeMember('🔍'), undefined);
  assert.ok(roster.has('vasquez'));
  assert.ok(!roster.has('p1'));
});

test('parses a canonical verdict comment', () => {
  const record = parseVerdictComment(comment('Bishop', 'APPROVE'));
  assert.equal(record.reviewer, 'bishop');
  assert.equal(record.verdict, 'APPROVE');
  assert.equal(record.headSha, headSha);
  assert.equal(record.trusted, true);
});

test('normalizes REJECT and CHANGES_REQUESTED to REQUEST_CHANGES', () => {
  for (const alias of ['REJECT', 'CHANGES_REQUESTED', 'request_changes']) {
    assert.equal(parseVerdictComment(comment('hicks', alias)).verdict, 'REQUEST_CHANGES');
  }
});

test('ignores a comment carrying two different verdicts', () => {
  const ambiguous = comment('bishop', 'APPROVE');
  ambiguous.body += '\nSquad-Verdict: REQUEST_CHANGES';
  assert.equal(parseVerdictComment(ambiguous), undefined);
});

test('requires the squad-verdict marker', () => {
  const unmarked = comment('bishop', 'APPROVE');
  unmarked.body = unmarked.body.replace('<!-- squad-verdict -->', 'Looks good:');
  assert.equal(parseVerdictComment(unmarked), undefined);
});

test('a fenced example of the format is not a binding verdict', () => {
  const illustration = comment('bishop', 'APPROVE');
  illustration.body = [
    'Record verdicts like this:',
    '```text',
    '<!-- squad-verdict -->',
    'Squad-Reviewer: bishop',
    'Squad-Verdict: APPROVE',
    `Squad-Head-SHA: ${headSha}`,
    '```',
  ].join('\n');
  assert.equal(parseVerdictComment(illustration), undefined);
});

test('a verbatim quote-reply of a verdict is not a fresh verdict', () => {
  const quoted = comment('bishop', 'APPROVE');
  quoted.body = quoted.body.split('\n').map((line) => `> ${line}`).join('\n') +
    '\n\nAgreed.';
  assert.equal(parseVerdictComment(quoted), undefined);
});

test('a repeated field is ambiguous even when the values agree', () => {
  const doubled = comment('bishop', 'APPROVE');
  doubled.body += '\nSquad-Verdict: APPROVE';
  assert.equal(parseVerdictComment(doubled), undefined);
});

test('fields hidden in an HTML comment are not a record', () => {
  // Such a comment renders as two innocuous sentences on GitHub. Counting it
  // would break the audit-trail property: a human reading the thread could not
  // see the evidence the gate used.
  const hidden = comment('bishop', 'APPROVE');
  hidden.body = [
    'Thanks, looks fine to me!',
    '<!-- squad-verdict -->',
    '<!--',
    'Squad-Reviewer: bishop',
    'Squad-Verdict: APPROVE',
    `Squad-Head-SHA: ${headSha}`,
    '-->',
    'Nothing to see here.',
  ].join('\n');
  assert.equal(parseVerdictComment(hidden), undefined);
});

test('an unterminated fence hides its contents, matching how GitHub renders it', () => {
  const unterminated = comment('bishop', 'APPROVE');
  unterminated.body = ['Here is the format:', '```text', unterminated.body].join('\n');
  assert.equal(parseVerdictComment(unterminated), undefined);
});

test('drops verdicts from accounts without repository write access', () => {
  // author_association alone is not a permission level: GitHub reports MEMBER
  // for any organisation member and COLLABORATOR for read-only collaborators.
  const readOnlyMember = comment('bishop', 'APPROVE', headSha, {
    author_association: 'MEMBER', user: { login: 'org-member' },
    squadWriteAccess: false,
  });
  assert.equal(parseVerdictComment(readOnlyMember).trusted, false);
  assert.equal(collectVerdicts([readOnlyMember], headSha).current.size, 0);
});

test('only write or better may record a review, and lookups fail closed', () => {
  // Both repositories are public: any GitHub user can comment on a PR with no
  // permission at all, and a non-collaborator resolves to `read`.
  for (const permission of ['admin', 'maintain', 'write', 'push']) {
    assert.equal(hasWriteAccess(permission), true, permission);
  }
  for (const permission of [
    'read', 'triage', 'none', '', 'ADMIN', 'Write', 'unresolved',
    undefined, null, 0, {}, [], NaN, true,
  ]) {
    assert.equal(hasWriteAccess(permission), false, String(permission));
  }
  // The owner override needs admin specifically, not merely write.
  assert.equal(hasAdminAccess('admin'), true);
  for (const permission of ['maintain', 'write', 'push', 'read', 'unresolved', undefined]) {
    assert.equal(hasAdminAccess(permission), false, String(permission));
  }
});

test('an outsider on a public repo cannot forge a review record', () => {
  // The attack this closes: a stranger opens a PR, posts a canonical APPROVE
  // comment at the current head, and Ralph merges it unattended using the
  // owner's write access.
  const outsiders = ['bishop', 'hicks', 'vasquez'].map((member) =>
    comment(member, 'APPROVE', headSha, {
      user: { login: 'drive-by-stranger' },
      author_association: 'NONE',
      // Models the live permission lookup returning `read`, which is what a
      // non-collaborator resolves to on a public repository.
      squadWriteAccess: hasWriteAccess('read'),
    }));
  const result = gate({ comments: outsiders });
  assert.equal(result.state, 'failure');
  assert.match(result.description, /^BLOCKED @ /);
  assert.match(result.description, /no authenticated review/);
  assert.ok(result.notes.some((note) => note.includes('could not be authenticated')));
});

test('an unresolvable permission lookup fails closed rather than open', () => {
  const unresolved = comment('bishop', 'APPROVE', headSha, {
    user: { login: 'rate-limited-user' },
    // Models the workflow's catch path: the lookup threw or returned an
    // unexpected shape, so no write access could be established.
    squadWriteAccess: hasWriteAccess('unresolved'),
  });
  const { current, unauthenticated } = collectVerdicts([unresolved], headSha);
  assert.equal(current.size, 0);
  assert.equal(unauthenticated.length, 1);
  assert.equal(gate({
    changedPaths: ['docs/ARCHITECTURE.md'], comments: [unresolved],
  }).state, 'failure');
});

test('identity comes from the account, never from the comment text', () => {
  // A comment merely *claiming* to be the owner is not the owner. The override
  // flag is set by the workflow from the API-supplied login plus an admin
  // permission lookup, so text alone can never trigger it.
  const impostor = comment('jpapiez', 'APPROVE', headSha, {
    user: { login: 'not-jpapiez' },
    author_association: 'NONE',
    squadWriteAccess: hasWriteAccess('read'),
  });
  const parsed = parseVerdictComment(impostor);
  assert.equal(parsed.commenter, 'not-jpapiez');
  assert.equal(parsed.trusted, false);
  assert.equal(parsed.isSelfDeclaredAdmin, false);
  assert.equal(gate({ comments: [impostor] }).state, 'failure');
});

test('drops verdicts from untrusted commenters', () => {
  const outsider = comment('bishop', 'APPROVE', headSha, {
    author_association: 'NONE', user: { login: 'drive-by' },
    squadWriteAccess: false,
  });
  assert.equal(collectVerdicts([outsider], headSha).current.size, 0);
});

test('keeps only the newest verdict per reviewer', () => {
  const older = comment('bishop', 'APPROVE', headSha, {
    updated_at: '2026-08-08T01:00:00Z',
  });
  const newer = comment('bishop', 'REQUEST_CHANGES', headSha, {
    updated_at: '2026-08-08T02:00:00Z',
  });
  const { current } = collectVerdicts([older, newer], headSha);
  assert.equal(current.get('bishop').verdict, 'REQUEST_CHANGES');
});

test('a stale verdict cannot erase a live rejection from the same reviewer', () => {
  const rejection = comment('bishop', 'REQUEST_CHANGES', headSha, {
    updated_at: '2026-08-08T01:00:00Z',
  });
  const staleApproval = comment('bishop', 'APPROVE', staleSha, {
    updated_at: '2026-08-08T03:00:00Z',
  });
  const { current, stale } = collectVerdicts([rejection, staleApproval], headSha);
  assert.equal(current.get('bishop').verdict, 'REQUEST_CHANGES');
  assert.equal(stale.length, 0);

  const result = gate({
    changedPaths: ['docs/ARCHITECTURE.md'],
    comments: [rejection, staleApproval, comment('hicks', 'APPROVE')],
  });
  assert.equal(result.state, 'failure');
  assert.match(result.description, /^REQUEST_CHANGES @ .* by bishop$/);
});

test('accepts a single eligible approval for a standard code change', () => {
  const result = gate({
    comments: [comment('bishop', 'APPROVE')],
  });
  assert.equal(result.state, 'success');
  assert.equal(
    result.description,
    `REVIEWED (self-attested) @ ${headSha.slice(0, 12)} by bishop`,
  );
  assert.ok(
    result.notes.some((note) => note.includes('not independent review')),
    'the record must state that it is not independent review',
  );
});

test('requires two panel approvals for a high-risk change', () => {
  const result = gate({
    changedPaths: ['src/migrations/Farm.Migrations.PostgreSQL/Migrations/AddRole.cs'],
    comments: [comment('bishop', 'APPROVE')],
  });
  assert.equal(result.state, 'failure');
  assert.match(result.description, /have 1\/2, choose hicks\+vasquez/);
});

test('any two distinct eligible panel approvals satisfy high-risk review', () => {
  for (const pair of [['bishop', 'hicks'], ['bishop', 'vasquez'], ['hicks', 'vasquez']]) {
    const result = gate({
      changedPaths: ['scripts/ci/gh-api.mjs'],
      comments: pair.map((member) => comment(member, 'APPROVE')),
    });
    assert.equal(result.passed, true, pair.join('+'));
    assert.equal(result.requiredCount, 2);
    assert.deepEqual(result.approvals, pair);
    assert.deepEqual(result.requiredMembers, ['bishop', 'hicks', 'vasquez']);
  }
});

test('duplicates, outsiders, non-panel members, stale and unauthenticated records cannot fill the quorum', () => {
  for (const extra of [
    comment('bishop', 'APPROVE'),
    comment('dallas', 'APPROVE'),
    comment('nostromo', 'APPROVE'),
    comment('hicks', 'APPROVE', staleSha),
    comment('hicks', 'APPROVE', headSha, { squadWriteAccess: false }),
  ]) {
    const result = gate({
      changedPaths: ['scripts/ci/gh-api.mjs'],
      comments: [comment('bishop', 'APPROVE'), extra],
    });
    assert.equal(result.passed, false);
    assert.deepEqual(result.approvals, ['bishop']);
  }
});

test('a third or other roster reviewer rejection blocks the pair until that reviewer clears it', () => {
  for (const rejector of ['vasquez', 'dallas']) {
    const comments = [
      comment('bishop', 'APPROVE'),
      comment('hicks', 'APPROVE'),
      comment(rejector, 'REQUEST_CHANGES'),
    ];
    const input = { changedPaths: ['scripts/ci/gh-api.mjs'], comments };
    assert.equal(gate(input).passed, false);
    comments.push(comment(rejector, 'APPROVE', headSha, {
      updated_at: '2026-08-08T02:00:00Z',
    }));
    assert.equal(gate(input).passed, true);
  }
});

test('a proven pure-sync pair counts but its carried rejection still blocks', () => {
  const input = {
    changedPaths: ['scripts/ci/gh-api.mjs'],
    comments: [comment('bishop', 'APPROVE', staleSha), comment('hicks', 'APPROVE')],
    carriedShas: new Set([staleSha]),
  };
  assert.equal(gate(input).passed, true);
  assert.deepEqual(gate(input).carried, ['bishop']);
  input.comments.push(comment('vasquez', 'REQUEST_CHANGES', staleSha));
  assert.equal(gate(input).passed, false);
});

test('rejects verdicts pinned to a stale SHA', () => {
  const result = gate({
    comments: [
      comment('bishop', 'APPROVE', staleSha),
      comment('hicks', 'APPROVE', staleSha),
      comment('vasquez', 'APPROVE', staleSha),
    ],
  });
  assert.equal(result.state, 'failure');
  assert.equal(result.stale.length, 3);
  assert.match(result.reason, /every recorded review is stale/);
  assert.match(result.description, /^BLOCKED @ /);
});

// --- Sync carry-forward exemption (issue #1633, "Option A") ----------------
//
// A record at an old head SHA stays valid at the new head when (1) the old
// SHA is a strict ancestor of the new head, (2) the PR's own diff against the
// base branch is unchanged between the old SHA and the new head (identical
// compare entries, except base-overlapping files content-verified as a clean
// three-way merge, issue #2801), AND (3) every commit introduced since review that isn't already
// reachable from base is a clean two-parent merge introducing nothing beyond
// merging its own two parents (proven via `compare(parent1...parent2)` — see
// below, NOT "content-empty against its own first parent", which is a real,
// verified-wrong assumption for this case).
// `isCarriedAcrossSync` is the pure predicate; `carriedShas` is how a caller
// (the workflow, having already computed the compares and per-commit
// lookups) tells `collectVerdicts`/`evaluateGate` which old SHAs satisfy it.
//
// Condition 2 is deliberately a diff-equality check, not "every new commit is
// an ancestor of base": a plain `git merge development` always creates a
// fresh merge commit that is itself NOT an ancestor of base (base has no idea
// it exists), so a naive commit-membership check would reject the very sync
// this feature exists to allow.
//
// Condition 3 exists because (1)+(2) alone permit a revert-then-readd trick:
// an author pushes a commit that changes the PR's contribution and a later
// commit that reverts it, landing back on the same final diff while still
// having authored real changes in the range. A clean two-parent merge
// introduces nothing beyond merging its own two parents; a merge commit that
// resolved a conflict by adding logic, or any add/revert pair, introduces
// something extra and fails this check.

function file(overrides = {}) {
  return {
    status: 'modified',
    filename: 'src/Foo.cs',
    sha: 'a'.repeat(40),
    patch: '@@ -1 +1 @@\n-old\n+new',
    ...overrides,
  };
}

test('a pure base-sync merge (identical PR diff, clean merge commit) is carried forward', () => {
  // Both compares recover exactly the PR's own contribution: three-dot
  // compare pivots on the merge base, so `compare(base...oldSha)` still
  // finds the PR's original diff and `compare(base...newHead)` finds the
  // same diff again now that the sync merge has folded base in. Nothing
  // about the PR's own changes moved, only unrelated base history did — and
  // the workflow has already proven the sync merge commit's own diff matches
  // `compare(parent1...parent2)`, i.e. it introduced nothing beyond merging
  // its two parents.
  const reviewedDiffFiles = [file({ filename: 'src/Foo.cs' }), file({ filename: 'src/Bar.cs', sha: 'b'.repeat(40) })];
  const currentDiffFiles = [file({ filename: 'src/Bar.cs', sha: 'b'.repeat(40) }), file({ filename: 'src/Foo.cs' })];
  assert.equal(
    isCarriedAcrossSync({
      recordAncestryStatus: 'ahead',
      reviewedDiffFiles,
      currentDiffFiles,
      nonBaseCommitsIntroduceNoExtraContent: true,
    }),
    true,
  );
});

test('a new author commit that changes the PR diff is not carried forward', () => {
  const reviewedDiffFiles = [file({ filename: 'src/Foo.cs', sha: 'a'.repeat(40) })];
  // Same file, but its resulting content (and patch) changed since review —
  // this is exactly what a new author-authored commit looks like, whether it
  // stands alone or was folded into the sync merge commit as a "conflict
  // resolution".
  const currentDiffFiles = [file({ filename: 'src/Foo.cs', sha: 'c'.repeat(40), patch: '@@ -1 +1 @@\n-old\n+malicious' })];
  assert.equal(
    isCarriedAcrossSync({
      recordAncestryStatus: 'ahead',
      reviewedDiffFiles,
      currentDiffFiles,
      nonBaseCommitsIntroduceNoExtraContent: true,
    }),
    false,
  );
});

test('a new author commit that adds a file to the PR diff is not carried forward', () => {
  const reviewedDiffFiles = [file({ filename: 'src/Foo.cs' })];
  const currentDiffFiles = [file({ filename: 'src/Foo.cs' }), file({ filename: 'src/NewFile.cs', sha: 'd'.repeat(40) })];
  assert.equal(
    isCarriedAcrossSync({
      recordAncestryStatus: 'ahead',
      reviewedDiffFiles,
      currentDiffFiles,
      nonBaseCommitsIntroduceNoExtraContent: true,
    }),
    false,
  );
});

test('a revert-then-readd of the same final diff is NOT carried forward (regression for Bishop\'s second finding)', () => {
  // An author pushes a commit changing the PR, then a later commit reverting
  // it, landing back on the exact same final diff — diff-equality (condition
  // 2) alone would wrongly approve this. Neither of those commits is a
  // two-parent merge commit whose own diff matches `compare(p1...p2)`, so the
  // workflow can never prove they introduce nothing beyond a clean merge; it
  // reports nonBaseCommitsIntroduceNoExtraContent: false, and that alone must
  // block carry forward regardless of how the final diffs compare.
  const reviewedDiffFiles = [file({ filename: 'src/Foo.cs', sha: 'a'.repeat(40) })];
  const currentDiffFiles = [file({ filename: 'src/Foo.cs', sha: 'a'.repeat(40) })]; // identical to reviewed
  assert.equal(
    isCarriedAcrossSync({
      recordAncestryStatus: 'ahead',
      reviewedDiffFiles,
      currentDiffFiles,
      nonBaseCommitsIntroduceNoExtraContent: false,
    }),
    false,
  );
});

test('isCarriedAcrossSync fails closed when nonBaseCommitsIntroduceNoExtraContent is omitted', () => {
  // The caller must positively prove every non-base commit is a clean merge
  // (or that there are none); omitting the flag must never default to
  // "assume clean".
  const reviewedDiffFiles = [file()];
  assert.equal(
    isCarriedAcrossSync({
      recordAncestryStatus: 'ahead',
      reviewedDiffFiles,
      currentDiffFiles: reviewedDiffFiles,
    }),
    false,
  );
});

test('isCarriedAcrossSync fails closed when the record SHA is not a strict ancestor', () => {
  // A rebase or force-push rewrites history: GitHub's compare status is
  // 'diverged' or 'behind' rather than 'ahead', so ancestry condition (1)
  // fails regardless of whether the diffs happen to match.
  const reviewedDiffFiles = [file()];
  for (const status of ['diverged', 'behind', 'identical', undefined]) {
    assert.equal(
      isCarriedAcrossSync({
        recordAncestryStatus: status,
        reviewedDiffFiles,
        currentDiffFiles: reviewedDiffFiles,
        nonBaseCommitsIntroduceNoExtraContent: true,
      }),
      false,
      String(status),
    );
  }
});

test('isCarriedAcrossSync fails closed on an empty reviewed diff', () => {
  // The caller must always supply the PR's actual recorded diff; an empty
  // list never means "safe by default".
  assert.equal(
    isCarriedAcrossSync({
      recordAncestryStatus: 'ahead',
      reviewedDiffFiles: [],
      currentDiffFiles: [],
      nonBaseCommitsIntroduceNoExtraContent: true,
    }),
    false,
  );
});

test('isCarriedAcrossSync fails closed when either diff may be truncated', () => {
  // GitHub's compare endpoint silently caps `files` with no in-band
  // truncation signal, so a diff at or beyond that cap can never be proven
  // unchanged — equality would be unprovable, not merely unproven.
  const reviewedDiffFiles = [file()];
  assert.equal(
    isCarriedAcrossSync({
      recordAncestryStatus: 'ahead',
      reviewedDiffFiles,
      currentDiffFiles: reviewedDiffFiles,
      filesMayBeTruncated: true,
      nonBaseCommitsIntroduceNoExtraContent: true,
    }),
    false,
  );
});

test('diffFingerprint is order-independent and detects content changes (regression for the merge-cleanliness check)', () => {
  // The workflow reuses this exact function to compare a merge commit's own
  // diff against `compare(parent1...parent2).files`, proving the merge
  // introduced nothing beyond its two parents (see the module docstring for
  // why the naive "commit's own diff against first parent is empty" check is
  // wrong: that diff is naturally non-empty for a real sync merge).
  const a = file({ filename: 'src/Foo.cs' });
  const b = file({ filename: 'src/Bar.cs', sha: 'b'.repeat(40) });
  assert.equal(diffFingerprint([a, b]), diffFingerprint([b, a]), 'order must not matter');
  assert.notEqual(
    diffFingerprint([a]),
    diffFingerprint([file({ filename: 'src/Foo.cs', patch: '@@ -1 +1 @@\n-old\n+different' })]),
    'a changed patch must change the fingerprint',
  );
});

// Issue #2801: base and PR both modify the same file. A clean sync then
// legitimately changes that file's merged blob, so byte-for-byte equality is
// impossible; the workflow instead proves the merged content is a
// conflict-free three-way merge and passes the proven paths to
// `isCarriedAcrossSync` as `contentVerifiedPaths`.
const overlapBase = 'title\nintro\n\nsection a\nalpha\n\nsection b\nbeta\n';
// PR edits section a.
const overlapOurs = 'title\nintro\n\nsection a\nalpha (reviewed edit)\n\nsection b\nbeta\n';
// Base advance appends a new section at the end.
const overlapTheirs = `${overlapBase}\nsection c\ngamma\n`;
const overlapCleanMerge = 'title\nintro\n\nsection a\nalpha (reviewed edit)\n\nsection b\nbeta\n\nsection c\ngamma\n';

// Same evidence the workflow supplies: the gate's own proof plus real Git.
const cleanMerge = ({ base, ours, theirs, result }) => isCleanThreeWayMerge({
  base, ours, theirs, result, gitMerge: gitMergeFile({ base, ours, theirs }),
});

// Mirrors the workflow's per-merge logic so the regression tests exercise the
// same composition of pure predicates the workflow runs.
function simulateOverlapCarry({
  merged, reviewedPatch, currentPatch,
  base = overlapBase, ours = overlapOurs, theirs = overlapTheirs,
}) {
  const docPath = 'docs/ARCH.md';
  const singleCommitFiles = [
    file({ filename: docPath, sha: '1'.repeat(40), patch: '@@ -8 +8,3 @@ merged' }),
    file({ filename: 'src/BaseOnly.cs', sha: '2'.repeat(40) }),
  ];
  const parentsCompareFiles = [
    file({ filename: docPath, sha: '3'.repeat(40), patch: '@@ -8 +8,3 @@ base' }),
    file({ filename: 'src/BaseOnly.cs', sha: '2'.repeat(40) }),
  ];
  const proof = mergePathsNeedingContentProof(singleCommitFiles, parentsCompareFiles);
  assert.deepEqual(proof, { ok: true, paths: [docPath] });
  const contentVerifiedPaths = new Set();
  let clean = true;
  for (const filePath of proof.paths) {
    if (!cleanMerge({ base, ours, theirs, result: merged })) {
      clean = false;
      break;
    }
    contentVerifiedPaths.add(filePath);
  }
  return isCarriedAcrossSync({
    recordAncestryStatus: 'ahead',
    reviewedDiffFiles: [
      file({ filename: docPath, sha: '4'.repeat(40), patch: reviewedPatch }),
      file({ filename: 'src/Pr.cs', sha: '5'.repeat(40) }),
    ],
    currentDiffFiles: [
      file({ filename: docPath, sha: '1'.repeat(40), patch: currentPatch }),
      file({ filename: 'src/Pr.cs', sha: '5'.repeat(40) }),
    ],
    nonBaseCommitsIntroduceNoExtraContent: clean,
    contentVerifiedPaths,
  });
}

test('issue #2801: an overlapping-file clean sync is carried forward', () => {
  assert.equal(
    simulateOverlapCarry({
      merged: overlapCleanMerge,
      reviewedPatch: '@@ -5 +5 @@\n-alpha\n+alpha (reviewed edit)',
      currentPatch: '@@ -5 +5 @@ shifted\n-alpha\n+alpha (reviewed edit)',
    }),
    true,
  );
});

test('issue #2801: an overlapping-file conflict resolution that changes content is NOT carried forward', () => {
  // Same overlapping file, but the merge result carries an author edit the
  // reviewer never saw (folded into the merge commit as a "resolution").
  assert.equal(
    simulateOverlapCarry({
      merged: overlapCleanMerge.replace('beta', 'beta (unreviewed logic)'),
      reviewedPatch: '@@ -5 +5 @@\n-alpha\n+alpha (reviewed edit)',
      currentPatch: '@@ -5,4 +5,4 @@\n-alpha\n+alpha (reviewed edit)\n-beta\n+beta (unreviewed logic)',
    }),
    false,
  );
});

test('R3365-01: a repeated-line merge Git reports as conflicted is NOT carried forward', () => {
  // Hicks's reproduction: the gate's single LCS alignment sees disjoint
  // edits, but `git merge-file` aligns the repeated lines differently and
  // reports a conflict between the final `a` and `b`.
  const repro = { base: 'a\nb\n', ours: 'a\nb\na\n', theirs: 'b\na\nb\nb\n' };
  const lcsOnlyResult = 'b\na\nb\nb\na\n';
  assert.deepEqual(gitMergeFile(repro), { clean: false, output: null });
  assert.equal(
    isCleanThreeWayMerge({ ...repro, result: lcsOnlyResult, gitMerge: { clean: true, output: lcsOnlyResult } }),
    true,
    'precondition: the LCS proof alone accepts this merge (the R3365-01 hole)',
  );
  assert.equal(cleanMerge({ ...repro, result: lcsOnlyResult }), false);
  assert.equal(
    simulateOverlapCarry({
      ...repro,
      merged: lcsOnlyResult,
      reviewedPatch: '@@ -1,2 +1,3 @@\n a\n b\n+a',
      currentPatch: '@@ -1,4 +1,5 @@ shifted\n b\n a\n b\n b\n+a',
    }),
    false,
  );
});

test('R3365-01: no Git-conflicting merge can pass isCleanThreeWayMerge (exhaustive small-alphabet oracle)', () => {
  // Every base/ours/theirs over {a, b} with up to two lines each. Repeated
  // lines are the norm here, so alignment ambiguity is exercised heavily.
  const texts = [''];
  for (const length of [1, 2]) {
    for (let mask = 0; mask < 2 ** length; mask += 1) {
      texts.push(Array.from({ length }, (_, i) => ((mask >> i) & 1 ? 'b\n' : 'a\n')).join(''));
    }
  }
  let gitConflicts = 0;
  let gitClean = 0;
  for (const base of texts) {
    for (const ours of texts) {
      for (const theirs of texts) {
        const gitMerge = gitMergeFile({ base, ours, theirs });
        // Candidates: every text the gate might plausibly be shown as a merge
        // result, including Git's own output when clean.
        const candidates = new Set([ours, theirs, base, `${ours}${theirs}`, `${theirs}${ours}`]);
        if (gitMerge.clean) {
          gitClean += 1;
          candidates.add(gitMerge.output);
        } else {
          gitConflicts += 1;
        }
        for (const result of candidates) {
          const accepted = isCleanThreeWayMerge({ base, ours, theirs, result, gitMerge });
          if (accepted) {
            assert.equal(gitMerge.clean, true, JSON.stringify({ base, ours, theirs, result }));
            assert.equal(result, gitMerge.output, JSON.stringify({ base, ours, theirs, result }));
          }
        }
      }
    }
  }
  assert.ok(gitConflicts > 0 && gitClean > 0, 'oracle must cover both outcomes');
});

test('isCleanThreeWayMerge fails closed without matching Git evidence', () => {
  const texts = { base: overlapBase, ours: overlapOurs, theirs: overlapTheirs, result: overlapCleanMerge };
  assert.equal(isCleanThreeWayMerge(texts), false, 'missing gitMerge evidence');
  assert.equal(isCleanThreeWayMerge({ ...texts, gitMerge: { clean: false, output: null } }), false);
  assert.equal(isCleanThreeWayMerge({ ...texts, gitMerge: { clean: true, output: overlapOurs } }), false);
  assert.equal(isCleanThreeWayMerge({ ...texts, gitMerge: { clean: 'yes', output: overlapCleanMerge } }), false);
  assert.equal(isCleanThreeWayMerge({ ...texts, gitMerge: { clean: true, output: overlapCleanMerge } }), true);
});

test('gitMergeFile reports Git verdicts and round-trips raw bytes', () => {
  assert.deepEqual(
    gitMergeFile({ base: 'a\nb\nc\nd\ne\n', ours: 'A\nb\nc\nd\ne\n', theirs: 'a\nb\nc\nd\nE\n' }),
    { clean: true, output: 'A\nb\nc\nd\nE\n' },
  );
  assert.deepEqual(
    gitMergeFile({ base: 'a\n', ours: 'x\n', theirs: 'y\n' }),
    { clean: false, output: null },
  );
  // Invalid UTF-8 and CRLF survive exactly (latin1 is one char per byte).
  const bytes = 'caf\xe9\r\n\xff\xfe\n';
  assert.deepEqual(
    gitMergeFile({ base: `head\n${bytes}tail\n`, ours: `HEAD\n${bytes}tail\n`, theirs: `head\n${bytes}tail\n` }),
    { clean: true, output: `HEAD\n${bytes}tail\n` },
  );
  assert.deepEqual(gitMergeFile({ base: null, ours: '', theirs: '' }), { clean: false, output: null });
});

test('isCleanThreeWayMerge accepts only the exact conflict-free combination', () => {
  const merge = (result, overrides = {}) => cleanMerge({
    base: overlapBase, ours: overlapOurs, theirs: overlapTheirs, result, ...overrides,
  });
  assert.equal(merge(overlapCleanMerge), true, 'disjoint edits merge cleanly');
  assert.equal(merge(overlapOurs), false, 'dropping the base change is not a clean merge');
  assert.equal(merge(overlapTheirs), false, 'dropping the PR change is not a clean merge');
  assert.equal(merge(`${overlapCleanMerge}smuggled\n`), false, 'an extra appended line is rejected');
  assert.equal(merge(overlapCleanMerge.replaceAll('\n', '\r\n')), false, 'byte-exact, including line endings');

  // True conflict: both sides change the same line; whatever the human
  // resolution looks like, it never passes.
  const conflictTheirs = overlapBase.replace('alpha', 'alpha (base edit)');
  for (const resolution of [
    overlapOurs,
    conflictTheirs,
    overlapBase.replace('alpha', 'alpha (reviewed edit)\nalpha (base edit)'),
    overlapBase.replace('alpha', 'something else entirely'),
  ]) {
    assert.equal(merge(resolution, { theirs: conflictTheirs }), false, resolution);
  }

  // Adjacent changes are treated as conflicting (stricter than git).
  assert.equal(
    cleanMerge({
      base: 'a\nb\nc\n', ours: 'a\nB\nc\n', theirs: 'a\nb\nC\n', result: 'a\nB\nC\n',
    }),
    false,
    'adjacent line edits conflict',
  );
  assert.equal(
    cleanMerge({ base: 'a\n', ours: 'a\nx\n', theirs: 'a\ny\n', result: 'a\nx\ny\n' }),
    false,
    'insertions at the same point conflict',
  );

  // Both sides making the identical change is clean, applied once.
  assert.equal(
    cleanMerge({ base: 'a\nb\nc\nd\n', ours: 'a\nB\nc\nd\n', theirs: 'a\nB\nc\nd\n', result: 'a\nB\nc\nd\n' }),
    true,
  );

  // Fail closed on non-string inputs and inputs too large to diff.
  assert.equal(merge(undefined), false);
  assert.equal(merge(overlapCleanMerge, { base: null }), false);
  const big = Array.from({ length: 3000 }, (_, index) => `line ${index}\n`);
  const bigText = big.join('');
  const rewritten = big.map((line) => `x${line}`).join('');
  assert.equal(
    cleanMerge({ base: bigText, ours: rewritten, theirs: bigText, result: rewritten }),
    false,
    'a diff beyond the work bound is unprovable',
  );
});

test('mergePathsNeedingContentProof only admits plain modifications on both sides', () => {
  const same = file({ filename: 'src/Same.cs' });
  assert.deepEqual(mergePathsNeedingContentProof([same], [same]), { ok: true, paths: [] });
  assert.deepEqual(
    mergePathsNeedingContentProof(
      [same, file({ filename: 'docs/A.md', sha: '1'.repeat(40) })],
      [same, file({ filename: 'docs/A.md', sha: '2'.repeat(40) })],
    ),
    { ok: true, paths: ['docs/A.md'] },
  );
  const notOk = { ok: false, paths: [] };
  // A file only the merge commit touched is a smuggled edit.
  assert.deepEqual(mergePathsNeedingContentProof([same, file({ filename: 'src/Evil.cs' })], [same]), notOk);
  // A base change the merge dropped.
  assert.deepEqual(mergePathsNeedingContentProof([], [same]), notOk);
  // Renames, adds, deletes and binary (patch-less) files are never proven.
  for (const variant of [
    { status: 'renamed', previous_filename: 'docs/Old.md' },
    { status: 'added' },
    { status: 'removed' },
    { patch: undefined },
  ]) {
    assert.deepEqual(
      mergePathsNeedingContentProof(
        [file({ filename: 'docs/A.md', sha: '1'.repeat(40), ...variant })],
        [file({ filename: 'docs/A.md', sha: '2'.repeat(40) })],
      ),
      notOk,
      JSON.stringify(variant),
    );
  }
  // Too many candidates fails closed rather than fetching unbounded content.
  const many = (sha) => Array.from(
    { length: maxContentVerifiedPathsPerMerge + 1 },
    (_, index) => file({ filename: `docs/${index}.md`, sha }),
  );
  assert.deepEqual(mergePathsNeedingContentProof(many('1'.repeat(40)), many('2'.repeat(40))), notOk);
});

test('contentVerifiedPaths only relaxes condition 2 for proven in-place modifications', () => {
  const reviewed = [
    file({ filename: 'docs/A.md', sha: '1'.repeat(40) }),
    file({ filename: 'src/Pr.cs', sha: '2'.repeat(40) }),
  ];
  const overlapChanged = [
    file({ filename: 'docs/A.md', sha: '3'.repeat(40), patch: 'shifted' }),
    file({ filename: 'src/Pr.cs', sha: '2'.repeat(40) }),
  ];
  const carry = (currentDiffFiles, extra = {}) => isCarriedAcrossSync({
    recordAncestryStatus: 'ahead',
    reviewedDiffFiles: reviewed,
    currentDiffFiles,
    nonBaseCommitsIntroduceNoExtraContent: true,
    contentVerifiedPaths: ['docs/A.md'],
    ...extra,
  });
  assert.equal(carry(overlapChanged), true);
  assert.equal(carry(overlapChanged, { contentVerifiedPaths: [] }), false, 'unproven path');
  assert.equal(carry(overlapChanged, { contentVerifiedPaths: undefined }), false, 'omitted proof');
  assert.equal(
    carry([overlapChanged[0], file({ filename: 'src/Pr.cs', sha: '9'.repeat(40) })]),
    false,
    'a different, unproven path changed',
  );
  assert.equal(carry([overlapChanged[0]]), false, 'a PR file disappeared');
  assert.equal(
    carry([...overlapChanged, file({ filename: 'src/New.cs' })]),
    false,
    'a PR file appeared',
  );
  assert.equal(
    carry([file({ filename: 'docs/A.md', status: 'renamed', previous_filename: 'docs/Old.md' }), overlapChanged[1]]),
    false,
    'status/rename change',
  );
  // Every pre-existing fail-closed condition still dominates.
  assert.equal(carry(overlapChanged, { nonBaseCommitsIntroduceNoExtraContent: false }), false, 'revert-then-readd / author commit');
  assert.equal(carry(overlapChanged, { recordAncestryStatus: 'diverged' }), false, 'rebase / force-push');
  assert.equal(carry(overlapChanged, { filesMayBeTruncated: true }), false, 'truncation');
});

test('a pure base-sync merge carries the record forward with the carried-status wording', () => {
  const reviewedSha = staleSha;
  const result = gate({
    comments: [
      comment('bishop', 'APPROVE', reviewedSha),
      comment('hicks', 'APPROVE', reviewedSha),
      comment('vasquez', 'APPROVE', reviewedSha),
    ],
    carriedShas: new Set([reviewedSha]),
  });
  assert.equal(result.state, 'success');
  assert.equal(result.stale.length, 0);
  assert.equal(
    result.description,
    `REVIEWED (self-attested, carried across sync) @ ${headSha.slice(0, 12)} by bishop+hicks+vasquez`,
  );
  assert.match(result.reason, /3 carried forward across a pure base sync/);
  assert.deepEqual(result.carried.sort(), ['bishop', 'hicks', 'vasquez']);
  assert.ok(
    result.notes.some((note) => note.startsWith('Carried across sync:')),
    'the audit trail must record that records were carried, not freshly earned',
  );
  // R3365-02: carried evidence may include content-verified overlap files
  // whose blobs/patches differ, so it must not be described as byte-identical.
  const carriedNote = result.notes.find((note) => note.startsWith('Carried across sync:'));
  assert.doesNotMatch(carriedNote, /byte-for-byte/);
  assert.match(carriedNote, /content-verified as a clean three-way merge/);
});

test('R3365-02: no carry-forward contract claims byte-for-byte diff equality', async () => {
  const sources = {
    verifier: 'scripts/ci/verify-squad-verdict.mjs',
    gate: 'scripts/ci/squad-verdict-gate.mjs',
    workflow: '.github/workflows/squad-review-verdict.yml',
    instructions: '.github/copilot-instructions.md',
  };
  const text = {};
  for (const [name, relative] of Object.entries(sources)) {
    text[name] = (await readFile(path.join(repositoryRoot, relative), 'utf8'))
      .replace(/\r?\n[ \t]*(?:\/\/|\*(?!\*)|#)?/g, ' ')
      .replace(/\s+/g, ' ');
    assert.doesNotMatch(text[name], /byte-for-byte/i, `${relative} must not claim byte-for-byte equality`);
  }
  assert.match(text.verifier, /content-verified as a clean three-way/);
  // Every condition-2 summary must state the overlap exception.
  assert.match(text.instructions, /is unchanged between `SHA_r` and `SHA_h`: every compare entry is identical, except base-overlapping files content-verified as a clean three-way merge/);
  assert.match(text.workflow, /is unchanged between the old SHA and the current head \(identical compare entries, except base-overlapping files content-verified as a clean three-way merge/);
  assert.match(text.gate, /identical compare entries for every file, except base-overlapping files whose merged content was separately proven a clean three-way merge/);
  // The test suite's own contract comment (it cannot be scanned for the stale
  // phrase, since this assertion names it).
  const suite = (await readFile(fileURLToPath(import.meta.url), 'utf8'))
    .replace(/\r?\n[ \t]*\/\//g, ' ').replace(/\s+/g, ' ');
  assert.match(suite, /\(2\) the PR's own diff against the base branch is unchanged between the old SHA and the new head \(identical compare entries, except base-overlapping files content-verified as a clean three-way merge/);
  assert.doesNotMatch(suite, new RegExp(`base branch is ${'byte'}-for-${'byte'} unchanged`, 'i'));
});

test('a mix of fresh and carried approvals is still reported and still carries', () => {
  const result = gate({
    comments: [
      comment('bishop', 'APPROVE', staleSha),
      comment('hicks', 'APPROVE'), // already at the current head
      comment('vasquez', 'APPROVE'),
    ],
    carriedShas: new Set([staleSha]),
  });
  assert.equal(result.state, 'success');
  assert.match(result.description, /^REVIEWED \(self-attested, carried across sync\) @/);
  assert.deepEqual(result.carried, ['bishop']);
});

test('any author commit in the sync range still supersedes the record normally', () => {
  // The workflow's diff-equality check failed (the PR's own diff changed
  // since review), so `carriedShas` was never populated. The record must
  // supersede exactly as it does today — regression coverage for the
  // review-then-push-more threat model.
  const result = gate({
    comments: [
      comment('bishop', 'APPROVE', staleSha),
      comment('hicks', 'APPROVE', staleSha),
      comment('vasquez', 'APPROVE', staleSha),
    ],
    carriedShas: new Set(), // nothing proven carry-forward eligible
  });
  assert.equal(result.state, 'failure');
  assert.equal(result.stale.length, 3);
  assert.match(result.description, /^BLOCKED @ /);
});

test('carriedShas is keyed on the reviewed SHA, not the current head', () => {
  // Carrying record at SHA X forward to head Y must not accidentally validate
  // an unrelated record pinned to some other stale SHA Z.
  const otherStaleSha = 'c'.repeat(40);
  const { current, stale } = collectVerdicts(
    [
      comment('bishop', 'APPROVE', staleSha),
      comment('hicks', 'APPROVE', otherStaleSha),
    ],
    headSha,
    { carriedShas: new Set([staleSha]) },
  );
  assert.equal(current.get('bishop').carriedAcrossSync, true);
  assert.equal(current.has('hicks'), false);
  assert.equal(stale.length, 1);
  assert.equal(stale[0].reviewer, 'hicks');
});

test('a single approval does not satisfy a high-risk code change', () => {
  const result = gate({
    changedPaths: ['src/migrations/Farm.Migrations.PostgreSQL/Migrations/AddRole.cs'],
    comments: [comment('bishop', 'APPROVE')],
  });
  assert.equal(result.state, 'failure');
  assert.match(result.description, /have 1\/2, choose hicks\+vasquez/);
});

test('a single approval satisfies a documentation-only change', () => {
  const result = gate({
    changedPaths: ['docs/ARCHITECTURE.md', 'README.md'],
    comments: [comment('dallas', 'APPROVE')],
  });
  assert.equal(result.state, 'success');
  assert.equal(result.approvals.join(), 'dallas');
});

test('only the documented vetted paths receive standard review and licensing prose is high-risk', () => {
  for (const path of [
    'mobile/PrintFarmer/Views/PrinterView.swift',
    'src/Web/ReactApp/e2e/emulator/cameras.spec.ts',
    'src/Web/ReactApp/src/components/PrinterCard.tsx',
  ]) {
    const scope = classifyChangeScope([path]);
    assert.equal(scope.docsOnly, false, path);
    assert.equal(scope.highRisk, false, path);
  }

  for (const path of ['LICENSE', 'docs/licensing-policy.md', 'NOTICE.txt']) {
    assert.equal(classifyChangeScope([path]).highRisk, true, path);
  }
});

test('reviewer may not be the squad member who authored the PR', () => {
  const result = gate({
    changedPaths: ['docs/ARCHITECTURE.md'],
    comments: [comment('parker', 'APPROVE')],
  });
  assert.equal(result.state, 'failure');
  assert.match(result.description, /reviewer parker is the PR author/);
});

test('any current-head rejection blocks even with enough approvals', () => {
  const result = gate({
    comments: [
      comment('bishop', 'APPROVE'),
      comment('hicks', 'APPROVE'),
      comment('vasquez', 'REQUEST_CHANGES'),
    ],
  });
  assert.equal(result.state, 'failure');
  assert.equal(result.description, `REQUEST_CHANGES @ ${headSha.slice(0, 12)} by vasquez`);
});

test('only a reviewer decision emits REQUEST_CHANGES; absent evidence is BLOCKED', () => {
  // verify-squad-verdict.mjs distinguishes these: REQUEST_CHANGES routes back
  // to the author, BLOCKED means no usable evidence exists yet.
  const noVerdict = gate();
  const insufficient = gate({
    changedPaths: ['src/migrations/Farm.Migrations.PostgreSQL/Migrations/AddRole.cs'],
    comments: [comment('bishop', 'APPROVE')],
  });
  const authorReview = gate({
    changedPaths: ['docs/ARCHITECTURE.md'],
    comments: [comment('parker', 'APPROVE')],
  });
  const staleOnly = gate({ comments: [comment('bishop', 'APPROVE', staleSha)] });
  for (const result of [noVerdict, insufficient, authorReview, staleOnly]) {
    assert.match(result.description, /^BLOCKED @ /);
    assert.doesNotMatch(result.description, /^REQUEST_CHANGES/);
  }
});

test('an unknown reviewer identity is ignored, not counted', () => {
  const result = gate({
    changedPaths: ['docs/ARCHITECTURE.md'],
    comments: [comment('nostromo', 'APPROVE')],
  });
  assert.equal(result.state, 'failure');
  assert.ok(result.notes.some((note) => note.includes('not a known squad identity')));
});

test('an administrator GitHub approval at the current head satisfies the gate', () => {
  const result = gate({
    reviews: [{ state: 'APPROVED', commitId: headSha, login: 'jpapiez', isAdmin: true }],
  });
  assert.equal(result.state, 'success');
  assert.equal(result.override, 'github-review');
});

test('the owner override needs no comments, files or roster — the fork path', () => {
  // Fork PRs are evaluated with reviews only, so this call shape must work.
  // The fork call site declares scope explicitly, matching the workflow.
  const result = evaluateGate({
    headSha,
    squadLabeled: true,
    reviews: [{ state: 'APPROVED', commitId: headSha, login: 'jpapiez', isAdmin: true }],
  });
  assert.equal(result.state, 'success');
  assert.equal(result.override, 'github-review');
  assert.match(result.description, /^APPROVE \(owner\) @ /);

  // ...and a non-admin approval on that same path must not pass.
  const outsider = evaluateGate({
    headSha,
    squadLabeled: true,
    reviews: [{ state: 'APPROVED', commitId: headSha, login: 'stranger', isAdmin: false }],
  });
  assert.equal(outsider.state, 'failure');
  assert.notEqual(outsider.override, 'github-review');
});

test('an administrator GitHub approval at a stale head does not satisfy the gate', () => {
  const result = gate({
    reviews: [{ state: 'APPROVED', commitId: staleSha, login: 'jpapiez', isAdmin: true }],
  });
  assert.equal(result.state, 'failure');
});

test('a later administrator change request outranks their earlier approval', () => {
  // Same admin, same SHA, approval first. Taking any matching approval would let
  // the superseded one keep satisfying the gate.
  const result = gate({
    reviews: [
      {
        id: 1, state: 'APPROVED', commitId: headSha, login: 'jpapiez', isAdmin: true,
        submittedAt: '2026-08-08T01:00:00Z',
      },
      {
        id: 2, state: 'CHANGES_REQUESTED', commitId: headSha, login: 'jpapiez',
        isAdmin: true, submittedAt: '2026-08-08T02:00:00Z',
      },
    ],
  });
  assert.equal(result.state, 'failure');
  assert.equal(result.override, 'github-review');
  assert.match(result.description, /^REQUEST_CHANGES @ .* by jpapiez$/);
});

test('a later administrator approval clears their earlier change request', () => {
  const result = gate({
    reviews: [
      {
        id: 1, state: 'CHANGES_REQUESTED', commitId: headSha, login: 'jpapiez',
        isAdmin: true, submittedAt: '2026-08-08T01:00:00Z',
      },
      {
        id: 2, state: 'APPROVED', commitId: headSha, login: 'jpapiez', isAdmin: true,
        submittedAt: '2026-08-08T02:00:00Z',
      },
    ],
  });
  assert.equal(result.state, 'success');
  assert.match(result.description, /^APPROVE \(owner\) @ /);
});

test('review recency falls back to id when timestamps tie', () => {
  const result = gate({
    reviews: [
      {
        id: 7, state: 'APPROVED', commitId: headSha, login: 'jpapiez', isAdmin: true,
        submittedAt: '2026-08-08T01:00:00Z',
      },
      {
        id: 8, state: 'CHANGES_REQUESTED', commitId: headSha, login: 'jpapiez',
        isAdmin: true, submittedAt: '2026-08-08T01:00:00Z',
      },
    ],
  });
  assert.equal(result.state, 'failure');
});

test('a COMMENTED review is not decisive and cannot clear a change request', () => {
  // GitHub does not treat COMMENTED as changing approval state; neither do we.
  const result = gate({
    reviews: [
      {
        id: 1, state: 'CHANGES_REQUESTED', commitId: headSha, login: 'jpapiez',
        isAdmin: true, submittedAt: '2026-08-08T01:00:00Z',
      },
      {
        id: 2, state: 'COMMENTED', commitId: headSha, login: 'jpapiez', isAdmin: true,
        submittedAt: '2026-08-08T03:00:00Z',
      },
    ],
  });
  assert.equal(result.state, 'failure');
  assert.match(result.description, /^REQUEST_CHANGES @ /);
});

test('a change request from a non-administrator does not block the gate', () => {
  const result = gate({
    changedPaths: ['docs/ARCHITECTURE.md'],
    comments: [comment('dallas', 'APPROVE')],
    reviews: [{
      id: 1, state: 'CHANGES_REQUESTED', commitId: headSha, login: 'stranger',
      isAdmin: false, submittedAt: '2026-08-08T02:00:00Z',
    }],
  });
  assert.equal(result.state, 'success');
});

test('the owner overrides the panel by naming their own login as reviewer', () => {
  const owner = comment('jpapiez', 'APPROVE', headSha, {
    squadAdminOverride: true,
  });
  const result = gate({ comments: [owner] });
  assert.equal(result.state, 'success');
  assert.equal(result.override, 'owner-comment');
});

test('the owner can also block through the same override path', () => {
  const owner = comment('jpapiez', 'REQUEST_CHANGES', headSha, {
    squadAdminOverride: true,
  });
  const result = gate({ comments: [owner] });
  assert.equal(result.state, 'failure');
  assert.equal(result.override, 'owner-comment');
  assert.match(result.description, /^REQUEST_CHANGES @ /);
});

test('a newer owner comment clears a native rejection from the shared owner account', () => {
  const result = gate({
    changedPaths: ['scripts/ci/gh-api.mjs'],
    authorMembers: new Set(['bishop']),
    reviews: [{
      id: 1, state: 'CHANGES_REQUESTED', commitId: headSha, login: 'JPapiez',
      isAdmin: true, submittedAt: '2026-08-08T00:00:00Z',
    }],
    comments: [
      comment('jpapiez', 'APPROVE', headSha, { squadAdminOverride: true }),
      comment('vasquez', 'REQUEST_CHANGES', headSha, {
        updated_at: '2026-08-08T03:00:00Z',
      }),
    ],
  });
  assert.equal(result.state, 'success');
  assert.equal(result.override, 'owner-comment');
  assert.equal(result.description, `APPROVE (owner) @ ${headSha.slice(0, 12)} by jpapiez; dissent=1; short=2`);
  assert.deepEqual(result.dissent, ['vasquez']);
});

test('a current native owner approval wins over agent rejection and missing panel records', () => {
  const result = gate({
    changedPaths: ['scripts/ci/gh-api.mjs'],
    reviews: [{
      state: 'APPROVED', commitId: headSha, login: 'jpapiez', isAdmin: true,
    }],
    comments: [comment('hicks', 'REQUEST_CHANGES')],
  });
  assert.equal(result.state, 'success');
  assert.equal(result.override, 'github-review');
  assert.deepEqual(result.approvals, []);
  assert.deepEqual(result.dissent, ['hicks']);
  assert.equal(result.missingApprovals, 2);
  assert.ok(result.notes.some((note) => note.includes('Dissent preserved: hicks')));
  assert.ok(result.notes.some((note) => note.includes('bishop, hicks, vasquez')));
});

test('owner audit counts only eligible records and fits the status limit for a maximal login', () => {
  const login = 'a'.repeat(39);
  const result = gate({
    changedPaths: ['scripts/ci/gh-api.mjs'],
    reviews: [{ state: 'APPROVED', commitId: headSha, login, isAdmin: true }],
    comments: [
      comment('bishop', 'APPROVE'),
      comment('hicks', 'REQUEST_CHANGES'),
      comment('vasquez', 'REQUEST_CHANGES'),
      comment('dallas', 'APPROVE'),
      comment('nostromo', 'REQUEST_CHANGES'),
      comment('parker', 'REQUEST_CHANGES'),
      comment('old-reviewer', 'REQUEST_CHANGES', staleSha),
    ],
  });
  assert.equal(result.passed, true);
  assert.deepEqual(result.approvals, ['bishop']);
  assert.deepEqual(result.dissent, ['hicks', 'vasquez']);
  assert.equal(result.missingApprovals, 1);
  assert.match(result.description, /; dissent=2; short=1$/);
  assert.ok(result.description.length <= 140);
});

test('owner authorization with the full quorum preserves dissent without a shortfall', () => {
  const result = gate({
    changedPaths: ['scripts/ci/gh-api.mjs'],
    comments: [
      comment('jpapiez', 'APPROVE', headSha, { squadAdminOverride: true }),
      comment('bishop', 'APPROVE'),
      comment('hicks', 'APPROVE'),
      comment('vasquez', 'REQUEST_CHANGES'),
    ],
  });
  assert.equal(result.passed, true);
  assert.equal(result.missingApprovals, 0);
  assert.match(result.description, /; dissent=1; short=0$/);
  assert.deepEqual(result.approvals, ['bishop', 'hicks']);
});

test('current admin approval wins over another account rejection in either channel', () => {
  for (const nativeApproval of [true, false]) {
    const result = gate({
      reviews: [
        {
          state: 'CHANGES_REQUESTED', commitId: headSha, login: 'other-admin',
          isAdmin: true, submittedAt: '2026-08-08T03:00:00Z',
        },
        ...(nativeApproval ? [{
          state: 'APPROVED', commitId: headSha, login: 'jpapiez', isAdmin: true,
        }] : []),
      ],
      comments: nativeApproval ? [] :
        [comment('jpapiez', 'APPROVE', headSha, { squadAdminOverride: true })],
    });
    assert.equal(result.state, 'success');
    assert.match(result.description, /^APPROVE \(owner\).*by jpapiez; dissent=0; short=1$/);
  }
});

test('later native rejection or dismissal revokes the same owner comment approval', () => {
  for (const state of ['CHANGES_REQUESTED', 'DISMISSED']) {
    const result = gate({
      comments: [comment('jpapiez', 'APPROVE', headSha, { squadAdminOverride: true })],
      reviews: [{
        id: 1, state, commitId: headSha, login: 'jpapiez', isAdmin: true,
        submittedAt: '2026-08-08T02:00:00Z',
        dismissedAt: state === 'DISMISSED' ? '2026-08-08T03:00:00Z' : undefined,
      }],
    });
    assert.equal(result.passed, false, state);
    assert.doesNotMatch(result.description, /^APPROVE/, state);
  }
});

test('workflow uses dismissal events, not original submission, for owner chronology', async () => {
  const workflow = yaml.load(await readFile(
    path.join(repositoryRoot, '.github', 'workflows', 'squad-review-verdict.yml'), 'utf8',
  ));
  const script = workflow.jobs.record.steps.find((step) => step.with?.script).with.script;
  const start = script.indexOf('const decisiveReviewStates =');
  const end = script.indexOf('\nif (isFork)', start);
  assert.ok(start >= 0 && end > start);
  const loadReviews = new Function(
    'github', 'core', 'isAdmin', 'headSha',
    `const owner = 'OlyForge3D', repo = 'PrintFarmer', prNumber = 2883;
     ${script.slice(start, end)}
     return loadReviews();`,
  );
  const dismissedReview = {
    id: 10, state: 'DISMISSED', commit_id: headSha, user: { login: 'jpapiez' },
    submitted_at: '2026-08-08T01:00:00Z',
  };
  const dismissal = {
    event: 'review_dismissed', created_at: '2026-08-08T03:00:00Z',
    dismissed_review: { review_id: '10' },
  };
  const listReviews = Symbol('listReviews');
  const listEvents = Symbol('listEvents');
  const warnings = [];
  async function collect(events, raw = [dismissedReview]) {
    return loadReviews({
      rest: { pulls: { listReviews }, issues: { listEvents } },
      paginate: async (endpoint, params) => {
        assert.equal(params.owner, 'OlyForge3D');
        assert.equal(params.repo, 'PrintFarmer');
        assert.equal(params.per_page, 100);
        if (endpoint === listReviews) {
          assert.equal(params.pull_number, 2883);
          return raw;
        }
        assert.equal(endpoint, listEvents);
        assert.equal(params.issue_number, 2883);
        if (events instanceof Error) throw events;
        return events;
      },
    }, { warning: (message) => warnings.push(message) },
    async (login) => login === 'jpapiez', headSha);
  }
  function approvalAt(updated_at) {
    return comment('jpapiez', 'APPROVE', headSha, {
      squadAdminOverride: true, updated_at,
    });
  }
  const reviews = await collect([dismissal]);
  assert.equal(reviews[0].submittedAt, dismissedReview.submitted_at);
  assert.equal(reviews[0].dismissedAt, dismissal.created_at);
  // T1 submission < T2 comment < T3 dismissal, despite submitted_at remaining T1.
  for (const time of ['2026-08-08T02:00:00Z', dismissal.created_at]) {
    assert.equal(gate({ reviews, comments: [approvalAt(time)] }).passed, false);
  }
  assert.equal(gate({
    reviews, comments: [approvalAt('2026-08-08T04:00:00Z')],
  }).override, 'owner-comment');

  for (const events of [
    [],
    [{ ...dismissal, event: 'reviewed' }],
    [{ ...dismissal, dismissed_review: { review_id: 11 } }],
    [{ ...dismissal, created_at: undefined }],
    [{ ...dismissal, created_at: 'invalid' }],
    [{ ...dismissal, created_at: '2026-08-08T00:00:00Z' }],
    [dismissal, { ...dismissal, created_at: '2026-08-08T05:00:00Z' }],
    new Error('event lookup failed'),
  ]) {
    const unresolved = await collect(events, [
      dismissedReview,
      {
        ...dismissedReview, id: 20, state: 'APPROVED',
        submitted_at: '2026-08-08T04:00:00Z',
      },
    ]);
    const result = gate({
      reviews: unresolved, comments: [approvalAt('2026-08-08T05:00:00Z')],
    });
    assert.equal(result.passed, false);
    assert.ok(result.notes.some((note) => note.includes('unproven timing')));
    assert.equal(gate({
      reviews: unresolved,
      comments: [
        approvalAt('2026-08-08T05:00:00Z'),
        comment('other-admin', 'APPROVE', headSha, {
          user: { login: 'other-admin' }, squadAdminOverride: true,
        }),
      ],
    }).passed, true, 'uncertainty only suppresses the affected account');
  }
  assert.equal(warnings.length, 1);
  assert.match(warnings[0], /event lookup failed.*fail closed/);
});

test('dismissal chronology supersedes review IDs and tied approvals in native-only evaluations', () => {
  const dismissed = {
    id: 1, state: 'DISMISSED', commitId: headSha, login: 'jpapiez', isAdmin: true,
    submittedAt: '2026-08-08T01:00:00Z', dismissedAt: '2026-08-08T03:00:00Z',
  };
  for (const time of ['2026-08-08T02:00:00Z', dismissed.dismissedAt]) {
    const approval = { ...dismissed, id: 999, state: 'APPROVED', submittedAt: time };
    for (const reviews of [[dismissed, approval], [approval, dismissed]]) {
      assert.equal(gate({ reviews }).passed, false);
    }
  }
  assert.equal(gate({
    reviews: [dismissed, {
      ...dismissed, id: 999, state: 'APPROVED', submittedAt: '2026-08-08T04:00:00Z',
    }],
  }).override, 'github-review');
});

test('unproven dismissals still require the same head and authenticated account', () => {
  const dismissal = {
    state: 'DISMISSED', commitId: headSha, login: 'jpapiez', isAdmin: true,
    submittedAt: '2026-08-08T00:00:00Z',
  };
  const comments = [comment('jpapiez', 'APPROVE', headSha, { squadAdminOverride: true })];
  for (const review of [
    { ...dismissal, commitId: staleSha },
    { ...dismissal, isAdmin: false },
    { ...dismissal, login: 'other-admin' },
  ]) {
    assert.equal(gate({ comments, reviews: [review] }).passed, true);
  }
  const result = gate({ comments, reviews: [dismissal] });
  assert.equal(result.passed, false);
  assert.ok(result.notes.some((note) => note.includes('unproven timing')));
});

test('a later native owner approval clears their earlier comment rejection', () => {
  const result = gate({
    comments: [comment('jpapiez', 'REQUEST_CHANGES', headSha, { squadAdminOverride: true })],
    reviews: [{
      state: 'APPROVED', commitId: headSha, login: 'jpapiez', isAdmin: true,
      submittedAt: '2026-08-08T02:00:00Z',
    }],
  });
  assert.equal(result.passed, true);
  assert.equal(result.override, 'github-review');
});

test('a later explicit owner comment revokes or replaces their native approval', () => {
  for (const verdict of ['APPROVE', 'REQUEST_CHANGES']) {
    const result = gate({
      reviews: [{
        state: 'APPROVED', commitId: headSha, login: 'jpapiez', isAdmin: true,
        submittedAt: '2026-08-08T00:00:00Z',
      }],
      comments: [comment('jpapiez', verdict, headSha, { squadAdminOverride: true })],
    });
    assert.equal(result.override, 'owner-comment');
    assert.equal(result.passed, verdict === 'APPROVE');
  }
});

test('owner decision ordering is independent of comment input order', () => {
  const older = comment('jpapiez', 'REQUEST_CHANGES', headSha, {
    id: 1, squadAdminOverride: true,
  });
  const newer = comment('jpapiez', 'APPROVE', headSha, {
    id: 2, squadAdminOverride: true,
  });
  for (const comments of [[older, newer], [newer, older]]) {
    assert.equal(gate({ comments }).passed, true);
  }
});

test('cross-channel timestamp ties cannot clear an owner rejection', () => {
  for (const nativeApproves of [true, false]) {
    const result = gate({
      reviews: [{
        id: 999, state: nativeApproves ? 'APPROVED' : 'CHANGES_REQUESTED',
        commitId: headSha, login: 'jpapiez', isAdmin: true,
        submittedAt: '2026-08-08T01:00:00Z',
      }],
      comments: [comment('jpapiez', nativeApproves ? 'REQUEST_CHANGES' : 'APPROVE',
        headSha, { id: 1000, squadAdminOverride: true })],
    });
    assert.equal(result.passed, false);
    assert.match(result.description, /^REQUEST_CHANGES/);
  }
});

test('comment ID ordering cannot erase a tied native rejection through an intermediate comment', () => {
  const comments = [
    comment('jpapiez', 'REQUEST_CHANGES', headSha, { id: 1, squadAdminOverride: true }),
    comment('jpapiez', 'APPROVE', headSha, { id: 2, squadAdminOverride: true }),
  ];
  for (const ordered of [comments, [...comments].reverse()]) {
    const result = gate({
      reviews: [{
        id: 100, state: 'CHANGES_REQUESTED', commitId: headSha, login: 'jpapiez',
        isAdmin: true, submittedAt: '2026-08-08T01:00:00Z',
      }],
      comments: ordered,
    });
    assert.equal(result.passed, false);
  }
});

test('a revoked owner comment cannot fall back to an agent record for a rostered login', () => {
  const result = gate({
    changedPaths: ['docs/ARCHITECTURE.md'],
    roster: new Set([...roster, 'jpapiez']),
    comments: [comment('jpapiez', 'APPROVE', headSha, { squadAdminOverride: true })],
    reviews: [{
      state: 'DISMISSED', commitId: headSha, login: 'jpapiez', isAdmin: true,
      submittedAt: '2026-08-08T02:00:00Z',
      dismissedAt: '2026-08-08T03:00:00Z',
    }],
  });
  assert.equal(result.passed, false);
  assert.match(result.description, /^BLOCKED/);
});

test('stale owner approvals cannot clear a current rejection, even across a proven sync', () => {
  const owner = comment('jpapiez', 'APPROVE', staleSha, { squadAdminOverride: true });
  const result = gate({
    carriedShas: new Set([staleSha]),
    comments: [owner],
    reviews: [{
      state: 'CHANGES_REQUESTED', commitId: headSha, login: 'jpapiez', isAdmin: true,
    }],
  });
  assert.equal(result.passed, false);
  const collected = collectVerdicts([owner], headSha, { carriedShas: new Set([staleSha]) });
  assert.equal(collected.current.size, 0);
  assert.equal(collected.stale.length, 1);
});

test('unauthenticated or agent-named comments cannot enter the owner timeline', () => {
  for (const owner of [
    comment('jpapiez', 'APPROVE', headSha, {
      squadAdminOverride: true, squadWriteAccess: false,
    }),
    comment('jpapiez', 'APPROVE', headSha, {
      squadAdminOverride: true, user: { login: 'stranger' },
    }),
    comment('bishop', 'APPROVE', headSha, { squadAdminOverride: true }),
  ]) {
    const result = gate({
      comments: [owner],
      reviews: [{
        state: 'CHANGES_REQUESTED', commitId: headSha, login: 'jpapiez', isAdmin: true,
        submittedAt: '2026-08-08T00:00:00Z',
      }],
    });
    assert.equal(result.passed, false);
  }
});

test('delta-only panel rereview requires a fresh quorum at the new head', () => {
  const previousRound = ['bishop', 'hicks', 'vasquez'].map((member) =>
    comment(member, member === 'hicks' ? 'REQUEST_CHANGES' : 'APPROVE', staleSha));
  const revisionRound = ['bishop', 'hicks', 'vasquez'].map((member) => {
    const record = comment(member, 'APPROVE');
    record.body += `\n\nReviewed revision delta ${staleSha} to ${headSha}; prior findings resolved.`;
    return record;
  });
  const input = { changedPaths: ['scripts/ci/gh-api.mjs'] };
  for (const freshCount of [0, 1]) {
    const result = gate({
      ...input, comments: [...previousRound, ...revisionRound.slice(0, freshCount)],
    });
    assert.equal(result.passed, false);
    assert.deepEqual(result.requiredMembers, ['bishop', 'hicks', 'vasquez']);
  }
  const result = gate({ ...input, comments: [...previousRound, ...revisionRound.slice(0, 2)] });
  assert.equal(result.passed, true);
  assert.match(result.description, /^REVIEWED \(self-attested\)/);
  assert.deepEqual(result.carried, []);
});

test('unresolved head SHA fails closed', () => {
  assert.equal(gate({ headSha: 'not-a-sha' }).state, 'error');
});

test('documentation-only classification honours the policy carve-outs', () => {
  assert.equal(classifyChangeScope(['docs/API.md']).docsOnly, true);
  assert.equal(classifyChangeScope(['README.md']).docsOnly, true);
  for (const path of [
    'docs/design/mockups.html',
    'mobile/docs/distill/mockups.html',
    'mobile/docs/distill/PLAN.md',
  ]) {
    assert.equal(classifyChangeScope([path]).docsOnly, true, path);
    assert.equal(classifyChangeScope([path]).highRisk, false, path);
  }
  assert.equal(classifyChangeScope([]).docsOnly, false);
  for (const carveOut of [
    '.github/workflows/ci.yml',
    '.github/copilot-instructions.md',
    '.github/ralph-reference.md',
    '.github/instructions/a11y.instructions.md',
    '.github/chatmodes/debug.chatmode.md',
    '.squad/templates/ralph-reference.md',
    '.github/agents/squad.agent.md',
    '.github/skills/testing/SKILL.md',
    '.copilot/skills/reflect/SKILL.md',
    'AGENTS.md',
    'CLAUDE.md',
    'SECURITY.md',
    'LICENSE',
    'docs/api-contract.md',
    'src/Web/ReactApp/package.json',
    'src/api/Program.cs',
  ]) {
    assert.equal(
      classifyChangeScope([carveOut]).highRisk, true,
      `${carveOut} must take the full gate`,
    );
  }
  assert.equal(classifyChangeScope(['docs/API.md', 'src/api/Program.cs']).docsOnly, false);
  assert.equal(classifyChangeScope(['docs/screenshot.png']).highRisk, true);
  assert.equal(classifyChangeScope(['docs/security.html']).highRisk, true);
  assert.equal(classifyChangeScope(['docs/design/MOCKUPS.HTML']).docsOnly, true);
  for (const lookalike of [
    'Docs/mockups.html',
    'Mobile/docs/mockups.html',
    'mobile/Docs/mockups.html',
    'docs-extra/mockups.html',
    'src/docs/mockups.html',
  ]) {
    assert.equal(classifyChangeScope([lookalike]).highRisk, true, lookalike);
  }
  for (const paths of [
    ['mobile/docs/distill/mockups.html', 'docs/security.html'],
    ['docs/security.html', 'mobile/docs/distill/mockups.html'],
    ['docs/design/mockups.html', '.github/workflows/ci.yml'],
    ['.github/workflows/ci.yml', 'docs/design/mockups.html'],
  ]) {
    assert.equal(classifyChangeScope(paths).highRisk, true, paths.join(','));
  }
});

test('high-risk classification is order-independent for mixed changes', () => {
  const standardPath = 'src/Web/ReactApp/src/components/Button.tsx';
  const highRiskPath = 'src/api/Program.cs';
  for (const paths of [
    [standardPath, highRiskPath],
    [highRiskPath, standardPath],
  ]) {
    const scope = classifyChangeScope(paths);
    assert.equal(scope.highRisk, true, paths.join(', '));
    assert.equal(scope.docsOnly, false, paths.join(', '));
  }
});

test('high-risk classification covers access control, protocol, and release automation', () => {
  for (const path of [
    'src/modules/Farm.Modules.Identity/Controllers/AuthController.cs',
    'src/modules/Farm.Modules.Identity/Controllers/Admin/RolesController.cs',
    'src/infra/Data/AppDbContext.cs',
    'src/infra/Data/Configurations/RefreshTokenConfiguration.cs',
    'src/infra/Domain/Printer.cs',
    'src/infra/Services/SignalR/PrinterHub.cs',
    'src/modules/Farm.Modules.Printers/Controllers/PrintersController.cs',
    'mobile/scripts/release-beta.sh',
    '.devcontainer/post-create.sh',
    '.githooks/setup.sh',
    'src/Web/ReactApp/.env.example',
    'src/Web/ReactApp/src/types/api.ts',
    'mobile/PrintFarmer/Models/FarmShape.swift',
    'proto/slicer_jobs.proto',
    'scripts/publish-to-public.sh',
    'deploy/nginx/nginx.conf',
    '.devcontainer/Dockerfile',
    'squad.config.ts',
    'agentrc.config.json',
    'skills-lock.json',
    'VERSION',
    'cliff.toml',
    '.mcp.json',
    '.gitattributes',
    'src/slicer/Farm.Slicer.Host/appsettings.json',
    'mobile/PrintFarmer/PrintFarmer.entitlements',
    '.agents/skills/frontend-design/SKILL.md',
    'src/api/Farm.Web.Api.csproj',
    'src/Directory.Build.props',
    'global.json',
    'dotnet-tools.json',
  ]) {
    assert.equal(classifyChangeScope([path]).highRisk, true, path);
  }
});

test('known API wire models and shared Layout escalate while vetted presentation paths stay standard', () => {
  for (const path of [
    'mobile/PrintFarmer/Models/FarmShape.swift',
    'src/Web/ReactApp/src/types/api.ts',
    'src/Web/ReactApp/src/common/components/Layout.tsx',
  ]) {
    assert.equal(classifyChangeScope([path]).highRisk, true, path);
  }
  for (const path of [
    'mobile/PrintFarmer/Views/PrinterView.swift',
    'src/Web/ReactApp/e2e/emulator/cameras.spec.ts',
    'src/Web/ReactApp/src/components/PrinterCard.tsx',
  ]) {
    assert.equal(classifyChangeScope([path]).highRisk, false, path);
  }
});

test('a standard UI path remains high-risk when the workflow includes a high-risk path', () => {
  const newPath = 'src/Web/ReactApp/src/components/PrinterCard.tsx';
  const previousPath = 'src/api/PublicContract.cs';
  assert.equal(classifyChangeScope([newPath]).highRisk, false);
  assert.equal(classifyChangeScope([previousPath]).highRisk, true);
  const scope = classifyChangeScope([newPath, previousPath]);
  assert.equal(scope.highRisk, true);
});

test('missed sensitive and unrecognized non-prose paths fail closed', () => {
  for (const path of [
    'src/Web/ReactApp/src/features/integrations/ApiKeyForm.tsx',
    'src/Web/ReactApp/src/features/security/SessionSecurity.tsx',
    'mobile/PrintFarmer/Services/SigningService.swift',
    'mobile/PrintFarmer/Infrastructure/KeychainStore.swift',
    'deploy/grafana/dashboards/farm-overview.json',
    'assets/firmware/unknown-format.bin',
  ]) {
    const scope = classifyChangeScope([path]);
    assert.equal(scope.highRisk, true, path);
  }
  assert.match(
    classifyChangeScope(['assets/firmware/unknown-format.bin']).reason,
    /not a known low-risk path/,
  );
});

test('the documented full-gate escalation list matches the code exactly', async () => {
  // These drifted apart once: the code force-escalated paths the docs never
  // mentioned, so a reader could not tell which changes take the full gate.
  const instructions = await readFile(
    path.join(repositoryRoot, '.github', 'copilot-instructions.md'), 'utf8',
  );
  const section = instructions.slice(
    instructions.indexOf('**How the gate automates this.**'),
  ).slice(0, 2000);

  for (const prefix of fullGatePrefixes) {
    assert.ok(
      section.includes(`\`${prefix}**\``),
      `${prefix}** must be documented as always taking the full gate`,
    );
  }
  for (const file of fullGateFiles) {
    // Documented in their conventional casing.
    assert.match(
      section, new RegExp(file.replace('.', '\\.'), 'i'),
      `${file} must be documented as always taking the full gate`,
    );
  }
  // ...and nothing may be documented that the code does not actually escalate.
  const documentedPrefixes = [...section.matchAll(/`(\.[a-z]+\/)\*\*`/g)]
    .map((match) => match[1]);
  for (const documented of documentedPrefixes) {
    assert.ok(
      fullGatePrefixes.includes(documented),
      `${documented}** is documented but not escalated by the code`,
    );
  }
});

test('every exported full-gate path is actually escalated', () => {
  for (const prefix of fullGatePrefixes) {
    assert.equal(classifyChangeScope([`${prefix}notes.md`]).highRisk, true, prefix);
  }
  for (const file of fullGateFiles) {
    assert.equal(classifyChangeScope([file]).highRisk, true, file);
    assert.equal(classifyChangeScope([file.toUpperCase()]).highRisk, true, file);
  }
});

test('PR authorship prefers an explicit declaration over inference', () => {
  const resolved = resolveAuthorMembers({
    prBody: 'Squad-Author: Vasquez\n\nCloses #1',
    branchName: 'dev/jpapiez/parker-issue-1',
    linkedIssueLabels: ['squad:⚙️ parker'],
    roster,
  });
  assert.deepEqual([...resolved.members], ['vasquez']);
  assert.match(resolved.source, /Squad-Author/);
});

test('PR authorship falls back to the linked issue label, then the branch name', () => {
  const fromIssue = resolveAuthorMembers({
    linkedIssueLabels: ['squad:⚙️ parker', 'priority:p1'],
    branchName: 'dev/jpapiez/dallas-thing',
    roster,
  });
  assert.deepEqual([...fromIssue.members], ['parker']);

  const fromBranch = resolveAuthorMembers({
    branchName: 'dev/jpapiez/dallas-thing',
    roster,
  });
  assert.deepEqual([...fromBranch.members], ['dallas']);

  const unresolved = resolveAuthorMembers({ branchName: 'dev/jpapiez/x', roster });
  assert.equal(unresolved.members.size, 0);
  assert.equal(unresolved.source, 'unresolved');
});

test('a required panel member who authored a high-risk PR blocks without substitution', () => {
  const result = evaluateGate({
    headSha,
    changedPaths: ['src/api/Program.cs'],
    comments: [
      comment('hicks', 'APPROVE'),
      comment('vasquez', 'APPROVE'),
      comment('dallas', 'APPROVE'),
    ],
    reviews: [],
    roster,
    authorMembers: new Set(['bishop']),
    authorSource: 'PR body Squad-Author',
    squadLabeled: true,
  });
  assert.equal(result.scope, undefined);
  assert.equal(result.passed, false);
  assert.equal(result.requiredMembers.join(), 'bishop,hicks,vasquez');
  assert.match(result.description, /required panel member bishop is the PR author/);
  assert.match(result.reason, /no substitute is permitted/);
});

test('auto-scoping refuses forks and unrostered self-declared authors', () => {
  const inRoster = { authorMembers: new Set(['bishop']), roster, isFork: false };
  assert.equal(canAutoScope(inRoster), true);

  // A fork PR controls both its body and its branch name, which are exactly the
  // inputs resolveAuthorMembers reads. If forks could auto-scope, an outsider
  // could place their own PR into the gate's scope.
  assert.equal(canAutoScope({ ...inRoster, isFork: true }), false);

  // resolveAuthorMembers does NOT validate a declared Squad-Author against the
  // roster, so canAutoScope must, or one line of PR body text self-scopes.
  const declared = resolveAuthorMembers({
    prBody: 'Squad-Author: attacker',
    branchName: 'feature/x',
    roster,
  });
  assert.deepEqual([...declared.members], ['attacker']);
  assert.equal(
    canAutoScope({ authorMembers: declared.members, roster, isFork: false }),
    false,
  );

  // Every member must be rostered, not merely one of them: a `some` check would
  // let an attacker ride along by naming a real member beside themselves.
  assert.equal(
    canAutoScope({ authorMembers: new Set(['bishop', 'attacker']), roster, isFork: false }),
    false,
  );
  assert.equal(
    canAutoScope({ authorMembers: new Set(['bishop', 'hicks']), roster, isFork: false }),
    true,
  );

  assert.equal(canAutoScope({ authorMembers: new Set(), roster, isFork: false }), false);
  assert.equal(canAutoScope({}), false);
});

test('workflow keeps its default-branch, SHA-binding and least-privilege controls', async () => {
  const workflow = (await readFile(
    path.join(repositoryRoot, '.github', 'workflows', 'squad-review-verdict.yml'),
    'utf8',
  )).replaceAll('\r\n', '\n');

  assert.match(workflow, /^\s+statuses: write$/m);
  // pull-requests: write is intentional — this workflow applies the scope label
  // itself. It is the ONLY write scope beyond statuses, and it does not let a PR
  // influence the judgement: the gate logic is always read from the default
  // branch. contents: write would, so it stays out.
  assert.match(workflow, /^\s+pull-requests: write$/m);
  assert.doesNotMatch(workflow, /contents: write/);
  assert.doesNotMatch(workflow, /(?:actions|checks|packages|id-token): write/);
  // A pull_request (head-ref) trigger would let a PR rewrite its own gate.
  assert.doesNotMatch(workflow, /^\s{2}pull_request:$/m);
  // pull_request_target never started (issue #4039) and was removed; the gate
  // re-evaluates only on PR comments, reviews and manual dispatch.
  assert.doesNotMatch(workflow, /^\s{2}pull_request_target:$/m);
  assert.match(workflow, /^\s{2}issue_comment:$/m);
  assert.match(workflow, /^\s{2}pull_request_review:$/m);
  assert.match(workflow, /^\s{2}workflow_dispatch:$/m);
  assert.match(workflow, /ref: \$\{\{ github\.event\.repository\.default_branch \}\}/);
  assert.match(workflow, /persist-credentials: false/);
  assert.match(workflow, /squad-verdict-gate\.mjs/);
  assert.match(workflow, /gate\.changedPathsFromFiles\(files, pull\.changed_files\)/);
  assert.match(workflow, /shape\.reviewer !== gate\.designReviewer && shape\.headSha !== headSha/);
  assert.match(workflow, /sparse-checkout: \|\s+scripts\/ci\s+scripts\/design/);
  assert.match(workflow, /PR changed-file scope or review evidence unavailable\/incomplete/);
  assert.match(workflow, /getCollaboratorPermissionLevel/);
  assert.match(workflow, /gate\.hasWriteAccess\(await permissionOf\(login\)\)/);
  assert.match(workflow, /gate\.hasAdminAccess\(await permissionOf\(login\)\)/);
  assert.match(workflow, /squadWriteAccess: await canWrite\(login\)/);
  assert.match(workflow, /shape\.reviewer === gate\.normalizeMember\(login\)/);
  assert.match(workflow, /await isAdmin\(login\)/);
  assert.match(workflow, /comment\.squadAdminOverride = true/);
  assert.match(workflow, /commitId: review\.commit_id/);
  assert.match(workflow, /submittedAt: review\.submitted_at/);
  assert.match(workflow, /login: review\.user\?\.login/);
  // Fork PRs must never accept an agent record, but an administrator's native
  // approval is still evaluated in code rather than deferred to prose.
  assert.match(workflow, /fork PR needs a repository administrator/);
  assert.match(workflow, /if \(forkResult\.override === 'github-review'\)/);
  assert.match(workflow, /types: \[created, edited, deleted\]/);
  assert.match(
    workflow,
    /run-name: "Squad review record for PR #\$\{\{ github\.event\.pull_request\.number/,
  );
  // The gate must not present itself as independent review or four-eyes.
  assert.match(workflow, /THIS IS NOT INDEPENDENT REVIEW/);
  assert.match(workflow, /NO SEPARATION OF DUTIES/);
  assert.match(workflow, /QUALITY\s*#?\s*HEURISTIC/i);
  // ...including in the job summary, which is the surface a human scans first.
  assert.match(workflow, /addHeading\('Squad review record \(self-attested\)'\)/);
  assert.match(workflow, /Self-attested review records/);
  assert.doesNotMatch(workflow, /'Approvals'/);
  assert.doesNotMatch(workflow, /Stale verdicts/);
  assert.doesNotMatch(workflow, /Squad pre-PR verdict gate/);
  assert.doesNotMatch(workflow, /\? 'PASS'/);
});

test('the gate is scoped to squad-labelled pull requests', () => {
  // Scope marker recognition.
  assert.equal(hasSquadScopeLabel([{ name: 'squad' }]), true);
  assert.equal(hasSquadScopeLabel(['squad']), true);
  assert.equal(hasSquadScopeLabel([{ name: ' Squad ' }]), true, 'trimmed, case-insensitive');
  assert.equal(hasSquadScopeLabel([]), false);
  assert.equal(hasSquadScopeLabel([{ name: 'squadron' }]), false, 'no prefix matching');
  // A member-assignment label names who is responsible, not that the PR is in
  // scope; counting it would drag routine triage back into the gate.
  assert.equal(hasSquadScopeLabel([{ name: 'squad:bishop' }]), false);
  assert.equal(hasSquadScopeLabel([null, undefined, { }]), false, 'malformed entries');

  // An unlabelled PR is out of scope and says so, rather than emitting a
  // BLOCKED that nobody can clear without staging a fake agent review.
  const out = gate({ squadLabeled: false });
  assert.equal(out.state, 'success');
  assert.equal(out.scope, 'out-of-scope');
  assert.match(out.description, /^NOT_APPLICABLE @ [0-9a-f]{12}: not a squad PR \(no 'squad' label\)$/);
  assert.equal(out.approvals.length, 0);

  // Scope is evaluated before everything else: a full panel of records on an
  // unlabelled PR still reports out of scope rather than REVIEWED, so an
  // out-of-scope PR can never accumulate merge evidence.
  const withRecords = gate({
    squadLabeled: false,
    comments: [comment('bishop', 'APPROVE'), comment('hicks', 'APPROVE'), comment('vasquez', 'APPROVE')],
  });
  assert.equal(withRecords.scope, 'out-of-scope');
  assert.doesNotMatch(withRecords.description, /REVIEWED/);

  // Callers that forget the flag must fail safe to out-of-scope, never to an
  // empty-panel evaluation that could look like a pass.
  const omitted = evaluateGate({ headSha, changedPaths: ['src/api/Program.cs'], roster });
  assert.equal(omitted.scope, 'out-of-scope');

  // Labelled PRs still take the full gate.
  const inScope = gate({ squadLabeled: true });
  assert.equal(inScope.scope, undefined);
  assert.match(inScope.description, /^BLOCKED @ [0-9a-f]{12}: no review recorded/);
});

test('the sync carry-forward workflow wiring stays intact', async () => {
  // Regression coverage for the merge-commit bug this rewrite fixes: the
  // workflow must compute the ancestry check AND the diff-equality check
  // against the base ref — not the old commit-SET-membership shape passed
  // directly into the gate — and must thread the resulting `carriedShas`
  // into `gate.evaluateGate`. A silent revert back to the commit-list design
  // would reintroduce a feature that never actually fires for a real
  // `git merge` sync. It must also still verify every non-base commit
  // introduces nothing beyond a clean merge of its own two parents
  // (regression coverage for the revert-then-readd gap, AND for the
  // follow-up bug where "content-empty against first parent" was proven
  // wrong against this repo's own history — see the module docstring).
  const workflow = await readFile(
    path.join(repositoryRoot, '.github/workflows/squad-review-verdict.yml'), 'utf8',
  );

  // Ancestry compare (condition 1) still targets old-sha...head.
  assert.match(workflow, /basehead: `\$\{oldSha\}\.\.\.\$\{headSha\}`/);
  // Diff-equality compares (condition 2) target the base ref on BOTH sides —
  // not old-sha...head or base...head alone, which is the exact shape that
  // let a sync merge commit sit in both "new" and "ahead of base" sets.
  assert.match(workflow, /basehead: `\$\{baseRef\}\.\.\.\$\{oldSha\}`/);
  assert.match(workflow, /basehead: `\$\{baseRef\}\.\.\.\$\{headSha\}`/);

  // The gate call receives file lists, not raw commit-SHA sets, plus the
  // ancestry status, a files-truncation guard, and the clean-merge proof for
  // non-base commits (condition 3).
  assert.match(workflow, /reviewedDiffFiles:\s*reviewedFiles/);
  assert.match(workflow, /currentDiffFiles:\s*currentFiles/);
  assert.match(workflow, /recordAncestryStatus:\s*ancestryCompare\.status/);
  assert.match(workflow, /filesMayBeTruncated:/);
  assert.match(workflow, /compareFilesCap/);
  assert.match(workflow, /nonBaseCommitsIntroduceNoExtraContent/);

  // Condition 3's own per-commit check: for each non-base commit, the
  // workflow must fetch its parents, require EXACTLY two (reject ordinary
  // single-parent commits and octopus merges outright), and compare the
  // commit's own diff against `compare(parent1...parent2)` — NOT check for
  // an empty own-diff, which is a real, verified-wrong assumption for a
  // clean merge (its own diff against first parent naturally includes
  // everything pulled in from the base side).
  assert.match(workflow, /getCommit\(/);
  assert.match(workflow, /parentShas\.length !== 2/);
  assert.match(workflow, /basehead: `\$\{parentShas\[0\]\}\.\.\.\$\{parentShas\[1\]\}`/);
  assert.match(workflow, /gate\.mergePathsNeedingContentProof\(\s*singleCommitFiles, parentsCompareFiles,?\s*\)/);
  // Issue #2801: overlapping files get a content-level three-way proof
  // against the GitHub-reported merge base, cross-checked against the listed
  // blob SHAs, and only proven paths reach condition 2's relaxation.
  assert.match(workflow, /parentsCompare\.merge_base_commit\?\.sha/);
  assert.match(workflow, /gate\.isCleanThreeWayMerge\(/);
  assert.match(workflow, /scripts\/ci\/git-merge-file\.mjs/);
  assert.match(workflow, /gitMerge: gitMergeFile\(\{/);
  assert.match(workflow, /merged\?\.sha !== blobShaFor\(singleCommitFiles, filePath\)/);
  assert.match(workflow, /theirs\?\.sha !== blobShaFor\(parentsCompareFiles, filePath\)/);
  assert.match(workflow, /contentVerifiedPaths\.add\(filePath\)/);
  assert.match(workflow, /contentVerifiedPaths,\s*\n\s*\}\);/);
  assert.match(workflow, /toString\('latin1'\)/);
  assert.doesNotMatch(workflow, /singleCommit\.files\s*\?\?\s*\[\]\)\.length\s*>\s*0/);
  // This per-commit equality check has its own truncation exposure. For
  // `singleCommit`, the workflow checks BOTH the length-vs-cap heuristic
  // AND a stronger signal: `stats.total` (additions + deletions summed
  // across the WHOLE commit, independent of the 300-file cap on `files` —
  // verified empirically against a real commit with >300 changed files)
  // must equal the sum computed from the returned `files`. The length
  // check alone is kept because a `stats.total` match is not sufficient by
  // itself — a truncated page whose missing files happen to be pure
  // renames (0 additions, 0 deletions) would still sum-match. Either
  // signal firing disqualifies. `compare(parent1...parent2)` has no
  // equivalent total, so `parentsCompare.files` uses only the
  // length-vs-cap heuristic used for the top-level diffs.
  assert.match(workflow, /singleCommitFiles\.length >= compareFilesCap/);
  assert.match(workflow, /singleCommit\.stats\?\.total/);
  assert.match(workflow, /singleCommitFilesSum !== singleCommit\.stats\.total/);
  assert.match(workflow, /singleCommitFilesTruncated/);
  assert.match(workflow, /parentsCompareFiles\.length >= compareFilesCap/);

  // The bulk commit lists that feed condition 3 must be checked for
  // truncation too — otherwise Vasquez's pagination concern reopens the
  // instant commit lists come back into the picture for condition 3.
  assert.match(workflow, /commitsIncomplete/);
  assert.match(workflow, /total_commits/);

  // The old shape (raw commit-SHA sets passed directly as the gate's own
  // condition-2 inputs) must be gone entirely — its presence would mean the
  // original buggy design crept back in alongside the new one.
  assert.doesNotMatch(workflow, /newCommitShas/);

  // Eligibility still fails closed and still threads into evaluateGate.
  assert.match(workflow, /carriedShas\.add\(oldSha\)/);
  assert.match(workflow, /carriedShas,\s*\n/);
  assert.match(workflow, /Treating the record as superseded\./);
});

test('the scoping workflow wiring stays intact', async () => {
  const workflow = await readFile(
    path.join(repositoryRoot, '.github/workflows/squad-review-verdict.yml'), 'utf8',
  );
  // Scope is checked before the fork branch, and both real call sites declare
  // their scope explicitly rather than relying on the default.
  assert.match(workflow, /gate\.hasSquadScopeLabel\(pull\.labels \?\? \[\]\)/);
  assert.match(workflow, /squadLabeled: false/);
  assert.match(workflow, /squadLabeled: true/);
  // The label changes scope. With no pull_request_target trigger (issue
  // #4039), a label move is re-evaluated by the next comment or review, or by
  // a manual dispatch naming the PR.
  assert.match(workflow, /^\s{2}workflow_dispatch:\s+inputs:\s+pr_number:/m);
  assert.match(workflow, /\|\| inputs\.pr_number/);

  // Labelling lives in THIS workflow, guarded by canAutoScope, and needs write
  // access to do it. A separate labelling workflow is not a valid refactor: the
  // default GITHUB_TOKEN does not start new workflow runs, so its `labeled`
  // event would never re-trigger the evaluation that depends on it.
  assert.match(workflow, /gate\.canAutoScope\(/);
  assert.match(workflow, /issues\.addLabels/);
  assert.match(workflow, /pull-requests: write/);
  assert.match(workflow, /isFork/);

  // Labelling must not migrate back out into a dedicated workflow: the default
  // GITHUB_TOKEN does not start new workflow runs, so a separate labeller's
  // `labeled` event would never re-trigger the evaluation that depends on it.
  //
  // The primary guard keys on CAPABILITY, not on call sites. Scoped precisely:
  // a workflow cannot write a label using GITHUB_TOKEN by ANY mechanism —
  // issues.addLabels, issues.update, GraphQL addLabelsToLabelable, `gh pr edit
  // --add-label`, actions/labeler, raw REST — without granting GITHUB_TOKEN
  // `issues: write` or `pull-requests: write` (or `write-all`). GitHub enforces
  // that at the token level; scanning for call sites cannot, because the
  // transports are open-ended and the label value can be indirected through a
  // variable. The answerable question is "which workflows COULD label with the
  // default token", which the permissions block decides; "which workflows DO
  // label" is not decidable by regex.
  //
  // KNOWN, ACCEPTED RESIDUAL: the `permissions:` block constrains only
  // GITHUB_TOKEN. A workflow holding just `contents: write` that runs, say,
  // `gh pr edit --add-label squad` authenticated with a `secrets.*` PAT or a
  // GitHub App token bypasses this guard entirely, because that token's scopes
  // are not visible in the workflow file. Detecting it is out of scope here and
  // ruled non-blocking; it lives within the documented residual below. Do not
  // read the capability claim as absolute — it is a GITHUB_TOKEN claim only.
  //
  // RESIDUAL, stated plainly: this is defence-in-depth against a future refactor
  // reintroducing a standalone labeller. It is NOT the enforced safety property.
  // That is gate.canAutoScope, which refuses forks and unrostered authors and is
  // mutation-tested above. A workflow on the allowlist is trusted not to apply
  // the bare scope label; the secondary guard checks the obvious ways it might,
  // but cannot prove absence.
  const workflowDir = path.join(repositoryRoot, '.github/workflows');
  const names = (await readdir(workflowDir)).filter((n) => /\.ya?ml$/i.test(n));
  const bodies = new Map();
  for (const name of names) {
    bodies.set(name, await readFile(path.join(workflowDir, name), 'utf8'));
  }

  // GITHUB_TOKEN can be granted label-write capability in several YAML shapes,
  // all of which GitHub Actions accepts and all of which a regex over the raw
  // text kept missing — three rounds running, each defeat a piece of valid YAML:
  //
  //   permissions: { issues: write }       flow mapping (grant not on its own line)
  //   permissions:                         block mapping with a quoted inner
  //     'issues': "write"                   key and value
  //   "permissions": {"issues": "write"}   quoted OUTER key, defeating both the
  //                                         capability regex and the /^permissions:/
  //                                         "inherits default" filter at once
  //
  // Block vs flow, quoted vs unquoted, outer-quoted vs bare — these are surface
  // syntax that all parse to the SAME structure. So DO NOT match text here: parse
  // the workflow with a real YAML parser and inspect the resulting object. Every
  // regex attempt was correct-but-incomplete, and an incomplete capability check
  // is worse than none because a miss silently admits a label writer. Parsing
  // makes the whole "valid YAML the regex didn't anticipate" class disappear —
  // if you are tempted to "simplify" this back to a regex, re-read this note.
  const parseWorkflow = (name) => {
    try {
      return yaml.load(bodies.get(name)) ?? {};
    } catch (error) {
      // Fail loudly and closed. An unparseable workflow must never be silently
      // treated as non-capable; it must break this test instead.
      assert.fail(`workflow ${name} is not parseable YAML: ${error.message}`);
    }
  };
  const docs = new Map(names.map((n) => [n, parseWorkflow(n)]));

  // Every permissions mapping declared in a file: the top-level one plus each
  // job's own `jobs.<id>.permissions`. A grant at either level is a capability.
  const permissionBlocks = (doc) => {
    const blocks = [];
    if (doc && typeof doc === 'object' && 'permissions' in doc) {
      blocks.push(doc.permissions);
    }
    const jobs = doc && typeof doc === 'object' ? doc.jobs : undefined;
    if (jobs && typeof jobs === 'object') {
      for (const job of Object.values(jobs)) {
        if (job && typeof job === 'object' && 'permissions' in job) {
          blocks.push(job.permissions);
        }
      }
    }
    return blocks;
  };

  // A single permissions value grants label write if it is the `write-all`
  // scalar shorthand, or a mapping granting `issues: write` or
  // `pull-requests: write`. `permissions: {}` parses to an empty object and
  // grants nothing (a reviewer probe pins this); `read-all`, `read`, `none`,
  // and an absent block likewise grant nothing.
  const blockGrantsLabelWrite = (permissions) => {
    if (permissions === 'write-all') return true;
    if (typeof permissions !== 'object' || permissions === null) return false;
    return permissions.issues === 'write' ||
      permissions['pull-requests'] === 'write';
  };

  const grantsLabelWrite = (name) =>
    permissionBlocks(docs.get(name)).some(blockGrantsLabelWrite);

  // Workflows permitted to hold label-write capability. Adding an entry is a
  // deliberate act: any of these could apply the bare scope label and silently
  // place a PR in scope, which is what the review gate exists to prevent.
  const permittedLabelWriters = new Set([
    'close-linked-issues.yml',
    // epic-dependency-gate.yml holds `issues: write` only to read epic issues,
    // their sub_issues, and their blocked_by/blocking dependency edges, and to
    // create/update/delete its own status comment on the epic issue thread. It
    // triggers solely on `issues:` events (opened/edited/labeled/unlabeled/
    // reopened/closed), `schedule`, and `workflow_dispatch` — never on any
    // `pull_request*` event, and GitHub's `issues` webhook event never fires
    // for pull requests. Its script calls only issues.get, the sub_issues and
    // dependencies paginated reads, issues.listComments, issues.createComment,
    // issues.updateComment, and issues.deleteComment — no issues.addLabels, no
    // issues.update with a labels param, no GraphQL label mutation, no `gh pr
    // edit --add-label`, and no actions/labeler. It cannot apply the bare
    // `squad` scope label to a PR, confirmed by reading the file (see #2439).
    'epic-dependency-gate.yml',
    'squad-blocked-label-sync.yml',
    'squad-heartbeat.yml',
    'squad-issue-assign.yml',
    'squad-label-enforce.yml',
    'squad-review-verdict.yml',
    'squad-triage.yml',
    'sync-squad-labels.yml',
  ]);

  const capable = names.filter((n) => grantsLabelWrite(n));
  assert.deepEqual(
    capable.filter((n) => !permittedLabelWriters.has(n)), [],
    'a workflow not on the allowlist grants itself issues/pull-requests write and could ' +
    'therefore apply the bare squad scope label; if legitimate add it above, but first ' +
    'confirm it cannot place a PR in scope',
  );
  // Fail closed the other way too: a stale entry reserves a name and silently
  // widens the set a reintroduced labeller could occupy.
  assert.deepEqual(
    [...permittedLabelWriters].filter((n) => !capable.includes(n)), [],
    'the allowlist names a workflow that no longer holds label-write capability; prune it',
  );

  // A workflow omitting `permissions` inherits the repository default. Pinning
  // the exact set of blockless workflows catches a workflow GAINING or LOSING an
  // explicit `permissions:` block — an added block might grant label write, and a
  // removed one drops the file back onto the (unknown) repository default.
  //
  // "Has no explicit permissions block" is decided from the PARSED object, not
  // from text: the earlier `/^\s*permissions:/m` filter shared the quoted-outer-
  // key blind spot (`"permissions": {...}`), so a file could grant label write
  // yet still be counted as inheriting the default. `permissionBlocks(...)`
  // reflects the real structure at both the top level and every job.
  //
  // What this does NOT detect: the value of the repository-wide
  // `default_workflow_permissions` API setting. This test reads workflow files
  // only; it cannot see that setting, so flipping it from restricted to
  // permissive would make every blockless workflow label-capable WITHOUT
  // changing any file here and WITHOUT failing this test. That flip is guarded
  // elsewhere (org/repo settings), not by this assertion.
  const inheritsDefault = names
    .filter((n) => permissionBlocks(docs.get(n)).length === 0)
    .sort();
  assert.deepEqual(
    inheritsDefault,
    ['bootstrap-ubuntu-ci.yml', 'ci-lint.yml', 'compose-validate.yml',
     'enforce-path-casing.yml', 'prusa-preseed-build.yml', 'slicer-assets-ci.yml'],
    'a workflow gained or lost an explicit permissions block; one without a block ' +
    'inherits the repository default and is label-capable if that default is permissive',
  );

  // Secondary guard: a permitted writer must not start applying the BARE scope
  // label. Those seven apply `squad:*`, never `squad`. Covers the literal forms
  // plus assignment to a variable, which is how an indirected CLI call reads it.
  //
  // The last pattern (any `key: squad` line) is intentionally broad and WILL
  // also flag an innocuous line such as `name: squad` in a permitted writer.
  // That is left as-is on purpose: it fails toward MORE review, matching the
  // over-match doctrine above, and — critically — it is the only form that still
  // catches a label indirected through a variable like `SCOPE_LABEL: squad`,
  // which a reviewer specifically required. Narrowing it to exclude `name:`
  // would trade a harmless, self-announcing false positive (a failing test with
  // the offending file named) for the risk of a silent gap, a bad trade here.
  const bareScopeLabel = [
    /squadScopeLabel|canAutoScope/,
    /labels:\s*\[[^\]]*(['"])squad\1/,
    /--add-label[=\s]+['"]?squad['"]?(?![\w:-])/,
    /^\s*[A-Za-z_][\w-]*:\s*(['"])?squad\1?\s*$/m,
  ];
  const strays = capable.filter(
    (n) => n !== 'squad-review-verdict.yml' &&
           bareScopeLabel.some((re) => re.test(bodies.get(n))),
  );
  assert.deepEqual(
    strays, [],
    `squad scope labelling must stay in squad-review-verdict.yml; found: ${strays.join(', ')}`,
  );
});
