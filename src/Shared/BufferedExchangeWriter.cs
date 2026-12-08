using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace NyangTalk.Shared
{
    public sealed class ExchangeWriterSnapshot
    {
        public long Accepted, Written, Rejected;
        public int Pending, BufferedBytes;
        public string Error, MaintenanceError;
    }

    /// <summary>One bounded FIFO disk worker. No game object or Unity API is touched on this thread.</summary>
    public sealed class BufferedExchangeWriter : IDisposable
    {
        public const int DefaultMaxBytes = 8 * 1024 * 1024, DefaultMaxRecords = 4096;
        public const int MaxRecordBytes = 64 * 1024, BatchBytes = 256 * 1024, BatchRecords = 64;
        private sealed class Entry { public string Name; public byte[] Bytes; }
        private sealed class UncertainAppend : IOException { public UncertainAppend(Exception inner) : base("Append rollback could not be verified", inner) { } }
        private readonly object _gate = new object();
        private readonly Queue<Entry> _queue = new Queue<Entry>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Thread _thread;
        private readonly string _root;
        private readonly Action<string, byte[]> _append;
        private readonly int _maxBytes, _maxRecords;
        private bool _stopping, _finished;
        private int _pending, _buffered;
        private long _accepted, _written, _rejected;
        private string _error, _maintenanceError;
        private Func<Func<bool>, bool> _maintenance;
        private DateTime _maintenanceDue;

        public BufferedExchangeWriter(string root, Action<string, byte[]> append = null,
            int maxBytes = DefaultMaxBytes, int maxRecords = DefaultMaxRecords)
        {
            if (maxBytes < 1 || maxRecords < 1) throw new ArgumentOutOfRangeException("writer limits");
            _root = Path.GetFullPath(root); _append = append ?? Append;
            _maxBytes = maxBytes; _maxRecords = maxRecords;
            _thread = new Thread(Run) { IsBackground = true, Name = "NyangTalk exchange writer", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }

        public bool Enqueue(string name, byte[] record)
        {
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name != Path.GetFileName(name) || name.IndexOfAny(new[] { '\\', '/', ':' }) >= 0)
                throw new InvalidDataException("Writer requires an exchange file name");
            if (record == null) throw new ArgumentNullException("record");
            lock (_gate)
            {
                if (_stopping || record.Length == 0 || record[record.Length - 1] != (byte)'\n' || record.Length > MaxRecordBytes || _pending >= _maxRecords || record.Length > _maxBytes - _buffered)
                { _rejected++; return false; }
                // Ownership must not depend on the caller leaving a reused encoding buffer untouched.
                _queue.Enqueue(new Entry { Name = name, Bytes = (byte[])record.Clone() });
                _pending++; _buffered += record.Length; _accepted++;
            }
            Signal(); return true;
        }

        public bool ScheduleMaintenance(Func<Func<bool>, bool> action)
        {
            if (action == null) throw new ArgumentNullException("action");
            lock (_gate)
            {
                if (_stopping || _maintenance != null) return false;
                _maintenance = action; _maintenanceDue = DateTime.MinValue;
            }
            Signal(); return true;
        }

        public ExchangeWriterSnapshot Snapshot()
        {
            lock (_gate) return new ExchangeWriterSnapshot
            {
                Accepted = _accepted, Written = _written, Rejected = _rejected,
                Pending = _pending, BufferedBytes = _buffered, Error = _error, MaintenanceError = _maintenanceError
            };
        }

        private void Signal() { try { _wake.Set(); } catch (ObjectDisposedException) { } }
        private bool InterruptMaintenance() { lock (_gate) return _stopping || _queue.Count > 0; }

        private void Run()
        {
            try
            {
                while (true)
                {
                    var batch = new List<Entry>();
                    Func<Func<bool>, bool> maintenance = null;
                    lock (_gate)
                    {
                        if (_queue.Count > 0)
                        {
                            string name = _queue.Peek().Name; int bytes = 0;
                            while (_queue.Count > 0 && batch.Count < BatchRecords && _queue.Peek().Name == name
                                && bytes + _queue.Peek().Bytes.Length <= BatchBytes)
                            { var entry = _queue.Dequeue(); batch.Add(entry); bytes += entry.Bytes.Length; }
                        }
                        else if (_stopping) return;
                        else if (_maintenance != null && DateTime.UtcNow >= _maintenanceDue) maintenance = _maintenance;
                    }
                    if (batch.Count > 0) { Write(batch); continue; }
                    if (maintenance != null)
                    {
                        bool complete = false; string error = null;
                        try { complete = maintenance(InterruptMaintenance); }
                        catch (Exception ex) { error = ErrorOf(ex); }
                        lock (_gate)
                        {
                            _maintenanceError = error;
                            if (complete || _stopping) _maintenance = null;
                            else _maintenanceDue = DateTime.UtcNow.AddSeconds(30);
                        }
                        continue;
                    }
                    _wake.WaitOne(1000);
                }
            }
            catch (Exception ex)
            {
                lock (_gate) { _error = ErrorOf(ex); _rejected += _pending; _pending = 0; _buffered = 0; _queue.Clear(); _stopping = true; }
            }
            finally { lock (_gate) { _finished = true; _maintenance = null; } _wake.Dispose(); }
        }

        private void Write(List<Entry> batch)
        {
            int length = 0; foreach (var entry in batch) length += entry.Bytes.Length;
            var bytes = new byte[length]; int offset = 0;
            foreach (var entry in batch) { Buffer.BlockCopy(entry.Bytes, 0, bytes, offset, entry.Bytes.Length); offset += entry.Bytes.Length; }
            bool uncertain = false;
            while (true)
            {
                Exception failure = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (uncertain) { failure = new UncertainAppend(null); break; }
                    try { _append(Path.Combine(_root, batch[0].Name), bytes); failure = null; break; }
                    catch (UncertainAppend ex) { failure = ex; uncertain = true; }
                    catch (IOException ex) { failure = ex; }
                    catch (UnauthorizedAccessException ex) { failure = ex; }
                    lock (_gate) _error = ErrorOf(failure);
                    if (attempt < 2) Thread.Sleep(10 * (attempt + 1));
                }
                lock (_gate)
                {
                    if (failure == null)
                    { _pending -= batch.Count; _buffered -= length; _written += batch.Count; _error = null; return; }
                    _error = ErrorOf(failure);
                    // A persistent failure retains the head batch while running. A shutdown reports every unwritten row.
                    if (_stopping)
                    { _rejected += _pending; _pending = 0; _buffered = 0; _queue.Clear(); return; }
                }
                _wake.WaitOne(250);
            }
        }

        private static void Append(string path, byte[] bytes)
        {
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Writer refuses a linked file");
            // The batch is already buffered. A 1-byte stream buffer avoids a second pending flush during failure cleanup.
            using (var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete, 1))
            {
                long start = stream.Seek(0, SeekOrigin.End);
                try { stream.Write(bytes, 0, bytes.Length); stream.Flush(); }
                catch (Exception ex)
                {
                    try { stream.SetLength(start); stream.Flush(); }
                    catch (Exception rollback) { throw new UncertainAppend(rollback); }
                    throw new IOException("Append rolled back", ex);
                }
            }
        }

        private static string ErrorOf(Exception ex) { return ex.GetType().Name + ":" + (ex.HResult & 0xffff); }

        /// <summary>Stops accepting; drains accepted rows on the worker. The caller chooses a bounded shutdown wait.</summary>
        public bool Complete(int milliseconds)
        {
            lock (_gate) { _stopping = true; _maintenance = null; if (_finished) return _pending == 0; }
            Signal();
            return Thread.CurrentThread != _thread && _thread.Join(Math.Max(0, milliseconds));
        }
        public void Dispose() { Complete(2000); }
    }
}
