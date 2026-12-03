namespace Translate.Extension;

internal static class SettingsNavigation
{
    internal static string Uri
    {
        get
        {
            try
            {
                var family = Windows.ApplicationModel.Package.Current.Id.FamilyName;
                // External CmdPal provider IDs consist of the application AUMID and the manifest app-extension ID.
                return ForFamily(family);
            }
            catch (InvalidOperationException) { return "x-cmdpal://settings/extensions"; }
            catch (System.Runtime.InteropServices.COMException) { return "x-cmdpal://settings/extensions"; }
        }
    }

    private static string ForFamily(string family)
        => "x-cmdpal://settings/extension/" + System.Uri.EscapeDataString(family + "!App!XingHaiHuShen.Translate") + "/settings";
}
