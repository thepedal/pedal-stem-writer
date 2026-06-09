using System;
using System.Linq;
using System.Reflection;
using System.IO;
using Buzz.MachineInterface;
using BuzzGUI.Interfaces;
using BuzzGUI.Common;

namespace PedalStemWriter
{
    // ── Machine declaration ────────────────────────────────────────────────
    // Effect, multi-IO. The IList<Sample[]>/IList<Sample[]> Work signature is
    // what makes ReBuzz set MachineInfoFlags.MULTI_IO (Build §7.1). InputCount/
    // OutputCount on the attribute have NO runtime effect on managed channel
    // counts (Build §7.3/§8) — the real counts are set from Song.MachineAdded.
    //
    // Topology: N stereo inputs -> 1 stereo summed output -> Master. Sources
    // route INTO the stem writer (not straight to Master); the stem writer passes the
    // unity sum through so audio is unchanged, every input pin is captured dry
    // as a stem, and the machine sits in the pull path so Work() is actually
    // called (a pure leaf with no path to Master would never run).
    [MachineDecl(
        Name = "Pedal Stem Writer",
        ShortName = "StemWr",
        Author = "The Pedal",
        MaxTracks = 1,
        InputCount = PedalStemWriterMachine.MAX_STEMS,
        OutputCount = 1)]
    public class PedalStemWriterMachine : IBuzzMachine, ICaptureHost
    {
        public const int MAX_STEMS = 8;          // stereo input pins; bump as needed
        const float SCALE = 32768f;              // ReBuzz ±32768 convention (Core §38)

        readonly IBuzzMachineHost host;

        // ── shared with audio / tap producers ──────────────────────────────
        volatile bool _capturing;
        volatile StemRing[] _stemRings;          // length MAX_STEMS; assigned before _capturing flips
        volatile StemRing _masterRing;           // null unless master capture is on
        volatile int _connectedMask;             // bit k set once input[k] seen non-null this take
        volatile int _masterModeLive;            // snapshot of _master at capture start (0 off,1 tap,2 sum)

        CaptureGate _gate;
        CaptureWriter _writer;
        string _takeDir;

        // ── GUI-facing reads (float/bool reads are atomic on x64; Core §26.4) ──
        readonly float[] _pinPeak = new float[MAX_STEMS];   // per-pin peak, ±1.0, audio-thread writer
        public bool CapturingNow => _capturing;
        public string CurrentTakeDir => _takeDir;
        public float GetPinPeak(int k) => (k >= 0 && k < MAX_STEMS) ? _pinPeak[k] : 0f;

        // Output root for takes. Persisted via MachineState below; the GUI's
        // "Choose folder…" button writes it. Setting the field directly is safe
        // here — MachineState is our own byte buffer, not a parameter (the §13.1
        // parameter-persistence trap only applies to [ParameterDecl] values).
        string _outputRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "ReBuzz Stems");

        public string OutputRoot
        {
            get => _outputRoot;
            set { if (!string.IsNullOrWhiteSpace(value)) _outputRoot = value; }
        }

        // Per-pin user names. null/blank entry => fall back to "Stem N". Read only
        // on the UI thread (GUI edits, GetChannelName, capture-start snapshot).
        readonly string[] _stemNames = new string[MAX_STEMS];

        public string GetStemName(int k)
        {
            if (k < 0 || k >= MAX_STEMS) return "";
            var s = _stemNames[k];
            return string.IsNullOrWhiteSpace(s) ? ("Stem " + (k + 1)) : s;
        }

        public void SetStemName(int k, string name)
        {
            if (k < 0 || k >= MAX_STEMS) return;
            _stemNames[k] = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }

        // ── State persistence (Core §39): magic + version + body ────────────
        // ReBuzz writes the getter's bytes into the song and replays them to the
        // setter on load, before the GUI exists. v2 appends the stem names; the
        // setter still reads v1 songs (folder only) without discarding them.
        const uint STATE_MAGIC = 0x53574453u;   // "SWDS"
        const byte STATE_VERSION = 2;

        public byte[] MachineState
        {
            get
            {
                try
                {
                    using var ms = new MemoryStream();
                    using var bw = new System.IO.BinaryWriter(ms);
                    bw.Write(STATE_MAGIC);
                    bw.Write(STATE_VERSION);
                    bw.Write(_outputRoot ?? "");
                    bw.Write(MAX_STEMS);
                    for (int k = 0; k < MAX_STEMS; k++)
                        bw.Write(_stemNames[k] ?? "");
                    return ms.ToArray();
                }
                catch { return Array.Empty<byte>(); }
            }
            set
            {
                if (value == null || value.Length < 5) return;
                try
                {
                    using var ms = new MemoryStream(value);
                    using var br = new System.IO.BinaryReader(ms);
                    if (br.ReadUInt32() != STATE_MAGIC) return;   // not our format
                    byte v = br.ReadByte();

                    string root = br.ReadString();                // present in v1 and v2
                    if (!string.IsNullOrWhiteSpace(root)) _outputRoot = root;

                    if (v >= 2)                                   // names appended in v2+
                    {
                        int count = br.ReadInt32();
                        for (int k = 0; k < count; k++)
                        {
                            string nm = br.ReadString();
                            if (k < MAX_STEMS)
                                _stemNames[k] = string.IsNullOrWhiteSpace(nm) ? null : nm;
                        }
                    }
                }
                catch { /* corrupt — keep what we have */ }
            }
        }

        public PedalStemWriterMachine(IBuzzMachineHost host)
        {
            this.host = host;
            // host.Machine is null in the ctor — defer channel-count + hooks to
            // MachineAdded (Build §8.1). Subscribe on a NON-conditional path so
            // the chain can't short-circuit (Core §16 / Build §8.1).
            Global.Buzz.Song.MachineAdded += OnMachineAdded;
            Global.Buzz.Song.MachineRemoved += OnMachineRemoved;
        }

        // ── parameters (global group) ───────────────────────────────────────
        [ParameterDecl(Name = "Arm", MinValue = 0, MaxValue = 1, DefValue = 0,
            ValueDescriptions = new[] { "Idle", "Armed" })]
        public int Arm { get; set; }

        [ParameterDecl(Name = "Master", MinValue = 0, MaxValue = 2, DefValue = 1,
            ValueDescriptions = new[] { "Off", "True master (tap)", "Sum of stems" })]
        public int Master { get; set; } = 1;

        [ParameterDecl(Name = "Format", MinValue = 0, MaxValue = 1, DefValue = 0,
            ValueDescriptions = new[] { "32-bit float", "16-bit PCM" })]
        public int Format { get; set; }

        // ── machine lifecycle ───────────────────────────────────────────────
        void OnMachineAdded(IMachine m)
        {
            if (m != host.Machine) return;

            host.InputChannelCount = MAX_STEMS;   // N stem inputs
            host.OutputChannelCount = 1;          // single summed bus to Master

            HookMasterTap();                      // hooked once; handler no-ops unless capturing in tap mode

            _gate = new CaptureGate(this);
            _gate.Start();
        }

        void OnMachineRemoved(IMachine m)
        {
            if (m != host.Machine) return;
            _gate?.Stop();
            UnhookMasterTap();
            Global.Buzz.Song.MachineAdded -= OnMachineAdded;
            Global.Buzz.Song.MachineRemoved -= OnMachineRemoved;
        }

        // Pin labels for the connection menu (Build §8.2 / Tracker §12.4) — uses
        // the user's stem name so menu labels and WAV filenames stay in sync.
        public string GetChannelName(bool input, int index)
        {
            if (input) return GetStemName(index);
            return "Sum";
        }

        // ── audio: sum inputs -> output[0]; capture stems if armed ──────────
        public bool Work(System.Collections.Generic.IList<Sample[]> output,
                         System.Collections.Generic.IList<Sample[]> input,
                         int n, WorkModes mode)
        {
            Sample[] outBus = (output != null && output.Count > 0) ? output[0] : null;
            bool capturing = _capturing;
            StemRing[] rings = _stemRings;        // local snapshot (atomic ref read)

            // No input this buffer: keep stem length locked to realtime by
            // padding every pin that has been connected this take, so the
            // tap-driven master and the Work-driven stems stay the same length.
            if (mode == WorkModes.WM_NOIO)
            {
                if (outBus != null)
                    for (int i = 0; i < n; i++) { outBus[i].L = 0f; outBus[i].R = 0f; }

                if (capturing && rings != null) PadConnected(rings, n);
                return false;
            }

            // Zero the output bus, then accumulate the dry unity sum.
            if (outBus != null)
                for (int i = 0; i < n; i++) { outBus[i].L = 0f; outBus[i].R = 0f; }

            int mask = _connectedMask;
            bool any = false;

            for (int k = 0; k < MAX_STEMS; k++)
            {
                Sample[] inK = (input != null && k < input.Count) ? input[k] : null;
                if (inK != null)
                {
                    mask |= (1 << k);
                    any = true;

                    // sum into the output bus (kept at ±32768 for Master) and
                    // track peak for the GUI VU (normalised ±1.0)
                    float pk = 0f;
                    if (outBus != null)
                        for (int i = 0; i < n; i++)
                        {
                            outBus[i].L += inK[i].L; outBus[i].R += inK[i].R;
                            float a = Math.Abs(inK[i].L), b = Math.Abs(inK[i].R);
                            if (a > pk) pk = a; if (b > pk) pk = b;
                        }
                    else
                        for (int i = 0; i < n; i++)
                        {
                            float a = Math.Abs(inK[i].L), b = Math.Abs(inK[i].R);
                            if (a > pk) pk = a; if (b > pk) pk = b;
                        }
                    _pinPeak[k] = pk / SCALE;

                    // capture this stem (normalised to ±1.0 for the WAV)
                    if (capturing && rings != null && rings[k] != null)
                    {
                        var src = inK;
                        rings[k].Push(n, i => (src[i].L / SCALE, src[i].R / SCALE));
                    }
                }
                else if (capturing && rings != null && rings[k] != null && (mask & (1 << k)) != 0)
                {
                    // connected earlier this take but null now → pad to keep length
                    rings[k].PushSilence(n);
                }
            }
            _connectedMask = mask;

            // "Sum of stems" master: push the just-built output bus (the sum)
            // — perfectly aligned with the stems, no tap needed.
            if (capturing && _masterModeLive == 2 && _masterRing != null && outBus != null)
            {
                var bus = outBus;
                _masterRing.Push(n, i => (bus[i].L / SCALE, bus[i].R / SCALE));
            }

            return any;
        }

        static void PadConnected(StemRing[] rings, int n)
        {
            for (int k = 0; k < rings.Length; k++)
                rings[k]?.PushSilence(n);
        }

        // ── ICaptureHost (UI thread only) ───────────────────────────────────
        public bool Armed => Arm != 0;

        public bool TryGetTransport(out int playPos, out int loopStart, out int loopEnd)
        {
            playPos = loopStart = loopEnd = 0;
            try
            {
                var song = Global.Buzz?.Song;
                if (song == null) return false;
                playPos = song.PlayPosition;
                loopStart = song.LoopStart;
                loopEnd = song.LoopEnd;
                return true;
            }
            catch { return false; }
        }

        public void OnCaptureStart()
        {
            int sr = GetSampleRate();
            int frames = Math.Max(sr * 2, 1 << 16);   // ~2 s of slack per ring
            var fmt = Format == 1 ? WavFormat.Pcm16 : WavFormat.Float32;
            _masterModeLive = Master;

            var stems = new StemRing[MAX_STEMS];
            for (int k = 0; k < MAX_STEMS; k++) stems[k] = new StemRing(frames);
            StemRing master = (_masterModeLive != 0) ? new StemRing(frames) : null;

            _takeDir = Path.Combine(_outputRoot, "Take_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));

            // publish refs BEFORE flipping the flag so producers see non-null rings
            _connectedMask = 0;
            _stemRings = stems;
            _masterRing = master;

            _writer = new CaptureWriter(_takeDir, sr, fmt, stems, master,
                                        idx => GetChannelName(true, idx));
            _writer.Start();

            _capturing = true;
        }

        public void OnCaptureStop()
        {
            _capturing = false;            // producers stop pushing
            _writer?.Stop();               // background thread does final drain + close
            _writer = null;
            _stemRings = null;
            _masterRing = null;

            WritebackParameter("Arm", 0);  // one-pass: disarm
        }

        // ── MasterTap hook (Core §37) ───────────────────────────────────────
        // Prefer the event accessor (GetEvent → AddEventHandler); fall back to
        // the private backing field + Delegate.Combine. The event path is what
        // makes the tap fire on 1827 (Profiler2 §8.3 / Core §37.1).
        EventInfo _tapEvent;
        FieldInfo _tapField;
        Delegate _tapDelegate;

        void HookMasterTap()
        {
            try
            {
                var buzz = Global.Buzz;
                var t = buzz.GetType();
                _tapEvent = t.GetEvent("MasterTap",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                var mi = typeof(PedalStemWriterMachine).GetMethod(nameof(OnMasterTap),
                    BindingFlags.NonPublic | BindingFlags.Instance);

                if (_tapEvent != null)
                {
                    _tapDelegate = Delegate.CreateDelegate(_tapEvent.EventHandlerType, this, mi);
                    _tapEvent.AddEventHandler(buzz, _tapDelegate);
                    return;
                }

                _tapField = t.GetField("MasterTap",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_tapField != null)
                {
                    _tapDelegate = Delegate.CreateDelegate(_tapField.FieldType, this, mi);
                    var cur = (Delegate)_tapField.GetValue(buzz);
                    _tapField.SetValue(buzz, Delegate.Combine(cur, _tapDelegate));
                }
            }
            catch { /* tap unavailable on this build — "True master" silently degrades */ }
        }

        void UnhookMasterTap()
        {
            try
            {
                var buzz = Global.Buzz;
                if (_tapDelegate == null) return;
                if (_tapEvent != null) _tapEvent.RemoveEventHandler(buzz, _tapDelegate);
                else if (_tapField != null)
                {
                    var cur = (Delegate)_tapField.GetValue(buzz);
                    _tapField.SetValue(buzz, Delegate.Remove(cur, _tapDelegate));
                }
            }
            catch { }
            _tapDelegate = null;
        }

        // Producer for the master ring in "True master" mode. Allocation-free,
        // no locks, no exceptions out (Core §37.2). Samples are ±32768 (§38.2)
        // and interleaved when stereo. NOTE: verify SongTime's namespace against
        // your SDK — it is referenced verbatim as `SongTime t` in the notes.
        void OnMasterTap(float[] samples, bool stereo, SongTime time)
        {
            try
            {
                if (!_capturing || _masterModeLive != 1) return;
                var ring = _masterRing;
                if (ring == null || samples == null) return;

                if (stereo)
                {
                    int frames = samples.Length / 2;
                    var s = samples;
                    ring.Push(frames, i => (s[i * 2] / SCALE, s[i * 2 + 1] / SCALE));
                }
                else
                {
                    int frames = samples.Length;
                    var s = samples;
                    ring.Push(frames, i => (s[i] / SCALE, s[i] / SCALE));  // centre mono
                }
            }
            catch { }
        }

        // ── helpers ─────────────────────────────────────────────────────────
        int GetSampleRate()
        {
            try { return host.MasterInfo.SamplesPerSec; }   // verify member name vs SDK
            catch { return 44100; }
        }

        // Route a self-parameter write through ParameterCore.SetValue so it
        // persists and fires the property setter (Tracker §13.1).
        void WritebackParameter(string name, int value)
        {
            try
            {
                var groups = host?.Machine?.ParameterGroups;
                if (groups == null) return;
                foreach (var g in groups)
                    foreach (var p in g.Parameters)
                        if (p != null && p.Name == name) { p.SetValue(0, value); return; }
            }
            catch { }
        }
    }
}
