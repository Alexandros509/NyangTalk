using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace NyangTalk.Shared
{
    /// <summary>
    /// Retention of the exchange message files (40-SPEC 1.2): same period as the conversation records, chosen by the user
    /// (0 = keep forever). The app writes the period to exchange\settings.json; the game component trims old lines with it
    /// even when the app is not run for a long time.
    /// </summary>
    public static class ExchangeRetention
    {
        public const string SettingsFile = "settings.json";

        /// <summary>Lines whose time_utc is older than the period are dropped; unreadable lines are kept (never guess).</summary>
        public static List<string> Keep(IEnumerable<string> lines, DateTime nowUtc, int days, out int removed)
        {
            removed = 0;
            var keep = new List<string>();
            foreach (var l in lines)
            {
                if (l.Length == 0) continue;
                if (days > 0)
                {
                    object o;
                    DateTime t;
                    if (Json.TryParse(l, out o) && Exchange.TryIso(Json.Str(Json.Obj(o), "time_utc"), out t) && nowUtc - t > TimeSpan.FromDays(days)) { removed++; continue; }
                }
                keep.Add(l);
            }
            return keep;
        }

        public const int BufferBytes = 64 * 1024, MaxLineBytes = 128 * 1024;

        /// <summary>Bounded-memory retention. Cancellation and blocked replacement preserve the original.</summary>
        public static int TrimFile(string path, DateTime nowUtc, int days, Func<bool> cancelled = null)
        {
            if (days <= 0) return 0;
            return RewriteFile(path, line =>
            {
                object value; DateTime time;
                if (!Json.TryParse(line, out value)) return false;
                var record = Json.Obj(value);
                var checksum = Json.Str(record, "record_sha256");
                if (checksum != null && checksum != Exchange.MessageChecksum(record)) return false;
                return Exchange.TryIso(Json.Str(record, "time_utc"), out time) && nowUtc - time > TimeSpan.FromDays(days);
            }, cancelled);
        }

        /// <summary>Only complete, valid UTF-8 lines within the limit reach removeLine. Other bytes survive exactly.</summary>
        public static int RewriteFile(string path, Func<string, bool> removeLine, Func<bool> cancelled = null)
        {
            if (!File.Exists(path)) return 0;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Retention refuses a linked file");
            var temporary = path + ".tmp-retention-" + Guid.NewGuid().ToString("N");
            FileStream output = null;
            bool preserveRecoveryCopy = false;
            var utf8 = new UTF8Encoding(false, true);
            var buffer = new byte[BufferBytes];
            var prefixBuffer = new byte[BufferBytes];
            long processed = 0, lineStart = 0;
            int removed = 0;
            bool oversized = false;
            try
            {
                // Keep this handle through File.Replace: readers may continue, but no append can be lost at commit.
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferBytes))
                using (var line = new MemoryStream(MaxLineBytes))
                {
                    for (int read; (read = input.Read(buffer, 0, buffer.Length)) > 0; )
                    {
                        if (cancelled != null && cancelled()) return 0;
                        int begin = 0;
                        while (begin < read)
                        {
                            int end = begin;
                            while (end < read && buffer[end] != (byte)'\n') end++;
                            bool complete = end < read;
                            int length = end - begin + (complete ? 1 : 0);
                            if (!oversized && line.Length + length > MaxLineBytes)
                            {
                                if (output != null) output.Write(line.GetBuffer(), 0, (int)line.Length);
                                line.SetLength(0); oversized = true;
                            }
                            if (oversized) { if (output != null) output.Write(buffer, begin, length); }
                            else line.Write(buffer, begin, length);
                            processed += length;
                            if (complete)
                            {
                                bool remove = false;
                                if (!oversized)
                                {
                                    try { remove = removeLine(utf8.GetString(line.GetBuffer(), 0, (int)line.Length - 1)); }
                                    catch (DecoderFallbackException) { } // preserve malformed bytes, never guess an expiry
                                }
                                if (remove)
                                {
                                    if (output == null)
                                    {
                                        output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes);
                                        long resume = input.Position;
                                        input.Position = 0;
                                        long remaining = lineStart;
                                        while (remaining > 0)
                                        {
                                            int copied = input.Read(prefixBuffer, 0, (int)Math.Min(prefixBuffer.Length, remaining));
                                            if (copied == 0) throw new EndOfStreamException("Retention prefix changed");
                                            output.Write(prefixBuffer, 0, copied); remaining -= copied;
                                            if (cancelled != null && cancelled()) return 0;
                                        }
                                        input.Position = resume;
                                    }
                                    removed++;
                                }
                                else if (!oversized && output != null) output.Write(line.GetBuffer(), 0, (int)line.Length);
                                line.SetLength(0); oversized = false; lineStart = processed;
                            }
                            begin += length;
                        }
                    }
                    if (output == null) return 0;
                    if (!oversized && line.Length > 0) output.Write(line.GetBuffer(), 0, (int)line.Length);
                    output.Flush(true); output.Dispose(); output = null;
                    if (cancelled != null && cancelled()) return 0;
                    for (int attempt = 0; ; attempt++)
                    {
                        if (cancelled != null && cancelled()) return 0;
                        try { File.Replace(temporary, path, null); break; }
                        catch (IOException ex)
                        {
                            int code = ex.HResult & 0xffff;
                            // These Win32 outcomes may have moved the original. Retain the complete replacement for recovery.
                            if (code == 1176 || code == 1177 || !File.Exists(path))
                            { preserveRecoveryCopy = true; throw; }
                            // Only unchanged-name sharing failures are safe to retry with the same verified output.
                            if (attempt >= 2 || (code != 32 && code != 33 && code != 1175)) throw;
                            Thread.Sleep(10 * (attempt + 1));
                        }
                    }
                    return removed;
                }
            }
            finally
            {
                if (output != null) output.Dispose();
                if (!preserveRecoveryCopy && File.Exists(temporary)) File.Delete(temporary);
            }
        }

        public static int ReadDays(string exchangeDir, int fallback)
        {
            var p = Path.Combine(exchangeDir, SettingsFile);
            if (!File.Exists(p)) return fallback;
            object o;
            if (!Json.TryParse(Encoding.UTF8.GetString(ExchangeFiles.ReadAllBytes(p)), out o)) return fallback;
            return (int)Json.Long(Json.Obj(o), "retention_days", fallback);
        }
    }
}
