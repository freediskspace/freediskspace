#!/bin/bash
# Reads this Mac's own AI app folders with the real readers and prints counts:
# sessions found, how many have a title and a project, and sizes. No titles,
# names or paths. Run it when Claude, Codex or Cursor has had a big update.
set -euo pipefail
cd "$(dirname "$0")/.."
DISKMAP_AI_CHECK=1 scripts/test.sh --filter liveCountsOnly 2>&1 | grep -E "^AI apps|sessions|^   |error:|✘"
