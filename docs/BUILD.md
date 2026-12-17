# Build

Install the .NET 9 SDK and Visual Studio 2022 Community or Build Tools with the Desktop development with C++ workload. Then run:

```powershell
.\build.ps1
.\Launch.ps1
```

If Windows blocks unsigned scripts, run `powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1`. This applies only to that process.

Output is in `dist/MCCTheaterCapture/`. A development build uses the installed .NET Desktop Runtime and WebView2 Runtime. Dependencies under `deps/` are checked against `deps/vendor-identities.json` before building.

## Standalone package

Supply a complete Microsoft Fixed Version x64 WebView2 runtime directory:

```powershell
.\package.ps1 -Build -WebView2Runtime 'C:\Dependencies\WebView2Runtime'
```

The pinned runtime download and SHA-256 are recorded in `deps/WebView2Fixed/manifest.json`. Its extracted browser files stay local. If placed at the default versioned path beneath `deps/WebView2Fixed/`, omit `-WebView2Runtime`.

Packaging creates `MCCTheaterCapture.zip` and `FFmpeg-source.zip` in a new folder under `dist/releases/`. Distribute both downloads together; only the application ZIP is needed at runtime. Required notices are retained. Use `-DotNetPath` to select the SDK for publishing; `-Build` also requires `dotnet` on PATH.

## Single executable

```powershell
.\build-single.ps1
```

This writes one self-contained `MCCTheaterCapture.exe` (about 365 MB) and `FFmpeg-source.zip` to `dist/MCCTheaterCapture-single/`. .NET, the Fixed Version WebView2 runtime, FFmpeg, the native host and notices are all inside the executable; it takes the same `-WebView2Runtime` argument as `package.ps1`. On first launch the contents are extracted to `%TEMP%\.net\MCCTheaterCapture\` (about 800 MB), and user data lives in `%LOCALAPPDATA%\MCCTheaterCapture\UserData` rather than beside the executable. Distribute `FFmpeg-source.zip` alongside it as a separate download.

## Releases and updates

Installed apps update themselves from the latest GitHub release, so stamp both downloads with the release version:

```powershell
.\package.ps1 -Build -Version 0.5.0
.\build-single.ps1 -Version 0.5.0
```

Before publishing, check both files against the tag. Replace `<id>` with the new folder under `dist/releases/`:

```powershell
.\tools\Test-ReleaseVersion.ps1 -Tag v0.5.0 -Zip dist\releases\<id>\MCCTheaterCapture.zip -Executable dist\MCCTheaterCapture-single\MCCTheaterCapture.exe
```

Create the release as a draft, upload every file, then publish it. Keep the asset names `MCCTheaterCapture.zip` and `MCCTheaterCapture.exe`; each build looks for its own. Drafts and prereleases are never offered. Builds made without `-Version` are 0.0.0 and never update themselves.

The app verifies each download against the SHA-256 that GitHub publishes. That catches damaged files, but the app is not code-signed, so it cannot detect a release published from a compromised GitHub account.

Update checks: `dotnet run --project tests/Updates/UpdateTests.csproj -c Release`.

FFmpeg rebuild instructions, source identities, and configuration are in `deps/FFmpeg/`. The matching source archives are retained for reproducible source bundles.

Only the standard app and required build inputs are shared. Local data and generated output are excluded by `.gitignore`.
