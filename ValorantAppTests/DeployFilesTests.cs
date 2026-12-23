using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace ValorantAppTests
{
    [TestClass]
    public class DeployFilesTests
    {
        private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));

        [TestMethod]
        public void Dockerfile_PublishesForTargetArch()
        {
            string dockerfile = File.ReadAllText(Path.Combine(RepoRoot, "Dockerfile"));

            Assert.IsTrue(dockerfile.Contains("-a $TARGETARCH", StringComparison.Ordinal),
                "Dockerfile should publish with -a $TARGETARCH so builds follow the target platform.");
            Assert.IsFalse(Regex.IsMatch(dockerfile, @"-r\s+linux-"),
                "Dockerfile should not hardcode a -r linux-... runtime identifier.");
        }

        [TestMethod]
        public void RehearseScript_IsExecutableInGit()
        {
            var psi = new ProcessStartInfo("git", "ls-files -s deploy/k3d/rehearse.sh")
            {
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            using var process = Process.Start(psi);
            Assert.IsNotNull(process, "Failed to start git process.");
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();

            Assert.AreEqual(0, process.ExitCode, $"git ls-files failed: {stderr}");
            Assert.IsTrue(stdout.StartsWith("100755 ", StringComparison.Ordinal),
                $"Expected deploy/k3d/rehearse.sh to have mode 100755 in git, got: {stdout.Trim()}");
        }
    }
}
