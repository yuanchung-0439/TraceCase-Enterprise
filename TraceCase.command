#!/bin/sh
set -eu
cd "$(dirname "$0")"
PATH="$PATH:/usr/local/bin:/opt/homebrew/bin:$HOME/.docker/bin"
export PATH
action=${1:-desktop}
case "$action" in
  desktop|start|stop|status|login) ;;
  *) echo "Usage: ./TraceCase.command [start|stop|status|login]" >&2; exit 2 ;;
esac

fail() {
  printf '\n%s\n請參閱 docs/deploy.md。\n' "$1" >&2
  if [ "$action" = desktop ] && [ -t 0 ]; then
    printf "按 Enter 結束。"
    read -r reply || :
  fi
  exit 1
}

command -v docker >/dev/null || fail "請先安裝 Docker Desktop。"
docker compose version >/dev/null || fail "找不到 Docker Compose。"
endpoint=${DOCKER_HOST:-$(docker context inspect --format '{{.Endpoints.docker.Host}}')}
case "$endpoint" in
  unix://*) ;;
  *) fail "請切換至本機 Docker Desktop 的 Linux 引擎。" ;;
esac
if ! docker info >/dev/null 2>&1; then
  [ "$action" = desktop ] || fail "請先啟動 Docker Desktop。"
  open -a Docker || fail "無法開啟 Docker Desktop。"
  echo "等待 Docker Desktop 啟動…"
  tries=0
  until docker info >/dev/null 2>&1; do
    tries=$((tries+1))
    [ "$tries" -lt 60 ] || fail "Docker 尚未就緒，請檢查 Docker Desktop。"
    sleep 2
  done
fi
[ "$(docker info --format '{{.OSType}}')" = linux ] || fail "請使用 Linux 容器。"

export COMPOSE_PROJECT_NAME=tracecase
unset PG_SECRET OBJECT_SECRET METRICS_SECRET DASHBOARD_SECRET COMPOSE_PROFILES TRACECASE_OTLP
stack() { sh ./scripts/stack.sh "$@"; }
if [ ! -f data/stack.env ]; then
  case "$action" in
    desktop|start) ;;
    *) fail "找不到 data/stack.env，請確認已在原部署目錄操作。" ;;
  esac
  volumes=$(docker volume ls --filter label=com.docker.compose.project=tracecase -q) || fail "無法確認資料卷。"
  [ -z "$volumes" ] || fail "已有 TraceCase 資料卷。請先還原原本的 data/stack.env，避免更換密碼。"
fi
if [ "$action" = stop ]; then
  stack --profile monitor stop || fail "停止失敗。"
  echo "已停止 TraceCase，保留所有資料卷。"
  exit 0
fi
if [ "$action" = desktop ] || [ "$action" = start ]; then
  echo "啟動 TraceCase，首次建置需要下載映像與套件。"
  if [ -f data/protected.env ] && grep -qx 'TRACECASE_PREBUILT=1' data/protected.env; then
    stack up --no-build --pull never --wait --wait-timeout 240 || fail "請確認本機保留所需映像，且 Ollama 已啟動。"
  else
    stack up --build --wait --wait-timeout 240 || fail "建置或啟動失敗，請檢查上方訊息及 8095 連接埠。"
  fi
elif [ "$action" = status ]; then
  stack ps -a
fi
stack exec -T gateway python -m enterprise.desktop check || fail "服務檢查失敗。"
workers=$(stack ps --status running -q worker) || fail "無法取得工作節點狀態。"
[ "$(printf '%s\n' "$workers" | grep -c .)" = 2 ] || fail "預期有兩個工作節點，請檢查容器狀態。"
url=http://127.0.0.1:8095
curl --noproxy '*' -fsS --max-time 10 "$url/api/config" >/dev/null || fail "主機無法連線到文件中心。"
echo "TraceCase 已就緒，兩個工作節點運行中。 $url"
if [ "$action" = desktop ]; then
  open "$url" || echo "請手動開啟上述網址。"
fi
if [ "$action" = desktop ] || [ "$action" = login ]; then
  stack exec gateway python -m enterprise.desktop login || fail "請在互動式終端機中執行登入選單。"
fi
