.PHONY: default build test ide clean-release publish matrix-up matrix-down matrix-logs matrix-status matrix-seed test-integration rust-peer desktop desktop-bob desktop-real test-desktop appimage desktop-release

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
DESKTOP_VERSION := $(shell sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' $(DESKTOP_PROJECT))
APPIMAGE_DIR := artifacts/appimage
APPDIR := $(APPIMAGE_DIR)/AppDir
APPIMAGE := $(APPIMAGE_DIR)/RSMatrix-$(DESKTOP_VERSION)-x86_64.AppImage
APPIMAGETOOL := $(APPIMAGE_DIR)/appimagetool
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

# Rooms and messages for alice, bob and carol, and a showcase team chat for sam, on a fresh server.
matrix-seed:
	python3 $(HOMESERVER_DIR)/seed-rooms.py
	python3 $(HOMESERVER_DIR)/seed-showcase.py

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

test-desktop:
	dotnet run --project src/RSMatrix.Desktop.Tests

# The desktop app as a self-contained AppImage for x86-64 Linux. The version comes from the desktop project.
appimage:
	rm -rf $(APPDIR) $(APPIMAGE)
	dotnet publish $(DESKTOP_PROJECT) --configuration Release --runtime linux-x64 --self-contained --output $(APPDIR)/usr/lib/rsmatrix
	cp packaging/linux/AppRun packaging/linux/rsmatrix.desktop packaging/linux/rsmatrix.png $(APPDIR)/
	chmod -R a+rX $(APPDIR)
	@test -x $(APPIMAGETOOL) || { curl -fL -o $(APPIMAGETOOL) https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage && chmod +x $(APPIMAGETOOL); }
	ARCH=x86_64 APPIMAGE_EXTRACT_AND_RUN=1 $(APPIMAGETOOL) $(APPDIR) $(APPIMAGE)

# Publishes the AppImage as a GitHub prerelease, tagged desktop-v<version> on the current commit, which must be pushed.
desktop-release: appimage
	@git diff --quiet HEAD || { echo "Uncommitted changes, commit them first."; exit 1; }
	@test -n "$$(git branch -r --contains HEAD)" || { echo "HEAD is not pushed yet."; exit 1; }
	printf 'Preview build of the desktop app for x86-64 Linux.\n\n![Chat with replies, reactions, a thread and code](https://raw.githubusercontent.com/rschili/RSMatrix/desktop-v$(DESKTOP_VERSION)/docs/images/desktop-chat.png)\n' \
		| gh release create desktop-v$(DESKTOP_VERSION) $(APPIMAGE) --prerelease --target $$(git rev-parse HEAD) \
			--title "RSMatrix Desktop $(DESKTOP_VERSION)" --notes-file -

# The interop tests against matrix-rust-sdk run when the peer is built; without cargo they are skipped.
rust-peer:
	@if command -v cargo >/dev/null; then cargo build --release --manifest-path $(RUST_PEER_DIR)/Cargo.toml; \
	else echo "cargo not found: the matrix-rust-sdk interop tests will be skipped"; fi

test-integration: rust-peer
	RSMATRIX_INTEGRATION_URL="http://127.0.0.1:$(MATRIX_PORT)" RSMATRIX_RUST_PEER="$$(test -x $(RUST_PEER) && realpath $(RUST_PEER))" \
		dotnet run --configuration Release --project $(INTEGRATION_PROJECT) -- --report-trx

ide:
	code .

clean-release:
	rm -rf src/RSMatrix/bin/Release/

publish: clean-release
	dotnet pack src/RSMatrix --configuration Release
	dotnet nuget push src/RSMatrix/bin/Release/*.nupkg --api-key $(NUGET_KEY) --source https://api.nuget.org/v3/index.json