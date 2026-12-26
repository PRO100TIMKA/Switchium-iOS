# Notice

## Provenance

Switchium-iOS continues from this chain of projects:

```
Ryujinx  ->  MeloNX (Stossy11 and contributors)  ->  MeloVertex (VertexSelection)  ->  Meliora (Quancore21)  ->  Switchium-iOS (PRO100TIMKA)
```

Original copyright and license notices are kept in [LICENSE.txt](LICENSE.txt) and in the headers of source files. All Switchium-iOS modifications (safe ZIP/ZIP64 validation, LayeredFS mod conflict analysis, runtime JIT/entitlement diagnostics, sanitized log export, RU+EN localization, OLED Dark theme, AVAudioSession lifecycle, iCloud backup exclusion, and ContentManager backport) are licensed under the **GNU Affero General Public License v3.0 (AGPL-3.0)**. Names of upstream developers and contributors are used only to credit their work, never to endorse or promote Switchium-iOS or Meliora.

## Third-party components

| Component | Where | License / note |
|---|---|---|
| SDL2 | `Dependencies/XCFrameworks/SDL2.xcframework` | zlib license (see SDL's own license text) |
| MoltenVK | `Dependencies/Dynamic Libraries/libMoltenVK.dylib` | Apache-2.0 (upstream: KhronosGroup/MoltenVK) |
| FFmpeg libraries (libavcodec, libavformat, libavutil, libavfilter, libswscale, libswresample) | `Dependencies/XCFrameworks/` and `Dependencies/Dynamic Libraries/` | LGPL. The bundled `libavcodec` reports "LGPL version 3 or later"; each framework carries a LICENSE file. Source: <https://ffmpeg.org> |
| libteakra, libSPIRV | `Dependencies/XCFrameworks/` | See the respective upstream projects |
| navigation-stack-backport, SwiftSVG | Swift Package Manager (`Package.resolved`) | See the respective upstream repositories |
| AirKit | credited in `App/UI/Emulation/AirPlay/Air.swift` | See <https://github.com/heestand-xyz/AirKit> |
| .NET packages (LibHac 0.19.0, Silk.NET, OpenTK, SDL2-CS, and others) | `Directory.Packages.props` | See each package on nuget.org |

If you spot a missing or inaccurate attribution, please open an issue.
