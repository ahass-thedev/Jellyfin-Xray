#!/bin/bash
# CI only: installs what the LiveTests need and names it in the environment:  . tests/tools.sh
#  - Jellyfin's own ffmpeg, the build servers run (Debian's differs), pinned by checksum;
#  - Chrome, for the settings page and the player overlay.
# On a workstation, set XRAY_TEST_FFMPEG and XRAY_TEST_CHROME to your own; without them those tests are skipped.
set -eo pipefail # no -u: this runs in the job's own shell
version=8.1.4-1 sum=76c57d490b07fdcba9b36f1537350a7dae02fc3680a11563b113e8a3057f3d55
tools=$(mktemp -d)
apt-get update -qq
apt-get install -y -qq curl xz-utils >/dev/null
curl -fsSL --retry 3 -o "$tools/ffmpeg.tar.xz" "https://github.com/jellyfin/jellyfin-ffmpeg/releases/download/v$version/jellyfin-ffmpeg_${version}_portable_linux64-gpl.tar.xz" &
curl -fsSL --retry 3 -o "$tools/chrome.deb" https://dl.google.com/linux/direct/google-chrome-stable_current_amd64.deb &
wait -n; wait -n
echo "$sum  $tools/ffmpeg.tar.xz" | sha256sum -c -
tar -xf "$tools/ffmpeg.tar.xz" -C "$tools"
chmod 644 "$tools/chrome.deb"; chmod 755 "$tools"
apt-get install -y -qq "$tools/chrome.deb" >/dev/null
export XRAY_TEST_FFMPEG=$tools/ffmpeg XRAY_TEST_CHROME=/usr/bin/google-chrome-stable
"$XRAY_TEST_FFMPEG" -hide_banner -version | head -1
"$XRAY_TEST_CHROME" --version
