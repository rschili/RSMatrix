#!/usr/bin/env bash
# Interactive helper to capture the desktop app screenshots in docs/images using KDE Spectacle.
set -euo pipefail

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd -- "$HERE/../../.." && pwd)
PORT=${MATRIX_PORT:-8008}
URL="http://127.0.0.1:${PORT}"
OUT_DIR=${SCREENSHOT_OUT_DIR:-"$ROOT/docs/images"}
DATA_DIR="$ROOT/temp/desktop-data/screenshots"
DESKTOP_PROJECT="$ROOT/src/RSMatrix.Desktop/RSMatrix.Desktop.csproj"
APP_PID=

fail() { printf '%s\n' "$*" >&2; exit 1; }

stop_app() {
    if [[ -n "$APP_PID" ]] && kill -0 "$APP_PID" 2>/dev/null; then
        pkill -TERM -P "$APP_PID" 2>/dev/null || true
        kill "$APP_PID" 2>/dev/null || true
        wait "$APP_PID" 2>/dev/null || true
    fi
    APP_PID=
}

cleanup() {
    local result=$?
    trap - EXIT
    stop_app
    exit "$result"
}

check_deps() {
    command -v spectacle >/dev/null || fail 'spectacle is required (KDE screenshot tool).'
    command -v curl >/dev/null || fail 'curl is required.'
    command -v python3 >/dev/null || fail 'python3 is required.'
    command -v dotnet >/dev/null || fail 'dotnet is required.'
}

ensure_server() {
    if ! curl --noproxy '*' --fail --silent --max-time 2 "$URL/_matrix/client/versions" >/dev/null; then
        printf 'Local Synapse is not running; starting it...\n'
        bash "$HERE/matrix-test-server.sh" up
    fi
    python3 "$HERE/seed-showcase.py"
}

# Each shot signs in again: after a resume, quiet rooms have no message preview.
launch_app() {
    local theme=$1
    local user
    local accounts=()
    stop_app
    rm -rf "$DATA_DIR"
    mkdir -p "$DATA_DIR" "$OUT_DIR"
    printf '{ "Appearance": { "WhenSystemIsLight": "%s", "WhenSystemIsDark": "%s" } }\n' "$theme" "$theme" >"$DATA_DIR/settings.json"
    for user in sam sammy; do
        accounts+=(--user "@$user:localhost" --homeserver "$URL" --password rsmatrix-test-password
            --recovery-key-file "$ROOT/temp/desktop-data/$user.recovery-key")
    done
    dotnet run --no-build --project "$DESKTOP_PROJECT" -- --data-dir "$DATA_DIR" "${accounts[@]}" >"$DATA_DIR/app.log" 2>&1 &
    APP_PID=$!
    sleep 1
    if ! kill -0 "$APP_PID" 2>/dev/null; then
        cat "$DATA_DIR/app.log" >&2 || true
        fail 'RSMatrix Desktop exited right after launch.'
    fi
}

capture_shot() {
    local index=$1
    local total=$2
    local file=$3
    local instructions=$4
    local dest="$OUT_DIR/$file"
    local reply

    printf '\n[%d/%d] %s\n' "$index" "$total" "$dest"
    printf '  %s\n' "$instructions"

    while true; do
        printf '  Press Enter, then click the RSMatrix window (or s to skip): '
        read -r reply
        if [[ "$reply" == [sS] ]]; then
            printf '  Skipped.\n'
            return
        fi

        if ! kill -0 "$APP_PID" 2>/dev/null; then
            fail 'RSMatrix Desktop was closed.'
        fi

        printf '  Click the RSMatrix window now (Esc to cancel)...\n'
        spectacle -b -n -u -w -o "$dest" || continue

        [[ -s "$dest" ]] || fail "Spectacle did not write $dest."
        printf '\a  Saved %s\n' "$dest"

        printf '  Press Enter for next, or r to retake: '
        read -r reply
        [[ "$reply" == [rR] ]] || break
    done
}

check_deps
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

ensure_server
dotnet build "$DESKTOP_PROJECT" --nologo -v quiet

DRAFT="I'll bring the **stove**. Also on my list:

- coffee ☕ and *real* milk
- first aid kit
- \`ridge-trail.gpx\` for offline maps"

printf '\nRSMatrix starts once per screenshot. Keep its default window size.\n'
printf 'On a new server, select Sam and Sammy once each and continue past their new recovery keys.\n'

launch_app WarmGrey
capture_shot 1 3 'desktop-chat.png' \
    'Open General in Lighthouse, scrolled to the bottom. Close the member list and move the pointer off the window.'

launch_app LightGrey
if command -v wl-copy >/dev/null; then
    printf '%s' "$DRAFT" | wl-copy
    printf '\nThe draft for the next screenshot is on the clipboard.\n'
else
    printf '\nDraft for the next screenshot:\n\n%s\n' "$DRAFT"
fi
capture_shot 2 3 'desktop-accounts.png' \
    'Fold Lighthouse, open Hiking Club and paste the draft into the composer without sending it.'

launch_app Dark
capture_shot 3 3 'desktop-settings.png' \
    'Open General, then App settings on the Appearance page.'

printf '\nDone. Updated screenshots are in %s.\n' "$OUT_DIR"
