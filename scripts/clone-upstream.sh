#!/usr/bin/env bash
# Clona o actualiza los repos de referencia en upstream/ (no se versiona).
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p upstream

sync_repo() {
  local url="$1" dir="upstream/$2"
  if [ -d "$dir/.git" ]; then
    git -C "$dir" fetch --quiet origin
    git -C "$dir" pull --quiet --ff-only
  else
    git clone --quiet --filter=blob:none "$url" "$dir"
  fi
  echo "$2: $(git -C "$dir" log -1 --format='%h %cs %s')"
}

sync_repo https://github.com/ao-data/albiondata-client.git albiondata-client
sync_repo https://github.com/Triky313/AlbionOnline-StatisticsAnalysis.git StatisticsAnalysis
