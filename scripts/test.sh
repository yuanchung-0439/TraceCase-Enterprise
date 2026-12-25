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

# Five groups with similar run time. Any test file not named here joins the last group.
one="test_cloud test_studio"
two="test_drive test_preview test_governance"
three="test_operations test_platform test_extension test_catalog"
four="test_engine test_signing"
five=""
for file in tests/test_*.py; do
  module=$(basename "$file" .py)
  case " $one $two $three $four " in *" $module "*) ;; *) five="$five $module" ;; esac
done

run dotnet dotnet test --solution TraceCase.slnx
run python-1 "$PY" -m unittest $one
run python-2 "$PY" -m unittest $two
run python-3 "$PY" -m unittest $three
run python-4 "$PY" -m unittest $four
run python-5 "$PY" -m unittest $five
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
