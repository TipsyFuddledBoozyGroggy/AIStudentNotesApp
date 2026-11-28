#!/usr/bin/env bash
# Case tests for infra/local/tls-proxy.mjs (GLS-01 review R2): the local TLS front must APPEND the connecting client's address to
# X-Forwarded-For, keeping what the client sent to its left, on plain requests and on WebSocket upgrades, as Azure's ingress does.
# Node, openssl and curl only; no network beyond 127.0.0.1.
#   bash infra/scripts/tests/tls-proxy-cases.sh
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
proxy="$here/../../local/tls-proxy.mjs"
for tool in node openssl curl; do command -v "$tool" > /dev/null || { echo "tls-proxy-cases.sh needs $tool"; exit 1; }; done
work="$(mktemp -d)"
echo_pid=""; proxy_pid=""
cleanup() { [ -z "$proxy_pid" ] || kill "$proxy_pid" 2>/dev/null; [ -z "$echo_pid" ] || kill "$echo_pid" 2>/dev/null; rm -rf "$work"; }
trap cleanup EXIT
pass=0; fail=0
echo_port="${TLS_CASES_ECHO_PORT:-18301}"; listen_port="${TLS_CASES_LISTEN_PORT:-18302}"

openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=localhost" -keyout "$work/tls-key.pem" -out "$work/tls-cert.pem" 2>/dev/null \
  || { echo "could not create the throwaway certificate"; exit 1; }

# The upstream: answers every request with the X-Forwarded-For it received, and an upgrade with it in a response header.
cat > "$work/echo.mjs" <<'JS'
import http from "node:http";
const s = http.createServer((req, res) => { res.writeHead(200, { "Content-Type": "text/plain" }); res.end(req.headers["x-forwarded-for"] ?? "<none>"); });
s.on("upgrade", (req, socket) => { socket.end(`HTTP/1.1 101 Switching Protocols\r\nX-Seen-For: ${req.headers["x-forwarded-for"] ?? "<none>"}\r\n\r\n`); });
s.listen(Number(process.argv[2]), "127.0.0.1");
JS
node "$work/echo.mjs" "$echo_port" & echo_pid=$!
TARGET_HOST=127.0.0.1 TARGET_PORT="$echo_port" LISTEN_PORT="$listen_port" TLS_DIR="$work" node "$proxy" > "$work/proxy.log" 2>&1 & proxy_pid=$!
for _ in $(seq 1 50); do
  curl -sk -o /dev/null "https://127.0.0.1:${listen_port}/" 2>/dev/null && break
  sleep 0.1
done

check() { # name, want, got
  if [ "$3" = "$2" ]; then pass=$((pass + 1)); echo "ok    $1"; else fail=$((fail + 1)); echo "FAIL  $1: got '$3', wanted '$2'"; fi
}
get() { curl -sk --max-time 5 "$@" "https://127.0.0.1:${listen_port}/x"; }
# A raw upgrade over TLS; prints the X-Seen-For header the upstream answered with.
upgrade() { # extra header lines, each "Name: value"
  node -e '
    const tls = require("node:tls");
    const extra = process.argv.slice(1); // with -e there is no script path in argv
    const s = tls.connect({ host: "127.0.0.1", port: Number(process.env.P), rejectUnauthorized: false }, () => {
      s.write(["GET /hubs/x HTTP/1.1", "Host: localhost", "Connection: Upgrade", "Upgrade: websocket", ...extra].join("\r\n") + "\r\n\r\n");
    });
    let data = "";
    s.on("data", (d) => (data += d));
    s.on("end", () => { const m = data.match(/^X-Seen-For: (.*)$/mi); console.log(m ? m[1].trim() : "<no answer>"); });
    setTimeout(() => { console.log("<timeout>"); process.exit(0); }, 4000).unref();
  ' "$@"
}

check "no header: the client's address alone"            "127.0.0.1"                          "$(get)"
check "a fake entry is kept and the client appended"     "198.51.100.7, 127.0.0.1"           "$(get -H 'X-Forwarded-For: 198.51.100.7')"
check "two header lines: both kept, client last"         "198.51.100.7, 203.0.113.8, 127.0.0.1" "$(get -H 'X-Forwarded-For: 198.51.100.7' -H 'X-Forwarded-For: 203.0.113.8')"
check "upgrade, no header: the client's address alone"   "127.0.0.1"                          "$(P="$listen_port" upgrade)"
check "upgrade, a fake entry is kept, client appended"   "198.51.100.7, 127.0.0.1"           "$(P="$listen_port" upgrade 'X-Forwarded-For: 198.51.100.7')"
check "upgrade, two header lines: one line, client last" "198.51.100.7, 203.0.113.8, 127.0.0.1" "$(P="$listen_port" upgrade 'X-Forwarded-For: 198.51.100.7' 'x-forwarded-for: 203.0.113.8')"

echo ""
echo "tls-proxy cases: $pass passed, $fail failed"
[ "$fail" -eq 0 ]
