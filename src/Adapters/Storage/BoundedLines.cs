using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyangTalk.Adapters.Storage
{
    public static class BoundedLines
    {
        /// <summary>Memory is bounded even for a damaged file without newlines. Oversized lines are not interpreted.</summary>
        public static IEnumerable<string> Read(string path, int maxCharacters = 128 * 1024)
        {
            using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8, true, 16384))
            {
                var line = new StringBuilder(); bool oversized = false;
                for (int c; (c = reader.Read()) >= 0; )
                {
                    if (c == '\n') { if (!oversized) yield return line.ToString().TrimEnd('\r'); line.Length = 0; oversized = false; }
                    else if (!oversized) { if (line.Length >= maxCharacters) { line.Length = 0; oversized = true; } else line.Append((char)c); }
                }
                // An incomplete last record is never a durable message.
            }
        }
    }
}
