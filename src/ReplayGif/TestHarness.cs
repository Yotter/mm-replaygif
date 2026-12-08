using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using Client;
using Factory;
using FixMath;
using HarmonyLib;
using Motorways;
using Motorways.Audio;
using Motorways.Leaderboards;
using Motorways.Models;
using Motorways.Themes;
using Motorways.UI;
using Motorways.Views;
using Popups;
using Screens;
using Server;
using Clock = Server.Clock;
using UnityEngine;
using UnityEngine.UI;
using Utils;

namespace ReplayGif
{
    /// <summary>
    /// Save-isolated automation harness controlled via the REPLAYGIF_JOB_FILE environment variable.
    /// ONLY activates when ModDebugFlags.DebugMode == true AND REPLAYGIF_JOB_FILE is set.
    /// While active, ALL persistent storage / Steam Cloud writes and deletes are blocked so
    /// automated tests, on-the-spot renders, and endgame jump-in sessions can never touch real save files.
    /// </summary>
    public sealed class TestHarness : MonoBehaviour
    {
        public const string JobEnvVar = "REPLAYGIF_JOB_FILE";

        internal static bool IsActive { get; private set; }
        internal static MotorwaysGame PendingLiveGame { get; set; }
        internal static RunRecording PendingLiveRecording { get; set; }
        internal static CityDefinition PendingLiveCityDef { get; set; }
        internal static bool SuppressLiveGameOverDuringFastForward { get; set; }

        private static readonly FieldInfo StartupMenuGameField = AccessTools.Field(typeof(StartupScreen), "_menuGame");
        private static readonly FieldInfo StartupMenuPlacementField = AccessTools.Field(typeof(StartupScreen), "_menuPlacementDefinition");
        private static readonly FieldInfo SimClockField = AccessTools.Field(typeof(Simulation), "_clock");
        private static readonly FieldInfo SimCommandsField = AccessTools.Field(typeof(Simulation), "_commands");
        private static readonly FieldInfo ViewClientOnFirstFrameField = AccessTools.Field(typeof(ViewClient), "_onFirstFrame");
        private static readonly FieldInfo PlayingBackSimJournalField = AccessTools.Field(typeof(MotorwaysGame), "_playingBackSimJournal");
        private static readonly FieldInfo ContainerNewCityField = AccessTools.Field(typeof(GameContainerScreen), "_newCity");
        private static readonly FieldInfo GameOverCanvasGroupField = AccessTools.Field(typeof(BaseScalingScreen), "_canvasGroup");
        private static readonly FieldInfo ThemeDatabaseCurrentMapField = AccessTools.Field(typeof(MotorwaysThemeDatabase), "_currentMapDefinition");

        private Dictionary<string, string> _job;
        private string _resultPath;
        private bool _isHeadlessJob;

        public static void InitializeIfRequested(MonoBehaviour hostPlugin)
        {
            if (!ModDebugFlags.DebugMode || hostPlugin == null)
            {
                return;
            }

            string jobFile = Environment.GetEnvironmentVariable(JobEnvVar);
            if (string.IsNullOrWhiteSpace(jobFile) || !File.Exists(jobFile))
            {
                return;
            }

            Dictionary<string, string> job = ReadKeyValueJobFile(jobFile);
            if (job.Count == 0 || !job.TryGetValue("command", out string cmd) || string.IsNullOrWhiteSpace(cmd))
            {
                Plugin.Log?.LogWarning($"TestHarness: job file '{jobFile}' had no 'command' entry.");
                return;
            }

            IsActive = true;
            var harness = hostPlugin.gameObject.AddComponent<TestHarness>();
            harness._job = job;
            job.TryGetValue("result_file", out harness._resultPath);
            harness._isHeadlessJob = !string.Equals(cmd, "play", StringComparison.OrdinalIgnoreCase);

            Plugin.Log?.LogInfo($"TestHarness activated on Plugin host: command='{cmd}', headless={harness._isHeadlessJob}, saveIsolation=ACTIVE.");
        }

        private void Start()
        {
            if (_isHeadlessJob)
            {
                Application.logMessageReceived += OnUnityLogMessageReceived;
            }

            Plugin.Log?.LogInfo("TestHarness.Start() -> starting RunJobCoroutine.");
            StartCoroutine(RunJobCoroutine());
        }

        private void OnDestroy()
        {
            Application.logMessageReceived -= OnUnityLogMessageReceived;
        }

        private void OnUnityLogMessageReceived(string condition, string stackTrace, LogType type)
        {
            if (type == LogType.Exception && _isHeadlessJob)
            {
                Plugin.Log?.LogError($"TestHarness caught unhandled Unity exception: {condition}\n{stackTrace}");
                if (!string.IsNullOrWhiteSpace(_resultPath) && !File.Exists(_resultPath))
                {
                    WriteResultFile(
                        GetJob("command", "unknown"),
                        "error",
                        $"Unhandled exception: {condition}",
                        0.0,
                        new List<TestCaseReport>(),
                        new Dictionary<string, string> { ["stackTrace"] = stackTrace ?? "" });
                }

                Application.Quit(1);
            }
        }

        private IEnumerator RunJobCoroutine()
        {
            string command = GetJob("command", "").ToLowerInvariant();
            string status = "error";
            string summary = "";
            var cases = new List<TestCaseReport>();
            var extraFields = new Dictionary<string, string>();
            var totalSw = Stopwatch.StartNew();

            // 1. Wait cleanly for AppRuntime, ScreenStack, MapDatabase, and MainMenu to finish transitioning in.
            // IMPORTANT: Do NOT break out early while StartupScreen is still in its Hold stage or transitioning,
            // otherwise StartupScreen.Tick() can later push MainMenuScreen on top of a launched InGame screen!
            IScope appScope = null;
            ScreenStack screenStack = null;
            MapDatabase mapDb = null;

            var bootSw = Stopwatch.StartNew();
            while (bootSw.Elapsed.TotalSeconds < 45.0)
            {
                AppRuntime runtime = FindObjectOfType<AppRuntime>();
                appScope = runtime?.App?.Scope;
                if (appScope != null)
                {
                    try
                    {
                        screenStack = appScope.Get<ScreenStack>();
                        mapDb = appScope.Get<MapDatabase>();
                    }
                    catch
                    {
                        // Wait until scope registrations complete.
                    }

                    if (screenStack != null && mapDb != null && mapDb.MapLibrary != null &&
                        !screenStack.AreAnyScreensTransitioning &&
                        (screenStack.IsScreenActive(ScreenStack.MotorwaysScreen.MainMenu) ||
                         screenStack.IsScreenActive(ScreenStack.MotorwaysScreen.MapSelect) ||
                         (screenStack.IsScreenActive(ScreenStack.MotorwaysScreen.Startup) && bootSw.Elapsed.TotalSeconds > 20.0)))
                    {
                        break;
                    }
                }

                yield return null;
            }

            if (appScope == null || screenStack == null || mapDb?.MapLibrary == null)
            {
                summary = "Timed out waiting for Mini Motorways AppScope / ScreenStack / MapLibrary.";
                WriteResultFile(command, "error", summary, totalSw.Elapsed.TotalSeconds, cases, extraFields);
                if (_isHeadlessJob) Application.Quit(1);
                yield break;
            }

            // Let initial startup transitions settle briefly.
            for (int i = 0; i < 15; i++)
            {
                yield return null;
            }

            // Mute audio during automated headless commands.
            if (_isHeadlessJob)
            {
                try { AudioSystem.Instance?.UpdateVolume(0); } catch { }
            }

            try
            {
                switch (command)
                {
                    case "list-maps":
                        RunListMaps(mapDb.MapLibrary, extraFields, out status, out summary);
                        break;

                    case "generate":
                        yield return RunGenerateJob(appScope, mapDb.MapLibrary, extraFields, (s, msg) =>
                        {
                            status = s;
                            summary = msg;
                        });
                        break;

                    case "render":
                        yield return RunRenderJob(appScope, screenStack, mapDb.MapLibrary, extraFields, (s, msg) =>
                        {
                            status = s;
                            summary = msg;
                        });
                        break;

                    case "suite":
                        yield return RunSuiteJob(appScope, screenStack, mapDb.MapLibrary, cases, extraFields, (s, msg) =>
                        {
                            status = s;
                            summary = msg;
                        });
                        break;

                    case "play":
                        yield return RunPlayJob(appScope, screenStack, mapDb.MapLibrary, extraFields, (s, msg) =>
                        {
                            status = s;
                            summary = msg;
                        });
                        break;

                    default:
                        status = "error";
                        summary = $"Unknown TestHarness command '{command}'.";
                        break;
                }
            }
            finally
            {
                totalSw.Stop();
                WriteResultFile(command, status, summary, totalSw.Elapsed.TotalSeconds, cases, extraFields);
            }

            if (_isHeadlessJob)
            {
                Plugin.Log?.LogInfo($"TestHarness finished '{command}' with status='{status}' in {totalSw.Elapsed.TotalSeconds:F1}s: {summary}");
                yield return null;
                Application.Quit(status == "ok" ? 0 : 1);
            }
            else
            {
                Plugin.Log?.LogInfo($"TestHarness interactive 'play' ready ({status}): {summary}");
            }
        }

        // =====================================================================
        // Command: list-maps
        // =====================================================================

        private void RunListMaps(MapLibrary library, Dictionary<string, string> extra, out string status, out string summary)
        {
            var sb = new StringBuilder();
            int count = 0;
            foreach (MapDefinition map in library.Maps)
            {
                if (map == null) continue;
                count++;
                bool hasTunnels = map.HasUpgradeType(UpgradeType.Tunnel);
                bool hasBridges = map.HasUpgradeType(UpgradeType.Bridge);
                bool hasMotorways = map.HasUpgradeType(UpgradeType.Motorway);
                bool hasRoundabouts = map.HasUpgradeType(UpgradeType.Roundabout);
                bool hasTrafficLights = map.HasUpgradeType(UpgradeType.TrafficLight);

                if (sb.Length > 0) sb.Append('\n');
                sb.Append($"{map.cityName}|train={map.isTrainMap}|boat={map.isBoatMap}|tunnel={hasTunnels}|bridge={hasBridges}|mw={hasMotorways}|rb={hasRoundabouts}|tl={hasTrafficLights}|bundle={map.mapAssetBundle}");
            }

            extra["maps"] = sb.ToString();
            status = "ok";
            summary = $"Enumerated {count} maps from MapLibrary.";
        }

        // =====================================================================
        // Command: generate
        // =====================================================================

        private IEnumerator RunGenerateJob(
            IScope appScope,
            MapLibrary library,
            Dictionary<string, string> extra,
            Action<string, string> done)
        {
            string cityName = GetJob("map", "LosAngeles");
            string outPath = GetJob("out", "");
            int targetDays = GetJobInt("days", 22);
            int targetScore = GetJobInt("target_score", 0);
            int maxFrames = GetJobInt("max_frames", Math.Max(14000, targetDays * 350));
            ulong seed = GetJobUlong("seed", 20260401UL);
            GameMode mode = ParseGameMode(GetJob("mode", "Normal"));
            int resumeAtDay = GetJobInt("resume_at_day", 0);

            if (string.IsNullOrWhiteSpace(outPath))
            {
                done("error", "Missing 'out' path for generate command.");
                yield break;
            }

            var req = new SyntheticRunRequest
            {
                CityName = cityName,
                Mode = mode,
                Seed = seed,
                TargetDays = targetDays,
                TargetScore = targetScore,
                MaxFrames = maxFrames,
                CaptureResumeAtDay = resumeAtDay,
                ForceExpireAfterTarget = true
            };

            SyntheticRunOutput genOut = null;
            yield return SyntheticRunGenerator.GenerateRunCoroutine(this, appScope, req, o => genOut = o);

            if (genOut == null || !genOut.Succeeded || genOut.Recording == null)
            {
                done("error", genOut?.ErrorMessage ?? "Synthetic run generation failed.");
                yield break;
            }

            ReplayFixtureIO.Save(outPath, genOut.Recording, genOut.Metadata);
            var fi = new FileInfo(outPath);

            extra["fixture_path"] = outPath;
            extra["fixture_bytes"] = fi.Length.ToString(CultureInfo.InvariantCulture);
            extra["city"] = genOut.Recording.CityName;
            extra["mode"] = genOut.Recording.StartedMode.ToString();
            extra["frames"] = (genOut.Recording.FinalFrameCount - genOut.Recording.InitialFrameCount).ToString(CultureInfo.InvariantCulture);
            extra["commands"] = genOut.Recording.Commands.Count.ToString(CultureInfo.InvariantCulture);
            extra["sim_seconds"] = genOut.Recording.InGameDurationSeconds.ToString("F1", CultureInfo.InvariantCulture);
            extra["score"] = genOut.Metadata.FinalScore.ToString(CultureInfo.InvariantCulture);
            extra["day"] = genOut.Metadata.FinalDay.ToString(CultureInfo.InvariantCulture);
            extra["features"] = FormatMetadataFeatures(genOut.Metadata);

            done("ok", $"Generated {cityName} ({mode}) fixture: Day {genOut.Metadata.FinalDay}, Score {genOut.Metadata.FinalScore}, {genOut.Recording.Commands.Count} cmds, {fi.Length / 1024.0:F1} KB.");
        }

        // =====================================================================
        // Command: render (on-the-spot GIF generation via active ReplayEngine)
        // =====================================================================

        private IEnumerator RunRenderJob(
            IScope appScope,
            ScreenStack screenStack,
            MapLibrary library,
            Dictionary<string, string> extra,
            Action<string, string> done)
        {
            string fixturePath = GetJob("fixture", "");
            string cityName = GetJob("map", "LosAngeles");
            string outGifPath = GetJob("out", "");
            int targetDays = GetJobInt("days", 16);
            ulong seed = GetJobUlong("seed", 20260401UL);
            GameMode mode = ParseGameMode(GetJob("mode", "Normal"));

            if (string.IsNullOrWhiteSpace(outGifPath))
            {
                done("error", "Missing 'out' path for render command.");
                yield break;
            }

            RunRecording recording = null;
            RunFixtureMetadata meta = null;

            if (!string.IsNullOrWhiteSpace(fixturePath))
            {
                if (!File.Exists(fixturePath))
                {
                    done("error", $"Fixture file not found: '{fixturePath}'.");
                    yield break;
                }

                recording = ReplayFixtureIO.Load(fixturePath, library, out meta);
            }
            else
            {
                var req = new SyntheticRunRequest
                {
                    CityName = cityName,
                    Mode = mode,
                    Seed = seed,
                    TargetDays = targetDays,
                    MaxFrames = Math.Max(12000, targetDays * 350),
                    ForceExpireAfterTarget = true
                };
                SyntheticRunOutput genOut = null;
                yield return SyntheticRunGenerator.GenerateRunCoroutine(this, appScope, req, o => genOut = o);
                if (genOut == null || !genOut.Succeeded)
                {
                    done("error", genOut?.ErrorMessage ?? "Failed to generate run for render.");
                    yield break;
                }

                recording = genOut.Recording;
                meta = genOut.Metadata;
            }

            if (recording == null || !recording.HasValidReplayData)
            {
                done("error", "Loaded recording has no valid replay data.");
                yield break;
            }

            var options = new ReplayRenderOptions
            {
                SpeedPreset = ParseSpeed(GetJob("speed", "75x")),
                PipMode = ParsePips(GetJob("pips", "all")),
                ThemeChoice = ParseTheme(GetJob("theme", "light")),
                FrameRate = GetJobFloat("fps", 12f),
                MaxCaptureDimension = GetJobInt("max_dim", 960)
            };

            bool forceColorblind = GetJobBool("colorblind", false);
            ActivePlayer activePlayer = appScope.Get<ActivePlayer>();
            bool prevColorblind = activePlayer != null && activePlayer.IsColorblindModeEnabled;

            MenuBackgroundGuard bgGuard = HideStartupMenuBackground(screenStack);
            ReplayThemeController themeController = null;
            try
            {
                if (activePlayer != null && forceColorblind != prevColorblind)
                {
                    activePlayer.IsColorblindModeEnabled = forceColorblind;
                }

                themeController = new ReplayThemeController(appScope, recording.MapDefinition);
                var inspector = new InspectingReplayEncoder(new GifReplayEncoder(), keepFrameSnapshots: false);
                ReplayRenderResult renderResult = null;

                var sw = Stopwatch.StartNew();
                yield return ReplayEngine.RenderReplayCoroutine(
                    this,
                    appScope,
                    recording,
                    options,
                    themeController,
                    inspector,
                    cachedCityPrefab: null,
                    onCityPrefabLoaded: null,
                    isCancelled: () => false,
                    onProgress: null,
                    onComplete: r => renderResult = r);
                sw.Stop();

                if (renderResult == null || !renderResult.Succeeded || renderResult.EncodedBytes == null || renderResult.EncodedBytes.Length == 0)
                {
                    done("error", renderResult?.ErrorMessage ?? "ReplayEngine render failed.");
                    yield break;
                }

                string outDir = Path.GetDirectoryName(outGifPath);
                if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
                {
                    Directory.CreateDirectory(outDir);
                }

                File.WriteAllBytes(outGifPath, renderResult.EncodedBytes);
                renderResult.DestroyPreviewTextures();

                GifBinaryInfo gifInfo = InspectGifBytes(renderResult.EncodedBytes);

                extra["gif_path"] = outGifPath;
                extra["gif_bytes"] = renderResult.EncodedBytes.Length.ToString(CultureInfo.InvariantCulture);
                extra["width"] = renderResult.Width.ToString(CultureInfo.InvariantCulture);
                extra["height"] = renderResult.Height.ToString(CultureInfo.InvariantCulture);
                extra["frames"] = renderResult.EncodedFrameCount.ToString(CultureInfo.InvariantCulture);
                extra["gif_decoded_frames"] = gifInfo.FrameCount.ToString(CultureInfo.InvariantCulture);
                extra["render_seconds"] = sw.Elapsed.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture);
                extra["max_unique_colors"] = inspector.MaxUniqueColorsSampled.ToString(CultureInfo.InvariantCulture);
                extra["frames_with_motion"] = inspector.FramesWithMotion.ToString(CultureInfo.InvariantCulture);
                extra["avg_luminance"] = inspector.AverageLuminance.ToString("F1", CultureInfo.InvariantCulture);
                extra["city"] = recording.CityName;
                if (meta != null)
                {
                    extra["features"] = FormatMetadataFeatures(meta);
                }

                done("ok",
                    $"Rendered {recording.CityName} ({options.SpeedPreset.GetLabel()}, {options.PipMode.GetLabel()}, {options.ThemeChoice.GetLabel()}" +
                    $"{(forceColorblind ? "+CB" : "")}) -> {renderResult.Width}x{renderResult.Height}, {renderResult.EncodedFrameCount} frames, " +
                    $"{renderResult.EncodedBytes.Length / 1024.0:F1} KB in {sw.Elapsed.TotalSeconds:F1}s.");
            }
            finally
            {
                themeController?.Dispose();
                if (activePlayer != null && forceColorblind != prevColorblind)
                {
                    activePlayer.IsColorblindModeEnabled = prevColorblind;
                }

                RestoreStartupMenuBackground(bgGuard);
            }
        }

        // =====================================================================
        // Command: play (Interactive Endgame / Editor Iteration Launcher)
        // =====================================================================

        private IEnumerator RunPlayJob(
            IScope appScope,
            ScreenStack screenStack,
            MapLibrary library,
            Dictionary<string, string> extra,
            Action<string, string> done)
        {
            string fixturePath = GetJob("fixture", "");
            string cityName = GetJob("map", "LosAngeles");
            string state = GetJob("state", "gameover").ToLowerInvariant(); // before-gameover | gameover | editor
            int targetDays = GetJobInt("days", 25);
            ulong seed = GetJobUlong("seed", 20260401UL);
            GameMode mode = ParseGameMode(GetJob("mode", "Normal"));

            RunRecording recording = null;
            RunFixtureMetadata meta = null;

            if (!string.IsNullOrWhiteSpace(fixturePath) && File.Exists(fixturePath))
            {
                Plugin.Log?.LogInfo($"TestHarness [play]: Loading preset fixture '{fixturePath}'...");
                recording = ReplayFixtureIO.Load(fixturePath, library, out meta);
            }
            else
            {
                Plugin.Log?.LogInfo($"TestHarness [play]: Generating preset long run ({cityName}, {mode}, targetDays={targetDays})...");
                var req = new SyntheticRunRequest
                {
                    CityName = cityName,
                    Mode = mode,
                    Seed = seed,
                    TargetDays = targetDays,
                    MaxFrames = Math.Max(16000, targetDays * 380),
                    ForceExpireAfterTarget = true
                };
                SyntheticRunOutput genOut = null;
                yield return SyntheticRunGenerator.GenerateRunCoroutine(this, appScope, req, o => genOut = o);
                if (genOut == null || !genOut.Succeeded || genOut.Recording == null)
                {
                    done("error", genOut?.ErrorMessage ?? "Failed to generate preset run for play.");
                    yield break;
                }

                recording = genOut.Recording;
                meta = genOut.Metadata;

                if (!string.IsNullOrWhiteSpace(fixturePath))
                {
                    ReplayFixtureIO.Save(fixturePath, recording, meta);
                    Plugin.Log?.LogInfo($"TestHarness [play]: Cached preset fixture -> '{fixturePath}'.");
                }
            }

            if (recording == null || recording.MapDefinition == null || !recording.HasValidReplayData)
            {
                done("error", "Preset recording is invalid or map not found.");
                yield break;
            }

            // Launch the live visible game via GameStarter and fast-forward to target endgame state!
            bool loadedOk = false;
            string loadErr = null;
            yield return LaunchLiveRunToEndgameCoroutine(
                appScope,
                screenStack,
                recording,
                state,
                (ok, err) =>
                {
                    loadedOk = ok;
                    loadErr = err;
                });

            if (!loadedOk)
            {
                done("error", loadErr ?? "Failed to jump into live endgame state.");
                yield break;
            }

            extra["city"] = recording.CityName;
            extra["state"] = state;
            extra["frames"] = (recording.FinalFrameCount - recording.InitialFrameCount).ToString(CultureInfo.InvariantCulture);
            if (meta != null)
            {
                extra["score"] = meta.FinalScore.ToString(CultureInfo.InvariantCulture);
                extra["day"] = meta.FinalDay.ToString(CultureInfo.InvariantCulture);
                extra["features"] = FormatMetadataFeatures(meta);
            }

            done("ok", $"Loaded live {recording.CityName} preset into state '{state}' (save & leaderboard isolation ACTIVE).");
        }

        private IEnumerator LaunchLiveRunToEndgameCoroutine(
            IScope appScope,
            ScreenStack screenStack,
            RunRecording recording,
            string state,
            Action<bool, string> onDone)
        {
            MapDefinition mapDef = recording.MapDefinition;
            bool wantBeforeGameOver = state == "before-gameover" || state == "before";
            bool wantEditor = state == "editor";

            // Ensure any previous screen transitions (e.g., Startup -> MainMenu) are completely finished.
            var preStartSw = Stopwatch.StartNew();
            while (screenStack.AreAnyScreensTransitioning && preStartSw.Elapsed.TotalSeconds < 15.0)
            {
                yield return null;
            }

            // 1. Start a real live game via GameStarter, injecting the exact recorded command log at Start().
            PendingLiveRecording = recording;
            SuppressLiveGameOverDuringFastForward = true;

            var starter = new GameStarter(this);
            if (!starter.StartFromMapDefinition(mapDef, recording.StartedMode, 0f, false, false))
            {
                PendingLiveRecording = null;
                SuppressLiveGameOverDuringFastForward = false;
                onDone(false, $"GameStarter failed to load map '{mapDef.cityName}'.");
                yield break;
            }

            var loadSw = Stopwatch.StartNew();
            while (!starter.CanStart && loadSw.Elapsed.TotalSeconds < 25.0)
            {
                yield return null;
            }

            if (!starter.CanStart || !starter.Start(screenStack, appScope))
            {
                PendingLiveRecording = null;
                SuppressLiveGameOverDuringFastForward = false;
                onDone(false, "GameStarter timed out or failed to start.");
                yield break;
            }

            // Wait for GameContainerScreen to finish starting the live MotorwaysGame.
            GameContainerScreen container = null;
            MotorwaysGame liveGame = null;
            var initSw = Stopwatch.StartNew();
            while (initSw.Elapsed.TotalSeconds < 25.0)
            {
                container = screenStack.GetActiveScreen<GameContainerScreen>() ?? appScope.Get<GameContainerScreen>();
                liveGame = container != null ? container.GetActiveGame() as MotorwaysGame : null;
                if (liveGame != null && !screenStack.AreAnyScreensTransitioning)
                {
                    break;
                }

                yield return null;
            }

            PendingLiveRecording = null;
            PendingLiveGame = null;
            PendingLiveCityDef = null;

            if (liveGame == null)
            {
                SuppressLiveGameOverDuringFastForward = false;
                onDone(false, "Timed out waiting for live GameContainerScreen to initialize.");
                yield break;
            }

            // 2. Fast-forward the live simulation through the recorded commands up to targetFrame!
            // IMPORTANT: Suspend GameContainerScreen ticking (NOT sim.IsPaused!) while stepping so
            // LaneUpdateProcess still transitions Pending->Active driveway/road lanes after every
            // AlignDrivewayEdit / EditTileCommand during fast-forward!
            ISimulation sim = liveGame.Simulation;
            Clock simClock = SimClockField?.GetValue(sim) as Clock;
            ClockModel clockModel = sim.GetModel<ClockModel>();
            SimulationConstantsData simConstants = liveGame.Scope.Get<SimulationConstantsData>();
            ViewClient viewClient = liveGame.Scope.Get<ViewClient>();

            container.SetGameSuspended(true);
            viewClient?.SetAllGameObjectsEnabled(false);
            sim.IsPaused = false;
            PlayingBackSimJournalField?.SetValue(liveGame, true);

            // For 'before-gameover', stop ~5 in-game seconds before FinalSimTime (ignoring any
            // player-paused frames at the end of a human recording) AND never overshoot past 85%
            // of MaxOvercrowdTime in the closing seconds. For 'gameover'/'editor', stop right at
            // the end so organic GameOverScreen fires cleanly.
            double stopSimTime = wantBeforeGameOver
                ? Math.Max((double)recording.InitialSimTime + 1.0, (double)recording.FinalSimTime - 5.0)
                : double.MaxValue;
            int stopOffset = wantBeforeGameOver ? 15 : 2;
            int targetFrame = Math.Max(recording.InitialFrameCount + 5, recording.FinalFrameCount - stopOffset);
            Fix64 maxOvercrowd = simConstants != null ? simConstants.MaxOvercrowdTime : (Fix64)50f;
            Fix64 beforeGoOvercrowdThreshold = maxOvercrowd * (Fix64)0.85f;
            double nearEndSimTime = (double)recording.FinalSimTime - 15.0;

            var ffSliceSw = Stopwatch.StartNew();
            int safety = 0;
            const int MaxFastForwardSteps = 2000000;
            while (simClock != null && simClock.FrameCount < targetFrame && safety < MaxFastForwardSteps)
            {
                if (wantBeforeGameOver && clockModel != null)
                {
                    double curSimTime = (double)clockModel.Time;
                    if (curSimTime >= stopSimTime)
                    {
                        break;
                    }

                    if (curSimTime >= nearEndSimTime && HasDestinationAtOrAboveOvercrowd(sim, beforeGoOvercrowdThreshold))
                    {
                        break;
                    }
                }

                sim.Step();
                safety++;

                // Yield on an ~80ms wall-clock budget instead of every 300 steps so long human runs
                // (50k-100k+ frames) fast-forward in a few seconds while keeping Windows responsive.
                if ((safety & 255) == 0 && ffSliceSw.ElapsedMilliseconds >= 80)
                {
                    yield return null;
                    ffSliceSw.Restart();
                }
            }

            // Re-enable all live views and snap them cleanly into their post-fast-forward state.
            // Setting _onFirstFrame = true for the first tick mirrors Mini Motorways' saved-game
            // resume path (TransitionStyle.Snap), preventing vanilla TileView.SetNodeState NRE
            // when a brand-new TileView already has a mothballed road on its very first Tick().
            viewClient?.SetAllGameObjectsEnabled(true);
            var tickInterval = new TimeInterval { Scale = TimeScale.Single, IsPaused = false, Delta = 0.2f, UnsyncedDelta = 0.2f };
            if (viewClient != null)
            {
                ViewClientOnFirstFrameField?.SetValue(viewClient, true);
                for (int i = 0; i < 10; i++)
                {
                    viewClient.Tick(tickInterval, 0f);
                }
            }

            // CRITICAL: Each replayed SelectUpgradeCommand decrements UpgradeDatabaseModel.numChoicesMade
            // without GameUpgradeScreen incrementing it first, leaving numChoicesMade negative (e.g. -3).
            // Once PlayingBackSimJournal is cleared, GameplayEventHandler checks
            // (pendingUpgradeChoices.Count > numChoicesMade), which evaluates 0 > -3 == true and tries to
            // open GameUpgradeScreen on an empty list (or pop an upgrade screen over endgame)!
            // Resetting numChoicesMade to 0 restores exact parity with live play.
            UpgradeDatabaseModel upgrades = sim.GetModel<UpgradeDatabaseModel>();
            int prevChoicesMade = upgrades != null ? upgrades.numChoicesMade : 0;
            int pendingUpgrades = upgrades?.pendingUpgradeChoices != null ? upgrades.pendingUpgradeChoices.Count : 0;
            if (upgrades != null && upgrades.numChoicesMade < 0)
            {
                upgrades.numChoicesMade = 0;
            }

            SuppressLiveGameOverDuringFastForward = false;

            if (wantBeforeGameOver)
            {
                PlayingBackSimJournalField?.SetValue(liveGame, false);

                // Discard any leftover future recorded commands (especially SetPausedCommand(false))
                // so sitting paused cannot advance into an old unpause/edit command and lose the run.
                ClearScheduledSimulationCommands(sim);

                // Pause cleanly via Mini Motorways' native VCR pause button so the top-right clock
                // UI shows Paused and zero simulation time passes until the user presses Space / Play.
                GameUIScreen gameUi = liveGame.Scope.Get<GameUIScreen>();
                if (gameUi != null)
                {
                    gameUi.OnPausePressed();
                    // Execute the newly scheduled SetPausedCommand(true) immediately so sim.IsPaused
                    // is already true before GameContainerScreen resumes ticking.
                    sim.Step();
                }
                else
                {
                    sim.IsPaused = true;
                }

                // Install full run history into RunRecorder and keep tracking any edits/play after unpause.
                RunRecorder.LoadExternalRecording(recording);
                recording.IsFinalized = false;
                AttachLiveRecorder(sim, simClock, clockModel);

                container.SetGameSuspended(false);
                Plugin.Log?.LogInfo(
                    $"TestHarness [play/before-gameover]: ready & PAUSED at frame={simClock?.FrameCount}, " +
                    $"simTime={(clockModel != null ? (double)clockModel.Time : 0):F1}s/{(double)recording.FinalSimTime:F1}s, " +
                    $"isPaused={sim.IsPaused}, hasGameEnded={liveGame.HasGameEnded}, upgrades(pending={pendingUpgrades}, resetChoicesFrom={prevChoicesMade}).");
                onDone(true, null);
                yield break;
            }

            // Install the full recorded run into RunRecorder so Replay GIF Editor has Frame 0 -> Game Over!
            RunRecorder.LoadExternalRecording(recording);

            // Keep GameContainerScreen suspended and PlayingBackSimJournal = true while stepping the final
            // frames to organic GameOverScreen so neither GameUpgradeScreen nor live input can interrupt
            // the InGame -> GameOver transition! DestinationModel.OnOvercrowded() pushes GameOverScreen
            // synchronously inside sim.Step() via GameplayEventHandler.
            int extraSteps = 0;
            const int MaxExtraGameOverSteps = 2000;
            var goTriggerSw = Stopwatch.StartNew();
            while (!screenStack.IsScreenActive(ScreenStack.MotorwaysScreen.GameOver) &&
                   goTriggerSw.Elapsed.TotalSeconds < 20.0)
            {
                if (extraSteps < MaxExtraGameOverSteps && !liveGame.HasGameEnded)
                {
                    for (int s = 0; s < 5 && extraSteps < MaxExtraGameOverSteps && !liveGame.HasGameEnded; s++)
                    {
                        sim.IsPaused = false;
                        sim.Step();
                        extraSteps++;
                        if (screenStack.IsScreenActive(ScreenStack.MotorwaysScreen.GameOver))
                        {
                            break;
                        }
                    }
                }

                if (screenStack.IsScreenActive(ScreenStack.MotorwaysScreen.GameOver))
                {
                    break;
                }

                yield return null;
            }

            PlayingBackSimJournalField?.SetValue(liveGame, false);
            container.SetGameSuspended(false);

            // Ensure finalized full recording is installed for Replay GIF Editor.
            recording.IsFinalized = true;
            RunRecorder.LoadExternalRecording(recording);

            // Wait for GameOverScreen transition + photo/replay button animation + screen interaction
            // to complete. Use real wall-clock Stopwatch (up to 25s) so heavy frame spikes in -batchmode
            // cannot burn the wait budget faster than Unity's clamped Time.deltaTime advances WaitForSeconds.
            var goAnimSw = Stopwatch.StartNew();
            GameOverScreen gameOverScreen = null;
            while (goAnimSw.Elapsed.TotalSeconds < 25.0)
            {
                gameOverScreen = screenStack.GetActiveScreen<GameOverScreen>();
                DelegateCanvasGroup gosDelegateCg = gameOverScreen != null
                    ? GameOverCanvasGroupField?.GetValue(gameOverScreen) as DelegateCanvasGroup
                    : null;
                CanvasGroup gosCg = gosDelegateCg != null ? gosDelegateCg.CanvasGroup : null;
                bool interactionReady = gosCg == null || (gosCg.interactable && gosCg.blocksRaycasts);

                if (gameOverScreen != null &&
                    !screenStack.AreAnyScreensTransitioning &&
                    gameOverScreen.photoModeButtonAnchor != null &&
                    gameOverScreen.photoModeButtonAnchor.activeSelf &&
                    interactionReady)
                {
                    break;
                }

                yield return null;
            }

            double maxOc = GetMaxOvercrowdingTime(sim);
            Plugin.Log?.LogInfo(
                $"TestHarness [live/{state}]: post-FF frame={simClock?.FrameCount}/{recording.FinalFrameCount}, " +
                $"extraSteps={extraSteps}, maxOvercrowd={maxOc:F2}/{(double)maxOvercrowd:F1}, " +
                $"hasGameEnded={liveGame.HasGameEnded}, topScreen={screenStack.GetTopActiveScreenType()}, " +
                $"upgrades(pending={pendingUpgrades}, resetChoicesFrom={prevChoicesMade}), " +
                $"goFound={gameOverScreen != null}, photoActive={gameOverScreen?.photoModeButtonAnchor?.activeSelf ?? false}, " +
                $"animWait={goAnimSw.Elapsed.TotalSeconds:F1}s.");

            if (gameOverScreen == null)
            {
                onDone(false,
                    $"GameOverScreen did not appear after reaching endgame " +
                    $"(frame={simClock?.FrameCount}/{recording.FinalFrameCount}, extraSteps={extraSteps}, " +
                    $"maxOvercrowd={maxOc:F2}/{(double)maxOvercrowd:F1}, hasGameEnded={liveGame.HasGameEnded}, topScreen={screenStack.GetTopActiveScreenType()}).");
                yield break;
            }

            if (wantEditor)
            {
                // Wait a tiny beat so FloatingElement finishes sliding in cleanly.
                for (int i = 0; i < 10; i++) yield return null;
                ReplayGifEditorUI.Open(gameOverScreen, appScope, recording);

                var editorSw = Stopwatch.StartNew();
                while (editorSw.Elapsed.TotalSeconds < 10.0)
                {
                    if (ReplayGifEditorUI.ActiveInstance != null &&
                        ReplayGifEditorUI.ActiveInstance.IsAttached &&
                        !screenStack.AreAnyScreensTransitioning)
                    {
                        break;
                    }

                    yield return null;
                }

                // Allow toolbar FloatingElements to slide in cleanly.
                float settle = 0f;
                while (settle < 0.4f)
                {
                    settle += Time.unscaledDeltaTime;
                    yield return null;
                }
            }

            onDone(true, null);
        }

        private static readonly FieldInfo RecorderTrackedSimField = AccessTools.Field(typeof(RunRecorder), "<TrackedSimulation>k__BackingField");
        private static readonly FieldInfo RecorderCachedClockField = AccessTools.Field(typeof(RunRecorder), "_cachedClock");
        private static readonly FieldInfo RecorderCachedClockModelField = AccessTools.Field(typeof(RunRecorder), "_cachedClockModel");

        private static void AttachLiveRecorder(ISimulation sim, Clock clock, ClockModel clockModel)
        {
            RecorderTrackedSimField?.SetValue(null, sim);
            RecorderCachedClockField?.SetValue(null, clock);
            RecorderCachedClockModelField?.SetValue(null, clockModel);
        }

        private static bool HasDestinationAtOrAboveOvercrowd(ISimulation sim, Fix64 threshold)
        {
            if (sim == null) return false;
            foreach (DestinationModel dest in sim.GetModels<DestinationModel>())
            {
                if (dest != null && dest.isActive && dest.IsOvercrowding &&
                    dest.CurrentFrame.OvercrowdingTime >= threshold)
                {
                    return true;
                }
            }

            return false;
        }

        private static double GetMaxOvercrowdingTime(ISimulation sim)
        {
            if (sim == null) return 0.0;
            double maxVal = 0.0;
            foreach (DestinationModel dest in sim.GetModels<DestinationModel>())
            {
                if (dest != null && dest.isActive)
                {
                    double t = (double)dest.CurrentFrame.OvercrowdingTime;
                    if (t > maxVal) maxVal = t;
                }
            }

            return maxVal;
        }

        private static void ClearScheduledSimulationCommands(ISimulation sim)
        {
            if (sim == null || SimCommandsField == null) return;
            if (SimCommandsField.GetValue(sim) is List<Command> cmds && cmds.Count > 0)
            {
                for (int i = 0; i < cmds.Count; i++)
                {
                    if (cmds[i] != null)
                    {
                        try { sim.Scope.Release(cmds[i]); } catch { }
                    }
                }

                cmds.Clear();
            }
        }

        // =====================================================================
        // Command: suite (Full Automated Test Suite)
        // =====================================================================

        private IEnumerator RunSuiteJob(
            IScope appScope,
            ScreenStack screenStack,
            MapLibrary library,
            List<TestCaseReport> cases,
            Dictionary<string, string> extra,
            Action<string, string> done)
        {
            string filter = GetJob("filter", "").Trim().ToLowerInvariant();
            bool keepGifs = GetJobBool("keep_gifs", false);
            string tempDir = GetJob("temp_dir", Path.Combine(Path.GetTempPath(), "ReplayGifTestSuite"));
            string fixtureCacheDir = GetJob("fixture_dir", "");
            int maxDim = GetJobInt("max_dim", 480); // Crisp & fast for automated suite pixel checks

            if (!Directory.Exists(tempDir))
            {
                Directory.CreateDirectory(tempDir);
            }

            bool ShouldRun(string testName) =>
                string.IsNullOrEmpty(filter) || testName.ToLowerInvariant().Contains(filter);

            MenuBackgroundGuard bgGuard = HideStartupMenuBackground(screenStack);
            RunRecording sharedLaRecording = null;
            RunFixtureMetadata sharedLaMeta = null;

            try
            {
                // --- 1. Harmony & Reflection Integrity ---
                if (ShouldRun("harmony_and_reflection_integrity"))
                {
                    yield return ExecuteTestCase("harmony_and_reflection_integrity", cases, report =>
                    {
                        var missing = new List<string>();
                        CheckAllStaticFieldsNonNull(typeof(ReplayEngine), missing);
                        CheckAllStaticFieldsNonNull(typeof(RunRecorder), missing);
                        CheckAllStaticFieldsNonNull(typeof(GameOverReplayButtonManager), missing);
                        CheckAllStaticFieldsNonNull(typeof(ReplayGifEditorUI), missing);
                        CheckAllStaticFieldsNonNull(typeof(ReplayThemeController), missing);
                        CheckAllStaticFieldsNonNull(typeof(SyntheticRunGenerator), missing);
                        CheckAllStaticFieldsNonNull(typeof(TestHarness), missing);

                        if (missing.Count > 0)
                        {
                            report.Fail("Null reflected FieldInfo/MethodInfo: " + string.Join(", ", missing));
                        }
                        else
                        {
                            report.Pass("All reflected FieldInfo/MethodInfo handles across 7 mod classes resolved cleanly.");
                        }
                    });
                }

                // --- 2. DebugMode & Save Isolation Protections ---
                if (ShouldRun("debug_mode_protections"))
                {
                    yield return ExecuteTestCase("debug_mode_protections", cases, report =>
                    {
                        if (!ModDebugFlags.DebugMode)
                        {
                            report.Fail("Expected ModDebugFlags.DebugMode == true during test run.");
                            return;
                        }

                        var rules = new GameRules();
                        if (rules.RecordsGameStatistics())
                        {
                            report.Fail("GameRules.RecordsGameStatistics() returned true while DebugMode == true.");
                            return;
                        }

                        ActivePlayer player = appScope.Get<ActivePlayer>();
                        MotorwaysCityStatistics beforeStats = player?.GetCityStatisticsForCity("LosAngeles", GameMode.Normal, false);
                        int beforeMaxTrips = beforeStats != null ? beforeStats.MaxTrips : -1;
                        int beforeTotalTrips = beforeStats != null ? beforeStats.TotalTrips : -1;

                        // Attempt to log an unsubmitted leaderboard score and submit a score; both MUST be blocked.
                        LeaderboardService lb = appScope.Get<LeaderboardService>();
                        var fakeId = new CityLeaderboardId(MapDefinition.CityNames.LosAngeles, CityGameMode.Normal, -1);
                        lb?.SubmitScore(fakeId, 999999, LeaderboardScoreState.Locked);
                        player?.MotorwaysExtendedUserProfile?.LogUnsubmittedScore(fakeId, 999999, LeaderboardScoreState.Locked);

                        int unsubCount = 0;
                        if (player?.MotorwaysExtendedUserProfile != null)
                        {
                            foreach (var _ in player.MotorwaysExtendedUserProfile.GetUnsubmittedScores())
                            {
                                unsubCount++;
                            }
                        }

                        if (unsubCount > 0)
                        {
                            report.Fail($"UnsubmittedScores was NOT blocked (count={unsubCount}).");
                            return;
                        }

                        // Attempt RecordGameStatistics via ActivePlayer; MUST be blocked.
                        player?.RecordGameStatistics(null);
                        MotorwaysCityStatistics afterStats = player?.GetCityStatisticsForCity("LosAngeles", GameMode.Normal, false);
                        int afterMaxTrips = afterStats != null ? afterStats.MaxTrips : -1;
                        int afterTotalTrips = afterStats != null ? afterStats.TotalTrips : -1;

                        if (afterMaxTrips != beforeMaxTrips || afterTotalTrips != beforeTotalTrips)
                        {
                            report.Fail($"Local stats mutated despite DebugMode: MaxTrips {beforeMaxTrips}->{afterMaxTrips}.");
                            return;
                        }

                        report.Pass("DebugMode blocked RecordsGameStatistics, RecordGameStatistics, SubmitScore, and LogUnsubmittedScore.");
                    });
                }

                // Helper to obtain or generate the shared Los Angeles run used across multiple tests.
                IEnumerator EnsureLosAngelesRecording()
                {
                    if (sharedLaRecording != null) yield break;

                    string cachedLa = !string.IsNullOrEmpty(fixtureCacheDir)
                        ? Path.Combine(fixtureCacheDir, "suite_losangeles.mmreplay")
                        : "";
                    if (!string.IsNullOrEmpty(cachedLa) && File.Exists(cachedLa))
                    {
                        sharedLaRecording = ReplayFixtureIO.Load(cachedLa, library, out sharedLaMeta);
                        yield break;
                    }

                    var req = new SyntheticRunRequest
                    {
                        CityName = "LosAngeles",
                        Mode = GameMode.Normal,
                        Seed = 20260401UL,
                        TargetDays = 16,
                        MaxFrames = 9000,
                        ForceExpireAfterTarget = true
                    };
                    SyntheticRunOutput genOut = null;
                    yield return SyntheticRunGenerator.GenerateRunCoroutine(this, appScope, req, o => genOut = o);
                    if (genOut != null && genOut.Succeeded)
                    {
                        sharedLaRecording = genOut.Recording;
                        sharedLaMeta = genOut.Metadata;
                        if (!string.IsNullOrEmpty(cachedLa))
                        {
                            ReplayFixtureIO.Save(cachedLa, sharedLaRecording, sharedLaMeta);
                        }
                    }
                }

                // --- 3. Fixture Round-Trip & Recorder Emergency Cap ---
                if (ShouldRun("fixture_roundtrip_and_recorder_cap"))
                {
                    yield return EnsureLosAngelesRecording();
                    yield return ExecuteTestCase("fixture_roundtrip_and_recorder_cap", cases, report =>
                    {
                        // 3a. Verify 500 MB emergency cap logic without allocating 500 MB.
                        var capRec = new RunRecording
                        {
                            CityName = "LosAngeles",
                            InitialSimTime = Fix64.Zero,
                            FinalSimTime = (Fix64)750f
                        };
                        if (Math.Abs(capRec.EstimateOutputDurationSeconds(75f) - 10f) > 0.05f)
                        {
                            report.Fail($"Duration estimation mismatch: got {capRec.EstimateOutputDurationSeconds(75f):F2}s, expected 10.0s.");
                            return;
                        }

                        if (capRec.EstimateFrameCount(75f, 12f) < 120)
                        {
                            report.Fail($"Frame estimation too low: {capRec.EstimateFrameCount(75f, 12f)}.");
                            return;
                        }

                        // 3b. Lossless .mmreplay round-trip on real LosAngeles recording.
                        if (sharedLaRecording == null)
                        {
                            report.Fail("Shared LosAngeles recording unavailable.");
                            return;
                        }

                        string tmpFix = Path.Combine(tempDir, "roundtrip_test.mmreplay");
                        try
                        {
                            ReplayFixtureIO.Save(tmpFix, sharedLaRecording, sharedLaMeta);
                            RunRecording reloaded = ReplayFixtureIO.Load(tmpFix, library, out RunFixtureMetadata reloadedMeta);

                            if (reloaded.CityName != sharedLaRecording.CityName ||
                                reloaded.StartedMode != sharedLaRecording.StartedMode ||
                                reloaded.InitialFrameCount != sharedLaRecording.InitialFrameCount ||
                                reloaded.FinalFrameCount != sharedLaRecording.FinalFrameCount ||
                                reloaded.FinalSimTime.RawValue != sharedLaRecording.FinalSimTime.RawValue ||
                                reloaded.Commands.Count != sharedLaRecording.Commands.Count)
                            {
                                report.Fail("Reloaded .mmreplay header/command count differed from original.");
                                return;
                            }

                            for (int i = 0; i < reloaded.Commands.Count; i++)
                            {
                                var a = sharedLaRecording.Commands[i];
                                var b = reloaded.Commands[i];
                                if (a.FrameIndex != b.FrameIndex || a.TypeName != b.TypeName || a.Data.Length != b.Data.Length)
                                {
                                    report.Fail($"Command #{i} differed after .mmreplay round-trip.");
                                    return;
                                }
                            }

                            report.Pass($"Lossless .mmreplay round-trip ({reloaded.Commands.Count} cmds, Day {reloadedMeta.FinalDay}, Score {reloadedMeta.FinalScore}) + duration/frame math OK.");
                        }
                        finally
                        {
                            TryDeleteFile(tmpFix);
                        }
                    });
                }

                // --- 4. Core Map: LosAngeles (Bridges, Motorways, Roundabouts, Traffic Lights, Deletions, Overflow) ---
                if (ShouldRun("map_losangeles_full_features"))
                {
                    yield return EnsureLosAngelesRecording();
                    yield return RunMapRenderTestCase(
                        "map_losangeles_full_features",
                        appScope,
                        sharedLaRecording,
                        sharedLaMeta,
                        new ReplayRenderOptions { SpeedPreset = ReplaySpeedPreset.Medium75x, PipMode = ReplayPipMode.All, ThemeChoice = ReplayThemeChoice.Light, MaxCaptureDimension = maxDim },
                        tempDir,
                        keepGifs,
                        cases,
                        extraCheck: (meta, inspector, gifInfo) =>
                        {
                            if (meta != null && meta.RoadEdits < 5)
                            {
                                return $"Expected bot to build roads on LosAngeles, got RoadEdits={meta.RoadEdits}.";
                            }
                            return null;
                        });
                }

                // --- 5. Train Map (Trains, Rail Crossings, Train Trails) ---
                if (ShouldRun("map_trains"))
                {
                    MapDefinition trainMap = FindPreferredMap(library, new[] { "Tokyo", "Munich", "London", "Busan", "Zurich" }, m => m.isTrainMap);
                    if (trainMap == null)
                    {
                        AddFailedCase(cases, "map_trains", "No train map found in MapLibrary.");
                    }
                    else
                    {
                        yield return GenerateAndRenderMapTestCase(
                            $"map_trains_{trainMap.cityName.ToLowerInvariant()}",
                            appScope,
                            trainMap.cityName,
                            GameMode.Normal,
                            seed: 20260402UL,
                            targetDays: 10,
                            resumeAtDay: 0,
                            new ReplayRenderOptions { SpeedPreset = ReplaySpeedPreset.Fast200x, PipMode = ReplayPipMode.All, ThemeChoice = ReplayThemeChoice.Light, MaxCaptureDimension = maxDim },
                            tempDir,
                            keepGifs,
                            cases,
                            extraCheck: (meta, inspector, gifInfo) =>
                                meta != null && meta.TrainsSeen == 0
                                    ? $"Expected at least 1 train to spawn on train map {trainMap.cityName} (TrainsSeen=0)."
                                    : null);
                    }
                }

                // --- 6. Ferry / Boat Map (Boats, Boat Terminals, BoatTrail) ---
                if (ShouldRun("map_ferries_boats"))
                {
                    MapDefinition boatMap = FindPreferredMap(library, new[] { "Cairns", "HongKong", "Istanbul", "Singapore", "Copenhagen" }, m => m.isBoatMap);
                    if (boatMap == null)
                    {
                        AddFailedCase(cases, "map_ferries_boats", "No boat/ferry map found in MapLibrary.");
                    }
                    else
                    {
                        yield return GenerateAndRenderMapTestCase(
                            $"map_ferries_{boatMap.cityName.ToLowerInvariant()}",
                            appScope,
                            boatMap.cityName,
                            GameMode.Normal,
                            seed: 20260403UL,
                            targetDays: 12,
                            resumeAtDay: 0,
                            new ReplayRenderOptions { SpeedPreset = ReplaySpeedPreset.Fast200x, PipMode = ReplayPipMode.All, ThemeChoice = ReplayThemeChoice.Light, MaxCaptureDimension = maxDim },
                            tempDir,
                            keepGifs,
                            cases,
                            extraCheck: (meta, inspector, gifInfo) =>
                                meta != null && meta.BoatsSeen == 0
                                    ? $"Expected at least 1 boat/ferry to spawn on boat map {boatMap.cityName} (BoatsSeen=0)."
                                    : null);
                    }
                }

                // --- 7. Mountain / Tunnel Map ---
                if (ShouldRun("map_tunnels"))
                {
                    MapDefinition tunnelMap = FindPreferredMap(library, new[] { "Zurich", "RioDeJaneiro", "Wellington", "HongKong" }, m => m.HasUpgradeType(UpgradeType.Tunnel));
                    if (tunnelMap == null)
                    {
                        AddFailedCase(cases, "map_tunnels", "No tunnel map found in MapLibrary.");
                    }
                    else
                    {
                        yield return GenerateAndRenderMapTestCase(
                            $"map_tunnels_{tunnelMap.cityName.ToLowerInvariant()}",
                            appScope,
                            tunnelMap.cityName,
                            GameMode.Normal,
                            seed: 20260404UL,
                            targetDays: 10,
                            resumeAtDay: 0,
                            new ReplayRenderOptions { SpeedPreset = ReplaySpeedPreset.Fast200x, PipMode = ReplayPipMode.OverflowOnly, ThemeChoice = ReplayThemeChoice.Standard, MaxCaptureDimension = maxDim },
                            tempDir,
                            keepGifs,
                            cases);
                    }
                }

                // --- 8. Rome Map (Latest Update AssetBundle & Terrain) ---
                if (ShouldRun("map_rome_latest_update"))
                {
                    MapDefinition romeMap = library.GetMapByName("Rome");
                    if (romeMap == null)
                    {
                        AddFailedCase(cases, "map_rome_latest_update", "Rome map not found in MapLibrary.");
                    }
                    else
                    {
                        yield return GenerateAndRenderMapTestCase(
                            "map_rome_latest_update",
                            appScope,
                            "Rome",
                            GameMode.Normal,
                            seed: 20260405UL,
                            targetDays: 10,
                            resumeAtDay: 0,
                            new ReplayRenderOptions { SpeedPreset = ReplaySpeedPreset.Fast200x, PipMode = ReplayPipMode.All, ThemeChoice = ReplayThemeChoice.Light, MaxCaptureDimension = maxDim },
                            tempDir,
                            keepGifs,
                            cases);
                    }
                }

                // --- 9. Edge Case: Expert Mode (Permanent Roads) ---
                if (ShouldRun("edge_expert_mode"))
                {
                    yield return GenerateAndRenderMapTestCase(
                        "edge_expert_mode",
                        appScope,
                        "LosAngeles",
                        GameMode.Expert,
                        seed: 20260406UL,
                        targetDays: 9,
                        resumeAtDay: 0,
                        new ReplayRenderOptions { SpeedPreset = ReplaySpeedPreset.Fast200x, PipMode = ReplayPipMode.All, ThemeChoice = ReplayThemeChoice.Dark, MaxCaptureDimension = maxDim },
                        tempDir,
                        keepGifs,
                        cases);
                }

                // --- 10. Edge Case: Mid-Run Resumed Saved Game (InitialSimulationSnapshot) ---
                if (ShouldRun("edge_resumed_saved_game"))
                {
                    yield return GenerateAndRenderMapTestCase(
                        "edge_resumed_saved_game",
                        appScope,
                        "LosAngeles",
                        GameMode.Normal,
                        seed: 20260407UL,
                        targetDays: 11,
                        resumeAtDay: 5,
                        new ReplayRenderOptions { SpeedPreset = ReplaySpeedPreset.Fast200x, PipMode = ReplayPipMode.All, ThemeChoice = ReplayThemeChoice.Light, MaxCaptureDimension = maxDim },
                        tempDir,
                        keepGifs,
                        cases);
                }

                // --- 11. Edge Case: AssetBundle Double-Load Regression (Render Same Map Twice Without Prefab Cache) ---
                if (ShouldRun("edge_assetbundle_reload_twice"))
                {
                    yield return EnsureLosAngelesRecording();
                    var report = new TestCaseReport { Name = "edge_assetbundle_reload_twice" };
                    var sw = Stopwatch.StartNew();
                    if (sharedLaRecording == null)
                    {
                        report.Fail("Shared LosAngeles recording unavailable.");
                    }
                    else
                    {
                        bool firstOk = false, secondOk = false;
                        string err = null;
                        var opts = new ReplayRenderOptions { SpeedPreset = ReplaySpeedPreset.Fast200x, PipMode = ReplayPipMode.None, ThemeChoice = ReplayThemeChoice.Light, MaxCaptureDimension = 320 };

                        for (int pass = 0; pass < 2; pass++)
                        {
                            using (var tc = new ReplayThemeController(appScope, sharedLaRecording.MapDefinition))
                            {
                                var enc = new GifReplayEncoder();
                                ReplayRenderResult res = null;
                                yield return ReplayEngine.RenderReplayCoroutine(
                                    this, appScope, sharedLaRecording, opts, tc, enc,
                                    cachedCityPrefab: null, // Intentionally null to force AssetBundleUtility.LoadPrefabAsync twice!
                                    onCityPrefabLoaded: null,
                                    isCancelled: () => false, onProgress: null, onComplete: r => res = r);

                                if (res != null && res.Succeeded && res.EncodedBytes != null && res.EncodedBytes.Length > 0)
                                {
                                    if (pass == 0) firstOk = true; else secondOk = true;
                                    res.DestroyPreviewTextures();
                                }
                                else
                                {
                                    err = $"Pass {pass + 1} failed: {res?.ErrorMessage ?? "null"}";
                                    break;
                                }
                            }
                        }

                        if (firstOk && secondOk)
                        {
                            report.Pass("Loaded & unloaded LosAngeles AssetBundle cleanly twice back-to-back.");
                        }
                        else
                        {
                            report.Fail(err ?? "Second AssetBundle load failed.");
                        }
                    }

                    report.DurationSeconds = sw.Elapsed.TotalSeconds;
                    cases.Add(report);
                }

                // --- 12. Pip Modes Pixel Verification: None vs Overflow vs All ---
                if (ShouldRun("pips_none_vs_overflow_vs_all"))
                {
                    yield return EnsureLosAngelesRecording();
                    var report = new TestCaseReport { Name = "pips_none_vs_overflow_vs_all" };
                    var sw = Stopwatch.StartNew();
                    if (sharedLaRecording == null)
                    {
                        report.Fail("Shared LosAngeles recording unavailable.");
                    }
                    else
                    {
                        InspectingReplayEncoder encNone = null, encOverflow = null, encAll = null;
                        int suppressedOverflowAlerts = 0, suppressedAllAlerts = 0;
                        string renderErr = null;
                        var modes = new[] { ReplayPipMode.None, ReplayPipMode.OverflowOnly, ReplayPipMode.All };
                        GameObject cachedPrefab = null;

                        for (int i = 0; i < modes.Length; i++)
                        {
                            var opts = new ReplayRenderOptions
                            {
                                SpeedPreset = ReplaySpeedPreset.Fast200x,
                                PipMode = modes[i],
                                ThemeChoice = ReplayThemeChoice.Light,
                                MaxCaptureDimension = maxDim
                            };

                            using (var tc = new ReplayThemeController(appScope, sharedLaRecording.MapDefinition))
                            {
                                var insp = new InspectingReplayEncoder(new GifReplayEncoder(), keepFrameSnapshots: true);
                                ReplayRenderResult res = null;
                                yield return ReplayEngine.RenderReplayCoroutine(
                                    this, appScope, sharedLaRecording, opts, tc, insp,
                                    cachedCityPrefab: cachedPrefab,
                                    onCityPrefabLoaded: p => cachedPrefab = p,
                                    isCancelled: () => false, onProgress: null, onComplete: r => res = r);

                                if (res == null || !res.Succeeded || res.EncodedBytes == null || res.EncodedBytes.Length == 0)
                                {
                                    renderErr = $"PipMode.{modes[i]} failed: {res?.ErrorMessage ?? "null"}";
                                    break;
                                }

                                string gifFile = Path.Combine(tempDir, $"pips_{modes[i].ToString().ToLowerInvariant()}.gif");
                                File.WriteAllBytes(gifFile, res.EncodedBytes);
                                if (!keepGifs) TryDeleteFile(gifFile);
                                res.DestroyPreviewTextures();

                                if (i == 0) encNone = insp;
                                else if (i == 1)
                                {
                                    encOverflow = insp;
                                    suppressedOverflowAlerts = res.SuppressedOvercrowdAlertCount;
                                }
                                else
                                {
                                    encAll = insp;
                                    suppressedAllAlerts = res.SuppressedOvercrowdAlertCount;
                                }
                            }
                        }

                        if (renderErr != null)
                        {
                            report.Fail(renderErr);
                        }
                        else
                        {
                            int diffAllVsNone = CountMaxFramePixelDiff(encAll.FrameSnapshots, encNone.FrameSnapshots);
                            int diffOverflowVsNone = CountMaxFramePixelDiff(encOverflow.FrameSnapshots, encNone.FrameSnapshots);
                            int diffAllVsOverflow = CountMaxFramePixelDiff(encAll.FrameSnapshots, encOverflow.FrameSnapshots);

                            if (diffAllVsNone <= 0)
                            {
                                report.Fail($"PipMode.All pixels were identical to PipMode.None (diff={diffAllVsNone}) — pins did not render!");
                            }
                            else if (diffOverflowVsNone <= 0)
                            {
                                report.Fail($"PipMode.OverflowOnly pixels were identical to PipMode.None (diff={diffOverflowVsNone}) — big overflow timer pin did not render!");
                            }
                            else if (diffAllVsOverflow <= 0)
                            {
                                report.Fail($"PipMode.All pixels were identical to PipMode.OverflowOnly (diff={diffAllVsOverflow}) — small pins not differentiated!");
                            }
                            else if (suppressedOverflowAlerts <= 0 || suppressedAllAlerts <= 0)
                            {
                                report.Fail($"Expected overcrowded-destination pulse alerts to be suppressed in OverflowOnly ({suppressedOverflowAlerts}) and All ({suppressedAllAlerts}).");
                            }
                            else
                            {
                                report.Pass($"Verified distinct pixel output (All-vs-None={diffAllVsNone}px, Overflow-vs-None={diffOverflowVsNone}px, All-vs-Overflow={diffAllVsOverflow}px) & suppressed overcrowd pulses (Overflow={suppressedOverflowAlerts}, All={suppressedAllAlerts}).");
                            }
                        }
                    }

                    report.DurationSeconds = sw.Elapsed.TotalSeconds;
                    cases.Add(report);
                }

                // --- 13. Speed Presets (25x, 75x, 200x) ---
                if (ShouldRun("speeds_25x_75x_200x"))
                {
                    yield return EnsureLosAngelesRecording();
                    var report = new TestCaseReport { Name = "speeds_25x_75x_200x" };
                    var sw = Stopwatch.StartNew();
                    if (sharedLaRecording == null)
                    {
                        report.Fail("Shared LosAngeles recording unavailable.");
                    }
                    else
                    {
                        int f25 = 0, f75 = 0, f200 = 0;
                        string err = null;
                        GameObject cachedPrefab = null;
                        var presets = new[] { ReplaySpeedPreset.Slow25x, ReplaySpeedPreset.Medium75x, ReplaySpeedPreset.Fast200x };

                        for (int i = 0; i < presets.Length; i++)
                        {
                            var opts = new ReplayRenderOptions
                            {
                                SpeedPreset = presets[i],
                                PipMode = ReplayPipMode.None,
                                ThemeChoice = ReplayThemeChoice.Light,
                                MaxCaptureDimension = 320
                            };

                            using (var tc = new ReplayThemeController(appScope, sharedLaRecording.MapDefinition))
                            {
                                var enc = new GifReplayEncoder();
                                ReplayRenderResult res = null;
                                yield return ReplayEngine.RenderReplayCoroutine(
                                    this, appScope, sharedLaRecording, opts, tc, enc,
                                    cachedCityPrefab: cachedPrefab,
                                    onCityPrefabLoaded: p => cachedPrefab = p,
                                    isCancelled: () => false, onProgress: null, onComplete: r => res = r);

                                if (res == null || !res.Succeeded || res.EncodedBytes == null)
                                {
                                    err = $"Speed {presets[i].GetLabel()} failed: {res?.ErrorMessage ?? "null"}";
                                    break;
                                }

                                string gifFile = Path.Combine(tempDir, $"speed_{presets[i].GetLabel()}.gif");
                                File.WriteAllBytes(gifFile, res.EncodedBytes);
                                GifBinaryInfo info = InspectGifBytes(res.EncodedBytes);
                                if (!keepGifs) TryDeleteFile(gifFile);
                                res.DestroyPreviewTextures();

                                if (!info.ValidHeader || !info.HasTrailer || info.FrameCount != res.EncodedFrameCount)
                                {
                                    err = $"Invalid GIF binary for {presets[i].GetLabel()}: header={info.ValidHeader}, trailer={info.HasTrailer}, decoded={info.FrameCount} vs encoded={res.EncodedFrameCount}.";
                                    break;
                                }

                                if (i == 0) f25 = res.EncodedFrameCount;
                                else if (i == 1) f75 = res.EncodedFrameCount;
                                else f200 = res.EncodedFrameCount;
                            }
                        }

                        if (err != null) report.Fail(err);
                        else if (!(f25 > f75 && f75 > f200 && f200 >= 2))
                        {
                            report.Fail($"Expected frame counts 25x > 75x > 200x >= 2, got 25x={f25}, 75x={f75}, 200x={f200}.");
                        }
                        else
                        {
                            report.Pass($"All 3 speed presets rendered valid GIFs with scaling frame counts: 25x={f25}f, 75x={f75}f, 200x={f200}f.");
                        }
                    }

                    report.DurationSeconds = sw.Elapsed.TotalSeconds;
                    cases.Add(report);
                }

                // --- 14. Themes (Light, Dark, Standard) + Colorblind + Clean Theme Restoration ---
                if (ShouldRun("themes_light_dark_standard_and_colorblind"))
                {
                    yield return EnsureLosAngelesRecording();
                    var report = new TestCaseReport { Name = "themes_light_dark_standard_and_colorblind" };
                    var sw = Stopwatch.StartNew();
                    if (sharedLaRecording == null)
                    {
                        report.Fail("Shared LosAngeles recording unavailable.");
                    }
                    else
                    {
                        MotorwaysThemeDatabase themeDb = appScope.Get<MotorwaysThemeDatabase>();
                        ActivePlayer player = appScope.Get<ActivePlayer>();
                        MotorwaysThemePreference origPref = themeDb != null ? themeDb.ThemePreference : MotorwaysThemePreference.Colorful;
                        MapDefinition origMapDef = themeDb != null ? ThemeDatabaseCurrentMapField?.GetValue(themeDb) as MapDefinition : null;
                        bool origCb = player != null && player.IsColorblindModeEnabled;

                        float lumLight = 0f, lumDark = 0f, lumStd = 0f, lumDarkCb = 0f;
                        string err = null;
                        GameObject cachedPrefab = null;

                        var runs = new[]
                        {
                            (Choice: ReplayThemeChoice.Light, CB: false, Tag: "light"),
                            (Choice: ReplayThemeChoice.Dark, CB: false, Tag: "dark"),
                            (Choice: ReplayThemeChoice.Standard, CB: false, Tag: "standard"),
                            (Choice: ReplayThemeChoice.Dark, CB: true, Tag: "dark_cb")
                        };

                        try
                        {
                            for (int i = 0; i < runs.Length; i++)
                            {
                                if (player != null) player.IsColorblindModeEnabled = runs[i].CB;
                                var opts = new ReplayRenderOptions
                                {
                                    SpeedPreset = ReplaySpeedPreset.Fast200x,
                                    PipMode = ReplayPipMode.None,
                                    ThemeChoice = runs[i].Choice,
                                    MaxCaptureDimension = 320
                                };

                                using (var tc = new ReplayThemeController(appScope, sharedLaRecording.MapDefinition))
                                {
                                    var insp = new InspectingReplayEncoder(new GifReplayEncoder(), keepFrameSnapshots: false);
                                    ReplayRenderResult res = null;
                                    yield return ReplayEngine.RenderReplayCoroutine(
                                        this, appScope, sharedLaRecording, opts, tc, insp,
                                        cachedCityPrefab: cachedPrefab,
                                        onCityPrefabLoaded: p => cachedPrefab = p,
                                        isCancelled: () => false, onProgress: null, onComplete: r => res = r);

                                    if (res == null || !res.Succeeded || res.EncodedBytes == null)
                                    {
                                        err = $"Theme {runs[i].Tag} failed: {res?.ErrorMessage ?? "null"}";
                                        break;
                                    }

                                    // Verify the recording's map theme (LosAngeles_Theme_*) was bound rather than Menu_Theme_*.
                                    if (string.IsNullOrEmpty(res.AppliedThemeName) ||
                                        res.AppliedThemeName.IndexOf("LosAngeles", StringComparison.OrdinalIgnoreCase) < 0)
                                    {
                                        err = $"Theme {runs[i].Tag} applied wrong theme '{res.AppliedThemeName}' (expected LosAngeles theme, not Menu theme).";
                                        break;
                                    }

                                    // Verify interaction circle colors are opaque on the applied theme (Menu_Theme_Dark has alpha=0).
                                    Theme appliedTheme = themeDb != null ? themeDb.TargetTheme : null;
                                    if (appliedTheme != null)
                                    {
                                        float rbA = appliedTheme.GetColor(ThemedMaterialType.RoundaboutInteraction, "_Color").a;
                                        float tlA = appliedTheme.GetColor(ThemedMaterialType.TrafficLightInteraction, "_Color").a;
                                        float mwA = appliedTheme.GetColor(ThemedMaterialType.MotorwayInteraction, "_Color").a;
                                        if (rbA < 0.9f || tlA < 0.9f || mwA < 0.9f)
                                        {
                                            err = $"Theme {runs[i].Tag} ('{res.AppliedThemeName}') had transparent interaction circle colors (rbA={rbA:F2}, tlA={tlA:F2}, mwA={mwA:F2}).";
                                            break;
                                        }
                                    }

                                    string gifFile = Path.Combine(tempDir, $"theme_{runs[i].Tag}.gif");
                                    File.WriteAllBytes(gifFile, res.EncodedBytes);
                                    if (!keepGifs) TryDeleteFile(gifFile);
                                    res.DestroyPreviewTextures();

                                    if (i == 0) lumLight = insp.AverageLuminance;
                                    else if (i == 1) lumDark = insp.AverageLuminance;
                                    else if (i == 2) lumStd = insp.AverageLuminance;
                                    else lumDarkCb = insp.AverageLuminance;
                                }
                            }
                        }
                        finally
                        {
                            if (player != null) player.IsColorblindModeEnabled = origCb;
                        }

                        MapDefinition restoredMapDef = themeDb != null ? ThemeDatabaseCurrentMapField?.GetValue(themeDb) as MapDefinition : null;

                        if (err != null)
                        {
                            report.Fail(err);
                        }
                        else if (ReplayThemeController.NightModeOverride != null)
                        {
                            report.Fail("ReplayThemeController.NightModeOverride was not cleared after Dispose().");
                        }
                        else if (themeDb != null && themeDb.ThemePreference != origPref)
                        {
                            report.Fail($"ThemePreference not restored: expected {origPref}, got {themeDb.ThemePreference}.");
                        }
                        else if (origMapDef != null && !ReferenceEquals(restoredMapDef, origMapDef))
                        {
                            report.Fail($"ThemeDatabase._currentMapDefinition not restored: expected '{origMapDef.cityName}', got '{restoredMapDef?.cityName ?? "null"}'.");
                        }
                        else if (lumLight <= lumDark + 15f)
                        {
                            report.Fail($"Expected Light theme to be brighter than Dark theme (Light lum={lumLight:F1}, Dark lum={lumDark:F1}).");
                        }
                        else
                        {
                            report.Pass($"Themes bound LosAngeles palettes with opaque interaction circles & restored cleanly (lum: Light={lumLight:F1}, Dark={lumDark:F1}, Std={lumStd:F1}, Dark+CB={lumDarkCb:F1}).");
                        }
                    }

                    report.DurationSeconds = sw.Elapsed.TotalSeconds;
                    cases.Add(report);
                }

                // --- 15. Upgrade Visuals: Motorway Number Shields & Interaction Circles (All Pip Modes + Dark Theme) ---
                if (ShouldRun("upgrade_visuals_motorway_numbers_and_interaction_circles"))
                {
                    var report = new TestCaseReport { Name = "upgrade_visuals_motorway_numbers_and_interaction_circles" };
                    var sw = Stopwatch.StartNew();

                    // Obtain or generate deterministic Day-35 LosAngeles run (builds Motorways + Roundabout + TrafficLights).
                    RunRecording mwRecording = null;
                    RunFixtureMetadata mwMeta = null;
                    string cachedMw = !string.IsNullOrEmpty(fixtureCacheDir)
                        ? Path.Combine(fixtureCacheDir, "preset_losangeles_normal_d35.mmreplay")
                        : "";
                    if (!string.IsNullOrEmpty(cachedMw) && File.Exists(cachedMw))
                    {
                        mwRecording = ReplayFixtureIO.Load(cachedMw, library, out mwMeta);
                    }
                    else
                    {
                        var mwReq = new SyntheticRunRequest
                        {
                            CityName = "LosAngeles",
                            Mode = GameMode.Normal,
                            Seed = 20260401UL,
                            TargetDays = 35,
                            MaxFrames = 14000,
                            ForceExpireAfterTarget = true
                        };
                        SyntheticRunOutput genOut = null;
                        yield return SyntheticRunGenerator.GenerateRunCoroutine(this, appScope, mwReq, o => genOut = o);
                        if (genOut != null && genOut.Succeeded)
                        {
                            mwRecording = genOut.Recording;
                            mwMeta = genOut.Metadata;
                            if (!string.IsNullOrEmpty(cachedMw))
                            {
                                ReplayFixtureIO.Save(cachedMw, mwRecording, mwMeta);
                            }
                        }
                    }

                    if (mwRecording == null || !mwRecording.HasValidReplayData)
                    {
                        report.Fail("Could not load or generate Day-35 LosAngeles recording with motorways.");
                    }
                    else if (mwMeta != null && (mwMeta.MotorwaysBuilt < 1 || mwMeta.RoundaboutsBuilt < 1 || mwMeta.TrafficLightsBuilt < 1))
                    {
                        report.Fail($"Fixture did not exercise all upgrade visual types (Mw={mwMeta.MotorwaysBuilt}, Rb={mwMeta.RoundaboutsBuilt}, TL={mwMeta.TrafficLightsBuilt}).");
                    }
                    else
                    {
                        var opts = new ReplayRenderOptions
                        {
                            SpeedPreset = ReplaySpeedPreset.Fast200x,
                            PipMode = ReplayPipMode.None,
                            ThemeChoice = ReplayThemeChoice.Dark,
                            MaxCaptureDimension = Math.Max(maxDim, 640)
                        };

                        using (var tc = new ReplayThemeController(appScope, mwRecording.MapDefinition))
                        {
                            var insp = new InspectingReplayEncoder(new GifReplayEncoder(), keepFrameSnapshots: true);
                            ReplayRenderResult res = null;
                            yield return ReplayEngine.RenderReplayCoroutine(
                                this, appScope, mwRecording, opts, tc, insp,
                                cachedCityPrefab: null, onCityPrefabLoaded: null,
                                isCancelled: () => false, onProgress: null, onComplete: r => res = r);

                            if (res == null || !res.Succeeded || res.EncodedBytes == null)
                            {
                                report.Fail($"Dark PipMode.None render failed: {res?.ErrorMessage ?? "null"}");
                            }
                            else
                            {
                                int whitePixels = 0;
                                if (insp.FrameSnapshots.Count > 0)
                                {
                                    Color32[] lastFrame = insp.FrameSnapshots[insp.FrameSnapshots.Count - 1];
                                    for (int p = 0; p < lastFrame.Length; p++)
                                    {
                                        Color32 c = lastFrame[p];
                                        if (c.r >= 220 && c.g >= 220 && c.b >= 220)
                                        {
                                            whitePixels++;
                                        }
                                    }
                                }

                                string gifFile = Path.Combine(tempDir, "upgrade_visuals_dark_none.gif");
                                File.WriteAllBytes(gifFile, res.EncodedBytes);
                                if (!keepGifs) TryDeleteFile(gifFile);
                                res.DestroyPreviewTextures();

                                if (!res.HadActiveMotorwayHandles)
                                {
                                    report.Fail("Expected active MotorwayHandleView world-space canvases during motorway replay.");
                                }
                                else if (res.ExposedUpgradeVisualLayerCount < 5)
                                {
                                    report.Fail($"Expected >= 5 layer-5 upgrade visual objects exposed to captureCam, got {res.ExposedUpgradeVisualLayerCount}.");
                                }
                                else if (res.RestoredLayerCount < res.ExposedUpgradeVisualLayerCount)
                                {
                                    report.Fail($"Modified layers were not restored cleanly ({res.RestoredLayerCount} restored vs {res.ExposedUpgradeVisualLayerCount} exposed).");
                                }
                                else if (whitePixels < 20)
                                {
                                    report.Fail($"Expected crisp white motorway badge / interaction circle pixels in Dark PipMode.None frame, found only {whitePixels}px.");
                                }
                                else
                                {
                                    report.Pass($"Motorway numbers & interaction circles rendered in Dark PipMode.None (Mw={mwMeta?.MotorwaysBuilt}, Rb={mwMeta?.RoundaboutsBuilt}, TL={mwMeta?.TrafficLightsBuilt}, exposed={res.ExposedUpgradeVisualLayerCount}, restored={res.RestoredLayerCount}, whitePx={whitePixels}).");
                                }
                            }
                        }
                    }

                    report.DurationSeconds = sw.Elapsed.TotalSeconds;
                    cases.Add(report);
                }

                // --- 16. Live GameOver Screen, Replay Button Placement/Sprite, Editor UI Toggles & Camera Restoration ---
                if (ShouldRun("ui_gameover_button_editor_and_camera_restore"))
                {
                    yield return EnsureLosAngelesRecording();
                    RestoreStartupMenuBackground(bgGuard);
                    bgGuard = null;

                    var report = new TestCaseReport { Name = "ui_gameover_button_editor_and_camera_restore" };
                    var sw = Stopwatch.StartNew();

                    if (sharedLaRecording == null)
                    {
                        report.Fail("Shared LosAngeles recording unavailable.");
                    }
                    else
                    {
                        bool liveOk = false;
                        string liveErr = null;
                        yield return LaunchLiveRunToEndgameCoroutine(appScope, screenStack, sharedLaRecording, "gameover", (ok, e) =>
                        {
                            liveOk = ok;
                            liveErr = e;
                        });

                        if (!liveOk)
                        {
                            report.Fail($"Could not enter live GameOver screen: {liveErr}");
                        }
                        else
                        {
                            GameOverScreen gos = screenStack.GetActiveScreen<GameOverScreen>();
                            GameCamera gameCamera = appScope.Get<GameCamera>();

                            // Verify GameOver score text rendered cleanly even with DebugMode stat tracking disabled!
                            string lineTwo = gos.textLineTwo != null && gos.textLineTwo.TextField != null
                                ? gos.textLineTwo.TextField.text
                                : "";

                            // Verify Replay GIF button anchor was created directly above Photo Mode button with SPR_GifUI_Gif.
                            Transform replayAnchor = gos.photoModeButtonAnchor != null && gos.photoModeButtonAnchor.transform.parent != null
                                ? gos.photoModeButtonAnchor.transform.parent.Find("ReplayGifButtonAnchor")
                                : null;

                            if (replayAnchor == null)
                            {
                                report.Fail("ReplayGifButtonAnchor was not created on GameOverScreen.");
                            }
                            else
                            {
                                float photoY = gos.photoModeButtonAnchor.transform.position.y;
                                float replayY = replayAnchor.position.y;
                                bool spriteOk = VerifyReplayButtonHasGifSprite(gos);

                                // Snapshot camera transform BEFORE opening ReplayGifEditorUI!
                                Vector3 camPosBefore = gameCamera.transform.position;
                                Quaternion camRotBefore = gameCamera.transform.rotation;
                                float camOrthoBefore = gameCamera.OrthographicSize;

                                ReplayGifEditorUI.Open(gos, appScope, sharedLaRecording);
                                ReplayGifEditorUI editor = ReplayGifEditorUI.ActiveInstance;
                                if (editor == null)
                                {
                                    report.Fail("ReplayGifEditorUI.Open() failed to create ActiveInstance.");
                                }
                                else
                                {
                                    editor.TestSkipDiskSave = true;
                                    editor.TestOverrideMaxDim = 480;

                                    // Wait for native PhotoScreen transition-in + toolbar slide-in to complete.
                                    var uiSw = Stopwatch.StartNew();
                                    while (uiSw.Elapsed.TotalSeconds < 12.0)
                                    {
                                        if (editor.IsAttached && !screenStack.AreAnyScreensTransitioning)
                                        {
                                            break;
                                        }

                                        yield return null;
                                    }

                                    // Give FloatingElements and FadeFrames time to settle.
                                    float settleT = 0f;
                                    while (settleT < 0.65f)
                                    {
                                        settleT += Time.unscaledDeltaTime;
                                        yield return null;
                                    }

                                    // Wait until EndOfFrame so CanvasScaler + VerticalLayoutGroup have
                                    // finalized the rendered screen layout before asserting centering.
                                    yield return new WaitForEndOfFrame();

                                    PhotoScreen photoScreen = editor.AttachedPhotoScreen;
                                    string layoutErr = VerifyReplayPhotoModeLayout(photoScreen, screenStack);

                                    // Exercise Photo Mode options: toggle Pins OFF and set Text Overlay = City + Score (3).
                                    editor.TestTogglePins(false);
                                    yield return null;
                                    editor.TestSetTitleOption(3);
                                    yield return null;
                                    yield return null;

                                    // Click the right-side GIF action button to generate + auto-save (skipping real disk write).
                                    editor.TestClickCreateGif();
                                    yield return null;

                                    bool enteredGenerating = editor.IsGenerating;
                                    bool spinnerActive = VerifyLoadingSpinnerActive(photoScreen);

                                    uiSw.Restart();
                                    while (editor != null && editor.IsGenerating && uiSw.Elapsed.TotalSeconds < 60.0)
                                    {
                                        yield return null;
                                    }

                                    yield return null;
                                    yield return null;

                                    ReplayRenderResult uiResult = editor != null ? editor.LastRenderResult : null;
                                    GifBinaryInfo uiGifInfo = uiResult?.EncodedBytes != null
                                        ? InspectGifBytes(uiResult.EncodedBytes)
                                        : default;
                                    bool uiRenderOk = uiResult != null && uiResult.Succeeded &&
                                                      uiResult.EncodedBytes != null && uiResult.EncodedBytes.Length > 0 &&
                                                      uiResult.EncodedFrameCount > 0 &&
                                                      uiGifInfo.ValidHeader &&
                                                      uiGifInfo.FrameCount == uiResult.EncodedFrameCount;

                                    PopupStack popupStack = appScope.Get<PopupStack>();
                                    bool popupShown = editor != null &&
                                                      editor.LastSaveTriggeredPopup &&
                                                      popupStack != null &&
                                                      popupStack.HasActivePopups &&
                                                      popupStack.GetTopPopup() is ChallengeInfoPopup;

                                    // Dismiss the vanilla save confirmation popup cleanly.
                                    if (popupStack != null && popupStack.HasActivePopups)
                                    {
                                        popupStack.PopPopup(true);
                                        uiSw.Restart();
                                        while (popupStack.HasActivePopups && uiSw.Elapsed.TotalSeconds < 5.0)
                                        {
                                            yield return null;
                                        }
                                        yield return null;
                                    }

                                    // Close via native Photo Mode Back button and verify return animation completes cleanly.
                                    editor?.TestClickBack();
                                    uiSw.Restart();
                                    while ((ReplayGifEditorUI.ActiveInstance != null || screenStack.AreAnyScreensTransitioning) &&
                                           uiSw.Elapsed.TotalSeconds < 12.0)
                                    {
                                        yield return null;
                                    }

                                    // Wait for GameOverScreen.FireAllAnimations() to finish re-enabling CanvasGroup interaction
                                    // (exact same return animation as vanilla Photo Mode).
                                    DelegateCanvasGroup gosDelegateCg = GameOverCanvasGroupField?.GetValue(gos) as DelegateCanvasGroup;
                                    CanvasGroup gosCg = gosDelegateCg != null ? gosDelegateCg.CanvasGroup : null;
                                    uiSw.Restart();
                                    while (gosCg != null && (!gosCg.interactable || !gosCg.blocksRaycasts) && uiSw.Elapsed.TotalSeconds < 10.0)
                                    {
                                        yield return null;
                                    }

                                    // Wait 2 frames for cleanup/Destroy.
                                    yield return null;
                                    yield return null;

                                    float posDelta = Vector3.Distance(camPosBefore, gameCamera.transform.position);
                                    Quaternion curRot = gameCamera.transform.rotation;
                                    float qDot = Mathf.Clamp(
                                        Mathf.Abs(camRotBefore.x * curRot.x + camRotBefore.y * curRot.y + camRotBefore.z * curRot.z + camRotBefore.w * curRot.w),
                                        0f,
                                        1f);
                                    float rotDelta = (float)(2.0 * Math.Acos(qDot) * (180.0 / Math.PI));
                                    float orthoDelta = Mathf.Abs(camOrthoBefore - gameCamera.OrthographicSize);
                                    bool leakedCam = GameObject.Find("ReplayGifCaptureCamera") != null ||
                                                     GameObject.Find("ReplayGifOverlayCamera") != null;
                                    bool scoreFormatted = !string.IsNullOrEmpty(lineTwo) && !lineTwo.Contains("{Num}") && !lineTwo.Contains("{Day}");
                                    string vanillaRestoreErr = VerifyPhotoScreenRestoredToVanilla(photoScreen);

                                    if (!scoreFormatted)
                                    {
                                        report.Fail($"GameOverScreen score text was not populated cleanly (got '{lineTwo}').");
                                    }
                                    else if (replayY <= photoY)
                                    {
                                        report.Fail($"Replay button should be above Photo button (replayY={replayY:F2} <= photoY={photoY:F2}).");
                                    }
                                    else if (!spriteOk)
                                    {
                                        report.Fail("Replay button did not use movie/GIF sprite from PauseScreen._movieButton.");
                                    }
                                    else if (layoutErr != null)
                                    {
                                        report.Fail($"Replay Photo-Mode UI layout check failed: {layoutErr}");
                                    }
                                    else if (!enteredGenerating || !spinnerActive)
                                    {
                                        report.Fail($"Action button did not enter loading state (generating={enteredGenerating}, spinnerActive={spinnerActive}).");
                                    }
                                    else if (!uiRenderOk)
                                    {
                                        report.Fail($"Replay Photo-Mode GIF generation failed: {uiResult?.ErrorMessage ?? "null result"}.");
                                    }
                                    else if (!popupShown)
                                    {
                                        report.Fail("Vanilla ChallengeInfoPopup confirmation did not appear after GIF generation.");
                                    }
                                    else if (ReplayGifEditorUI.ActiveInstance != null)
                                    {
                                        report.Fail("ReplayGifEditorUI.ActiveInstance remained non-null after Back click.");
                                    }
                                    else if (posDelta > 0.01f || rotDelta > 0.05f || orthoDelta > 0.01f)
                                    {
                                        report.Fail($"GameCamera was NOT restored after closing editor (posDelta={posDelta:F4}, rotDelta={rotDelta:F3}deg, orthoDelta={orthoDelta:F4}).");
                                    }
                                    else if (gosCg != null && (!gosCg.interactable || !gosCg.blocksRaycasts))
                                    {
                                        report.Fail("GameOverScreen CanvasGroup interactable/blocksRaycasts were not restored.");
                                    }
                                    else if (leakedCam)
                                    {
                                        report.Fail("ReplayGifCaptureCamera or ReplayGifOverlayCamera GameObject was leaked after closing editor.");
                                    }
                                    else if (vanillaRestoreErr != null)
                                    {
                                        report.Fail($"Vanilla PhotoScreen restoration check failed: {vanillaRestoreErr}");
                                    }
                                    else
                                    {
                                        report.Pass($"GameOver score='{lineTwo.Replace('\n', ' ')}', Replay button above Photo ({replayY:F1}>{photoY:F1}), Photo-Mode 2-option centered layout & GIF spinner OK, rendered {uiResult.EncodedFrameCount}f w/ text overlay, ChallengeInfoPopup OK, camera & vanilla PhotoScreen restored (rotDelta={rotDelta:F4}deg).");
                                    }
                                }
                            }
                        }
                    }

                    report.DurationSeconds = sw.Elapsed.TotalSeconds;
                    cases.Add(report);
                }
            }
            finally
            {
                if (bgGuard != null)
                {
                    RestoreStartupMenuBackground(bgGuard);
                }

                if (!keepGifs && Directory.Exists(tempDir))
                {
                    try
                    {
                        if (Directory.GetFiles(tempDir).Length == 0 && Directory.GetDirectories(tempDir).Length == 0)
                        {
                            Directory.Delete(tempDir, false);
                        }
                    }
                    catch { }
                }
            }

            int passed = 0;
            int failed = 0;
            for (int i = 0; i < cases.Count; i++)
            {
                if (cases[i].Passed) passed++;
                else failed++;
            }

            extra["passed"] = passed.ToString(CultureInfo.InvariantCulture);
            extra["failed"] = failed.ToString(CultureInfo.InvariantCulture);
            extra["total"] = cases.Count.ToString(CultureInfo.InvariantCulture);

            if (cases.Count == 0)
            {
                done("error", $"No tests matched filter '{filter}'.");
            }
            else if (failed > 0)
            {
                done("fail", $"{passed}/{cases.Count} tests passed ({failed} failed).");
            }
            else
            {
                done("ok", $"ALL {passed}/{cases.Count} tests passed.");
            }
        }

        private IEnumerator GenerateAndRenderMapTestCase(
            string testName,
            IScope appScope,
            string cityName,
            GameMode mode,
            ulong seed,
            int targetDays,
            int resumeAtDay,
            ReplayRenderOptions options,
            string tempDir,
            bool keepGifs,
            List<TestCaseReport> cases,
            Func<RunFixtureMetadata, InspectingReplayEncoder, GifBinaryInfo, string> extraCheck = null)
        {
            var req = new SyntheticRunRequest
            {
                CityName = cityName,
                Mode = mode,
                Seed = seed,
                TargetDays = targetDays,
                MaxFrames = Math.Max(8000, targetDays * 350),
                CaptureResumeAtDay = resumeAtDay,
                ForceExpireAfterTarget = true
            };

            SyntheticRunOutput genOut = null;
            var sw = Stopwatch.StartNew();
            yield return SyntheticRunGenerator.GenerateRunCoroutine(this, appScope, req, o => genOut = o);

            if (genOut == null || !genOut.Succeeded || genOut.Recording == null)
            {
                cases.Add(new TestCaseReport
                {
                    Name = testName,
                    Passed = false,
                    DurationSeconds = sw.Elapsed.TotalSeconds,
                    Details = $"Generation failed for {cityName} ({mode}): {genOut?.ErrorMessage ?? "null"}"
                });
                yield break;
            }

            yield return RunMapRenderTestCase(
                testName, appScope, genOut.Recording, genOut.Metadata, options, tempDir, keepGifs, cases, extraCheck, sw);
        }

        private IEnumerator RunMapRenderTestCase(
            string testName,
            IScope appScope,
            RunRecording recording,
            RunFixtureMetadata meta,
            ReplayRenderOptions options,
            string tempDir,
            bool keepGifs,
            List<TestCaseReport> cases,
            Func<RunFixtureMetadata, InspectingReplayEncoder, GifBinaryInfo, string> extraCheck = null,
            Stopwatch existingSw = null)
        {
            var report = new TestCaseReport { Name = testName };
            Stopwatch sw = existingSw ?? Stopwatch.StartNew();

            if (recording == null || !recording.HasValidReplayData)
            {
                report.Fail("Recording was null or had no valid replay data.");
                report.DurationSeconds = sw.Elapsed.TotalSeconds;
                cases.Add(report);
                yield break;
            }

            string gifPath = Path.Combine(tempDir, $"{testName}.gif");
            using (var tc = new ReplayThemeController(appScope, recording.MapDefinition))
            {
                var inspector = new InspectingReplayEncoder(new GifReplayEncoder(), keepFrameSnapshots: false);
                ReplayRenderResult res = null;

                yield return ReplayEngine.RenderReplayCoroutine(
                    this, appScope, recording, options, tc, inspector,
                    cachedCityPrefab: null, onCityPrefabLoaded: null,
                    isCancelled: () => false, onProgress: null, onComplete: r => res = r);

                if (res == null || !res.Succeeded || res.EncodedBytes == null || res.EncodedBytes.Length == 0)
                {
                    report.Fail($"ReplayEngine failed: {res?.ErrorMessage ?? "null result"}");
                }
                else
                {
                    try
                    {
                        File.WriteAllBytes(gifPath, res.EncodedBytes);
                        GifBinaryInfo gifInfo = InspectGifBytes(res.EncodedBytes);
                        res.DestroyPreviewTextures();

                        string customErr = extraCheck?.Invoke(meta, inspector, gifInfo);

                        if (!gifInfo.ValidHeader || !gifInfo.HasTrailer)
                        {
                            report.Fail($"Invalid GIF structure (header={gifInfo.ValidHeader}, trailer={gifInfo.HasTrailer}).");
                        }
                        else if (gifInfo.FrameCount < 2 || gifInfo.FrameCount != res.EncodedFrameCount)
                        {
                            report.Fail($"Unexpected GIF frame count: decoded={gifInfo.FrameCount}, encoded={res.EncodedFrameCount}.");
                        }
                        else if (inspector.MaxUniqueColorsSampled < 6)
                        {
                            report.Fail($"Rendered frame appears blank/solid (maxUniqueColors={inspector.MaxUniqueColorsSampled}, avgLum={inspector.AverageLuminance:F1}) — GPU rendering may be inactive!");
                        }
                        else if (inspector.FramesWithMotion == 0)
                        {
                            report.Fail("Zero frame-to-frame pixel motion detected across timelapse.");
                        }
                        else if (!string.IsNullOrEmpty(customErr))
                        {
                            report.Fail(customErr);
                        }
                        else
                        {
                            string featStr = meta != null ? $" [{FormatMetadataFeatures(meta)}]" : "";
                            report.Pass($"{recording.CityName} {res.Width}x{res.Height}, {res.EncodedFrameCount}f, {res.EncodedBytes.Length / 1024.0:F0}KB, colors={inspector.MaxUniqueColorsSampled}, motion={inspector.FramesWithMotion}f{featStr}");
                        }
                    }
                    finally
                    {
                        if (!keepGifs)
                        {
                            TryDeleteFile(gifPath);
                        }
                    }
                }
            }

            report.DurationSeconds = sw.Elapsed.TotalSeconds;
            cases.Add(report);
        }

        private IEnumerator ExecuteTestCase(string name, List<TestCaseReport> cases, Action<TestCaseReport> body)
        {
            var report = new TestCaseReport { Name = name };
            var sw = Stopwatch.StartNew();
            try
            {
                body(report);
            }
            catch (Exception ex)
            {
                report.Fail($"Unhandled exception: {ex.GetType().Name}: {ex.Message}");
            }

            report.DurationSeconds = sw.Elapsed.TotalSeconds;
            cases.Add(report);
            yield return null;
        }

        // =====================================================================
        // Helpers: GIF binary inspection, pixel comparison, menu bg guard, IO
        // =====================================================================

        private sealed class MenuBackgroundGuard
        {
            public StartupScreen Startup;
            public CityDefinition BgCity;
            public ViewClient BgViewClient;
            public MenuPlacementDefinition Placement;
            public bool HadBgCityActive;
            public bool HadGridActive;
            public bool HadBackgroundActive;
        }

        private static MenuBackgroundGuard HideStartupMenuBackground(ScreenStack screenStack)
        {
            if (screenStack == null) return null;
            StartupScreen startup = screenStack.GetActiveScreen<StartupScreen>();
            if (startup == null) return null;

            var guard = new MenuBackgroundGuard { Startup = startup };
            try
            {
                startup.StopSimulatingMenuGame();
                startup.StopMenuGameAudio();

                guard.BgCity = startup.BackgroundCityDefinition;
                if (guard.BgCity != null)
                {
                    guard.HadBgCityActive = guard.BgCity.gameObject.activeSelf;
                    guard.BgCity.gameObject.SetActive(false);
                }

                if (StartupMenuGameField?.GetValue(startup) is MotorwaysGame menuGame && menuGame.Scope != null)
                {
                    guard.BgViewClient = menuGame.Scope.Get<ViewClient>();
                    guard.BgViewClient?.SetAllGameObjectsEnabled(false);
                }

                guard.Placement = StartupMenuPlacementField?.GetValue(startup) as MenuPlacementDefinition;
                if (guard.Placement != null)
                {
                    if (guard.Placement.grid != null)
                    {
                        guard.HadGridActive = guard.Placement.grid.gameObject.activeSelf;
                        guard.Placement.grid.gameObject.SetActive(false);
                    }

                    if (guard.Placement.background != null)
                    {
                        guard.HadBackgroundActive = guard.Placement.background.activeSelf;
                        guard.Placement.background.SetActive(false);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"HideStartupMenuBackground warning: {ex.Message}");
            }

            return guard;
        }

        private static void RestoreStartupMenuBackground(MenuBackgroundGuard guard)
        {
            if (guard == null) return;
            try
            {
                if (guard.BgCity != null) guard.BgCity.gameObject.SetActive(guard.HadBgCityActive);
                guard.BgViewClient?.SetAllGameObjectsEnabled(true);
                if (guard.Placement != null)
                {
                    if (guard.Placement.grid != null) guard.Placement.grid.gameObject.SetActive(guard.HadGridActive);
                    if (guard.Placement.background != null) guard.Placement.background.SetActive(guard.HadBackgroundActive);
                }
            }
            catch { }
        }

        private static bool VerifyReplayButtonHasGifSprite(GameOverScreen gos)
        {
            if (gos == null) return false;
            foreach (Image img in gos.GetComponentsInChildren<Image>(true))
            {
                if (img == null || img.sprite == null) continue;
                Transform t = img.transform;
                while (t != null)
                {
                    if (t.name == "ReplayGifButton" || t.name == "ReplayGifButtonAnchor")
                    {
                        if (img.sprite.name.IndexOf("Gif", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            img.sprite.name.IndexOf("Movie", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return true;
                        }
                        break;
                    }
                    t = t.parent;
                }
            }

            return false;
        }

        private static string VerifyReplayPhotoModeLayout(PhotoScreen photoScreen, ScreenStack screenStack)
        {
            if (photoScreen == null)
            {
                return "AttachedPhotoScreen was null.";
            }

            GameObject pinAnchor = AccessTools.Field(typeof(OverlayBaseScreen), "_pinButtonAnchor")?.GetValue(photoScreen) as GameObject;
            GameObject titleAnchor = AccessTools.Field(typeof(OverlayBaseScreen), "_titleButtonAnchor")?.GetValue(photoScreen) as GameObject;
            GameObject frameAnchor = AccessTools.Field(typeof(OverlayBaseScreen), "_frameButtonAnchor")?.GetValue(photoScreen) as GameObject;
            SymbolOptionButton frameOpt = AccessTools.Field(typeof(OverlayBaseScreen), "_frameOptionButton")?.GetValue(photoScreen) as SymbolOptionButton;
            CanvasGroup frameGroup = AccessTools.Field(typeof(OverlayBaseScreen), "_frameCanvasGroup")?.GetValue(photoScreen) as CanvasGroup;
            TouchButton actionBtn = AccessTools.Field(typeof(OverlayBaseScreen), "_takePhotoButton")?.GetValue(photoScreen) as TouchButton;

            if (pinAnchor == null || !pinAnchor.activeInHierarchy)
            {
                return "PinButtonAnchor is not active.";
            }

            if (titleAnchor == null || !titleAnchor.activeInHierarchy)
            {
                return "TitleButtonAnchor is not active.";
            }

            if (frameAnchor != null && frameAnchor.activeSelf)
            {
                return "FrameButtonAnchor should be inactive in Replay GIF mode.";
            }

            if (frameOpt != null && frameOpt.gameObject.activeSelf)
            {
                return "FrameCycleButton should be inactive in Replay GIF mode.";
            }

            if (frameGroup != null)
            {
                for (int i = 0; i < frameGroup.transform.childCount; i++)
                {
                    Transform child = frameGroup.transform.GetChild(i);
                    if (child != null && child.gameObject.activeSelf)
                    {
                        return $"Decorative frame child '{child.name}' should not be active in Replay GIF mode.";
                    }
                }
            }

            // Verify the 2 remaining toolbar options are vertically centered around their parent layout center.
            if (pinAnchor.transform is RectTransform pinRect &&
                titleAnchor.transform is RectTransform titleRect &&
                pinAnchor.transform.parent is RectTransform layoutRect)
            {
                float parentCenterY = layoutRect.TransformPoint(layoutRect.rect.center).y;
                float midpointY = (pinRect.position.y + titleRect.position.y) * 0.5f;
                float offsetY = Mathf.Abs(midpointY - parentCenterY);
                if (offsetY > 0.5f)
                {
                    return $"2 toolbar options are not vertically centered (midpointY={midpointY:F2}, parentCenterY={parentCenterY:F2}, offset={offsetY:F2}).";
                }
            }

            if (actionBtn == null)
            {
                return "PhotomodeCameraButton (_takePhotoButton) is null.";
            }

            Transform symT = actionBtn.transform.Find("Symbol");
            Image symImg = symT != null ? symT.GetComponent<Image>() : null;
            Sprite expectedGifSprite = GameOverReplayButtonManager.ResolveMovieIconSprite(screenStack);
            if (symImg == null || symImg.sprite == null)
            {
                return "Right-side action button Symbol image or sprite is null.";
            }

            if (expectedGifSprite != null && symImg.sprite != expectedGifSprite)
            {
                return $"Right-side action button Symbol sprite was '{symImg.sprite.name}', expected '{expectedGifSprite.name}'.";
            }

            return null;
        }

        private static bool VerifyLoadingSpinnerActive(PhotoScreen photoScreen)
        {
            if (photoScreen == null) return false;
            TouchButton actionBtn = AccessTools.Field(typeof(OverlayBaseScreen), "_takePhotoButton")?.GetValue(photoScreen) as TouchButton;
            if (actionBtn == null) return false;

            Transform spinnerT = actionBtn.transform.Find("ReplayGifLoadingSpinner");
            if (spinnerT == null || !spinnerT.gameObject.activeInHierarchy) return false;

            Animator anim = spinnerT.GetComponent<Animator>();
            Image img = spinnerT.GetComponent<Image>();
            return anim != null && anim.GetBool(Animator.StringToHash("Loading")) && img != null && img.sprite != null;
        }

        private static string VerifyPhotoScreenRestoredToVanilla(PhotoScreen photoScreen)
        {
            if (photoScreen == null)
            {
                return null;
            }

            TouchButton actionBtn = AccessTools.Field(typeof(OverlayBaseScreen), "_takePhotoButton")?.GetValue(photoScreen) as TouchButton;
            if (actionBtn != null)
            {
                Transform symT = actionBtn.transform.Find("Symbol");
                Image symImg = symT != null ? symT.GetComponent<Image>() : null;
                if (symImg == null || symImg.sprite == null || symImg.sprite.name.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return $"PhotoScreen Symbol sprite was not restored to camera icon (got '{symImg?.sprite?.name ?? "null"}').";
                }

                if (actionBtn.transform.Find("ReplayGifLoadingSpinner") != null)
                {
                    return "ReplayGifLoadingSpinner was not cleaned up on PhotoScreen exit.";
                }
            }

            SymbolOptionButton frameOpt = AccessTools.Field(typeof(OverlayBaseScreen), "_frameOptionButton")?.GetValue(photoScreen) as SymbolOptionButton;
            if (frameOpt != null && !frameOpt.gameObject.activeSelf)
            {
                return "FrameCycleButton was not restored active for vanilla Photo Mode.";
            }

            return null;
        }

        private static void CheckAllStaticFieldsNonNull(Type type, List<string> missing)
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            foreach (FieldInfo f in type.GetFields(flags))
            {
                if (f.FieldType == typeof(FieldInfo) || f.FieldType == typeof(MethodInfo))
                {
                    if (f.GetValue(null) == null)
                    {
                        missing.Add($"{type.Name}.{f.Name}");
                    }
                }
            }
        }

        private static MapDefinition FindPreferredMap(MapLibrary library, string[] preferredNames, Func<MapDefinition, bool> predicate)
        {
            for (int i = 0; i < preferredNames.Length; i++)
            {
                MapDefinition m = library.GetMapByName(preferredNames[i]);
                if (m != null && predicate(m)) return m;
            }

            foreach (MapDefinition m in library.Maps)
            {
                if (m != null && predicate(m)) return m;
            }

            return null;
        }

        private static int CountMaxFramePixelDiff(List<Color32[]> aFrames, List<Color32[]> bFrames)
        {
            if (aFrames == null || bFrames == null) return 0;
            int count = Math.Min(aFrames.Count, bFrames.Count);
            int maxDiff = 0;
            for (int f = 0; f < count; f++)
            {
                Color32[] a = aFrames[f];
                Color32[] b = bFrames[f];
                if (a == null || b == null || a.Length != b.Length) continue;
                int diff = 0;
                for (int i = 0; i < a.Length; i++)
                {
                    int dr = Math.Abs(a[i].r - b[i].r);
                    int dg = Math.Abs(a[i].g - b[i].g);
                    int db = Math.Abs(a[i].b - b[i].b);
                    if (dr + dg + db > 24)
                    {
                        diff++;
                    }
                }

                if (diff > maxDiff) maxDiff = diff;
            }

            return maxDiff;
        }

        private struct GifBinaryInfo
        {
            public bool ValidHeader;
            public bool HasTrailer;
            public int Width;
            public int Height;
            public int FrameCount;
        }

        private static GifBinaryInfo InspectGifBytes(byte[] bytes)
        {
            var info = new GifBinaryInfo();
            if (bytes == null || bytes.Length < 14) return info;

            info.ValidHeader = bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' &&
                               bytes[3] == (byte)'8' && (bytes[4] == (byte)'9' || bytes[4] == (byte)'7') &&
                               bytes[5] == (byte)'a';
            info.HasTrailer = bytes[bytes.Length - 1] == 0x3B;
            info.Width = bytes[6] | (bytes[7] << 8);
            info.Height = bytes[8] | (bytes[9] << 8);

            if (!info.ValidHeader) return info;

            // Walk GIF blocks accurately to count Image Descriptor (0x2C) frames.
            int pos = 13;
            byte packed = bytes[10];
            if ((packed & 0x80) != 0)
            {
                int gctSize = 3 * (1 << ((packed & 0x07) + 1));
                pos += gctSize;
            }

            while (pos < bytes.Length)
            {
                byte intro = bytes[pos++];
                if (intro == 0x3B) break; // Trailer
                if (intro == 0x21) // Extension
                {
                    if (pos >= bytes.Length) break;
                    pos++; // label
                    while (pos < bytes.Length)
                    {
                        int subLen = bytes[pos++];
                        if (subLen == 0) break;
                        pos += subLen;
                    }
                }
                else if (intro == 0x2C) // Image Descriptor
                {
                    info.FrameCount++;
                    if (pos + 9 > bytes.Length) break;
                    byte imgPacked = bytes[pos + 8];
                    pos += 9;
                    if ((imgPacked & 0x80) != 0)
                    {
                        int lctSize = 3 * (1 << ((imgPacked & 0x07) + 1));
                        pos += lctSize;
                    }

                    if (pos >= bytes.Length) break;
                    pos++; // LZW min code size
                    while (pos < bytes.Length)
                    {
                        int subLen = bytes[pos++];
                        if (subLen == 0) break;
                        pos += subLen;
                    }
                }
                else
                {
                    break;
                }
            }

            return info;
        }

        private static string FormatMetadataFeatures(RunFixtureMetadata m)
        {
            if (m == null) return "";
            return $"Day={m.FinalDay} Score={m.FinalScore} Roads={m.RoadEdits} Del={m.RoadDeletions} " +
                   $"Br={m.BridgesBuilt} Tun={m.TunnelsBuilt} Mw={m.MotorwaysBuilt} Rb={m.RoundaboutsBuilt} " +
                   $"TL={m.TrafficLightsBuilt} Trains={m.TrainsSeen} Boats={m.BoatsSeen} Overflows={m.OvercrowdingEventsSeen} GO={m.ReachedGameOver}";
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch { }
        }

        private static void AddFailedCase(List<TestCaseReport> cases, string name, string reason)
        {
            var r = new TestCaseReport { Name = name };
            r.Fail(reason);
            cases.Add(r);
        }

        private string GetJob(string key, string fallback) =>
            _job != null && _job.TryGetValue(key, out string val) && !string.IsNullOrEmpty(val) ? val : fallback;

        private int GetJobInt(string key, int fallback) =>
            int.TryParse(GetJob(key, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        private ulong GetJobUlong(string key, ulong fallback) =>
            ulong.TryParse(GetJob(key, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong v) ? v : fallback;

        private float GetJobFloat(string key, float fallback) =>
            float.TryParse(GetJob(key, ""), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;

        private bool GetJobBool(string key, bool fallback)
        {
            string s = GetJob(key, "");
            if (string.IsNullOrEmpty(s)) return fallback;
            return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";
        }

        private static ReplaySpeedPreset ParseSpeed(string s)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "25":
                case "25x":
                case "slow":
                    return ReplaySpeedPreset.Slow25x;
                case "200":
                case "200x":
                case "fast":
                    return ReplaySpeedPreset.Fast200x;
                default:
                    return ReplaySpeedPreset.Medium75x;
            }
        }

        private static ReplayPipMode ParsePips(string s)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "none":
                    return ReplayPipMode.None;
                case "overflow":
                case "overflowonly":
                    return ReplayPipMode.OverflowOnly;
                default:
                    return ReplayPipMode.All;
            }
        }

        private static ReplayThemeChoice ParseTheme(string s)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "dark":
                    return ReplayThemeChoice.Dark;
                case "standard":
                case "maps":
                    return ReplayThemeChoice.Standard;
                default:
                    return ReplayThemeChoice.Light;
            }
        }

        private static GameMode ParseGameMode(string s)
        {
            if (Enum.TryParse(s ?? "Normal", ignoreCase: true, out GameMode m))
            {
                return m;
            }

            return GameMode.Normal;
        }

        private static Dictionary<string, string> ReadKeyValueJobFile(string path)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();
                dict[key] = val;
            }

            return dict;
        }

        private void WriteResultFile(
            string command,
            string status,
            string summary,
            double totalSeconds,
            List<TestCaseReport> cases,
            Dictionary<string, string> extra)
        {
            if (string.IsNullOrWhiteSpace(_resultPath))
            {
                return;
            }

            try
            {
                string dir = Path.GetDirectoryName(_resultPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var sb = new StringBuilder(2048);
                sb.Append("{\n");
                sb.Append($"  \"command\": \"{EscapeJson(command)}\",\n");
                sb.Append($"  \"status\": \"{EscapeJson(status)}\",\n");
                sb.Append($"  \"summary\": \"{EscapeJson(summary)}\",\n");
                sb.Append($"  \"durationSeconds\": {totalSeconds.ToString("F2", CultureInfo.InvariantCulture)},\n");

                sb.Append("  \"extra\": {");
                int ei = 0;
                foreach (var kv in extra)
                {
                    if (ei++ > 0) sb.Append(',');
                    sb.Append($"\n    \"{EscapeJson(kv.Key)}\": \"{EscapeJson(kv.Value)}\"");
                }
                sb.Append(ei > 0 ? "\n  },\n" : "},\n");

                sb.Append("  \"cases\": [");
                for (int i = 0; i < cases.Count; i++)
                {
                    TestCaseReport c = cases[i];
                    if (c.Passed)
                    {
                        Plugin.Log?.LogInfo($"TestHarness [PASS] {c.Name} ({c.DurationSeconds:F1}s): {c.Details}");
                    }
                    else
                    {
                        Plugin.Log?.LogWarning($"TestHarness [FAIL] {c.Name} ({c.DurationSeconds:F1}s): {c.Details}");
                    }

                    if (i > 0) sb.Append(',');
                    sb.Append("\n    {");
                    sb.Append($"\"name\": \"{EscapeJson(c.Name)}\", ");
                    sb.Append($"\"passed\": {(c.Passed ? "true" : "false")}, ");
                    sb.Append($"\"durationSeconds\": {c.DurationSeconds.ToString("F2", CultureInfo.InvariantCulture)}, ");
                    sb.Append($"\"details\": \"{EscapeJson(c.Details)}\"");
                    sb.Append('}');
                }
                sb.Append(cases.Count > 0 ? "\n  ]\n" : "]\n");
                sb.Append("}\n");

                File.WriteAllText(_resultPath, sb.ToString(), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"TestHarness failed writing result file '{_resultPath}': {ex}");
            }
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.AppendFormat("\\u{0:X4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }

            return sb.ToString();
        }

        private sealed class TestCaseReport
        {
            public string Name;
            public bool Passed;
            public double DurationSeconds;
            public string Details = "";

            public void Pass(string details)
            {
                Passed = true;
                Details = details ?? "";
            }

            public void Fail(string details)
            {
                Passed = false;
                Details = details ?? "";
            }
        }

        /// <summary>
        /// Wraps the real production GifReplayEncoder while sampling rendered frame pixels
        /// for automated non-blank, motion, pip-diff, and theme-luminance assertions.
        /// </summary>
        private sealed class InspectingReplayEncoder : IReplayEncoder
        {
            private readonly IReplayEncoder _inner;
            private readonly bool _keepSnapshots;
            private Color32[] _prevPixels;
            private double _luminanceSum;
            private int _frameCount;

            public int MaxUniqueColorsSampled { get; private set; }
            public int FramesWithMotion { get; private set; }
            public float AverageLuminance => _frameCount > 0 ? (float)(_luminanceSum / _frameCount) : 0f;
            public readonly List<Color32[]> FrameSnapshots = new List<Color32[]>();

            public string FormatName => _inner.FormatName;
            public string FileExtension => _inner.FileExtension;

            public InspectingReplayEncoder(IReplayEncoder inner, bool keepFrameSnapshots)
            {
                _inner = inner;
                _keepSnapshots = keepFrameSnapshots;
            }

            public bool Start(int width, int height, float frameRate) => _inner.Start(width, height, frameRate);

            public bool AddFrame(Texture2D frameTexture)
            {
                if (frameTexture != null)
                {
                    Color32[] pixels = frameTexture.GetPixels32();
                    InspectPixels(pixels);
                }

                return _inner.AddFrame(frameTexture);
            }

            public byte[] Finish() => _inner.Finish();
            public void Dispose() => _inner.Dispose();

            private void InspectPixels(Color32[] pixels)
            {
                if (pixels == null || pixels.Length == 0) return;

                var uniqueQuantized = new HashSet<int>();
                double lumSum = 0.0;
                int stride = Math.Max(1, pixels.Length / 4096);
                int samples = 0;

                for (int i = 0; i < pixels.Length; i += stride)
                {
                    Color32 p = pixels[i];
                    int key = ((p.r >> 3) << 10) | ((p.g >> 3) << 5) | (p.b >> 3);
                    uniqueQuantized.Add(key);
                    lumSum += 0.299 * p.r + 0.587 * p.g + 0.114 * p.b;
                    samples++;
                }

                if (uniqueQuantized.Count > MaxUniqueColorsSampled)
                {
                    MaxUniqueColorsSampled = uniqueQuantized.Count;
                }

                if (samples > 0)
                {
                    _luminanceSum += lumSum / samples;
                    _frameCount++;
                }

                if (_prevPixels != null && _prevPixels.Length == pixels.Length)
                {
                    int changed = 0;
                    for (int i = 0; i < pixels.Length; i += stride)
                    {
                        int d = Math.Abs(pixels[i].r - _prevPixels[i].r) +
                                Math.Abs(pixels[i].g - _prevPixels[i].g) +
                                Math.Abs(pixels[i].b - _prevPixels[i].b);
                        if (d > 24) changed++;
                    }

                    if (changed >= 3)
                    {
                        FramesWithMotion++;
                    }
                }

                _prevPixels = pixels;
                if (_keepSnapshots)
                {
                    FrameSnapshots.Add(pixels);
                }
            }
        }
    }

    // =========================================================================
    // Save / Steam Cloud Isolation & Live Preset Injection Patches (TestHarness)
    // =========================================================================

    [HarmonyPatch(typeof(PersistentStorageService), nameof(PersistentStorageService.Store))]
    internal static class HarnessBlockPersistentStorePatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (TestHarness.IsActive)
            {
                __result = true;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(PersistentStorageService), nameof(PersistentStorageService.Delete))]
    internal static class HarnessBlockPersistentDeletePatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (TestHarness.IsActive)
            {
                __result = true;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(SteamCloud), nameof(SteamCloud.Store))]
    internal static class HarnessBlockSteamCloudStorePatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (TestHarness.IsActive)
            {
                __result = true;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(SteamCloud), nameof(SteamCloud.Delete))]
    internal static class HarnessBlockSteamCloudDeletePatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (TestHarness.IsActive)
            {
                __result = true;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(LocalFileStorage), nameof(LocalFileStorage.Store))]
    internal static class HarnessBlockLocalFileStorePatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (TestHarness.IsActive)
            {
                __result = true;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(LocalFileStorage), nameof(LocalFileStorage.Delete))]
    internal static class HarnessBlockLocalFileDeletePatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (TestHarness.IsActive)
            {
                __result = true;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.TrySave))]
    internal static class HarnessBlockGameTrySavePatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (TestHarness.IsActive)
            {
                __result = false;
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Injects a preset RunRecording into a live GameStarter-launched MotorwaysGame
    /// so 'play' / UI tests can fast-forward a real visible city directly to endgame.
    /// </summary>
    [HarmonyPatch(typeof(MotorwaysGame), "TryLoadSimulationJournal")]
    internal static class HarnessLivePresetJournalPatch
    {
        private static bool Prefix(MotorwaysGame __instance, GameRules rules, ref bool __result)
        {
            if (TestHarness.IsActive &&
                TestHarness.PendingLiveRecording != null &&
                !ReferenceEquals(__instance, ReplayEngine.ActiveReplayGame) &&
                !ReferenceEquals(__instance, SyntheticRunGenerator.ActiveGeneratorGame))
            {
                CityDefinition cityDef = __instance.StartedWithCityDefinition;
                if (cityDef != null)
                {
                    TestHarness.PendingLiveGame = __instance;
                    TestHarness.PendingLiveCityDef = cityDef;
                    __result = ReplayEngine.ScheduleRecordedCommands(
                        __instance,
                        TestHarness.PendingLiveRecording,
                        cityDef,
                        rules,
                        skipInitCity: false);
                    return false;
                }
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(GameplayEventHandler), nameof(GameplayEventHandler.OnDestinationOvercrowded))]
    internal static class HarnessFastForwardNoEarlyGameOverPatch
    {
        private static bool Prefix()
        {
            return !(TestHarness.IsActive && TestHarness.SuppressLiveGameOverDuringFastForward);
        }
    }
}
