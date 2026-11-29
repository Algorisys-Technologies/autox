#!/usr/bin/env bash
# One-time host setup on Ubuntu 24.04. Needs sudo.
set -euo pipefail

sudo apt-get update
sudo apt-get install -y mingw-w64 cmake make git openssh-client zip

# quickemu (Windows VM with KVM). On Ubuntu it is packaged in the project's PPA.
if ! command -v quickemu >/dev/null; then
  sudo apt-get install -y software-properties-common
  sudo add-apt-repository -y ppa:flexiondotorg/quickemu
  sudo apt-get update
  sudo apt-get install -y quickemu
fi

# KVM access for the current user (log out and back in after this).
if ! groups | grep -qw kvm; then sudo usermod -aG kvm "$USER"; echo "Added $USER to group kvm. Log out and back in."; fi

command -v dotnet >/dev/null || echo "Install the .NET 10 SDK: https://dot.net (or: sudo apt-get install -y dotnet-sdk-10.0)"
command -v node >/dev/null || echo "Install Node.js 20+ for the Studio UI: https://nodejs.org"
echo "Bootstrap done."
