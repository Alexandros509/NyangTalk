using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using NyangTalk.App;
using NyangTalk.Domain.Update;

namespace NyangTalk.Tests
{
    public static class ReleaseVersionTests
    {
        [Test("release,version,packaging")]
        public static void WindowsFilePropertiesAndAssemblyIdentityMatchTheDisplayedVersion()
        {
            var version = SemVersion.Parse(AppVersion.Text);
            var numeric = new Version(version.Major, version.Minor, version.Patch, 0).ToString();
            var assembly = typeof(AppVersion).Assembly;
            var file = FileVersionInfo.GetVersionInfo(assembly.Location);
            A.Eq(numeric, AppVersion.BinaryText, "numeric version follows the displayed release");
            A.Eq(numeric, assembly.GetName().Version.ToString(), "assembly identity");
            A.Eq(numeric, file.FileVersion, "Windows file version");
            A.Eq(AppVersion.Text, file.ProductVersion, "Windows product version");
            A.Eq(AppVersion.Text, assembly.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false)
                .Cast<AssemblyInformationalVersionAttribute>().Single().InformationalVersion, "informational version");
        }
    }
}
