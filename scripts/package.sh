#!/usr/bin/env bash
# Build release packages into dist/. Used by .github/workflows/release.yml and by scripts/release.sh --local.
#
# Usage: scripts/package.sh <version> robot                 Windows robot zip (needs mingw-w64, cmake, node)
#        scripts/package.sh <version> portable <rid>...     orchestrator + rpa-vbinfo per platform
#                                                           rid: linux-x64 linux-arm64 osx-x64 osx-arm64 win-x64
#
# Packages are self-contained (no .NET install needed) and named autox-<part>-<version>-<rid>.{zip,tar.gz}.
# Build osx-* on macOS: the .NET SDK signs macOS executables only there, and Apple Silicon refuses unsigned ones.
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT=$PWD
DIST=$ROOT/dist
STAGE=$DIST/stage

usage() { sed -n '2,10p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }
[[ $# -ge 2 ]] || usage
V=$1; WHAT=$2; shift 2
[[ $V =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || { echo "Version '$V' is not semantic (1.2.3 or 1.2.3-rc.1)." >&2; exit 2; }
mkdir -p "$STAGE"
PUB=(-c Release --self-contained true -p:Version="$V" -p:DebugType=none --nologo -v quiet)

# pack <folder> <rid>: zip for Windows, tar.gz elsewhere (keeps the executable bit).
pack() {
  rm -f "$DIST/$1.zip" "$DIST/$1.tar.gz"
  if [[ $2 == win-* ]]; then (cd "$STAGE" && zip -qr "$DIST/$1.zip" "$1"); else tar -C "$STAGE" -czf "$DIST/$1.tar.gz" "$1"; fi
  echo "  $(ls "$DIST/$1".* | xargs -n1 basename)"
}

license() { [[ -f LICENSE ]] && cp LICENSE "$1/" || true; }

robot() {
  local p=autox-robot-$V-win-x64 out=$STAGE/autox-robot-$V-win-x64
  echo "== robot (win-x64)"
  rm -rf "$out" && mkdir -p "$out/native"
  for arch in x86 x64; do
    cmake -S native -B "build/native-$arch" -DCMAKE_TOOLCHAIN_FILE="$ROOT/native/cmake/mingw-$arch.cmake" -DCMAKE_BUILD_TYPE=Release >/dev/null
    cmake --build "build/native-$arch" -j >/dev/null
    cp "build/native-$arch/gdihook/rpa-gdihook-$arch.dll" "build/native-$arch/inject/rpa-inject-$arch.exe" "$out/native/"
  done
  (cd studio && { [[ -d node_modules ]] || npm ci --no-audit --no-fund; } && npm run build --silent)
  dotnet publish src/Rpa.Cli -r win-x64 "${PUB[@]}" -o "$out/rpa"
  cp -r studio/dist "$out/studio"
  cp -r samples schema docs "$out/"
  cp scripts/services.ps1 README.md "$out/"
  license "$out"
  cat > "$out/START-HERE.txt" <<EOF
autox $V robot for Windows 10 1809+ / Windows 11 (x64). No .NET install needed.

  rpa\\rpa.exe drivers                      list automation drivers
  rpa\\rpa.exe studio                       open Studio (flow editor, recorder, debugger) in your browser
  rpa\\rpa.exe run samples\\...flow.json     run a flow
  rpa\\rpa.exe agent --server URL --token T run as a robot for an orchestrator
  .\\services.ps1 start                     start Studio and an orchestrator in the background

Run in a logged-in, unlocked desktop session. See README.md and docs\\.
EOF
  pack "$p" win-x64
}

portable() {
  local rid=$1
  if [[ $rid == osx-* && $(uname) != Darwin ]]; then
    echo "== skipping $rid: build it on macOS (the SDK signs macOS executables only there)" >&2
    return 0
  fi
  echo "== orchestrator and vbinfo ($rid)"
  local o=autox-orchestrator-$V-$rid b=autox-vbinfo-$V-$rid
  rm -rf "${STAGE:?}/$o" "${STAGE:?}/$b"
  dotnet publish src/Rpa.Orchestrator -r "$rid" "${PUB[@]}" -o "$STAGE/$o"
  cp docs/ORCHESTRATOR.md "$STAGE/$o/"
  license "$STAGE/$o"
  pack "$o" "$rid"
  dotnet publish src/Rpa.VbInfo -r "$rid" "${PUB[@]}" -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o "$STAGE/$b"
  license "$STAGE/$b"
  pack "$b" "$rid"
}

case $WHAT in
  robot) robot ;;
  portable)
    [[ $# -ge 1 ]] || usage
    for rid in "$@"; do
      case $rid in linux-x64|linux-arm64|osx-x64|osx-arm64|win-x64) portable "$rid" ;; *) echo "Unknown rid '$rid'." >&2; exit 2 ;; esac
    done ;;
  *) usage ;;
esac
