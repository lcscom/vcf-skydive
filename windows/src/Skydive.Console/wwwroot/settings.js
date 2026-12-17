// Skydive VCF Console — settings screen. Every setting of console.json as a form; checks and connection tests run
// on the console against the draft; "저장" writes the file (UAC for the managed copy) and restarts the console.
(() => {
  "use strict";
  const token = new URLSearchParams(location.search).get("t") || "";
  const $ = (id) => document.getElementById(id);
  function el(tag, cls, text) {
    const e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text !== undefined && text !== null) e.textContent = text;
    return e;
  }
  async function api(path, body) {
    const opt = { method: body === undefined ? "GET" : "POST", headers: { "X-Skydive-Token": token } };
    if (body !== undefined) { opt.body = JSON.stringify(body); opt.headers["Content-Type"] = "application/json"; }
    const r = await fetch(path, opt);
    let data = null;
    try { data = await r.json(); } catch { /* empty */ }
    if (!r.ok) { const e = new Error((data && data.error) || `HTTP ${r.status}`); e.data = data; throw e; }
    return data;
  }
  const clone = (o) => JSON.parse(JSON.stringify(o));
  const get = (o, path) => path.split(".").reduce((a, k) => (a == null ? undefined : a[k]), o);
  function set(o, path, v) {
    const ks = path.split(".");
    let a = o;
    for (const k of ks.slice(0, -1)) a = a[k] ??= {};
    a[ks[ks.length - 1]] = v;
  }

  // ---------------------------------------------------------------- schema
  // type: text | int | bool | select | list (one per line) | json
  const SECTIONS = [
    {
      id: "llm", title: "AI 모델 서버", lead: "에이전트가 화면을 읽고 다음 동작을 정하는 LLM입니다. PAIS(Private AI Services)나 vLLM 같은 OpenAI 호환 주소를 넣고 '연결 테스트'로 확인하세요.",
      groups: [
        { title: "연결", fields: [
          { p: "llm.baseUrl", label: "서버 주소", type: "text", ph: "https://pais.example.local/api/v1/compatibility/openai/v1", help: "끝이 /v1 인 OpenAI 호환 주소. PAIS는 모델 엔드포인트 화면의 'OpenAI compatible' 주소를 그대로 붙여 넣으면 됩니다." },
          { p: "llm.api", label: "API 형식", type: "select", options: [["openai", "OpenAI 호환 (/chat/completions)"], ["anthropic", "Anthropic 호환 (/messages)"]] },
          { p: "llm.model", label: "모델 이름", type: "text", models: true, help: "연결 테스트 후 서버의 모델 목록에서 골라도 됩니다." },
          { special: "auth" },
          { special: "llmTest" },
        ] },
        { title: "TLS 인증서 (사내 CA)", fields: [
          { special: "ca" },
          { p: "llm.noProxy", label: "프록시 사용 안 함", type: "bool", help: "켜면 PC에 프록시가 설정돼 있어도 모델 서버에 직접 접속합니다 (내부망 권장)." },
          { p: "llm.allowInsecureHttp", label: "평문 HTTP 허용", type: "bool", help: "https가 아닌 다른 호스트로 화면 내용을 보냅니다. 격리된 망에서만 켜세요." },
        ] },
        { title: "동작", fields: [
          { p: "llm.reasoningEffort", label: "추론 강도", type: "select", options: [["", "서버 기본값"], ["none", "없음 (가장 빠름)"], ["low", "낮음 (권장)"], ["high", "높음"]] },
          { p: "llm.sendScreenshot", label: "스크린샷도 보내기", type: "bool", help: "비전 모델일 때만. 끄면 화면의 텍스트 구조만 보냅니다." },
          { p: "llm.maxSteps", label: "명령당 최대 단계", type: "int", min: 1, max: 200 },
          { p: "llm.maxTokens", label: "응답 최대 토큰", type: "int", min: 64, max: 65536 },
          { p: "llm.contextChars", label: "문맥 최대 글자 수", type: "int", min: 4000 },
          { p: "llm.settleMaxMs", label: "화면 안정 대기 (ms)", type: "int", min: 0, max: 30000 },
          { p: "llm.credentialTarget", label: "키 저장 이름", type: "text", small: "자격 증명 관리자", help: "API 키를 보관하는 Windows 자격 증명 관리자 항목 이름. 보통 바꿀 필요 없습니다." },
        ] },
      ],
    },
    {
      id: "stt", title: "음성 입력", lead: "마이크 버튼으로 말한 명령을 글자로 바꾸는 서버(Whisper 등)입니다. 비워 두면 마이크 버튼이 숨겨집니다. 음성도 내부망 밖으로 나가지 않습니다.",
      groups: [{ fields: [
        { p: "stt.baseUrl", label: "서버 주소", type: "text", ph: "비우면 음성 입력 끔", help: "/audio/transcriptions 를 제공하는 OpenAI 호환 주소." },
        { p: "stt.model", label: "모델 이름", type: "text" },
        { p: "stt.language", label: "언어", type: "select", options: [["ko", "한국어"], ["en", "영어"], ["", "자동"]] },
        { p: "stt.credentialTarget", label: "키 저장 이름", type: "text", help: "비우면 AI 모델 서버와 같은 키(또는 인증 없음)를 씁니다." },
        { special: "sttTest" },
      ] }],
    },
    {
      id: "endpoints", title: "콘솔 바로가기", lead: "HUD 위쪽 버튼으로 여는 vCenter·NSX·Avi 등의 주소입니다. 주소의 호스트는 '네트워크' 탭의 허용 호스트에 들어 있어야 합니다.",
      groups: [{ fields: [{ special: "endpoints" }] }],
    },
    {
      id: "network", title: "네트워크·프로그램", lead: "에이전트가 읽고 조작할 수 있는 웹 주소와 프로그램입니다. 목록 밖은 모두 거부됩니다.",
      groups: [
        { title: "웹 주소", fields: [
          { p: "network.allowedHosts", label: "허용 호스트", type: "list", help: "한 줄에 하나. 예: .vcf.local (하위 도메인 전체), vc01.bank.local, 10.0.0.0/8" },
          { p: "network.blockUnknownBrowserHosts", label: "주소를 못 읽으면 거부", type: "bool" },
          { p: "network.requirePrivateLlm", label: "모델 서버는 내부망만", type: "bool", help: "모델·음성 서버 주소가 사설 IP로만 조회돼야 시작합니다." },
          { p: "network.llmHosts", label: "내부로 인정할 모델 호스트", type: "list", help: "리버스 프록시 등으로 공인 IP가 조회되지만 사내인 호스트." },
        ] },
        { title: "프로그램", fields: [
          { p: "apps.allowedProcesses", label: "조작 허용 프로그램", type: "list", help: "프로세스 이름(.exe 없이). 셸·원격 접속·관리 도구는 이 목록과 무관하게 항상 막힙니다." },
          { p: "apps.browserProcesses", label: "브라우저로 볼 프로그램", type: "list" },
          { p: "apps.extraBlockedProcesses", label: "추가 차단 프로그램", type: "list" },
          { p: "apps.launchers", label: "실행기 (JSON)", type: "json", help: "에이전트가 open_app으로 열 수 있는 프로그램. 'VCF Browser'는 콘솔 바로가기에 씁니다." },
        ] },
      ],
    },
    {
      id: "ops", title: "운영 규칙", lead: "변경 작업의 승인·시간·증적 규칙입니다.",
      groups: [
        { title: "승인", fields: [
          { p: "operations.readOnlyDefault", label: "읽기 전용으로 시작", type: "bool" },
          { p: "operations.requireApprovalReason", label: "승인 사유 필수", type: "bool" },
          { p: "operations.requirePlan", label: "변경은 계획 승인 후에만", type: "bool", help: "변경 명령은 먼저 읽기 전용 계획을 만들고, 사람이 승인한 실행만 변경할 수 있습니다." },
          { p: "ui.confirmEveryAction", label: "모든 동작 확인 (감독 모드)", type: "bool" },
          { p: "operations.fourEyesWords", label: "2차 승인 단어", type: "list", help: "이 단어가 들어간 동작은 두 번째 승인자가 필요합니다." },
          { p: "operations.approverAuth", label: "2차 승인자 확인", type: "select", options: [["windows", "Windows 로그온 (권장)"], ["id", "ID 입력만"]] },
          { p: "operations.approverGroup", label: "2차 승인자 그룹", type: "text", ph: "예: BANK\\VCF-Approvers (비우면 모든 계정)" },
        ] },
        { title: "변경 시간·요청 번호", fields: [
          { p: "operations.changeWindows", label: "변경 허용 시간", type: "list", help: "예: Mon-Fri 22:00-06:00 · Sat 00:00-24:00. 비우면 항상 허용." },
          { p: "operations.changeTicket.required", label: "변경요청 번호 필수", type: "bool" },
          { p: "operations.changeTicket.label", label: "번호 이름", type: "text" },
          { p: "operations.changeTicket.pattern", label: "번호 형식 (정규식)", type: "text", help: "예: ServiceNow ^CHG\\d{7}$" },
        ] },
        { title: "한도", fields: [
          { p: "operations.goalTimeoutSec", label: "명령당 최대 시간 (초)", type: "int", min: 0 },
          { p: "operations.maxActionsPerGoal", label: "명령당 최대 동작 수", type: "int", min: 0 },
          { p: "operations.stopQueueOnFailure", label: "실패하면 대기열 멈춤", type: "bool" },
        ] },
      ],
    },
    {
      id: "audit", title: "기록·감사", lead: "감사 로그(해시 체인), 단계별 스크린샷, SIEM 전송입니다.",
      groups: [
        { title: "감사 로그", fields: [
          { p: "audit.enabled", label: "감사 로그", type: "bool" },
          { p: "audit.dir", label: "폴더", type: "text" },
          { p: "audit.syslog", label: "SIEM 전송", type: "text", ph: "udp://siem.bank.local:514 또는 tcp://…:601 (비우면 끔)" },
          { p: "audit.logTypedText", label: "입력 글자 그대로 기록", type: "bool", help: "끄면 길이만 기록합니다. 암호 칸에는 어떤 경우에도 입력하지 않습니다." },
          { p: "audit.redactPatterns", label: "가림 패턴 (정규식)", type: "list", help: "비우면 기본(주민번호·카드번호·비밀값)을 가립니다." },
        ] },
        { title: "스크린샷", fields: [
          { p: "recording.enabled", label: "단계별 스크린샷", type: "bool" },
          { p: "recording.scope", label: "범위", type: "select", options: [["window", "작업 창만 (HUD 제외)"], ["screen", "전체 화면"]] },
          { p: "recording.beforeEachAction", label: "동작 직전 대상 표시 촬영", type: "bool" },
          { p: "recording.dir", label: "폴더", type: "text", ph: "비우면 감사 폴더 안 shots" },
          { p: "recording.maxWidth", label: "최대 너비 (px)", type: "int", min: 640, max: 3840 },
          { p: "recording.quality", label: "JPEG 품질", type: "int", min: 20, max: 95 },
        ] },
        { title: "화면 변화 감지", fields: [
          { p: "watch.screenWatch", label: "화면 변화 감지", type: "bool" },
          { p: "watch.fps", label: "초당 확인 횟수", type: "int", min: 1, max: 10 },
        ] },
      ],
    },
    {
      id: "claude", title: "Claude Code 연동", lead: "같은 PC의 Claude Code가 MCP로 이 콘솔에 작업을 맡길 수 있게 합니다. 켠 뒤 명령 프롬프트에서 SkydiveVcf.exe --mcp-setup 을 한 번 실행하세요.",
      groups: [{ fields: [
        { p: "integrations.claudeCode.enabled", label: "연동 켜기", type: "bool" },
        { p: "integrations.claudeCode.allowChanges", label: "변경 작업 허용", type: "bool", help: "끄면 조회와 계획만. 변경은 HUD에서 사람이 승인한 계획으로만." },
        { p: "integrations.claudeCode.allowPlans", label: "변경 계획 요청 허용", type: "bool" },
        { p: "integrations.claudeCode.screenshots", label: "스크린샷 전달", type: "bool", help: "켜면 화면 이미지가 Claude 모델로 나갑니다 (내부망 밖)." },
        { p: "integrations.claudeCode.maxJobSec", label: "작업 최대 시간 (초)", type: "int", min: 30 },
      ] }],
    },
    {
      id: "ui", title: "화면", lead: "HUD 창과 에이전트 커서, 프롬프트 프로필입니다.",
      groups: [
        { title: "HUD", fields: [
          { p: "ui.hotkey", label: "불러오기 단축키", type: "text" },
          { p: "ui.alwaysOnTop", label: "항상 위", type: "bool" },
          { p: "ui.width", label: "너비", type: "int", min: 360 },
          { p: "ui.height", label: "높이", type: "int", min: 480 },
          { p: "ui.systemCursor", label: "실제 마우스 커서 사용", type: "bool", help: "끄면(권장) 보라색 에이전트 커서가 따로 움직이고 사용자 마우스는 그대로 둡니다." },
          { p: "ui.browserPath", label: "Edge/Chrome 경로", type: "text", ph: "비우면 자동" },
          { p: "ui.port", label: "HUD 포트", type: "int", min: 0, max: 65535, help: "0이면 빈 포트 자동." },
          { p: "ui.maxElements", label: "화면 요소 최대 수", type: "int", min: 40, max: 1000 },
        ] },
        { title: "프로필", fields: [
          { p: "profile.promptFile", label: "추가 지침 파일", type: "text" },
          { p: "profile.riskyWordsFile", label: "위험 단어 파일", type: "text" },
        ] },
      ],
    },
    {
      id: "runbooks", title: "런북", lead: "HUD의 '런북 선택'에 나오는 명령 모음입니다. {{이름:기본값}} 은 실행할 때 입력받는 값입니다.",
      groups: [{ fields: [{ p: "runbooks", label: "런북 (JSON)", type: "json", help: "[{\"category\":\"…\",\"name\":\"…\",\"readOnly\":true,\"text\":\"…\"}] — steps 배열이 있으면 세트(차례로 실행)." }] }],
    },
    {
      id: "raw", title: "전체 JSON", lead: "고급: console.json 전체를 직접 고칩니다. '적용'을 누르면 위 탭들에 반영됩니다 (저장은 아래 '저장').",
      groups: [{ fields: [{ special: "raw" }] }],
    },
  ];
  const KINDS = [["vcenter", "vCenter"], ["sddc", "SDDC Manager"], ["nsx", "NSX"], ["avi", "Avi"], ["ops", "VCF Operations"], ["automation", "VCF Automation"], ["other", "기타"]];

  // ---------------------------------------------------------------- state
  let meta = null;      // GET /api/config
  let original = null;  // config as loaded
  let draft = null;     // config being edited
  let caPem = "";       // certificate pasted or trusted in this session
  let authMode = "none"; // none | key
  let keyInput = "";
  let keyTouched = false;
  const fieldEls = new Map(); // path → {row, read}

  // ---------------------------------------------------------------- rendering
  function renderNav() {
    const nav = $("nav");
    nav.replaceChildren();
    for (const s of SECTIONS) {
      const b = el("button");
      b.dataset.id = s.id;
      b.appendChild(el("span", null, s.title));
      b.appendChild(el("span", "dot hidden"));
      b.onclick = () => show(s.id);
      nav.appendChild(b);
    }
  }
  function show(id) {
    document.querySelectorAll("section.sec").forEach((s) => s.classList.toggle("active", s.dataset.id === id));
    document.querySelectorAll("#nav button").forEach((b) => b.classList.toggle("active", b.dataset.id === id));
    if (id === "raw") $("raw-text").value = JSON.stringify(draft, null, 2);
    history.replaceState(null, "", `?t=${encodeURIComponent(token)}#${id}`);
  }

  function renderAll() {
    fieldEls.clear();
    const root = $("sections");
    root.replaceChildren();
    for (const s of SECTIONS) {
      const sec = el("section", "sec");
      sec.dataset.id = s.id;
      sec.appendChild(el("h2", null, s.title));
      if (s.lead) sec.appendChild(el("p", "lead", s.lead));
      for (const g of s.groups) {
        const box = el("div", "group");
        if (g.title) box.appendChild(el("h3", null, g.title));
        for (const f of g.fields) box.appendChild(f.special ? SPECIAL[f.special](f) : field(f));
        sec.appendChild(box);
      }
      root.appendChild(sec);
    }
    const want = location.hash.slice(1);
    show(SECTIONS.some((s) => s.id === want) ? want : "llm");
    refreshDirty();
  }

  function field(f) {
    const row = el("div", "field");
    const label = el("label", null, f.label);
    if (f.small) label.appendChild(el("small", null, f.small));
    row.appendChild(label);
    const id = "f-" + f.p.replace(/\./g, "-");
    label.htmlFor = id;
    const v = get(draft, f.p);
    let input, read;
    switch (f.type) {
      case "bool": {
        const w = el("label", "switch");
        input = el("input");
        input.type = "checkbox";
        input.checked = !!v;
        const txt = el("span", null, v ? "켜짐" : "꺼짐");
        input.onchange = () => { txt.textContent = input.checked ? "켜짐" : "꺼짐"; changed(); };
        w.append(input, txt);
        row.appendChild(w);
        read = () => input.checked;
        break;
      }
      case "select": {
        input = el("select");
        const opts = [...f.options];
        if (!opts.some(([k]) => k === (v ?? ""))) opts.push([v ?? "", String(v ?? "")]);
        for (const [k, t] of opts) { const o = el("option", null, t); o.value = k; input.appendChild(o); }
        input.value = v ?? "";
        input.onchange = changed;
        row.appendChild(input);
        read = () => input.value;
        break;
      }
      case "int": {
        input = el("input");
        input.type = "number";
        if (f.min !== undefined) input.min = f.min;
        if (f.max !== undefined) input.max = f.max;
        input.value = v ?? 0;
        input.oninput = changed;
        row.appendChild(input);
        read = () => { const n = parseInt(input.value, 10); return Number.isFinite(n) ? n : 0; };
        break;
      }
      case "list": {
        input = el("textarea");
        input.value = (v || []).join("\n");
        input.rows = Math.min(10, Math.max(3, (v || []).length + 1));
        input.oninput = changed;
        row.appendChild(input);
        read = () => input.value.split(/\r?\n/).map((x) => x.trim()).filter(Boolean);
        break;
      }
      case "json": {
        input = el("textarea", "mono");
        input.spellcheck = false;
        input.value = JSON.stringify(v ?? null, null, 2);
        const err = el("div", "help");
        input.oninput = () => {
          try { JSON.parse(input.value); row.classList.remove("bad"); err.textContent = f.help || ""; changed(); }
          catch (e) { row.classList.add("bad"); err.textContent = "JSON 오류: " + e.message; }
        };
        row.appendChild(input);
        if (f.help) err.textContent = f.help;
        row.appendChild(err);
        read = () => { try { return JSON.parse(input.value); } catch { return get(draft, f.p); } };
        f.help = f.help || "";
        break;
      }
      default: {
        input = el("input");
        input.type = "text";
        input.value = v ?? "";
        input.spellcheck = false;
        if (f.ph) input.placeholder = f.ph;
        input.oninput = changed;
        if (f.models) input.setAttribute("list", "model-list");
        row.appendChild(input);
        read = () => input.value.trim();
      }
    }
    input.id = id;
    if (f.help && f.type !== "json") row.appendChild(el("div", "help", f.help));
    fieldEls.set(f.p, { row, read });
    return row;

    function changed() { set(draft, f.p, read()); refreshDirty(); }
  }

  // ---------------------------------------------------------------- special blocks
  const SPECIAL = {
    auth() {
      const row = el("div", "field");
      row.appendChild(el("label", null, "인증"));
      const box = el("div");
      const seg = el("div", "seg");
      const none = el("button", null, "인증 없음");
      const key = el("button", null, "API 키 사용");
      none.type = key.type = "button";
      seg.append(none, key);
      const keyRow = el("div", "row");
      keyRow.style.marginTop = "8px";
      const inp = el("input");
      inp.type = "password";
      inp.autocomplete = "new-password";
      inp.placeholder = meta.keyPresent ? "저장된 키 있음 — 바꾸려면 새 키 입력" : "API 키 입력";
      inp.oninput = () => { keyInput = inp.value; keyTouched = true; refreshDirty(); };
      keyRow.appendChild(inp);
      const help = el("div", "help");
      const paint = () => {
        none.classList.toggle("on", authMode === "none");
        key.classList.toggle("on", authMode === "key");
        keyRow.classList.toggle("hidden", authMode !== "key");
        help.textContent = authMode === "none"
          ? "PAIS·vLLM이 인증 없이 열려 있으면 이대로 둡니다. 요청에 Authorization 헤더를 넣지 않습니다." + (meta.keyPresent ? " 저장하면 이 PC에 저장된 키를 지웁니다." : "")
          : "키는 console.json이 아니라 Windows 자격 증명 관리자(이 사용자만 읽기)에 저장됩니다.";
      };
      none.onclick = () => { authMode = "none"; keyTouched = true; paint(); refreshDirty(); };
      key.onclick = () => { authMode = "key"; keyTouched = true; paint(); refreshDirty(); };
      paint();
      box.append(seg, keyRow);
      row.append(box, help);
      if (meta.sim) { seg.querySelectorAll("button").forEach((b) => (b.disabled = true)); help.textContent = "시뮬레이터: 키는 SKYDIVE_LLM_API_KEY 환경 변수로만 전달됩니다."; }
      return row;
    },
    llmTest() { return testBlock("llm", "연결 테스트", "주소·인증서·인증·모델 이름을 실제 요청으로 확인합니다 (저장 전 값으로)."); },
    sttTest() { return testBlock("stt", "연결 테스트", "음성 인식 서버의 응답과 모델을 확인합니다."); },
    ca() {
      const row = el("div", "field");
      row.appendChild(el("label", null, "사내 CA 인증서"));
      const box = el("div");
      const cur = el("div", "help");
      cur.style.marginTop = "0";
      const ta = el("textarea", "mono");
      ta.style.minHeight = "110px";
      ta.placeholder = "-----BEGIN CERTIFICATE-----\n… (사내 루트 CA를 붙여 넣거나, 연결 테스트에서 'CA로 신뢰'를 누르세요)";
      ta.value = caPem;
      ta.oninput = () => { caPem = ta.value.trim(); paint(); refreshDirty(); };
      const clear = el("button", "btn small", "인증서 파일 지정 해제");
      clear.type = "button";
      clear.onclick = () => { set(draft, "llm.caFile", ""); caPem = ""; ta.value = ""; paint(); refreshDirty(); };
      const paint = () => {
        const f = get(draft, "llm.caFile");
        cur.textContent = caPem ? `저장하면 ${meta.caPath} 에 보관하고 이 인증서를 신뢰합니다.`
          : f ? `현재: ${f}` : "지정 안 함 — Windows 인증서 저장소의 루트만 신뢰합니다. 사설 인증서 오류가 나면 여기에 사내 루트 CA를 넣으세요.";
        clear.classList.toggle("hidden", !f && !caPem);
      };
      paint();
      SPECIAL.caRefresh = () => { ta.value = caPem; paint(); };
      box.append(cur, ta, clear);
      row.appendChild(box);
      return row;
    },
    endpoints() {
      const wrap = el("div");
      wrap.style.gridColumn = "1 / -1";
      const table = el("table", "eps");
      const head = el("tr");
      for (const h of ["이름", "주소", "종류", ""]) head.appendChild(el("th", null, h));
      table.appendChild(head);
      const list = draft.endpoints;
      list.forEach((ep, i) => {
        const tr = el("tr");
        const name = el("input"); name.type = "text"; name.value = ep.name; name.oninput = () => { ep.name = name.value; refreshDirty(); };
        const url = el("input"); url.type = "text"; url.value = ep.url; url.spellcheck = false; url.placeholder = "https://vc01.bank.local/ui/";
        url.oninput = () => { ep.url = url.value.trim(); refreshDirty(); };
        const kind = el("select");
        for (const [k, t] of KINDS) { const o = el("option", null, t); o.value = k; kind.appendChild(o); }
        kind.value = ep.kind || "other";
        kind.onchange = () => { ep.kind = kind.value; refreshDirty(); };
        const st = el("div", "st");
        const tdName = el("td"); tdName.appendChild(name);
        const tdUrl = el("td"); tdUrl.append(url, st);
        const tdKind = el("td", "k"); tdKind.appendChild(kind);
        const act = el("td", "act");
        const test = el("button", "btn small", "확인"); test.type = "button";
        test.onclick = async () => {
          st.className = "st"; st.textContent = "확인 중…";
          try {
            const r = await api("/api/config/test", { config: draft, what: "console", url: ep.url });
            st.className = "st " + (r.ok ? "ok" : "fail"); st.textContent = (r.ok ? "✓ " : "✕ ") + r.summary;
          } catch (e) { st.className = "st fail"; st.textContent = "✕ " + e.message; }
        };
        const up = el("button", "btn small", "↑"); up.type = "button"; up.disabled = i === 0;
        up.onclick = () => { [list[i - 1], list[i]] = [list[i], list[i - 1]]; rerender("endpoints"); };
        const del = el("button", "btn small danger", "삭제"); del.type = "button";
        del.onclick = () => { list.splice(i, 1); rerender("endpoints"); };
        act.append(test, up, del);
        tr.append(tdName, tdUrl, tdKind, act);
        table.appendChild(tr);
      });
      const add = el("button", "btn", "+ 바로가기 추가");
      add.type = "button";
      add.style.margin = "10px 0";
      add.onclick = () => { list.push({ name: "", url: "https://", kind: "vcenter" }); rerender("endpoints"); };
      const hint = el("div", "help");
      hint.textContent = "'확인'은 이 PC에서 허용 목록·DNS·포트 연결만 봅니다. 콘솔의 인증서는 브라우저가 확인합니다.";
      wrap.append(table, add, hint);
      return wrap;
    },
    raw() {
      const wrap = el("div");
      wrap.style.gridColumn = "1 / -1";
      wrap.style.padding = "12px 0";
      const ta = el("textarea", "mono");
      ta.id = "raw-text";
      ta.spellcheck = false;
      ta.style.minHeight = "520px";
      const msg = el("div", "help");
      const apply = el("button", "btn", "적용");
      apply.type = "button";
      apply.style.marginTop = "8px";
      apply.onclick = () => {
        try {
          const v = JSON.parse(ta.value);
          if (typeof v !== "object" || Array.isArray(v) || !v) throw new Error("객체가 아닙니다");
          draft = v;
          renderAll();
          show("raw");
          msg.textContent = "적용했습니다. 저장하려면 아래 '저장'을 누르세요.";
        } catch (e) { msg.textContent = "JSON 오류: " + e.message; }
      };
      wrap.append(ta, apply, msg);
      return wrap;
    },
  };

  function testBlock(what, label, help) {
    const row = el("div", "field");
    row.appendChild(el("label", null, ""));
    const box = el("div");
    const btn = el("button", "btn", label);
    btn.type = "button";
    const out = el("div", "result hidden");
    btn.onclick = async () => {
      btn.disabled = true;
      out.className = "result";
      out.replaceChildren(el("div", "sum", "확인 중…"));
      try {
        const body = { config: draft, what, caPem: caPem || null };
        if (what === "llm") {
          if (authMode === "none") body.noKey = true;
          else if (keyInput) body.key = keyInput;
        }
        const r = await api("/api/config/test", body);
        renderResult(out, r, what);
      } catch (e) {
        out.className = "result fail";
        out.replaceChildren(el("div", "sum", "✕ " + e.message));
      }
      btn.disabled = false;
    };
    box.append(el("div", "row", null), out);
    box.firstChild.append(btn, el("span", "muted", help));
    row.appendChild(box);
    return row;
  }

  function renderResult(out, r, what) {
    out.className = "result " + (r.ok ? "ok" : "fail");
    out.replaceChildren(el("div", "sum", (r.ok ? "✓ " : "✕ ") + r.summary + (r.ms ? `  (${r.ms} ms)` : "")));
    if (r.steps && r.steps.length) {
      const ul = el("ul");
      for (const s of r.steps) ul.appendChild(el("li", null, s));
      out.appendChild(ul);
    }
    if (r.models && r.models.length) {
      const p = what === "stt" ? "stt.model" : "llm.model";
      out.appendChild(el("div", "muted", "서버의 모델 — 눌러서 선택:"));
      const box = el("div", "models");
      for (const m of r.models) {
        const b = el("button", get(draft, p) === m ? "on" : null, m);
        b.type = "button";
        b.onclick = () => { set(draft, p, m); rerender(what === "stt" ? "stt" : "llm"); };
        box.appendChild(b);
      }
      out.appendChild(box);
      const dl = $("model-list");
      dl.replaceChildren(...r.models.map((m) => { const o = el("option"); o.value = m; return o; }));
    }
    if (r.certificate) {
      const c = r.certificate;
      const box = el("div", "cert");
      box.appendChild(el("b", null, c.isRoot ? "서버가 보낸 루트 인증서" : "서버가 보낸 최상위 인증서 (루트 아님 — 가능하면 사내 루트 CA를 직접 붙여 넣으세요)"));
      const dl = el("dl");
      for (const [k, v] of [["주체", c.subject], ["발급자", c.issuer], ["서버", c.server], ["만료", c.notAfter], ["SHA-256", c.sha256]]) {
        dl.append(el("dt", null, k), el("dd", k === "SHA-256" ? "mono" : null, v));
      }
      box.appendChild(dl);
      box.appendChild(el("div", "muted", "지문(SHA-256)이 사내 PKI 담당자가 알려준 값과 같은지 확인한 뒤 신뢰하세요."));
      const trust = el("button", "btn primary", "CA로 신뢰 (저장 시 반영)");
      trust.type = "button";
      trust.style.marginTop = "8px";
      trust.onclick = () => {
        caPem = c.pem.trim();
        SPECIAL.caRefresh && SPECIAL.caRefresh();
        trust.disabled = true;
        trust.textContent = "추가됨 — 다시 연결 테스트를 눌러 확인하세요";
        refreshDirty();
      };
      box.appendChild(trust);
      out.appendChild(box);
    }
  }

  function rerender(sectionId) {
    const scroll = $("main").scrollTop;
    renderAll();
    show(sectionId);
    $("main").scrollTop = scroll;
  }

  // ---------------------------------------------------------------- dirty state
  function keyChange() {
    if (meta.sim || !keyTouched) return null;
    if (authMode === "none") return meta.keyPresent ? "delete" : null;
    return keyInput ? "set" : null;
  }
  function refreshDirty() {
    const cfgChanged = JSON.stringify(draft) !== JSON.stringify(original) || !!caPem;
    const kc = keyChange();
    for (const [p, { row }] of fieldEls) row.classList.toggle("changed", JSON.stringify(get(draft, p)) !== JSON.stringify(get(original, p)));
    const n = [...fieldEls.keys()].filter((p) => JSON.stringify(get(draft, p)) !== JSON.stringify(get(original, p))).length
      + (JSON.stringify(draft.endpoints) !== JSON.stringify(original.endpoints) ? 1 : 0) + (caPem ? 1 : 0) + (kc ? 1 : 0);
    const dirty = cfgChanged || !!kc;
    $("bar-msg").textContent = dirty ? `바뀐 항목 ${n}개 — 저장해야 적용됩니다` : "변경 없음";
    $("bar-msg").className = "bar-left" + (dirty ? " dirty" : "");
    $("btn-save").disabled = !dirty;
    $("btn-revert").disabled = !dirty;
    return dirty;
  }

  // ---------------------------------------------------------------- check & save
  function modal(title, body, actions) {
    $("modal-title").textContent = title;
    $("modal-body").replaceChildren(...body);
    $("modal-actions").replaceChildren(...actions);
    $("modal").classList.remove("hidden");
  }
  const closeModal = () => $("modal").classList.add("hidden");
  function button(text, cls, fn) { const b = el("button", "btn " + (cls || ""), text); b.onclick = fn; return b; }
  function list(items, cls) { const ul = el("ul", cls); for (const i of items) ul.appendChild(el("li", null, i)); return ul; }

  async function validate() {
    return api("/api/config/validate", { config: draft, caPem: caPem || null });
  }
  function markSections(errors, warnings) {
    for (const b of document.querySelectorAll("#nav button")) {
      const id = b.dataset.id;
      const prefixes = { llm: ["llm."], stt: ["stt."], endpoints: ["콘솔 바로가기"], network: ["network.", "apps."], ops: ["operations."], audit: ["audit.", "recording."], ui: ["ui.", "profile."], runbooks: ["runbooks"] }[id] || [];
      const hit = (arr) => arr.some((e) => prefixes.some((p) => e.startsWith(p) || e.includes(" " + p)));
      const dot = b.querySelector(".dot");
      dot.className = "dot" + (hit(errors) ? " err" : hit(warnings) ? "" : " hidden");
    }
  }

  $("btn-check").onclick = async () => {
    try {
      const r = await validate();
      markSections(r.errors, r.warnings);
      const body = [];
      if (!r.errors.length && !r.warnings.length) body.push(el("p", null, "✓ 설정 오류가 없습니다."));
      if (r.errors.length) { body.push(el("b", null, "오류")); const ul = list(r.errors); ul.querySelectorAll("li").forEach((l) => (l.className = "err")); body.push(ul); }
      if (r.warnings.length) { body.push(el("b", null, "주의")); const ul = list(r.warnings); ul.querySelectorAll("li").forEach((l) => (l.className = "warn")); body.push(ul); }
      body.push(el("p", "muted", "모델 서버 접속까지 확인하려면 'AI 모델 서버'의 연결 테스트를 누르세요."));
      modal("설정 검사", body, [button("닫기", "primary", closeModal)]);
    } catch (e) { modal("설정 검사", [el("p", null, e.message)], [button("닫기", "", closeModal)]); }
  };

  $("btn-revert").onclick = () => {
    draft = clone(original);
    caPem = "";
    keyInput = "";
    keyTouched = false;
    authMode = meta.keyPresent ? "key" : "none";
    renderAll();
  };

  $("btn-save").onclick = async () => {
    let r;
    try { r = await validate(); } catch (e) { modal("저장", [el("p", null, e.message)], [button("닫기", "", closeModal)]); return; }
    markSections(r.errors, r.warnings);
    const kc = keyChange();
    const body = [];
    if (r.errors.length) {
      body.push(el("p", null, "오류를 고쳐야 저장할 수 있습니다."));
      const ul = list(r.errors); ul.querySelectorAll("li").forEach((l) => (l.className = "err")); body.push(ul);
      modal("저장할 수 없습니다", body, [button("닫기", "primary", closeModal)]);
      return;
    }
    const changes = [...r.changes];
    if (caPem) changes.push(`llm.caFile ← 사내 CA 인증서 저장 (${meta.caPath})`);
    if (kc === "set") changes.push("API 키 저장 (자격 증명 관리자)");
    if (kc === "delete") changes.push("저장된 API 키 삭제 (인증 없음)");
    body.push(el("b", null, `바뀌는 항목 ${changes.length}개`));
    body.push(list(changes, "changes"));
    if (r.warnings.length) { body.push(el("b", null, "주의")); const ul = list(r.warnings); ul.querySelectorAll("li").forEach((l) => (l.className = "warn")); body.push(ul); }
    const cfgChanged = r.changes.length > 0 || !!caPem;
    if (cfgChanged && !meta.directWrite)
      body.push(el("p", "muted", "관리 설정 파일은 관리자만 바꿀 수 있습니다. '저장'을 누르면 Windows 관리자 승인(UAC) 창이 뜹니다."));
    if (cfgChanged && !meta.sim) body.push(el("p", "muted", "저장하면 콘솔이 새 설정으로 다시 시작합니다 (이 창과 HUD가 닫혔다 열립니다)."));
    body.push(el("p", "muted", "변경 내용은 감사 로그에 기록되고, 이전 파일은 backup 폴더에 보관됩니다."));
    modal("설정 저장", body, [button("취소", "", closeModal), button("저장", "primary", () => doSave(kc, cfgChanged))]);
  };

  async function doSave(kc, cfgChanged) {
    modal("저장 중…", [el("p", null, cfgChanged && !meta.directWrite ? "관리자 승인(UAC) 창을 확인하세요…" : "저장하고 있습니다…")], []);
    try {
      if (kc) await api("/api/key", { key: kc === "set" ? keyInput : "" });
      let res = null;
      if (cfgChanged) res = await api("/api/config/save", { config: draft, caPem: caPem || null });
      keyInput = ""; keyTouched = false;
      if (res && res.restarting) {
        window.onbeforeunload = null;
        modal("저장했습니다", [el("p", null, "콘솔을 새 설정으로 다시 시작합니다. 잠시 후 HUD가 다시 열립니다."), list(res.changes, "changes")], []);
        return;
      }
      await load();
      modal("저장했습니다", [el("p", null, res ? `${res.path} 에 저장했습니다.` : "API 키 설정을 바꾸고 에이전트를 다시 시작했습니다.")].concat(res && res.changes.length ? [list(res.changes, "changes")] : []),
        [button("닫기", "primary", closeModal)]);
    } catch (e) {
      const body = [el("p", null, e.message)];
      if (e.data && e.data.errors) { const ul = list(e.data.errors); ul.querySelectorAll("li").forEach((l) => (l.className = "err")); body.push(ul); }
      modal("저장하지 못했습니다", body, [button("닫기", "primary", closeModal)]);
    }
  }

  window.onbeforeunload = (e) => { if (draft && refreshDirty()) { e.preventDefault(); e.returnValue = ""; } };
  document.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && !$("modal").classList.contains("hidden") && $("modal-actions").children.length) closeModal();
    if ((e.ctrlKey || e.metaKey) && e.key === "s") { e.preventDefault(); if (!$("btn-save").disabled) $("btn-save").click(); }
  });

  // ---------------------------------------------------------------- load
  async function load() {
    meta = await api("/api/config");
    original = meta.config;
    draft = clone(original);
    caPem = "";
    authMode = meta.keyPresent ? "key" : "none";
    $("path").textContent = meta.path + (meta.directWrite ? "" : "  ·  관리자 승인(UAC)으로 저장");
    const hs = $("head-status");
    hs.replaceChildren();
    const errs = (meta.running && meta.running.errors) || [];
    hs.appendChild(el("span", "tag " + (errs.length ? "bad" : "good"), errs.length ? `현재 설정 오류 ${errs.length}건` : "현재 설정 정상"));
    hs.appendChild(el("span", "tag", meta.keyPresent ? "API 키 저장됨" : "인증 없음 (키 미사용)"));
    if (meta.sim) hs.appendChild(el("span", "tag warn", "시뮬레이터"));
    const notice = $("notice");
    if (errs.length) {
      notice.className = "notice err";
      notice.replaceChildren(el("b", null, "지금 콘솔은 아래 설정 오류 때문에 명령을 실행하지 못합니다. 고친 뒤 저장하세요."), list(errs));
    } else notice.className = "notice hidden";
    renderAll();
  }

  const dl = document.createElement("datalist");
  dl.id = "model-list";
  document.body.appendChild(dl);
  renderNav();
  load().catch((e) => { $("path").textContent = "설정을 불러오지 못했습니다: " + e.message; });
})();
