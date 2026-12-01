using System;
using System.Collections.Generic;
using FixMath;
using Motorways;

namespace ReplayGif
{
    public enum ReplaySpeedPreset
    {
        Slow25x = 0,
        Medium75x = 1,
        Fast200x = 2
    }

    public enum ReplayPipMode
    {
        None = 0,
        OverflowOnly = 1,
        All = 2
    }

    public enum ReplayThemeChoice
    {
        Light = 0,
        Dark = 1,
        Standard = 2
    }

    public static class ReplayPresetExtensions
    {
        public static float GetMultiplier(this ReplaySpeedPreset preset)
        {
            switch (preset)
            {
                case ReplaySpeedPreset.Slow25x:
                    return 25f;
                case ReplaySpeedPreset.Medium75x:
                    return 75f;
                case ReplaySpeedPreset.Fast200x:
                    return 200f;
                default:
                    return 75f;
            }
        }

        public static string GetLabel(this ReplaySpeedPreset preset)
        {
            switch (preset)
            {
                case ReplaySpeedPreset.Slow25x:
                    return "25x";
                case ReplaySpeedPreset.Medium75x:
                    return "75x";
                case ReplaySpeedPreset.Fast200x:
                    return "200x";
                default:
                    return "75x";
            }
        }

        public static string GetLabel(this ReplayPipMode mode)
        {
            switch (mode)
            {
                case ReplayPipMode.None:
                    return "None";
                case ReplayPipMode.OverflowOnly:
                    return "Overflow";
                case ReplayPipMode.All:
                    return "All";
                default:
                    return "None";
            }
        }

        public static string GetLabel(this ReplayThemeChoice theme)
        {
            switch (theme)
            {
                case ReplayThemeChoice.Light:
                    return "Light";
                case ReplayThemeChoice.Dark:
                    return "Dark";
                case ReplayThemeChoice.Standard:
                    return "Standard";
                default:
                    return "Light";
            }
        }

        public static MotorwaysThemePreference ToBasePreference(this ReplayThemeChoice theme)
        {
            switch (theme)
            {
                case ReplayThemeChoice.Dark:
                    return MotorwaysThemePreference.Dark;
                case ReplayThemeChoice.Standard:
                    return MotorwaysThemePreference.Maps;
                default:
                    return MotorwaysThemePreference.Colorful;
            }
        }

        public static ReplayThemeChoice FromPreference(MotorwaysThemePreference preference)
        {
            switch (preference)
            {
                case MotorwaysThemePreference.Dark:
                case MotorwaysThemePreference.DarkColorblind:
                    return ReplayThemeChoice.Dark;
                case MotorwaysThemePreference.Maps:
                    return ReplayThemeChoice.Standard;
                default:
                    return ReplayThemeChoice.Light;
            }
        }
    }

    public sealed class ReplayRenderOptions
    {
        public ReplaySpeedPreset SpeedPreset = ReplaySpeedPreset.Medium75x;
        public ReplayPipMode PipMode = ReplayPipMode.None;
        public ReplayThemeChoice ThemeChoice = ReplayThemeChoice.Light;

        // Parameterized for future 30-60 fps MP4 export; defaults to 12 fps for GIFs (matching MovieScreen).
        public float FrameRate = 12f;

        // Longest output side in pixels (even dimension for video encoder compatibility).
        public int MaxCaptureDimension = 960;

        // Road-following view sub-step window (in in-game seconds) right before each captured frame
        // so VehicleTrailRenderer renders long, curved motion-blur trails along roads.
        public float TrailWarmUpSeconds = 2.4f;

        // Lifetime (in in-game seconds) configured on VehicleTrailRenderer so trails span ~2-3 tiles
        // cleanly even when zoomed out to the entire city.
        public float TrailLifetimeSeconds = 2.2f;

        // Maximum simulation time per trail sub-step (matches 10 Hz simulation timestep).
        public float TrailSubStepSeconds = 0.1f;

        public float SpeedMultiplier => SpeedPreset.GetMultiplier();

        public ReplayRenderOptions Clone()
        {
            return new ReplayRenderOptions
            {
                SpeedPreset = SpeedPreset,
                PipMode = PipMode,
                ThemeChoice = ThemeChoice,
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

        public float EstimateOutputDurationSeconds(float speedMultiplier)
        {
            if (speedMultiplier <= 0f)
            {
                return 0f;
            }

            return (float)(InGameDurationSeconds / speedMultiplier);
        }

        public int EstimateFrameCount(float speedMultiplier, float fps)
        {
            float duration = EstimateOutputDurationSeconds(speedMultiplier);
            return Math.Max(2, (int)Math.Ceiling(duration * fps) + 1);
        }
    }
}
