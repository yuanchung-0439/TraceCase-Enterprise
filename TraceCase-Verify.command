#!/bin/sh
set -eu
cd "$(dirname "$0")"
export PATH="/opt/homebrew/bin:/usr/local/bin:$HOME/.docker/bin:$PATH"
status=0
if [ ! -x .venv/bin/python ] || [ ! -f data/acceptance/local.json ]; then
    echo "請先依 docs/performance/secure-acceptance.md 配置驗收環境。"
    status=1
elif .venv/bin/python -m benchmarks.secure; then
    echo "驗收結束，已關閉專用服務。"
else
    status=$?
    echo "驗收未完成，請檢查上方訊息與 data/acceptance/ 下的日誌。"
fi
if [ -t 0 ]; then
    printf '按 Return 關閉視窗。'
    read -r answer || true
fi
exit "$status"
