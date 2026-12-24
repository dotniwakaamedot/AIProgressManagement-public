// Shared examples only. The worker, client and UI must also test their own implementations.
const assert = require('node:assert/strict');
const data = require('./cases.json');

assert.equal(data.version, 1);
const rows = new Set();
for (const group of ['worker', 'dispatch', 'cards']) {
  const ids = new Set();
  for (const { id, row, input, expected } of data[group]) {
    assert.ok(id && input && expected && !ids.has(id), group + '/' + id);
    ids.add(id);
    rows.add(row);
  }
}
assert.deepEqual(rows, new Set([1, 2, 3, 4, 5, 6, 7]));

for (const { id, input: i, expected: e } of data.worker) {
  if (i.mode === 'auto' && !i.issue_number && !i.request_id) {
    assert.deepEqual(e.selected, i.ordered_candidates.slice(0, 3), id);
    continue;
  }
  const allowed = i.mode === 'targeted' && (i.event ?? 'workflow_dispatch') === 'workflow_dispatch'
    && /^[1-9][0-9]*$/.test(i.issue_number)
    && Number(i.issue_number) <= 2147483647
    && /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(i.request_id)
    && ['write', 'maintain', 'admin'].includes(i.permission ?? 'write')
    && (i.ref ?? data.ref) === data.ref && (i.attempt ?? 1) === 1 && !i.is_pr
    && i.issue !== 'closed' && i.ready !== false && i.complete !== false
    && !i.children?.length && !i.blocked_by?.length && !i.pr && !i.branch && !i.claim
    && (!i.held || i.recheck);
  assert.deepEqual(e.selected, allowed ? [Number(i.issue_number)] : [], id);
  if (i.before_publish?.blocked_by?.length) assert.equal(e.publish, false, id);
  if (i.owner) assert.deepEqual([e.actual_run_id, e.actual_attempt], [i.owner.run_id, i.owner.attempt], id);
}

for (const { id, input: i, expected: e } of data.dispatch) {
  assert.equal(e.posts, ['saved_only', 'save_failed'].includes(i.response) ? 0 : 1, id);
  const matches = i.candidates.filter(run =>
    (run.repository ?? data.repository) === data.repository &&
    (run.workflow ?? data.workflow) === data.workflow &&
    (run.ref ?? data.ref) === data.ref &&
    (run.event ?? 'workflow_dispatch') === 'workflow_dispatch' &&
    run.title === 'codex-targeted ' + i.issue_number + ' ' + i.request_id &&
    (!i.run_id || i.run_id === run.run_id));
  const match = i.complete !== false && matches.length === 1 ? matches[0] : null;
  assert.deepEqual([e.run_id, e.attempt], [match?.run_id ?? null, match?.attempt ?? null], id);
  const state = i.response === 'save_failed' ? 'not_sent' : i.response === 'rejected' ? 'rejected'
    : !match ? 'unknown' : match.attempt > 1 ? 'rerun'
    : match.conclusion === 'cancelled' ? 'cancelled' : 'accepted';
  assert.equal(e.state, state, id);
}

for (const { id, input: i, expected: e } of data.cards) {
  if (i.run === 'accepted') {
    assert.ok(Number.isSafeInteger(i.run_id) && i.run_id > 0, id);
    assert.equal(i.attempt, null, id);
    assert.equal(i.links.run, 'https://github.com/' + data.repository + '/actions/runs/' + i.run_id, id);
  }
  let column;
  if (i.issue === 'closed') column = 'done';
  else if (i.complete === false || i.run === 'unknown' || i.pr !== 'none') column = 'review';
  else if (['evaluating', 'implementing'].includes(i.run)) column = 'working';
  else if (['accepted', 'queued', 'checking'].includes(i.run)) column = 'queued';
  else if (i.run !== 'none' || i.held || i.branch || i.result !== 'none') column = 'review';
  else column = 'unstarted';
  assert.equal(e.column, column, id);
  if (column === 'done') assert.equal(e.detail, 'closed', id);
  else if (i.complete === false) assert.equal(e.detail, 'incomplete', id);
  else if (i.run === 'unknown') assert.equal(e.detail, 'unknown', id);
  else if (i.pr === 'draft') assert.equal(e.detail, 'draft', id);
  else if (i.pr === 'none' && i.run === 'success' && i.result === 'none') assert.equal(e.detail, 'unknown', id);
  assert.equal(e.can_request, e.reason === 'eligible', id);
  if (e.can_request) {
    assert.ok(i.issue === 'open' && i.complete !== false && i.ready !== false && i.pr === 'none'
      && !i.blocked_by?.length && !i.branch && (!i.held || i.recheck)
      && (i.run === 'none' || (i.run === 'success' && i.result === 'question' && i.recheck)), id);
  }
  for (const url of Object.values(i.links)) {
    assert.ok(url.startsWith('https://github.com/' + data.repository + '/'), id);
  }
}

console.log('Validated ' + (data.worker.length + data.dispatch.length + data.cards.length)
  + ' examples covering ' + rows.size + ' acceptance scenarios.');
