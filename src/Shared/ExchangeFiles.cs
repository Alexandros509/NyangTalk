using System;
using System.IO;
using System.Threading;

namespace NyangTalk.Shared
{
    public static class ExchangeFiles
    {
        public const int MaxControlBytes = 64 * 1024;

        /// <summary>Read one atomic snapshot without preventing its writer from replacing the path.</summary>
        public static byte[] ReadAllBytes(string path, int maxBytes = MaxControlBytes)
        {
            return ReadAllBytes(path, maxBytes, 120);
        }

        /// <summary>Game-thread callers use zero wait and try again next tick. Never reuse an unreadable permit.</summary>
        public static bool TryReadAllBytes(string path, out byte[] bytes, int maxBytes = MaxControlBytes)
        {
            bytes = null;
            try { bytes = ReadAllBytes(path, maxBytes, 0); return true; }
            catch (IOException ex) { if (!Transient(ex)) throw; return false; }
        }

        public static bool Transient(IOException ex)
        {
            int code = ex.HResult & 0xffff;
            return ex is FileNotFoundException || ex is EndOfStreamException || code == 32 || code == 33;
        }

        public static byte[] ReadAllBytes(string path, int maxBytes, int retryMilliseconds)
        {
            int start = Environment.TickCount;
            for (int attempt = 0; ; attempt++)
            {
                try { return ReadSnapshot(path, maxBytes); }
                catch (IOException ex)
                {
                    int elapsed = unchecked(Environment.TickCount - start);
                    if (!Transient(ex)) throw;
                    if (elapsed >= retryMilliseconds || attempt >= 120)
                    {
                        if (retryMilliseconds <= 0) throw;
                        throw new IOException("exchange snapshot unavailable code=" + (ex.HResult & 0xffff) + " attempts=" + (attempt + 1) + " elapsed-ms=" + elapsed, ex);
                    }
                }
                Thread.Sleep(2);
            }
        }

        private static byte[] ReadSnapshot(string path, int maxBytes)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > maxBytes) throw new InvalidDataException("Exchange control file is too large");
                var bytes = new byte[(int)stream.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int count = stream.Read(bytes, read, bytes.Length - read);
                    if (count == 0) throw new EndOfStreamException("Exchange snapshot changed while reading");
                    read += count;
                }
                return bytes;
            }
        }
    }
}
