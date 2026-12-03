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
using Motorways.Processes;
using Motorways.Utility;
using Motorways.Views;
using Server;
using Clock = Server.Clock;
using UnityEngine;
using Utils;

namespace ReplayGif
{
    public sealed class SyntheticRunRequest
    {
        public string CityName = "LosAngeles";
        public GameMode Mode = GameMode.Normal;
        public ulong Seed = 20260401UL;
        public int TargetDays = 14;
        public int TargetScore = 0; // Optional score floor before allowing expiry
        public int MaxFrames = 14000; // Safety cap (~70 in-game days at 200 frames/day)
        public int CaptureResumeAtDay = 0; // >0 captures a StartedFromSavedGame mid-run snapshot at this day
        public bool ForceExpireAfterTarget = true;
    }

    public sealed class SyntheticRunOutput
    {
        public bool Succeeded;
        public string ErrorMessage;
        public RunRecording Recording;
        public RunFixtureMetadata Metadata;
    }

    /// <summary>
    /// Deterministically runs Mini Motorways' actual simulation engine driven by an automated
    /// road-building bot using real TileEditor / EditTileCommand / SelectUpgradeCommand calls.
    /// Produces authentic RunRecording command logs exercising roads, bridges, tunnels, motorways,
    /// roundabouts, traffic lights, road deletions, trains, boats, overflow timers, and organic Game Over.
    /// </summary>
    public static class SyntheticRunGenerator
    {
        private static readonly FieldInfo SimClockField = AccessTools.Field(typeof(Simulation), "_clock");
        private static readonly FieldInfo DebugRenderSetManagerField = AccessTools.Field(typeof(MotorwaysGame), "_debugRenderSetManager");
        private static readonly FieldInfo InitCitySeedField = AccessTools.Field(typeof(InitCityCommand), "_seed");

        internal static bool IsGenerating { get; private set; }
        internal static MotorwaysGame ActiveGeneratorGame { get; private set; }
        internal static ulong OverrideSeed { get; private set; }

        private static readonly TileDirection[] CardinalDirections =
        {
            TileDirection.North,
            TileDirection.East,
            TileDirection.South,
            TileDirection.West
        };

        private static readonly TileDirection[] AllDirections =
        {
            TileDirection.North,
            TileDirection.NorthEast,
            TileDirection.East,
            TileDirection.SouthEast,
            TileDirection.South,
            TileDirection.SouthWest,
            TileDirection.West,
            TileDirection.NorthWest
        };

        public static IEnumerator GenerateRunCoroutine(
            MonoBehaviour coroutineHost,
            IScope appScope,
            SyntheticRunRequest request,
            Action<SyntheticRunOutput> onComplete)
        {
            var output = new SyntheticRunOutput
            {
                Metadata = new RunFixtureMetadata { Source = "synthetic-bot" }
            };

            if (coroutineHost == null || appScope == null || request == null)
            {
                output.ErrorMessage = "Invalid arguments to SyntheticRunGenerator.";
                onComplete?.Invoke(output);
                yield break;
            }

            MapDatabase mapDb = appScope.Get<MapDatabase>();
            MapDefinition mapDef = mapDb?.MapLibrary?.GetMapByName(request.CityName);
            if (mapDef == null)
            {
                output.ErrorMessage = $"Map '{request.CityName}' not found in MapLibrary.";
                onComplete?.Invoke(output);
                yield break;
            }

            // Load map prefab via AssetBundleUtility (which unloads the AssetBundle immediately after loading).
            AssetBundleUtility.AsyncLoadResult loader =
                AssetBundleUtility.LoadPrefabAsync(mapDef.mapAssetBundle, mapDef.mapPrefabName, coroutineHost);
            float loadWait = 0f;
            while (loader != null && !loader.HasValue && loadWait < 20f)
            {
                loadWait += Time.unscaledDeltaTime;
                yield return null;
            }

            GameObject prefab = loader?.asset as GameObject;
            if (prefab == null)
            {
                output.ErrorMessage = $"Failed to load city prefab '{mapDef.mapPrefabName}' from bundle '{mapDef.mapAssetBundle}'.";
                onComplete?.Invoke(output);
                yield break;
            }

            GameObject cityObj = UnityEngine.Object.Instantiate(prefab);
            CityDefinition cityDef = cityObj.GetComponent<CityDefinition>();
            if (cityDef == null)
            {
                UnityEngine.Object.Destroy(cityObj);
                output.ErrorMessage = $"City prefab '{mapDef.mapPrefabName}' had no CityDefinition.";
                onComplete?.Invoke(output);
                yield break;
            }

            // Hide city visuals while generating purely in simulation so generation is blazingly fast.
            cityObj.SetActive(false);

            MotorwaysGame simGame = null;
            try
            {
                IsGenerating = true;
                OverrideSeed = request.Seed;

                simGame = appScope.Get<Game>() as MotorwaysGame;
                if (simGame == null)
                {
                    output.ErrorMessage = "Failed to allocate MotorwaysGame for synthetic generation.";
                    yield break;
                }

                ActiveGeneratorGame = simGame;
                simGame.SetMapDefinition(mapDef);
                simGame.Start(cityDef, request.Mode, null, false);
                simGame.StopAudio();

                GameUIScreen ui = simGame.Scope.Get<GameUIScreen>();
                if (ui != null)
                {
                    ui.gameObject.SetActive(false);
                }

                ViewClient viewClient = simGame.Scope.Get<ViewClient>();
                if (viewClient != null)
                {
                    viewClient.SetAllGameObjectsEnabled(false);
                }

                ISimulation sim = simGame.Simulation;
                Clock simClock = SimClockField?.GetValue(sim) as Clock;
                TileEditor tileEditor = simGame.Scope.Get<TileEditor>();
                SimulationConstantsData simConstants = simGame.Scope.Get<SimulationConstantsData>();
                Fix64 maxOvercrowdTime = simConstants != null ? simConstants.MaxOvercrowdTime : (Fix64)30f;

                // Execute frame 0 (InitCityCommand) so City, ClockModel, TilemapModel exist.
                sim.Step();

                City city = simGame.Scope.Get<City>();
                ClockModel clockModel = sim.GetModel<ClockModel>();
                TilemapModel tilemap = sim.GetModel<TilemapModel>();
                UpgradeDatabaseModel upgrades = sim.GetModel<UpgradeDatabaseModel>();
                ScoreModel scoreModel = sim.GetModel<ScoreModel>();

                if (city == null || clockModel == null || tilemap == null || upgrades == null)
                {
                    output.ErrorMessage = "Synthetic simulation failed to initialize core models.";
                    yield break;
                }

                var pendingRoadSteps = new Queue<RoadStep>();
                var connectedHouseCoords = new HashSet<Vector2Int>();
                var houseRetryAfterFrame = new Dictionary<Vector2Int, int>();
                var previouslyOvercrowdingDests = new HashSet<int>();
                var metadata = output.Metadata;

                bool capturedResumeSnapshot = false;
                bool inExpirePhase = false;
                int expirePhaseStartFrame = -1;
                int nextMotorwayNumber = 1;
                bool performedDeletion = false;
                int lastPlanFrame = -100;
                int lastUpgradeCheckFrame = -100;
                int lastFeatureCheckFrame = -100;

                int framesThisYield = 0;
                string simLoopError = null;

                while (simClock.FrameCount < request.MaxFrames)
                {
                    try
                    {
                        // Check if any destination hit organic Game Over (OvercrowdingTime >= MaxOvercrowdTime).
                        bool reachedGameOver = false;
                        foreach (DestinationModel dest in sim.GetModels<DestinationModel>())
                        {
                            if (dest == null || !dest.isActive)
                            {
                                continue;
                            }

                            int destKey = dest.GetHashCode();
                            if (dest.IsOvercrowding && dest.CurrentFrame.OvercrowdingTime > (Fix64)0.5f)
                            {
                                if (previouslyOvercrowdingDests.Add(destKey))
                                {
                                    metadata.OvercrowdingEventsSeen++;
                                }
                            }
                            else if (previouslyOvercrowdingDests.Remove(destKey))
                            {
                                metadata.OverflowRecoveriesSeen++;
                            }

                            if (dest.CurrentFrame.OvercrowdingTime >= maxOvercrowdTime)
                            {
                                reachedGameOver = true;
                            }
                        }

                        if (reachedGameOver)
                        {
                            metadata.ReachedGameOver = true;
                            break;
                        }

                        // Track unique map entities (trains, boats) seen during the run.
                        if (simClock.FrameCount % 25 == 0)
                        {
                            int trainCount = 0;
                            foreach (TrainModel tm in sim.GetModels<TrainModel>())
                            {
                                if (tm != null) trainCount++;
                            }
                            if (trainCount > metadata.TrainsSeen) metadata.TrainsSeen = trainCount;

                            int boatCount = 0;
                            foreach (BoatModel bm in sim.GetModels<BoatModel>())
                            {
                                if (bm != null) boatCount++;
                            }
                            if (boatCount > metadata.BoatsSeen) metadata.BoatsSeen = boatCount;
                        }

                        // Mid-run resume snapshot mode (tests StartedFromSavedGame + InitialSimulationSnapshot).
                        if (request.CaptureResumeAtDay > 0 && !capturedResumeSnapshot && clockModel.Day >= request.CaptureResumeAtDay)
                        {
                            capturedResumeSnapshot = true;
                            byte[] snapshotBytes = ExportSimulationSnapshot(sim);
                            if (snapshotBytes != null && snapshotBytes.Length > 0)
                            {
                                var resumedRecording = new RunRecording
                                {
                                    MapDefinition = mapDef,
                                    CityName = mapDef.cityName,
                                    StartedMode = request.Mode,
                                    StartedFromSavedGame = true,
                                    InitialFrameCount = simClock.FrameCount,
                                    FinalFrameCount = simClock.FrameCount,
                                    InitialSimTime = clockModel.Time,
                                    FinalSimTime = clockModel.Time,
                                    FinalExpansionTime = clockModel.ExpansionTime
                                };
                                resumedRecording.SetInitialSnapshot(snapshotBytes);

                                // Swap active RunRecorder recording to begin recording delta commands from this snapshot.
                                RunRecorder.LoadExternalRecording(resumedRecording);
                                // Re-attach TrackedSimulation so RunRecorder continues recording commands!
                                AttachRecorderToSimulation(sim, simClock, clockModel);
                            }
                        }

                        // Claim pending weekly upgrades immediately so upgrade schedule doesn't stall.
                        if (simClock.FrameCount - lastUpgradeCheckFrame >= 5 &&
                            upgrades.pendingUpgradeChoices != null &&
                            upgrades.pendingUpgradeChoices.Count > 0 &&
                            upgrades.pendingUpgradeChoices.Count > Math.Max(0, upgrades.numChoicesMade))
                        {
                            lastUpgradeCheckFrame = simClock.FrameCount;
                            int choiceIndex = ChooseBestUpgradeIndex(upgrades.pendingUpgradeChoices[0], metadata, mapDef);
                            upgrades.numChoicesMade = Math.Max(0, upgrades.numChoicesMade) + 1;
                            sim.ScheduleCommand(SelectUpgradeCommand.Create(simGame.Scope, choiceIndex));
                            metadata.UpgradesClaimed++;
                        }

                        // Check if we hit our target duration/score and should allow organic Game Over.
                        if (!inExpirePhase && request.ForceExpireAfterTarget &&
                            clockModel.Day >= request.TargetDays &&
                            (scoreModel == null || scoreModel.Score >= request.TargetScore))
                        {
                            inExpirePhase = true;
                            expirePhaseStartFrame = simClock.FrameCount;
                            pendingRoadSteps.Clear();
                        }

                        if (!inExpirePhase)
                        {
                            // Execute up to 3 queued road steps per tick so new houses connect quickly
                            // before demand accumulates, while still animating roads smoothly in timelapses.
                            int stepsThisTick = 0;
                            while (pendingRoadSteps.Count > 0 && stepsThisTick < 3)
                            {
                                RoadStep step = pendingRoadSteps.Dequeue();
                                TryExecuteRoadStep(simGame, sim, tileEditor, tilemap, cityDef, step, metadata);
                                stepsThisTick++;
                            }

                            if (pendingRoadSteps.Count == 0 && simClock.FrameCount - lastPlanFrame >= 8)
                            {
                                lastPlanFrame = simClock.FrameCount;
                                PlanNextHouseConnection(
                                    sim,
                                    city,
                                    cityDef,
                                    tilemap,
                                    clockModel,
                                    simClock.FrameCount,
                                    upgrades,
                                    metadata,
                                    connectedHouseCoords,
                                    houseRetryAfterFrame,
                                    pendingRoadSteps);
                            }

                            // Periodically deploy acquired upgrades (Motorway, Roundabout, TrafficLight) and 1 road deletion.
                            if (pendingRoadSteps.Count == 0 && simClock.FrameCount - lastFeatureCheckFrame >= 35)
                            {
                                lastFeatureCheckFrame = simClock.FrameCount;

                                if (upgrades.GetAvailableUpgradeCount(UpgradeType.Motorway) > 0 && metadata.MotorwaysBuilt < 3)
                                {
                                    if (TryBuildMotorway(simGame, sim, city, cityDef, tileEditor, tilemap, clockModel, ref nextMotorwayNumber))
                                    {
                                        metadata.MotorwaysBuilt++;
                                    }
                                }

                                if (upgrades.GetAvailableUpgradeCount(UpgradeType.Roundabout) > 0 && metadata.RoundaboutsBuilt < 2)
                                {
                                    if (TryBuildRoundabout(simGame, sim, tileEditor, tilemap))
                                    {
                                        metadata.RoundaboutsBuilt++;
                                    }
                                }

                                if (upgrades.GetAvailableUpgradeCount(UpgradeType.TrafficLight) > 0 && metadata.TrafficLightsBuilt < 2)
                                {
                                    if (TryBuildTrafficLight(simGame, sim, tileEditor, tilemap))
                                    {
                                        metadata.TrafficLightsBuilt++;
                                    }
                                }

                                if (!performedDeletion && metadata.RoadEdits >= 12 && request.Mode != GameMode.Expert)
                                {
                                    if (TryDeleteNonEssentialRoad(simGame, sim, tileEditor, tilemap))
                                    {
                                        performedDeletion = true;
                                        metadata.RoadDeletions++;
                                    }
                                }
                            }
                        }
                        else
                        {
                            // Expire phase: after 250 frames (~1.25 days) with no active overcrowding,
                            // sever 1–2 road tiles feeding the busiest destination so Game Over happens promptly.
                            if (simClock.FrameCount - expirePhaseStartFrame >= 250 &&
                                (simClock.FrameCount - expirePhaseStartFrame) % 120 == 10)
                            {
                                bool anyOvercrowding = false;
                                foreach (DestinationModel d in sim.GetModels<DestinationModel>())
                                {
                                    if (d != null && d.isActive && d.IsOvercrowding)
                                    {
                                        anyOvercrowding = true;
                                        break;
                                    }
                                }

                                if (!anyOvercrowding)
                                {
                                    TryDisconnectBusiestDestination(simGame, sim, tileEditor, tilemap, metadata);
                                }
                            }
                        }

                        sim.Step();
                    }
                    catch (Exception ex)
                    {
                        simLoopError = $"Simulation step error on frame {simClock.FrameCount}: {ex.GetType().Name}: {ex.Message}";
                        Plugin.Log?.LogError($"SyntheticRunGenerator error on {request.CityName}: {ex}");
                        break;
                    }

                    framesThisYield++;
                    if (framesThisYield >= 250)
                    {
                        framesThisYield = 0;
                        yield return null;
                    }
                }

                if (simLoopError != null)
                {
                    output.ErrorMessage = simLoopError;
                    yield break;
                }

                // Finalize recording cleanly (mirroring OnGameEnd(GameOver) without touching real GameOverScreen).
                RunRecording recording = RunRecorder.CurrentRecording;
                if (recording != null)
                {
                    recording.FinalFrameCount = simClock.FrameCount;
                    recording.FinalSimTime = clockModel.Time;
                    recording.FinalExpansionTime = clockModel.ExpansionTime;
                    recording.IsFinalized = true;
                }

                metadata.FinalScore = scoreModel != null ? scoreModel.Score : 0;
                metadata.FinalDay = clockModel.Day;

                // Count bridges & tunnels actually built in tilemap if not counted directly.
                CountPassages(sim, metadata);

                output.Recording = recording;
                output.Succeeded = recording != null && recording.HasValidReplayData;
                if (!output.Succeeded)
                {
                    output.ErrorMessage = "Synthetic run completed without valid replay data.";
                }
            }
            finally
            {
                IsGenerating = false;
                OverrideSeed = 0UL;
                ActiveGeneratorGame = null;

                if (simGame != null)
                {
                    try
                    {
                        UpgradeDatabaseModel genUpgrades = simGame.Simulation?.GetModel<UpgradeDatabaseModel>();
                        if (genUpgrades != null)
                        {
                            genUpgrades.numChoicesMade = 0;
                        }

                        simGame.StopAudio();
                        simGame.ClearPathfinder();
                        if (cityDef != null && DebugRenderSetManagerField?.GetValue(simGame) is IDebugRenderSetManager dbgMgr)
                        {
                            dbgMgr.Unregister(cityDef);
                        }
                    }
                    catch
                    {
                        // Ignore cleanup errors.
                    }

                    try
                    {
                        appScope.Release(simGame);
                    }
                    catch
                    {
                        // Ignore release errors.
                    }
                }

                if (cityObj != null)
                {
                    UnityEngine.Object.Destroy(cityObj);
                }

                // Clear active RunRecorder pointer so caller decides whether to install output.Recording.
                RunRecorder.Clear();
            }

            onComplete?.Invoke(output);
        }

        private static readonly FieldInfo RecorderTrackedSimField = AccessTools.Field(typeof(RunRecorder), "<TrackedSimulation>k__BackingField");
        private static readonly FieldInfo RecorderCachedClockField = AccessTools.Field(typeof(RunRecorder), "_cachedClock");
        private static readonly FieldInfo RecorderCachedClockModelField = AccessTools.Field(typeof(RunRecorder), "_cachedClockModel");

        private static void AttachRecorderToSimulation(ISimulation sim, Clock clock, ClockModel clockModel)
        {
            RecorderTrackedSimField?.SetValue(null, sim);
            RecorderCachedClockField?.SetValue(null, clock);
            RecorderCachedClockModelField?.SetValue(null, clockModel);
        }

        private static byte[] ExportSimulationSnapshot(ISimulation sim)
        {
            try
            {
                using (var ms = new MemoryStream(256 * 1024))
                using (var writer = new BinaryWriter(ms))
                {
                    if (sim.Scope.Export(sim, writer))
                    {
                        writer.Flush();
                        return ms.ToArray();
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"SyntheticRunGenerator snapshot export failed: {ex.Message}");
            }

            return null;
        }

        private static void CountPassages(ISimulation sim, RunFixtureMetadata metadata)
        {
            int bridges = 0;
            int tunnels = 0;
            foreach (PassageModel passage in sim.GetModels<PassageModel>())
            {
                if (passage == null || passage.Passage == null) continue;
                if (passage.Passage.UpgradeType == UpgradeType.Bridge) bridges++;
                else if (passage.Passage.UpgradeType == UpgradeType.Tunnel) tunnels++;
            }

            if (bridges > metadata.BridgesBuilt) metadata.BridgesBuilt = bridges;
            if (tunnels > metadata.TunnelsBuilt) metadata.TunnelsBuilt = tunnels;
        }

        private static int ChooseBestUpgradeIndex(UpgradeChoice choice, RunFixtureMetadata metadata, MapDefinition mapDef)
        {
            if (choice == null || choice.choices == null || choice.choices.Count == 0)
            {
                return 0;
            }

            int bestIdx = 0;
            int bestScore = int.MinValue;

            for (int i = 0; i < choice.choices.Count; i++)
            {
                UpgradePackageDefinition pkg = choice.choices[i];
                int score = pkg.additionalConcrete;

                switch (pkg.type)
                {
                    case UpgradeType.Motorway:
                        score += metadata.MotorwaysBuilt < 2 ? 1000 : 120;
                        break;
                    case UpgradeType.Roundabout:
                        score += metadata.RoundaboutsBuilt < 1 ? 900 : 80;
                        break;
                    case UpgradeType.TrafficLight:
                        score += metadata.TrafficLightsBuilt < 1 ? 800 : 40;
                        break;
                    case UpgradeType.Tunnel:
                        score += metadata.TunnelsBuilt < 2 ? 850 : 150;
                        break;
                    case UpgradeType.Bridge:
                        score += metadata.BridgesBuilt < 2 ? 750 : 150;
                        break;
                    case UpgradeType.Concrete:
                        score += pkg.amount * 5;
                        break;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            return bestIdx;
        }

        private struct RoadStep
        {
            public Vector2Int From;
            public TileDirection Direction;
        }

        private static void TryExecuteRoadStep(
            MotorwaysGame game,
            ISimulation sim,
            TileEditor tileEditor,
            TilemapModel tilemap,
            CityDefinition cityDef,
            RoadStep step,
            RunFixtureMetadata metadata)
        {
            TileEditResult res = tileEditor.AddRoad(tilemap, step.From, step.Direction);
            if (res.IsSuccessful && res.edit != null)
            {
                sim.ScheduleCommand(EditTileCommand.Create(game.Scope, res.edit));
                metadata.RoadEdits++;
            }
            else if (res.edit != null)
            {
                game.Scope.Release(res.edit);
            }
        }

        private static void PlanNextHouseConnection(
            ISimulation sim,
            City city,
            CityDefinition cityDef,
            TilemapModel tilemap,
            ClockModel clockModel,
            int currentFrame,
            UpgradeDatabaseModel upgrades,
            RunFixtureMetadata metadata,
            HashSet<Vector2Int> connectedHouses,
            Dictionary<Vector2Int, int> houseRetryAfterFrame,
            Queue<RoadStep> outputSteps)
        {
            if (upgrades.GetAvailableUpgradeCount(UpgradeType.Concrete) < 2)
            {
                return;
            }

            RectFixed playableFixed = city.GetSimulationPlayableAreaAtTime(
                clockModel.ExpansionTime,
                City.PlayableAreaRoundingType.ForceWholeTiles);
            int minX = (int)playableFixed.xMin;
            int maxX = (int)playableFixed.xMax - 1;
            int minY = (int)playableFixed.yMin;
            int maxY = (int)playableFixed.yMax - 1;

            // Collect active destinations grouped by color.
            var destsByGroup = new Dictionary<int, List<DestinationModel>>();
            var overcrowdingDestsByGroup = new Dictionary<int, List<DestinationModel>>();
            foreach (DestinationModel dest in sim.GetModels<DestinationModel>())
            {
                if (dest == null || !dest.isActive || dest.Carpark == null)
                {
                    continue;
                }

                if (!destsByGroup.TryGetValue(dest.GroupIndex, out List<DestinationModel> list))
                {
                    list = new List<DestinationModel>();
                    destsByGroup[dest.GroupIndex] = list;
                }

                list.Add(dest);

                if (dest.IsOvercrowding || dest.TotalDemand >= 4)
                {
                    if (!overcrowdingDestsByGroup.TryGetValue(dest.GroupIndex, out List<DestinationModel> oList))
                    {
                        oList = new List<DestinationModel>();
                        overcrowdingDestsByGroup[dest.GroupIndex] = oList;
                    }
                    oList.Add(dest);
                }
            }

            if (destsByGroup.Count == 0)
            {
                return;
            }

            // Rank candidate unconnected houses (and rescue links for high-demand destinations).
            var candidates = new List<(HouseModel House, Vector2Int Entrance, float Priority, bool IsRescue)>();
            foreach (HouseModel house in sim.GetModels<HouseModel>())
            {
                if (house == null || house.tileModel == null)
                {
                    continue;
                }

                Vector2Int houseCoord = house.tileModel.Coordinates;
                if (houseRetryAfterFrame.TryGetValue(houseCoord, out int retryFrame) && currentFrame < retryFrame)
                {
                    continue;
                }

                bool alreadyConnected = connectedHouses.Contains(houseCoord);
                if (!destsByGroup.TryGetValue(house.GroupIndex, out List<DestinationModel> matchingDests))
                {
                    continue;
                }

                // If house is already connected, only consider linking it if a same-color destination is
                // struggling (overcrowding / >=4 demand) and not yet linked to this house's road cluster.
                List<DestinationModel> targetDests = matchingDests;
                if (alreadyConnected)
                {
                    if (!overcrowdingDestsByGroup.TryGetValue(house.GroupIndex, out targetDests))
                    {
                        continue;
                    }
                }

                Vector2Int? bestEntranceForHouse = null;
                float bestPrioForHouse = float.MaxValue;
                foreach (DestinationModel dest in targetDests)
                {
                    Vector2Int? entrance = GetBestEntranceTile(dest.Carpark, houseCoord);
                    if (!entrance.HasValue)
                    {
                        continue;
                    }

                    float dist = Vector2Int.Distance(houseCoord, entrance.Value);
                    float urgencyBonus = dest.IsOvercrowding ? -60f : -dest.TotalDemand * 4f;
                    float rescuePenalty = alreadyConnected ? 18f : 0f;
                    float priority = dist + urgencyBonus + rescuePenalty;
                    if (priority < bestPrioForHouse)
                    {
                        bestPrioForHouse = priority;
                        bestEntranceForHouse = entrance.Value;
                    }
                }

                if (bestEntranceForHouse.HasValue)
                {
                    candidates.Add((house, bestEntranceForHouse.Value, bestPrioForHouse, alreadyConnected));
                }
            }

            if (candidates.Count == 0)
            {
                return;
            }

            candidates.Sort((a, b) => a.Priority.CompareTo(b.Priority));

            bool allowBridges = upgrades.GetAvailableUpgradeCount(UpgradeType.Bridge) > 0;
            bool allowTunnels = upgrades.GetAvailableUpgradeCount(UpgradeType.Tunnel) > 0;
            float bridgeCost = (allowBridges && metadata.BridgesBuilt == 0) ? 1.4f : 4.5f;
            float tunnelCost = (allowTunnels && metadata.TunnelsBuilt == 0) ? 1.4f : 4.5f;

            int attempts = Math.Min(candidates.Count, 6);
            for (int cIdx = 0; cIdx < attempts; cIdx++)
            {
                HouseModel bestHouse = candidates[cIdx].House;
                Vector2Int bestDestEntrance = candidates[cIdx].Entrance;
                bool isRescue = candidates[cIdx].IsRescue;
                Vector2Int housePos = bestHouse.tileModel.Coordinates;

                TileDirection drivewayDir = bestHouse.DrivewayDirection;
                Vector2Int startRoadTile = drivewayDir != TileDirection.None
                    ? TileUtilities.GetAdjacentCoordinates(housePos, drivewayDir)
                    : FindAdjacentBuildableTile(cityDef, tilemap, housePos, bestDestEntrance, minX, maxX, minY, maxY);

                if (!IsInsideBounds(startRoadTile, minX, maxX, minY, maxY))
                {
                    houseRetryAfterFrame[housePos] = currentFrame + 160;
                    continue;
                }

                List<Vector2Int> path = FindRoadPath(
                    cityDef,
                    tilemap,
                    startRoadTile,
                    bestDestEntrance,
                    minX,
                    maxX,
                    minY,
                    maxY,
                    allowBridges,
                    allowTunnels,
                    bridgeCost,
                    tunnelCost);

                if (path == null || path.Count == 0)
                {
                    houseRetryAfterFrame[housePos] = currentFrame + 140;
                    continue;
                }

                int maxNewSegments = Math.Max(1, upgrades.GetAvailableUpgradeCount(UpgradeType.Concrete));
                int queuedNew = 0;

                // Ensure house driveway connects into startRoadTile.
                if (!isRescue)
                {
                    TileDirection dirToStart = TileUtilities.GetDirectionBetweenAdjacentCoordinates(housePos, startRoadTile);
                    if (dirToStart != TileDirection.None)
                    {
                        outputSteps.Enqueue(new RoadStep { From = housePos, Direction = dirToStart });
                    }
                }

                for (int i = 0; i < path.Count - 1; i++)
                {
                    Vector2Int a = path[i];
                    Vector2Int b = path[i + 1];
                    TileDirection stepDir = TileUtilities.GetDirectionBetweenAdjacentCoordinates(a, b);
                    if (stepDir == TileDirection.None)
                    {
                        continue;
                    }

                    Tile tileA = tilemap.GetTile(a);
                    if (tileA != null && tileA.HasTwoLaneRoadInDirection(stepDir, RoadState.VisiblyActive))
                    {
                        continue;
                    }

                    outputSteps.Enqueue(new RoadStep { From = a, Direction = stepDir });
                    queuedNew++;
                    if (queuedNew >= maxNewSegments)
                    {
                        break;
                    }
                }

                if (queuedNew == 0 && isRescue)
                {
                    // Already had a continuous active road path to this destination.
                    houseRetryAfterFrame[housePos] = currentFrame + 200;
                    continue;
                }

                if (isRescue)
                {
                    houseRetryAfterFrame[housePos] = currentFrame + 240;
                }
                else if (queuedNew < maxNewSegments || path.Count <= 2)
                {
                    connectedHouses.Add(housePos);
                }

                return;
            }
        }

        private static Vector2Int? GetBestEntranceTile(CarparkModel carpark, Vector2Int fromCoord)
        {
            if (carpark == null)
            {
                return null;
            }

            Vector2Int? best = null;
            float bestDist = float.MaxValue;

            if (carpark.entranceAtTopLeft)
            {
                Vector2Int tl = carpark.TopLeftDrivewayTileCoordinates;
                float d = Vector2Int.Distance(fromCoord, tl);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = tl;
                }
            }

            if (carpark.entranceAtBottomRight)
            {
                Vector2Int br = carpark.BottomRightDrivewayTileCoordinates;
                float d = Vector2Int.Distance(fromCoord, br);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = br;
                }
            }

            return best;
        }

        private static Vector2Int FindAdjacentBuildableTile(
            CityDefinition cityDef,
            TilemapModel tilemap,
            Vector2Int origin,
            Vector2Int target,
            int minX,
            int maxX,
            int minY,
            int maxY)
        {
            Vector2Int best = origin;
            float bestDist = float.MaxValue;
            for (int i = 0; i < AllDirections.Length; i++)
            {
                Vector2Int cand = TileUtilities.GetAdjacentCoordinates(origin, AllDirections[i]);
                if (!IsInsideBounds(cand, minX, maxX, minY, maxY)) continue;
                if (!cityDef.TileIsBuildable(cand) || cityDef.TileIsOverWater(cand) || cityDef.TileIsUnderAMountain(cand)) continue;
                Tile t = tilemap.GetTile(cand);
                if (t != null && (t.ContentType == TileContentType.House || t.ContentType == TileContentType.Carpark || t.ContentType == TileContentType.Destination))
                {
                    continue;
                }

                float d = Vector2Int.Distance(cand, target);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = cand;
                }
            }

            return best;
        }

        private static bool IsInsideBounds(Vector2Int c, int minX, int maxX, int minY, int maxY)
        {
            return c.x >= minX && c.x <= maxX && c.y >= minY && c.y <= maxY;
        }

        private static List<Vector2Int> FindRoadPath(
            CityDefinition cityDef,
            TilemapModel tilemap,
            Vector2Int start,
            Vector2Int goal,
            int minX,
            int maxX,
            int minY,
            int maxY,
            bool allowBridges,
            bool allowTunnels,
            float bridgeCost = 4.5f,
            float tunnelCost = 4.5f)
        {
            if (start == goal)
            {
                return new List<Vector2Int> { start };
            }

            var gScore = new Dictionary<Vector2Int, float>(256);
            var cameFrom = new Dictionary<Vector2Int, Vector2Int>(256);
            var incomingDirMap = new Dictionary<Vector2Int, TileDirection>(256);
            var openList = new List<Vector2Int>(128);
            var closed = new HashSet<Vector2Int>();

            gScore[start] = 0f;
            incomingDirMap[start] = TileDirection.None;
            openList.Add(start);

            int expansions = 0;
            const int MaxExpansions = 1400;

            while (openList.Count > 0 && expansions < MaxExpansions)
            {
                // Pop lowest fScore.
                int bestIdx = 0;
                float bestF = float.MaxValue;
                for (int i = 0; i < openList.Count; i++)
                {
                    Vector2Int c = openList[i];
                    float f = gScore[c] + Vector2Int.Distance(c, goal);
                    if (f < bestF)
                    {
                        bestF = f;
                        bestIdx = i;
                    }
                }

                Vector2Int current = openList[bestIdx];
                openList.RemoveAt(bestIdx);

                if (current == goal)
                {
                    var result = new List<Vector2Int>(64);
                    Vector2Int trace = goal;
                    result.Add(trace);
                    while (cameFrom.TryGetValue(trace, out Vector2Int prev))
                    {
                        trace = prev;
                        result.Add(trace);
                    }

                    result.Reverse();
                    return result;
                }

                if (!closed.Add(current))
                {
                    continue;
                }

                expansions++;
                bool curWater = cityDef.TileIsOverWater(current);
                bool curMountain = cityDef.TileIsUnderAMountain(current);
                bool curRail = cityDef.TileIsOverRail(current);
                Tile curTile = tilemap.GetTile(current);
                TileDirection curInDir = incomingDirMap[current];

                // When inside a bridge or tunnel passage, Mini Motorways requires continuing straight.
                TileDirection[] dirsToTry = (curWater || curMountain) && curInDir != TileDirection.None
                    ? new[] { curInDir }
                    : AllDirections;

                for (int d = 0; d < dirsToTry.Length; d++)
                {
                    TileDirection dir = dirsToTry[d];
                    Vector2Int next = TileUtilities.GetAdjacentCoordinates(current, dir);
                    if (closed.Contains(next) || !IsInsideBounds(next, minX, maxX, minY, maxY))
                    {
                        continue;
                    }

                    if (!cityDef.TileIsBuildable(next))
                    {
                        continue;
                    }

                    bool nextWater = cityDef.TileIsOverWater(next);
                    bool nextMountain = cityDef.TileIsUnderAMountain(next);
                    bool nextRail = cityDef.TileIsOverRail(next);

                    if (nextWater && !allowBridges) continue;
                    if (nextMountain && !allowTunnels) continue;
                    if ((curWater && nextMountain) || (curMountain && nextWater)) continue;
                    if (nextWater && nextRail) continue;
                    if (curRail && nextRail) continue;

                    // Bridges and tunnels must enter straight along cardinal directions for reliability.
                    bool isDiag = (int)dir % 2 == 1;
                    if ((nextWater || nextMountain) && isDiag)
                    {
                        continue;
                    }

                    Tile nextTile = tilemap.GetTile(next);
                    if (next != goal && nextTile != null)
                    {
                        if (nextTile.ContentType == TileContentType.House ||
                            nextTile.ContentType == TileContentType.Carpark ||
                            nextTile.ContentType == TileContentType.Destination)
                        {
                            continue;
                        }
                    }

                    float stepCost = 1.0f;
                    if (curTile != null && curTile.HasTwoLaneRoadInDirection(dir, RoadState.VisiblyActive))
                    {
                        // Reuse existing roads heavily so the network forms real shared arteries.
                        stepCost = 0.25f;
                    }
                    else if (nextWater)
                    {
                        stepCost = bridgeCost;
                    }
                    else if (nextMountain)
                    {
                        stepCost = tunnelCost;
                    }
                    else if (isDiag)
                    {
                        stepCost = 1.25f;
                    }

                    float tentativeG = gScore[current] + stepCost;
                    if (!gScore.TryGetValue(next, out float prevG) || tentativeG < prevG)
                    {
                        gScore[next] = tentativeG;
                        cameFrom[next] = current;
                        incomingDirMap[next] = dir;
                        if (!openList.Contains(next))
                        {
                            openList.Add(next);
                        }
                    }
                }
            }

            return null;
        }

        private static bool TryBuildMotorway(
            MotorwaysGame game,
            ISimulation sim,
            City city,
            CityDefinition cityDef,
            TileEditor tileEditor,
            TilemapModel tilemap,
            ClockModel clockModel,
            ref int nextMotorwayNumber)
        {
            RectFixed playableFixed = city.GetSimulationPlayableAreaAtTime(
                clockModel.ExpansionTime,
                City.PlayableAreaRoundingType.ForceWholeTiles);
            int minX = (int)playableFixed.xMin;
            int maxX = (int)playableFixed.xMax - 1;
            int minY = (int)playableFixed.yMin;
            int maxY = (int)playableFixed.yMax - 1;

            // Collect candidate road tiles near houses and destinations.
            var candidates = new List<Vector2Int>();
            foreach (TileModel tm in sim.GetModels<TileModel>())
            {
                if (tm == null || tm.Tile == null) continue;
                Vector2Int c = tm.Coordinates;
                if (!IsInsideBounds(c, minX, maxX, minY, maxY)) continue;
                if (!cityDef.TileIsBuildable(c) || cityDef.TileIsOverWater(c) || cityDef.TileIsUnderAMountain(c) || cityDef.TileIsOverRail(c))
                {
                    continue;
                }

                Tile t = tm.Tile;
                if (t.ContentType != TileContentType.None) continue;
                if (t.GetTwoLaneRoads(RoadState.Active, Tile.MotorwayInclusion.Ignore).Count == 0) continue;
                if (t.HasRoundabout(RoadState.VisiblyActive) || t.HasTrafficLight) continue;
                candidates.Add(c);
            }

            if (candidates.Count < 2)
            {
                return false;
            }

            // Try to connect two well-separated road tiles with a real motorway.
            int minLen = Math.Max(4, city.Rules != null ? city.Rules.MinimumMotorwayLength : 4);
            for (int i = 0; i < Math.Min(candidates.Count, 24); i++)
            {
                Vector2Int start = candidates[i];
                for (int j = candidates.Count - 1; j > i && j >= Math.Max(i + 1, candidates.Count - 24); j--)
                {
                    Vector2Int end = candidates[j];
                    if (GameRules.GetMotorwayLength(start, end) < minLen)
                    {
                        continue;
                    }

                    TileDirection startDir = FindMotorwayDirection(tilemap.GetTile(start), city.NextMotorwayId);
                    TileDirection endDir = FindMotorwayDirection(tilemap.GetTile(end), city.NextMotorwayId);
                    if (startDir == TileDirection.None || endDir == TileDirection.None)
                    {
                        continue;
                    }

                    int mwId = city.NextMotorwayId;
                    TileEditResult res = tileEditor.AddMotorway(tilemap, mwId, nextMotorwayNumber, start, startDir, end, endDir, -1);
                    if (res.IsSuccessful && res.edit != null)
                    {
                        city.GetNextMotorwayIdAndIncrement();
                        nextMotorwayNumber++;
                        sim.ScheduleCommand(EditTileCommand.Create(game.Scope, res.edit));
                        return true;
                    }

                    if (res.edit != null)
                    {
                        game.Scope.Release(res.edit);
                    }
                }
            }

            return false;
        }

        private static TileDirection FindMotorwayDirection(Tile tile, int nextMotorwayId)
        {
            if (tile == null) return TileDirection.None;
            for (int i = 0; i < CardinalDirections.Length; i++)
            {
                TileDirection dir = CardinalDirections[i];
                if (TileEditor.TileSupportsMotorwayInDirection(tile, dir, nextMotorwayId))
                {
                    return dir;
                }
            }

            return TileDirection.None;
        }

        private static bool TryBuildRoundabout(MotorwaysGame game, ISimulation sim, TileEditor tileEditor, TilemapModel tilemap)
        {
            foreach (TileModel tm in sim.GetModels<TileModel>())
            {
                if (tm == null || tm.Tile == null) continue;
                if (tm.Tile.GetTwoLaneRoads(RoadState.Active, Tile.MotorwayInclusion.Ignore).Count < 2) continue;

                TileEditResult res = tileEditor.AddRoundabout(tilemap, tm.Coordinates);
                if (res.IsSuccessful && res.edit != null)
                {
                    sim.ScheduleCommand(EditTileCommand.Create(game.Scope, res.edit));
                    return true;
                }

                if (res.edit != null)
                {
                    game.Scope.Release(res.edit);
                }
            }

            return false;
        }

        private static bool TryBuildTrafficLight(MotorwaysGame game, ISimulation sim, TileEditor tileEditor, TilemapModel tilemap)
        {
            foreach (TileModel tm in sim.GetModels<TileModel>())
            {
                if (tm == null || tm.Tile == null) continue;
                if (!TileEditor.TileSupportsTrafficLight(tm.Tile) || tm.Tile.HasTrafficLight) continue;

                TileEditResult res = tileEditor.AddTrafficLight(tilemap, tm.Coordinates);
                if (res.IsSuccessful && res.edit != null)
                {
                    sim.ScheduleCommand(EditTileCommand.Create(game.Scope, res.edit));
                    return true;
                }

                if (res.edit != null)
                {
                    game.Scope.Release(res.edit);
                }
            }

            return false;
        }

        private static bool TryDeleteNonEssentialRoad(MotorwaysGame game, ISimulation sim, TileEditor tileEditor, TilemapModel tilemap)
        {
            foreach (TileModel tm in sim.GetModels<TileModel>())
            {
                if (tm == null || tm.Tile == null) continue;
                Tile t = tm.Tile;
                if (t.ContentType != TileContentType.None) continue;
                if (t.GetTwoLaneRoads(RoadState.Active, Tile.MotorwayInclusion.Ignore).Count != 1) continue;

                TileEditResult res = tileEditor.ClearTile(tilemap, tm.Coordinates);
                if (res.IsSuccessful && res.edit != null)
                {
                    sim.ScheduleCommand(EditTileCommand.Create(game.Scope, res.edit));
                    return true;
                }

                if (res.edit != null)
                {
                    game.Scope.Release(res.edit);
                }
            }

            return false;
        }

        private static void TryDisconnectBusiestDestination(
            MotorwaysGame game,
            ISimulation sim,
            TileEditor tileEditor,
            TilemapModel tilemap,
            RunFixtureMetadata metadata)
        {
            DestinationModel busiest = null;
            int maxDemand = -1;
            foreach (DestinationModel d in sim.GetModels<DestinationModel>())
            {
                if (d == null || !d.isActive || d.Carpark == null) continue;
                if (d.TotalDemand > maxDemand)
                {
                    maxDemand = d.TotalDemand;
                    busiest = d;
                }
            }

            if (busiest == null)
            {
                return;
            }

            // Clear the road tile directly adjacent to its carpark driveway so cars can no longer service it.
            var candidates = new List<Vector2Int>();
            if (busiest.Carpark.entranceAtTopLeft)
            {
                candidates.Add(busiest.Carpark.TopLeftDrivewayTileCoordinates);
            }

            if (busiest.Carpark.entranceAtBottomRight)
            {
                candidates.Add(busiest.Carpark.BottomRightDrivewayTileCoordinates);
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                Vector2Int c = candidates[i];
                TileEditResult res = tileEditor.ClearTile(tilemap, c);
                if (res.IsSuccessful && res.edit != null)
                {
                    sim.ScheduleCommand(EditTileCommand.Create(game.Scope, res.edit));
                    metadata.RoadDeletions++;
                }
                else if (res.edit != null)
                {
                    game.Scope.Release(res.edit);
                }
            }
        }

        internal static void ApplySeedOverride(InitCityCommand cmd)
        {
            if (IsGenerating && OverrideSeed != 0UL && cmd != null)
            {
                InitCitySeedField?.SetValue(cmd, OverrideSeed);
            }
        }
    }

    // =========================================================================
    // Isolation patches while SyntheticRunGenerator runs an offscreen simulation
    // =========================================================================

    [HarmonyPatch(typeof(InitCityCommand), nameof(InitCityCommand.Initialize))]
    internal static class SyntheticGeneratorSeedOverridePatch
    {
        private static void Postfix(InitCityCommand __instance)
        {
            SyntheticRunGenerator.ApplySeedOverride(__instance);
        }
    }

    [HarmonyPatch(typeof(GameplayEventHandler), nameof(GameplayEventHandler.OnDestinationOvercrowded))]
    internal static class SyntheticGeneratorNoGameOverScreenPatch
    {
        private static bool Prefix()
        {
            return !SyntheticRunGenerator.IsGenerating;
        }
    }

    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.TrySave))]
    internal static class SyntheticGeneratorNoSavePatch
    {
        private static bool Prefix(MotorwaysGame __instance, ref bool __result)
        {
            if (SyntheticRunGenerator.IsGenerating && ReferenceEquals(__instance, SyntheticRunGenerator.ActiveGeneratorGame))
            {
                __result = false;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.StartAudio))]
    internal static class SyntheticGeneratorNoAudioPatch
    {
        private static bool Prefix(MotorwaysGame __instance)
        {
            return !(SyntheticRunGenerator.IsGenerating && ReferenceEquals(__instance, SyntheticRunGenerator.ActiveGeneratorGame));
        }
    }

    [HarmonyPatch(typeof(AudioSystem), nameof(AudioSystem.ScheduleEvent))]
    internal static class SyntheticGeneratorSilenceAudioPatch
    {
        private static bool Prefix()
        {
            return !SyntheticRunGenerator.IsGenerating;
        }
    }

    [HarmonyPatch(typeof(PlayerActionController), nameof(PlayerActionController.SetGameScope))]
    internal static class SyntheticGeneratorActionControllerGuardPatch
    {
        private static bool Prefix()
        {
            return !SyntheticRunGenerator.IsGenerating;
        }
    }

    [HarmonyPatch(typeof(MotorwaysInGameStateToggleController), nameof(MotorwaysInGameStateToggleController.SwitchToStateIfNeeded))]
    internal static class SyntheticGeneratorStateToggleGuardPatch
    {
        private static bool Prefix()
        {
            return !SyntheticRunGenerator.IsGenerating;
        }
    }

    [HarmonyPatch(typeof(Game), nameof(Game.OnGameStarted))]
    internal static class SyntheticGeneratorGameStartedGuardPatch
    {
        private static bool Prefix(Game __instance)
        {
            return !(SyntheticRunGenerator.IsGenerating && ReferenceEquals(__instance, SyntheticRunGenerator.ActiveGeneratorGame));
        }
    }
}
