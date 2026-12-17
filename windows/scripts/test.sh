#!/usr/bin/env bash
# Console tests on Linux/macOS (no Windows needed): Rust core + mock LLM + C# unit and integration tests,
# then a simulator run of the console's HUD API. Usage: windows/scripts/test.sh
set -euo pipefail
WIN="$(cd "$(dirname "$0")/.." && pwd)"
REPO="$(cd "$WIN/.." && pwd)"
PORT="${PORT:-38590}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

echo "== Rust core =="
(cd "$REPO/core" && cargo build --workspace --quiet && cargo test --quiet -p skydive-core 2>&1 | grep -E "^test result" | head -1)

export MOCK_LLM_API_KEY="e2e-dummy-key"
"$REPO/core/target/debug/mock-llm" --host 127.0.0.1 --port "$PORT" 2>/dev/null &
MOCK=$!
trap 'kill $MOCK 2>/dev/null || true; [[ -n "${CONSOLE:-}" ]] && kill $CONSOLE 2>/dev/null || true' EXIT
for _ in $(seq 50); do curl -fs -H "Authorization: Bearer $MOCK_LLM_API_KEY" "http://127.0.0.1:$PORT/v1/models" >/dev/null && break; sleep 0.1; done

echo "== C# build (all projects, warnings as errors) =="
dotnet build "$WIN/OpenSkydive.Vcf.sln" -c Debug -v quiet -nologo | grep -E "error|Build succeeded" | head -5

echo "== C# tests =="
export SKYDIVE_AGENT_PATH="$REPO/core/target/debug/skydive-agent"
export SKYDIVE_TEST_LLM_URL="http://127.0.0.1:$PORT/v1"
export JPEG_TEST_OUT="$(mktemp -t skydive-jpeg-XXXX).jpg"
dotnet run --no-build --project "$WIN/tests/Skydive.Tests"
if python3 -c "import PIL" 2>/dev/null; then
  python3 -c "from PIL import Image; im=Image.open('$JPEG_TEST_OUT'); im.load(); print('  ok    JPEG decodes with Pillow', im.size)"
fi

echo "== console --sim: HUD API end to end =="
CFG="$(mktemp -t skydive-sim-XXXX).json"
python3 - "$WIN" "$PORT" "$CFG" <<'EOF'
import json, sys, re
win, port, out = sys.argv[1:4]
s = "\n".join(l for l in open(f"{win}/config/console.json", encoding="utf-8").read().splitlines() if not l.strip().startswith("//"))
c = json.loads(s)
c["llm"]["baseUrl"] = f"http://127.0.0.1:{port}/v1"
c["profile"] = {"promptFile": f"{win}/profiles/vcf-ans.prompt.md", "riskyWordsFile": f"{win}/profiles/vcf-ans.risky.txt"}
c["audit"]["dir"] = out + ".audit"
c.setdefault("integrations", {})["claudeCode"] = {"enabled": True}
json.dump(c, open(out, "w"), ensure_ascii=False)
EOF
export SKYDIVE_LLM_API_KEY="$MOCK_LLM_API_KEY"
export XDG_DATA_HOME="$CFG.xdg"   # where the console writes its agent link for --mcp
dotnet "$WIN/src/Skydive.Console/bin/Debug/net8.0/SkydiveVcf.dll" --sim --no-hud --port 0 --config "$CFG" > "$CFG.out" 2>&1 &
CONSOLE=$!
for _ in $(seq 50); do grep -q "HUD:" "$CFG.out" && break; sleep 0.1; done
URL="$(grep -o 'http://127.0.0.1:[0-9]*' "$CFG.out" | head -1)"; T="$(grep -o 't=[0-9a-f]*' "$CFG.out" | cut -d= -f2)"
sleep 1
[[ "$(curl -s -o /dev/null -w '%{http_code}' "$URL/api/status")" == "401" ]] && echo "  ok    API refuses calls without the token"
[[ "$(curl -s -o /dev/null -w '%{http_code}' -H "X-Skydive-Token: $T" -H "Origin: http://evil.example" -X POST "$URL/api/stop")" == "403" ]] && echo "  ok    API refuses a foreign Origin"
curl -sN "$URL/api/events?t=$T" > "$CFG.sse" &
SSE=$!
sleep 0.3
curl -s -X POST -H "X-Skydive-Token: $T" -H 'Content-Type: application/json' --data-binary '{"text":"README 열고 뒤로 가서 docs 폴더 열어줘"}' "$URL/api/say" >/dev/null
for _ in $(seq 100); do grep -q '"type":"finished"' "$CFG.sse" && break; sleep 0.1; done
kill $SSE 2>/dev/null || true
grep -q '"type":"finished","' "$CFG.sse" || grep -q '"type":"finished"' "$CFG.sse" && echo "  ok    command ran through the HUD API to the end"
HTML="$(curl -s "$URL/api/timeline?t=$T")"
echo "$HTML" | grep -q "작업 타임라인" && echo "  ok    timeline page: $(echo "$HTML" | grep -o '<img' | wc -l) screenshots in order"
FIRST="$(echo "$HTML" | grep -o 'name=0001_[^&"]*' | head -1 | cut -d= -f2)"
[[ -n "$FIRST" && "$(curl -s -o /dev/null -w '%{http_code}' "$URL/api/shot?name=$FIRST&t=$T")" == "200" ]] && echo "  ok    screenshot served: $FIRST"
[[ "$(curl -s -o /dev/null -w '%{http_code}' "$URL/api/shot?name=..%2F..%2Fconsole.json&t=$T")" == "404" ]] && echo "  ok    no path traversal through /api/shot"
# Claude Code over MCP (stdio): the bridge finds the running console through its link file.
MCP_OUT="$(printf '%s\n' \
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"0"}}}' \
  '{"jsonrpc":"2.0","method":"notifications/initialized"}' \
  '{"jsonrpc":"2.0","id":2,"method":"tools/list"}' \
  '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"skydive_run","arguments":{"task":"뒤로 가서 mac 폴더 열어줘","expected_text":"Package.swift","wait_seconds":45}}}' \
  '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"skydive_run","arguments":{"task":"메모 저장","kind":"change"}}}' \
  | timeout 90 dotnet "$WIN/src/Skydive.Console/bin/Debug/net8.0/SkydiveVcf.dll" --mcp)"
echo "$MCP_OUT" | python3 -c '
import json, sys
r = {m["id"]: m for m in (json.loads(l) for l in sys.stdin if l.strip())}
assert r[1]["result"]["serverInfo"]["name"] == "skydive-vcf"
names = [t["name"] for t in r[2]["result"]["tools"]]
assert "skydive_run" in names and not any("approve" in n for n in names), names
job = json.loads(r[3]["result"]["content"][0]["text"])
assert job["state"] == "completed" and job["verified"] is True, job
assert r[4]["result"]["isError"] and "allowChanges" in r[4]["result"]["content"][0]["text"]
print("  ok    MCP: %d tools, job %s completed and verified on screen (%s), direct change refused" % (len(names), job["job_id"], job["evidence"]))
'

# Change control over the HUD API: ticket -> read-only plan -> approval -> run -> evidence package.
post() { curl -s -o /dev/null -w '%{http_code}' -X POST -H "X-Skydive-Token: $T" -H 'Content-Type: application/json' --data-binary "$2" "$URL$1"; }
curl -sN "$URL/api/events?t=$T" > "$CFG.sse2" &
SSE=$!
sleep 0.3
[[ "$(post /api/ticket '{"ticket":"chg 1; x"}')" == "400" && "$(post /api/ticket '{"ticket":"chg0012345"}')" == "200" ]] && echo "  ok    change request number validated and set"
post /api/plan '{"text":"NSX에 web-seg-02 세그먼트 만들어줘"}' >/dev/null
for _ in $(seq 100); do grep -q '"state":"ready"' "$CFG.sse2" && break; sleep 0.1; done
ev() { python3 -c 'import json,sys
for l in open(sys.argv[1], encoding="utf-8"):
    if not l.startswith("data: "): continue
    e = json.loads(l[6:])
    if e.get("type") == sys.argv[2] and all(str(e.get(k)) == v for k, v in (a.split("=", 1) for a in sys.argv[4:])):
        print(e.get(sys.argv[3], "")); break' "$CFG.sse2" "$@"; }
PLAN="$(ev plan id state=ready)"
[[ -n "$PLAN" ]] && echo "  ok    plan $PLAN written in read-only mode"
[[ "$(post /api/plan/approve "{\"id\":\"$PLAN\",\"reason\":\"\"}")" == "400" ]] && echo "  ok    plan approval needs a reason"
post /api/plan/approve "{\"id\":\"$PLAN\",\"reason\":\"CAB 승인\"}" >/dev/null
for _ in $(seq 100); do grep -q '"type":"confirm"' "$CFG.sse2" && break; sleep 0.1; done
CID="$(ev confirm id planId="$PLAN")"
post /api/confirm "{\"id\":\"$CID\",\"approved\":true,\"reason\":\"계획 단계\",\"approver\":\"kim.second\"}" >/dev/null
for _ in $(seq 100); do grep -q '"state":"done"' "$CFG.sse2" && break; sleep 0.1; done
kill $SSE 2>/dev/null || true
grep -q '"state":"done"' "$CFG.sse2" && echo "  ok    approved plan $PLAN ran (gate confirm $CID answered)"
# Settings screen over the HUD API: load, check, connection test (key / no key), save with backup and audit.
[[ "$(curl -s -o /dev/null -w '%{http_code}' "$URL/settings?t=$T")" == "200" ]] && echo "  ok    settings page served"
CFGJSON="$(curl -s -H "X-Skydive-Token: $T" "$URL/api/config")"
python3 - "$CFGJSON" "$CFG" <<'PY'
import json, sys
m = json.loads(sys.argv[1]); assert m["path"] == sys.argv[2] and m["directWrite"] and "llm" in m["config"], m
d = m["config"]; d["network"]["allowedHosts"] = ["*"]
json.dump({"config": d}, open(sys.argv[2] + ".bad", "w"))
d["network"]["allowedHosts"] = [".vcf.local", "10.0.0.0/8", "127.0.0.1"]; d["llm"]["maxSteps"] = 25
json.dump({"config": d}, open(sys.argv[2] + ".good", "w"))
json.dump({"config": d, "what": "llm", "noKey": True}, open(sys.argv[2] + ".nokey", "w"))
json.dump({"config": d, "what": "llm"}, open(sys.argv[2] + ".key", "w"))
PY
api() { curl -s -X POST -H "X-Skydive-Token: $T" -H 'Content-Type: application/json' --data-binary "@$2" "$URL$1"; }
api /api/config/validate "$CFG.bad" | grep -q 'must not allow every host' && echo "  ok    settings check refuses an allow-everything host list"
[[ "$(curl -s -o /dev/null -w '%{http_code}' -X POST -H "X-Skydive-Token: $T" -H 'Content-Type: application/json' --data-binary "@$CFG.bad" "$URL/api/config/save")" == "400" ]] && echo "  ok    invalid settings are not saved"
api /api/config/test "$CFG.nokey" | grep -q '인증을 요구' && echo "  ok    connection test without a key: server asks for authentication"
api /api/config/test "$CFG.key" | python3 -c 'import json,sys; r=json.load(sys.stdin); assert r["ok"], r; print("  ok    connection test with the key:", r["summary"])'
api /api/config/save "$CFG.good" | python3 -c 'import json,sys; r=json.load(sys.stdin); assert r["saved"] and any(c.startswith("llm.maxSteps") for c in r["changes"]), r; print("  ok    settings saved:", " | ".join(r["changes"]))'
python3 -c 'import json,sys; c=json.load(open(sys.argv[1])); assert c["llm"]["maxSteps"]==25' "$CFG" && ls "$(dirname "$CFG")"/backup/console-*.json >/dev/null && echo "  ok    file rewritten, previous copy in backup/"
grep -q '"config_changed"' "$CFG.audit"/audit-*.jsonl && echo "  ok    settings change in the audit trail"
EVZ="$(curl -s -X POST -H "X-Skydive-Token: $T" "$URL/api/evidence" | python3 -c 'import json,sys; print(json.load(sys.stdin)["file"])')"
AUDIT="$(ls "$CFG.audit"/audit-*.jsonl | head -1)"
kill $CONSOLE; wait $CONSOLE 2>/dev/null || true; CONSOLE=""
dotnet "$WIN/src/Skydive.Console/bin/Debug/net8.0/SkydiveVcf.dll" --verify-evidence "$EVZ" | tail -1 | sed 's/^/  ok    evidence: /'
python3 - "$EVZ" <<'PY'
import sys, zipfile, shutil
src = sys.argv[1]; bad = src.replace(".zip", "-bad.zip")
with zipfile.ZipFile(src) as zi, zipfile.ZipFile(bad, "w") as zo:
    for it in zi.infolist():
        data = zi.read(it.filename)
        if it.filename == "report.md": data = data.replace("CAB".encode(), "XYZ".encode())
        zo.writestr(it, data)
PY
if ! dotnet "$WIN/src/Skydive.Console/bin/Debug/net8.0/SkydiveVcf.dll" --verify-evidence "${EVZ%.zip}-bad.zip" >/dev/null; then echo "  ok    evidence: an edited report.md is caught"; else echo "  FAIL  edited evidence passed"; exit 1; fi
dotnet "$WIN/src/Skydive.Console/bin/Debug/net8.0/SkydiveVcf.dll" --verify-audit "$AUDIT" | sed 's/^/  ok    audit: /'
SHOTS="$(ls -d "$CFG.audit"/shots/*/* | head -1)"
echo "  ok    $(ls "$SHOTS"/*.jpg | wc -l) screenshots + $(ls "$SHOTS"/timeline.html | wc -l) timeline.html in $SHOTS"
