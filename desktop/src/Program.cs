using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace MyMusicLibrary;

internal static class Program
{
    private static Mutex? _mutex;

    [STAThread]
    private static void Main()
    {
        _mutex = new Mutex(true, @"Local\MyMusicLibrary.Desktop.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            BringExistingToFront();
            return;
        }

        ApplicationConfiguration.Initialize();

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportFatal(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ReportFatal(e.ExceptionObject as Exception);

        try
        {
            Application.Run(new MainForm());
        }
        catch (Exception ex)
        {
            ReportFatal(ex);
        }
        finally
        {
            GC.KeepAlive(_mutex);
        }
    }

    private static void ReportFatal(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            MessageBox.Show(
                "My Music Library hit an unexpected problem:\r\n\r\n" + ex.Message,
                "My Music Library",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        catch { /* ignore */ }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern IntPtr FindWindow(string? lpClassName, string lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static void BringExistingToFront()
    {
        var hwnd = FindWindow(null, MainForm.WindowTitle);
        if (hwnd != IntPtr.Zero)
        {
            ShowWindow(hwnd, 9 /* SW_RESTORE */);
            SetForegroundWindow(hwnd);
        }
    }
}
