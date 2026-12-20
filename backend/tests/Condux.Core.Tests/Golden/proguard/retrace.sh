#!/usr/bin/env bash
# Regenerates expected.txt: each stack in cases.txt, retraced through mapping.txt by R8's own retrace tool,
# which is the reference ProguardRetraceTests holds Condux to. Run from this directory with the Android
# SDK's command-line tools installed; RETRACE overrides where retrace is found.
set -euo pipefail
retrace="${RETRACE:-$HOME/Android/Sdk/cmdline-tools/latest/bin/retrace}"
case=$(mktemp)
trap 'rm -f "$case"' EXIT
"$retrace" --version | head -1 > expected.txt
grep -v '^#' cases.txt | while read -r thrown frames; do
  echo "== $thrown $frames" >> expected.txt
  {
    echo "$thrown: x"
    for frame in $frames; do
      line="${frame##*:}"
      if [ "$line" = 0 ]; then where="Unknown Source"; else where="SourceFile:$line"; fi
      printf '\tat %s(%s)\n' "${frame%:*}" "$where"
    done
  } > "$case"
  "$retrace" mapping.txt "$case" >> expected.txt
done
