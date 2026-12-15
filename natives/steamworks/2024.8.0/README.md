# Steamworks: Valve's steam_api + the Steamworks.NET binding (2024.8.0, Steamworks SDK 1.60)

Added 2026-11-11 for co-op (docs/native/net.md: the Steam transport, assembly BdvEngine.Steam). The user approved both
downloads.

- **Binding** — Steamworks.NET 2024.8.0 (MIT, Riley Labrecque), NuGet package `steamworks.net.2024.8.0.nupkg` from
  nuget.org (937 664 bytes). The package carries only the managed wrapper, one per platform; the two kept differ in the
  native library they import:
  - `win-x64/Steamworks.NET.dll` (imports `steam_api64`): sha256 32806bcb74749881a1d08192224dbba8522954d45a4c960d32bab1551fb22ec2
  - `osx/Steamworks.NET.dll` (imports `steam_api` → `libsteam_api.dylib`; Intel Macs): sha256 639c8a578eb2cb9c5f99af08b12fca5a0210fb94742dad95ce3f36eb9f0c8f21
  - `osx-arm64/Steamworks.NET.dll` — the `osx` wrapper with ONE change: its PE COFF machine field 0x8664 (AMD64) → 0xAA64
    (ARM64). Every 64-bit variant in the package is IL-only but marked AMD64, and .NET on Apple Silicon refuses to load
    an AMD64-marked assembly ("architecture not compatible"); the IL itself is architecture-neutral, and macOS arm64 uses the
    same Steam struct packing as macOS x64. Patched 2026-11-11 (MIT permits modification): sha256 d272781f3030fec274770d7c5b816088cb1966a67b3b1bbe0a86439d29683fa6
- **Valve's redistributables** (the Steamworks SDK 1.60 `redistributable_bin`, shipped beside a game), from the binding's
  repository at tag 2024.8.0, `com.rlabrecque.steamworks.net/Plugins/`:
  - `win-x64/steam_api64.dll` (PE32+ x86-64, 300 392 bytes): sha256 1add7f151fa644870a735ae86e68d1f019f296130d8e7c0a7ed3ecc7482dccbc
  - `osx/libsteam_api.dylib` (universal: i386, x86_64, arm64; signed com.valvesoftware.steam, team MXGJJ98X76; 610 384 bytes):
    sha256 025a42fe02a40411429bc6afa7ff0092547408b03bf57d89da68413faed80176

The same files are in Valve's SDK (partner.steamgames.com → `sdk/redistributable_bin/win64`, `/osx`). Development runs as
AppID 480 (Spacewar, `steam_appid.txt` next to the executable); the game's own AppID replaces it at release. Steam must be
running and logged in; one Steam user per machine (local two-instance tests use the UDP transport).
