using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CloudInlet.Core.Transfers;
using Microsoft.Win32;

namespace CloudInlet.Windows.Drives;

/// <summary>Session-only mapping through the Windows redirector. Each endpoint
/// has a private loopback listener, a random share name and its own lifetime.</summary>
internal sealed partial class DriveRuntime : IAsyncDisposable
{
    private readonly ConnectorDrive _drive;
    private readonly char _letter;
    private readonly string _share = "CloudInlet-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly HttpListener _http = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(8);
    private readonly SemaphoreSlim _mutation = new(1);
    private readonly HashSet<Task> _requests = [];
    private Task _accept = Task.CompletedTask;
    private Task _recovery = Task.CompletedTask;
    private bool _mapped;
    private int _port;
    private string Device => _letter + ":";
    private string Remote => $@"\\127.0.0.1@{_port}\DavWWWRoot\{_share}";
    internal string Mapping => Remote;
    private int _closed;
    internal string Address => $"http://127.0.0.1:{_port}/{_share}/";
    internal bool Connected => _mapped && IsOwnMapping(Device, Remote);

    internal DriveRuntime(char letter, ConnectorDrive drive)
    {
        if (letter is < 'D' or > 'Z') throw new ArgumentOutOfRangeException(nameof(letter));
        _drive = drive;
        drive.Shutdown = _stop.Token;
        _letter = letter;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Resource
    {
        internal uint Scope, Type, DisplayType, Usage;
        internal string? LocalName, RemoteName, Comment, Provider;
    }
    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetAddConnection2W(ref Resource resource, string? password, string? user, uint flags);
    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetCancelConnection2W(string name, uint flags, bool force);
    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetGetConnectionW(string local, StringBuilder remote, ref int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint QueryDosDeviceW(string name, StringBuilder target, uint length);

    internal static bool IsAvailable(char letter) => letter is >= 'D' and <= 'Z' &&
        QueryDosDeviceW(letter + ":", new StringBuilder(2048), 2048) == 0 && Marshal.GetLastWin32Error() == 2;

    internal static async Task<DriveRuntime> MountAsync(char letter, ConnectorDrive drive, CancellationToken token)
    {
        var host = new DriveRuntime(letter, drive);
        try
        {
            await host.ConnectAsync(token).ConfigureAwait(false);
            host._recovery = host.RecoverDriveAsync();
            return host;
        }
        catch { await host.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal async Task ConnectAsync(CancellationToken ct)
    {
        if (!IsAvailable(_letter)) throw new IOException("This drive letter is already in use.");
        await _drive.CheckAccessAsync(ct).ConfigureAwait(false);
        StartListener();
        ct.ThrowIfCancellationRequested();
        var resource = new Resource { Type = 1, LocalName = Device, RemoteName = Remote };
        // CONNECT_TEMPORARY. No saved logon or persistent profile mapping.
        int result = await Task.Run(() => WNetAddConnection2W(ref resource, null, null, 4)).ConfigureAwait(false);
        if (result != 0)
            throw new IOException($"Windows could not map {Device} Check that the Windows WebClient service is available. " +
                new Win32Exception(result).Message);
        _mapped = true;
        ct.ThrowIfCancellationRequested();
        await ApplyExplorerLabelAsync(ct).ConfigureAwait(false);
    }

    internal Task RefreshLabelAsync(string label, CancellationToken ct)
    {
        _drive.SetLabel(label);
        return ApplyExplorerLabelAsync(ct);
    }

    private async Task ApplyExplorerLabelAsync(CancellationToken ct)
    {
        // WNet can return before Explorer has created the item for a reused letter.
        // Look up the mapped root afresh and verify each rename through This PC.
        foreach (var delay in new[] { 0, 120, 350, 800 })
        {
            if (delay > 0) await Task.Delay(delay, ct).ConfigureAwait(false);
            if (await Task.Run(TrySetExplorerLabel, ct).ConfigureAwait(false)) return;
        }
        System.Diagnostics.Trace.TraceWarning("Explorer did not confirm the virtual drive name.");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SHChangeNotify(uint eventId, uint flags, string path, IntPtr second);

    // The WebClient redirector and Explorer can use different canonical names
    // for the same temporary share. Scope writes to this random share only.
    private IEnumerable<string> ExplorerKeys()
    {
        const string mounts = @"Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2\";
        yield return mounts + Remote.Replace('\\', '#');
        yield return mounts + Remote.Replace(@"\DavWWWRoot\", @"\").Replace('\\', '#');
    }

    private void PublishExplorerLabel()
    {
        foreach (var path in ExplorerKeys())
        {
            if (!IsOwnMapping(Device, Remote)) return;
            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue("_LabelFromReg", _drive.Label, RegistryValueKind.String);
        }
    }

    private void ForgetExplorerLabel()
    {
        try
        {
            foreach (var path in ExplorerKeys())
            {
                using var key = Registry.CurrentUser.OpenSubKey(path, writable: true);
                if (key?.GetValue("_LabelFromReg") is string label && label == _drive.Label)
                    key.DeleteValue("_LabelFromReg", throwOnMissingValue: false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { System.Diagnostics.Trace.TraceWarning("Could not clear the temporary Explorer label (0x{0:X8}).", error.HResult); }
    }

    private bool TrySetExplorerLabel()
    {
        // Rename the exact mapped item in This PC. This does not rename the
        // WebDAV share or change a label on the underlying storage.
        try
        {
            var root = Device + @"\";
            if (!IsOwnMapping(Device, Remote)) return false;
            PublishExplorerLabel();
            SHChangeNotify(0x00002000, 0x1005, root, IntPtr.Zero); // SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSH
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
            dynamic drives = shell.NameSpace(17); // ssfDRIVES
            dynamic item = drives.ParseName(Device);
            if (item is null || !string.Equals((string)item.Path, root, StringComparison.OrdinalIgnoreCase) ||
                !IsOwnMapping(Device, Remote)) return false;
            if (!((string)item.Name).Contains(_drive.Label, StringComparison.Ordinal))
                item.Name = _drive.Label;
            SHChangeNotify(0x00002000, 0x1005, root, IntPtr.Zero);
            dynamic refreshed = drives.ParseName(Device);
            return refreshed is not null && ((string)refreshed.Name).Contains(_drive.Label, StringComparison.Ordinal)
                && !((string)refreshed.Name).Contains(_share, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error)
        {
            // A working drive remains usable even if the shell is unavailable.
            System.Diagnostics.Trace.TraceWarning("Could not set the Explorer drive label (0x{0:X8}).", error.HResult);
            return false;
        }
    }

    internal void StartListener()
    {
        if (!HttpListener.IsSupported) throw new PlatformNotSupportedException("Windows HTTP support is unavailable.");
        for (int i = 0; ; i++)
        {
            using (var reserve = new TcpListener(IPAddress.Loopback, 0))
            {
                reserve.Start();
                _port = ((IPEndPoint)reserve.LocalEndpoint).Port;
            }
            _http.Prefixes.Clear();
            _http.Prefixes.Add($"http://127.0.0.1:{_port}/");
            try { _http.Start(); break; }
            catch (HttpListenerException e) when (i < 3 && e.ErrorCode is 183 or 32) { }
        }
        _accept = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var context = await _http.GetContextAsync().ConfigureAwait(false);
                lock (_requests)
                {
                    if (_requests.Count >= 64)
                    {
                        context.Response.StatusCode = 503;
                        context.Response.Close();
                        continue;
                    }
                }
                var task = Task.Run(() => ServeAsync(context));
                lock (_requests) _requests.Add(task);
                _ = task.ContinueWith(done => { lock (_requests) _requests.Remove(done); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception error) when (_stop.IsCancellationRequested &&
            error is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var entered = false;
        bool writing = request.HttpMethod is "PUT" or "MKCOL" or "COPY" or "MOVE" or "DELETE" or "PROPPATCH" or "LOCK" or "UNLOCK";
        var gate = writing ? _mutation : _slots;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            if (request.RemoteEndPoint?.Address.Equals(IPAddress.Loopback) != true ||
                request.LocalEndPoint?.Address.Equals(IPAddress.Loopback) != true ||
                request.UserHostName != $"127.0.0.1:{_port}" ||
                request.Headers["Origin"] is not null || request.Headers["Sec-Fetch-Site"] is not null ||
                request.UserAgent?.StartsWith("Microsoft-WebDAV-MiniRedir/", StringComparison.OrdinalIgnoreCase) != true)
                throw new UnauthorizedAccessException();
            await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            entered = true;
            await DispatchAsync(request, response, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            var code = error switch
            {
                DavError status => status.Status,
                UnauthorizedAccessException => 403,
                FileNotFoundException => 404,
                DirectoryNotFoundException or TransferConflictException => 409,
                TransferSourceChangedException => 412,
                ArgumentException or InvalidDataException or UriFormatException or System.Xml.XmlException => 400,
                NotSupportedException => 405,
                OperationCanceledException => 503,
                _ => 502
            };
            try { response.StatusCode = code; response.ContentLength64 = 0; }
            catch (Exception) { response.Abort(); }
        }
        finally
        {
            if (entered) gate.Release();
            try { response.Close(); } catch (Exception) { response.Abort(); }
        }
    }

    internal static void ReleasePreviousMapping(char letter, string mapping)
    {
        if (letter is < 'D' or > 'Z' || !mapping.StartsWith(@"\\127.0.0.1@", StringComparison.Ordinal) ||
            !mapping.Contains(@"\DavWWWRoot\CloudInlet-", StringComparison.Ordinal) || IsAvailable(letter)) return;
        Disconnect(letter + ":", mapping, false);
    }

    private static bool IsOwnMapping(string device, string expected)
    {
        var length = 2048;
        var remote = new StringBuilder(length);
        var status = WNetGetConnectionW(device, remote, ref length);
        if (status != 0 && status != 2250) throw new Win32Exception(status);
        return status == 0 && remote.ToString().TrimEnd('\\').Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static void Disconnect(string device, string expected, bool force) =>
        DisconnectMapping(() => IsOwnMapping(device, expected),
            forceClose => WNetCancelConnection2W(device, 0, forceClose), force, Thread.Sleep);

    internal static void DisconnectMapping(Func<bool> ownsMapping, Func<bool, int> cancel, bool force, Action<int> wait)
    {
        // Windows can briefly report a busy WebDAV drive after the last handle closes.
        // Recheck the letter after each wait. Never escalate a normal eject to a forced one.
        ReadOnlySpan<int> delays = [80, 200, 450, 750];
        for (var attempt = 0; ownsMapping(); attempt++)
        {
            var result = cancel(force);
            if (result is 0 or 2250) return;
            if (force || result is not (2401 or 2404)) throw new Win32Exception(result);
            if (attempt == delays.Length)
                throw new IOException("Close the files open on this drive, then eject it again.");
            wait(delays[attempt]);
        }
    }

    private async Task RecoverDriveAsync()
    {
        await _mutation.WaitAsync().ConfigureAwait(false);
        try { await _drive.ResumePendingAsync(_stop.Token).ConfigureAwait(false); }
        finally { _mutation.Release(); }
    }

    internal async Task EjectAsync()
    {
        if (_mapped)
        {
            await Task.Run(() => Disconnect(Device, Remote, false)).ConfigureAwait(false);
            ForgetExplorerLabel();
            _mapped = false;
        }
        _drive.Shutdown = default; // Ejection explicitly stops work on this drive.
        await DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try
        {
            if (_mapped)
            {
                await Task.Run(() => Disconnect(Device, Remote, true)).ConfigureAwait(false);
                ForgetExplorerLabel();
            }
        }
        finally
        {
            if (await _mutation.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false)) _mutation.Release();
            _stop.Cancel();
            _http.Close();
            await _accept.ConfigureAwait(false);
            await _recovery.ConfigureAwait(false);
            Task[] outstanding;
            lock (_requests) outstanding = _requests.ToArray();
            await Task.WhenAll(outstanding).ConfigureAwait(false);
            _stop.Dispose();
            _mutation.Dispose();
            _slots.Dispose();
        }
    }
}
