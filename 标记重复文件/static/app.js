(function () {
  "use strict";

  const $ = (id) => document.getElementById(id);
  const state = {
    scanId: null,
    root: "",
    result: null,
    collapsed: new Set(),
    search: "",
    browsePath: "",
    syncQueue: Promise.resolve(),
    busy: false,
  };

  // ------------------------------------------------------------------ utils
  function esc(s) {
    return String(s == null ? "" : s).replace(/[&<>"']/g, (c) => ({
      "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;"
    })[c]);
  }

  function fmtSize(n) {
    if (n < 1024) return n + " B";
    const units = ["KB", "MB", "GB", "TB"];
    let v = n / 1024, i = 0;
    while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
    return v.toFixed(1) + " " + units[i];
  }

  function fmtTime(ts) {
    const d = new Date(ts * 1000);
    const p = (x) => String(x).padStart(2, "0");
    return d.getFullYear() + "-" + p(d.getMonth() + 1) + "-" + p(d.getDate()) +
      " " + p(d.getHours()) + ":" + p(d.getMinutes());
  }

  let toastTimer = null;
  function toast(msg) {
    const el = $("toast");
    el.textContent = msg;
    el.classList.remove("hidden");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.add("hidden"), 3200);
  }

  async function api(path, body) {
    const opt = body === undefined
      ? { method: "GET" }
      : { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) };
    const resp = await fetch(path, opt);
    const data = await resp.json().catch(() => ({}));
    if (!resp.ok) throw new Error(data.error || ("请求失败 (" + resp.status + ")"));
    return data;
  }

  function enqueueSync(fn) {
    state.syncQueue = state.syncQueue.then(fn).catch((e) => toast(e.message));
    return state.syncQueue;
  }

  // ------------------------------------------------------------------ scan
  async function startScan() {
    const root = $("dir-input").value.trim();
    if (!root) { toast("请先选择或输入要扫描的目录"); $("dir-input").focus(); return; }
    $("btn-scan").disabled = true;
    $("progress-wrap").classList.remove("hidden");
    $("progress-text").textContent = "正在扫描：" + root;
    $("progress-bar").classList.add("indeterminate");
    $("scan-hint").classList.add("hidden");
    $("result-section").classList.add("hidden");
    $("action-bar").classList.add("hidden");
    state.result = null;
    state.scanId = null;
    try {
      const res = await api("/api/scan", { path: root });
      state.scanId = res.scan_id;
      state.root = res.root;
      pollProgress();
    } catch (e) {
      $("progress-wrap").classList.add("hidden");
      $("scan-hint").classList.remove("hidden");
      toast(e.message);
      $("btn-scan").disabled = false;
    }
  }

  async function pollProgress() {
    const sid = state.scanId;
    if (!sid) return;
    try {
      const p = await api("/api/scan/status?scan_id=" + encodeURIComponent(sid));
      if (state.scanId !== sid) return;
      $("progress-text").textContent =
        "已遍历 " + p.total_files + " 个文件" +
        (p.hashed_files ? "，已校验内容 " + p.hashed_files + " 个" : "") +
        " · 用时 " + p.elapsed + " 秒";
      if (p.hashed_files > 0 && p.candidate_files > 0) {
        $("progress-bar").classList.remove("indeterminate");
        $("progress-bar").style.width =
          Math.min(95, 10 + 85 * p.hashed_files / p.candidate_files) + "%";
      }

      if (p.status === "running") {
        setTimeout(pollProgress, 250);
        return;
      }
      $("btn-scan").disabled = false;
      if (p.status === "cancelled") {
        $("progress-wrap").classList.add("hidden");
        $("scan-hint").classList.remove("hidden");
        toast("已取消扫描");
        return;
      }
      if (p.status === "error") {
        $("progress-wrap").classList.add("hidden");
        $("scan-hint").classList.remove("hidden");
        toast("扫描出错，请查看控制台日志");
        return;
      }
      $("progress-text").textContent = "扫描完成 · 用时 " + p.elapsed + " 秒";
      $("progress-bar").classList.remove("indeterminate");
      $("progress-bar").style.width = "100%";
      setTimeout(() => $("progress-wrap").classList.add("hidden"), 900);
      const result = await api("/api/scan/result?scan_id=" + encodeURIComponent(sid));
      if (state.scanId === sid) applyResult(result);
    } catch (e) {
      $("btn-scan").disabled = false;
      $("progress-wrap").classList.add("hidden");
      toast(e.message);
    }
  }

  function applyResult(result) {
    state.result = result;
    state.scanId = result.scan_id;
    state.collapsed.clear();
    render();
  }

  // ------------------------------------------------------------------ render
  function checkedFiles() {
    if (!state.result) return [];
    return state.result.groups.flatMap((g) => g.files.filter((f) => f.checked));
  }

  function fullGroups() {
    if (!state.result) return [];
    return state.result.groups.filter((g) => g.files.length > 0 && g.files.every((f) => f.checked));
  }

  function render() {
    const r = state.result;
    if (!r) {
      $("stats").classList.add("hidden");
      $("result-section").classList.add("hidden");
      $("action-bar").classList.add("hidden");
      return;
    }
    $("stats").classList.remove("hidden");
    const s = r.summary;
    $("stat-files").textContent = s.total_files;
    $("stat-groups").textContent = s.dup_groups;
    const checked = checkedFiles();
    const checkedBytes = checked.reduce((a, f) => a + f.size, 0);
    $("stat-checked").textContent = checked.length;
    $("stat-space").textContent = fmtSize(checkedBytes);

    if (s.dup_groups === 0) {
      $("result-section").classList.remove("hidden");
      $("action-bar").classList.add("hidden");
      $("result-summary").textContent = "共 " + s.total_files + " 个文件";
      $("group-list").innerHTML = "";
      $("warn-bar").classList.add("hidden");
      const empty = $("empty-result");
      empty.classList.remove("hidden");
      empty.innerHTML = "<strong>未发现重复文件</strong>已扫描 " + s.total_files +
        " 个文件" + (s.error_count ? "（" + s.error_count + " 个文件无法读取）" : "") +
        "，内容完全相同的文件组为 0。";
      return;
    }

    $("result-section").classList.remove("hidden");
    $("empty-result").classList.add("hidden");
    $("result-summary").textContent =
      "共 " + s.total_files + " 个文件 · " + s.dup_groups + " 组重复 · 用时 " + s.elapsed + " 秒" +
      (s.error_count ? " · " + s.error_count + " 个文件读取失败" : "");

    // 全勾选警告
    const fg = fullGroups();
    const warn = $("warn-bar");
    if (fg.length) {
      warn.classList.remove("hidden");
      warn.textContent = "⚠ 有 " + fg.length +
        " 组文件的所有副本都被勾选了（" + fg.slice(0, 4).map((g) => g.id).join("、") +
        (fg.length > 4 ? " 等" : "") + "）。每组请至少保留 1 个文件：取消某个勾选，或点击「设为保留」/「恢复默认勾选」。";
    } else {
      warn.classList.add("hidden");
    }

    const kw = state.search.trim().toLowerCase();
    let visibleGroups = 0;
    let html = "";
    for (const g of r.groups) {
      const files = kw
        ? g.files.filter((f) => (f.name + " " + f.relpath + " " + f.hash).toLowerCase().includes(kw))
        : g.files;
      if (!files.length) continue;
      visibleGroups++;
      const isCollapsed = state.collapsed.has(g.id);
      const isFull = g.files.every((f) => f.checked);
      html += '<div class="group' + (isCollapsed ? " collapsed" : "") +
        (isFull ? " group-full" : "") + '" data-gid="' + esc(g.id) + '">';
      html += '<div class="group-head" data-toggle-collapse="' + esc(g.id) + '">' +
        '<span class="chevron">▼</span>' +
        '<span class="group-title">第 ' + esc(g.id.slice(1)) + ' 组</span>' +
        '<span class="badge">' + g.files.length + ' 个相同文件</span>' +
        '<span class="badge badge-space">可释放 ' + esc(g.reclaimable_text) + '</span>' +
        '<span class="muted">单个 ' + esc(g.size_text) + ' · #' + esc(g.hash) + '</span>' +
        '</div><div class="group-body">';
      for (const f of files) {
        html += '<div class="file-row' + (f.checked ? " checked" : "") + '">' +
          '<input type="checkbox" class="cb" data-path="' + esc(f.path) + '"' +
          (f.checked ? " checked" : "") + ' title="勾选则移动至回收站">' +
          '<div class="file-main">' +
            '<div class="file-name" title="' + esc(f.path) + '">' + esc(f.name) + '</div>' +
            '<div class="file-hash" title="SHA-256: ' + esc(f.hash) + '">' + esc(f.hash) + '</div>' +
          '</div>' +
          '<div class="file-meta"><div class="file-size">' + esc(g.size_text) + '</div>' +
            '<div class="file-time">' + fmtTime(f.mtime) + '</div></div>' +
          (f.keep ? '<span class="keep-tag">保留</span>' : '') +
          '<button class="keep-btn" type="button" data-keep="' + esc(f.path) + '">设为保留</button>' +
        '</div>';
      }
      html += '</div></div>';
    }
    $("group-list").innerHTML = html || '<div class="empty"><strong>没有匹配的文件</strong>试试更换筛选关键词</div>';

    $("btn-expand").textContent = state.collapsed.size >= r.groups.length ? "展开全部" : "折叠全部";

    const bar = $("action-bar");
    if (checked.length) {
      bar.classList.remove("hidden");
      $("footer-count").textContent = checked.length;
      $("footer-size").textContent = fmtSize(checkedBytes);
      $("btn-recycle").disabled = fg.length > 0 || state.busy;
    } else {
      bar.classList.add("hidden");
    }
  }

  // ------------------------------------------------------------------ browse
  function openBrowse() {
    $("browse-modal").classList.remove("hidden");
    const initial = $("dir-input").value.trim();
    loadBrowse(initial).catch(() => loadBrowse(""));
  }

  async function loadBrowse(path) {
    let data;
    if (path) {
      data = await api("/api/browse?path=" + encodeURIComponent(path));
    } else {
      data = { path: "", dirs: [] };
    }
    state.browsePath = data.path;
    $("browse-path").value = data.path;
    $("browse-selected").textContent = data.path ? "当前目录：" + data.path : "请选择目录";
    $("browse-confirm").disabled = !data.path;
    $("browse-crumb").textContent = data.path || "此电脑";

    let list = data.dirs;
    if (!path) {
      const drives = await api("/api/drives");
      list = drives.drives;
    }
    const box = $("browse-list");
    if (!list.length) {
      box.innerHTML = '<div class="browse-empty">没有可访问的子目录</div>';
      return;
    }
    box.innerHTML = list.map((d) =>
      '<div class="browse-item" data-dir="' + esc(d.path) + '">' +
      '<span class="folder">📁</span><span>' + esc(d.name) + '</span></div>'
    ).join("");
  }

  // ------------------------------------------------------------------ recycle
  function openConfirm() {
    const checked = checkedFiles();
    const fg = fullGroups();
    if (!checked.length) return;
    if (fg.length) { toast("每组至少需保留 1 个文件，请先调整勾选"); return; }
    $("confirm-count").textContent = checked.length;
    $("confirm-size").textContent = fmtSize(checked.reduce((a, f) => a + f.size, 0));
    const warn = $("confirm-full-groups");
    if (fg.length) {
      warn.classList.remove("hidden");
      warn.textContent = "有 " + fg.length + " 组未保留任何文件，请返回调整。";
    } else warn.classList.add("hidden");
    $("btn-confirm-recycle").disabled = false;
    $("confirm-modal").classList.remove("hidden");
  }

  async function doRecycle() {
    const checked = checkedFiles();
    $("btn-confirm-recycle").disabled = true;
    state.busy = true;
    render();
    try {
      const data = await api("/api/recycle", {
        scan_id: state.scanId,
        paths: checked.map((f) => f.path),
      });
      $("confirm-modal").classList.add("hidden");
      if (state.result && data.result) state.result = data.result;
      const okBytes = checked.filter((f) => data.succeeded.includes(f.path))
        .reduce((a, f) => a + f.size, 0);
      let html = '<p><span class="result-ok">已移入回收站：' + data.succeeded.length +
        ' 个文件（' + fmtSize(okBytes) + '）</span></p>';
      if (data.failed.length) {
        html += '<p class="result-fail">失败：' + data.failed.length + ' 个文件</p>' +
          '<div class="fail-list">' + data.failed.map((f) =>
            esc(f.path) + " —— " + esc(f.reason)).join("<br>") + '</div>';
      }
      html += '<p class="muted" style="margin-top:10px">如需还原，请打开 Windows 回收站。</p>';
      $("done-body").innerHTML = html;
      $("done-modal").classList.remove("hidden");
    } catch (e) {
      $("confirm-modal").classList.add("hidden");
      toast(e.message);
    } finally {
      state.busy = false;
      render();
    }
  }

  // ------------------------------------------------------------------ events
  $("btn-scan").addEventListener("click", startScan);
  $("dir-input").addEventListener("keydown", (e) => { if (e.key === "Enter") startScan(); });
  $("btn-browse").addEventListener("click", openBrowse);
  $("btn-cancel").addEventListener("click", () =>
    api("/api/scan/cancel", { scan_id: state.scanId }).catch(() => {}));

  $("btn-reset").addEventListener("click", () => {
    // 恢复默认勾选：在每组当前剩余文件中，保留排序最前的 1 个
    if (!state.result) return;
    const keepPaths = state.result.groups.map((g) => g.files[0].path);
    enqueueSync(async () => {
      for (const p of keepPaths) {
        state.result = await api("/api/keep", { scan_id: state.scanId, path: p });
      }
      render();
    });
  });

  $("btn-uncheck-all").addEventListener("click", () => {
    if (!state.result) return;
    enqueueSync(async () => {
      state.result = await api("/api/uncheck_all", { scan_id: state.scanId });
      render();
      toast("已取消全部勾选");
    });
  });

  $("btn-expand").addEventListener("click", () => {
    if (!state.result) return;
    if (state.collapsed.size >= state.result.groups.length) state.collapsed.clear();
    else state.result.groups.forEach((g) => state.collapsed.add(g.id));
    render();
  });

  $("search-input").addEventListener("input", (e) => { state.search = e.target.value; render(); });

  $("group-list").addEventListener("change", (e) => {
    const cb = e.target.closest("input.cb");
    if (!cb) return;
    const path = cb.dataset.path;
    const checked = cb.checked;
    enqueueSync(async () => {
      const r = await api("/api/toggle", { scan_id: state.scanId, path, checked });
      state.result = r;
      render();
    });
  });

  $("group-list").addEventListener("click", (e) => {
    const keep = e.target.closest("[data-keep]");
    if (keep) {
      const path = keep.dataset.keep;
      enqueueSync(async () => {
        state.result = await api("/api/keep", { scan_id: state.scanId, path });
        render();
      });
      return;
    }
    const head = e.target.closest("[data-toggle-collapse]");
    if (head) {
      const gid = head.dataset.toggleCollapse;
      if (state.collapsed.has(gid)) state.collapsed.delete(gid);
      else state.collapsed.add(gid);
      render();
    }
  });

  $("browse-list").addEventListener("click", (e) => {
    const item = e.target.closest("[data-dir]");
    if (item) loadBrowse(item.dataset.dir).catch((err) => toast(err.message));
  });
  $("browse-path").addEventListener("keydown", (e) => {
    if (e.key === "Enter") loadBrowse($("browse-path").value.trim()).catch((err) => toast(err.message));
  });
  $("browse-go").addEventListener("click", () =>
    loadBrowse($("browse-path").value.trim()).catch((err) => toast(err.message)));
  $("browse-confirm").addEventListener("click", () => {
    $("dir-input").value = state.browsePath;
    $("browse-modal").classList.add("hidden");
  });

  $("btn-recycle").addEventListener("click", openConfirm);
  $("btn-confirm-recycle").addEventListener("click", doRecycle);

  document.querySelectorAll("[data-close]").forEach((btn) => {
    btn.addEventListener("click", () => $(btn.dataset.close).classList.add("hidden"));
  });
  document.querySelectorAll(".modal").forEach((m) => {
    m.addEventListener("click", (e) => { if (e.target === m) m.classList.add("hidden"); });
  });
  document.addEventListener("keydown", (e) => {
    if (e.key === "Escape") document.querySelectorAll(".modal").forEach((m) => m.classList.add("hidden"));
  });

  $("btn-exit").addEventListener("click", async () => {
    try { await api("/api/shutdown", {}); } catch (_) {}
    document.body.innerHTML =
      '<div style="padding:80px;text-align:center;font:15px/1.8 sans-serif;color:#475569">' +
      '<h2 style="color:#0f172a">工具已退出</h2>可以关闭此浏览器标签页。</div>';
  });

  // 启动即恢复最近一次扫描（支持命令行带目录启动）
  (async function init() {
    try {
      const p = await api("/api/scan/status");
      $("dir-input").value = p.root;
      if (p.status === "running") {
        state.scanId = p.scan_id;
        $("btn-scan").disabled = true;
        $("progress-wrap").classList.remove("hidden");
        $("scan-hint").classList.add("hidden");
        pollProgress();
      } else if (p.status === "done") {
        const r = await api("/api/scan/result");
        applyResult(r);
      }
    } catch (_) {}
  })();
})();
