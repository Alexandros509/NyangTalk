using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using NyangTalk.Adapters.GameLink;

namespace NyangTalk.Tests
{
    public static class ShortcutTests
    {
        [Test("shortcuts,windows-shell,0.1.15-바로가기")]
        public static void RealShellLinksUseTheFixedExecutableAndOriginalIconWithoutWatcherArguments()
        {
            var root = Ctx.NewDir("shell-shortcut");
            var data = Path.Combine(root, "app data 한글");
            var folder = Path.Combine(root, "selected destination");
            var self = typeof(ShortcutTests).Assembly.Location;
            var path = Shortcuts.Create(data, self, folder);
            A.True(File.Exists(path), "a real lnk file was written in an isolated test directory");
            object shell = null, link = null;
            try
            {
                var type = Type.GetTypeFromProgID("WScript.Shell", true);
                shell = Activator.CreateInstance(type);
                link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                Func<string, string> get = name => (string)link.GetType().InvokeMember(name, BindingFlags.GetProperty, null, link, null);
                var target = FixedLaunchPath.For(data);
                A.Eq(Path.GetFullPath(target), get("TargetPath"), "points at the stable app path including Unicode and spaces");
                A.Eq("", get("Arguments"), "opens the messenger, not the game watcher");
                A.Eq(target + ",0", get("IconLocation").Replace(", ", ","), "uses the executable's embedded original icon");
                A.Eq(Path.GetFullPath(data), get("WorkingDirectory"), "working directory is stable");
            }
            finally { if (link != null) Marshal.FinalReleaseComObject(link); if (shell != null) Marshal.FinalReleaseComObject(shell); }
            A.Eq(path, Shortcuts.Create(data, self, folder), "creating the same shortcut twice is safe");
            // a NyangTalk.lnk made earlier for a development build (or any other NyangTalk.exe) is corrected on the next create
            var devBuild = Path.Combine(root, "repo", "build", "NyangTalk.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(devBuild)); File.Copy(self, devBuild);
            WriteLink(path, devBuild);
            A.Eq(Path.GetFullPath(devBuild), ReadTarget(path), "test setup: the link opens the development build");
            A.Eq(path, Shortcuts.Create(data, devBuild, folder), "creating from the development build itself");
            A.Eq(Path.GetFullPath(FixedLaunchPath.For(data)), ReadTarget(path), "the link now opens the fixed launcher, not the running build");
            // a link with our name that opens another program is left alone
            var foreign = Path.Combine(root, "other app", "Other.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(foreign)); File.Copy(self, foreign);
            WriteLink(path, foreign);
            A.Throws<IOException>(() => Shortcuts.Create(data, self, folder), "a link to another program is not overwritten");
            A.Eq(Path.GetFullPath(foreign), ReadTarget(path), "the other program's shortcut survives refusal");
            A.True(Shortcuts.MayRepoint(@"C:\Users\x\AppData\Local\NyangTalk\versions\0.1.14\NyangTalk.exe", FixedLaunchPath.For(data)), "a version folder exe is ours");
            A.False(Shortcuts.MayRepoint(@"C:\Windows\notepad.exe", FixedLaunchPath.For(data)), "another program is not");
        }

        private static object Shell(out Type type)
        {
            type = Type.GetTypeFromProgID("WScript.Shell", true);
            return Activator.CreateInstance(type);
        }

        private static void WriteLink(string path, string target)
        {
            object shell = null, link = null;
            try
            {
                Type type; shell = Shell(out type);
                link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                link.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { target });
                link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            }
            finally { if (link != null) Marshal.FinalReleaseComObject(link); if (shell != null) Marshal.FinalReleaseComObject(shell); }
        }

        private static string ReadTarget(string path)
        {
            object shell = null, link = null;
            try
            {
                Type type; shell = Shell(out type);
                link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                return (string)link.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, link, null);
            }
            finally { if (link != null) Marshal.FinalReleaseComObject(link); if (shell != null) Marshal.FinalReleaseComObject(shell); }
        }
    }
}
