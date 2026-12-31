#!/bin/bash
# Builds the Linux launcher for secure plugins (x64 and ARM64) into artifacts/launcher, where src/CodeLogic.csproj
# picks it up. Needs Docker. Without these files, CodeLogic compiles the launcher on first use and needs a C compiler.
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p artifacts/launcher
docker run --rm -i debian:13 bash -c '
  set -e
  { apt-get update && apt-get install -y gcc libc6-dev gcc-aarch64-linux-gnu libc6-dev-arm64-cross; } >/dev/null 2>&1
  cat > /tmp/launcher.c; mkdir /tmp/out
  flags="-std=gnu11 -Wall -Wextra -Werror -O2 -static -s"
  gcc $flags /tmp/launcher.c -o /tmp/out/launcher-x64
  aarch64-linux-gnu-gcc $flags /tmp/launcher.c -o /tmp/out/launcher-arm64
  tar c -C /tmp/out .' < src/Framework/Application/Plugins/Secure/linux/launcher.c | tar x -C artifacts/launcher
ls -l artifacts/launcher
