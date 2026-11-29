using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Denon.Plugin.Chromecast.Cast;
using Denon.App.PluginSdk.Wpf;

namespace Denon.Plugin.Chromecast;

/// <summary>
/// Plugin dashboard, built in code (no XAML) to keep the external plugin to one small DLL.
/// Colors follow the built-in Smart TV plugin.
/// </summary>
internal sealed class ChromecastDashboardView : UserControl
{
    // Read at each use, never cached: on a theme switch the host points existing elements to the new brushes.
    private static Brush CardBrush => HostTheme.Brush("CardElevated");
    private static Brush InsetBrush => HostTheme.Brush("Ink05");
    private static Brush BorderLineBrush => HostTheme.Brush("Ink12");
    private static Brush TextBrush => HostTheme.Brush("TextStrong");
    private static Brush TitleBrush => HostTheme.Brush("TextPrimary");
    private static Brush MutedBrush => HostTheme.Brush("TextMuted");
    private static Brush DimBrush => HostTheme.Brush("TextFaint");
    // The app name and the "Speaker group" label: receiver-display amber, a look in every state.
    private static Brush AccentBrush => HostTheme.Brush("AccentAmber");
    private static Brush WarnBrush => HostTheme.Brush(HostBrushes.Warning);
    private static Brush OkBrush => HostTheme.Brush(HostBrushes.SuccessBright);
    private static Brush ErrorBrush => HostTheme.Brush(HostBrushes.DangerBright);

    private static readonly string[] InputCodes = ["", "TV", "BD", "GAME", "MPLAY", "SAT/CBL", "AUX1", "NET"];
    private static readonly string[] SoundModeCodes = ["", "AUTO", "MOVIE", "MUSIC", "STEREO", "DIRECT", "PURE DIRECT", "MCH STEREO"];

    private readonly ChromecastPlugin _plugin;
    private readonly StackPanel _deviceList = new();
    private readonly TextBlock _status = new() { Foreground = MutedBrush, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<string, DeviceCard> _cards = new(StringComparer.OrdinalIgnoreCase);

    public ChromecastDashboardView(ChromecastPlugin plugin)
    {
        _plugin = plugin;
        Content = HostSkin.Follow(BuildLayout());
        Loaded += (_, _) =>
        {
            _plugin.DevicesChanged += OnDevicesChanged;
            _plugin.DeviceStateChanged += OnDeviceStateChanged;
            RebuildDevices();
        };
        Unloaded += (_, _) =>
        {
            _plugin.DevicesChanged -= OnDevicesChanged;
            _plugin.DeviceStateChanged -= OnDeviceStateChanged;
        };
    }

    private UIElement BuildLayout()
    {
        var root = new StackPanel { Margin = new Thickness(4) };

        var header = new DockPanel { LastChildFill = true };
        var title = new StackPanel();
        title.Children.Add(new TextBlock { Text = "Google Cast devices", FontWeight = FontWeights.SemiBold, Foreground = TitleBrush }.Token(TextElement.FontSizeProperty, "FontSize11"));
        title.Children.Add(new TextBlock
        {
            Text = "Devices and speaker groups are found by mDNS. Each one can drive the Denon when an app starts or stops.",
            Foreground = DimBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(title);
        root.Children.Add(header);

        var toolbar = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        var discover = MakeButton("Discover now", primary: true);
        discover.Click += async (_, _) => await RunAsync("Discovering…", async () =>
        {
            var added = await _plugin.DiscoverNowAsync();
            return $"Discovery finished. {added} new device(s).";
        });
        toolbar.Children.Add(discover);

        var hostBox = MakeTextBox(140, "192.168.1.x");
        toolbar.Children.Add(hostBox);
        var add = MakeButton("Add by IP");
        add.Click += async (_, _) => await RunAsync("Adding…", async () =>
        {
            var config = await _plugin.AddManualDeviceAsync(hostBox.Text, null);
            hostBox.Text = string.Empty;
            return $"Added {config.Host}.";
        });
        toolbar.Children.Add(add);

        var automations = new CheckBox
        {
            Content = "Automations enabled",
            IsChecked = _plugin.AutomationsEnabled,
            Foreground = TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        automations.Click += async (_, _) => await RunAsync("Saving…", async () =>
        {
            await _plugin.SetAutomationsEnabledAsync(automations.IsChecked == true);
            return automations.IsChecked == true ? "Automations enabled." : "Automations disabled.";
        });
        toolbar.Children.Add(automations);
        root.Children.Add(toolbar);
        root.Children.Add(_status);

        _deviceList.Margin = new Thickness(0, 10, 0, 0);
        root.Children.Add(_deviceList);
        return new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private void OnDevicesChanged() => Dispatcher.BeginInvoke(RebuildDevices);

    private void OnDeviceStateChanged(string deviceId, CastDeviceState state) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_cards.TryGetValue(deviceId, out var card))
            {
                card.Apply(state);
            }
        });

    private void RebuildDevices()
    {
        _deviceList.Children.Clear();
        _cards.Clear();
        var views = _plugin.GetDeviceViews();
        if (views.Count == 0)
        {
            _deviceList.Children.Add(new TextBlock
            {
                Text = "No devices yet. Press \"Discover now\", or add a device by IP.",
                Foreground = MutedBrush,
            });
            return;
        }

        var scenes = _plugin.GetReceiverScenes().Select(s => s.Name).Prepend("").ToArray();
        // Speaker groups after the devices: a group plays on speakers that have their own cards.
        foreach (var (config, state) in views.OrderBy(v => v.Config.IsGroup))
        {
            var card = new DeviceCard(this, config, scenes);
            card.Apply(state);
            _cards[config.Id] = card;
            _deviceList.Children.Add(HostSkin.Follow(card.Root));
        }
    }

    private async Task RunAsync(string busyText, Func<Task<string>> work)
    {
        _status.Foreground = MutedBrush;
        _status.Text = busyText;
        try
        {
            _status.Text = await work();
        }
        catch (Exception ex)
        {
            _status.Foreground = ErrorBrush;
            _status.Text = ex.Message;
        }
    }

    /// <summary>A button in the app's own style: <c>PrimaryButton</c> or <c>SecondaryButton</c> from the host theme.</summary>
    private static Button MakeButton(string text, bool primary = false) => new()
    {
        Content = text,
        Margin = new Thickness(0, 0, 6, 6),
        Style = HostTheme.Style(primary ? "PrimaryButton" : "SecondaryButton"),
        Cursor = System.Windows.Input.Cursors.Hand,
    };

    private static TextBox MakeTextBox(double width, string tooltip) => new TextBox
    {
        Width = width,
        Margin = new Thickness(0, 0, 6, 6),
        Padding = new Thickness(8, 6, 8, 6), // same height as the app's drop-down boxes next to it
        HorizontalAlignment = HorizontalAlignment.Left,
        ToolTip = tooltip,
        VerticalContentAlignment = VerticalAlignment.Center,
    }.Token(TextElement.FontSizeProperty, "FontSize06");

    private static ComboBox MakeCombo(IEnumerable<string> items, string value)
    {
        var combo = new ComboBox
        {
            IsEditable = true,
            Width = 140,
            Margin = new Thickness(0, 0, 6, 6),
            ToolTip = "Empty = no change. You can also type a code.",
        };
        foreach (var item in items)
        {
            combo.Items.Add(item);
        }

        combo.Text = value;
        return combo;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private sealed class DeviceCard
    {
        private readonly ChromecastDashboardView _owner;
        private readonly CastDeviceConfig _config;
        private readonly Ellipse _dot = new() { Width = 9, Height = 9, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _connection = new() { Foreground = DimBrush };
        private readonly TextBlock _app = new() { Foreground = AccentBrush, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBlock _title = new TextBlock { Foreground = TextBrush, TextTrimming = TextTrimming.CharacterEllipsis }.Token(TextElement.FontSizeProperty, "FontSize10");
        private readonly TextBlock _subtitle = new() { Foreground = MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _volume = new() { Foreground = DimBrush, Margin = new Thickness(0, 4, 0, 0) };
        private readonly Image _art = new() { Width = 96, Height = 96, Stretch = Stretch.UniformToFill };
        private readonly Button _playPause;
        private string? _artUrl;

        public DeviceCard(ChromecastDashboardView owner, CastDeviceConfig config, string[] scenes)
        {
            _owner = owner;
            _config = config;

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var artFrame = new Border
            {
                Width = 96,
                Height = 96,
                Background = InsetBrush,
                ClipToBounds = true,
                Margin = new Thickness(0, 0, 14, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new Grid
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "No artwork",
                            Foreground = DimBrush,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        }.Token(TextElement.FontSizeProperty, "FontSize03"),
                        _art,
                    },
                },
            }.Token(Border.CornerRadiusProperty, "Radius03");
            grid.Children.Add(artFrame);

            var info = new StackPanel();
            Grid.SetColumn(info, 1);
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
            nameRow.Children.Add(_dot);
            nameRow.Children.Add(new TextBlock { Text = config.Name, FontWeight = FontWeights.SemiBold, Foreground = TitleBrush }.Token(TextElement.FontSizeProperty, "FontSize10"));
            if (config.IsGroup)
            {
                nameRow.Children.Add(new Border
                {
                    Background = InsetBrush,
                    Padding = new Thickness(6, 1, 6, 1),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = "Speaker group", Foreground = AccentBrush }.Token(TextElement.FontSizeProperty, "FontSize03"),
                }.Token(Border.CornerRadiusProperty, "Radius03"));
            }

            info.Children.Add(nameRow);
            info.Children.Add(new TextBlock
            {
                Text = config.IsGroup
                    ? $"Plays on all its speakers · runs on {config.Host}:{config.Port} · {config.Source}"
                    : $"{config.Host}:{config.Port}" + (string.IsNullOrEmpty(config.Model) ? "" : $" · {config.Model}") + $" · {config.Source}",
                Foreground = DimBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            info.Children.Add(_connection);
            info.Children.Add(_app);
            info.Children.Add(_title);
            info.Children.Add(_subtitle);
            info.Children.Add(_volume);

            var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            _playPause = AddCommand(buttons, "Play / Pause", c => c.TogglePlayAsync());
            AddCommand(buttons, "Stop", c => c.StopMediaAsync());
            AddCommand(buttons, "Vol −", c => c.SetVolumeAsync(c.State.VolumeLevel - 0.05));
            AddCommand(buttons, "Vol +", c => c.SetVolumeAsync(c.State.VolumeLevel + 0.05));
            AddCommand(buttons, "Mute", c => c.SetMutedAsync(!c.State.IsMuted));
            AddCommand(buttons, "Quit app", c => c.QuitAppAsync());
            info.Children.Add(buttons);
            info.Children.Add(BuildAutomation(scenes));
            grid.Children.Add(info);

            Root = new Border
            {
                Background = CardBrush,
                BorderBrush = BorderLineBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14),
                Margin = new Thickness(0, 0, 0, 10),
                Child = grid,
            }.Token(Border.CornerRadiusProperty, "Radius04");
        }

        public Border Root { get; }

        public void Apply(CastDeviceState state)
        {
            _dot.Fill = state.Connection switch
            {
                CastConnectionState.Connected => OkBrush,
                CastConnectionState.Connecting => WarnBrush,
                _ => _config.Enabled ? ErrorBrush : DimBrush,
            };
            _connection.Text = !_config.Enabled
                ? "Disabled"
                : state.Connection switch
                {
                    CastConnectionState.Connected => "Connected",
                    CastConnectionState.Connecting => "Connecting…",
                    _ => "Not reachable" + (string.IsNullOrEmpty(state.Error) ? "" : $": {state.Error}"),
                };

            _app.Text = state.HasActiveApp
                ? $"{state.AppName}" + (string.IsNullOrEmpty(state.PlayerState) ? "" : $" · {state.PlayerState.ToLowerInvariant()}")
                : state.Connection == CastConnectionState.Connected ? "Idle" + (state.IsIdleScreen ? $" ({state.AppName})" : "") : "";
            _title.Text = state.Title ?? (state.HasActiveApp ? state.StatusText ?? "" : "");
            _subtitle.Text = state.Subtitle ?? "";
            _volume.Text = state.Connection == CastConnectionState.Connected
                ? $"Volume {Math.Round(state.VolumeLevel * 100)}" + (state.IsMuted ? " (muted)" : "")
                : "";
            _playPause.Content = state.IsPlaying ? "Pause" : "Play";

            if (state.ImageUrl != _artUrl)
            {
                _artUrl = state.ImageUrl;
                _art.Source = LoadImage(_artUrl);
            }
        }

        private Button AddCommand(Panel panel, string text, Func<CastDeviceClient, Task> command)
        {
            var button = MakeButton(text);
            button.Click += async (_, _) => await _owner.RunAsync($"{text}…", async () =>
            {
                await _owner._plugin.RunDeviceCommandAsync(_config.Id, command);
                return $"{text}: sent to {_config.Name}.";
            });
            panel.Children.Add(button);
            return button;
        }

        private Expander BuildAutomation(string[] scenes)
        {
            var a = _config.Automation;
            var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };

            var enabled = MakeCheck("Device enabled", _config.Enabled);
            var powerOn = MakeCheck("Power on the Denon when an app starts", a.PowerOnReceiver);
            var pause = MakeCheck("Pause this device when the Denon powers off", a.PauseWhenReceiverPowersOff);
            panel.Children.Add(enabled);
            panel.Children.Add(powerOn);
            panel.Children.Add(pause);

            var fields = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            var input = MakeCombo(InputCodes, a.ReceiverInput);
            var sound = MakeCombo(SoundModeCodes, a.SoundMode);
            var scene = MakeCombo(scenes, a.SceneOnStart);
            var idle = MakeTextBox(50, "Minutes. 0 = never.");
            idle.Text = a.PowerOffAfterIdleMinutes.ToString();
            var ignored = MakeTextBox(180, "App names, comma separated");
            ignored.Text = string.Join(", ", a.IgnoredApps);
            fields.Children.Add(Labeled("Denon input", input));
            fields.Children.Add(Labeled("Sound mode", sound));
            fields.Children.Add(Labeled("Smart Scene", scene));
            fields.Children.Add(Labeled("Idle power-off (min)", idle));
            fields.Children.Add(Labeled("Ignore apps", ignored));
            panel.Children.Add(fields);

            var actions = new WrapPanel();
            var save = MakeButton("Save", primary: true);
            save.Click += async (_, _) => await _owner.RunAsync("Saving…", async () =>
            {
                if (!int.TryParse(idle.Text.Trim(), out var minutes) || minutes < 0 || minutes > 720)
                {
                    throw new ArgumentException("Idle power-off must be 0–720 minutes.");
                }

                var automation = new CastAutomationConfig
                {
                    PowerOnReceiver = powerOn.IsChecked == true,
                    PauseWhenReceiverPowersOff = pause.IsChecked == true,
                    ReceiverInput = input.Text.Trim().ToUpperInvariant(),
                    SoundMode = sound.Text.Trim().ToUpperInvariant(),
                    SceneOnStart = scene.Text.Trim(),
                    PowerOffAfterIdleMinutes = minutes,
                    IgnoredApps = ignored.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                };
                await _owner._plugin.SaveDeviceSettingsAsync(_config.Id, enabled.IsChecked == true, automation);
                return $"Saved settings for {_config.Name}.";
            });
            actions.Children.Add(save);
            var remove = MakeButton("Remove device");
            remove.Click += async (_, _) => await _owner.RunAsync("Removing…", async () =>
            {
                await _owner._plugin.RemoveDeviceAsync(_config.Id);
                return $"Removed {_config.Name}. Discovery can add it again.";
            });
            actions.Children.Add(remove);
            panel.Children.Add(actions);

            return new Expander
            {
                Style = HostTheme.Style("DarkExpanderStyle"),
                Header = new TextBlock { Text = "Denon automation", Foreground = MutedBrush },
                Content = panel,
                Margin = new Thickness(0, 4, 0, 0),
                IsExpanded = false,
            };
        }

        private static CheckBox MakeCheck(string text, bool value) => new()
        {
            Content = text,
            IsChecked = value,
            Foreground = TextBrush,
            Margin = new Thickness(0, 2, 0, 2),
        };

        private static StackPanel Labeled(string label, FrameworkElement control)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            panel.Children.Add(new TextBlock { Text = label, Foreground = DimBrush, Margin = new Thickness(0, 0, 0, 2) }.Token(TextElement.FontSizeProperty, "FontSize04"));
            panel.Children.Add(control);
            return panel;
        }

        private static ImageSource? LoadImage(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                return null;
            }

            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = uri;
                image.DecodePixelWidth = 192;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                return image;
            }
            catch
            {
                return null;
            }
        }
    }
}
