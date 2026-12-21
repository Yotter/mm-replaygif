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
        internal static string PendingLiveStartError { get; set; }
        internal static bool SuppressLiveGameOverDuringFastForward { get; set; }
        internal static bool SuppressLiveSetPaused { get; set; }
        internal static bool AllowScheduledCommandInjection { get; set; }
        internal static ISimulation LiveFastForwardSim { get; set; }
        internal static int BlockedExternalCommandCount { get; set; }

        private static readonly FieldInfo StartupMenuGameField = AccessTools.Field(typeof(StartupScreen), "_menuGame");
        private static readonly FieldInfo StartupMenuPlacementField = AccessTools.Field(typeof(StartupScreen), "_menuPlacementDefinition");
        private static readonly FieldInfo SimClockField = AccessTools.Field(typeof(Simulation), "_clock");
        private static readonly FieldInfo SimCommandsField = AccessTools.Field(typeof(Simulation), "_commands");
        private static readonly FieldInfo ViewClientOnFirstFrameField = AccessTools.Field(typeof(ViewClient), "_onFirstFrame");
        private static readonly FieldInfo PlayingBackSimJournalField = AccessTools.Field(typeof(MotorwaysGame), "_playingBackSimJournal");
        private static readonly FieldInfo GameOverCanvasGroupField = AccessTools.Field(typeof(BaseScalingScreen), "_canvasGroup");
        private static readonly FieldInfo RecorderTrackedSimField = AccessTools.Field(typeof(RunRecorder), "<TrackedSimulation>k__BackingField");
        private static readonly FieldInfo RecorderCachedClockField = AccessTools.Field(typeof(RunRecorder), "_cachedClock");
        private static readonly FieldInfo RecorderCachedClockModelField = AccessTools.Field(typeof(RunRecorder), "_cachedClockModel");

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

            // Wait cleanly for AppRuntime, ScreenStack, MapDatabase, and MainMenu to finish transitioning in.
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

            for (int i = 0; i < 15; i++)
            {
                yield return null;
            }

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
        // Command: render (on-the-spot GIF generation from a recorded fixture)
        // =====================================================================

        private IEnumerator RunRenderJob(
            IScope appScope,
            ScreenStack screenStack,
            MapLibrary library,
            Dictionary<string, string> extra,
            Action<string, string> done)
        {
            string fixturePath = GetJob("fixture", "");
            string outGifPath = GetJob("out", "");

            if (string.IsNullOrWhiteSpace(outGifPath))
            {
                done("error", "Missing 'out' path for render command.");
                yield break;
            }

            if (string.IsNullOrWhiteSpace(fixturePath) || !File.Exists(fixturePath))
            {
                done("error", $"Fixture file not found: '{fixturePath}'.");
                yield break;
            }

            RunRecording recording = ReplayFixtureIO.Load(fixturePath, library, out _);
            if (recording == null || !recording.HasValidReplayData)
            {
                done("error", "Loaded recording has no valid replay data.");
                yield break;
            }

            var options = new ReplayRenderOptions
            {
                ShowPins = GetJobBool("pins", true),
                MaxCaptureDimension = GetJobInt("max_dim", ReplayRenderOptions.DefaultMaxCaptureDimension)
            };

            MenuBackgroundGuard bgGuard = HideStartupMenuBackground(screenStack);
            try
            {
                var inspector = new InspectingReplayEncoder(new GifReplayEncoder(), keepFrameSnapshots: false);
                ReplayRenderResult renderResult = null;

                var sw = Stopwatch.StartNew();
                yield return ReplayEngine.RenderReplayCoroutine(
                    this,
                    appScope,
                    recording,
                    options,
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

                done("ok",
                    $"Rendered {recording.CityName} ({options.SpeedMultiplier:0}x, pins={(options.ShowPins ? "on" : "off")}, theme={renderResult.AppliedThemeName}) -> " +
                    $"{renderResult.Width}x{renderResult.Height}, {renderResult.EncodedFrameCount} frames, " +
                    $"{renderResult.EncodedBytes.Length / 1024.0:F1} KB in {sw.Elapsed.TotalSeconds:F1}s.");
            }
            finally
            {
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
            string state = GetJob("state", "gameover").ToLowerInvariant(); // before-gameover | gameover | editor

            if (string.IsNullOrWhiteSpace(fixturePath) || !File.Exists(fixturePath))
            {
                done("error", $"Fixture file not found: '{fixturePath}'.");
                yield break;
            }

            Plugin.Log?.LogInfo($"TestHarness [play]: Loading fixture '{fixturePath}'...");
            RunRecording recording = ReplayFixtureIO.Load(fixturePath, library, out _);

            if (recording == null || recording.MapDefinition == null || !recording.HasValidReplayData)
            {
                done("error", "Recording fixture is invalid or map not found.");
                yield break;
            }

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

            done("ok", $"Loaded live {recording.CityName} fixture into state '{state}' (save & leaderboard isolation ACTIVE).");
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

            var preStartSw = Stopwatch.StartNew();
            while (screenStack.AreAnyScreensTransitioning && preStartSw.Elapsed.TotalSeconds < 15.0)
            {
                yield return null;
            }

            PendingLiveRecording = recording;
            PendingLiveGame = null;
            PendingLiveCityDef = null;
            PendingLiveStartError = null;
            BlockedExternalCommandCount = 0;
            SuppressLiveGameOverDuringFastForward = true;
            SuppressLiveSetPaused = true;

            var starter = new GameStarter(this);
            if (!starter.StartFromMapDefinition(mapDef, recording.StartedMode, 0f, false, false))
            {
                PendingLiveRecording = null;
                PendingLiveStartError = null;
                SuppressLiveGameOverDuringFastForward = false;
                SuppressLiveSetPaused = false;
                onDone(false, $"GameStarter failed to load map '{mapDef.cityName}'.");
                yield break;
            }

            var loadSw = Stopwatch.StartNew();
            while (!starter.CanStart && loadSw.Elapsed.TotalSeconds < 25.0)
            {
                yield return null;
            }

            bool started = false;
            Exception startException = null;
            if (starter.CanStart)
            {
                try
                {
                    started = starter.Start(screenStack, appScope);
                }
                catch (Exception ex)
                {
                    startException = ex;
                }
            }

            string startError = PendingLiveStartError;
            if (startException != null || !started || !string.IsNullOrEmpty(startError))
            {
                PendingLiveRecording = null;
                PendingLiveGame = null;
                PendingLiveCityDef = null;
                PendingLiveStartError = null;
                SuppressLiveGameOverDuringFastForward = false;
                SuppressLiveSetPaused = false;
                string err = startException != null
                    ? $"GameStarter.Start threw: {startException.Message}"
                    : (!string.IsNullOrEmpty(startError) ? startError : "GameStarter timed out or failed to start.");
                if (startException != null)
                {
                    Plugin.Log?.LogError($"TestHarness: {err}\n{startException}");
                }

                onDone(false, err);
                yield break;
            }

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
            PendingLiveStartError = null;

            if (liveGame == null)
            {
                SuppressLiveGameOverDuringFastForward = false;
                SuppressLiveSetPaused = false;
                LiveFastForwardSim = null;
                onDone(false, "Timed out waiting for live GameContainerScreen to initialize.");
                yield break;
            }

            ISimulation sim = liveGame.Simulation;
            LiveFastForwardSim = sim;
            Clock simClock = SimClockField?.GetValue(sim) as Clock;
            ClockModel clockModel = sim.GetModel<ClockModel>();
            SimulationConstantsData simConstants = liveGame.Scope.Get<SimulationConstantsData>();
            ViewClient viewClient = liveGame.Scope.Get<ViewClient>();

            container.SetGameSuspended(true);
            viewClient?.SetAllGameObjectsEnabled(false);
            if (!recording.StartedFromSavedGame)
            {
                sim.IsPaused = false;
            }

            // Avoid wasting CPU re-recording commands during fast-forward; recording is reloaded below.
            RunRecorder.Clear();
            PlayingBackSimJournalField?.SetValue(liveGame, true);
            int queuedBeforeFf = (SimCommandsField?.GetValue(sim) as List<Command>)?.Count ?? -1;
            Plugin.Log?.LogInfo(
                $"TestHarness [play]: Fast-forward starting at frame={simClock?.FrameCount}, " +
                $"simTime={(clockModel != null ? (double)clockModel.Time : 0):F2}s, " +
                $"isPaused={sim.IsPaused}, queuedCommands={queuedBeforeFf}, targetFrame={Math.Max(recording.InitialFrameCount + 5, recording.FinalFrameCount - (wantBeforeGameOver ? 15 : 2))}.");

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

                try
                {
                    sim.Step();
                }
                catch (Exception stepEx)
                {
                    SuppressLiveGameOverDuringFastForward = false;
                    SuppressLiveSetPaused = false;
                    LiveFastForwardSim = null;
                    string msg = $"Simulation.Step() threw at frame={simClock?.FrameCount}, simTime={(clockModel != null ? (double)clockModel.Time : 0):F2}s: {stepEx.Message}";
                    Plugin.Log?.LogError($"TestHarness [play]: {msg}\n{stepEx}");
                    onDone(false, msg);
                    yield break;
                }

                safety++;

                if ((safety % 50000) == 0)
                {
                    int remCmds = (SimCommandsField?.GetValue(sim) as List<Command>)?.Count ?? -1;
                    Plugin.Log?.LogInfo(
                        $"TestHarness [play] progress: frame={simClock?.FrameCount}/{targetFrame}, " +
                        $"simTime={(clockModel != null ? (double)clockModel.Time : 0):F2}s, " +
                        $"isPaused={sim.IsPaused}, remainingCmds={remCmds}.");
                }

                if ((safety & 255) == 0 && ffSliceSw.ElapsedMilliseconds >= 80)
                {
                    yield return null;
                    ffSliceSw.Restart();
                }
            }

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

            UpgradeDatabaseModel upgrades = sim.GetModel<UpgradeDatabaseModel>();
            int prevChoicesMade = upgrades != null ? upgrades.numChoicesMade : 0;
            int pendingUpgrades = upgrades?.pendingUpgradeChoices != null ? upgrades.pendingUpgradeChoices.Count : 0;
            if (upgrades != null && upgrades.numChoicesMade < 0)
            {
                upgrades.numChoicesMade = 0;
            }

            SuppressLiveGameOverDuringFastForward = false;
            SuppressLiveSetPaused = false;
            LiveFastForwardSim = null;
            if (BlockedExternalCommandCount > 0)
            {
                Plugin.Log?.LogInfo($"TestHarness [play]: Suppressed {BlockedExternalCommandCount} external simulation command(s) during startup/fast-forward.");
                BlockedExternalCommandCount = 0;
            }

            if (wantBeforeGameOver)
            {
                PlayingBackSimJournalField?.SetValue(liveGame, false);
                ClearScheduledSimulationCommands(sim);

                GameUIScreen gameUi = liveGame.Scope.Get<GameUIScreen>();
                if (gameUi != null)
                {
                    gameUi.OnPausePressed();
                    sim.Step();
                }
                else
                {
                    sim.IsPaused = true;
                }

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

            RunRecorder.LoadExternalRecording(recording);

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

            recording.IsFinalized = true;
            RunRecorder.LoadExternalRecording(recording);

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

                float settle = 0f;
                while (settle < 0.4f)
                {
                    settle += Time.unscaledDeltaTime;
                    yield return null;
                }
            }

            onDone(true, null);
        }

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
        // Command: suite (Automated End-to-End Test Suite)
        // =====================================================================

        private IEnumerator RunSuiteJob(
            IScope appScope,
            ScreenStack screenStack,
            MapLibrary library,
            List<TestCaseReport> cases,
            Dictionary<string, string> extra,
            Action<string, string> done)
        {
            string fixturePath = GetJob("fixture", "");
            string filter = GetJob("filter", "").Trim().ToLowerInvariant();
            bool keepGifs = GetJobBool("keep_gifs", false);
            string tempDir = GetJob("temp_dir", Path.Combine(Path.GetTempPath(), "ReplayGifTestSuite"));
            int maxDim = GetJobInt("max_dim", 480);

            if (string.IsNullOrWhiteSpace(fixturePath) || !File.Exists(fixturePath))
            {
                done("error", $"Fixture file not found: '{fixturePath}'.");
                yield break;
            }

            if (!Directory.Exists(tempDir))
            {
                Directory.CreateDirectory(tempDir);
            }

            bool ShouldRun(string testName) =>
                string.IsNullOrEmpty(filter) || testName.ToLowerInvariant().Contains(filter);

            MenuBackgroundGuard bgGuard = HideStartupMenuBackground(screenStack);
            RunRecording fixtureRecording = ReplayFixtureIO.Load(fixturePath, library, out RunFixtureMetadata fixtureMeta);
            if (fixtureRecording == null || !fixtureRecording.HasValidReplayData)
            {
                RestoreStartupMenuBackground(bgGuard);
                done("error", $"Loaded fixture '{fixturePath}' has no valid replay data.");
                yield break;
            }

            // Cache pins-ON frame snapshots across Test 4 & Test 5 so long real human runs
            // (100+ days) don't need to be simulated twice identically.
            List<Color32[]> cachedPinsOnSnapshots = null;
            int cachedPinsOnDim = 0;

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
                        CheckAllStaticFieldsNonNull(typeof(TestHarness), missing);

                        if (missing.Count > 0)
                        {
                            report.Fail("Null reflected FieldInfo/MethodInfo: " + string.Join(", ", missing));
                        }
                        else
                        {
                            report.Pass("All reflected FieldInfo/MethodInfo handles across 5 mod classes resolved cleanly.");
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

                // --- 3. Fixture Round-Trip & Recorder Constants ---
                if (ShouldRun("fixture_roundtrip_and_recorder_cap"))
                {
                    yield return ExecuteTestCase("fixture_roundtrip_and_recorder_cap", cases, report =>
                    {
                        var capRec = new RunRecording
                        {
                            CityName = "LosAngeles",
                            InitialSimTime = Fix64.Zero,
                            FinalSimTime = (Fix64)(ReplayRenderOptions.DefaultSpeedMultiplier * 10f)
                        };
                        if (Math.Abs(capRec.EstimateOutputDurationSeconds() - 10f) > 0.05f)
                        {
                            report.Fail($"Duration estimation mismatch: got {capRec.EstimateOutputDurationSeconds():F2}s, expected 10.0s.");
                            return;
                        }

                        int expectedFrames = (int)Math.Ceiling(10f * ReplayRenderOptions.DefaultFrameRate) + 1;
                        if (capRec.EstimateFrameCount() != expectedFrames)
                        {
                            report.Fail($"Frame estimation mismatch: got {capRec.EstimateFrameCount()}, expected {expectedFrames}.");
                            return;
                        }

                        string tmpFix = Path.Combine(tempDir, "roundtrip_test.mmreplay");
                        try
                        {
                            ReplayFixtureIO.Save(tmpFix, fixtureRecording, fixtureMeta);
                            RunRecording reloaded = ReplayFixtureIO.Load(tmpFix, library, out _);

                            if (reloaded.CityName != fixtureRecording.CityName ||
                                reloaded.StartedMode != fixtureRecording.StartedMode ||
                                reloaded.InitialFrameCount != fixtureRecording.InitialFrameCount ||
                                reloaded.FinalFrameCount != fixtureRecording.FinalFrameCount ||
                                reloaded.FinalSimTime.RawValue != fixtureRecording.FinalSimTime.RawValue ||
                                reloaded.Commands.Count != fixtureRecording.Commands.Count)
                            {
                                report.Fail("Reloaded .mmreplay header/command count differed from original.");
                                return;
                            }

                            for (int i = 0; i < reloaded.Commands.Count; i++)
                            {
                                var a = fixtureRecording.Commands[i];
                                var b = reloaded.Commands[i];
                                if (a.FrameIndex != b.FrameIndex || a.TypeName != b.TypeName || a.Data.Length != b.Data.Length)
                                {
                                    report.Fail($"Command #{i} differed after .mmreplay round-trip.");
                                    return;
                                }
                            }

                            report.Pass($"Lossless .mmreplay round-trip ({reloaded.Commands.Count} cmds, {reloaded.InGameDurationSeconds:F0}s sim) + {ReplayRenderOptions.DefaultSpeedMultiplier:0}x constant math OK.");
                        }
                        finally
                        {
                            TryDeleteFile(tmpFix);
                        }
                    });
                }

                // --- 4. Core Render, Motion & Building-Spawn / Overcrowd Pulse Suppression ---
                if (ShouldRun("replay_render_motion_and_pulse_suppression"))
                {
                    var report = new TestCaseReport { Name = "replay_render_motion_and_pulse_suppression" };
                    var sw = Stopwatch.StartNew();

                    var options = new ReplayRenderOptions
                    {
                        ShowPins = true,
                        MaxCaptureDimension = maxDim
                    };

                    bool needSnapshots = ShouldRun("pins_toggle_and_upgrade_visuals");
                    var inspector = new InspectingReplayEncoder(new GifReplayEncoder(), keepFrameSnapshots: needSnapshots);
                    ReplayRenderResult renderResult = null;
                    yield return ReplayEngine.RenderReplayCoroutine(
                        this,
                        appScope,
                        fixtureRecording,
                        options,
                        inspector,
                        cachedCityPrefab: null,
                        onCityPrefabLoaded: null,
                        isCancelled: () => false,
                        onProgress: null,
                        onComplete: r => renderResult = r);

                    if (renderResult == null || !renderResult.Succeeded || renderResult.EncodedBytes == null)
                    {
                        report.Fail($"ReplayEngine failed: {renderResult?.ErrorMessage ?? "null result"}");
                    }
                    else
                    {
                        if (needSnapshots)
                        {
                            cachedPinsOnSnapshots = inspector.FrameSnapshots;
                            cachedPinsOnDim = options.MaxCaptureDimension;
                        }

                        string gifPath = Path.Combine(tempDir, "replay_render_pins_on.gif");
                        try
                        {
                            File.WriteAllBytes(gifPath, renderResult.EncodedBytes);
                            GifBinaryInfo gif = InspectGifBytes(renderResult.EncodedBytes);
                            int minExpectedMotion = Math.Max(1, renderResult.EncodedFrameCount / 4);

                            if (!gif.ValidHeader || !gif.HasTrailer)
                            {
                                report.Fail("Encoded GIF failed binary header/trailer validation.");
                            }
                            else if (gif.FrameCount != renderResult.EncodedFrameCount || gif.FrameCount < 3)
                            {
                                report.Fail($"GIF frame count mismatch: decoded={gif.FrameCount}, reported={renderResult.EncodedFrameCount}.");
                            }
                            else if (inspector.MaxUniqueColorsSampled < 12)
                            {
                                report.Fail($"Rendered image appears blank/flat (only {inspector.MaxUniqueColorsSampled} unique colors).");
                            }
                            else if (inspector.FramesWithMotion < minExpectedMotion)
                            {
                                report.Fail($"Rendered GIF lacked expected motion ({inspector.FramesWithMotion}/{renderResult.EncodedFrameCount} moving frames).");
                            }
                            else if (renderResult.SuppressedPulseAlertCount <= 0)
                            {
                                report.Fail("Expected building-spawn / overcrowd pulse suppression to trigger at least once during full run replay.");
                            }
                            else if (renderResult.ActivePulseViewsSeenDuringRender > 0)
                            {
                                report.Fail($"Saw {renderResult.ActivePulseViewsSeenDuringRender} active AlertView/IndicatorEchoView pulse(s) leak during replay.");
                            }
                            else
                            {
                                report.Pass(
                                    $"{fixtureRecording.CityName} {gif.Width}x{gif.Height}, {gif.FrameCount}f ({options.SpeedMultiplier:0}x), " +
                                    $"{renderResult.EncodedBytes.Length / 1024.0:F0}KB, colors={inspector.MaxUniqueColorsSampled}, " +
                                    $"motion={inspector.FramesWithMotion}f, suppressedPulses={renderResult.SuppressedPulseAlertCount} (0 leaked).");
                            }
                        }
                        finally
                        {
                            renderResult.DestroyPreviewTextures();
                            if (!keepGifs) TryDeleteFile(gifPath);
                        }
                    }

                    report.DurationSeconds = sw.Elapsed.TotalSeconds;
                    cases.Add(report);
                }

                // --- 5. Pins Toggle (ON vs OFF) & Upgrade Visuals (Motorway Numbers / Interaction Circles) ---
                if (ShouldRun("pins_toggle_and_upgrade_visuals"))
                {
                    var report = new TestCaseReport { Name = "pins_toggle_and_upgrade_visuals" };
                    var sw = Stopwatch.StartNew();

                    int targetDim = cachedPinsOnSnapshots != null ? cachedPinsOnDim : maxDim;
                    List<Color32[]> pinsOnSnapshots = cachedPinsOnSnapshots;
                    List<Color32[]> pinsOffSnapshots = null;
                    int exposedUpgradesOff = 0;
                    int restoredLayersOff = 0;
                    bool hadMotorwaysOff = false;
                    int leakedPulsesOff = 0;
                    string err = null;

                    if (pinsOnSnapshots == null)
                    {
                        var onOpts = new ReplayRenderOptions { ShowPins = true, MaxCaptureDimension = targetDim };
                        var onInspector = new InspectingReplayEncoder(new GifReplayEncoder(), keepFrameSnapshots: true);
                        ReplayRenderResult onRes = null;
                        yield return ReplayEngine.RenderReplayCoroutine(
                            this, appScope, fixtureRecording, onOpts, onInspector,
                            cachedCityPrefab: null, onCityPrefabLoaded: null,
                            isCancelled: () => false, onProgress: null, onComplete: r => onRes = r);

                        if (onRes == null || !onRes.Succeeded)
                        {
                            err = $"Render with ShowPins=true failed: {onRes?.ErrorMessage}";
                        }
                        else
                        {
                            pinsOnSnapshots = onInspector.FrameSnapshots;
                            if (keepGifs) File.WriteAllBytes(Path.Combine(tempDir, "pins_on.gif"), onRes.EncodedBytes);
                            onRes.DestroyPreviewTextures();
                        }
                    }

                    if (err == null)
                    {
                        var offOpts = new ReplayRenderOptions { ShowPins = false, MaxCaptureDimension = targetDim };
                        var offInspector = new InspectingReplayEncoder(new GifReplayEncoder(), keepFrameSnapshots: true);
                        ReplayRenderResult offRes = null;
                        yield return ReplayEngine.RenderReplayCoroutine(
                            this, appScope, fixtureRecording, offOpts, offInspector,
                            cachedCityPrefab: null, onCityPrefabLoaded: null,
                            isCancelled: () => false, onProgress: null, onComplete: r => offRes = r);

                        if (offRes == null || !offRes.Succeeded)
                        {
                            err = $"Render with ShowPins=false failed: {offRes?.ErrorMessage}";
                        }
                        else
                        {
                            pinsOffSnapshots = offInspector.FrameSnapshots;
                            exposedUpgradesOff = offRes.ExposedUpgradeVisualLayerCount;
                            restoredLayersOff = offRes.RestoredLayerCount;
                            hadMotorwaysOff = offRes.HadActiveMotorwayHandles;
                            leakedPulsesOff = offRes.ActivePulseViewsSeenDuringRender;
                            if (keepGifs) File.WriteAllBytes(Path.Combine(tempDir, "pins_off.gif"), offRes.EncodedBytes);
                            offRes.DestroyPreviewTextures();
                        }
                    }

                    if (err != null)
                    {
                        report.Fail(err);
                    }
                    else
                    {
                        int maxDiff = CountMaxFramePixelDiff(pinsOnSnapshots, pinsOffSnapshots);
                        if (maxDiff < 15)
                        {
                            report.Fail($"Pins ON vs OFF produced virtually identical frames (maxDiff={maxDiff}px).");
                        }
                        else if (exposedUpgradesOff <= 0)
                        {
                            report.Fail("Expected upgrade visual layers (motorway numbers / interaction circles) to be exposed with Pins OFF.");
                        }
                        else if (restoredLayersOff < exposedUpgradesOff)
                        {
                            report.Fail($"Layer restoration mismatch: exposed={exposedUpgradesOff}, restored={restoredLayersOff}.");
                        }
                        else if (leakedPulsesOff > 0)
                        {
                            report.Fail($"Saw {leakedPulsesOff} active pulse view(s) with Pins OFF.");
                        }
                        else
                        {
                            report.Pass($"Pins ON-vs-OFF maxDiff={maxDiff}px, upgrade visuals exposed={exposedUpgradesOff}/restored={restoredLayersOff} (mwHandles={hadMotorwaysOff}), 0 leaked pulses.");
                        }
                    }

                    report.DurationSeconds = sw.Elapsed.TotalSeconds;
                    cases.Add(report);
                }

                // --- 6. AssetBundle Double-Reload Safety ---
                if (ShouldRun("edge_assetbundle_reload_twice"))
                {
                    var report = new TestCaseReport { Name = "edge_assetbundle_reload_twice" };
                    var sw = Stopwatch.StartNew();

                    // Exercise two consecutive fresh AssetBundle load -> instantiate -> theme -> unload
                    // cycles via ReplayEngine, cancelling cleanly after 2 rendered frames each pass.
                    bool ok1 = false;
                    bool ok2 = false;
                    string err = null;
                    var opts = new ReplayRenderOptions { ShowPins = false, MaxCaptureDimension = 320 };

                    for (int pass = 0; pass < 2; pass++)
                    {
                        int framesRendered = 0;
                        ReplayRenderResult res = null;
                        yield return ReplayEngine.RenderReplayCoroutine(
                            this,
                            appScope,
                            fixtureRecording,
                            opts,
                            new GifReplayEncoder(),
                            cachedCityPrefab: null, // Force fresh AssetBundle load each pass
                            onCityPrefabLoaded: null,
                            isCancelled: () => framesRendered >= 2,
                            onProgress: (p, msg, tex) =>
                            {
                                if (msg != null && msg.StartsWith("Rendering frame", StringComparison.Ordinal))
                                {
                                    framesRendered++;
                                }
                            },
                            onComplete: r => res = r);

                        bool ok = res != null && res.Cancelled && res.EncodedFrameCount >= 2 && string.IsNullOrEmpty(res.ErrorMessage);
                        res?.DestroyPreviewTextures();
                        if (pass == 0) ok1 = ok;
                        else ok2 = ok;
                        if (!ok)
                        {
                            err = $"Pass {pass + 1} failed: frames={res?.EncodedFrameCount ?? 0}, err={res?.ErrorMessage ?? "null"}";
                            break;
                        }
                    }

                    if (ok1 && ok2)
                    {
                        report.Pass($"Loaded, rendered, cancelled, and unloaded {fixtureRecording.CityName} AssetBundle cleanly twice back-to-back.");
                    }
                    else
                    {
                        report.Fail(err ?? "AssetBundle double-reload failed.");
                    }

                    report.DurationSeconds = sw.Elapsed.TotalSeconds;
                    cases.Add(report);
                }

                // --- 7. Live UI End-to-End: GameOver Replay Button, Photo-Mode Editor, Spinner, Popup & Camera Restore ---
                if (ShouldRun("ui_gameover_button_editor_and_camera_restore"))
                {
                    var report = new TestCaseReport { Name = "ui_gameover_button_editor_and_camera_restore" };
                    var sw = Stopwatch.StartNew();

                    RestoreStartupMenuBackground(bgGuard);
                    bgGuard = null;

                    bool liveOk = false;
                    string liveErr = null;
                    yield return LaunchLiveRunToEndgameCoroutine(appScope, screenStack, fixtureRecording, "gameover", (ok, err) =>
                    {
                        liveOk = ok;
                        liveErr = err;
                    });

                    if (!liveOk)
                    {
                        report.Fail($"Could not enter live GameOver screen: {liveErr}");
                    }
                    else
                    {
                        GameOverScreen gos = screenStack.GetActiveScreen<GameOverScreen>();
                        GameCamera gameCamera = appScope.Get<GameCamera>();

                        string lineTwo = gos.textLineTwo != null && gos.textLineTwo.TextField != null
                            ? gos.textLineTwo.TextField.text
                            : "";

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

                            Vector3 camPosBefore = gameCamera.transform.position;
                            Quaternion camRotBefore = gameCamera.transform.rotation;
                            float camOrthoBefore = gameCamera.OrthographicSize;

                            ReplayGifEditorUI.Open(gos, appScope, fixtureRecording);
                            ReplayGifEditorUI editor = ReplayGifEditorUI.ActiveInstance;
                            if (editor == null)
                            {
                                report.Fail("ReplayGifEditorUI.Open() failed to create ActiveInstance.");
                            }
                            else
                            {
                                editor.TestSkipDiskSave = true;
                                editor.TestOverrideMaxDim = 480;

                                var uiSw = Stopwatch.StartNew();
                                while (uiSw.Elapsed.TotalSeconds < 12.0)
                                {
                                    if (editor.IsAttached && !screenStack.AreAnyScreensTransitioning)
                                    {
                                        break;
                                    }

                                    yield return null;
                                }

                                float settleT = 0f;
                                while (settleT < 0.65f)
                                {
                                    settleT += Time.unscaledDeltaTime;
                                    yield return null;
                                }

                                yield return new WaitForEndOfFrame();

                                PhotoScreen photoScreen = editor.AttachedPhotoScreen;
                                string layoutErr = VerifyReplayPhotoModeLayout(photoScreen, screenStack);

                                editor.TestTogglePins(false);
                                yield return null;
                                editor.TestSetTitleOption(3);
                                yield return null;
                                yield return null;

                                editor.TestClickCreateGif();
                                yield return null;

                                bool enteredGenerating = editor.IsGenerating;
                                bool spinnerActive = VerifyLoadingSpinnerActive(photoScreen);

                                uiSw.Restart();
                                while (editor != null && editor.IsGenerating && uiSw.Elapsed.TotalSeconds < 150.0)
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

                                editor?.TestClickBack();
                                uiSw.Restart();
                                while ((ReplayGifEditorUI.ActiveInstance != null || screenStack.AreAnyScreensTransitioning) &&
                                       uiSw.Elapsed.TotalSeconds < 12.0)
                                {
                                    yield return null;
                                }

                                DelegateCanvasGroup gosDelegateCg = GameOverCanvasGroupField?.GetValue(gos) as DelegateCanvasGroup;
                                CanvasGroup gosCg = gosDelegateCg != null ? gosDelegateCg.CanvasGroup : null;
                                uiSw.Restart();
                                while (gosCg != null && (!gosCg.interactable || !gosCg.blocksRaycasts) && uiSw.Elapsed.TotalSeconds < 10.0)
                                {
                                    yield return null;
                                }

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

            string summaryMsg = $"{passed}/{cases.Count} tests passed ({failed} failed).";
            done(failed == 0 && cases.Count > 0 ? "ok" : "fail", summaryMsg);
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
                        guard.HadBackgroundActive = guard.Placement.background.gameObject.activeSelf;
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
            info.Width = bytes[6] | (bytes[7] << 8);
            info.Height = bytes[8] | (bytes[9] << 8);
            info.HasTrailer = bytes[bytes.Length - 1] == 0x3B;

            if (!info.ValidHeader) return info;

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
                if (intro == 0x3B) break;
                if (intro == 0x21)
                {
                    if (pos >= bytes.Length) break;
                    pos++;
                    while (pos < bytes.Length)
                    {
                        int subLen = bytes[pos++];
                        if (subLen == 0) break;
                        pos += subLen;
                    }
                }
                else if (intro == 0x2C)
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
                    pos++;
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

        private string GetJob(string key, string fallback) =>
            _job != null && _job.TryGetValue(key, out string val) && !string.IsNullOrEmpty(val) ? val : fallback;

        private int GetJobInt(string key, int fallback) =>
            int.TryParse(GetJob(key, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        private bool GetJobBool(string key, bool fallback)
        {
            string s = GetJob(key, "");
            if (string.IsNullOrEmpty(s)) return fallback;
            return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";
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
    // Save / Steam Cloud Isolation & Live Fixture Injection Patches (TestHarness)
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
    /// Imports InitialSimulationSnapshot and queues post-resume commands before MotorwaysGame.Start
    /// checks for CityModel, so resumed saved-game fixtures enter GameStartReason.Resumed cleanly.
    /// </summary>
    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.Start))]
    internal static class HarnessLiveStartResumedPatch
    {
        private static void Prefix(MotorwaysGame __instance, CityDefinition cityDefinition)
        {
            if (!TestHarness.IsActive ||
                TestHarness.PendingLiveRecording == null ||
                ReferenceEquals(__instance, ReplayEngine.ActiveReplayGame))
            {
                return;
            }

            RunRecording recording = TestHarness.PendingLiveRecording;
            if (!recording.StartedFromSavedGame)
            {
                return;
            }

            if (cityDefinition == null)
            {
                TestHarness.PendingLiveStartError =
                    $"Resumed fixture '{recording.CityName}' started with a null CityDefinition.";
                Plugin.Log?.LogError($"TestHarness: {TestHarness.PendingLiveStartError}");
                return;
            }

            if (recording.InitialSimulationSnapshot == null || recording.InitialSimulationSnapshot.Length == 0)
            {
                TestHarness.PendingLiveStartError =
                    $"Resumed fixture '{recording.CityName}' is missing InitialSimulationSnapshot data.";
                Plugin.Log?.LogError($"TestHarness: {TestHarness.PendingLiveStartError}");
                return;
            }

            bool pathfinderPaused = false;
            try
            {
                __instance.Scope.Get<City>().Definition = cityDefinition;
                __instance.PausePathfinder();
                pathfinderPaused = true;

                bool imported;
                using (var reader = new BinaryReader(new MemoryStream(recording.InitialSimulationSnapshot)))
                {
                    imported = __instance.Scope.Import<ISimulation>(reader) != null;
                }

                __instance.ResumePathfinder();
                pathfinderPaused = false;

                if (!imported)
                {
                    TestHarness.PendingLiveStartError =
                        $"Failed to deserialize initial saved-game state for resumed fixture '{recording.CityName}'.";
                    Plugin.Log?.LogError($"TestHarness: {TestHarness.PendingLiveStartError}");
                    return;
                }

                __instance.FixDeserializedSimulation(cityDefinition);

                GameRules rules = __instance.Scope.Get<City>().Rules;
                TestHarness.PendingLiveGame = __instance;
                TestHarness.PendingLiveCityDef = cityDefinition;
                TestHarness.AllowScheduledCommandInjection = true;
                try
                {
                    ReplayEngine.ScheduleRecordedCommands(
                        __instance,
                        recording,
                        cityDefinition,
                        rules,
                        skipInitCity: true);
                }
                finally
                {
                    TestHarness.AllowScheduledCommandInjection = false;
                }

                Plugin.Log?.LogInfo(
                    $"TestHarness: Imported resumed snapshot ({recording.InitialSimulationSnapshot.Length} bytes) for '{recording.CityName}' starting at frame {recording.InitialFrameCount}.");
            }
            catch (Exception ex)
            {
                if (pathfinderPaused)
                {
                    __instance.ResumePathfinder();
                }

                TestHarness.PendingLiveStartError =
                    $"Exception importing resumed fixture '{recording.CityName}': {ex.Message}";
                Plugin.Log?.LogError($"TestHarness: {TestHarness.PendingLiveStartError}\n{ex}");
            }
        }
    }

    /// <summary>
    /// Injects a recorded RunRecording fixture into a live GameStarter-launched MotorwaysGame
    /// so 'play' / UI tests can fast-forward a real visible city directly to endgame.
    /// </summary>
    [HarmonyPatch(typeof(MotorwaysGame), "TryLoadSimulationJournal")]
    internal static class HarnessLivePresetJournalPatch
    {
        private static bool Prefix(MotorwaysGame __instance, GameRules rules, ref bool __result)
        {
            if (TestHarness.IsActive &&
                TestHarness.PendingLiveRecording != null &&
                !ReferenceEquals(__instance, ReplayEngine.ActiveReplayGame))
            {
                RunRecording recording = TestHarness.PendingLiveRecording;
                if (recording.StartedFromSavedGame)
                {
                    if (string.IsNullOrEmpty(TestHarness.PendingLiveStartError))
                    {
                        TestHarness.PendingLiveStartError =
                            $"Resumed fixture '{recording.CityName}' reached TryLoadSimulationJournal without importing InitialSimulationSnapshot.";
                        Plugin.Log?.LogError($"TestHarness: {TestHarness.PendingLiveStartError}");
                    }

                    __result = true;
                    return false;
                }

                CityDefinition cityDef = __instance.StartedWithCityDefinition;
                if (cityDef != null)
                {
                    TestHarness.PendingLiveGame = __instance;
                    TestHarness.PendingLiveCityDef = cityDef;
                    TestHarness.AllowScheduledCommandInjection = true;
                    try
                    {
                        __result = ReplayEngine.ScheduleRecordedCommands(
                            __instance,
                            recording,
                            cityDef,
                            rules,
                            skipInitCity: false);
                    }
                    finally
                    {
                        TestHarness.AllowScheduledCommandInjection = false;
                    }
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

    /// <summary>
    /// Prevents GameContainerScreen.TransitionIn / OnTransitionedIn from scheduling stray
    /// SetPausedCommand(false) entries into a recorded fixture's command queue during live 'play'.
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.SetPaused))]
    internal static class HarnessSuppressLiveSetPausedPatch
    {
        private static bool Prefix(Game __instance)
        {
            if (TestHarness.IsActive &&
                TestHarness.SuppressLiveSetPaused &&
                !ReferenceEquals(__instance, ReplayEngine.ActiveReplayGame))
            {
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Blocks stray user input / UI commands (e.g. accidental clicks or DrawRoadAction during
    /// background fast-forward) from mutating the recorded fixture's simulation queue.
    /// </summary>
    [HarmonyPatch(typeof(Simulation), nameof(Simulation.ScheduleCommand))]
    internal static class HarnessBlockExternalCommandsPatch
    {
        private static bool Prefix(Simulation __instance, Command command)
        {
            if (TestHarness.IsActive &&
                TestHarness.SuppressLiveSetPaused &&
                !TestHarness.AllowScheduledCommandInjection &&
                (ReferenceEquals(__instance, TestHarness.LiveFastForwardSim) || TestHarness.PendingLiveRecording != null))
            {
                TestHarness.BlockedExternalCommandCount++;
                return false;
            }

            return true;
        }
    }
}
