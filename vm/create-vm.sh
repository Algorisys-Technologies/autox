#!/usr/bin/env bash
# Create a Windows 11 test VM with quickemu.
# Usage: vm/create-vm.sh [vm-dir]     (default: ~/vms)
#
# Works without sudo when qemu, OVMF and xorriso are installed:
#   - uses an installed quickemu, otherwise a pinned clone in <vm-dir>/.quickemu
#   - provides mkisofs through xorriso when genisoimage is missing
#   - turns the virtual TPM off when swtpm is missing. The unattended install
#     sets BypassTPMCheck, so Windows 11 still installs.
#   - adds vm/guest/guest-setup.ps1 to the unattended ISO as a first-logon command, so SSH,
#     auto-logon and the .NET runtime are ready after the first boot with no manual steps.
#
# Microsoft and the VirtIO mirror often block scripted downloads. If they do, this script
# says which file to download in a browser and where to save it. Then run it again.
set -euo pipefail
QUICKEMU_TAG=4.9.9
REPO=$(cd "$(dirname "$0")/.." && pwd)
VMDIR=${1:-$HOME/vms}
VM=$VMDIR/windows-11
WIN_URL=https://www.microsoft.com/software-download/windows11
VIRTIO_URL=https://fedorapeople.org/groups/virt/virtio-win/direct-downloads/stable-virtio/virtio-win.iso
mkdir -p "$VMDIR" && cd "$VMDIR"

if command -v quickget >/dev/null; then
  QG=quickget; QE=quickemu
else
  [[ -d .quickemu ]] || git clone -q --depth 1 --branch "$QUICKEMU_TAG" https://github.com/quickemu-project/quickemu .quickemu
  QG=$VMDIR/.quickemu/quickget; QE=$VMDIR/.quickemu/quickemu
fi

if ! command -v mkisofs >/dev/null && command -v xorriso >/dev/null; then
  mkdir -p .bin
  printf '#!/bin/sh\nexec xorriso -as mkisofs "$@"\n' > .bin/mkisofs && chmod +x .bin/mkisofs
  export PATH=$VMDIR/.bin:$PATH
fi

[[ -f windows-11.conf ]] || "$QG" windows 11

# --- config tweaks
grep -q '^port_forwards' windows-11.conf || echo 'port_forwards=("22220:22")' >> windows-11.conf
if ! command -v swtpm >/dev/null; then
  sed -i 's/^tpm=.*/tpm="off"/' windows-11.conf
fi

# --- first-logon guest setup inside the unattended ISO
if ! grep -q 'guest-setup.ps1' "$VM/unattended/autounattend.xml"; then
  cp "$REPO/vm/guest/guest-setup.ps1" "$VM/unattended/"
  python3 - "$VM/unattended/autounattend.xml" <<'PY'
import re, sys
p = sys.argv[1]; s = open(p, encoding='utf-8').read()
last = max(int(n) for n in re.findall(r'<Order>(\d+)</Order>', s[s.index('<FirstLogonCommands>'):s.index('</FirstLogonCommands>')]))
cmd = f'''        <SynchronousCommand wcm:action="add">
          <CommandLine>powershell -NoProfile -ExecutionPolicy Bypass -File F:\\guest-setup.ps1 -Password quickemu -User Quickemu</CommandLine>
          <Description>RPA guest setup: OpenSSH, auto-logon, .NET runtime</Description>
          <Order>{last + 1}</Order>
        </SynchronousCommand>
      </FirstLogonCommands>'''
s = s.replace('      </FirstLogonCommands>', cmd, 1)
open(p, 'w', encoding='utf-8').write(s)
PY
  mkisofs -quiet -J -o "$VM/unattended.iso" "$VM/unattended/"
  echo "Added guest-setup.ps1 to the unattended ISO."
elif ! cmp -s "$REPO/vm/guest/guest-setup.ps1" "$VM/unattended/guest-setup.ps1"; then
  # The script changed since the ISO was built. Only matters before Windows is installed (it runs at first logon).
  cp "$REPO/vm/guest/guest-setup.ps1" "$VM/unattended/"
  mkisofs -quiet -J -o "$VM/unattended.iso" "$VM/unattended/"
  echo "Refreshed guest-setup.ps1 in the unattended ISO."
fi

# --- check that the downloads are real ISOs, not HTML error pages
is_iso() { [[ -f $1 ]] && file -b "$1" | grep -qiE 'ISO 9660|UDF|DOS/MBR boot sector'; }
missing=0
for f in "$VM"/virtio-win.iso "$VM"/windows-11.iso; do
  [[ -f $f ]] && ! is_iso "$f" && { echo "Removing invalid download: $f"; rm -f "$f"; }
done
if ! is_iso "$VM/windows-11.iso"; then
  # Accept any other Windows ISO the user saved into the folder.
  cand=$(find "$VM" -maxdepth 1 -iname '*.iso' ! -name virtio-win.iso ! -name unattended.iso ! -name windows-11.iso | head -1)
  if [[ -n $cand ]] && is_iso "$cand"; then mv "$cand" "$VM/windows-11.iso"; echo "Using $cand as windows-11.iso"; fi
fi
if ! is_iso "$VM/windows-11.iso"; then
  echo "MISSING  Windows 11 ISO. In a browser, download 'Windows 11 Disk Image (ISO) for x64 devices' from"
  echo "         $WIN_URL"
  echo "         and save it into $VM/ (any file name)."
  missing=1
fi
if ! is_iso "$VM/virtio-win.iso"; then
  curl -fsSL -o "$VM/virtio-win.iso" "$VIRTIO_URL" 2>/dev/null || true
  is_iso "$VM/virtio-win.iso" || { rm -f "$VM/virtio-win.iso"
    echo "MISSING  VirtIO drivers ISO. In a browser, download"
    echo "         $VIRTIO_URL"
    echo "         and save it as $VM/virtio-win.iso"
    missing=1; }
fi
[[ $missing == 1 ]] && { echo; echo "Then run vm/create-vm.sh again."; exit 1; }

cat <<MSG

VM is ready: $VMDIR/windows-11.conf
Start it:    cd $VMDIR && $QE --vm windows-11.conf
             Windows installs unattended (Quickemu / quickemu). At first logon guest-setup.ps1 runs
             by itself: OpenSSH on host port 22220, auto-logon, and the .NET 10 Desktop Runtime.
Then:        scripts/build.sh && vm/deploy.sh && vm/run.sh smoke
MSG
