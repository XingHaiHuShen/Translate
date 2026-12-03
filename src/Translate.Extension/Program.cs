using System.Runtime.InteropServices;
using Microsoft.CommandPalette.Extensions;
using Shmuelie.WinRTServer;
using Shmuelie.WinRTServer.CsWinRT;
using System.Diagnostics;

namespace Translate.Extension;

internal static class Program
{
    [MTAThread]
    private static void Main(string[] args)
    {
        if (Array.IndexOf(args, "-RegisterProcessAsComServer") < 0)
        {
            // Open the same extension settings section that CmdPal shows in its installed list.
            try { Process.Start(new ProcessStartInfo(SettingsNavigation.Uri) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { /* PowerToys is not installed. */ }
            return;
        }
        using var done = new ManualResetEvent(false);
        var server = new ComServer();
        var extensionServer = new TranslationExtension(done);
        server.RegisterClass<TranslationExtension, IExtension>(() => extensionServer);
        server.Start();
        done.WaitOne();
        server.Stop();
        server.UnsafeDispose();
    }
}

[Guid("4AE17042-8BAF-42D3-9EAA-5122CD5A3C6C")]
public sealed partial class TranslationExtension : IExtension, IDisposable
{
    private readonly ManualResetEvent _done;
    private readonly TranslateCommandsProvider _provider = new(new UiRuntime());
    internal TranslationExtension(ManualResetEvent done)
    {
        _done = done;
        ConfigurationStore.Changed += _provider.ResetHome;
    }
    public object? GetProvider(ProviderType type) => type == ProviderType.Commands ? _provider : null;
    public void Dispose()
    {
        ConfigurationStore.Changed -= _provider.ResetHome;
        _provider.Dispose();
        _done.Set();
    }
}
