#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
export COMPOSE_PROJECT_NAME="tc_proof_$$"
export TRACECASE_OTLP=http://collector:4318/v1/traces
stack() { ./scripts/stack.sh --profile monitor "$@"; }
drill() { stack exec -T -e TC_DISPOSABLE=yes gateway python - "$1" < benchmarks/cluster.py; }
trap 'stack down -v > /dev/null 2>&1' EXIT
stack up --wait --build
drill prepare
stack kill -s SIGKILL worker
drill run
stack start worker
drill check
curl -fsS http://127.0.0.1:9095/api/v1/targets | python3 -c 'import json,sys;assert json.load(sys.stdin)["data"]["activeTargets"][0]["health"]=="up"'
curl -fsS http://127.0.0.1:3095/api/health | python3 -c 'import json,sys; assert json.load(sys.stdin)["database"]=="ok"'
stack logs collector | grep -q 'Traces'
echo 'Prometheus target up, Grafana healthy, OTLP traces received'
