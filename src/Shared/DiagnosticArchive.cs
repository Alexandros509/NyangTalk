using System;
using System.IO;
using System.Text;

namespace NyangTalk.Shared
{
    public static class DiagnosticArchive
    {
        /// <summary>Preserve one bounded previous-run tail before starting a new component log.</summary>
        public static void Reset(string path, int maxBytes)
        {
            if (maxBytes < 1) throw new ArgumentOutOfRangeException("maxBytes");
            if (File.Exists(path))
            {
                byte[] tail;
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    int length = (int)Math.Min(maxBytes, input.Length);
                    input.Position = input.Length - length; tail = new byte[length];
                    int position = 0;
                    while (position < length)
                    {
                        int read = input.Read(tail, position, length - position);
                        if (read == 0) throw new EndOfStreamException("Diagnostic archive changed");
                        position += read;
                    }
                }
                if (tail.Length > 0) File.WriteAllBytes(path + ".previous", tail);
            }
            File.WriteAllText(path, "", new UTF8Encoding(false));
        }
    }
}
