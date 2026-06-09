using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace PedalStemWriter
{
    internal enum WavFormat { Float32, Pcm16 }

    /// <summary>
    /// One open output file: a streaming RIFF/WAVE writer for stereo audio.
    /// Hand-rolled on purpose — the deploy rule ships only the .dll (no
    /// .deps.json), so depending on NAudio would mean version-matching the
    /// host's copy. WAV is trivial; this removes the dependency entirely.
    ///
    /// Header is written up front with placeholder sizes, then patched on
    /// Close(). RIFF is 32-bit-size limited (~4 GB); loop-region takes are
    /// seconds long, so this is never a concern here.
    /// </summary>
    internal sealed class WavFile : IDisposable
    {
        readonly FileStream _fs;
        readonly BinaryWriter _bw;
        readonly WavFormat _fmt;
        readonly int _sampleRate;
        long _dataSizePos;     // file offset of the data-chunk size field
        long _riffSizePos;     // file offset of the RIFF size field
        long _dataBytes;
        bool _closed;

        public WavFile(string path, int sampleRate, WavFormat fmt)
        {
            _sampleRate = sampleRate;
            _fmt = fmt;
            _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            _bw = new BinaryWriter(_fs);
            WriteHeader();
        }

        const int CHANNELS = 2;

        void WriteHeader()
        {
            int bitsPerSample = _fmt == WavFormat.Float32 ? 32 : 16;
            short audioFormat = (short)(_fmt == WavFormat.Float32 ? 3 : 1); // 3=IEEE float, 1=PCM
            int blockAlign = CHANNELS * (bitsPerSample / 8);
            int byteRate = _sampleRate * blockAlign;

            _bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            _riffSizePos = _fs.Position;
            _bw.Write(0);                          // RIFF size — patched on close
            _bw.Write(Encoding.ASCII.GetBytes("WAVE"));

            _bw.Write(Encoding.ASCII.GetBytes("fmt "));
            _bw.Write(16);                         // fmt chunk size (PCM/float, no ext)
            _bw.Write(audioFormat);
            _bw.Write((short)CHANNELS);
            _bw.Write(_sampleRate);
            _bw.Write(byteRate);
            _bw.Write((short)blockAlign);
            _bw.Write((short)bitsPerSample);

            _bw.Write(Encoding.ASCII.GetBytes("data"));
            _dataSizePos = _fs.Position;
            _bw.Write(0);                          // data size — patched on close
        }

        /// <summary>Write <paramref name="frames"/> interleaved stereo frames
        /// (already normalised to ±1.0) starting at offset floats in src.</summary>
        public void Write(float[] src, int offsetFloats, int frames)
        {
            if (_fmt == WavFormat.Float32)
            {
                int n = frames * CHANNELS;
                for (int i = 0; i < n; i++) _bw.Write(src[offsetFloats + i]);
                _dataBytes += (long)n * 4;
            }
            else
            {
                int n = frames * CHANNELS;
                for (int i = 0; i < n; i++)
                {
                    float v = src[offsetFloats + i];
                    if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                    short s = (short)(v * 32767f);
                    _bw.Write(s);
                }
                _dataBytes += (long)n * 2;
            }
        }

        public void Close()
        {
            if (_closed) return;
            _closed = true;
            _bw.Flush();
            // patch data size
            _fs.Position = _dataSizePos;
            _bw.Write((int)_dataBytes);
            // patch RIFF size = 4 (WAVE) + (8 + 16 fmt) + (8 + data)
            _fs.Position = _riffSizePos;
            _bw.Write((int)(4 + 24 + 8 + _dataBytes));
            _bw.Flush();
            _bw.Dispose();
            _fs.Dispose();
        }

        public void Dispose() => Close();
    }

    /// <summary>
    /// Owns the per-take output: one WavFile per active stem plus an optional
    /// master file, and the background thread that drains the rings into them.
    ///
    /// Producers (audio Work thread, MasterTap handler) only ever touch the
    /// rings. This thread is the sole consumer. Files are opened lazily the
    /// first time a ring yields data, so connected-but-routed-only pins get a
    /// file and unconnected pins never do.
    /// </summary>
    internal sealed class CaptureWriter
    {
        readonly StemRing[] _stemRings;   // length = max stems; entries may be unused
        readonly StemRing _masterRing;    // null when master capture is off
        readonly string _dir;
        readonly int _sampleRate;
        readonly WavFormat _fmt;
        readonly Func<int, string> _stemName;   // pin index -> readable channel name

        readonly WavFile[] _stemFiles;
        WavFile _masterFile;

        Thread _thread;
        volatile bool _stop;
        volatile bool _done;

        // scratch drain buffer, reused — sized to a generous chunk
        readonly float[] _scratch = new float[8192 * 2];

        public CaptureWriter(string dir, int sampleRate, WavFormat fmt,
                             StemRing[] stemRings, StemRing masterRing,
                             Func<int, string> stemName)
        {
            _dir = dir;
            _sampleRate = sampleRate;
            _fmt = fmt;
            _stemRings = stemRings;
            _masterRing = masterRing;
            _stemName = stemName;
            _stemFiles = new WavFile[stemRings.Length];
        }

        public bool Done => _done;

        public void Start()
        {
            Directory.CreateDirectory(_dir);
            _thread = new Thread(Run) { IsBackground = true, Name = "PedalStemWriter.Writer" };
            _thread.Start();
        }

        /// <summary>Signal end-of-take. The thread does one final full drain,
        /// closes every file, then sets Done. Call from the gate thread; do
        /// NOT join on the audio thread.</summary>
        public void Stop() => _stop = true;

        void Run()
        {
            try
            {
                while (!_stop)
                {
                    DrainOnce();
                    Thread.Sleep(5);
                }
                // final drain after producers have stopped pushing
                DrainOnce();
            }
            catch { /* swallow — never take down the host */ }
            finally
            {
                for (int i = 0; i < _stemFiles.Length; i++) _stemFiles[i]?.Close();
                _masterFile?.Close();
                _done = true;
            }
        }

        void DrainOnce()
        {
            int maxFrames = _scratch.Length / 2;

            for (int i = 0; i < _stemRings.Length; i++)
            {
                var ring = _stemRings[i];
                if (ring == null) continue;
                int got;
                while ((got = ring.Drain(_scratch, 0, maxFrames)) > 0)
                {
                    if (_stemFiles[i] == null)
                        _stemFiles[i] = new WavFile(
                            Path.Combine(_dir, StemFile(i)), _sampleRate, _fmt);
                    _stemFiles[i].Write(_scratch, 0, got);
                    if (got < maxFrames) break;
                }
            }

            if (_masterRing != null)
            {
                int got;
                while ((got = _masterRing.Drain(_scratch, 0, maxFrames)) > 0)
                {
                    if (_masterFile == null)
                        _masterFile = new WavFile(Path.Combine(_dir, "master.wav"), _sampleRate, _fmt);
                    _masterFile.Write(_scratch, 0, got);
                    if (got < maxFrames) break;
                }
            }
        }

        // "NN_<name>.wav" where NN is the 1-based stem slot. The numeric prefix
        // is unique per pin, so two stems can never collide even with identical
        // typed names; a blank name falls back to just "NN_stem".
        string StemFile(int pin)
        {
            string raw = SafeName(_stemName(pin));
            string prefix = $"{pin + 1:00}_";
            string name = string.IsNullOrEmpty(raw) ? prefix + "stem" : prefix + raw;
            return name + ".wav";
        }

        static string SafeName(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            return sb.ToString();
        }
    }
}
