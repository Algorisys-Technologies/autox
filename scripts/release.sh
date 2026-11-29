#!/usr/bin/env bash
# Cut a release of autox.
#
# Usage: scripts/release.sh <version> [options]          e.g. scripts/release.sh 0.1.0
#
#   (default)     Check, test, then tag v<version> and push the tag. GitHub Actions (.github/workflows/release.yml)
#                 builds every package and publishes the GitHub release. A version with "-" (0.2.0-rc.1) is a prerelease.
#   --dry-run     Run the release workflow on GitHub without publishing: packages are kept as workflow artifacts.
#   --local       Build the packages on this machine into dist/ instead (no tag, no upload). On Linux this makes the
#                 Windows robot and the Linux and Windows tools; macOS packages need a Mac.
#   --skip-tests  Skip the local test run (the workflow still tests).
#   --yes         Do not ask for confirmation.
#
# Needs git; gh (GitHub CLI, logged in) for --dry-run and to show the workflow run; for --local also
# mingw-w64, cmake, node and zip (see scripts/bootstrap-ubuntu.sh).
set -euo pipefail
cd "$(dirname "$0")/.."

usage() { sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }
V=""; MODE=tag; TESTS=1; YES=0
for a in "$@"; do
  case $a in
    --dry-run) MODE=dry ;;
    --local) MODE=local ;;
    --skip-tests) TESTS=0 ;;
    --yes|-y) YES=1 ;;
    -h|--help) usage ;;
    -*) echo "Unknown option $a" >&2; usage ;;
    *) [[ -z $V ]] && V=${a#v} || usage ;;
  esac
done
[[ -n $V ]] || usage
[[ $V =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || { echo "Version '$V' is not semantic (1.2.3 or 1.2.3-rc.1)." >&2; exit 2; }
TAG=v$V
REPO=$(git remote get-url origin | sed -E 's#(git@github.com:|https://github.com/)##; s#\.git$##')

die() { echo "error: $*" >&2; exit 1; }
confirm() { [[ $YES == 1 ]] && return 0; read -r -p "$1 [y/N] " r; [[ $r == [yY]* ]]; }

run_tests() {
  [[ $TESTS == 1 ]] || return 0
  echo "== tests"
  dotnet build Rpa.slnx -c Release --nologo -v quiet
  dotnet test --project tests/Rpa.Core.Tests -c Release --no-build
  dotnet test --project tests/Rpa.Orchestrator.Tests -c Release --no-build
}

case $MODE in
  local)
    run_tests
    rm -rf dist
    scripts/package.sh "$V" robot
    rids=(linux-x64 linux-arm64 win-x64)
    [[ $(uname) == Darwin ]] && rids+=(osx-x64 osx-arm64)
    scripts/package.sh "$V" portable "${rids[@]}"
    (cd dist && sha256sum autox-* > SHA256SUMS.txt 2>/dev/null || shasum -a 256 autox-* > SHA256SUMS.txt)
    rm -rf dist/stage
    echo "== packages in dist/:"; ls -la dist
    ;;

  dry)
    command -v gh >/dev/null || die "gh (GitHub CLI) is needed for --dry-run."
    git fetch -q origin
    [[ $(git rev-parse HEAD) == $(git rev-parse origin/main) ]] || echo "note: the workflow builds origin/main ($(git rev-parse --short origin/main)), not your local HEAD."
    gh workflow run release.yml --repo "$REPO" --ref main -f version="$V" -f publish=false
    sleep 5
    echo "Dry run started: https://github.com/$REPO/actions/workflows/release.yml"
    gh run list --repo "$REPO" --workflow release.yml --limit 1
    ;;

  tag)
    [[ -z $(git status --porcelain) ]] || die "the working tree has uncommitted changes. Commit or stash them first."
    [[ $(git branch --show-current) == main ]] || die "release from main (you are on $(git branch --show-current))."
    git fetch -q origin --tags
    [[ $(git rev-parse HEAD) == $(git rev-parse origin/main) ]] || die "main is not in sync with origin/main. Pull or push first."
    git rev-parse -q --verify "refs/tags/$TAG" >/dev/null && die "tag $TAG already exists."
    run_tests
    echo
    echo "Release $TAG from $(git rev-parse --short HEAD): $(git log -1 --format=%s)"
    [[ $V == *-* ]] && echo "This is a prerelease."
    confirm "Tag and push $TAG? GitHub Actions will build and publish the release." || die "cancelled."
    git tag -a "$TAG" -m "autox $V"
    git push origin "$TAG"
    echo "Pushed $TAG. Build and release: https://github.com/$REPO/actions/workflows/release.yml"
    echo "Release page (when done): https://github.com/$REPO/releases/tag/$TAG"
    ;;
esac
