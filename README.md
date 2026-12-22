# RealLauncher

Launcher for the RealClient mod (Minecraft 1.21.11 + Fabric Loader).

## Download

Get the latest build from [Releases](https://github.com/Yanderov/RealLauncher/releases/latest):

- **`RealLauncher.exe`** - run it, press Play. Everything (game, libraries, assets, mods and the
  client's own configs/data) downloads into `C:\RealClient` and updates from the latest
  RealClient GitHub release automatically.

## Requirements

- Windows 10/11 x64
- .NET 10 Desktop Runtime (for the release exe) - or use the self-contained build when published
- Java 21 is located automatically (JDK/JRE on PATH or common install folders)

## Source code

C# / WinForms (.NET 10) host + WebView2 UI. The exe is a framework-dependent
single-file publish (WebView2Loader is embedded, so the exe works on its own).

```
RealLauncher.csproj        net10.0-windows, WinForms, WebView2 (NuGet), icon.ico
icon.ico                   app/exe/window icon (silver "R")
RealLauncher\
  Program.cs               entry point: single-instance mutex, splash,
                           web-asset extraction (skipped when up to date)
  SplashForm.cs            loading screen with the R logo
  LauncherForm.cs          WebView2 host, JS bridge (drag/minimize/exit,
                           F9/F8 hotkeys), downloads into C:\RealClient
                           (SHA1/SHA256, parallel, retries) and game launch
                           (Fabric KnotClient, offline UUID, Java search)
web\                       the whole UI (embedded into the exe as web__* resources)
  index.html style.css bootstrap-icons.css vendor.js webview_stub.js
  src\  download.js (Mojang/Fabric/Modrinth/GitHub plan), views.js, controller.js ...
  assets\  images/fonts, logo.png (static silver R)
original-bundle\           deps.json/runtimeconfig.json from the original exe
```

How it works: `web/src/download.js` builds the full download plan (Minecraft
1.21.11, Fabric Loader/API, RealClient mod, assets) and sends it to the host
(`START_CLIENT`). The host downloads everything into `C:\RealClient`, reports
progress back to the UI, extracts natives, finds Java 21+ and launches
`net.fabricmc.loader.impl.launch.knot.KnotClient`. Notable optimizations:
buffered batched logging (no per-message disk writes on the UI thread),
connection pooling + decompression for downloads, one-pass jar scan, and
skipping already-extracted web assets/natives on repeat launches.

### Build

Requires the .NET 10 SDK:

```bat
:: or just run build.bat
dotnet publish -c Release -r win-x64 --self-contained false -p:DebugType=none -p:DebugSymbols=false
:: result: bin\Release\net10.0-windows\win-x64\publish\RealLauncher.exe
```
