#!/bin/bash
cd "$(dirname "$0")"
export PATH="$PATH:/usr/local/bin:/opt/homebrew/bin"
if ! command -v node >/dev/null; then
  echo "請先安裝 Node.js LTS，再執行一次。"
  open https://nodejs.org/
  exit 1
fi
node deploy.mjs
