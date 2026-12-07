/*
 * MainWindow: WebView2 host. The page (public\) and every /api/* call are answered in-process through
 * WebResourceRequested: no listening port, no network. Secrets never sit in the page longer than needed:
 * copying happens here, the clipboard is kept out of clipboard history and cleared after a minute.
 * The vault locks when Windows locks (Win+L), the session ends or the PC goes to sleep.
 */
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Erebor;

public partial class MainWindow : Window
{
    private const string Host = "kasa.local";
    private static readonly TimeSpan ClipboardLife = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Erebor");
    private static readonly string SettingsFile = Path.Combine(DataDir, "ayar.json");
    // Erebor.exe <dosya.kdbx>: o dosyayı açar, kayıtlı ayarı değiştirmez
    private static readonly string? ArgPath = Environment.GetCommandLineArgs().Skip(1)
        .FirstOrDefault(a => a.EndsWith(".kdbx", StringComparison.OrdinalIgnoreCase));

    private readonly Vault _vault = new();
    private readonly DispatcherTimer _clipTimer = new() { Interval = ClipboardLife };
    private string? _clipValue;
    private string? _lastImportFile;

    private readonly MiniWindow? _mini;
    private System.Windows.Forms.NotifyIcon? _tray;
    private bool _exiting;

    public MainWindow(bool showMini)
    {
        InitializeComponent();
        Loaded += OnLoaded;
        if (showMini)
        {
            _mini = new MiniWindow();
            _mini.ToggleRequested += ToggleMain;
            _mini.LockRequested += () => { LockNow(); _mini.SetUnlocked(false); };
            _mini.ExitRequested += ExitApp;
            _mini.Show();
            CreateTray();
            SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        }
        Closing += (_, e) =>
        {
            // with the tile on screen the X only hides the window; "Çıkış" on the tile ends the app
            if (_mini != null && !_exiting) { e.Cancel = true; Hide(); }
        };
        SourceInitialized += (_, _) => SetCaption(0x050407, true);   // login screen colour until the page says otherwise
        Closed += (_, _) =>
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            ClearClipboard();
            _vault.Close();
            Application.Current.Shutdown();
        };
        _clipTimer.Tick += (_, _) => ClearClipboard();
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Dispatcher.Invoke(LockNow);
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            Dispatcher.Invoke(LockNow);
    }

    public void ShowMain()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        EnsureMainOnScreen();
        Activate();
        Topmost = true;   // bring in front of other windows once, then behave normally
        Topmost = false;
        Focus();
    }

    // ------------------------------------------------------------------ tray icon

    private void CreateTray()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Erebor'u aç", null, (_, _) => ShowMain());
        menu.Items.Add("Kutucuğu köşeye getir", null, (_, _) => { _mini!.Show(); _mini.MoveToCorner(); });
        var toggle = new System.Windows.Forms.ToolStripMenuItem("Kutucuğu gizle");
        toggle.Click += (_, _) =>
        {
            if (_mini!.IsVisible) _mini.Hide(); else { _mini.Show(); _mini.EnsureOnScreen(); }
            toggle.Text = _mini.IsVisible ? "Kutucuğu gizle" : "Kutucuğu göster";
        };
        menu.Items.Add(toggle);
        menu.Items.Add("Kilitle", null, (_, _) => LockNow());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Çıkış", null, (_, _) => ExitApp());
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "Erebor",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) ToggleMain(); };
    }

    private void OnDisplaysChanged(object? sender, EventArgs e)
    {
        // monitors settle a moment after plugging / unplugging
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(1500);
            _mini?.OnDisplaysChanged();
            if (IsVisible) EnsureMainOnScreen();
        });
    }

    private void EnsureMainOnScreen()
    {
        var vs = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (WindowState == WindowState.Normal && !vs.IntersectsWith(new Rect(Left, Top, Math.Max(Width, 100), 60)))
        {
            Left = SystemParameters.WorkArea.Left + 40;
            Top = SystemParameters.WorkArea.Top + 40;
        }
    }

    private void ToggleMain()
    {
        if (IsVisible && WindowState != WindowState.Minimized) Hide();
        else ShowMain();
    }

    private void ExitApp()
    {
        _exiting = true;
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        _mini?.Close();
        Close();
    }

    private void LockNow()
    {
        _vault.Close();
        _mini?.SetUnlocked(false);
        ClearClipboard();
        try { Web.CoreWebView2?.PostWebMessageAsString("locked"); } catch { /* page not ready */ }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(DataDir, "WebView2"));
            await Web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            Status.Text = "WebView2 başlatılamadı.\n" + ex.Message + "\n\nMicrosoft Edge WebView2 Runtime kurulu olmalı.";
            return;
        }

        var core = Web.CoreWebView2;
        core.AddWebResourceRequestedFilter($"https://{Host}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnRequest;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsSwipeNavigationEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreDevToolsEnabled = Debugger.IsAttached;
        core.Settings.IsReputationCheckingRequired = false;
        core.NewWindowRequested += (_, a) => a.Handled = true;
        core.NavigationStarting += (_, a) =>
        {
            if (!a.Uri.StartsWith($"https://{Host}/", StringComparison.OrdinalIgnoreCase)) a.Cancel = true;
        };
        core.NavigationCompleted += (_, _) => Status.Visibility = Visibility.Collapsed;
        core.WebMessageReceived += OnWebMessage;
        Web.Source = new Uri($"https://{Host}/index.html");
    }

    // ------------------------------------------------------------------ title bar

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    private const int DwmUseImmersiveDarkMode = 20, DwmCaptionColor = 35, DwmTextColor = 36;

    /// <summary>Page asks for "caption:#RRGGBB:dark|light" so the Windows title bar matches the screen.</summary>
    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? msg;
        try { msg = e.TryGetWebMessageAsString(); } catch { return; }
        var m = Regex.Match(msg ?? "", "^caption:#([0-9a-fA-F]{6}):(dark|light)$");
        if (m.Success) SetCaption(Convert.ToInt32(m.Groups[1].Value, 16), m.Groups[2].Value == "dark");
    }

    private void SetCaption(int rgb, bool dark)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var on = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref on, sizeof(int));
        // COLORREF is 0x00BBGGRR; caption colours need Windows 11 and are ignored on Windows 10
        var color = ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 0xFF);
        DwmSetWindowAttribute(hwnd, DwmCaptionColor, ref color, sizeof(int));
        var text = dark ? 0x00DDE2E4 : 0x001A1C1D;
        DwmSetWindowAttribute(hwnd, DwmTextColor, ref text, sizeof(int));
    }

    // ------------------------------------------------------------------ routing

    private void OnRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = new Uri(e.Request.Uri);
        if (!uri.AbsolutePath.StartsWith("/api/"))
        {
            ServeStatic(e, uri.AbsolutePath);
            return;
        }
        var body = ReadBody(e.Request.Content);
        var deferral = e.GetDeferral();
        _ = Handle(e, uri.AbsolutePath, body, deferral);
    }

    private async Task Handle(CoreWebView2WebResourceRequestedEventArgs e, string path, string body, CoreWebView2Deferral deferral)
    {
        try
        {
            await Dispatcher.Yield();   // leave the event callback before dialogs / clipboard
            var input = string.IsNullOrWhiteSpace(body) ? JsonDocument.Parse("{}").RootElement : JsonDocument.Parse(body).RootElement;
            object result = path switch
            {
                "/api/state" => State(),
                "/api/create" => await Create(Str(input, "password")),
                "/api/unlock" => await Unlock(Str(input, "password")),
                "/api/choose-file" => ChooseFile(),
                "/api/lock" => Lock(),
                "/api/data" => _vault.Snapshot(),
                "/api/full" => _vault.Full(Str(input, "id")),
                "/api/reveal" => new { value = _vault.Read(Str(input, "id"), Str(input, "key")) },
                "/api/copy" => Copy(Str(input, "id"), Str(input, "key")),
                "/api/copy-text" => CopyText(Str(input, "text"), "Kopyalandı"),
                "/api/action" => PrimaryAction(Str(input, "id")),
                "/api/open-url" => OpenUrl(Str(input, "id")),
                "/api/totp" => Totp(Str(input, "id")),
                "/api/entry/save" => await Bg(() => new { id = _vault.SaveEntry(input.Deserialize<EntryIn>(Json) ?? throw new UserError("Boş istek.")) }),
                "/api/entry/fav" => await Bg(Ok(() => _vault.SetFav(Str(input, "id"), input.TryGetProperty("fav", out var f) && f.GetBoolean()))),
                "/api/entry/delete" => await Bg(Ok(() => _vault.Delete(Str(input, "id")))),
                "/api/entry/restore" => await Bg(Ok(() => _vault.Restore(Str(input, "id")))),
                "/api/entry/move" => await Bg(() => new
                {
                    moved = _vault.MoveEntries(
                        input.TryGetProperty("ids", out var ids) ? ids.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [],
                        NullIfEmpty(Str(input, "project")), Bool(input, "trash", false))
                }),
                "/api/trash/empty" => await Bg(Ok(_vault.EmptyTrash)),
                "/api/project/save" => await Bg(() => new { id = _vault.SaveProject(NullIfEmpty(Str(input, "id")), Str(input, "name")) }),
                "/api/project/delete" => await Bg(Ok(() => _vault.DeleteProject(Str(input, "id")))),
                "/api/generate" => new
                {
                    value = Vault.Generate(Int(input, "length", 20), Bool(input, "upper", true), Bool(input, "lower", true),
                        Bool(input, "digits", true), Bool(input, "symbols", true))
                },
                "/api/import/bitwarden" => await ImportBitwarden(),
                "/api/import/shred" => Shred(),
                "/api/backup" => await Backup(),
                _ => throw new UserError("Bilinmeyen istek.")
            };
            _mini?.SetUnlocked(_vault.IsOpen);
            Respond(e, 200, result);
        }
        catch (UserError ex) { Respond(e, 400, new { error = ex.Message }); }
        catch (Exception ex)
        {
            Log(path + "\n" + ex);
            Respond(e, 500, new { error = ex.Message });
        }
        finally
        {
            deferral.Complete();
        }
    }

    // writes re-derive the Argon2 key: keep them off the UI thread
    private static Func<object> Ok(Action a) => () => { a(); return new { ok = true }; };
    private static async Task<object> Bg(Func<object> f) => await Task.Run(f);

    // ------------------------------------------------------------------ open / lock

    private string VaultPath()
    {
        if (ArgPath != null) return Path.GetFullPath(ArgPath);
        // settings from before the rename (the app was called Kasa) still count
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kasa", "ayar.json");
        foreach (var file in new[] { SettingsFile, legacy })
        {
            try
            {
                if (File.Exists(file) && JsonDocument.Parse(File.ReadAllText(file)).RootElement.TryGetProperty("path", out var p)
                    && p.GetString() is { Length: > 0 } s) return s;
            }
            catch { /* try the next one */ }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Erebor", "Erebor.kdbx");
    }

    private static void SaveVaultPath(string path)
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new { path }));
    }

    private object State()
    {
        var path = _vault.Path ?? VaultPath();
        return new { path, exists = File.Exists(path), open = _vault.IsOpen };
    }

    private async Task<object> Create(string password)
    {
        var path = VaultPath();
        await Task.Run(() => _vault.Create(path, password));
        if (ArgPath == null) SaveVaultPath(path);
        return State();
    }

    private async Task<object> Unlock(string password)
    {
        var path = VaultPath();
        await Task.Run(() => _vault.Open(path, password));
        return State();
    }

    private object ChooseFile()
    {
        var dlg = new OpenFileDialog { Filter = "KeePass dosyası (*.kdbx)|*.kdbx", Title = "Kasa dosyasını seç" };
        if (dlg.ShowDialog(this) != true) return State();
        _vault.Close();
        SaveVaultPath(dlg.FileName);
        return State();
    }

    private object Lock()
    {
        _vault.Close();
        ClearClipboard();
        return State();
    }

    // ------------------------------------------------------------------ copy / actions

    private object Copy(string id, string key)
    {
        if (key == "@not")
        {
            var (_, v) = _vault.ReadAll(id);
            return CopyText(v.GetValueOrDefault("Notes", ""), "Not kopyalandı");
        }
        if (key == "@totp") return Totp(id, copy: true);
        var value = _vault.Read(id, key);
        if (value.Length == 0) throw new UserError(key + " boş.");
        return CopyText(value, $"{key} kopyalandı");
    }

    private object CopyText(string value, string message)
    {
        if (string.IsNullOrEmpty(value)) throw new UserError("Kopyalanacak bir şey yok.");
        var data = new DataObject();
        data.SetText(value, TextDataFormat.UnicodeText);
        // keep secrets out of Win+V history and cloud clipboard
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
        Clipboard.SetDataObject(data, true);
        _clipValue = value;
        _clipTimer.Stop();
        _clipTimer.Start();
        return new { message = message + " · 1 dk sonra pano temizlenir" };
    }

    private void ClearClipboard()
    {
        _clipTimer.Stop();
        if (_clipValue == null) return;
        try
        {
            if (Clipboard.ContainsText() && Clipboard.GetText() == _clipValue) Clipboard.Clear();
        }
        catch { /* clipboard busy */ }
        _clipValue = null;
    }

    private object PrimaryAction(string id)
    {
        var (kind, v) = _vault.ReadAll(id);
        string F(string k) => v.GetValueOrDefault(k, "").Trim();
        var password = F("Parola");
        switch (kind)
        {
            case "RDP":
            {
                var host = Safe(F("Host"), "Host");
                var port = F("Port");
                Start("mstsc.exe", "/v:" + host + (port.Length > 0 ? ":" + Safe(port, "Port") : ""));
                if (password.Length > 0) CopyText(password, "");
                return new { message = password.Length > 0 ? "Uzak Masaüstü açıldı · parola panoda (1 dk)" : "Uzak Masaüstü açıldı" };
            }
            case "SSH":
            {
                var args = new List<string> { "ssh" };
                if (F("Alias").Length > 0) args.Add(Safe(F("Alias"), "Alias"));
                else
                {
                    var host = Safe(F("Host"), "Host");
                    if (F("Port").Length > 0) { args.Add("-p"); args.Add(Safe(F("Port"), "Port")); }
                    if (F("Anahtar").Length > 0 && File.Exists(F("Anahtar"))) { args.Add("-i"); args.Add(F("Anahtar")); }
                    args.Add(F("Kullanıcı").Length > 0 ? Safe(F("Kullanıcı"), "Kullanıcı") + "@" + host : host);
                }
                try { Start("wt.exe", ["new-tab", "--title", Safe(args[^1], "Host"), .. args]); }
                catch { Start("cmd.exe", ["/k", .. args]); }
                if (password.Length > 0) CopyText(password, "");
                return new { message = "Terminal açıldı" + (password.Length > 0 ? " · parola panoda (1 dk)" : "") };
            }
            case "DB":
                return CopyText(ConnectionString(v), "Bağlantı dizesi kopyalandı");
            case "NOT":
                return CopyText(F("Notes"), "Not kopyalandı");
            default:
                return CopyText(password.Length > 0 ? password : throw new UserError("Parola boş."), "Parola kopyalandı");
        }
    }

    private static string ConnectionString(Dictionary<string, string> v)
    {
        string F(string k) => v.GetValueOrDefault(k, "").Trim();
        var type = F("Tür").ToLowerInvariant();
        var host = F("Host");
        if (host.Length == 0) throw new UserError("Host boş.");
        if (type.Contains("sql server") || type.Contains("mssql"))
        {
            var server = F("Port").Length > 0 ? $"{host},{F("Port")}" : host;
            return $"Server={server};Database={F("Veritabanı")};User Id={F("Kullanıcı")};Password={F("Parola")};TrustServerCertificate=True";
        }
        if (type.Contains("mysql") || type.Contains("maria"))
            return $"Server={host};Port={(F("Port").Length > 0 ? F("Port") : "3306")};Database={F("Veritabanı")};Uid={F("Kullanıcı")};Pwd={F("Parola")}";
        // PostgreSQL (Npgsql) as the default
        var cs = $"Host={host};Port={(F("Port").Length > 0 ? F("Port") : "5432")};Database={F("Veritabanı")};Username={F("Kullanıcı")};Password={F("Parola")}";
        return F("Şema").Length > 0 ? cs + $";Search Path={F("Şema")}" : cs;
    }

    private object OpenUrl(string id)
    {
        var (_, v) = _vault.ReadAll(id);
        var url = v.GetValueOrDefault("Adres", "").Trim();
        if (!url.Contains("://")) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http"))
            throw new UserError("Adres geçerli bir web adresi değil.");
        Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
        return new { message = "Tarayıcıda açıldı" };
    }

    private object Totp(string id, bool copy = false)
    {
        var otp = _vault.Read(id, "Doğrulama");
        var t = Vault.Totp(otp) ?? throw new UserError("Doğrulama kodu okunamadı.");
        if (copy) CopyText(t.code, "");
        return new { code = t.code, remaining = t.remaining, message = copy ? "Doğrulama kodu kopyalandı" : null };
    }

    private static string Safe(string value, string name) =>
        Regex.IsMatch(value, @"^[\p{L}\p{N}._@:\-\\]+$") ? value : throw new UserError($"{name} geçersiz karakter içeriyor: {value}");

    private static void Start(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi);
    }

    // ------------------------------------------------------------------ import

    private async Task<object> ImportBitwarden()
    {
        var dlg = new OpenFileDialog { Filter = "Bitwarden dışa aktarımı (*.json)|*.json", Title = "Bitwarden JSON dosyasını seç" };
        if (dlg.ShowDialog(this) != true) return new { cancelled = true };
        var json = await File.ReadAllTextAsync(dlg.FileName, Encoding.UTF8);
        var result = await Task.Run(() => BitwardenImport.Run(_vault, json));
        _lastImportFile = dlg.FileName;
        return new { result.Added, result.Skipped, result.ByKind, result.Projects, file = dlg.FileName };
    }

    private async Task<object> Backup()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Yedeği nereye kaydedeyim?",
            Filter = "KeePass dosyası (*.kdbx)|*.kdbx",
            FileName = $"Erebor-yedek-{DateTime.Now:yyyy-MM-dd-HHmm}.kdbx",
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != true) return new { cancelled = true };
        var dest = dlg.FileName;
        await Task.Run(() => _vault.CopyTo(dest));
        return new { message = "Yedek alındı: " + dest };
    }

    /// <summary>Overwrites the last imported export file with zeros, then deletes it.</summary>
    private object Shred()
    {
        var path = _lastImportFile ?? throw new UserError("Silinecek içe aktarım dosyası yok.");
        if (File.Exists(path))
        {
            var len = new FileInfo(path).Length;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                var zero = new byte[64 * 1024];
                for (long done = 0; done < len; done += zero.Length) fs.Write(zero, 0, (int)Math.Min(zero.Length, len - done));
                fs.Flush(true);
            }
            File.Delete(path);
        }
        _lastImportFile = null;
        return new { message = "Dışa aktarım dosyası silindi" };
    }

    // ------------------------------------------------------------------ plumbing

    private void ServeStatic(CoreWebView2WebResourceRequestedEventArgs e, string path)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "public");
        var rel = Uri.UnescapeDataString(path.TrimStart('/'));
        if (rel.Length == 0) rel = "index.html";
        var full = Path.GetFullPath(Path.Combine(root, rel));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        {
            e.Response = Web.CoreWebView2.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }
        var type = Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".woff2" => "font/woff2",
            _ => "application/octet-stream"
        };
        e.Response = Web.CoreWebView2.Environment.CreateWebResourceResponse(
            new MemoryStream(File.ReadAllBytes(full)), 200, "OK", $"Content-Type: {type}\nCache-Control: no-store");
    }

    private void Respond(CoreWebView2WebResourceRequestedEventArgs e, int status, object body)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        e.Response = Web.CoreWebView2.Environment.CreateWebResourceResponse(
            new MemoryStream(bytes), status, status == 200 ? "OK" : "Error", "Content-Type: application/json; charset=utf-8\nCache-Control: no-store");
    }

    private static string ReadBody(Stream? s)
    {
        if (s == null) return "";
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int Int(JsonElement e, string name, int def) =>
        e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : def;

    private static bool Bool(JsonElement e, string name, bool def) =>
        e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : def;

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    private static void Log(string text)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.AppendAllText(Path.Combine(DataDir, "hata.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}\n\n");
        }
        catch { /* logging must never break the app */ }
    }
}
