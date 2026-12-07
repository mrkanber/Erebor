/*
 * MiniWindow: a small always-on-top tile with the logo that can be parked anywhere on any screen.
 * Click opens / hides Erebor, drag moves it (position is remembered), right-click has lock and exit.
 * A small dot shows whether the vault is open.
 */
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace Erebor;

public sealed class MiniWindow : Window
{
    private const double Size = 40;
    private static readonly string PosFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Erebor", "kutucuk.json");

    private readonly Ellipse _dot;
    private readonly Border _tile;

    public event Action? ToggleRequested;
    public event Action? LockRequested;
    public event Action? ExitRequested;

    public MiniWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Width = Size + 16;
        Height = Size + 16;
        Title = "Erebor";
        ToolTip = "Erebor";

        var logo = new Image
        {
            Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "public", "logo.png"))),
            Width = Size, Height = Size,
        };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        _dot = new Ellipse
        {
            Width = 9, Height = 9, Fill = Locked, Stroke = new SolidColorBrush(Color.FromRgb(0x05, 0x04, 0x07)), StrokeThickness = 2,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 1, 1),
        };
        var grid = new Grid();
        grid.Children.Add(logo);
        grid.Children.Add(_dot);
        _tile = new Border
        {
            Width = Size, Height = Size, CornerRadius = new CornerRadius(9), Child = grid, Cursor = Cursors.Hand,
            Background = new SolidColorBrush(Color.FromRgb(0x05, 0x04, 0x07)),
            Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 1, Opacity = .45 },
            Opacity = .9,
        };
        _tile.MouseEnter += (_, _) => _tile.Opacity = 1;
        _tile.MouseLeave += (_, _) => _tile.Opacity = .9;
        Content = _tile;

        var menu = new ContextMenu();
        menu.Items.Add(Item("Erebor'u aç / gizle", () => ToggleRequested?.Invoke()));
        menu.Items.Add(Item("Kilitle", () => LockRequested?.Invoke()));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Çıkış", () => ExitRequested?.Invoke()));
        ContextMenu = menu;

        MouseLeftButtonDown += OnDown;
        Loaded += (_, _) => PlaceSaved();
    }

    private static readonly Brush Locked = new SolidColorBrush(Color.FromRgb(0x6b, 0x6e, 0x75));
    private static readonly Brush Open = new SolidColorBrush(Color.FromRgb(0xe9, 0xa6, 0x45));

    public void SetUnlocked(bool open)
    {
        _dot.Fill = open ? Open : Locked;
        ToolTip = open ? "Erebor (açık)" : "Erebor (kilitli)";
    }

    private static MenuItem Item(string header, Action a)
    {
        var m = new MenuItem { Header = header };
        m.Click += (_, _) => a();
        return m;
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        var (x, y) = (Left, Top);
        try { DragMove(); } catch (InvalidOperationException) { return; }
        if (Math.Abs(Left - x) < 3 && Math.Abs(Top - y) < 3) ToggleRequested?.Invoke();
        else SavePos();
    }

    // ------------------------------------------------------------------ position
    // The spot is remembered per monitor layout (office 2 screens, home 3, laptop alone), and the tile
    // is pulled back onto a screen whenever it would end up on none (monitor unplugged, layout changed).

    private Dictionary<string, double[]> _spots = new();

    private static string LayoutKey()
    {
        var parts = System.Windows.Forms.Screen.AllScreens
            .Select(s => $"{s.Bounds.X},{s.Bounds.Y},{s.Bounds.Width}x{s.Bounds.Height}")
            .OrderBy(x => x, StringComparer.Ordinal);
        return string.Join("|", parts);
    }

    private void LoadSpots()
    {
        try
        {
            if (!File.Exists(PosFile)) return;
            var root = JsonDocument.Parse(File.ReadAllText(PosFile)).RootElement;
            if (root.TryGetProperty("yerlesimler", out var all))
                _spots = JsonSerializer.Deserialize<Dictionary<string, double[]>>(all.GetRawText()) ?? new();
            else if (root.TryGetProperty("left", out var l) && root.TryGetProperty("top", out var t))
                _spots[LayoutKey()] = [l.GetDouble(), t.GetDouble()];   // first version: one spot, taken as this layout's
        }
        catch { _spots = new(); }
    }

    private void PlaceSaved()
    {
        LoadSpots();
        if (_spots.TryGetValue(LayoutKey(), out var p) && p.Length == 2) { Left = p[0]; Top = p[1]; }
        else MoveToCorner();
        EnsureOnScreen();
    }

    /// <summary>Bottom-right of the primary screen's work area.</summary>
    public void MoveToCorner()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 12;
        Top = area.Bottom - Height - 12;
    }

    /// <summary>If no monitor shows the tile, put it back in the corner.</summary>
    public void EnsureOnScreen()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (!GetWindowRect(hwnd, out var r)) return;
        // centre of the tile must be on some monitor
        var centre = new Point2 { X = (r.Left + r.Right) / 2, Y = (r.Top + r.Bottom) / 2 };
        if (MonitorFromPoint(centre, 0 /* MONITOR_DEFAULTTONULL */) == IntPtr.Zero) MoveToCorner();
    }

    private void SavePos()
    {
        try
        {
            _spots[LayoutKey()] = [Left, Top];
            Directory.CreateDirectory(Path.GetDirectoryName(PosFile)!);
            File.WriteAllText(PosFile, JsonSerializer.Serialize(new { yerlesimler = _spots }));
        }
        catch { /* not critical */ }
    }

    /// <summary>Monitors were added / removed / rearranged: go to this layout's spot, or stay visible.</summary>
    public void OnDisplaysChanged()
    {
        if (_spots.TryGetValue(LayoutKey(), out var p) && p.Length == 2) { Left = p[0]; Top = p[1]; }
        EnsureOnScreen();
    }

    private struct Rect32 { public int Left, Top, Right, Bottom; }
    private struct Point2 { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect32 rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point2 pt, uint flags);
}
