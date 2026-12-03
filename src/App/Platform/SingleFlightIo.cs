using System;
using System.Diagnostics;
using System.Threading;

namespace NyangTalk.App.Platform
{
    public sealed class SingleFlightIo : IDisposable
    {
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private int _busy;
        public bool Busy { get { return Interlocked.CompareExchange(ref _busy, 0, 0) != 0; } }
        public bool Run<T>(Func<CancellationToken, T> read, Action<Action> post, Action<T> apply, Action<Exception> failed)
        {
            if (_cancel.IsCancellationRequested || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return false;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    _cancel.Token.ThrowIfCancellationRequested(); var value = read(_cancel.Token);
                    if (_cancel.IsCancellationRequested) return;
                    post(delegate {
                        try { if (!_cancel.IsCancellationRequested) apply(value); }
                        catch (Exception ex) { if (!_cancel.IsCancellationRequested) failed(ex); }
                        finally { Interlocked.Exchange(ref _busy, 0); }
                    });
                }
                catch (OperationCanceledException) { Interlocked.Exchange(ref _busy, 0); }
                catch (Exception ex)
                {
                    if (_cancel.IsCancellationRequested) { Interlocked.Exchange(ref _busy, 0); return; }
                    try { post(delegate { try { if (!_cancel.IsCancellationRequested) failed(ex); } finally { Interlocked.Exchange(ref _busy, 0); } }); }
                    catch (InvalidOperationException) { Interlocked.Exchange(ref _busy, 0); }
                }
                finally { if (_cancel.IsCancellationRequested) Interlocked.Exchange(ref _busy, 0); }
            });
            return true;
        }
        public void Dispose() { _cancel.Cancel(); }
    }

    public sealed class UiHeartbeat : IDisposable
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _pulse, _report = -30000;
        private volatile string _phase = "starting";
        private readonly System.Threading.Timer _observer;
        public UiHeartbeat(Action<string> log)
        {
            _observer = new System.Threading.Timer(delegate {
                long now = _clock.ElapsedMilliseconds, delay = now - Interlocked.Read(ref _pulse);
                if (delay < 5000 || now - Interlocked.Read(ref _report) < 30000) return;
                Interlocked.Exchange(ref _report, now);
                try { log("ui heartbeat delay-ms=" + delay + " phase=" + _phase); }
                catch (Exception) { _phase = "diagnostic-log-unavailable"; }
            }, null, 1000, 1000);
        }
        public void Pulse(string phase) { _phase = phase; Interlocked.Exchange(ref _pulse, _clock.ElapsedMilliseconds); }
        public void Dispose() { _observer.Dispose(); }
    }
}
