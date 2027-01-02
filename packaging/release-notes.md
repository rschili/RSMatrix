![Two accounts in the sidebar and a chat with a picture, a formatted list, reactions and a thread](https://raw.githubusercontent.com/rschili/RSMatrix/v{version}/docs/images/desktop-chat.png)

![Two Classic chats in separate windows beside a compact room list for both accounts](https://raw.githubusercontent.com/rschili/RSMatrix/v{version}/docs/images/desktop-accounts.png)

- SDK: [RSMatrix {version} on NuGet](https://www.nuget.org/packages/RSMatrix/{version})
- Desktop app for x86-64 Linux: `RSMatrix-{version}-x86_64.AppImage`. Make it executable and start it.
- Desktop app for Windows: `RSMatrix-{version}-win-x64.zip`. Unzip it and start `RSMatrix.Desktop.exe`. The app isn't signed, so Windows asks once before starting it: "More info", then "Run anyway".
- Desktop app for Apple Silicon Macs: `RSMatrix-{version}-osx-arm64.zip`. Unzip it and start `RSMatrix.app`. The app isn't notarized, so macOS blocks the first start; allow it under System Settings → Privacy & Security → "Open Anyway". If macOS calls the app damaged, run `xattr -dr com.apple.quarantine RSMatrix.app` in Terminal.
