using System;
using System.Windows.Controls;

internal sealed partial class Saver
{
    private static bool ProfileTargetSupported(Choice device)
    {
        if (device==null || string.IsNullOrEmpty(Value(device.Value,"udid"))) return false;
        string product=Value(device.Value,"product");
        return product.StartsWith("iPhone",StringComparison.Ordinal) ||
               product.StartsWith("iPad",StringComparison.Ordinal);
    }

    private void SendProfile()
    {
        var device=devices.SelectedItem as Choice;
        if (phase!=null || !ProfileTargetSupported(device)) return;
        Text("ProfileStatus","Sending the profile over USB. Review any approval prompt on the selected device.");
        Send("profile",new { action="profile", udid=Value(device.Value,"udid") },null);
    }

#if UI_TEST
    private void VerifyProfileStatus()
    {
        ShowPage("extras");
        var send=Find<Button>("SendProfile");
        if (!send.IsVisible || !send.IsEnabled) throw new Exception("Profile delivery did not enable with a selected device.");
        phase="profile";
        UpdateControls();
        if (send.IsEnabled) throw new Exception("A profile could be sent twice while waiting for approval.");
        Receive("error","The device declined.");
        if (!Find<TextBlock>("ProfileStatus").Text.Contains("The device declined.") || !send.IsEnabled)
            throw new Exception("Profile rejection was not shown.");
        phase="profile";
        Receive("profile",null);
        if (!Find<TextBlock>("ProfileStatus").Text.Contains("acknowledged"))
            throw new Exception("Profile acknowledgment was not shown.");
        ShowPage("dashboard");
    }
#endif
}
