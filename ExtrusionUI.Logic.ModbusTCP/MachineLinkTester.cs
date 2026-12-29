using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Jamplast.MachineLink;

namespace ExtrusionUI.Logic.ModbusTCP
{
    public sealed class MachineLinkTestResult
    {
        public MachineLinkTestResult(bool success, ushort? raw, string message, TimeSpan elapsed)
        { Success = success; Raw = raw; Message = message; Elapsed = elapsed; }

        public bool Success { get; }

        /// <summary>The run-status register value read (on success).</summary>
        public ushort? Raw { get; }

        public bool? IsRunning => Raw.HasValue ? RunStatus.IsRunning(Raw.Value) : (bool?)null;

        public string Message { get; }
        public TimeSpan Elapsed { get; }
    }

    /// <summary>One-shot "connect and read the run-status register" with options that are not saved yet.</summary>
    public interface IMachineLinkTester
    {
        /// <summary>Never throws (except cancellation); completes within roughly <paramref name="timeout"/>.</summary>
        Task<MachineLinkTestResult> TestAsync(MachineLinkOptions options, TimeSpan timeout, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Uses its own temporary <see cref="MachineLink"/> (own connection) so the live link is not disturbed. One attempt:
    /// the first reading of the run-status register is success, the first connection failure (or the timeout) is failure.
    /// </summary>
    public sealed class MachineLinkTester : IMachineLinkTester
    {
        public async Task<MachineLinkTestResult> TestAsync(MachineLinkOptions options, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();
            if (options == null) return new MachineLinkTestResult(false, null, "No settings to test.", sw.Elapsed);

            MachineLinkOptions o = options.Clone();
            o.Enabled = true;
            if (o.ConnectTimeout > timeout) o.ConnectTimeout = timeout;
            // A single attempt: the first retry would come after the test is over.
            o.ReconnectDelayInitial = timeout + TimeSpan.FromSeconds(1);
            if (o.ReconnectDelayMax < o.ReconnectDelayInitial) o.ReconnectDelayMax = o.ReconnectDelayInitial;
            o.MinRunTime = TimeSpan.Zero;

            MachineLink link;
            try
            {
                link = new MachineLink(o);
            }
            catch (ArgumentException ex)
            {
                return new MachineLinkTestResult(false, null, ex.Message, sw.Elapsed);
            }

            var done = new TaskCompletionSource<MachineLinkTestResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            link.RawStatusChanged += (s, e) =>
            {
                if (e.IsInitial) done.TrySetResult(new MachineLinkTestResult(true, e.Raw, "OK", sw.Elapsed));
            };
            link.ConnectionStateChanged += (s, e) =>
            {
                if (e.State == ConnectionState.Disconnected && e.Error != null)
                    done.TrySetResult(new MachineLinkTestResult(false, null, Describe(e.Error), sw.Elapsed));
            };

            try
            {
                await link.StartAsync(cancellationToken).ConfigureAwait(false);
                Task finished = await Task.WhenAny(done.Task, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (finished == done.Task) return await done.Task.ConfigureAwait(false);

                string state = link.ConnectionState == ConnectionState.Connected
                    ? "connected, but no reply to the register read"
                    : "no connection";
                return new MachineLinkTestResult(false, null,
                    $"Timed out after {timeout.TotalSeconds:0.#} s ({state}).", sw.Elapsed);
            }
            finally
            {
                // Closing aborts a blocked connect/read; done in the background so the caller gets its result at once.
                _ = Task.Run(async () =>
                {
                    try { await link.DisposeAsync().ConfigureAwait(false); } catch { }
                });
            }
        }

        private static string Describe(Exception error)
        {
            Exception e = error;
            while (e is AggregateException && e.InnerException != null) e = e.InnerException;
            return e.Message;
        }
    }
}
