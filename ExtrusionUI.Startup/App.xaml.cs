using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace ExtrusionUI.Startup
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        // ---- Last-resort exception handling. Before this there was none: one bad tick (e.g. a missing dictionary key when
        // one laser axis was silent) closed the app. Everything is logged to spooldata\log.txt, rate limited.
        private static readonly object LogGate = new object();
        private static long _lastLogMs = long.MinValue / 2;
        private static int _suppressed;

        private static void LogRateLimited(string message, bool always = false)
        {
            try
            {
                int sup;
                lock (LogGate)
                {
                    long ms = Environment.TickCount64;
                    if (!always && ms - _lastLogMs < 5000) { _suppressed++; return; }
                    _lastLogMs = ms;
                    sup = _suppressed; _suppressed = 0;
                }
                string line = message + (sup > 0 ? " (" + sup + " similar suppressed)" : "");
                try { new ExtrusionUI.Logic.FileOperations.FileService().AppendLog(line); }
                catch { System.Diagnostics.Trace.WriteLine(line); }
            }
            catch { }
        }

        /// <summary>Exceptions that leave the process in an unknown state: do not keep running on those.</summary>
        private static bool IsFatal(Exception ex)
            => ex is OutOfMemoryException || ex is StackOverflowException || ex is AccessViolationException
               || ex is System.Runtime.InteropServices.SEHException || ex is BadImageFormatException;

        private void InstallExceptionHandlers()
        {
            // UI thread (DispatcherTimer ticks, event handlers, bindings that throw out of code-behind).
            DispatcherUnhandledException += (s, e) =>
            {
                bool fatal = IsFatal(e.Exception);
                LogRateLimited("UNHANDLED UI exception" + (fatal ? " (fatal, closing)" : " (handled, app keeps running)") + ": " + e.Exception, fatal);
                e.Handled = !fatal;
            };
            // Faulted tasks nobody awaited (fire-and-forget Task.Run): log and mark observed.
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                LogRateLimited("unobserved task exception: " + e.Exception);
                e.SetObserved();
            };
            // Any other thread: cannot be prevented (the runtime terminates), but the cause is recorded.
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                LogRateLimited("UNHANDLED exception on a background thread" + (e.IsTerminating ? " (terminating)" : "") + ": " + e.ExceptionObject, always: true);
            };
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            InstallExceptionHandlers();

            //Not a great way to solve an issue, but one way to keep the software
            //running until the issue
            //"The data area passed to a system call is too small"
            try
            {
                base.OnStartup(e);

                var bootstrapper = new Bootstrapper(e.Args);
                bootstrapper.Run();
            }
            catch (Exception ex)
            {
                // Still keep running (see above), but never silently: log to spooldata\log.txt, else to Trace.
                LogStartupException(ex);
            }
        }

        private static void LogStartupException(Exception ex)
        {
            string message = "startup exception: " + ex;
            try
            {
                new ExtrusionUI.Logic.FileOperations.FileService().AppendLog(message);
            }
            catch (Exception logEx)
            {
                try { System.Diagnostics.Trace.WriteLine(message + " (log.txt unavailable: " + logEx.Message + ")"); } catch { }
            }
        }
    }
}
