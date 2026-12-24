using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace PierCam;

public partial class App : Application
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PierCam", "crash.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        // An unattended camera app should never die silently overnight: log everything that
        // escapes, and keep the window up if the failure was survivable.
        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log(args.ExceptionObject as Exception, "AppDomain");
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log(args.Exception, "Task");
            args.SetObserved();
        };

        // A log left oversized by an earlier version is cut down here, before anything else can
        // add to it. Off the UI thread: it is quick, but the disk it sits on may not be.
        System.Threading.Tasks.Task.Run(Journal.TrimIfOversized);

        // Publish the shared noise tile once. Every frosted panel references it by key, so
        // the whole frosted-glass effect costs one 16 KB frozen bitmap for the process.
        Resources["GrainBrush"] = Ui.Controls.Grain.Brush;

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Journal.Flush();
        base.OnExit(e);
    }

    private readonly System.Collections.Generic.HashSet<string> _shownErrors = new();
    private bool _showingError;

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log(e.Exception, "Dispatcher");
        e.Handled = true;
        ReportFontsOnce(e.Exception);

        // Once per distinct failure per session. The log records every occurrence, but a fault
        // that repeats on every click - a save that cannot succeed, say - must not become a
        // dialog on every click. And never a second dialog over the first: showing one runs a
        // nested message loop, which is exactly where the next occurrence would arrive.
        var key = e.Exception.GetType().FullName + ": " + e.Exception.Message;
        if (_showingError || !_shownErrors.Add(key)) return;

        _showingError = true;
        try
        {
            var message = $"{e.Exception.Message}\n\nPierCam will keep running. " +
                          $"Details were written to:\n{LogPath}";

            // The app's own dialog whenever there is a visible window to own it. A dialog owned
            // by a minimised window is hidden along with it while still blocking input, and
            // before the main window has been shown there is nothing to own it at all - in those
            // cases the system box is the only thing that can actually appear.
            if (MainWindow is { IsLoaded: true, IsVisible: true } owner &&
                owner.WindowState != WindowState.Minimized)
            {
                Ui.Dialogs.Alert(owner, "PierCam hit a problem", message);
            }
            else
            {
                MessageBox.Show(message, "PierCam hit a problem",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            Log(ex, "ErrorDialog");
        }
        finally
        {
            _showingError = false;
        }
    }

    private bool _fontsReported;

    /// <summary>
    /// WPF failing to measure text ("Unable to find the specified file", from GlyphTypeface) means
    /// a font file it had open has gone away underneath it. The exception does not say which, so
    /// the first time it happens in a run, write down every font file the interface draws with
    /// and whether it is still there. Once: the fault repeats on every layout pass.
    /// </summary>
    private void ReportFontsOnce(Exception ex)
    {
        if (_fontsReported || ex.StackTrace?.Contains("GlyphTypeface", StringComparison.Ordinal) != true) return;
        _fontsReported = true;
        try
        {
            var names = new System.Collections.Generic.List<string>();
            foreach (var key in new[] { "FontMono", "FontDisplay" })
                if (TryFindResource(key) is System.Windows.Media.FontFamily family)
                    foreach (var name in family.Source.Split(','))
                        if (name.Trim().Length > 0 && !names.Contains(name.Trim())) names.Add(name.Trim());
            foreach (var fallback in new[] { "Segoe UI", "Segoe UI Symbol", "Segoe UI Emoji" })
                if (!names.Contains(fallback)) names.Add(fallback);

            var report = new System.Text.StringBuilder(
                $"text layout failed; remote session: {SystemParameters.IsRemoteSession}. Font files in use:");
            foreach (var name in names)
                foreach (var weight in new[] { FontWeights.Normal, FontWeights.Bold })
                {
                    string where;
                    try
                    {
                        var face = new System.Windows.Media.Typeface(new System.Windows.Media.FontFamily(name),
                            FontStyles.Normal, weight, FontStretches.Normal);
                        if (!face.TryGetGlyphTypeface(out var glyphs)) where = "no glyph typeface";
                        else
                        {
                            var file = glyphs.FontUri.IsFile ? glyphs.FontUri.LocalPath : glyphs.FontUri.ToString();
                            where = $"{file} ({(glyphs.FontUri.IsFile && !File.Exists(file) ? "MISSING" : "present")})";
                        }
                    }
                    catch (Exception inner) { where = $"{inner.GetType().Name}: {inner.Message}"; }
                    report.Append(Environment.NewLine)
                          .Append($"    {name}, {(weight == FontWeights.Bold ? "bold" : "regular")}: {where}");
                }
            Note(report.ToString(), "Fonts");
        }
        catch (Exception inner) { Log(inner, "Font report"); }
    }

    private static readonly Diagnostics.CrashLog Journal = new(LogPath);

    /// <summary>
    /// Records a failure. Repeats of one failure are counted, not rewritten, and the file is kept
    /// under a few megabytes - see <see cref="Diagnostics.CrashLog"/>. Never throws.
    /// </summary>
    public static void Log(Exception? ex, string source) => Journal.Error(ex, source);

    /// <summary>
    /// Records something that happened rather than something that went wrong. Housekeeping runs
    /// unattended and rewrites finished videos, so there has to be a record of what it did
    /// somewhere you can read the morning after.
    /// </summary>
    public static void Note(string message, string source = "PierCam") => Journal.Note(message, source);

    public static string CrashLogPath => LogPath;

    /// <summary>Theme switching lives in <see cref="Ui.ThemeManager"/>.</summary>
    public static void ApplyTheme(string? themeId) => Ui.ThemeManager.Apply(themeId);
}
