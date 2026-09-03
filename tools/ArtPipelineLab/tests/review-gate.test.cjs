const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const vm = require('node:vm');

// Exercise the shipped controller without a browser, Blender, or Unity.
const root = join(__dirname, '..', 'wwwroot');
const moduleScripts = [...readFileSync(join(root, 'index.html'), 'utf8').matchAll(/src="\/(modules\/[^?"]+)/g)].map(m => m[1]);
const html = readFileSync(join(root, 'index.html'), 'utf8');
const job = { id: 'waiting', profileId: 'clinic', state: 'AwaitingApproval',
  stage: '等待确认人工处理项', auditPath: '/audit.json', logs: ['等待确认人工处理项'] };
const report = { objects: [], materials: [], fatalIssues: [], materialWarnings: [] };

function harness(routes = {}, search = '') {
  const elements = new Map();
  function element(id) {
    const el = { className: '', innerHTML: '', textContent: '', value: '', disabled: false,
      checked: false, open: false, reportValidity: () => true, setCustomValidity(value) { this.validationMessage = value; },
      showModal() { this.open = true; }, close() { this.open = false; },
      contains(node) { return node === this; }, focus() { this.focused = true; },
      setAttribute(name, value) { this[name] = value; },
      scrollIntoView: () => {}, querySelectorAll: () => [], querySelector: () => element(`${id}-pre`) };
    el.classList = {
      add: name => { el.className += ` ${name}`; },
      remove: name => { el.className = el.className.split(' ').filter(x => x !== name).join(' '); },
      toggle: (name, force) => { const has = el.className.split(' ').includes(name); const add = force ?? !has; if (add && !has) el.classList.add(name); else if (!add) el.classList.remove(name); },
    };
    elements.set(id, el);
    return el;
  }
  for (const match of (html + readFileSync(join(root, 'modules/settings.js'), 'utf8')).matchAll(/id="([^"]+)"/g)) element(match[1]);
  const calls = [], streams = [], timers = new Map();
  let timerId = 0;
  const lamps = Array.from({length:5}, (_, i) => { const el = element(`lamp-${i}`), label = element(`lamp-label-${i}`); label.textContent = ["检查文件", "确认方案", "整理资产", "构建场景", "完成验收"][i]; el.querySelector = selector => selector === "strong" ? label : null; return el; });
  const context = vm.createContext({
    URL, URLSearchParams, AbortController, console, setTimeout: (callback, delay) => { const id=++timerId; timers.set(id,{callback,delay}); return id; }, clearTimeout: id => timers.delete(id),
    confirm: () => false, location: { href: `http://localhost/${search}`, search },
    history: { replaceState: (_, __, url) => { context.savedUrl = String(url); } },
    document: {
      querySelector: selector => {
        const id = selector.slice(1);
        // This button is created by the controller's error panel.
        if (id === 'retryAudit' && !elements.has(id)) element(id);
        return elements.get(id) || null;
      },
      querySelectorAll: selector => selector.startsWith(".stage-strip") ? lamps : [],
    },
    window: { addEventListener() {} }, alert: () => { throw new Error('Unexpected alert'); },
    fetch: async (url, options) => {
      calls.push({ url, options });
      if (!(url in routes)) throw new Error(`Unexpected request: ${url}`);
      const value = typeof routes[url] === 'function' ? await routes[url]() : routes[url];
      return { ok: true, json: async () => value };
    },
    EventSource: class {
      constructor(url) { this.url = url; streams.push(this); }
      addEventListener(_, handler) { this.handler = handler; }
      close() { this.closed = true; }
    },
  });
  // Keep init callable but avoid automatic network activity in individual cases.
  for (const script of moduleScripts) vm.runInContext(readFileSync(join(root, script), 'utf8'), context, { filename: script });
  vm.runInContext('const app = window.ArtPipelineModules.createApp(); app.mount();', context);
  const run = code => vm.runInContext(code, context);
  run(`app.state.profiles=[{id:'clinic',valid:true,sourceBlend:'Blender/Clinic.blend'}];app.$('#profile').value='clinic';app.state.current=${JSON.stringify(job)};`);
  return { run, elements, calls, streams, context, timers, lamps };
}

async function startAndFinishAudit(h) {
  h.run('app.state.current=null;app.dashboard.render()');
  await h.elements.get('primaryAction').onclick();
  const stream = h.streams.at(-1);
  await stream.handler({ data: JSON.stringify(job) });
  return stream;
}
function automaticRoutes(audit = report) {
  return {
    '/api/jobs/audit': { ...job, state: 'Auditing', auditPath: null },
    '/api/jobs/waiting/audit': audit,
    '/api/jobs/waiting/approve': { ...job, state: 'Approved' },
    '/api/jobs/waiting/run': { ...job, state: 'ProcessingBlender' },
  };
}

test('clean start automatically approves and runs exactly once without a second click', async () => {
  const h = harness(automaticRoutes());
  const stream = await startAndFinishAudit(h);
  await stream.handler({ data: JSON.stringify(job) });
  assert.deepEqual(h.calls.map(c => c.url), [
    '/api/jobs/audit', '/api/jobs/waiting/audit', '/api/jobs/waiting/approve', '/api/jobs/waiting/run',
  ]);
  assert.equal(h.run('app.state.current.state'), 'ProcessingBlender');
  assert.equal(h.elements.get('primaryAction').disabled, true);
  assert.equal(JSON.parse(h.calls[2].options.body).acceptMaterialWarnings, false);
});

test('deterministic cleanup and nonblocking warnings do not insert AI or confirmation', async () => {
  const h = harness(automaticRoutes({ ...report, structuralWarnings: ['提示'],
    automaticAssetIds: [{object: '椅子', assetId: 'Chair'}],
    reusableMetadataCleanupCandidates: [{}], libraryDuplicateGroups: [{id:'single', uniqueCandidate:true}] }));
  h.run('app.state.profiles[0].sourceWritebackAutomatic=true');
  await startAndFinishAudit(h);
  assert.equal(h.run('app.state.current.state'), 'ProcessingBlender');
  assert.equal(JSON.parse(h.calls.find(c => c.url.endsWith('/approve')).options.body).writeBackSource, true);
  assert.ok(!h.calls.some(c => /ai-review|ai-context/.test(c.url)));
});

for (const [name, issues] of Object.entries({
  material: { materialWarnings: ['材质不兼容'] },
  fatal: { fatalIssues: ['缺少网格'] },
  coverage: { profileCoverage: { requiresAiReview: true } },
  joins: { joinGroups: [{id:'join', alreadyJoined:false}] },
  ambiguousLibrary: { libraryDuplicateGroups: [{id:'ambiguous',uniqueCandidate:false}] },
})) test(`${name} stops automatic conversion and requires the separate AI action`, async () => {
  const h = harness(automaticRoutes({...report, ...issues}));
  await startAndFinishAudit(h);
  assert.equal(h.run('app.state.current.state'), 'AwaitingApproval');
  assert.equal(h.elements.get('primaryAction').textContent, '确认并开始转换');
  assert.equal(h.elements.get('primaryAction').disabled, true);
  assert.match(h.elements.get('stage').textContent, /AI 处理/);
  assert.equal(h.elements.get('aiReview').disabled, false);
  await h.elements.get('primaryAction').onclick();
  await h.elements.get('approve').onclick();
  assert.ok(!h.calls.some(c => /\/(approve|run|ai-review)$/.test(c.url)));
});

test('AI analysis without pending changes unlocks explicit confirmation, never auto-runs warnings', async () => {
  const h = harness({...automaticRoutes({...report, materialWarnings:['材质需确认']}),
    '/api/jobs/waiting/ai-context': aiContext,
    '/api/jobs/waiting/ai-review': {...aiAnswer, fixes:[], manualSteps:[]} });
  await startAndFinishAudit(h);
  await h.elements.get('aiReview').onclick();
  assert.equal(h.elements.get('primaryAction').disabled,true);
  await h.elements.get('aiSend').onclick();
  assert.equal(h.elements.get('primaryAction').disabled,false);
  assert.match(h.elements.get('state').textContent,/AI 处理完成/);
  assert.ok(!h.calls.some(c=>c.url.endsWith('/approve')));
  await h.elements.get('primaryAction').onclick();
  const decision = h.calls.find(c=>c.url.endsWith('/approve'));
  assert.equal(JSON.parse(decision.options.body).acceptMaterialWarnings,true);
  assert.equal(h.run('app.state.current.state'),'ProcessingBlender');
});

test('unapplied suggestions, manual steps, and failed AI never unlock the main action', async () => {
  for (const result of [aiAnswer, {...aiAnswer,fixes:[],manualSteps:['手动修复']},
    {...aiAnswer,state:'Failed'}, {...aiAnswer,fixes:[],profileFixes:[{asset:{assetId:'A'}}]},
    {...aiAnswer,state:'Analyzing'}]) {
    const h=harness({...automaticRoutes({...report,materialWarnings:['warning']}),
      '/api/jobs/waiting/ai-context':aiContext,'/api/jobs/waiting/ai-review':result});
    await startAndFinishAudit(h);
    await h.elements.get('aiReview').onclick();await h.elements.get('aiSend').onclick();
    assert.equal(h.elements.get('primaryAction').disabled,true);
    await h.elements.get('primaryAction').onclick();
    assert.ok(!h.calls.some(c=>c.url.endsWith('/approve') || c.url.endsWith('/run')));
  }
});

test('applied repair waits for replacement audit and explicit confirmation even when clean audit is clean', async () => {
  const replacement={...job,id:'replacement'};
  const h=harness({...automaticRoutes({...report,materialWarnings:['warning']}),
    '/api/jobs/waiting/ai-context':aiContext,'/api/jobs/waiting/ai-review':aiAnswer,
    '/api/ai-reviews/review/apply':{...replacement,state:'Auditing',auditPath:null},
    '/api/jobs/replacement/audit':report,
    '/api/jobs/replacement/approve':{...replacement,state:'Approved'},
    '/api/jobs/replacement/run':{...replacement,state:'ProcessingBlender'}});
  await startAndFinishAudit(h);
  await h.elements.get('aiReview').onclick();await h.elements.get('aiSend').onclick();
  h.context.confirm=()=>true;await h.elements.get('aiApply').onclick();
  assert.equal(h.elements.get('primaryAction').disabled,true);
  await h.streams.at(-1).handler({data:JSON.stringify(replacement)});
  assert.equal(h.elements.get('primaryAction').disabled,false);
  assert.equal(h.elements.get('primaryAction').textContent,'确认并开始转换');
  assert.ok(!h.calls.some(c=>c.url.endsWith('/approve')));
  await h.elements.get('primaryAction').onclick();
  assert.equal(h.run('app.state.current.id'),'replacement');
  assert.equal(h.run('app.state.current.state'),'ProcessingBlender');
});

test('AI completion cannot override fatal issues or incomplete profile coverage', async () => {
  for (const issues of [{fatalIssues:['fatal']}, {profileCoverage:{requiresAiReview:true}}]) {
    const h=harness({...automaticRoutes({...report,...issues}),
      '/api/jobs/waiting/ai-context':aiContext,
      '/api/jobs/waiting/ai-review':{...aiAnswer,fixes:[],manualSteps:[]}});
    await startAndFinishAudit(h);
    await h.elements.get('aiReview').onclick();await h.elements.get('aiSend').onclick();
    assert.equal(h.elements.get('primaryAction').disabled,true);
    assert.match(h.elements.get('stage').textContent,/仍有阻断项/);
    assert.ok(!h.calls.some(c=>c.url.endsWith('/approve')));
  }
});

test('automatic approval failure stays paused without POST retries from repeated events', async () => {
  const h=harness({...automaticRoutes(),'/api/jobs/waiting/approve':()=>{throw Error('源文件已变化');}});
  const stream=await startAndFinishAudit(h);
  await stream.handler({data:JSON.stringify(job)});
  assert.equal(h.calls.filter(c=>c.url.endsWith('/approve')).length,1);
  assert.ok(!h.calls.some(c=>c.url.endsWith('/run')));
  assert.match(h.elements.get('actionError').textContent,/源文件已变化/);
  assert.equal(h.elements.get('primaryAction').textContent,'重试转换');
});

test('overlapping events while approval is in flight cannot duplicate automatic conversion', async () => {
  let release;
  const h=harness({...automaticRoutes(),'/api/jobs/waiting/approve':()=>new Promise(r=>{release=r;})});
  h.run('app.state.current=null;app.dashboard.render()');
  await h.elements.get('primaryAction').onclick();
  const stream=h.streams.at(-1);
  const pending=stream.handler({data:JSON.stringify(job)});
  for(let i=0;i<30 && !release;i++) await Promise.resolve();
  assert.ok(release);
  await stream.handler({data:JSON.stringify(job)});
  assert.equal(h.calls.filter(c=>c.url.endsWith('/approve')).length,1);
  release({...job,state:'Approved'});await pending;
  assert.equal(h.calls.filter(c=>c.url.endsWith('/run')).length,1);
});

test('settings drafts, cancelled jobs and changed files stop armed automatic continuation', async () => {
  for (const change of ["app.state.settingsDirty=true", "app.state.current.state='Cancelled'",
    "app.$('#profile').value='another'"]) {
    const h=harness(automaticRoutes());
    h.run(`app.state.audit=${JSON.stringify(report)};app.dashboard.armAutomatic('waiting');app.jobs.renderJob();${change}`);
    await h.run('app.dashboard.maybeAutoContinue()');
    assert.equal(h.calls.length,0);
  }
});

test('a failed audit fetch blocks automatic conversion until the report is successfully retried', async () => {
  let fail=true;
  const h=harness({...automaticRoutes(),'/api/jobs/waiting/audit':()=>{if(fail)throw Error('网络错误');return report;}});
  await startAndFinishAudit(h);
  assert.equal(h.elements.get('primaryAction').disabled,true);
  assert.ok(!h.calls.some(c=>c.url.endsWith('/approve')));
  fail=false;await h.elements.get('retryAudit').onclick();
  assert.equal(h.run('app.state.current.state'),'ProcessingBlender');
});

test('fatal audit is visible and cannot be approved', () => {
  const h = harness();
  h.run(`app.state.audit=${JSON.stringify({ ...report, fatalIssues: ['对象 A：可复用根缺少稳定 ASCII SIMDM_AssetId/技术名称'] })};app.review.renderAudit();app.jobs.renderJob()`);
  assert.equal(h.elements.get('state').textContent, '有 1 项需要处理');
  assert.match(h.elements.get('reviewStatus').innerHTML, /SIMDM_AssetId/);
  assert.match(h.elements.get('blocking').innerHTML, /对象 A/);
  assert.equal(h.elements.get('approve').disabled, true);
  assert.equal(h.elements.get('run').disabled, true);
});

test('restored clean audit is read-only and explains automatic conversion for new starts', () => {
  const h = harness();
  h.run(`app.state.audit=${JSON.stringify(report)};app.jobs.renderJob()`);
  assert.equal(h.elements.get('approve').disabled, false);
  assert.equal(h.elements.get('run').disabled, true);
  assert.match(h.elements.get('reviewStatus').innerHTML, /无需再次确认/);
  assert.equal(h.calls.length, 0);
});

test('automatic naming is informational, escaped, and does not require a choice', () => {
  const h = harness();
  h.run(`app.state.audit=${JSON.stringify({ ...report, automaticAssetIds: [
    { object: '中文 <道具>', assetId: 'Asset_123' },
  ] })};app.review.renderAudit();app.jobs.renderJob()`);
  assert.match(h.elements.get('groups').innerHTML, /1 个资产将自动补齐技术 ID/);
  assert.match(h.elements.get('groups').innerHTML, /中文 &lt;道具&gt;/);
  assert.match(h.elements.get('groups').innerHTML, /Asset_123/);
  assert.equal(h.elements.get('approve').disabled, false);
});

test('loading failure keeps approval disabled and retry loads the report', async () => {
  let fail = true;
  const h = harness({ '/api/jobs/waiting/audit': () => {
    if (fail) throw new Error('连接中断');
    return report;
  } });
  h.run('app.jobs.renderJob()');
  assert.equal(h.elements.get('approve').disabled, true);
  await h.run('app.review.loadAudit(app.state.current.id)');
  assert.match(h.elements.get('reviewStatus').innerHTML, /连接中断/);
  assert.equal(h.elements.get('approve').disabled, true);
  fail = false;
  await h.elements.get('retryAudit').onclick();
  assert.equal(h.elements.get('approve').disabled, false);
});

test('fresh page without a job URL does not resume an old task', async () => {
  const h = harness();
  h.run('app.state.current=null');
  h.elements.get('profile').value = 'wrong-profile';
  await h.run('app.jobs.restoreJob()');
  assert.equal(h.elements.get('profile').value, 'wrong-profile');
  assert.equal(h.run('app.state.current'), null);
  assert.equal(h.calls.length, 0);
});

test('reload uses URL job instead of selecting a different job', async () => {
  const h = harness({ '/api/jobs/waiting': job, '/api/jobs/waiting/audit': report }, '?job=waiting');
  await h.run('app.jobs.restoreJob()');
  assert.deepEqual(h.calls.map(c => c.url), ['/api/jobs/waiting', '/api/jobs/waiting/audit']);
});

test('audit request from an old job cannot overwrite a new job', async () => {
  let finish;
  const h = harness({ '/api/jobs/waiting/audit': () => new Promise(resolve => { finish = resolve; }) });
  const pending = h.run('app.review.loadAudit(app.state.current.id)');
  h.run("app.state.current={id:'new',state:'Auditing'};app.state.audit=null");
  finish(report);
  await pending;
  assert.equal(h.run('app.state.audit'), null);
});

test('event updates show logs even when the audit request fails', async () => {
  const h = harness({ '/api/jobs/waiting/audit': () => { throw new Error('离线'); } });
  h.run('app.jobs.bindEvents()');
  await h.streams[0].handler({ data: JSON.stringify(job) });
  assert.match(h.elements.get('logs').textContent, /等待确认人工处理项/);
  assert.match(h.elements.get('reviewStatus').innerHTML, /加载失败/);
  assert.equal(h.elements.get('approve').disabled, true);
});

function loadAi(h) {
  // All feature modules are mounted by the real composition factory.
  h.run(`app.state.audit=${JSON.stringify(report)};app.jobs.renderJob()`);
}
const aiContext = { available: true, contextHash: 'preview-hash', payload: { fatalIssues: ['missing class'] } };
const aiAnswer = { id: 'review', jobId: 'waiting', state: 'Ready', summary: '<script>bad()</script>',
  fixes: [{ className: 'Paper', sourceProfileId: 'known', settings: { metallic: 0 } }], manualSteps: [] };

test('AI click previews exact data without transmitting it', async () => {
  const h = harness({ '/api/jobs/waiting/ai-context': aiContext });
  loadAi(h);
  await h.elements.get('aiReview').onclick();
  assert.deepEqual(h.calls.map(c => c.url), ['/api/jobs/waiting/ai-context']);
  assert.match(h.elements.get('aiBody-pre').textContent, /missing class/);
  assert.equal(h.calls.some(c => c.options?.method === 'POST'), false);
});

test('AI send requires consent; model output is escaped and only previewed', async () => {
  const h = harness({ '/api/jobs/waiting/ai-context': aiContext, '/api/jobs/waiting/ai-review': aiAnswer });
  loadAi(h);
  await h.elements.get('aiReview').onclick();
  await h.elements.get('aiSend').onclick();
  const post = h.calls.find(c => c.options?.method === 'POST');
  assert.deepEqual(JSON.parse(post.options.body), { contextHash: 'preview-hash', consentToSend: true });
  assert.match(h.elements.get('aiBody').innerHTML, /&lt;script&gt;/);
  assert.ok(!h.calls.some(c => c.url.endsWith('/apply')));
  await h.elements.get('aiApply').onclick();
  assert.ok(!h.calls.some(c => c.url.endsWith('/apply')), 'declining confirmation must not apply');
});

test('confirmed AI repair resumes replacement audit without running conversion', async () => {
  const h = harness({ '/api/jobs/waiting/ai-context': aiContext, '/api/jobs/waiting/ai-review': aiAnswer,
    '/api/ai-reviews/review/apply': { ...job, id: 'replacement', state: 'Auditing' } });
  loadAi(h);h.context.confirm = () => true;
  await h.elements.get('aiReview').onclick();await h.elements.get('aiSend').onclick();
  await h.elements.get('aiApply').onclick();
  assert.equal(h.run('app.state.current.id'), 'replacement');
  assert.equal(h.elements.get('approve').disabled, true);
  assert.ok(!h.calls.some(c => /\/(run|approve)$/.test(c.url)));
});

test('AI provider missing is explicit and cannot send', async () => {
  const h = harness({ '/api/jobs/waiting/ai-context': { ...aiContext, available: false } });
  loadAi(h);await h.elements.get('aiReview').onclick();
  assert.match(h.elements.get('aiBody').textContent, /未找到 Codex CLI/);
  assert.match(h.elements.get('aiSend').className, /hidden/);
});

test('AI opens a modal immediately, shows consent, and stays open across job events', async () => {
  let resolve;
  const h = harness({ '/api/jobs/waiting/ai-context': () => new Promise(r => { resolve = r; }) });
  loadAi(h);
  const pending = h.elements.get('aiReview').onclick();
  assert.equal(h.elements.get('aiPanel').open, true);
  assert.match(h.elements.get('aiStatus').textContent, /准备发送预览/);
  h.run('app.jobs.renderJob()');
  assert.equal(h.elements.get('aiPanel').open, true);
  resolve(aiContext); await pending;
  assert.match(h.elements.get('aiStatus').textContent, /尚未开始分析/);
  assert.equal(h.elements.get('aiSend').disabled, false);
});

test('AI timeout is visible and retry only reads preview, with no automatic POST', async () => {
  const h = harness({ '/api/jobs/waiting/ai-context': () => new Promise(() => {}) });
  loadAi(h);
  const pending = h.elements.get('aiReview').onclick();
  [...h.timers.values()].find(t => t.delay === 20000).callback();
  await pending;
  assert.match(h.elements.get('aiBody').textContent, /请求超时/);
  assert.ok(!h.elements.get('aiRetry').className.includes('hidden'));
  assert.ok(h.calls.every(c => !c.options?.method));
});

test('closing AI progress never duplicates analysis and polling still shows completion', async () => {
  const h = harness({ '/api/jobs/waiting/ai-context': aiContext,
    '/api/jobs/waiting/ai-review': { ...aiAnswer, state: 'Analyzing' },
    '/api/ai-reviews/review': aiAnswer });
  loadAi(h);
  await h.elements.get('aiReview').onclick();
  await h.elements.get('aiSend').onclick();
  h.elements.get('aiClose').onclick();
  assert.equal(h.elements.get('aiPanel').open, false);
  await h.elements.get('aiReview').onclick();
  assert.equal(h.elements.get('aiPanel').open, true);
  assert.match(h.elements.get('aiStatus').textContent, /正在分析/);
  await [...h.timers.values()].find(t => t.delay === 1500).callback();
  assert.match(h.elements.get('aiStatus').textContent, /分析完成/);
  assert.match(h.elements.get('aiActivity').textContent, /等待你确认/);
  assert.equal(h.calls.filter(c => c.options?.method === 'POST').length, 1);
});

test('stale AI preview cannot show or enable controls for a replacement job', async () => {
  let resolve;
  const h = harness({ '/api/jobs/waiting/ai-context': () => new Promise(r => { resolve = r; }) });
  loadAi(h); const pending = h.elements.get('aiReview').onclick();
  h.run("app.state.current={id:'new',profileId:'clinic',state:'Auditing'};app.state.audit=null;app.jobs.renderJob()");
  resolve(aiContext); await pending;
  assert.equal(h.elements.get('aiPanel').open, false);
  assert.equal(h.elements.get('aiSend').disabled, true);
});

test('explicit resume of a historical clean audit runs the same job exactly once', async () => {
  const h = harness({ '/api/jobs/waiting/approve': { ...job, state: 'Approved' },
    '/api/jobs/waiting/run': { ...job, state: 'ProcessingBlender' } });
  h.run(`app.state.audit=${JSON.stringify(report)};app.jobs.renderJob()`);
  assert.equal(h.elements.get('primaryAction').textContent, '继续处理');
  await h.elements.get('primaryAction').onclick();
  assert.deepEqual(h.calls.map(c=>c.url), ['/api/jobs/waiting/approve','/api/jobs/waiting/run']);
  assert.equal(h.elements.get('primaryAction').disabled, true);
});

test('approval failure never runs; error is inline and can be retried', async () => {
  const h = harness({ '/api/jobs/waiting/approve': () => { throw new Error('Profile 已变化'); } });
  h.run(`app.state.audit=${JSON.stringify(report)};app.jobs.renderJob()`);
  await h.elements.get('primaryAction').onclick();
  assert.equal(h.calls.length, 1);
  assert.match(h.elements.get('actionError').textContent, /Profile 已变化/);
  assert.equal(h.elements.get('primaryAction').disabled, false);
});

test('fatal audit disables the main action and keeps the progress panel visible', async () => {
  const h = harness();
  h.run(`app.state.audit=${JSON.stringify({...report,fatalIssues:['missing material']})};app.jobs.renderJob()`);
  assert.equal(h.run('app.drawer.isOpen()'), false);
  assert.match(h.elements.get('stage').textContent, /AI 处理/);
  assert.equal(h.elements.get('primaryAction').disabled, true);
  await h.elements.get('primaryAction').onclick();
  assert.equal(h.calls.filter(c => c.options?.method === 'POST').length, 0);
});

test('file selection starts a new audit rather than approving the old file', async () => {
  const h = harness({ '/api/jobs/audit': { ...job, id:'new',profileId:'other',state:'Auditing' } });
  h.run(`app.state.audit=${JSON.stringify(report)};app.state.profiles.push({id:'other',valid:true,sourceBlend:'Blender/Other.blend'});app.$('#profile').value='other';app.dashboard.render()`);
  assert.equal(h.elements.get('sourceFile').textContent, 'Other.blend');
  await h.elements.get('primaryAction').onclick();
  assert.equal(h.calls[0].url, '/api/jobs/audit');
  assert.equal(JSON.parse(h.calls[0].options.body).profileId, 'other');
  assert.equal(h.calls.length, 1);
});

test('standard lamps show only stage names and expose status accessibly', () => {
  const stages = [...html.matchAll(/<div\s+data-stage="[^"]+"[^>]*>([\s\S]*?)<\/div>/g)];
  assert.equal(stages.length, 5);
  for (const [markup, content] of stages) {
    assert.doesNotMatch(content, /<small|✓|完成状态|待确认|未开始/);
    assert.match(content, /<strong>[^<]+<\/strong>/);
    assert.match(markup, /role="img"\s+aria-label="[^"]+：未开始"/);
  }
  const h = harness();
  h.run('app.jobs.renderJob()');
  assert.equal(h.lamps[0]['aria-label'], '检查文件：完成');
  assert.equal(h.lamps[1]['aria-label'], '确认方案：待确认');
  assert.equal(h.lamps[2]['aria-label'], '整理资产：未开始');
});

test('stage lamps light only completed work, not every stage on a failure', () => {
  const h = harness();
  h.run("app.state.current.state='ProcessingUnity';app.jobs.renderJob()");
  assert.equal(h.elements.get('pipelineProgress').value, 3);
  assert.equal(h.lamps.filter(l=>l.className.includes('complete')).length, 3);
  h.run("app.state.current.state='Failed';app.state.current.handoffPath='handoff.json';app.jobs.renderJob()");
  assert.equal(h.lamps.filter(l=>l.className.includes('complete')).length, 3);
  assert.equal(h.lamps[3].className.includes('failed'), true);
  h.run("app.state.current.state='Completed';app.jobs.renderJob()");
  assert.equal(h.elements.get('pipelineProgress').value, 5);
  assert.equal(h.lamps.filter(l=>l.className.includes('complete')).length, 5);
});

test('result modules share one response and never overwrite a different job', async () => {
  const h = harness({ '/api/jobs/waiting/result': { sceneMeshBatchCount:2, decalBatchCount:1, outputs:[] } });
  await h.run('app.results.renderResults()');
  assert.equal(h.calls.length, 1);
  assert.match(h.elements.get('sceneMeshBatchingResult').innerHTML, /2 批/);
  assert.match(h.elements.get('decalBatchingResult').innerHTML, /1 批/);
});

test('module registration creates no process-wide state or automatic requests', () => {
  const h = harness();
  assert.equal(h.calls.length, 0);
  assert.equal(h.context.current, undefined);
  assert.equal(h.context.renderJob, undefined);
});

test('file picker is modal; cancelling discards the draft and ignores late discovery', async () => {
  let finish;
  const h = harness({ '/api/blender/sessions': () => new Promise(r => { finish = r; }) });
  h.run(`app.state.audit=${JSON.stringify(report)};app.jobs.renderJob()`);
  const pending = h.elements.get('discoverBlender').onclick();
  assert.equal(h.elements.get('filePicker').open, true);
  h.elements.get('fileProfile').value = 'other';
  h.elements.get('filePickerClose').onclick();
  finish({ sessions: [{ eligible: true }], repositoryCandidates: [] }); await pending;
  assert.equal(h.elements.get('filePicker').open, false);
  assert.equal(h.elements.get('profile').value, 'clinic');
  assert.equal(h.run('app.state.blenderSelectionRequired'), false);
  assert.equal(h.elements.get('primaryAction').disabled, false);
  assert.ok(h.calls.every(c=>!c.options?.method));
});

test('selecting a saved file closes picker without starting any pipeline', async () => {
  const h = harness({ '/api/blender/sessions': { sessions: [], repositoryCandidates: [] } });
  h.run("app.state.profiles.push({id:'other',valid:true,sourceBlend:'Blender/Other.blend'})");
  await h.elements.get('discoverBlender').onclick();
  h.elements.get('fileProfile').value = 'other';
  h.elements.get('useSavedFile').onclick();
  assert.equal(h.elements.get('filePicker').open, false);
  assert.equal(h.elements.get('profile').value, 'other');
  assert.equal(h.elements.get('sourceFile').textContent, 'Other.blend');
  assert.equal(h.elements.get('primaryAction').textContent, '开始处理');
  assert.ok(h.calls.every(c=>!c.options?.method));
});

test('AI indicator distinguishes consent, analyzing, completed and applied', async () => {
  const h = harness({ '/api/jobs/waiting/ai-context': aiContext,
    '/api/jobs/waiting/ai-review': { ...aiAnswer, state:'Analyzing' },
    '/api/ai-reviews/review': aiAnswer,
    '/api/ai-reviews/review/apply': { ...job,id:'replacement',state:'Auditing' } });
  loadAi(h);
  assert.equal(h.elements.get('aiIndicator')['data-state'],'idle');
  await h.elements.get('aiReview').onclick();
  assert.equal(h.elements.get('aiIndicator')['data-state'],'awaitingConsent');
  await h.elements.get('aiSend').onclick();
  h.elements.get('aiClose').onclick();
  assert.equal(h.elements.get('aiIndicator')['data-state'],'analyzing');
  await [...h.timers.values()].find(t=>t.delay===1500).callback();
  assert.equal(h.elements.get('aiIndicator')['data-state'],'ready');
  assert.match(h.elements.get('aiIndicatorLabel').textContent,/分析完成/);
  assert.match(h.elements.get('aiIndicatorDetail').textContent,/尚未修改/);
  h.run('app.jobs.renderJob()');
  assert.equal(h.elements.get('aiIndicator')['data-state'],'ready');
  h.context.confirm = () => true;
  await h.elements.get('aiApply').onclick();
  assert.equal(h.elements.get('aiIndicator')['data-state'],'applied');
  assert.match(h.elements.get('aiIndicatorLabel').textContent,/修复已应用/);
});

test('completed AI with no fixes still lights completion and explains no changes', async () => {
  const h = harness({ '/api/jobs/waiting/ai-context': aiContext,
    '/api/jobs/waiting/ai-review': {...aiAnswer,fixes:[],manualSteps:[]} });
  loadAi(h); await h.elements.get('aiReview').onclick(); await h.elements.get('aiSend').onclick();
  assert.equal(h.elements.get('aiIndicator')['data-state'],'ready');
  assert.match(h.elements.get('aiIndicatorDetail').textContent,/未修改文件/);
  assert.equal(h.elements.get('aiReview').textContent,'查看分析结果');
});

test('model failure is red-state, lost polling is unknown rather than completed', async () => {
  const h = harness({ '/api/jobs/waiting/ai-context': aiContext,
    '/api/jobs/waiting/ai-review': {...aiAnswer,state:'Analyzing'},
    '/api/ai-reviews/review': () => { throw new Error('离线'); } });
  loadAi(h); await h.elements.get('aiReview').onclick(); await h.elements.get('aiSend').onclick();
  await [...h.timers.values()].find(t=>t.delay===1500).callback();
  assert.equal(h.elements.get('aiIndicator')['data-state'],'unavailable');
  assert.match(h.elements.get('aiIndicatorDetail').textContent,/可能仍在分析/);
  const failed = harness({ '/api/jobs/waiting/ai-context': aiContext,
    '/api/jobs/waiting/ai-review': {...aiAnswer,state:'Failed',error:'模型服务失败'} });
  loadAi(failed); await failed.elements.get('aiReview').onclick(); await failed.elements.get('aiSend').onclick();
  assert.equal(failed.elements.get('aiIndicator')['data-state'],'failed');
});

test('reload resumes saved AI result with GET only and leaves dialog closed', async () => {
  const h = harness({ '/api/ai-reviews/review': aiAnswer }, '?job=waiting&aiReview=review');
  loadAi(h);
  await [...h.timers.values()].find(t=>t.delay===0).callback();
  assert.equal(h.elements.get('aiIndicator')['data-state'],'ready');
  assert.equal(h.elements.get('aiPanel').open,false);
  assert.deepEqual(h.calls.map(c=>c.url),['/api/ai-reviews/review']);
  assert.ok(h.calls.every(c=>!c.options?.method));
});

test('AI result from another job never lights completion or enables apply', async () => {
  const h = harness({ '/api/ai-reviews/review': {...aiAnswer,jobId:'another'} }, '?job=waiting&aiReview=review');
  loadAi(h); await [...h.timers.values()].find(t=>t.delay===0).callback();
  assert.notEqual(h.elements.get('aiIndicator')['data-state'],'ready');
  assert.equal(h.elements.get('aiApply').disabled,true);
  assert.match(h.elements.get('aiBody').textContent,/不属于当前任务/);
});

const settingsFixture = () => ({ profileId:'clinic', profileSha256:'revision-a', sourceBlend:'Blender/Clinic.blend', roomSize:{x:20,y:3,z:10}, cellSize:{x:2,y:2,z:2}, artShellPrefab:'Assets/Art.prefab', edgarPrefab:'Assets/Level.prefab', values:{
  'edgar.enabled':false,'edgar.allowRotation':true,'edgar.occupiedCells':[],'edgar.doors':[],
  'edgar.generatorSettings':'Assets/Generator.asset','edgar.doorPrefab':'Assets/Door.prefab',
  'render.portableLighting.enabled':false,'render.portableLighting.bakeEdgarConnectors':false,'render.portableLighting.doubleSidedConnectorBake':false,
  'render.blenderLightIntensityMultiplier':1,'render.lightmapResolution':20,'render.lightmapMaxSize':2048,'render.lightmapper':'GPU',
  'render.reflectionProbe.enabled':true,'render.sceneMeshBatching.enabled':true,'render.decalBatching.enabled':true,'lookdev.calibrationMaxIterations':0,
  materialClasses:{GroundPaper:{albedoMultiplier:1,baseColor:[.6,.5,.4,1]}}
}});
async function loadSettings(h) {
  h.run('app.settings.sync()');
  await h.run('app.settings.load()');
}
test('settings are lazy, scoped to file, and preserve optional Edgar defaults', async () => {
  const h=harness({'/api/profiles/clinic/settings':settingsFixture()});
  h.run('app.settings.sync()'); assert.equal(h.calls.length,0);
  await h.run('app.settings.load()');
  assert.equal(h.calls.length,1);
  assert.match(h.elements.get('settingsOutput').textContent,/不生成 Edgar/);
  assert.match(h.elements.get('settingsBody').innerHTML,/地面纸张/);
  assert.equal(h.run('app.state.settingsDirty'),false);
  assert.equal(h.elements.get('discoverBlender').disabled,false);
});
test('editing settings gates conversion and file switching without an automatic write', async () => {
  const h=harness({'/api/profiles/clinic/settings':settingsFixture()}); await loadSettings(h);
  h.run(`app.$('#settingsBody').oninput({target:{dataset:{setting:'edgar.enabled'},type:'checkbox',checked:true}})`);
  assert.equal(h.elements.get('primaryAction').disabled,true);
  assert.equal(h.elements.get('discoverBlender').disabled,true);
  assert.equal(h.elements.get('edgarContract').open,true);
  assert.equal(h.run('app.settings.changes()["edgar.enabled"]'),true);
  await h.run('app.$("#audit").onclick()');
  assert.equal(h.calls.filter(c=>(c.options?.method==='POST' && !c.url.endsWith('/edgar-plan'))||c.options?.method==='PUT').length,0);
});
test('settings save writes only changes with revision and clears previous approval without running', async () => {
  const h=harness({'/api/profiles/clinic/settings':settingsFixture(),'/api/profiles':[{id:'clinic',valid:true,sourceBlend:'Blender/Clinic.blend'}]});
  await loadSettings(h);
  h.run(`app.$('#settingsBody').oninput({target:{dataset:{material:'GroundPaper',field:'albedoMultiplier'},type:'number',value:'0.7'}})`);
  await h.run('app.settings.save()');
  const saved=h.calls.find(c=>c.options?.method==='PUT');assert.ok(saved);
  assert.deepEqual(JSON.parse(saved.options.body),{profileSha256:'revision-a',changes:{materialClasses:{GroundPaper:{albedoMultiplier:.7}}}});
  assert.equal(h.run('app.state.current'),null);assert.equal(h.run('app.state.settingsDirty'),false);
  assert.equal(h.calls.filter(c=>c.options?.method==='POST').length,0);
});
test('failed settings save keeps draft and does not clear previous task', async () => {
  let count=0;
  const h=harness({'/api/profiles/clinic/settings':()=>{if(count++)throw Error('配置已被修改');return settingsFixture();}});
  await loadSettings(h);
  h.run(`app.$('#settingsBody').oninput({target:{dataset:{setting:'render.lightmapResolution'},type:'number',value:'30'}})`);
  await h.run('app.settings.save()');
  assert.equal(h.run('app.state.settingsDirty'),true);
  assert.equal(h.run('app.state.current.id'),'waiting');
  assert.match(h.elements.get('settingsStatus').textContent,/配置已被修改/);
});
test('late settings response cannot overwrite a different selected file', async () => {
  let resolve; const pending=new Promise(r=>resolve=r);
  const h=harness({'/api/profiles/clinic/settings':()=>pending});
  h.run('app.settings.sync()');const load=h.run('app.settings.load()');
  h.run(`app.state.profiles.push({id:'other',valid:true});app.$('#profile').value='other';app.settings.sync()`);
  resolve(settingsFixture());await load;
  assert.equal(h.elements.get('settingsBody').innerHTML,'');
  assert.equal(h.run('app.state.settingsDirty'),false);
});
test('running tasks lock settings and cannot save a draft', async () => {
  const h=harness({'/api/profiles/clinic/settings':settingsFixture()});await loadSettings(h);
  h.run(`app.$('#settingsBody').oninput({target:{dataset:{setting:'edgar.enabled'},type:'checkbox',checked:true}});app.state.current.state='ProcessingUnity';app.dashboard.render()`);
  assert.equal(h.elements.get('settingsFields').disabled,true);await h.run('app.settings.save()');
  assert.equal(h.calls.filter(c=>c.options?.method==='PUT').length,0);
});
test('completion describes actual outputs rather than claiming disabled Edgar finished', async () => {
  const h=harness({'/api/jobs/waiting/result':{outputs:[],edgarPrefab:''}});
  h.run("app.state.current.state='Completed'"); await h.run('app.results.renderResults()');
  assert.match(h.elements.get('stage').textContent,/未生成 Edgar/);
  assert.match(h.elements.get('edgarResult').textContent,/未生成 Edgar/);
});

const ownershipConflict={id:'owner-conflict',reason:'同位重复',objects:['MovingLeaf'],candidates:[{assetId:'A',role:'Independent'},{assetId:'B',role:'Independent'}]};
test('ambiguous ownership opens a real decision dialog and can reopen after dismissal', () => {
  const h=harness();h.run(`app.state.audit=${JSON.stringify({...report,exportOwnership:{conflicts:[ownershipConflict]}})};app.ownership.render();app.jobs.renderJob()`);
  assert.equal(h.elements.get('ownershipDialog').open,true);
  assert.equal(h.elements.get('approve').disabled,true);
  assert.equal(h.elements.get('primaryAction').disabled,true);
  h.elements.get('ownershipClose').onclick();assert.equal(h.elements.get('ownershipDialog').open,false);
  h.elements.get('ownershipOpen').onclick();assert.equal(h.elements.get('ownershipDialog').open,true);
});
test('automatic ownership fixes remain quiet and selected ownership is sent in approval only',async()=>{
  const h=harness({'/api/jobs/waiting/approve':{...job,state:'Approved'}});
  h.run(`app.state.audit=${JSON.stringify({...report,exportOwnership:{conflicts:[],automaticResolutions:[{object:'Leaf',ownerAssetId:'A'}]}})};app.ownership.render()`);
  assert.equal(h.elements.get('ownershipDialog').open,false);
  h.run(`app.state.exportOwnershipChoices={'owner-conflict':'B'}`);
  await h.run('app.$("#approve").onclick()');
  assert.deepEqual(JSON.parse(h.calls[0].options.body).exportOwnershipChoices,{'owner-conflict':'B'});
  assert.equal(h.calls.length,1);
});


test('equipment drawer is lazy, reversible and never starts conversion', async () => {
  const h = harness({'/api/profiles/clinic/settings':settingsFixture()});
  assert.equal(h.run('app.drawer.isOpen()'), false);
  assert.equal(h.calls.length, 0);
  h.elements.get('advancedSettingsButton').onclick();
  assert.equal(h.run('app.drawer.isOpen()'), true);
  assert.equal(h.elements.get('technicalDetails').inert, false);
  assert.equal(h.elements.get('technicalDetails')['aria-hidden'], 'false');
  assert.match(h.elements.get('deviceAssembly').className, /drawer-open/);
  // Rapid reversal must not queue a delayed reopen or a second request.
  h.elements.get('advancedSettingsButton').onclick();
  h.elements.get('advancedSettingsButton').onclick();
  h.elements.get('drawerClose').onclick();
  await Promise.resolve();
  assert.equal(h.run('app.drawer.isOpen()'), false);
  assert.equal(h.elements.get('technicalDetails').inert, true);
  assert.equal(h.elements.get('advancedSettingsButton')['aria-expanded'], 'false');
  assert.equal(h.calls.length, 1);
  assert.equal(h.calls[0].url, '/api/profiles/clinic/settings');
  assert.equal(h.calls[0].options?.method, undefined);
});

test('retracting drawer preserves draft and restores focus out of hidden content', async () => {
  const h = harness({'/api/profiles/clinic/settings':settingsFixture()});
  await loadSettings(h);
  h.run(`app.$('#settingsBody').oninput({target:{dataset:{material:'GroundPaper',field:'albedoMultiplier'},type:'number',value:'0.7'}})`);
  h.elements.get('advancedSettingsButton').onclick();
  h.context.document.activeElement = h.elements.get('technicalDetails');
  h.elements.get('drawerClose').onclick();
  assert.equal(h.elements.get('advancedSettingsButton').focused, true);
  assert.equal(h.run('app.state.settingsDirty'), true);
  assert.equal(h.run('app.settings.changes().materialClasses.GroundPaper.albedoMultiplier'), 0.7);
  h.elements.get('advancedSettingsButton').onclick();
  assert.equal(h.calls.length, 1);
  assert.equal(h.elements.get('primaryAction').disabled, true);
});


const edgarPlanFixture = () => ({status:'Ready',sourceSha256:'source-a',profileSha256:'revision-a',cellSize:{x:2,y:2,z:2},occupiedCells:[{x:0,y:0,z:0}],doors:[{name:'Door_North',position:{x:0,y:0,z:0},direction:{x:1,y:0,z:0},width:1,height:1,repeat:0}],issues:[]});
test('enabling Edgar reads connectors automatically without occupancy inputs or conversion',async()=>{
  const h=harness({'/api/profiles/clinic/settings':settingsFixture(),'/api/profiles/clinic/edgar-plan':edgarPlanFixture()});await loadSettings(h);
  assert.doesNotMatch(h.elements.get('settingsBody').innerHTML,/id="occupiedCells"|id="fillRoomGrid"|id="roomGridWidth"/);
  h.run(`app.$('#settingsBody').oninput({target:{dataset:{setting:'edgar.enabled'},type:'checkbox',checked:true}})`);
  // Drain the request and JSON parsing promises, with no time-based waiting.
  for(let i=0;i<12;i++) await Promise.resolve();
  assert.equal(h.calls.filter(c=>c.url.endsWith('/edgar-plan')).length,1);
  assert.equal(h.run('app.settings.changes()["edgar.doors"].length'),1);
  assert.equal(h.run('app.settings.changes()["edgar.occupiedCells"].length'),1);
  assert.match(h.elements.get('edgarAutoStatus').textContent,/已自动识别/);
  assert.equal(h.calls.filter(c=>c.url.includes('/api/jobs/')||c.options?.method==='PUT').length,0);
});
test('ambiguous Edgar plan keeps existing draft and offers AI instead of partial coordinates',async()=>{
  const initial=settingsFixture();initial.values['edgar.doors']=edgarPlanFixture().doors;
  const h=harness({'/api/profiles/clinic/settings':initial,'/api/profiles/clinic/edgar-plan':{...edgarPlanFixture(),status:'NeedsReview',issues:['标记偏离外墙']}});await loadSettings(h);
  assert.equal(await h.run('app.settings.generateEdgar(false)'),false);
  assert.equal(h.run('app.settings.changes()["edgar.doors"]'),undefined);
  assert.match(h.elements.get('edgarAutoStatus').textContent,/标记偏离外墙/);
  assert.doesNotMatch(h.elements.get('edgarAi').className,/hidden/);
});
test('automatic connector draft saves with the source fingerprint and invalidates approval',async()=>{
  const h=harness({'/api/profiles/clinic/settings':settingsFixture(),'/api/profiles/clinic/edgar-plan':edgarPlanFixture(),'/api/profiles':[{id:'clinic',valid:true,sourceBlend:'Blender/Clinic.blend'}]});await loadSettings(h);
  await h.run('app.settings.generateEdgar(false)');await h.run('app.settings.save()');
  const saved=h.calls.find(c=>c.options?.method==='PUT');
  assert.equal(JSON.parse(saved.options.body).edgarSourceSha256,'source-a');
  assert.equal(h.run('app.state.current'),null);
});
test('connector response cannot populate a different selected file',async()=>{
  let release;const delayed=new Promise(r=>release=r);
  const h=harness({'/api/profiles/clinic/settings':settingsFixture(),'/api/profiles/clinic/edgar-plan':()=>delayed});await loadSettings(h);
  const pending=h.run('app.settings.generateEdgar(false)');
  h.run(`app.state.profiles.push({id:'other',valid:true});app.$('#profile').value='other';app.settings.sync()`);
  release(edgarPlanFixture());await pending;
  assert.equal(h.run('app.state.settingsDirty'),false);
});

test('automatic source cleanup survives rendering and runs after one audit confirmation', async () => {
  const h=harness({'/api/jobs/waiting/approve':{...job,state:'Approved',writeBackSource:true},'/api/jobs/waiting/run':{...job,state:'ProcessingBlender',writeBackSource:true}});
  h.run(`app.state.profiles[0].sourceWritebackAutomatic=true;app.state.profiles[0].sourceWritebackEnabled=true;app.state.audit=${JSON.stringify(report)};app.jobs.renderJob();app.jobs.renderJob()`);
  assert.equal(h.elements.get('writeSource').checked,true);
  assert.match(h.elements.get('sourcePolicy').textContent,/保留备份/);
  await h.elements.get('primaryAction').onclick();
  assert.equal(JSON.parse(h.calls[0].options.body).writeBackSource,true);
  assert.deepEqual(h.calls.map(c=>c.url),['/api/jobs/waiting/approve','/api/jobs/waiting/run']);
});
test('object diagnostics are hidden on success and warnings, exposed on failure, and cleared afterwards', () => {
  const h=harness();
  h.run(`app.state.audit=${JSON.stringify({...report,objects:[{name:'DiagnosticMesh',type:'MESH',modifiers:[]}],materialWarnings:['Warning']})};app.jobs.renderJob()`);
  assert.equal(h.elements.get('objectDiagnostics').hidden,true);
  assert.equal(h.elements.get('modifierMetric').hidden,true);
  assert.equal(h.elements.get('objectRows').innerHTML,'');
  h.run("app.state.current.state='Failed';app.jobs.renderJob()");
  assert.equal(h.elements.get('objectDiagnostics').hidden,false);
  assert.match(h.elements.get('objectRows').innerHTML,/DiagnosticMesh/);
  h.run("app.state.current.state='AwaitingApproval';app.state.audit.fatalIssues=['blocked'];app.jobs.renderJob()");
  assert.equal(h.elements.get('objectDiagnostics').hidden,false);
  h.run("app.state.audit=null;app.jobs.renderJob()");
  assert.equal(h.elements.get('objectDiagnostics').hidden,true);
  assert.equal(h.elements.get('objectRows').innerHTML,'');
});
test('automatic cleanup is an explicit per-file settings draft, not an immediate mutation', async () => {
  const fixture=settingsFixture();fixture.values['sourceWriteback.automatic']=false;
  const h=harness({'/api/profiles/clinic/settings':fixture});await loadSettings(h);
  h.run(`app.$('#settingsBody').oninput({target:{dataset:{setting:'sourceWriteback.automatic'},type:'checkbox',checked:true}})`);
  assert.equal(h.run('app.settings.changes()["sourceWriteback.automatic"]'),true);
  assert.equal(h.elements.get('primaryAction').disabled,true);
  assert.equal(h.calls.filter(c=>c.options?.method==='POST'||c.options?.method==='PUT').length,0);
});

test('side panel locks the covered layer and restores main controls on return', () => {
  const h=harness({'/api/profiles/clinic/settings':settingsFixture()});
  h.elements.get('advancedSettingsButton').onclick();
  assert.equal(h.elements.get('standardPanel').inert,true);
  assert.equal(h.elements.get('standardPanel')['aria-hidden'],'true');
  assert.equal(h.elements.get('drawerClose').focused,true);
  h.elements.get('drawerClose').onclick();
  assert.equal(h.elements.get('standardPanel').inert,false);
  assert.equal(h.elements.get('standardPanel')['aria-hidden'],'false');
  assert.equal(h.elements.get('technicalDetails').inert,true);
  assert.equal(h.elements.get('advancedSettingsButton').focused,true);
});
test('mechanical pages keep drafts and selected page without conversion or reloading controls', async () => {
  const h=harness({'/api/profiles/clinic/settings':settingsFixture()});await loadSettings(h);
  h.elements.get('advancedSettingsButton').onclick();
  const body=h.elements.get('settingsBody').innerHTML;
  h.elements.get('settingsTabMaterials').onclick();
  h.run(`app.$('#settingsBody').oninput({target:{dataset:{material:'GroundPaper',field:'albedoMultiplier'},type:'number',value:'0.7'}})`);
  h.elements.get('settingsTabInspection').onclick();
  assert.equal(h.elements.get('settingsForm').hidden,true);
  assert.equal(h.elements.get('settingsPageInspection').hidden,false);
  assert.equal(h.elements.get('settingsPageMaterials').inert,true);
  h.elements.get('drawerClose').onclick();h.elements.get('advancedSettingsButton').onclick();
  assert.equal(h.elements.get('settingsTabInspection')['aria-selected'],'true');
  h.elements.get('settingsTabMaterials').onclick();
  assert.equal(h.elements.get('settingsForm').hidden,false);
  assert.equal(h.run('app.settings.changes().materialClasses.GroundPaper.albedoMultiplier'),0.7);
  assert.equal(h.elements.get('settingsBody').innerHTML,body);
  assert.equal(h.calls.length,1);
});
test('page buttons support arrow, Home and End navigation without accessing hidden fields', () => {
  const h=harness();let prevented=0;
  h.elements.get('settingsTabOutput').onkeydown({key:'ArrowLeft',preventDefault(){prevented++;}});
  assert.equal(h.elements.get('settingsTabInspection')['aria-selected'],'true');
  assert.equal(h.elements.get('settingsTabInspection').focused,true);
  h.elements.get('settingsTabInspection').onkeydown({key:'Home',preventDefault(){prevented++;}});
  assert.equal(h.elements.get('settingsTabOutput')['tabindex'],'0');
  assert.equal(h.elements.get('settingsPageInspection').hidden,true);
  h.elements.get('settingsTabOutput').onkeydown({key:'End',preventDefault(){prevented++;}});
  assert.equal(h.elements.get('settingsTabInspection')['tabindex'],'0');
  assert.equal(prevented,3);
  assert.equal(h.calls.length,0);
});
test('fatal review leaves navigation alone and prompts AI in the progress panel', () => {
  const h=harness({'/api/profiles/clinic/settings':settingsFixture()});
  h.run(`app.state.audit=${JSON.stringify({...report,fatalIssues:['Missing asset']})};app.jobs.renderJob()`);
  assert.equal(h.run('app.drawer.isOpen()'),false);
  assert.match(h.elements.get('stage').textContent,/AI 处理/);
  assert.equal(h.elements.get('primaryAction').disabled,true);
});
