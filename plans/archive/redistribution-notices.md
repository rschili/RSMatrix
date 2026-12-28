---
description: Tell SDK consumers what they redistribute and ship the required notices with each Desktop release.
status: completed
---

# Redistribution notices

SDK consumers should be able to check the dependencies and reuse their notices. Desktop users should be able to read licenses from the downloaded app. Scope is current and future builds.

## In place

- [x] SDK: verified the NuGet package includes our MIT license and reusable notices for BouncyCastle.Cryptography 2.7.0, including JZlib and BZip2. NuGet restores Bouncy Castle separately. Desktop dependencies stay out of the SDK.
- [x] Desktop: collect license texts from restored packages, runtime packs and checked-in sources. Deduplicate matching notices, keep distinct copyright statements and offer **Licenses and notices…** in About in packaged apps. The notification chime matches Kenney’s CC0 `drop_003.ogg` from Interface Sounds 1.0.
- [x] CI and release builds compare runtime package names, declared licenses and notice filenames against a reviewed inventory. Versions are left out so routine dependency updates pass. See [release notices](../../packaging/licenses/README.md) for update steps and sources. The check flags changes for human review. It cannot detect missing upstream attributions.
- [x] Built and inspected the Linux AppImage and Windows and macOS archives. Checked platform-specific notices. The Mac signature resource list contains the correct SHA-256 for the notices file. `rcodesign verify` on Linux reports missing CMS data for the ad-hoc signatures and warns that its results are unreliable. Apple's `codesign --verify --deep --strict` remains a [macOS release check](../roadmap.md#checks-for-upcoming-releases).
- [x] Confirmed the original app icon and layout previews were created for RSMatrix. Opened and scrolled the About view with headless Avalonia using the notices extracted from the Linux AppImage.

## AppImage source distribution

The notice packaging is complete. How to offer matching Linux runtime sources remains a [release decision](../roadmap.md#checks-for-upcoming-releases). The [AppImage runtime build](https://github.com/AppImage/type2-runtime/blob/fedfad51acc2860b2916a1eef32ba4a500ff31ef/scripts/common/install-dependencies.sh) patches libfuse 3.15.0 and links it statically. [LGPL 2.1 §6(d)](https://www.gnu.org/licenses/old-licenses/lgpl-2.1.en.html#section6) allows equivalent access from the same place. A low-maintenance option is to host the sources, patch and build materials once per runtime revision in the same repository and link from each relevant release. Check `--appimage-version` at release time because appimagetool downloads a moving build.

[AppImage's maintainer](https://github.com/AppImage/AppImageKit/issues/877#issuecomment-1186825618) considers the launcher and its payload separate. The Linux x86-64 downloads for [KeePassXC 2.8.0-1](https://github.com/keepassxreboot/keepassxc/releases/tag/2.8.0) and [FreeCAD 26.3](https://github.com/FreeCAD/FreeCAD/releases/tag/26.3) both embed runtime `fedfad5`, like our test build. Neither release lists a separate runtime source download. That practice does not resolve the launcher's own source requirements.
