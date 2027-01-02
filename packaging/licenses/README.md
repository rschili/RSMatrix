# Release notices

Run `dotnet restore src` and `python3 packaging/notices.py` from the repository root. CI compares the resolved runtime package names, license declarations and notice filenames with `packages.list`. Version updates pass as long as these stay the same. The list covers the three Desktop platforms together, excluding build tools and WebAssembly. A package can contain several components with different licenses.

When the check reports a change:

1. Compare the old and new packages’ license and notice files. For missing texts, use the repository revision in the `.nuspec`. Check for changes to bundled components such as fonts and native libraries. Review new SDK dependencies separately so their notices also reach bot authors.
2. Update the texts below if necessary. The release script reads available license and notice files directly from restored packages, includes the matching .NET runtime notices and combines identical texts. If a package uses another filename, update `package_notices` in `packaging/notices.py`.
3. Run `python3 packaging/notices.py --inventory > packaging/licenses/packages.list`, review the diff and rerun the check.

`make appimage`, `make windows-zip` and `make mac-zip` produce `Notices.txt` beside the executable or in the Mac bundle’s `Contents/Resources`. Open **About RSMatrix → Licenses and notices…** in a packaged app. A plain `dotnet publish` skips this packaging step.

## Sources outside the package files

- [Avalonia license](https://github.com/AvaloniaUI/Avalonia/blob/f82550b9cd828c89a362de308cf57e433b6f147f/licence.md) and [notices](https://github.com/AvaloniaUI/Avalonia/blob/f82550b9cd828c89a362de308cf57e433b6f147f/NOTICE.md), [AngleSharp](https://github.com/AngleSharp/AngleSharp/blob/268dc077bf8a2aa435c2373a40b452c446e24109/LICENSE), [Markdig](https://github.com/xoofx/markdig/blob/cb5bff386939a02c506417748a911e92a929890f/license.txt), [MicroCom](https://github.com/kekekeks/MicroCom/blob/cd2fa3c89525fbe7b46bd13f9ec8c77bd829e815/LICENSE) and [Tmds.DBus](https://github.com/tmds/Tmds.DBus/blob/b4a7fed0b878f74cb54f7cca84d2889af4e596ba/COPYING).
- [Inter 3.019](https://github.com/rsms/inter/blob/0a5106e0b/LICENSE.txt) with the embedded fonts’ copyright. Noto Color Emoji’s OFL is beside the font in Desktop.
- [Kenney Interface Sounds 1.0](https://kenney.nl/assets/interface-sounds), CC0 1.0. See [Kenney.txt](Kenney.txt) for the source files. The default `Default.wav` comes from `Audio/drop_003.ogg` (Git blob ID `3213b02507448aaa36c0fa0bd1ac0b6fa3de391d`).
- [OtoLogic Anime Motion](https://otologic.jp/free/se/anime-motion01.html), CC BY 4.0. Keep [OtoLogic.txt](OtoLogic.txt) with the sounds when redistributing them.
- [AppImage runtime](https://github.com/AppImage/type2-runtime/blob/fedfad5/LICENSE), its runtime source header, the dependency texts referenced there and [mimalloc](https://github.com/microsoft/mimalloc/blob/2ee7ccfd8929cb22178d678b9855fdf1b10327b0/LICENSE) from the [runtime Makefile](https://github.com/AppImage/type2-runtime/blob/fedfad5/src/runtime/Makefile). Check the actual runtime with `--appimage-version` when packaging Linux. It is downloaded by appimagetool, outside NuGet.
- The SDK includes `src/RSMatrix/THIRD-PARTY-NOTICES.txt`. Check the installed Bouncy Castle license, [JZlib](https://github.com/bcgit/bc-csharp/blob/4007498b13582d90ee1eda5d9920c324428b98b3/crypto/src/util/zlib/JZlib.cs), [BZip2](https://github.com/bcgit/bc-csharp/blob/4007498b13582d90ee1eda5d9920c324428b98b3/crypto/src/util/bzip2/CBZip2InputStream.cs), [Apache Ant attribution](https://github.com/apache/ant/blob/master/NOTICE) and [Apache 2.0](https://www.apache.org/licenses/LICENSE-2.0.txt) when upgrading.
