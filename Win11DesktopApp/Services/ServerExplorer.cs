using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using IO = System.IO;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// Opens a folder in Windows Explorer. A folder of the server is opened on the server itself (WebDAV), so
    /// nothing is copied to this PC.
    /// </summary>
    public static class ServerExplorer
    {
        private static readonly TimeSpan ServiceStart = TimeSpan.FromSeconds(10);

        /// <summary>For a server folder it returns at once and reports a failure itself: Windows may need seconds to connect.</summary>
        public static void OpenFolder(string path)
        {
            if (ServerWorkspace.IsServerPath(path))
                _ = OpenOnServerAsync(path, "MsgOpenFolderFail");
            else
                Start(path);
        }

        private static volatile bool _unreachable; // the last try failed: do not wait again for every file

        // Opened on the server, so what is changed in Word or Excel is saved there.
        private static readonly string[] Editable = [".docx", ".doc", ".docm", ".rtf", ".odt", ".xlsx", ".xls", ".xlsm", ".ods", ".csv", ".txt"];

        /// <summary>
        /// Opens a file in its program. Documents of the server open on the server. Files that are only looked at open
        /// as a temporary read-only copy, because that is faster. So does a document when Windows cannot reach the
        /// folders of the server: then it can still be read and printed.
        /// </summary>
        public static void OpenFile(string path)
        {
            if (ServerWorkspace.IsServerPath(path) && !ServerWorkspace.IsViewOnly
                && IsEditable(IO.Path.GetExtension(path)))
                _ = OpenOnServerAsync(path, "MsgOpenFileFail", copyIfUnreachable: true);
            else
                Start(ServerWorkspace.LocalPath(path));
        }

        private static bool IsEditable(string extension) =>
            Editable.Contains(extension, StringComparer.OrdinalIgnoreCase)
            || extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) && IsPdfOpenedInEditor();

        // A PDF program such as Adobe can save changes in the file. A browser cannot, and does not open web folders.
        private static bool IsPdfOpenedInEditor()
        {
            using var choice = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoice");
            return choice?.GetValue("ProgId") is string program
                && !Browsers.Any(name => program.Contains(name, StringComparison.OrdinalIgnoreCase));
        }

        private static readonly string[] Browsers = ["Edge", "Chrome", "Chromium", "Firefox", "Opera", "Brave", "Vivaldi"];

        private static async Task OpenOnServerAsync(string path, string failureKey, bool copyIfUnreachable = false)
        {
            try
            {
                var session = ServerWorkspace.Current ?? throw new IOException(ServerWorkspace.Text("ServerErrorNoConnection"));
                var place = await session.ExplorerPathAsync(path).ConfigureAwait(false);
                await Task.Run(async () =>
                {
                    StartWindowsWebFolders();
                    for (var watch = Stopwatch.StartNew(); !IO.Path.Exists(place); await Task.Delay(300).ConfigureAwait(false))
                        if (_unreachable || watch.Elapsed > ServiceStart)
                            throw new DirectoryNotFoundException("Windows cannot open the server. Is the WebClient service disabled?");
                    _unreachable = false;
                    Start(place);
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (copyIfUnreachable && (ex is DirectoryNotFoundException or AgencyServerException))
            {
                LoggingService.LogWarning("ServerExplorer.Open", ex.Message);
                _unreachable = ex is DirectoryNotFoundException;
                await OpenCopyAsync(path, failureKey).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or AgencyServerException or Win32Exception)
            {
                LoggingService.LogWarning("ServerExplorer.Open", ex.Message);
                Application.Current?.Dispatcher.InvokeAsync(() => ToastService.Instance.Error(ServerWorkspace.Text(failureKey)));
            }
        }

        private static async Task OpenCopyAsync(string path, string failureKey)
        {
            string message;
            try
            {
                await Task.Run(() => Start(ServerWorkspace.LocalPath(path))).ConfigureAwait(false);
                message = "ServerOpenedToRead";
            }
            catch (Exception ex) when (ex is IOException or Win32Exception)
            {
                LoggingService.LogWarning("ServerExplorer.OpenCopy", ex.Message);
                message = failureKey;
            }
            Application.Current?.Dispatcher.InvokeAsync(() => ToastService.Instance.Warning(ServerWorkspace.Text(message)));
        }

        private static void Start(string folder) => Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });

        /// <summary>The network path under which Windows sees a web folder: \\host@port\... or \\host@SSL@port\...</summary>
        internal static string NetworkPath(Uri server, string webFolder, string relative)
        {
            var host = server.Scheme == Uri.UriSchemeHttps
                ? server.DnsSafeHost + "@SSL" + (server.IsDefaultPort ? "" : "@" + server.Port)
                : server.DnsSafeHost + "@" + server.Port;
            return @"\\" + string.Join('\\', new[] { host, webFolder.Trim('/').Replace('/', '\\'), relative.Trim('/').Replace('/', '\\') }.Where(part => part.Length > 0));
        }

        // The WebClient service of Windows is off until somebody needs it. This event is its documented trigger
        // and needs no administrator rights; when the service already runs, nothing happens.
        private static void StartWindowsWebFolders()
        {
            var trigger = new Guid("22B6D684-FA63-4578-87C9-EFFCBE6643C7");
            if (EventRegister(ref trigger, IntPtr.Zero, IntPtr.Zero, out var handle) != 0)
                return;
            var descriptor = new EventDescriptor { Id = 1 };
            _ = EventWrite(handle, ref descriptor, 0, IntPtr.Zero);
            _ = EventUnregister(handle);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EventDescriptor
        {
            public ushort Id;
            public byte Version;
            public byte Channel;
            public byte Level;
            public byte Opcode;
            public ushort Task;
            public ulong Keyword;
        }

        [DllImport("advapi32.dll")]
        private static extern uint EventRegister(ref Guid provider, IntPtr callback, IntPtr context, out ulong handle);

        [DllImport("advapi32.dll")]
        private static extern uint EventWrite(ulong handle, ref EventDescriptor descriptor, uint dataCount, IntPtr data);

        [DllImport("advapi32.dll")]
        private static extern uint EventUnregister(ulong handle);
    }
}
