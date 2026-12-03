# ReplayGif for Mini Motorways

**ReplayGif** is a BepInEx mod for **Mini Motorways** that lets you export a timelapse GIF of your entire run directly from the Game Over screen with zero impact on gameplay, save files, or stats.

It records your run using deterministic command-log replay (ignoring player pauses, with a 500 MB emergency memory cap), adds a **Replay GIF** button directly above the Game Over screen's Photo Mode button, and opens a minimalist editor styled in Mini Motorways' design language. Rendered timelapses frame the final map at max zoom with curved vehicle/train/ferry motion-blur trails and save to the game's standard `Pictures/Mini Motorways/` folder.

---

## Installation

TODO

---

## GIF Editor Options

Opening the Replay GIF button on the Game Over screen launches an interactive editor with a live looping preview over a blurred view of your finished city. Changing any option automatically re-renders the preview.

| Control | Options | Description |
| --- | --- | --- |
| **Speed** | `25x`, `75x` *(default)*, `200x` | Timelapse playback speed relative to 1× in-game time. Player pauses during the run are ignored. The estimated output duration is shown next to the section header. |
| **Pips** | `None` *(default)*, `Overflow`, `All` | Controls destination pin visibility:<br>• **None:** Clean map with all demand pins, pickup pins, and alert ripples hidden.<br>• **Overflow:** Shows only the large circular overflow timer pin when a destination is overcrowding (overcrowding pulse ripples are disabled across all modes so sped-up GIFs stay clean).<br>• **All:** Shows small demand pins, large circular overflow timer pins, and vehicle pickup pins. |
| **Theme** | `Light`, `Dark`, `Standard` | Switches the rendered map palette between the city's **Light** (`Colorful`), **Dark** (`Dark`), and **Standard** (`Maps`) themes. If Colorblind mode is enabled in your game settings, your Colorblind building palette is automatically preserved across all three choices. Your original game theme is always restored when closing the editor. |

**Additional Controls**
- **Preview Card:** Click the preview to pause or resume playback.
- **Save GIF / Cancel:** Exports the rendered GIF to `Pictures/Mini Motorways/` using Mini Motorways' native save pipeline (`ISoftwareCapabilities.SaveGif`). While rendering is in progress, the button switches to **Cancel**.
- **Back (`Esc`):** Closes the editor and cleanly restores the Game Over screen, camera framing, and original theme.

---

## Automated Testing & Iteration CLI

ReplayGif includes a full automated testing and iteration CLI (`replaygif.ps1` → `src/ReplayGifCli/`) paired with an in-game harness (`src/ReplayGif/TestHarness.cs`) and a deterministic simulation bot (`src/ReplayGif/SyntheticRunGenerator.cs`).

### How It Works
- **Programmatic real-simulation fixtures (`.mmreplay`):** Rather than relying on mocked/dummy data, `SyntheticRunGenerator` drives Mini Motorways' actual simulation engine using real `TileEditor`, `EditTileCommand`, and `SelectUpgradeCommand` calls (with A* pathfinding across roads, bridges, tunnels, rail crossings, and boat terminals). Runs are serialized losslessly to compact `.mmreplay` files (`src/ReplayGif/ReplayFixtureIO.cs`).
- **Human-recorded fixtures supported too:** While `DebugMode` is enabled, you can press **`F7`** during or after any normal run to export it to `Pictures/Mini Motorways/ReplayFixtures/*.mmreplay` and pass it via `--fixture` to any CLI command.
- **Headless GPU rendering:** Automated commands launch `Mini Motorways.exe -batchmode` (without `-nographics`) so Unity initializes a real Direct3D 11 GPU context for `Camera.Render()` / `RenderTexture` / `ReadPixels` while staying completely headless.
- **Save & Steam Cloud isolation:** Whenever the CLI harness is active (`REPLAYGIF_JOB_FILE` set), Harmony patches block all writes and deletes on `PersistentStorageService`, `SteamCloud`, `LocalFileStorage`, and `MotorwaysGame.TrySave` so tests and jump-in sessions can never touch your real saves, stats, or Steam Cloud.

### CLI Commands

Run from the repository root with PowerShell (`.\replaygif.ps1`). Commands automatically build and deploy `ReplayGif.dll` before launching (pass `--no-build` to skip). Make sure Mini Motorways is closed before running a command.

Pass `--help` (or `-h`) to `.\replaygif.ps1` or anywhere in any subcommand (e.g., `.\replaygif.ps1 --help`, `.\replaygif.ps1 render --help`, `.\replaygif.ps1 play --help`) to print detailed usage, options, defaults, and examples to the console without building or executing anything.

#### 1. Run the Automated Test Suite (`test`)
Runs all end-to-end tests in a single headless GPU session, validates generated GIFs (binary structure + rendered pixel assertions), deletes temporary GIFs automatically, and checks `BepInEx/LogOutput.log` for errors:

```powershell
.\replaygif.ps1 test
.\replaygif.ps1 test --filter pips          # run only matching test names (e.g. trains, ferries, ui)
.\replaygif.ps1 test --keep-gifs            # keep generated GIFs in tests/output/suite_gifs/
.\replaygif.ps1 test --max-dim 960          # render suite GIFs at higher resolution (default: 480)
.\replaygif.ps1 test --no-build
```

#### 2. On-the-Spot GIF Generation (`render`)
Renders a GIF immediately using the active `ReplayEngine` / `GifReplayEncoder` / `ReplayThemeController` implementation — either from a cached `.mmreplay` fixture or by generating a fresh run on the fly:

```powershell
.\replaygif.ps1 render --map LosAngeles --speed 75x --pips all --theme dark --out tests\output\la_dark.gif
.\replaygif.ps1 render --fixture tests\fixtures\preset_losangeles_normal_d35.mmreplay --speed 25x --pips overflow --theme standard --colorblind
```

Options: `--map`, `--fixture`, `--days`, `--seed`, `--mode` (`Normal`|`Expert`), `--speed` (`25x`|`75x`|`200x`), `--pips` (`none`|`overflow`|`all`), `--theme` (`light`|`dark`|`standard`), `--colorblind`, `--fps` (default `12`), `--max-dim` (default `960`), `--out`, `--no-build`.

#### 3. Jump Straight Into Endgame / GIF Editor (`play`)
Launches a visible Mini Motorways window (with save, stat, and Steam Cloud isolation active) and fast-forwards a preset long run directly into your target screen for rapid visual & UI iteration:

```powershell
.\replaygif.ps1 play --state before-gameover   # live bustling city paused right before Game Over
.\replaygif.ps1 play --state gameover          # straight to Game Over screen on a full city
.\replaygif.ps1 play --state editor            # straight into the Replay GIF Editor on a full city
.\replaygif.ps1 play --map HongKong --days 30 --state editor
.\replaygif.ps1 play --fixture path\to\my_run.mmreplay --state gameover
```

If no preset fixture is cached yet at `tests/fixtures/`, `play` generates and caches one automatically on first launch so subsequent launches take only a few seconds.

#### 4. Generate Fixtures & Inspect Maps (`generate`, `list-maps`)

```powershell
.\replaygif.ps1 generate --map London --days 30 --out tests\fixtures\london_d30.mmreplay
.\replaygif.ps1 generate --map LosAngeles --days 14 --resume-at-day 5 --out tests\fixtures\la_resumed.mmreplay
.\replaygif.ps1 list-maps
```

## Debug Tools

All development and testing tools are controlled from a **single master flag** in `src/ReplayGif/DebugTools.cs`:

```csharp
public static class ModDebugFlags
{
    public static bool DebugMode = true;

    public static KeyCode DebugFastForwardKey = KeyCode.F6;
    public static KeyCode DebugSaveFixtureKey = KeyCode.F7;
    public static float DebugFastForwardMultiplier = 10f;
}
```

### What `ModDebugFlags.DebugMode = true` Enables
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

> **Note:** For release builds, you should also remove the temporary smoke-test banner patch (`ScreenStackStartSmokeTestPatch`) in `src/ReplayGif/Plugin.cs`.
