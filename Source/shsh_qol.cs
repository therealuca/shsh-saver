using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

internal sealed partial class Saver
{
    public sealed class BlobEntry
    {
        public string Path { get; set; }
        public string Device { get; set; }
        public string Build { get; set; }
        public DateTime Saved { get; set; }
        public string FileFormat { get; set; }
        public string Name { get { return System.IO.Path.GetFileName(Path); } }
    }

    private static string HistoryFile { get { return Path.Combine(Path.GetDirectoryName(Preferences), "saved-blobs.jsonl"); } }
    private static readonly Regex ModelInName = new Regex(@"(?:iPad|iPhone|iPod|AppleTV|Watch|AudioAccessory)\d+,\d+", RegexOptions.IgnoreCase);
    private static readonly Regex BuildInName = new Regex(@"(?<![0-9A-Za-z])\d{2}[A-Z]\d+[a-z]?(?![0-9A-Za-z])");
    private readonly Dictionary<string,object> preferences = LoadPreferences();
    private readonly DispatcherTimer usbTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
    private HwndSource usbSource;
    private string page = "dashboard";
    private int historyScan;
    private bool usbRefreshQueued, autoScan;
    private BlobEntry pendingBlob;

    private void BindQualityOfLife()
    {
        Bind("HistoryNav", () => ShowPage("history"));
        Bind("OpenBlob", OpenSelectedBlob);
        var list = Find<DataGrid>("BlobList");
        list.SelectionChanged += (sender,e) => Find<Button>("OpenBlob").IsEnabled = list.SelectedItem is BlobEntry;
        usbTimer.Tick += (sender,e) => {
            usbTimer.Stop();
            if (phase == null && usbRefreshQueued && !closing) {
                usbRefreshQueued=false;
                Refresh(true);
            }
        };
        window.SourceInitialized += (sender,e) => {
            usbSource = PresentationSource.FromVisual(window) as HwndSource;
            if (usbSource != null) usbSource.AddHook(UsbMessage);
        };
        window.Closed += (sender,e) => {
            usbTimer.Stop();
            if (usbSource != null && !usbSource.IsDisposed) usbSource.RemoveHook(UsbMessage);
        };
    }

    private IntPtr UsbMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Broadcast when a device node is added or removed, including Apple's USB interfaces.
        const int deviceChange = 0x0219;
        const int deviceNodesChanged = 0x0007;
        const int deviceArrival = 0x8000;
        const int deviceRemoved = 0x8004;
        long reason = wParam.ToInt64();
        if (message == deviceChange && (reason == deviceNodesChanged || reason == deviceArrival || reason == deviceRemoved)) {
            usbRefreshQueued=true;
            ScheduleUsbRefresh();
        }
        return IntPtr.Zero;
    }

    private void ScheduleUsbRefresh()
    {
        if (!usbRefreshQueued || closing || phase != null) return;
        usbTimer.Stop();
        usbTimer.Start();
    }

    private static Dictionary<string,object> LoadPreferences()
    {
        try {
            var saved = new System.Web.Script.Serialization.JavaScriptSerializer()
                .Deserialize<Dictionary<string,object>>(File.ReadAllText(Preferences));
            if (saved != null) return saved;
        } catch (IOException) {} catch (UnauthorizedAccessException) {} catch (ArgumentException) {}
        return new Dictionary<string,object>();
    }

    private void PersistPreference(string key, string value)
    {
        preferences[key]=value;
        string temporary = null;
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(Preferences));
            temporary = Path.Combine(Path.GetDirectoryName(Preferences), Guid.NewGuid().ToString("N")+".tmp");
            File.WriteAllText(temporary, Json.Serialize(preferences));
            if (File.Exists(Preferences)) File.Replace(temporary, Preferences, null);
            else File.Move(temporary,Preferences);
        } catch (IOException error) { Text("Status","Could not save preferences. "+error.Message); }
        catch (UnauthorizedAccessException error) { Text("Status","Could not save preferences. "+error.Message); }
        finally {
            if (temporary != null) {
                try { File.Delete(temporary); }
                catch (IOException) {} catch (UnauthorizedAccessException) {}
            }
        }
    }

    private void RecordBlob(string path)
    {
        var entry = pendingBlob;
        pendingBlob = null;
        if (entry == null) return;
        entry.Path=path;
        entry.Saved=DateTime.Now;
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(HistoryFile));
            // Record once per successful export. Existing files can still be found by scanning the save folder.
            File.AppendAllText(HistoryFile,Json.Serialize(entry)+Environment.NewLine);
        } catch (IOException) {
            Text("Status","Saved "+entry.Name+". History could not be written.");
        } catch (UnauthorizedAccessException) {
            Text("Status","Saved "+entry.Name+". History could not be written.");
        }
        if (page=="history" && !closing) LoadHistory();
    }

    private async void LoadHistory()
    {
        int scan=++historyScan;
        Text("HistoryStatus","Looking for saved blobs…");
        string destination=folder;
        try {
            var entries = await Task.Run(() => SearchHistory(destination));
            if (scan!=historyScan || page!="history") return;
            Find<DataGrid>("BlobList").ItemsSource=entries;
            Text("HistoryStatus", entries.Count==0 ? "No saved blobs found in your save folder." :
                 entries.Count+(entries.Count==1?" saved blob":" saved blobs"));
        } catch (IOException) {
            if (scan==historyScan && page=="history") Text("HistoryStatus","The save folder could not be read.");
        } catch (UnauthorizedAccessException) {
            if (scan==historyScan && page=="history") Text("HistoryStatus","Access to the save folder was denied.");
        }
    }

    private static List<BlobEntry> SearchHistory(string destination)
    {
        var entries=new Dictionary<string,BlobEntry>(StringComparer.OrdinalIgnoreCase);
        var reader=new System.Web.Script.Serialization.JavaScriptSerializer();
        if (File.Exists(HistoryFile)) {
            foreach (string line in File.ReadLines(HistoryFile)) {
                try {
                    var entry=reader.Deserialize<BlobEntry>(line);
                    if (entry!=null && IsBlob(entry.Path) && File.Exists(entry.Path)) entries[entry.Path]=entry;
                } catch (ArgumentException) {} catch (InvalidOperationException) {}
            }
        }
        if (Directory.Exists(destination)) {
            ScanBlobFolder(destination,entries);
            foreach (string request in Directory.EnumerateDirectories(destination,"request-*"))
                if ((File.GetAttributes(request) & FileAttributes.ReparsePoint)==0)
                    ScanBlobFolder(request,entries);
        }
        return entries.Values.OrderByDescending(entry => entry.Saved).ToList();
    }

    private static bool IsBlob(string path)
    {
        string extension = Path.GetExtension(path);
        return string.Equals(extension,".shsh",StringComparison.OrdinalIgnoreCase) ||
               string.Equals(extension,".shsh2",StringComparison.OrdinalIgnoreCase);
    }

    private static void ScanBlobFolder(string directory, Dictionary<string,BlobEntry> entries)
    {
        foreach (string path in Directory.EnumerateFiles(directory,"*.shsh*")) {
            if (!IsBlob(path) || entries.ContainsKey(path)) continue;
            string name=Path.GetFileNameWithoutExtension(path);
            Match model=ModelInName.Match(name);
            Match build=BuildInName.Match(name);
            entries[path] = new BlobEntry { Path=path, Saved=File.GetLastWriteTime(path),
                FileFormat=Path.GetExtension(path).Substring(1).ToUpperInvariant(),
                Device=model.Success?model.Value:"Unknown", Build=build.Success?build.Value:"—" };
        }
    }

    private void OpenSelectedBlob()
    {
        var entry=Find<DataGrid>("BlobList").SelectedItem as BlobEntry;
        if (entry==null) return;
        if (!File.Exists(entry.Path)) {
            Text("HistoryStatus","That blob moved or was deleted.");
            return;
        }
        try { Process.Start("explorer.exe","/select,\""+entry.Path+"\""); }
        catch (Exception error) { Text("HistoryStatus",error.Message); }
    }

#if UI_TEST
    private async Task VerifyQualityOfLife()
    {
        string testFolder=Path.Combine(Root,"test-data","exports");
        string request=Path.Combine(testFolder,"request-fixture");
        Directory.CreateDirectory(request);
        string legacy=Path.Combine(request,"iPad5,1-19H422.shsh");
        string recent=Path.Combine(request,"test.shsh2");
        File.WriteAllText(legacy,"fixture");
        File.WriteAllText(recent,"fixture");
        SetDestination(testFolder);
        PersistPreference("folder",testFolder);
        if (Value(LoadPreferences(),"format")!="SHSH2" || Value(LoadPreferences(),"folder")!=testFolder)
            throw new InvalidOperationException("Export preferences were not stored.");
        pendingBlob=new BlobEntry { Device="iPad mini 4 · DEMO", Build="19H422", FileFormat="SHSH2" };
        RecordBlob(recent);
        ShowPage("history");
        for (int i=0;i<100 && Find<DataGrid>("BlobList").Items.Count<2;i++) await Task.Delay(20);
        var listed=Find<DataGrid>("BlobList").Items.Cast<BlobEntry>().ToList();
        if (listed.Count!=2 || !listed.Any(item => item.FileFormat=="SHSH2" && item.Device=="iPad mini 4 · DEMO") ||
           !listed.Any(item => item.FileFormat=="SHSH" && item.Build=="19H422"))
            throw new InvalidOperationException("Saved or legacy blobs were not listed correctly.");
        ShowPage("saver");
        var selection=(Choice)devices.SelectedItem;
        object before=firmware.SelectedItem;
        var alternate=new Dictionary<string,object>(selection.Value);
        alternate["udid"]="other-device";
        var rescanned=new Dictionary<string,object> { {"devices", new[] { alternate, selection.Value }} };
        ShowDevices(rescanned,automatic:true);
        if (phase!=null || ((Choice)devices.SelectedItem).Value!=selection.Value || !ReferenceEquals(firmware.SelectedItem,before))
            throw new InvalidOperationException("Auto-refresh changed the selected device or firmware.");
        bool handled=false;
        phase="save";
        UsbMessage(IntPtr.Zero,0x0219,new IntPtr(0x0007),IntPtr.Zero,ref handled);
        if (!usbRefreshQueued || usbTimer.IsEnabled)
            throw new InvalidOperationException("USB refresh was not deferred during export.");
        phase=null;
        ScheduleUsbRefresh();
        if (!usbTimer.IsEnabled) throw new InvalidOperationException("Deferred USB refresh was not scheduled.");
        usbTimer.Stop();
        usbRefreshQueued=false;
        File.AppendAllText(Path.Combine(Root,"ui-measure.txt"),Environment.NewLine+
            "PASS: history discovery, saved metadata, format and folder persistence, device selection and deferred USB refresh.");
        ShowPage("history");
    }
#endif
}
