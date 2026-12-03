using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace NyangTalk.Shared
{
    public sealed class AutomationProfile
    {
        public string Id;
        public readonly Dictionary<string, string> Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Exact approved files bind semantics, not just member names. Read handles prevent replacement until disposed.</summary>
    public sealed class AutomationValidation : IDisposable
    {
        private readonly List<FileStream> _files = new List<FileStream>();
        public bool Supported { get; private set; }
        public string Reason { get; private set; }
        public static AutomationValidation Check(string gameRoot, IList<AutomationProfile> profiles)
        {
            var last = new AutomationValidation { Reason = "unverified-build" };
            foreach (var profile in profiles)
            {
                var check = new AutomationValidation { Reason = "unverified-build" };
                try
                {
                    if (profile.Files.Count < 2) continue;
                    bool matches = true;
                    foreach (var kv in profile.Files)
                    {
                        var root = Path.GetFullPath(gameRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                        var full = Path.GetFullPath(Path.Combine(root, kv.Key.Replace('/', Path.DirectorySeparatorChar)));
                        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || kv.Key.IndexOf(':') >= 0) throw new InvalidDataException("profile path");
                        var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                        check._files.Add(file);
                        if (file.Length > 64L * 1024 * 1024) throw new InvalidDataException("profile file too large");
                        string hash; using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
                        if (!string.Equals(hash, kv.Value, StringComparison.OrdinalIgnoreCase)) { matches = false; break; }
                    }
                    if (matches) { check.Supported = true; check.Reason = profile.Id; last.Dispose(); return check; }
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)) { check.Dispose(); throw; }
                    check.Reason = "profile-unavailable:" + ex.GetType().Name;
                }
                check.Dispose(); last = check;
            }
            return last;
        }
        public void Dispose() { Supported = false; foreach (var file in _files) file.Dispose(); _files.Clear(); }
    }
}
