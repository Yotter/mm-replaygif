# ReplayGif for Mini Motorways

**ReplayGif** is a BepInEx mod for **Mini Motorways** that lets you export a timelapse GIF of your entire run directly from the Game Over screen with zero impact on gameplay, save files, or stats.

It records your run using deterministic command-log replay (ignoring player pauses, with a 500 MB emergency memory cap), adds a **Replay GIF** button directly above the Game Over screen's Photo Mode button, and opens a native Photo-Mode-style Replay GIF screen. Rendered timelapses capture your run with curved vehicle/train/ferry motion-blur trails and auto-save to the game's standard `Pictures/Mini Motorways/` folder.

<p align="center">
  <img src="https://github.com/user-attachments/assets/409c4b1d-48f7-4d07-ae4b-bef4aa50d0af" alt="Example Los Angeles 113-day timelapse GIF exported with ReplayGif" width="720" />
  <br />
  <em>Example exported 200× timelapse GIF (Los Angeles, 3,274 commuters over 113 days) with Photo Mode text overlay.</em>
</p>

<p align="center">
  <img src="docs/media/replay_gif_ui.png" alt="ReplayGif native Photo-Mode-style editor UI" width="720" />
  <br />
  <em>Photo-Mode-style Replay GIF screen: centered Pins and Text Overlay options, Back button, and right-side GIF export button.</em>
</p>

---

## Installation

ReplayGif runs on **BepInEx 5** for the Windows Steam version of **Mini Motorways** (Unity `2022.3.62f2`, 32-bit `x86`). Choose either:
- **[Quick Install (All-in-One ZIP)](#quick-install-all-in-one-zip)** — easiest option for players; includes everything preconfigured in one archive.
- **[Building from Source (Manual Zero-Trust Setup)](#building-from-source-manual-zero-trust-setup)** — install every dependency yourself directly from its official upstream source (BepInEx, Unity, Microsoft) and inspect & compile `ReplayGif.dll` locally without trusting any pre-built binaries from this repository.

---

### Quick Install (All-in-One ZIP)

*Skip this section and go to [Building from Source](#building-from-source-manual-zero-trust-setup) if you prefer to install BepInEx manually and compile the mod yourself.*

**Requirements:**
- **Mini Motorways** installed and up to date via Steam (Windows).
- **Microsoft Visual C++ Redistributable (`x86`)** — usually already installed by Steam/Windows; only needed if BepInEx fails to load at all (see [Troubleshooting](#troubleshooting)).

**First-time install:**
1. Download **`ReplayGif-vX.Y.Z-AllInOne.zip`** from the latest release on the [ReplayGif Releases page](https://github.com/Yotter/mm-replaygif/releases).
   - This bundle includes **BepInEx 5 (`win_x86`)**, the **Windows unstripped Mono core libraries** (`unstripped_corlib\`, required because Mini Motorways ships a stripped `mscorlib.dll`), preconfigured `doorstop_config.ini` and `BepInEx\config\BepInEx.cfg`, and `ReplayGif.dll`.
2. *(Windows 11 tip)* Right-click the downloaded `.zip` file → **Properties** → if an **Unblock** checkbox appears at the bottom, check it and click **OK**.
3. Open your Mini Motorways installation folder from Steam:
   - In Steam, right-click **Mini Motorways** → **Manage** → **Browse local files**.
   - *(Default path: `C:\Program Files (x86)\Steam\steamapps\common\Mini Motorways`)*
4. Extract **all contents** of the `.zip` archive directly into the Mini Motorways root folder — right next to `Mini Motorways.exe` (**not** inside an extra subfolder). Your folder should look like this:
   ```text
   Mini Motorways/
   ├── BepInEx/
   │   ├── config/
   │   │   └── BepInEx.cfg
   │   ├── core/
   │   └── plugins/
   │       └── ReplayGif.dll
   ├── Mini Motorways_Data/
   ├── MonoBleedingEdge/
   ├── unstripped_corlib/
   │   ├── mscorlib.dll
   │   └── ...
   ├── .doorstop_version
   ├── changelog.txt
   ├── doorstop_config.ini
   ├── Mini Motorways.exe
   ├── UnityCrashHandler32.exe
   ├── UnityPlayer.dll
   ├── winhttp.dll
   ├── LICENSE
   └── THIRD-PARTY-LICENSES.txt
   ```
5. Launch **Mini Motorways** through Steam.
6. **Verify the installation:**
   - Open `<Mini Motorways>\BepInEx\LogOutput.log` in Notepad and look for:
     ```text
     [Info   : ReplayGif] ReplayGif v1.0.0 loaded — command log recorder and Game Over GIF editor active ...
     ```
   - Play any city until Game Over — a **Replay GIF** button will appear directly above the Photo Mode button on the Game Over screen.

**Updating ReplayGif (if you already completed the All-in-One setup):**
1. Download the standalone **`ReplayGif.dll`** from the latest release on the [ReplayGif Releases page](https://github.com/Yotter/mm-replaygif/releases).
2. *(Windows 11 tip)* Right-click `ReplayGif.dll` → **Properties** → check **Unblock** (if shown) → **OK**.
3. Make sure Mini Motorways is closed, then replace `<Mini Motorways>\BepInEx\plugins\ReplayGif.dll`.

> **Bundled third-party components:** The All-in-One ZIP redistributes unmodified **BepInEx 5** & **UnityDoorstop** ([BepInEx/BepInEx](https://github.com/BepInEx/BepInEx), LGPL-2.1), its bundled **HarmonyX** / **MonoMod** / **Mono.Cecil** libraries (MIT), and unmodified **Windows Mono Base Class Libraries** from Unity's open-source Mono runtime ([Unity-Technologies/mono](https://github.com/Unity-Technologies/mono), MIT). Full license notices are included in `THIRD-PARTY-LICENSES.txt`. No Mini Motorways game files or proprietary `UnityEngine.*.dll` files are bundled.

---

### Building from Source (Manual Zero-Trust Setup)

This path does not use any pre-built binaries or archives from this repository. Every third-party component is obtained directly from its official upstream release, and `ReplayGif.dll` is compiled directly from the source code in this repo.

**Requirements:**
- **Mini Motorways** installed and up to date via Steam (Windows).
- **BepInEx 5 (`5.4.23.x`, 32-bit `win_x86`)** — from [BepInEx GitHub Releases](https://github.com/BepInEx/BepInEx/releases).
- **Unity Editor `2022.3.62f2` (Windows)** — only needed temporarily to copy the official Windows unstripped Mono core libraries (`unityjit-win32`), after which it can be uninstalled.
- **[.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)** — required to build the full solution (`ReplayGif.sln`) and run the `.\replaygif.ps1` CLI (`ReplayGifCli` targets `net9.0`). *(Building only `ReplayGif.csproj` works with any .NET 6+ SDK, though the .NET 9.0 SDK is recommended so every project and script in the repo works out of the box.)*
- **[Git](https://git-scm.com/downloads/win)** (or download the repository source ZIP from GitHub).
- **Internet access on first build** — `dotnet build` restores the standard `NETStandard.Library` reference pack from NuGet (no third-party NuGet packages are used).

> **Note:** Complete Steps 1–3 **before** running `dotnet build`, because `ReplayGif.csproj` compiles directly against the game's managed DLLs and BepInEx's core DLLs.

#### Step 1: Install BepInEx 5 (`win_x86`)

> **Important:** Even on **64-bit Windows 10/11**, the Steam version of Mini Motorways is a **32-bit (`x86`)** Unity Mono game (you will see `UnityCrashHandler32.exe` and `MonoBleedingEdge\` in its folder). You **must** download the **`win_x86`** build of **BepInEx 5** (`BepInEx_win_x86_5.4.23.x.zip`) — **not** `win_x64` and **not** BepInEx 6. Using `win_x64` will cause BepInEx to silently fail to load.

1. Open the [BepInEx GitHub Releases](https://github.com/BepInEx/BepInEx/releases) page and download the latest **5.4.23.x** **`BepInEx_win_x86_5.4.23.x.zip`** archive (v5.4.23.5 or newer is recommended for Unity 2022.3 compatibility).
2. *(Windows 11 tip)* Right-click the downloaded `.zip` file → **Properties** → if an **Unblock** checkbox appears at the bottom, check it and click **OK**.
3. Open your Mini Motorways installation folder from Steam (**Right-click Mini Motorways → Manage → Browse local files**; default: `C:\Program Files (x86)\Steam\steamapps\common\Mini Motorways`).
4. Extract **all contents** of the `.zip` archive directly into the Mini Motorways root folder — right next to `Mini Motorways.exe` (**not** inside an extra `BepInEx_win_x86_...` subfolder).

#### Step 2: Add Windows Unstripped Mono Core Libraries (`unstripped_corlib`)

Mini Motorways ships a **stripped** `Mini Motorways_Data\Managed\mscorlib.dll` that omits `System.Reflection.Module.GetPEKind`, which causes BepInEx's preloader to crash on startup (`preloader_*.log`) before generating `BepInEx\plugins\` or `LogOutput.log`.

> **Important (Windows vs. Linux corlibs):** Starting in Unity 2021.2+, Mono core libraries are **OS-specific** (`unityjit-win32` vs. `unityjit-linux`). Do **not** use the archive from `unity.bepinex.dev/corlibs/` on Windows — it contains the Linux profile (`Interop+Sys` / `System.Native`) and will cause Mini Motorways to hang on a black screen with `DllNotFoundException: System.Native`.

1. Verify your Mini Motorways Unity version if needed by right-clicking `UnityPlayer.dll` → **Properties → Details** (`Product version`, currently `2022.3.62f2`).
2. Install the matching **Windows Unity Editor** (`2022.3.62f2`) via [Unity Hub](https://unity.com/download) or the [Unity Download Archive](https://unity.com/releases/editor/archive) (only the base Windows Editor is required — no extra build modules are needed).
3. Create a folder named `unstripped_corlib` directly in your Mini Motorways root folder:
   ```text
   <Mini Motorways>\unstripped_corlib\
   ```
4. Copy all `.dll` files (`mscorlib.dll`, `System*.dll`, `netstandard.dll`, `Mono.Security.dll`, etc.) from Unity's `unityjit-win32` folder directly into `<Mini Motorways>\unstripped_corlib\`:
   ```text
   C:\Program Files\Unity\Hub\Editor\2022.3.62f2\Editor\Data\MonoBleedingEdge\lib\mono\unityjit-win32\
   ```
   *(Do **not** overwrite the game's original `Mini Motorways_Data\Managed\mscorlib.dll`. Once copied, you may uninstall the Unity Editor if you no longer need it.)*
5. Open `<Mini Motorways>\doorstop_config.ini` in Notepad, locate `dll_search_path_override =` under `[UnityMono]`, and set it to:
   ```ini
   dll_search_path_override = unstripped_corlib
   ```
   Save the file.

#### Step 3: Initialize BepInEx & Enable `HideManagerGameObject`

1. **Launch Mini Motorways once** through Steam, wait until the main menu loads, then **close the game**.
   - On first launch, BepInEx generates `BepInEx\plugins\`, `BepInEx\config\BepInEx.cfg`, and `BepInEx\LogOutput.log`.
   - Confirm that `BepInEx\plugins\`, `BepInEx\config\BepInEx.cfg`, and `BepInEx\LogOutput.log` now exist (and no new `preloader_*.log` error file was created). *(If not, see [Troubleshooting](#troubleshooting).)*
2. Open `<Mini Motorways>\BepInEx\config\BepInEx.cfg` in Notepad, find `[Chainloader]`, and change `HideManagerGameObject` from `false` to `true`:
   ```ini
   [Chainloader]
   HideManagerGameObject = true
   ```
   Save the file.
   - **Why this is required:** In Mini Motorways (Unity 2022.3), leaving `HideManagerGameObject = false` causes Unity to destroy the `BepInEx_Manager` `GameObject` on the first scene transition, triggering `Plugin.OnDestroy()` and immediately unpatching ReplayGif before the main menu loads.

#### Step 4: Clone, Review & Build ReplayGif

1. **Install the .NET 9.0 SDK and Git:**
   - Install the **.NET 9.0 SDK** from [Microsoft .NET 9.0 Downloads](https://dotnet.microsoft.com/download/dotnet/9.0) *(make sure to install the **SDK**, not just the Runtime)*, or install via WinGet in PowerShell:
     ```powershell
     winget install --id Microsoft.DotNet.SDK.9 --exact
     ```
   - If you don't already have Git, install it from [git-scm.com](https://git-scm.com/downloads/win) or via WinGet:
     ```powershell
     winget install --id Git.Git --exact
     ```
   - Open a **new** PowerShell window (so `PATH` updates take effect) and confirm the SDK is available:
     ```powershell
     dotnet --list-sdks
     ```
     *(You should see a `9.0.x` entry listed.)*
2. **Clone the repository:**
   ```powershell
   git clone https://github.com/Yotter/mm-replaygif.git
   cd mm-replaygif
   ```
3. *(Optional — for development/testing)* **Check `DebugMode` settings:**
   In the source tree, `ModDebugFlags.DebugMode` in `src/ReplayGif/DebugTools.cs` defaults to `false` (ready for normal play, with vanilla stats, achievements, and leaderboards intact). If you want to enable the `F6`/`F7` dev hotkeys or the CLI test harness for development/testing, see [Debug Tools](#debug-tools).
4. **Make sure Mini Motorways is closed**, then build and deploy `ReplayGif.dll`:
   - **Default Steam install path** (`C:\Program Files (x86)\Steam\steamapps\common\Mini Motorways`):
     ```powershell
     dotnet build src\ReplayGif\ReplayGif.csproj -c Release
     ```
   - **Custom Steam library path** (override `GameDir`):
     ```powershell
     dotnet build src\ReplayGif\ReplayGif.csproj -c Release "-p:GameDir=D:\SteamLibrary\steamapps\common\Mini Motorways"
     ```
   - This compiles `src\ReplayGif\bin\Release\ReplayGif.dll` and automatically copies it into `<Mini Motorways>\BepInEx\plugins\ReplayGif.dll` (look for `Deployed ReplayGif.dll -> ...` in the build output).
5. *(Optional)* **Build the full solution & use the automation CLI:**
   - Build both the mod and `ReplayGifCli` together:
     ```powershell
     dotnet build ReplayGif.sln -c Release
     ```
     *(Add `"-p:GameDir=..."` if Mini Motorways is in a custom folder.)*
   - Test the CLI wrapper (see [Automated Testing & Iteration CLI](#automated-testing--iteration-cli)):
     ```powershell
     .\replaygif.ps1 --help
     ```
   - If Windows blocks `.\replaygif.ps1` with a script execution policy error on a fresh Windows 11 setup, enable local scripts for your user once:
     ```powershell
     Set-ExecutionPolicy -Scope CurrentUser RemoteSigned
     ```
   - For a non-default Mini Motorways install path, pass `--game-dir "D:\path\to\Mini Motorways"` to `.\replaygif.ps1` or set `$env:MINI_MOTORWAYS_DIR = "D:\path\to\Mini Motorways"`.
6. **Launch Mini Motorways** through Steam and verify `[Info   : ReplayGif] ReplayGif ... loaded` in `<Mini Motorways>\BepInEx\LogOutput.log`.

---

### Uninstalling

- **Remove ReplayGif only:** Delete `<Mini Motorways>\BepInEx\plugins\ReplayGif.dll`.
- **Remove BepInEx completely:** Delete `BepInEx\`, `unstripped_corlib\`, `winhttp.dll`, `doorstop_config.ini`, `.doorstop_version`, `changelog.txt`, and any `preloader_*.log` files from the Mini Motorways root folder. Your saves, stats, and Steam Cloud data are not modified.

---

### Troubleshooting

- **BepInEx did not create `BepInEx\LogOutput.log` or `BepInEx\plugins\` on first launch:**
  - Check the Mini Motorways root folder for a `preloader_*.log` file. If it contains `System.MissingMethodException: Method not found: void System.Reflection.Module.GetPEKind(...)`, Doorstop is loading the game's stripped `mscorlib.dll` — make sure `unstripped_corlib\` contains the Windows `unityjit-win32` DLLs and `doorstop_config.ini` sets `dll_search_path_override = unstripped_corlib` (see [Step 2](#step-2-add-windows-unstripped-mono-core-libraries-unstripped_corlib)).
  - Verify you downloaded **`BepInEx_win_x86`** (32-bit), **not** `win_x64`.
  - Verify `winhttp.dll`, `doorstop_config.ini`, `BepInEx\`, and `unstripped_corlib\` are directly inside the Mini Motorways root folder alongside `Mini Motorways.exe` (not nested inside an extra subfolder).
  - Check Windows Security / antivirus protection history in case `winhttp.dll` was quarantined, and make sure the downloaded `.zip` was unblocked in **Properties** before extracting.
  - Install the **[Microsoft Visual C++ Redistributable (`x86`)](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist)** (`vc_redist.x86.exe` — choose **X86** even on 64-bit Windows, because Mini Motorways and BepInEx are 32-bit).
- **Game launches to a permanent black screen after adding `unstripped_corlib`:**
  - Check `%USERPROFILE%\AppData\LocalLow\Dinosaur Polo Club\Mini Motorways\Player.log`. If you see `DllNotFoundException: System.Native` (`Interop+Sys.LChflagsCanSetHiddenFlag`), your `unstripped_corlib\` folder contains **Linux** corlibs (such as the archive from `unity.bepinex.dev/corlibs/`) instead of **Windows** (`unityjit-win32`) corlibs. Replace them with the Windows `unityjit-win32` DLLs from Unity `2022.3.62f2` (or from the All-in-One release ZIP).
- **BepInEx and ReplayGif appear in `LogOutput.log`, but the mod does nothing in-game (e.g., `Debug fast-forward DISABLED` logs immediately after `Chainloader startup complete`):**
  - Open `<Mini Motorways>\BepInEx\config\BepInEx.cfg` and make sure `HideManagerGameObject = true` under `[Chainloader]`. When set to `false`, Unity destroys `BepInEx_Manager` on the first scene load and unpatches the mod before the main menu appears.
- **BepInEx loaded, but ReplayGif does not appear in `LogOutput.log`:**
  - Confirm `ReplayGif.dll` is inside `BepInEx\plugins\` (not `BepInEx\core\` or the game root).
  - Right-click `ReplayGif.dll` → **Properties** → check **Unblock** (if shown) → **OK**.
  - Check `BepInEx\LogOutput.log` for `[Error]` or `[Fatal]` entries.
- **`dotnet build` fails with missing `BepInEx`, `HarmonyLib`, `App`, or `UnityEngine` references:**
  - Make sure you completed [Step 1: Install BepInEx 5](#step-1-install-bepinex-5-win_x86) before running `dotnet build`.
  - If Mini Motorways is installed outside `C:\Program Files (x86)\Steam\steamapps\common\Mini Motorways`, pass `"-p:GameDir=<your Mini Motorways folder>"`.
- **`dotnet build` fails to copy `ReplayGif.dll` ("being used by another process"):**
  - Close Mini Motorways before rebuilding so `BepInEx\plugins\ReplayGif.dll` is not locked.

---

## GIF Editor Options

Pressing the **Replay GIF** button on the Game Over screen plays the native Photo Mode transition (fading out the Game Over overlay and bringing your finished city cleanly into view, unblurred and straight-on) and opens a Photo-Mode-style Replay GIF interface with no decorative frame.

| Control | Description |
| --- | --- |
| **Pins Toggle** *(left toolbar)* | Exact Photo Mode pin toggle. Turns destination pins **on** or **off** in both the live view and the exported timelapse GIF (building-spawn, upgrade, disconnected-building, and overcrowding pulse ripples are always disabled so sped-up GIFs stay clean). |
| **Text Overlay** *(left toolbar)* | Exact Photo Mode text overlay cycle (**None**, **City Name**, **City Name + Week/Milestone**, or **City Name + Score**, plus the mode/challenge overlay toggle in Endless/Expert/Creative/Challenge runs). Whatever text overlay you select is composited directly onto the exported GIF. |
| **Create GIF Button** *(right side)* | Styled identically to Photo Mode's shutter button using the native GIF icon. Pressing it plays your full simulated city live in the background (starting zoomed in and pulling back naturally over time) while displaying Mini Motorways' native loading animation on the button. When finished, the GIF is automatically saved to `Pictures/Mini Motorways/` using Mini Motorways' native save pipeline (`ISoftwareCapabilities.SaveGif`) and confirmed with the game's standard GIF-saved popup. |
| **Back Button** *(top-left)* | Native Photo Mode Back icon button. Cancels any in-progress GIF generation cleanly and plays Photo Mode's return-to-Game-Over animation. |

*(The mod exports at fixed constants defined in `ReplayRenderOptions` in `src/ReplayGif/ReplayModels.cs` — `200x` speed, `12 fps`, `960px` max side — using your active game theme and colorblind palette. Developers can adjust those constants in code if desired.)*

---

## Automated Testing & Iteration CLI

ReplayGif includes an automated testing and iteration CLI (`replaygif.ps1` → `src/ReplayGifCli/`) paired with an in-game harness (`src/ReplayGif/TestHarness.cs`).

### How It Works
- **Real recorded run fixtures (`.mmreplay`):** The repository ships a real human-recorded Los Angeles run fixture (`tests/fixtures/losangeles_human_run.mmreplay`, 113 days / 3,274 commuters) serialized losslessly by `ReplayFixtureIO` (`src/ReplayGif/ReplayFixtureIO.cs`).
- **Custom fixtures supported:** While `DebugMode` is enabled, press **`F7`** during or after any normal run to export it to `Pictures/Mini Motorways/ReplayFixtures/*.mmreplay` and pass it via `--fixture "<path>"` to `test`, `render`, or `play`.
- **Headless GPU rendering:** Automated commands launch `Mini Motorways.exe -batchmode` (without `-nographics`) so Unity initializes a real Direct3D 11 GPU context for `Camera.Render()` / `RenderTexture` / `ReadPixels` while staying completely headless.
- **Save & Steam Cloud isolation:** Whenever the CLI harness is active (`REPLAYGIF_JOB_FILE` set), Harmony patches block all writes and deletes on `PersistentStorageService`, `SteamCloud`, `LocalFileStorage`, and `MotorwaysGame.TrySave` so tests and jump-in sessions can never touch your real saves, stats, or Steam Cloud.

### CLI Commands

Run from the repository root with PowerShell (`.\replaygif.ps1`). Commands automatically build and deploy `ReplayGif.dll` before launching (pass `--no-build` to skip). Make sure Mini Motorways is closed before running a command.

Pass `--help` (or `-h`) to `.\replaygif.ps1` or anywhere in any subcommand (e.g., `.\replaygif.ps1 --help`, `.\replaygif.ps1 render --help`, `.\replaygif.ps1 play --help`) to print detailed usage, options, defaults, and examples to the console without building or executing anything.

#### 1. Run the Automated Test Suite (`test`)
Runs all end-to-end tests in a single headless GPU session against the default (or custom `--fixture`) `.mmreplay` run, validates generated GIFs (binary structure, rendered pixel assertions, pulse suppression, and the Photo-Mode UI), deletes temporary GIFs automatically, and checks `BepInEx/LogOutput.log` for errors:

```powershell
.\replaygif.ps1 test
.\replaygif.ps1 test --filter ui            # run only matching test names (e.g. pins, pulse, ui)
.\replaygif.ps1 test --fixture "C:\Users\...\Mini Motorways\ReplayFixtures\my_run.mmreplay"
.\replaygif.ps1 test --keep-gifs            # keep generated GIFs in tests/output/suite_gifs/
.\replaygif.ps1 test --max-dim 960          # render suite GIFs at higher resolution (default: 480)
.\replaygif.ps1 test --no-build
```

#### 2. On-the-Spot GIF Generation (`render`)
Renders a timelapse GIF immediately from the default (or custom `--fixture`) `.mmreplay` run using the active `ReplayEngine` and `GifReplayEncoder` constants (`200x`, `12 fps`, active game theme):

```powershell
.\replaygif.ps1 render
.\replaygif.ps1 render --pins off --out tests\output\la_clean.gif
.\replaygif.ps1 render --fixture "C:\Users\...\Mini Motorways\ReplayFixtures\my_run.mmreplay" --pins on
```

Options: `--fixture` (default `tests/fixtures/losangeles_human_run.mmreplay`), `--pins` (`on`|`off`, default `on`), `--max-dim` (default `960`), `--out`, `--no-build`, `--game-dir`, `--timeout`.

#### 3. Jump Straight Into Endgame / GIF Editor (`play`)
Launches a visible Mini Motorways window (with save, stat, and Steam Cloud isolation active) and fast-forwards the default (or custom `--fixture`) `.mmreplay` run directly into your target screen for rapid visual & UI iteration:

```powershell
.\replaygif.ps1 play --state before-gameover   # live city paused right before Game Over
.\replaygif.ps1 play --state gameover          # straight to Game Over screen
.\replaygif.ps1 play --state editor            # straight into the Replay GIF screen
.\replaygif.ps1 play --fixture "C:\Users\...\Mini Motorways\ReplayFixtures\my_run.mmreplay" --state editor
```

#### 4. Inspect Maps (`list-maps`)

```powershell
.\replaygif.ps1 list-maps
```

## Debug Tools

All development and testing tools are controlled from a **single master flag** in `src/ReplayGif/DebugTools.cs`:

```csharp
public static class ModDebugFlags
{
    public static bool DebugMode = false;

    public static KeyCode DebugFastForwardKey = KeyCode.F6;
    public static KeyCode DebugSaveFixtureKey = KeyCode.F7;
    public static float DebugFastForwardMultiplier = 10f;
}
```

### What `ModDebugFlags.DebugMode = true` Enables
- **On-Screen Debug Smoke-Test Banner:** Displays `"REPLAYGIF MOD LOADED - DEBUG ON"` in the top-left corner so you can immediately confirm the mod is running in debug mode (hidden automatically when `DebugMode = false`).
- **`F6` 10× Debug Fast-Forward:** Toggles 10× simulation speed during active gameplay (with a pulsing on-screen banner while active). Automatically disables on Game Over, menu exit, or when opening the GIF editor.
- **`F7` Save Run Fixture:** Saves the current `RunRecorder` recording to `Pictures/Mini Motorways/ReplayFixtures/<City>_<Timestamp>.mmreplay` for reuse with the CLI.
- **Leaderboard Submission Blocking:** Blocks all live Steamworks score uploads (`LeaderboardService.SubmitScore`, `SteamworksLeaderboardBackend.SubmitScore`, `SteamworksApi.SubmitScore`, `MotorwaysGame.UpdateLeaderboardIfRequired`) and offline unsubmitted-score queuing (`MotorwaysExtendedUserProfile.LogUnsubmittedScore`).
- **Persistent Stat & Achievement Blocking:** Forces `GameRules.RecordsGameStatistics()` to return `false` and guards `MotorwaysGame.RecordGameStatistics`, `ActivePlayer.RecordGameStatistics`, and `SteamworksApi.CompleteAchievement`/`IncrementStatistic`. Current-run displays on the Game Over screen, Photo Mode, and ReplayGif editor remain unaffected because they read directly from live simulation models (`ScoreModel`, `ClockModel`).
- **CLI Automation Harness:** Allows `TestHarness` to activate when `REPLAYGIF_JOB_FILE` is set by `replaygif.ps1`.

### Enabling / Disabling Debug Tools
1. Open `src/ReplayGif/DebugTools.cs` and set `ModDebugFlags.DebugMode`:
   - `true` — enables all debug tools, fast-forward, stat/leaderboard blocking, and the CLI test harness (for development & testing).
   - `false` — disables **all** debug tools and CLI hooks, restoring standard vanilla stat tracking, achievements, and leaderboard submissions (for normal play / release builds).
2. Rebuild and deploy the mod:
   ```powershell
   dotnet build src\ReplayGif\ReplayGif.csproj -c Release
   ```

---

## Disclaimer

ReplayGif is an unofficial, fan-made third-party modification and is **not affiliated with, endorsed by, or supported by Dinosaur Polo Club**. **Mini Motorways** and all related trademarks, assets, and game code are the property of Dinosaur Polo Club.

This repository contains only original mod source code. No proprietary Dinosaur Polo Club code, decompiled game source, or game assets are included or distributed here; a legitimate copy of Mini Motorways is required to build and use this mod.

## AI Disclosure

The code in this repository was mostly created using generative AI, specifically Google Antigravity with model: Neon, effort Level: Extra High. This does not absolve me, the author of the repository, of any implied responsibilities. If this repository contains proprietary or dangerous code, please create a GitHub issue or contact me directly at: yotteryt@gmail.com. Please create a Github issue if there are any less-serious issues, like missing troubleshooting steps, etc.
