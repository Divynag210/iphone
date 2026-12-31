#!/bin/bash
# Starts Ferry in an iPhone simulator and runs real transfers against it, with the same engine
# the Windows app uses. Needs a Mac with Xcode, XcodeGen and the .NET 10 SDK.
# Usage: ios/check.sh [major iOS version] [build | prepare | transfers | restart | background | busy]
set -euo pipefail
cd "$(dirname "$0")"
major=${1:-26}
app=app.ferrylink.Ferry
ready=$PWD/build/ready
out=$PWD/build/check-$major
phone=$(cat "$out/phone" 2> /dev/null || true)

tell() { # title, kind of note, then the text on stdin
  if [ -n "${GITHUB_ACTIONS:-}" ]; then ../.github/report.sh "$1 (iOS $major)" "${2:-error}"; else echo "$1"; cat; fi
}
fail() { tell "$1"; exit 1; }
stuck() { # A simulator that does not run says nothing about the app. The other stages are skipped.
  touch "$out/stuck"
  tail -30 "$out/simulator.log" | tell "Not tested because the simulator got stuck" warning
  exit 0
}

limit() { perl -e 'alarm shift; exec @ARGV' "$@"; } # seconds, command: macOS has no "timeout"
sim() { # seconds, simctl command
  local seconds=$1 result=0
  shift
  limit "$seconds" xcrun simctl "$@" 2>> "$out/simulator.log" || result=$?
  echo "$(date +%T) $1: $([ $result = 0 ] && echo ok || echo "failed ($result)")" >> "$out/simulator.log"
  return $result
}
boot() {
  sim 60 shutdown "$phone" || true
  sim 900 bootstatus "$phone" -b >> "$out/simulator.log"
}
start() {
  for try in 1 2 3; do
    if sim 200 launch --stdout="$out/app.log" --stderr="$out/app.log" "$phone" $app > /dev/null; then return; fi
    sim 30 terminate "$phone" $app || true
    if [ $try = 2 ]; then boot || true; fi
  done
  stuck
}
shot() { sim 60 io "$phone" screenshot "$out/$1.png" > /dev/null || true; }

until_says() { for _ in $(seq 240); do grep -qs "$1" "$out/check.log" && return; sleep 0.25; done; }
check() { # address, options
  host=$1; shift
  limit 900 dotnet "$ready/probe/ferry-probe.dll" check --host "$host" --state "$out/pairing.json" "$@" > "$out/check.log" 2>&1
}
judge() { # result, title
  if [ "$1" = 0 ]; then tell "$2" notice < "$out/check.log"; return; fi
  crash=$(ls -t ~/Library/Logs/DiagnosticReports/Ferry-*.ips 2> /dev/null | head -1 || true)
  { cat "$out/check.log"; echo "--- app"; tail -c 900 "$out/app.log" 2> /dev/null || true; [ -n "$crash" ] && echo "crashed: $crash"; } | fail "$2"
}

build() { # The app for simulators and the PC side, for Intel and Apple silicon Macs.
  rm -rf "$ready"
  mkdir -p "$ready"
  dotnet build ../windows/Ferry.Probe -c Release -o "$ready/probe" --nologo > build/probe.log 2>&1 & probe_build=$!
  xcodegen generate --quiet
  xcodebuild build -project Ferry.xcodeproj -scheme Ferry -configuration Debug -destination 'generic/platform=iOS Simulator' \
    -derivedDataPath build/simulator ONLY_ACTIVE_ARCH=NO CODE_SIGN_IDENTITY=- > build/simulator.log 2>&1 ||
    { grep -E 'error:|BUILD FAILED' build/simulator.log | sort -u | fail "Swift errors"; }
  { grep -E 'warning:' build/simulator.log | grep -v appintents | sort -u || true; } | head -30
  wait $probe_build || fail "Probe build" < build/probe.log
  cp -R build/simulator/Build/Products/Debug-iphonesimulator/Ferry.app "$ready/"
  lipo -archs "$ready/Ferry.app/Ferry" | grep -w "$(uname -m)" || echo "The app is not for this Mac." | fail "Simulator build"
}

prepare() {
  rm -rf "$out"
  mkdir -p "$out"
  phone=$(xcrun simctl list devices available -j | jq -r --arg ios "iOS-$major-" '
    [.devices | to_entries[] | select(.key | contains($ios)) | (.key | split("-") | last | tonumber) as $minor
     | .value[] | select(.name | test("^iPhone 1[0-9]$")) | {$minor, udid}] | sort_by(.minor) | last.udid')
  echo "$phone" > "$out/phone"

  # Something to copy: a picture that must arrive byte for byte, and later a short video.
  icon=Ferry/Assets.xcassets/AppIcon.appiconset/icon-1024.png
  sips -s format jpeg "$icon" --out "$out/to-photos.jpg" > /dev/null
  sips -s format heic "$icon" --out "$out/expected.heic" > /dev/null 2>&1 ||
    { rm -f "$out/expected.heic"; cp "$out/to-photos.jpg" "$out/expected.jpg"; }

  if ! fill; then
    sim 60 shutdown "$phone" || true
    sim 60 erase "$phone" || true
    fill || stuck
  fi
}

fill() { # Starts the simulator, and puts the pictures and the app on it.
  boot || return 1
  # Not through "limit", so that the interrupt reaches simctl and it finishes the file.
  perl -e 'alarm shift; exec @ARGV' 25 xcrun simctl io "$phone" recordVideo --codec=h264 --force "$out/clip.mov" > /dev/null 2>&1 & clip=$!
  sleep 4
  kill -INT $clip 2> /dev/null || true
  wait $clip || true
  sim 300 addmedia "$phone" "$out/clip.mov" || echo "No video on this machine."
  sim 300 addmedia "$phone" "$out"/expected.* || return 1
  sim 300 install "$phone" "$ready/Ferry.app" || return 1
  sim 120 privacy "$phone" grant photos $app || return 1
  sim 120 privacy "$phone" grant photos-add $app || return 1
  # simctl writes down the kind of answer iOS 13 used. Since iOS 14 photo access needs version 2.
  sqlite3 ~/Library/Developer/CoreSimulator/Devices/"$phone"/data/Library/TCC/TCC.db \
    "update access set auth_version = 2 where service = 'kTCCServicePhotos' and client = '$app'"
}

find_phone() { # On Wi-Fi the PC finds the app by what it announces, and then calls the network address.
  { ipconfig getifaddr en0 || ipconfig getifaddr en1 || echo 127.0.0.1; } > "$out/address"
  for _ in $(seq 60); do # Starting the app takes a while on some machines.
    dns-sd -Z _ferrylink._tcp local > "$out/nearby.log" 2>&1 & browse=$!
    sleep 2
    kill $browse
    wait $browse 2> /dev/null || true
    if grep -qE 'SRV[[:space:]]+0 0 47811 ' "$out/nearby.log" && grep -qE 'TXT[[:space:]]+"id=[^"]+" "name=[^"]+"' "$out/nearby.log"; then
      { grep -E 'SRV|TXT' "$out/nearby.log" | tail -2; cat "$out/address"; } | tell "Announced on the network" notice
      return
    fi
  done
  fail "Announcement on the network" < "$out/nearby.log"
}

transfers() { # The first connection, with a code, and everything that can be copied.
  SIMCTL_CHILD_FERRY_AUTO_ALLOW=4 SIMCTL_CHILD_FERRY_DEMO_OUTBOX=1 start
  find_phone
  shot 1-ready
  check 127.0.0.1 --expect-photo "$out"/expected.* --save-photo "$out/to-photos.jpg" --expect-outbox --show & running=$!
  until_says "code"
  sleep 1.5
  shot 2-pairing
  until_says "slow upload"
  sleep 5
  shot 3-copying
  result=0; wait $running || result=$?
  judge $result "Transfers"
}

restart() { # Started again, it must remember the PC.
  sim 30 terminate "$phone" $app || true
  sim 30 ui "$phone" appearance dark || true
  start
  check "$(cat "$out/address")" --quick & running=$!
  until_says "Connected"
  sleep 1
  shot 4-dark
  result=0; wait $running || result=$?
  judge $result "After a restart"
}

background() { # iOS takes the background time away after about 30 seconds.
  sim 200 launch "$phone" com.apple.mobilesafari > /dev/null || stuck
  sleep 40
  start
  result=0; check "$(cat "$out/address")" --quick || result=$?
  judge $result "After the background"
}

busy() { # The PC must not lose the app while its screen is stuck for a while.
  sim 30 terminate "$phone" $app || true
  SIMCTL_CHILD_FERRY_STALL=12 start
  result=0; check "$(cat "$out/address")" --quick --hold 15 || result=$?
  judge $result "With a busy screen"
  touch "$out/tested"
}

for stage in ${2:-build prepare transfers restart background busy}; do
  case $stage in build | prepare) ;; *) if [ -f "$out/stuck" ]; then exit 0; fi ;; esac
  $stage
done
