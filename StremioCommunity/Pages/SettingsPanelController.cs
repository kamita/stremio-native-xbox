using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using StremioCommunity.Core;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace StremioCommunity.Pages
{
    /// <summary>
    /// Shared settings-panel logic (the original app's OpenSettings/RenderSettings/MoveSettings/
    /// ToggleSetting/AdjustSetting extracted from MainPage.xaml.cs). Renders rows into a
    /// <see cref="StackPanel"/> owned by the hosting page (the Home/Detail overlays or the
    /// standalone SettingsPage). The WebView2-specific rows (zoom / connections / restartSeek)
    /// are intentionally absent — they don't apply to the native XAML port. "bufferMb" (the
    /// native player's read-ahead cap) is kept.
    /// </summary>
    public sealed class SettingsPanelController
    {
        private sealed class SettingRow
        {
            public string Kind; // "number" | "toggle" | "cycle" | "text"
            public string Key;
            public string Title;
            public double Value;
            public double Min;
            public double Max;
            public double Step;
            public string Unit;
            public bool IsToggle;
            public bool On;
            public bool IsText;
            public double[] CycleValues;
            public int CycleIndex;
        }

        private static readonly string[] RowKeys =
        {
            "volume", "speed", "mute",
            "audioLang", "subLang",
            "pauseMin", "pauseFocus",
            "resume", "autoContinue",
            "debridProvider", "apiKey", "debridQuality", "debridAutoBuf",
            "bufferMb", "hdrQuality",
        };

        private static readonly double[] BufferMbSteps = { 0, 128, 256, 512, 768, 1024, 1536 }; // 0 = automatic
        private static readonly double[] HdrQualitySteps = { 0, 1, 2 }; // auto / force HDR / force SDR

        private readonly StackPanel _panel;
        private readonly Action<string> _log;
        private readonly Action<int> _liveVolume;
        private readonly Action<double> _liveRate;
        private readonly Action<bool> _liveMute;
        private int _index;

        // API-key editor: a TextBox focused on the Xbox on-screen keyboard.
        private bool _editing;
        private TextBox _editBox;
        private int _indexBeforeEdit; // row highlighted before the editor opened (restored on exit)

        /// <summary>
        /// Creates a controller that renders its rows into <paramref name="panel"/>.
        /// The live-apply callbacks let the current page push volume/rate/mute into a
        /// running player; pass null when the page has no player (e.g. the Home page).
        /// </summary>
        public SettingsPanelController(
            StackPanel panel,
            Action<string> log,
            Action<int> liveVolume = null,
            Action<double> liveRate = null,
            Action<bool> liveMute = null)
        {
            _panel = panel;
            _log = log;
            _liveVolume = liveVolume;
            _liveRate = liveRate;
            _liveMute = liveMute;
        }

        /// <summary>Number of settings rows (the D-pad wraps over this many).</summary>
        public int Count => RowKeys.Length;

        /// <summary>True while the API-key text editor is open (the page should route A/B to it).</summary>
        public bool IsEditing => _editing;

        /// <summary>
        /// Opens the API-key view/edit screen:
        /// - If a key is already set, shows it as a QR code + large readable text (scan with phone).
        /// - If no key is set, opens a TextBox for first-time entry.
        /// A: save/close · B: cancel.
        /// </summary>
        public void BeginApiKeyEdit()
        {
            if (_editing)
            {
                return;
            }

            _editing = true;
            _indexBeforeEdit = _index;
            _panel.Children.Clear();

            var currentKey = CommunitySettings.DebridApiKey ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(currentKey))
            {
                // --- Existing key: show QR + large text for phone scanning ---
                _panel.Children.Add(new TextBlock
                {
                    Text = "API key actual — escanea con tu teléfono para copiarla:",
                    FontSize = 18,
                    Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
                    Margin = new Thickness(0, 0, 0, 10),
                });

                var row = new StackPanel { Orientation = Orientation.Horizontal };

                var qr = BuildQrImage(currentKey);
                if (qr != null)
                {
                    row.Children.Add(new Image
                    {
                        Source = qr,
                        Width = 220,
                        Height = 220,
                        Margin = new Thickness(0, 0, 24, 0),
                        VerticalAlignment = VerticalAlignment.Top,
                    });
                }

                var textColumn = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                textColumn.Children.Add(new TextBlock
                {
                    Text = currentKey,
                    FontSize = 24,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xD5, 0x4F)),
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 700,
                });
                textColumn.Children.Add(new TextBlock
                {
                    Text = "O escanea el código QR con la cámara del teléfono.",
                    FontSize = 15,
                    Foreground = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
                    Margin = new Thickness(0, 8, 0, 0),
                });
                row.Children.Add(textColumn);
                _panel.Children.Add(row);
            }
            else
            {
                // --- No key yet: show TextBox for entry ---
                _panel.Children.Add(new TextBlock
                {
                    Text = "API key del debrid — teclea o pega tu token:",
                    FontSize = 18,
                    Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
                    Margin = new Thickness(0, 0, 0, 10),
                });

                _editBox = new TextBox
                {
                    Text = string.Empty,
                    FontSize = 24,
                    Foreground = new SolidColorBrush(Colors.White),
                    Background = new SolidColorBrush(Color.FromArgb(25, 255, 255, 255)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(4),
                    Padding = new Thickness(12, 10, 12, 10),
                };
                _panel.Children.Add(_editBox);

                _editBox.KeyDown += OnEditBoxKeyDown;
                _editBox.LostFocus += OnEditBoxLostFocus;
            }

            _statusBanner = new TextBlock
            {
                Text = "A: aplicar / cerrar · B: cancelar",
                FontSize = 15,
                Foreground = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
                Margin = new Thickness(0, 14, 0, 0),
            };
            _panel.Children.Add(_statusBanner);

            if (_editBox != null)
            {
                _editBox.Focus(FocusState.Programmatic);
            }
        }

        /// <summary>
        /// Back/B while the API-key editor is open cancels it (discards the change). Returns
        /// true when the key was consumed (the page must not also navigate/close the panel).
        /// </summary>
        public bool HandleBackKey()
        {
            if (_editing)
            {
                CancelApiKeyEdit();
                return true;
            }

            return false;
        }

        /// <summary>
        /// A while the API-key view is open: commits any typed value (TextBox mode) and closes.
        /// In QR-display mode (key already set) it simply closes.
        /// </summary>
        public void CommitApiKeyEdit()
        {
            if (!_editing)
            {
                return;
            }

            if (_editBox != null)
            {
                CommunitySettings.DebridApiKey = _editBox.Text ?? string.Empty;
                _log?.Invoke("Debrid API key: " + (string.IsNullOrWhiteSpace(CommunitySettings.DebridApiKey)
                    ? "(vacía — debrid desactivado)" : "(guardada)"));
            }

            CloseApiKeyEdit();
        }

        /// <summary>Cancels the editor (no change) and closes it.</summary>
        public void CancelApiKeyEdit()
        {
            if (!_editing)
            {
                return;
            }

            _log?.Invoke("Debrid API key: sin cambios");
            CloseApiKeyEdit();
        }

        private void CloseApiKeyEdit()
        {
            _editing = false;
            if (_editBox != null)
            {
                _editBox.KeyDown -= OnEditBoxKeyDown;
                _editBox.LostFocus -= OnEditBoxLostFocus;
                _editBox = null;
            }
            _panel.Children.Clear();
            Render();
        }

        // Enter commits; Escape clears (deactivates debrid) — then close.
        private void OnEditBoxKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                CommitApiKeyEdit();
            }
            else if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                _editBox.Text = string.Empty;
                CommitApiKeyEdit();
            }
        }

        private void OnEditBoxLostFocus(object sender, RoutedEventArgs e)
        {
            // The user dismissed the keyboard without A/B; keep what was typed.
            CommitApiKeyEdit();
        }

        private TextBlock _statusBanner;

        // ---- QR rendering for the API key ------------------------------------------------------

        /// <summary>
        /// Renders a QR image of <paramref name="text"/> using the app's own encoder.
        /// Returns null if encoding fails.
        /// </summary>
        private static BitmapImage BuildQrImage(string text)
        {
            try
            {
                var matrix = QRCode.Encode(text);
                var n = matrix.GetLength(0);
                const int scale = 10;
                var quiet = 4;
                var dim = (n + quiet * 2) * scale;
                var pixels = new byte[dim * dim * 4];

                for (var yy = 0; yy < dim; yy++)
                {
                    for (var xx = 0; xx < dim; xx++)
                    {
                        var mx = xx / scale - quiet;
                        var my = yy / scale - quiet;
                        var dark = mx >= 0 && mx < n && my >= 0 && my < n && matrix[my, mx];
                        var idx = (yy * dim + xx) * 4;
                        pixels[idx] = pixels[idx + 1] = pixels[idx + 2] = (byte)(dark ? 0 : 255);
                        pixels[idx + 3] = 255;
                    }
                }

                var stream = new InMemoryRandomAccessStream();
                var dataWriter = new DataWriter(stream);
                dataWriter.WriteBytes(pixels);
                var result = dataWriter.StoreAsync().AsTask().GetAwaiter().GetResult();
                if (result != 0)
                {
                    throw new IOException("Failed to write QR pixels (" + result + ")");
                }

                stream.Seek(0);
                var bitmap = new BitmapImage();
                bitmap.SetSource(stream);
                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Resets the highlight to the first row and re-renders.</summary>
        public void Open()
        {
            _index = 0;
            Render();
        }

        /// <summary>Steps the highlight up or down (wrapping) and re-renders.</summary>
        public void Move(bool down)
        {
            if (_editing)
            {
                return; // the keyboard owns navigation while typing
            }

            _index = down ? (_index + 1) % Count : (_index + Count - 1) % Count;
            Render();
        }

        /// <summary>A on a toggle row flips it; on a number/cycle row it steps forward.</summary>
        public void ToggleOrStep()
        {
            if (_editing)
            {
                CommitApiKeyEdit(); // A while editing the API key = save and close the editor
                return;
            }

            var row = CurrentRow(_index);
            if (row == null)
            {
                return;
            }

            switch (row.Key)
            {
                case "apiKey":
                    BeginApiKeyEdit();
                    return;
                case "mute":
                    CommunitySettings.Muted = !CommunitySettings.Muted;
                    _liveMute?.Invoke(CommunitySettings.Muted);
                    _log?.Invoke("Start muted: " + (CommunitySettings.Muted ? "ON" : "OFF"));
                    break;
                case "pauseMin":
                    CommunitySettings.PauseOnMinimize = !CommunitySettings.PauseOnMinimize;
                    _log?.Invoke("Pause on background: " + (CommunitySettings.PauseOnMinimize ? "ON" : "OFF"));
                    break;
                case "pauseFocus":
                    CommunitySettings.PauseOnLostFocus = !CommunitySettings.PauseOnLostFocus;
                    _log?.Invoke("Pause on lost focus: " + (CommunitySettings.PauseOnLostFocus ? "ON" : "OFF"));
                    break;
                case "resume":
                    CommunitySettings.ResumePlayback = !CommunitySettings.ResumePlayback;
                    _log?.Invoke("Resume playback: " + (CommunitySettings.ResumePlayback ? "ON" : "OFF"));
                    break;
                case "autoContinue":
                    CommunitySettings.AutoContinue = !CommunitySettings.AutoContinue;
                    _log?.Invoke("Auto-continue: " + (CommunitySettings.AutoContinue ? "ON" : "OFF"));
                    break;
                case "debridAutoBuf":
                    CommunitySettings.DebridAutoBuffering = !CommunitySettings.DebridAutoBuffering;
                    _log?.Invoke("Debrid auto-buffering: " + (CommunitySettings.DebridAutoBuffering ? "ON" : "OFF"));
                    break;
                default:
                    Adjust(1);
                    return;
            }

            Render();
        }

        /// <summary>LB/RB (and A as +) steps the highlighted number or cycle row.</summary>
        public void Adjust(int direction)
        {
            if (_editing)
            {
                return;
            }

            var row = CurrentRow(_index);
            if (row == null)
            {
                return;
            }

            if (row.Kind == "cycle" && row.CycleValues != null)
            {
                var count = row.CycleValues.Length;
                var newIndex = ((row.CycleIndex + direction) % count + count) % count;
                switch (row.Key)
                {
                    case "bufferMb":
                        CommunitySettings.BufferMbIndex = newIndex;
                        _log?.Invoke("Debrid buffer: " + DescribeCycle("bufferMb", newIndex) + " (applies to the next playback)");
                        break;
                    case "hdrQuality":
                        CommunitySettings.HdrQualityMode = newIndex;
                        _log?.Invoke("HDR quality: " + DescribeCycle("hdrQuality", newIndex) + " (applies to the next playback)");
                        break;
                    case "audioLang":
                        CommunitySettings.PreferredAudioLangIndex = newIndex;
                        _log?.Invoke("Audio language: " + DescribeCycle("audioLang", newIndex) + " (applies to the next playback)");
                        break;
                    case "subLang":
                        CommunitySettings.PreferredSubLangIndex = newIndex;
                        _log?.Invoke("Subtitle language: " + DescribeCycle("subLang", newIndex) + " (applies to the next playback)");
                        break;
                    case "debridProvider":
                        CommunitySettings.DebridProviderIndex = newIndex;
                        _log?.Invoke("Debrid provider: " + CommunitySettings.DebridProviderLabels[CommunitySettings.DebridProviderIndex]);
                        break;
                    case "debridQuality":
                        CommunitySettings.DebridQualityIndex = newIndex;
                        _log?.Invoke("Debrid quality: " + CommunitySettings.DebridQualityLabels[CommunitySettings.DebridQualityIndex]);
                        break;
                }

                Render();
                return;
            }

            var next = row.Value + (row.Step * direction);
            if (next < row.Min)
            {
                next = row.Min;
            }

            if (next > row.Max)
            {
                next = row.Max;
            }

            switch (row.Key)
            {
                case "volume":
                    CommunitySettings.InitialVolume = (int)next;
                    _liveVolume?.Invoke((int)next);
                    _log?.Invoke("Initial volume: " + (int)next + "%");
                    break;
                case "speed":
                    CommunitySettings.PlaybackRate = next;
                    _liveRate?.Invoke(next);
                    _log?.Invoke("Playback speed: " + next + "x");
                    break;
                default:
                    return;
            }

            Render();
        }

        /// <summary>Re-renders all rows into the host panel with the current highlight.</summary>
        public void Render()
        {
            _panel.Children.Clear();
            for (var i = 0; i < RowKeys.Length; i++)
            {
                var row = CurrentRow(i);
                if (row == null)
                {
                    continue;
                }

                var selected = i == _index;
                _panel.Children.Add(new TextBlock
                {
                    Text = row.Title + "  —  " + DescribeSetting(row),
                    FontSize = 22,
                    Foreground = selected ? new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xD5, 0x4F)) : new SolidColorBrush(Colors.White),
                    FontWeight = selected ? FontWeights.Bold : FontWeights.Normal,
                    Margin = new Thickness(0, 6, 0, 6),
                    Padding = new Thickness(8, 2, 8, 2),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
        }

        private SettingRow CurrentRow(int index)
        {
            switch (RowKeys[index])
            {
                case "volume":
                    return new SettingRow { Kind = "number", Key = "volume", Title = "Initial volume", Value = CommunitySettings.InitialVolume, Min = 0, Max = 100, Step = 5, Unit = "%" };
                case "speed":
                    return new SettingRow { Kind = "number", Key = "speed", Title = "Playback speed", Value = CommunitySettings.PlaybackRate, Min = 0.25, Max = 4.0, Step = 0.25, Unit = "x" };
                case "mute":
                    return new SettingRow { Kind = "toggle", Key = "mute", Title = "Start muted", IsToggle = true, On = CommunitySettings.Muted };
                case "audioLang":
                    return new SettingRow { Kind = "cycle", Key = "audioLang", Title = "Audio language", CycleValues = LangCycleValues(), CycleIndex = CommunitySettings.PreferredAudioLangIndex };
                case "subLang":
                    return new SettingRow { Kind = "cycle", Key = "subLang", Title = "Subtitle language", CycleValues = LangCycleValues(), CycleIndex = CommunitySettings.PreferredSubLangIndex };
                case "pauseMin":
                    return new SettingRow { Kind = "toggle", Key = "pauseMin", Title = "Pause on background", IsToggle = true, On = CommunitySettings.PauseOnMinimize };
                case "pauseFocus":
                    return new SettingRow { Kind = "toggle", Key = "pauseFocus", Title = "Pause on lost focus", IsToggle = true, On = CommunitySettings.PauseOnLostFocus };
                case "resume":
                    return new SettingRow { Kind = "toggle", Key = "resume", Title = "Resume playback", IsToggle = true, On = CommunitySettings.ResumePlayback };
                case "autoContinue":
                    return new SettingRow { Kind = "toggle", Key = "autoContinue", Title = "Auto-continue next", IsToggle = true, On = CommunitySettings.AutoContinue };
                case "debridProvider":
                    return new SettingRow { Kind = "cycle", Key = "debridProvider", Title = "Debrid provider", CycleValues = CycleOf(CommunitySettings.DebridProviders), CycleIndex = CommunitySettings.DebridProviderIndex };
                case "apiKey":
                    return new SettingRow { Kind = "text", Key = "apiKey", Title = "Debrid API key", IsText = true };
                case "debridQuality":
                    return new SettingRow { Kind = "cycle", Key = "debridQuality", Title = "Debrid quality", CycleValues = CycleOf(CommunitySettings.DebridQualityValues), CycleIndex = CommunitySettings.DebridQualityIndex };
                case "debridAutoBuf":
                    return new SettingRow { Kind = "toggle", Key = "debridAutoBuf", Title = "Debrid auto-buffering", IsToggle = true, On = CommunitySettings.DebridAutoBuffering };
                case "bufferMb":
                    return new SettingRow { Kind = "cycle", Key = "bufferMb", Title = "Debrid buffer", CycleValues = BufferMbSteps, CycleIndex = CommunitySettings.BufferMbIndex };
                case "hdrQuality":
                    return new SettingRow { Kind = "cycle", Key = "hdrQuality", Title = "HDR quality", CycleValues = HdrQualitySteps, CycleIndex = CommunitySettings.HdrQualityMode };
                default:
                    return null;
            }
        }

        private static double[] LangCycleValues()
        {
            var values = new double[CommunitySettings.LanguageCodes.Length];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = i;
            }

            return values;
        }

        /// <summary>Builds a 1-per-entry cycle value array sized to a <see cref="string"/> options list.</summary>
        private static double[] CycleOf(string[] options)
        {
            var values = new double[options.Length];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = i;
            }

            return values;
        }

        private string DescribeSetting(SettingRow row)
        {
            if (row.IsToggle)
            {
                return row.On ? "ON" : "OFF";
            }

            if (row.IsText)
            {
                // Show a masked status rather than the secret itself.
                return CommunitySettings.DebridConfigured ? "●●●●●●●● (A para cambiar)" : "(no configurado — A para escribir)";
            }

            if (row.Kind == "cycle")
            {
                return DescribeCycle(row.Key, row.CycleIndex);
            }

            return FormatSettingValue(row.Value, row.Unit, row.Step);
        }

        private static string DescribeCycle(string key, int index)
        {
            switch (key)
            {
                case "bufferMb":
                    var mb = (int)BufferMbSteps[index];
                    return mb == 0 ? "automatic" : mb + " MB";
                case "hdrQuality":
                    switch (index)
                    {
                        case 1: return "force HDR";
                        case 2: return "force SDR";
                        default: return "auto (follow video)";
                    }
                case "audioLang":
                case "subLang":
                    return index < CommunitySettings.LanguageLabels.Length
                        ? CommunitySettings.LanguageLabels[index]
                        : string.Empty;
                case "debridProvider":
                    return index < CommunitySettings.DebridProviderLabels.Length
                        ? CommunitySettings.DebridProviderLabels[index]
                        : string.Empty;
                case "debridQuality":
                    return index < CommunitySettings.DebridQualityLabels.Length
                        ? CommunitySettings.DebridQualityLabels[index]
                        : string.Empty;
                default:
                    return string.Empty;
            }
        }

        private static string FormatSettingValue(double value, string unit, double step)
        {
            if (step >= 1)
            {
                return ((int)Math.Round(value)).ToString(System.Globalization.CultureInfo.InvariantCulture) + unit;
            }

            return value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + unit;
        }
    }
}
