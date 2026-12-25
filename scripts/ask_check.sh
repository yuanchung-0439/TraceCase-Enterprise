#!/bin/sh
# Asks the 20 questions in tests/questions.json without a model, then with each local model named.
# The Chinese pages under docs/ are loaded too, so the right page has to be found among others.
# usage: scripts/ask_check.sh [model ...]     ASK_URL defaults to http://127.0.0.1:11434
set -eu
cd "$(dirname "$0")/.."
report=$(mktemp)
trap 'rm -f "$report" "$report.log"' EXIT
dotnet build tests/TraceCase.Tests -v q >/dev/null
ask() {
  : >"$report"
  ASK_LIBRARY="$PWD/docs" ASK_REPORT="$report" dotnet test --solution TraceCase.slnx --no-build --filter-class "*AnswerQuizTests" >"$report.log" 2>&1 || true
  [ -s "$report" ] || { cat "$report.log"; exit 1; }
  cat "$report"
}
ask
for model in "$@"; do ASK_MODEL="$model" ask; done
