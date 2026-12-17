// Skydive VCF Console HUD. Talks only to the local console process (token from the launch URL).
// Everything that came from the screen or the model is inserted with textContent, never as HTML.
(() => {
  "use strict";
  const token = new URLSearchParams(location.search).get("t") || "";
  const $ = (id) => document.getElementById(id);
  const feed = $("feed"), input = $("input"), stateEl = $("state");
  let status = null;
  let agentState = "starting";
  let pendingConfirm = null;
  let lastSeenKey = "";
  let lastSeenEl = null;
  let recorder = null, chunks = [];
  const shots = []; // timeline order, for ◀ ▶ in the viewer
  let shotIndex = -1;

  function shotUrl(name) { return `/api/shot?name=${encodeURIComponent(name)}&t=${encodeURIComponent(token)}`; }
  function openShot(name) {
    shotIndex = shots.indexOf(name);
    const img = $("lb-img");
    img.onerror = () => { img.onerror = null; setTimeout(() => { img.src = shotUrl(name) + "&r=" + Date.now(); }, 700); }; // may still be encoding
    img.src = shotUrl(name);
    $("lb-title").textContent = `${shotIndex + 1}/${shots.length} · ${name}`;
    $("lightbox").classList.remove("hidden");
  }
  function cam(name) {
    if (!name) return null;
    if (!shots.includes(name)) shots.push(name);
    const b = el("button", "cam", "📷");
    b.title = "이 시점의 스크린샷";
    b.onclick = (e) => { e.stopPropagation(); openShot(name); };
    return b;
  }

  const STATE_TEXT = { starting: "시작 중", idle: "대기", acting: "실행 중", paused: "일시정지", error: "오류", exited: "중지됨", stopped: "중지됨" };
  const KIND_ICON = { click: "▸", type: "⌨", key: "⌘", scroll: "↕", open_app: "⧉", wait: "…" };
  const KIND_VERB = { click: "클릭", type: "입력", key: "키", scroll: "스크롤", open_app: "앱 열기", wait: "대기" };
  const ROLE_KO = {
    button: "버튼", link: "링크", textfield: "입력란", passwordfield: "암호 입력란", checkbox: "체크박스", radiobutton: "라디오",
    combobox: "선택 상자", menuitem: "메뉴", tab: "탭", listitem: "항목", row: "행", treeitem: "트리 항목", columnheader: "열 머리글",
    document: "페이지", statictext: "텍스트", window: "창",
  };
  const KIND_BADGE = { vcenter: "vC", sddc: "SD", nsx: "NSX", avi: "AVI", ops: "OPS", automation: "AU", other: "•" };

  function el(tag, cls, text) {
    const e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text !== undefined && text !== null) e.textContent = text;
    return e;
  }

  async function api(path, body) {
    const opt = { method: body === undefined ? "GET" : "POST", headers: { "X-Skydive-Token": token } };
    if (body !== undefined) {
      if (body instanceof Blob) { opt.body = body; opt.headers["Content-Type"] = body.type || "application/octet-stream"; }
      else { opt.body = JSON.stringify(body); opt.headers["Content-Type"] = "application/json"; }
    }
    const r = await fetch(path, opt);
    let data = null;
    try { data = await r.json(); } catch { /* empty body */ }
    if (!r.ok) throw new Error((data && data.error) || `HTTP ${r.status}`);
    return data;
  }

  function scrollDown() { feed.scrollTop = feed.scrollHeight; }
  function add(node) {
    $("empty")?.remove();
    node.classList.add("item");
    feed.appendChild(node);
    while (feed.children.length > 500) feed.removeChild(feed.firstChild);
    scrollDown();
    return node;
  }

  function setState(s) {
    agentState = s;
    stateEl.dataset.state = s;
    stateEl.textContent = STATE_TEXT[s] || s;
    $("btn-stop").disabled = s !== "acting";
    if (s !== "acting") $("metrics").textContent = $("metrics").dataset.last || "";
  }

  // The core's gate reasons are English; show them in Korean (the original stays in the tooltip).
  function reasonKo(r) {
    if (!r) return "";
    let m;
    if ((m = r.match(/keyword "([^"]+)"/))) return `위험 단어 “${m[1]}”이(가) 포함된 동작입니다`;
    if (/model marked this action as irreversible/.test(r)) return "모델이 되돌릴 수 없는 동작으로 표시했습니다";
    if (/is not on the current screen/.test(r)) return "현재 화면에 없는 요소를 누르려 합니다";
    if (/key combo .* may do something irreversible/.test(r)) return "허용 목록에 없는 단축키입니다";
    if (/several lines/.test(r)) return "여러 줄 입력(줄마다 Enter)입니다";
    if (/typed text submits/.test(r)) return "입력 후 제출하는 내용에 위험 단어가 있습니다";
    if (/can run commands or expose secrets/.test(r)) return "명령 실행이나 비밀 노출 위험이 있는 앱입니다";
    return r;
  }

  function targetText(role, label) {
    if (!label && !role) return "";
    const r = ROLE_KO[role] || role || "";
    return label ? `${r} “${label}”` : r;
  }

  // ---------------------------------------------------------------- events
  function onEvent(ev) {
    switch (ev.type) {
      case "status":
        if (ev.state) setState(ev.state);
        if (ev.message) add(el("div", "sys", ev.message));
        if (ev.state === "idle" || ev.state === "error") refreshStatus();
        break;
      case "state":
        setState(ev.state);
        if (ev.state === "paused") add(el("div", "sys", "일시정지됨 — 사용자가 마우스·키보드를 사용했거나 정지를 눌렀습니다"));
        break;
      case "said": {
        const row = el("div", "said");
        row.appendChild(el("span", "ts", ev.ts));
        if (ev.shot) row.appendChild(cam(ev.shot));
        const bubble = el("div", "bubble" + (ev.readOnly ? " ro" : "") + (ev.source ? " agent" : ""), (ev.readOnly ? "🔒 " : "") + ev.text);
        if (ev.execMode === "rehearse" || ev.execMode === "guide") bubble.prepend(el("span", "mode-tag", ev.execMode === "guide" ? "🧭 안내 — 클릭하지 않음" : "🧪 리허설 — 입력 보내지 않음"));
        if (ev.quick) bubble.prepend(el("span", "mode-tag", "⚡ 빠른 명령 (LLM 없이)"));
        if (ev.source === "claude-code") { const tag = el("span", "src-tag", "🤖 Claude Code"); tag.title = "Claude Code가 MCP로 맡긴 작업 (규칙·승인은 그대로)"; bubble.prepend(tag); }
        row.appendChild(bubble);
        add(row);
        lastSeenKey = "";
        break;
      }
      case "observed": {
        $("target-app").textContent = ev.app || "—";
        $("target-url").textContent = ev.url ? ev.url.replace(/^https?:\/\//, "") : "";
        const blocked = !!(ev.note && /Blocked/.test(ev.note));
        const shield = $("shield");
        shield.className = "shield " + (ev.url || ev.app ? (blocked ? "blocked" : "ok") : "");
        shield.title = blocked ? "허용 목록 밖: 화면 내용을 에이전트에 보내지 않습니다" : "허용된 대상";
        const key = `${ev.app}|${ev.url}|${blocked}`;
        const text = `👁 ${ev.app || ""} · 요소 ${ev.elements}${ev.settledMs != null ? ` · 안정화 ${ev.settledMs}ms` : ""}`;
        if (key === lastSeenKey && lastSeenEl && lastSeenEl === feed.lastElementChild) {
          lastSeenEl.firstChild.textContent = text;
          const old = lastSeenEl.querySelector(".cam");
          if (old) old.remove();
          if (ev.shot) lastSeenEl.appendChild(cam(ev.shot));
        } else {
          const s = el("div", "seen");
          s.appendChild(el("span", null, text));
          if (blocked) s.appendChild(el("span", "note", "· 허용 목록 밖 — 차단"));
          if (ev.shot) s.appendChild(cam(ev.shot));
          lastSeenEl = add(s);
          lastSeenKey = key;
        }
        break;
      }
      case "action": {
        const r = el("div", "row" + (ev.ok ? "" : " fail") + (ev.dropped ? " dropped" : ""));
        r.appendChild(el("span", "ic", ev.ok ? (KIND_ICON[ev.kind] || "•") : "✕"));
        const t = el("span", "txt");
        t.appendChild(el("span", "verb", (KIND_VERB[ev.kind] || ev.kind) + " "));
        let tgt = targetText(ev.targetRole, ev.targetLabel);
        if (ev.kind === "type") tgt = `${ev.textLength ?? 0}자${ev.enter ? " + Enter" : ""}`;
        else if (ev.kind === "key") tgt = ev.keys || "";
        else if (ev.kind === "open_app") tgt = ev.name || "";
        t.appendChild(el("span", "tgt", tgt || ev.summary.replace(/^\S+\s?/, "")));
        if (!ev.ok && ev.error) t.appendChild(el("span", "err", ev.dropped ? "실행 안 함: " + ev.error : ev.error));
        r.appendChild(t);
        if (ev.tookMs != null) r.appendChild(el("span", "ms", ev.tookMs + "ms"));
        if (ev.shot) r.appendChild(cam(ev.shot));
        add(r);
        break;
      }
      case "metrics": {
        const parts = [];
        if (ev.firstActionMs != null) parts.push(`첫 동작 ${(ev.firstActionMs / 1000).toFixed(2)}s`);
        parts.push(`TTFT ${(ev.ttftMs / 1000).toFixed(2)}s`);
        parts.push(`${ev.step}단계`);
        $("metrics").textContent = $("metrics").dataset.last = parts.join(" · ");
        break;
      }
      case "finished": {
        const isAsk = ev.ok && /\?\s*$|까요|세요|나요|ask/i.test(ev.summary || "");
        const card = el("div", "result" + (ev.ok ? (isAsk ? " ask" : "") : " fail"));
        if (ev.shot) card.appendChild(cam(ev.shot));
        card.appendChild(el("div", "h", ev.ok ? (isAsk ? "확인 질문" : "완료") : "중단"));
        card.appendChild(el("div", null, ev.summary || ""));
        card.appendChild(el("div", "meta", `${ev.steps}단계 · ${ev.ts}`));
        add(card);
        lastSeenKey = "";
        break;
      }
      case "log":
        add(el("div", "log " + (ev.level || ""), ev.message));
        break;
      case "confirm":
        showConfirm(ev);
        break;
      case "confirm_closed":
        if (pendingConfirm && pendingConfirm.id === ev.id) hideConfirm(ev.withdrawn ? "확인 요청이 취소되었습니다 (계획 변경 또는 정지)" : null);
        break;
      case "mode":
        applyMode(ev);
        break;
      case "plan":
        onPlan(ev);
        break;
      case "login":
        showLogin(ev.state === "required", ev.goal);
        break;
      case "quick": {
        const q = el("div", "quick" + (ev.ok ? "" : " bad"));
        q.appendChild(el("b", null, ev.ok ? "✓ " : "✕ "));
        q.appendChild(document.createTextNode(`${ev.name} · ${ev.tookMs}ms${ev.ok ? "" : " — " + (ev.error || "")}`));
        if (ev.shot) q.appendChild(cam(ev.shot));
        add(q);
        break;
      }
      case "job": {
        const words = { queued: "대기", running: "실행", awaiting_approval: "승인 대기", plan_ready: "계획 승인 대기", completed: "완료", failed: "실패", rejected: "거부됨", cancelled: "취소", timeout: "시간 초과" };
        if (words[ev.state] && ev.state !== "running") add(el("div", "sys", `🤖 Claude Code 작업 ${ev.id} · ${words[ev.state]}${ev.state === "queued" ? " — " + ev.task : ""}`));
        break;
      }
      case "queue":
        renderQueue(ev.items || [], ev.paused);
        break;
      case "reset":
        feed.replaceChildren(el("div", "sys", "새 대화를 시작했습니다"));
        lastSeenKey = "";
        break;
    }
  }

  // ---------------------------------------------------------------- confirm
  function showConfirm(ev) {
    pendingConfirm = ev;
    const box = $("confirm");
    box.classList.toggle("supervised", ev.mode === "supervised");
    $("confirm-title").textContent = ev.mode === "supervised" ? "감독 모드 — 이 동작을 실행할까요?" : "되돌릴 수 없을 수 있는 동작입니다";
    const body = $("confirm-body");
    body.replaceChildren();
    const rows = [
      ["동작", `${KIND_VERB[ev.kind] || ev.kind} ${ev.kind === "key" ? ev.keys : ev.kind === "open_app" ? ev.name : ""}`.trim()],
      ["대상", targetText(ev.targetRole, ev.targetLabel)],
      ["입력", ev.kind === "type" ? ev.text : ""],
      ["위치", [ev.app, ev.url].filter(Boolean).join(" · ")],
      ["사유", reasonKo(ev.reason)],
      ["변경요청", ev.ticket || ""],
      ["계획", ev.planId ? `승인된 계획 ${ev.planId} 실행 중` : ""],
    ];
    for (const [k, v] of rows) {
      if (!v) continue;
      body.appendChild(el("dt", null, k));
      const dd = el("dd", k === "사유" ? "reason" : null, v);
      if (k === "사유") dd.title = ev.reason;
      body.appendChild(dd);
    }
    if (ev.shot) {
      body.appendChild(el("dt", null, "화면"));
      const dd = el("dd");
      const link = el("button", "link-btn", "📷 대상 표시된 스크린샷 보기");
      link.onclick = () => openShot(ev.shot);
      if (!shots.includes(ev.shot)) shots.push(ev.shot);
      dd.appendChild(link);
      body.appendChild(dd);
    }
    const oldZoom = box.querySelector(".confirm-zoom");
    if (oldZoom) oldZoom.remove();
    if (ev.zoom) {
      // A close-up of the target, inline (the full screenshot is one click away).
      const z = el("div", "confirm-zoom");
      const img = document.createElement("img");
      img.alt = "누를 대상 확대";
      let tries = 0;
      img.onerror = () => { if (tries++ < 8) setTimeout(() => { img.src = shotUrl(ev.zoom) + "&r=" + tries; }, 250); };
      img.src = shotUrl(ev.zoom);
      z.appendChild(img);
      z.onclick = () => openShot(ev.shot || ev.zoom);
      body.after(z);
    }
    $("confirm-err").textContent = "";
    $("confirm-reason").value = "";
    $("confirm-approver").value = "";
    $("reason-wrap").classList.toggle("hidden", !(ev.mode === "gate" && ev.needReason));
    const windowsAuth = ev.approverAuth === "windows";
    $("approver-wrap").classList.toggle("hidden", !(ev.mode === "gate" && ev.fourEyes));
    $("confirm-approver").classList.toggle("hidden", windowsAuth);
    $("fe-word").textContent = ev.fourEyes
      ? (windowsAuth ? `고위험 “${ev.fourEyes}” · 승인 시 Windows 인증 창이 열립니다 — 작업자 ${ev.operator} 외의 승인자가 직접 로그인` : `고위험 “${ev.fourEyes}” · 작업자 ${ev.operator} 외`)
      : "";
    $("btn-approve").textContent = ev.fourEyes && windowsAuth ? "2차 승인자 인증 후 실행" : "승인하고 실행";
    box.classList.remove("hidden");
    $("btn-deny").focus();
    scrollDown();
  }

  function hideConfirm(message) {
    pendingConfirm = null;
    $("confirm").classList.add("hidden");
    if (message) add(el("div", "sys", message));
  }

  async function answer(approved) {
    if (!pendingConfirm) return;
    const id = pendingConfirm.id;
    const reason = $("confirm-reason").value.trim();
    const approver = $("confirm-approver").value.trim();
    if (approved && pendingConfirm.fourEyes && pendingConfirm.approverAuth === "windows") $("confirm-err").textContent = "Windows 인증 창에서 2차 승인자가 로그인하세요…";
    try {
      await api("/api/confirm", { id, approved, reason, approver });
    } catch (e) {
      // e.g. a missing reason or second approver: the dialog stays open
      $("confirm-err").textContent = e.message;
      return;
    }
    hideConfirm(null);
    const who = approved && approver ? ` (2차 승인: ${approver})` : "";
    add(el("div", "log " + (approved ? "" : "warn"), approved ? `승인함${who} — 실행합니다${reason ? " · 사유: " + reason : ""}` : "거부함 — 실행하지 않습니다"));
    input.focus();
  }

  // ---------------------------------------------------------------- commands
  async function run() {
    const text = input.value.trim();
    if (!text) return;
    try {
      await api("/api/say", { text });
      input.value = "";
      hideParams();
      histPos = -1;
    } catch (e) {
      add(el("div", "log error", e.message));
    }
  }

  async function enqueue() {
    const text = input.value.trim();
    if (!text) return;
    try { await api("/api/queue", { text }); input.value = ""; hideParams(); }
    catch (e) { add(el("div", "log error", e.message)); }
  }

  function renderQueue(items, paused) {
    const box = $("queue");
    box.classList.toggle("hidden", items.length === 0);
    box.classList.toggle("paused", !!paused);
    $("queue-title").textContent = paused ? `큐 일시정지 · ${items.length}건 대기` : `대기 중인 명령 ${items.length}건`;
    $("btn-queue-resume").classList.toggle("hidden", !paused);
    $("queue-list").replaceChildren(...items.map((t, i) => {
      const li = el("li", null, t);
      const x = el("button", null, "✕");
      x.title = "큐에서 빼기";
      x.onclick = () => api("/api/queue/remove", { index: i }).catch(() => {});
      li.appendChild(x);
      return li;
    }));
  }

  // ---------------------------------------------------------------- change control
  let pendingPlan = null;
  let mode = {};
  function renderCr() {
    const box = $("cr");
    const inputEl = $("cr-input");
    $("cr-label").textContent = mode.ticketLabel || "변경요청 번호";
    if (document.activeElement !== inputEl) inputEl.value = mode.ticket || "";
    inputEl.classList.toggle("set", !!mode.ticket);
    box.classList.toggle("missing", !!mode.ticketRequired && !mode.ticket);
    const flags = $("cr-flags");
    flags.replaceChildren();
    if (mode.ticketRequired) { const f = el("span", "flag" + (mode.ticket ? "" : " need"), mode.ticket ? "CR 필수 ✓" : "CR 필수"); f.title = "변경 승인에 변경요청 번호가 필요합니다"; flags.appendChild(f); }
    if (mode.requirePlan) { const f = el("span", "flag need", "계획 승인 필수"); f.title = "변경은 📋 계획 → 승인 → 실행으로만 할 수 있습니다"; flags.appendChild(f); }
  }
  async function setTicket() {
    try {
      const r = await api("/api/ticket", { ticket: $("cr-input").value.trim() });
      mode.ticket = r.ticket; renderCr();
      add(el("div", "sys", r.ticket ? `변경요청 번호 ${r.ticket} 적용` : "변경요청 번호를 해제했습니다"));
    } catch (e) { add(el("div", "log error", e.message)); }
  }
  async function requestPlan() {
    const text = input.value.trim();
    if (!text) { input.focus(); return; }
    try { await api("/api/plan", { text }); input.value = ""; hideParams(); }
    catch (e) { add(el("div", "log error", e.message)); }
  }
  function onPlan(ev) {
    const box = $("plan");
    if (ev.state === "writing") {
      pendingPlan = null;
      box.classList.add("writing");
      $("plan-title").textContent = "변경 계획 작성 중 (읽기 전용)";
      $("plan-id").textContent = "";
      $("plan-goal").textContent = ev.goal;
      $("plan-text").textContent = "에이전트가 화면을 조회하며 계획을 쓰고 있습니다. 이 단계에서는 아무것도 변경하지 않습니다.";
      $("plan-meta").textContent = "";
      box.classList.remove("hidden");
      return;
    }
    if (ev.state === "ready" || ev.state === "failed") {
      box.classList.remove("writing");
      pendingPlan = ev.state === "ready" ? ev : null;
      $("plan-title").textContent = ev.state === "ready" ? "변경 계획 — 검토 후 승인" : "변경 계획을 만들지 못했습니다";
      $("plan-id").textContent = ev.id || "";
      $("plan-goal").textContent = "작업: " + (ev.goal || "");
      $("plan-text").textContent = ev.text || "(내용 없음)";
      const meta = $("plan-meta");
      meta.classList.toggle("problem", !!ev.problem);
      meta.textContent = ev.problem ? ev.problem
        : `${ev.steps}단계 · SHA-256 ${String(ev.sha256 || "").slice(0, 16)}… · 승인하면 이 계획만 실행합니다` + (ev.ticketRequired && !mode.ticket ? ` · ${ev.ticketLabel || "변경요청 번호"}를 먼저 입력하세요` : "");
      $("plan-reason-wrap").classList.toggle("hidden", !ev.needReason);
      $("plan-reason").value = ""; $("plan-note").value = ""; $("plan-err").textContent = "";
      $("btn-plan-approve").disabled = ev.state !== "ready";
      box.classList.remove("hidden");
      scrollDown();
      return;
    }
    if (ev.state === "running") {
      box.classList.add("hidden");
      add(el("div", "sys", `승인된 계획 ${ev.id} 실행 시작`));
    } else if (ev.state === "closed") {
      if (!pendingPlan || pendingPlan.id === ev.id) box.classList.add("hidden");
    } else if (ev.state === "done") {
      add(el("div", "sys", `계획 ${ev.id} 실행 ${ev.ok ? "완료" : "미완료"} — 결과서 2.1에 기록됩니다`));
    }
  }
  async function planDecision(kind) {
    if (!pendingPlan) { $("plan").classList.add("hidden"); return; }
    const id = pendingPlan.id;
    try {
      if (kind === "approve") await api("/api/plan/approve", { id, reason: $("plan-reason").value.trim() });
      else {
        const note = kind === "revise" ? $("plan-note").value.trim() : "";
        if (kind === "revise" && !note) { $("plan-err").textContent = "무엇을 고칠지 수정 요청에 적으세요"; $("plan-note").focus(); return; }
        await api("/api/plan/reject", { id, note });
        if (kind === "reject") { $("plan").classList.add("hidden"); add(el("div", "log warn", `계획 ${id} 반려 — 실행하지 않습니다`)); }
      }
      pendingPlan = null;
    } catch (e) { $("plan-err").textContent = e.message; }
  }
  async function buildEvidence() {
    const b = $("btn-evidence");
    b.disabled = true; b.textContent = "만드는 중…";
    try {
      const r = await api("/api/evidence", {});
      add(el("div", "sys", `증적 패키지: ${r.file} (파일 ${r.files}개 · 감사 ${r.auditLines}행 · 스크린샷 ${r.shots}장 · manifest ${String(r.manifestSha256).slice(0, 12)}…)`));
    } catch (e) { add(el("div", "log error", e.message)); }
    finally { b.disabled = false; b.textContent = "증적 패키지 만들기"; }
  }

  function showLogin(on, goal) {
    $("login-card").classList.toggle("hidden", !on);
    $("login-goal").textContent = on && goal ? ` · 멈춘 작업: ${goal}` : "";
    $("login-err").textContent = "";
    if (!on) add(el("div", "sys", "로그인 확인 — 멈췄던 작업을 이어서 합니다"));
  }

  function applyMode(m) {
    mode = Object.assign(mode, m);
    renderCr();
    document.querySelectorAll("#execmode button").forEach((b) => b.setAttribute("aria-checked", String(b.dataset.mode === (mode.execMode || "run"))));
    $("readonly").checked = !!m.readOnly;
    let badge = $("ro-badge");
    if (!badge) { badge = el("span", "pill ro", ""); badge.id = "ro-badge"; stateEl.before(badge); }
    badge.textContent = m.readOnly ? "🔒 읽기 전용" : (m.changeWindowOpen === false ? "변경 창 닫힘" : "");
    badge.title = m.readOnly ? "조회만 합니다: 변경 승인 요청은 자동 거부" : `변경 허용 시간: ${m.changeWindow || "항상"}`;
    badge.classList.toggle("hidden", !badge.textContent);
  }

  // Runbook parameters: {{이름:기본값}} becomes a small form; the command text follows the inputs.
  let template = null;
  function hideParams() { template = null; $("params").classList.add("hidden"); }
  function fillTemplate() {
    if (!template) return;
    const values = {};
    $("params").querySelectorAll("input").forEach((i) => { values[i.dataset.name] = i.value; });
    input.value = template.replace(/\{\{\s*([^}:]+?)\s*(?::([^}]*))?\}\}/g, (_, n, d) => values[n.trim()] || d || "");
  }
  function showParams(text) {
    const params = [...text.matchAll(/\{\{\s*([^}:]+?)\s*(?::([^}]*))?\}\}/g)];
    const box = $("params");
    if (params.length === 0) { hideParams(); input.value = text; return; }
    template = text;
    box.replaceChildren();
    const seen = new Set();
    for (const [, n, d] of params) {
      const name = n.trim();
      if (seen.has(name)) continue;
      seen.add(name);
      box.appendChild(el("label", null, name));
      const i = document.createElement("input");
      i.dataset.name = name;
      i.value = d || "";
      i.oninput = fillTemplate;
      box.appendChild(i);
    }
    box.classList.remove("hidden");
    fillTemplate();
    box.querySelector("input").focus();
    box.querySelector("input").select();
  }

  // History: ↑/↓ in the input, and a list with favourites.
  let history = [], histPos = -1;
  async function loadHistory() {
    try { history = (await api("/api/history")) || []; } catch { history = []; }
  }
  async function openHistory() {
    await loadHistory();
    const list = $("history-list");
    list.replaceChildren(...(history.length ? history.map((h) => {
      const li = el("li");
      const star = el("button", "star" + (h.favorite ? " on" : ""), h.favorite ? "★" : "☆");
      star.title = "즐겨찾기";
      star.onclick = async (e) => { e.stopPropagation(); await api("/api/history/fav", { text: h.text, favorite: !h.favorite }); openHistory(); };
      li.appendChild(star);
      li.appendChild(el("span", "t", h.text));
      li.appendChild(el("span", "m", `${h.lastUsed} · ${h.count}회`));
      li.onclick = () => { hideParams(); input.value = h.text; $("history").classList.add("hidden"); input.focus(); };
      return li;
    }) : [el("li", null, "아직 실행한 명령이 없습니다")]));
    $("history").classList.remove("hidden");
  }

  async function stop() {
    try { await api("/api/stop", {}); } catch (e) { add(el("div", "log error", e.message)); }
  }

  // ---------------------------------------------------------------- voice (internal STT endpoint)
  async function toggleMic() {
    const btn = $("btn-mic");
    if (recorder) { recorder.stop(); return; }
    let stream;
    try { stream = await navigator.mediaDevices.getUserMedia({ audio: true }); }
    catch { add(el("div", "log error", "마이크를 사용할 수 없습니다 (권한 확인)")); return; }
    chunks = [];
    const mime = MediaRecorder.isTypeSupported("audio/webm;codecs=opus") ? "audio/webm;codecs=opus" : "audio/webm";
    recorder = new MediaRecorder(stream, { mimeType: mime });
    recorder.ondataavailable = (e) => { if (e.data.size) chunks.push(e.data); };
    recorder.onstop = async () => {
      stream.getTracks().forEach((t) => t.stop());
      btn.classList.remove("rec");
      const blob = new Blob(chunks, { type: "audio/webm" });
      recorder = null;
      add(el("div", "log", "음성 인식 중…"));
      try {
        const r = await api("/api/stt", blob);
        if (r && r.text) { input.value = r.text; await run(); }
        else add(el("div", "log warn", "인식된 말이 없습니다"));
      } catch (e) { add(el("div", "log error", e.message)); }
    };
    recorder.start();
    btn.classList.add("rec");
    api("/api/warmup", {}).catch(() => {}); // the agent reads the screen while you talk
  }

  // ---------------------------------------------------------------- status / settings
  async function refreshStatus() {
    try { status = await api("/api/status"); } catch (e) { return; }
    $("hotkey-hint") && ($("hotkey-hint").textContent = status.hotkey.replace(/\b\w/g, (c) => c.toUpperCase()));
    $("sub").textContent = `${status.sim ? "시뮬레이터 · " : ""}${status.model} @ ${status.llm}`;
    $("btn-mic").classList.toggle("hidden", !status.stt);
    // console chips
    const nav = $("consoles");
    nav.replaceChildren();
    for (const ep of status.endpoints) {
      const b = el("button", "chip");
      b.title = `${ep.name} — ${ep.host}`;
      b.appendChild(el("span", "k k-" + (KIND_BADGE[ep.kind] ? ep.kind : "other"), KIND_BADGE[ep.kind] || "•"));
      b.appendChild(el("span", null, ep.name));
      b.onclick = async () => { try { await api("/api/open", { index: ep.i }); } catch (e) { add(el("div", "log error", e.message)); } };
      nav.appendChild(b);
    }
    nav.classList.toggle("hidden", status.endpoints.length === 0);
    // runbooks
    const sel = $("runbook");
    const current = sel.value;
    sel.replaceChildren(el("option", null, "런북 선택…"));
    sel.firstChild.value = "";
    const groups = {};
    for (const rb of status.runbooks) (groups[rb.category || "기타"] ||= []).push(rb);
    for (const [cat, list] of Object.entries(groups)) {
      const g = document.createElement("optgroup");
      g.label = cat;
      for (const rb of list) {
        const o = el("option", null, (rb.readOnly ? "" : "✎ ") + rb.name);
        o.value = String(rb.i);
        g.appendChild(o);
      }
      sel.appendChild(g);
    }
    sel.value = current;
    // banner
    const banner = $("banner");
    if (status.errors.length) {
      banner.className = "banner";
      const fix = el("button", "btn run", "설정 열기");
      fix.onclick = openSettings;
      banner.replaceChildren(el("b", null, "설정 오류 — 에이전트가 동작하지 않습니다"), ...status.errors.map((e) => el("div", null, "• " + e)), fix);
    } else if (status.warnings.length) {
      banner.className = "banner warn";
      banner.replaceChildren(el("b", null, "주의"), ...status.warnings.map((e) => el("div", null, "• " + e)));
    } else banner.className = "banner hidden";
    // footer
    const sl = $("status-line");
    sl.replaceChildren(
      el("span", null, `LLM ${status.llm}`),
      el("span", status.keyPresent ? "good" : null, status.keyPresent ? "키 ✓" : "인증 없음"),
      el("span", status.auditFile ? "good" : "bad", status.auditFile ? "감사 ✓" : "감사 ✕"),
      el("span", status.sim ? null : status.hooks ? "good" : "bad", status.sim ? "시뮬레이터" : status.hooks ? "입력 감시 ✓" : "입력 감시 ✕"),
    );
    if (status.recording) sl.appendChild(el("span", "good", "📷 녹화"));
    if (status.syslog) sl.appendChild(el("span", status.syslog.error ? "bad" : "good", status.syslog.error ? "SIEM ✕" : "SIEM ✓"));
    if (status.claudeCode) {
      const cc = el("span", "good", "🤖 Claude Code" + (status.claudeCode.allowChanges ? "" : " (조회·계획)"));
      cc.title = `MCP 연동 켜짐 · 마지막 요청 ${status.claudeCode.lastCall || "없음"}${status.claudeCode.current ? " · 작업 " + status.claudeCode.current : ""} · 스크린샷 ${status.claudeCode.screenshots ? "보냄" : "안 보냄"}`;
      sl.appendChild(cc);
    }
    applyMode(status);
    if (status.loginRequired && $("login-card").classList.contains("hidden")) showLogin(true, "");
    if (status.pendingPlan && (!pendingPlan || pendingPlan.id !== status.pendingPlan.id))
      onPlan(Object.assign({ state: "ready", needReason: status.requireReason, ticketRequired: status.ticketRequired, ticketLabel: status.ticketLabel }, status.pendingPlan));
    renderQueue(status.queue || [], status.queuePaused);
    if (status.supervised) sl.appendChild(el("span", "bad", "감독 모드"));
    // drawer
    const checks = $("checks");
    const items = [
      [status.errors.length === 0, "설정 검사", status.errors.length ? status.errors.join(" / ") : "오류 없음"],
      [true, "LLM 인증", status.keyPresent ? "API 키 (자격 증명 관리자)" : "인증 없음 (키 미사용)"],
      [!!status.auditFile, "감사 로그 (해시 체인)", status.auditFile || "기록 불가"],
      [status.sim || status.hooks, "사용자 개입 감지", status.sim ? "시뮬레이터" : status.hooks ? (status.pointer === "system" ? "마우스 이동·클릭·키보드" : "클릭·휠·키보드 (마우스 이동은 개입 아님)") : "후킹 실패"],
      [true, "포인터", status.pointer === "system" ? "시스템 커서: 에이전트가 마우스를 움직입니다" : "에이전트 커서: 보라색 커서가 대신 움직이고 사용자 마우스는 그대로"],
      [status.sim || status.screenWatch, "화면 변화 감지", status.sim ? "시뮬레이터" : status.screenWatch ? "4fps GDI 감시" : "꺼짐"],
      [!!status.recording, "단계별 스크린샷", status.recording || "꺼짐"],
      [true, "운영 규칙", `${status.readOnly ? "읽기 전용 · " : ""}변경 허용 ${status.changeWindow}${status.changeWindowOpen ? "" : " (지금은 닫힘)"} · 승인 사유 ${status.requireReason ? "필수" : "선택"} · 목표당 ${status.goalTimeoutSec}초/${status.maxActions}동작 제한`],
      [!status.syslog || !status.syslog.error, "SIEM 전송", status.syslog ? `${status.syslog.target} · 전송 ${status.syslog.sent} · 실패 ${status.syslog.failed}${status.syslog.error ? " · " + status.syslog.error : ""}` : "꺼짐 (audit.syslog)"],
      [true, "에이전트", `${STATE_TEXT[status.state] || status.state} · ${status.model}`],
    ];
    checks.replaceChildren(...items.map(([ok, k, v]) => {
      const li = el("li", ok ? "ok" : "bad");
      li.appendChild(el("span", "m", ok ? "✓" : "✕"));
      const t = el("span");
      t.appendChild(el("b", null, k + " "));
      t.appendChild(el("span", null, v));
      li.appendChild(t);
      return li;
    }), ...status.warnings.map((w) => { const li = el("li", "warn"); li.appendChild(el("span", "m", "!")); li.appendChild(el("span", null, w)); return li; }));
    $("hosts").replaceChildren(...status.allowedHosts.map((h) => el("span", null, h)));
    const paths = $("paths");
    paths.replaceChildren();
    for (const [k, v] of [["설정", status.config], ["감사", status.auditDir], ["버전", status.version]]) {
      paths.appendChild(el("dt", null, k));
      paths.appendChild(el("dd", null, v || "—"));
    }
    $("btn-report-dl").href = `/api/report.md?t=${encodeURIComponent(token)}`;
    if (agentState === "starting" && status.state) setState(status.state);
  }

  // ---------------------------------------------------------------- wiring
  $("btn-run").onclick = run;
  $("btn-queue").onclick = enqueue;
  $("btn-plan").onclick = requestPlan;
  $("btn-login-resume").onclick = () => api("/api/login/resume", {}).catch((e) => { $("login-err").textContent = e.message; });
  document.querySelectorAll("#execmode button").forEach((b) => {
    b.onclick = async () => {
      try { await api("/api/execmode", { mode: b.dataset.mode }); mode.execMode = b.dataset.mode; applyMode({}); add(el("div", "sys", { run: "실행 방식: 실행", rehearse: "실행 방식: 🧪 리허설 — 단계를 정하고 대상만 표시합니다 (입력 보내지 않음)", guide: "실행 방식: 🧭 안내 — 눌러야 할 곳을 가리키고 설명합니다" }[b.dataset.mode])); }
      catch (e) { add(el("div", "log error", e.message)); }
    };
  });
  $("btn-plan-approve").onclick = () => planDecision("approve");
  $("btn-plan-reject").onclick = () => planDecision("reject");
  $("btn-plan-revise").onclick = () => planDecision("revise");
  $("btn-evidence").onclick = buildEvidence;
  $("cr-set").onclick = setTicket;
  $("cr-input").addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); setTicket(); } });
  $("btn-queue-clear").onclick = () => api("/api/queue/clear", {}).catch(() => {});
  $("btn-queue-resume").onclick = () => api("/api/queue/resume", {}).catch(() => {});
  $("readonly").onchange = () => api("/api/mode", { readOnly: $("readonly").checked }).catch((e) => add(el("div", "log error", e.message)));
  $("btn-history").onclick = openHistory;
  $("history-close").onclick = () => $("history").classList.add("hidden");
  $("btn-report-open").onclick = () => api("/api/report/open", {}).then((r) => add(el("div", "sys", "보고서: " + r.file))).catch((e) => add(el("div", "log error", e.message)));
  $("btn-timeline-open").onclick = () => api("/api/timeline/open", {}).then((r) => add(el("div", "sys", "타임라인: " + r.file))).catch((e) => add(el("div", "log error", e.message)));
  $("btn-timeline").onclick = () => window.open(`/api/timeline?t=${encodeURIComponent(token)}`, "_blank", "width=1100,height=900");
  $("lb-close").onclick = () => $("lightbox").classList.add("hidden");
  $("lb-prev").onclick = () => { if (shotIndex > 0) openShot(shots[shotIndex - 1]); };
  $("lb-next").onclick = () => { if (shotIndex < shots.length - 1) openShot(shots[shotIndex + 1]); };
  $("btn-stop").onclick = stop;
  $("btn-deny").onclick = () => answer(false);
  $("btn-approve").onclick = () => answer(true);
  $("btn-mic").onclick = toggleMic;
  $("btn-reset").onclick = async () => { try { await api("/api/reset", {}); } catch (e) { add(el("div", "log error", e.message)); } };
  $("btn-settings").onclick = () => { refreshStatus(); $("drawer").classList.remove("hidden"); };
  $("btn-close-drawer").onclick = () => $("drawer").classList.add("hidden");
  $("btn-restart").onclick = async () => {
    $("drawer").classList.add("hidden");
    add(el("div", "sys", "에이전트를 다시 시작합니다…"));
    try { await api("/api/restart", {}); } catch (e) { add(el("div", "log error", e.message)); }
    refreshStatus();
  };
  async function openSettings() {
    try {
      const r = await api("/api/settings/open", {});
      if (!r.opened) window.open(`/settings?t=${encodeURIComponent(token)}`, "_blank", "width=1180,height=900");
    } catch (e) { add(el("div", "log error", e.message)); }
  }
  $("btn-open-settings").onclick = () => { $("drawer").classList.add("hidden"); openSettings(); };
  $("runbook").onchange = () => {
    const rb = status && status.runbooks.find((r) => String(r.i) === $("runbook").value);
    if (!rb) return;
    if (rb.steps && rb.steps.length) {
      // A set: every step goes into the queue in order.
      hideParams();
      (async () => {
        for (const step of rb.steps) {
          try { await api("/api/queue", { text: step }); } catch (e) { add(el("div", "log error", e.message)); break; }
        }
        add(el("div", "sys", `${rb.name}: ${rb.steps.length}개 명령을 차례로 실행합니다`));
      })();
      $("runbook").value = "";
      return;
    }
    showParams(rb.text);
  };
  input.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && (e.ctrlKey || e.metaKey) && e.shiftKey && !e.isComposing) { e.preventDefault(); requestPlan(); return; }
    if (e.key === "Enter" && (e.ctrlKey || e.metaKey) && !e.isComposing) { e.preventDefault(); enqueue(); return; }
    if (e.key === "Enter" && !e.shiftKey && !e.isComposing) { e.preventDefault(); run(); return; }
    // ↑/↓ recall earlier commands while the input is empty or showing a recalled one
    if ((e.key === "ArrowUp" || e.key === "ArrowDown") && (input.value === "" || histPos >= 0) && !e.isComposing) {
      e.preventDefault();
      const go = async () => {
        if (histPos < 0) await loadHistory();
        const plain = history.slice().sort((a, b) => (a.lastUsed < b.lastUsed ? 1 : -1));
        if (!plain.length) return;
        histPos = e.key === "ArrowUp" ? Math.min(histPos + 1, plain.length - 1) : histPos - 1;
        input.value = histPos >= 0 ? plain[histPos].text : "";
      };
      go();
    }
  });
  document.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && !$("history").classList.contains("hidden")) { $("history").classList.add("hidden"); return; }
    if (!$("lightbox").classList.contains("hidden")) {
      if (e.key === "Escape") $("lightbox").classList.add("hidden");
      else if (e.key === "ArrowLeft") $("lb-prev").click();
      else if (e.key === "ArrowRight") $("lb-next").click();
      if (["Escape", "ArrowLeft", "ArrowRight"].includes(e.key)) { e.preventDefault(); return; }
    }
    const inConfirmField = document.activeElement === $("confirm-reason") || document.activeElement === $("confirm-approver");
    // Enter inside the reason/approver fields never answers: approving takes a click on the approve button.
    if (pendingConfirm && inConfirmField && e.key === "Enter") {
      e.preventDefault();
      const next = document.activeElement === $("confirm-reason") && !$("approver-wrap").classList.contains("hidden") ? $("confirm-approver") : $("btn-approve");
      next.focus();
      return;
    }
    if (pendingConfirm && (e.key === "Escape" || (e.key === "Enter" && document.activeElement !== $("btn-approve")))) {
      e.preventDefault();
      answer(false);
    } else if (e.key === "Escape" && agentState === "acting") {
      e.preventDefault();
      stop();
    } else if (e.key === "Escape" && !$("drawer").classList.contains("hidden")) {
      $("drawer").classList.add("hidden");
    }
  });

  function connect() {
    const es = new EventSource("/api/events?t=" + encodeURIComponent(token));
    es.onmessage = (m) => { try { onEvent(JSON.parse(m.data)); } catch (err) { console.error(err); } };
    es.onerror = () => {
      es.close();
      setState("exited");
      setTimeout(connect, 2000);
    };
    es.onopen = () => { feed.querySelectorAll(".item").forEach((n) => n.remove()); shots.length = 0; refreshStatus(); };
  }

  if (!token) {
    add(el("div", "log error", "접근 토큰이 없습니다. 콘솔을 SkydiveVcf.exe로 다시 여세요."));
  } else {
    connect();
    input.focus();
  }
})();
