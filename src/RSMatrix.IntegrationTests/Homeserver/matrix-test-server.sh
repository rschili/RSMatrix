#!/usr/bin/env bash
# Disposable local test homeservers:
#   - Legacy Synapse (password / UIA) on MATRIX_PORT (default 8008)
#   - OAuth 2.0 Synapse + MAS + Postgres on MATRIX_OAUTH_PORT (default 8009) and MATRIX_MAS_PORT (default 8089).
#     Like real deployments, a proxy on MATRIX_OAUTH_PORT sends password login, logout and refresh to MAS.
#   - Continuwuity (password / UIA) on MATRIX_CONTINUWUITY_PORT (default 8010)
# Requires Podman or Docker, Bash and curl (no Compose).
set -euo pipefail

HERE=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
NAME=${MATRIX_CONTAINER_NAME:-rsmatrix-test-server}
PORT=${MATRIX_PORT:-8008}
OAUTH_PORT=${MATRIX_OAUTH_PORT:-8009}
MAS_PORT=${MATRIX_MAS_PORT:-8089}
CONTINUWUITY_PORT=${MATRIX_CONTINUWUITY_PORT:-8010}
CONTINUWUITY_IMAGE=${MATRIX_CONTINUWUITY_IMAGE:-forgejo.ellis.link/continuwuation/continuwuity:v26.11.1}
SYNAPSE_IMAGE=${MATRIX_SYNAPSE_IMAGE:-docker.io/matrixdotorg/synapse:v1.167.1@sha256:7349ce7195d8154b9aa1ba683cbae695d94b8eae172819bd3b372b94f2eb0550}
MAS_IMAGE=${MATRIX_MAS_IMAGE:-ghcr.io/element-hq/matrix-authentication-service:1.31.1@sha256:35d46757d2f2848c648c497ad0ad1a3bbb34e21034d6fd49a8e75046e63c6255}
POSTGRES_IMAGE=${MATRIX_POSTGRES_IMAGE:-docker.io/library/postgres:17-alpine@sha256:84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325}
PROXY_IMAGE=${MATRIX_PROXY_IMAGE:-docker.io/nginxinc/nginx-unprivileged:1.29-alpine@sha256:0c79d56aee561a1d81c63f00eee5fb5fe29279560cdc55e91425133104c7fbe6}
RUNTIME=${MATRIX_CONTAINER_RUNTIME:-}
LABEL=io.rsmatrix.test-server

LEGACY_NAME="$NAME"
OAUTH_NAME="${NAME}-oauth"
MAS_NAME="${NAME}-mas"
DB_NAME="${NAME}-mas-db"
PROXY_NAME="${NAME}-proxy"
CONTINUWUITY_NAME="${NAME}-continuwuity"
NETWORK_NAME="${NAME}-net"
ALL_CONTAINERS=("$LEGACY_NAME" "$OAUTH_NAME" "$MAS_NAME" "$DB_NAME" "$PROXY_NAME" "$CONTINUWUITY_NAME")

LEGACY_URL="http://127.0.0.1:${PORT}"
OAUTH_URL="http://127.0.0.1:${OAUTH_PORT}"
MAS_URL="http://127.0.0.1:${MAS_PORT}"
CONTINUWUITY_URL="http://127.0.0.1:${CONTINUWUITY_PORT}"

CREATED_IDS=()
CREATED_NETWORK=false
KEEP_SERVER=false
TEMP_FILES=()

fail() { printf '%s\n' "$*" >&2; exit 1; }

usage() {
    printf '%s\n' \
        "Usage: bash ${BASH_SOURCE[0]} {up|down|logs|status}" \
        '  up      Start fresh Synapse (legacy and OAuth) and Continuwuity servers; provision Synapse users.' \
        '  down    Remove all test containers and their network (idempotent).' \
        '  logs    Show logs for all test containers.' \
        '  status  Show status of all test containers.' \
        'Overrides: MATRIX_PORT, MATRIX_OAUTH_PORT, MATRIX_MAS_PORT, MATRIX_CONTINUWUITY_PORT,' \
        '           MATRIX_SYNAPSE_IMAGE, MATRIX_MAS_IMAGE, MATRIX_POSTGRES_IMAGE, MATRIX_PROXY_IMAGE,' \
        '           MATRIX_CONTINUWUITY_IMAGE, MATRIX_CONTAINER_NAME, MATRIX_CONTAINER_RUNTIME.'
}

validate_port() {
    local name=$1 value=$2
    [[ "$value" =~ ^[1-9][0-9]{0,4}$ ]] && (( value <= 65535 )) || fail "$name must be 1..65535."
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

container_exists() {
    local cname=$1
    if [[ "$RUNTIME" == podman ]]; then
        local result=0
        podman container exists "$cname" || result=$?
        # Podman uses 1 for absent, 125 for errors. Do not hide sandbox/runtime errors.
        if (( result > 1 )); then
            fail 'Cannot query Podman. Check its error above (and sandbox access).'
        fi
        return "$result"
    fi
    local names
    names=$(docker ps -a --filter "name=^/${cname}$" --format '{{.Names}}') \
        || fail 'Cannot query Docker. Check its error above.'
    [[ "$names" == "$cname" ]]
}

network_exists() {
    if [[ "$RUNTIME" == podman ]]; then
        local result=0
        podman network exists "$NETWORK_NAME" || result=$?
        if (( result > 1 )); then
            fail 'Cannot query Podman networks. Check its error above.'
        fi
        return "$result"
    fi
    local names
    names=$(docker network ls --filter "name=^${NETWORK_NAME}$" --format '{{.Name}}') \
        || fail 'Cannot query Docker networks. Check its error above.'
    [[ "$names" == "$NETWORK_NAME" ]]
}

check_container_owner() {
    local cname=$1
    local owner
    owner=$("$RUNTIME" inspect --format '{{ index .Config.Labels "io.rsmatrix.test-server" }}' "$cname")
    [[ "$owner" == true ]] || fail "Refusing to touch $cname: not an RSMatrix test container."
}

check_network_owner() {
    local owner
    owner=$("$RUNTIME" network inspect --format '{{ index .Labels "io.rsmatrix.test-server" }}' "$NETWORK_NAME")
    [[ "$owner" == true ]] || fail "Refusing to touch network $NETWORK_NAME: not an RSMatrix test network."
}

pull_if_missing() {
    local image=$1
    if ! "$RUNTIME" image inspect "$image" >/dev/null 2>&1; then
        "$RUNTIME" pull "$image"
    fi
}

remove_existing() {
    for cname in "${ALL_CONTAINERS[@]}"; do
        if container_exists "$cname"; then
            check_container_owner "$cname"
            printf 'Removing old %s.\n' "$cname"
            "$RUNTIME" rm --force --volumes "$cname" >/dev/null
        fi
    done
    if network_exists; then
        check_network_owner
        "$RUNTIME" network rm "$NETWORK_NAME" >/dev/null
    fi
}

cleanup() {
    local result=$?
    trap - EXIT
    for tmp in "${TEMP_FILES[@]}"; do
        rm -f "$tmp" || true
    done
    if [[ "$KEEP_SERVER" != true ]]; then
        if (( result != 0 )) && (( ${#CREATED_IDS[@]} > 0 )); then
            for cid in "${CREATED_IDS[@]}"; do
                printf '=== Logs from %s ===\n' "$cid" >&2
                "$RUNTIME" logs --tail 60 "$cid" >&2 || true
            done
        fi
        for cid in "${CREATED_IDS[@]}"; do
            if ! "$RUNTIME" rm --force --volumes "$cid" >/dev/null; then
                printf 'Cleanup failed for %s; run make matrix-down.\n' "$cid" >&2
                result=1
            fi
        done
        if [[ "$CREATED_NETWORK" == true ]]; then
            "$RUNTIME" network rm "$NETWORK_NAME" >/dev/null 2>&1 || true
        fi
    fi
    exit "$result"
}

wait_for_http() {
    local cid=$1 label=$2 url=$3
    for ((attempt = 0; attempt < 60; attempt++)); do
        if curl --noproxy '*' --fail --silent --max-time 2 "$url" >/dev/null; then
            return 0
        fi
        [[ $("$RUNTIME" inspect --format '{{.State.Running}}' "$cid") == true ]] \
            || fail "$label exited before becoming ready."
        sleep 1
    done
    fail "$label did not become ready at $url."
}

up() {
    command -v curl >/dev/null || fail 'curl is required.'
    remove_existing

    # Detect storage/sandbox errors before doing any work.
    "$RUNTIME" info >/dev/null

    # Pull up front so "create" only writes the container ID to stdout.
    pull_if_missing "$SYNAPSE_IMAGE"
    pull_if_missing "$POSTGRES_IMAGE"
    pull_if_missing "$MAS_IMAGE"
    pull_if_missing "$PROXY_IMAGE"
    pull_if_missing "$CONTINUWUITY_IMAGE"

    "$RUNTIME" network create --label "$LABEL=true" "$NETWORK_NAME" >/dev/null
    CREATED_NETWORK=true

    local extra_args=()
    [[ "$RUNTIME" == podman ]] && extra_args+=(--http-proxy=false)

    # 1. Legacy Synapse (password / UIA)
    local legacy_config
    legacy_config=$(< "$HERE/homeserver.yaml")
    legacy_config=${legacy_config//http:\/\/localhost:8008/http:\/\/127.0.0.1:$PORT}

    # Tmpfs + non-root avoids host bind mounts, SELinux relabeling, persistent volumes and UID-mapping issues.
    local legacy_id
    legacy_id=$("$RUNTIME" create --name "$LEGACY_NAME" \
        --label "$LABEL=true" \
        --publish "127.0.0.1:${PORT}:8008" "${extra_args[@]}" \
        --user 991:991 --cap-drop ALL --security-opt no-new-privileges \
        --tmpfs /data:rw,nosuid,nodev,noexec,size=256m,mode=1777 \
        --env "RSMATRIX_SYNAPSE_CONFIG=$legacy_config" \
        --entrypoint /bin/sh \
        "$SYNAPSE_IMAGE" -ec '
            umask 077
            printf "%s\n" "$RSMATRIX_SYNAPSE_CONFIG" > /data/homeserver.yaml
            python -m synapse.app.homeserver --config-path /data/homeserver.yaml --generate-keys
            exec python /start.py run
        ')
    CREATED_IDS+=("$legacy_id")
    "$RUNTIME" start "$legacy_id" >/dev/null

    # 2. PostgreSQL for MAS (internal network only, tmpfs)
    local db_id
    db_id=$("$RUNTIME" create --name "$DB_NAME" \
        --label "$LABEL=true" \
        --network "$NETWORK_NAME" "${extra_args[@]}" \
        --user 70:70 --cap-drop ALL --security-opt no-new-privileges \
        --tmpfs /var/lib/postgresql/data:rw,nosuid,nodev,noexec,size=128m,mode=1777 \
        --tmpfs /run/postgresql:rw,nosuid,nodev,noexec,size=16m,mode=1777 \
        --env PGDATA=/var/lib/postgresql/data/pgdata \
        --env POSTGRES_DB=mas \
        --env POSTGRES_USER=mas \
        --env POSTGRES_PASSWORD=rsmatrix-local-test-db-only \
        "$POSTGRES_IMAGE" \
        -c fsync=off -c synchronous_commit=off -c full_page_writes=off)
    CREATED_IDS+=("$db_id")
    "$RUNTIME" start "$db_id" >/dev/null

    # Wait for Postgres before starting MAS so MAS migrations succeed on the first attempt.
    local db_ready=false
    for ((attempt = 0; attempt < 60; attempt++)); do
        if "$RUNTIME" exec "$db_id" pg_isready -U mas -d mas >/dev/null 2>&1; then
            db_ready=true
            break
        fi
        [[ $("$RUNTIME" inspect --format '{{.State.Running}}' "$db_id") == true ]] \
            || fail 'PostgreSQL exited before becoming ready.'
        sleep 0.5
    done
    [[ "$db_ready" == true ]] || fail 'PostgreSQL did not become ready.'

    # 3. MAS (distroless image; copy rendered config into the container before starting)
    local mas_config
    mas_config=$(< "$HERE/mas-config.yaml")
    mas_config=${mas_config//http:\/\/127.0.0.1:8089\//http:\/\/127.0.0.1:$MAS_PORT\/}
    mas_config=${mas_config//rsmatrix-test-server-mas-db/$DB_NAME}
    mas_config=${mas_config//rsmatrix-test-server-oauth/$OAUTH_NAME}

    local mas_tmp
    mas_tmp=$(mktemp)
    TEMP_FILES+=("$mas_tmp")
    printf '%s\n' "$mas_config" > "$mas_tmp"
    chmod 0644 "$mas_tmp"

    local mas_id
    mas_id=$("$RUNTIME" create --name "$MAS_NAME" \
        --label "$LABEL=true" \
        --network "$NETWORK_NAME" \
        --publish "127.0.0.1:${MAS_PORT}:8080" "${extra_args[@]}" \
        --cap-drop ALL --security-opt no-new-privileges \
        "$MAS_IMAGE" server -c /tmp/mas-config.yaml)
    CREATED_IDS+=("$mas_id")
    "$RUNTIME" cp "$mas_tmp" "${mas_id}:/tmp/mas-config.yaml"
    rm -f "$mas_tmp"
    "$RUNTIME" start "$mas_id" >/dev/null

    # 4. OAuth Synapse (delegated auth to MAS), reached through the proxy below
    local oauth_config
    oauth_config=$(< "$HERE/homeserver-oauth.yaml")
    oauth_config=${oauth_config//http:\/\/localhost:8009/http:\/\/127.0.0.1:$OAUTH_PORT}
    oauth_config=${oauth_config//rsmatrix-test-server-mas/$MAS_NAME}

    local oauth_id
    oauth_id=$("$RUNTIME" create --name "$OAUTH_NAME" \
        --label "$LABEL=true" \
        --network "$NETWORK_NAME" "${extra_args[@]}" \
        --user 991:991 --cap-drop ALL --security-opt no-new-privileges \
        --tmpfs /data:rw,nosuid,nodev,noexec,size=256m,mode=1777 \
        --env "RSMATRIX_SYNAPSE_CONFIG=$oauth_config" \
        --entrypoint /bin/sh \
        "$SYNAPSE_IMAGE" -ec '
            umask 077
            printf "%s\n" "$RSMATRIX_SYNAPSE_CONFIG" > /data/homeserver.yaml
            python -m synapse.app.homeserver --config-path /data/homeserver.yaml --generate-keys
            exec python /start.py run
        ')
    CREATED_IDS+=("$oauth_id")
    "$RUNTIME" start "$oauth_id" >/dev/null

    # 5. Proxy: password login, logout and refresh go to MAS, everything else to Synapse.
    local proxy_config
    proxy_config=$(cat <<NGINX
pid /tmp/nginx.pid;
events {}
http {
    client_body_temp_path /tmp/client_body;
    proxy_temp_path /tmp/proxy;
    fastcgi_temp_path /tmp/fastcgi;
    uwsgi_temp_path /tmp/uwsgi;
    scgi_temp_path /tmp/scgi;
    client_max_body_size 100m;
    proxy_http_version 1.1;
    proxy_read_timeout 180s;
    proxy_set_header Host \$host;
    proxy_set_header X-Forwarded-For \$remote_addr;
    server {
        listen 8080;
        location ~ ^/_matrix/client/[^/]+/(login|logout|refresh) {
            proxy_pass http://${MAS_NAME}:8080;
        }
        location / {
            proxy_pass http://${OAUTH_NAME}:8008;
        }
    }
}
NGINX
)
    local proxy_id
    proxy_id=$("$RUNTIME" create --name "$PROXY_NAME" \
        --label "$LABEL=true" \
        --network "$NETWORK_NAME" \
        --publish "127.0.0.1:${OAUTH_PORT}:8080" "${extra_args[@]}" \
        --cap-drop ALL --security-opt no-new-privileges \
        --env "RSMATRIX_PROXY_CONFIG=$proxy_config" \
        --entrypoint /bin/sh \
        "$PROXY_IMAGE" -ec '
            printf "%s\n" "$RSMATRIX_PROXY_CONFIG" > /tmp/nginx.conf
            exec nginx -c /tmp/nginx.conf -g "daemon off;"
        ')
    CREATED_IDS+=("$proxy_id")
    # Nginx looks up the Synapse and MAS names when it starts; both containers run by now.
    "$RUNTIME" start "$proxy_id" >/dev/null

    # 6. Continuwuity release images lack open registration. Skip first-run mode so
    # the same token works from the start and the first test user doesn't become an admin.
    local continuwuity_id registration_token=rsmatrix-test-registration
    continuwuity_id=$("$RUNTIME" create --name "$CONTINUWUITY_NAME" \
        --label "$LABEL=true" \
        --publish "127.0.0.1:${CONTINUWUITY_PORT}:8008" "${extra_args[@]}" \
        --user 991:991 --cap-drop ALL --security-opt no-new-privileges \
        --tmpfs /data:rw,nosuid,nodev,noexec,size=256m,mode=1777 \
        --env CONTINUWUITY_SERVER_NAME=localhost \
        --env CONTINUWUITY_ADDRESS=0.0.0.0 \
        --env CONTINUWUITY_DATABASE_PATH=/data \
        --env CONTINUWUITY_ROCKSDB_DIRECT_IO=false \
        --env CONTINUWUITY_ALLOW_FEDERATION=false \
        --env 'CONTINUWUITY_TRUSTED_SERVERS=[]' \
        --env CONTINUWUITY_OAUTH__COMPATIBILITY_MODE=disabled \
        --env CONTINUWUITY_FORCE_DISABLE_FIRST_RUN_MODE=true \
        --env CONTINUWUITY_ALLOW_REGISTRATION=true \
        --env "CONTINUWUITY_REGISTRATION_TOKEN=$registration_token" \
        --env CONTINUWUITY_UNAUTHENTICATED_REQUEST_RATELIMIT=10000 \
        "$CONTINUWUITY_IMAGE")
    CREATED_IDS+=("$continuwuity_id")
    "$RUNTIME" start "$continuwuity_id" >/dev/null

    wait_for_http "$legacy_id" 'Legacy Synapse' "$LEGACY_URL/_matrix/client/versions"
    wait_for_http "$mas_id" 'MAS' "$MAS_URL/.well-known/openid-configuration"
    wait_for_http "$proxy_id" 'OAuth Synapse' "$OAUTH_URL/_matrix/client/v1/auth_metadata"
    wait_for_http "$continuwuity_id" 'Continuwuity' "$CONTINUWUITY_URL/_matrix/client/v3/login"

    for user in alice bob carol; do
        "$RUNTIME" exec "$legacy_id" register_new_matrix_user \
            --config /data/homeserver.yaml \
            --user "$user" --password rsmatrix-test-password --no-admin \
            http://127.0.0.1:8008
    done
    for user in alice bob carol; do
        "$RUNTIME" exec "$mas_id" mas-cli manage register-user \
            -c /tmp/mas-config.yaml -y -p rsmatrix-test-password -e "${user}@example.test" "$user"
    done

    printf '\nLegacy Synapse ready: %s\n' "$LEGACY_URL"
    printf 'OAuth Synapse ready:  %s (MAS: %s)\n' "$OAUTH_URL" "$MAS_URL"
    printf 'Users on both: @alice:localhost, @bob:localhost and @carol:localhost\nPassword: rsmatrix-test-password\n'
    printf 'Continuwuity ready:   %s (registration token: %s)\n' "$CONTINUWUITY_URL" "$registration_token"
    printf 'Local test credentials only. Stop and erase: make matrix-down\n'
}

down() {
    local removed=false
    for cname in "${ALL_CONTAINERS[@]}"; do
        if container_exists "$cname"; then
            check_container_owner "$cname"
            "$RUNTIME" rm --force --volumes "$cname"
            removed=true
        fi
    done
    if network_exists; then
        check_network_owner
        "$RUNTIME" network rm "$NETWORK_NAME" >/dev/null
        removed=true
    fi
    if [[ "$removed" == false ]]; then
        printf '%s test containers are already absent.\n' "$NAME"
    fi
}

status() {
    local any=false
    for cname in "${ALL_CONTAINERS[@]}"; do
        if container_exists "$cname"; then
            check_container_owner "$cname"
            "$RUNTIME" inspect --format '{{.Name}}: {{.State.Status}}' "$cname"
            any=true
        fi
    done
    [[ "$any" == true ]] || fail "$NAME is not running. Use make matrix-up."
}

logs() {
    local any=false
    for cname in "${ALL_CONTAINERS[@]}"; do
        if container_exists "$cname"; then
            check_container_owner "$cname"
            printf '=== %s ===\n' "$cname"
            "$RUNTIME" logs --tail 60 "$cname"
            any=true
        fi
    done
    [[ "$any" == true ]] || fail "$NAME is not running. Use make matrix-up."
}

[[ $# == 1 ]] || { usage; exit 2; }
case "$1" in
    -h|--help|help) usage; exit 0 ;;
    up|down|logs|status) ;;
    *) usage; exit 2 ;;
esac
validate_port MATRIX_PORT "$PORT"
validate_port MATRIX_OAUTH_PORT "$OAUTH_PORT"
validate_port MATRIX_MAS_PORT "$MAS_PORT"
validate_port MATRIX_CONTINUWUITY_PORT "$CONTINUWUITY_PORT"
resolve_runtime
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

case "$1" in
    up)
        up
        KEEP_SERVER=true
        ;;
    down) down ;;
    logs) logs ;;
    status) status ;;
esac
