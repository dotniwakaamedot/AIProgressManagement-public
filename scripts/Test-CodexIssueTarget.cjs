// Node 24, no credentials. Execute the workflow's real target checks against a stateful gh double.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { createHash } = require('node:crypto');
const { join } = require('node:path');
const { runInNewContext } = require('node:vm');
const read = path => readFileSync(join(__dirname, '..', path), 'utf8').replaceAll('\r\n', '\n');
const workflow = name => read('.github/workflows/' + name + '.yml');
const yaml = workflow('process-codex-issue');
const source = yaml.split('ISSUE_READER: &issue_reader |\n')[1].split('\n          GH_TOKEN:')[0];
const fixtures = JSON.parse(read('tests/kanban/cases.json'));
const { repository: repo, ref, worker } = fixtures;
const base = 'repos/' + repo;
const endpoint = base + '/issues/42';
const bot = { type: 'Bot', login: 'github-actions[bot]' };
const actor = { type: 'User', login: 'trusted' };
const started = 'Codex execution started; this issue is on hold pending its result. Run: https://github.com/' +
  repo + '/actions/runs/800/attempts/1';
const issued = '2026-01-01T00:00:00Z';
const marker = (id, run) => '<!-- codex-request:v1:42:' + id + ':' + run + ':1 -->';

function setup(input = worker[0].input) {
  const { issue_number: number, request_id: id } = input;
  const entries = [];
  function comment(body, user = bot) {
    entries.push({ id: entries.length + 1, body, user, author_association: 'OWNER', created_at: issued, updated_at: issued });
    return entries.at(-1);
  }
  if (input.claim) comment(marker(id, input.claim.run_id));
  if (input.owner) {
    assert.equal(input.owner.event, 'schedule');
    assert.equal(input.owner.number, Number(number));
    comment(started.replace('/800/attempts/1', '/' + input.owner.run_id + '/attempts/' + input.owner.attempt));
  }
  if (input.recheck) {
    comment('### Codex の実行結果：要件確認待ち\n\n### Questions\n\n- A?\n\n<!-- codex-clarify:v1:123:1:789:' +
      createHash('sha256').update('').digest('hex') + ' -->');
    comment('Yes', actor);
  }
  const state = {
    entries, comment, posts: 0, labels: [], hold: { id: 789, actor: bot, event: 'labeled', label: { name: 'ai-needs-review' } },
    access: { user: actor, permission: input.permission ?? 'write' },
    run: { id: 800, run_attempt: 1, event: 'workflow_dispatch', actor, head_branch: ref, repository: { full_name: repo },
      status: 'in_progress', path: '.github/workflows/codex-issues.yml', display_title: 'codex-targeted ' + number + ' ' + id },
    issue: { number: 42, title: 'issue', body: '', state: input.issue ?? 'open', pull_request: input.is_pr ? {} : undefined,
      sub_issues_summary: { total: input.children?.length ?? 0 },
      issue_dependencies_summary: input.complete === false ? undefined : { blocked_by: input.blocked_by?.length ?? 0 } },
    prs: input.pr ? [{ number: 21 }] : [],
    refs: input.branch ? [{ ref: 'refs/heads/codex/issue-42', object: { sha: 'a'.repeat(40) } }] : []
  };
  if (input.ready !== false) state.labels.push('ai-ready');
  if (input.held) state.labels.push('ai-needs-review');
  const env = { GITHUB_OUTPUT: 'out', GITHUB_STEP_SUMMARY: 'summary', WORKER_MODE: input.mode,
    REQUEST_ID: id, ISSUE: number, TARGET_ISSUE: number, GITHUB_REPOSITORY: repo, REPO: repo,
    GITHUB_EVENT_NAME: input.event ?? 'workflow_dispatch', GITHUB_ACTOR: actor.login,
    GITHUB_SERVER_URL: 'https://github.com', GITHUB_RUN_ID: '800', GITHUB_RUN_ATTEMPT: String(input.attempt ?? 1),
    GITHUB_REF: 'refs/heads/' + (input.ref ?? ref) };
  function api(command, args) {
    assert.equal(command, 'gh');
    assert.equal(args[0], 'api');
    if (args[1] === endpoint + '/comments') {
      state.posts++;
      if (state.lost) throw Error('private data');
      assert.deepEqual([...args.slice(2)], ['-f','body=' + marker(id, 800)]);
      return comment(marker(id, 800));
    }
    switch (args.at(-1)) {
      case base: return { full_name: repo, default_branch: ref };
      case base + '/collaborators/trusted/permission': return state.access;
      case base + '/actions/runs/800': return state.run;
      case base + '/actions/runs/123': return { id: 123, status: 'completed', run_attempt: 1 };
      case endpoint: return { ...state.issue, labels: state.labels.map(name => ({ name })), comments: entries.length };
      case endpoint + '/comments?per_page=100': return [entries.slice(0, -1), entries.slice(-1)];
      case endpoint + '/events?per_page=100': return [[state.hold]];
      case base + '/pulls?state=all&head=demo:codex/issue-42&per_page=100': return [state.prs];
      case base + '/git/matching-refs/heads/codex/issue-42': return state.refs;
      default: throw Error('Forbidden endpoint including auto selection');
    }
  }
  state.step = mode => {
    const output = {}, logs = [], exit = {};
    env.MODE = mode;
    try {
      runInNewContext(source, {
        console: { log() {}, warn() {} },
        process: { env, argv: ['node','-','test'], exit(code) { assert.equal(code, 0); throw exit; } },
        require: key => ({
          'node:crypto': require('node:crypto'),
          'node:child_process': { execFileSync: (...args) => JSON.stringify(api(...args)) },
          'node:fs': { writeFileSync() {}, appendFileSync(file, line) {
            if (file === 'summary') logs.push(line);
            else { const [k,v] = line.trim().split('='); output[k] = v; }
          } }
        })[key]
      });
    } catch (error) { if (error !== exit) throw error; }
    if (output.resume) env.RESUME = output.resume;
    if (output.hold_id) env.HOLD_ID = output.hold_id;
    if (mode === 'select') assert.match(logs.join(''), /run 800\/[12]: /);
    return output;
  };
  state.acquire = () => {
    if (input.mode === 'targeted') {
      assert.equal(state.step('select').number, '42');
      state.step('claim');
    }
    state.step('reserve');
    if (!input.held) state.labels.push('ai-needs-review');
    assert.equal(state.step('lock').hold_id, '789');
    comment(started);
    assert.match(state.step('context').baseline, /^789:/);
    state.step('verify');
  };
  return state;
}

for (const {id, input, expected} of worker.filter(c => c.expected.reason !== 'auto')) {
  test('target: ' + id, () => {
    const state = setup(input);
    const output = state.step('select');
    assert.deepEqual(output.number ? [Number(output.number)] : [], expected.selected);
    assert.equal(state.posts, 0);
    if (!expected.selected.length) assert.equal(output.rejected, expected.reason);
    if (input.before_publish) {
      const late = setup(input);
      late.acquire();
      late.issue.issue_dependencies_summary.blocked_by = input.before_publish.blocked_by.length;
      const verify = late.step('publish');
      assert.equal(verify.outcome, expected.reason);
      assert.equal(!verify.outcome, expected.publish);
      assert.ok(yaml.includes("if: steps.verify.outputs.outcome == ''\n        id: publish"));
      assert.ok(yaml.includes('steps.verify.outputs.outcome || steps.publish.outputs.outcome'));
    }
    if (input.owner) {
      // #109 preserves the actual scheduler's receipt. #112 matches the Run and attempt to a card.
      assert.equal(state.entries.length, 1);
      assert.deepEqual(state.entries[0].user, bot);
      const receipt = state.entries[0].body.match(/\/actions\/runs\/(\d+)\/attempts\/(\d+)$/);
      assert.deepEqual(receipt.slice(1).map(Number), [expected.actual_run_id, expected.actual_attempt]);
      assert.equal(output.number, undefined);
    }
    if (input.recheck) {
      assert.ok(output.resume);
      const fresh = setup(input);
      fresh.acquire();
      fresh.step('publish');
      assert.equal(fresh.posts, 1);
    }
  });
}

test('only claim once, including response loss, corrupted evidence and changed eligibility', () => {
  const state = setup();
  state.acquire();
  state.step('publish');
  state.labels.pop();
  assert.equal(state.step('select').rejected, 'duplicate');
  state.entries[0].updated_at = 'changed';
  assert.equal(state.step('select').rejected, 'broken_claim');
  assert.equal(state.posts, 1);
  const lost = setup();
  lost.lost = true;
  assert.throws(() => lost.step('claim'), /uncertain_claim/);
  assert.equal(lost.posts, 1);
  const changed = setup();
  changed.step('claim');
  changed.labels.push('ai-needs-review');
  assert.throws(() => changed.step('reserve'), /hold_changed/);
  assert.equal(changed.posts, 1);
});

test('fresh eligibility and bot-owned hold required at publication', () => {
  for (const [mutate, why] of [
    [s => s.hold.id++, /hold_changed/], [s => s.hold.actor = actor, /hold_changed/],
    [s => s.access.permission = 'read', /forbidden/], [s => s.access.user = bot, /forbidden/],
    [s => s.prs.push({ number: 9 }), /pr_exists/],
    [s => s.run.run_attempt++, /wrong_run/], [s => s.run.path = 'other', /wrong_run/],
    [s => s.entries.shift(), /unconfirmed_claim/]
  ]) {
    const s = setup();
    s.acquire();
    mutate(s);
    assert.throws(() => s.step('publish'), why);
  }
});

test('match only the caller workflow, optionally qualified with its exact default branch', () => {
  const path = '.github/workflows/codex-issues.yml';
  for (const valid of [path, path + '@' + ref]) {
    const state = setup();
    state.run.path = valid;
    state.acquire();
    state.step('publish');
    assert.equal(state.posts, 1);
  }
  for (const invalid of [path + '@', path + '@topic', path + '@' + ref + '@topic', path + '@refs/heads/' + ref,
                         path + '@' + ref.toUpperCase(), path + '@' + ref + ' ', 'other/' + path + '@' + ref]) {
    const state = setup();
    state.run.path = invalid;
    assert.equal(state.step('select').rejected, 'wrong_run');
    assert.equal(state.posts, 0);
  }
  const changed = setup();
  changed.run.path = path + '@' + ref;
  changed.run.head_branch = 'topic';
  assert.equal(changed.step('select').rejected, 'wrong_run');
});

test('mixed or invisible mode characters never fall back to auto', () => {
  for (const mode of ['a\u00aduto', 'AUTO', '', 'targeted\n']) {
    const state = setup({ mode, issue_number: '', request_id: '' });
    assert.deepEqual(state.step('select'), { rejected: 'invalid_mode' });
  }
});

test('target selection records the label without trusting its value as output', () => {
  const state = setup();
  state.labels.push('skill:docs-update');
  assert.equal(state.step('select').selected_name, 'docs-update');
  state.labels.push('skill:other');
  assert.equal(state.step('select').selected_name, '!');
  state.labels.splice(-2,2,'skill:$(cmd)');
  assert.equal(state.step('select').selected_name, '!');
});

test('normal selection verifies ownership before hold, implementation and publication', () => {
  const automatic = { mode: 'auto', issue_number: '42', event: 'schedule' };
  const held = setup(automatic);
  held.labels.push('ai-needs-review');
  assert.throws(() => held.step('reserve'), /hold_changed/);
  held.hold.actor = actor;
  assert.throws(() => held.step('lock'), /hold_changed/);
  for (const mode of ['context', 'verify', 'publish']) {
    const state = setup(automatic);
    state.acquire();
    state.hold.id++;
    assert.throws(() => state.step(mode), /hold_changed/);
    state.hold.id--;
    state.hold.actor = actor;
    assert.throws(() => state.step(mode), /hold_changed/);
    assert.equal(state.posts, 0);
  }
});

test('entry, shared caller, manual copy, side effects and continuation guards', () => {
  const entry = workflow('codex-issues');
  const reusable = workflow('reusable-codex-issues');
  assert.match(entry, /^on:\n  workflow_dispatch:/m);
  assert.doesNotMatch(entry, /^\s*schedule:/m);
  const manual = entry.replace(/\n      recovery_url:.*/, '').trim();
  assert.ok(read('scripts/Install-CodexIssueWorkflow.ps1').includes(manual));
  assert.ok(read('docs/reuse-codex-workflow.md').includes(manual.replace('./.github/workflows/reusable-codex-issues.yml',
    'example-owner/worker-templates/.github/workflows/reusable-codex-issues.yml@main')));
  for (const field of ['mode','issue_number','request_id']) {
    for (const text of [entry, reusable]) assert.ok(text.includes('inputs.' + field + ' }}'));
    assert.ok(yaml.includes('inputs.' + field + ' }}'));
  }
  assert.match(reusable, /group: codex-issue-worker\n  cancel-in-progress: false/);
  assert.equal(reusable.match(/inputs.mode == 'auto'/g).length, 2);
  for (const job of ['hold','preflight','implement','publish','record']) {
    const block = yaml.split('\n  ' + job + ':\n')[1].split('    runs-on:')[0];
    assert.match(block, /if: .*github.run_attempt == '1'/);
  }
  assert.ok(yaml.includes("if ([string]::Equals($env:WORKER_MODE, 'auto', [StringComparison]::Ordinal) -and $safe"));
  assert.match(yaml, /name: Codex target rejected/);
  assert.match(yaml, /name: 'Codex issue #\$\{\{ needs.select.outputs.number \}\}'/);
});
