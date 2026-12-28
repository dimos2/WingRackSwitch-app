#!/bin/sh
# Builds the Windows exe in a Parallels VM from this Mac, no push or CI needed.
# The VM reads the repo through Parallels' shared Home folder (\\Mac\Home) and needs the .NET 8 SDK.
#
#   tools/build-win.sh             checks + exe → dist/win/WingRackSwitch.exe
#   tools/build-win.sh --run       same, then restart the utility in the VM with the new exe
#   tools/build-win.sh --no-tests  skip the logic checks
#   WRS_VM="VM name" tools/build-win.sh   VM to use (default: the first running one)
set -eu
cd "$(dirname "$0")/.."

RUN=0
TESTS=""
for a in "$@"; do
    case "$a" in
        --run) RUN=1 ;;
        --no-tests) TESTS="-NoTests" ;;
        *) echo "unknown argument: $a" >&2; exit 2 ;;
    esac
done

VM="${WRS_VM:-$(prlctl list -o uuid --no-header | head -1 | tr -d ' ')}"
[ -n "$VM" ] || { echo "no running Parallels virtual machine" >&2; exit 1; }

case "$PWD" in
    "$HOME"/*) ;;
    *) echo "the repository must be in the home folder: Parallels shares only that with Windows" >&2; exit 1 ;;
esac
# /Users/me/Documents/x → \\Mac\Home\Documents\x
WIN_REPO="\\\\Mac\\Home\\$(printf '%s' "${PWD#"$HOME"/}" | tr '/' '\\')"

ps() { prlctl exec "$VM" --current-user powershell -NoProfile -ExecutionPolicy Bypass "$@"; }

# The running exe would block its own replacement.
[ "$RUN" = 1 ] && ps -Command "Stop-Process -Name WingRackSwitch -ErrorAction SilentlyContinue; Start-Sleep 2"

ps -File "$WIN_REPO\\tools\\build-win.ps1" -Source "$WIN_REPO" -Out "$WIN_REPO\\dist\\win" $TESTS

if [ "$RUN" = 1 ]; then
    ps -Command "Start-Process '$WIN_REPO\\dist\\win\\WingRackSwitch.exe'"
    echo "The utility in Windows is running the new build"
fi
