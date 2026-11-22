/* FSync Web UI 原型 —— 无框架、无构建。真实实现中这些数据来自 /api/v1/* */
const MOCK = {
  summary: { pending: 3, conflicts: 1, failed: 2, quarantined: 0, down: 12.4, up: 3.1, peers: 2 },
  folders: [
    { id: 'docs',  name: 'docs',  mode: 'peer',    state: '同步中',   s: 'sync', files: 1284, pct: 78,  fail: 0, pending: 2, last: '刚刚' },
    { id: 'work',  name: 'work',  mode: 'primary', state: '空闲',     s: 'idle', files: 8912, pct: 100, fail: 2, pending: 1, last: '2 分钟前' },
    { id: 'dist',  name: 'dist',  mode: 'mirror',  state: '只读镜像', s: 'mute', files: 512,  pct: 100, fail: 0, pending: 0, last: '18 分钟前' }
  ],
  failures: {
    work: [
      { path: '预算/2027-Q1 汇总.xlsx', code: 'FS-3002', name: 'AccessDenied', phase: 'Scan',   n: 12, next: '—',        state: 'Quarantined' },
      { path: '合同/附件/扫描件.pdf',   code: 'FS-3001', name: 'SharingViolation', phase: 'Hash', n: 5, next: '03:22:10', state: 'Pending' }
    ],
    docs: [], dist: []
  },
  peers: [
    { name: 'LAPTOP-02', addr: '192.168.1.24:22000', state: '在线', s: 'idle', ping: '6 ms',  rate: '↓ 8.1 / ↑ 1.2 MB/s', proto: '1.0 · 双向', hs: '12 秒前' },
    { name: 'NAS-HOME',  addr: '192.168.1.9:22000',  state: '在线', s: 'idle', ping: '14 ms', rate: '↓ 4.3 / ↑ 1.9 MB/s', proto: '1.0 · 只收', hs: '31 秒前' },
    { name: 'OFFICE-PC', addr: '10.0.4.77:22000',    state: '离线', s: 'bad',  ping: '—',     rate: '—',                  proto: '1.0',       hs: '2 小时前' }
  ],
  codes: [
    { code: 'FS-3002', name: 'AccessDenied',    cls: 'Permanent', n: 12 },
    { code: 'FS-3001', name: 'SharingViolation', cls: 'Transient', n: 5 },
    { code: 'FS-3003', name: 'DiskFull',        cls: 'Degraded',  n: 2 },
    { code: 'FS-2001', name: 'UsnJournalDeleted', cls: 'Transient', n: 1 }
  ],
  events: [
    { t: '03:15:02', txt: 'work/报表.xlsx 出现并发冲突，已保留两侧内容', lvl: 'warn' },
    { t: '03:14:51', txt: 'docs 收到对端索引 42 条，需拉取 9 块', lvl: '' },
    { t: '03:12:07', txt: 'work 2 个文件不可读（FS-3002），未传播删除', lvl: 'warn' },
    { t: '03:08:33', txt: 'NAS-HOME 握手成功，协议 1.0', lvl: 'ok' }
  ],
  logs: [
    '03:15:02 WARN  conflict  work/报表.xlsx  local=v13 remote=v13 winner=local',
    '03:15:02 INFO  snapshot  .fsync-versions/报表.sync-conflict-20261122-031502Z-7f3a1c02.xlsx',
    '03:14:58 INFO  transfer  docs  9 blocks / 1.2 MB from LAPTOP-02',
    '03:14:51 INFO  index     docs  apply 42 entries (index_id=9c41…)',
    '03:12:07 WARN  file      work/预算/2027-Q1 汇总.xlsx  FS-3002 AccessDenied -> Quarantine',
    '03:12:07 DEBUG retry     work/合同/附件/扫描件.pdf   attempt=5/5 FS-3001 -> Defer',
    '03:08:33 INFO  peer      NAS-HOME  handshake ok  caps=index-delta,cdc-v1',
    '03:08:31 INFO  usn       C:  checkpoint=0x1f4a2b8  lag=0.4s'
  ]
};

const STATE_ZH = { Pending: '待重试', Quarantined: '已隔离', Skipped: '已跳过', Resolved: '已恢复' };
const $ = (s, r = document) => r.querySelector(s);
const $$ = (s, r = document) => Array.from(r.querySelectorAll(s));

function fill(tplId, fn) {
  const node = $(tplId).content.firstElementChild.cloneNode(true);
  fn(node);
  return node;
}

/* ---------- 渲染 ---------- */
function renderOverview() {
  const s = MOCK.summary;
  const cards = $('#ov-folders-cards'); cards.innerHTML = '';
  const rows = $('#ov-folders-rows'); rows.innerHTML = '';
  MOCK.folders.forEach(f => {
    cards.appendChild(fill('#tpl-folder-card', n => {
      n.href = '#/folders/' + f.id;
      $('.nm', n).textContent = f.name;
      $('.mode', n).textContent = f.mode;
      $('.meta', n).textContent = f.state;
      $('.dot-status', n).classList.add('s-' + f.s);
      const bar = $('.progress-bar', n);
      bar.style.width = f.pct + '%';
      $('.num', n).textContent = f.files.toLocaleString() + ' 文件';
      $('.extra', n).textContent = f.fail ? f.fail + ' 个失败 · ' + f.last : f.last;
    }));
    rows.appendChild(fill('#tpl-folder-row', n => {
      n.onclick = () => location.hash = '#/folders/' + f.id;
      const d = $('.dot-status', n); d.classList.add('s-' + f.s); d.style.marginRight = '2px';
      $('.nm', n).textContent = f.name;
      $('.mode', n).textContent = f.mode;
      const st = $('.st', n);
      st.innerHTML = '<span class="badge-soft">' + f.state + '</span>';
      $('.num', n).textContent = f.files.toLocaleString();
      const bar = $('.progress-bar', n); bar.style.width = f.pct + '%';
      $('.pct', n).textContent = f.pct + '%';
      $('.extra', n).innerHTML = f.fail
        ? '<span class="badge-soft badge-warn">' + f.fail + ' 失败</span>'
        : '<span class="text-secondary">—</span>';
      $('.last', n).textContent = f.last;
    }));
  });

  const ev = $('#event-list'); ev.innerHTML = '';
  MOCK.events.forEach(e => {
    const li = document.createElement('li');
    li.className = 'd-flex gap-2 align-items-start py-1';
    const color = e.lvl === 'warn' ? 'var(--fs-warn)' : e.lvl === 'ok' ? 'var(--fs-ok)' : 'var(--fs-muted)';
    li.innerHTML = '<span style="font-variant-numeric:tabular-nums;color:var(--fs-muted);font-size:12px;min-width:52px">'
      + e.t + '</span><span class="dot-status" style="background:' + color + ';margin-top:7px"></span>'
      + '<span>' + e.txt + '</span>';
    ev.appendChild(li);
  });
}

function renderFolders() {
  const cards = $('#all-folders-cards'); cards.innerHTML = '';
  const rows = $('#all-folders-rows'); rows.innerHTML = '';
  MOCK.folders.forEach(f => {
    cards.appendChild(fill('#tpl-folder-card', n => {
      n.href = '#/folders/' + f.id;
      $('.nm', n).textContent = f.name;
      $('.mode', n).textContent = f.mode;
      $('.meta', n).textContent = f.state;
      $('.dot-status', n).classList.add('s-' + f.s);
      $('.progress-bar', n).style.width = f.pct + '%';
      $('.num', n).textContent = f.files.toLocaleString() + ' 文件';
      $('.extra', n).textContent = f.fail ? f.fail + ' 个失败 · ' + f.last : f.last;
    }));
    rows.appendChild(fill('#tpl-folder-row', n => {
      n.onclick = () => location.hash = '#/folders/' + f.id;
      $('.dot-status', n).classList.add('s-' + f.s);
      $('.nm', n).textContent = f.name;
      $('.mode', n).textContent = f.mode;
      $('.st', n).innerHTML = '<span class="badge-soft">' + f.state + '</span>';
      $('.num', n).textContent = f.files.toLocaleString();
      $('.progress-bar', n).style.width = f.pct + '%';
      $('.pct', n).textContent = f.pct + '%';
      $('.extra', n).innerHTML = f.fail ? '<span class="badge-soft badge-warn">' + f.fail + ' 失败</span>' : '—';
      $('.last', n).textContent = f.last;
    }));
  });
}

function renderFolder(id) {
  const f = MOCK.folders.find(x => x.id === id) || MOCK.folders[0];
  $('#fd-sub').textContent = '模式 ' + f.mode + ' · ' + f.state + ' · 最后同步 ' + f.last;
  $('#fd-metrics').innerHTML =
    '<div class="metric"><div class="k">文件</div><div class="v">' + f.files.toLocaleString() + '</div></div>' +
    '<div class="metric"><div class="k">待同步</div><div class="v">' + f.pending + ' <small>项</small></div></div>' +
    '<div class="metric"><div class="k">失败</div><div class="v"' + (f.fail ? ' style="color:var(--fs-bad)"' : '') + '>' + f.fail + ' <small>项</small></div></div>' +
    '<div class="metric"><div class="k">进度</div><div class="v">' + f.pct + '<small>%</small></div></div>';

  const list = MOCK.failures[f.id] || [];
  $('#fd-fail-count').textContent = list.length ? list.length + ' 项' : '';
  const tb = $('#fd-failures'); tb.innerHTML = '';
  if (!list.length) {
    tb.innerHTML = '<tr><td colspan="6"><div class="empty">没有失败项</div></td></tr>';
    return;
  }
  list.forEach(x => {
    const tr = document.createElement('tr');
    tr.innerHTML =
      '<td><span class="path" title="' + x.path + '">' + x.path + '</span></td>' +
      '<td><code style="font-size:12px">' + x.code + '</code><div class="small text-secondary">' + x.name + '</div></td>' +
      '<td class="small">' + x.phase + '</td>' +
      '<td class="text-end" style="font-variant-numeric:tabular-nums">' + x.n + '</td>' +
      '<td class="small">' + x.next + '</td>' +
      '<td><span class="badge-soft ' + (x.state === 'Quarantined' ? 'badge-warn' : '') + '">' + STATE_ZH[x.state] + '</span></td>';
    tb.appendChild(tr);
  });
}

function renderConflicts() {
  const box = $('#conflict-list'); box.innerHTML = '';
  box.appendChild(fill('#tpl-conflict', n => {
    $('.path', n).textContent = 'work/报表.xlsx';
  }));
}

function renderPeers() {
  const cards = $('#peer-cards'); cards.innerHTML = '';
  MOCK.peers.forEach(p => {
    cards.appendChild(fill('#tpl-peer-card', n => {
      const d = $('.dot-status', n); d.classList.add('s-' + p.s);
      $('.nm', n).textContent = p.name;
      $('.st', n).textContent = p.state;
      $('.st', n).classList.add(p.s === 'bad' ? 'badge-bad' : 'badge-ok');
      $('.mono', n).textContent = p.addr;
      $('.ping', n).textContent = p.ping;
      $('.rate', n).textContent = p.rate;
      $('.proto', n).textContent = p.proto;
      $('.hs', n).textContent = p.hs;
    }));
  });
  const tb = $('#peer-rows'); tb.innerHTML = '';
  MOCK.peers.forEach(p => {
    tb.appendChild(fill('#tpl-peer-row', n => {
      $('.nm', n).textContent = p.name;
      $('.mono', n).textContent = p.addr;
      $('.st', n).innerHTML = '<span class="dot-status s-' + p.s + '"></span> <span class="small">' + p.state + '</span>';
      n.children[3].textContent = p.ping;
      n.children[4].textContent = p.rate;
      n.children[5].textContent = p.proto;
      n.children[6].textContent = p.hs;
    }));
  });
}

function renderDiagnostics() {
  const tb = $('#code-rows'); tb.innerHTML = '';
  MOCK.codes.forEach(c => {
    const tr = document.createElement('tr');
    tr.innerHTML = '<td><code style="font-size:12px">' + c.code + '</code></td><td>' + c.name +
      '</td><td class="small text-secondary">' + c.cls + '</td><td class="text-end">' + c.n + '</td>';
    tb.appendChild(tr);
  });
  $('#log-tail').textContent = MOCK.logs.join('\n');
}

/* ---------- 路由 ---------- */
const TITLES = { overview: '概览', folders: '文件夹', folder: '文件夹', conflicts: '冲突', peers: '连接', diagnostics: '诊断' };

function route() {
  const h = (location.hash || '#/overview').replace(/^#\/?/, '');
  const [page, id] = h.split('/');
  const key = page === 'folders' && id ? 'folder' : (TITLES[page] ? page : 'overview');

  $$('.page').forEach(p => p.hidden = true);
  const el = $('#page-' + key);
  if (el) el.hidden = false;

  document.title = 'FSync · ' + TITLES[key];
  $('#page-title').textContent = key === 'folder'
    ? (MOCK.folders.find(f => f.id === id) || MOCK.folders[0]).name
    : TITLES[key];

  $$('[data-nav]').forEach(a => {
    const on = a.dataset.nav === key || (key === 'folder' && a.dataset.nav === 'folders');
    a.classList.toggle('active', on);
  });

  if (key === 'overview') renderOverview();
  if (key === 'folders') renderFolders();
  if (key === 'folder') renderFolder(id);
  if (key === 'conflicts') renderConflicts();
  if (key === 'peers') renderPeers();
  if (key === 'diagnostics') renderDiagnostics();
  window.scrollTo(0, 0);
}

/* ---------- 主题 ---------- */
function applyTheme(t) {
  document.documentElement.setAttribute('data-bs-theme', t);
  const use = document.querySelector('#theme-icon');
  if (use) use.setAttribute('href', t === 'dark' ? '#i-sun' : '#i-moon');
}
(function initTheme() {
  const saved = localStorage.getItem('fs-theme');
  const sys = matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
  applyTheme(saved || sys);
})();

/* ---------- 交互 ---------- */
document.addEventListener('click', e => {
  const btn = e.target.closest('[data-copy]');
  if (!btn) return;
  const text = btn.closest('.cmd').querySelector('code').textContent;
  const done = () => { const o = btn.textContent; btn.textContent = '已复制'; setTimeout(() => btn.textContent = o, 1200); };
  if (navigator.clipboard && window.isSecureContext) navigator.clipboard.writeText(text).then(done, done);
  else done();
});

$('#theme-toggle').addEventListener('click', () => {
  const cur = document.documentElement.getAttribute('data-bs-theme');
  const next = cur === 'dark' ? 'light' : 'dark';
  localStorage.setItem('fs-theme', next);
  applyTheme(next);
});

/* ---------- 轮询（原型里只更新速率，模拟 live） ---------- */
setInterval(() => {
  const s = MOCK.summary;
  s.down = Math.max(0, s.down + (Math.random() - 0.5) * 2);
  s.up = Math.max(0, s.up + (Math.random() - 0.5) * 1.2);
  const v = $$('#page-overview .metric .v');
  if (v[4]) v[4].innerHTML = s.down.toFixed(1) + ' <small>MB/s</small>';
  if (v[5]) v[5].innerHTML = s.up.toFixed(1) + ' <small>MB/s</small>';
}, 2000);

$$('[data-count="conflicts"]').forEach(n => n.textContent = MOCK.summary.conflicts);
window.addEventListener('hashchange', route);
route();
