#!/usr/bin/env bash
# Build once, then run the test suite RUNS times (default 3) to catch flaky tests.
set -euo pipefail

cd "$(dirname "$0")/.."
RUNS="${RUNS:-3}"
pass=0

dotnet build EventPass.sln --configuration Release

for i in $(seq 1 "$RUNS"); do
  echo "=== test run $i/$RUNS ==="
  if dotnet test EventPass.sln --configuration Release --no-build; then
    pass=$((pass + 1))
  else
    echo "run $i FAILED"
  fi
done

echo "=== summary: $pass/$RUNS runs passed ==="
[ "$pass" -eq "$RUNS" ]
