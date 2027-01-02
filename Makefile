.PHONY: default build test ide clean-release publish matrix-up matrix-down matrix-logs matrix-status screenshots test-integration rust-peer desktop desktop-bob desktop-pair desktop-oauth desktop-real test-desktop appimage windows-zip mac-zip release-notes nuget-key-check nuget-push

MATRIX_PORT ?= 8008
MATRIX_OAUTH_PORT ?= 8009
MATRIX_CONTINUWUITY_PORT ?= 8010
MATRIX_MAS_PORT ?= 8089
export MATRIX_PORT MATRIX_OAUTH_PORT MATRIX_CONTINUWUITY_PORT MATRIX_MAS_PORT

INTEGRATION_PROJECT := src/RSMatrix.IntegrationTests/RSMatrix.IntegrationTests.csproj
HOMESERVER_DIR := src/RSMatrix.IntegrationTests/Homeserver
RUST_PEER_DIR := src/RSMatrix.IntegrationTests/RustPeer
RUST_PEER := $(RUST_PEER_DIR)/target/release/rust-peer
DESKTOP_PROJECT := src/RSMatrix.Desktop/RSMatrix.Desktop.csproj
DESKTOP_USER ?= alice
DESKTOP_SERVER ?= synapse
ifeq ($(DESKTOP_SERVER),synapse)
DESKTOP_PORT := $(MATRIX_PORT)
DESKTOP_DATA := temp/desktop-data/$(DESKTOP_USER)
else ifeq ($(DESKTOP_SERVER),continuwuity)
DESKTOP_PORT := $(MATRIX_CONTINUWUITY_PORT)
DESKTOP_DATA := temp/desktop-data-continuwuity/$(DESKTOP_USER)
else
DESKTOP_DATA = $(error DESKTOP_SERVER must be synapse or continuwuity)
endif
# Outside DESKTOP_DATA, so the account's recovery key survives the fresh start of each run.
DESKTOP_RECOVERY_KEY_FILE = $(DESKTOP_DATA).recovery-key
# The SDK and the desktop app share this version.
VERSION := $(shell sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Directory.Build.props)
APPIMAGE_DIR := artifacts/appimage
APPDIR := $(APPIMAGE_DIR)/AppDir
APPIMAGE := $(APPIMAGE_DIR)/RSMatrix-$(VERSION)-x86_64.AppImage
APPIMAGETOOL := $(APPIMAGE_DIR)/appimagetool
WINDOWS_DIR := artifacts/windows
WINDOWS_ZIP := $(WINDOWS_DIR)/RSMatrix-$(VERSION)-win-x64.zip
MAC_DIR := artifacts/macos
MAC_APP := $(MAC_DIR)/RSMatrix.app
MAC_ZIP := $(MAC_DIR)/RSMatrix-$(VERSION)-osx-arm64.zip
RCODESIGN_VERSION := 0.29.0
RCODESIGN := $(MAC_DIR)/rcodesign
RELEASE_NOTES := artifacts/release-notes.md
CHANGELOG_SECTION := artifacts/changelog-section.md
# The SDK goes to NuGet only when it changed since the last release.
LAST_RELEASE = $(shell git describe --tags --abbrev=0 --match 'v*' --exclude 'v$(VERSION)' 2>/dev/null)
SDK_CHANGED = $(if $(LAST_RELEASE),$(shell git diff --quiet $(LAST_RELEASE) HEAD -- src/RSMatrix docs/sdk.md || echo yes),yes)
# The app's normal data directory, which keeps the login of a real account across rebuilds.
DESKTOP_REAL_DATA ?= $(HOME)/.local/share/rsmatrix

default: build

build:
	dotnet build src/

test:
	dotnet run --configuration Release --project src/RSMatrix.Tests/RSMatrix.Tests.csproj --coverage --report-trx

# Start fresh test servers and populate legacy Synapse and Continuwuity for Desktop.
matrix-up:
	@command -v python3 >/dev/null || { echo "Python 3 is required to seed the local rooms." >&2; exit 1; }
	bash $(HOMESERVER_DIR)/matrix-test-server.sh up
	SEED_SERVER=synapse python3 $(HOMESERVER_DIR)/seed-rooms.py
	SEED_SERVER=synapse python3 $(HOMESERVER_DIR)/seed-showcase.py
	SEED_SERVER=continuwuity python3 $(HOMESERVER_DIR)/seed-rooms.py
	SEED_SERVER=continuwuity python3 $(HOMESERVER_DIR)/seed-showcase.py

matrix-down:
	bash $(HOMESERVER_DIR)/matrix-test-server.sh down

matrix-logs:
	bash $(HOMESERVER_DIR)/matrix-test-server.sh logs

matrix-status:
	bash $(HOMESERVER_DIR)/matrix-test-server.sh status

# Render both Desktop screenshots with the local Synapse showcase, without a display server.
SCREENSHOT_OUT_DIR ?= docs/images
screenshots:
	@curl --noproxy '*' --fail --silent --max-time 2 http://127.0.0.1:$(MATRIX_PORT)/_matrix/client/versions >/dev/null || bash $(HOMESERVER_DIR)/matrix-test-server.sh up
	SEED_SERVER=synapse SEED_SUFFIX=.demo python3 $(HOMESERVER_DIR)/seed-showcase.py
	dotnet run --project src/RSMatrix.Screenshots -- "$(abspath $(SCREENSHOT_OUT_DIR))" "$(CURDIR)/temp/screenshots" $(MATRIX_PORT)

# Signs in to the local server as DESKTOP_USER (make desktop DESKTOP_USER=bob).
# Local data starts fresh, because a recreated server no longer knows the old device.
desktop:
	rm -rf $(DESKTOP_DATA)
	dotnet run --project $(DESKTOP_PROJECT) -- --data-dir $(DESKTOP_DATA) \
		--homeserver http://127.0.0.1:$(DESKTOP_PORT) --user @$(DESKTOP_USER):localhost --password rsmatrix-test-password \
		--recovery-key-file $(DESKTOP_RECOVERY_KEY_FILE)

desktop-bob:
	$(MAKE) desktop DESKTOP_USER=bob

# A fresh pair of devices, using the same recovery files as the single-user shortcuts.
desktop-pair:
	rm -rf temp/desktop-data/pair
	dotnet run --project $(DESKTOP_PROJECT) -- --data-dir temp/desktop-data/pair \
		--user @alice:localhost --homeserver http://127.0.0.1:$(MATRIX_PORT) --password rsmatrix-test-password \
		--recovery-key-file temp/desktop-data/alice.recovery-key \
		--user @bob:localhost --homeserver http://127.0.0.1:$(MATRIX_PORT) --password rsmatrix-test-password \
		--recovery-key-file temp/desktop-data/bob.recovery-key

# Opens the sign-in screen pointed at the local OAuth Synapse + MAS server (kept across runs so resume works too; delete temp/desktop-data/oauth to start fresh).
desktop-oauth:
	dotnet run --project $(DESKTOP_PROJECT) -- --data-dir temp/desktop-data/oauth \
		--homeserver http://127.0.0.1:$(MATRIX_OAUTH_PORT)

# A real account: signs in through the dialog once, then resumes the stored session.
desktop-real:
	dotnet run --project $(DESKTOP_PROJECT) -- --data-dir $(DESKTOP_REAL_DATA)
desktop-real-release:
	dotnet run --configuration Release --project $(DESKTOP_PROJECT) -- --data-dir $(DESKTOP_REAL_DATA)

test-desktop:
	dotnet run --project src/RSMatrix.Desktop.Tests

# The desktop app as a self-contained AppImage for x86-64 Linux.
appimage:
	rm -rf $(APPDIR) $(APPIMAGE)
	dotnet publish $(DESKTOP_PROJECT) --configuration Release --runtime linux-x64 --self-contained --output $(APPDIR)/usr/lib/rsmatrix
	python3 packaging/notices.py --publish linux-x64 $(APPDIR)/usr/lib/rsmatrix/Notices.txt
	mkdir -p $(APPDIR)/usr/share/applications $(APPDIR)/usr/share/metainfo
	cp packaging/linux/AppRun packaging/linux/io.github.rschili.RSMatrix.desktop packaging/linux/rsmatrix.png $(APPDIR)/
	cp packaging/linux/io.github.rschili.RSMatrix.desktop $(APPDIR)/usr/share/applications/
	cp packaging/linux/io.github.rschili.RSMatrix.appdata.xml $(APPDIR)/usr/share/metainfo/
	chmod -R a+rX $(APPDIR)
	@test -x $(APPIMAGETOOL) || { curl -fL -o $(APPIMAGETOOL) https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage && chmod +x $(APPIMAGETOOL); }
	ARCH=x86_64 APPIMAGE_EXTRACT_AND_RUN=1 $(APPIMAGETOOL) $(APPDIR) $(APPIMAGE)

# The desktop app as a self-contained zip for x64 Windows. The debug symbols of the native libraries alone are 100 MB.
windows-zip:
	rm -rf $(WINDOWS_DIR)
	dotnet publish $(DESKTOP_PROJECT) --configuration Release --runtime win-x64 --self-contained --output $(WINDOWS_DIR)/RSMatrix-$(VERSION)
	python3 packaging/notices.py --publish win-x64 $(WINDOWS_DIR)/RSMatrix-$(VERSION)/Notices.txt
	cd $(WINDOWS_DIR) && zip -qr $(notdir $(WINDOWS_ZIP)) RSMatrix-$(VERSION) -x '*.pdb' '*.xml'

# The desktop app as a zipped app bundle for Apple Silicon Macs. Apple Silicon only runs signed code, so rcodesign
# gives the bundle the free ad-hoc signature. rcodesign only seals code in Contents/MacOS, which works because the
# app is published as a single file.
mac-zip:
	rm -rf $(MAC_APP) $(MAC_ZIP)
	dotnet publish $(DESKTOP_PROJECT) --configuration Release --runtime osx-arm64 --self-contained --output $(MAC_APP)/Contents/MacOS
	rm $(MAC_APP)/Contents/MacOS/*.pdb $(MAC_APP)/Contents/MacOS/*.xml
	mkdir -p $(MAC_APP)/Contents/Resources
	python3 packaging/notices.py --publish osx-arm64 $(MAC_APP)/Contents/Resources/Notices.txt
	cp packaging/macos/rsmatrix.icns $(MAC_APP)/Contents/Resources/
	sed 's/{version}/$(VERSION)/g' packaging/macos/Info.plist > $(MAC_APP)/Contents/Info.plist
	@test -x $(RCODESIGN) || { curl -fL https://github.com/indygreg/apple-platform-rs/releases/download/apple-codesign%2F$(RCODESIGN_VERSION)/apple-codesign-$(RCODESIGN_VERSION)-x86_64-unknown-linux-musl.tar.gz \
		| tar -xz -C $(MAC_DIR) --strip-components=1 --wildcards '*/rcodesign'; }
	$(RCODESIGN) sign $(MAC_APP)
	cd $(MAC_DIR) && zip -qry $(notdir $(MAC_ZIP)) $(notdir $(MAC_APP))

# The version's section of the changelog, which NuGet shows as release notes. The GitHub release notes are the template
# with the version filled in, followed by that section. Without SDK changes the template's NuGet line is left out.
release-notes:
	mkdir -p $(dir $(RELEASE_NOTES))
	awk 'index($$0, "## [") == 1 { p = index($$0, "## [$(VERSION)]") == 1; next } p' CHANGELOG.md > $(CHANGELOG_SECTION)
	{ sed -e 's/{version}/$(VERSION)/g' $(if $(SDK_CHANGED),,-e '/^- SDK:/d') packaging/release-notes.md; \
		cat $(CHANGELOG_SECTION); } > $(RELEASE_NOTES)

# The interop tests against matrix-rust-sdk run when the peer is built; without cargo they are skipped.
rust-peer:
	@if command -v cargo >/dev/null; then cargo build --release --manifest-path $(RUST_PEER_DIR)/Cargo.toml; \
	else echo "cargo not found: the matrix-rust-sdk interop tests will be skipped"; fi

test-integration: rust-peer
	RSMATRIX_INTEGRATION_URL="http://127.0.0.1:$(MATRIX_PORT)" \
		RSMATRIX_OAUTH_INTEGRATION_URL="http://127.0.0.1:$(MATRIX_OAUTH_PORT)" \
		RSMATRIX_CONTINUWUITY_INTEGRATION_URL="http://127.0.0.1:$(MATRIX_CONTINUWUITY_PORT)" \
		RSMATRIX_RUST_PEER="$$(test -x $(RUST_PEER) && realpath $(RUST_PEER))" \
		dotnet run --configuration Release --project $(INTEGRATION_PROJECT) -- --report-trx --maximum-parallel-tests 12

ide:
	code .

clean-release:
	rm -rf src/RSMatrix/bin/Release/

nuget-key-check:
	@test -n "$(NUGET_KEY)" || { echo "Set NUGET_KEY."; exit 1; }
	@# An empty upload publishes nothing, but NuGet checks the key first and answers 401 or 403 for a bad one.
	@status=$$(curl -s -o /dev/null -w '%{http_code}' -X PUT -H 'Content-Length: 0' -H 'X-NuGet-ApiKey: $(NUGET_KEY)' \
		https://www.nuget.org/api/v2/package); \
		case $$status in 000|401|403) echo "NuGet rejects NUGET_KEY (HTTP $$status). It may have expired."; exit 1;; esac

nuget-push: clean-release release-notes
	@# MSBuild reads environment variables as properties; on the command line, commas and semicolons would split the text.
	PackageReleaseNotes="$$(cat $(CHANGELOG_SECTION))" dotnet pack src/RSMatrix --configuration Release
	dotnet nuget push src/RSMatrix/bin/Release/*.nupkg --api-key "$$NUGET_KEY" --source https://api.nuget.org/v3/index.json --skip-duplicate

# Publishes the desktop app as a GitHub release, tagged v<version> on the current commit, and the SDK to NuGet when it
# changed since the last release. Safe to run again after a failure: NuGet skips a version it already has.
publish:
	$(if $(SDK_CHANGED),@$(MAKE) --no-print-directory nuget-key-check,@echo "No SDK changes since $(LAST_RELEASE): skipping NuGet.")
	@gh auth status >/dev/null 2>&1 || { echo "gh isn't signed in to GitHub, run gh auth login."; exit 1; }
	@git diff --quiet HEAD || { echo "Uncommitted changes, commit them first."; exit 1; }
	@test -n "$$(git branch -r --contains HEAD)" || { echo "HEAD is not pushed yet."; exit 1; }
	$(MAKE) appimage windows-zip mac-zip release-notes
	$(if $(SDK_CHANGED),$(MAKE) nuget-push)
	gh release create v$(VERSION) $(APPIMAGE) $(WINDOWS_ZIP) $(MAC_ZIP) --target $$(git rev-parse HEAD) \
		--title "RSMatrix $(VERSION)" --notes-file $(RELEASE_NOTES)
	git fetch --tags