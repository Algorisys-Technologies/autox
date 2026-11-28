#!/usr/bin/env bash
# Build everything on Linux and stage a Windows-ready drop in out/:
#   out/rpa/         rpa.exe (win-x64). Framework-dependent by default: the VM needs the .NET 10 Desktop Runtime,
#                    which guest-setup.ps1 installs. --self-contained bundles the runtime (about 150 MB more).
#   out/native/      rpa-gdihook-{x86,x64}.dll, rpa-inject-{x86,x64}.exe
#   out/fixtures/    fixture-win32-x86.exe, fixture-win32-x64.exe, fixture-winforms.exe
#   out/studio/      Studio web UI (served by `rpa studio`)
#   out/orchestrator/ rpa-orchestrator (framework-dependent, runs on Linux or Windows: dotnet rpa-orchestrator.dll)
#   out/vbinfo/      rpa-vbinfo: analyse a VB6 exe on Linux or Windows (dotnet rpa-vbinfo.dll app.exe)
#   out/vm/          guest-side PowerShell scripts
#   out/services.ps1 start/stop Studio and the orchestrator on Windows
#   out/samples/     sample flows
#
# Usage: scripts/build.sh [--skip-tests] [--skip-native] [--skip-studio] [--self-contained]
# Env:   MINGW_ROOT=/path/to/usr  to use a mingw-w64 toolchain that is not installed in /usr.
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT=$PWD
SKIP_TESTS=0; SKIP_NATIVE=0; SKIP_STUDIO=0; SC=false
for a in "$@"; do case $a in --skip-tests) SKIP_TESTS=1;; --skip-native) SKIP_NATIVE=1;; --skip-studio) SKIP_STUDIO=1;; --self-contained) SC=true;; *) echo "unknown arg $a"; exit 2;; esac; done

rm -rf out && mkdir -p out/native out/fixtures

echo "== dotnet build"
dotnet build Rpa.slnx -c Release -warnaserror:false --nologo -v quiet

if [[ $SKIP_TESTS == 0 ]]; then
  echo "== core tests (run on Linux)"
  dotnet test --project tests/Rpa.Core.Tests -c Release --no-build
  echo "== orchestrator integration tests"
  dotnet test --project tests/Rpa.Orchestrator.Tests -c Release --no-build
  echo "== native text-map tests (host g++)"
  mkdir -p build/host
  g++ -std=c++20 -Wall -Wextra -O1 -o build/host/textmap_test tests/native/textmap_test.cpp
  build/host/textmap_test
fi

echo "== publish rpa.exe (win-x64, self-contained=$SC)"
dotnet publish src/Rpa.Cli -c Release -r win-x64 --self-contained $SC -o out/rpa --nologo -v quiet

echo "== publish orchestrator (portable)"
dotnet publish src/Rpa.Orchestrator -c Release -o out/orchestrator --nologo -v quiet
dotnet publish src/Rpa.VbInfo -c Release -o out/vbinfo --nologo -v quiet

echo "== publish WinForms fixture"
dotnet publish fixtures/winforms-form -c Release -r win-x64 --self-contained $SC \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o build/winforms --nologo -v quiet
cp build/winforms/fixture-winforms.exe out/fixtures/
rm -rf build/winforms

if [[ $SKIP_NATIVE == 0 ]]; then
  for arch in x86 x64; do
    echo "== native $arch (mingw-w64)"
    cmake -S native -B build/native-$arch -DCMAKE_TOOLCHAIN_FILE="$ROOT/native/cmake/mingw-$arch.cmake" -DCMAKE_BUILD_TYPE=Release >/dev/null
    cmake --build build/native-$arch -j
    cp build/native-$arch/gdihook/rpa-gdihook-$arch.dll build/native-$arch/inject/rpa-inject-$arch.exe out/native/
    cp build/native-$arch/fixtures/win32-form/fixture-win32-$arch.exe out/fixtures/
  done
fi

if [[ $SKIP_STUDIO == 0 ]]; then
  echo "== Studio UI (npm)"
  (cd studio && { [[ -d node_modules ]] || npm ci --no-audit --no-fund; } && npm run build --silent)
  cp -r studio/dist out/studio
fi

cp -r vm/guest out/vm
cp scripts/services.ps1 out/
cp -r samples out/samples
cp -r schema out/schema
echo "== done"; find out -maxdepth 2 -type f \( -name '*.exe' -o -name '*.dll' -o -name '*.ps1' \) ! -path 'out/rpa/*' -printf '%p\n'; echo "out/rpa/rpa.exe"
