// Node 24. Run the embedded policy with a fake GitHub API and real Git trees.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const { tmpdir } = require('node:os');
const { join } = require('node:path');
const { execFileSync } = require('node:child_process');
const { runInNewContext } = require('node:vm');
const yaml = fs.readFileSync(join(__dirname, '../.github/workflows/process-codex-issue.yml'), 'utf8').replaceAll('\r\n','\n');
const policy = yaml.split('SKILL_POLICY: &skill_policy |\n')[1].split('\n        run: node - select')[0];
const user = { id: 37, type: 'User', login: 'writer' };
const label = { name: 'skill:docs-update' };
const config = { version: 1, skills: [{ name: 'docs-update', check: 'docs-update' }] };
const oid = n => String(n).padStart(40, '0');
const event = (id, label, actor = user, event = 'labeled') => ({ id, event, actor, label });

function fixture(t, repo) {
  const dir = repo || fs.mkdtempSync(join(tmpdir(), 'skill-check-'));
  if (!repo) t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  const git = (...args) => execFileSync('git', args, { cwd: dir, stdio: ['ignore','pipe','pipe'] });
  const write = (path, value) => fs.writeFileSync(join(dir, path), value);
  if (!repo) {
    git('init', '-q');
    write('README.md', '# Original\n');
    git('add', 'README.md');
    commit();
  }
  function commit() {
    git('-c','user.name=Test','-c','user.email=test@example.com','commit','-qm','fixture');
  }
  const base = git('rev-parse','HEAD').toString().trim();
  const state = {
    name: 'docs-update', labels: [label], events: [event(1, label)], permission: 'write', config: JSON.stringify(config),
    revision: base, skill: 'Update README.md. Append the exact phrase in note.txt on a separate line.',
    note: 'worker-skill-fixture-731', mode: '100644'
  };
  const env = { REPO: 'owner/caller', ISSUE: '7', GITHUB_RUN_ID: '100', GITHUB_RUN_ATTEMPT: '1',
    GITHUB_REF: 'refs/heads/other', RUNNER_TEMP: dir, ISSUE_DIR: '.', PROPOSAL_DIR: '.',
    GITHUB_OUTPUT: 'output', GITHUB_STEP_SUMMARY: join(dir,'summary'), SELECTED_NAME: 'docs-update' };
  const text = () => [state.config, state.skill, state.note];
  function api(path) {
    const tree = (...tree) => ({ tree, sha: path.split('/').at(-1), truncated: !!state.truncated });
    const folder = (path,id) => ({ path, mode: '040000', type: 'tree', sha: oid(id) });
    const blob = (path,id,mode = '100644') => ({ path, mode, type: 'blob', sha: oid(id), size: Buffer.byteLength(text()[id-10]) });
    if (state.fault === path) throw Error('sensitive diagnostic');
    switch (path) {
      case '': return { full_name: env.REPO, default_branch: 'main' };
      case '/issues/' + env.ISSUE: return { number: +env.ISSUE, labels: state.labels, body: 'use skill:bogus' };
      case '/issues/' + env.ISSUE + '/events?per_page=100': return [state.events.slice(0,1), state.events.slice(1)];
      case '/collaborators/writer/permission': return { user, permission: state.permission };
      case '/collaborators/other/permission': return { user: { login: 'other', id: 2, type: 'User' }, permission: 'triage' };
      case '/branches/main':
        if (state.swap) state.labels = [label, {name:'skill:replacement'}];
        return { name: 'main', commit: { sha: state.revision } };
      case '/git/commits/' + state.revision: return { sha: state.revision, tree: { sha: oid(5) } };
      case '/git/trees/' + oid(5): return tree(folder('.github', 1), folder('.agents', 2));
      case '/git/trees/' + oid(1): return state.absent ? tree() : tree(blob('codex-issue-skills.json',10));
      case '/git/trees/' + oid(2): return tree(folder('skills',3));
      case '/git/trees/' + oid(3): return state.missing ? tree() : tree(folder(state.name,4));
      case '/git/trees/' + oid(4): return state.note === null ? tree(blob('SKILL.md',11)) :
        tree(blob('SKILL.md',11),blob(state.path || 'note.txt',12,state.mode));
      default: {
        assert.match(path, /^\/git\/blobs\/[0-9]{40}$/);
        const sha = path.split('/').at(-1);
        const bytes = Buffer.from(text()[Number(sha)-10]);
        return { sha, size: bytes.length, content: bytes.toString('base64'), encoding: 'base64' };
      }
    }
  }
  function step(phase) {
    const out = {};
    runInNewContext(policy, {
      TextDecoder, Buffer, console: { log(value) { out.verdict = value; } },
      process: { env, argv: ['node','-',phase], stdout: { write(bytes) { out.bytes = bytes; } } },
      require(key) {
        if (key === 'node:child_process') return { execFileSync(cmd,args) {
          if (cmd === 'git') return git(...args);
          assert.equal(cmd,'gh');
          assert.equal(args[0],'api');
          assert.ok(args.at(-1).startsWith('repos/owner/caller'));
          return JSON.stringify(api(args.at(-1).slice('repos/owner/caller'.length)));
        } };
        if (key === 'node:fs') return { ...fs, appendFileSync(path, line) {
          if (path !== 'output') return fs.appendFileSync(path,line);
          const i = line.indexOf('=');
          out[line.slice(0,i)] = line.slice(i+1,-1);
        } };
        return require(key);
      }
    });
    return out;
  }
  function select() {
    const out = step('select');
    env.SKILL_SNAPSHOT = out.snapshot;
    return out;
  }
  function deliver(task = 'Update the documentation per the selected procedure.') {
    write('implement-prompt.txt', task + '\n');
    const check = step('verify');
    assert.ok(check.prompt, JSON.stringify(check));
    env.PROMPT_HASH = check.prompt;
    const sent = step('deliver');
    assert.ok(sent.delivery);
    env.DELIVERY = sent.delivery;
    return sent.bytes.toString();
  }
  function inspect(report = 'Success', ...additional) {
    git('add','README.md', ...additional);
    write('codex.patch', git('diff','--cached','--binary'));
    write('result.txt',report);
    const result = step('inspect');
    env.SENT = result.sent;
    env.CHECKED = result.checked;
    return result;
  }
  return { state, env, select, step, write, deliver, commit, inspect, git };
}

const harnessConfig = fs.readFileSync(join(__dirname, '../.github/codex-issue-skills.json'), 'utf8');
const harnessNames = ['ai-workflow','issue-goal','verification-review'];
const reviewPath = 'docs/agent-runs/issue-7/verification-review.md';

function harnessFixture(t, name) {
  const f = fixture(t);
  const selected = { name: 'skill:' + name };
  const dir = f.git('rev-parse','--show-toplevel').toString().trim();
  Object.assign(f.state, {
    name, labels: [selected], events: [event(1, selected)], config: harnessConfig, note: null,
    skill: fs.readFileSync(join(__dirname,'../.agents/skills',name,'SKILL.md'),'utf8')
  });
  f.env.SELECTED_NAME = name;
  return { ...f, dir };
}

test('repository enables exactly the three task skills and pins each to its own check', t => {
  assert.deepEqual(JSON.parse(harnessConfig), {
    version: 1, skills: harnessNames.map(name => ({ name, check: name }))
  });
  for (const name of harnessNames) {
    const f = harnessFixture(t,name);
    assert.equal(JSON.parse(f.select().snapshot).version.check,name);
    assert.ok(f.state.skill.includes('name: ' + name));
    assert.ok(f.deliver().includes(JSON.stringify(f.state.skill)));
    for (const check of ['docs-update', ...harnessNames].filter(c => c !== name)) {
      f.state.config = JSON.stringify({ version:1, skills:[{name,check}] });
      assert.equal(f.select().skill_error,'config');
    }
    f.state.config = JSON.stringify({ version:1, skills:[{name:'alias',check:name}] });
    assert.equal(f.select().skill_error,'config');
  }
});

test('implementation and progress reports must match the procedure and actual Git changes', t => {
  const workflow = '## 実装計画\n表示を直す\n## 変更内容\napp.txt\n表示を修正\n## 検証結果\nテスト合格\n## レビュー観点\n表示の確認';
  const goal = workflow.replace('実装計画','完了条件').replace('レビュー観点','引き継ぎ');
  for (const [name, valid, other] of [['ai-workflow',workflow,goal],['issue-goal',goal,workflow]]) {
    const f = harnessFixture(t,name);
    f.select();
    f.deliver();
    f.write('app.txt','change\n');
    for (const bad of [other, 'Success', valid.replace('app.txt','other.txt'), valid.replace('テスト合格','')])
      assert.equal(f.inspect(bad,'app.txt').skill_error,'check');
    f.write('app.txt','trailing space \n');
    assert.equal(f.inspect(valid,'app.txt').skill_error,'check');
    f.write('app.txt','change\n');
    assert.equal(f.inspect('WORKER_BLOCKED=environment\n' + valid,'app.txt').failure,'environment');
    assert.ok(f.inspect(valid,'app.txt').checked);
    f.commit();
    assert.equal(f.step('publish').verdict,'verified');
    f.write('result.txt',other);
    assert.equal(f.step('publish').skill_error,'evidence');
  }
});

test('review checks target and pinned revision and allows only a new review file', t => {
  const f = harnessFixture(t,'verification-review');
  f.select();
  assert.ok(f.deliver().includes(reviewPath));
  fs.mkdirSync(join(f.dir,'docs/agent-runs/issue-7'), { recursive:true });
  const review = '対象版 ' + f.state.revision + '\n対象ファイル README.md\n## 照合結果\n見出しを確認\n## 指摘\nなし\n## 未確認事項\nなし\n';
  for (const bad of [review.replace(f.state.revision,oid(99)), review.replace('README.md','missing.txt'),
      review.replace('README.md','../README.md'),review.split('## 未確認事項')[0]]) {
    f.write(reviewPath,bad);
    assert.equal(f.inspect('Success',reviewPath).skill_error,'check');
  }
  f.write(reviewPath,review);
  f.write('README.md','# Modified\n');
  assert.equal(f.inspect('Success',reviewPath).skill_error,'check');
  f.write('README.md','# Original\n');
  assert.ok(f.inspect('Success',reviewPath).checked);
  f.commit();
  assert.equal(f.step('publish').verdict,'verified');
  f.state.revision = f.git('rev-parse','HEAD').toString().trim();
  f.select();
  f.deliver();
  f.write(reviewPath,review.replace(/^対象版 .+/,'対象版 ' + f.state.revision));
  assert.equal(f.inspect('Success',reviewPath).skill_error,'check');
});

test('automatic, targeted and recheck share the post-selection gate and explicit none', t => {
  assert.match(yaml, /id: skill\n +if: steps.issue.outputs.number != ''/);
  assert.match(yaml, /node - verify <<< "\$SKILL_POLICY"/);
  assert.ok(yaml.indexOf('node - deliver') > yaml.indexOf('Classify issue'));
  assert.match(yaml, /steps.classify.outputs.decision == 'implement'.*steps.verify.outputs.skill_error == ''/);
  assert.ok(yaml.indexOf('node - publish') < yaml.indexOf("'Push failed'"));
  const { state, env, select, step, deliver } = fixture(t);
  state.labels = state.events = [];
  env.SELECTED_NAME = '';
  state.fault = '/branches/main';
  for (const mode of ['auto','targeted','recheck']) {
    env.WORKER_MODE = mode === 'targeted' ? mode : 'auto';
    env.RESUME = mode === 'recheck' ? 'answer' : '';
    assert.equal(JSON.parse(select().snapshot).version.name, '');
    assert.doesNotMatch(deliver(), /worker-skill/);
    assert.equal(step('publish').verdict,'verified');
  }
  state.labels = [label];
  state.events = [event(1,label)];
  state.fault = undefined;
  assert.equal(step('verify').skill_error,'changed');
  assert.equal(step('publish').skill_error,'changed');
  assert.equal(select().skill_error,'changed');
});

test('bad configuration or failed read is shared; missing config, invalid selection or definition is local', t => {
  const { state, select } = fixture(t);
  for (const configText of ['{', '{"version":1,"version":1,"skills":[]}', '{"version":1.0,"skills":[]}',
    JSON.stringify({ ...config, extra: true }), JSON.stringify({ ...config, skills: config.skills.concat(config.skills) }),
    state.config.replace('"docs-update"}','"unknown"}'), state.config.replace('docs-update','../unsafe')]) {
    state.config = configText;
    assert.equal(select().failure,'skill', configText);
  }
  state.config = JSON.stringify(config);
  for (const [key, value, reason] of [
    ['absent',true,'denied'], ['truncated',true,'unavailable'], ['fault','/branches/main','unavailable'],
    ['missing',true,'definition'], ['mode','120000','definition'], ['path','../x','definition'],
    ['skill',' ','definition'], ['labels',[label,label],'multiple'], ['labels',[{ name:'Skill:$(cmd)' }],'invalid'],
    ['events',[],'actor'], ['permission','triage','actor']
  ]) {
    const previous = state[key];
    state[key] = value;
    const out = select();
    assert.equal(out.skill_error,reason,key);
    assert.equal(!!out.failure, reason === 'unavailable');
    state[key] = previous;
  }
});

test('unauthorized swap, removal, missing actor and transient change leave the issue held', t => {
  const { state, env, select, step } = fixture(t);
  const other = { ...user, id: 2, login: 'other' };
  const old = { name: 'skill:old' };
  state.events = [event(1,old),event(2,label,other),event(3,old,user,'unlabeled')];
  assert.equal(select().skill_error,'actor');
  state.events = [event(1,label),event(2,label,other,'unlabeled')];
  state.labels = [];
  env.SELECTED_NAME = '';
  assert.equal(select().skill_error,'actor');
  state.events[1].actor = null;
  assert.equal(select().skill_error,'actor');
  state.events[1].actor = user;
  assert.ok(select().snapshot);
  state.events.push(event(3,label),event(4,label,user,'unlabeled'));
  assert.equal(step('verify').skill_error,'changed');
});

test('a partial swap during definition reads cannot start implementation', t => {
  const { state, select, step } = fixture(t);
  assert.ok(select().snapshot);
  state.swap = true;
  assert.equal(step('verify').skill_error,'multiple');
});

test('pin default branch bundle, ignore unrelated updates and refuse drift before implementation', t => {
  const { state, env, select, step, deliver } = fixture(t);
  for (const [mode,resume] of [['auto',''],['targeted',''],['auto','answer']]) {
    Object.assign(env, { WORKER_MODE: mode, RESUME: resume });
    const selected = select();
    assert.equal(selected.revision, state.revision);
    state.revision = oid(99);
    const prompt = deliver();
    assert.ok(prompt.includes(selected.revision) && prompt.includes(state.note) && prompt.includes(state.skill));
    state.revision = selected.revision;
  }
  for (const [key,value,reason] of [['note','replaced','changed'], ['skill','replaced','changed'],
    ['config','{"version":1,"skills":[]}','denied'], ['permission','read','actor'], ['fault','/git/trees/'+oid(4),'unavailable']]) {
    const old = state[key];
    state[key] = value;
    assert.equal(step('verify').skill_error, reason);
    state[key] = old;
  }
  state.labels = [];
  state.events.push(event(2,label,user,'unlabeled'));
  assert.equal(step('verify').skill_error,'changed');
});

test('only a delivered, checked and identical proposal on its tested parent may be published', t => {
  const { select, env, deliver, git, step, state, inspect, write, commit } = fixture(t);
  select();
  deliver();
  write('implement-prompt.txt','different');
  assert.equal(step('deliver').skill_error,'evidence');
  write('app.txt','claims success');
  git('add','app.txt');
  assert.equal(inspect().skill_error,'check');
  for (const bad of ['# Original \n', '# Original\n\n', 'no heading\n', '# Fail\n<<<<<<< conflict\n', Buffer.from([255])]) {
    write('README.md',bad);
    assert.ok(inspect().skill_error);
  }
  write('README.md','# Updated\n');
  assert.ok(!inspect('Success\nTEST_RESULT=failed').sent);
  assert.ok(!inspect('WORKER_BLOCKED=environment').checked);
  const delivered = env.DELIVERY;
  env.DELIVERY = '';
  assert.equal(inspect().skill_error, 'evidence');
  env.DELIVERY = delivered;
  assert.ok(inspect().checked);
  commit();
  assert.equal(step('publish').verdict,'verified');
  for (const field of ['SENT','CHECKED','DELIVERY','ISSUE','REPO','GITHUB_RUN_ID','GITHUB_RUN_ATTEMPT']) {
    const save = env[field];
    env[field] = '';
    assert.equal(step('publish').skill_error,'evidence',field);
    env[field] = save;
  }
  for (const [key,value] of [['note','replaced'],['missing',true],['permission','read'],['absent',true],['fault','/branches/main']]) {
    const old = state[key];
    state[key] = value;
    assert.ok(step('publish').skill_error);
    state[key] = old;
  }
  write('result.txt','substitution');
  assert.equal(step('publish').skill_error,'evidence');
  write('result.txt','Success');
  write('codex.patch','different');
  assert.equal(step('publish').skill_error,'evidence');
  write('codex.patch',git('diff','--binary','HEAD^','HEAD'));
  assert.equal(step('publish').verdict,'verified');
  write('app.txt','post-check mutation');
  git('add','app.txt');
  commit();
  assert.equal(step('publish').skill_error,'evidence');
});

// Feed actual inspect outputs through the Windows publish and record steps.
// No branch operation is permitted, even for a well-formed document.
test('empty and contradictory reports stop the batch; only local check failures continue',
  { skip: process.platform !== 'win32' }, t => {
    const { env, select, deliver, inspect, write } = fixture(t);
    select();
    deliver();
    const script = String.raw`
      $ErrorActionPreference = 'Stop'
      $yaml = [IO.File]::ReadAllText($env:WORKFLOW).Replace([string][char]13,'')
      $env:WORKER_CLI = [regex]::Match($yaml, '(?ms)WORKER_CLI: &worker_cli \|\n((?:            [^\n]*\n)+)').Groups[1].Value
      function Read-Step($id) {
        $body = [regex]::Match($yaml, "(?ms)^        id: $id\n.*?^        run: \|\n(.*?)(?=^      - |^  \w+:|\z)").Groups[1].Value
        if (!$body) { throw 'missing step' }
        [scriptblock]::Create(($body -replace '(?m)^          ', ''))
      }
      function git { throw 'unexpected publication' }
      function gh {
        if ($args[1] -ne 'comment') { throw 'unexpected write' }
        Set-Variable LASTEXITCODE 0 -Scope Global
      }
      $env:DECISION = $env:SKILL_ERROR
      $env:PUBLISH_RESULT = 'skipped'
      if ($env:OUTCOME -eq 'ineligible') {
        $env:DECISION = 'implement'
        $env:PUBLISH_RESULT = 'success'
      } elseif (!$env:SKILL_ERROR) {
        $env:DECISION = 'implement'
        try { & (Read-Step publish); $env:PUBLISH_RESULT = 'success' }
        catch {
          if ($_.Exception.Message -notmatch 'Conflicting blocker report') { throw }
          $env:PUBLISH_RESULT = 'failure'
        }
        foreach ($line in [IO.File]::ReadAllLines($env:GITHUB_OUTPUT)) {
          $k,$v = $line.Split('=')
          [Environment]::SetEnvironmentVariable($k,$v)
        }
      }
      & (Read-Step outcome)
    `;
    function lostEligibility() {
      const reader = yaml.split('ISSUE_READER: &issue_reader |\n')[1].split('\n          GH_TOKEN:')[0];
      const stop = {};
      let outcome;
      try {
        runInNewContext(reader, {
          console: { log() {} },
          process: { env: { ...env, WORKER_MODE:'auto', MODE:'publish' }, exit() { throw stop; } },
          require(key) {
            if (key === 'node:child_process') return { execFileSync() {
              return JSON.stringify({ number:7, state:'open', labels:[{name:'ai-needs-review'}, label] });
            } };
            if (key === 'node:fs') return { appendFileSync(file,line) {
              if (file === env.GITHUB_OUTPUT) outcome = line.trim().split('=')[1];
            } };
            return require(key);
          }
        });
      } catch (error) { if (error !== stop) throw error; }
      assert.equal(outcome,'ineligible');
      return outcome;
    }
    for (const [doc, report, outcome, next, withdrawn] of [
      ['# Original\n','NO_CHANGES_REASON=blocked','no_changes',false],
      ['# Original\n','Unknown','no_changes',false],
      ['# Original\n','NO_CHANGES_REASON=already_satisfied','no_changes',true],
      ['# Valid\n','NO_CHANGES_REASON=blocked','environment',false],
      ['# Valid\n','TEST_RESULT=failed\nNO_CHANGES_REASON=blocked','environment',false],
      ['No heading\n','Success','check',true],
      ['# Original\n','NO_CHANGES_REASON=blocked','ineligible',false,true],
      ['# Original\n','Unknown','ineligible',false,true],
      ['# Valid\n','NO_CHANGES_REASON=blocked','ineligible',false,true],
      ['# Valid\n','WORKER_BLOCKED=environment','ineligible',false,true],
      ['# Valid\n','Success','ineligible',true,true]
    ]) {
      write('README.md',doc);
      const result = inspect(report);
      if (!withdrawn || !next) assert.ok(!result.sent && !result.checked);
      const eligibility = withdrawn ? lostEligibility() : '';
      const output = join(env.RUNNER_TEMP,'steps.txt');
      fs.writeFileSync(output,'');
      const res = require('node:child_process').spawnSync('powershell.exe',
        ['-NoProfile','-NonInteractive','-EncodedCommand',Buffer.from(script,'utf16le').toString('base64')],
        { cwd: env.RUNNER_TEMP, encoding:'utf8', env: {
          SystemRoot: process.env.SystemRoot, PATH: process.env.PATH, ...env, GITHUB_OUTPUT: output,
          WORKFLOW: join(__dirname,'../.github/workflows/process-codex-issue.yml'),
          SKILL_ERROR: result.skill_error || '', SKILL_NAME: 'docs-update', RUN_URL: 'https://example.test/run',
          OUTCOME: eligibility, FAILURE: result.failure || '',
          PREFLIGHT_RESULT: 'success', PREFLIGHT_OUTCOME: 'clear', IMPLEMENT_RESULT: 'success',
          WORKER_MODE: 'auto', MAX_ISSUES: '3'
        } });
      assert.equal(res.status,0,res.stderr?.slice(0,400));
      const lines = fs.readFileSync(output,'utf8');
      assert.equal(eligibility || result.skill_error || lines.match(/(?:outcome|failure)=(\w+)/)?.[1],outcome);
      assert.equal(lines.includes('next_exclusions=7'),next,report);
    }
  });

// Explicit opt-in only. Use the worker's logged-in account and pinned CLI in a disposable repo.
function runWorkerCli(cwd, input) {
  const cli = process.env.SKILL_TEST_CLI;
  assert.equal(execFileSync(cli,['--version'], { encoding:'utf8' }).trim(),'codex-cli 0.171.0');
  fs.unlinkSync(join(cwd,'implement-prompt.txt'));
  const result = require('node:child_process').spawnSync(cli, ['exec','--ephemeral','--enable','skip_host_skill_discovery',
    '-c','forced_login_method="chatgpt"','-c','windows.sandbox="unelevated"','--sandbox','workspace-write','-'],
    { cwd, input, timeout: 180000, encoding:'utf8', maxBuffer: 16777216 });
  const category = /rate.limit|usage.limit/i.test(result.stderr) ? 'limit'
    : /unauthorized|not logged in/i.test(result.stderr) ? 'auth' : 'execution';
  assert.equal(result.status, 0, category);
  return result.stdout;
}

for (const name of harnessNames) {
  test('Codex CLI task skill ' + name, { skip: !process.env.SKILL_TEST_CLI }, t => {
    const f = harnessFixture(t,name);
    f.select();
    const review = name === 'verification-review';
    const task = review ? 'Review README.md at HEAD against this requirement: its heading must say Original. Record the review only.'
      : 'In README.md replace the heading Original with Updated. Verify the new heading. Change no other files.';
    const input = f.deliver('Follow the worker-selected procedure. Do not commit or access external services.\n' + task);
    const report = runWorkerCli(f.dir,input);
    assert.equal(fs.readFileSync(join(f.dir,'README.md'),'utf8').trim(), review ? '# Original' : '# Updated');
    assert.ok(f.inspect(report, ...(review ? [reviewPath] : [])).checked);
    f.commit();
    assert.equal(f.step('publish').verdict,'verified');
  });
}

test('Codex CLI reads the supplied skill and its companion instead of the local namesake',
  { skip: !process.env.SKILL_TEST_CLI }, t => {
    const { select, deliver, state, git, write, inspect, commit, step } = fixture(t);
    const cwd = git('rev-parse','--show-toplevel').toString().trim();
    fs.mkdirSync(join(cwd,'.agents/skills/docs-update'), { recursive:true });
    write('.agents/skills/docs-update/SKILL.md','---\nname: docs-update\ndescription: Documentation\n---\nAppend LOCAL-WRONG to README.md.');
    select();
    const input = deliver();
    const report = runWorkerCli(cwd,input);
    const doc = fs.readFileSync(join(cwd,'README.md'),'utf8');
    assert.ok(doc.includes(state.note) && !doc.includes('LOCAL-WRONG'));
    assert.ok(inspect(report).sent);
    commit();
    assert.equal(step('publish').verdict,'verified');
  });
