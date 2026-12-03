using System;
using System.Threading;

namespace NyangTalk.App.Platform
{
    /// <summary>One shared user operation, regardless of the window or button that started it.</summary>
    public sealed class UiWork
    {
        private readonly object _gate = new object();
        private bool _active, _files, _cancellable, _closing;
        private string _stage;
        private CancellationTokenSource _cancel;
        private long _bytes, _total;
        private long _generation;
        public long Generation { get { lock (_gate) return _generation; } }
        public bool Active { get { lock (_gate) return _active; } }
        public bool ChangesFiles { get { lock (_gate) return _active && _files; } }
        public bool CanCancel { get { lock (_gate) return _active && _cancellable && !_cancel.IsCancellationRequested; } }
        public bool Closing { get { lock (_gate) return _closing; } }
        public string Stage { get { lock (_gate) return _stage; } }
        public long Bytes { get { lock (_gate) return _bytes; } }
        public long Total { get { lock (_gate) return _total; } }
        public CancellationToken Token { get { lock (_gate) return _cancel == null ? CancellationToken.None : _cancel.Token; } }
        public bool Begin(string stage, bool files, bool cancellable = false)
        {
            lock (_gate)
            {
                if (_active || _closing) return false;
                _active = true; _files = files; _cancellable = cancellable; _stage = stage; _generation++;
                _bytes = _total = 0; _cancel = new CancellationTokenSource(); return true;
            }
        }
        public void Report(string stage) { lock (_gate) { if (_active) _stage = stage; } }
        public void Progress(long bytes, long total) { lock (_gate) { if (_active) { _bytes = bytes; _total = total; } } }
        public void EnterCommit(string stage) { lock (_gate) { if (_active) { _cancellable = false; _stage = stage; } } }
        public void Cancel() { lock (_gate) { if (_active && _cancellable) { _cancel.Cancel(); _stage = "work.cancelling"; } } }
        public void RequestClose() { lock (_gate) { _closing = true; if (_active && _cancellable) { _cancel.Cancel(); _stage = "work.cancelling"; } } }
        public void End() { lock (_gate) { _active = false; _cancellable = false; } }
    }
}
