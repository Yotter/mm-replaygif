using System;
using System.IO;
using System.Text;
using FixMath;
using Motorways;

namespace ReplayGif
{
    /// <summary>
    /// Summary metadata embedded in a .mmreplay fixture file so tests and CLI commands can
    /// inspect what features a recorded run exercised without replaying it first.
    /// </summary>
    public sealed class RunFixtureMetadata
    {
        public string Source = "recorded";
        public int FinalScore;
        public int FinalDay;
        public int RoadEdits;
        public int RoadDeletions;
        public int BridgesBuilt;
        public int TunnelsBuilt;
        public int MotorwaysBuilt;
        public int RoundaboutsBuilt;
        public int TrafficLightsBuilt;
        public int UpgradesClaimed;
        public int TrainsSeen;
        public int BoatsSeen;
        public int OvercrowdingEventsSeen;
        public int OverflowRecoveriesSeen;
        public bool ReachedGameOver;
    }

    /// <summary>
    /// Lossless binary serializer/deserializer for RunRecording (.mmreplay) fixtures.
    /// Used both for automated test fixtures and for saving/loading preset long runs
    /// to jump straight into Game Over / the GIF editor during UI iteration.
    /// </summary>
    public static class ReplayFixtureIO
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("MMRG");
        private const int FormatVersion = 1;

        public static void Save(string path, RunRecording recording, RunFixtureMetadata metadata = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Fixture path is empty.", nameof(path));
            }

            if (recording == null)
            {
                throw new ArgumentNullException(nameof(recording));
            }

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            metadata = metadata ?? new RunFixtureMetadata();

            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(fs, Encoding.UTF8))
            {
                writer.Write(Magic);
                writer.Write(FormatVersion);

                writer.Write(recording.CityName ?? string.Empty);
                writer.Write((int)recording.StartedMode);
                writer.Write(recording.StartedFromSavedGame);
                writer.Write(recording.IsFinalized);

                writer.Write(recording.InitialFrameCount);
                writer.Write(recording.FinalFrameCount);
                writer.Write(recording.InitialSimTime.RawValue);
                writer.Write(recording.FinalSimTime.RawValue);
                writer.Write(recording.FinalExpansionTime.RawValue);

                byte[] snapshot = recording.InitialSimulationSnapshot;
                if (snapshot != null && snapshot.Length > 0)
                {
                    writer.Write(snapshot.Length);
                    writer.Write(snapshot);
                }
                else
                {
                    writer.Write(0);
                }

                writer.Write(recording.Commands.Count);
                for (int i = 0; i < recording.Commands.Count; i++)
                {
                    RecordedCommand cmd = recording.Commands[i];
                    writer.Write(cmd.FrameIndex);
                    writer.Write(cmd.TypeName ?? string.Empty);
                    byte[] data = cmd.Data ?? Array.Empty<byte>();
                    writer.Write(data.Length);
                    if (data.Length > 0)
                    {
                        writer.Write(data);
                    }
                }

                // Embedded metadata block.
                writer.Write(metadata.Source ?? "recorded");
                writer.Write(metadata.FinalScore);
                writer.Write(metadata.FinalDay);
                writer.Write(metadata.RoadEdits);
                writer.Write(metadata.RoadDeletions);
                writer.Write(metadata.BridgesBuilt);
                writer.Write(metadata.TunnelsBuilt);
                writer.Write(metadata.MotorwaysBuilt);
                writer.Write(metadata.RoundaboutsBuilt);
                writer.Write(metadata.TrafficLightsBuilt);
                writer.Write(metadata.UpgradesClaimed);
                writer.Write(metadata.TrainsSeen);
                writer.Write(metadata.BoatsSeen);
                writer.Write(metadata.OvercrowdingEventsSeen);
                writer.Write(metadata.OverflowRecoveriesSeen);
                writer.Write(metadata.ReachedGameOver);
            }
        }

        public static RunRecording Load(string path, MapLibrary mapLibrary, out RunFixtureMetadata metadata)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                throw new FileNotFoundException($"Replay fixture file not found: '{path}'", path);
            }

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(fs, Encoding.UTF8))
            {
                byte[] magic = reader.ReadBytes(4);
                if (magic.Length != 4 ||
                    magic[0] != Magic[0] || magic[1] != Magic[1] || magic[2] != Magic[2] || magic[3] != Magic[3])
                {
                    throw new InvalidDataException($"Invalid .mmreplay magic header in '{path}'.");
                }

                int version = reader.ReadInt32();
                if (version != FormatVersion)
                {
                    throw new InvalidDataException($"Unsupported .mmreplay format version {version} (expected {FormatVersion}).");
                }

                string cityName = reader.ReadString();
                var startedMode = (GameMode)reader.ReadInt32();
                bool startedFromSavedGame = reader.ReadBoolean();
                bool isFinalized = reader.ReadBoolean();

                int initialFrameCount = reader.ReadInt32();
                int finalFrameCount = reader.ReadInt32();
                Fix64 initialSimTime = Fix64.FromRaw(reader.ReadInt64());
                Fix64 finalSimTime = Fix64.FromRaw(reader.ReadInt64());
                Fix64 finalExpansionTime = Fix64.FromRaw(reader.ReadInt64());

                MapDefinition mapDef = mapLibrary != null ? mapLibrary.GetMapByName(cityName) : null;

                var recording = new RunRecording
                {
                    MapDefinition = mapDef,
                    CityName = cityName,
                    StartedMode = startedMode,
                    StartedFromSavedGame = startedFromSavedGame,
                    IsFinalized = isFinalized,
                    InitialFrameCount = initialFrameCount,
                    FinalFrameCount = finalFrameCount,
                    InitialSimTime = initialSimTime,
                    FinalSimTime = finalSimTime,
                    FinalExpansionTime = finalExpansionTime
                };

                int snapshotLen = reader.ReadInt32();
                if (snapshotLen > 0)
                {
                    recording.SetInitialSnapshot(reader.ReadBytes(snapshotLen));
                }

                int commandCount = reader.ReadInt32();
                for (int i = 0; i < commandCount; i++)
                {
                    int frameIndex = reader.ReadInt32();
                    string typeName = reader.ReadString();
                    int dataLen = reader.ReadInt32();
                    byte[] data = dataLen > 0 ? reader.ReadBytes(dataLen) : Array.Empty<byte>();
                    recording.TryAddCommand(frameIndex, data, typeName);
                }

                metadata = new RunFixtureMetadata();
                if (fs.Position < fs.Length)
                {
                    metadata.Source = reader.ReadString();
                    metadata.FinalScore = reader.ReadInt32();
                    metadata.FinalDay = reader.ReadInt32();
                    metadata.RoadEdits = reader.ReadInt32();
                    metadata.RoadDeletions = reader.ReadInt32();
                    metadata.BridgesBuilt = reader.ReadInt32();
                    metadata.TunnelsBuilt = reader.ReadInt32();
                    metadata.MotorwaysBuilt = reader.ReadInt32();
                    metadata.RoundaboutsBuilt = reader.ReadInt32();
                    metadata.TrafficLightsBuilt = reader.ReadInt32();
                    metadata.UpgradesClaimed = reader.ReadInt32();
                    metadata.TrainsSeen = reader.ReadInt32();
                    metadata.BoatsSeen = reader.ReadInt32();
                    metadata.OvercrowdingEventsSeen = reader.ReadInt32();
                    metadata.OverflowRecoveriesSeen = reader.ReadInt32();
                    metadata.ReachedGameOver = reader.ReadBoolean();
                }

                return recording;
            }
        }
    }
}
