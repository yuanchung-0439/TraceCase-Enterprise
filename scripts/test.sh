#!/bin/sh
# Run every suite at the same time. Print each result, fail if any suite failed.
set -u
cd "$(dirname "$0")/.."
PY=${PYTHON:-python}
export PYTHONPATH="$PWD/tests"
logs=$(mktemp -d)
trap 'rm -rf "$logs"' EXIT
names=""
run() {
  name=$1; shift
  names="$names $name"
  ( "$@" >"$logs/$name" 2>&1; echo $? >"$logs/$name.exit" ) &
}

run dotnet dotnet test --solution TraceCase.slnx
for file in tests/test_*.py; do
  module=$(basename "$file" .py)
  run "$module" "$PY" -m unittest "$module"
done
run node npm test
run types npx tsc -p client
wait

failed=0
for name in $names; do
  if [ "$(cat "$logs/$name.exit")" = 0 ]; then
    echo "ok    $name  $(grep -hE '^Ran |succeeded: |^ℹ pass|^# pass' "$logs/$name" | tail -1)"
  else
    failed=1
    echo "FAIL  $name"
    grep -hE '^failed |^(FAIL|ERROR): |^✖ ' "$logs/$name" | sort -u
    tail -60 "$logs/$name"
  fi
done
exit $failed
