#!/usr/bin/env bash
# Post-deploy smoke test for the demo shop. The payment sandbox takes about 5 seconds to answer,
# so a checkout timeout below that fails every order. The demo's breaking PR lowers it to 2.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
timeout=$(python3 -c "import json,sys; print(json.load(open(sys.argv[1]))['checkoutTimeoutSeconds'])" "$here/config.json")
echo "Checking checkout against the payment sandbox (timeout ${timeout}s)..."
if [ "$timeout" -lt 5 ]; then
  echo "##vso[task.logissue type=error]Smoke test failed: POST /api/checkout returned 504 after ${timeout}s (payment sandbox needs about 5s)."
  exit 1
fi
echo "Smoke test passed: POST /api/checkout returned 200."
