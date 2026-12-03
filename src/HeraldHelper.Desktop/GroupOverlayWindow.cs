using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using HeraldHelper.Domain.Enums;
using HeraldHelper.Domain.Models;
using FontFamily = System.Windows.Media.FontFamily;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;

namespace HeraldHelper.Desktop;

/// <summary>
/// Group frames — one row per group member: name+class, HP bar, End/Pow
/// thin bars. Data comes from the client's group_* adapter values; the
/// window stays hidden until a group actually populates.
/// </summary>
public sealed class GroupOverlayWindow : Window
{
    private const int MaxRows = 8;
    private const int MaxBuffIcons = 20;
    private const double IconSize = 16;
    private const double BarWidth = 168;
    private readonly StackPanel _panel;
    private readonly List<MemberRow> _rows = new(MaxRows);
    private readonly IconImageLoader _iconLoader = new();
    private bool _clickable;
    private HwndSource? _source;

    /// <summary>Row index clicked — only fires while member-click mode is on.</summary>
    public event Action<int>? MemberClicked;

    public GroupOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = MediaBrushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        Focusable = false;
        IsHitTestVisible = false;
        Width = 190;
        SizeToContent = SizeToContent.Height;

        _panel = new StackPanel();
        for (var i = 0; i < MaxRows; i++)
        {
            var row = new MemberRow(_iconLoader);
            row.Root.Visibility = Visibility.Collapsed;
            row.Root.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                MemberClicked?.Invoke(row.Slot);
            };
            _rows.Add(row);
            _panel.Children.Add(row.Root);
        }

        Content = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(MediaColor.FromArgb(180, 20, 24, 31)),
            BorderBrush = new SolidColorBrush(Colors.Black),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
            Child = _panel
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = OverlayTextWindowInterop.GetWindowLongPtr(hwnd).ToInt64();
        exStyle |= OverlayTextWindowInterop.WsExLayered | OverlayTextWindowInterop.WsExTransparent | OverlayTextWindowInterop.WsExNoActivate | OverlayTextWindowInterop.WsExToolWindow;
        OverlayTextWindowInterop.SetWindowLongPtr(hwnd, new IntPtr(exStyle));
        _source = (HwndSource?)PresentationSource.FromVisual(this);
        _source?.AddHook(WndProc);
    }

    /// <summary>
    /// Click-to-heal mode: clears WS_EX_TRANSPARENT so the window gets real
    /// hit tests, then gates them to the member rows via WM_NCHITTEST.
    /// WS_EX_NOACTIVATE stays set — clicking a row never steals focus from
    /// the game, so injected keys go straight to it.
    /// </summary>
    public void SetMemberClickable(bool enabled)
    {
        if (enabled == _clickable)
        {
            return;
        }
        _clickable = enabled;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        var exStyle = OverlayTextWindowInterop.GetWindowLongPtr(hwnd).ToInt64();
        if (enabled)
        {
            exStyle &= ~OverlayTextWindowInterop.WsExTransparent;
        }
        else
        {
            exStyle |= OverlayTextWindowInterop.WsExTransparent;
        }
        OverlayTextWindowInterop.SetWindowLongPtr(hwnd, new IntPtr(exStyle));
        IsHitTestVisible = enabled;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmNcHitTest = 0x0084;
        const int HtClient = 1;
        const int HtTransparent = -1;

        if (msg == WmNcHitTest)
        {
            // Clicks always pass through outside the member rows.
            var passThrough = new IntPtr(HtTransparent);
            if (!_clickable)
            {
                handled = true;
                return passThrough;
            }
            var screenX = (short)(lParam.ToInt32() & 0xFFFF);
            var screenY = (short)(lParam.ToInt32() >> 16);
            try
            {
                var client = PointFromScreen(new System.Windows.Point(screenX, screenY));
                var origin = _panel.TranslatePoint(new System.Windows.Point(0, 0), this);
                var rows = new Rect(origin, _panel.RenderSize);
                handled = true;
                return rows.Contains(client) ? new IntPtr(HtClient) : passThrough;
            }
            catch (InvalidOperationException)
            {
                // Source not ready — treat as pass-through.
                handled = true;
                return passThrough;
            }
        }
        return IntPtr.Zero;
    }

    public void Update(
        IReadOnlyList<GroupMemberState>? members,
        double x,
        double y,
        int fontSize,
        string fontFamily,
        MediaColor outlineColor,
        ShardType shard = ShardType.Default)
    {
        if (members is null || members.Count == 0)
        {
            if (IsVisible)
            {
                Hide();
            }
            return;
        }

        Left = Math.Clamp(x,
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width - 20);
        Top = Math.Clamp(y,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40);

        var family = new FontFamily(fontFamily);
        var shown = Math.Min(members.Count, MaxRows);
        for (var i = 0; i < shown; i++)
        {
            _rows[i].Update(members[i], fontSize, family, shard);
            _rows[i].Root.Visibility = Visibility.Visible;
        }
        for (var i = shown; i < MaxRows; i++)
        {
            _rows[i].Root.Visibility = Visibility.Collapsed;
        }

        if (!IsVisible)
        {
            Show();
        }
    }

    private sealed class MemberRow
    {
        public readonly Border Root;
        /// <summary>The adapter slot (group member index) this row renders —
        /// drives the select key when the row is clicked.</summary>
        public int Slot;
        private readonly TextBlock _nameText;
        private readonly TextBlock _zoneText;
        private readonly Border _hpFill;
        private readonly TextBlock _hpText;
        private readonly Border _endFill;
        private readonly Border _powFill;
        private readonly WrapPanel _icons;
        private readonly IconImageLoader _iconLoader;
        private string _iconSignature = string.Empty;
        private ShardType _lastIconShard = ShardType.Default;

        public MemberRow(IconImageLoader iconLoader)
        {
            _iconLoader = iconLoader;
            _nameText = MakeText(13, FontWeights.SemiBold, Colors.White);
            _zoneText = MakeText(10, FontWeights.Normal, MediaColor.FromRgb(0x9D, 0xA1, 0xA6));
            _zoneText.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            _zoneText.TextTrimming = TextTrimming.CharacterEllipsis;
            _zoneText.MaxWidth = 90;

            var nameGrid = new Grid();
            nameGrid.Children.Add(_nameText);
            nameGrid.Children.Add(_zoneText);

            var hpGrid = new Grid { Margin = new Thickness(0, 1, 0, 0) };
            var hpContainer = new Border
            {
                Height = 10,
                Background = new SolidColorBrush(MediaColor.FromArgb(140, 0, 0, 0)),
                CornerRadius = new CornerRadius(2),
                ClipToBounds = true
            };
            _hpFill = new Border
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Width = 0,
                CornerRadius = new CornerRadius(2)
            };
            hpContainer.Child = _hpFill;
            _hpText = MakeText(9, FontWeights.Bold, Colors.White);
            _hpText.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            _hpText.VerticalAlignment = VerticalAlignment.Center;
            _hpText.Margin = new Thickness(0, 0, 3, 0);
            _hpText.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 1,
                ShadowDepth = 0,
                Opacity = 1
            };
            hpGrid.Children.Add(hpContainer);
            hpGrid.Children.Add(_hpText);

            var vitalsGrid = new Grid { Margin = new Thickness(0, 1, 0, 0) };
            vitalsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            vitalsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var endContainer = new Border
            {
                Height = 4,
                Margin = new Thickness(0, 0, 1, 0),
                Background = new SolidColorBrush(MediaColor.FromArgb(140, 0, 0, 0)),
                CornerRadius = new CornerRadius(1),
                ClipToBounds = true
            };
            _endFill = new Border
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Width = 0,
                CornerRadius = new CornerRadius(1),
                Background = new SolidColorBrush(MediaColor.FromRgb(0xE7, 0xC2, 0x4A))
            };
            endContainer.Child = _endFill;
            var powContainer = new Border
            {
                Height = 4,
                Margin = new Thickness(1, 0, 0, 0),
                Background = new SolidColorBrush(MediaColor.FromArgb(140, 0, 0, 0)),
                CornerRadius = new CornerRadius(1),
                ClipToBounds = true
            };
            _powFill = new Border
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Width = 0,
                CornerRadius = new CornerRadius(1),
                Background = new SolidColorBrush(MediaColor.FromRgb(0x4A, 0x9F, 0xE7))
            };
            powContainer.Child = _powFill;
            vitalsGrid.Children.Add(endContainer);
            vitalsGrid.Children.Add(powContainer);
            Grid.SetColumn(powContainer, 1);

            _icons = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };

            var stack = new StackPanel();
            stack.Children.Add(nameGrid);
            stack.Children.Add(hpGrid);
            stack.Children.Add(vitalsGrid);
            stack.Children.Add(_icons);

            Root = new Border
            {
                Padding = new Thickness(0, 2, 0, 2),
                Background = MediaBrushes.Transparent,
                Child = stack
            };
        }

        public void Update(GroupMemberState member, int fontSize, FontFamily family, ShardType shard)
        {
            Slot = member.Index;
            _nameText.FontSize = fontSize;
            _nameText.FontFamily = family;
            var nameLine = string.IsNullOrWhiteSpace(member.Class)
                ? member.Name
                : $"{member.Name} ·{member.Class[..Math.Min(3, member.Class.Length)]}";
            if (member.ActiveCc is { } cc)
            {
                nameLine += CcTag(cc);
            }
            _nameText.Text = nameLine;
            _nameText.Foreground = new SolidColorBrush(
                member.ActiveCc is null ? Colors.White : MediaColor.FromRgb(0xE0, 0x8C, 0x64));

            _zoneText.Text = member.Zone ?? string.Empty;
            _zoneText.Visibility = string.IsNullOrWhiteSpace(member.Zone)
                ? Visibility.Collapsed
                : Visibility.Visible;

            var hp = member.HealthPercent;
            _hpFill.Width = hp is null ? 0 : BarWidth * Math.Clamp(hp.Value, 0, 100) / 100.0;
            _hpFill.Background = new SolidColorBrush(HpColor(hp));
            _hpText.Text = hp?.ToString() ?? "?";

            _endFill.Width = member.EndurancePercent is { } end
                ? (BarWidth / 2 - 1) * Math.Clamp(end, 0, 100) / 100.0
                : 0;
            _powFill.Width = member.PowerPercent is { } pow
                ? (BarWidth / 2 - 1) * Math.Clamp(pow, 0, 100) / 100.0
                : 0;

            UpdateIcons(member.BuffIcons, shard);
        }

        /// <summary>group_{i}icon{j} adapters carry the client's own buff icon
        /// ids (0/-1 = empty slot). Rebuilds only when the id set changes —
        /// IconImageLoader caches the composed sprites, but the WrapPanel
        /// children themselves are cheap enough to skip per-tick.</summary>
        private void UpdateIcons(IReadOnlyList<string> buffIcons, ShardType shard)
        {
            var ids = new List<int>(Math.Min(buffIcons.Count, MaxBuffIcons));
            foreach (var raw in buffIcons)
            {
                if (ids.Count >= MaxBuffIcons)
                {
                    break;
                }
                if (int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0)
                {
                    ids.Add(id);
                }
            }

            var signature = string.Join(',', ids);
            // Shard switches invalidate cached sprites — ids collide across
            // the Eden/Blackthorn icon tables.
            if (signature == _iconSignature && shard == _lastIconShard)
            {
                return;
            }
            _iconSignature = signature;
            _lastIconShard = shard;

            _icons.Children.Clear();
            foreach (var id in ids)
            {
                var sprite = ClientIconResolver.Find(id, shard);
                var image = _iconLoader.Load(sprite);
                if (image is null)
                {
                    continue;
                }
                var icon = new System.Windows.Controls.Image
                {
                    Source = image,
                    Width = IconSize,
                    Height = IconSize,
                    Margin = new Thickness(0, 0, 2, 2),
                    ToolTip = ClientIconSpellMap.NameForIcon(id, shard)
                };
                _icons.Children.Add(icon);
            }
            _icons.Visibility = _icons.Children.Count == 0
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private static MediaColor HpColor(int? percent) => percent switch
        {
            null => MediaColor.FromRgb(0x55, 0x5B, 0x66),
            < 35 => MediaColor.FromRgb(0xE0, 0x5D, 0x65),
            < 70 => MediaColor.FromRgb(0xE7, 0xA9, 0x3A),
            _ => MediaColor.FromRgb(0x45, 0xB9, 0x7C)
        };

        private static string CcTag(ControlEffectType effect) => effect switch
        {
            ControlEffectType.Stun => " ·S",
            ControlEffectType.Mezz => " ·M",
            ControlEffectType.Root => " ·R",
            ControlEffectType.Snare => " ·Sn",
            ControlEffectType.Nearsight => " ·NS",
            _ => string.Empty
        };

        private static TextBlock MakeText(double size, FontWeight weight, MediaColor color) => new()
        {
            FontSize = size,
            FontWeight = weight,
            Foreground = new SolidColorBrush(color),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
    }
}
