using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using BuzzGUI.Interfaces;

namespace PedalStemWriter
{
    // Embedded in the parameter window above the sliders (Core §26).
    [MachineGUIFactoryDecl(PreferWindowedGUI = false)]
    public class PedalStemWriterGuiFactory : IMachineGUIFactory
    {
        public IMachineGUI CreateGUI(IMachineGUIHost host) => new PedalStemWriterGui();
    }

    // Standard child controls only, so UserControl is the right base (Core §26.3).
    public class PedalStemWriterGui : UserControl, IMachineGUI
    {
        IMachine _iMachine;
        PedalStemWriterMachine _m;

        readonly TextBlock _status = new TextBlock { Margin = new Thickness(0, 4, 0, 4) };
        readonly TextBlock _path = new TextBlock { Foreground = Brushes.Gray, FontSize = 10 };
        readonly Button _arm = new Button { Content = "Arm", Padding = new Thickness(12, 4, 12, 4) };
        readonly Button _folderBtn = new Button { Content = "Choose folder…", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 4, 0, 0) };
        readonly TextBlock _folder = new TextBlock { Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4) };
        readonly Rectangle[] _vu = new Rectangle[PedalStemWriterMachine.MAX_STEMS];
        readonly float[] _vuHold = new float[PedalStemWriterMachine.MAX_STEMS];
        readonly TextBox[] _nameBox = new TextBox[PedalStemWriterMachine.MAX_STEMS];
        bool _namesInit;
        readonly DispatcherTimer _timer;

        public IMachine Machine
        {
            get => _iMachine;
            set { _iMachine = value; _m = value?.ManagedMachine as PedalStemWriterMachine; }
        }

        public PedalStemWriterGui()
        {
            var root = new StackPanel { Margin = new Thickness(8) };

            _arm.Click += (_, __) => ToggleArm();
            root.Children.Add(_arm);
            root.Children.Add(_status);

            _folderBtn.Click += (_, __) => ChooseFolder();
            root.Children.Add(_folderBtn);
            root.Children.Add(_folder);

            var meters = new StackPanel { Margin = new Thickness(0, 6, 0, 6) };
            for (int k = 0; k < _vu.Length; k++)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
                int pin = k;   // capture for the closure
                _nameBox[k] = new TextBox
                {
                    Width = 96,
                    Margin = new Thickness(0, 0, 6, 0),
                    FontSize = 11,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                _nameBox[k].TextChanged += (_, __) => { if (_namesInit) _m?.SetStemName(pin, _nameBox[pin].Text); };
                row.Children.Add(_nameBox[k]);
                _vu[k] = new Rectangle { Height = 8, Width = 0, Fill = Brushes.LimeGreen, VerticalAlignment = VerticalAlignment.Center };
                var track = new Border { Width = 160, Height = 10, Background = new SolidColorBrush(Color.FromRgb(40, 40, 40)) };
                var inner = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
                inner.Children.Add(_vu[k]);
                track.Child = inner;
                row.Children.Add(track);
                meters.Children.Add(row);
            }
            root.Children.Add(meters);
            root.Children.Add(_path);

            Content = root;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _timer.Tick += (_, __) => Refresh();
            _timer.Start();
            Unloaded += (_, __) => _timer.Stop();
        }

        void ToggleArm()
        {
            if (_iMachine == null) return;
            bool armed = ReadArm() != 0;
            SetArm(armed ? 0 : 1);
        }

        void ChooseFolder()
        {
            if (_m == null) return;
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Choose stem output folder",
                InitialDirectory = _m.OutputRoot ?? ""
            };
            if (dlg.ShowDialog() == true)
                _m.OutputRoot = dlg.FolderName;   // persisted via MachineState on next save
        }

        int ReadArm()
        {
            var p = FindParam("Arm");
            return p?.GetValue(0) ?? 0;
        }

        void SetArm(int v)
        {
            var p = FindParam("Arm");
            p?.SetValue(0, v);   // routes through SetValue so it persists (Tracker §13.1)
        }

        IParameter FindParam(string name)
        {
            if (_iMachine?.ParameterGroups == null) return null;
            foreach (var g in _iMachine.ParameterGroups)
                foreach (var p in g.Parameters)
                    if (p != null && p.Name == name) return p;
            return null;
        }

        void Refresh()
        {
            if (_m == null) return;

            // Populate the name boxes from machine state once it's available
            // (MachineState has already been applied by load at this point).
            if (!_namesInit)
            {
                for (int k = 0; k < _nameBox.Length; k++)
                    _nameBox[k].Text = _m.GetStemName(k);
                _namesInit = true;
            }

            bool capturing = _m.CapturingNow;
            bool armed = ReadArm() != 0;

            _status.Text = capturing ? "● RECORDING" : (armed ? "armed — waiting for loop region" : "idle");
            _status.Foreground = capturing ? Brushes.OrangeRed : (armed ? Brushes.Gold : Brushes.LightGray);
            _arm.Content = armed ? "Disarm" : "Arm";

            _folder.Text = "Output: " + (_m.OutputRoot ?? "");
            _folderBtn.IsEnabled = !capturing;   // root is read at take start; don't change mid-take

            _path.Text = capturing && _m.CurrentTakeDir != null ? _m.CurrentTakeDir : "";

            for (int k = 0; k < _vu.Length; k++)
            {
                _nameBox[k].IsEnabled = !capturing;   // names locked in at take start
                float peak = _m.GetPinPeak(k);           // ±1.0
                if (peak > _vuHold[k]) _vuHold[k] = peak;
                else _vuHold[k] *= 0.85f;                // UI-side decay
                _vu[k].Width = Math.Min(160f, _vuHold[k] * 160f);
                _vu[k].Fill = _vuHold[k] > 0.9f ? Brushes.OrangeRed
                            : _vuHold[k] > 0.6f ? Brushes.Gold
                            : Brushes.LimeGreen;
            }
        }
    }
}
