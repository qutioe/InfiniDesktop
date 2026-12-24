using System;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 34: the version shown in the About box and the log.</summary>
    public sealed class AppVersionTests
    {
        [Fact]
        public void The_version_is_a_number_with_a_short_commit()
        {
            Assert.Matches(@"^\d+\.\d+\.\d+$", AppVersion.Name);
            Assert.False(AppVersion.IsDevelopment);
            Assert.DoesNotContain("+", AppVersion.Name);
            if (AppVersion.Commit != null) Assert.Equal(7, AppVersion.Commit.Length);
            Assert.NotNull(AppVersion.BuildDate);
            Assert.StartsWith(AppVersion.Name, AppVersion.Line);
            Assert.Matches(@"^Windows [0-9.]+ \(build \d+\)$", AppVersion.WindowsName);
            if (Environment.OSVersion.Version.Build >= 22000) Assert.StartsWith("Windows 11", AppVersion.WindowsName);
        }
    }
}
