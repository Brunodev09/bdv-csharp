# wgpu-native v29.0.1.1 (macOS arm64 · Windows x64 / arm64)

From https://github.com/gfx-rs/wgpu-native/releases/tag/v29.0.1.1 (published 2026-06-23), verified by SHA-256 against
GitHub's asset digests:

- `wgpu-macos-aarch64-release.zip`: a5797a37b1adf720bcd5dcffb291edbbd5b7b14be0a3874c28e6393a655a7a3e
- `wgpu-macos-aarch64-debug.zip`: a5db38f501fcc8cd8e4e5a122bb36dfa6849dd0a3c65b658af8bf1d45a765379

Kept: `lib/libwgpu_native.dylib`, `include/webgpu/{webgpu.h,wgpu.h}`, `wgpu-native-meta/webgpu.yml` (the
machine-readable API spec, usable to generate bindings). The static `.a` libraries were dropped (not needed for P/Invoke).
`debug/` has wgpu's validation and better error messages; `release/` is for shipping and benchmarks.

Windows (added 2026-11-11, MALLEUS ships to Windows): the RELEASE builds only, verified by SHA-256 against GitHub's asset
digests; the API spec (`webgpu.yml`) and headers are identical to the macOS ones (line endings aside), so the engine's
generated bindings fit:

- `wgpu-windows-x86_64-msvc-release.zip`: 7e67d7445c42aeb85e30f88930fd8d7d83ee769e3390aeb1ada75ebf3cf78132 → `release/lib/win-x64/wgpu_native.dll`
- `wgpu-windows-aarch64-msvc-release.zip`: 4a876421a8c1e5fe72f849b3722214280fe485cb1c56f77f8b0c82414be5b29f → `release/lib/win-arm64/wgpu_native.dll`

The build picks the library for its TARGET (BdvEngine.csproj: `dotnet publish -r win-x64` on the Mac ships the Windows DLL;
an app passes its RID to the engine as `BdvTargetRid` through its ProjectReference — see Malleus.csproj).
