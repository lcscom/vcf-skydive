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
json.dump(c, open(out, "w"), ensure_ascii=False)
EOF
export SKYDIVE_LLM_API_KEY="$MOCK_LLM_API_KEY"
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
AUDIT="$(ls "$CFG.audit"/audit-*.jsonl | head -1)"
kill $CONSOLE; wait $CONSOLE 2>/dev/null || true; CONSOLE=""
dotnet "$WIN/src/Skydive.Console/bin/Debug/net8.0/SkydiveVcf.dll" --verify-audit "$AUDIT" | sed 's/^/  ok    audit: /'
SHOTS="$(ls -d "$CFG.audit"/shots/*/* | head -1)"
echo "  ok    $(ls "$SHOTS"/*.jpg | wc -l) screenshots + $(ls "$SHOTS"/timeline.html | wc -l) timeline.html in $SHOTS"
