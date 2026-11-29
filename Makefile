.PHONY: default build test ide clean-release publish matrix-up matrix-down matrix-logs matrix-status matrix-seed test-integration rust-peer test-matrix-scripts desktop desktop-bob desktop-real desktop-sample desktop-snapshots desktop-layout-previews test-desktop

MATRIX_PORT ?= 8008
export MATRIX_PORT

INTEGRATION_PROJECT := src/RSMatrix.IntegrationTests/RSMatrix.IntegrationTests.csproj
HOMESERVER_DIR := src/RSMatrix.IntegrationTests/Homeserver
RUST_PEER_DIR := src/RSMatrix.IntegrationTests/RustPeer
RUST_PEER := $(RUST_PEER_DIR)/target/release/rust-peer
DESKTOP_PROJECT := src/RSMatrix.Desktop/RSMatrix.Desktop.csproj
DESKTOP_USER ?= alice
DESKTOP_DATA := temp/desktop-data/$(DESKTOP_USER)
# Outside DESKTOP_DATA, so the account's recovery key survives the fresh start of each run.
DESKTOP_RECOVERY_KEY_FILE := temp/desktop-data/$(DESKTOP_USER).recovery-key
# The app's normal data directory, which keeps the login of a real account across rebuilds.
DESKTOP_REAL_DATA ?= $(HOME)/.local/share/rsmatrix

default: build

build:
	dotnet build src/

test:
	dotnet run --configuration Release --project src/RSMatrix.Tests/RSMatrix.Tests.csproj --coverage --report-trx

# Building the solution compiles these tests; live execution remains opt-in.
matrix-up:
	bash $(HOMESERVER_DIR)/matrix-test-server.sh up

matrix-down:
	bash $(HOMESERVER_DIR)/matrix-test-server.sh down

matrix-logs:
	bash $(HOMESERVER_DIR)/matrix-test-server.sh logs

matrix-status:
	bash $(HOMESERVER_DIR)/matrix-test-server.sh status

# Rooms and messages for alice, bob and carol on a fresh server.
matrix-seed:
	python3 $(HOMESERVER_DIR)/seed-rooms.py

# Signs in to the local server as DESKTOP_USER (make desktop DESKTOP_USER=bob).
# Local data starts fresh, because a recreated server no longer knows the old device.
desktop:
	rm -rf $(DESKTOP_DATA)
	dotnet run --project $(DESKTOP_PROJECT) -- --data-dir $(DESKTOP_DATA) \
		--homeserver http://127.0.0.1:$(MATRIX_PORT) --user @$(DESKTOP_USER):localhost --password rsmatrix-test-password \
		--recovery-key-file $(DESKTOP_RECOVERY_KEY_FILE)

desktop-bob:
	$(MAKE) desktop DESKTOP_USER=bob

# A real account: signs in through the dialog once, then resumes the stored session.
desktop-real:
	dotnet run --project $(DESKTOP_PROJECT) -- --data-dir $(DESKTOP_REAL_DATA) 2>&1 | tee temp/desktop-real.log
desktop-real-release:
	dotnet run --configuration Release --project $(DESKTOP_PROJECT) -- --data-dir $(DESKTOP_REAL_DATA) 2>&1 | tee temp/desktop-real.log

desktop-sample:
	dotnet run --project $(DESKTOP_PROJECT) -- --sample

# Renders the app with sample data into PNG files, without a display.
desktop-snapshots:
	dotnet run --project src/RSMatrix.Desktop.Snapshots -- temp/snapshots

desktop-layout-previews:
	dotnet run --project src/RSMatrix.Desktop.Snapshots -- --layout-previews src/RSMatrix.Desktop/Assets/LayoutPreviews

test-desktop:
	dotnet run --project src/RSMatrix.Desktop.Tests

# The interop tests against matrix-rust-sdk run when the peer is built; without cargo they are skipped.
rust-peer:
	@if command -v cargo >/dev/null; then cargo build --release --manifest-path $(RUST_PEER_DIR)/Cargo.toml; \
	else echo "cargo not found: the matrix-rust-sdk interop tests will be skipped"; fi

test-integration: rust-peer
	RSMATRIX_INTEGRATION_URL="http://127.0.0.1:$(MATRIX_PORT)" RSMATRIX_RUST_PEER="$$(test -x $(RUST_PEER) && realpath $(RUST_PEER))" \
		dotnet run --configuration Release --project $(INTEGRATION_PROJECT) -- --report-trx

test-matrix-scripts:
	bash $(HOMESERVER_DIR)/test-lifecycle.sh

ide:
	code .

clean-release:
	rm -rf src/RSMatrix/bin/Release/

publish: clean-release
	dotnet pack src/RSMatrix --configuration Release
	dotnet nuget push src/RSMatrix/bin/Release/*.nupkg --api-key $(NUGET_KEY) --source https://api.nuget.org/v3/index.json