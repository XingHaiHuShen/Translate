using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using Translate.Core;

namespace Translate.Extension.EdgeLocal;

/// <summary>Each dedicated Edge profile has one stable secure loopback origin. The OS port is selected
/// on first use. The caller holds the profile lock for this entire operation.</summary>
internal static class ProfileOrigin
{
    internal static LoopbackPage Open(string profile, string mode, string direction, string? text)
    {
        var file = Path.Combine(profile, "origin-port");
        if (File.Exists(file))
        {
            var raw = File.ReadAllText(file);
            if (!int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1024 or > 65535)
                throw new LocalTranslationException("已保存的端口无效，请检查配置目录中的 origin-port 文件。");
            try
            {
                // HTTP.sys can let disjoint prefixes share a port. We want this origin exclusively.
                if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port &&
                    (IPAddress.IsLoopback(e.Address) || e.Address.Equals(IPAddress.Any) || e.Address.Equals(IPAddress.IPv6Any))))
                    throw new LocalTranslationException("本地端口已被占用，请释放后重试。");
                return new LoopbackPage(mode, direction, text, port);
            }
            catch (Exception ex) when (ex is HttpListenerException or NetworkInformationException or System.Net.Sockets.SocketException)
            { throw new LocalTranslationException("无法使用已保存的本地端口，请检查端口占用和系统策略。"); }
        }
        var page = new LoopbackPage(mode, direction, text);
        try
        {
            using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(System.Text.Encoding.ASCII.GetBytes(new Uri(page.Address).Port.ToString(CultureInfo.InvariantCulture)));
            output.Flush(flushToDisk: true);
            return page;
        }
        catch { page.Dispose(); throw; }
    }
}
