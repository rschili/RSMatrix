#!/usr/bin/env bash
# Disposable local Synapse. Requires Podman or Docker, Bash and curl (no Compose).
set -euo pipefail

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
NAME=${MATRIX_CONTAINER_NAME:-rsmatrix-test-server}
PORT=${MATRIX_PORT:-8008}
IMAGE=${MATRIX_SYNAPSE_IMAGE:-docker.io/matrixdotorg/synapse:v1.162.0@sha256:6b84a7bbac36f080b2d2e51e0289cf1b08b349598ea44a558df38d558f2c2311}
RUNTIME=${MATRIX_CONTAINER_RUNTIME:-}
LABEL=io.rsmatrix.test-server
URL="http://127.0.0.1:${PORT}"
CREATED_ID=
KEEP_SERVER=false

fail() { printf '%s\n' "$*" >&2; exit 1; }

usage() {
    printf '%s\n' \
        "Usage: bash ${BASH_SOURCE[0]} {up|down|logs|status}" \
        '  up      Start a fresh server and provision alice/bob/carol; replaces an old one.' \
        '  down    Remove this test container and all its data (idempotent).' \
        '  logs    Show server logs.' \
        '  status  Show container status.' \
        'Overrides: MATRIX_PORT, MATRIX_CONTAINER_NAME, MATRIX_SYNAPSE_IMAGE, MATRIX_CONTAINER_RUNTIME.'
}

resolve_runtime() {
    if [[ -n "$RUNTIME" ]]; then
        [[ "$RUNTIME" == podman || "$RUNTIME" == docker ]] \
            || fail "MATRIX_CONTAINER_RUNTIME must be podman or docker (got '$RUNTIME')."
        command -v "$RUNTIME" >/dev/null || fail "Container runtime '$RUNTIME' not found."
    elif command -v podman >/dev/null; then
        RUNTIME=podman
    elif command -v docker >/dev/null; then
        RUNTIME=docker
    else
        fail 'Podman or Docker is required.'
    fi
}

exists() {
    if [[ "$RUNTIME" == podman ]]; then
        local result=0
        podman container exists "$NAME" || result=$?
        # Podman uses 1 for absent, 125 for errors. Do not hide sandbox/runtime errors.
        if (( result > 1 )); then
            fail 'Cannot query Podman. Check its error above (and sandbox access).'
        fi
        return "$result"
    fi
    local names
    names=$(docker ps -a --filter "name=^/${NAME}$" --format '{{.Names}}') \
        || fail 'Cannot query Docker. Check its error above.'
    [[ "$names" == "$NAME" ]]
}

check_owner() {
    local owner
    owner=$("$RUNTIME" inspect --format '{{ index .Config.Labels "io.rsmatrix.test-server" }}' "$NAME")
    [[ "$owner" == true ]] || fail "Refusing to touch $NAME: not an RSMatrix test container."
}

cleanup() {
    local result=$?
    trap - EXIT
    if [[ -n "$CREATED_ID" && "$KEEP_SERVER" != true ]]; then
        if (( result != 0 )); then
            "$RUNTIME" logs --tail 100 "$CREATED_ID" >&2 || true
        fi
        # Remove by the exact ID we created, never an unrelated same-name container.
        if ! "$RUNTIME" rm --force --volumes "$CREATED_ID" >/dev/null; then
            printf 'Cleanup failed; run make matrix-down.\n' >&2
            result=1
        fi
    fi
    exit "$result"
}

up() {
    command -v curl >/dev/null || fail 'curl is required.'
    if exists; then
        check_owner
        printf 'Removing old %s.\n' "$NAME"
        "$RUNTIME" rm --force --volumes "$NAME" >/dev/null
    fi
    # Detect storage/sandbox errors before doing any work.
    "$RUNTIME" info >/dev/null
    # Pull up front so "create" only writes the container ID to stdout.
    if ! "$RUNTIME" image inspect "$IMAGE" >/dev/null 2>&1; then
        "$RUNTIME" pull "$IMAGE"
    fi
    local config
    config=$(< "$HERE/homeserver.yaml")
    config=${config//http:\/\/localhost:8008/http:\/\/127.0.0.1:$PORT}
    # A tmpfs plus an explicit non-root user avoids host bind mounts, SELinux
    # relabeling, persistent volumes and rootless UID-mapping/chown problems.
    # Podman rejects uid=/gid= tmpfs options. A sticky, writable mount lets UID
    # 991 create files; the entrypoint's umask keeps those files private. This
    # permission mode applies only inside this container, not to any host path.
    # Configuration is non-secret test data, passed via env rather than a mount.
    local extra_args=()
    [[ "$RUNTIME" == podman ]] && extra_args+=(--http-proxy=false)
    CREATED_ID=$("$RUNTIME" create --name "$NAME" \
        --label "$LABEL=true" \
        --publish "127.0.0.1:${PORT}:8008" "${extra_args[@]}" \
        --user 991:991 --cap-drop ALL --security-opt no-new-privileges \
        --tmpfs /data:rw,nosuid,nodev,noexec,size=256m,mode=1777 \
        --env "RSMATRIX_SYNAPSE_CONFIG=$config" \
        --entrypoint /bin/sh \
        "$IMAGE" -ec '
            umask 077
            printf "%s\n" "$RSMATRIX_SYNAPSE_CONFIG" > /data/homeserver.yaml
            python -m synapse.app.homeserver --config-path /data/homeserver.yaml --generate-keys
            exec python /start.py run
        ')
    "$RUNTIME" start "$CREATED_ID" >/dev/null

    local ready=false
    for ((attempt = 0; attempt < 60; attempt++)); do
        if curl --noproxy '*' --fail --silent --max-time 2 "$URL/_matrix/client/versions" >/dev/null; then
            ready=true
            break
        fi
        [[ $("$RUNTIME" inspect --format '{{.State.Running}}' "$CREATED_ID") == true ]] \
            || fail 'Synapse exited before becoming ready.'
        sleep 1
    done
    [[ "$ready" == true ]] || fail "Synapse did not become ready at $URL."

    for user in alice bob carol; do
        "$RUNTIME" exec "$CREATED_ID" register_new_matrix_user \
            --config /data/homeserver.yaml \
            --user "$user" --password rsmatrix-test-password --no-admin \
            http://127.0.0.1:8008
    done
    printf '\nSynapse ready: %s\n' "$URL"
    printf 'Users: @alice:localhost, @bob:localhost and @carol:localhost\nPassword: rsmatrix-test-password\n'
    printf 'Local test credentials only. Stop and erase: make matrix-down\n'
}

[[ $# == 1 ]] || { usage; exit 2; }
case "$1" in
    -h|--help|help) usage; exit 0 ;;
    up|down|logs|status) ;;
    *) usage; exit 2 ;;
esac
[[ "$PORT" =~ ^[1-9][0-9]{0,4}$ ]] && (( PORT <= 65535 )) || fail 'MATRIX_PORT must be 1..65535.'
resolve_runtime
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

case "$1" in
    up)
        up
        KEEP_SERVER=true
        ;;
    down)
        if exists; then
            check_owner
            "$RUNTIME" rm --force --volumes "$NAME"
        else
            printf '%s is already absent.\n' "$NAME"
        fi
        ;;
    logs|status)
        exists || fail "$NAME is not running. Use make matrix-up."
        check_owner
        if [[ "$1" == logs ]]; then
            "$RUNTIME" logs --tail 100 "$NAME"
        else
            "$RUNTIME" inspect --format '{{.Name}}: {{.State.Status}}' "$NAME"
        fi
        ;;
esac
