using System;
using System.Windows.Threading;

namespace PedalStemWriter
{
    /// <summary>
    /// Things the gate needs from the machine. Implemented by
    /// PedalStemWriterMachine. All members are touched on the UI thread only.
    /// </summary>
    internal interface ICaptureHost
    {
        /// <summary>True while the user has armed recording.</summary>
        bool Armed { get; }

        /// <summary>Read song transport. Returns false if the song/Song API
        /// isn't reachable yet. Positions are in ReBuzz row units
        /// (same units as LoopStart/LoopEnd/SongEnd).</summary>
        bool TryGetTransport(out int playPos, out int loopStart, out int loopEnd);

        /// <summary>Build rings + writer, then flip Capturing on. Called once
        /// at the head of a take, on the UI thread.</summary>
        void OnCaptureStart();

        /// <summary>Flip Capturing off and signal the writer to flush/close.
        /// Also clears the arm (one-pass). Called on the UI thread.</summary>
        void OnCaptureStop();
    }

    /// <summary>
    /// Drives one-pass, loop-region-gated capture entirely from the UI thread.
    /// It only decides *when* a take starts and ends; the machine owns the
    /// rings and writer. The single shared Capturing flag the machine flips in
    /// OnCaptureStart/Stop is what keeps every stem and the master head-aligned
    /// (they all begin and end on the same flag transition).
    ///
    /// Position granularity is the timer tick (~30 ms), so the absolute head
    /// may be ±one tick off true LoopStart — but inter-stem alignment is exact
    /// by construction, so the user trims the common head once.
    /// </summary>
    internal sealed class CaptureGate
    {
        readonly ICaptureHost _host;
        readonly DispatcherTimer _timer;

        bool _capturing;
        bool _prevValid;
        bool _prevInside;
        int _prevPos;

        public CaptureGate(ICaptureHost host)
        {
            _host = host;
            _timer = new DispatcherTimer(DispatcherPriority.Send)
            {
                Interval = TimeSpan.FromMilliseconds(30)
            };
            _timer.Tick += (_, __) => Tick();
        }

        public bool IsCapturing => _capturing;

        public void Start() => _timer.Start();

        public void Stop()
        {
            _timer.Stop();
            if (_capturing) { _capturing = false; _host.OnCaptureStop(); }
        }

        void Tick()
        {
            // Disarmed: tear down any in-progress take and reset.
            if (!_host.Armed)
            {
                if (_capturing) { _capturing = false; _host.OnCaptureStop(); }
                _prevValid = false;
                return;
            }

            if (!_host.TryGetTransport(out int pos, out int ls, out int le))
            {
                _prevValid = false;
                return;
            }

            bool haveRegion = le > ls;
            bool inside = haveRegion && pos >= ls && pos < le;
            bool wrap = _prevValid && pos < _prevPos;   // loop wrap / rewind

            if (!_capturing)
            {
                // Begin on a clean head: entering the region, or a wrap while
                // already inside (the canonical loop-start moment).
                bool entering = inside && (!_prevValid || !_prevInside || wrap);
                if (entering)
                {
                    _host.OnCaptureStart();
                    _capturing = true;
                }
            }
            else
            {
                // End the pass on the next wrap, or when playback leaves the
                // region (covers both looped and single-playthrough cases).
                if (wrap || !inside)
                {
                    _capturing = false;
                    _host.OnCaptureStop();   // also clears arm (one-pass)
                }
            }

            _prevValid = true;
            _prevInside = inside;
            _prevPos = pos;
        }
    }
}
