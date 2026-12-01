using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using FixMath;
using HarmonyLib;
using Motorways;
using Motorways.Commands;
using Motorways.Models;
using Server;

namespace ReplayGif
{
    /// <summary>
    /// Records deterministic simulation commands during a playable run with minimal overhead
    /// and zero modifications to vanilla game state or save files.
    /// </summary>
    public static class RunRecorder
    {
        private static readonly FieldInfo CommandsField = AccessTools.Field(typeof(Simulation), "_commands");
        private static readonly FieldInfo ClockField = AccessTools.Field(typeof(Simulation), "_clock");

        private static readonly MemoryStream ScratchStream = new MemoryStream(4096);

        private static Clock _cachedClock;
        private static ClockModel _cachedClockModel;

        public static RunRecording CurrentRecording { get; private set; }
        public static ISimulation TrackedSimulation { get; private set; }

        /// <summary>
        /// Guard flag set while ReplayEngine creates/runs its isolated playback MotorwaysGame.
        /// </summary>
        public static bool IsCreatingReplayGame { get; set; }

        public static bool HasValidRecording =>
            CurrentRecording != null && CurrentRecording.HasValidReplayData;

        public static void Clear()
        {
            CurrentRecording = null;
            TrackedSimulation = null;
            _cachedClock = null;
            _cachedClockModel = null;
        }

        /// <summary>
        /// Installs an externally loaded RunRecording (e.g., from a .mmreplay fixture during
        /// automated testing or endgame UI iteration) as the active finalized recording.
        /// </summary>
        public static void LoadExternalRecording(RunRecording recording)
        {
            Clear();
            CurrentRecording = recording;
        }

        public static void BeginRecordingForGame(MotorwaysGame game, GameMode mode)
        {
            if (IsCreatingReplayGame || game == null || game.Simulation == null)
            {
                return;
            }

            if (mode == GameMode.Background || mode == GameMode.Movie || mode == GameMode.Cinematic)
            {
                return;
            }

            // Always wipe previous per-run data when a new run begins.
            Clear();

            ISimulation simulation = game.Simulation;
            bool isResumed = game.StartReason == GameStartReason.Resumed;

            var recording = new RunRecording
            {
                MapDefinition = game.MapDefinition,
                CityName = game.MapDefinition != null ? game.MapDefinition.cityName : "Unknown",
                StartedMode = game.StartedWithGameMode,
                StartedFromSavedGame = isResumed
            };

            Clock clock = ClockField?.GetValue(simulation) as Clock;
            ClockModel clockModel = simulation.GetModel<ClockModel>();

            if (clock != null)
            {
                recording.InitialFrameCount = clock.FrameCount;
                recording.FinalFrameCount = clock.FrameCount;
            }

            if (clockModel != null)
            {
                recording.InitialSimTime = clockModel.Time;
                recording.FinalSimTime = clockModel.Time;
                recording.FinalExpansionTime = clockModel.ExpansionTime;
            }

            if (isResumed)
            {
                try
                {
                    using (var ms = new MemoryStream(256 * 1024))
                    using (var writer = new BinaryWriter(ms))
                    {
                        if (simulation.Scope.Export(simulation, writer))
                        {
                            recording.SetInitialSnapshot(ms.ToArray());
                        }
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"Failed to capture initial resumed-game snapshot: {ex}");
                }
            }

            CurrentRecording = recording;
            TrackedSimulation = simulation;
            _cachedClock = clock;
            _cachedClockModel = clockModel;

            Plugin.Log?.LogInfo(
                $"Started recording run: city={recording.CityName}, mode={recording.StartedMode}, resumed={isResumed}.");
        }

        public static void OnBeforeSimulationStep(Simulation simulation)
        {
            if (!ReferenceEquals(simulation, TrackedSimulation))
            {
                return;
            }

            RunRecording recording = CurrentRecording;
            if (recording == null || recording.IsFinalized || recording.EmergencyCapHit)
            {
                return;
            }

            if (CommandsField == null || ClockField == null)
            {
                return;
            }

            var commands = CommandsField.GetValue(simulation) as List<Command>;
            if (commands == null || commands.Count == 0)
            {
                return;
            }

            Clock clock = _cachedClock ?? (_cachedClock = ClockField.GetValue(simulation) as Clock);
            if (clock == null)
            {
                return;
            }

            int currentFrame = clock.FrameCount;
            for (int i = 0; i < commands.Count; i++)
            {
                Command cmd = commands[i];
                if (cmd == null)
                {
                    continue;
                }

                if (cmd.FrameIndex > currentFrame)
                {
                    break;
                }

                // Skip determinism-debug commands if a dev feature toggle ever injected one.
                if (cmd is SnapshotCommand)
                {
                    continue;
                }

                int originalFrameIndex = cmd.FrameIndex;
                try
                {
                    // Mirror Simulation.Step() which stamps FrameCount before Execute().
                    cmd.FrameIndex = currentFrame;

                    ScratchStream.SetLength(0);
                    ScratchStream.Position = 0;
                    using (var writer = new BinaryWriter(ScratchStream, System.Text.Encoding.UTF8, leaveOpen: true))
                    {
                        if (simulation.Scope.Export(cmd, writer))
                        {
                            writer.Flush();
                            recording.TryAddCommand(currentFrame, ScratchStream.ToArray(), cmd.GetType().Name);
                        }
                        else
                        {
                            Plugin.Log?.LogWarning($"Could not serialize command {cmd.GetType().Name} on frame {currentFrame}.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"Exception serializing command {cmd.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    cmd.FrameIndex = originalFrameIndex;
                }
            }
        }

        public static void OnAfterSimulationStep(Simulation simulation)
        {
            if (!ReferenceEquals(simulation, TrackedSimulation))
            {
                return;
            }

            RunRecording recording = CurrentRecording;
            if (recording == null || recording.IsFinalized)
            {
                return;
            }

            Clock clock = _cachedClock ?? (_cachedClock = ClockField?.GetValue(simulation) as Clock);
            if (clock != null)
            {
                recording.FinalFrameCount = clock.FrameCount;
            }

            ClockModel clockModel = _cachedClockModel ?? (_cachedClockModel = simulation.GetModel<ClockModel>());
            if (clockModel != null)
            {
                recording.FinalSimTime = clockModel.Time;
                recording.FinalExpansionTime = clockModel.ExpansionTime;
            }
        }

        public static void OnGameEnd(MotorwaysGame game, GameEndReason reason)
        {
            if (IsCreatingReplayGame || game == null || !ReferenceEquals(game.Simulation, TrackedSimulation))
            {
                return;
            }

            RunRecording recording = CurrentRecording;
            if (recording == null)
            {
                return;
            }

            if (reason == GameEndReason.GameOver)
            {
                recording.IsFinalized = true;
                Plugin.Log?.LogInfo(
                    $"Finalized run recording on GameOver: city={recording.CityName}, frames={recording.InitialFrameCount}->{recording.FinalFrameCount}, " +
                    $"simTime={recording.InGameDurationSeconds:F1}s, commands={recording.Commands.Count}, bytes={recording.TotalBytes}.");
            }
            else if (reason == GameEndReason.Restart || reason == GameEndReason.Exit || reason == GameEndReason.TutorialSkipped)
            {
                Clear();
            }
        }
    }

    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.Start))]
    internal static class MotorwaysGameStartRecorderPatch
    {
        private static void Postfix(MotorwaysGame __instance, GameMode mode)
        {
            RunRecorder.BeginRecordingForGame(__instance, mode);
        }
    }

    [HarmonyPatch(typeof(Simulation), nameof(Simulation.Step))]
    internal static class SimulationStepRecorderPatch
    {
        private static void Prefix(Simulation __instance)
        {
            RunRecorder.OnBeforeSimulationStep(__instance);
        }

        private static void Postfix(Simulation __instance)
        {
            RunRecorder.OnAfterSimulationStep(__instance);
        }
    }

    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.OnGameEnd))]
    internal static class MotorwaysGameEndRecorderPatch
    {
        private static void Prefix(MotorwaysGame __instance, GameEndReason gameEndReason)
        {
            RunRecorder.OnGameEnd(__instance, gameEndReason);
        }
    }
}
