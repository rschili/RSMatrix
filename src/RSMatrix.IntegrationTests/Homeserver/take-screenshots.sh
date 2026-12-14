#!/usr/bin/env bash
# Interactive helper to capture the desktop app screenshots in docs/images using KDE Spectacle.
set -euo pipefail

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd -- "$HERE/../../.." && pwd)
PORT=${MATRIX_PORT:-8008}
URL="http://127.0.0.1:${PORT}"
DELAY=${SCREENSHOT_DELAY:-4}
OUT_DIR=${SCREENSHOT_OUT_DIR:-"$ROOT/docs/images"}
DATA_DIR="$ROOT/temp/desktop-data/screenshots"
DESKTOP_PROJECT="$ROOT/src/RSMatrix.Desktop/RSMatrix.Desktop.csproj"
APP_PID=

fail() { printf '%s\n' "$*" >&2; exit 1; }

cleanup() {
    local result=$?
    trap - EXIT
    if [[ -n "$APP_PID" ]] && kill -0 "$APP_PID" 2>/dev/null; then
        pkill -TERM -P "$APP_PID" 2>/dev/null || true
        kill "$APP_PID" 2>/dev/null || true
        wait "$APP_PID" 2>/dev/null || true
    fi
    exit "$result"
}

check_deps() {
    command -v spectacle >/dev/null || fail 'spectacle is required (KDE screenshot tool).'
    command -v curl >/dev/null || fail 'curl is required.'
    command -v python3 >/dev/null || fail 'python3 is required.'
    command -v dotnet >/dev/null || fail 'dotnet is required.'
    [[ "$DELAY" =~ ^[1-9][0-9]*$ ]] || fail 'SCREENSHOT_DELAY must be a positive integer (seconds).'
}

ensure_server() {
    if ! curl --noproxy '*' --fail --silent --max-time 2 "$URL/_matrix/client/versions" >/dev/null; then
        printf 'Local Synapse is not running; starting it...\n'
        bash "$HERE/matrix-test-server.sh" up
    fi
    python3 "$HERE/seed-showcase.py"
}

launch_app() {
    dotnet build "$DESKTOP_PROJECT" --nologo -v quiet
    rm -rf "$DATA_DIR"
    mkdir -p "$DATA_DIR" "$OUT_DIR"
    # Start in Dark theme with default layout and font so the first three shots are consistent.
    cat >"$DATA_DIR/settings.json" <<'EOF'
{
  "Appearance": {
    "Theme": "Dark"
  }
}
EOF
    dotnet run --no-build --project "$DESKTOP_PROJECT" -- \
        --data-dir "$DATA_DIR" \
        --homeserver "$URL" \
        --user "@sam:localhost" \
        --password rsmatrix-test-password \
        >"$DATA_DIR/app.log" 2>&1 &
    APP_PID=$!
    sleep 1
    if ! kill -0 "$APP_PID" 2>/dev/null; then
        cat "$DATA_DIR/app.log" >&2 || true
        fail 'RSMatrix Desktop exited right after launch.'
    fi
    printf '\nRSMatrix Desktop is starting as @sam:localhost.\n'
    printf 'Keep its default window size; each shot captures the active window with its KDE titlebar.\n'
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
        printf '  Press Enter to capture in %ds (then focus RSMatrix), or s to skip: ' "$DELAY"
        read -r reply
        if [[ "$reply" == [sS] ]]; then
            printf '  Skipped.\n'
            return
        fi

        if ! kill -0 "$APP_PID" 2>/dev/null; then
            fail 'RSMatrix Desktop was closed.'
        fi

        for ((sec = DELAY; sec >= 1; sec--)); do
            printf '\r  Capturing in %d... ' "$sec"
            sleep 1
        done
        printf '\r  Capturing now...   \n'

        spectacle -b -n -a -o "$dest"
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
launch_app

capture_shot 1 4 'desktop-chat.png' \
    'Open Lighthouse -> General (dark theme, scrolled to the bottom), open the member list, and click Maya to pin her contact card.'
capture_shot 2 4 'desktop-thread.png' \
    'Close the member list and open the "Notes from yesterday'\''s call" thread in General.'
capture_shot 3 4 'desktop-dark.png' \
    'Open Hardware (dark theme) and hover Jonas'\''s reply line so the reply preview card stays open during the countdown.'
capture_shot 4 4 'desktop-settings.png' \
    'Go back to General, open App settings, switch Theme to Light and save, then reopen App settings (Appearance page).'

printf '\nDone. Updated screenshots are in %s.\n' "$OUT_DIR"
