using System.Diagnostics;
using FinalCheck.Core.Storage;

namespace FinalCheck.Infrastructure;

public static class StorageStartupDiagnostics
{
    public static void Write(IPlatformStoragePaths paths, string stage, Exception error) =>
        Write(paths, $"{stage} {error.GetType().Name}");

    public static void Write(IPlatformStoragePaths paths, string diagnostic)
    {
        try
        {
            var location = Path.Combine(paths.ConfigurationDirectory, "startup-diagnostic.log");
            StorageFileSafety.RejectLinks(location);
            Directory.CreateDirectory(paths.ConfigurationDirectory);
            File.AppendAllText(location, $"{DateTimeOffset.UtcNow:O} {diagnostic}{Environment.NewLine}");
        }
        catch (Exception diagnosticError) when (diagnosticError is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Storage startup diagnostic unavailable: {diagnosticError.GetType().Name}");
        }
    }
}
