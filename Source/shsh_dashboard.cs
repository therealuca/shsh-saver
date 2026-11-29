using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Controls;

internal sealed partial class Saver
{
    private ComboBox dashboardDevices;
    private bool catalogRequested;

    private void BindDashboard()
    {
        dashboardDevices=Find<ComboBox>("DashboardDevices");
        dashboardDevices.IsSynchronizedWithCurrentItem=false;
        devices.IsSynchronizedWithCurrentItem=false;
        dashboardDevices.ItemsSource=devices.Items;
        dashboardDevices.SelectionChanged += (sender,e) => {
            if (!updating && phase==null && dashboardDevices.SelectedItem is Choice)
                devices.SelectedItem=dashboardDevices.SelectedItem;
        };
        Bind("DashboardNav",() => ShowPage("dashboard"));
        Bind("DashboardRefresh",() => Refresh());
        Bind("SleepDevice",PutDeviceToSleep);
        Bind("AssistiveTouchGuide",() => {
            try { Process.Start("https://support.apple.com/en-gb/111794"); }
            catch (Exception error) { Text("VirtualButtonsStatus","Could not open the AssistiveTouch guide. "+error.Message); }
        });
    }

    private void PutDeviceToSleep()
    {
        var target=devices.SelectedItem as Choice;
        if (phase!=null || target==null) return;
        string udid=Value(target.Value,"udid");
        if (string.IsNullOrEmpty(udid)) return;
        Text("VirtualButtonsStatus","Sending sleep to the selected device…");
        Send("sleep",new { action="sleep",udid=udid },null);
    }

    private void ReadDashboard(Dictionary<string,object> device)
    {
        ResetDashboardMetrics("Reading over USB…");
        Text("FindMy","Checking…");
        Text("Battery","Checking…");
        Send("dashboard",new { action="dashboard",udid=Value(device,"udid") },"Reading device details over USB…");
    }

    private void SetDashboardDevice(Dictionary<string,object> device, string emptyTitle=null, string emptyMessage=null)
    {
        if (device==null) {
            Text("DashboardModel",emptyTitle);
            Text("DashboardIdentity",emptyMessage);
            Visible("DashboardIdentifiers",false);
        } else {
            Text("DashboardModel",Value(device,"name",Value(device,"device_class",Value(device,"product"))));
            Text("DashboardIdentity",Value(device,"product")+"  ·  OS "+Value(device,"version")+"  ·  Build "+Value(device,"build"));
            string imei=Value(device,"imei");
            Text("DashboardIdentifiers","Serial number "+Value(device,"serial","Unavailable")+
                (string.IsNullOrEmpty(imei)?"":"  ·  IMEI "+imei));
            Visible("DashboardIdentifiers",true);
        }
    }

    private void ResetDashboardMetrics(string status)
    {
        foreach (string metric in new[] {"Charge","Health","Cycle","Storage"}) {
            Text(metric+"Value","—");
            Text(metric+"Detail",status);
        }
        Visible("ChargeMeter",false);
        Visible("StorageMeter",false);
    }

    private int ShowBootModes(Dictionary<string,object> snapshot)
    {
        var lines=new List<string>();
        foreach (object entry in Elements(snapshot,"recovery")) {
            var device=Object(entry);
            string mode=Value(device,"mode");
            if (string.IsNullOrEmpty(mode)) continue;
            string model=Value(device,"model",Value(device,"product","Model unavailable"));
            string product=Value(device,"product");
            if (product!="" && product!=model) model+=" ("+product+")";
            string ecid=Value(device,"ecid");
            lines.Add(mode+" mode  ·  "+model+"  ·  "+(ecid==""?"ECID unavailable":"ECID "+ecid));
        }
        Text("BootModeReadout",lines.Count==0?"Recovery / DFU · No device detected":string.Join(Environment.NewLine,lines));
        return lines.Count;
    }

    private void ShowTelemetry(Dictionary<string,object> metrics)
    {
        object charge=Field(metrics,"charge");
        object charging=Field(metrics,"charging");
        Text("ChargeValue",charge==null?"—":charge+"%");
        Text("ChargeDetail",charging is bool ? ((bool)charging?"Charging":"Not charging") :
            (charge==null?"Unavailable over USB":"Reported by device"));
        Visible("ChargeMeter",charge!=null);
        if (charge!=null) Find<ProgressBar>("ChargeMeter").Value=Convert.ToDouble(charge);
        object free=Field(metrics,"storage_free");
        object total=Field(metrics,"storage_total");
        Text("StorageValue",free==null?"—":StorageGb(free)+" free");
        Text("StorageDetail",total==null?(free==null?"Unavailable over USB":"Reported by device") :
            (free==null?"Free space unavailable · ":"of ")+StorageGb(total)+" data storage");
        Visible("StorageMeter",free!=null && total!=null);
        if (free!=null && total!=null)
            Find<ProgressBar>("StorageMeter").Value=Convert.ToDouble(free)/Convert.ToDouble(total)*100;
    }

    private static string StorageGb(object bytes)
    {
        return string.Format("{0:F1} GB",Convert.ToDouble(bytes)/1e9);
    }

    private void ShowBattery(Dictionary<string,object> metrics)
    {
        object health=Field(metrics,"health");
        object cycles=Field(metrics,"cycles");
        bool estimated=object.Equals(Field(metrics,"estimated"),true);
        Text("HealthValue",health==null?"—":health+"%");
        Text("HealthDetail",health==null?"Unavailable over USB":estimated?"Estimated maximum capacity":"Maximum capacity");
        string count=cycles==null?null:Convert.ToInt64(cycles).ToString("N0");
        Text("CycleValue", count??"—");
        Text("CycleDetail",cycles==null?"Unavailable over USB":"Reported by device");
        string label=health==null?"Health unavailable":health+"%"+(estimated?" estimated":" maximum capacity");
        Text("Battery",count==null?(health==null?"Unavailable":label):label+" · "+count+" cycles");
    }

    private void RequestCatalogIfNeeded()
    {
        var device=devices.SelectedItem as Choice;
        if (page!="saver" || phase!=null || usbRefreshQueued || catalogRequested || device==null) return;
        catalogRequested=true;
        ResetFirmware("Checking signing status…");
        Text("InstalledSigning","Installed build "+Value(device.Value,"build")+" · Checking signing status…");
        Text("Signing","Checking which builds Apple is signing…");
        Send("catalog",new { action="catalog",device=device.Value },"Checking firmware signing status…");
    }
}
