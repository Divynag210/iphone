#!/bin/bash
# Starts Ferry in an iPhone simulator and runs real transfers against it, with the same engine
# the Windows app uses. Needs a Mac with Xcode, XcodeGen and the .NET 10 SDK.
# Usage: ios/check.sh [major iOS version] [prepare | transfers | restart | background | busy]
set -euo pipefail
cd "$(dirname "$0")"
major=${1:-26}
app=app.ferrylink.Ferry
out=$PWD/build/check-$major
phone=$(cat "$out/phone" 2> /dev/null || true)

tell() { # title, kind of note, then the text on stdin
  if [ -n "${GITHUB_ACTIONS:-}" ]; then ../.github/report.sh "$1 (iOS $major)" "${2:-error}"; else echo "$1"; cat; fi
}
fail() { tell "$1"; exit 1; }
shot() { xcrun simctl io "$phone" screenshot "$out/$1.png" > /dev/null 2>&1 || true; }
start() { xcrun simctl launch --stdout="$out/app.log" --stderr="$out/app.log" "$phone" $app > /dev/null; }
until_says() { for _ in $(seq 240); do grep -qs "$1" "$out/check.log" && return; sleep 0.25; done; }
check() { # address, options
  host=$1; shift
  dotnet build/probe/ferry-probe.dll check --host "$host" --state "$out/pairing.json" "$@" > "$out/check.log" 2>&1
}
judge() { # result, title
  if [ "$1" = 0 ]; then tell "$2" notice < "$out/check.log"; return; fi
  crash=$(ls -t ~/Library/Logs/DiagnosticReports/Ferry-*.ips 2> /dev/null | head -1 || true)
  { cat "$out/check.log"; echo "--- app"; tail -c 900 "$out/app.log" 2> /dev/null || true; [ -n "$crash" ] && echo "crashed: $crash"; } | fail "$2"
}

prepare() {
  rm -rf "$out"
  mkdir -p "$out"
  phone=$(xcrun simctl list devices available -j | jq -r --arg ios "iOS-$major-" '
    [.devices | to_entries[] | select(.key | contains($ios)) | (.key | split("-") | last | tonumber) as $minor
     | .value[] | select(.name | test("^iPhone 1[0-9]$")) | {$minor, udid}] | sort_by(.minor) | last.udid')
  echo "$phone" > "$out/phone"
  xcrun simctl boot "$phone" 2> /dev/null || true

  # Both builds and the simulator's start-up run side by side.
  dotnet build ../windows/Ferry.Probe -c Release -o build/probe --nologo > "$out/probe.log" 2>&1 & probe_build=$!
  xcodegen generate --quiet
  xcodebuild build -project Ferry.xcodeproj -scheme Ferry -configuration Debug -destination "id=$phone" \
    -derivedDataPath build/simulator CODE_SIGN_IDENTITY=- > "$out/build.log" 2>&1 ||
    { grep -E 'error:|BUILD FAILED' "$out/build.log" | sort -u | fail "Swift errors"; }
  { grep -E 'warning:' "$out/build.log" | grep -v appintents | sort -u || true; } | head -30
  wait $probe_build || fail "Probe build" < "$out/probe.log"
  xcrun simctl bootstatus "$phone" -b > /dev/null

  # Something to copy: a picture that must arrive byte for byte, and a short video.
  icon=Ferry/Assets.xcassets/AppIcon.appiconset/icon-1024.png
  sips -s format jpeg "$icon" --out "$out/to-photos.jpg" > /dev/null
  sips -s format heic "$icon" --out "$out/expected.heic" > /dev/null 2>&1 ||
    { rm -f "$out/expected.heic"; cp "$out/to-photos.jpg" "$out/expected.jpg"; }
  xcrun simctl io "$phone" recordVideo --codec=h264 --force "$out/clip.mov" > /dev/null 2>&1 & clip=$!
  sleep 4
  kill -INT $clip 2> /dev/null || true
  (sleep 15; kill -9 $clip 2> /dev/null) & # Never wait for it forever.
  wait $clip || true
  xcrun simctl addmedia "$phone" "$out/clip.mov" || echo "No video on this machine."
  xcrun simctl addmedia "$phone" "$out"/expected.*

  xcrun simctl install "$phone" build/simulator/Build/Products/Debug-iphonesimulator/Ferry.app
  xcrun simctl privacy "$phone" grant photos $app
  xcrun simctl privacy "$phone" grant photos-add $app
  # simctl writes down the kind of answer iOS 13 used. Since iOS 14 photo access needs version 2.
  sqlite3 ~/Library/Developer/CoreSimulator/Devices/"$phone"/data/Library/TCC/TCC.db \
    "update access set auth_version = 2 where service = 'kTCCServicePhotos' and client = '$app'"
}

find_phone() { # On Wi-Fi the PC finds the app by what it announces, and then calls the network address.
  { ipconfig getifaddr en0 || ipconfig getifaddr en1 || echo 127.0.0.1; } > "$out/address"
  for _ in $(seq 10); do # Starting the app takes a while on some machines.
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
  xcrun simctl terminate "$phone" $app
  xcrun simctl ui "$phone" appearance dark
  start
  check "$(cat "$out/address")" --quick & running=$!
  until_says "Connected"
  sleep 1
  shot 4-dark
  result=0; wait $running || result=$?
  judge $result "After a restart"
}

background() { # iOS takes the background time away after about 30 seconds.
  xcrun simctl launch "$phone" com.apple.mobilesafari > /dev/null
  sleep 40
  start
  result=0; check "$(cat "$out/address")" --quick || result=$?
  judge $result "After the background"
}

busy() { # The PC must not lose the app while its screen is stuck for a while.
  xcrun simctl terminate "$phone" $app
  SIMCTL_CHILD_FERRY_STALL=12 start
  result=0; check "$(cat "$out/address")" --quick --hold 15 || result=$?
  judge $result "With a busy screen"
}

for stage in ${2:-prepare transfers restart background busy}; do $stage; done
