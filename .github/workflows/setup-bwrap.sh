#!/usr/bin/env bash
set -euo pipefail
sudo apt-get update
sudo apt-get install -y bubblewrap util-linux
if ! bwrap --unshare-user --ro-bind / / /usr/bin/true; then
  # Permit namespaces for bubblewrap on the CI host without changing the global AppArmor setting.
  sudo apparmor_parser -r <<'PROFILE'
abi <abi/4.0>,
include <tunables/global>
profile kelpie-ci-bwrap /usr/bin/bwrap flags=(unconfined) {
  userns,
}
PROFILE
fi
bwrap --unshare-user --ro-bind / / /usr/bin/true
