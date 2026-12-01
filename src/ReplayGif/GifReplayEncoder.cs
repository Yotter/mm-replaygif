using System;
using System.IO;
using Gif.Components;
using UnityEngine;

namespace ReplayGif
{
    /// <summary>
    /// GIF encoder wrapping Mini Motorways' built-in AnimatedGifEncoder (backed by dpcPlatform).
    /// Always guarantees native buffer cleanup via Finish()/Dispose().
    /// </summary>
    public sealed class GifReplayEncoder : IReplayEncoder
    {
        private MemoryStream _stream;
        private AnimatedGifEncoder _encoder;
        private bool _started;
        private bool _finished;

        public string FormatName => "GIF";
        public string FileExtension => ".gif";

        public bool Start(int width, int height, float fps)
        {
            Dispose();

            _stream = new MemoryStream(256 * 1024);
            _encoder = new AnimatedGifEncoder();
            _finished = false;

            if (!_encoder.Start(_stream))
            {
                Dispose();
                return false;
            }

            _encoder.SetSize(width, height);
            _encoder.SetFrameRate(fps > 0f ? fps : 12f);
            _encoder.SetRepeat(0);
            _started = true;
            return true;
        }

        public bool AddFrame(Texture2D frame)
        {
            if (!_started || _finished || _encoder == null || frame == null)
            {
                return false;
            }

            return _encoder.AddFrame(frame);
        }

        public byte[] Finish()
        {
            if (!_started || _encoder == null)
            {
                return null;
            }

            if (!_finished)
            {
                _finished = true;
                _started = false;
                try
                {
                    _encoder.Finish();
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogError($"GifReplayEncoder.Finish failed: {ex}");
                }
            }

            return _stream != null ? _stream.ToArray() : null;
        }

        public void Dispose()
        {
            if (_started && !_finished && _encoder != null)
            {
                try
                {
                    _encoder.Finish();
                }
                catch
                {
                    // Best-effort native dpcPlatform buffer release.
                }
            }

            _started = false;
            _finished = true;
            _encoder = null;

            if (_stream != null)
            {
                _stream.Dispose();
                _stream = null;
            }
        }
    }
}
