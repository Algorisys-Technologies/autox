#!/usr/bin/env bash
# Copy the out/ drop into the VM at C:\rpa over SSH.
# Usage: vm/deploy.sh            Env: VM_USER (default: quickemu's "Quickemu"), VM_PORT (default 22220)
set -euo pipefail
cd "$(dirname "$0")/.."
: "${VM_USER:=Quickemu}" "${VM_PORT:=22220}"
[[ -d out ]] || { echo "Run scripts/build.sh first"; exit 1; }
ssh -p "$VM_PORT" "$VM_USER@localhost" "Remove-Item -Recurse -Force C:\\rpa\\* -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force C:\\rpa | Out-Null"
scp -P "$VM_PORT" -rq out/* "$VM_USER@localhost:C:/rpa/"
echo "Deployed to C:\\rpa"
