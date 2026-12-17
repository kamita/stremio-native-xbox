using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StremioCommunity.Core;
using StremioCommunity.Models;
using Windows.Gaming.Input;
using Windows.UI;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace StremioCommunity.Pages
{
    /// <summary>
    /// Detail page: meta info on the left (poster, name, description, genres, cast),
    /// and on the right either the episode list (series) or the available streams
    /// (movie / episode). A on a row navigates forward (episode → episode detail,
    /// stream → PlayerPage).
    /// </summary>
    public sealed partial class DetailPage : Page
    {
        /// <summary>Navigation arguments passed from the Home page (or a parent episode list).</summary>
        public sealed class Args
        {
            /// <summary>Meta type: "movie" or "series".</summary>
            public string Type;

            /// <summary>Stremio id (base id for series, full id for episodes/movies).</summary>
            public string Id;

            /// <summary>User profile (may be null when not signed in).</summary>
            public StremioProfile Profile;
        }

        private readonly GamepadInput _gamepad = new GamepadInput();
        private readonly StremioApiClient _api = new StremioApiClient();
        private SettingsPanelController _settings; // created in OnNavigatedTo (needs the XAML panel)

        private StremioMeta _meta;
        private StremioProfile _profile;

        private readonly List<ListRow> _rows = new List<ListRow>();
        private int _rowIndex;

        private PadButton _lastPadBtn;
        private int _lastPadBtnMs;
        private int _lastBackTick = Environment.TickCount - 1000;

        private sealed class ListRow
        {
            public TextBlock Block;
            public Action Activate;
        }

        public Args _navArgs;

        public DetailPage() : this(null)
        {
        }

        public DetailPage(Args navArgs)
        {
            _navArgs = navArgs;
            InitializeComponent();
        }

        private bool _loaded; // one-time guard: load runs on first entry, not on every back-stack re-entry

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            // CoreWindow.KeyDown intercepts EVERY key (including D-pad) before the XAML
            // focus-navigation system consumes it. AcceleratorKeyActivated never receives
            // D-pad reliably, so this is the primary input path.
            Window.Current.CoreWindow.KeyDown += OnCoreKeyDown;

            Window.Current.CoreWindow.Dispatcher.AcceleratorKeyActivated += OnAcceleratorKeyActivated;
            SystemNavigationManager.GetForCurrentView().BackRequested += OnBackRequested;
            _gamepad.Pressed += OnPadButton;
            _gamepad.Start();
            base.OnNavigatedTo(e);

            if (!_loaded)
            {
                _loaded = true;
                _settings = new SettingsPanelController(SettingsItems, msg => Log("info", msg));

                // Frame.Navigate passes args via e.Parameter (not the constructor), so
                // prefer that. Fall back to _navArgs for direct instantiation.
                var args = e.Parameter as Args;
                if (args == null)
                {
                    args = _navArgs ?? new Args { Type = "movie", Id = string.Empty };
                }
                var type = args.Type ?? "movie";
                var id = args.Id ?? string.Empty;
                _profile = args.Profile;

                Log("info", "Detail " + type + " " + id);
                _ = LoadAsync(type, id);
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            Window.Current.CoreWindow.KeyDown -= OnCoreKeyDown;
            Window.Current.CoreWindow.Dispatcher.AcceleratorKeyActivated -= OnAcceleratorKeyActivated;
            SystemNavigationManager.GetForCurrentView().BackRequested -= OnBackRequested;
            _gamepad.Stop();
            base.OnNavigatedFrom(e);
        }

        // ---- Primary input: CoreWindow.KeyDown (every key incl. D-pad, before focus-nav) -----
        // VK map (Xbox, from session.log): D-pad 0xCB-0xCE, A/B/X/Y = 0xC3-0xC6, LB=0x10.
        // Only pad-only ranges are intercepted — 0x2F, 0x30-0x32 and 0x42 are PRINTABLE
        // characters (minus, digits 0-2, letter B) and must reach the focused TextBox.
        private void OnCoreKeyDown(CoreWindow sender, KeyEventArgs e)
        {
            var vk = (int)e.VirtualKey;

            // While a text field has focus, only pad A (0xC3) and B (0xC4) are intercepted.
            if (FocusManager.GetFocusedElement() is TextBox)
            {
                if (vk == 0xC3) { OnPadButton(PadButton.A); e.Handled = true; return; }
                if (vk == 0xC4) { HandleBack(); e.Handled = true; return; }
                return;
            }

            if ((vk >= 0xCB && vk <= 0xCE) || (vk >= 0x25 && vk <= 0x28))
            {
                switch (vk)
                {
                    case 0xCB: case 0x26: OnPadButton(PadButton.Up); break;
                    case 0xCC: case 0x28: OnPadButton(PadButton.Down); break;
                    case 0xCD: case 0x25: OnPadButton(PadButton.Left); break;
                    case 0xCE: case 0x27: OnPadButton(PadButton.Right); break;
                    default: break;
                }
                e.Handled = true;
                return;
            }

            if (vk >= 0xC3 && vk <= 0xC6)
            {
                switch (vk)
                {
                    case 0xC3: OnPadButton(PadButton.A); break;
                    case 0xC4: HandleBack(); break;
                    case 0xC5: OnPadButton(PadButton.X); break;
                    case 0xC6: OnPadButton(PadButton.Y); break;
                }
                e.Handled = true;
                return;
            }

            switch (vk)
            {
                case 0xC8: ScrollList(1); e.Handled = true; return;   // R stick → scroll down
                case 0xD7: ScrollList(-1); e.Handled = true; return;  // R stick → scroll up
                case 0xD8: ScrollList(1); e.Handled = true; return;   // R stick → scroll down
                case 0xCF: OnPadButton(PadButton.Menu); e.Handled = true; return;
                case 0xD0: OnPadButton(PadButton.Share); e.Handled = true; return;
            }
        }

        /// <summary>Scrolls the stream list by one step (right stick up/down).</summary>
        private void ScrollList(int direction)
        {
            if (ListScroll == null || ListScroll.ScrollableHeight <= 0 || ListScroll.ViewportHeight <= 0)
            {
                return;
            }

            try
            {
                var step = Math.Max(60, ListScroll.ViewportHeight * 0.25) * direction;
                var target = Math.Max(0, Math.Min(
                    ListScroll.VerticalOffset + step,
                    ListScroll.ScrollableHeight));
                ListScroll.ChangeView(null, target, null);
            }
            catch (Exception ex)
            {
                Log("warn", "ScrollList falló: " + ex.Message);
            }
        }

        // ---- Data ------------------------------------------------------------------------------

        private async Task LoadAsync(string type, string id)
        {
            ListHeader.Text = type == "series" ? "Episodes" : "Streams";

            if (_profile == null)
            {
                try
                {
                    _profile = await _api.GetProfileAsync();
                }
                catch (Exception ex)
                {
                    Log("warn", "Profile unavailable: " + ex.Message);
                }
            }

            StremioMeta meta;
            try
            {
                meta = await _api.GetMetaAsync(type, id);
            }
            catch (Exception ex)
            {
                Log("warn", "Meta failed for " + type + " " + id + ": " + ex.Message);
                meta = null;
            }

            if (meta == null)
            {
                meta = new StremioMeta { Type = type, Id = id, Name = id };
                Log("warn", "Meta unavailable for " + type + " " + id + " — showing streams only");
            }

            _meta = meta;
            RenderMeta();

            if (type == "series")
            {
                BuildEpisodes(meta);
            }
            else
            {
                await LoadStreamsAsync(type, id);
            }
        }

        private async Task LoadStreamsAsync(string type, string id)
        {
            var loadingBlock = new TextBlock { Text = "Loading streams…", FontSize = 20, Foreground = new SolidColorBrush(Colors.White), Margin = new Thickness(0, 8, 0, 8) };
            ListItems.Children.Add(loadingBlock);
            _rows.Clear();
            _rows.Add(new ListRow { Block = loadingBlock, Activate = null });
            _rowIndex = 0;

            IReadOnlyList<StremioApiClient.StreamRow> streams;
            try
            {
                streams = await _api.GetStreamsAsync(_profile, type, id);
            }
            catch (Exception ex)
            {
                Log("error", "Streams failed: " + ex.Message);
                streams = new List<StremioApiClient.StreamRow>();
            }

            ListItems.Children.Clear();
            _rows.Clear();

            foreach (var row in streams)
            {
                var stream = row.Stream;

                // Direct HTTP streams → native player.
                if (!string.IsNullOrEmpty(stream.Url))
                {
                    var text = FormatStream(stream) + "  —  " + row.Name;
                    var localId = id;
                    _rows.Add(BuildRow(text, () =>
                    {
                        PlayNow(type, localId, stream);
                    }));
                    continue;
                }

                // External service links (WatchHub: Netflix/HBO/Amazon) → open in the browser.
                if (!string.IsNullOrEmpty(stream.ExternalUrl))
                {
                    var label = stream.Name + (string.IsNullOrEmpty(stream.Description) ? string.Empty : "  |  " + stream.Description.Replace('\n', ' ').Trim())
                        + "  —  " + row.Name + "  (abre en el navegador)";
                    var external = stream.ExternalUrl;
                    _rows.Add(BuildRow(label, () =>
                    {
                        Log("info", "Open external " + external);
                        _ = Windows.System.Launcher.LaunchUriAsync(new Uri(external));
                    }));
                    continue;
                }

                // Everything else (infoHash/streams that can't be handled) is skipped.
            }

            if (_rows.Count == 0)
            {
                _rows.Add(BuildRow("Sin streams disponibles (los torrent requieren un streaming server)"));
            }

            _rowIndex = 0;
            RenderRows();
            Log("info", "Streams: " + _rows.Count);
        }

        private static string FormatStream(StremioStream stream)
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(stream.Name))
            {
                parts.Add(stream.Name);
            }

            if (!string.IsNullOrEmpty(stream.Description))
            {
                parts.Add(stream.Description.Replace('\n', ' ').Trim());
            }

            if (!string.IsNullOrEmpty(stream.FileName))
            {
                parts.Add(stream.FileName);
            }

            return string.Join("  |  ", parts);
        }

        private void RenderMeta()
        {
            var meta = _meta;
            Title.Text = meta.Name ?? meta.Id;
            ReleaseInfo.Text = meta.ReleaseInfo ?? string.Empty;
            ReleaseInfo.Visibility = string.IsNullOrEmpty(meta.ReleaseInfo) ? Visibility.Collapsed : Visibility.Visible;

            var rating = new List<string>();
            if (meta.ImdbRating.HasValue)
            {
                rating.Add("★ " + meta.ImdbRating.Value.ToString("0.#"));
            }

            if (meta.Runtime.HasValue)
            {
                rating.Add(FormatRuntime(meta.Runtime.Value));
            }

            Rating.Text = string.Join("   ", rating);
            Rating.Visibility = rating.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            Description.Text = meta.Description ?? string.Empty;
            Description.Visibility = string.IsNullOrEmpty(meta.Description) ? Visibility.Collapsed : Visibility.Visible;

            Genres.Text = string.Join(", ", meta.Genres);
            Genres.Visibility = meta.Genres.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            Cast.Text = string.Join(", ", meta.Cast);
            Cast.Visibility = meta.Cast.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            if (!string.IsNullOrEmpty(meta.Poster))
            {
                try
                {
                    PosterImage.Source = new BitmapImage(new Uri(meta.Poster));
                    return;
                }
                catch (Exception)
                {
                    PosterImage.Source = null;
                }
            }

            PosterImage.Source = null;
        }

        // Cinemeta reports runtime in minutes (e.g. "142 min").
        private static string FormatRuntime(long minutes)
        {
            if (minutes <= 0)
            {
                return string.Empty;
            }

            var hours = minutes / 60;
            var rest = minutes % 60;
            return (hours > 0 ? hours + "h " : string.Empty) + rest + "m";
        }

        private void BuildEpisodes(StremioMeta meta)
        {
            _rows.Clear();
            foreach (var video in meta.Videos)
            {
                var episodeId = video.Id;
                if (string.IsNullOrEmpty(episodeId))
                {
                    continue;
                }

                var text = video.Name + (string.IsNullOrEmpty(video.Overview)
                    ? string.Empty
                    : "  —  " + video.Overview.Replace('\n', ' ').Trim());
                _rows.Add(BuildRow(text, () =>
                {
                    Log("info", "Open episode " + episodeId);
                    Frame.Navigate(typeof(DetailPage), new Args { Type = "series", Id = episodeId, Profile = _profile });
                }));
            }

            if (_rows.Count == 0)
            {
                _rows.Add(BuildRow("No episodes listed"));
            }

            _rowIndex = 0;
            RenderRows();
        }

        private ListRow BuildRow(string text, Action activate = null)
        {
            // NO usar TextTrimming: en UWP, un TextBlock con TextTrimming dentro de un
            // ScrollViewer colapsa su ancho deseado a 0 (las filas de streams desaparecen).
            // El ancho viene de la columna del Grid, así que el texto simplemente se corta.
            var block = new TextBlock
            {
                Text = text,
                FontSize = 20,
                Foreground = new SolidColorBrush(Colors.White),
                Margin = new Thickness(0, 8, 0, 8),
                Padding = new Thickness(8, 4, 8, 4),
                // Wrap contra el ancho real de la columna (sin trimming: ver BuildRow).
                TextWrapping = TextWrapping.Wrap,
            };
            ListItems.Children.Add(block);
            return new ListRow { Block = block, Activate = activate };
        }

        private void RenderRows()
        {
            try
            {
                for (var i = 0; i < _rows.Count; i++)
                {
                    var selected = i == _rowIndex;
                    _rows[i].Block.FontWeight = selected ? FontWeights.Bold : FontWeights.Normal;
                    _rows[i].Block.Foreground = selected
                        ? new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xD5, 0x4F))
                        : new SolidColorBrush(Colors.White);
                }
            }
            catch (Exception rex)
            {
                Log("error", "RenderRows pintado falló: " + rex.GetType().Name + " " + rex.Message);
                return;
            }

            Log("info", "RenderRows: " + _rows.Count + " filas, selección " + _rowIndex);

            // Siempre por el dispatcher: llamar ChangeView en medio de un layout pass
            // (RenderRows corre durante el layout al cargar la página) lanza excepción en
            // UWP y la app se cae. Deferred además garantiza que las filas ya estén medidas.
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                try
                {
                    ScrollSelectionIntoView();
                }
                catch (Exception ex)
                {
                    Log("warn", "Scroll del listado falló (ignorado): " + ex.Message);
                }
            });
        }

        /// <summary>Scrolls the highlighted row into view (centered when it needs it).</summary>
        private void ScrollSelectionIntoView()
        {
            if (_rows.Count == 0 || ListScroll == null)
            {
                return;
            }

            if (ListScroll.ViewportHeight <= 0 || ListScroll.ScrollableHeight < 0)
            {
                return;
            }

            // Accumulate the real (measured) height of each row above the selection so the
            // auto-scroll lands on the right row even when heights vary (titles, wrap, etc.).
            var top = 0.0;
            var rowH = 44.0;
            for (var i = 0; i < _rowIndex && i < _rows.Count; i++)
            {
                var h = _rows[i].Block.ActualHeight;
                top += h > 0 ? h : rowH;
            }
            if (_rowIndex < _rows.Count)
            {
                rowH = _rows[_rowIndex].Block.ActualHeight > 0 ? _rows[_rowIndex].Block.ActualHeight : rowH;
            }

            var min = ListScroll.VerticalOffset;
            var max = min + ListScroll.ViewportHeight;
            if (top < min || top + rowH > max)
            {
                // Scroll the selected row into the middle band of the viewport.
                var target = top - (max - min - rowH) * 0.5;
                try
                {
                    ListScroll.ChangeView(null, Math.Max(0, target), null);
                    Log("info", "Scroll listado -> " + target.ToString("0"));
                }
                catch (Exception svex)
                {
                    Log("warn", "ChangeView rechazado: " + svex.Message);
                }
            }
        }

        private void PlayNow(string type, string id, StremioStream stream)
        {
            // Navigate immediately — subtitle collection happens in the PlayerPage
            // (previously it blocked the UI here with multiple HTTP round-trips).
            var selection = new PlaybackSelection
            {
                Stream = stream,
                Subtitles = stream.Subtitles,
                PreferredSubLang = _profile?.SubtitlesLanguage ?? string.Empty,
                PreferredAudioLang = _profile?.DefaultAudioLanguage ?? string.Empty,
            };

            Log("info", "Play " + stream.Name + " " + (stream.Description ?? string.Empty));
            Frame.Navigate(typeof(PlayerPage), new PlayerPage.Args { Selection = selection });
        }

        // ---- Settings overlay (Y) ------------------------------------------------------------------

        private void ToggleSettings()
        {
            if (SettingsPanelGrid.Visibility == Visibility.Visible)
            {
                SettingsPanelGrid.Visibility = Visibility.Collapsed;
                Log("info", "Settings closed");
            }
            else
            {
                _settings.Open();
                SettingsPanelGrid.Visibility = Visibility.Visible;
                Log("info", "Settings opened");
            }
        }

        private void HandleSettingsButton(PadButton button)
        {
            switch (button)
            {
                case PadButton.Up:
                    _settings.Move(false);
                    break;
                case PadButton.Down:
                    _settings.Move(true);
                    break;
                case PadButton.LeftShoulder:
                    _settings.Adjust(-1);
                    break;
                case PadButton.RightShoulder:
                    _settings.Adjust(1);
                    break;
                case PadButton.A:
                    _settings.ToggleOrStep();
                    break;
                case PadButton.Y:
                    SettingsPanelGrid.Visibility = Visibility.Collapsed;
                    Log("info", "Settings closed");
                    break;
            }
        }

        // ---- Gamepad ---------------------------------------------------------------------------

        private void OnPadButton(PadButton button)
        {
            var nowMs = Environment.TickCount;
            if (_lastPadBtn == button && unchecked(nowMs - _lastPadBtnMs) < 200)
            {
                return;
            }

            _lastPadBtn = button;
            _lastPadBtnMs = nowMs;

            if (SettingsPanelGrid.Visibility == Visibility.Visible)
            {
                HandleSettingsButton(button);
                return;
            }

            if (button == PadButton.Y)
            {
                ToggleSettings();
                return;
            }

            if (button == PadButton.Up)
            {
                if (_rows.Count > 0)
                {
                    _rowIndex = (_rowIndex + _rows.Count - 1) % _rows.Count;
                    RenderRows();
                }

                return;
            }

            if (button == PadButton.Down)
            {
                if (_rows.Count > 0)
                {
                    _rowIndex = (_rowIndex + 1) % _rows.Count;
                    RenderRows();
                }

                return;
            }

            if (button == PadButton.A || button == PadButton.Menu)
            {
                if (_rows.Count > 0)
                {
                    _rows[_rowIndex].Activate?.Invoke();
                }
            }
        }

        // ---- Back / accelerator keys ---------------------------------------------------------------

        private void OnBackRequested(object sender, BackRequestedEventArgs e)
        {
            e.Handled = HandleBack();
        }

        private bool HandleBack()
        {
            // B while the settings API-key editor is open cancels the edit (do not close the
            // panel) — the controller consumes the key and we stop here.
            if (_settings != null && _settings.HandleBackKey())
            {
                return true;
            }

            if (unchecked(Environment.TickCount - _lastBackTick) < 500)
            {
                return true;
            }

            _lastBackTick = Environment.TickCount;

            if (SettingsPanelGrid.Visibility == Visibility.Visible)
            {
                SettingsPanelGrid.Visibility = Visibility.Collapsed;
                Log("info", "Settings closed");
                return true;
            }

            // B goes back (episode list → series, series → Home).
            if (Frame != null && Frame.CanGoBack)
            {
                Frame.GoBack();
                return true;
            }

            return false;
        }

        private void Log(string level, string text)
        {
            FileLog.Write(level, text);
        }

        // Keyboard shortcuts for testing on a PC. Controller input comes from GamepadInput.
        private void OnAcceleratorKeyActivated(CoreDispatcher sender, AcceleratorKeyEventArgs args)
        {
            if (args.EventType != CoreAcceleratorKeyEventType.KeyDown)
            {
                return;
            }

            if (args.KeyStatus.WasKeyDown)
            {
                return; // auto-repeat noise
            }

            var vk = (int)args.VirtualKey;

            // While a text field has focus, only pad A (0xC3, commit) and B (0xC4, cancel)
            // are intercepted; everything else goes to the focused TextBox.
            if (FocusManager.GetFocusedElement() is TextBox)
            {
                if (vk == 0xC3) { OnPadButton(PadButton.A); args.Handled = true; return; }
                if (vk == 0xC4) { HandleBack(); args.Handled = true; return; }
                return;
            }

            if (vk >= 0xC0 && vk <= 0xDF)
            {
                switch (args.VirtualKey)
                {
                    case (VirtualKey)0xC3: OnPadButton(PadButton.A); break;
                    case (VirtualKey)0xC4: HandleBack(); break;
                    case (VirtualKey)0xC5: OnPadButton(PadButton.X); break;
                    case (VirtualKey)0xC6: OnPadButton(PadButton.Y); break;
                    case (VirtualKey)0xCB: OnPadButton(PadButton.Up); break;
                    case (VirtualKey)0xCC: OnPadButton(PadButton.Down); break;
                    case (VirtualKey)0xCD: OnPadButton(PadButton.Left); break;
                    case (VirtualKey)0xCE: OnPadButton(PadButton.Right); break;
                    case (VirtualKey)0xC8: ScrollList(1); break;
                    case (VirtualKey)0xD7: ScrollList(-1); break;
                    case (VirtualKey)0xD8: ScrollList(1); break;
                    case (VirtualKey)0xCF: OnPadButton(PadButton.Menu); break;
                    case (VirtualKey)0xD0: OnPadButton(PadButton.Share); break;
                    default: break;
                }

                args.Handled = true; // never let a gamepad VK reach the input system
                return;
            }

            switch (args.VirtualKey)
            {
                case VirtualKey.F1:
                    OnPadButton(PadButton.View);
                    args.Handled = true;
                    return;
                case VirtualKey.F2:
                    OnPadButton(PadButton.Y);
                    args.Handled = true;
                    return;
                case VirtualKey.F3:
                    OnPadButton(PadButton.X);
                    args.Handled = true;
                    return;
            }
        }
    }
}
