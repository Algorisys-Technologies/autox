#!/usr/bin/env bash
# Run a command on the VM's interactive desktop and print its output.
# Examples:
#   vm/run.sh 'C:\rpa\rpa\rpa.exe windows'
#   vm/run.sh smoke             # runs the Phase 0 smoke test
set -euo pipefail
: "${VM_USER:=Quickemu}" "${VM_PORT:=22220}"
cmd=${1:?command}
[[ $cmd == smoke ]] && cmd='powershell -ExecutionPolicy Bypass -File C:\rpa\vm\smoke-test.ps1 -Root C:\rpa'
ssh -p "$VM_PORT" "$VM_USER@localhost" \
  "powershell -ExecutionPolicy Bypass -File C:\\rpa\\vm\\Invoke-Interactive.ps1 -Command '$cmd'"
