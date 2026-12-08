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
using Motorways.Constants;
using Motorways.Models;
using Motorways.Themes;
using Motorways.Utility;
using Motorways.Views;
using Motorways.Views.Boats;
using Motorways.Views.Trains;
using Server;
using Clock = Server.Clock;
using UnityEngine;
using Utils;
using Utils.Geometry;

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
        internal int ExposedUpgradeVisualLayerCount;
        internal int RestoredLayerCount;
        internal string AppliedThemeName;
        internal bool HadActiveMotorwayHandles;
        internal int SuppressedPulseAlertCount;
        internal int ActivePulseViewsSeenDuringRender;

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
        private static readonly FieldInfo ViewClientOnFirstFrameField = AccessTools.Field(typeof(ViewClient), "_onFirstFrame");
        private static readonly FieldInfo DestPinAnimatorField = AccessTools.Field(typeof(DestinationView), "_pinAnimatorToUse");
        private static readonly FieldInfo DestIsShowingPinsField = AccessTools.Field(typeof(DestinationView), "_isShowingPins");
        private static readonly FieldInfo PinAnimatorAnimatorField = AccessTools.Field(typeof(DestinationPinAnimatorView), "_animator");
        private static readonly FieldInfo PinAnimatorTimerPinField = AccessTools.Field(typeof(DestinationPinAnimatorView), "_timerPin");
        private static readonly FieldInfo PinAnimatorCooldownField = AccessTools.Field(typeof(DestinationPinAnimatorView), "_newPinCooldown");
        private static readonly FieldInfo PinAnimatorPostponementField = AccessTools.Field(typeof(DestinationPinAnimatorView), "_newPinPostponement");
        private static readonly MethodInfo PinAnimatorSetPinCountMethod = AccessTools.Method(typeof(DestinationPinAnimatorView), "SetPinCount", new[] { typeof(int) });
        private static readonly FieldInfo TimerPinRendererField = AccessTools.Field(typeof(TimerPinView), "_timerRenderer");
        private static readonly FieldInfo PinViewAnimatorField = AccessTools.Field(typeof(DestinationPinView), "_animator");
        private static readonly FieldInfo PinViewSpriteStatesField = AccessTools.Field(typeof(DestinationPinView), "_spriteRendererStates");
        private static readonly FieldInfo PlayingBackSimJournalField = AccessTools.Field(typeof(MotorwaysGame), "_playingBackSimJournal");
        private static readonly FieldInfo ContainerNewCityField = AccessTools.Field(typeof(GameContainerScreen), "_newCity");
        private static readonly FieldInfo VehicleTrailField = AccessTools.Field(typeof(VehicleView), "_trail");
        private static readonly FieldInfo TrainTrailsField = AccessTools.Field(typeof(TrainView), "_trails");
        private static readonly FieldInfo BoatTrailComponentField = AccessTools.Field(typeof(BoatView), "_boatTrail");
        private static readonly FieldInfo BoatTrailRendererField = AccessTools.Field(typeof(BoatTrail), "_boatTrailRenderer");
        private static readonly MethodInfo BoatTrailUpdatePositionMethod = AccessTools.Method(typeof(BoatTrail), "UpdatePosition");
        private static readonly FieldInfo TrailLineField = AccessTools.Field(typeof(VehicleTrailRenderer), "_line");
        private static readonly FieldInfo TrailLifetimeField = AccessTools.Field(typeof(VehicleTrailRenderer), "_lifetime");
        private static readonly FieldInfo MotorwayEndEdgesField = AccessTools.Field(typeof(MotorwayGeometryInfo), "_motorwayEndEdges");
        private static readonly FieldInfo MotorwayPolygonsField = AccessTools.Field(typeof(MotorwayGeometryInfo), "_motorwayPolygons");
        private static readonly FieldInfo MotorwayBoundsField = AccessTools.Field(typeof(MotorwayGeometryInfo), "_motorwayBounds");
        private static readonly FieldInfo DebugRenderSetManagerField = AccessTools.Field(typeof(MotorwaysGame), "_debugRenderSetManager");
        private static readonly FieldInfo ThemeCurrentMapDefinitionField = AccessTools.Field(typeof(MotorwaysThemeDatabase), "_currentMapDefinition");
        private static readonly FieldInfo ThemeBoundRenderersField = AccessTools.Field(typeof(ThemeMaterialCollection), "_boundRenderers");
        private static readonly FieldInfo ThemePerGroupRenderersField = AccessTools.Field(typeof(PerGroupMaterialBindings), "_renderersWithColors");
        private static readonly int BigPinActiveHash = Animator.StringToHash("BigPinActive");
        private static readonly int InnerColorShaderId = Shader.PropertyToID("_InnerColor");

        // Guard flags for Harmony suppression patches during isolated replay execution.
        internal static MotorwaysGame ActiveReplayGame { get; private set; }
        internal static RunRecording PendingReplayRecording { get; private set; }
        internal static CityDefinition PendingReplayCityDefinition { get; private set; }
        internal static bool IsReplaying => ActiveReplayGame != null || RunRecorder.IsCreatingReplayGame;
        internal static int SuppressedPulseAlertsDuringRender { get; set; }

        private const int MaxPreviewFrames = 140;
        private const int MaxPreviewDimension = 540;

        public static IEnumerator RenderReplayCoroutine(
            MonoBehaviour coroutineHost,
            IScope appScope,
            RunRecording recording,
            ReplayRenderOptions options,
            IReplayEncoder encoder,
            GameObject cachedCityPrefab,
            Action<GameObject> onCityPrefabLoaded,
            Func<bool> isCancelled,
            Action<float, string, Texture2D> onProgress,
            Action<ReplayRenderResult> onComplete,
            bool syncLiveCamera = false,
            bool capturePreviewFrames = false,
            Func<int, int, int, Texture> createOverlayTexture = null,
            Material overlayBlitMaterial = null)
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
            Dictionary<GameObject, int> modifiedLayers = new Dictionary<GameObject, int>();
            Dictionary<Transform, float> modifiedLocalZ = new Dictionary<Transform, float>();
            GameObject captureCamObj = null;
            RenderTexture captureRT = null;
            Texture overlayTex = null;
            Texture2D captureTex = null;

            // Snapshot GameCamera full transform & settings so GameOverScreen's world-space canvas
            // never gets rotated, shifted, or skewed when returning from the GIF editor.
            bool hasCameraSnapshot = gameCamera != null;
            Vector3 prevCamPos = hasCameraSnapshot ? gameCamera.transform.position : Vector3.zero;
            Quaternion prevCamRot = hasCameraSnapshot ? gameCamera.transform.rotation : Quaternion.identity;
            float prevCamOrtho = hasCameraSnapshot ? gameCamera.OrthographicSize : 10f;
            bool previousPostProcessing = hasCameraSnapshot && gameCamera.PostProcessingEnabled;

            int previousVolume = activePlayer != null ? activePlayer.VolumeSetting : 0;
            MapDefinition previousThemeMapDef = themeDatabase != null
                ? ThemeCurrentMapDefinitionField?.GetValue(themeDatabase) as MapDefinition
                : null;
            bool switchedThemeMapDef = false;
            bool suspendedBaseGame = false;
            bool hidActiveCity = false;
            bool loggedTrailDiag = false;
            bool loggedTimerPinDiag = false;
            bool loggedSmallPinDiag = false;
            SuppressedPulseAlertsDuringRender = 0;

            try
            {
                onProgress?.Invoke(0.02f, "Loading city...", null);
                yield return null;

                if (isCancelled != null && isCancelled())
                {
                    result.Cancelled = true;
                    yield break;
                }

                // 1. Load the map prefab FIRST (while the active city remains visible so there is
                // zero black flash during async asset loading). AssetBundleUtility.LoadPrefabAsync
                // immediately calls AssetBundle.Unload(false) after loading so future runs on the
                // same map never collide on duplicate AssetBundles.
                MapDefinition mapDef = recording.MapDefinition;
                GameObject cityPrefab = cachedCityPrefab;
                if (cityPrefab == null)
                {
                    if (coroutineHost == null)
                    {
                        result.ErrorMessage = "Missing coroutine host to load city prefab.";
                        yield break;
                    }

                    AssetBundleUtility.AsyncLoadResult cityLoader =
                        AssetBundleUtility.LoadPrefabAsync(mapDef.mapAssetBundle, mapDef.mapPrefabName, coroutineHost);
                    float loadWait = 0f;
                    while (cityLoader != null && !cityLoader.HasValue && loadWait < 15f)
                    {
                        if (isCancelled != null && isCancelled())
                        {
                            result.Cancelled = true;
                            yield break;
                        }

                        loadWait += Time.unscaledDeltaTime;
                        yield return null;
                    }

                    cityPrefab = cityLoader?.asset as GameObject;
                    if (cityPrefab != null)
                    {
                        onCityPrefabLoaded?.Invoke(cityPrefab);
                    }
                }

                if (cityPrefab == null)
                {
                    result.ErrorMessage = $"Could not load map prefab '{mapDef.mapPrefabName}'.";
                    yield break;
                }

                // 2. Suspend & hide the active finished game now that the replay prefab is ready.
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

                // Ensure the theme database targets the recording's map when rendering outside an active
                // match (e.g. headless CLI renders from Main Menu where _currentMapDefinition is still the
                // Menu map), while preserving the player's live active theme & colorblind palette as-is.
                if (themeDatabase != null)
                {
                    if (mapDef != null && !ReferenceEquals(previousThemeMapDef, mapDef))
                    {
                        themeDatabase.SetCurrentMapDefinition(mapDef, 0f);
                        themeDatabase.UpdateThemeFromCurrentDefinition(true);
                        themeDatabase.SnapCurrentTransition();
                        themeDatabase.Tick(1f);
                        switchedThemeMapDef = true;
                    }

                    themeDatabase.materialCollection?.SetWorldGridThickness(0f);
                }

                Theme activeTheme = themeDatabase != null ? themeDatabase.TargetTheme : null;
                result.AppliedThemeName = activeTheme != null ? activeTheme.name : string.Empty;
                if (activeTheme != null)
                {
                    foreach (IThemeComponent tc in cityThemeComponents)
                    {
                        tc.ApplyTheme(activeTheme);
                    }
                }

                // 4. Compute output aspect ratio from the final playable area, then track the city's
                // natural camera zoom-out curve (ClockModel.ExpansionTime) per frame so the GIF
                // starts zoomed in and pulls back smoothly to reveal the full map like live gameplay.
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

                RectFixed finalPlayableTiles = replayCity.GetSimulationPlayableAreaAtTime(
                    framingExpansionTime,
                    City.PlayableAreaRoundingType.AllowPartialTiles);

                float tileW = (float)TilemapModel.TileWidth;
                float finalPadWorld = tileW * 1.5f;
                float finalPlayableHeightTiles = Mathf.Max(1f, (float)finalPlayableTiles.height);
                float finalWorldWidth = Mathf.Max(tileW * 8f, (float)finalPlayableTiles.width * tileW + finalPadWorld * 2f);
                float finalWorldHeight = Mathf.Max(tileW * 6f, (float)finalPlayableTiles.height * tileW + finalPadWorld * 2f);

                float aspect = finalWorldWidth / finalWorldHeight;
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
                captureCam.transform.rotation = Quaternion.identity;
                ApplyPlayableAreaCameraFraming(captureCam, replayCity, clockModel.ExpansionTime, finalPlayableHeightTiles, targetAspect);

                if (createOverlayTexture != null)
                {
                    try
                    {
                        overlayTex = createOverlayTexture(outWidth, outHeight, captureRT.antiAliasing);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log?.LogWarning($"Failed to capture Photo Mode text overlay texture: {ex.Message}");
                        overlayTex = null;
                    }
                }

                if (syncLiveCamera && gameCamera != null && gameCamera.DefaultCamera != null)
                {
                    ApplyPlayableAreaCameraFraming(
                        gameCamera.DefaultCamera,
                        replayCity,
                        clockModel.ExpansionTime,
                        finalPlayableHeightTiles,
                        gameCamera.DefaultCamera.aspect);
                    gameCamera.transform.rotation = Quaternion.identity;
                }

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
                EnsureMotorwayGeometryReady(replayViewClient, tickInterval);
                replayViewClient.Tick(tickInterval, 0f);
                ConfigureReplayViews(replayViewClient, options, activeTheme, resetTrails: true);

                SimulationConstantsData simConstants = replayGame.Scope.Get<SimulationConstantsData>();
                VisualConstantsData visualConstants = appScope.Get<VisualConstantsData>();
                float gracePeriod = simConstants != null ? (float)simConstants.GracePeriodTime : 2f;
                float minOvercrowdForBigPin = visualConstants != null ? visualConstants.MinOvercrowdingTimeBeforeTimerPin : 0.5f;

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

                    // Enforce car/train trails, headlights, and base pip/alert visibility.
                    ConfigureReplayViews(replayViewClient, options, activeTheme, resetTrails: false);

                    if (!loggedTrailDiag)
                    {
                        loggedTrailDiag = TryLogFirstVehicleTrailDiagnostics(replayViewClient);
                    }

                    // Expose layer-5 (UI) motorway number badges and traffic-light / roundabout /
                    // motorway-endpoint interaction circles onto captureCam in ALL pip modes,
                    // matching both live gameplay and vanilla MovieScreen GIFs.
                    int layersBeforeUpgrades = modifiedLayers.Count;
                    bool hasHandleCanvases = EnsureUpgradeVisualsVisibleOnCaptureCamera(
                        replayViewClient,
                        captureCam,
                        modifiedLayers);
                    result.ExposedUpgradeVisualLayerCount += modifiedLayers.Count - layersBeforeUpgrades;
                    if (hasHandleCanvases)
                    {
                        result.HadActiveMotorwayHandles = true;
                    }

                    // Sync pin counts to exact simulation demand, flush pin/big-pin animators,
                    // move unculled layer-5 pin renderers onto captureCam, and snap big timer pins.
                    if (options.ShowPins)
                    {
                        UpdatePinAnimatorsAndTimers(
                            replayViewClient,
                            captureCam,
                            activeTheme,
                            gracePeriod,
                            minOvercrowdForBigPin,
                            modifiedLayers,
                            modifiedLocalZ,
                            ref loggedTimerPinDiag,
                            ref loggedSmallPinDiag);
                    }

                    // Track whether any spawn/overcrowd pulse views leaked into the replay scene.
                    result.ActivePulseViewsSeenDuringRender += CountActivePulseViews(replayViewClient);

                    // Flush world-space Canvas layouts/meshes (e.g. newly spawned MotorwayHandle badges)
                    // before manual offscreen Camera.Render() on the same frame.
                    if (hasHandleCanvases)
                    {
                        Canvas.ForceUpdateCanvases();
                    }

                    // Update camera zoom & center to follow Mini Motorways' natural map expansion curve.
                    ApplyPlayableAreaCameraFraming(
                        captureCam,
                        replayCity,
                        clockModel.ExpansionTime,
                        finalPlayableHeightTiles,
                        targetAspect);

                    if (syncLiveCamera && gameCamera != null && gameCamera.DefaultCamera != null)
                    {
                        ApplyPlayableAreaCameraFraming(
                            gameCamera.DefaultCamera,
                            replayCity,
                            clockModel.ExpansionTime,
                            finalPlayableHeightTiles,
                            gameCamera.DefaultCamera.aspect);
                        gameCamera.transform.rotation = Quaternion.identity;
                    }

                    // Render offscreen frame and composite optional Photo Mode text overlay cleanly.
                    captureCam.Render();
                    if (overlayTex != null)
                    {
                        if (overlayBlitMaterial != null)
                        {
                            Graphics.Blit(overlayTex, captureRT, overlayBlitMaterial);
                        }
                        else
                        {
                            Graphics.Blit(overlayTex, captureRT);
                        }
                    }

                    RenderTexture previousActive = RenderTexture.active;
                    RenderTexture.active = captureRT;
                    captureTex.ReadPixels(new Rect(0f, 0f, outWidth, outHeight), 0, 0);
                    captureTex.Apply(false, false);
                    RenderTexture.active = previousActive;

                    encoder.AddFrame(captureTex);
                    result.EncodedFrameCount++;

                    Texture2D previewCopy = null;
                    if (capturePreviewFrames && (frameIndex % previewStride == 0 || frameIndex == totalFrames - 1))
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
                result.SuppressedPulseAlertCount = SuppressedPulseAlertsDuringRender;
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

                if (overlayTex != null)
                {
                    if (overlayTex is RenderTexture rtOverlay)
                    {
                        rtOverlay.Release();
                    }

                    UnityEngine.Object.Destroy(overlayTex);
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

                // Restore any layer or Z overrides on pooled replay views before releasing replayGame.
                int restoredLayers = 0;
                foreach (KeyValuePair<GameObject, int> entry in modifiedLayers)
                {
                    if (entry.Key != null)
                    {
                        entry.Key.layer = entry.Value;
                        restoredLayers++;
                    }
                }
                result.RestoredLayerCount = restoredLayers;
                modifiedLayers.Clear();

                foreach (KeyValuePair<Transform, float> entry in modifiedLocalZ)
                {
                    if (entry.Key != null)
                    {
                        Vector3 lp = entry.Key.localPosition;
                        lp.z = entry.Value;
                        entry.Key.localPosition = lp;
                    }
                }
                modifiedLocalZ.Clear();

                if (replayGame != null)
                {
                    try
                    {
                        CleanDestinationPinsBeforeRelease(replayGame);

                        // Vanilla UpgradeDatabaseModel.Reset() omits numChoicesMade = 0, while each
                        // replayed SelectUpgradeCommand decrements numChoicesMade without GameUpgradeScreen
                        // incrementing it first. Resetting it before releasing back to the ObjectPool
                        // prevents subsequent live games from inheriting a negative numChoicesMade and
                        // crashing in GameplayEventHandler.ShowUpgradeScreen().
                        UpgradeDatabaseModel replayUpgrades = replayGame.Simulation?.GetModel<UpgradeDatabaseModel>();
                        if (replayUpgrades != null)
                        {
                            replayUpgrades.numChoicesMade = 0;
                        }

                        if (replayCityDef != null && DebugRenderSetManagerField?.GetValue(replayGame) is IDebugRenderSetManager debugRenderMgr)
                        {
                            debugRenderMgr.Unregister(replayCityDef);
                        }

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
                PruneDestroyedRenderers(themeDatabase);

                if (switchedThemeMapDef && themeDatabase != null && previousThemeMapDef != null)
                {
                    try
                    {
                        themeDatabase.SetCurrentMapDefinition(previousThemeMapDef, 0f);
                        themeDatabase.UpdateThemeFromCurrentDefinition(true);
                        themeDatabase.SnapCurrentTransition();
                        themeDatabase.Tick(1f);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log?.LogWarning($"Failed to restore theme map definition after replay: {ex.Message}");
                    }
                }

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
            // When simTimePerFrame <= trailWindow, this loop is skipped so trails flow continuously.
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
                // Use _onFirstFrame = true for this snap tick so newly created TileViews that already
                // have mothballed roads take TransitionStyle.Snap instead of dereferencing null _completeSignature.
                ConfigureReplayViews(viewClient, options, activeTheme, resetTrails: true);
                tickInterval.Delta = 0.01f;
                tickInterval.UnsyncedDelta = 0.01f;
                EnsureMotorwayGeometryReady(viewClient, tickInterval);
                ViewClientOnFirstFrameField?.SetValue(viewClient, true);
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
                    EnsureMotorwayGeometryReady(viewClient, tickInterval);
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

        private static void ConfigureBoatTrail(BoatView boat, bool resetTrails)
        {
            BoatTrail boatTrail = BoatTrailComponentField?.GetValue(boat) as BoatTrail;
            if (boatTrail == null)
            {
                return;
            }

            VehicleTrailRenderer trailRenderer = BoatTrailRendererField?.GetValue(boatTrail) as VehicleTrailRenderer;
            if (trailRenderer != null && resetTrails)
            {
                bool wasEnabled = trailRenderer.enabled;
                trailRenderer.enabled = false;
                if (wasEnabled)
                {
                    trailRenderer.enabled = true;
                }
            }

            // Ensure BoatTrail shader uniforms (_TrailTime, _TrailTimeEnd, _OverallOpacity)
            // are updated before offscreen Camera.Render(), since MonoBehaviour.Update() does
            // not run between sub-steps within a single Unity frame.
            if (!resetTrails)
            {
                BoatTrailUpdatePositionMethod?.Invoke(boatTrail, null);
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

            foreach (BoatView boat in viewClient.GetViews<BoatView>())
            {
                if (boat != null)
                {
                    ConfigureBoatTrail(boat, resetTrails: false);
                }
            }
        }

        /// <summary>
        /// Moves layer-5 (UI) motorway number badges (world-space Canvas on MotorwayHandle) and
        /// white interaction circles (InteractionCircleView on TrafficLightView, RoundaboutView,
        /// MotorwayView endpoints, and UnbuiltMotorwayView) onto DefaultLayerId for offscreen
        /// captureCam rendering, recording original layers in modifiedLayers for restoration.
        /// </summary>
        private static bool EnsureUpgradeVisualsVisibleOnCaptureCamera(
            ViewClient viewClient,
            Camera captureCam,
            Dictionary<GameObject, int> modifiedLayers)
        {
            if (viewClient == null || captureCam == null)
            {
                return false;
            }

            bool hasHandleCanvases = false;

            foreach (MotorwayView mv in viewClient.GetViews<MotorwayView>())
            {
                if (mv == null)
                {
                    continue;
                }

                MoveUnculledRenderersToDefaultLayer(mv.gameObject, captureCam, modifiedLayers);
                if (mv.handleView != null && mv.handleView.gameObject.activeInHierarchy)
                {
                    hasHandleCanvases = true;
                }
            }

            foreach (UnbuiltMotorwayView umv in viewClient.GetViews<UnbuiltMotorwayView>())
            {
                if (umv == null)
                {
                    continue;
                }

                MoveUnculledRenderersToDefaultLayer(umv.gameObject, captureCam, modifiedLayers);
                if (umv.gameObject.activeInHierarchy)
                {
                    hasHandleCanvases = true;
                }
            }

            foreach (TrafficLightView tl in viewClient.GetViews<TrafficLightView>())
            {
                if (tl != null)
                {
                    MoveUnculledRenderersToDefaultLayer(tl.gameObject, captureCam, modifiedLayers);
                }
            }

            foreach (RoundaboutView rb in viewClient.GetViews<RoundaboutView>())
            {
                if (rb != null)
                {
                    MoveUnculledRenderersToDefaultLayer(rb.gameObject, captureCam, modifiedLayers);
                }
            }

            return hasHandleCanvases;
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

            foreach (BoatView boat in viewClient.GetViews<BoatView>())
            {
                if (boat != null)
                {
                    ConfigureBoatTrail(boat, resetTrails);
                }
            }

            // Configure DestinationView pins according to the user's Pins toggle.
            bool showPins = options.ShowPins;
            foreach (DestinationView dest in viewClient.GetViews<DestinationView>())
            {
                if (dest == null)
                {
                    continue;
                }

                ApplyPinsVisibilityToDestination(dest, showPins);
            }

            // Show transient vehicle pickup PinViews only when Pins are enabled.
            foreach (PinView pinView in viewClient.GetViews<PinView>())
            {
                if (pinView != null)
                {
                    pinView.SetGameobjectActive(showPins);
                }
            }

            // Always disable building-spawn, building-upgrade, disconnected-building, and overcrowding
            // pulse indicators (both white AlertView circles and building-colored IndicatorEchoView rings)
            // so sped-up timelapse GIFs stay crisp and non-flashy.
            foreach (BuildingsIndicatorView indicatorView in viewClient.GetViews<BuildingsIndicatorView>())
            {
                if (indicatorView != null)
                {
                    indicatorView.AlertsEnabled = false;
                    indicatorView.StopPulsing();
                }
            }

            foreach (AlertView alertView in viewClient.GetViews<AlertView>())
            {
                if (alertView != null)
                {
                    alertView.SetGameobjectActive(false);
                }
            }

            foreach (IndicatorEchoView echoView in viewClient.GetViews<IndicatorEchoView>())
            {
                if (echoView != null)
                {
                    echoView.SetGameobjectActive(false);
                }
            }

            foreach (IndicatorArrowView arrowView in viewClient.GetViews<IndicatorArrowView>())
            {
                if (arrowView != null)
                {
                    arrowView.SetGameobjectActive(false);
                }
            }
        }

        private static int CountActivePulseViews(ViewClient viewClient)
        {
            if (viewClient == null)
            {
                return 0;
            }

            int count = 0;
            foreach (AlertView av in viewClient.GetViews<AlertView>())
            {
                if (av != null && av.gameObject.activeInHierarchy) count++;
            }

            foreach (IndicatorEchoView ev in viewClient.GetViews<IndicatorEchoView>())
            {
                if (ev != null && ev.gameObject.activeInHierarchy) count++;
            }

            return count;
        }

        private static void ApplyPinsVisibilityToDestination(DestinationView dest, bool showPins)
        {
            if (!showPins)
            {
                dest.SetPinViewVisible(false);
                return;
            }

            // IMPORTANT: Do NOT call dest.SetPinViewVisible(true) every frame!
            // DestinationView.SetPinViewVisible(true) blindly enables EVERY Renderer under _pinAnimatorToUse,
            // which force-enables TimerPinView's solid-white OutsideFlash overlay (sortingOrder=6) after
            // BigPinIdle has already turned it off. Fresh/pooled DestinationViews already start with
            // _isShowingPins == true and their exact prefab/animator renderer states intact.
            DestinationPinAnimatorView pinAnimator = DestPinAnimatorField?.GetValue(dest) as DestinationPinAnimatorView;
            if (pinAnimator == null)
            {
                return;
            }

            DestIsShowingPinsField?.SetValue(dest, true);
        }

        /// <summary>
        /// Safely strips any destroyed Unity Renderer entries from ThemeMaterialCollection and
        /// PerGroupMaterialBindings so ThemeDatabase.Tick never hits a NullReferenceException
        /// in Renderer.SetPropertyBlock after releasing an isolated replay city.
        /// </summary>
        internal static void PruneDestroyedRenderers(MotorwaysThemeDatabase themeDatabase)
        {
            if (themeDatabase == null)
            {
                return;
            }

            try
            {
                if (themeDatabase.materialCollection != null && ThemeBoundRenderersField != null)
                {
                    if (ThemeBoundRenderersField.GetValue(themeDatabase.materialCollection) is Dictionary<ThemedMaterialType, List<Renderer>> boundDict)
                    {
                        foreach (List<Renderer> list in boundDict.Values)
                        {
                            if (list == null) continue;
                            for (int i = list.Count - 1; i >= 0; i--)
                            {
                                if (list[i] == null) list.RemoveAt(i);
                            }
                        }
                    }
                }

                if (themeDatabase.perGroupMaterials != null && ThemePerGroupRenderersField != null)
                {
                    object dictObj = ThemePerGroupRenderersField.GetValue(themeDatabase.perGroupMaterials);
                    if (dictObj is System.Collections.IDictionary dict)
                    {
                        foreach (object val in dict.Values)
                        {
                            if (val == null) continue;
                            FieldInfo boundListField = AccessTools.Field(val.GetType(), "boundRenderers");
                            if (boundListField?.GetValue(val) is List<Renderer> list)
                            {
                                for (int i = list.Count - 1; i >= 0; i--)
                                {
                                    if (list[i] == null) list.RemoveAt(i);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"PruneDestroyedRenderers encountered an exception: {ex.Message}");
            }
        }

        private static void EnsureMotorwayGeometryReady(ViewClient viewClient, TimeInterval tickInterval)
        {
            if (viewClient == null)
            {
                return;
            }

            bool hasAnyMotorway = false;
            foreach (MotorwayView mv in viewClient.GetViews<MotorwayView>())
            {
                if (mv == null)
                {
                    continue;
                }

                hasAnyMotorway = true;
                if (mv.Spline == null || mv.Spline.spline == null)
                {
                    try
                    {
                        mv.Tick(tickInterval, 0f);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log?.LogWarning($"Pre-tick MotorwayView failed: {ex.Message}");
                    }
                }
            }

            if (!hasAnyMotorway)
            {
                return;
            }

            foreach (TilemapView tilemap in viewClient.GetViews<TilemapView>())
            {
                if (tilemap == null || tilemap.MotorwayGeometryInfo == null)
                {
                    continue;
                }

                EnsureGeometryInfoInitialized(tilemap.MotorwayGeometryInfo);
                if (tilemap.MotorwayCount > 0 && tilemap.MotorwayGeometryInfo.EndEdges.Count < tilemap.MotorwayCount)
                {
                    try
                    {
                        tilemap.Tick(tickInterval, 0f);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log?.LogWarning($"Pre-tick TilemapView failed: {ex.Message}");
                    }

                    EnsureGeometryInfoInitialized(tilemap.MotorwayGeometryInfo);
                }
            }
        }

        internal static void EnsureGeometryInfoInitialized(MotorwayGeometryInfo info)
        {
            if (info == null)
            {
                return;
            }

            if (info.EndEdges == null && MotorwayEndEdgesField != null)
            {
                MotorwayEndEdgesField.SetValue(info, new Dictionary<int, MotorwayGeometryInfo.MotorwayEndEdges>());
            }

            if (info.Polygons == null && MotorwayPolygonsField != null)
            {
                MotorwayPolygonsField.SetValue(info, new Dictionary<int, MotorwayPolygon>());
            }

            if (info.Bounds == null && MotorwayBoundsField != null)
            {
                MotorwayBoundsField.SetValue(info, new Dictionary<int, AxisAlignedBoundingBox>());
            }
        }

        private static void UpdatePinAnimatorsAndTimers(
            ViewClient viewClient,
            Camera captureCam,
            Theme activeTheme,
            float gracePeriod,
            float minOvercrowdForBigPin,
            Dictionary<GameObject, int> modifiedLayers,
            Dictionary<Transform, float> modifiedLocalZ,
            ref bool loggedTimerPinDiag,
            ref bool loggedSmallPinDiag)
        {
            // Ensure transient vehicle pickup PinViews are on a layer visible to captureCam.
            if (captureCam != null)
            {
                foreach (PinView pv in viewClient.GetViews<PinView>())
                {
                    if (pv != null)
                    {
                        MoveUnculledRenderersToDefaultLayer(pv.gameObject, captureCam, modifiedLayers);
                    }
                }
            }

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

                DestinationModel model = dest.Model;
                float overcrowd = model != null ? model.GetMidStepOvercrowdingTime(0f) : 0f;
                bool shouldShowBigPin = overcrowd > minOvercrowdForBigPin;

                // 1. Sync BigPinActive state and flush main DestinationPinAnimatorView state machine
                // in small 0.25s increments so BigPinAppear (1.67s) evaluates its OutsideFlash alpha fade
                // (1.0 -> 0.0 at normT=0.6..0.9) before SquareBigPinIdle disables the Animator.
                Animator mainAnim = PinAnimatorAnimatorField?.GetValue(pinAnimator) as Animator;
                bool bigPinChanged = false;
                if (mainAnim != null)
                {
                    bool currentlyBig = mainAnim.GetBool(BigPinActiveHash);
                    if (currentlyBig != shouldShowBigPin)
                    {
                        bigPinChanged = true;
                        mainAnim.enabled = true;
                        mainAnim.SetBool(BigPinActiveHash, shouldShowBigPin);
                    }

                    if (mainAnim.enabled)
                    {
                        FlushMainPinAnimator(mainAnim);
                    }
                }

                // 2. Sync visible pin count directly to model.TotalDemand!
                // During Phase 1 fast-forward (sim.Step() without viewClient.Tick()), vehicle arrivals
                // immediately fire RemovePinForVehicleArrival() -> SetPinCount(_visiblePins - 1) and set
                // a 2.0s postponement, driving _visiblePins deeply negative while Tick() isn't running.
                if (model != null)
                {
                    PinAnimatorCooldownField?.SetValue(pinAnimator, 0f);
                    PinAnimatorPostponementField?.SetValue(pinAnimator, 0f);

                    int targetDemand = model.TotalDemand;
                    if (pinAnimator.VisiblePinCount != targetDemand || bigPinChanged)
                    {
                        PinAnimatorSetPinCountMethod?.Invoke(pinAnimator, new object[] { targetDemand });
                        if (mainAnim != null && pinAnimator.supportsPinCountParameter)
                        {
                            FlushMainPinAnimator(mainAnim);
                        }
                    }
                }

                // 3. Flush small pin animators in small 0.15s steps (with automatic Reset+Show recovery
                // if a pooled/recycled pin ever gets stuck at zero scale while IsVisible == true).
                if (pinAnimator.pins != null)
                {
                    for (int i = 0; i < pinAnimator.pins.Count; i++)
                    {
                        FlushSmallPinAnimator(pinAnimator.pins[i]);
                    }
                }

                if (pinAnimator.overflowPins != null)
                {
                    for (int i = 0; i < pinAnimator.overflowPins.Count; i++)
                    {
                        FlushSmallPinAnimator(pinAnimator.overflowPins[i]);
                    }
                }

                // Apply theme pin colors AFTER any small-pin Reset() recovery above.
                if (activeTheme != null && dest.groupIndex >= 0)
                {
                    pinAnimator.SetPinColors(activeTheme.GetBuildingColor(dest.groupIndex, ThemeComponentGroupTarget.BuildingTop));
                }

                // 4. Mini Motorways places TimerPinView on Unity layer 5 (UI) so GameCamera.UICamera
                // renders it sharp on top of the blurred GameOver city, while DefaultCamera.cullingMask
                // excludes layer 5. Move only our isolated replay's unculled pin renderers onto
                // DefaultLayerId so captureCam renders them without pulling HUD canvases in.
                if (captureCam != null)
                {
                    MoveUnculledRenderersToDefaultLayer(pinAnimator.gameObject, captureCam, modifiedLayers);
                }

                // 5. Snap big timer pin progress, ensure OutsideFlash alpha is 0 when settled in BigPinIdle,
                // and pull TimerPinView's Z cleanly in front of buildings (z=-0.60) and motorways (z=-6.0)
                // so single-pass captureCam rendering matches GameCamera.UICamera's cleared depth buffer.
                TimerPinView timerPin = PinAnimatorTimerPinField?.GetValue(pinAnimator) as TimerPinView;
                if (shouldShowBigPin && timerPin != null && model != null)
                {
                    timerPin.SetTime(
                        0f,
                        overcrowd,
                        dest.MaxOvercrowdingTime,
                        gracePeriod,
                        model.IsOvercrowding,
                        TransitionStyle.Snap);

                    Transform tpTransform = timerPin.transform;
                    if (modifiedLocalZ != null && !modifiedLocalZ.ContainsKey(tpTransform))
                    {
                        modifiedLocalZ[tpTransform] = tpTransform.localPosition.z;
                    }

                    Vector3 tpLocal = tpTransform.localPosition;
                    if (tpLocal.z > -7f)
                    {
                        tpLocal.z = -7f;
                        tpTransform.localPosition = tpLocal;
                    }

                    // Always keep TimerPinView's OutsideFlash (Sprites/Default, ord=6) transparent during
                    // replay so sped-up timelapses never flash white when big overflow pins appear.
                    Renderer[] timerRenderers = timerPin.GetComponentsInChildren<Renderer>(true);
                    for (int i = 0; i < timerRenderers.Length; i++)
                    {
                        if (timerRenderers[i] is SpriteRenderer flashSr && flashSr.gameObject.name == "OutsideFlash" && flashSr.color.a > 0.001f)
                        {
                            Color fc = flashSr.color;
                            fc.a = 0f;
                            flashSr.color = fc;
                        }
                    }

                    if (!loggedTimerPinDiag)
                    {
                        loggedTimerPinDiag = true;
                        MeshRenderer tr = TimerPinRendererField?.GetValue(timerPin) as MeshRenderer;
                        string shaderName = tr != null && tr.sharedMaterial != null && tr.sharedMaterial.shader != null
                            ? tr.sharedMaterial.shader.name
                            : "null";
                        int origLayer = (tr != null && modifiedLayers != null && modifiedLayers.TryGetValue(tr.gameObject, out int savedLayer))
                            ? savedLayer
                            : (tr != null ? tr.gameObject.layer : -1);
                        float innerProg = tr != null && tr.material != null && tr.material.HasProperty("_InnerProgress")
                            ? tr.material.GetFloat("_InnerProgress")
                            : -1f;
                        string innerCol = tr != null && tr.material != null && tr.material.HasProperty(InnerColorShaderId)
                            ? tr.material.GetColor(InnerColorShaderId).ToString()
                            : "none";
                        var partSummaries = new List<string>(timerRenderers.Length);
                        for (int i = 0; i < timerRenderers.Length; i++)
                        {
                            Renderer r = timerRenderers[i];
                            if (r != null)
                            {
                                string s = r.sharedMaterial != null && r.sharedMaterial.shader != null ? r.sharedMaterial.shader.name : "null";
                                string colStr = r is SpriteRenderer sr ? $",c=({sr.color.r:F2},{sr.color.g:F2},{sr.color.b:F2},{sr.color.a:F2})" : string.Empty;
                                partSummaries.Add($"{r.gameObject.name}(L={r.gameObject.layer},ord={r.sortingOrder},en={r.enabled},act={r.gameObject.activeInHierarchy}{colStr},sh={s})");
                            }
                        }

                        Plugin.Log?.LogInfo(
                            $"TimerPin diag: overcrowd={overcrowd:F2}/{dest.MaxOvercrowdingTime:F1}, isOvercrowding={model.IsOvercrowding}, " +
                            $"active={timerPin.gameObject.activeInHierarchy}, lossyScale={timerPin.transform.lossyScale}, pos={timerPin.transform.position}, " +
                            $"camZ={(captureCam != null ? captureCam.transform.position.z : 0f):F1}, origLayer={origLayer}->curLayer={(tr != null ? tr.gameObject.layer : -1)}, " +
                            $"sortingLayerId={(tr != null ? tr.sortingLayerID : -1)}, shader={shaderName}, innerProg={innerProg:F2}, innerCol={innerCol}, " +
                            $"parts=[{string.Join(", ", partSummaries)}]");
                    }
                }
                else if (!loggedSmallPinDiag && model != null && model.TotalDemand > 0 && !shouldShowBigPin && pinAnimator.pins != null && pinAnimator.pins.Count > 0)
                {
                    loggedSmallPinDiag = true;
                    DestinationPinView firstPin = pinAnimator.pins[0];
                    Renderer[] pRenderers = firstPin != null ? firstPin.GetComponentsInChildren<Renderer>(true) : Array.Empty<Renderer>();
                    var pSummaries = new List<string>(pRenderers.Length);
                    for (int i = 0; i < pRenderers.Length; i++)
                    {
                        Renderer r = pRenderers[i];
                        if (r != null)
                        {
                            int origL = (modifiedLayers != null && modifiedLayers.TryGetValue(r.gameObject, out int sl)) ? sl : r.gameObject.layer;
                            string colStr = r is SpriteRenderer sr ? $",a={sr.color.a:F2}" : string.Empty;
                            pSummaries.Add($"{r.gameObject.name}(L={origL}->{r.gameObject.layer},sl={r.sortingLayerID},ord={r.sortingOrder},en={r.enabled},act={r.gameObject.activeInHierarchy},sc={r.transform.lossyScale.x:F2}{colStr})");
                        }
                    }

                    Plugin.Log?.LogInfo(
                        $"SmallPin diag: demand={model.TotalDemand}, visiblePins={pinAnimator.VisiblePinCount}, " +
                        $"pin0Visible={(firstPin != null && firstPin.IsVisible)}, pin0Active={(firstPin != null && firstPin.gameObject.activeInHierarchy)}, " +
                        $"parts=[{string.Join(", ", pSummaries)}]");
                }
            }
        }

        private static void FlushMainPinAnimator(Animator mainAnim)
        {
            // Step in 0.25s increments (up to 3.0s total) rather than huge 2.0s jumps so intermediate
            // keyframes in BigPinAppear (e.g. OutsideFlash fading from alpha 1.0 -> 0.0 at 0.6..0.9)
            // are always evaluated before SquareBigPinIdle disables the Animator.
            for (int flush = 0; flush < 12 && mainAnim.enabled; flush++)
            {
                if (mainAnim.gameObject.activeInHierarchy)
                {
                    mainAnim.Update(0.25f);
                }
            }
        }

        private static void RestoreSmallPinSpriteScales(DestinationPinView pin, bool forceActivateSprites)
        {
            if (pin == null)
            {
                return;
            }

            if (PinViewSpriteStatesField?.GetValue(pin) is List<SpriteRendererState> states)
            {
                for (int i = 0; i < states.Count; i++)
                {
                    SpriteRendererState state = states[i];
                    if (state?.spriteRenderer == null)
                    {
                        continue;
                    }

                    if (forceActivateSprites && !state.spriteRenderer.gameObject.activeSelf)
                    {
                        state.spriteRenderer.gameObject.SetActive(true);
                    }

                    // Cure Unity Mecanim Write Defaults poisoning: when a pooled DestinationView had
                    // overflowed (BigPinActive=true scaling SPR_Pin_Small_BakedCol to 0) and then ran
                    // DestinationPinAnimatorView.Reset() (Update(2f) skipping BigPinDisappear) before
                    // SetActive(false)->SetActive(true), the pin Animator rebound its Write Defaults to
                    // localScale=(0,0,1) and overwrites SPR_Pin_Small_BakedCol to 0 on every Show/IdleShown.
                    Transform t = state.spriteRenderer.transform;
                    if (state.scale.x > 0.05f && t.localScale.x < 0.05f)
                    {
                        t.localScale = state.scale;
                    }
                }
            }
        }

        private static void CleanDestinationPinsBeforeRelease(MotorwaysGame replayGame)
        {
            ViewClient viewClient = replayGame?.Scope?.Get<ViewClient>();
            if (viewClient == null)
            {
                return;
            }

            foreach (DestinationView dest in viewClient.GetViews<DestinationView>())
            {
                if (dest == null)
                {
                    continue;
                }

                DestinationPinAnimatorView pinAnimator = DestPinAnimatorField?.GetValue(dest) as DestinationPinAnimatorView;
                if (pinAnimator == null)
                {
                    continue;
                }

                // Gracefully step BigPinActive back to false in 0.25s increments BEFORE DestinationView.Reset()
                // runs DestinationPinAnimatorView.Reset() (which jumps 2.0s at a time and skips BigPinDisappear),
                // preventing pooled DestinationPinViews from ever getting Write-Defaults poisoned at scale 0!
                Animator mainAnim = PinAnimatorAnimatorField?.GetValue(pinAnimator) as Animator;
                if (mainAnim != null && pinAnimator.gameObject.activeInHierarchy && mainAnim.GetBool(BigPinActiveHash))
                {
                    mainAnim.enabled = true;
                    mainAnim.SetBool(BigPinActiveHash, false);
                    FlushMainPinAnimator(mainAnim);
                }

                if (pinAnimator.pins != null)
                {
                    for (int i = 0; i < pinAnimator.pins.Count; i++)
                    {
                        RestoreSmallPinSpriteScales(pinAnimator.pins[i], forceActivateSprites: false);
                    }
                }

                if (pinAnimator.overflowPins != null)
                {
                    for (int i = 0; i < pinAnimator.overflowPins.Count; i++)
                    {
                        RestoreSmallPinSpriteScales(pinAnimator.overflowPins[i], forceActivateSprites: false);
                    }
                }
            }
        }

        private static void MoveUnculledRenderersToDefaultLayer(GameObject root, Camera captureCam, Dictionary<GameObject, int> modifiedLayers)
        {
            if (root == null || captureCam == null)
            {
                return;
            }

            int camMask = captureCam.cullingMask;

            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null)
                {
                    continue;
                }

                MoveGameObjectIfCulled(r.gameObject, camMask, modifiedLayers);
            }

            // World-space Canvases (e.g. MotorwayHandle number shields) are culled by the Canvas
            // GameObject's layer rather than a Renderer component.
            Canvas[] canvases = root.GetComponentsInChildren<Canvas>(true);
            for (int i = 0; i < canvases.Length; i++)
            {
                Canvas c = canvases[i];
                if (c == null)
                {
                    continue;
                }

                MoveGameObjectIfCulled(c.gameObject, camMask, modifiedLayers);
            }

            CanvasRenderer[] canvasRenderers = root.GetComponentsInChildren<CanvasRenderer>(true);
            for (int i = 0; i < canvasRenderers.Length; i++)
            {
                CanvasRenderer cr = canvasRenderers[i];
                if (cr == null)
                {
                    continue;
                }

                MoveGameObjectIfCulled(cr.gameObject, camMask, modifiedLayers);
            }
        }

        private static void MoveGameObjectIfCulled(GameObject go, int camMask, Dictionary<GameObject, int> modifiedLayers)
        {
            if (go == null)
            {
                return;
            }

            int layer = go.layer;
            if ((camMask & (1 << layer)) == 0)
            {
                if (modifiedLayers != null && !modifiedLayers.ContainsKey(go))
                {
                    modifiedLayers[go] = layer;
                }

                go.layer = LayerConstants.DefaultLayerId;
            }
        }

        private static void FlushSmallPinAnimator(DestinationPinView pin)
        {
            if (pin == null || !pin.gameObject.activeInHierarchy)
            {
                return;
            }

            Animator anim = PinViewAnimatorField?.GetValue(pin) as Animator;
            if (anim == null)
            {
                return;
            }

            if (anim.enabled)
            {
                for (int i = 0; i < 12 && anim.enabled; i++)
                {
                    anim.Update(0.15f);
                }
            }

            if (pin.IsVisible)
            {
                // If the pin root itself is stuck at 0 scale while settled visible, Reset + Show cleanly.
                if (!anim.enabled && pin.transform.localScale.x < 0.05f)
                {
                    pin.Reset();
                    pin.Show();
                    for (int i = 0; i < 12 && anim.enabled; i++)
                    {
                        anim.Update(0.15f);
                    }
                }

                // Restore any child SpriteRenderer localScale poisoned to 0 by pooled Animator Write Defaults.
                RestoreSmallPinSpriteScales(pin, forceActivateSprites: true);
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

        private static void ApplyPlayableAreaCameraFraming(
            Camera captureCam,
            City replayCity,
            Fix64 expansionTime,
            float finalPlayableHeightTiles,
            float targetAspect)
        {
            if (captureCam == null || replayCity == null)
            {
                return;
            }

            RectFixed playableTiles = replayCity.GetSimulationPlayableAreaAtTime(
                expansionTime,
                City.PlayableAreaRoundingType.AllowPartialTiles);

            float tileW = (float)TilemapModel.TileWidth;
            float zoomRatio = Mathf.Clamp((float)playableTiles.height / Mathf.Max(1f, finalPlayableHeightTiles), 0.5f, 1f);
            float padWorld = tileW * 1.5f * zoomRatio;

            float worldWidth = Mathf.Max(tileW * 8f, (float)playableTiles.width * tileW + padWorld * 2f);
            float worldHeight = Mathf.Max(tileW * 6f, (float)playableTiles.height * tileW + padWorld * 2f);
            float centerX = ((float)playableTiles.xMin + (float)playableTiles.width * 0.5f) * tileW;
            float centerY = ((float)playableTiles.yMin + (float)playableTiles.height * 0.5f) * tileW;

            captureCam.orthographicSize = Mathf.Max(worldHeight * 0.5f, (worldWidth * 0.5f) / targetAspect);
            captureCam.transform.position = new Vector3(centerX, centerY, captureCam.transform.position.z);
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

    /// <summary>
    /// Ensures MotorwayGeometryInfo dictionaries are initialized to empty rather than null so
    /// VehicleView.UpdateMotorwayInformation can never throw NullReferenceException before the first
    /// TilemapView motorway depth-sort completes.
    /// </summary>
    [HarmonyPatch(typeof(MotorwayGeometryInfo), MethodType.Constructor, new[] { typeof(MotorwayVisualParameters) })]
    internal static class MotorwayGeometryInfoInitPatch
    {
        private static void Postfix(MotorwayGeometryInfo __instance)
        {
            ReplayEngine.EnsureGeometryInfoInitialized(__instance);
        }
    }

    /// <summary>
    /// Prevents our isolated replay MotorwaysGame.Start() from overwriting the app-wide
    /// PlayerActionController._gameScope with a temporary scope that will be disposed after rendering.
    /// Leaving a disposed scope in _gameScope crashes MenuNavigationAction.CreateBackSelected and
    /// prevents subsequent games from binding properly.
    /// </summary>
    [HarmonyPatch(typeof(PlayerActionController), nameof(PlayerActionController.SetGameScope))]
    internal static class PlayerActionControllerReplayGuardPatch
    {
        private static bool Prefix()
        {
            return !ReplayEngine.IsReplaying;
        }
    }

    /// <summary>
    /// Prevents our isolated replay MotorwaysGame.Start() from mutating the app-wide controller state.
    /// </summary>
    [HarmonyPatch(typeof(MotorwaysInGameStateToggleController), nameof(MotorwaysInGameStateToggleController.SwitchToStateIfNeeded))]
    internal static class StateToggleControllerReplayGuardPatch
    {
        private static bool Prefix()
        {
            return !ReplayEngine.IsReplaying;
        }
    }

    /// <summary>
    /// Prevents our isolated replay game from subscribing to controller connection events.
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.OnGameStarted))]
    internal static class GameOnGameStartedReplayGuardPatch
    {
        private static bool Prefix(Game __instance)
        {
            return !ReferenceEquals(__instance, ReplayEngine.ActiveReplayGame);
        }
    }

    /// <summary>
    /// Disables all building-spawn, building-upgrade, disconnected-building, and overcrowded-destination
    /// pulse effects (both white circular AlertView discs, subtler building-colored IndicatorEchoView
    /// rings, and DisconnectedParticles) during timelapse GIF replays so sped-up GIFs stay clean.
    /// </summary>
    [HarmonyPatch(typeof(BuildingsIndicatorView), nameof(BuildingsIndicatorView.AlertsEnabled), MethodType.Getter)]
    internal static class BuildingsIndicatorAlertsReplaySuppressPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (ReplayEngine.IsReplaying)
            {
                ReplayEngine.SuppressedPulseAlertsDuringRender++;
                __result = false;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(DestinationView), nameof(DestinationView.DoDisconnectedPulse))]
    internal static class DestinationDisconnectedPulseReplaySuppressPatch
    {
        private static bool Prefix()
        {
            if (ReplayEngine.IsReplaying)
            {
                ReplayEngine.SuppressedPulseAlertsDuringRender++;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(DestinationView), nameof(DestinationView.CreateImminentFailAlert))]
    internal static class DestinationImminentFailAlertReplaySuppressPatch
    {
        private static bool Prefix()
        {
            if (ReplayEngine.IsReplaying)
            {
                ReplayEngine.SuppressedPulseAlertsDuringRender++;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(DestinationView), nameof(DestinationView.CreateBigPinAlert))]
    internal static class DestinationBigPinAlertReplaySuppressPatch
    {
        private static bool Prefix()
        {
            if (ReplayEngine.IsReplaying)
            {
                ReplayEngine.SuppressedPulseAlertsDuringRender++;
                return false;
            }

            return true;
        }
    }
}
