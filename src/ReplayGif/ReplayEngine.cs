using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Client;
using Factory;
using FixMath;
using HarmonyLib;
using Motorways;
using Motorways.Audio;
using Motorways.Commands;
using Motorways.Models;
using Motorways.Themes;
using Motorways.Views;
using Motorways.Views.Trains;
using Server;
using Clock = Server.Clock;
using UnityEngine;
using Utils;

namespace ReplayGif
{
    public sealed class ReplayRenderResult
    {
        public bool Succeeded;
        public bool Cancelled;
        public string ErrorMessage;
        public byte[] EncodedBytes;
        public int Width;
        public int Height;
        public float FrameRate;
        public int EncodedFrameCount;
        public readonly List<Texture2D> PreviewFrames = new List<Texture2D>();
        public float PreviewFrameInterval;

        public void DestroyPreviewTextures()
        {
            for (int i = 0; i < PreviewFrames.Count; i++)
            {
                if (PreviewFrames[i] != null)
                {
                    UnityEngine.Object.Destroy(PreviewFrames[i]);
                }
            }

            PreviewFrames.Clear();
        }
    }

    /// <summary>
    /// Replays a recorded RunRecording deterministically on an isolated MotorwaysGame instance,
    /// rendering clean offscreen frames with curved car trails and customizable pips/theme into
    /// any IReplayEncoder implementation.
    /// </summary>
    public static class ReplayEngine
    {
        private static readonly FieldInfo SimClockField = AccessTools.Field(typeof(Simulation), "_clock");
        private static readonly FieldInfo DestPinAnimatorField = AccessTools.Field(typeof(DestinationView), "_pinAnimatorToUse");
        private static readonly FieldInfo DestIsShowingPinsField = AccessTools.Field(typeof(DestinationView), "_isShowingPins");
        private static readonly FieldInfo PinAnimatorAnimatorField = AccessTools.Field(typeof(DestinationPinAnimatorView), "_animator");
        private static readonly FieldInfo PinViewAnimatorField = AccessTools.Field(typeof(DestinationPinView), "_animator");
        private static readonly FieldInfo PlayingBackSimJournalField = AccessTools.Field(typeof(MotorwaysGame), "_playingBackSimJournal");
        private static readonly FieldInfo ContainerNewCityField = AccessTools.Field(typeof(GameContainerScreen), "_newCity");
        private static readonly FieldInfo VehicleTrailField = AccessTools.Field(typeof(VehicleView), "_trail");
        private static readonly FieldInfo TrainTrailsField = AccessTools.Field(typeof(TrainView), "_trails");
        private static readonly FieldInfo TrailLineField = AccessTools.Field(typeof(VehicleTrailRenderer), "_line");
        private static readonly FieldInfo TrailLifetimeField = AccessTools.Field(typeof(VehicleTrailRenderer), "_lifetime");

        // Guard flags for Harmony suppression patches during isolated replay execution.
        internal static MotorwaysGame ActiveReplayGame { get; private set; }
        internal static RunRecording PendingReplayRecording { get; private set; }
        internal static CityDefinition PendingReplayCityDefinition { get; private set; }
        internal static bool IsReplaying => ActiveReplayGame != null || RunRecorder.IsCreatingReplayGame;

        private const int MaxPreviewFrames = 140;
        private const int MaxPreviewDimension = 540;

        public static IEnumerator RenderReplayCoroutine(
            IScope appScope,
            RunRecording recording,
            ReplayRenderOptions options,
            ReplayThemeController themeController,
            IReplayEncoder encoder,
            Func<bool> isCancelled,
            Action<float, string, Texture2D> onProgress,
            Action<ReplayRenderResult> onComplete)
        {
            var result = new ReplayRenderResult
            {
                FrameRate = options.FrameRate
            };

            if (appScope == null || recording == null || !recording.HasValidReplayData || encoder == null)
            {
                result.ErrorMessage = "No recorded run data available for replay.";
                onComplete?.Invoke(result);
                yield break;
            }

            GameContainerScreen baseGameScreen = appScope.Get<GameContainerScreen>();
            MotorwaysGame activeGame = baseGameScreen != null ? baseGameScreen.GetActiveGame() as MotorwaysGame : null;
            ViewClient activeViewClient = activeGame != null ? activeGame.Scope.Get<ViewClient>() : null;
            CityDefinition activeCityDef = baseGameScreen != null ? ContainerNewCityField?.GetValue(baseGameScreen) as CityDefinition : null;
            GameCamera gameCamera = appScope.Get<GameCamera>();
            MotorwaysThemeDatabase themeDatabase = appScope.Get<MotorwaysThemeDatabase>();
            ActivePlayer activePlayer = appScope.Get<ActivePlayer>();

            MotorwaysGame replayGame = null;
            CityDefinition replayCityDef = null;
            List<IThemeComponent> cityThemeComponents = null;
            GameObject captureCamObj = null;
            RenderTexture captureRT = null;
            Texture2D captureTex = null;

            // Snapshot GameCamera full transform & settings so GameOverScreen's world-space canvas
            // never gets rotated, shifted, or skewed when returning from the GIF editor.
            bool hasCameraSnapshot = gameCamera != null;
            Vector3 prevCamPos = hasCameraSnapshot ? gameCamera.transform.position : Vector3.zero;
            Quaternion prevCamRot = hasCameraSnapshot ? gameCamera.transform.rotation : Quaternion.identity;
            float prevCamOrtho = hasCameraSnapshot ? gameCamera.OrthographicSize : 10f;
            bool previousPostProcessing = hasCameraSnapshot && gameCamera.PostProcessingEnabled;

            int previousVolume = activePlayer != null ? activePlayer.VolumeSetting : 0;
            bool suspendedBaseGame = false;
            bool hidActiveCity = false;
            bool loggedTrailDiag = false;

            try
            {
                onProgress?.Invoke(0.02f, "Loading city...", null);
                yield return null;

                if (isCancelled != null && isCancelled())
                {
                    result.Cancelled = true;
                    yield break;
                }

                // 1. Suspend & hide the active finished game so only the replay city renders.
                if (baseGameScreen != null)
                {
                    baseGameScreen.SetGameSuspended(true);
                    suspendedBaseGame = true;
                }

                if (activeGame != null)
                {
                    activeGame.StopAudio();
                }

                if (activeViewClient != null)
                {
                    activeViewClient.SetAllGameObjectsEnabled(false);
                }

                if (activeCityDef != null && activeCityDef.gameObject.activeSelf)
                {
                    activeCityDef.gameObject.SetActive(false);
                    hidActiveCity = true;
                }

                // 2. Instantiate a fresh CityDefinition prefab from the game's existing asset bundle.
                MapDefinition mapDef = recording.MapDefinition;
                GameObject cityPrefab = AssetBundleUtility.LoadPrefab(mapDef.mapAssetBundle, mapDef.mapPrefabName);
                if (cityPrefab == null)
                {
                    result.ErrorMessage = $"Could not load map prefab '{mapDef.mapPrefabName}'.";
                    yield break;
                }

                GameObject cityObj = UnityEngine.Object.Instantiate(cityPrefab);
                replayCityDef = cityObj.GetComponent<CityDefinition>();
                if (replayCityDef == null)
                {
                    UnityEngine.Object.Destroy(cityObj);
                    result.ErrorMessage = "Loaded map prefab did not contain a CityDefinition.";
                    yield break;
                }

                // Initialize theme components on the fresh city terrain/water/mountains.
                cityThemeComponents = new List<IThemeComponent>();
                replayCityDef.GetComponentsInChildren(true, cityThemeComponents);
                foreach (IThemeComponent tc in cityThemeComponents)
                {
                    tc.InitializeTheme(themeDatabase);
                }

                // 3. Create isolated MotorwaysGame and load the recorded command log (or resumed snapshot + commands).
                RunRecorder.IsCreatingReplayGame = true;
                PendingReplayRecording = recording;
                PendingReplayCityDefinition = replayCityDef;

                try
                {
                    replayGame = appScope.Get<Game>() as MotorwaysGame;
                    if (replayGame == null)
                    {
                        result.ErrorMessage = "Failed to allocate isolated MotorwaysGame for replay.";
                        yield break;
                    }

                    ActiveReplayGame = replayGame;
                    replayGame.SetMapDefinition(mapDef);

                    if (recording.StartedFromSavedGame && recording.InitialSimulationSnapshot != null)
                    {
                        replayGame.Scope.Get<City>().Definition = replayCityDef;
                        replayGame.PausePathfinder();
                        using (var reader = new BinaryReader(new MemoryStream(recording.InitialSimulationSnapshot)))
                        {
                            if (replayGame.Scope.Import<ISimulation>(reader) == null)
                            {
                                result.ErrorMessage = "Failed to deserialize initial saved-game state for replay.";
                                yield break;
                            }
                        }

                        replayGame.ResumePathfinder();
                        replayGame.FixDeserializedSimulation(replayCityDef);

                        // Queue all commands recorded after the resumed snapshot.
                        ScheduleRecordedCommands(replayGame, recording, replayCityDef, replayGame.Scope.Get<City>().Rules, skipInitCity: true);
                    }

                    AudioSystem.Instance?.UpdateVolume(0);
                    replayGame.Start(replayCityDef, recording.StartedMode, null, false);
                    replayGame.StopAudio();
                }
                finally
                {
                    RunRecorder.IsCreatingReplayGame = false;
                    PendingReplayRecording = null;
                    PendingReplayCityDefinition = null;
                }

                // Hide the replay game's own HUD. Note: do NOT set replayCameraView.HasControlOverriden = true,
                // because CameraView.Reset() sets GameCamera.transform.rotation = Quaternion.identity when
                // clearing HasControlOverriden, which would skew GameOverScreen's rotated world-space canvas!
                GameUIScreen replayUi = replayGame.Scope.Get<GameUIScreen>();
                if (replayUi != null)
                {
                    replayUi.gameObject.SetActive(false);
                }

                ViewClient replayViewClient = replayGame.Scope.Get<ViewClient>();

                // Execute the initial step (InitCityCommand) so City, ClockModel, GameBehaviourModel exist.
                ISimulation sim = replayGame.Simulation;
                Clock simClock = SimClockField?.GetValue(sim) as Clock;
                if (!recording.StartedFromSavedGame)
                {
                    sim.Step();
                }

                GameBehaviourModel behaviour = sim.GetModel<GameBehaviourModel>();
                if (behaviour != null)
                {
                    behaviour.CanGameOver = false;
                    replayCityDef.SetBonusTreeActiveState(behaviour.UsesBonusTrees);
                }

                // Apply chosen theme (including colorblind palette if active) cleanly now that the city & views exist.
                themeController?.Apply(options.ThemeChoice);
                if (themeDatabase != null)
                {
                    themeDatabase.materialCollection?.SetWorldGridThickness(0f);
                }

                // Force apply current theme to city static visuals as well.
                Theme activeTheme = themeController?.GetCurrentTheme();
                if (activeTheme != null)
                {
                    foreach (IThemeComponent tc in cityThemeComponents)
                    {
                        tc.ApplyTheme(activeTheme);
                    }
                }

                // 4. Compute fixed max-zoom camera framing matching the final playable area of the run.
                City replayCity = replayGame.Scope.Get<City>();
                ClockModel clockModel = sim.GetModel<ClockModel>();
                if (replayCity == null || clockModel == null || simClock == null)
                {
                    result.ErrorMessage = "Replay simulation failed to initialize city or clock.";
                    yield break;
                }

                Fix64 framingExpansionTime = recording.FinalExpansionTime > Fix64.Zero
                    ? recording.FinalExpansionTime
                    : clockModel.ExpansionTime;

                RectFixed playableTiles = replayCity.GetSimulationPlayableAreaAtTime(
                    framingExpansionTime,
                    City.PlayableAreaRoundingType.AllowPartialTiles);

                float tileW = (float)TilemapModel.TileWidth;
                float padWorld = tileW * 1.5f;
                float worldMinX = (float)playableTiles.xMin * tileW - padWorld;
                float worldMinY = (float)playableTiles.yMin * tileW - padWorld;
                float worldWidth = Mathf.Max(tileW * 8f, (float)playableTiles.width * tileW + padWorld * 2f);
                float worldHeight = Mathf.Max(tileW * 6f, (float)playableTiles.height * tileW + padWorld * 2f);
                float centerX = worldMinX + worldWidth * 0.5f;
                float centerY = worldMinY + worldHeight * 0.5f;

                float aspect = worldWidth / worldHeight;
                int outWidth;
                int outHeight;
                if (aspect >= 1f)
                {
                    outWidth = MakeEven(Mathf.Max(256, options.MaxCaptureDimension));
                    outHeight = MakeEven(Mathf.Max(144, Mathf.RoundToInt(outWidth / aspect)));
                }
                else
                {
                    outHeight = MakeEven(Mathf.Max(256, options.MaxCaptureDimension));
                    outWidth = MakeEven(Mathf.Max(144, Mathf.RoundToInt(outHeight * aspect)));
                }

                // 5. Setup offscreen URP capture camera with MiniMotorwaysRenderFeatureCameraMarker.
                captureCamObj = new GameObject("ReplayGifCaptureCamera");
                Camera captureCam = captureCamObj.AddComponent<Camera>();
                captureCamObj.AddComponent<MiniMotorwaysRenderFeatureCameraMarker>();
                if (gameCamera != null && gameCamera.DefaultCamera != null)
                {
                    captureCam.CopyFrom(gameCamera.DefaultCamera);
                }

                captureRT = RenderTexture.GetTemporary(outWidth, outHeight, 24, RenderTextureFormat.ARGB32);
                int msaa = activePlayer != null ? activePlayer.AntiAliasingMSAALevelForUniversalRenderPipeline : 1;
                captureRT.antiAliasing = Mathf.Clamp(msaa, 1, 4);

                float targetAspect = (float)outWidth / outHeight;
                captureCam.targetTexture = captureRT;
                captureCam.orthographicSize = Mathf.Max(worldHeight * 0.5f, (worldWidth * 0.5f) / targetAspect);
                captureCam.transform.position = new Vector3(centerX, centerY, captureCam.transform.position.z);
                captureCam.transform.rotation = Quaternion.identity;

                if (gameCamera != null)
                {
                    gameCamera.PostProcessingEnabled = false;
                }

                captureTex = new Texture2D(outWidth, outHeight, TextureFormat.RGB24, false);

                if (!encoder.Start(outWidth, outHeight, options.FrameRate))
                {
                    result.ErrorMessage = $"Failed to initialize {encoder.FormatName} encoder.";
                    yield break;
                }

                result.Width = outWidth;
                result.Height = outHeight;

                // 6. Compute timelapse frame schedule in pure in-game time (ignoring player pauses).
                double startTime = (double)clockModel.Time;
                double endTime = Math.Max(startTime, (double)recording.FinalSimTime);
                double simTimePerFrame = options.SpeedMultiplier / Math.Max(1f, options.FrameRate);
                int totalFrames = Math.Max(2, (int)Math.Ceiling((endTime - startTime) / simTimePerFrame) + 1);

                // Preview decimation so looping preview stays lightweight in RAM even for long runs.
                int previewStride = Math.Max(1, (int)Math.Ceiling((float)totalFrames / MaxPreviewFrames));
                result.PreviewFrameInterval = previewStride / Math.Max(1f, options.FrameRate);

                int prevW;
                int prevH;
                if (outWidth >= outHeight)
                {
                    prevW = Math.Min(outWidth, MaxPreviewDimension);
                    prevH = Math.Max(1, Mathf.RoundToInt(prevW * ((float)outHeight / outWidth)));
                }
                else
                {
                    prevH = Math.Min(outHeight, MaxPreviewDimension);
                    prevW = Math.Max(1, Mathf.RoundToInt(prevH * ((float)outWidth / outHeight)));
                }

                var tickInterval = new TimeInterval
                {
                    Scale = TimeScale.Single,
                    IsPaused = false
                };

                // Initial view tick so Frame 0 buildings/terrain/trees appear cleanly.
                tickInterval.Delta = 0.05f;
                tickInterval.UnsyncedDelta = 0.05f;
                replayViewClient.Tick(tickInterval, 0f);
                ConfigureReplayViews(replayViewClient, options, activeTheme, resetTrails: true);

                // 7. Step & capture each timelapse frame.
                for (int frameIndex = 0; frameIndex < totalFrames; frameIndex++)
                {
                    if (isCancelled != null && isCancelled())
                    {
                        result.Cancelled = true;
                        yield break;
                    }

                    double targetTime = frameIndex == totalFrames - 1
                        ? endTime
                        : Math.Min(endTime, startTime + frameIndex * simTimePerFrame);

                    AdvanceSimulationToTargetTime(
                        sim,
                        simClock,
                        clockModel,
                        replayViewClient,
                        recording.FinalFrameCount,
                        targetTime,
                        options,
                        activeTheme,
                        tickInterval);

                    // Enforce pip visibility, car/train trails, and instant headlights right before rendering.
                    ConfigureReplayViews(replayViewClient, options, activeTheme, resetTrails: false);

                    if (!loggedTrailDiag)
                    {
                        loggedTrailDiag = TryLogFirstVehicleTrailDiagnostics(replayViewClient);
                    }

                    // Flush destination/pin animators slightly if needed so pin transitions are crisp.
                    if (options.PipMode != ReplayPipMode.None)
                    {
                        UpdatePinAnimators(replayViewClient, 0.25f);
                    }

                    // Render offscreen frame.
                    captureCam.Render();
                    RenderTexture previousActive = RenderTexture.active;
                    RenderTexture.active = captureRT;
                    captureTex.ReadPixels(new Rect(0f, 0f, outWidth, outHeight), 0, 0);
                    captureTex.Apply(false, false);
                    RenderTexture.active = previousActive;

                    encoder.AddFrame(captureTex);
                    result.EncodedFrameCount++;

                    Texture2D previewCopy = null;
                    if (frameIndex % previewStride == 0 || frameIndex == totalFrames - 1)
                    {
                        previewCopy = CreateScaledCopy(captureRT, prevW, prevH);
                        if (previewCopy != null)
                        {
                            result.PreviewFrames.Add(previewCopy);
                        }
                    }

                    float progress = (float)(frameIndex + 1) / totalFrames;
                    onProgress?.Invoke(
                        progress,
                        $"Rendering frame {frameIndex + 1} / {totalFrames}...",
                        previewCopy);

                    // Yield every frame so the UI progress bar, live preview, and Cancel button stay responsive.
                    yield return null;
                }

                onProgress?.Invoke(0.99f, $"Finalizing {encoder.FormatName}...", null);
                yield return null;

                result.EncodedBytes = encoder.Finish();
                result.Succeeded = result.EncodedBytes != null && result.EncodedBytes.Length > 0;
                if (!result.Succeeded)
                {
                    result.ErrorMessage = $"Encoder produced empty {encoder.FormatName} output.";
                }
            }
            finally
            {
                // Always finalize/dispose encoder (frees native dpcPlatform quantizer buffers!).
                try
                {
                    encoder.Dispose();
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"Error disposing encoder: {ex}");
                }

                if (captureTex != null)
                {
                    UnityEngine.Object.Destroy(captureTex);
                }

                if (captureRT != null)
                {
                    RenderTexture.ReleaseTemporary(captureRT);
                }

                if (captureCamObj != null)
                {
                    UnityEngine.Object.Destroy(captureCamObj);
                }

                // Release isolated replay game and cloned CityDefinition cleanly.
                ActiveReplayGame = null;
                RunRecorder.IsCreatingReplayGame = false;
                PendingReplayRecording = null;
                PendingReplayCityDefinition = null;

                // CRITICAL: Unbind city terrain/water/mountain theme components from ThemeMaterialCollection
                // BEFORE destroying replayCityDef, matching MovieScreen.ReleaseGame(). Otherwise subsequent
                // MotorwaysThemeDatabase.Tick() calls throw NullReferenceException in Renderer.SetPropertyBlock!
                if (cityThemeComponents != null && themeDatabase != null)
                {
                    foreach (IThemeComponent tc in cityThemeComponents)
                    {
                        if (tc == null)
                        {
                            continue;
                        }

                        try
                        {
                            tc.ReleaseTheme(themeDatabase);
                        }
                        catch (Exception ex)
                        {
                            Plugin.Log?.LogWarning($"Error releasing replay city theme component: {ex.Message}");
                        }
                    }

                    cityThemeComponents.Clear();
                }

                if (replayGame != null)
                {
                    try
                    {
                        replayGame.StopAudio();
                        replayGame.ClearPathfinder();
                        replayGame.Scope.ParentScope.Release(replayGame);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log?.LogWarning($"Error releasing replay MotorwaysGame: {ex}");
                    }
                }

                if (replayCityDef != null)
                {
                    UnityEngine.Object.Destroy(replayCityDef.gameObject);
                }

                // Belt-and-suspenders: prune any destroyed renderers left in ThemeMaterialCollection / PerGroupMaterialBindings.
                ReplayThemeController.PruneDestroyedRenderers(themeDatabase);

                // Restore GameCamera exact transform & ortho size AFTER Release(replayGame) so
                // GameOverScreen's rotated world-space canvas stays perfectly aligned.
                if (hasCameraSnapshot && gameCamera != null)
                {
                    gameCamera.transform.position = prevCamPos;
                    gameCamera.transform.rotation = prevCamRot;
                    gameCamera.OrthographicSize = prevCamOrtho;
                    gameCamera.PostProcessingEnabled = previousPostProcessing;
                }

                // Restore active game's city & view visibility (still suspended while GameOver / Editor stays open).
                if (hidActiveCity && activeCityDef != null)
                {
                    activeCityDef.gameObject.SetActive(true);
                }

                if (activeViewClient != null)
                {
                    activeViewClient.SetAllGameObjectsEnabled(true);
                }

                if (suspendedBaseGame && baseGameScreen != null)
                {
                    baseGameScreen.SetGameSuspended(false);
                }

                AudioSystem.Instance?.UpdateVolume(previousVolume);

                if (result.Cancelled)
                {
                    result.DestroyPreviewTextures();
                }

                onComplete?.Invoke(result);
            }
        }

        private static void AdvanceSimulationToTargetTime(
            ISimulation sim,
            Clock simClock,
            ClockModel clockModel,
            ViewClient viewClient,
            int finalFrameCount,
            double targetTime,
            ReplayRenderOptions options,
            Theme activeTheme,
            TimeInterval tickInterval)
        {
            double currentTime = (double)clockModel.Time;
            double deltaToTarget = targetTime - currentTime;
            if (deltaToTarget <= 0.0001 && simClock.FrameCount < finalFrameCount)
            {
                // Still flush any paused commands at the initial frame if needed.
                FlushPausedTicks(sim, simClock, finalFrameCount);
                return;
            }

            double trailWindow = Math.Max(0.5, options.TrailWarmUpSeconds);
            double fastForwardUntil = targetTime - trailWindow;
            bool didFastForward = false;

            // Phase 1: Pure fixed-point simulation fast-forward (only when frame jump exceeds trailWindow).
            // At 25x (2.08s/frame <= 2.4s trailWindow), this loop doesn't run so trails flow continuously!
            int safetyGuard = 0;
            while ((double)clockModel.Time < fastForwardUntil && simClock.FrameCount < finalFrameCount && safetyGuard < 200000)
            {
                sim.Step();
                didFastForward = true;
                safetyGuard++;
            }

            // Skip past any player-paused frames instantaneously so pauses never add dead time.
            FlushPausedTicks(sim, simClock, finalFrameCount);

            if (didFastForward)
            {
                // Snap views to the pre-trail road positions and clear trails so cars never draw
                // straight teleport streaks across buildings over the skipped time gap.
                ConfigureReplayViews(viewClient, options, activeTheme, resetTrails: true);
                tickInterval.Delta = 0.01f;
                tickInterval.UnsyncedDelta = 0.01f;
                viewClient.Tick(tickInterval, 0f);
                ConfigureReplayViews(viewClient, options, activeTheme, resetTrails: false);
            }

            // Phase 2: Road-following sub-steps so VehicleTrailRenderer builds curved trails along roads.
            float subStepDt = Mathf.Clamp(options.TrailSubStepSeconds, 0.05f, 0.2f);
            safetyGuard = 0;
            while ((double)clockModel.Time < targetTime && simClock.FrameCount < finalFrameCount && safetyGuard < 5000)
            {
                double beforeStep = (double)clockModel.Time;
                sim.Step();
                FlushPausedTicks(sim, simClock, finalFrameCount);
                double elapsed = (double)clockModel.Time - beforeStep;

                if (elapsed > 0.0001)
                {
                    // Ensure newly spawned vehicles also have trails & configured lifetime before ticking views.
                    EnsureTrailsAndHeadlights(viewClient, options, activeTheme);

                    float dt = (float)Math.Max(subStepDt, elapsed);
                    tickInterval.Delta = dt;
                    tickInterval.UnsyncedDelta = dt;
                    viewClient.Tick(tickInterval, 0f);
                }

                safetyGuard++;
            }
        }

        private static void FlushPausedTicks(ISimulation sim, Clock simClock, int finalFrameCount)
        {
            int pauseGuard = 0;
            while (sim.IsPaused && sim.HasAnyScheduledCommands && simClock.FrameCount < finalFrameCount && pauseGuard < 500000)
            {
                sim.Step();
                pauseGuard++;
            }
        }

        private static void ConfigureVehicleTrail(VehicleView vehicle, ReplayRenderOptions options, Theme activeTheme, bool resetTrails)
        {
            vehicle.SkipHeadlightResponseTime = true;

            VehicleTrailRenderer trail = VehicleTrailField?.GetValue(vehicle) as VehicleTrailRenderer;
            if (trail != null)
            {
                trail.SetLifetime(Mathf.Max(0.5f, options.TrailLifetimeSeconds));
                if (activeTheme != null && vehicle.groupIndex >= 0)
                {
                    trail.Color = activeTheme.GetBuildingColor(vehicle.groupIndex, ThemeComponentGroupTarget.CarBase);
                }
            }

            if (resetTrails)
            {
                vehicle.IsTrailActive = false;
            }
            else if (!vehicle.IsTrailActive)
            {
                vehicle.IsTrailActive = true;
            }
        }

        private static void ConfigureTrainTrails(TrainView train, ReplayRenderOptions options, Theme activeTheme, bool resetTrails)
        {
            if (TrainTrailsField?.GetValue(train) is VehicleTrailRenderer[] trails)
            {
                Color trainColor = activeTheme != null
                    ? activeTheme.GetColor(ThemedMaterialType.Train, "_Color")
                    : Color.white;
                for (int i = 0; i < trails.Length; i++)
                {
                    if (trails[i] != null)
                    {
                        trails[i].SetLifetime(Mathf.Max(0.5f, options.TrailLifetimeSeconds));
                        if (activeTheme != null && trainColor != Color.magenta)
                        {
                            trails[i].Color = trainColor;
                        }
                    }
                }
            }

            if (resetTrails)
            {
                train.IsTrailActive = false;
            }
            else if (!train.IsTrailActive)
            {
                train.IsTrailActive = true;
            }
        }

        private static void EnsureTrailsAndHeadlights(ViewClient viewClient, ReplayRenderOptions options, Theme activeTheme)
        {
            foreach (VehicleView vehicle in viewClient.GetViews<VehicleView>())
            {
                if (vehicle != null)
                {
                    ConfigureVehicleTrail(vehicle, options, activeTheme, resetTrails: false);
                }
            }

            foreach (TrainView train in viewClient.GetViews<TrainView>())
            {
                if (train != null)
                {
                    ConfigureTrainTrails(train, options, activeTheme, resetTrails: false);
                }
            }
        }

        private static bool TryLogFirstVehicleTrailDiagnostics(ViewClient viewClient)
        {
            foreach (VehicleView vehicle in viewClient.GetViews<VehicleView>())
            {
                if (vehicle == null || !vehicle.IsTrailActive)
                {
                    continue;
                }

                VehicleTrailRenderer trail = VehicleTrailField?.GetValue(vehicle) as VehicleTrailRenderer;
                LineRenderer line = trail != null ? TrailLineField?.GetValue(trail) as LineRenderer : null;
                if (line != null && line.positionCount >= 3)
                {
                    float lifetime = TrailLifetimeField != null ? (float)TrailLifetimeField.GetValue(trail) : -1f;
                    string shaderName = line.sharedMaterial != null && line.sharedMaterial.shader != null
                        ? line.sharedMaterial.shader.name
                        : "null";
                    Plugin.Log?.LogInfo(
                        $"Trail diag: points={line.positionCount}, lifetime={lifetime:F2}s, startColor={line.startColor}, " +
                        $"layer={line.gameObject.layer}, sortingLayerId={line.sortingLayerID}, sortingOrder={line.sortingOrder}, " +
                        $"shader={shaderName}, enabled={line.enabled}");
                    return true;
                }
            }

            return false;
        }

        private static void ConfigureReplayViews(ViewClient viewClient, ReplayRenderOptions options, Theme activeTheme, bool resetTrails)
        {
            foreach (VehicleView vehicle in viewClient.GetViews<VehicleView>())
            {
                if (vehicle != null)
                {
                    ConfigureVehicleTrail(vehicle, options, activeTheme, resetTrails);
                }
            }

            foreach (TrainView train in viewClient.GetViews<TrainView>())
            {
                if (train != null)
                {
                    ConfigureTrainTrails(train, options, activeTheme, resetTrails);
                }
            }

            // Configure DestinationView pips according to the user's selected ReplayPipMode.
            ReplayPipMode pipMode = options.PipMode;
            foreach (DestinationView dest in viewClient.GetViews<DestinationView>())
            {
                if (dest == null)
                {
                    continue;
                }

                ApplyPipModeToDestination(dest, pipMode);
            }

            // Hide transient vehicle pickup PinViews unless showing All pips.
            bool showPickupPins = pipMode == ReplayPipMode.All;
            foreach (PinView pinView in viewClient.GetViews<PinView>())
            {
                if (pinView != null)
                {
                    pinView.SetGameobjectActive(showPickupPins);
                }
            }

            // Hide alert ripples when pips are disabled so No Pips is completely clean.
            bool showAlerts = pipMode != ReplayPipMode.None;
            foreach (AlertView alertView in viewClient.GetViews<AlertView>())
            {
                if (alertView != null)
                {
                    alertView.SetGameobjectActive(showAlerts);
                }
            }
        }

        private static void ApplyPipModeToDestination(DestinationView dest, ReplayPipMode pipMode)
        {
            if (pipMode == ReplayPipMode.None)
            {
                dest.SetPinViewVisible(false);
                return;
            }

            if (pipMode == ReplayPipMode.All)
            {
                dest.SetPinViewVisible(true);
                return;
            }

            // ReplayPipMode.OverflowOnly:
            // Show the big circular overflow timer pin, but hide all small demand pips (pins + overflowPins).
            dest.SetPinViewVisible(true);
            DestinationPinAnimatorView pinAnimator = DestPinAnimatorField?.GetValue(dest) as DestinationPinAnimatorView;
            if (pinAnimator == null)
            {
                return;
            }

            if (pinAnimator.pins != null)
            {
                for (int i = 0; i < pinAnimator.pins.Count; i++)
                {
                    SetPinRenderersEnabled(pinAnimator.pins[i], false);
                }
            }

            if (pinAnimator.overflowPins != null)
            {
                for (int i = 0; i < pinAnimator.overflowPins.Count; i++)
                {
                    SetPinRenderersEnabled(pinAnimator.overflowPins[i], false);
                }
            }

            DestIsShowingPinsField?.SetValue(dest, true);
        }

        private static void SetPinRenderersEnabled(DestinationPinView pin, bool enabled)
        {
            if (pin == null)
            {
                return;
            }

            Renderer[] renderers = pin.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                renderers[i].enabled = enabled;
            }
        }

        private static void UpdatePinAnimators(ViewClient viewClient, float stepSeconds)
        {
            foreach (DestinationView dest in viewClient.GetViews<DestinationView>())
            {
                if (dest == null)
                {
                    continue;
                }

                DestinationPinAnimatorView pinAnimator = DestPinAnimatorField?.GetValue(dest) as DestinationPinAnimatorView;
                if (pinAnimator == null || !pinAnimator.gameObject.activeInHierarchy)
                {
                    continue;
                }

                Animator mainAnim = PinAnimatorAnimatorField?.GetValue(pinAnimator) as Animator;
                if (mainAnim != null && mainAnim.enabled)
                {
                    mainAnim.Update(stepSeconds);
                }

                if (pinAnimator.pins != null)
                {
                    for (int i = 0; i < pinAnimator.pins.Count; i++)
                    {
                        UpdatePinAnimator(pinAnimator.pins[i], stepSeconds);
                    }
                }

                if (pinAnimator.overflowPins != null)
                {
                    for (int i = 0; i < pinAnimator.overflowPins.Count; i++)
                    {
                        UpdatePinAnimator(pinAnimator.overflowPins[i], stepSeconds);
                    }
                }
            }
        }

        private static void UpdatePinAnimator(DestinationPinView pin, float stepSeconds)
        {
            if (pin == null || !pin.gameObject.activeInHierarchy)
            {
                return;
            }

            Animator anim = PinViewAnimatorField?.GetValue(pin) as Animator;
            if (anim != null && anim.enabled)
            {
                anim.Update(stepSeconds);
            }
        }

        private static Texture2D CreateScaledCopy(RenderTexture sourceRT, int targetW, int targetH)
        {
            RenderTexture scaledRT = RenderTexture.GetTemporary(targetW, targetH, 0, RenderTextureFormat.ARGB32);
            RenderTexture prev = RenderTexture.active;
            try
            {
                Graphics.Blit(sourceRT, scaledRT);
                RenderTexture.active = scaledRT;
                var tex = new Texture2D(targetW, targetH, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0f, 0f, targetW, targetH), 0, 0);
                tex.Apply(false, false);
                return tex;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(scaledRT);
            }
        }

        internal static bool ScheduleRecordedCommands(
            MotorwaysGame replayGame,
            RunRecording recording,
            CityDefinition cityDefinition,
            GameRules rules,
            bool skipInitCity)
        {
            if (replayGame == null || recording == null)
            {
                return false;
            }

            ISimulation sim = replayGame.Simulation;
            IScope scope = replayGame.Scope;
            int scheduled = 0;
            bool foundInitCity = skipInitCity;

            for (int i = 0; i < recording.Commands.Count; i++)
            {
                RecordedCommand rec = recording.Commands[i];
                try
                {
                    using (var reader = new BinaryReader(new MemoryStream(rec.Data)))
                    {
                        Command cmd = scope.Import<Command>(reader);
                        if (cmd == null)
                        {
                            Plugin.Log?.LogWarning($"Failed to deserialize recorded command #{i} ({rec.TypeName}) at frame {rec.FrameIndex}.");
                            continue;
                        }

                        if (cmd is InitCityCommand initCmd)
                        {
                            if (skipInitCity)
                            {
                                scope.Release(initCmd);
                                continue;
                            }

                            initCmd.Rules = rules;
                            initCmd.CityDefinition = cityDefinition;
                            foundInitCity = true;
                        }

                        cmd.FrameIndex = rec.FrameIndex;
                        sim.ScheduleCommand(cmd);
                        scheduled++;
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"Exception deserializing recorded command #{i} ({rec.TypeName}): {ex.Message}");
                }
            }

            PlayingBackSimJournalField?.SetValue(replayGame, true);
            Plugin.Log?.LogInfo($"Scheduled {scheduled}/{recording.Commands.Count} commands into isolated replay simulation.");
            return foundInitCity;
        }

        private static int MakeEven(int value)
        {
            return (value & 1) == 0 ? value : value + 1;
        }
    }

    /// <summary>
    /// Injects our recorded command log into MotorwaysGame.Start() when initializing the isolated replay game,
    /// mirroring Mini Motorways' built-in TryLoadSimulationJournal path.
    /// </summary>
    [HarmonyPatch(typeof(MotorwaysGame), "TryLoadSimulationJournal")]
    internal static class MotorwaysGameReplayJournalPatch
    {
        private static bool Prefix(MotorwaysGame __instance, GameRules rules, ref bool __result)
        {
            if (ReferenceEquals(__instance, ReplayEngine.ActiveReplayGame) && ReplayEngine.PendingReplayRecording != null)
            {
                __result = ReplayEngine.ScheduleRecordedCommands(
                    __instance,
                    ReplayEngine.PendingReplayRecording,
                    ReplayEngine.PendingReplayCityDefinition,
                    rules,
                    skipInitCity: false);
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Guarantees our isolated replay game never triggers saves, statistics, or sound effects.
    /// </summary>
    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.TrySave))]
    internal static class MotorwaysGameReplayNoSavePatch
    {
        private static bool Prefix(MotorwaysGame __instance, ref bool __result)
        {
            if (ReferenceEquals(__instance, ReplayEngine.ActiveReplayGame))
            {
                __result = false;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.RecordGameStatistics))]
    internal static class MotorwaysGameReplayNoStatsPatch
    {
        private static bool Prefix(MotorwaysGame __instance)
        {
            return !ReferenceEquals(__instance, ReplayEngine.ActiveReplayGame);
        }
    }

    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.StartAudio))]
    internal static class MotorwaysGameReplayNoAudioPatch
    {
        private static bool Prefix(MotorwaysGame __instance)
        {
            return !ReferenceEquals(__instance, ReplayEngine.ActiveReplayGame);
        }
    }

    [HarmonyPatch(typeof(AudioSystem), nameof(AudioSystem.ScheduleEvent))]
    internal static class AudioSystemReplaySilencePatch
    {
        private static bool Prefix()
        {
            return !ReplayEngine.IsReplaying;
        }
    }

    [HarmonyPatch(typeof(ChallengeSystem), nameof(ChallengeSystem.GetActiveDailyChallengeSaves))]
    internal static class ChallengeSystemReplaySafetyPatch
    {
        private static bool Prefix(ref List<MotorwaysGameJournalSave> __result)
        {
            if (ReplayEngine.IsReplaying)
            {
                __result = new List<MotorwaysGameJournalSave>(0);
                return false;
            }

            return true;
        }
    }
}
