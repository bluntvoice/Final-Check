using System.ComponentModel;
using System.Diagnostics;
using FinalCheck.Core;
using FinalCheck.Core.Abstractions;

namespace FinalCheck.Infrastructure;

public sealed class ExternalLinkOpener : IExternalLinkOpener
{
    public bool TryOpen(Uri link)
    {
        if (!GitHubRelease.IsTrustedLink(link)) return false;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException or IOException)
        {
            return false;
        }
    }
}
