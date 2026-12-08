using System;
using System.Collections.Generic;
using FixMath;
using Motorways;

namespace ReplayGif
{
    public sealed class ReplayRenderOptions
    {
        // Fixed timelapse render constants (developers can adjust defaults here).
        public const float DefaultSpeedMultiplier = 200f;
        public const float DefaultFrameRate = 12f;
        public const int DefaultMaxCaptureDimension = 960;

        // Road-following view sub-step window (in in-game seconds) right before each captured frame
        // so VehicleTrailRenderer renders long, curved motion-blur trails along roads.
        public const float DefaultTrailWarmUpSeconds = 2.4f;

        // Lifetime (in in-game seconds) configured on VehicleTrailRenderer so trails span ~2-3 tiles
        // cleanly even when zoomed out to the entire city.
        public const float DefaultTrailLifetimeSeconds = 2.2f;

        // Maximum simulation time per trail sub-step (matches 10 Hz simulation timestep).
        public const float DefaultTrailSubStepSeconds = 0.1f;

        public bool ShowPins = true;
        public float SpeedMultiplier = DefaultSpeedMultiplier;
        public float FrameRate = DefaultFrameRate;
        public int MaxCaptureDimension = DefaultMaxCaptureDimension;
        public float TrailWarmUpSeconds = DefaultTrailWarmUpSeconds;
        public float TrailLifetimeSeconds = DefaultTrailLifetimeSeconds;
        public float TrailSubStepSeconds = DefaultTrailSubStepSeconds;

        public ReplayRenderOptions Clone()
        {
            return new ReplayRenderOptions
            {
                ShowPins = ShowPins,
                SpeedMultiplier = SpeedMultiplier,
                FrameRate = FrameRate,
                MaxCaptureDimension = MaxCaptureDimension,
                TrailWarmUpSeconds = TrailWarmUpSeconds,
                TrailLifetimeSeconds = TrailLifetimeSeconds,
                TrailSubStepSeconds = TrailSubStepSeconds
            };
        }
    }

    public readonly struct RecordedCommand
    {
        public readonly int FrameIndex;
        public readonly byte[] Data;
        public readonly string TypeName;

        public RecordedCommand(int frameIndex, byte[] data, string typeName)
        {
            FrameIndex = frameIndex;
            Data = data;
            TypeName = typeName;
        }
    }

    public sealed class RunRecording
    {
        // Safety cap to catch any runaway recording bug; normal command logs stay in the tens of KB.
        public const long EmergencyCapBytes = 500L * 1024L * 1024L;

        public MapDefinition MapDefinition;
        public string CityName;
        public GameMode StartedMode;
        public bool StartedFromSavedGame;
        public byte[] InitialSimulationSnapshot;

        public readonly List<RecordedCommand> Commands = new List<RecordedCommand>(256);

        public int InitialFrameCount;
        public int FinalFrameCount;
        public Fix64 InitialSimTime;
        public Fix64 FinalSimTime;
        public Fix64 FinalExpansionTime;

        public long TotalBytes { get; private set; }
        public bool EmergencyCapHit { get; private set; }
        public bool IsFinalized;

        public double InGameDurationSeconds => Math.Max(0.0, (double)(FinalSimTime - InitialSimTime));

        public bool HasValidReplayData =>
            MapDefinition != null &&
            (StartedFromSavedGame ? InitialSimulationSnapshot != null && InitialSimulationSnapshot.Length > 0 : Commands.Count > 0) &&
            FinalFrameCount > InitialFrameCount;

        public void SetInitialSnapshot(byte[] snapshotBytes)
        {
            if (snapshotBytes == null)
            {
                return;
            }

            if (TotalBytes + snapshotBytes.Length > EmergencyCapBytes)
            {
                EmergencyCapHit = true;
                return;
            }

            InitialSimulationSnapshot = snapshotBytes;
            TotalBytes += snapshotBytes.Length;
        }

        public bool TryAddCommand(int frameIndex, byte[] serializedBytes, string typeName)
        {
            if (EmergencyCapHit || serializedBytes == null || serializedBytes.Length == 0)
            {
                return false;
            }

            if (TotalBytes + serializedBytes.Length > EmergencyCapBytes)
            {
                EmergencyCapHit = true;
                Plugin.Log?.LogWarning(
                    $"ReplayGif hit emergency recording cap ({EmergencyCapBytes / (1024 * 1024)} MB). Stopping further command recording for this run.");
                return false;
            }

            Commands.Add(new RecordedCommand(frameIndex, serializedBytes, typeName));
            TotalBytes += serializedBytes.Length;
            return true;
        }

        public float EstimateOutputDurationSeconds(float speedMultiplier = ReplayRenderOptions.DefaultSpeedMultiplier)
        {
            if (speedMultiplier <= 0f)
            {
                return 0f;
            }

            return (float)(InGameDurationSeconds / speedMultiplier);
        }

        public int EstimateFrameCount(
            float speedMultiplier = ReplayRenderOptions.DefaultSpeedMultiplier,
            float fps = ReplayRenderOptions.DefaultFrameRate)
        {
            float duration = EstimateOutputDurationSeconds(speedMultiplier);
            return Math.Max(2, (int)Math.Ceiling(duration * fps) + 1);
        }
    }
}
