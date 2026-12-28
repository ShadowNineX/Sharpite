#!/usr/bin/env bash
# Only the disposable Ubuntu Actions VM needs this policy. Never change the
# runner's global namespace restrictions or install a setuid browser helper.
set -euo pipefail
if [[ ${GITHUB_ACTIONS:-} != true || ${RUNNER_ENVIRONMENT:-} != github-hosted ]]; then
  echo 'Run eng/test-chromium.ps1 directly on development machines.' >&2
  exit 1
fi

restriction=/proc/sys/kernel/apparmor_restrict_unprivileged_userns
if [[ -r $restriction && $(<"$restriction") == 1 ]]; then
  root=$(pwd -P)
  [[ $root =~ ^/home/runner/work/[a-zA-Z0-9._/-]+$ ]] || exit 1
  policy=$(mktemp "$RUNNER_TEMP/sharpite-ci.XXXXXXXX")
  {
    echo 'abi <abi/4.0>,'
    echo 'include <tunables/global>'
    for folder in artifacts/chromium-tests/{Sharpite.Demo,Sharpite.RazorDemo,Sharpite.ViteDemo,Sharpite.RazorInteropDemo,demo-aot} \
                  samples/Sharpite.RazorInteropDemo/bin/Debug/net11.0; do
      printf '"%s/%s/chromium/sharpite_browser" flags=(unconfined) {\n  userns,\n}\n' "$root" "$folder"
    done
    # The integration probes create isolated directories with Guid.ToString("N").
    # Match exactly 32 hexadecimal characters and only the browser executable in
    # each probe's known build location, not arbitrary binaries under artifacts.
    # Give each glob a short profile name, separate from its attachment path:
    # the long GUID pattern otherwise exceeds the kernel profile-name limit.
    guid=$(printf '[0-9a-f]%.0s' {1..32})
    for probe in restart exit saved-selections; do
      printf 'profile sharpite-ci-%s "%s/artifacts/%s-%s/bin/Debug/net11.0/chromium/sharpite_browser" flags=(unconfined) {\n  userns,\n}\n' "$probe" "$root" "$probe" "$guid"
    done
    for probe in http websocket opener logging filesystem activation positioner overlay owner navigation asset-middleware resource-schemes resident workspaces static-webview document-title; do
      printf 'profile sharpite-ci-%s "%s/artifacts/%s-%s/bin/Release/net11.0/chromium/sharpite_browser" flags=(unconfined) {\n  userns,\n}\n' "$probe" "$root" "$probe" "$guid"
    done
    for probe in clipboard shell; do
      printf 'profile sharpite-ci-%s "%s/artifacts/%s-%s/published/chromium/sharpite_browser" flags=(unconfined) {\n  userns,\n}\n' "$probe" "$root" "$probe" "$guid"
    done
    printf 'profile sharpite-ci-sql "%s/artifacts/desktop-sql-%s/app/chromium/sharpite_browser" flags=(unconfined) {\n  userns,\n}\n' "$root" "$guid"
  } > "$policy"
  sudo apparmor_parser -a "$policy"
  trap 'sudo apparmor_parser -R "$policy"' EXIT
fi

# Keep the display available between demo processes, even when the last X client disconnects.
dbus-run-session -- xvfb-run -a -s "-screen 0 1280x1024x24 -noreset" pwsh -NoProfile -File ./eng/test-chromium.ps1
# Xvfb has exited. Keep the per-executable user namespace policy until both suites finish.
dbus-run-session -- bash ./eng/test-wayland.sh
