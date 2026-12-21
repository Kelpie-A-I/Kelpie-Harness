#!/bin/bash
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y bubblewrap util-linux curl
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/install-runtime.sh
bash /tmp/install-runtime.sh --channel 10.0 --runtime dotnet --install-dir /usr/share/dotnet
useradd -m -s /bin/bash kelpie
cat >/etc/wsl.conf <<'CONFIG'
[user]
default=kelpie
[interop]
enabled=false
appendWindowsPath=false
CONFIG
