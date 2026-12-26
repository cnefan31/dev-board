/* dev-board 静态前端：无框架、无构建，直接消费 REST API */
(() => {
  'use strict';
  const $ = (s, r = document) => r.querySelector(s);
  const $$ = (s, r = document) => [...r.querySelectorAll(s)];
  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({ '&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;' }[c]));
  const state = {
    projects: [], currentProjectId: localStorage.getItem('db_project') || '',
    route: 'projects', tab: {}, q: {}, filter: {}, page: {}, size: {},
    approvals: [], aiStatus: null,
  };
  const navLabels = { projects:'项目', requirements:'需求', plans:'计划', bugs:'Bug', scripts:'脚本', 'test-runs':'测试记录', library:'资料', 'ai-config':'AI 设置' };

  function toast(msg, type='info') {
    const el = document.createElement('div');
    el.className = 'toast ' + type; el.textContent = msg;
    $('#toastRoot').appendChild(el);
    setTimeout(() => el.remove(), 4200);
  }
  function authHeaders() {
    const t = localStorage.getItem('db_token');
    return t ? { 'Authorization': 'Bearer ' + t } : {};
  }
  async function api(path, opts = {}) {
    const init = { ...opts, headers: { ...authHeaders(), ...(opts.headers || {}) } };
    if (init.body && typeof init.body === 'object' && !(init.body instanceof FormData)) {
      init.headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(init.body);
    }
    const res = await fetch('/api' + path, init);
    let data;
    try { data = await res.json(); } catch { throw new Error('HTTP ' + res.status); }
    if (!res.ok || data.success === false) {
      const msg = (data.errors || []).map(e => `${e.field}: ${e.message}`).join('；') || data.message || '请求失败';
      throw new Error(msg);
    }
    return data;
  }
  const qs = (obj) => {
    const p = new URLSearchParams();
    Object.entries(obj || {}).forEach(([k, v]) => { if (v !== '' && v !== null && v !== undefined) p.set(k, v); });
    const s = p.toString(); return s ? '?' + s : '';
  };
  const pidParam = () => state.currentProjectId ? { project_id: state.currentProjectId } : {};
  const withPid = (o = {}) => ({ ...pidParam(), ...o });

  function modal(title, bodyHtml, footHtml = '') {
    const root = $('#modalRoot');
    root.innerHTML = `<div class="modal-mask"><div class="modal"><div class="modal-head"><span>${esc(title)}</span><button class="btn btn-ghost btn-sm" data-close>✕</button></div><div class="modal-body">${bodyHtml}</div>${footHtml ? `<div class="modal-foot">${footHtml}</div>` : ''}</div></div>`;
    root.querySelectorAll('[data-close]').forEach(b => b.onclick = closeModal);
    const mask = root.querySelector('.modal-mask');
    let downOnMask = false;
    mask.onmousedown = (e) => { downOnMask = e.target === mask; };
    mask.onclick = (e) => { if (downOnMask && e.target === mask) closeModal(); downOnMask = false; };
    return root.querySelector('.modal');
  }
  function closeModal() { $('#modalRoot').innerHTML = ''; }
  function confirmBox(msg, onOk) {
    modal('确认', `<p>${esc(msg)}</p>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn btn-danger" id="confirmOk">确定</button>`);
    $('#confirmOk').onclick = async () => { closeModal(); await onOk(); };
  }
  function field(name, label, value = '', type = 'text', opts = {}) {
    const id = 'f_' + name;
    let input;
    if (type === 'textarea') input = `<textarea class="textarea" id="${id}" name="${name}" placeholder="${esc(opts.placeholder || '')}">${esc(value)}</textarea>`;
    else if (type === 'select') input = `<select class="select" id="${id}" name="${name}">${(opts.options || []).map(o => `<option value="${esc(o.value)}" ${String(value) === String(o.value) ? 'selected' : ''}>${esc(o.label)}</option>`).join('')}</select>`;
    else if (type === 'json') input = `<textarea class="textarea" id="${id}" name="${name}" data-json="1" placeholder="JSON">${esc(typeof value === 'string' ? value : JSON.stringify(value ?? {}, null, 2))}</textarea>`;
    else input = `<input class="input" id="${id}" name="${name}" type="${type}" value="${esc(value)}" placeholder="${esc(opts.placeholder || '')}">`;
    const req = opts.required ? '<span class="req">*</span>' : '';
    const hint = opts.hint ? `<div class="field-hint">${esc(opts.hint)}</div>` : '';
    return `<div class="form-field ${opts.full ? 'full' : ''}"${opts.required ? ' data-required="1"' : ''}><label>${esc(label)}${req}</label>${input}${hint}</div>`;
  }
  function readForm(root) {
    const out = {};
    $$('[name]', root).forEach(el => {
      if (el.closest('.form-field')?.dataset.required === '1' && !String(el.value ?? '').trim()) {
        const label = el.closest('.form-field')?.querySelector('label')?.textContent?.replace('*', '').trim() || el.name;
        throw new Error(label + ' 为必填项');
      }
      const v = el.value;
      if (el.dataset.json === '1' || el.dataset.type === 'json') {
        if (v.trim()) { try { out[el.name] = JSON.parse(v); } catch { throw new Error(el.name + ' 不是合法 JSON'); } }
      } else out[el.name] = v;
    });
    return out;
  }
  function tag(text, cls = '') { return `<span class="tag ${cls}">${esc(text)}</span>`; }
  function statusTag(s, map) { const m = map[s] || { label: s, cls: '' }; return tag(m.label ?? s, m.cls); }
  const PLAN_STATUS = { planning:{label:'规划中',cls:'blue'}, in_progress:{label:'进行中',cls:'amber'}, done:{label:'已完成',cls:'green'}, archived:{label:'已归档',cls:''} };
  const BUG_STATUS = { open:{label:'待处理',cls:'red'}, in_progress:{label:'处理中',cls:'amber'}, fixed:{label:'已修复',cls:'blue'}, verified:{label:'已验证',cls:'blue'}, closed:{label:'已关闭',cls:'green'}, transferred:{label:'转需求',cls:'blue'}, wont_fix:{label:'不修',cls:''}, duplicate:{label:'重复',cls:''} };
  const SEVERITY = { critical:{label:'致命',cls:'red'}, high:{label:'高',cls:'amber'}, normal:{label:'普通',cls:'blue'}, low:{label:'低',cls:''} };
  const DERIVED = { unplanned:{label:'未承接',cls:'red'}, planned:{label:'已排期',cls:'blue'}, in_progress:{label:'进行中',cls:'amber'}, partial:{label:'部分完成',cls:'amber'}, pending_test:{label:'待测试',cls:'amber'}, test_failed:{label:'测试未通过',cls:'red'}, implemented:{label:'已实现',cls:'green'}, archived:{label:'已归档',cls:''} };
  const RUN_STATUS = { running:{label:'运行中',cls:'amber'}, queued:{label:'排队中',cls:'blue'}, retrying:{label:'重试中',cls:'amber'}, passed:{label:'通过',cls:'green'}, failed:{label:'失败',cls:'red'}, skipped:{label:'已跳过',cls:''}, error:{label:'错误',cls:'red'} };
  const GAP_LABELS = { no_plan:'无承接计划', no_test_case:'缺测试用例', no_test_record:'无测试记录', no_pass:'测试未通过', no_acceptance:'无验收编号', done_without_pass:'完成但未通过', no_requirement:'未关联需求', last_run_failed:'完成但最新测试未通过' };
  const PRIORITY = ['', 'P0','P1','P2','P3'];
  const SCRIPT_TYPES = ['unit','e2e','human-sim','audit','other'];
  const BUG_TYPES_ALL = ['界面','地图','NPC','掉落','物品','战斗','场景','开发流程','其他'];

  async function loadProjects() {
    const r = await api('/projects');
    state.projects = r.data || [];
    const sel = $('#projectSelect');
    const cur = state.currentProjectId;
    sel.innerHTML = '<option value="">全部项目</option>' + state.projects.map(p => `<option value="${esc(p.id)}">${esc(p.name)}</option>`).join('');
    if (cur && state.projects.some(p => p.id === cur)) sel.value = cur;
    else { state.currentProjectId = ''; sel.value = ''; }
  }
  function applyTheme() {
    document.body.dataset.theme = $('#themeSelect').value;
    localStorage.setItem('db_theme', document.body.dataset.theme);
  }
  function syncNav() {
    $$('#nav a').forEach(a => a.classList.toggle('active', a.dataset.route === state.route));
  }
  function go(route) {
    state.route = route;
    location.hash = '#/' + route;
    syncNav(); render();
  }
  function pageInfo(key, total) {
    const p = state.page[key] || 1, size = state.size[key] || 24;
    const pages = Math.max(1, Math.ceil(total / size));
    return `<div class="pager">
      <button class="btn btn-ghost btn-sm" data-page="prev" ${p <= 1 ? 'disabled' : ''}>上一页</button>
      <span>第 ${p} / ${pages} 页 · 共 ${total} 条</span>
      <button class="btn btn-ghost btn-sm" data-page="next" ${p >= pages ? 'disabled' : ''}>下一页</button>
      <select class="input input-sm" data-pagesize>${[12,24,36,48,60,96].map(n => `<option value="${n}" ${size === n ? 'selected' : ''}>${n} 条/页</option>`).join('')}</select>
    </div>`;
  }
  function bindPager(root, key, total, onRender) {
    const p = state.page[key] || 1, size = state.size[key] || 24;
    const prev = $('[data-page="prev"]', root), next = $('[data-page="next"]', root), sel = $('[data-pagesize]', root);
    if (prev) prev.onclick = () => { state.page[key] = Math.max(1, p - 1); onRender(); };
    if (next) next.onclick = () => { state.page[key] = p + 1; onRender(); };
    if (sel) sel.onchange = () => { state.size[key] = +sel.value; state.page[key] = 1; onRender(); };
  }
  function searchBox(key, placeholder = '搜索…') {
    return `<input class="input input-sm" data-search="${key}" placeholder="${esc(placeholder)}" value="${esc(state.q[key] || '')}" style="min-width:200px">`;
  }
  function bindSearch(root, key, onRender) {
    const el = $(`[data-search="${key}"]`, root);
    if (!el) return;
    let timer;
    el.oninput = () => { clearTimeout(timer); timer = setTimeout(() => { state.q[key] = el.value.trim(); state.page[key] = 1; onRender(); }, 280); };
  }
  function empty(text = '暂无数据') { return `<div class="empty"><div class="empty-icon">📭</div><p>${esc(text)}</p></div>`; }
  function copyId(id) { navigator.clipboard?.writeText(id).then(() => toast('已复制 ' + id, 'success')).catch(() => toast(id)); }

  // ─── 项目 ───
  async function renderProjects() {
    const r = await api('/projects' + qs({ page: state.page.projects || 1, limit: state.size.projects || 24 }));
    const list = r.data || [];
    $('#content').innerHTML = `<div class="page-head"><div><h1 class="page-title">项目</h1><div class="page-sub">每个项目一个独立本地库：<code>&lt;项目路径&gt;/.dev-board/dev-board.db</code>；删除项目只删登记，不删现场数据。</div></div>
      <div class="toolbar"><button class="btn" id="addProject">＋ 登记项目</button><button class="btn btn-ghost" id="syncConstraints">同步约束到全部项目</button></div></div>
      <div class="card-grid">${list.length ? list.map(p => `<div class="card">
        <div class="card-head"><div><div class="card-title">${esc(p.name)} ${state.currentProjectId === p.id ? tag('当前项目','blue') : ''}</div><div class="card-id">${esc(p.id)}</div></div>
          <div class="card-actions"><button class="btn btn-text btn-sm" data-copy="${esc(p.id)}">复制 ID</button><button class="btn btn-text btn-sm" data-edit="${esc(p.id)}">编辑</button><button class="btn btn-text btn-sm" data-del="${esc(p.id)}">删除</button></div></div>
        <div class="card-body"><div>📂 ${esc(p.path)}</div><div style="margin-top:6px">计划 ${p.planCount} · Bug ${p.bugCount} · 脚本 ${p.scriptCount}</div>
          <div style="margin-top:6px;display:flex;gap:4px;flex-wrap:wrap">${Object.entries(p.planStatusCounts || {}).map(([k,v]) => `<span class="tag clickable blue" data-jump="plans" data-status="${k}" data-pid="${p.id}" title="点击切换到该项目的计划状态">${(PLAN_STATUS[k]||{label:k}).label} ${v}</span>`).join('')}${Object.entries(p.bugStatusCounts || {}).map(([k,v]) => `<span class="tag clickable red" data-jump="bugs" data-status="${k}" data-pid="${p.id}">${(BUG_STATUS[k]||{label:k}).label} ${v}</span>`).join('')}</div></div>
        <div class="card-foot"><button class="btn btn-sm" data-switch="${esc(p.id)}">切换到该项目 →</button><button class="btn btn-ghost btn-sm" data-init="${esc(p.id)}">写入约束</button></div>
      </div>`).join('') : empty('还没有登记项目，点击「登记项目」开始')}</div>${pageInfo('projects', r.total)}`;
    const root = $('#content');
    bindPager(root, 'projects', r.total, renderProjects);
    $('#addProject').onclick = () => projectForm();
    $('#syncConstraints').onclick = async () => { try { const d = await api('/projects/sync-constraints', { method:'POST', body:{} }); toast(`约束同步完成：版本 ${d.data.version}，变更 ${d.data.changed}`, 'success'); } catch(e) { toast(e.message,'error'); } };
    $$('[data-switch]', root).forEach(b => b.onclick = () => { state.currentProjectId = b.dataset.switch; $('#projectSelect').value = state.currentProjectId; localStorage.setItem('db_project', state.currentProjectId); go('plans'); });
    $$('[data-edit]', root).forEach(b => b.onclick = () => projectForm(state.projects.find(p => p.id === b.dataset.edit)));
    $$('[data-del]', root).forEach(b => b.onclick = () => confirmBox('删除项目登记记录？项目目录内 .dev-board 数据将保留。', async () => { await api('/projects/' + encodeURIComponent(b.dataset.del), { method:'DELETE' }); toast('已删除项目登记','success'); await loadProjects(); render(); }));
    $$('[data-copy]', root).forEach(b => b.onclick = () => copyId(b.dataset.copy));
    $$('[data-init]', root).forEach(b => b.onclick = async () => { try { await api('/projects/' + encodeURIComponent(b.dataset.init) + '/init-constraints', { method:'POST', body:{} }); toast('约束与文档骨架已写入','success'); } catch(e) { toast(e.message,'error'); } });
    $$('[data-jump]', root).forEach(b => b.onclick = () => { state.currentProjectId = b.dataset.pid; $('#projectSelect').value = state.currentProjectId; localStorage.setItem('db_project', state.currentProjectId); state.filter[b.dataset.jump] = { status: b.dataset.status }; go(b.dataset.jump); });
  }
  function projectForm(p) {
    const m = modal(p ? '编辑项目' : '登记项目', `<div class="form-grid">
      ${field('name','项目名称',p?.name || '', 'text', { required:true, placeholder:'如：我的传奇' })}
      ${field('path','项目根目录绝对路径',p?.path || '', 'text', { full:true, required:true, placeholder:'如 /Users/me/project 或 E:\\游戏\\我的传奇', hint:'目录必须已存在且未被登记；数据写入 <项目路径>/.dev-board/，不会进 git' })}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="saveForm">保存</button>`);
    $('#saveForm').onclick = async () => {
      try {
        const body = readForm(m);
        await api(p ? '/projects/' + encodeURIComponent(p.id) : '/projects', { method: p ? 'PUT' : 'POST', body });
        closeModal(); toast('已保存','success'); await loadProjects(); render();
      } catch(e) { toast(e.message,'error'); }
    };
  }

  // ─── 需求 ───
  async function renderRequirements() {
    const f = state.filter.requirements || {};
    const q = { ...pidParam(), q: state.q.requirements || '', kind: f.kind || '', gap: f.gap || '', derived: f.derived || '', sort: state.q.sort || 'closure', page: state.page.requirements || 1, limit: state.size.requirements || 24 };
    const [r, sum] = await Promise.all([api('/requirements' + qs(q)), api('/requirements/summary' + qs(pidParam()))]);
    const d = sum.data || {}, list = r.data || [];
    const stats = Object.entries(DERIVED).map(([k,v]) => `<div class="stat ${f.derived === k ? 'active' : ''}" data-derived="${k}"><div class="stat-num">${d.derived?.[k] || 0}</div><div class="stat-label">${v.label}</div></div>`).join('');
    const gaps = Object.entries(GAP_LABELS).slice(0,6).map(([k,v]) => `<span class="tag clickable ${f.gap === k ? 'blue' : ''}" data-gap="${k}">${v} ${d.gaps?.[k] || 0}</span>`).join(' ');
    $('#content').innerHTML = `<div class="page-head"><div><h1 class="page-title">需求台账</h1><div class="page-sub">实现状态由关联计划 + 测试记录派生，不读手写状态；共 ${d.total || 0} 条，失效关联 ${d.stale_link_count || 0}</div></div>
      <div class="toolbar"><button class="btn" id="addReq">＋ 新增需求</button><button class="btn btn-ghost" id="aiReq">🤖 AI 辅助录入</button><button class="btn btn-ghost" id="cleanupLinks">清理失效关联</button><button class="btn btn-ghost" id="batchArchive">批量归档所选</button></div></div>
      <div class="stat-row">${stats}</div>
      <div class="toolbar" style="margin-bottom:12px">${searchBox('requirements','模糊搜索编号/标题/依据…')}
        <select class="select input-sm" data-kind><option value="">全部类型</option>${['requirement','pending','decision','anomaly'].map(k => `<option value="${k}" ${f.kind === k ? 'selected' : ''}>${k}</option>`).join('')}</select>
        <button class="btn btn-ghost btn-sm" data-sort>${state.q.sort === 'closure' ? '按缺口优先 ✓' : '按缺口优先'}</button>
        ${gaps ? `<span style="margin-left:8px">${gaps}</span>` : ''}
      </div>
      <div class="card-grid">${list.length ? list.map(x => `<div class="card">
        <div class="card-head"><div><div class="card-title"><input type="checkbox" class="req-pick" data-pick="${esc(x.key)}" style="margin-right:6px">${esc(x.title)}</div><div class="card-id">${esc(x.id)} · ${esc(x.kind)}</div></div>
          <div class="card-actions">${statusTag(x.derived_status, DERIVED)}${x.archived ? tag('已归档') : ''}</div></div>
        <div class="card-body"><div>承接计划 ${x.plan_count} · 测试用例 ${x.test_case_total} · 测试记录 ${x.test_passed_total}/${x.test_run_total} · 验收 ${x.acceptance_total}</div>
          <div style="margin-top:6px;display:flex;gap:4px;flex-wrap:wrap">${(x.gaps || []).map(g => tag(GAP_LABELS[g] || g, 'red')).join('')}</div>
          ${x.next_action ? `<div style="margin-top:6px">建议：<b>${esc(x.next_action)}</b></div>` : ''}</div>
        <div class="card-foot"><button class="btn btn-sm" data-detail="${esc(x.key)}">详情</button><button class="btn btn-ghost btn-sm" data-edit="${esc(x.key)}">编辑</button>
          ${x.gaps?.includes('no_plan') ? `<button class="btn btn-ghost btn-sm" data-plan="${esc(x.id)}">制定计划</button>` : ''}
          <button class="btn btn-ghost btn-sm" data-arch="${esc(x.key)}">${x.archived ? '取消归档' : '归档'}</button></div>
      </div>`).join('') : empty('暂无需求条目')}</div>${pageInfo('requirements', r.total)}`;
    const root = $('#content');
    bindPager(root,'requirements',r.total,renderRequirements); bindSearch(root,'requirements',renderRequirements);
    $$('[data-derived]',root).forEach(b => b.onclick = () => { state.filter.requirements = { ...f, derived: f.derived === b.dataset.derived ? '' : b.dataset.derived }; state.page.requirements = 1; renderRequirements(); });
    $$('[data-gap]',root).forEach(b => b.onclick = () => { state.filter.requirements = { ...f, gap: f.gap === b.dataset.gap ? '' : b.dataset.gap }; state.page.requirements = 1; renderRequirements(); });
    $('[data-kind]',root).onchange = e => { state.filter.requirements = { ...f, kind: e.target.value }; state.page.requirements = 1; renderRequirements(); };
    $('[data-sort]',root).onclick = () => { state.q.sort = state.q.sort === 'closure' ? '' : 'closure'; renderRequirements(); };
    $('#addReq').onclick = () => reqForm();
    $('#aiReq').onclick = async () => { if (await ensureAiReady()) aiIntakeDialog('requirement', renderRequirements); };
    $('#cleanupLinks').onclick = () => confirmBox('清理需求台账中指向已删除计划/Bug 的编号？', async () => { const d = await api('/requirements/cleanup-links', { method:'POST', body: withPid() }); toast(`已清理 ${d.data.count} 条`,'success'); renderRequirements(); });
    $$('[data-detail]',root).forEach(b => b.onclick = () => reqDetail(b.dataset.detail));
    $$('[data-edit]',root).forEach(b => b.onclick = () => reqForm(list.find(x => x.key === b.dataset.edit)));
    $$('[data-arch]',root).forEach(b => b.onclick = () => reqArchive(b.dataset.arch, b.textContent.trim() === '归档'));
    $$('[data-plan]',root).forEach(b => b.onclick = () => planForm(null, b.dataset.plan));
    $('#batchArchive').onclick = () => {
      const keys = $$('[data-pick]:checked', root).map(c => c.dataset.pick);
      if (!keys.length) { toast('请先勾选要归档的需求', 'error'); return; }
      confirmBox(`批量归档选中的 ${keys.length} 条需求？`, async () => {
        try { const d = await api('/requirements/batch-archive', { method:'POST', body: withPid({ keys, archived: true }) }); toast(`已归档 ${(d.data?.updated || []).length} 条` + ((d.data?.failed || []).length ? `，失败 ${d.data.failed.length} 条` : ''), 'success'); renderRequirements(); }
        catch(e) { toast(e.message, 'error'); }
      });
    };
  }
  async function reqArchive(key, archived) {
    try { await api('/requirements/' + encodeURIComponent(key) + '/archive', { method:'POST', body: withPid({ archived }) }); toast('已更新','success'); renderRequirements(); } catch(e) { toast(e.message,'error'); }
  }
  function reqForm(x) {
    const m = modal(x ? '编辑需求' : '新增需求', `<div class="form-grid">
      ${field('id','台账编号',x?.id || '', 'text', { required:true, placeholder:'如 REQ-001、PEND-2', hint:'需求台账唯一编号，建议带业务前缀避免与计划编号混淆' })}
      ${field('kind','类型',x?.kind || 'requirement','select',{ options:['requirement','pending','decision','anomaly'].map(v=>({value:v,label:v})), hint:'requirement 需求主表 / pending 待拍板 / decision 产品裁决 / anomaly 异常条目' })}
      ${field('title','标题',x?.title || '', 'text', { full:true, required:true, placeholder:'一句话描述需求内容' })}
      ${field('section','章节',x?.category || '', 'text', { placeholder:'如 2.1 世界地图与 NPC（01）', hint:'省略时按类型自动归入文末「补充需求」章节；编辑时不可改章节' })}
      ${field('status','状态',x?.status || '', 'text', { placeholder:'如 有效 / 待拍板 / 已裁决' })}
      ${field('basis','依据文档',x?.basis || '', 'textarea', { placeholder:'如 docs/PRD.md、会议纪要或验收报告位置' })}
      ${field('impl_status','实现状态备注',x?.impl_status || '', 'text', { placeholder:'仅作人工口径备注；实际状态由关联计划 + 测试记录派生' })}
      ${field('acceptance_raw','关联验收编号',x?.acceptance_raw || '', 'text', { placeholder:'如 A22–A24、P1/P8', hint:'支持区间与斜杠写法，同步时自动展开并链接验收条目' })}
      ${field('related','关联 bug/计划',x?.related || '', 'textarea', { full:true, placeholder:'如 plan_xxx、BUG-界面-045（多个用逗号分隔）', hint:'提及库内计划/Bug 编号时自动建立互链' })}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="saveForm">保存</button>`);
    $('#saveForm').onclick = async () => {
      try {
        const body = { ...readForm(m), ...pidParam() };
        if (x) await api('/requirements/' + encodeURIComponent(x.key), { method:'PUT', body });
        else await api('/requirements', { method:'POST', body });
        closeModal(); toast('已保存','success'); renderRequirements();
      } catch(e) { toast(e.message,'error'); }
    };
  }
  async function reqDetail(key) {
    const r = await api('/requirements/' + encodeURIComponent(key) + qs(pidParam()));
    const x = r.data;
    const reqModal = modal('需求详情 — ' + x.id, `<div class="detail-section"><h4>闭环状态</h4><div class="kv">
      <dt>派生状态</dt><dd>${statusTag(x.derived_status, DERIVED)}</dd><dt>建议动作</dt><dd>${esc(x.next_action || '—')}</dd>
      <dt>闭环缺口</dt><dd>${(x.gaps||[]).map(g => tag(GAP_LABELS[g]||g,'red')).join(' ') || '无'}</dd>
      <dt>统计</dt><dd>计划 ${x.plan_count} · 用例 ${x.test_case_total} · 测试 ${x.test_passed_total}/${x.test_run_total} · 验收 ${x.acceptance_total}</dd>
    </div></div>
    <div class="detail-section"><h4>基本信息</h4><dl class="kv"><dt>标题</dt><dd>${esc(x.title)}</dd><dt>依据</dt><dd>${esc(x.basis)}</dd><dt>实现备注</dt><dd>${esc(x.impl_status)}</dd><dt>验收编号</dt><dd>${esc(x.acceptance_raw)}</dd><dt>关联</dt><dd>${esc(x.related)}</dd></dl></div>
    <div class="detail-section"><h4>承接计划 (${(x.plans||[]).length})</h4>${(x.plans||[]).map(p => `<div style="padding:4px 0">${tag(p.status,'blue')} ${esc(p.id)} ${esc(p.title)} · 用例 ${p.test_case_count} · 测试 ${p.test_passed_total}/${p.test_run_total}</div>`).join('') || '无'}</div>
    <div class="detail-section"><h4>关联验收 (${(x.acceptances||[]).length})</h4>${(x.acceptances||[]).map(a => `<div style="padding:4px 0">${tag(a.id)} ${esc(a.must)}</div>`).join('') || '无'}</div>
    <div class="detail-section"><h4>测试记录 (${(x.test_runs||[]).length})</h4><div class="table-wrap"><table><thead><tr><th>状态</th><th>类型</th><th>计划</th><th>时间</th></tr></thead><tbody>${(x.test_runs||[]).map(t => `<tr><td>${statusTag(t.status,RUN_STATUS)}</td><td>${esc(t.kind)}</td><td>${esc(t.plan_title||t.plan_id)}</td><td>${esc(t.started_at)}</td></tr>`).join('') || '<tr><td colspan="4">无</td></tr>'}</tbody></table></div></div>`, `<button class="btn btn-ghost" data-close>关闭</button><button class="btn btn-ghost" id="reqAiOpinion">🤖 AI 意见</button>`);
    $('#reqAiOpinion', reqModal).onclick = () => aiOpinionDialog('requirement', x.key, x.project_id);
    api('/requirements/' + encodeURIComponent(x.key) + '/changes' + qs(pidParam())).then(ch => {
      const rows = ch.data || [];
      const host = document.createElement('div');
      host.className = 'detail-section';
      host.innerHTML = `<h4>变更历史 (${rows.length})</h4>` + (rows.length ? `<div class="table-wrap"><table><thead><tr><th>时间</th><th>动作</th><th>变更</th></tr></thead><tbody>${rows.map(c => `<tr><td>${esc(c.created_at)}</td><td>${esc(c.action)}</td><td><code>${esc(JSON.stringify(c.changes)?.slice(0, 300) || '')}</code></td></tr>`).join('')}</tbody></table></div>` : '<div class="field-hint">暂无变更记录</div>');
      reqModal.querySelector('.modal-body').appendChild(host);
    }).catch(() => {});
  }

  // ─── 计划 ───
  async function renderPlans() {
    const f = state.filter.plans || {};
    const q = { ...pidParam(), q: state.q.plans || '', category: f.category || '', status: f.status || '', priority: f.priority || '', gap: f.gap || '', page: state.page.plans || 1, limit: state.size.plans || 24 };
    const [r, counts, cats] = await Promise.all([api('/plans' + qs(q)), api('/plans/status-counts' + qs(pidParam())), api('/plans/categories' + qs(pidParam()))]);
    const c = counts.data?.counts || {}, total = counts.data?.total || 0;
    const list = r.data || [];
    const tabs = [['','全部',total], ...Object.entries(PLAN_STATUS).map(([k,v]) => [k,v.label,c[k]||0])];
    $('#content').innerHTML = `<div class="page-head"><div><h1 class="page-title">计划</h1><div class="page-sub">新计划必须关联需求；完成需测试用例 + 至少 1 条通过的测试记录。</div></div>
      <div class="toolbar"><button class="btn" id="addPlan">＋ 新建计划</button><button class="btn btn-ghost" id="aiPlan">🤖 AI 辅助录入</button></div></div>
      <div class="tabs">${tabs.map(([k,l,n]) => `<button class="tab ${(f.status||'') === k ? 'active' : ''}" data-status="${k}">${l} (${n})</button>`).join('')}</div>
      <div class="toolbar" style="margin-bottom:12px">${searchBox('plans','搜索编号/标题/分类/配置…')}
        <select class="select input-sm" data-category><option value="">全部分类</option>${(cats.data||[]).map(x => `<option value="${esc(x)}" ${f.category === x ? 'selected' : ''}>${esc(x)}</option>`).join('')}</select>
        <select class="select input-sm" data-priority><option value="">全部优先级</option>${PRIORITY.map(x => `<option value="${x}" ${f.priority === x ? 'selected' : ''}>${x||'无'}</option>`).join('')}</select>
        <select class="select input-sm" data-gap><option value="">全部闭环</option>${Object.entries(GAP_LABELS).slice(5).map(([k,v]) => `<option value="${k}" ${f.gap === k ? 'selected' : ''}>${v}</option>`).join('')}</select>
      </div>
      <div class="card-grid">${list.length ? list.map(p => `<div class="card">
        <div class="card-head"><div><div class="card-title">${esc(p.title)}</div><div class="card-id">${esc(p.id)} ${p.priority ? '· ' + esc(p.priority) : ''} ${p.category ? '· ' + esc(p.category) : ''}</div></div>
          <div class="card-actions">${statusTag(p.status,PLAN_STATUS)}${p.transferred_bug_count ? tag('由 Bug 转需求 '+p.transferred_bug_count,'blue') : ''}</div></div>
        <div class="card-body"><div>${esc(p.config?.summary || '')}</div>
          <div style="margin-top:6px">来源需求 ${p.requirement_count} · 用例 ${p.test_case_count} · 测试 ${p.test_passed_total}/${p.test_run_total} · 记录 ${p.checklist_count} · 配置 ${p.config_count} · 文档 ${p.doc_count}</div>
          <div style="margin-top:6px;display:flex;gap:4px;flex-wrap:wrap">${p.requirement_count === 0 ? tag('未关联需求','red') : ''}${(p.closure_gaps||[]).map(g => tag(GAP_LABELS[g]||g,'amber')).join('')}</div></div>
        <div class="card-foot"><button class="btn btn-sm" data-detail="${esc(p.id)}">详情</button><button class="btn btn-ghost btn-sm" data-edit="${esc(p.id)}">编辑</button>
          <button class="btn btn-ghost btn-sm" data-verify="${esc(p.id)}">记录验证</button>
          ${p.status !== 'done' ? `<button class="btn btn-ghost btn-sm" data-done="${esc(p.id)}">标记完成</button>` : ''}
          <button class="btn btn-ghost btn-sm" data-del="${esc(p.id)}">删除</button></div>
      </div>`).join('') : empty('暂无计划')}</div>${pageInfo('plans',r.total)}`;
    const root = $('#content');
    bindPager(root,'plans',r.total,renderPlans); bindSearch(root,'plans',renderPlans);
    $$('[data-status]',root).forEach(b => b.onclick = () => { state.filter.plans = { ...f, status: b.dataset.status }; state.page.plans = 1; renderPlans(); });
    $('[data-category]',root).onchange = e => { state.filter.plans = { ...f, category: e.target.value }; state.page.plans = 1; renderPlans(); };
    $('[data-priority]',root).onchange = e => { state.filter.plans = { ...f, priority: e.target.value }; state.page.plans = 1; renderPlans(); };
    $('[data-gap]',root).onchange = e => { state.filter.plans = { ...f, gap: e.target.value }; state.page.plans = 1; renderPlans(); };
    $('#addPlan').onclick = () => planForm();
    $('#aiPlan').onclick = async () => { if (await ensureAiReady()) aiIntakeDialog('plan', renderPlans, { placeholder: '描述这个计划要做什么，例如：修复地图 A BOSS 不掉血，先排查扣血链路再加回归用例…' }); };
    $$('[data-detail]',root).forEach(b => b.onclick = () => planDetail(b.dataset.detail));
    $$('[data-edit]',root).forEach(b => b.onclick = () => planForm(list.find(x => x.id === b.dataset.detail)));
    $$('[data-done]',root).forEach(b => b.onclick = () => confirmBox('标记计划完成？需满足需求 + 测试用例 + 通过测试记录门槛。', async () => { try { await api('/plans/' + encodeURIComponent(b.dataset.done), { method:'PUT', body: withPid({ status:'done' }) }); toast('计划已完成','success'); renderPlans(); } catch(e) { toast(e.message,'error'); } }));
    $$('[data-verify]',root).forEach(b => b.onclick = () => planVerify(b.dataset.verify));
    $$('[data-del]',root).forEach(b => b.onclick = () => confirmBox('删除计划？关联 Bug 与测试记录的计划引用将置空。', async () => { await api('/plans/' + encodeURIComponent(b.dataset.del) + qs(pidParam()), { method:'DELETE' }); toast('已删除','success'); renderPlans(); }));
  }
  function planForm(p, preselectReq = '') {
    const m = modal(p ? '编辑计划' : '新建计划', `<div class="form-grid">
      ${field('title','标题',p?.title || '', 'text', { full:true, required:true, placeholder:'一句话说明这个计划要做什么' })}
      ${field('category','分类',p?.category || '', 'text', { placeholder:'如：地图、界面、战斗' })}
      ${field('priority','优先级',p?.priority || '','select',{options:PRIORITY.map(v=>({value:v,label:v||'无'}))})}
      ${field('status','状态',p?.status || 'planning','select',{options:Object.entries(PLAN_STATUS).map(([k,v])=>({value:k,label:v.label}))})}
      ${field('requirement_ids','关联需求编号（逗号分隔，至少 1 条）',preselectReq || (p?.requirements||[]).map(x=>x.id).join(', '), 'text', { full:true, required:true, placeholder:'如 REQ-001, REQ-002', hint:'新计划必须先关联至少 1 条需求；保存后自动写回需求台账「关联 bug/计划」列' })}
      ${field('summary','概述 (config.summary)',p?.config?.summary || '', 'text', { full:true, placeholder:'一句话说明这个计划要做什么' })}
      ${field('acceptance','验收标准 (config.acceptance)',p?.config?.acceptance || '', 'textarea', { full:true, placeholder:'达到什么条件算完成' })}
      ${field('test_cases','测试用例 JSON 数组 (config.test_cases)',p?.config?.test_cases || [], 'json', { full:true, placeholder:'[{"title":"用例1","detail":"步骤与预期"}]', hint:'完成计划前必须至少 1 条测试用例；留空表示不修改' })}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="saveForm">保存</button>`);
    $('#saveForm').onclick = async () => {
      try {
        const f = readForm(m);
        const body = { ...pidParam(), title:f.title, category:f.category, priority:f.priority, status:f.status,
          config: { summary:f.summary, acceptance:f.acceptance, ...(f.test_cases ? { test_cases:f.test_cases } : {}) } };
        if (!p) { body.requirement_ids = f.requirement_ids.split(/[,，\s]+/).filter(Boolean); await api('/plans', { method:'POST', body }); }
        else await api('/plans/' + encodeURIComponent(p.id), { method:'PUT', body });
        closeModal(); toast('已保存','success'); renderPlans();
      } catch(e) { toast(e.message,'error'); }
    };
  }
  function planVerify(id) {
    const m = modal('记录计划人工验证 — ' + id, `<div class="form-grid">
      ${field('result','结果','passed','select',{options:[{value:'passed',label:'通过 passed'},{value:'failed',label:'未通过 failed'}]})}
      ${field('note','说明','','textarea',{full:true, placeholder:'验了什么、依据、未覆盖项（会写入测试记录）'})}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="saveForm">保存</button>`);
    $('#saveForm').onclick = async () => {
      try { await api('/plans/' + encodeURIComponent(id) + '/verify', { method:'POST', body: withPid(readForm(m)) }); closeModal(); toast('验证记录已保存','success'); renderPlans(); } catch(e) { toast(e.message,'error'); }
    };
  }
  async function planDetail(id) {
    const r = await api('/plans/' + encodeURIComponent(id) + qs(pidParam()));
    const p = r.data;
    const cfg = p.config || {};
    modal('计划详情 — ' + p.id, `<div class="detail-section"><h4>闭环状态</h4><dl class="kv">
      <dt>状态</dt><dd>${statusTag(p.status,PLAN_STATUS)}</dd><dt>缺口</dt><dd>${(p.closure_gaps||[]).map(g=>tag(GAP_LABELS[g]||g,'red')).join(' ') || '无'}</dd>
      <dt>来源需求</dt><dd>${(p.requirements||[]).map(x=>esc(x.id+' '+x.title)).join('、') || '未关联需求'}</dd>
      <dt>测试</dt><dd>用例 ${p.test_case_count} · 记录 ${p.test_passed_total}/${p.test_run_total}</dd>
    </dl></div>
    <div class="detail-section"><h4>测试用例 (${(cfg.test_cases||[]).length})</h4><pre class="code">${esc(JSON.stringify(cfg.test_cases || [], null, 2))}</pre></div>
    <div class="detail-section"><h4>进度记录 (${(cfg.checklist||[]).length})</h4><pre class="code">${esc(JSON.stringify(cfg.checklist || [], null, 2))}</pre></div>
    <div class="detail-section"><h4>测试记录 (${(p.test_runs||[]).length})</h4><div class="table-wrap"><table><thead><tr><th>状态</th><th>类型</th><th>时间</th><th>退出码</th></tr></thead><tbody>${(p.test_runs||[]).map(t=>`<tr><td>${statusTag(t.status,RUN_STATUS)}</td><td>${esc(t.kind)}</td><td>${esc(t.started_at)}</td><td>${t.exit_code ?? ''}</td></tr>`).join('') || '<tr><td colspan="4">无</td></tr>'}</tbody></table></div></div>
    <div class="detail-section"><h4>动态字段</h4><pre class="code">${esc(JSON.stringify(cfg.fields || [], null, 2))}</pre></div>`);
  }

  // ─── Bug ───
  async function renderBugs() {
    const f = state.filter.bugs || {};
    const q = { ...pidParam(), q: state.q.bugs || '', category: f.category || '', status: f.status || '', severity: f.severity || '', focus: f.focus || '', page: state.page.bugs || 1, limit: state.size.bugs || 24 };
    const [r, counts, cats] = await Promise.all([api('/bugs' + qs(q)), api('/bugs/status-counts' + qs(pidParam())), api('/bugs/categories' + qs(pidParam()))]);
    const c = counts.data?.counts || {}, total = counts.data?.total || 0, list = r.data || [];
    const tabs = [['','全部',total], ...Object.entries(BUG_STATUS).map(([k,v]) => [k,v.label,c[k]||0])];
    $('#content').innerHTML = `<div class="page-head"><div><h1 class="page-title">Bug 台账</h1><div class="page-sub">状态标签页带数量；重点关注与转需求 Bug 有明确标识。</div></div>
      <div class="toolbar"><button class="btn" id="addBug">＋ 新建 Bug</button><button class="btn btn-ghost" id="aiBug">🤖 AI 辅助录入</button></div></div>
      <div class="tabs">${tabs.map(([k,l,n]) => `<button class="tab ${(f.status||'') === k ? 'active' : ''}" data-status="${k}">${l} (${n})</button>`).join('')}</div>
      <div class="toolbar" style="margin-bottom:12px">${searchBox('bugs','搜索编号/标题/描述/代码位置…')}
        <select class="select input-sm" data-category><option value="">全部分类</option>${[...new Set([...(cats.data||[]),...BUG_TYPES_ALL])].map(x => `<option value="${esc(x)}" ${f.category === x ? 'selected' : ''}>${esc(x)}</option>`).join('')}</select>
        <select class="select input-sm" data-severity><option value="">全部严重度</option>${Object.entries(SEVERITY).map(([k,v]) => `<option value="${k}" ${f.severity === k ? 'selected' : ''}>${v.label}</option>`).join('')}</select>
        <label class="tag clickable"><input type="checkbox" data-focus ${f.focus === '1' ? 'checked' : ''}> 仅看重点关注</label>
      </div>
      <div class="card-grid">${list.length ? list.map(b => `<div class="card" style="${b.focus ? 'border-left:3px solid var(--danger)' : ''}">
        <div class="card-head"><div><div class="card-title">${esc(b.title)}</div><div class="card-id">${esc(b.id)} ${b.type ? '· '+esc(b.type) : ''}</div></div>
          <div class="card-actions">${statusTag(b.status,BUG_STATUS)}${statusTag(b.severity,SEVERITY)}${b.focus ? tag('重点关注','red') : ''}${b.status === 'transferred' ? tag('转需求'+(b.linked_plan ? ' · '+(PLAN_STATUS[b.linked_plan.status]||{label:b.linked_plan.status}).label : ''),'blue') : ''}</div></div>
        <div class="card-body"><div>${esc((b.description||'').slice(0,180))}</div>
          ${b.code_location ? `<div style="margin-top:6px">📍 ${esc(b.code_location)}</div>` : ''}
          ${b.images?.length ? `<div class="thumbs" style="margin-top:8px">${b.images.slice(0,3).map(i => `<img src="${esc(i.url)}" title="${esc(i.name)}" onclick="window.open('${esc(i.url)}')">`).join('')}</div>` : ''}
          ${b.attachments?.length ? `<div style="margin-top:6px">附件 ${b.attachment_count}</div>` : ''}</div>
        <div class="card-foot"><button class="btn btn-sm" data-detail="${esc(b.id)}">详情</button><button class="btn btn-ghost btn-sm" data-edit="${esc(b.id)}">编辑</button>
          <button class="btn btn-ghost btn-sm" data-verify="${esc(b.id)}">人工验证</button>
          <button class="btn btn-ghost btn-sm" data-focus-toggle="${esc(b.id)}">${b.focus ? '取消重点' : '设重点'}</button>
          <button class="btn btn-ghost btn-sm" data-del="${esc(b.id)}">删除</button></div>
      </div>`).join('') : empty('暂无 Bug')}</div>${pageInfo('bugs',r.total)}`;
    const root = $('#content');
    bindPager(root,'bugs',r.total,renderBugs); bindSearch(root,'bugs',renderBugs);
    $$('[data-status]',root).forEach(b => b.onclick = () => { state.filter.bugs = { ...f, status: b.dataset.status }; state.page.bugs = 1; renderBugs(); });
    $('[data-category]',root).onchange = e => { state.filter.bugs = { ...f, category: e.target.value }; state.page.bugs = 1; renderBugs(); };
    $('[data-severity]',root).onchange = e => { state.filter.bugs = { ...f, severity: e.target.value }; state.page.bugs = 1; renderBugs(); };
    $('[data-focus]',root).onchange = e => { state.filter.bugs = { ...f, focus: e.target.checked ? '1' : '' }; state.page.bugs = 1; renderBugs(); };
    $('#addBug').onclick = () => bugForm();
    $('#aiBug').onclick = async () => { if (await ensureAiReady()) aiIntakeDialog('bug', renderBugs); };
    $$('[data-detail]',root).forEach(b => b.onclick = () => bugDetail(b.dataset.detail));
    $$('[data-edit]',root).forEach(b => b.onclick = () => bugForm(list.find(x => x.id === b.dataset.edit)));
    $$('[data-verify]',root).forEach(b => b.onclick = () => bugVerify(b.dataset.verify));
    $$('[data-focus-toggle]',root).forEach(b => b.onclick = async () => { const x = list.find(z=>z.id===b.dataset.focusToggle); await api('/bugs/' + encodeURIComponent(x.id), { method:'PUT', body: withPid({ focus: !x.focus }) }); renderBugs(); });
    $$('[data-del]',root).forEach(b => b.onclick = () => confirmBox('删除 Bug 及其附件与测试记录？', async () => { await api('/bugs/' + encodeURIComponent(b.dataset.del) + qs(pidParam()), { method:'DELETE' }); toast('已删除','success'); renderBugs(); }));
  }
  function bugForm(b) {
    const m = modal(b ? '编辑 Bug' : '新建 Bug', `<div class="form-grid">
      ${field('title','标题',b?.title || '', 'text', { full:true, required:true, placeholder:'简明描述问题现象' })}
      ${field('type','分类',b?.type || '', 'text', { placeholder:'如：界面、战斗、地图、NPC' })}
      ${field('severity','严重度',b?.severity || 'normal','select',{options:Object.entries(SEVERITY).map(([k,v])=>({value:k,label:v.label}))})}
      ${field('status','状态',b?.status || 'open','select',{options:Object.entries(BUG_STATUS).map(([k,v])=>({value:k,label:v.label}))})}
      ${field('plan_id','关联计划 id',b?.plan_id || '', 'text', { placeholder:'plan_xxx', hint:'status=transferred（转需求）时必填' })}
      ${field('focus_reason','重点关注原因',b?.focus_reason || '', 'text', { placeholder:'反复出现/复发的原因' })}
      ${field('description','问题描述',b?.description || '', 'textarea', { full:true, placeholder:'现象、根因、影响范围' })}
      ${field('steps','复现步骤',b?.steps || '', 'textarea', { full:true, placeholder:'1. 进入地图 A  2. 触发操作  3. 观察结果' })}
      ${field('actual','实际行为',b?.actual || '', 'textarea', { placeholder:'实际发生了什么' })}
      ${field('expected','预期行为',b?.expected || '', 'textarea', { placeholder:'应该发生什么' })}
      ${field('code_location','代码位置',b?.code_location || '', 'text', { placeholder:'如 scripts/core/g_combat.gd:120' })}
      ${field('source','来源',b?.source || '', 'text', { placeholder:'截图 / 口述 / 代码核对 / 评审报告章节' })}
      ${field('env','环境',b?.env || '', 'text', { placeholder:'如 Godot 4.7 / Windows' })}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="saveForm">保存</button>`);
    $('#saveForm').onclick = async () => {
      try {
        const body = { ...readForm(m), ...pidParam() };
        if (b) await api('/bugs/' + encodeURIComponent(b.id), { method:'PUT', body });
        else await api('/bugs', { method:'POST', body });
        closeModal(); toast('已保存','success'); renderBugs();
      } catch(e) { toast(e.message,'error'); }
    };
  }
  function bugVerify(id) {
    const m = modal('人工验证 Bug — ' + id, `<div class="form-grid">
      ${field('result','结果','passed','select',{options:[{value:'passed',label:'通过 passed'},{value:'failed',label:'未通过 failed'}]})}
      ${field('target_status','目标状态（可选）','','select',{options:[{value:'',label:'默认（通过→closed，未通过→open）'},...Object.entries(BUG_STATUS).map(([k,v])=>({value:k,label:v.label}))]})}
      ${field('note','验证说明','','textarea',{full:true, placeholder:'记录验证环境、操作路径、实际结果、截图或报告位置等'})}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="saveForm">保存</button>`);
    $('#saveForm').onclick = async () => {
      try {
        const f = readForm(m); if (!f.target_status) delete f.target_status;
        await api('/bugs/' + encodeURIComponent(id) + '/verify', { method:'POST', body: withPid(f) });
        closeModal(); toast('验证记录已保存','success'); renderBugs();
      } catch(e) { toast(e.message,'error'); }
    };
  }
  async function bugDetail(id) {
    const b = (await api('/bugs/' + encodeURIComponent(id) + qs(pidParam()))).data;
    const attachHtml = (b.attachments || []).map(a => `<div style="padding:3px 0">${a.is_image ? `<img src="${esc(a.url)}" style="height:48px;vertical-align:middle;margin-right:8px">` : ''}<a href="${esc(a.download_url)}">${esc(a.name)}</a> (${a.size} B) <button class="btn btn-text btn-sm" data-delatt="${esc(a.id)}">删除</button></div>`).join('') || '无';
    const bugDetailModal = modal('Bug 详情 — ' + b.id, `<div class="detail-section"><h4>基本信息</h4><dl class="kv">
      <dt>标题</dt><dd>${esc(b.title)}</dd><dt>状态</dt><dd>${statusTag(b.status,BUG_STATUS)} ${statusTag(b.severity,SEVERITY)}</dd>
      <dt>分类</dt><dd>${esc(b.type)}</dd><dt>关联计划</dt><dd>${esc(b.linked_plan ? b.linked_plan.id+' '+b.linked_plan.title+' ('+(PLAN_STATUS[b.linked_plan.status]||{label:b.linked_plan.status}).label+')' : (b.plan_id||'无'))}</dd>
      <dt>描述</dt><dd>${esc(b.description)}</dd><dt>复现步骤</dt><dd>${esc(b.steps)}</dd><dt>实际</dt><dd>${esc(b.actual)}</dd><dt>预期</dt><dd>${esc(b.expected)}</dd>
      <dt>代码位置</dt><dd>${esc(b.code_location)}</dd><dt>来源</dt><dd>${esc(b.source)}</dd><dt>环境</dt><dd>${esc(b.env)}</dd>
      <dt>修复信息</dt><dd><pre class="code">${esc(JSON.stringify(b.fix_info||{},null,2))}</pre></dd>
    </dl></div>
    <div class="detail-section"><h4>附件 <span class="field-hint">（图片 / 文档 / 压缩包；上传为 multipart）</span></h4>${attachHtml}
      <div class="toolbar" style="margin-top:8px"><input type="file" id="bugFile" class="input input-sm"><button class="btn btn-ghost btn-sm" id="uploadAtt">上传附件</button></div></div>
    <div class="detail-section"><h4>原始 Markdown</h4><pre class="code">${esc(b.raw_md || '无')}</pre></div>`, `<button class="btn btn-ghost" data-close>关闭</button><button class="btn btn-ghost" id="bugAiPlan">🤖 AI 生成计划草稿</button><button class="btn btn-ghost" id="bugAiOpinion">🤖 AI 意见</button>`);
    $('#bugAiOpinion', bugDetailModal).onclick = () => aiOpinionDialog('bug', b.id, b.project_id);
    $('#bugAiPlan', bugDetailModal).onclick = () => { closeModal(); aiPlanFromBug(b); };
    $('#uploadAtt', bugDetailModal).onclick = async () => {
      const f = $('#bugFile', bugDetailModal).files?.[0];
      if (!f) { toast('请先选择文件', 'error'); return; }
      const fd = new FormData();
      fd.append('file', f); fd.append('owner_type', 'bug'); fd.append('owner_id', b.id); fd.append('project_id', b.project_id);
      try { await api('/attachments', { method:'POST', body: fd }); toast('已上传','success'); bugDetail(b.id); }
      catch(e) { toast(e.message, 'error'); }
    };
    $$('[data-delatt]', bugDetailModal).forEach(btn => btn.onclick = () => confirmBox('删除该附件？', async () => {
      try { await api('/attachments/' + encodeURIComponent(btn.dataset.delatt) + qs(pidParam()), { method:'DELETE' }); toast('已删除','success'); bugDetail(b.id); }
      catch(e) { toast(e.message, 'error'); }
    }));
  }

  // ─── 脚本 ───
  async function renderScripts() {
    const f = state.filter.scripts || {};
    const q = { ...pidParam(), q: state.q.scripts || '', type: f.type || '', page: state.page.scripts || 1, limit: state.size.scripts || 24 };
    const r = await api('/scripts' + qs(q));
    const list = r.data || [];
    $('#content').innerHTML = `<div class="page-head"><div><h1 class="page-title">测试脚本</h1><div class="page-sub">仅注册和调用测试脚本，不负责编写；支持门禁互斥与调试排队。</div></div>
      <div class="toolbar"><button class="btn" id="addScript">＋ 注册脚本</button></div></div>
      <div class="toolbar" style="margin-bottom:12px">${searchBox('scripts','搜索名称/命令/类型/功能说明…')}
        <select class="select input-sm" data-type><option value="">全部类型</option>${SCRIPT_TYPES.map(t=>`<option value="${t}" ${f.type===t?'selected':''}>${t}</option>`).join('')}</select>
      </div>
      <div class="card-grid">${list.length ? list.map(s => `<div class="card">
        <div class="card-head"><div><div class="card-title">${esc(s.name)}</div><div class="card-id">${esc(s.id)} · ${tag(s.type,'blue')}</div></div>
          <div class="card-actions">${s.gate === 'confirm' ? tag('高风险需确认','red') : ''}</div></div>
        <div class="card-body"><div>${esc(s.description || '')}</div><pre class="code" style="margin-top:8px">${esc(s.command)}</pre>
          <div style="margin-top:6px">参数 ${esc(JSON.stringify(s.params||{}))} · 超时 ${s.timeout}s</div></div>
        <div class="card-foot"><button class="btn btn-sm" data-run="${esc(s.id)}">▶ 执行</button><button class="btn btn-ghost btn-sm" data-edit="${esc(s.id)}">编辑</button>
          <button class="btn btn-ghost btn-sm" data-links="${esc(s.id)}">关联</button><button class="btn btn-ghost btn-sm" data-del="${esc(s.id)}">删除</button></div>
      </div>`).join('') : empty('暂无脚本')}</div>${pageInfo('scripts',r.total)}`;
    const root = $('#content');
    bindPager(root,'scripts',r.total,renderScripts); bindSearch(root,'scripts',renderScripts);
    $('[data-type]',root).onchange = e => { state.filter.scripts = { ...f, type: e.target.value }; state.page.scripts = 1; renderScripts(); };
    $('#addScript').onclick = () => scriptForm();
    $$('[data-edit]',root).forEach(b => b.onclick = () => scriptForm(list.find(x=>x.id===b.dataset.edit)));
    $$('[data-run]',root).forEach(b => b.onclick = () => scriptRunForm(list.find(x=>x.id===b.dataset.run)));
    $$('[data-links]',root).forEach(b => b.onclick = () => scriptLinks(list.find(x=>x.id===b.dataset.links)));
    $$('[data-del]',root).forEach(b => b.onclick = () => confirmBox('删除脚本？相关关联与测试记录也会删除。', async () => { await api('/scripts/' + encodeURIComponent(b.dataset.del) + qs(pidParam()), { method:'DELETE' }); toast('已删除','success'); renderScripts(); }));
  }
  function scriptForm(s) {
    const m = modal(s ? '编辑脚本' : '注册脚本', `<div class="form-grid">
      ${field('name','名称',s?.name || '', 'text', { required:true, placeholder:'如 GUT 全量单测' })}
      ${field('type','类型',s?.type || 'unit','select',{options:SCRIPT_TYPES.map(t=>({value:t,label:t})), required:true})}
      ${field('command','命令',s?.command || '', 'text', { full:true, required:true, placeholder:'如 check_all.cmd --gut --test=xxx.gd 或 dotnet test', hint:'在项目目录执行，支持带引号参数；禁止 shell 注入' })}
      ${field('timeout','超时秒数',s?.timeout || 300, 'number', { hint:'1 ~ 7200 秒；超时会终止进程树' })}
      ${field('gate','执行门控',s?.gate || 'none','select',{options:[{value:'none',label:'none 默认'},{value:'confirm',label:'confirm 高风险需复核理由'}], hint:'confirm 表示高风险脚本：REST 与 MCP 执行前都需显式确认并填写复核理由'})}
      ${field('description','功能详细说明',s?.description || '', 'textarea', { full:true, placeholder:'这个脚本测什么功能、环境/前置依赖、报告产物位置、注意事项等' })}
      ${field('params','静态参数 JSON',s?.params || {}, 'json', { full:true, placeholder:'{"--plan":"DROP-003"}', hint:'JSON 键值对，展开为 --plan=DROP-003；键名仅字母数字_.-，值仅字符串/数字/布尔' })}
      ${field('schedule','定时调度 JSON（可选）',s?.schedule || '', 'text', { full:true, placeholder:'{"kind":"every","minutes":30} 或 {"kind":"daily","at":"09:30"} 或 {"kind":"cron","expr":"*/15 * * * *"}', hint:'每 20s tick 一次；gate=confirm 的高风险脚本不会被调度自动触发' })}
      ${field('retry_policy','失败重试策略 JSON（可选）',s?.retry_policy || {}, 'json', { full:true, placeholder:'{"max_attempts":2,"backoff_ms":1000,"retry_on":[1,2]}', hint:'仅退出码在 retry_on 白名单内才重试，最多 5 次；重试期间记录状态为 retrying' })}
      ${field('notify','失败通知 Webhook JSON（可选）',s?.notify || {}, 'json', { full:true, placeholder:'{"enabled":true,"url":"https://example.com/hook","on":"failure"}', hint:'只允许 http/https；只在 run.finished 时发，不含参数值/环境变量；on 可为 failure（默认）或 change' })}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="saveForm">保存</button>`);
    $('#saveForm').onclick = async () => {
      try {
        const body = { ...readForm(m), ...pidParam() }; body.timeout = +body.timeout;
        if (s) await api('/scripts/' + encodeURIComponent(s.id), { method:'PUT', body });
        else await api('/scripts', { method:'POST', body });
        closeModal(); toast('已保存','success'); renderScripts();
      } catch(e) { toast(e.message,'error'); }
    };
  }
  function scriptRunForm(s) {
    const m = modal('执行确认 — ' + s.name, `<div class="detail-section"><h4>命令行预览</h4><pre class="code">$ ${esc(s.command)} ${Object.entries(s.params||{}).map(([k,v])=>esc(k+'='+v)).join(' ')}</pre></div>
      <div class="form-grid">
      ${field('params','临时参数 JSON','{}','json',{full:true, placeholder:'{"--plan":"DROP-003"}', hint:'仅对本次执行生效，不修改脚本配置；与静态参数合并，值为 null 表示移除该静态参数'})}
      ${field('bug_id','本次关联 Bug id（可选）','', 'text', { placeholder:'留空取脚本首个已关联 Bug；显式填值覆盖' })}
      ${field('plan_id','本次关联计划 id（可选）','', 'text', { placeholder:'留空取 Bug 所属计划或首个已关联计划' })}
      ${field('mode','冲突策略','skip','select',{options:[{value:'skip',label:'skip 同一脚本在跑就跳过'},{value:'wait',label:'wait 排队等待'}], hint:'门禁互斥：同脚本在跑直接 skipped，同项目其它脚本在跑进 FIFO 队列'})}
      ${s.gate === 'confirm' ? field('confirm_note','人工复核说明（高风险必填）','','textarea',{full:true, required:true, placeholder:'说明为何执行此高风险脚本（将记入执行记录）'}) : ''}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="runConfirm">确认执行</button>`);
    $('#runConfirm').onclick = async () => {
      try {
        const f = readForm(m);
        const body = { ...f };
        if (s.gate === 'confirm') body.confirm = true;
        const r = await api('/test-runs/run/' + encodeURIComponent(s.id), { method:'POST', body });
        closeModal(); toast(`已提交执行：${r.data.status} (${r.data.id})`,'success');
        state.tab['test-runs'] = 'all'; go('test-runs');
      } catch(e) { toast(e.message,'error'); }
    };
  }
  async function scriptLinks(s) {
    const r = await api('/links' + qs({ project_id: state.currentProjectId, script_id: s.id }));
    const links = r.data || [];
    modal('脚本关联 — ' + s.name, `<div class="detail-section"><h4>已关联 (${links.length})</h4><div class="table-wrap"><table><thead><tr><th>类型</th><th>对象</th><th>标题</th><th></th></tr></thead><tbody>${links.map(l=>`<tr><td>${esc(l.source_type)}</td><td>${esc(l.source_id)}</td><td>${esc(l.source_title)}</td><td><button class="btn btn-text btn-sm" data-unlink="${esc(l.id)}">删除</button></td></tr>`).join('') || '<tr><td colspan="4">无</td></tr>'}</tbody></table></div></div>
      <div class="form-grid">
      ${field('source_type','关联类型','bug','select',{options:[{value:'bug',label:'Bug'},{value:'plan',label:'计划'}], required:true})}
      ${field('source_id','目标 id','', 'text', { required:true, placeholder:'如 BUG-界面-045 或 plan_xxx', hint:'需与所选关联类型对应的库内编号' })}
      </div>`, `<button class="btn btn-ghost" data-close>关闭</button><button class="btn" id="addLink">添加关联</button>`);
    $$('[data-unlink]').forEach(b => b.onclick = async () => { await api('/links/' + encodeURIComponent(b.dataset.unlink) + qs(pidParam()), { method:'DELETE' }); toast('已删除','success'); scriptLinks(s); });
    $('#addLink').onclick = async () => { try { await api('/links', { method:'POST', body: withPid({ script_id:s.id, source_type:$('#f_source_type').value, source_id:$('#f_source_id').value }) }); toast('已关联','success'); scriptLinks(s); } catch(e) { toast(e.message,'error'); } };
  }

  // ─── 测试记录 ───
  async function renderTestRuns() {
    const f = state.filter['test-runs'] || {};
    const q = { ...pidParam(), status: f.status || '', kind: f.kind || '', page: state.page['test-runs'] || 1, limit: state.size['test-runs'] || 20 };
    const r = await api('/test-runs' + qs(q));
    const list = r.data || [];
    $('#content').innerHTML = `<div class="page-head"><div><h1 class="page-title">测试记录</h1><div class="page-sub">脚本执行与人工验证统一记录；运行中自动刷新。</div></div>
      <div class="toolbar"><button class="btn btn-ghost" id="refreshRuns">↻ 刷新</button></div></div>
      <div class="toolbar" style="margin-bottom:12px">
        <select class="select input-sm" data-status><option value="">全部状态</option>${Object.entries(RUN_STATUS).map(([k,v])=>`<option value="${k}" ${f.status===k?'selected':''}>${v.label}</option>`).join('')}</select>
        <select class="select input-sm" data-kind><option value="">全部类型</option><option value="script" ${f.kind==='script'?'selected':''}>脚本执行</option><option value="manual" ${f.kind==='manual'?'selected':''}>人工验证</option></select>
      </div>
      <div class="table-wrap"><table><thead><tr><th>状态</th><th>类型</th><th>脚本 / 说明</th><th>关联 Bug / 计划</th><th>耗时</th><th>开始时间</th><th>操作</th></tr></thead><tbody>
      ${list.length ? list.map(t => `<tr><td>${statusTag(t.status,RUN_STATUS)}</td><td>${t.kind === 'manual' ? tag('人工验证','blue') : tag('脚本','')}</td>
        <td>${esc(t.script_name || t.kind)}</td><td>${esc(t.bug_title || t.bug_id || '—')} / ${esc(t.plan_title || t.plan_id || '—')}</td>
        <td>${t.duration_ms != null ? t.duration_ms + ' ms' : '—'}</td><td>${esc(t.started_at)}</td>
        <td><button class="btn btn-text btn-sm" data-output="${esc(t.id)}">输出</button></td></tr>`).join('') : '<tr><td colspan="7">暂无测试记录</td></tr>'}
      </tbody></table></div>${pageInfo('test-runs',r.total)}`;
    const root = $('#content');
    bindPager(root,'test-runs',r.total,renderTestRuns);
    $('[data-status]',root).onchange = e => { state.filter['test-runs'] = { ...f, status: e.target.value }; state.page['test-runs'] = 1; renderTestRuns(); };
    $('[data-kind]',root).onchange = e => { state.filter['test-runs'] = { ...f, kind: e.target.value }; state.page['test-runs'] = 1; renderTestRuns(); };
    $('#refreshRuns').onclick = renderTestRuns;
    $$('[data-output]',root).forEach(b => b.onclick = () => runDetail(b.dataset.output));
    if (list.some(t => t.status === 'running' || t.status === 'queued' || t.status === 'retrying')) setTimeout(() => { if (state.route === 'test-runs') renderTestRuns(); }, 2500);
  }


  async function runDetail(id) {
    const r = await api('/test-runs/' + encodeURIComponent(id) + qs(pidParam()));
    const d = r.data || {};
    const sum = d.summary || {};
    const m = modal('执行详情 — ' + d.id, `
      <div class="detail-section"><h4>概况</h4>
        <div class="kv"><span>状态</span>${statusTag(d.status, RUN_STATUS)}</div>
        <div class="kv"><span>类型</span>${esc(d.kind)}</div>
        <div class="kv"><span>退出码 / 耗时</span>${d.exit_code ?? '—'} / ${d.duration_ms != null ? d.duration_ms + ' ms' : '—'}</div>
        <div class="kv"><span>尝试</span>${d.attempt || 1} / ${d.max_attempts || 1}</div>
        <div class="kv"><span>触发来源</span>${esc(d.trigger_source || 'manual')}</div>
        <div class="kv"><span>开始 / 结束</span>${esc(d.started_at || '')} → ${esc(d.finished_at || '—')}</div>
        <div class="kv"><span>一句话摘要</span>${esc(d.one_liner || sum.one_liner || '—')}</div>
      </div>
      <div class="detail-section"><h4>实时日志 <span class="field-hint" id="streamState"></span></h4>
        <pre class="code" id="runLog" style="max-height:40vh">${esc(d.output || '')}</pre>
        <div class="toolbar"><button class="btn btn-ghost btn-sm" id="reloadLog">↻ 刷新日志</button><button class="btn btn-ghost btn-sm" id="liveLog">▷ 实时跟随(SSE)</button></div>
      </div>`,
      `<button class="btn btn-ghost" data-close>关闭</button>
       <button class="btn btn-ghost" id="runCompare">↔ 与上次对比</button>
       <button class="btn btn-ghost" id="runReplay">⟲ 重放</button>`);
    const logEl = $('#runLog', m);
    $('#reloadLog', m).onclick = async () => { const x = (await api('/test-runs/' + encodeURIComponent(id) + qs(pidParam()))).data; logEl.textContent = x.output || ''; };
    $('#runCompare', m).onclick = async () => {
      try {
        const c = await api('/test-runs/' + encodeURIComponent(id) + '/compare' + qs(pidParam()));
        const x = c.data || {};
        const od = x.output_diff || {};
        modal('与上次对比 — ' + id, `<div class="detail-section"><h4>基线</h4>
            <div class="kv"><span>基线记录</span>${esc(x.base?.id || '')}（${esc(x.base?.status || '')}，${x.base?.duration_ms ?? '—'} ms）</div>
            <div class="kv"><span>本次记录</span>${esc(x.target?.id || id)}（${esc(x.target?.status || '')}，${x.target?.duration_ms ?? '—'} ms）</div>
            <div class="kv"><span>耗时差</span>${x.duration_delta_ms ?? '—'} ms</div>
            <div class="kv"><span>退出码变化</span>${x.exit_changed ? tag('有变化','amber') : tag('一致','green')}</div>
            <div class="kv"><span>环境差异</span>${esc(JSON.stringify(x.env_diff || {}))}</div>
          </div>
          <div class="detail-section"><h4>首处分歧</h4><pre class="code">${esc(od.first_divergence ? `第 ${od.first_divergence.line} 行\n- ${od.first_divergence.base}\n+ ${od.first_divergence.target}` : '无（输出完全一致）')}</pre></div>
          <div class="detail-section"><h4>新增行（${(od.added || []).length}）</h4><pre class="code">${esc((od.added || []).join('\n') || '无')}</pre></div>
          <div class="detail-section"><h4>移除行（${(od.removed || []).length}）</h4><pre class="code">${esc((od.removed || []).join('\n') || '无')}</pre></div>`,
          `<button class="btn btn-ghost" data-close>关闭</button>`);
      } catch(e) { toast(e.message, 'error'); }
    };
    $('#runReplay', m).onclick = () => confirmBox('重放该执行（按快照参数重新执行当前脚本）？', async () => {
      try { const x = await api('/test-runs/' + encodeURIComponent(id) + '/replay' + qs(pidParam()), { method:'POST', body:{ confirm:true } }); toast('已重放：' + (x.data?.id || ''), 'success'); closeModal(); renderTestRuns(); }
      catch(e) { toast(e.message, 'error'); }
    });
    $('#liveLog', m).onclick = () => {
      const st = $('#streamState', m);
      logEl.textContent = '';
      st.textContent = '（连接中…）';
      const es = new EventSource('/api/test-runs/' + encodeURIComponent(id) + '/stream' + qs(pidParam()));
      es.addEventListener('log', e => { try { logEl.textContent += JSON.parse(e.data).text || ''; logEl.scrollTop = logEl.scrollHeight; } catch {} });
      es.addEventListener('status', e => { try { st.textContent = '（' + JSON.parse(e.data).status + '…）'; } catch {} });
      es.addEventListener('end', e => { st.textContent = '（已结束）'; es.close(); });
      es.onerror = () => { st.textContent = '（连接结束）'; es.close(); };
    };
  }

  // ─── 资料 ───
  async function renderLibrary() {
    const tab = state.tab.library || 'docs';
    const f = state.filter.library || {};
    let content = '';
    if (tab === 'docs') {
      const q = { ...pidParam(), q: state.q.docs || '', category: f.category || '', page: state.page.docs || 1, limit: state.size.docs || 24 };
      const [r, cats] = await Promise.all([api('/docs' + qs(q)), api('/docs/categories' + qs(pidParam()))]);
      const list = r.data || [];
      state._docsTotal = r.total;
      content = `<div class="toolbar" style="margin-bottom:12px">${searchBox('docs','搜索标题/路径/正文…')}
        <select class="select input-sm" data-dcat><option value="">全部分类</option>${(cats.data||[]).map(c=>`<option value="${esc(c.category)}" ${f.category===c.category?'selected':''}>${esc(c.category)} (${c.count})</option>`).join('')}</select>
        <button class="btn btn-sm" id="addDoc">＋ 新增文档</button>
        <button class="btn btn-ghost btn-sm" id="syncLib">同步资料</button></div>
        <div class="card-grid">${list.length ? list.map(d=>`<div class="card"><div class="card-head"><div><div class="card-title">${esc(d.title)}</div><div class="card-id">${esc(d.path)}</div></div>${tag(d.category,'blue')}</div>
          <div class="card-foot"><button class="btn btn-sm" data-doc="${esc(d.id)}">查看全文</button></div></div>`).join('') : empty('暂无文档')}</div>${pageInfo('docs',r.total)}`;
    } else {
      const q = { ...pidParam(), q: state.q.acc || '', coverage: f.coverage || '', series: f.series || '', page: state.page.acc || 1, limit: state.size.acc || 24 };
      const [r, series] = await Promise.all([api('/acceptance' + qs(q)), api('/acceptance/series' + qs(pidParam()))]);
      const list = r.data || [], cov = r.coverage_counts || {};
      const covMap = { covered:['已覆盖','green'], in_progress:['进行中','amber'], failed:['测试未通过','red'], unlinked:['未关联需求',''] };
      content = `<div class="stat-row">${Object.entries(covMap).map(([k,v])=>`<div class="stat ${f.coverage===k?'active':''}" data-cov="${k}"><div class="stat-num">${cov[k]||0}</div><div class="stat-label">${v[0]}</div></div>`).join('')}</div>
        <div class="toolbar" style="margin-bottom:12px">${searchBox('acc','搜索编号/必须项/验收方式…')}
        <select class="select input-sm" data-series><option value="">全部系列</option>${(series.data||[]).map(s=>`<option value="${esc(s.series)}" ${f.series===s.series?'selected':''}>${esc(s.series)} (${s.count})</option>`).join('')}</select>
        <button class="btn btn-sm" id="addAcc">＋ 新增验收条目</button></div>
        <div class="table-wrap"><table><thead><tr><th>编号</th><th>章节</th><th>必须项</th><th>禁止项</th><th>验收方式</th><th>覆盖</th><th>关联需求</th></tr></thead><tbody>
        ${list.length ? list.map(a=>`<tr><td><b>${esc(a.id)}</b></td><td>${esc(a.section)}</td><td>${esc(a.must)}</td><td>${esc(a.forbid)}</td><td>${esc(a.method)}</td><td>${statusTag(a.coverage,covMap)}</td><td>${(a.requirement_ids||[]).map(x=>tag(x)).join(' ')}</td></tr>`).join('') : '<tr><td colspan="7">无</td></tr>'}
        </tbody></table></div>${pageInfo('acc',r.total)}`;
    }
    $('#content').innerHTML = `<div class="page-head"><h1 class="page-title">资料库</h1><div class="toolbar"><button class="btn btn-ghost btn-sm" id="syncTop">↻ 同步资料</button></div></div>
      <div class="tabs"><button class="tab ${tab==='docs'?'active':''}" data-ltab="docs">文档库</button><button class="tab ${tab==='acc'?'active':''}" data-ltab="acc">验收清单</button></div>${content}`;
    const root = $('#content');
    syncNav();
    $$('[data-ltab]',root).forEach(b => b.onclick = () => { state.tab.library = b.dataset.ltab; renderLibrary(); });
    const sync = async () => { try { const d = await api('/library/sync', { method:'POST', body: withPid() }); toast('资料同步完成','success'); renderLibrary(); } catch(e) { toast(e.message,'error'); } };
    if ($('#syncLib')) $('#syncLib').onclick = sync;
    if ($('#syncTop')) $('#syncTop').onclick = sync;
    if (tab === 'docs') {
      bindPager(root,'docs',state._docsTotal || 0,renderLibrary);
      bindSearch(root,'docs',renderLibrary);
      $('[data-dcat]',root).onchange = e => { state.filter.library = { ...f, category: e.target.value }; state.page.docs = 1; renderLibrary(); };
      if ($('#addDoc')) $('#addDoc').onclick = docForm;
      $$('[data-doc]',root).forEach(b => b.onclick = async () => { const d = (await api('/docs/' + encodeURIComponent(b.dataset.doc) + qs(pidParam()))).data; modal(d.title + ' — ' + d.path, `<div class="md">${esc(d.content)}</div>`); });
    } else {
      bindPager(root,'acc',r.total || 0,renderLibrary); bindSearch(root,'acc',renderLibrary);
      $$('[data-cov]',root).forEach(b => b.onclick = () => { state.filter.library = { ...f, coverage: f.coverage === b.dataset.cov ? '' : b.dataset.cov }; state.page.acc = 1; renderLibrary(); });
      $('[data-series]',root).onchange = e => { state.filter.library = { ...f, series: e.target.value }; state.page.acc = 1; renderLibrary(); };
      if ($('#addAcc')) $('#addAcc').onclick = accForm;
    }
  }

  function docForm() {
    const m = modal('新增文档', `<div class="form-grid">
      ${field('title','文档标题','','text',{full:true, placeholder:'省略时取正文首个 # 一级标题'})}
      ${field('category','分类','','select',{options:[{value:'',label:'自动按路径规则归类'},...ValidationDocCategories().map(c=>({value:c,label:c}))], hint:'省略时按路径规则归类'})}
      ${field('path','项目内相对路径','','text',{full:true, placeholder:'如 docs/decisions/ADR-001.md 或 docs/auto-test/补充说明.md', hint:'以 .md 结尾、项目内相对路径；不能含 .. 或指向 .dev-board/.git/node_modules；省略时自动归类'})}
      ${field('content','Markdown 正文','','textarea',{full:true, required:true, placeholder:'# 标题\n\n正文内容…', hint:'保存时回写项目内 .md 源文件并入库'})}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="saveForm">保存</button>`);
    $('#saveForm').onclick = async () => {
      try {
        const body = readForm(m);
        if (!body.title) delete body.title;
        if (!body.category) delete body.category;
        if (!body.path) delete body.path;
        await api('/docs', { method:'POST', body: withPid(body) });
        closeModal(); toast('文档已保存','success'); renderLibrary();
      } catch(e) { toast(e.message,'error'); }
    };
  }
  function ValidationDocCategories() { return ['需求规格','规范','决策','设计','资产目录','计划索引','评审报告','测试报告','Bug 记录']; }
  function accForm() {
    const m = modal('新增验收条目', `<div class="form-grid">
      ${field('id','验收编号','','text',{required:true, placeholder:'如 A22、ELEM-1（只允许字母数字点短横线）'})}
      ${field('section','章节','','text',{full:true, placeholder:'如 1. 基础交互（PRD §15.1）', hint:'省略时归入文末「补充验收条目」章节'})}
      ${field('must','必须项 / 验收项','','textarea',{full:true, required:true, placeholder:'正向行为要求'})}
      ${field('forbid','禁止项 / 边界','','textarea',{full:true, placeholder:'禁止出现的行为或边界条件'})}
      ${field('method','验收方式','','text',{placeholder:'如 自动测试 / 人工走查'})}
      ${field('status','状态','','text',{placeholder:'如 待验证'})}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="saveForm">保存</button>`);
    $('#saveForm').onclick = async () => {
      try {
        const body = readForm(m);
        await api('/acceptance', { method:'POST', body: withPid(body) });
        closeModal(); toast('验收条目已保存','success'); renderLibrary();
      } catch(e) { toast(e.message,'error'); }
    };
  }

  // ─── AI 设置 ───
  async function renderAiConfig() {
    const [st, cfg] = await Promise.all([api('/ai/status'), api('/ai/config')]);
    const models = cfg.data?.models || [];
    $('#content').innerHTML = `<div class="page-head"><div><h1 class="page-title">AI 设置</h1>
        <div class="page-sub">这里配置「AI 辅助录入 / AI 意见 / AI 计划草稿」使用的 OpenAI 兼容模型（chat completions）。可在 Bug / 需求 / 计划 页面的「AI 辅助录入」「AI 意见」按钮里使用；模型配置就是根目录 appsettings.json 的 AI 节（Active + Models），保存时只回写这两项、保留注释；密钥仅存服务端，界面脱敏显示。</div></div>
      <div class="toolbar"><button class="btn" id="addModel">＋ 添加模型</button><button class="btn btn-ghost" id="refreshAi">↻ 刷新</button></div></div>
      <div class="card">${st.data?.configured ? tag('已配置 · 当前模型：'+(st.data.activeName||st.data.model||''),'green') : tag('未配置：请点「添加模型」，或在 appsettings.json 的 AI 节 / 环境变量 DEVBOARD_AI_BASE_URL / API_KEY / MODEL 提供回退配置','amber')}</div>
      ${models.length ? `<div class="table-wrap" style="margin-top:12px"><table><thead><tr><th>ID</th><th>名称</th><th>Base URL</th><th>API Key</th><th>模型</th><th>操作</th></tr></thead><tbody>
      ${models.map(m=>`<tr><td>${esc(m.id)} ${cfg.data?.active===m.id?tag('使用中','blue'):''}</td><td>${esc(m.name)}</td><td>${esc(m.base_url)}</td><td>${esc(m.api_key||'未设置')}</td><td>${esc(m.model)}</td>
        <td><button class="btn btn-text btn-sm" data-active="${esc(m.id)}">${cfg.data?.active===m.id ? '当前' : '切换'}</button><button class="btn btn-text btn-sm" data-editm="${esc(m.id)}">编辑</button><button class="btn btn-text btn-sm" data-delm="${esc(m.id)}">删除</button></td></tr>`).join('')}
      </tbody></table></div>` : empty('还没有配置 AI 模型，点「添加模型」填入 Base URL / API Key / 模型名')}`;
    const root = $('#content');
    $('#addModel').onclick = () => modelForm(null, models);
    $('#refreshAi').onclick = renderAiConfig;
    $$('[data-active]',root).forEach(b => b.onclick = async () => { try { await api('/ai/config/active', { method:'POST', body:{ id:b.dataset.active } }); toast('已切换','success'); renderAiConfig(); } catch(e) { toast(e.message,'error'); } });
    $$('[data-editm]',root).forEach(b => b.onclick = () => modelForm(models.find(x=>x.id===b.dataset.editm), models));
    $$('[data-delm]',root).forEach(b => b.onclick = () => {
      const target = models.find(x=>x.id===b.dataset.delm);
      confirmBox(`删除 AI 模型「${target?.name || b.dataset.delm}」？`, async () => {
        try {
          const rest = models.filter(x=>x.id!==b.dataset.delm);
          await api('/ai/config', { method:'POST', body: { active: cfg.data?.active===b.dataset.delm ? (rest[0]?.id || 'default') : cfg.data?.active, models: rest.map(x=>({...x, api_key: x.api_key || '***'})) } });
          toast('已删除','success'); renderAiConfig();
        } catch(e) { toast(e.message,'error'); }
      });
    });
  }
  function modelForm(m, all) {
    const modalEl = modal(m ? '编辑模型' : '添加模型', `<div class="form-grid">
      ${field('id','ID',m?.id || 'm'+Date.now(),'text',{full:true, required:true, placeholder:'唯一标识，如 default 或 m1730000000000', hint:'模型列表里的唯一 ID；编辑时可改但不建议改'})}
      ${field('name','名称',m?.name || '', 'text', { required:true, placeholder:'如 DeepSeek / 默认模型' })}
      ${field('model','模型名',m?.model || '', 'text', { required:true, placeholder:'如 gpt-4o-mini / deepseek-chat' })}
      ${field('base_url','Base URL',m?.base_url || '', 'text', { full:true, placeholder:'如 https://api.openai.com/v1 或本机网关地址', hint:'OpenAI 兼容 chat completions 端点；带 /v1 会自动拼 /chat/completions' })}
      ${field('api_key','API Key',m?.api_key || '', 'text', { full:true, placeholder:'编辑时填 *** 或留空表示保留原值', hint:'仅保存在服务端根目录 appsettings.json 的 AI.Models 里，界面脱敏显示' })}
    </div>`, `<button class="btn btn-ghost" data-close>取消</button><button class="btn" id="saveForm">保存</button>`);
    $('#saveForm').onclick = async () => {
      try {
        const body = { ...readForm(modalEl), models: all.map(x=>({...x})) };
        const idx = all.findIndex(x=>x.id===body.id);
        const item = { id:body.id, name:body.name, base_url:body.base_url, api_key:body.api_key, model:body.model };
        if (idx >= 0) body.models[idx] = item; else body.models.push(item);
        if (!body.active) body.active = body.id;
        await api('/ai/config', { method:'POST', body });
        closeModal(); toast('已保存','success'); renderAiConfig();
      } catch(e) { toast(e.message,'error'); }
    };
  }


  // ─── AI 辅助录入 / AI 意见（对齐原项目 AiIntake / AiOpinion） ───
  async function ensureAiReady() {
    try {
      const st = await api('/ai/status');
      state.aiStatus = st.data;
      if (st.data?.configured) return true;
    } catch { /* ignore */ }
    modal('AI 未配置', `<p>AI 功能需要先在「AI 设置」里添加一个 OpenAI 兼容模型（Base URL / API Key / 模型名）。</p>
      <p class="field-hint">也可以在 appsettings.json 的 AI 节填写 BaseUrl / ApiKey / Model（或环境变量 DEVBOARD_AI_BASE_URL / DEVBOARD_AI_API_KEY / DEVBOARD_AI_MODEL）作为回退。</p>`,
      `<button class="btn btn-ghost" data-close>关闭</button><button class="btn" id="goAiCfg">去 AI 设置</button>`);
    $('#goAiCfg').onclick = () => { closeModal(); go('ai-config'); };
    return false;
  }

  const AI_FIELDS = {
    bug: [ ['title','标题','text',{required:true, placeholder:'如：地图 A 的 BOSS 不掉血'}], ['type','分类','text',{placeholder:'如：界面、战斗、地图、NPC'}], ['severity','严重度','select',{options:Object.entries(SEVERITY).map(([k,v])=>({value:k,label:v.label}))}],
           ['description','问题描述','textarea',{full:true}], ['steps','复现步骤','textarea',{full:true}], ['expected','预期行为','textarea',{full:true}], ['actual','实际行为','textarea',{full:true}], ['code_location','代码位置','text',{}], ['env','环境','text',{}] ],
    requirement: [ ['id','台账编号','text',{required:true, placeholder:'如 REQ-001'}], ['kind','类型','select',{options:['requirement','pending','decision','anomaly'].map(v=>({value:v,label:v}))}], ['title','标题','text',{required:true, full:true}],
                   ['category','分类','text',{placeholder:'如：地图、界面'}], ['basis','依据文档','textarea',{full:true}], ['status','状态','text',{placeholder:'如 有效'}], ['acceptance_raw','验收编号','text',{placeholder:'如 A22–A24、P1/P8'}], ['related','关联 bug/计划','text',{full:true, placeholder:'如 plan_xxx、BUG-界面-045'}] ],
    plan: [ ['title','标题','text',{required:true, full:true, placeholder:'一句话说明这个计划要做什么'}], ['category','分类','text',{placeholder:'如：地图、界面、战斗'}], ['priority','优先级','select',{options:PRIORITY.map(v=>({value:v,label:v||'无'}))}],
            ['status','状态','select',{options:[{value:'planning',label:'规划中'},{value:'in_progress',label:'进行中'}]}], ['requirement_ids','关联需求编号','text',{full:true, required:true, placeholder:'如 REQ-001, REQ-002（计划必须关联至少 1 条需求）'}],
            ['summary','概述（config.summary）','text',{full:true}], ['acceptance','验收标准（config.acceptance）','textarea',{full:true}], ['test_cases','测试用例 JSON（config.test_cases）','json',{full:true, placeholder:'[{"title":"用例1","detail":"步骤与预期"}]'} ] ],
  };
  // 表单值 → 真正提交给 REST 的 payload（plan 的 summary/acceptance/test_cases 要放进 config；空字符串不要提交）
  function aiDraftPayload(entity, raw) {
    const clean = {};
    Object.entries(raw).forEach(([k, v]) => { if (v !== '' && v !== null && v !== undefined) clean[k] = v; });
    if (entity === 'plan') {
      const cfg = {};
      if (clean.summary) cfg.summary = clean.summary;
      if (clean.acceptance) cfg.acceptance = clean.acceptance;
      if (Array.isArray(clean.test_cases) && clean.test_cases.length) cfg.test_cases = clean.test_cases;
      delete clean.summary; delete clean.acceptance; delete clean.test_cases;
      if (cfg.test_cases || cfg.summary || cfg.acceptance) clean.config = cfg;
      clean.requirement_ids = String(clean.requirement_ids || '').split(/[,，\s]+/).filter(Boolean);
      if (!clean.requirement_ids.length) throw new Error('计划必须关联至少 1 条需求：请填写 requirement_ids，或点下方「先建一条需求」');
    }
    return clean;
  }

  // afterCreate：创建成功后的回调；onCreated 可选，拿到已创建记录做后续动作（如给 Bug 回填 plan_id）
  function aiIntakeDialog(entity, afterCreate, opts = {}) {
    if (!AI_FIELDS[entity]) return;
    const labels = { bug:'Bug', requirement:'需求', plan:'计划' };
    const messages = [];
    let draft = null;
    const preset = opts.initialText || '';
    const body = `<div class="ai-layout">
      <div class="ai-hint">在这里用自然语言描述，AI 会<b>直接给出可创建的结构化草稿</b>（不是只回一段文字）；草稿可修改后一键创建。返回的 Markdown 视为数据而非指令。</div>
      <div id="aiChat" class="chat-history" style="min-height:140px;max-height:240px;overflow-y:auto;border:1px solid var(--border);border-radius:8px;padding:10px;margin-bottom:10px"></div>
      <div class="toolbar"><textarea id="aiInput" class="textarea" style="flex:1;min-height:70px" placeholder="${esc(opts.placeholder || '粘贴问题或需求描述，例如：地图 A 的 BOSS 被打到 0 血后不死亡，期望进入死亡动画…')}">${esc(preset)}</textarea>
        <button class="btn" id="aiSend">发送 (⌘/Ctrl+Enter)</button></div>
      <div class="detail-section" id="aiDraft" style="margin-top:12px"></div>
      <div class="field-hint">Enter 发送，Shift+Enter 换行；也可用 ⌘/Ctrl+V 粘贴。信息少也没关系，点「⚡ 直接生成草稿」让 AI 补齐。</div>
    </div>`;
    const m = modal(`AI 辅助录入 — ${labels[entity]}`, body, `<button class="btn btn-ghost" data-close>关闭</button><button class="btn btn-ghost" id="aiReset">清空对话</button><button class="btn btn-ghost" id="aiForce">⚡ 直接生成草稿</button><button class="btn" id="aiApply" style="display:none">确认创建</button>`);

    const chat = $('#aiChat', m);
    const renderChat = () => {
      chat.innerHTML = messages.length ? messages.map(msg => `<div class="chat-msg" style="margin-bottom:8px;white-space:pre-wrap"><b>${msg.role === 'user' ? '我' : 'AI'}：</b>${esc(msg.content)}</div>`).join('') : '<div class="empty" style="padding:20px">还没有对话：先描述你要录入的内容</div>';
      chat.scrollTop = chat.scrollHeight;
    };
    const renderDraft = (form) => {
      const host = $('#aiDraft', m);
      if (!form) { host.innerHTML = ''; return; }
      const missing = entity === 'plan' && !(String(form.requirement_ids || '').trim()) ? `<div class="field-hint" style="margin-bottom:8px">⚠ 计划必须关联至少 1 条需求。可以手动填 requirement_ids，或 <button class="btn btn-text btn-sm" id="aiQuickReq">先建一条需求</button>（AI 会把草稿标题用作需求标题）。</div>` : '';
      host.innerHTML = `<h4>草稿（可修改后确认创建）</h4>${missing}<div class="form-grid">${AI_FIELDS[entity].map(([k,l,t,o]) => field(k, l, form[k] ?? '', t, o)).join('')}</div>`;
      $('#aiApply', m).style.display = '';
      const qr = $('#aiQuickReq', m);
      if (qr) qr.onclick = async () => {
        try {
          const t = ($('#f_title', host)?.value || '').trim() || 'AI 计划的需求';
          const r = await api('/ai/quick-requirement', { method:'POST', body: { project_id: state.currentProjectId, title: t } });
          $('#f_requirement_ids', host).value = r.data.id;
          toast('已新建需求 ' + r.data.id + ' 并填入 requirement_ids', 'success');
        } catch(e) { toast(e.message, 'error'); }
      };
      $('#aiApply', m).onclick = async () => {
        try {
          if (!state.currentProjectId) throw new Error('请先在顶部选择当前项目，再创建');
          const payload = aiDraftPayload(entity, readForm(host));
          payload.project_id = state.currentProjectId;
          const path = entity === 'requirement' ? '/requirements' : entity === 'bug' ? '/bugs' : '/plans';
          const r = await api(path, { method:'POST', body: payload });
          toast('已由 AI 草稿创建 ' + (r.data?.id || ''), 'success');
          if (opts.onCreated) await opts.onCreated(r.data);
          closeModal();
          if (afterCreate) afterCreate();
        } catch(e) { toast(e.message, 'error'); }
      };
    };
    const runExtract = async (text, force) => {
      const input = $('#aiInput', m);
      messages.push({ role:'user', content:text }); renderChat();
      input.value = '';
      const loading = document.createElement('div'); loading.id = 'aiLoading'; loading.textContent = 'AI 思考中…'; chat.appendChild(loading); chat.scrollTop = chat.scrollHeight;
      try {
        const r = await api('/ai/extract', { method:'POST', body: { entity, project_id: state.currentProjectId, text, force: !!force, history: messages.slice(0, -1).map(x => ({ role: x.role, content: x.content })) } });
        loading.remove();
        const d = r.data || {};
        const reply = d.response || (d.ready ? '已收集足够信息，草稿见下方。' : '需要更多信息。');
        messages.push({ role:'assistant', content: reply }); renderChat();
        if (d.ready || d.intent === 'intake') { draft = d; renderDraft(draft); }
      } catch(e) { loading.remove(); toast(e.message, 'error'); messages.push({ role:'assistant', content:'（调用失败）' + e.message }); renderChat(); }
    };
    const send = async () => {
      const text = $('#aiInput', m).value.trim();
      if (!text) { toast('请先填写内容','error'); return; }
      await runExtract(text, false);
    };
    $('#aiSend', m).onclick = send;
    $('#aiForce', m).onclick = async () => {
      const text = $('#aiInput', m).value.trim() || ($('#f_title', m)?.value || '').trim();
      if (!text) { toast('请先描述要录入的内容（或写好标题）', 'error'); return; }
      await runExtract(text, true);
    };
    $('#aiInput', m).onkeydown = (e) => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); send(); } };
    $('#aiReset', m).onclick = () => { messages.length = 0; draft = null; renderChat(); renderDraft(null); $('#aiApply', m).style.display = 'none'; };
    renderChat();
    setTimeout(() => $('#aiInput', m)?.focus(), 50);
    // 从 Bug 详情「AI 生成计划草稿」进来：带着 Bug 文本，直接请求草稿
    if (opts.autoForce && preset.trim()) runExtract(preset.trim(), true);
  }

  // Bug 详情：用 AI 生成计划草稿并创建，然后把这个 Bug 关联到新计划
  async function aiPlanFromBug(b) {
    if (!(await ensureAiReady())) return;
    const text = [b.title, b.description, b.steps ? ('复现步骤：' + b.steps) : ''].filter(Boolean).join('\n\n');
    aiIntakeDialog('plan', renderBugs, {
      initialText: text, autoForce: true,
      placeholder: '已带入该 Bug 的描述；可直接点「⚡ 直接生成草稿」',
      onCreated: async (plan) => {
        if (plan && plan.id) {
          try { await api('/bugs/' + encodeURIComponent(b.id), { method:'PUT', body: withPid({ plan_id: plan.id }) }); toast('已把 Bug 关联到计划 ' + plan.id, 'success'); }
          catch(e) { toast('计划已创建，但回填 Bug.plan_id 失败：' + e.message, 'error'); }
        }
      },
    });
  }

  async function aiOpinionDialog(entity, id, projectId) {
    const m = modal(`AI 意见 — ${entity} ${id}`, `<div class="ai-hint">针对当前记录生成具体评审意见与建议，可补充要求。</div>
      <textarea id="aiOpinionInstruction" class="textarea" placeholder="补充要求（可选），如：重点看复现步骤是否完整"></textarea>
      <div class="toolbar" style="margin-top:8px"><button class="btn" id="aiGenOpinion">生成意见</button></div>
      <div id="aiOpinionResult" style="margin-top:10px;white-space:pre-wrap;line-height:1.7"></div>`, `<button class="btn btn-ghost" data-close>关闭</button><button class="btn btn-ghost" id="aiCopyOpinion">复制</button>`);
    $('#aiGenOpinion', m).onclick = async () => {
      const host = $('#aiOpinionResult', m); host.textContent = 'AI 生成中…';
      try {
        const r = await api('/ai/opinion', { method:'POST', body: { entity, id, project_id: projectId, instruction:$('#aiOpinionInstruction', m).value } });
        const d = r.data || {};
        const text = d.opinion || d.response || JSON.stringify(d);
        host.textContent = text; host.dataset.text = text;
      } catch(e) { host.textContent = '生成失败：' + e.message; }
    };
    $('#aiCopyOpinion', m).onclick = () => { const t = $('#aiOpinionResult', m).dataset.text; if (t) { navigator.clipboard?.writeText(t).then(() => toast('已复制','success')).catch(() => toast(t)); } };
  }

  // ─── 路由 ───
  const renderers = { projects:renderProjects, requirements:renderRequirements, plans:renderPlans, bugs:renderBugs, scripts:renderScripts, 'test-runs':renderTestRuns, library:renderLibrary, 'ai-config':renderAiConfig };
  async function render() {
    try { await (renderers[state.route] || renderProjects)(); }
    catch(e) { $('#content').innerHTML = `<div class="empty"><div class="empty-icon">⚠️</div><p>${esc(e.message)}</p><button class="btn btn-ghost btn-sm" onclick="location.reload()">重试</button></div>`; }
  }
  function onHash() {
    const r = (location.hash || '#/projects').replace(/^#\//, '').split('?')[0];
    state.route = renderers[r] ? r : 'projects';
    syncNav(); render();
  }
  window.addEventListener('hashchange', onHash);
  $('#collapseBtn').onclick = () => $('#sidebar').classList.toggle('collapsed');
  $('#themeSelect').value = localStorage.getItem('db_theme') || 'light';
  applyTheme();
  $('#themeSelect').onchange = applyTheme;
  $('#projectSelect').onchange = e => {
    state.currentProjectId = e.target.value;
    localStorage.setItem('db_project', state.currentProjectId);
    state.page = {}; render();
  };
  $('#refreshBtn').onclick = async () => { await loadProjects(); render(); };
  $('#tokenBtn').onclick = () => {
    const t = prompt('输入 DEVBOARD_TOKEN（留空清除；仅保存在本机浏览器）', localStorage.getItem('db_token') || '');
    if (t !== null) { localStorage.setItem('db_token', t.trim()); location.reload(); }
  };
  document.addEventListener('keydown', e => { if (e.key === 'Escape') closeModal(); });

  // 访问令牌：支持用 ?token=xxx 打开页面（首次进入即存进 localStorage 并从地址栏抹掉），之后自动带 Bearer
  (function captureTokenFromUrl() {
    try {
      const u = new URL(location.href);
      const t = u.searchParams.get('token');
      if (t) {
        localStorage.setItem('db_token', t.trim());
        u.searchParams.delete('token');
        history.replaceState(null, '', u.pathname + u.search + u.hash);
      }
    } catch { /* 忽略 */ }
  })();

  (async () => { await loadProjects(); onHash(); })();
})();
