using System.Runtime.InteropServices;
using Fsp;
using Microsoft.Win32;

namespace CloudInlet.Windows.Drives;

internal static class DriveRuntime
{
    private static string? Library
    {
        get
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var key = machine.OpenSubKey(@"SOFTWARE\WinFsp");
            if (key?.GetValue("InstallDir") is not string directory || !Path.IsPathFullyQualified(directory))
                return null;
            var path = Path.Combine(directory, "bin", "winfsp-x64.dll");
            return File.Exists(path) ? path : null;
        }
    }

    internal static bool Installed => Library is not null;

    internal static FileSystemHost Prepare(ReadOnlyCloudDrive drive, char letter)
    {
        var path = Library ?? throw new IOException("Install the WinFsp runtime to mount a virtual drive.");
        // Load from the machine-wide installation before the managed bridge resolves
        // its native library by name. Keep this reference until the bridge has its own.
        var module = NativeLibrary.Load(path);
        try
        {
            var host = new FileSystemHost(drive);
            try
            {
                if (host.Preflight(letter + ":") < 0)
                    throw new IOException($"Windows cannot mount drive {letter}. Check WinFsp and the drive letter.");
                return host;
            }
            catch { host.Dispose(); throw; }
        }
        finally { NativeLibrary.Free(module); }
    }
}
