#!/bin/bash
# Opens Utter the way someone who just updated does: setup finished long ago, permission given to the old build.
# Once on a healthy Mac, once with the audio service hung. launch.sh Utter.app [--must]
APP=$1; LOG=~/Library/Application\ Support/Utter/log.txt
swiftc mac/test/launch.swift -o launchtest 2>/dev/null
r=0
for audio in fine hung; do
  killall Utter 2>/dev/null; sleep 1
  rm -rf /Applications/Utter.app; ditto "$APP" /Applications/Utter.app
  defaults delete app.utter.mac 2>/dev/null; defaults write app.utter.mac setupDone -bool true; rm -f "$LOG"
  [ $audio = hung ] && sudo pkill -STOP -x coreaudiod
  open /Applications/Utter.app
  out=$(./launchtest $2) || r=1
  echo "audio $audio: $out"
  screencapture -x launch-$audio.png
  [ $audio = hung ] && sudo pkill -CONT -x coreaudiod
  sleep 1; sed 's/^/    /' "$LOG" | cut -c1-140
done
# Closed, then opened again.
osascript -e 'tell application "Utter" to activate' 2>/dev/null; open /Applications/Utter.app; echo "opened again: $(./launchtest)"
killall Utter 2>/dev/null; defaults delete app.utter.mac 2>/dev/null; rm -rf /Applications/Utter.app
exit $r
