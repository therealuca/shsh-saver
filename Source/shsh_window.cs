using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

internal sealed partial class Saver
{
    private sealed class Choice
    {
        internal readonly string Label;
        internal readonly Dictionary<string,object> Value;
        internal Choice(string label, Dictionary<string,object> value) { Label=label; Value=value; }
        public override string ToString() { return Label; }
    }

    private static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
#if UI_TEST
    private static readonly string Preferences = Path.Combine(Root,"test-data","settings.json");
#else
    private static readonly string Preferences = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LucaSHSHSaver", "settings.json");
#endif
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private readonly Window window;
    private readonly Dictionary<string, Button> themeButtons = new Dictionary<string, Button>();
    private readonly DispatcherTimer themeTimer;
    private readonly ImageBrush aeroHero;
    private readonly ComboBox devices, firmware, format;
    private readonly object workerInput = new object();
    private Process worker;
    private Task workerRequest = Task.FromResult(0);
    private string phase, localIpsw, lastSaved, chosenTheme, currentTheme;
    private long saveId;
    private string signingMessage = "";
    private string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SHSH Blobs");
    private bool updating, closing;
    private bool? compact;
    private int logoClicks;
    private Window dogPopup;
    private MediaPlayer dogAudio;

    [STAThread]
    private static int Main(string[] args)
    {
        try {
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            var saver = new Saver();
#if UI_TEST
            if (args.Length == 0 || args[0] == "--measure-ui") {
                saver.window.Loaded += (sender, e) => saver.Measure();
                return app.Run(saver.window);
            }
#endif
            saver.window.Loaded += (sender, e) => saver.Refresh();
            return app.Run(saver.window);
        } catch (Exception error) {
            MessageBox.Show(error.Message, "Luca’s SHSH Saver", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    private Saver()
    {
        using (Stream layout = Assembly.GetExecutingAssembly().GetManifestResourceStream("SHSH.Layout"))
            window = (Window)XamlReader.Load(layout);
        devices = Find<ComboBox>("Devices");
        firmware = Find<ComboBox>("Firmware");
        format = Find<ComboBox>("Format");
        var logo = Logo();
        window.Icon = logo;
        Find<Image>("CaptionLogo").Source = logo;
        Find<Image>("HeroLogo").Source = logo;
        Bind("CaptionLogoButton",LogoClicked);
        Bind("HeroLogoButton",LogoClicked);
        aeroHero = new ImageBrush(Bitmap("energy-waves.png")) { Stretch = Stretch.UniformToFill, AlignmentY = AlignmentY.Bottom };
        aeroHero.Freeze();
        AddThemes();
        chosenTheme = Value(preferences,"theme","system");
        if (!themeButtons.ContainsKey(chosenTheme)) chosenTheme="system";
        ApplyTheme();
        string preferredFolder=Value(preferences,"folder",folder);
        SetDestination(Path.IsPathRooted(preferredFolder) ? preferredFolder : folder);
        format.SelectedIndex=Value(preferences,"format")=="SHSH2"?1:0;

        Bind("SaverNav", () => ShowPage("saver"));
        Bind("SettingsNav", () => ShowPage("settings"));
        Bind("ExtrasNav", () => ShowPage("extras"));
        Bind("SendProfile",SendProfile);
        Bind("UpdateHelp", () => {
            Visible("ExtrasStatus",false);
            try { Process.Start("https://support.apple.com/en-gb/118575"); }
            catch (Exception error) {
                Text("ExtrasStatus","Could not open Apple Support. "+error.Message);
                Visible("ExtrasStatus",true);
            }
        });
        Bind("Refresh", () => Refresh());
        BindDashboard();
        BindQualityOfLife();
        Bind("ChooseIpsw", ChooseIpsw);
        Bind("ChangeFolder", ChooseFolder);
        Bind("Save", Save);
        Bind("CancelDownload", () => SendCancel());
        Bind("OpenFolder", () => {
            if (lastSaved != null)
                try { Process.Start(Path.GetDirectoryName(lastSaved)); }
                catch (Exception error) { Text("Status", error.Message); }
        });
        Bind("Minimize", () => window.WindowState = WindowState.Minimized);
        Bind("Maximize", () => window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        Bind("CloseWindow", window.Close);
        devices.SelectionChanged += (sender, e) => { if (!updating && phase == null) SelectDevice(); };
        firmware.SelectionChanged += (sender, e) => {
            if (updating || !(firmware.SelectedItem is Choice)) return;
            localIpsw = null;
            RemoveFirmwarePlaceholders();
            Text("Signing", signingMessage);
            UpdateControls();
        };
        format.SelectionChanged += (sender, e) => {
            UpdateControls();
            if (format.SelectedIndex >= 0) PersistPreference("format",OutputFormat);
        };
        Find<ScrollViewer>("SaverScroll").SizeChanged += (sender, e) => { if (e.WidthChanged) LayoutCards(e.NewSize.Width); };
        window.PreviewKeyDown += (sender, e) => {
            if (e.Key == Key.Tab && (Keyboard.Modifiers & ModifierKeys.Control) != 0) {
                string[] pages={"dashboard","saver","history","extras","settings"};
                string[] navigation={"DashboardNav","SaverNav","HistoryNav","ExtrasNav","SettingsNav"};
                int direction=(Keyboard.Modifiers & ModifierKeys.Shift)!=0 ? pages.Length-1 : 1;
                int next=(Array.IndexOf(pages,page)+direction)%pages.Length;
                ShowPage(pages[next]);
                Find<Button>(navigation[next]).Focus();
                e.Handled = true;
            }
        };
        window.Closing += HandleClosing;
        window.Closed += (sender, e) => StopWorker();
        themeTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background,
                                          (sender, e) => { if (chosenTheme == "system") ApplyTheme(); }, window.Dispatcher);
        UpdateControls();
    }

    private T Find<T>(string name) where T : class { return (T)window.FindName(name); }
    private void Bind(string name, Action action) { Find<Button>(name).Click += (sender, e) => action(); }
    private void Text(string name, string text) { Find<TextBlock>(name).Text = text; }
    private void Visible(string name, bool show) { Find<UIElement>(name).Visibility = show ? Visibility.Visible : Visibility.Collapsed; }

    private static BitmapImage Bitmap(string name)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(Path.Combine(Root, "Assets", name));
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void LogoClicked()
    {
        if (++logoClicks<5) return;
        logoClicks=0;
        if (dogPopup!=null) {
            dogPopup.Activate();
            return;
        }

        double side=Math.Max(160,Math.Min(480,Math.Min(SystemParameters.WorkArea.Width,SystemParameters.WorkArea.Height)-96));
        var photo=new Image { Source=Bitmap("dog.jpg"), Width=side, Height=side, Stretch=Stretch.Uniform };
        System.Windows.Automation.AutomationProperties.SetName(photo,"Luca’s dog");
        var popup=new Window {
            Title="Luca’s dog", Owner=window, ShowInTaskbar=false, Icon=window.Icon,
            ResizeMode=ResizeMode.NoResize, SizeToContent=SizeToContent.WidthAndHeight,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Content=new Border { Background=(Brush)window.Resources["Surface"], Padding=new Thickness(8), Child=photo }
        };
        var audio=new MediaPlayer();
#if UI_TEST
        audio.Volume=0;
#endif
        dogPopup=popup;
        dogAudio=audio;
        popup.PreviewKeyDown += (sender,e) => { if (e.Key==Key.Escape) popup.Close(); };
        popup.Closed += (sender,e) => {
            dogAudio.Close();
            dogAudio=null;
            dogPopup=null;
        };
        audio.MediaFailed += (sender,e) => {
            if (dogPopup==popup) popup.Title="Luca’s dog · Sound unavailable";
        };
        popup.Show();
        audio.Open(new Uri(Path.Combine(Root,"Assets","yay.mp3")));
        audio.Play();
    }

    private static BitmapSource Logo()
    {
        var icon = BitmapDecoder.Create(new Uri(Path.Combine(Root, "Assets", "app-icon.ico")),
                                        BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapFrame largest = icon.Frames[0];
        foreach (BitmapFrame frame in icon.Frames)
            if (frame.PixelWidth > largest.PixelWidth) largest = frame;
        largest.Freeze();
        return largest;
    }

    private void LayoutCards(double width)
    {
        bool small = width < 730;
        if (compact == small) return;
        compact = small;
        Find<ColumnDefinition>("RightColumn").Width = small ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        var device = Find<Border>("DeviceCard");
        var builds = Find<Border>("FirmwareCard");
        var export = Find<Border>("ExportCard");
        Grid.SetRowSpan(device, small ? 1 : 2);
        Grid.SetColumn(builds, small ? 0 : 1);
        Grid.SetColumn(export, small ? 0 : 1);
        Grid.SetRow(builds, small ? 1 : 0);
        Grid.SetRow(export, small ? 2 : 1);
        device.Margin = small ? new Thickness(0,0,0,8) : new Thickness(0,0,5,0);
        builds.Margin = new Thickness(small ? 0 : 5,0,0,8);
        export.Margin = new Thickness(small ? 0 : 5,0,0,0);
    }

    private void ShowPage(string requested)
    {
        if (page==requested) return;
        page=requested;
        Visible("DashboardPage", page=="dashboard");
        Visible("SaverPage", page=="saver");
        Visible("SettingsPage", page=="settings");
        Visible("HistoryPage", page=="history");
        Visible("ExtrasPage", page=="extras");
        Find<Button>("DashboardNav").Tag = page=="dashboard" ? "active" : null;
        Find<Button>("SaverNav").Tag = page=="saver" ? "active" : null;
        Find<Button>("SettingsNav").Tag = page=="settings" ? "active" : null;
        Find<Button>("HistoryNav").Tag = page=="history" ? "active" : null;
        Find<Button>("ExtrasNav").Tag = page=="extras" ? "active" : null;
        if (page=="history") LoadHistory();
        RequestCatalogIfNeeded();
    }

    private void AddThemes()
    {
        var names = new[] {"Follow Windows", "Frutiger Aero", "Dark mode", "One UI 7 · Light", "One UI 7 · Dark",
                           "Material 3 / You · Light", "Material 3 / You · Dark"};
        var keys = new[] {"system", "aero", "dark", "one_light", "one_dark", "material_light", "material_dark"};
        for (int i = 0; i < keys.Length; i++) {
            string key = keys[i];
            var theme = new Button { Content = names[i], Margin = new Thickness(4), HorizontalContentAlignment = HorizontalAlignment.Left };
            theme.Style = (Style)window.Resources["Nav"];
            theme.Click += (sender, e) => {
                chosenTheme = key;
                ApplyTheme();
                PersistPreference("theme",key);
            };
            Find<Panel>("ThemeChoices").Children.Add(theme);
            themeButtons.Add(key, theme);
        }
    }

    private static bool WindowsDark()
    {
        try {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                return key != null && object.Equals(key.GetValue("AppsUseLightTheme"), 0);
        } catch (UnauthorizedAccessException) { return false; }
        catch (System.Security.SecurityException) { return false; }
    }

    private static readonly Dictionary<string, string> Colors = new Dictionary<string,string> {
        {"aero", "#dce8f3 #f5f9fd #ffffff #9bcadd #194d68 #35566a #277bbb #ffffff #e0f0fc #aac6df #172b40 #b45445 #ffffff #e1effb"},
        {"dark", "#16191e #20252d #282e38 #444e5d #f1f4fa #adb9ca #a6c7ff #142f4c #3d3e42 #09090b #f2f3f5 #a04036 #ffffff #2d3743"},
        {"one_light", "#eef1f8 #ffffff #f1f4fa #d0d8e9 #11182a #52617b #2b55db #ffffff #f8f8fa #f8f8fa #282932 #eceef2 #ffffff #dbe4ff"},
        {"one_dark", "#10131d #1c2130 #292f42 #48516a #f4f6ff #b8c4df #9eb7ff #142754 #17171b #17171b #f2f2f5 #26262c #ffffff #344673"},
        {"material_light", "#f4dafa #fff6ff #f4d5fa #cb9bdf #301539 #634568 #7625a4 #ffffff #e9b2f8 #e9b2f8 #39164f #ff9cad #301539 #eac5f3"},
        {"material_dark", "#22122c #301b3c #472655 #845a91 #ffedf9 #e0bcdf #e8a2fa #39114a #4c2867 #4c2867 #fff1ff #f391a8 #fff1ff #573465"}
    };

    private static Color ColorOf(string hex) { return (Color)ColorConverter.ConvertFromString(hex); }
    private static Brush Solid(string hex) { var brush = new SolidColorBrush(ColorOf(hex)); brush.Freeze(); return brush; }
    private static Brush Gradient(string top, string bottom)
    {
        var brush = new LinearGradientBrush(ColorOf(top), ColorOf(bottom), 90);
        brush.Freeze();
        return brush;
    }

    private void ApplyTheme()
    {
        foreach (var item in themeButtons) item.Value.Tag = item.Key == chosenTheme ? "active" : null;
        string key = chosenTheme == "system" ? (WindowsDark() ? "dark" : "aero") : chosenTheme;
        if (key == currentTheme) return;
        currentTheme = key;
        string[] colors = Colors[key].Split(' ');
        string[] roles = { "WindowFill", "Surface", "ControlFill", "Outline", "Ink", "Muted", "Accent", "OnAccent" };
        for (int i = 0; i < roles.Length; i++) window.Resources[roles[i]] = Solid(colors[i]);
        bool glass = key == "aero" || key == "dark";
        bool one = key.StartsWith("one_", StringComparison.Ordinal);
        bool material = key.StartsWith("material_", StringComparison.Ordinal);
        window.Resources["CardRadius"] = new CornerRadius(glass ? 5 : 13);
        window.Resources["ControlRadius"] = new CornerRadius(glass ? (key == "aero" ? 3 : 6) : 17);
        window.Resources["Detail"] = Solid(colors[2]);
        window.Resources["Navigation"] = Solid(colors[1]);
        window.Resources["Highlight"] = Solid(colors[13]);
        window.Resources["ButtonFill"] = key == "aero" ? Gradient("#ffffff", "#dceaf3") : Solid(colors[2]);
        window.Resources["PrimaryFill"] = one ? Gradient("#5374f2", "#3048ba") :
            (key == "aero" ? Gradient("#ffffff", "#a8dbf8") : Solid(colors[6]));
        window.Resources["PrimaryInk"] = Solid(one ? "#ffffff" : (key == "aero" ? colors[4] : colors[7]));
        window.Resources["CaptionFill"] = Gradient(colors[8], colors[9]);
        window.Resources["CaptionInk"] = Solid(colors[10]);
        window.Resources["CaptionRadius"] = new CornerRadius(glass ? 2 : (one ? 1 : 10));
        window.Resources["CaptionOutline"] = glass ? Solid(colors[3]) : Brushes.Transparent;
        window.Resources["CaptionButton"] = glass ? Gradient(colors[8], colors[9]) : Solid(material ? (key.EndsWith("dark") ? "#76517f" : "#efc8f3") : colors[8]);
        window.Resources["CloseFill"] = glass ? Gradient("#e99687",colors[11]) : Solid(colors[11]);
        window.Resources["CloseInk"] = Solid(glass ? "#ffffff" : colors[10]);
        ApplyCaptionButtons(key,one,material,colors[10]);
        window.Resources["HeroInk"] = Solid(colors[12]);
        window.Resources["HeroFill"] = glass ? aeroHero :
            (one ? Gradient(key == "one_dark" ? "#17256a" : "#2642ca", key == "one_dark" ? "#714d75" : "#b484c8") :
                   Gradient(key == "material_dark" ? "#44235d" : "#f4c5fa", key == "material_dark" ? "#562747" : "#ffe0ec"));
        Visible("HeroShade",glass);
        Visible("HeroDecoration",material);
    }

    private void ApplyCaptionButtons(string key, bool one, bool material, string ink)
    {
        string[] names={"Minimize","Maximize","CloseWindow"};
        string[] glyphs={"−","□","×"};
        string maximize=material?"M 2,1 H 6 Q 7,1 7,2 V 6 Q 7,7 6,7 H 2 Q 1,7 1,6 V 2 Q 1,1 2,1 Z":
            "M 5,0 L 9,0 L 9,4 M 9,0 L 5,4 M 4,9 L 0,9 L 0,5 M 0,9 L 4,5";
        string[] outlines={"M 0,4 L 8,4",maximize,"M 1,1 L 7,7 M 7,1 L 1,7"};
        bool dark=key.EndsWith("_dark",StringComparison.Ordinal);
        string[] materialColors=dark?new[] {"#bda8ef","#e4a1e3","#f391a8"}:new[] {"#d9bef9","#f9c5f4","#ff9cad"};
        Brush stroke=Solid(material?"#381345":ink);
        window.Resources["CaptionGlyph"]=stroke;
        var style=(Style)window.Resources[material?"MaterialCaption":one?"OneCaption":"Caption"];
        for (int i=0;i<names.Length;i++) {
            var button=Find<Button>(names[i]);
            button.Style=style;
            button.Tag=material && i==1?"square":null;
            button.ClearValue(Control.BorderBrushProperty);
            if (material) button.Background=Solid(materialColors[i]);
            else if (i==2) button.SetResourceReference(Control.BackgroundProperty,"CloseFill");
            else button.ClearValue(Control.BackgroundProperty);
            if (!one && !material) {
                button.Content=glyphs[i];
                continue;
            }
            if (one) button.BorderBrush=Solid(i==2 ? (dark?"#4b2b34":"#f7dce0") : (dark?"#35353d":"#e3e4e9"));
            button.Content=new System.Windows.Shapes.Path {
                Data=Geometry.Parse(outlines[i]), Stroke=stroke, StrokeThickness=material?1.6:1.15,
                StrokeStartLineCap=PenLineCap.Round, StrokeEndLineCap=PenLineCap.Round,
                StrokeLineJoin=PenLineJoin.Round, IsHitTestVisible=false
            };
        }
    }

    private static Dictionary<string,object> Object(object value) { return value as Dictionary<string,object>; }
    private static object Field(Dictionary<string,object> item, string key)
    {
        object value;
        return item != null && item.TryGetValue(key, out value) ? value : null;
    }
    private static string Value(Dictionary<string,object> item, string key, string fallback = "")
    {
        object value = Field(item, key);
        return value == null ? fallback : Convert.ToString(value);
    }
    private static IEnumerable Elements(Dictionary<string,object> item, string key)
    {
        return Field(item,key) as IEnumerable ?? Array.Empty<object>();
    }

    private void SetDestination(string path)
    {
        folder = path;
        Text("Destination", path);
        Find<TextBlock>("Destination").ToolTip = path;
    }

    private void ChooseFolder()
    {
        using (var dialog = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = folder, Description = "Choose where to save SHSH blobs" })
            if (dialog.ShowDialog(new Win32Owner(window)) == System.Windows.Forms.DialogResult.OK) {
                SetDestination(dialog.SelectedPath);
                PersistPreference("folder",dialog.SelectedPath);
            }
    }

    private sealed class Win32Owner : System.Windows.Forms.IWin32Window
    {
        public IntPtr Handle { get; private set; }
        internal Win32Owner(Window owner) { Handle = new System.Windows.Interop.WindowInteropHelper(owner).Handle; }
    }

    private void ResetFirmware(string placeholder)
    {
        localIpsw = null;
        updating = true;
        firmware.Items.Clear();
        firmware.Items.Add(placeholder);
        firmware.SelectedIndex = 0;
        updating = false;
    }

    private void Refresh(bool automatic = false)
    {
        if (phase != null) return;
        autoScan=automatic;
        if (!automatic) Text("UsbStatus", "Checking USB…");
        if (devices.Items.Count==0) {
            ResetFirmware("Waiting for a device");
            Text("Model","Waiting for a device");
            Text("InstalledBuild","Connect an unlocked device by USB and tap Trust if prompted.");
        }
        Send("devices", new { action="devices" }, automatic ? null : "Checking USB for Apple devices…");
    }

    private void SelectDevice()
    {
        var selection = devices.SelectedItem as Choice;
        if (selection == null) return;
        var device = selection.Value;
        updating=true;
        dashboardDevices.SelectedItem=selection;
        updating=false;
        catalogRequested=false;
        ResetFirmware("Select SHSH Saver to check signed builds");
        Visible("Identifiers", true);
        Text("Model", Value(device, "product"));
        Text("InstalledBuild", "Installed " + Value(device,"version") + "  ·  Build " + Value(device,"build"));
        Text("InstalledSigning","Installed build "+Value(device,"build"));
        Text("Serial", Value(device,"serial","Unavailable"));
        Text("Imei", Value(device,"imei","Unavailable"));
        Text("Signing","Signing status is checked when you open SHSH Saver.");
        SetDashboardDevice(device);
        ReadDashboard(device);
    }

    private void ChooseIpsw()
    {
        var dialog = new OpenFileDialog { Filter="Apple firmware (*.ipsw)|*.ipsw", CheckFileExists=true };
        if (dialog.ShowDialog(window) != true) return;
        updating = true;
        RemoveFirmwarePlaceholders();
        localIpsw = dialog.FileName;
        firmware.SelectedIndex = firmware.Items.Add(Path.GetFileName(localIpsw));
        updating = false;
        Text("Signing", "Local IPSW selected. It must match the installed build.");
        UpdateControls();
    }

    private void RemoveFirmwarePlaceholders()
    {
        for (int i = firmware.Items.Count - 1; i >= 0; i--)
            if (!(firmware.Items[i] is Choice)) firmware.Items.RemoveAt(i);
    }

    private string OutputFormat { get { return format.SelectedIndex == 1 ? "SHSH2" : "SHSH"; } }

    private void UpdateControls()
    {
        bool idle = phase == null;
        var device=devices.SelectedItem as Choice;
        bool connected = device!=null;
        bool profileTarget=ProfileTargetSupported(device);
        Find<Button>("SendProfile").IsEnabled=idle && profileTarget;
        Text("ProfileTarget",profileTarget?"Selected USB device: "+device.Label:"Connect and select an unlocked iPhone or iPad.");
        bool builds = false;
        foreach (object entry in firmware.Items) if (entry is Choice) { builds = true; break; }
        devices.IsEnabled = idle && connected;
        dashboardDevices.IsEnabled = idle && connected;
        Find<Button>("SleepDevice").IsEnabled = idle && connected;
        firmware.IsEnabled = idle && builds;
        format.IsEnabled = idle;
        Find<Button>("Refresh").IsEnabled = idle;
        Find<Button>("DashboardRefresh").IsEnabled = idle;
        Find<Button>("ChooseIpsw").IsEnabled = idle && connected;
        Find<Button>("ChangeFolder").IsEnabled = idle;
        Find<Button>("Save").IsEnabled = idle && connected && (localIpsw != null || firmware.SelectedItem is Choice);
        Find<Button>("Save").Content = "↓   Save " + OutputFormat + " blob";
        Text("FormatHelp", OutputFormat == "SHSH2" ? "XML export for an IMG4 ticket" : "Original Apple signing record");
    }

    private void Save()
    {
        var device = devices.SelectedItem as Choice;
        var selected = firmware.SelectedItem as Choice;
        if (phase != null || device == null || (selected == null && localIpsw == null)) return;
        var build = localIpsw == null ? selected.Value : null;
        var progress = Find<ProgressBar>("Progress");
        progress.Value=0;
        progress.IsIndeterminate=build == null;
        Visible("Progress", true);
        Visible("CancelDownload", build != null);
        string message = build == null ? "Checking IPSW for build " + Value(device.Value,"build") + "…" :
            string.Format("Downloading Apple firmware for build {0} ({1:F1} GB)…", Value(build,"build"), Convert.ToDouble(Field(build,"size")) / 1e9);
        string udid=Value(device.Value,"udid");
        pendingBlob=new BlobEntry { Device=Find<TextBlock>("Model").Text+" · "+udid.Substring(Math.Max(0,udid.Length-6)),
                                   Build=Value(build??device.Value,"build"), FileFormat=OutputFormat };
        Send("save",new { action="save", id=++saveId, device=device.Value, firmware=build, local_ipsw=localIpsw, folder=folder,
                          format=OutputFormat.ToLowerInvariant() },message);
    }

    private void StartWorker()
    {
        if (worker != null && !worker.HasExited) return;
        var help = new Process {
            StartInfo = new ProcessStartInfo(Path.Combine(Root,"Engine","shsh-worker.exe")) {
                UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, RedirectStandardOutput=true,
                RedirectStandardError=true, WorkingDirectory=Root,
                StandardOutputEncoding=Encoding.UTF8, StandardErrorEncoding=Encoding.UTF8
            },
            EnableRaisingEvents=true
        };
        help.StartInfo.EnvironmentVariables["PYTHONIOENCODING"]="utf-8";
        help.OutputDataReceived += (sender,e) => {
            string data=e.Data;
            if (data != null)
                window.Dispatcher.BeginInvoke(new Action(() => HandleWorkerLine(data)));
        };
        help.ErrorDataReceived += (sender,e) => {};
        help.Exited += (sender,e) => window.Dispatcher.BeginInvoke(new Action(() => {
            if (worker == help && phase != null) Receive("error","The device service exited. Retry the operation.");
        }));
        help.Start();
        worker=help;
        help.BeginOutputReadLine();
        help.BeginErrorReadLine();
    }

    private void Send(string operation, object request, string message)
    {
        phase=operation;
        if (message!=null) Text("Status",message);
        UpdateControls();
        // Process startup can be slow on Windows when a new executable is scanned.
        string line = Json.Serialize(request);
        workerRequest = Task.Run(() => {
            try {
                lock (workerInput) {
                    StartWorker();
                    WriteWorker(line);
                }
            } catch (Exception error) {
                window.Dispatcher.BeginInvoke(new Action(() => Receive("error",error.Message)));
            }
        });
    }

    private void WriteWorker(string line)
    {
        worker.StandardInput.WriteLine(line);
        worker.StandardInput.Flush();
    }

    private void SendCancel()
    {
        if (phase != "save") return;
        Visible("CancelDownload",false);
        Task sent = workerRequest;
        string cancellation = Json.Serialize(new { action="cancel", id=saveId });
        Task.Run(async () => {
            await sent;
            lock (workerInput) {
                if (worker == null) return;
                try { WriteWorker(cancellation); }
                catch (IOException) {} catch (InvalidOperationException) {}
            }
        });
    }

    private void StopWorker()
    {
        themeTimer.Stop();
        var process=worker;
        worker=null;
        if (process == null) return;
        try { process.StandardInput.Close(); } catch (IOException) {} catch (InvalidOperationException) {}
        process.Dispose();
    }

    private void HandleClosing(object sender, CancelEventArgs e)
    {
        if (phase == null) return;
        e.Cancel=true;
        closing=true;
        SendCancel();
        Text("Status","Waiting for the current operation to finish before closing.");
    }

    private void HandleWorkerLine(string line)
    {
        try {
            var message=Json.Deserialize<Dictionary<string,object>>(line);
            Receive(Value(message,"kind"),Field(message,"data"));
        } catch (ArgumentException) {
            Receive("error","The device service returned an invalid response.");
        }
    }

    private void Receive(string kind, object data)
    {
        var bar=Find<ProgressBar>("Progress");
        switch(kind) {
            case "progress": bar.Value=Convert.ToDouble(data); return;
            case "telemetry": ShowTelemetry(Object(data)); return;
            case "find_my": Text("FindMy",Convert.ToString(data)); return;
            case "request":
                Visible("CancelDownload",false);
                bar.IsIndeterminate=true;
                Text("Status","Requesting the signing ticket for build "+data+" from Apple…");
                return;
        }
        string previous=phase;
        phase=null;
        bool automatic=autoScan;
        autoScan=false;
        if (closing) {
            if (kind=="saved") RecordBlob(Convert.ToString(data));
            window.Close();
            return;
        }
        Visible("Progress",false);
        Visible("CancelDownload",false);
        switch(kind) {
            case "devices": ShowDevices(Object(data), automatic:automatic); break;
            case "dashboard":
                ShowBattery(Object(data));
                Text("Status","Device details updated.");
                break;
            case "catalog": ShowCatalog(Object(data)); break;
            case "profile":
                Text("ProfileStatus","The device acknowledged the profile request. Check the device for the result.");
                break;
            case "sleep":
                Text("VirtualButtonsStatus","Device accepted the sleep command. Wake it to reconnect.");
                usbRefreshQueued=true;
                break;
            case "saved":
                lastSaved=Convert.ToString(data);
                Visible("OpenFolder",true);
                Text("Status","Saved "+Path.GetFileName(lastSaved));
                RecordBlob(lastSaved);
                break;
            case "error":
                if (previous=="save") pendingBlob=null;
                if (previous=="profile") {
                    Text("ProfileStatus","Profile request failed. "+Convert.ToString(data));
                    break;
                }
                if (previous=="devices" && automatic) break;
                if (previous=="sleep") {
                    Text("VirtualButtonsStatus","Sleep failed. "+Convert.ToString(data));
                    break;
                }
                Text("Status",Convert.ToString(data));
                if (previous=="devices") {
                    Text("UsbStatus","USB unavailable");
                    Text("Model","USB check failed");
                    SetDashboardDevice(null,"USB check failed",Convert.ToString(data));
                    ResetDashboardMetrics("USB unavailable");
                    Text("BootModeReadout","Recovery / DFU · USB check failed");
                } else if (previous=="dashboard") {
                    ShowTelemetry(null);
                    ShowBattery(null);
                    Text("FindMy","Unavailable");
                } else if (previous=="catalog") {
                    ResetFirmware("Signed builds unavailable");
                    Text("InstalledSigning","Installed build "+Value(((Choice)devices.SelectedItem).Value,"build")+" · Signing status unavailable");
                    Text("Signing","Signing status unavailable. You can choose a local IPSW for the installed build.");
                }
                break;
        }
        UpdateControls();
        ScheduleUsbRefresh();
        RequestCatalogIfNeeded();
    }

    private void ShowDevices(Dictionary<string,object> data, bool query = true, bool automatic = false)
    {
        int bootDeviceCount=ShowBootModes(data);
        var previous=devices.SelectedItem as Choice;
        string previousId=previous==null?null:Value(previous.Value,"udid");
        int matchingIndex=-1;
        updating=true;
        devices.Items.Clear();
        foreach (object result in Elements(data,"devices")) {
            var device=Object(result);
            string udid=Value(device,"udid");
            int index=devices.Items.Add(new Choice(Value(device,"product")+"  ·  "+Value(device,"version")+" ("+Value(device,"build")+")  ·  "+udid.Substring(Math.Max(0,udid.Length-6)),device));
            if (udid==previousId) matchingIndex=index;
        }
        int count=devices.Items.Count;
        if (count > 0) {
            devices.SelectedIndex=matchingIndex>=0?matchingIndex:0;
            dashboardDevices.SelectedItem=devices.SelectedItem;
            updating=false;
            int total=count+bootDeviceCount;
            Text("UsbStatus","USB · "+total+(total==1?" device":" devices"));
            var device=((Choice)devices.SelectedItem).Value;
            bool unchanged=matchingIndex>=0 && Value(device,"build")==Value(previous.Value,"build") &&
                           Value(device,"version")==Value(previous.Value,"version") && Value(device,"product")==Value(previous.Value,"product");
            SetDashboardDevice(device);
            Text("Serial",Value(device,"serial","Unavailable"));
            Text("Imei",Value(device,"imei","Unavailable"));
            if (query && (!unchanged || (!automatic && page=="saver"))) SelectDevice();
            else if (query && !automatic) ReadDashboard(device);
        } else {
            devices.Items.Add("No device selected");
            devices.SelectedIndex=0;
            dashboardDevices.SelectedItem=devices.SelectedItem;
            updating=false;
            bool bootConnected=bootDeviceCount>0;
            bool trust=Convert.ToInt32(Field(data,"failures"))>0;
            ResetFirmware("Waiting for a device");
            Visible("Identifiers",false);
            Text("InstalledSigning","");
            Text("Signing","Signed builds appear when a device is connected.");
            Text("UsbStatus",bootConnected?"USB · Recovery / DFU":trust?"USB · Trust required":"USB disconnected");
            Text("Model",bootConnected?"No normal-mode device":trust?"Trust required":"No device detected");
            Text("InstalledBuild",trust ? "Unlock your device, accept the Trust prompt, then click Refresh USB." :
                 "Connect an unlocked device by USB and tap Trust if prompted.");
            Text("Status",bootConnected?"SHSH saving requires a normal-mode device.":trust?"Waiting for USB access.":"Waiting for a USB connection.");
            SetDashboardDevice(null,bootConnected?"Recovery / DFU device connected":Find<TextBlock>("Model").Text,
                bootConnected?"Battery and storage readings are available in normal mode.":Find<TextBlock>("InstalledBuild").Text);
            ResetDashboardMetrics(bootConnected?"Normal mode required":trust?"Waiting for USB access":"Waiting for a device");
        }
    }

    private void ShowCatalog(Dictionary<string,object> data)
    {
        catalogRequested=true;
        var device=((Choice)devices.SelectedItem).Value;
        string running=Value(device,"build");
        Text("Model",Value(data,"name"));
        updating=true;
        firmware.Items.Clear();
        int installedIndex=-1;
        foreach (object item in Elements(data,"signed")) {
            var build=Object(item);
            bool installed=Value(build,"build")==running;
            double bytes=Convert.ToDouble(Field(build,"size"));
            string size=bytes>0 ? string.Format("  ·  {0:F1} GB",bytes/1e9) : "  ·  Size unavailable";
            int index=firmware.Items.Add(new Choice(Value(build,"version")+" ("+Value(build,"build")+")"+size,build));
            if (installed) installedIndex=index;
        }
        bool any=firmware.Items.Count>0;
        firmware.SelectedIndex=installedIndex>=0 ? installedIndex : firmware.Items.Add(any?"Select a signed build":"No signed builds listed");
        updating=false;
        var details=Object(Field(data,"installed"));
        Text("InstalledSigning","Installed build "+running+" · "+(installedIndex>=0?"Signed":details!=null?"Unsigned":"Signing status unknown"));
        signingMessage=installedIndex>=0?"The installed build is selected." :
            (any?"Choose a signed build from the list.":"The catalog lists no signed IPSWs for this device.");
        Text("Signing",signingMessage);
        Text("Status",installedIndex>=0?"Ready to save.":(any?"Choose a signed build to continue.":"No signed builds listed for this device."));
    }

#if UI_TEST
    private async void Measure()
    {
        try {
            await Task.Delay(200);
            window.Title = "SHSH WPF Preview";
            VerifyBootModes();
            ShowDevices(Json.Deserialize<Dictionary<string,object>>("{\"devices\":[{\"udid\":\"demo-000000\",\"product\":\"iPad5,1\",\"version\":\"15.8.8\",\"build\":\"19H422\",\"serial\":\"DEMO-DEVICE\"}],\"failures\":0}"), false);
            VerifyDashboard();
            ShowCatalog(Json.Deserialize<Dictionary<string,object>>("{\"name\":\"iPad mini 4\",\"signed\":[{\"version\":\"15.8.8\",\"build\":\"19H422\"}]}"));
            Text("InstalledBuild","Installed 15.8.8  ·  Build 19H422");
            Text("Serial","DEMO-DEVICE");
            Text("Imei","Unavailable");
            Text("FindMy","On");
            Text("Battery","82% estimated · 472 cycles");
            Visible("Identifiers",true);
            UpdateControls();
            chosenTheme="material_light";
            ApplyTheme();
            var times = new List<double>();
            for (int i=0; i<20; i++) {
                var watch=Stopwatch.StartNew();
                ShowPage(i%2==0?"settings":"saver");
                await window.Dispatcher.InvokeAsync(() => {},DispatcherPriority.ContextIdle);
                times.Add(watch.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            var resize=Stopwatch.StartNew();
            window.Width=620;
            await window.Dispatcher.InvokeAsync(() => {},DispatcherPriority.ContextIdle);
            if (compact != true) throw new Exception("Compact layout not applied.");
            double resizeTime = resize.Elapsed.TotalMilliseconds;
            Find<Button>("ExtrasNav").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await window.Dispatcher.InvokeAsync(() => {},DispatcherPriority.ContextIdle);
            var settingsTab=Find<Button>("SettingsNav");
            var navigation=Find<WrapPanel>("MainNavigation");
            Point settingsCorner=settingsTab.TranslatePoint(new Point(settingsTab.ActualWidth,settingsTab.ActualHeight),navigation);
            if (!Find<ScrollViewer>("ExtrasPage").IsVisible || !Find<Button>("UpdateHelp").IsVisible ||
                Find<DockPanel>("SaverPage").IsVisible || settingsCorner.X>navigation.ActualWidth+1 ||
                settingsCorner.Y>navigation.ActualHeight+1)
                throw new Exception("Extra's tab or compact navigation did not render.");
            ShowPage("saver");
            await window.Dispatcher.InvokeAsync(() => {},DispatcherPriority.ContextIdle);
            if (!Find<Button>("Save").IsVisible || !Find<Button>("Save").IsEnabled)
                throw new Exception("Save button unavailable after resizing.");
            firmware.IsDropDownOpen = true;
            await window.Dispatcher.InvokeAsync(() => {},DispatcherPriority.ContextIdle);
            var popup = (System.Windows.Controls.Primitives.Popup)firmware.Template.FindName("PART_Popup",firmware);
            if (!popup.IsOpen) throw new Exception("Firmware dropdown failed to open.");
            firmware.IsDropDownOpen = false;
            format.SelectedIndex = 1;
            if (!Find<Button>("Save").Content.ToString().Contains("SHSH2"))
                throw new Exception("Export format did not update.");
            File.WriteAllText(Path.Combine(Root,"ui-measure.txt"),String.Format("20 tab switches: median {0:F1} ms, max {1:F1} ms; narrow layout {2:F1} ms; render tier {3}",
                times[10],times[19],resizeTime,RenderCapability.Tier >> 16));
            window.Width=880;
            ShowPage("saver");
            await VerifyQualityOfLife();
            foreach (string key in new[] {"one_light","one_dark"}) {
                chosenTheme=key;
                ApplyTheme();
                Button maximize=Find<Button>("Maximize");
                if (!(maximize.Content is System.Windows.Shapes.Path) || maximize.Width!=28)
                    throw new Exception("One UI caption controls did not apply.");
            }
            File.AppendAllText(Path.Combine(Root,"ui-measure.txt"),Environment.NewLine+
                "PASS: icon-only One UI 7 light and dark caption buttons.");
            foreach (string key in new[] {"material_dark","material_light"}) {
                chosenTheme=key;
                ApplyTheme();
                var minimize=Find<Button>("Minimize");
                var maximize=Find<Button>("Maximize");
                var close=Find<Button>("CloseWindow");
                if (!(maximize.Content is System.Windows.Shapes.Path) || maximize.Width!=34 ||
                    !Equals(maximize.Tag,"square") || Equals(minimize.Background,close.Background))
                    throw new Exception("Material 3 / You caption buttons did not apply.");
            }
            File.AppendAllText(Path.Combine(Root,"ui-measure.txt"),Environment.NewLine+
                "PASS: original Material 3 / You caption shapes and separate colors in light and dark.");
            ShowPage("saver");
            await VerifyDogPopup();
            ShowPage("dashboard");
            VerifyVirtualButtons();
            VerifyProfileStatus();
            File.AppendAllText(Path.Combine(Root,"ui-measure.txt"),Environment.NewLine+
                "PASS: Device Dashboard is the front page and displays valid, zero and unavailable readings."+Environment.NewLine+
                "PASS: Recovery and DFU mode, optional ECID/model, and disabled Sleep with boot-mode-only devices."+Environment.NewLine+
                "PASS: Extra's tab, update instructions, and navigation at minimum window width."+Environment.NewLine+
                "PASS: USB profile target selection and response handling.");
        } catch (Exception e) { File.WriteAllText(Path.Combine(Root,"ui-measure.txt"),e.ToString()); }
    }

    private void VerifyBootModes()
    {
        const string modes="{\"devices\":[],\"failures\":0,\"recovery\":[{\"mode\":\"Recovery\",\"model\":\"iPhone demo\",\"product\":\"iPhone8,1\",\"ecid\":\"0x1234\"},{\"mode\":\"DFU\"}]}";
        ShowDevices(Json.Deserialize<Dictionary<string,object>>(modes),false);
        UpdateControls();
        string readout=Find<TextBlock>("BootModeReadout").Text;
        if (!readout.Contains("Recovery mode  ·  iPhone demo (iPhone8,1)  ·  ECID 0x1234") ||
            !readout.Contains("DFU mode  ·  Model unavailable  ·  ECID unavailable") ||
            Find<Button>("SleepDevice").IsEnabled || Find<Button>("Save").IsEnabled ||
            Find<TextBlock>("UsbStatus").Text!="USB · Recovery / DFU")
            throw new Exception("The Recovery and DFU reader did not show the detected modes correctly.");
    }

    private void VerifyVirtualButtons()
    {
        var sleep=Find<Button>("SleepDevice");
        if (!sleep.IsEnabled) throw new Exception("Sleep is unavailable with an idle selected device.");
        phase="sleep";
        UpdateControls();
        if (sleep.IsEnabled) throw new Exception("Sleep can be sent more than once while busy.");
        Receive("error","Diagnostics service unavailable.");
        if (!Find<TextBlock>("VirtualButtonsStatus").Text.StartsWith("Sleep failed.",StringComparison.Ordinal) || !sleep.IsEnabled)
            throw new Exception("Sleep failure was not reported.");
        phase="sleep";
        Receive("sleep",null);
        if (!usbRefreshQueued || !Find<TextBlock>("VirtualButtonsStatus").Text.Contains("Wake it"))
            throw new Exception("Sleep success did not prompt reconnection.");
        usbTimer.Stop();
        usbRefreshQueued=false;
        File.AppendAllText(Path.Combine(Root,"ui-measure.txt"),Environment.NewLine+
            "PASS: Sleep availability, error feedback and re-enumeration after a successful request.");
    }

    private void VerifyDashboard()
    {
        if (page!="dashboard" || !Find<ScrollViewer>("DashboardPage").IsVisible ||
            Find<DockPanel>("SaverPage").IsVisible || !Equals(dashboardDevices.SelectedItem,devices.SelectedItem))
            throw new Exception("The dashboard did not open with the selected USB device.");
        ShowTelemetry(Json.Deserialize<Dictionary<string,object>>("{\"charge\":0,\"charging\":true,\"storage_free\":32000000000,\"storage_total\":64000000000}"));
        ShowBattery(Json.Deserialize<Dictionary<string,object>>("{\"health\":82,\"estimated\":true,\"cycles\":472}"));
        if (Find<TextBlock>("ChargeValue").Text!="0%" || Find<ProgressBar>("StorageMeter").Value!=50 ||
            Find<TextBlock>("HealthValue").Text!="82%" || Find<TextBlock>("CycleValue").Text!="472")
            throw new Exception("Dashboard battery or storage readings were wrong.");
        ShowTelemetry(null);
        ShowBattery(null);
        if (Find<ProgressBar>("StorageMeter").Visibility==Visibility.Visible || Find<TextBlock>("ChargeValue").Text!="—")
            throw new Exception("The dashboard did not handle missing readings.");
        ShowTelemetry(Json.Deserialize<Dictionary<string,object>>("{\"charge\":73,\"charging\":true,\"storage_free\":32000000000,\"storage_total\":64000000000}"));
        ShowBattery(Json.Deserialize<Dictionary<string,object>>("{\"health\":82,\"estimated\":true,\"cycles\":472}"));
    }

    private async Task VerifyDogPopup()
    {
        var logo=Find<Button>("HeroLogoButton");
        for (int i=0;i<4;i++) logo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (dogPopup!=null) throw new Exception("The dog popup opened early.");
        logo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var photo=(Image)((Border)dogPopup.Content).Child;
        var bitmap=(BitmapSource)photo.Source;
        if (!dogPopup.IsVisible || bitmap.PixelWidth!=bitmap.PixelHeight)
            throw new Exception("The square dog photo did not display.");
        for (int i=0;i<150 && (!dogAudio.NaturalDuration.HasTimeSpan || dogAudio.Position.TotalMilliseconds<25);i++)
            await Task.Delay(20);
        if (!dogAudio.NaturalDuration.HasTimeSpan || dogAudio.Position.TotalMilliseconds<25)
            throw new Exception("The sound effect did not start.");
        dogPopup.Close();
        if (dogPopup!=null || dogAudio!=null) throw new Exception("Dog popup did not release its audio.");
        Find<Button>("CaptionLogoButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (dogPopup!=null) throw new Exception("The click count did not reset.");
        File.AppendAllText(Path.Combine(Root,"ui-measure.txt"),Environment.NewLine+
            "PASS: five clicks show the square photo, MP3 playback starts, closing releases audio, and count resets.");
    }
#endif
}
