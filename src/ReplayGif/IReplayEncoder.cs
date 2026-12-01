using System;
using UnityEngine;

namespace ReplayGif
{
    /// <summary>
    /// Decoupled frame-to-media encoder interface so GIF encoding can later be extended
    /// with MP4 or other video formats without changing replay playback or rendering.
    /// </summary>
    public interface IReplayEncoder : IDisposable
    {
        string FormatName { get; }
        string FileExtension { get; }

        bool Start(int width, int height, float fps);
        bool AddFrame(Texture2D frame);
        byte[] Finish();
    }
}
