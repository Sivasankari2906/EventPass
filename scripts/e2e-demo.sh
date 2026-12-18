#!/usr/bin/env bash
# End-to-end demo with curl and cookie jars against a REAL running server (127.0.0.1 only, temp SQLite DB).
# This is not a browser test. Secrets are never printed:
#   EventPass__SeedPassword  password of the three demo users (random if unset)
#   EventPass__JwtKey        scanner JWT signing key (random if unset)
set -euo pipefail
cd "$(dirname "$0")/.."

PORT="${PORT:-5288}"
BASE="http://127.0.0.1:${PORT}"
WORK="$(mktemp -d)"
LOG="$WORK/server.log"
# Random values are generated only if the caller did not supply them.
export EventPass__SeedPassword="${EventPass__SeedPassword:-$(openssl rand -base64 18 | tr -d '/+=' | cut -c1-16)Aa1!x}"
export EventPass__JwtKey="${EventPass__JwtKey:-$(openssl rand -base64 48)}"
export EventPass__DbPath="$WORK/demo.db"
export ASPNETCORE_ENVIRONMENT=Development
export ASPNETCORE_URLS="$BASE"          # loopback only
export DOTNET_CLI_TELEMETRY_OPTOUT=1
SEED="$EventPass__SeedPassword"

dotnet build src/EventPass.Web -c Debug -v q --nologo >/dev/null
dotnet src/EventPass.Web/bin/Debug/net11.0/EventPass.Web.dll >"$LOG" 2>&1 &
SERVER=$!
trap 'kill $SERVER 2>/dev/null || true; wait $SERVER 2>/dev/null || true; rm -rf "$WORK"' EXIT

for _ in $(seq 1 60); do curl -fs "$BASE/health" >/dev/null 2>&1 && break; sleep 0.5; done
step() { printf '\n== %s\n' "$*"; }
csrf() { curl -s -b "$1" -c "$1" "$BASE$2" | sed -n 's/.*name="__RequestVerificationToken"[^>]*value="\([^"]*\)".*/\1/p' | head -1; }
code() { curl -s -o /dev/null -w '%{http_code}' "$@"; }
login() { # jar email
  local t; t="$(csrf "$1" /account/login)"
  curl -s -o /dev/null -w 'login %{http_code} -> %{redirect_url}\n' -b "$1" -c "$1" --data-urlencode "__RequestVerificationToken=$t" \
    --data-urlencode "Email=$2" --data-urlencode "Password=$SEED" "$BASE/account/login"
}
post() { # jar path [data...]  (token fetched from tokenpage = $TOKENPAGE or the path)
  local jar="$1" path="$2"; shift 2
  local t; t="$(csrf "$jar" "${TOKENPAGE:-$path}")"
  curl -s -o /dev/null -w "POST $path -> %{http_code} %{redirect_url}\n" -b "$jar" -c "$jar" --data-urlencode "__RequestVerificationToken=$t" "$@" "$BASE$path"
}
nowplus() { date -u -v+"$1" +%Y-%m-%dT%H:%M 2>/dev/null || date -u -d "+$2" +%Y-%m-%dT%H:%M; }

step "health"
curl -s -w ' [%{http_code}]\n' "$BASE/health"

step "stage-1 holes: anonymous POST /api/orders, anonymous /api/checkin, anonymous QR"
echo "POST /api/orders -> $(code -X POST -H 'Content-Type: application/json' -d '{"ticketTypeId":1,"quantity":1}' "$BASE/api/orders")"
echo "POST /api/checkin (no token) -> $(code -X POST -H 'Content-Type: application/json' -d '{"publicId":"AAAAAAAAAAAAAAAAAAAAAA","eventId":1}' "$BASE/api/checkin")"
echo "GET qr.png (no login) -> $(code "$BASE/tickets/AAAAAAAAAAAAAAAAAAAAAA/qr.png")"

step "organiser logs in, creates an event starting in 1 hour, adds a ticket type, publishes"
ORG="$WORK/org.jar"; ATT="$WORK/att.jar"; DOOR="$WORK/door.jar"
login "$ORG" organiser@eventpass.test
NAME="Live Demo $(date +%s)"
START="$(nowplus 1H '1 hour')"; END="$(nowplus 4H '4 hours')"
TOKENPAGE=/organiser/events/create post "$ORG" /organiser/events/create --data-urlencode "Name=$NAME" --data-urlencode "Venue=Main Hall" \
  --data-urlencode "Description=curl demo" --data-urlencode "TimeZoneId=UTC" --data-urlencode "StartLocal=$START" --data-urlencode "EndLocal=$END"
EID="$(curl -s -b "$ORG" "$BASE/organiser/events" | grep -o '/organiser/events/[0-9]*/edit' | grep -o '[0-9]*' | sort -n | tail -1)"
echo "event id: $EID"
TOKENPAGE="/organiser/events/$EID/tickets" post "$ORG" "/organiser/events/$EID/tickets" --data-urlencode "Name=General" --data-urlencode "Price=15.00" --data-urlencode "Capacity=5"
TOKENPAGE=/organiser/events post "$ORG" "/organiser/events/$EID/publish"
read -r SLUG TID < <(curl -s "$BASE/api/events" | python3 -c "import sys,json; e=[x for x in json.load(sys.stdin) if x['id']==$EID][0]; print(e['slug'], e['ticketTypes'][0]['id'])")
echo "slug: $SLUG, ticket type id: $TID"

step "attendee: live total (public JSON), then checkout (demo payment)"
curl -s "$BASE/e/$SLUG/quote?qty%5B$TID%5D=2"; echo
login "$ATT" attendee@eventpass.test
KEY="$(python3 -c 'import uuid;print(uuid.uuid4())')"
TOKENPAGE="/e/$SLUG" post "$ATT" "/e/$SLUG/checkout" --data-urlencode "key=$KEY" --data-urlencode "qty[$TID]=2"
echo "same key again (idempotent, expect same redirect):"
TOKENPAGE="/e/$SLUG" post "$ATT" "/e/$SLUG/checkout" --data-urlencode "key=$KEY" --data-urlencode "qty[$TID]=2"
echo "11 tickets (expect 400):"
TOKENPAGE="/e/$SLUG" post "$ATT" "/e/$SLUG/checkout" --data-urlencode "key=$(python3 -c 'import uuid;print(uuid.uuid4())')" --data-urlencode "qty[$TID]=11"
curl -s -b "$ATT" "$BASE/orders/$KEY" | grep -o 'Order confirmed\|simulated payment[^<]*' | head -2

step "my tickets + QR"
IDS=($(curl -s -b "$ATT" "$BASE/my/tickets" | grep -o '/tickets/[A-Za-z0-9_-]\{22\}/qr.png' | sort -u | cut -d/ -f3))
echo "tickets shown: ${#IDS[@]}"
T1="${IDS[0]}"; T2="${IDS[1]}"
curl -s -b "$ATT" -o "$WORK/t1.png" -w 'attendee QR: %{http_code} %{content_type} %{size_download} bytes\n' "$BASE/tickets/$T1/qr.png"
head -c 8 "$WORK/t1.png" | od -An -tx1
curl -s -b "$ORG" -o /dev/null -w 'organiser of the event QR: %{http_code}\n' "$BASE/tickets/$T1/qr.png"
echo "anonymous QR: $(code "$BASE/tickets/$T1/qr.png")"

step "door staff: cookie login -> 10 minute JWT -> POST /api/checkin with Bearer"
login "$DOOR" door@eventpass.test
CT="$(csrf "$DOOR" /scan)"
JWT="$(curl -s -b "$DOOR" -c "$DOOR" -X POST -H "RequestVerificationToken: $CT" "$BASE/scan/token" | python3 -c 'import sys,json; d=json.load(sys.stdin); print(d["token"])')"
echo "token received (${#JWT} chars, not printed)"
checkin() { curl -s -w ' [%{http_code}]\n' -X POST -H "Authorization: Bearer $JWT" -H 'Content-Type: application/json' -d "{\"publicId\":\"$1\",\"eventId\":$EID}" "$BASE/api/checkin"; }
echo "scan 1:"; checkin "$T1"
echo "scan 2 (same ticket):"; checkin "$T1"
curl -s -o /dev/null -w 'no token: %{http_code}\n' -X POST -H 'Content-Type: application/json' -d "{\"publicId\":\"$T1\",\"eventId\":$EID}" "$BASE/api/checkin"
curl -s -o /dev/null -w 'attendee cookie only: %{http_code}\n' -b "$ATT" -X POST -H 'Content-Type: application/json' -d "{\"publicId\":\"$T1\",\"eventId\":$EID}" "$BASE/api/checkin"
echo "other event id 1 (seed 'Demo Concert', same organiser, outside window):"
curl -s -w ' [%{http_code}]\n' -X POST -H "Authorization: Bearer $JWT" -H 'Content-Type: application/json' -d "{\"publicId\":\"$T2\",\"eventId\":1}" "$BASE/api/checkin"

step "attendee refunds the second ticket, then it scans as REFUNDED"
TOKENPAGE=/my/tickets post "$ATT" "/tickets/$T2/refund"
echo "scan refunded:"; checkin "$T2"

step "organiser report + CSV"
curl -s -b "$ORG" "$BASE/organiser/events/$EID/report" | grep -o 'id="r-[a-z]*">[^<]*' | sed 's/id="r-//; s/">/: /'
curl -s -b "$ORG" -D - "$BASE/organiser/events/$EID/report.csv" | grep -iE '^(HTTP|content-type|content-disposition)|^Name|^[A-Za-z]+,' | tr -d '\r'

step "security headers on /"
curl -sI "$BASE/" | grep -iE '^(x-content-type|x-frame|referrer|content-security)' | tr -d '\r'

step "secrets check: seed password and JWT key occurrences in the server log (expect 0 0)"
echo "$(grep -cF -- "$SEED" "$LOG" || true) $(grep -cF -- "$EventPass__JwtKey" "$LOG" || true)"
step "done"
