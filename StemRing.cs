using System;

namespace PedalStemWriter
{
    /// <summary>
    /// Single-producer / single-consumer lock-free ring of interleaved stereo
    /// float frames (L,R,L,R...). Producer is one audio-domain thread (the
    /// engine Work() thread for stems, or the MasterTap handler for the master
    /// ring). Consumer is the CaptureWriter background thread. Never share a
    /// ring between more than one producer or more than one consumer.
    ///
    /// Values are stored already normalised to ±1.0 (callers divide the
    /// ReBuzz ±32768 samples by 32768 before pushing — see Core §38).
    ///
    /// int reads/writes are atomic on x86/x64, so _w (producer-owned) and _r
    /// (consumer-owned) need no locks. We keep one frame of slack so a full
    /// ring is distinguishable from an empty one without a separate count.
    /// </summary>
    internal sealed class StemRing
    {
        readonly float[] _buf;       // interleaved L,R; length = _frames * 2
        readonly int _frames;        // capacity in frames (power of two)
        readonly int _mask;          // _frames - 1

        volatile int _w;             // producer write cursor (frames)
        volatile int _r;             // consumer read cursor (frames)

        // Diagnostics — producer-only writer, UI/consumer reads for display.
        public long DroppedFrames;   // frames the producer had to discard on overrun

        public StemRing(int frames)
        {
            // round up to power of two
            int p = 1;
            while (p < frames) p <<= 1;
            _frames = p;
            _mask = p - 1;
            _buf = new float[_frames * 2];
        }

        public int CapacityFrames => _frames;

        /// <summary>Frames currently available to the consumer.</summary>
        public int Available
        {
            get
            {
                int w = _w, r = _r;
                return (w - r) & _mask;
            }
        }

        /// <summary>
        /// Producer side. Push <paramref name="n"/> stereo frames. Reads L/R
        /// from the supplied delegate so callers can adapt any source layout
        /// (Sample[], interleaved float[], mono) without an intermediate copy.
        /// Allocation-free, lock-free. On overrun the newest frames are dropped
        /// and DroppedFrames is bumped — the audio thread never blocks.
        /// </summary>
        public void Push(int n, Func<int, (float L, float R)> src)
        {
            int w = _w;
            int r = _r;                       // snapshot consumer cursor once
            int free = (_frames - 1) - ((w - r) & _mask);

            int take = n <= free ? n : free;
            for (int i = 0; i < take; i++)
            {
                var (l, rr) = src(i);
                int idx = ((w + i) & _mask) * 2;
                _buf[idx] = l;
                _buf[idx + 1] = rr;
            }
            _w = (w + take) & _mask;

            if (take < n) DroppedFrames += (n - take);
        }

        /// <summary>Push n frames of silence (used to keep stem length locked
        /// to realtime across WM_NOIO buffers — see machine notes on alignment).</summary>
        public void PushSilence(int n)
        {
            int w = _w;
            int r = _r;
            int free = (_frames - 1) - ((w - r) & _mask);
            int take = n <= free ? n : free;
            for (int i = 0; i < take; i++)
            {
                int idx = ((w + i) & _mask) * 2;
                _buf[idx] = 0f;
                _buf[idx + 1] = 0f;
            }
            _w = (w + take) & _mask;
            if (take < n) DroppedFrames += (n - take);
        }

        /// <summary>
        /// Consumer side. Copy up to <paramref name="maxFrames"/> available
        /// frames into <paramref name="dst"/> (interleaved L,R) starting at
        /// dstOffset floats. Returns frames copied.
        /// </summary>
        public int Drain(float[] dst, int dstOffset, int maxFrames)
        {
            int w = _w, r = _r;
            int avail = (w - r) & _mask;
            int take = avail < maxFrames ? avail : maxFrames;
            for (int i = 0; i < take; i++)
            {
                int idx = ((r + i) & _mask) * 2;
                dst[dstOffset + i * 2] = _buf[idx];
                dst[dstOffset + i * 2 + 1] = _buf[idx + 1];
            }
            _r = (r + take) & _mask;
            return take;
        }
    }
}
